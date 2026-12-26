using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Kavita.Database.Tests;
using Kavita.Models;
using Kavita.Models.Builders;
using Kavita.Models.DTOs.Releases;
using Kavita.Models.Entities.Enums;
using Kavita.Services.Builders;
using Kavita.Services.Metadata;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Kavita.Services.Tests.Metadata;

public class ReleaseTrackerServiceTests(ITestOutputHelper testOutputHelper) : AbstractDbTest(testOutputHelper)
{
    [Fact]
    public void CompareNlkDocsWithOwnedVolumes_ClassifiesOwnedMissingNewUpcomingSideStory_AndFiltersSetsAndUnrelated()
    {
        const string sampleNlkJson = """
        {
          "PAGE_NO": "1",
          "TOTAL_COUNT": "9",
          "docs": [
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 1", "VOL": "1", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260110", "EA_ISBN": "9791100000001" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 2권", "VOL": "2권", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260210", "EA_ISBN": "9791100000002" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 3", "VOL": "", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260310", "EA_ISBN": "9791100000003" },
            { "TITLE": "1만 시간 무과금러가 해적으로 살아남는 법 4권", "VOL": "4", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260410", "EA_ISBN": "9791100000004" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 5권", "VOL": "5", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260510", "EA_ISBN": "9791100000005" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 6권 (완결)", "VOL": "6", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20261230", "EA_ISBN": "9791100000006" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 외전", "VOL": "외전", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260601", "EA_ISBN": "9791100000007" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 1~5권 세트", "VOL": "세트", "PUBLISHER": "리디", "AUTHOR": "작가A", "PUBLISH_PREDATE": "20260515", "SET_ISBN": "9791100000099" },
            { "TITLE": "[eBook] 1만 시간 무과금러가 해적으로 살아남는 법 패러디 앤솔로지", "VOL": "1", "PUBLISHER": "타출판사", "AUTHOR": "작가B", "PUBLISH_PREDATE": "20260515", "EA_ISBN": "9791100000088" }
          ]
        }
        """;

        var (docs, total, err) = ReleaseTrackerService.ParseNlkApiJsonResponse(sampleNlkJson);
        Assert.Null(err);
        Assert.Equal(9, total);
        Assert.Equal(9, docs.Count);

        var owned = new ReleaseTrackerService.OwnedVolumeSnapshot(
            Numbers: [1f, 2f, 4f],
            SideStories: [],
            HasUnnumberedSingleBook: false,
            MaxNumber: 4f,
            DisplayLabels: ["1권", "2권", "4권"]);

        var todayKst = new DateTime(2026, 12, 18);
        var (items, latestVol) = ReleaseTrackerService.CompareNlkDocsWithOwnedVolumes(
            "1만 시간 무과금러가 해적으로 살아남는 법", docs, owned, todayKst);

        Assert.Equal(6f, latestVol);
        Assert.Equal(7, items.Count); // Vols 1..6 + 외전 (box set & unrelated anthology excluded!)

        Assert.Equal("owned", items.Single(i => i.VolumeLabel == "1권").Status);
        Assert.Equal("owned", items.Single(i => i.VolumeLabel == "2권").Status);
        Assert.Equal("missing", items.Single(i => i.VolumeLabel == "3권").Status);
        Assert.Equal("owned", items.Single(i => i.VolumeLabel == "4권").Status);
        Assert.Equal("new", items.Single(i => i.VolumeLabel == "5권").Status);
        Assert.Equal("upcoming", items.Single(i => i.VolumeLabel == "6권").Status);

        var sideStory = items.Single(i => i.IsSideStory);
        Assert.Equal("외전", sideStory.VolumeLabel);
        Assert.Equal("new", sideStory.Status);
        Assert.Contains("ridibooks.com/search?q=", sideStory.RidiSearchUrl);
    }

    private static ReleaseTrackerService.NlkRawDoc Doc(string title, string vol, string author, string publisher, string date) =>
        new(title, vol, "", "", author, publisher, date, "979" + vol + publisher, "", "");

    private static readonly List<ReleaseTrackerService.NlkRawDoc> SameTitleDocs =
    [
        Doc("마왕강림 6권", "6", "김작가 지음", "더블플러스 주식회사", "20190701"),
        Doc("마왕강림 7권", "7", "지은이: 김작가 ; 그림: 박화가", "더블플러스 주식회사", "20190701"),
        Doc("마왕강림 9(전자)", "9", "이작가", "영상출판미디어(주)", "20190103"),
        Doc("마왕강림", "12", "최작가 저", "(도서출판)스카이미디어", "20140630"),
        Doc("마왕강림", "15", "", "(도서출판)스카이미디어", "20140630"),
    ];

    [Theory]
    [InlineData("최작가", "", "12,15")]
    [InlineData("김작가", "", "6,7")]
    [InlineData("박화가", "", "6,7")]
    [InlineData("", "스카이미디어", "12,15")]
    [InlineData("다른 표기", "영상출판미디어", "9")]
    public void FilterDocsToSameWork_KeepsOnlyOwnedWork(string author, string publisher, string expectedVols)
    {
        var (docs, message) = ReleaseTrackerService.FilterDocsToSameWork("마왕강림", SameTitleDocs, [author], [publisher]);

        Assert.Null(message);
        Assert.Equal(expectedVols, string.Join(",", docs.Select(d => d.Vol)));
    }

    [Fact]
    public void FilterDocsToSameWork_ReportsAmbiguity_WhenWorkCannotBeIdentified()
    {
        var (docs, message) = ReleaseTrackerService.FilterDocsToSameWork("마왕강림", SameTitleDocs, [], []);

        Assert.Empty(docs);
        Assert.Contains("3개", message);
    }

    [Fact]
    public void FilterDocsToSameWork_KeepsAll_WhenOnlyOneWorkExists()
    {
        var (docs, message) = ReleaseTrackerService.FilterDocsToSameWork("마왕강림", SameTitleDocs.Take(2).ToList(), ["Kim"], []);

        Assert.Null(message);
        Assert.Equal(2, docs.Count);
    }

    [Theory]
    [InlineData(122, 5, true, true)] // one entry per episode, registered in bulk
    [InlineData(122, 5, false, false)] // long series released over time
    [InlineData(122, 100, true, false)] // the owned files are the serial itself
    [InlineData(30, 5, true, false)] // normal back catalogue registered in bulk
    public void ExcludeSerialEditions_DropsOnlyEpisodeEditions(int count, int maxOwned, bool sameDay, bool excluded)
    {
        var serial = Enumerable.Range(1, count).Select(n => Doc("마왕강림", n.ToString(), "두드리자", "(도서출판)스카이미디어",
            sameDay ? "20140630" : new DateTime(2010, 1, 1).AddMonths(n).ToString("yyyyMMdd")));
        var book = Doc("마왕강림 6권", "6", "두드리자", "스카이북", "20200101");

        var (docs, message) = ReleaseTrackerService.ExcludeSerialEditions("마왕강림", serial.Append(book).ToList(), maxOwned);

        Assert.Equal(excluded ? 1 : count + 1, docs.Count);
        Assert.Contains(book, docs);
        Assert.Equal(excluded, message != null);
    }

    [Fact]
    public void ExcludeSerialEditions_DropsEntriesNumberedAsEpisodes()
    {
        var book = Doc("마왕강림 6권", "6", "두드리자", "스카이북", "20200101");
        List<ReleaseTrackerService.NlkRawDoc> docs =
            [book, Doc("마왕강림 7화", "", "두드리자", "다른곳", "20150101"), Doc("마왕강림", "8화", "두드리자", "다른곳", "20150101")];

        Assert.Equal([book], ReleaseTrackerService.ExcludeSerialEditions("마왕강림", docs, 5f).Docs);
        Assert.Equal(3, ReleaseTrackerService.ExcludeSerialEditions("마왕강림", docs, 90f).Docs.Count);
    }

    private static ReleaseTrackerService.NlkRawDoc Coded(string title, int vol, string author, string addCode, string kdc = "") =>
        Doc(title, $"{vol}", author, "출판사", "20190101") with { AddCode = addCode, Kdc = kdc };

    private static List<ReleaseTrackerService.NlkRawDoc> NovelAndComic(string novelCode, string comicCode) =>
    [
        ..Enumerable.Range(1, 22).Select(n => Coded("온리 센스 온라인", n, "아로하자초 지음 ; 유키상 그림", novelCode)),
        ..Enumerable.Range(1, 6).Select(n => Coded("온리 센스 온라인", n, "아로하자초 원작 ; 하니쿠라 운 만화", comicCode)),
    ];

    [Theory]
    [InlineData("04830", "07830", true, 6)]
    [InlineData("04830", "07830", false, 22)]
    [InlineData("05830", "07830", true, 6)] // the novel is an e-book, so only the names tell it apart
    [InlineData("05830", "05830", true, 6)] // no codes at all: the artist from the series metadata decides
    public void FilterDocsToSameFormat_SeparatesNovelAndComic(string novelCode, string comicCode, bool isComic, int expected)
    {
        var (docs, message) = ReleaseTrackerService.FilterDocsToSameFormat("온리 센스 온라인",
            NovelAndComic(novelCode, comicCode), isComic, ["아로하자초", "하니쿠라 운"]);

        Assert.Null(message);
        Assert.Equal(expected, docs.Count);
        Assert.All(docs, d => Assert.Contains(isComic ? "하니쿠라" : "유키상", d.Author));
    }

    [Theory]
    [InlineData("소드 아트☆온라인", 3)]
    [InlineData("소드 아트 온라인", 20)]
    public void FilterDocsToSameFormat_TreatsTitleMarkAsDifferentWork(string query, int expected)
    {
        var docs = Enumerable.Range(1, 20).Select(n => Coded("소드 아트 온라인", n, "카와하라 레키", ""))
            .Concat(Enumerable.Range(1, 3).Select(n => Coded("소드 아트☆온라인.", n, "카와하라 레키", ""))).ToList();

        Assert.Equal(expected, ReleaseTrackerService.FilterDocsToSameFormat(query, docs, query.Contains('☆'), []).Docs.Count);
    }

    [Fact]
    public void FilterDocsToSameFormat_KeepsMiscodedVolumesOfOneComic()
    {
        var docs = Enumerable.Range(1, 10).Select(n => Coded("던전밥", n, "쿠이 료코", n <= 5 ? "07830" : "03830")).ToList();
        Assert.Equal(10, ReleaseTrackerService.FilterDocsToSameFormat("던전밥", docs, true, ["쿠이 료코"]).Docs.Count);
    }

    [Fact]
    public void FilterDocsToSameFormat_ExplainsWhenOnlyTheOtherFormatExists()
    {
        var docs = Enumerable.Range(1, 3).Select(n => Coded("온리 센스 온라인", n, "아로하자초", "04830", "833.6")).ToList();
        var (kept, message) = ReleaseTrackerService.FilterDocsToSameFormat("온리 센스 온라인", docs, true, []);

        Assert.Empty(kept);
        Assert.Contains("소설", message);
    }

    private const string PaladinComicArtist = "삽화가(그림작가) : 오쿠바시 무츠미;";

    // Credits exactly as the NLK returns them: the comic switches from 원작자 to 저자 at volume 9
    private static IEnumerable<ReleaseTrackerService.NlkRawDoc> PaladinComic() => Enumerable.Range(1, 15).Select(n =>
        Coded($"변경의 팔라딘 {n}권", n, (n < 9 ? "원작자" : "저자") + " : 야나기노 카나타;" + PaladinComicArtist, "05830"));

    private static IEnumerable<ReleaseTrackerService.NlkRawDoc> PaladinNovel() => Enumerable.Range(1, 5).Select(n =>
        Coded($"변경의 팔라딘 {n}", n, "저자 : 야나기노 카나타;삽화가(그림작가) : 린 쿠스사가;번역자 : 김역자;", "05830"));

    [Fact]
    public void FilterDocsToSameFormat_ReadsLabelledCredits()
    {
        var both = PaladinComic().Concat(PaladinNovel()).ToList();

        var novel = ReleaseTrackerService.FilterDocsToSameFormat("변경의 팔라딘", both, false, ["야나기노 카나타"]);
        Assert.Equal(5, novel.Docs.Count);
        Assert.All(novel.Docs, d => Assert.Contains("린 쿠스사가", d.Author));

        var comic = ReleaseTrackerService.FilterDocsToSameFormat("변경의 팔라딘", both, true, ["야나기노 카나타"]);
        Assert.Equal(15, comic.Docs.Count);
        Assert.All(comic.Docs, d => Assert.Contains("오쿠바시", d.Author));

        var onlyComic = ReleaseTrackerService.FilterDocsToSameFormat("변경의 팔라딘", PaladinComic().ToList(), false, ["야나기노 카나타"]);
        Assert.Empty(onlyComic.Docs);
        Assert.Contains("만화", onlyComic.Message);
    }

    [Fact]
    public void FilterDocsToSameFormat_KeepsNovel_WhenOwnedIllustratorIsCredited()
    {
        var docs = Enumerable.Range(1, 5).Select(n =>
            Coded("어떤 소설", n, "원작자 : 김작가;삽화가(그림작가) : 이화가;", "05830")).ToList();
        Assert.Equal(5, ReleaseTrackerService.FilterDocsToSameFormat("어떤 소설", docs, false, ["이화가"]).Docs.Count);
    }

    [Fact]
    public void FilterDocsToSameWork_DoesNotLinkWorksThroughRoleLabelsOrTranslator()
    {
        List<ReleaseTrackerService.NlkRawDoc> docs =
        [
            Doc("마왕강림", "6", "저자 : 두드리자;삽화가(그림작가) : 박화가;번역자 : 김역자;", "가", "20190101"),
            Doc("마왕강림", "7", "저자 : 레엘;삽화가(그림작가) : 이화가;번역자 : 김역자;", "나", "20190101"),
        ];
        var kept = Assert.Single(ReleaseTrackerService.FilterDocsToSameWork("마왕강림", docs, ["두드리자"], []).Docs);
        Assert.Equal("6", kept.Vol);
    }

    // Credits as the NLK returns them, collected from real records
    [Theory]
    [InlineData("아로하자초 지음 ;유키상 일러스트 ;한신남 옮김", "04830", false)]
    [InlineData("아로하자초 지음 ;유키상 일러스트 ;천선필 옮김", "", false)]
    [InlineData("저자: 류센 히로츠구 ;일러스트: 후지 초코 ;옮긴이: 정대식", "", false)]
    [InlineData("류센 히로츠구 저자 ;후지 초코 일러스트 ;정대식 옮김", "", false)]
    [InlineData("만화: 스에미츠 짓카 ;원작: 류센 히로츠구 ;캐릭터원안: 후지 초코 ;옮긴이: 정우주", "", true)]
    [InlineData("원작자 : 야나기노 카나타;삽화가(그림작가) : 오쿠바시 무츠미;", "05830", true)]
    public void FilterDocsToSameFormat_RecognisesFormatFromCreditsAlone(string author, string code, bool isComic)
    {
        var docs = new[] { Coded("어떤 작품", 9, author, code) };

        Assert.Single(ReleaseTrackerService.FilterDocsToSameFormat("어떤 작품", docs, isComic, []).Docs);
        Assert.Empty(ReleaseTrackerService.FilterDocsToSameFormat("어떤 작품", docs, !isComic, []).Docs);
    }

    [Theory]
    [InlineData(true, "9")]
    [InlineData(false, "10,11,12")]
    public void FilterDocsToSameFormat_SeparatesSageSeries(bool isComic, string expectedVols)
    {
        const string title = "현자의 제자를 자칭하는 현자";
        List<ReleaseTrackerService.NlkRawDoc> docs =
        [
            Coded(title, 9, "만화: 스에미츠 짓카 ;원작: 류센 히로츠구 ;캐릭터원안: 후지 초코 ;옮긴이: 정우주", ""),
            Coded(title, 10, "저자 : 류센 히로츠구 ;저자 : 후지 초코 ;저자 : 정대식;", "05830"),
            Coded(title, 11, "류센 히로츠구 지음 ;후지 초코 일러스트 ;정대식 옮김", ""),
            Coded(title, 12, "저자: 류센 히로츠구 ;일러스트: 후지 초코 ;옮긴이: 정대식", ""),
        ];

        var kept = ReleaseTrackerService.FilterDocsToSameFormat(title, docs, isComic, ["류센 히로츠구", "스에미츠 짓카"]).Docs;
        Assert.Equal(expectedVols, string.Join(",", kept.Select(d => d.Vol)));
    }

    [Fact]
    public void CompareNlkDocs_CompletedSeries_IgnoresHigherVolumes()
    {
        var owned = new ReleaseTrackerService.OwnedVolumeSnapshot([1f, 2f, 3f, 4f, 5f], [], false, 5f, []);
        var today = new DateTime(2026, 12, 25);

        var completed = ReleaseTrackerService.CompareNlkDocsWithOwnedVolumes("마왕강림", SameTitleDocs, owned, today, isCompleted: true);
        Assert.Empty(completed.Items);
        Assert.Equal(5f, completed.LatestVolume);

        var ongoing = ReleaseTrackerService.CompareNlkDocsWithOwnedVolumes("마왕강림", SameTitleDocs, owned, today);
        Assert.Equal(5, ongoing.Items.Count);
    }

    [Fact]
    public void ParseSyndicationXml_SupportsBothRss2AndAtomFeeds()
    {
        const string rssXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0">
          <channel>
            <title>리디 신간 피드</title>
            <item>
              <title><![CDATA[[신간] 던전밥 14권 출간 & 이벤트]]></title>
              <link>https://example.com/ridi/dungeon-14</link>
              <pubDate>Fri, 18 Dec 2026 02:00:00 GMT</pubDate>
              <description><![CDATA[<p>던전밥 완결권이 <b>리디</b>에 출간되었습니다.</p>]]></description>
            </item>
          </channel>
        </rss>
        """;

        var rssItems = ReleaseTrackerService.ParseSyndicationXml(rssXml);
        var rssSingle = Assert.Single(rssItems);
        Assert.Equal("[신간] 던전밥 14권 출간 & 이벤트", rssSingle.Title);
        Assert.Equal("https://example.com/ridi/dungeon-14", rssSingle.Link);
        Assert.Equal("던전밥 완결권이 리디 에 출간되었습니다.", rssSingle.Summary);

        const string atomXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <feed xmlns="http://www.w3.org/2005/Atom">
          <title>Atom 신작 알림</title>
          <entry>
            <title>오버로드 17권 예약판매</title>
            <link rel="alternate" href="https://example.com/overlord-17"/>
            <updated>2026-12-18T03:00:00Z</updated>
            <summary>오버로드 신간 소식</summary>
          </entry>
        </feed>
        """;

        var atomItems = ReleaseTrackerService.ParseSyndicationXml(atomXml);
        var atomSingle = Assert.Single(atomItems);
        Assert.Equal("오버로드 17권 예약판매", atomSingle.Title);
        Assert.Equal("https://example.com/overlord-17", atomSingle.Link);
        Assert.Equal("오버로드 신간 소식", atomSingle.Summary);
    }

    [Fact]
    public async Task EndToEnd_SettingsAndSeriesCheckAndRssMatching_WorksWithMockHttp()
    {
        var (unitOfWork, _, _) = await CreateDatabase();

        var bookLib = new LibraryBuilder("소설", LibraryType.Book).Build();
        var series = new SeriesBuilder("던전밥")
            .WithMetadata(new SeriesMetadataBuilder()
                .WithPerson(new PersonBuilder("쿠이 료코").Build(), PersonRole.Writer)
                .Build())
            .WithVolume(new VolumeBuilder("1")
                .WithChapter(new ChapterBuilder("1").Build())
                .Build())
            .WithVolume(new VolumeBuilder("2")
                .WithChapter(new ChapterBuilder("1").Build())
                .Build())
            .Build();
        bookLib.Series = [series];

        var user = new AppUserBuilder("reader", "reader@kavita.com", Defaults.DefaultThemes[0])
            .WithLibrary(bookLib)
            .Build();

        unitOfWork.LibraryRepository.Add(bookLib);
        unitOfWork.UserRepository.Add(user);
        await unitOfWork.CommitAsync();

        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("nl.go.kr/seoji/SearchApi.do", StringComparison.Ordinal))
            {
                const string payload = """
                {
                  "PAGE_NO": "1",
                  "TOTAL_COUNT": "4",
                  "docs": [
                    { "TITLE": "[eBook] 던전밥 1권", "VOL": "1", "PUBLISHER": "소미미디어", "AUTHOR": "쿠이 료코 지음", "PUBLISH_PREDATE": "20240101", "EA_ISBN": "9791111111111" },
                    { "TITLE": "[eBook] 던전밥 2권", "VOL": "2", "PUBLISHER": "소미미디어", "AUTHOR": "쿠이 료코 지음", "PUBLISH_PREDATE": "20240201", "EA_ISBN": "9791111111112" },
                    { "TITLE": "[eBook] 던전밥 3권", "VOL": "3", "PUBLISHER": "소미미디어", "AUTHOR": "쿠이 료코 지음", "PUBLISH_PREDATE": "20240301", "EA_ISBN": "9791111111113" },
                    { "TITLE": "[eBook] 던전밥 40권", "VOL": "40", "PUBLISHER": "타출판사", "AUTHOR": "동명이작", "PUBLISH_PREDATE": "20250301", "EA_ISBN": "9791111111140" }
                  ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("feeds.example.com/new.xml", StringComparison.Ordinal))
            {
                const string rss = """
                <?xml version="1.0" encoding="UTF-8"?>
                <rss version="2.0">
                  <channel>
                    <item>
                      <title>[리디 이벤트] 던전밥 신간 프로모션</title>
                      <link>https://feeds.example.com/item/1</link>
                      <pubDate>Fri, 18 Dec 2026 01:00:00 GMT</pubDate>
                    </item>
                    <item>
                      <title>다른 작품 소식</title>
                      <link>https://feeds.example.com/item/2</link>
                      <pubDate>Fri, 18 Dec 2026 01:00:00 GMT</pubDate>
                    </item>
                  </channel>
                </rss>
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(rss, Encoding.UTF8, "application/rss+xml")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(ReleaseTrackerService.HttpClientName).Returns(_ => new HttpClient(handler));

        var service = new ReleaseTrackerService(unitOfWork, httpFactory, Substitute.For<ILogger<ReleaseTrackerService>>());

        var savedSettings = await service.UpdateSettingsAsync(new UpdateReleaseTrackerSettingsDto
        {
            NlkApiKey = "TEST_CERT_KEY_123456",
            KeepExistingApiKey = false,
            IncludePaperBooks = false,
            RssFeeds =
            [
                new ExternalRssFeedConfigDto { Id = "f1", Name = "리디 이벤트", Url = "https://feeds.example.com/new.xml", Enabled = true }
            ]
        });

        Assert.True(savedSettings.HasNlkApiKey);
        Assert.Equal("TEST...3456", savedSettings.MaskedNlkApiKey);
        Assert.Single(savedSettings.RssFeeds);

        var check = await service.CheckSeriesReleasesAsync(series.Id, user.Id, forceRefresh: true);
        Assert.NotNull(check);
        Assert.Equal(1, check!.NewCount);
        Assert.Equal(0, check.MissingCount);
        Assert.Single(check.Items, i => i.VolumeLabel == "3권" && i.Status == "new");
        Assert.Single(check.MatchedRssItems);
        Assert.Equal("던전밥", check.MatchedRssItems[0].MatchedSeriesName);

        var matchedRssOnly = await service.GetRssFeedItemsAsync(user.Id, onlyMatched: true, forceRefresh: false);
        Assert.Single(matchedRssOnly.Items);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
