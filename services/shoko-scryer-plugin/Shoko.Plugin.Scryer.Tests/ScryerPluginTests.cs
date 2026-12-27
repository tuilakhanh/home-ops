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
    public async Task Tier2ResolvesStandaloneOvaSpecialAndMultiAnidbEpNumByAirDate()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        var tvEp4 = new Mock<IAnidbEpisode>();
        tvEp4.SetupGet(e => e.AnidbAnimeID).Returns(8229);
        tvEp4.SetupGet(e => e.AnidbID).Returns(131601);
        tvEp4.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        tvEp4.SetupGet(e => e.EpisodeNumber).Returns(4);
        tvEp4.SetupGet(e => e.Title).Returns("The Seraphim Yet Unsung");
        tvEp4.SetupGet(e => e.Titles).Returns([]);
        tvEp4.SetupGet(e => e.AirDate).Returns(new DateOnly(2011, 7, 30));

        var tvSeries = new Mock<IAnidbAnime>();
        tvSeries.SetupGet(s => s.Type).Returns(AnimeType.TV);
        tvSeries.SetupGet(s => s.Episodes).Returns([tvEp4.Object]);
        tvSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        tvSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([tvEp4.Object]);

        var ovaEp1 = new Mock<IAnidbEpisode>();
        ovaEp1.SetupGet(e => e.AnidbAnimeID).Returns(8481);
        ovaEp1.SetupGet(e => e.AnidbID).Returns(135221);
        ovaEp1.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ovaEp1.SetupGet(e => e.EpisodeNumber).Returns(1);
        ovaEp1.SetupGet(e => e.Title).Returns("OVA");
        ovaEp1.SetupGet(e => e.Titles).Returns([]);
        ovaEp1.SetupGet(e => e.AirDate).Returns(new DateOnly(2011, 12, 5));

        var ovaSeries = new Mock<IAnidbAnime>();
        ovaSeries.SetupGet(s => s.Type).Returns(AnimeType.OVA);
        ovaSeries.SetupGet(s => s.Episodes).Returns([ovaEp1.Object]);
        ovaSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.OVA);
        ovaSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([ovaEp1.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "8229")))
            .Returns(tvSeries.Object);
        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "8481")))
            .Returns(ovaSeries.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        var s01e04 = new ScryerMatchedFile(
            "t1", "A Dark Rabbit Has Seven Lives", 2011, "mf4", "/mnt/disk/media/anime/Dark/Season 01/e04.mkv", 100, "720p", "BluRay", "YamiSora",
            [8229, 8481], "249874", 45203,
            [new ScryerEpisodeMatch("e4", 1, 4, 4, "The Tenma Yet Unsung", "2011-07-30", null, null)]);

        var s00e01 = new ScryerMatchedFile(
            "t1", "A Dark Rabbit Has Seven Lives", 2011, "mf0", "/mnt/disk/media/anime/Dark/Specials/s00e01.mkv", 100, "480p", "DVD", "YamiSora",
            [8229, 8481], "249874", 45203,
            [new ScryerEpisodeMatch("e0", 0, 1, 13, "[OVA] [Episode 13] Mind Transfer on the School Attendance Day", "2011-12-05", null, null)]);

        var r4 = await resolver.ResolveAsync(s01e04, new ScryerSettings(), CancellationToken.None);
        var r0 = await resolver.ResolveAsync(s00e01, new ScryerSettings(), CancellationToken.None);

        Assert.Single(r4.Matches);
        Assert.Equal(8229, r4.Matches[0].AnidbAnimeId);
        Assert.Equal(131601, r4.Matches[0].AnidbEpisodeId);
        Assert.Equal("epnum-airdate", r4.Matches[0].Method);

        Assert.Single(r0.Matches);
        Assert.Equal(8481, r0.Matches[0].AnidbAnimeId);
        Assert.Equal(135221, r0.Matches[0].AnidbEpisodeId);
        Assert.Equal("special-airdate", r0.Matches[0].Method);
    }

    [Fact]
    public async Task Tier2FallsBackToRelatedAnidbMovieSeriesForTvdbSpecial()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        var movieEp3 = new Mock<IAnidbEpisode>();
        movieEp3.SetupGet(e => e.AnidbAnimeID).Returns(17466);
        movieEp3.SetupGet(e => e.AnidbID).Returns(284865);
        movieEp3.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        movieEp3.SetupGet(e => e.EpisodeNumber).Returns(3);
        movieEp3.SetupGet(e => e.Title).Returns("The Curse of the Serpent");
        movieEp3.SetupGet(e => e.Titles).Returns([]);
        movieEp3.SetupGet(e => e.AirDate).Returns(new DateOnly(2026, 5, 29));

        var creditEp = new Mock<IAnidbEpisode>();
        creditEp.SetupGet(e => e.AnidbAnimeID).Returns(17466);
        creditEp.SetupGet(e => e.AnidbID).Returns(317066);
        creditEp.SetupGet(e => e.Type).Returns(EpisodeType.Credits);
        creditEp.SetupGet(e => e.EpisodeNumber).Returns(3);
        creditEp.SetupGet(e => e.Title).Returns("Opening 1c");
        creditEp.SetupGet(e => e.Titles).Returns([]);
        creditEp.SetupGet(e => e.AirDate).Returns(new DateOnly(2026, 5, 29));

        var movieSeries = new Mock<IAnidbAnime>();
        movieSeries.SetupGet(s => s.Type).Returns(AnimeType.Movie);
        movieSeries.SetupGet(s => s.Episodes).Returns([movieEp3.Object, creditEp.Object]);
        movieSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.Movie);
        movieSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([movieEp3.Object, creditEp.Object]);

        var movieGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "17466");
        var relation = new Mock<IRelatedMetadata<ISeries, ISeries>>();
        relation.SetupGet(r => r.Source).Returns(MetadataSource.AniDB);
        relation.SetupGet(r => r.RelatedID).Returns(movieGuid);
        relation.SetupGet(r => r.RelationType).Returns(RelationType.Other);

        var crossoverEp = new Mock<IAnidbEpisode>();
        crossoverEp.SetupGet(e => e.AnidbAnimeID).Returns(99999);
        crossoverEp.SetupGet(e => e.AnidbID).Returns(999991);
        crossoverEp.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        crossoverEp.SetupGet(e => e.EpisodeNumber).Returns(1);
        crossoverEp.SetupGet(e => e.AirDate).Returns(new DateOnly(2026, 5, 29));
        crossoverEp.SetupGet(e => e.Titles).Returns([]);

        var crossoverSeries = new Mock<IAnidbAnime>();
        crossoverSeries.SetupGet(s => s.Type).Returns(AnimeType.Movie);
        crossoverSeries.SetupGet(s => s.Episodes).Returns([crossoverEp.Object]);
        crossoverSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.Movie);
        crossoverSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([crossoverEp.Object]);

        var crossoverGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "99999");
        var crossoverRel = new Mock<IRelatedMetadata<ISeries, ISeries>>();
        crossoverRel.SetupGet(r => r.Source).Returns(MetadataSource.AniDB);
        crossoverRel.SetupGet(r => r.RelatedID).Returns(crossoverGuid);
        crossoverRel.SetupGet(r => r.RelationType).Returns(RelationType.SharedCharacters);

        var tvSeries = new Mock<IAnidbAnime>();
        tvSeries.SetupGet(s => s.Type).Returns(AnimeType.TV);
        tvSeries.SetupGet(s => s.Episodes).Returns([]);
        tvSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        tvSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([]);
        tvSeries.As<ISeries>().SetupGet(s => s.RelatedSeries).Returns([relation.Object, crossoverRel.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "5113")))
            .Returns(tvSeries.Object);
        meta.Setup(m => m.GetSeries(movieGuid)).Returns(movieSeries.Object);
        meta.Setup(m => m.GetSeries(crossoverGuid)).Returns(crossoverSeries.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            "t1", "Mononoke", 2007, "mf6", "/mnt/disk/media/anime/Mononoke (2007) [tvdbid-80470]/Specials/S00E06.mkv", 100, "1080p", "WEB-DL", "Netflix",
            [5113], "80470", 16660,
            [new ScryerEpisodeMatch("e6", 0, 6, null, "Mononoke The Movie Chapter III: The Snake God", "2026-05-29", null, null)]);

        var outcome = await resolver.ResolveAsync(file, new ScryerSettings(), CancellationToken.None);

        Assert.False(outcome.WaitingForMetadataRefresh);
        Assert.Single(outcome.Matches);
        Assert.Equal(17466, outcome.Matches[0].AnidbAnimeId);
        Assert.Equal(284865, outcome.Matches[0].AnidbEpisodeId);
        Assert.Equal("related-special-airdate", outcome.Matches[0].Method);
    }

    [Fact]
    public async Task Tier2FetchesMissingDirectRelatedAnidbSeriesInline()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        var movieEp3 = new Mock<IAnidbEpisode>();
        movieEp3.SetupGet(e => e.AnidbAnimeID).Returns(17466);
        movieEp3.SetupGet(e => e.AnidbID).Returns(284865);
        movieEp3.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        movieEp3.SetupGet(e => e.EpisodeNumber).Returns(3);
        movieEp3.SetupGet(e => e.Title).Returns("The Curse of the Serpent");
        movieEp3.SetupGet(e => e.Titles).Returns([]);
        movieEp3.SetupGet(e => e.AirDate).Returns(new DateOnly(2026, 5, 29));

        var fetchedMovie = new Mock<IAnidbAnime>();
        fetchedMovie.SetupGet(s => s.Title).Returns("Gekijouban Mononoke");
        fetchedMovie.SetupGet(s => s.Type).Returns(AnimeType.Movie);
        fetchedMovie.SetupGet(s => s.Episodes).Returns([movieEp3.Object]);
        fetchedMovie.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.Movie);
        fetchedMovie.As<ISeries>().SetupGet(s => s.Episodes).Returns([movieEp3.Object]);

        var movieGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "17466");
        var relation = new Mock<IRelatedMetadata<ISeries, ISeries>>();
        relation.SetupGet(r => r.Source).Returns(MetadataSource.AniDB);
        relation.SetupGet(r => r.RelatedID).Returns(movieGuid);
        relation.SetupGet(r => r.RelationType).Returns(RelationType.Other);

        var tvSeries = new Mock<IAnidbAnime>();
        tvSeries.SetupGet(s => s.Type).Returns(AnimeType.TV);
        tvSeries.SetupGet(s => s.Episodes).Returns([]);
        tvSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        tvSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([]);
        tvSeries.As<ISeries>().SetupGet(s => s.RelatedSeries).Returns([relation.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "5113")))
            .Returns(tvSeries.Object);
        meta.Setup(m => m.GetSeries(movieGuid)).Returns((ISeries?)null);
        anidb.Setup(a => a.RefreshAnimeByID(
                17466,
                AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(fetchedMovie.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var file = new ScryerMatchedFile(
            "t1", "Mononoke", 2007, "mf6", "/mnt/disk/media/anime/Mononoke (2007) [tvdbid-80470]/Specials/S00E06.mkv", 100, "1080p", "WEB-DL", "Netflix",
            [5113], "80470", 16660,
            [new ScryerEpisodeMatch("e6", 0, 6, null, "Mononoke The Movie Chapter III: The Snake God", "2026-05-29", null, null)]);

        var outcome = await resolver.ResolveAsync(file, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);

        Assert.False(outcome.WaitingForMetadataRefresh);
        Assert.Single(outcome.Matches);
        Assert.Equal(17466, outcome.Matches[0].AnidbAnimeId);
        Assert.Equal(284865, outcome.Matches[0].AnidbEpisodeId);
        Assert.Equal("related-special-airdate", outcome.Matches[0].Method);
        anidb.Verify(a => a.RefreshAnimeByID(
            17466,
            AnidbRefreshMethod.Default | AnidbRefreshMethod.PreferCacheOverRemote,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Tier2HandlesAirDateSkewWithinThirtyDaysAndRejectsBeyondMonth()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        var ep9 = new Mock<IAnidbEpisode>();
        ep9.SetupGet(e => e.AnidbAnimeID).Returns(15126);
        ep9.SetupGet(e => e.AnidbID).Returns(222101);
        ep9.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ep9.SetupGet(e => e.EpisodeNumber).Returns(9);
        ep9.SetupGet(e => e.Title).Returns("Resurrection of Vampire Princess III");
        ep9.SetupGet(e => e.Titles).Returns([]);
        ep9.SetupGet(e => e.AirDate).Returns(new DateOnly(2021, 3, 26));

        var ep10 = new Mock<IAnidbEpisode>();
        ep10.SetupGet(e => e.AnidbAnimeID).Returns(15126);
        ep10.SetupGet(e => e.AnidbID).Returns(222102);
        ep10.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ep10.SetupGet(e => e.EpisodeNumber).Returns(10);
        ep10.SetupGet(e => e.Title).Returns("Seize the Twelve Beast Vassals I");
        ep10.SetupGet(e => e.Titles).Returns([]);
        ep10.SetupGet(e => e.AirDate).Returns(new DateOnly(2021, 3, 26));

        var s4 = new Mock<IAnidbAnime>();
        s4.SetupGet(s => s.Type).Returns(AnimeType.OVA);
        s4.SetupGet(s => s.Episodes).Returns([ep9.Object, ep10.Object]);
        s4.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.OVA);
        s4.As<ISeries>().SetupGet(s => s.Episodes).Returns([ep9.Object, ep10.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "15126")))
            .Returns(s4.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        // S04E09: TVDB wording differs ("Reunion" vs "Resurrection") and airDate is 20 days earlier (within ±30 days).
        var file9 = new ScryerMatchedFile(
            "t1", "Strike the Blood", 2013, "mf9", "/mnt/disk/media/anime/Strike the Blood/Season 04/S04E09.mkv", 100, "1080p", "BluRay", "CFS",
            [15126], "272129", 61440,
            [new ScryerEpisodeMatch("e9", 4, 9, 51, "Reunion of Vampire Princess III", "2021-03-06", null, null)]);

        // S04E10: exact title + 2-day airDate diff.
        var file10 = new ScryerMatchedFile(
            "t1", "Strike the Blood", 2013, "mf10", "/mnt/disk/media/anime/Strike the Blood/Season 04/S04E10.mkv", 100, "1080p", "BluRay", "CFS",
            [15126], "272129", 61440,
            [new ScryerEpisodeMatch("e10", 4, 10, 52, "Seize the Twelve Beast Vassals I", "2021-03-24", null, null)]);

        // Negative guard: 45-day airDate diff must NOT match epnum-airdate.
        var fileTooFar = new ScryerMatchedFile(
            "t1", "Strike the Blood", 2013, "mf9b", "/mnt/disk/media/anime/Strike the Blood/Season 04/S04E09b.mkv", 100, "1080p", "BluRay", "CFS",
            [15126], "272129", 61440,
            [new ScryerEpisodeMatch("e9b", 4, 9, 51, "Reunion of Vampire Princess III", "2021-02-09", null, null)]);

        var r9 = await resolver.ResolveAsync(file9, new ScryerSettings(), CancellationToken.None);
        var r10 = await resolver.ResolveAsync(file10, new ScryerSettings(), CancellationToken.None);
        var rFar = await resolver.ResolveAsync(fileTooFar, new ScryerSettings(), CancellationToken.None);

        Assert.Single(r9.Matches);
        Assert.Equal(222101, r9.Matches[0].AnidbEpisodeId);
        Assert.Equal("epnum-airdate", r9.Matches[0].Method);

        Assert.Single(r10.Matches);
        Assert.Equal(222102, r10.Matches[0].AnidbEpisodeId);
        Assert.Equal("title-airdate", r10.Matches[0].Method);

        Assert.Empty(rFar.Matches);
    }

    [Fact]
    public async Task Tier2NormalizesAmpersandTitleAndMatchesTvPrologueSpecial()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        // Case 1: Special A S01E24 — TVDB airDate typo (2009 vs 2008) and "and" vs "&".
        var saEp24 = new Mock<IAnidbEpisode>();
        saEp24.SetupGet(e => e.AnidbAnimeID).Returns(5584);
        saEp24.SetupGet(e => e.AnidbID).Returns(92591);
        saEp24.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        saEp24.SetupGet(e => e.EpisodeNumber).Returns(24);
        saEp24.SetupGet(e => e.Title).Returns("Hanazono Hikari & Takishima Kei");
        saEp24.SetupGet(e => e.Titles).Returns([]);
        saEp24.SetupGet(e => e.AirDate).Returns(new DateOnly(2008, 9, 15));

        var saSeries = new Mock<IAnidbAnime>();
        saSeries.SetupGet(s => s.Type).Returns(AnimeType.TV);
        saSeries.SetupGet(s => s.Episodes).Returns([saEp24.Object]);
        saSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        saSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([saEp24.Object]);
        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "5584")))
            .Returns(saSeries.Object);

        // Case 2: Tales of Zestiria the X S00E02 — TVDB puts Ep 0 prologue in Specials, AniDB puts it as TV Episode #1.
        var zestEp1 = new Mock<IAnidbEpisode>();
        zestEp1.SetupGet(e => e.AnidbAnimeID).Returns(11273);
        zestEp1.SetupGet(e => e.AnidbID).Returns(177799);
        zestEp1.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        zestEp1.SetupGet(e => e.EpisodeNumber).Returns(1);
        zestEp1.SetupGet(e => e.Title).Returns("Prologue 00: Age of Chaos");
        zestEp1.SetupGet(e => e.Titles).Returns([]);
        zestEp1.SetupGet(e => e.AirDate).Returns(new DateOnly(2016, 7, 3));

        var zestSeries = new Mock<IAnidbAnime>();
        zestSeries.SetupGet(s => s.Type).Returns(AnimeType.TV);
        zestSeries.SetupGet(s => s.Episodes).Returns([zestEp1.Object]);
        zestSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        zestSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([zestEp1.Object]);
        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "11273")))
            .Returns(zestSeries.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        var saFile = new ScryerMatchedFile(
            "t1", "Special A", 2008, "mf24", "/mnt/disk/media/anime/Special A/Season 01/S01E24.mkv", 100, "480p", "DVD", "A4VF",
            [5584], "81752", 26815,
            [new ScryerEpisodeMatch("e24", 1, 24, 24, "Hanazono Hikari and Takishima Kei", "2009-09-14", null, null)]);

        var zestFile = new ScryerMatchedFile(
            "t2", "Tales of Zestiria the X", 2016, "mf02", "/mnt/disk/media/anime/Zestiria/Specials/S00E02.mkv", 100, "720p", "WEBRip", "VNFS",
            [11273], "311014", 66677,
            [new ScryerEpisodeMatch("e02", 0, 2, 1, "Prologue: The Age of Chaos", "2016-07-03", null, null)]);

        var rSa = await resolver.ResolveAsync(saFile, new ScryerSettings(), CancellationToken.None);
        var rZest = await resolver.ResolveAsync(zestFile, new ScryerSettings(), CancellationToken.None);

        Assert.Single(rSa.Matches);
        Assert.Equal(92591, rSa.Matches[0].AnidbEpisodeId);
        Assert.Equal("single-anidb-epnum", rSa.Matches[0].Method);

        Assert.Single(rZest.Matches);
        Assert.Equal(177799, rZest.Matches[0].AnidbEpisodeId);
        Assert.Equal("special-tv-airdate", rZest.Matches[0].Method);
    }

    [Fact]
    public async Task Tier2SpecialNeverMatchesNonFirstTvEpisodeAndPrefersRelatedMovie()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        // Spy x Family S02E12 aired 2023-12-23 (1 day after CODE: White movie on 2023-12-22).
        var s2Ep12 = new Mock<IAnidbEpisode>();
        s2Ep12.SetupGet(e => e.AnidbAnimeID).Returns(17784);
        s2Ep12.SetupGet(e => e.AnidbID).Returns(273132);
        s2Ep12.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        s2Ep12.SetupGet(e => e.EpisodeNumber).Returns(12);
        s2Ep12.SetupGet(e => e.Title).Returns("Part of the Family");
        s2Ep12.SetupGet(e => e.Titles).Returns([]);
        s2Ep12.SetupGet(e => e.AirDate).Returns(new DateOnly(2023, 12, 23));

        var movieEp = new Mock<IAnidbEpisode>();
        movieEp.SetupGet(e => e.AnidbAnimeID).Returns(17785);
        movieEp.SetupGet(e => e.AnidbID).Returns(264812);
        movieEp.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        movieEp.SetupGet(e => e.EpisodeNumber).Returns(1);
        movieEp.SetupGet(e => e.Title).Returns("Complete Movie");
        movieEp.SetupGet(e => e.Titles).Returns([]);
        movieEp.SetupGet(e => e.AirDate).Returns(new DateOnly(2023, 12, 22));

        var movieSeries = new Mock<IAnidbAnime>();
        movieSeries.SetupGet(s => s.Type).Returns(AnimeType.Movie);
        movieSeries.SetupGet(s => s.Episodes).Returns([movieEp.Object]);
        movieSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.Movie);
        movieSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([movieEp.Object]);

        var movieGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "17785");
        var rel = new Mock<IRelatedMetadata<ISeries, ISeries>>();
        rel.SetupGet(r => r.Source).Returns(MetadataSource.AniDB);
        rel.SetupGet(r => r.RelatedID).Returns(movieGuid);
        rel.SetupGet(r => r.RelationType).Returns(RelationType.SideStory);

        var s2Series = new Mock<IAnidbAnime>();
        s2Series.SetupGet(s => s.Type).Returns(AnimeType.TV);
        s2Series.SetupGet(s => s.Episodes).Returns([s2Ep12.Object]);
        s2Series.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        s2Series.As<ISeries>().SetupGet(s => s.Episodes).Returns([s2Ep12.Object]);
        s2Series.As<ISeries>().SetupGet(s => s.RelatedSeries).Returns([rel.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "17784")))
            .Returns(s2Series.Object);
        meta.Setup(m => m.GetSeries(movieGuid)).Returns(movieSeries.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);
        var movieFile = new ScryerMatchedFile(
            "t1", "Spy x Family", 2022, "mf03", "/mnt/disk/media/anime/Spy x Family/Specials/S00E03.mkv", 100, "1080p", "BluRay", "JenkaStudioVN",
            [17784], "405920", 120089,
            [new ScryerEpisodeMatch("e03", 0, 3, null, "CODE: White", "2023-12-22", null, null)]);

        var outcome = await resolver.ResolveAsync(movieFile, new ScryerSettings(), CancellationToken.None);

        Assert.Single(outcome.Matches);
        Assert.Equal(17785, outcome.Matches[0].AnidbAnimeId);
        Assert.Equal(264812, outcome.Matches[0].AnidbEpisodeId);
        Assert.Equal("related-special-airdate", outcome.Matches[0].Method);
    }

    [Fact]
    public async Task Tier2IgnoresPlaceholderAndDifferentShowTmdbXrefsWhenCorroborating()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        // To LOVE-Ru OVA (AniDB 6463) linked in Shoko to standalone TMDB Show 43589 while Scryer uses TMDB Show 34742.
        var ovaEp1 = new Mock<IAnidbEpisode>();
        ovaEp1.SetupGet(e => e.AnidbAnimeID).Returns(6463);
        ovaEp1.SetupGet(e => e.AnidbID).Returns(99584);
        ovaEp1.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ovaEp1.SetupGet(e => e.EpisodeNumber).Returns(1);
        ovaEp1.SetupGet(e => e.Title).Returns("Rito, Becomes a Woman");
        ovaEp1.SetupGet(e => e.Titles).Returns([]);
        ovaEp1.SetupGet(e => e.AirDate).Returns(new DateOnly(2009, 4, 3));

        var ovaEp3 = new Mock<IAnidbEpisode>();
        ovaEp3.SetupGet(e => e.AnidbAnimeID).Returns(6463);
        ovaEp3.SetupGet(e => e.AnidbID).Returns(99815);
        ovaEp3.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ovaEp3.SetupGet(e => e.EpisodeNumber).Returns(3);
        ovaEp3.SetupGet(e => e.Title).Returns("Welcome to the Resort!!");
        ovaEp3.SetupGet(e => e.Titles).Returns([]);
        ovaEp3.SetupGet(e => e.AirDate).Returns(new DateOnly(2009, 8, 4));

        var ovaEp3SameShowConflict = new Mock<IAnidbEpisode>();
        ovaEp3SameShowConflict.SetupGet(e => e.AnidbAnimeID).Returns(6463);
        ovaEp3SameShowConflict.SetupGet(e => e.AnidbID).Returns(99999);
        ovaEp3SameShowConflict.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ovaEp3SameShowConflict.SetupGet(e => e.EpisodeNumber).Returns(4);
        ovaEp3SameShowConflict.SetupGet(e => e.Title).Returns("Trouble Quest");
        ovaEp3SameShowConflict.SetupGet(e => e.Titles).Returns([]);
        ovaEp3SameShowConflict.SetupGet(e => e.AirDate).Returns(new DateOnly(2009, 11, 4));

        var ovaSeries = new Mock<IAnidbAnime>();
        ovaSeries.SetupGet(s => s.Type).Returns(AnimeType.OVA);
        ovaSeries.SetupGet(s => s.Episodes).Returns([ovaEp1.Object, ovaEp3.Object, ovaEp3SameShowConflict.Object]);
        ovaSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.OVA);
        ovaSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns([ovaEp1.Object, ovaEp3.Object, ovaEp3SameShowConflict.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "6463")))
            .Returns(ovaSeries.Object);

        // Placeholder TMDB xref (ID=0) on ep 99584 must be ignored.
        var placeholderXref = new Mock<IMetadataEpisodeCrossReference>();
        placeholderXref.SetupGet(x => x.ProviderID).Returns(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "0"));
        placeholderXref.SetupGet(x => x.ProviderParentID).Returns(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, "43589"));
        meta.Setup(m => m.GetEpisodeCrossReferences(99584, MetadataSource.TMDB)).Returns([placeholderXref.Object]);

        // Different TMDB show (43589 != 34742) on ep 99815 must be ignored.
        var otherShowXref = new Mock<IMetadataEpisodeCrossReference>();
        otherShowXref.SetupGet(x => x.ProviderID).Returns(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "4062643"));
        otherShowXref.SetupGet(x => x.ProviderParentID).Returns(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, "43589"));
        meta.Setup(m => m.GetEpisodeCrossReferences(99815, MetadataSource.TMDB)).Returns([otherShowXref.Object]);

        // Same TMDB show (34742 == 34742) but different episode ID (999999 != 791313) MUST still conflict.
        var sameShowConflictXref = new Mock<IMetadataEpisodeCrossReference>();
        sameShowConflictXref.SetupGet(x => x.ProviderID).Returns(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Episode, "999999"));
        sameShowConflictXref.SetupGet(x => x.ProviderParentID).Returns(new MetadataGuid(MetadataSource.TMDB, MetadataEntityType.Series, "34742"));
        meta.Setup(m => m.GetEpisodeCrossReferences(99999, MetadataSource.TMDB)).Returns([sameShowConflictXref.Object]);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        var file1 = new ScryerMatchedFile(
            "t1", "To LOVE-Ru", 2008, "mf1", "/mnt/disk/media/anime/To LOVE-Ru/Specials/S00E01.avi", 100, "480p", "DVD", "VNFS",
            [6463], "81831", 34742,
            [new ScryerEpisodeMatch("e1", 0, 1, null, "Rito, You Became a Girl!", "2009-04-03", 791310, 538311)]);

        var file3 = new ScryerMatchedFile(
            "t1", "To LOVE-Ru", 2008, "mf3", "/mnt/disk/media/anime/To LOVE-Ru/Specials/S00E03.mkv", 100, "480p", "DVD", "VNFS",
            [6463], "81831", 34742,
            [new ScryerEpisodeMatch("e3", 0, 3, null, "Welcome to the Resort", "2009-08-04", 791312, 1116091)]);

        var file4Conflict = new ScryerMatchedFile(
            "t1", "To LOVE-Ru", 2008, "mf4", "/mnt/disk/media/anime/To LOVE-Ru/Specials/S00E04.mkv", 100, "480p", "DVD", "VNFS",
            [6463], "81831", 34742,
            [new ScryerEpisodeMatch("e4", 0, 4, null, "Trouble Quest", "2009-11-04", 791313, 1286301)]);

        var r1 = await resolver.ResolveAsync(file1, new ScryerSettings(), CancellationToken.None);
        var r3 = await resolver.ResolveAsync(file3, new ScryerSettings(), CancellationToken.None);
        var r4 = await resolver.ResolveAsync(file4Conflict, new ScryerSettings(), CancellationToken.None);

        Assert.Single(r1.Matches);
        Assert.Equal(99584, r1.Matches[0].AnidbEpisodeId);
        Assert.Equal("special-airdate", r1.Matches[0].Method);

        Assert.Single(r3.Matches);
        Assert.Equal(99815, r3.Matches[0].AnidbEpisodeId);
        Assert.Equal("title-airdate", r3.Matches[0].Method);

        Assert.Empty(r4.Matches);
    }

    [Fact]
    public async Task Tier2DisambiguatesCompleteMovieFromSplitPartsAndSameDaySpecials()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        // AniDB 6171 (Evangelion 2.22): Complete Movie (#1), Part 1 of 2 (#2), Part 2 of 2 (#3), and Making Of (S2) all share 2009-06-27.
        var completeMovie = new Mock<IAnidbEpisode>();
        completeMovie.SetupGet(e => e.AnidbAnimeID).Returns(6171);
        completeMovie.SetupGet(e => e.AnidbID).Returns(104726);
        completeMovie.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        completeMovie.SetupGet(e => e.EpisodeNumber).Returns(1);
        completeMovie.SetupGet(e => e.Title).Returns("Complete Movie");
        completeMovie.SetupGet(e => e.Titles).Returns([]);
        completeMovie.SetupGet(e => e.AirDate).Returns(new DateOnly(2009, 6, 27));

        var part1 = new Mock<IAnidbEpisode>();
        part1.SetupGet(e => e.AnidbAnimeID).Returns(6171);
        part1.SetupGet(e => e.AnidbID).Returns(119854);
        part1.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        part1.SetupGet(e => e.EpisodeNumber).Returns(2);
        part1.SetupGet(e => e.Title).Returns("Part 1 of 2");
        part1.SetupGet(e => e.Titles).Returns([]);
        part1.SetupGet(e => e.AirDate).Returns(new DateOnly(2009, 6, 27));

        var makingOf = new Mock<IAnidbEpisode>();
        makingOf.SetupGet(e => e.AnidbAnimeID).Returns(6171);
        makingOf.SetupGet(e => e.AnidbID).Returns(177846);
        makingOf.SetupGet(e => e.Type).Returns(EpisodeType.Special);
        makingOf.SetupGet(e => e.EpisodeNumber).Returns(2);
        makingOf.SetupGet(e => e.Title).Returns("Rebuild of Evangelion 2.02 (Making Of)");
        makingOf.SetupGet(e => e.Titles).Returns([]);
        makingOf.SetupGet(e => e.AirDate).Returns(new DateOnly(2009, 6, 27));

        var evaHa = new Mock<IAnidbAnime>();
        evaHa.SetupGet(s => s.Type).Returns(AnimeType.Movie);
        evaHa.SetupGet(s => s.Episodes).Returns([completeMovie.Object, part1.Object, makingOf.Object]);
        evaHa.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.Movie);
        evaHa.As<ISeries>().SetupGet(s => s.Episodes).Returns([completeMovie.Object, part1.Object, makingOf.Object]);

        var haGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "6171");
        var joToHa = new Mock<IRelatedMetadata<ISeries, ISeries>>();
        joToHa.SetupGet(r => r.Source).Returns(MetadataSource.AniDB);
        joToHa.SetupGet(r => r.RelatedID).Returns(haGuid);
        joToHa.SetupGet(r => r.RelationType).Returns(RelationType.Sequel);

        var evaJo = new Mock<IAnidbAnime>();
        evaJo.SetupGet(s => s.Type).Returns(AnimeType.Movie);
        evaJo.SetupGet(s => s.Episodes).Returns([]);
        evaJo.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.Movie);
        evaJo.As<ISeries>().SetupGet(s => s.Episodes).Returns([]);
        evaJo.As<ISeries>().SetupGet(s => s.RelatedSeries).Returns([joToHa.Object]);

        var joGuid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "4847");
        var tvToJo = new Mock<IRelatedMetadata<ISeries, ISeries>>();
        tvToJo.SetupGet(r => r.Source).Returns(MetadataSource.AniDB);
        tvToJo.SetupGet(r => r.RelatedID).Returns(joGuid);
        tvToJo.SetupGet(r => r.RelationType).Returns(RelationType.AlternativeVersion);

        var evaTv = new Mock<IAnidbAnime>();
        evaTv.SetupGet(s => s.Type).Returns(AnimeType.TV);
        evaTv.SetupGet(s => s.Episodes).Returns([]);
        evaTv.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        evaTv.As<ISeries>().SetupGet(s => s.Episodes).Returns([]);
        evaTv.As<ISeries>().SetupGet(s => s.RelatedSeries).Returns([tvToJo.Object]);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "22"))).Returns(evaTv.Object);
        meta.Setup(m => m.GetSeries(joGuid)).Returns(evaJo.Object);
        meta.Setup(m => m.GetSeries(haGuid)).Returns(evaHa.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        var movieFile = new ScryerMatchedFile(
            "t1", "Neon Genesis Evangelion", 1995, "mf04", "/mnt/disk/media/anime/NGE/Specials/S00E04.mkv", 100, "2160p", "BluRay", "Furiseto",
            [22], "70350", 890,
            [new ScryerEpisodeMatch("e04", 0, 4, null, "Evangelion: 2.22 - You Can (Not) Advance", "2009-06-26", null, 960461)]);

        var makingOfFile = new ScryerMatchedFile(
            "t1", "Neon Genesis Evangelion", 1995, "mf99", "/mnt/disk/media/anime/NGE/Specials/S00E99.mkv", 100, "1080p", "BluRay", "Grp",
            [22], "70350", 890,
            [new ScryerEpisodeMatch("e99", 0, 99, null, "Rebuild of Evangelion 2.02 (Making Of)", "2009-06-27", null, null)]);

        var rMovie = await resolver.ResolveAsync(movieFile, new ScryerSettings(), CancellationToken.None);
        var rBonus = await resolver.ResolveAsync(makingOfFile, new ScryerSettings(), CancellationToken.None);

        Assert.Single(rMovie.Matches);
        Assert.Equal(6171, rMovie.Matches[0].AnidbAnimeId);
        Assert.Equal(104726, rMovie.Matches[0].AnidbEpisodeId);
        Assert.Equal("related-movie-complete-airdate", rMovie.Matches[0].Method);

        Assert.Single(rBonus.Matches);
        Assert.Equal(6171, rBonus.Matches[0].AnidbAnimeId);
        Assert.Equal(177846, rBonus.Matches[0].AnidbEpisodeId);
        Assert.Equal("related-title-airdate", rBonus.Matches[0].Method);
    }

    [Fact]
    public async Task Tier2AutoRefreshesStaleAiringAnidbSeriesForNewlyAiredEpisodeAndRespectsCooldown()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        // Finished S1 series (ended 2021) must NOT be force-refreshed.
        var s1Series = new Mock<IAnidbAnime>();
        s1Series.SetupGet(s => s.Type).Returns(AnimeType.TV);
        s1Series.SetupGet(s => s.Episodes).Returns([]);
        s1Series.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        s1Series.As<ISeries>().SetupGet(s => s.Episodes).Returns([]);
        s1Series.As<ISeries>().SetupGet(s => s.EndDate).Returns(new PartialDateOnly(2021, 3, 30));

        // Ongoing S2 series (EndDate == null) initially stale (missing Ep 13).
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);

        var ep12 = new Mock<IAnidbEpisode>();
        ep12.SetupGet(e => e.AnidbAnimeID).Returns(19433);
        ep12.SetupGet(e => e.AnidbID).Returns(318870);
        ep12.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ep12.SetupGet(e => e.EpisodeNumber).Returns(12);
        ep12.SetupGet(e => e.Title).Returns("The King of Devils");
        ep12.SetupGet(e => e.Titles).Returns([]);
        ep12.SetupGet(e => e.AirDate).Returns(yesterday.AddDays(-7));

        var ep13 = new Mock<IAnidbEpisode>();
        ep13.SetupGet(e => e.AnidbAnimeID).Returns(19433);
        ep13.SetupGet(e => e.AnidbID).Returns(320743);
        ep13.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
        ep13.SetupGet(e => e.EpisodeNumber).Returns(13);
        ep13.SetupGet(e => e.Title).Returns("Final Declaration");
        ep13.SetupGet(e => e.Titles).Returns([]);
        ep13.SetupGet(e => e.AirDate).Returns(yesterday);

        var staleS2 = new Mock<IAnidbAnime>();
        staleS2.SetupGet(s => s.Type).Returns(AnimeType.TV);
        staleS2.SetupGet(s => s.Episodes).Returns([ep12.Object]);
        staleS2.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        staleS2.As<ISeries>().SetupGet(s => s.Episodes).Returns([ep12.Object]);
        staleS2.As<ISeries>().SetupGet(s => s.EndDate).Returns((PartialDateOnly?)null);

        var freshS2 = new Mock<IAnidbAnime>();
        freshS2.SetupGet(s => s.Title).Returns("Black Clover 2nd Season");
        freshS2.SetupGet(s => s.Type).Returns(AnimeType.TV);
        freshS2.SetupGet(s => s.Episodes).Returns([ep12.Object, ep13.Object]);
        freshS2.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TV);
        freshS2.As<ISeries>().SetupGet(s => s.Episodes).Returns([ep12.Object, ep13.Object]);
        freshS2.As<ISeries>().SetupGet(s => s.EndDate).Returns((PartialDateOnly?)null);

        var s1Guid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "12665");
        var s2Guid = new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "19433");

        ISeries currentS2 = staleS2.Object;
        meta.Setup(m => m.GetSeries(s1Guid)).Returns(s1Series.Object);
        meta.Setup(m => m.GetSeries(s2Guid)).Returns(() => currentS2);

        anidb.Setup(a => a.RefreshAnimeByID(
                19433,
                AnidbRefreshMethod.Remote | AnidbRefreshMethod.IgnoreTimeCheck,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                currentS2 = freshS2.Object;
                return freshS2.Object;
            });

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        var ep13File = new ScryerMatchedFile(
            "t1", "Black Clover", 2017, "mf13", "/mnt/disk/media/anime/Black Clover/Season 02/S02E13.mkv", 100, "1080p", "WEB-DL", "AnoZu",
            [12665, 19433], "331753", 73223,
            [new ScryerEpisodeMatch("e13", 2, 13, 183, "Final Declaration", yesterday.ToString("yyyy-MM-dd"), null, null)]);

        var r13 = await resolver.ResolveAsync(ep13File, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);

        Assert.False(r13.WaitingForMetadataRefresh);
        Assert.Single(r13.Matches);
        Assert.Equal(19433, r13.Matches[0].AnidbAnimeId);
        Assert.Equal(320743, r13.Matches[0].AnidbEpisodeId);
        Assert.Equal("title-airdate", r13.Matches[0].Method);

        // Only ongoing 19433 was refreshed, never finished 12665.
        anidb.Verify(a => a.RefreshAnimeByID(
            19433,
            AnidbRefreshMethod.Remote | AnidbRefreshMethod.IgnoreTimeCheck,
            It.IsAny<CancellationToken>()), Times.Once);
        anidb.Verify(a => a.RefreshAnimeByID(12665, It.IsAny<AnidbRefreshMethod>(), It.IsAny<CancellationToken>()), Times.Never);

        // Cooldown guard: a second unresolved episode (Ep 14) on 19433 within 6h must NOT call AniDB HTTP again.
        var ep14File = new ScryerMatchedFile(
            "t1", "Black Clover", 2017, "mf14", "/mnt/disk/media/anime/Black Clover/Season 02/S02E14.mkv", 100, "1080p", "WEB-DL", "AnoZu",
            [12665, 19433], "331753", 73223,
            [new ScryerEpisodeMatch("e14", 2, 14, 184, "Unlisted Future Ep", today.ToString("yyyy-MM-dd"), null, null)]);

        var r14 = await resolver.ResolveAsync(ep14File, new ScryerSettings { AutoRefreshMissingAnidb = true }, CancellationToken.None);
        Assert.Empty(r14.Matches);
        anidb.Verify(a => a.RefreshAnimeByID(
            19433,
            AnidbRefreshMethod.Remote | AnidbRefreshMethod.IgnoreTimeCheck,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Tier2ResolvesMultiPartTvSpecialByPartNumberAndAirDate()
    {
        var meta = new Mock<IMetadataService>();
        var anidb = new Mock<IAnidbService>();

        meta.Setup(m => m.GetCrossReferencesForProviderEntry(It.IsAny<MetadataGuid>())).Returns([]);
        meta.Setup(m => m.GetEpisodeCrossReferences(It.IsAny<int>(), It.IsAny<MetadataSource>())).Returns([]);

        // Nekomonogatari Kuro (AniDB 9453, TVSpecial): #1 "TV Special", #2..#5 "Part 1 of 4".."Part 4 of 4" all aired 2012-12-31.
        IAnidbEpisode MakeEp(int id, int num, string title)
        {
            var m = new Mock<IAnidbEpisode>();
            m.SetupGet(e => e.AnidbAnimeID).Returns(9453);
            m.SetupGet(e => e.AnidbID).Returns(id);
            m.SetupGet(e => e.Type).Returns(EpisodeType.Episode);
            m.SetupGet(e => e.EpisodeNumber).Returns(num);
            m.SetupGet(e => e.Title).Returns(title);
            m.SetupGet(e => e.Titles).Returns([]);
            m.SetupGet(e => e.AirDate).Returns(new DateOnly(2012, 12, 31));
            return m.Object;
        }

        var eps = new[]
        {
            MakeEp(147001, 1, "TV Special"),
            MakeEp(147002, 2, "Part 1 of 4"),
            MakeEp(147003, 3, "Part 2 of 4"),
            MakeEp(147004, 4, "Part 3 of 4"),
            MakeEp(147005, 5, "Part 4 of 4"),
        };

        var nekoSeries = new Mock<IAnidbAnime>();
        nekoSeries.SetupGet(s => s.Type).Returns(AnimeType.TVSpecial);
        nekoSeries.SetupGet(s => s.Episodes).Returns(eps);
        nekoSeries.As<ISeries>().SetupGet(s => s.Type).Returns(AnimeType.TVSpecial);
        nekoSeries.As<ISeries>().SetupGet(s => s.Episodes).Returns(eps);

        meta.Setup(m => m.GetSeries(new MetadataGuid(MetadataSource.AniDB, MetadataEntityType.Series, "9453")))
            .Returns(nekoSeries.Object);

        var resolver = new ScryerReleaseResolver(meta.Object, anidb.Object, NullLogger<ScryerReleaseResolver>.Instance);

        var filePart3 = new ScryerMatchedFile(
            "t1", "Monogatari", 2009, "mf5", "/mnt/disk/media/anime/Monogatari/Specials/S00E05.mkv", 100, "1080p", "BluRay", "GSGA",
            [9453], "102261", 46195,
            [new ScryerEpisodeMatch("e5", 0, 5, null, "Tsubasa Family - Part 3", "2012-12-31", 907784, 4450837)]);

        var outcome = await resolver.ResolveAsync(filePart3, new ScryerSettings(), CancellationToken.None);

        Assert.Single(outcome.Matches);
        Assert.Equal(9453, outcome.Matches[0].AnidbAnimeId);
        Assert.Equal(147004, outcome.Matches[0].AnidbEpisodeId);
        Assert.Equal("special-part-airdate", outcome.Matches[0].Method);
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
