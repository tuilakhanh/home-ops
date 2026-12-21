using System.Globalization;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Providers;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Release;

namespace Shoko.Plugin.Scryer;

public sealed class ScryerReleaseProvider(
    ILogger<ScryerReleaseProvider> logger,
    ConfigurationProvider<ScryerSettings> configProvider,
    ScryerGraphQlClient scryerClient,
    ScryerReleaseResolver resolver
) : IReleaseInfoProvider<ScryerSettings>
{
    public string Name => "Scryer";

    public string Description =>
        "Resolves unrecognized anime files from Scryer GraphQL metadata using live AniDB, TMDB, and TVDB cross-references.";

    public bool IsConfigured
    {
        get
        {
            var cfg = configProvider.Load();
            return !string.IsNullOrWhiteSpace(cfg.ScryerUrl) && !string.IsNullOrWhiteSpace(cfg.ScryerApiKey);
        }
    }

    public string? NotConfiguredReason =>
        "Set ScryerUrl and ScryerApiKey in Scryer plugin settings (or SCRYER_URL / SCRYER_API_KEY environment variables).";

    public int? MaxConcurrentJobs => 4;

    public async Task<ReleaseInfo?> GetReleaseInfoForVideo(ReleaseInfoContext context, CancellationToken cancellationToken)
    {
        var cfg = configProvider.Load();
        if (string.IsNullOrWhiteSpace(cfg.ScryerUrl) || string.IsNullOrWhiteSpace(cfg.ScryerApiKey))
            return null;

        var video = context.Video;
        var availableFiles = video.Files
            .Where(f => f.IsAvailable && !string.IsNullOrWhiteSpace(f.Path))
            .ToList();

        if (availableFiles.Count == 0)
            return null;

        ScryerMatchedFile? matched = null;
        foreach (var file in availableFiles)
        {
            try
            {
                matched = await scryerClient.LookupByShokoPathAsync(cfg, file.Path, video.Size, cancellationToken);
                if (matched is not null)
                    break;
            }
            catch (ScryerUnavailableException ex)
            {
                logger.LogWarning(ex, "Scryer unreachable while resolving video {VideoId} ({Path}); deferring to Shoko queue retry.", video.LocalID, file.Path);
                throw new MetadataProviderUnavailableException(MetadataSource.Shoko, ex.Message, TimeSpan.FromMinutes(2), ex);
            }
        }

        if (matched is null)
            return null;

        var outcome = await resolver.ResolveAsync(matched, cfg, cancellationToken);
        if (outcome.WaitingForMetadataRefresh)
        {
            logger.LogInformation("Deferring video {VideoId} ({File}): {Reason}", video.LocalID, Path.GetFileName(matched.FilePath), outcome.HoldReason);
            throw new MetadataProviderUnavailableException(MetadataSource.AniDB, outcome.HoldReason ?? "Waiting for AniDB metadata refresh.", TimeSpan.FromMinutes(5));
        }

        if (outcome.Matches.Count == 0)
        {
            logger.LogWarning("Scryer matched file {File} (title={Title}) but could not corroborate AniDB episode: {Reason}",
                Path.GetFileName(matched.FilePath), matched.TitleName, outcome.HoldReason);
            return null;
        }

        var refsSummary = string.Join(",", outcome.Matches.Select(m => $"{m.AnidbAnimeId}:{m.AnidbEpisodeId}({m.Method})"));
        if (cfg.DryRun)
        {
            logger.LogInformation("[DryRun] Would link video {VideoId} ({File}) -> {Refs}",
                video.LocalID, Path.GetFileName(matched.FilePath), refsSummary);
            return null;
        }

        var xrefs = BuildCrossReferences(outcome.Matches);
        var info = new ReleaseInfo
        {
            ID = $"scryer://{matched.MediaFileId}",
            ProviderName = Name,
            Version = 1,
            FileSize = video.Size,
            OriginalFilename = Path.GetFileName(matched.FilePath),
            Source = MapReleaseSource(matched.SourceType, matched.QualityLabel),
            Group = string.IsNullOrWhiteSpace(matched.ReleaseGroup)
                ? null
                : new ReleaseGroup
                {
                    ID = matched.ReleaseGroup,
                    Source = "Scryer",
                    Name = matched.ReleaseGroup,
                    ShortName = matched.ReleaseGroup,
                },
            Comment = $"Scryer title={matched.TitleId} file={matched.MediaFileId} refs={refsSummary}",
            CrossReferences = xrefs,
            CreatedAt = DateTime.UtcNow,
        };

        logger.LogInformation("Resolved video {VideoId} ({File}) via Scryer -> {Refs}",
            video.LocalID, Path.GetFileName(matched.FilePath), refsSummary);
        return info;
    }

    public Task<ReleaseInfo?> GetReleaseInfoById(string releaseId, CancellationToken cancellationToken)
        => throw new NotSupportedException("Scryer release provider resolves videos by library file path.");

    public static List<ReleaseVideoCrossReference> BuildCrossReferences(IReadOnlyList<ResolvedAnidbEpisode> matches)
    {
        var list = new List<ReleaseVideoCrossReference>(matches.Count);
        var count = matches.Count;
        for (var i = 0; i < count; i++)
        {
            var m = matches[i];
            var start = count == 1 ? 0 : (i * 100) / count;
            var end = count == 1 ? 100 : (i == count - 1 ? 100 : ((i + 1) * 100) / count);
            list.Add(new ReleaseVideoCrossReference
            {
                IDs =
                [
                    new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Episode, m.AnidbEpisodeId.ToString(CultureInfo.InvariantCulture)),
                    new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, m.AnidbAnimeId.ToString(CultureInfo.InvariantCulture)),
                ],
                PercentageStart = start,
                PercentageEnd = end,
            });
        }

        return list;
    }

    public static ReleaseSource MapReleaseSource(string? sourceType, string? qualityLabel)
    {
        var text = $"{sourceType} {qualityLabel}".ToLowerInvariant();
        if (text.Contains("bluray") || text.Contains("blu-ray") || text.Contains("bdrip") || text.Contains("remux"))
            return ReleaseSource.BluRay;
        if (text.Contains("web"))
            return ReleaseSource.Web;
        if (text.Contains("dvd"))
            return ReleaseSource.DVD;
        if (text.Contains("hdtv") || text.Contains("sdtv") || text.Contains("tv"))
            return ReleaseSource.TV;
        return ReleaseSource.Unknown;
    }
}
