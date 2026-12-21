using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.Anidb;
using Shoko.Abstractions.Metadata.Anidb.Enums;
using Shoko.Abstractions.Metadata.Anidb.Services;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Video.Enums;
using Xunit;

namespace Shoko.Plugin.Scryer.Tests;

public sealed class ScryerPluginTests
{
    [Fact]
    public void PathTranslationAndTvdbExtractionWork()
    {
        var scryerPath = ScryerGraphQlClient.TranslatePath(
            "/mount/disk/media/anime/The Apothecary Diaries (2023) [tvdbid-431162]/Season 02/ep01.mkv",
            "/mount/disk/media/anime",
            "/mnt/disk/media/anime");

        Assert.Equal("/mnt/disk/media/anime/The Apothecary Diaries (2023) [tvdbid-431162]/Season 02/ep01.mkv", scryerPath);

        var dir = ScryerGraphQlClient.ExtractSeriesDir(scryerPath!, "/mnt/disk/media/anime");
        Assert.Equal("The Apothecary Diaries (2023) [tvdbid-431162]", dir);
        Assert.Equal("431162", ScryerGraphQlClient.ExtractTvdbId(dir!));
        Assert.Equal("The Apothecary Diaries", ScryerGraphQlClient.CleanSeriesSearchQuery(dir!));
    }

    [Fact]
    public async Task Tier1ResolvesViaTmdbEpisodeCrossReferenceAndCorroboratesAnidbSet()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        var tmdbGuid = new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "5892111");
        var xref = new Mock<IMetadataEpisodeCrossReference>();
        xref.SetupGet(x => x.AnidbAnimeID).Returns(18562);
        xref.SetupGet(x => x.AnidbEpisodeID).Returns(290118);

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(tmdbGuid))
            .Returns([xref.Object]);
        meta.Setup(m => m.GetEpisodeCrossReferences(290118, It.IsAny<MetadataSource?>()))
            .Returns([]);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            TitleId: "t1",
            TitleName: "The Apothecary Diaries",
            Year: 2023,
            MediaFileId: "mf1",
            FilePath: "/mnt/disk/media/anime/The Apothecary Diaries (2023) [tvdbid-431162]/Season 02/ep01.mkv",
            SizeBytes: 123456,
            QualityLabel: "1080p",
            SourceType: "WEB-DL",
            ReleaseGroup: "Kitsune",
            AnidbIds: [17870, 18562, 19444],
            TvdbSeriesId: "431162",
            TmdbSeriesId: 220542,
            Episodes: [new ScryerEpisodeMatch("e1", 2, 1, 25, "Maomao and Maomao", "2025-01-10", 5892111, 10400908)]
        );

        var outcome = await resolver.ResolveAsync(file, new ScryerSettings(), CancellationToken.None);

        Assert.False(outcome.WaitingForMetadataRefresh);
        Assert.Single(outcome.Matches);
        Assert.Equal(18562, outcome.Matches[0].AnidbAnimeId);
        Assert.Equal(290118, outcome.Matches[0].AnidbEpisodeId);
        Assert.Equal("tmdb-xref", outcome.Matches[0].Method);
    }

    [Fact]
    public async Task Tier1RejectsAnidbAnimeOutsideScryerSet()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        var tmdbGuid = new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "5892111");
        var xref = new Mock<IMetadataEpisodeCrossReference>();
        xref.SetupGet(x => x.AnidbAnimeID).Returns(99999);
        xref.SetupGet(x => x.AnidbEpisodeID).Returns(290118);

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(tmdbGuid)).Returns([xref.Object]);
        meta.Setup(m => m.GetSeries(It.IsAny<MetadataGuid>())).Returns((ISeries?)null);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            "t1", "Show", 2025, "mf1", "/mnt/disk/media/anime/Show/Season 02/e01.mkv", 100, "1080p", "WEB-DL", "Grp",
            [18562], "431162", 220542,
            [new ScryerEpisodeMatch("e1", 2, 1, 25, "Title", "2025-01-10", 5892111, 10400908)]);

        var outcome = await resolver.ResolveAsync(file, new ScryerSettings { AutoRefreshMissingAnidb = false }, CancellationToken.None);

        Assert.Empty(outcome.Matches);
        Assert.True(outcome.WaitingForMetadataRefresh);
    }

    [Fact]
    public async Task Tier2FetchesMissingAnidbInlineAndResolvesImmediately()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        var anidbEp = new Mock<IAnidbEpisode>();
        anidbEp.SetupGet(e => e.AnidbAnimeID).Returns(9663);
        anidbEp.SetupGet(e => e.AnidbID).Returns(152301);
        anidbEp.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        anidbEp.SetupGet(e => e.EpisodeNumber).Returns(1);
        anidbEp.SetupGet(e => e.Title).Returns("Every Dog Has His Day");
        anidbEp.SetupGet(e => e.Titles).Returns([]);
        anidbEp.SetupGet(e => e.AirDate).Returns(new DateOnly(2013, 7, 2));

        var fetchedAnime = new Mock<IAnidbAnime>();
        fetchedAnime.SetupGet(a => a.Title).Returns("Inu to Hasami wa Tsukaiyou");
        fetchedAnime.SetupGet(a => a.Episodes).Returns([anidbEp.Object]);
        fetchedAnime.As<ISeries>().SetupGet(s => s.Episodes).Returns([anidbEp.Object]);

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);
        meta.Setup(m => m.GetSeries(It.IsAny<MetadataGuid>())).Returns((ISeries?)null);
        anidb.Setup(a => a.RefreshAnimeByID(
                9663,
                AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(fetchedAnime.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            "t1", "Dog & Scissors", 2013, "mf1", "/mnt/disk/media/anime/Dog & Scissors (2013) [tvdbid-270057]/Season 01/e01.mkv", 100, "720p", "BluRay", "YamiSora",
            [9663], "270057", 60871,
            [new ScryerEpisodeMatch("e1", 1, 1, 1, "Every Dog Has His Day", "2013-07-02", null, null)]);

        var outcome = await resolver.ResolveAsync(file, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);

        Assert.False(outcome.WaitingForMetadataRefresh);
        Assert.Single(outcome.Matches);
        Assert.Equal(9663, outcome.Matches[0].AnidbAnimeId);
        Assert.Equal(152301, outcome.Matches[0].AnidbEpisodeId);
        anidb.Verify(a => a.RefreshAnimeByID(
            9663,
            AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Tier2AppliesCooldownWhenAnidbRefreshReturnsNullAndRetriesWhenExceptionThrown()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetSeries(It.IsAny<MetadataGuid>())).Returns((ISeries?)null);
        var callCount = 0;
        anidb.Setup(a => a.RefreshAnimeByID(
                19823,
                AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote,
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                if (callCount == 1)
                    return Task.FromException<IAnidbAnime?>(new InvalidOperationException("transient error"));
                return Task.FromResult<IAnidbAnime?>(null);
            });

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            "t1", "Firefly Wedding", 2026, "mf1", "/mnt/disk/media/anime/Firefly/Season 01/e01.mkv", 100, "1080p", "WEB-DL", "Kitsune",
            [19823], "472641", 320909,
            [new ScryerEpisodeMatch("e1", 1, 1, 1, "An Unwanted Repayment", "2026-10-09", 7195592, 11556112)]);

        var first = await resolver.ResolveAsync(file, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);
        var second = await resolver.ResolveAsync(file, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);
        var third = await resolver.ResolveAsync(file, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);

        Assert.True(first.WaitingForMetadataRefresh);
        Assert.Contains("failed to refresh", first.HoldReason);
        Assert.True(second.WaitingForMetadataRefresh);
        Assert.Contains("deferred AniDB metadata refresh", second.HoldReason);
        Assert.True(third.WaitingForMetadataRefresh);
        Assert.Contains("refresh cooldown active", third.HoldReason);
        anidb.Verify(a => a.RefreshAnimeByID(
            19823,
            AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote,
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Tier2ResolvesViaTitleAndAirDateWhenXrefsEmpty()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        var anidbEp = new Mock<IAnidbEpisode>();
        anidbEp.SetupGet(e => e.AnidbAnimeID).Returns(19823);
        anidbEp.SetupGet(e => e.AnidbID).Returns(317424);
        anidbEp.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        anidbEp.SetupGet(e => e.EpisodeNumber).Returns(1);
        anidbEp.SetupGet(e => e.Title).Returns("An Unwanted Repayment");
        anidbEp.SetupGet(e => e.Titles).Returns([]);
        anidbEp.SetupGet(e => e.AirDate).Returns(new DateOnly(2026, 10, 9));

        var series = new Mock<ISeries>();
        series.SetupGet(s => s.Episodes).Returns([anidbEp.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "19823")))
            .Returns(series.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            "t1", "Firefly Wedding", 2026, "mf1", "/mnt/disk/media/anime/Firefly/Season 01/e01.mkv", 100, "1080p", "WEB-DL", "Kitsune",
            [19823], "472641", 320909,
            [new ScryerEpisodeMatch("e1", 1, 1, 1, "An Unwanted Repayment", "2026-10-09", null, null)]);

        var outcome = await resolver.ResolveAsync(file, new ScryerSettings(), CancellationToken.None);

        Assert.Single(outcome.Matches);
        Assert.Equal(317424, outcome.Matches[0].AnidbEpisodeId);
        Assert.Equal("title-airdate", outcome.Matches[0].Method);
    }

    [Fact]
    public void BuildCrossReferencesSplitsMultiEpisodePercentages()
    {
        var refs = ScryerReleaseProvider.BuildCrossReferences([
            new ResolvedAnidbEpisode(100, 1001, "tmdb-xref"),
            new ResolvedAnidbEpisode(100, 1002, "tmdb-xref"),
        ]);

        Assert.Equal(2, refs.Count);
        Assert.Equal(0, refs[0].PercentageStart);
        Assert.Equal(50, refs[0].PercentageEnd);
        Assert.Equal(50, refs[1].PercentageStart);
        Assert.Equal(100, refs[1].PercentageEnd);
        Assert.Equal("anidb://episode/1001", refs[0].IDs[0].ToString());
        Assert.Equal("anidb://series/100", refs[0].IDs[1].ToString());
        Assert.Equal(ReleaseSource.BluRay, ScryerReleaseProvider.MapReleaseSource("BluRay", "1080p"));
        Assert.Equal(ReleaseSource.Web, ScryerReleaseProvider.MapReleaseSource("WEB-DL", "1080p"));
    }
}
