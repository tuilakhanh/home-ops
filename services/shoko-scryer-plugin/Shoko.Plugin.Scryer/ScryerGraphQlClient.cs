using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Scryer;

public sealed record ScryerMatchedFile(
    string TitleId,
    string TitleName,
    int? Year,
    string MediaFileId,
    string FilePath,
    long SizeBytes,
    string? QualityLabel,
    string? SourceType,
    string? ReleaseGroup,
    IReadOnlyList<int> AnidbIds,
    string? TvdbSeriesId,
    int? TmdbSeriesId,
    IReadOnlyList<ScryerEpisodeMatch> Episodes
);

public sealed record ScryerEpisodeMatch(
    string EpisodeId,
    int SeasonNumber,
    int EpisodeNumber,
    int? AbsoluteNumber,
    string? Title,
    string? AirDate,
    int? TmdbEpisodeId,
    int? TvdbEpisodeId
);

public sealed class ScryerUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed partial class ScryerGraphQlClient
{
    private readonly HttpClient _http = new();
    private readonly ILogger<ScryerGraphQlClient> _logger;
    private readonly ConcurrentDictionary<string, CachedEntry<JsonElement>> _titleCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedEntry<Dictionary<(int Season, int Episode), MetadataEpisode>>> _metaCache = new(StringComparer.Ordinal);

    private sealed record CachedEntry<T>(T Value, DateTimeOffset ExpiresAt);
    private sealed record MetadataEpisode(int? TmdbId, int? TvdbId, string? Name, string? Aired);

    private const string TitlesByExternalIdsQuery = """
        query TitlesByExternalIds($source: String!, $values: [String!]!) {
          titlesByExternalIds(source: $source, values: $values) {
            id
            name
            facet
          }
        }
        """;

    private const string TitlesSearchQuery = """
        query Titles($query: String!) {
          titles(facet: ANIME, query: $query, limit: 15) {
            items {
              id
              name
              facet
            }
          }
        }
        """;

    private const string TitleDetailQuery = """
        query TitleDetail($id: ID!) {
          title(id: $id) {
            id
            name
            year
            facet
            externalIds { source kind value }
            mediaFiles {
              id
              episodeId
              filePath
              sizeBytes
              qualityLabel
              sourceType
              releaseGroup
            }
            collections {
              collectionType
              collectionIndex
              episodes {
                id
                seasonNumber
                episodeNumber
                absoluteNumber
                title
                airDate
                mediaFiles { id filePath sizeBytes }
              }
            }
          }
        }
        """;

    private const string MetadataSeriesQuery = """
        query MetadataSeries($tvdbId: String!) {
          metadataSeries(input: { tvdbId: $tvdbId, includeEpisodes: true }) {
            tvdbId
            tmdbId
            episodes {
              tvdbId
              tmdbId
              seasonNumber
              episodeNumber
              name
              aired
            }
          }
        }
        """;

    public ScryerGraphQlClient(ILogger<ScryerGraphQlClient> logger)
    {
        _logger = logger;
    }

    public static string? TranslatePath(string shokoPath, string shokoRoot, string scryerRoot)
    {
        var normPath = shokoPath.Replace('\\', '/');
        var normShoko = shokoRoot.Replace('\\', '/').TrimEnd('/');
        var normScryer = scryerRoot.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(normShoko) || string.IsNullOrEmpty(normScryer))
            return null;
        if (!normPath.StartsWith(normShoko + "/", StringComparison.Ordinal))
            return null;
        return normScryer + normPath[normShoko.Length..];
    }

    public static string? ExtractSeriesDir(string scryerPath, string scryerRoot)
    {
        var normPath = scryerPath.Replace('\\', '/');
        var normRoot = scryerRoot.Replace('\\', '/').TrimEnd('/') + "/";
        if (!normPath.StartsWith(normRoot, StringComparison.Ordinal))
            return null;
        var remainder = normPath[normRoot.Length..];
        var slash = remainder.IndexOf('/');
        return slash > 0 ? remainder[..slash] : null;
    }

    public static string? ExtractTvdbId(string seriesDir)
    {
        var match = TvdbTagRegex().Match(seriesDir);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string CleanSeriesSearchQuery(string seriesDir)
    {
        var cleaned = BracketOrYearRegex().Replace(seriesDir, " ");
        cleaned = MultiSpaceRegex().Replace(cleaned, " ").Trim();
        return cleaned.Length > 100 ? cleaned[..100].Trim() : cleaned;
    }

    public async Task<ScryerMatchedFile?> LookupByShokoPathAsync(
        ScryerSettings settings,
        string shokoPath,
        long fileSize,
        CancellationToken ct)
    {
        var scryerPath = TranslatePath(shokoPath, settings.ShokoRootPath, settings.ScryerRootPath);
        if (scryerPath is null)
            return null;

        var seriesDir = ExtractSeriesDir(scryerPath, settings.ScryerRootPath);
        if (string.IsNullOrWhiteSpace(seriesDir))
            return null;

        var candidateTitleIds = new List<string>();
        var tvdbHint = ExtractTvdbId(seriesDir);
        if (tvdbHint is not null)
        {
            var byExt = await QueryAsync(settings, TitlesByExternalIdsQuery, new { source = "tvdb", values = new[] { tvdbHint } }, ct);
            if (byExt.TryGetProperty("titlesByExternalIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (string.Equals(GetString(item, "facet"), "ANIME", StringComparison.OrdinalIgnoreCase)
                        && GetString(item, "id") is { Length: > 0 } id)
                    {
                        candidateTitleIds.Add(id);
                    }
                }
            }
        }

        if (candidateTitleIds.Count == 0)
        {
            var q = CleanSeriesSearchQuery(seriesDir);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var found = await QueryAsync(settings, TitlesSearchQuery, new { query = q }, ct);
                if (found.TryGetProperty("titles", out var titlesObj)
                    && titlesObj.TryGetProperty("items", out var items)
                    && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        if (GetString(item, "id") is { Length: > 0 } id && !candidateTitleIds.Contains(id))
                            candidateTitleIds.Add(id);
                    }
                }
            }
        }

        foreach (var titleId in candidateTitleIds)
        {
            var titleEl = await GetTitleDetailAsync(settings, titleId, forceRefresh: false, ct);
            var match = TryMatchFile(titleEl, scryerPath, fileSize);
            if (match is null)
            {
                // Cache miss for a freshly imported episode? Refresh once if entry was cached.
                titleEl = await GetTitleDetailAsync(settings, titleId, forceRefresh: true, ct);
                match = TryMatchFile(titleEl, scryerPath, fileSize);
            }

            if (match is not null)
            {
                return await EnrichWithMetadataSeriesAsync(settings, match, ct);
            }
        }

        _logger.LogDebug("Scryer has no matching anime mediaFile for path {ScryerPath} (size={Size})", scryerPath, fileSize);
        return null;
    }

    private async Task<JsonElement> GetTitleDetailAsync(ScryerSettings settings, string titleId, bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _titleCache.TryGetValue(titleId, out var cached) && cached.ExpiresAt > now)
            return cached.Value;

        var data = await QueryAsync(settings, TitleDetailQuery, new { id = titleId }, ct);
        if (!data.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.Object)
            return default;

        var cloned = titleEl.Clone();
        _titleCache[titleId] = new CachedEntry<JsonElement>(cloned, now.AddSeconds(60));
        return cloned;
    }

    private static ScryerMatchedFile? TryMatchFile(JsonElement titleEl, string scryerPath, long fileSize)
    {
        if (titleEl.ValueKind != JsonValueKind.Object)
            return null;

        if (!titleEl.TryGetProperty("mediaFiles", out var mfArr) || mfArr.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement matchedMf = default;
        var found = false;
        foreach (var mf in mfArr.EnumerateArray())
        {
            var fp = GetString(mf, "filePath");
            var sz = GetInt64(mf, "sizeBytes");
            if (string.Equals(fp, scryerPath, StringComparison.Ordinal) && sz == fileSize)
            {
                matchedMf = mf;
                found = true;
                break;
            }
        }

        if (!found)
            return null;

        var mfId = GetString(matchedMf, "id") ?? string.Empty;
        var anidbIds = new List<int>();
        string? tvdbSeriesId = null;
        int? tmdbSeriesId = null;

        if (titleEl.TryGetProperty("externalIds", out var extArr) && extArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ext in extArr.EnumerateArray())
            {
                var src = GetString(ext, "source");
                var val = GetString(ext, "value");
                if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(val))
                    continue;
                if (src.Equals("anidb", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out var aid) && aid > 0 && !anidbIds.Contains(aid))
                    anidbIds.Add(aid);
                else if (src.Equals("tvdb", StringComparison.OrdinalIgnoreCase) && tvdbSeriesId is null)
                    tvdbSeriesId = val;
                else if (src.Equals("tmdb", StringComparison.OrdinalIgnoreCase) && tmdbSeriesId is null && int.TryParse(val, out var tid) && tid > 0)
                    tmdbSeriesId = tid;
            }
        }

        var episodes = new List<ScryerEpisodeMatch>();
        if (titleEl.TryGetProperty("collections", out var cols) && cols.ValueKind == JsonValueKind.Array)
        {
            foreach (var col in cols.EnumerateArray())
            {
                if (!col.TryGetProperty("episodes", out var eps) || eps.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var ep in eps.EnumerateArray())
                {
                    if (!ep.TryGetProperty("mediaFiles", out var epMfs) || epMfs.ValueKind != JsonValueKind.Array)
                        continue;
                    var linked = false;
                    foreach (var em in epMfs.EnumerateArray())
                    {
                        if (string.Equals(GetString(em, "id"), mfId, StringComparison.Ordinal))
                        {
                            linked = true;
                            break;
                        }
                    }

                    if (!linked)
                        continue;

                    var sNum = ParseInt(GetString(ep, "seasonNumber"));
                    var eNum = ParseInt(GetString(ep, "episodeNumber"));
                    if (sNum is null || eNum is null)
                        continue;

                    episodes.Add(new ScryerEpisodeMatch(
                        EpisodeId: GetString(ep, "id") ?? string.Empty,
                        SeasonNumber: sNum.Value,
                        EpisodeNumber: eNum.Value,
                        AbsoluteNumber: ParseInt(GetString(ep, "absoluteNumber")),
                        Title: GetString(ep, "title"),
                        AirDate: GetString(ep, "airDate"),
                        TmdbEpisodeId: null,
                        TvdbEpisodeId: null
                    ));
                }
            }
        }

        if (episodes.Count == 0)
            return null;

        episodes.Sort((a, b) => a.SeasonNumber != b.SeasonNumber
            ? a.SeasonNumber.CompareTo(b.SeasonNumber)
            : a.EpisodeNumber.CompareTo(b.EpisodeNumber));

        return new ScryerMatchedFile(
            TitleId: GetString(titleEl, "id") ?? string.Empty,
            TitleName: GetString(titleEl, "name") ?? string.Empty,
            Year: GetInt32(titleEl, "year"),
            MediaFileId: mfId,
            FilePath: scryerPath,
            SizeBytes: fileSize,
            QualityLabel: GetString(matchedMf, "qualityLabel"),
            SourceType: GetString(matchedMf, "sourceType"),
            ReleaseGroup: GetString(matchedMf, "releaseGroup"),
            AnidbIds: anidbIds,
            TvdbSeriesId: tvdbSeriesId,
            TmdbSeriesId: tmdbSeriesId,
            Episodes: episodes
        );
    }

    private async Task<ScryerMatchedFile> EnrichWithMetadataSeriesAsync(
        ScryerSettings settings,
        ScryerMatchedFile match,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(match.TvdbSeriesId))
            return match;

        Dictionary<(int Season, int Episode), MetadataEpisode>? lookup;
        var now = DateTimeOffset.UtcNow;
        if (_metaCache.TryGetValue(match.TvdbSeriesId, out var cached) && cached.ExpiresAt > now)
        {
            lookup = cached.Value;
        }
        else
        {
            try
            {
                var data = await QueryAsync(settings, MetadataSeriesQuery, new { tvdbId = match.TvdbSeriesId }, ct);
                lookup = new Dictionary<(int, int), MetadataEpisode>();
                if (data.TryGetProperty("metadataSeries", out var ms)
                    && ms.ValueKind == JsonValueKind.Object
                    && ms.TryGetProperty("episodes", out var eps)
                    && eps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ep in eps.EnumerateArray())
                    {
                        var s = GetInt32(ep, "seasonNumber");
                        var e = GetInt32(ep, "episodeNumber");
                        if (s is null || e is null)
                            continue;
                        lookup[(s.Value, e.Value)] = new MetadataEpisode(
                            TmdbId: GetInt32(ep, "tmdbId"),
                            TvdbId: ParseInt(GetString(ep, "tvdbId")),
                            Name: GetString(ep, "name"),
                            Aired: GetString(ep, "aired")
                        );
                    }
                }

                _metaCache[match.TvdbSeriesId] = new CachedEntry<Dictionary<(int, int), MetadataEpisode>>(lookup, now.AddMinutes(10));
            }
            catch (ScryerUnavailableException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scryer metadataSeries enrichment failed for tvdb={TvdbId}; continuing with base episode fields", match.TvdbSeriesId);
                return match;
            }
        }

        var enriched = new List<ScryerEpisodeMatch>(match.Episodes.Count);
        foreach (var ep in match.Episodes)
        {
            if (lookup.TryGetValue((ep.SeasonNumber, ep.EpisodeNumber), out var meta))
            {
                enriched.Add(ep with
                {
                    TmdbEpisodeId = meta.TmdbId ?? ep.TmdbEpisodeId,
                    TvdbEpisodeId = meta.TvdbId ?? ep.TvdbEpisodeId,
                    Title = string.IsNullOrWhiteSpace(ep.Title) ? meta.Name : ep.Title,
                    AirDate = string.IsNullOrWhiteSpace(ep.AirDate) ? meta.Aired : ep.AirDate,
                });
            }
            else
            {
                enriched.Add(ep);
            }
        }

        return match with { Episodes = enriched };
    }

    private async Task<JsonElement> QueryAsync(ScryerSettings settings, string query, object variables, CancellationToken ct)
    {
        var baseUrl = settings.ScryerUrl.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/graphql", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/graphql";

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ScryerApiKey.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var body = JsonSerializer.Serialize(new { query, variables });
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 5, 120)));

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, cts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ScryerUnavailableException("Timed out contacting Scryer GraphQL API.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ScryerUnavailableException($"Scryer GraphQL API unreachable: {ex.Message}", ex);
        }

        using (resp)
        {
            if ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429)
                throw new ScryerUnavailableException($"Scryer returned transient HTTP {(int)resp.StatusCode}.");
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Scryer returned HTTP {(int)resp.StatusCode}.");

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
            {
                var firstMsg = errs[0].TryGetProperty("message", out var m) ? m.GetString() : "GraphQL error";
                throw new InvalidOperationException($"Scryer GraphQL error: {firstMsg}");
            }

            return doc.RootElement.TryGetProperty("data", out var data) ? data.Clone() : default;
        }
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt32(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static long? GetInt64(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static int? ParseInt(string? text)
        => int.TryParse(text?.Trim(), out var n) ? n : null;

    [GeneratedRegex(@"\[tvdb(?:id)?-(\d+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex TvdbTagRegex();

    [GeneratedRegex(@"\s*(?:\[[^\]]*\]|\(\d{4}\))", RegexOptions.Compiled)]
    private static partial Regex BracketOrYearRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();
}
