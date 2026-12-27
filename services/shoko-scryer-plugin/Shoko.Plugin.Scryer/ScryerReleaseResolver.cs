using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Exceptions;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Services;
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
    private readonly IAnidbService _anidbService;
    private readonly ILogger<ScryerReleaseResolver> _logger;
    private readonly ConcurrentDictionary<int, DateTimeOffset> _refreshCooldowns = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _staleRefreshCooldowns = new();
    private readonly ConcurrentDictionary<int, Task<RefreshAttemptResult>> _inFlightRefreshes = new();
    private readonly object _cooldownLock = new();

    private const AnidbRefreshMethod MissingAnidbRefreshMethod =
        AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote;

    private const AnidbRefreshMethod StaleAiringAnidbRefreshMethod =
        AnidbRefreshMethod.Remote | AnidbRefreshMethod.IgnoreTimeCheck;

    private static readonly TimeSpan StaleRefreshCooldown = TimeSpan.FromHours(6);

    private const int MaxRelatedAutoRefresh = 5;
    private const int MaxStaleAiringAutoRefresh = 2;

    private sealed record RefreshAttemptResult(IAnidbAnime? Anime, bool HttpBanned, bool Failed);

    private sealed record CandidateScanResult(
        List<(int AnimeId, int EpId)> TmdbMatches,
        List<(int AnimeId, int EpId)> TvdbMatches,
        List<(int AnimeId, int EpId)> TitleDateMatches,
        List<(int AnimeId, int EpId)> EpNumDateMatches,
        List<(int AnimeId, int EpId)> SingleSeasonMatches,
        List<(int AnimeId, int EpId)> SpecialAirDateMatches,
        List<(int AnimeId, int EpId)> SpecialPartAirDateMatches,
        List<(int AnimeId, int EpId)> MovieCompleteAirDateMatches,
        List<(int AnimeId, int EpId)> SpecialAirDateWideMatches,
        List<(int AnimeId, int EpId)> SpecialPartAirDateWideMatches,
        List<(int AnimeId, int EpId)> MovieCompleteAirDateWideMatches,
        List<(int AnimeId, int EpId)> SpecialTvEpisodeAirDateMatches);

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
        IAnidbService anidbService,
        ILogger<ScryerReleaseResolver> logger)
    {
        _metadataService = metadataService;
        _anidbService = anidbService;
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

        var scryerTvdbSeriesId = int.TryParse(scryerFile.TvdbSeriesId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTvdbSeriesId) && parsedTvdbSeriesId > 0
            ? parsedTvdbSeriesId
            : (int?)null;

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
                if (!HasConflictingTvdb(epId, ep.TvdbEpisodeId, scryerTvdbSeriesId))
                    return (new ResolvedAnidbEpisode(animeId, epId, "tmdb-xref"), false, null);

                return (null, false, $"TVDB conflict on TMDB xref anime={animeId} ep={epId}");
            }
        }

        // Tier 2: Live Scryer externalIds.anidb series scan + corroboration + auto-refresh.
        if (scryerFile.AnidbIds.Count == 0)
            return (null, false, "Scryer title has no AniDB IDs and no Shoko TMDB episode cross-reference");

        var loadedSeries = new Dictionary<int, ISeries>();
        var missingAnidbIds = new List<int>();

        foreach (var anidbId in scryerFile.AnidbIds)
        {
            var seriesGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, anidbId.ToString(CultureInfo.InvariantCulture));
            var series = _metadataService.GetSeries(seriesGuid);
            if (series is null)
                missingAnidbIds.Add(anidbId);
            else
                loadedSeries[anidbId] = series;
        }

        string? refreshHoldReason = null;
        if (missingAnidbIds.Count > 0)
        {
            refreshHoldReason = await FetchMissingAnidbSeriesAsync(missingAnidbIds, loadedSeries, settings, ct);
            missingAnidbIds.RemoveAll(loadedSeries.ContainsKey);
        }

        var primaryScan = ScanCandidateSeries(
            scryerFile.AnidbIds.Where(loadedSeries.ContainsKey).Select(id => loadedSeries[id]),
            ep,
            scryerFile.TmdbSeriesId,
            scryerTvdbSeriesId,
            allowSingleAnidbFallback: scryerFile.AnidbIds.Count == 1);

        // Only accept a match when unambiguous AND no AniDB series was missing (unless exact ID matched).
        if (TryPickExactIdMatch(primaryScan, methodPrefix: string.Empty) is { } exactPrimary)
            return (exactPrimary, false, null);

        if (missingAnidbIds.Count > 0)
        {
            var idsText = string.Join(",", missingAnidbIds);
            return (null, true, refreshHoldReason ?? $"waiting for AniDB metadata [{idsText}]");
        }

        if (TryPickCorroboratedMatch(primaryScan, methodPrefix: string.Empty) is { } corroboratedPrimary)
            return (corroboratedPrimary, false, null);

        // Tier 2b: Related AniDB series fallback (handles Movies/OVAs/Sequels grouped under parent TVDB entry,
        // e.g. Mononoke TVDA S00E04-E06 -> AniDB 5113 related to AniDB 17466 Gekijouban Mononoke,
        // or Spy x Family S00E03 CODE: White -> AniDB 17785).
        var relatedResolution = await TryResolveViaRelatedAnidbSeriesAsync(loadedSeries, ep, scryerFile.TmdbSeriesId, scryerTvdbSeriesId, settings, ct);
        if (relatedResolution.Match is not null || relatedResolution.WaitingForMetadataRefresh)
            return relatedResolution;

        // Tier 2c: Episode 0 / prologue fallback (TVDB Season 00 -> AniDB TV Episode #1 within ±1 day),
        // checked ONLY after related Movies/OVAs/Specials so a movie airing near a TV episode never collides.
        if (TryPickSpecialTvPrologueMatch(primaryScan, methodPrefix: string.Empty) is { } prologuePrimary)
            return (prologuePrimary, false, null);

        // Tier 2d: Stale airing-series auto-refresh.
        // For newly aired episodes of ongoing series (e.g. weekly simulcasts), Shoko's cached AniDB anime XML
        // may not yet list the brand-new episode. Force-refresh only ongoing/recently-ended candidate series
        // (capped and protected by a 6h per-anime cooldown) and re-scan once.
        if (settings.AutoRefreshMissingAnidb
            && !settings.DryRun
            && IsRecentEpisodeAirDate(TryParseAirDate(ep.AirDate)))
        {
            var staleCandidateIds = SelectStaleAiringCandidateIds(scryerFile.AnidbIds, loadedSeries);
            if (staleCandidateIds.Count > 0)
            {
                var refreshedAny = await RefreshStaleAiringAnidbSeriesAsync(staleCandidateIds, loadedSeries, ct);
                if (refreshedAny)
                {
                    var refreshedScan = ScanCandidateSeries(
                        scryerFile.AnidbIds.Where(loadedSeries.ContainsKey).Select(id => loadedSeries[id]),
                        ep,
                        scryerFile.TmdbSeriesId,
                        scryerTvdbSeriesId,
                        allowSingleAnidbFallback: scryerFile.AnidbIds.Count == 1);

                    var refreshedHit = TryPickExactIdMatch(refreshedScan, string.Empty)
                        ?? TryPickCorroboratedMatch(refreshedScan, string.Empty)
                        ?? TryPickSpecialTvPrologueMatch(refreshedScan, string.Empty);
                    if (refreshedHit is not null)
                        return (refreshedHit, false, null);
                }
            }
        }

        return (null, false, $"no unique corroborated AniDB episode for S{ep.SeasonNumber:D2}E{ep.EpisodeNumber:D2}");
    }

    private async Task<(ResolvedAnidbEpisode? Match, bool WaitingForMetadataRefresh, string? Reason)> TryResolveViaRelatedAnidbSeriesAsync(
        Dictionary<int, ISeries> primarySeries,
        ScryerEpisodeMatch ep,
        int? scryerTmdbSeriesId,
        int? scryerTvdbSeriesId,
        ScryerSettings settings,
        CancellationToken ct)
    {
        if (primarySeries.Count == 0)
            return (null, false, null);

        var primaryIds = primarySeries.Keys.ToHashSet();
        var loadedRelated = new Dictionary<int, ISeries>();
        var missingDirectRelatedIds = new List<int>();
        var missingDirectSeen = new HashSet<int>();

        // Local-only BFS up to 2 hops across already-loaded AniDB relations (0 network calls).
        var frontier = new Queue<(ISeries Series, int Depth)>();
        foreach (var s in primarySeries.Values)
            frontier.Enqueue((s, 0));

        while (frontier.Count > 0)
        {
            var (current, depth) = frontier.Dequeue();
            if (current.RelatedSeries is null)
                continue;

            foreach (var rel in current.RelatedSeries)
            {
                if (rel.Source != MetadataSource.AniDB || rel.RelatedID.Source != MetadataSource.AniDB)
                    continue;
                if (rel.RelationType == RelationType.SharedCharacters)
                    continue;
                if (!rel.RelatedID.TryGetNumericID<int>(out var relId) || relId <= 0)
                    continue;
                if (primaryIds.Contains(relId) || loadedRelated.ContainsKey(relId))
                    continue;

                var relatedSeries = _metadataService.GetSeries(rel.RelatedID) ?? rel.Related;
                if (relatedSeries is not null)
                {
                    loadedRelated[relId] = relatedSeries;
                    if (depth + 1 < 2)
                        frontier.Enqueue((relatedSeries, depth + 1));
                }
                else if (depth == 0
                    && rel.RelationType is not (RelationType.SameSetting or RelationType.AlternativeSetting)
                    && missingDirectSeen.Add(relId))
                {
                    missingDirectRelatedIds.Add(relId);
                }
            }
        }

        if (loadedRelated.Count > 0)
        {
            var scan = ScanCandidateSeries(loadedRelated.Values, ep, scryerTmdbSeriesId, scryerTvdbSeriesId, allowSingleAnidbFallback: false);
            var hit = TryPickExactIdMatch(scan, "related-") ?? TryPickCorroboratedMatch(scan, "related-");
            if (hit is not null)
                return (hit, false, null);
        }

        // Bounded inline fetch for missing 1-hop related AniDB series (avoids AniDB HTTP spam on huge franchises).
        if (missingDirectRelatedIds.Count is > 0 and <= MaxRelatedAutoRefresh
            && settings.AutoRefreshMissingAnidb
            && !settings.DryRun)
        {
            var holdReason = await FetchMissingAnidbSeriesAsync(missingDirectRelatedIds, loadedRelated, settings, ct);
            missingDirectRelatedIds.RemoveAll(loadedRelated.ContainsKey);

            if (loadedRelated.Count > 0)
            {
                var scan = ScanCandidateSeries(loadedRelated.Values, ep, scryerTmdbSeriesId, scryerTvdbSeriesId, allowSingleAnidbFallback: false);
                var hit = TryPickExactIdMatch(scan, "related-") ?? TryPickCorroboratedMatch(scan, "related-");
                if (hit is not null)
                    return (hit, false, null);
            }

            if (missingDirectRelatedIds.Count > 0 && !string.IsNullOrEmpty(holdReason))
                return (null, true, holdReason);
        }

        return (null, false, null);
    }

    private CandidateScanResult ScanCandidateSeries(
        IEnumerable<ISeries> candidateSeries,
        ScryerEpisodeMatch ep,
        int? scryerTmdbSeriesId,
        int? scryerTvdbSeriesId,
        bool allowSingleAnidbFallback)
    {
        var tmdbMatches = new List<(int AnimeId, int EpId)>();
        var tvdbMatches = new List<(int AnimeId, int EpId)>();
        var titleDateMatches = new List<(int AnimeId, int EpId)>();
        var epNumDateMatches = new List<(int AnimeId, int EpId)>();
        var singleSeasonMatches = new List<(int AnimeId, int EpId)>();
        var specialAirDateMatches = new List<(int AnimeId, int EpId)>();
        var specialPartAirDateMatches = new List<(int AnimeId, int EpId)>();
        var movieCompleteAirDateMatches = new List<(int AnimeId, int EpId)>();
        var specialAirDateWideMatches = new List<(int AnimeId, int EpId)>();
        var specialPartAirDateWideMatches = new List<(int AnimeId, int EpId)>();
        var movieCompleteAirDateWideMatches = new List<(int AnimeId, int EpId)>();
        var specialTvEpisodeAirDateMatches = new List<(int AnimeId, int EpId)>();

        var wantRegular = ep.SeasonNumber > 0;
        var normTitle = NormalizeTitle(ep.Title);
        var scryerPartNumber = !wantRegular ? TryExtractPartNumber(normTitle) : null;
        var parsedAirDate = TryParseAirDate(ep.AirDate);

        foreach (var series in candidateSeries)
        {
            var isStandaloneNonTv = series.Type is AnimeType.OVA
                or AnimeType.Movie
                or AnimeType.TVSpecial
                or AnimeType.Web
                or AnimeType.Other
                or AnimeType.MusicVideo;

            IEnumerable<IEpisode> episodes = series is IAnidbAnime anidbAnime && anidbAnime.Episodes is not null
                ? anidbAnime.Episodes
                : series.Episodes ?? [];

            foreach (var candidate in episodes)
            {
                if (candidate is not IAnidbEpisode anidbEp)
                    continue;
                if (wantRegular && anidbEp.Type != EpisodeType.Episode)
                    continue;
                var isRegularTvEpForSpecial = !wantRegular && anidbEp.Type == EpisodeType.Episode && !isStandaloneNonTv;

                var epId = anidbEp.AnidbID;
                var animeId = anidbEp.AnidbAnimeID;
                int? airDateDiffDays = parsedAirDate is not null && anidbEp.AirDate is not null
                    ? Math.Abs(anidbEp.AirDate.Value.DayNumber - parsedAirDate.Value.DayNumber)
                    : null;
                var strictDateOk = airDateDiffDays is <= 1;
                var monthDateOk = airDateDiffDays is <= 30;
                var titleOk = !string.IsNullOrEmpty(normTitle) && EpisodeHasNormalizedTitle(anidbEp, normTitle);

                // 2a: TMDB episode ID cross-ref on the AniDB episode.
                if (ep.TmdbEpisodeId is > 0)
                {
                    var tmdbXrefs = _metadataService.GetEpisodeCrossReferences(epId, MetadataSource.TMDB);
                    if (tmdbXrefs.Any(x => x.ProviderID is { } pid && pid.TryGetNumericID<int>(out var tid) && tid == ep.TmdbEpisodeId.Value))
                    {
                        if (!HasConflictingTvdb(epId, ep.TvdbEpisodeId, scryerTvdbSeriesId))
                            tmdbMatches.Add((animeId, epId));
                    }
                }

                // 2b: TVDB episode ID cross-ref on the AniDB episode (if TVDB source is registered).
                if (ep.TvdbEpisodeId is > 0 && TryGetTvdbSource() is { } tvdbSrc)
                {
                    var tvdbXrefs = _metadataService.GetEpisodeCrossReferences(epId, tvdbSrc);
                    if (tvdbXrefs.Any(x => x.ProviderID is { } pid && pid.TryGetNumericID<int>(out var tvId) && tvId == ep.TvdbEpisodeId.Value))
                    {
                        if (!HasConflictingTmdb(epId, ep.TmdbEpisodeId, scryerTmdbSeriesId))
                            tvdbMatches.Add((animeId, epId));
                    }
                }

                var noConflicts = !HasConflictingTvdb(epId, ep.TvdbEpisodeId, scryerTvdbSeriesId)
                    && !HasConflictingTmdb(epId, ep.TmdbEpisodeId, scryerTmdbSeriesId);

                // 2c: Exact normalized title + air date match (±30 days handles BD/OVA/preview skew).
                if (monthDateOk && titleOk && noConflicts)
                    titleDateMatches.Add((animeId, epId));

                // 2d: Regular episode number + air date match (±30 days; episode number prevents sibling collision, uniqueness prevents cross-season collision).
                if (wantRegular
                    && anidbEp.EpisodeNumber == ep.EpisodeNumber
                    && monthDateOk
                    && noConflicts)
                {
                    epNumDateMatches.Add((animeId, epId));
                }

                // 2e: Single-AniDB, season 1 regular episode number corroborated by airDate or title.
                if (wantRegular
                    && allowSingleAnidbFallback
                    && ep.SeasonNumber == 1
                    && anidbEp.EpisodeNumber == ep.EpisodeNumber
                    && (monthDateOk || titleOk)
                    && noConflicts)
                {
                    singleSeasonMatches.Add((animeId, epId));
                }

                // 2f: Special / standalone OVA/Movie/TVSpecial matched by unique air date (prefer ±1 day, fall back to ±30 days when unambiguous).
                var isSpecialOrStandaloneEp = anidbEp.Type == EpisodeType.Special
                    || (isStandaloneNonTv && anidbEp.Type == EpisodeType.Episode);
                if (!wantRegular
                    && isSpecialOrStandaloneEp
                    && noConflicts)
                {
                    if (strictDateOk)
                        specialAirDateMatches.Add((animeId, epId));
                    if (monthDateOk)
                        specialAirDateWideMatches.Add((animeId, epId));

                    // Multi-part AniDB TV Specials / OVAs (e.g. Nekomonogatari Kuro: #1 "TV Special", #2..#5 "Part 1 of 4".."Part 4 of 4")
                    // share a single broadcast air date; match by extracted part number ("Tsubasa Family - Part 1" -> "Part 1 of 4").
                    if (scryerPartNumber is > 0 && EpisodeHasPartNumberTitle(anidbEp, scryerPartNumber.Value))
                    {
                        if (strictDateOk)
                            specialPartAirDateMatches.Add((animeId, epId));
                        if (monthDateOk)
                            specialPartAirDateWideMatches.Add((animeId, epId));
                    }

                    // AniDB movies often carry "Complete Movie" (#1) alongside "Part 1 of 2" (#2), "Part 2 of 2" (#3),
                    // and same-day specials sharing the theatrical release date. Prefer #1 ("Complete Movie") when
                    // special-airdate is ambiguous and the Scryer special title is not itself a split part or bonus.
                    if (series.Type == AnimeType.Movie
                        && anidbEp.Type == EpisodeType.Episode
                        && anidbEp.EpisodeNumber == 1
                        && EpisodeHasNormalizedTitle(anidbEp, "complete movie")
                        && !LooksLikeSplitPartOrBonusTitle(normTitle))
                    {
                        if (strictDateOk)
                            movieCompleteAirDateMatches.Add((animeId, epId));
                        if (monthDateOk)
                            movieCompleteAirDateWideMatches.Add((animeId, epId));
                    }
                }

                // 2g: Episode 0 / prologue listed in TVDB Season 00 but numbered as regular Episode #1 on AniDB TV series (strict ±1 day).
                if (isRegularTvEpForSpecial
                    && anidbEp.EpisodeNumber == 1
                    && strictDateOk
                    && noConflicts)
                {
                    specialTvEpisodeAirDateMatches.Add((animeId, epId));
                }
            }
        }

        return new CandidateScanResult(
            tmdbMatches,
            tvdbMatches,
            titleDateMatches,
            epNumDateMatches,
            singleSeasonMatches,
            specialAirDateMatches,
            specialPartAirDateMatches,
            movieCompleteAirDateMatches,
            specialAirDateWideMatches,
            specialPartAirDateWideMatches,
            movieCompleteAirDateWideMatches,
            specialTvEpisodeAirDateMatches);
    }

    private static ResolvedAnidbEpisode? TryPickExactIdMatch(CandidateScanResult scan, string methodPrefix)
    {
        var distinctTmdb = scan.TmdbMatches.Distinct().ToList();
        if (distinctTmdb.Count == 1)
            return new ResolvedAnidbEpisode(distinctTmdb[0].AnimeId, distinctTmdb[0].EpId, $"{methodPrefix}anidb-scan-tmdb");

        var distinctTvdb = scan.TvdbMatches.Distinct().ToList();
        if (distinctTvdb.Count == 1)
            return new ResolvedAnidbEpisode(distinctTvdb[0].AnimeId, distinctTvdb[0].EpId, $"{methodPrefix}anidb-scan-tvdb");

        return null;
    }

    private static ResolvedAnidbEpisode? TryPickCorroboratedMatch(CandidateScanResult scan, string methodPrefix)
    {
        var distinctTitleDate = scan.TitleDateMatches.Distinct().ToList();
        if (distinctTitleDate.Count == 1)
            return new ResolvedAnidbEpisode(distinctTitleDate[0].AnimeId, distinctTitleDate[0].EpId, $"{methodPrefix}title-airdate");

        var distinctEpNumDate = scan.EpNumDateMatches.Distinct().ToList();
        if (distinctEpNumDate.Count == 1)
            return new ResolvedAnidbEpisode(distinctEpNumDate[0].AnimeId, distinctEpNumDate[0].EpId, $"{methodPrefix}epnum-airdate");

        var distinctSingle = scan.SingleSeasonMatches.Distinct().ToList();
        if (distinctSingle.Count == 1)
            return new ResolvedAnidbEpisode(distinctSingle[0].AnimeId, distinctSingle[0].EpId, $"{methodPrefix}single-anidb-epnum");

        var distinctSpecialDate = scan.SpecialAirDateMatches.Distinct().ToList();
        if (distinctSpecialDate.Count == 1)
            return new ResolvedAnidbEpisode(distinctSpecialDate[0].AnimeId, distinctSpecialDate[0].EpId, $"{methodPrefix}special-airdate");

        var distinctSpecialPart = scan.SpecialPartAirDateMatches.Distinct().ToList();
        if (distinctSpecialPart.Count == 1)
            return new ResolvedAnidbEpisode(distinctSpecialPart[0].AnimeId, distinctSpecialPart[0].EpId, $"{methodPrefix}special-part-airdate");

        var distinctMovieComplete = scan.MovieCompleteAirDateMatches.Distinct().ToList();
        if (distinctMovieComplete.Count == 1)
            return new ResolvedAnidbEpisode(distinctMovieComplete[0].AnimeId, distinctMovieComplete[0].EpId, $"{methodPrefix}movie-complete-airdate");

        var distinctSpecialDateWide = scan.SpecialAirDateWideMatches.Distinct().ToList();
        if (distinctSpecialDateWide.Count == 1)
            return new ResolvedAnidbEpisode(distinctSpecialDateWide[0].AnimeId, distinctSpecialDateWide[0].EpId, $"{methodPrefix}special-airdate");

        var distinctSpecialPartWide = scan.SpecialPartAirDateWideMatches.Distinct().ToList();
        if (distinctSpecialPartWide.Count == 1)
            return new ResolvedAnidbEpisode(distinctSpecialPartWide[0].AnimeId, distinctSpecialPartWide[0].EpId, $"{methodPrefix}special-part-airdate");

        var distinctMovieCompleteWide = scan.MovieCompleteAirDateWideMatches.Distinct().ToList();
        if (distinctMovieCompleteWide.Count == 1)
            return new ResolvedAnidbEpisode(distinctMovieCompleteWide[0].AnimeId, distinctMovieCompleteWide[0].EpId, $"{methodPrefix}movie-complete-airdate");

        return null;
    }

    private static ResolvedAnidbEpisode? TryPickSpecialTvPrologueMatch(CandidateScanResult scan, string methodPrefix)
    {
        var distinctSpecialTvDate = scan.SpecialTvEpisodeAirDateMatches.Distinct().ToList();
        if (distinctSpecialTvDate.Count == 1)
            return new ResolvedAnidbEpisode(distinctSpecialTvDate[0].AnimeId, distinctSpecialTvDate[0].EpId, $"{methodPrefix}special-tv-airdate");

        return null;
    }

    private bool HasConflictingTvdb(int anidbEpisodeId, int? scryerTvdbEpisodeId, int? scryerTvdbSeriesId)
    {
        if (scryerTvdbEpisodeId is not > 0 || TryGetTvdbSource() is not { } tvdbSrc)
            return false;
        return HasConflictingProviderXref(
            _metadataService.GetEpisodeCrossReferences(anidbEpisodeId, tvdbSrc),
            scryerTvdbEpisodeId.Value,
            scryerTvdbSeriesId);
    }

    private bool HasConflictingTmdb(int anidbEpisodeId, int? scryerTmdbEpisodeId, int? scryerTmdbSeriesId)
    {
        if (scryerTmdbEpisodeId is not > 0)
            return false;
        return HasConflictingProviderXref(
            _metadataService.GetEpisodeCrossReferences(anidbEpisodeId, MetadataSource.TMDB),
            scryerTmdbEpisodeId.Value,
            scryerTmdbSeriesId);
    }

    private static bool HasConflictingProviderXref(
        IReadOnlyList<IMetadataEpisodeCrossReference> xrefs,
        int expectedEpisodeId,
        int? expectedParentSeriesId)
    {
        if (xrefs.Count == 0)
            return false;

        var relevantIds = new List<int>(xrefs.Count);
        foreach (var xref in xrefs)
        {
            // Shoko v6 can emit placeholder episode xrefs with ProviderID = 0/empty when a series is linked
            // to a provider show but individual episodes are unmapped; ignore non-positive IDs.
            if (xref.ProviderID is not { } pid || !pid.TryGetNumericID<int>(out var id) || id <= 0)
                continue;

            // Ignore xrefs belonging to a different provider show (e.g. Shoko links an OVA AniDB entry
            // to its standalone TMDB show while Scryer/TVDB groups it under the parent TV show's TMDB ID).
            if (expectedParentSeriesId is > 0
                && xref.ProviderParentID is { } parentPid
                && parentPid.TryGetNumericID<int>(out var parentId)
                && parentId > 0
                && parentId != expectedParentSeriesId.Value)
            {
                continue;
            }

            relevantIds.Add(id);
        }

        if (relevantIds.Count == 0)
            return false;

        return !relevantIds.Contains(expectedEpisodeId);
    }

    private async Task<string> FetchMissingAnidbSeriesAsync(
        IReadOnlyList<int> missingAnidbIds,
        Dictionary<int, ISeries> loadedSeries,
        ScryerSettings settings,
        CancellationToken ct)
    {
        var idsText = string.Join(",", missingAnidbIds);
        if (!settings.AutoRefreshMissingAnidb || settings.DryRun)
            return $"waiting for AniDB metadata [{idsText}] (auto-refresh disabled or dry-run)";

        var now = DateTimeOffset.UtcNow;
        var banned = false;
        var failed = false;
        var deferred = false;
        var cooldownActive = false;

        foreach (var anidbId in missingAnidbIds)
        {
            ct.ThrowIfCancellationRequested();

            Task<RefreshAttemptResult> task;
            TaskCompletionSource<RefreshAttemptResult>? ownerTcs = null;
            lock (_cooldownLock)
            {
                if (_inFlightRefreshes.TryGetValue(anidbId, out var existing))
                {
                    task = existing;
                }
                else if (_refreshCooldowns.TryGetValue(anidbId, out var nextAllowed) && nextAllowed > now)
                {
                    cooldownActive = true;
                    continue;
                }
                else
                {
                    ownerTcs = new TaskCompletionSource<RefreshAttemptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    task = ownerTcs.Task;
                    _inFlightRefreshes[anidbId] = task;
                }
            }

            if (ownerTcs is not null)
                _ = RunSingleflightRefreshAsync(anidbId, MissingAnidbRefreshMethod, ownerTcs);

            var result = await task.WaitAsync(ct);
            var seriesGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, anidbId.ToString(CultureInfo.InvariantCulture));
            var refreshedSeries = _metadataService.GetSeries(seriesGuid) ?? result.Anime;
            if (refreshedSeries is not null)
            {
                loadedSeries[anidbId] = refreshedSeries;
                continue;
            }

            if (result.HttpBanned)
                banned = true;
            else if (result.Failed)
                failed = true;
            else
                deferred = true;
        }

        var stillMissing = missingAnidbIds.Where(id => !loadedSeries.ContainsKey(id)).ToList();
        if (stillMissing.Count == 0)
            return string.Empty;

        var stillMissingText = string.Join(",", stillMissing);
        if (banned)
            return $"waiting for AniDB metadata [{stillMissingText}] (AniDB HTTP ban active)";
        if (deferred)
            return $"deferred AniDB metadata refresh for [{stillMissingText}]";
        if (failed)
            return $"failed to refresh AniDB metadata for [{stillMissingText}]";
        if (cooldownActive)
            return $"waiting for AniDB metadata [{stillMissingText}] (refresh cooldown active)";
        return $"waiting for AniDB metadata [{stillMissingText}]";
    }

    private static bool IsRecentEpisodeAirDate(DateOnly? airDate)
    {
        if (airDate is null)
            return true;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return airDate.Value >= today.AddDays(-30) && airDate.Value <= today.AddDays(7);
    }

    private static List<int> SelectStaleAiringCandidateIds(
        IReadOnlyList<int> anidbIds,
        Dictionary<int, ISeries> loadedSeries)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cutoff = today.AddDays(-30);
        var candidates = new List<int>();
        foreach (var anidbId in anidbIds)
        {
            if (!loadedSeries.TryGetValue(anidbId, out var series))
                continue;
            if (!IsOngoingOrRecentlyEnded(series, cutoff))
                continue;
            candidates.Add(anidbId);
            if (candidates.Count >= MaxStaleAiringAutoRefresh)
                break;
        }
        return candidates;
    }

    private static bool IsOngoingOrRecentlyEnded(ISeries series, DateOnly cutoff)
    {
        if (series.EndDate is not { } end)
            return true;
        var endYear = end.Year;
        var endMonth = end.Month ?? 12;
        var endDay = end.Day ?? DateTime.DaysInMonth(endYear, endMonth);
        return new DateOnly(endYear, endMonth, Math.Min(endDay, DateTime.DaysInMonth(endYear, endMonth))) >= cutoff;
    }

    private async Task<bool> RefreshStaleAiringAnidbSeriesAsync(
        IReadOnlyList<int> staleAnidbIds,
        Dictionary<int, ISeries> loadedSeries,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var refreshedAny = false;

        foreach (var anidbId in staleAnidbIds)
        {
            ct.ThrowIfCancellationRequested();

            Task<RefreshAttemptResult> task;
            TaskCompletionSource<RefreshAttemptResult>? ownerTcs = null;
            lock (_cooldownLock)
            {
                if (_inFlightRefreshes.TryGetValue(anidbId, out var existing))
                {
                    task = existing;
                }
                else if (_staleRefreshCooldowns.TryGetValue(anidbId, out var nextAllowed) && nextAllowed > now)
                {
                    continue;
                }
                else
                {
                    // Stamp cooldown upfront so concurrent/repeated attempts never spam AniDB HTTP.
                    _staleRefreshCooldowns[anidbId] = now.Add(StaleRefreshCooldown);
                    ownerTcs = new TaskCompletionSource<RefreshAttemptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    task = ownerTcs.Task;
                    _inFlightRefreshes[anidbId] = task;
                }
            }

            if (ownerTcs is not null)
                _ = RunSingleflightRefreshAsync(anidbId, StaleAiringAnidbRefreshMethod, ownerTcs);

            var result = await task.WaitAsync(ct);
            var seriesGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, anidbId.ToString(CultureInfo.InvariantCulture));
            var refreshedSeries = _metadataService.GetSeries(seriesGuid) ?? result.Anime;
            if (refreshedSeries is not null)
            {
                loadedSeries[anidbId] = refreshedSeries;
                refreshedAny = true;
            }
        }

        return refreshedAny;
    }

    private async Task RunSingleflightRefreshAsync(
        int anidbId,
        AnidbRefreshMethod refreshMethod,
        TaskCompletionSource<RefreshAttemptResult> tcs)
    {
        RefreshAttemptResult result;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            _logger.LogInformation("Fetching AniDB metadata for anime {AnidbId} via IAnidbService ({Method})...", anidbId, refreshMethod);
            var anime = await _anidbService.RefreshAnimeByID(anidbId, refreshMethod, cts.Token);
            if (anime is not null)
            {
                _logger.LogInformation("Fetched AniDB metadata for anime {AnidbId} ({Title}).", anidbId, anime.Title);
                result = new RefreshAttemptResult(anime, HttpBanned: false, Failed: false);
            }
            else
            {
                lock (_cooldownLock)
                    _refreshCooldowns[anidbId] = DateTimeOffset.UtcNow.AddHours(1);
                _logger.LogWarning("AniDB metadata refresh for anime {AnidbId} returned null (deferred or unavailable; 1h cooldown).", anidbId);
                result = new RefreshAttemptResult(null, HttpBanned: false, Failed: false);
            }
        }
        catch (AnidbHttpBannedException ex)
        {
            _logger.LogWarning(ex, "AniDB HTTP ban prevented refreshing metadata for anime {AnidbId}.", anidbId);
            result = new RefreshAttemptResult(null, HttpBanned: true, Failed: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh AniDB metadata for anime {AnidbId}.", anidbId);
            result = new RefreshAttemptResult(null, HttpBanned: false, Failed: true);
        }
        finally
        {
            lock (_cooldownLock)
                _inFlightRefreshes.TryRemove(anidbId, out _);
        }

        tcs.TrySetResult(result);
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
        var lowered = title.Trim().ToLowerInvariant().Replace("&", " and ");
        var cleaned = NonAlphaNumRegex().Replace(lowered, " ");
        return MultiSpaceRegex().Replace(cleaned, " ").Trim();
    }

    private static int? TryExtractPartNumber(string normTitle)
    {
        if (string.IsNullOrEmpty(normTitle))
            return null;
        var m = PartNumberRegex().Match(normTitle);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : null;
    }

    private static bool EpisodeHasPartNumberTitle(IEpisode ep, int expectedPart)
    {
        static bool Matches(string? raw, int part)
        {
            var norm = NormalizeTitle(raw);
            if (string.IsNullOrEmpty(norm))
                return false;
            var m = AnidbPartTitleRegex().Match(norm);
            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n == part;
        }

        if (Matches(ep.Title, expectedPart) || Matches(ep.DefaultTitle?.Value, expectedPart))
            return true;
        foreach (var t in ep.Titles)
        {
            if (Matches(t.Value, expectedPart))
                return true;
        }
        return false;
    }

    private static bool LooksLikeSplitPartOrBonusTitle(string normTitle)
    {
        if (string.IsNullOrEmpty(normTitle))
            return false;
        return normTitle.Contains("part 1 of", StringComparison.Ordinal)
            || normTitle.Contains("part 2 of", StringComparison.Ordinal)
            || normTitle.Contains("part 3 of", StringComparison.Ordinal)
            || normTitle.Contains("making of", StringComparison.Ordinal)
            || normTitle.Contains("omitted scene", StringComparison.Ordinal)
            || normTitle.Contains("trailer", StringComparison.Ordinal);
    }

    private static DateOnly? TryParseAirDate(string? value)
        => !string.IsNullOrWhiteSpace(value) && DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled)]
    private static partial Regex NonAlphaNumRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\bpart\s+(\d+)\b", RegexOptions.Compiled)]
    private static partial Regex PartNumberRegex();

    [GeneratedRegex(@"^part\s+(\d+)(?:\s+of\s+\d+)?$", RegexOptions.Compiled)]
    private static partial Regex AnidbPartTitleRegex();
}
