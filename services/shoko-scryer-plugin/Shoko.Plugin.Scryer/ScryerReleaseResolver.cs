using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;

namespace Shoko.Plugin.Scryer;

public sealed record ResolvedAnidbEpisode(int AnidbAnimeId, int AnidbEpisodeId, string Method);

public sealed record ResolutionOutcome(
    IReadOnlyList<ResolvedAnidbEpisode> Matches,
    bool WaitingForMetadataRefresh,
    string? HoldReason
);

public sealed partial class ScryerReleaseResolver
{
    private readonly IMetadataService _metadataService;
    private readonly IMetadataRefreshService _refreshService;
    private readonly ILogger<ScryerReleaseResolver> _logger;
    private readonly ConcurrentDictionary<int, DateTimeOffset> _refreshCooldowns = new();

    private static MetadataSource? TryGetTvdbSource()
    {
        try
        {
            return MetadataSource.Get("tvdb");
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    public ScryerReleaseResolver(
        IMetadataService metadataService,
        IMetadataRefreshService refreshService,
        ILogger<ScryerReleaseResolver> logger)
    {
        _metadataService = metadataService;
        _refreshService = refreshService;
        _logger = logger;
    }

    public async Task<ResolutionOutcome> ResolveAsync(
        ScryerMatchedFile scryerFile,
        ScryerSettings settings,
        CancellationToken ct)
    {
        var results = new List<ResolvedAnidbEpisode>(scryerFile.Episodes.Count);
        var waitingForRefresh = false;

        foreach (var ep in scryerFile.Episodes)
        {
            var resolved = await ResolveSingleEpisodeAsync(scryerFile, ep, settings, ct);
            if (resolved.WaitingForMetadataRefresh)
                waitingForRefresh = true;
            if (resolved.Match is null)
                return new ResolutionOutcome([], waitingForRefresh, resolved.Reason ?? $"unresolved S{ep.SeasonNumber:D2}E{ep.EpisodeNumber:D2}");

            if (!results.Any(r => r.AnidbAnimeId == resolved.Match.AnidbAnimeId && r.AnidbEpisodeId == resolved.Match.AnidbEpisodeId))
                results.Add(resolved.Match);
        }

        return new ResolutionOutcome(results, false, null);
    }

    private async Task<(ResolvedAnidbEpisode? Match, bool WaitingForMetadataRefresh, string? Reason)> ResolveSingleEpisodeAsync(
        ScryerMatchedFile scryerFile,
        ScryerEpisodeMatch ep,
        ScryerSettings settings,
        CancellationToken ct)
    {
        var allowedAnidbSet = scryerFile.AnidbIds.Count > 0 ? scryerFile.AnidbIds.ToHashSet() : null;

        // Tier 1: Live TMDB Episode Cross-Reference in Shoko v6.
        if (ep.TmdbEpisodeId is > 0)
        {
            var tmdbGuid = new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, ep.TmdbEpisodeId.Value.ToString(CultureInfo.InvariantCulture));
            var xrefs = _metadataService.GetCrossReferencesForProviderEntry(tmdbGuid)
                .OfType<IMetadataEpisodeCrossReference>()
                .Where(x => x.AnidbAnimeID > 0 && x.AnidbEpisodeID > 0)
                .Where(x => allowedAnidbSet is null || allowedAnidbSet.Contains(x.AnidbAnimeID))
                .ToList();

            var distinct = xrefs
                .Select(x => (x.AnidbAnimeID, x.AnidbEpisodeID))
                .Distinct()
                .ToList();

            if (distinct.Count == 1)
            {
                var (animeId, epId) = distinct[0];
                if (!HasConflictingTvdb(epId, ep.TvdbEpisodeId))
                    return (new ResolvedAnidbEpisode(animeId, epId, "tmdb-xref"), false, null);

                return (null, false, $"TVDB conflict on TMDB xref anime={animeId} ep={epId}");
            }
        }

        // Tier 2: Live Scryer externalIds.anidb series scan + corroboration + auto-refresh.
        if (scryerFile.AnidbIds.Count == 0)
            return (null, false, "Scryer title has no AniDB IDs and no Shoko TMDB episode cross-reference");

        var missingAnidbIds = new List<int>();
        var tmdbMatches = new List<(int AnimeId, int EpId)>();
        var tvdbMatches = new List<(int AnimeId, int EpId)>();
        var titleDateMatches = new List<(int AnimeId, int EpId)>();
        var singleSeasonMatches = new List<(int AnimeId, int EpId)>();

        var wantRegular = ep.SeasonNumber > 0;
        var normTitle = NormalizeTitle(ep.Title);
        var parsedAirDate = TryParseAirDate(ep.AirDate);

        foreach (var anidbId in scryerFile.AnidbIds)
        {
            var seriesGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, anidbId.ToString(CultureInfo.InvariantCulture));
            var series = _metadataService.GetSeries(seriesGuid);
            if (series is null)
            {
                missingAnidbIds.Add(anidbId);
                continue;
            }

            foreach (var candidate in series.Episodes)
            {
                if (candidate is not IAnidbEpisode anidbEp)
                    continue;
                if (wantRegular && anidbEp.Type != EpisodeType.Episode)
                    continue;
                if (!wantRegular && anidbEp.Type == EpisodeType.Episode)
                    continue;

                var epId = anidbEp.AnidbID;
                var animeId = anidbEp.AnidbAnimeID;

                // 2a: TMDB episode ID cross-ref on the AniDB episode.
                if (ep.TmdbEpisodeId is > 0)
                {
                    var tmdbXrefs = _metadataService.GetEpisodeCrossReferences(epId, MetadataSource.TMDB);
                    if (tmdbXrefs.Any(x => x.ProviderID is { } pid && pid.TryGetNumericID<int>(out var tid) && tid == ep.TmdbEpisodeId.Value))
                    {
                        if (!HasConflictingTvdb(epId, ep.TvdbEpisodeId))
                            tmdbMatches.Add((animeId, epId));
                    }
                }

                // 2b: TVDB episode ID cross-ref on the AniDB episode (if TVDB source is registered).
                if (ep.TvdbEpisodeId is > 0 && TryGetTvdbSource() is { } tvdbSrc)
                {
                    var tvdbXrefs = _metadataService.GetEpisodeCrossReferences(epId, tvdbSrc);
                    if (tvdbXrefs.Any(x => x.ProviderID is { } pid && pid.TryGetNumericID<int>(out var tvId) && tvId == ep.TvdbEpisodeId.Value))
                    {
                        if (!HasConflictingTmdb(epId, ep.TmdbEpisodeId))
                            tvdbMatches.Add((animeId, epId));
                    }
                }

                // 2c: Exact normalized title + air date match (regular episodes).
                if (wantRegular
                    && !string.IsNullOrEmpty(normTitle)
                    && parsedAirDate is not null
                    && anidbEp.AirDate is not null
                    && Math.Abs(anidbEp.AirDate.Value.DayNumber - parsedAirDate.Value.DayNumber) <= 1
                    && EpisodeHasNormalizedTitle(anidbEp, normTitle)
                    && !HasConflictingTvdb(epId, ep.TvdbEpisodeId)
                    && !HasConflictingTmdb(epId, ep.TmdbEpisodeId))
                {
                    titleDateMatches.Add((animeId, epId));
                }

                // 2d: Single-AniDB, season 1 regular episode number corroborated by airDate or title.
                if (wantRegular
                    && scryerFile.AnidbIds.Count == 1
                    && ep.SeasonNumber == 1
                    && anidbEp.EpisodeNumber == ep.EpisodeNumber
                    && !HasConflictingTvdb(epId, ep.TvdbEpisodeId)
                    && !HasConflictingTmdb(epId, ep.TmdbEpisodeId))
                {
                    var dateOk = parsedAirDate is not null && anidbEp.AirDate is not null
                        && Math.Abs(anidbEp.AirDate.Value.DayNumber - parsedAirDate.Value.DayNumber) <= 1;
                    var titleOk = !string.IsNullOrEmpty(normTitle) && EpisodeHasNormalizedTitle(anidbEp, normTitle);
                    if (dateOk || titleOk)
                        singleSeasonMatches.Add((animeId, epId));
                }
            }
        }

        // Only accept a match when unambiguous AND no AniDB series was missing (unless exact ID matched).
        var distinctTmdb = tmdbMatches.Distinct().ToList();
        if (distinctTmdb.Count == 1)
            return (new ResolvedAnidbEpisode(distinctTmdb[0].AnimeId, distinctTmdb[0].EpId, "anidb-scan-tmdb"), false, null);

        var distinctTvdb = tvdbMatches.Distinct().ToList();
        if (distinctTvdb.Count == 1)
            return (new ResolvedAnidbEpisode(distinctTvdb[0].AnimeId, distinctTvdb[0].EpId, "anidb-scan-tvdb"), false, null);

        if (missingAnidbIds.Count > 0)
        {
            var queuedAny = await QueueMissingAnidbRefreshesAsync(missingAnidbIds, settings, ct);
            return (null, true, queuedAny
                ? $"queued AniDB metadata refresh for [{string.Join(",", missingAnidbIds)}]"
                : $"waiting for AniDB metadata [{string.Join(",", missingAnidbIds)}] (refresh cooldown active)");
        }

        var distinctTitleDate = titleDateMatches.Distinct().ToList();
        if (distinctTitleDate.Count == 1)
            return (new ResolvedAnidbEpisode(distinctTitleDate[0].AnimeId, distinctTitleDate[0].EpId, "title-airdate"), false, null);

        var distinctSingle = singleSeasonMatches.Distinct().ToList();
        if (distinctSingle.Count == 1)
            return (new ResolvedAnidbEpisode(distinctSingle[0].AnimeId, distinctSingle[0].EpId, "single-anidb-epnum"), false, null);

        return (null, false, $"no unique corroborated AniDB episode for S{ep.SeasonNumber:D2}E{ep.EpisodeNumber:D2}");
    }

    private bool HasConflictingTvdb(int anidbEpisodeId, int? scryerTvdbEpisodeId)
    {
        if (scryerTvdbEpisodeId is not > 0 || TryGetTvdbSource() is not { } tvdbSrc)
            return false;
        var xrefs = _metadataService.GetEpisodeCrossReferences(anidbEpisodeId, tvdbSrc);
        if (xrefs.Count == 0)
            return false;
        return !xrefs.Any(x => x.ProviderID is { } pid && pid.TryGetNumericID<int>(out var id) && id == scryerTvdbEpisodeId.Value);
    }

    private bool HasConflictingTmdb(int anidbEpisodeId, int? scryerTmdbEpisodeId)
    {
        if (scryerTmdbEpisodeId is not > 0)
            return false;
        var xrefs = _metadataService.GetEpisodeCrossReferences(anidbEpisodeId, MetadataSource.TMDB);
        if (xrefs.Count == 0)
            return false;
        return !xrefs.Any(x => x.ProviderID is { } pid && pid.TryGetNumericID<int>(out var id) && id == scryerTmdbEpisodeId.Value);
    }

    private async Task<bool> QueueMissingAnidbRefreshesAsync(IReadOnlyList<int> missingAnidbIds, ScryerSettings settings, CancellationToken ct)
    {
        if (!settings.AutoRefreshMissingAnidb || settings.DryRun)
            return false;

        var now = DateTimeOffset.UtcNow;
        var queued = false;
        foreach (var anidbId in missingAnidbIds)
        {
            if (_refreshCooldowns.TryGetValue(anidbId, out var nextAllowed) && nextAllowed > now)
                continue;

            _refreshCooldowns[anidbId] = now.AddHours(1);
            var guid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, anidbId.ToString(CultureInfo.InvariantCulture));
            try
            {
                await _refreshService.RefreshEntry(guid, force: false, options: null, immediate: false, prioritize: false, cancellationToken: ct);
                _logger.LogInformation("Queued missing AniDB metadata refresh for anime {AnidbId} (1h cooldown).", anidbId);
                queued = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to queue AniDB metadata refresh for anime {AnidbId}.", anidbId);
            }
        }

        return queued;
    }

    private static bool EpisodeHasNormalizedTitle(IEpisode ep, string expectedNorm)
    {
        if (NormalizeTitle(ep.Title) == expectedNorm)
            return true;
        if (NormalizeTitle(ep.DefaultTitle?.Value) == expectedNorm)
            return true;
        foreach (var t in ep.Titles)
        {
            if (NormalizeTitle(t.Value) == expectedNorm)
                return true;
        }

        return false;
    }

    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var cleaned = NonAlphaNumRegex().Replace(title.Trim().ToLowerInvariant(), " ");
        return MultiSpaceRegex().Replace(cleaned, " ").Trim();
    }

    private static DateOnly? TryParseAirDate(string? value)
        => !string.IsNullOrWhiteSpace(value) && DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled)]
    private static partial Regex NonAlphaNumRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();
}
