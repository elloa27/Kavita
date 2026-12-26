using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.Common.Extensions;
using Kavita.Models.DTOs.Releases;
using Kavita.Models.Entities;
using Kavita.Models.Entities.Enums;
using Kavita.Services.Scanner;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Kavita.Services.Metadata;

#nullable enable

public partial class ReleaseTrackerService(
    IUnitOfWork unitOfWork,
    IHttpClientFactory httpClientFactory,
    ILogger<ReleaseTrackerService> logger) : IReleaseTrackerService
{
    public const string HttpClientName = "ReleaseTracker";
    private const string NlkEndpoint = "https://www.nl.go.kr/seoji/SearchApi.do";
    private static readonly TimeSpan SeriesCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RssCacheTtl = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, (DateTime CachedAtUtc, List<NlkRawDoc> Docs, string? Error)> NlkQueryCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (DateTime CachedAtUtc, List<RawSyndicationItem> Items, string? Error)> RssFeedCache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\s*(?:\[(?:eBook|ebook|EBOOK|이북|전자책|코믹|만화|소설|웹소설|라이트노벨|라노벨|단행본|개정판|완결|BL|로맨스|판타지)\]\s*|\((?:eBook|ebook|전자책|만화|소설|웹소설|단행본)\)\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingCategoryTagRegex();

    [GeneratedRegex(@"(?:세트|합본|전권|전집|박스세트|특별세트|체험판|무료체험|미리보기|\d+\s*[~\-]\s*\d+\s*권)", RegexOptions.IgnoreCase)]
    private static partial Regex BoxSetOrPreviewRegex();

    [GeneratedRegex(@"(?:외전|특별편|번외편|번외|에필로그|스페셜)\s*(\d+(?:\.\d+)?)?", RegexOptions.IgnoreCase)]
    private static partial Regex SideStoryRegex();

    [GeneratedRegex(@"(?:제?\s*(\d+(?:\.\d+)?)\s*권|(?:vol\.?|volume|v\.?|#)\s*(\d+(?:\.\d+)?)|(?:^|[\s\.\-_(\[])(\d+(?:\.\d+)?)\s*(?:\((?:완결|완)\)|\[(?:완결|완)\])?\s*$)", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeFromTextRegex();

    [GeneratedRegex(@"^\s*제?\s*(\d+(?:\.\d+)?)\s*(?:권|편|화|호)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PureVolumeFieldRegex();

    /// <summary>Splits credits such as "원작자 : A;삽화가(그림작가) : B;" or "지은이: A, 그린이: B" into one segment per role</summary>
    [GeneratedRegex(@"[;/|]|,(?=[^,;:]*:)")]
    private static partial Regex CreditSegmentRegex();

    [GeneratedRegex(@"[,:&·ㆍ()\[\]<>]")]
    private static partial Regex AuthorSeparatorRegex();

    /// <summary>Role words that stand alone or trail a name, e.g. "지은이: 홍길동", "홍길동 지음"</summary>
    [GeneratedRegex(@"(?:^|\s+)(?<role>캐릭터\s*(?:원안|디자인|일러스트)|원안|지은이|지음|글쓴이|글작가|글\s*그림|글|그림작가|그림|그린이|저자|저|원작자|원작|작가|만화가|만화|작화가|작화|각색|삽화가|삽화|일러스트레이터|일러스트|옮긴이|옮김|번역가|번역자|번역|역자|역|편집자|편집|편저자|편저|엮은이|엮음|감수자|감수|디자인|기획|외)\s*$")]
    private static partial Regex AuthorRoleRegex();

    /// <summary>People who can work on unrelated titles and say nothing about which work a record is</summary>
    [GeneratedRegex(@"옮|역|편집|편저|엮|감수|디자인|기획")]
    private static partial Regex SupportRoleRegex();

    [GeneratedRegex(@"그림|그린|삽화|일러스트|작화|만화")]
    private static partial Regex ArtRoleRegex();

    /// <summary>Only novels credit an illustrator. "삽화가(그림작가)" is a catch-all label that e-book comics use as well</summary>
    [GeneratedRegex(@"^(?:일러스트|삽화)(?!.*그림)")]
    private static partial Regex IllustratorRoleRegex();

    /// <summary>The novel's illustrator credited on the comic for the character designs</summary>
    [GeneratedRegex(@"캐릭터|원안")]
    private static partial Regex CharacterRoleRegex();

    [GeneratedRegex(@"작화|만화")]
    private static partial Regex ComicRoleRegex();

    [GeneratedRegex(@"^(?:저|지은이|지음|글|작가)")]
    private static partial Regex TextRoleRegex();

    [GeneratedRegex(@"주식회사|\(주\)|㈜|\(?도서출판\)?")]
    private static partial Regex PublisherNoiseRegex();

    [GeneratedRegex(@"\d\s*화\s*(?:[(\[].*)?$")]
    private static partial Regex EpisodeNumberRegex();

    /// <summary>Decorative marks that publishers use to tell a spin-off apart from the main title</summary>
    [GeneratedRegex(@"[☆★♡♥♪♬◎○●◇◆△▲※†]")]
    private static partial Regex TitleMarkRegex();

    [GeneratedRegex(@"[\[(]\s*(?:코믹스?|만화|웹툰)\s*[\])]")]
    private static partial Regex ComicTagRegex();

    [GeneratedRegex(@"[\[(]\s*(?:소설|웹소설|라이트\s*노벨|라노벨)\s*[\])]")]
    private static partial Regex ProseTagRegex();

    [GeneratedRegex(@"만화|코믹|웹툰|comic|manga|manhwa|webtoon", RegexOptions.IgnoreCase)]
    private static partial Regex ComicLibraryNameRegex();

    [GeneratedRegex(@"소설|노벨|라노벨|novel", RegexOptions.IgnoreCase)]
    private static partial Regex ProseLibraryNameRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    public async Task<ReleaseTrackerSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        var apiKey = (await GetSettingValueAsync(ServerSettingKey.NlkApiKey, ct)).Trim();
        var includePaper = bool.TryParse(await GetSettingValueAsync(ServerSettingKey.NlkIncludePaperBooks, ct), out var parsed) && parsed;
        var feeds = await LoadRssFeedsConfigAsync(ct);

        return new ReleaseTrackerSettingsDto
        {
            HasNlkApiKey = !string.IsNullOrEmpty(apiKey),
            MaskedNlkApiKey = MaskApiKey(apiKey),
            IncludePaperBooks = includePaper,
            RssFeeds = feeds,
        };
    }

    public async Task<ReleaseTrackerSettingsDto> UpdateSettingsAsync(UpdateReleaseTrackerSettingsDto dto, CancellationToken ct = default)
    {
        if (!dto.KeepExistingApiKey)
        {
            var newKey = (dto.NlkApiKey ?? string.Empty).Trim();
            await UpsertSettingValueAsync(ServerSettingKey.NlkApiKey, newKey, ct);
            NlkQueryCache.Clear();
        }
        else if (!string.IsNullOrWhiteSpace(dto.NlkApiKey))
        {
            await UpsertSettingValueAsync(ServerSettingKey.NlkApiKey, dto.NlkApiKey.Trim(), ct);
            NlkQueryCache.Clear();
        }

        var prevIncludePaper = await GetSettingValueAsync(ServerSettingKey.NlkIncludePaperBooks, ct);
        var nextIncludePaper = dto.IncludePaperBooks ? "true" : "false";
        if (!string.Equals(prevIncludePaper, nextIncludePaper, StringComparison.OrdinalIgnoreCase))
        {
            await UpsertSettingValueAsync(ServerSettingKey.NlkIncludePaperBooks, nextIncludePaper, ct);
            NlkQueryCache.Clear();
        }

        var cleanedFeeds = CleanRssFeeds(dto.RssFeeds);
        await UpsertSettingValueAsync(ServerSettingKey.ExternalReleaseRssFeeds, JsonSerializer.Serialize(cleanedFeeds), ct);
        RssFeedCache.Clear();

        await unitOfWork.CommitAsync(ct);
        return await GetSettingsAsync(ct);
    }

    public async Task<NlkTestResultDto> TestNlkApiKeyAsync(string? candidateApiKey, CancellationToken ct = default)
    {
        var key = !string.IsNullOrWhiteSpace(candidateApiKey)
            ? candidateApiKey.Trim()
            : (await GetSettingValueAsync(ServerSettingKey.NlkApiKey, ct)).Trim();

        if (string.IsNullOrEmpty(key))
        {
            return new NlkTestResultDto
            {
                Success = false,
                Message = "국립중앙도서관 ISBN 서지정보 API 인증키를 입력해 주세요."
            };
        }

        var url = $"{NlkEndpoint}?cert_key={Uri.EscapeDataString(key)}&result_style=json&page_no=1&page_size=5&ebook_yn=Y";
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                return new NlkTestResultDto
                {
                    Success = false,
                    Message = $"국립중앙도서관 API 응답 오류 (HTTP {(int)response.StatusCode})"
                };
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (TryGetString(root, "RESULT") is { } result &&
                string.Equals(result, "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = TryGetString(root, "ERR_MSG") ?? TryGetString(root, "MESSAGE") ?? "인증키를 확인해 주세요.";
                return new NlkTestResultDto
                {
                    Success = false,
                    Message = $"인증 실패: {errMsg}"
                };
            }

            var totalStr = TryGetString(root, "TOTAL_COUNT") ?? "0";
            _ = int.TryParse(totalStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var total);

            return new NlkTestResultDto
            {
                Success = true,
                SampleTotalCount = total,
                Message = $"연결 성공! 등록된 전자책 서지 {total:N0}건 조회 가능"
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[ReleaseTracker] NLK API key test failed");
            return new NlkTestResultDto
            {
                Success = false,
                Message = $"연결 중 오류가 발생했습니다: {ex.Message}"
            };
        }
    }

    public async Task<SeriesReleaseCheckDto?> UpdateSeriesQueryOverrideAsync(int seriesId, int userId, string? customQuery, CancellationToken ct = default)
    {
        var accessibleLibraryIds = await GetAccessibleLibraryIdsAsync(userId, ct);
        var exists = await unitOfWork.DataContext.Series
            .AsNoTracking()
            .AnyAsync(s => s.Id == seriesId && accessibleLibraryIds.Contains(s.LibraryId), ct);
        if (!exists) return null;

        var overrides = await LoadSeriesQueryOverridesAsync(ct);
        var trimmed = (customQuery ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            overrides.Remove(seriesId);
        }
        else
        {
            overrides[seriesId] = trimmed;
        }

        await UpsertSettingValueAsync(ServerSettingKey.SeriesReleaseQueryOverrides, JsonSerializer.Serialize(overrides), ct);
        await unitOfWork.CommitAsync(ct);

        return await CheckSeriesReleasesAsync(seriesId, userId, forceRefresh: true, ct);
    }

    public async Task<SeriesReleaseCheckDto?> CheckSeriesReleasesAsync(int seriesId, int userId, bool forceRefresh = false, CancellationToken ct = default)
    {
        var accessibleLibraryIds = await GetAccessibleLibraryIdsAsync(userId, ct);
        var series = await LoadSeriesForReleaseCheckAsync(seriesId, accessibleLibraryIds, ct);
        if (series == null) return null;

        var apiKey = (await GetSettingValueAsync(ServerSettingKey.NlkApiKey, ct)).Trim();
        var includePaper = bool.TryParse(await GetSettingValueAsync(ServerSettingKey.NlkIncludePaperBooks, ct), out var p) && p;
        var overrides = await LoadSeriesQueryOverridesAsync(ct);
        var rssResponse = await GetRssFeedItemsAsync(userId, onlyMatched: true, forceRefresh: forceRefresh, ct);
        var seriesRss = rssResponse.Items.Where(i => i.MatchedSeriesId == seriesId).ToList();

        return await BuildSeriesReleaseCheckAsync(series, apiKey, includePaper, overrides, seriesRss, forceRefresh, ct);
    }

    public async Task<LibraryReleaseScanResultDto> ScanUserSeriesReleasesAsync(int userId, int? libraryId = null,
        bool forceRefresh = false, CancellationToken ct = default)
    {
        var accessibleLibraryIds = await GetAccessibleLibraryIdsAsync(userId, ct);
        if (libraryId.HasValue)
        {
            accessibleLibraryIds = accessibleLibraryIds.Where(id => id == libraryId.Value).ToHashSet();
        }

        var apiKey = (await GetSettingValueAsync(ServerSettingKey.NlkApiKey, ct)).Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            return new LibraryReleaseScanResultDto
            {
                HasNlkApiKey = false,
                ErrorMessage = "연동 설정 탭에서 국립중앙도서관 ISBN 서지정보 Open API 인증키를 먼저 등록해 주세요."
            };
        }

        var includePaper = bool.TryParse(await GetSettingValueAsync(ServerSettingKey.NlkIncludePaperBooks, ct), out var p) && p;
        var overrides = await LoadSeriesQueryOverridesAsync(ct);

        var seriesList = await unitOfWork.DataContext.Series
            .AsNoTracking()
            .Include(s => s.Library)
            .Include(s => s.Metadata)
                .ThenInclude(m => m.People)
                .ThenInclude(p => p.Person)
            .Include(s => s.Volumes)
                .ThenInclude(v => v.Chapters)
            .Where(s => accessibleLibraryIds.Contains(s.LibraryId))
            .OrderBy(s => s.SortName)
            .AsSplitQuery()
            .ToListAsync(ct);

        var rssResponse = await GetRssFeedItemsAsync(userId, onlyMatched: true, forceRefresh: forceRefresh, ct);
        var rssBySeries = rssResponse.Items
            .Where(i => i.MatchedSeriesId.HasValue)
            .GroupBy(i => i.MatchedSeriesId!.Value)
            .ToDictionary(g => g.Key, g => (IList<RssMatchedItemDto>)g.ToList());

        var results = new SeriesReleaseCheckDto[seriesList.Count];
        using var gate = new SemaphoreSlim(3, 3);

        var tasks = seriesList.Select(async (series, idx) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var matchedRss = rssBySeries.GetValueOrDefault(series.Id) ?? [];
                results[idx] = await BuildSeriesReleaseCheckAsync(series, apiKey, includePaper, overrides, matchedRss, forceRefresh, ct);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        var ordered = results
            .OrderByDescending(r => r.NewCount + r.UpcomingCount + r.MissingCount + r.MatchedRssItems.Count)
            .ThenBy(r => r.SeriesName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new LibraryReleaseScanResultDto
        {
            HasNlkApiKey = true,
            ScannedSeriesCount = ordered.Count,
            SeriesWithUpdatesCount = ordered.Count(r => r.NewCount > 0 || r.UpcomingCount > 0 || r.MissingCount > 0 || r.MatchedRssItems.Count > 0),
            SeriesResults = ordered,
        };
    }

    public async Task<RssFeedResponseDto> GetRssFeedItemsAsync(int userId, bool onlyMatched = false,
        bool forceRefresh = false, CancellationToken ct = default)
    {
        var feeds = (await LoadRssFeedsConfigAsync(ct)).Where(f => f.Enabled && !string.IsNullOrWhiteSpace(f.Url)).ToList();
        if (feeds.Count == 0)
        {
            return new RssFeedResponseDto { ConfiguredFeedCount = 0 };
        }

        var accessibleLibraryIds = await GetAccessibleLibraryIdsAsync(userId, ct);
        var userSeries = await unitOfWork.DataContext.Series
            .AsNoTracking()
            .Where(s => accessibleLibraryIds.Contains(s.LibraryId))
            .Select(s => new SeriesMatchCandidate(s.Id, s.LibraryId, s.Name, s.LocalizedName, s.OriginalName))
            .ToListAsync(ct);

        var matchLookup = BuildSeriesMatchPatterns(userSeries);
        var errors = new List<string>();
        var allItems = new List<RssMatchedItemDto>();

        foreach (var feed in feeds)
        {
            var (rawItems, err) = await FetchRssFeedCachedAsync(feed, forceRefresh, ct);
            if (!string.IsNullOrEmpty(err))
            {
                errors.Add($"{feed.Name}: {err}");
                continue;
            }

            foreach (var raw in rawItems)
            {
                var matched = MatchFeedItemToSeries(raw.Title, matchLookup);
                if (onlyMatched && matched == null) continue;

                var ridiQuery = matched != null ? matched.Name : StripFeedTitleNoise(raw.Title);
                allItems.Add(new RssMatchedItemDto
                {
                    FeedId = feed.Id,
                    FeedName = feed.Name,
                    Title = raw.Title,
                    Link = raw.Link,
                    PublishedAt = raw.PublishedAtUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? raw.RawPublishedDate,
                    Summary = raw.Summary,
                    MatchedSeriesId = matched?.Id,
                    MatchedSeriesName = matched?.Name,
                    MatchedLibraryId = matched?.LibraryId,
                    RidiSearchUrl = BuildRidiSearchUrl(ridiQuery),
                });
            }
        }

        var totalMatched = allItems.Count(i => i.MatchedSeriesId.HasValue);
        var sorted = allItems
            .OrderByDescending(i => i.PublishedAt, StringComparer.Ordinal)
            .Take(250)
            .ToList();

        return new RssFeedResponseDto
        {
            ConfiguredFeedCount = feeds.Count,
            TotalItems = allItems.Count,
            MatchedItemsCount = totalMatched,
            Errors = errors,
            Items = sorted,
        };
    }

    private async Task<SeriesReleaseCheckDto> BuildSeriesReleaseCheckAsync(
        Series series,
        string apiKey,
        bool includePaperBooks,
        IReadOnlyDictionary<int, string> overrides,
        IList<RssMatchedItemDto> matchedRssItems,
        bool forceRefresh,
        CancellationToken ct)
    {
        var customOverride = overrides.GetValueOrDefault(series.Id) ?? string.Empty;
        var effectiveQuery = !string.IsNullOrWhiteSpace(customOverride)
            ? customOverride.Trim()
            : CleanDefaultSearchQuery(series.Name);

        var owned = ExtractOwnedVolumes(series);

        if (string.IsNullOrEmpty(apiKey))
        {
            return new SeriesReleaseCheckDto
            {
                SeriesId = series.Id,
                LibraryId = series.LibraryId,
                LibraryName = series.Library?.Name ?? string.Empty,
                SeriesName = series.Name,
                SearchQuery = effectiveQuery,
                CustomQueryOverride = customOverride,
                HasNlkApiKey = false,
                ErrorMessage = "국립중앙도서관 API 인증키가 설정되지 않았습니다.",
                OwnedVolumeLabels = owned.DisplayLabels,
                MaxOwnedVolume = owned.MaxNumber,
                MatchedRssItems = matchedRssItems,
                CheckedAtUtc = DateTime.UtcNow,
                SeriesRidiSearchUrl = BuildRidiSearchUrl(effectiveQuery),
            };
        }

        var (docs, error) = await FetchNlkDocsCachedAsync(apiKey, effectiveQuery, includePaperBooks, forceRefresh, ct);
        var todayKst = DateTime.UtcNow.AddHours(9).Date;
        var isComic = IsComicLibrary(series.Library);
        var creators = GetPeopleNames(series, PersonRole.Writer, PersonRole.Penciller);
        var (sameFormatDocs, formatMessage) = FilterDocsToSameFormat(effectiveQuery, docs, isComic,
            isComic ? creators : [..creators, ..GetPeopleNames(series, PersonRole.CoverArtist, PersonRole.Inker, PersonRole.Colorist)]);
        error ??= formatMessage;
        var (sameWorkDocs, ambiguityMessage) = FilterDocsToSameWork(effectiveQuery, sameFormatDocs,
            creators,
            GetPeopleNames(series, PersonRole.Publisher));
        error ??= ambiguityMessage;

        // Comics can legitimately run past 50 volumes and be registered in bulk, so this only applies to prose
        if (!isComic)
        {
            (sameWorkDocs, var serialMessage) = ExcludeSerialEditions(effectiveQuery, sameWorkDocs, owned.MaxNumber);
            error ??= serialMessage;
        }

        var isCompleted = series.Metadata?.PublicationStatus == PublicationStatus.Completed;
        var compared = CompareNlkDocsWithOwnedVolumes(effectiveQuery, sameWorkDocs, owned, todayKst, isCompleted);

        return new SeriesReleaseCheckDto
        {
            SeriesId = series.Id,
            LibraryId = series.LibraryId,
            LibraryName = series.Library?.Name ?? string.Empty,
            SeriesName = series.Name,
            SearchQuery = effectiveQuery,
            CustomQueryOverride = customOverride,
            HasNlkApiKey = true,
            ErrorMessage = error,
            OwnedVolumeLabels = owned.DisplayLabels,
            MaxOwnedVolume = owned.MaxNumber,
            LatestPublishedVolume = compared.LatestVolume,
            MissingCount = compared.Items.Count(i => i.Status == "missing"),
            NewCount = compared.Items.Count(i => i.Status == "new"),
            UpcomingCount = compared.Items.Count(i => i.Status == "upcoming"),
            Items = compared.Items,
            MatchedRssItems = matchedRssItems,
            CheckedAtUtc = DateTime.UtcNow,
            SeriesRidiSearchUrl = BuildRidiSearchUrl(effectiveQuery),
        };
    }

    private async Task<(List<NlkRawDoc> Docs, string? Error)> FetchNlkDocsCachedAsync(
        string apiKey, string query, bool includePaperBooks, bool forceRefresh, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return ([], null);
        }

        var cacheKey = $"{includePaperBooks}:{query.Trim().ToLowerInvariant()}";
        if (!forceRefresh && NlkQueryCache.TryGetValue(cacheKey, out var cached) &&
            DateTime.UtcNow - cached.CachedAtUtc < SeriesCacheTtl)
        {
            return (cached.Docs, cached.Error);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var docs = new List<NlkRawDoc>();
            var ebookParam = includePaperBooks ? string.Empty : "&ebook_yn=Y";

            for (var page = 1; page <= 2; page++)
            {
                var url = $"{NlkEndpoint}?cert_key={Uri.EscapeDataString(apiKey)}&result_style=json&page_no={page}&page_size=100{ebookParam}&title={Uri.EscapeDataString(query)}";
                using var response = await client.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var httpErr = $"국립중앙도서관 API 오류 (HTTP {(int)response.StatusCode})";
                    return ([], httpErr);
                }

                var json = await response.Content.ReadAsStringAsync(ct);
                var (pageDocs, totalCount, apiErr) = ParseNlkApiJsonResponse(json);
                if (!string.IsNullOrEmpty(apiErr))
                {
                    return ([], apiErr);
                }

                docs.AddRange(pageDocs);
                if (totalCount <= page * 100 || pageDocs.Count == 0)
                {
                    break;
                }
            }

            NlkQueryCache[cacheKey] = (DateTime.UtcNow, docs, null);
            return (docs, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[ReleaseTracker] Failed querying NLK API for '{Query}'", query);
            return ([], $"조회 실패: {ex.Message}");
        }
    }

    public static (List<NlkRawDoc> Docs, int TotalCount, string? ErrorMessage) ParseNlkApiJsonResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (TryGetString(root, "RESULT") is { } res &&
            string.Equals(res, "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            var msg = TryGetString(root, "ERR_MSG") ?? TryGetString(root, "MESSAGE") ?? "국립중앙도서관 API 인증 오류";
            return ([], 0, msg);
        }

        _ = int.TryParse(TryGetString(root, "TOTAL_COUNT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var totalCount);
        var list = new List<NlkRawDoc>();

        if (root.TryGetProperty("docs", out var docsElem) && docsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in docsElem.EnumerateArray())
            {
                list.Add(new NlkRawDoc(
                    Title: TryGetString(item, "TITLE") ?? string.Empty,
                    Vol: TryGetString(item, "VOL") ?? string.Empty,
                    SeriesTitle: TryGetString(item, "SERIES_TITLE") ?? string.Empty,
                    SeriesNo: TryGetString(item, "SERIES_NO") ?? string.Empty,
                    Author: TryGetString(item, "AUTHOR") ?? string.Empty,
                    Publisher: TryGetString(item, "PUBLISHER") ?? string.Empty,
                    PublishPredate: TryGetString(item, "PUBLISH_PREDATE") ?? TryGetString(item, "REAL_PUBLISH_DATE") ?? TryGetString(item, "INPUT_DATE") ?? string.Empty,
                    EaIsbn: TryGetString(item, "EA_ISBN") ?? string.Empty,
                    SetIsbn: TryGetString(item, "SET_ISBN") ?? string.Empty,
                    Form: TryGetString(item, "FORM") ?? string.Empty,
                    AddCode: TryGetString(item, "EA_ADD_CODE") ?? string.Empty,
                    Kdc: TryGetString(item, "KDC") ?? string.Empty));
            }
        }

        return (list, totalCount, null);
    }

    public static (List<ReleaseVolumeItemDto> Items, float LatestVolume) CompareNlkDocsWithOwnedVolumes(
        string searchQuery,
        IReadOnlyList<NlkRawDoc> docs,
        OwnedVolumeSnapshot owned,
        DateTime todayKst,
        bool isCompleted = false)
    {
        var normalizedQuery = NormalizeBaseTitle(searchQuery);
        if (string.IsNullOrEmpty(normalizedQuery) || docs.Count == 0)
        {
            return ([], owned.MaxNumber);
        }

        var groupedByKey = new Dictionary<string, ReleaseVolumeCandidate>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in docs)
        {
            var cleanTitle = LeadingCategoryTagRegex().Replace(raw.Title ?? string.Empty, string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanTitle)) continue;

            // Exclude box sets, previews, and multi-volume bundles from individual volume comparison
            if (BoxSetOrPreviewRegex().IsMatch(cleanTitle) || BoxSetOrPreviewRegex().IsMatch(raw.Vol ?? string.Empty))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(raw.SetIsbn) && string.IsNullOrEmpty(raw.EaIsbn))
            {
                continue;
            }

            if (!DoesDocMatchSeriesTitle(normalizedQuery, cleanTitle, raw.SeriesTitle))
            {
                continue;
            }

            var (volNum, isSideStory, volLabel) = ExtractVolumeDescriptor(cleanTitle, raw.Vol, raw.SeriesNo, normalizedQuery);
            var key = isSideStory
                ? $"side:{volLabel}"
                : volNum.HasValue
                    ? $"vol:{volNum.Value.ToString("0.##", CultureInfo.InvariantCulture)}"
                    : "single:1";

            var parsedDate = ParseCompactDate(raw.PublishPredate);
            var candidate = new ReleaseVolumeCandidate(
                Key: key,
                VolumeNumber: volNum,
                IsSideStory: isSideStory,
                VolumeLabel: volLabel,
                Title: cleanTitle,
                Author: raw.Author.Trim(),
                Publisher: raw.Publisher.Trim(),
                Isbn: !string.IsNullOrWhiteSpace(raw.EaIsbn) ? raw.EaIsbn.Trim() : raw.SetIsbn.Trim(),
                PublishDate: parsedDate,
                RawDateString: FormatDateString(raw.PublishPredate, parsedDate),
                IsEbook: string.IsNullOrWhiteSpace(raw.Form) || !raw.Form.Contains("종이", StringComparison.OrdinalIgnoreCase));

            if (!groupedByKey.TryGetValue(key, out var existing) ||
                (candidate.PublishDate ?? DateTime.MinValue) >= (existing.PublishDate ?? DateTime.MinValue))
            {
                groupedByKey[key] = candidate;
            }
        }

        // If NLK returned numbered volumes (e.g. 1권, 2권...) AND also an unnumbered entry ("single:1"), merge unnumbered into vol:1
        if (groupedByKey.ContainsKey("single:1") && groupedByKey.Keys.Any(k => k.StartsWith("vol:", StringComparison.Ordinal)))
        {
            if (groupedByKey.ContainsKey("vol:1"))
            {
                groupedByKey.Remove("single:1");
            }
            else
            {
                var single = groupedByKey["single:1"];
                groupedByKey.Remove("single:1");
                groupedByKey["vol:1"] = single with { Key = "vol:1", VolumeNumber = 1f, VolumeLabel = "1권" };
            }
        }

        var items = new List<ReleaseVolumeItemDto>(groupedByKey.Count);
        var latestVol = owned.MaxNumber;

        foreach (var c in groupedByKey.Values
                     .OrderBy(v => v.IsSideStory ? 1 : 0)
                     .ThenBy(v => v.VolumeNumber ?? float.MaxValue)
                     .ThenBy(v => v.VolumeLabel, StringComparer.Ordinal))
        {
            // A completed series has no further volumes: higher numbers are a re-split edition or another work
            if (isCompleted && !c.IsSideStory && owned.MaxNumber > 0 && c.VolumeNumber > owned.MaxNumber)
            {
                continue;
            }

            if (!c.IsSideStory && c.VolumeNumber is { } num && num > latestVol)
            {
                latestVol = num;
            }

            var isOwned = IsCandidateOwned(c, owned);
            string status;
            if (isOwned)
            {
                status = "owned";
            }
            else if (c.PublishDate.HasValue && c.PublishDate.Value.Date > todayKst.Date)
            {
                status = "upcoming";
            }
            else if (!c.IsSideStory && c.VolumeNumber.HasValue && owned.MaxNumber > 0 && c.VolumeNumber.Value < owned.MaxNumber)
            {
                status = "missing";
            }
            else if (c.IsSideStory && owned.MaxNumber > 0)
            {
                status = "new";
            }
            else
            {
                status = "new";
            }

            var ridiTerm = string.IsNullOrWhiteSpace(c.VolumeLabel) || c.VolumeLabel == "단행본"
                ? searchQuery
                : $"{searchQuery} {c.VolumeLabel}";

            items.Add(new ReleaseVolumeItemDto
            {
                VolumeLabel = c.VolumeLabel,
                VolumeNumber = c.VolumeNumber,
                IsSideStory = c.IsSideStory,
                Title = c.Title,
                Author = c.Author,
                Publisher = c.Publisher,
                Isbn = c.Isbn,
                PublishDate = c.RawDateString,
                IsEbook = c.IsEbook,
                IsOwned = isOwned,
                Status = status,
                RidiSearchUrl = BuildRidiSearchUrl(ridiTerm),
            });
        }

        return (items, latestVol);
    }

    private static bool IsComicLibrary(Library? library)
    {
        // The name says more than the type: comics are often kept in a Book library and the other way round
        var name = library?.Name ?? string.Empty;
        var namedComic = ComicLibraryNameRegex().IsMatch(name);
        if (namedComic != ProseLibraryNameRegex().IsMatch(name)) return namedComic;
        return library?.Type is LibraryType.Manga or LibraryType.Comic or LibraryType.ComicVine or LibraryType.Image;
    }

    /// <summary>
    /// A novel and its comic adaptation usually share both the title and the original author. Keeps the documents
    /// that match the format of the library, using title marks, KDC, the ISBN add-on code and the credited names.
    /// </summary>
    public static (List<NlkRawDoc> Docs, string? Message) FilterDocsToSameFormat(
        string searchQuery, IReadOnlyList<NlkRawDoc> docs, bool isComic, IReadOnlyCollection<string> ownedCreators)
    {
        const int minSharedVolumes = 2;

        var normalizedQuery = NormalizeBaseTitle(searchQuery);
        if (string.IsNullOrEmpty(normalizedQuery)) return ([], null);

        string CleanTitle(NlkRawDoc d) => LeadingCategoryTagRegex().Replace(d.Title ?? string.Empty, string.Empty).Trim();

        var matching = docs.Where(d => DoesDocMatchSeriesTitle(normalizedQuery, CleanTitle(d), d.SeriesTitle)).ToList();

        // "소드 아트☆온라인" and "소드 아트 온라인" are different works. Ignored when no document is written like the series
        var hasMark = TitleMarkRegex().IsMatch(searchQuery);
        var sameMark = matching.Where(d => TitleMarkRegex().IsMatch($"{d.Title} {d.SeriesTitle}") == hasMark).ToList();
        if (sameMark.Count > 0) matching = sameMark;

        var entries = matching.Select(d =>
        {
            var (kind, certain) = DetectComic(d);
            return new FormatEntry(d, ExtractAuthorNames(d.Author),
                ExtractVolumeDescriptor(CleanTitle(d), d.Vol, d.SeriesNo, normalizedQuery).VolumeNumber)
            {
                IsComic = kind,
                IsCertain = certain,
            };
        }).ToList();

        static int SharedVolumes(IEnumerable<FormatEntry> a, IEnumerable<FormatEntry> b) =>
            a.Where(e => e.Volume.HasValue).Select(e => e.Volume).Intersect(b.Select(e => e.Volume)).Count();

        DetectFormatByCredits(entries, isComic ? [] : ownedCreators.SelectMany(ExtractAuthorNames).ToHashSet());

        // E-books carry no format in their code. An owned creator credited on only one of two overlapping runs is the artist
        if (isComic && entries.All(e => e.IsComic != true))
        {
            foreach (var name in ownedCreators.SelectMany(ExtractAuthorNames))
            {
                var credited = entries.Where(e => e.Authors.Contains(name)).ToList();
                var others = entries.Where(e => e.Authors.Count > 0 && !e.Authors.Contains(name)).ToList();
                if (credited.Count == 0 || SharedVolumes(credited, others) < minSharedVolumes) continue;
                // The original author is credited on both, so this name has to come with somebody the others share
                if (!others.Any(o => credited.Any(c => c.Authors.Overlaps(o.Authors)))) continue;
                foreach (var e in credited.Where(e => !e.IsCertain)) e.IsComic = true;
            }
        }

        var comics = entries.Where(e => e.IsComic == true).ToList();
        var comicNames = comics.SelectMany(e => e.Authors).ToHashSet();
        var proseNames = entries.Where(e => e.IsComic == false).SelectMany(e => e.Authors).ToHashSet();
        var onlyComicNames = comicNames.Except(proseNames).ToHashSet();
        var onlyProseNames = proseNames.Except(comicNames).ToHashSet();

        // The artist is the comic's name that is missing from another run with the same volume numbers
        var artistNames = comicNames.Where(name => SharedVolumes(comics,
            entries.Where(e => e.IsComic != true && e.Authors.Count > 0 && !e.Authors.Contains(name))) >= minSharedVolumes).ToHashSet();
        var comicsAlwaysNameArtist = artistNames.Count > 0 && comics.All(e => e.Authors.Overlaps(artistNames));

        foreach (var e in entries.Where(e => !e.IsCertain && e.IsComic != true && e.Authors.Count > 0))
        {
            if (e.Authors.Overlaps(artistNames)) e.IsComic = true;
            else if (e.Authors.Overlaps(onlyProseNames)) e.IsComic = false;
            else if (comicsAlwaysNameArtist && e.Authors.Overlaps(comicNames)) e.IsComic = false;
        }

        var wanted = entries.Where(e => e.IsComic == isComic).ToList();
        var unwanted = entries.Where(e => e.IsComic == !isComic).ToList();
        // Codes are sometimes wrong for a few volumes of one work. Two works overlap in volumes or differ in names
        var twoWorks = wanted.Count > 0 && (SharedVolumes(wanted, unwanted) >= minSharedVolumes ||
                                            (onlyComicNames.Count > 0 && onlyProseNames.Count > 0));

        var kept = entries.Where(e => e.IsComic != !isComic || (!e.IsCertain && !twoWorks)).Select(e => e.Doc).ToList();
        var message = kept.Count == 0 && entries.Count > 0
            ? $"같은 제목의 {(isComic ? "소설" : "만화")}만 검색되어 신간에서 제외했습니다."
            : null;
        return (kept, message);
    }

    /// <summary>
    /// Tells the formats apart by who is credited. A writer plus an illustrator is a novel. A comic artist, or an original
    /// author plus an artist with nobody credited for the text, is a comic. The artists found this way then identify the
    /// volumes with incomplete credits.
    /// </summary>
    private static void DetectFormatByCredits(List<FormatEntry> entries, HashSet<string> ownedNovelCreators)
    {
        static void Mark(FormatEntry e, bool isComic)
        {
            e.IsComic = isComic;
            e.IsCertain = true;
        }

        foreach (var e in entries.Where(e => !e.IsCertain && !e.Roles.Any(r => r.Contains("원작") || ComicRoleRegex().IsMatch(r))))
        {
            if (e.Roles.Any(r => TextRoleRegex().IsMatch(r)) && e.Roles.Any(r => IllustratorRoleRegex().IsMatch(r))) Mark(e, false);
        }

        var novelArtists = entries.Where(e => e.IsComic == false).SelectMany(e => e.Artists).Concat(ownedNovelCreators).ToHashSet();
        foreach (var e in entries.Where(e => !e.IsCertain && e.Artists.Count > 0))
        {
            var isAdaptation = e.IsComic == null && e.Roles.Any(r => r.Contains("원작")) &&
                               !e.Roles.Any(r => TextRoleRegex().IsMatch(r)) && !e.Artists.Overlaps(novelArtists);
            if (isAdaptation || e.Roles.Any(r => ComicRoleRegex().IsMatch(r))) Mark(e, true);
        }

        var comicArtists = entries.Where(e => e is { IsComic: true, IsCertain: true }).SelectMany(e => e.Artists).ToHashSet();
        comicArtists.ExceptWith(novelArtists);

        var novels = entries.Where(e => e is { IsComic: false, IsCertain: true }).ToList();
        var novelIllustrators = novels.SelectMany(e => e.Artists).Except(comicArtists).ToHashSet();
        var novelNames = novels.SelectMany(e => e.Authors).ToHashSet();

        foreach (var e in entries.Where(e => !e.IsCertain && e.Authors.Count > 0))
        {
            // The comic artist goes first: the comic may credit the novel's illustrator too
            if (e.Authors.Overlaps(comicArtists))
            {
                if (e.IsComic == null) Mark(e, true);
            }
            else if (e.Authors.Overlaps(novelIllustrators) || e.Authors.IsSubsetOf(novelNames))
            {
                Mark(e, false);
            }
        }
    }

    /// <summary>Returns null when the record does not say. Only a title tag, KDC and the comic code are certain.</summary>
    private static (bool? IsComic, bool IsCertain) DetectComic(NlkRawDoc doc)
    {
        if (ComicTagRegex().IsMatch(doc.Title ?? string.Empty)) return (true, true);
        if (ProseTagRegex().IsMatch(doc.Title ?? string.Empty)) return (false, true);

        var kdc = (doc.Kdc ?? string.Empty).Trim();
        if (kdc.StartsWith("657", StringComparison.Ordinal)) return (true, true);

        // Second digit of the ISBN add-on code: 7 = comics and picture books, 0/2/3/4 = book sizes and series, 5 = e-book
        var code = (doc.AddCode ?? string.Empty).Trim();
        if (code.Length == 5 && code[1] == '7') return (true, true);
        if (kdc.StartsWith('8')) return (false, true);
        return code.Length == 5 && code[1] is ('0' or '2' or '3' or '4') ? (false, false) : (null, false);
    }

    private sealed record FormatEntry(NlkRawDoc Doc, HashSet<string> Authors, float? Volume)
    {
        public bool? IsComic { get; set; }
        public bool IsCertain { get; set; }
        public List<string> Roles { get; } = ParseCredits(Doc.Author).Select(c => c.Role).Where(r => r.Length > 0).ToList();
        public HashSet<string> Artists { get; } = ParseCredits(Doc.Author)
            .Where(c => ArtRoleRegex().IsMatch(c.Role) && !CharacterRoleRegex().IsMatch(c.Role)).Select(c => c.Name).ToHashSet();
    }

    /// <summary>
    /// Different works often share a title. Keeps only the documents that belong to the owned work, by author first
    /// and publisher second. When several works remain and none can be tied to the series, returns no documents and a message.
    /// </summary>
    public static (List<NlkRawDoc> Docs, string? AmbiguityMessage) FilterDocsToSameWork(
        string searchQuery,
        IReadOnlyList<NlkRawDoc> docs,
        IReadOnlyCollection<string> ownedAuthors,
        IReadOnlyCollection<string> ownedPublishers)
    {
        var normalizedQuery = NormalizeBaseTitle(searchQuery);
        if (string.IsNullOrEmpty(normalizedQuery)) return ([], null);

        var entries = docs
            .Where(d => DoesDocMatchSeriesTitle(normalizedQuery,
                LeadingCategoryTagRegex().Replace(d.Title ?? string.Empty, string.Empty).Trim(), d.SeriesTitle))
            .Select(d => (Doc: d, Authors: ExtractAuthorNames(d.Author), Publisher: NormalizePublisher(d.Publisher)))
            .ToList();

        // Every group is one work: documents connected through at least one shared author name
        var groups = new List<(HashSet<string> Authors, HashSet<string> Publishers)>();
        foreach (var entry in entries.Where(e => e.Authors.Count > 0))
        {
            var authors = new HashSet<string>(entry.Authors);
            var publishers = new HashSet<string> { entry.Publisher };
            foreach (var linked in groups.Where(g => g.Authors.Overlaps(entry.Authors)).ToList())
            {
                authors.UnionWith(linked.Authors);
                publishers.UnionWith(linked.Publishers);
                groups.Remove(linked);
            }

            groups.Add((authors, publishers));
        }

        var wantedAuthors = ownedAuthors.SelectMany(ExtractAuthorNames).ToHashSet();
        var selected = groups.Where(g => g.Authors.Overlaps(wantedAuthors)).ToList();

        if (selected.Count == 0)
        {
            // Nothing to tell apart, e.g. one work whose author is spelled differently in the library
            if (groups.Count <= 1) return (entries.Select(e => e.Doc).ToList(), null);

            var wantedPublishers = ownedPublishers.Select(NormalizePublisher).Where(p => p.Length > 0).ToHashSet();
            selected = groups.Where(g => g.Publishers.Overlaps(wantedPublishers)).ToList();
            if (selected.Count != 1)
            {
                return ([], $"제목이 같은 다른 작품이 {groups.Count}개 있어 구분할 수 없습니다. 시리즈 메타데이터에 작가를 입력해 주세요.");
            }
        }

        var otherPublishers = groups.Except(selected).SelectMany(g => g.Publishers).ToHashSet();
        var kept = entries
            .Where(e => e.Authors.Count > 0
                ? selected.Any(g => g.Authors.Overlaps(e.Authors))
                : selected.Any(g => g.Publishers.Contains(e.Publisher)) && !otherPublishers.Contains(e.Publisher))
            .Select(e => e.Doc)
            .ToList();
        return (kept, null);
    }

    /// <summary>
    /// Web serials are sometimes registered one episode per "volume" by the same author as the book edition.
    /// Drops a publisher's edition when it numbers far past the owned books and was mostly registered on a single day.
    /// </summary>
    public static (List<NlkRawDoc> Docs, string? Message) ExcludeSerialEditions(
        string searchQuery, IReadOnlyList<NlkRawDoc> docs, float maxOwnedVolume)
    {
        const int minSerialNumber = 50;
        const int minSerialEntries = 20;
        const int minOwnedRatio = 5;

        if (maxOwnedVolume <= 0) return (docs.ToList(), null);

        if (maxOwnedVolume < minSerialNumber)
        {
            // Entries explicitly numbered as episodes, e.g. "12화"
            docs = docs.Where(d => !EpisodeNumberRegex().IsMatch(d.Vol ?? string.Empty) &&
                                   !EpisodeNumberRegex().IsMatch(d.Title ?? string.Empty)).ToList();
        }

        var normalizedQuery = NormalizeBaseTitle(searchQuery);
        var serials = new Dictionary<string, (string Name, float Max)>();
        foreach (var edition in docs.GroupBy(d => NormalizePublisher(d.Publisher)))
        {
            var numbered = edition
                .Select(d => (Doc: d, Number: ExtractVolumeDescriptor(
                    LeadingCategoryTagRegex().Replace(d.Title ?? string.Empty, string.Empty).Trim(),
                    d.Vol, d.SeriesNo, normalizedQuery).VolumeNumber))
                .Where(x => x.Number.HasValue)
                .ToList();
            if (numbered.Count < minSerialEntries) continue;

            var max = numbered.Max(x => x.Number!.Value);
            var largestBatch = numbered.GroupBy(x => x.Doc.PublishPredate).Max(g => g.Count());
            if (max >= minSerialNumber && max >= maxOwnedVolume * minOwnedRatio && largestBatch * 2 >= numbered.Count)
            {
                serials[edition.Key] = (edition.First().Publisher.Trim(), max);
            }
        }

        if (serials.Count == 0) return (docs.ToList(), null);

        var names = string.Join(", ", serials.Values.Select(s => $"{s.Name} {FormatVolNumber(s.Max)}화"));
        return (docs.Where(d => !serials.ContainsKey(NormalizePublisher(d.Publisher))).ToList(),
            $"한 화씩 등록된 연재판으로 보여 신간에서 제외했습니다: {names}");
    }

    private static List<string> GetPeopleNames(Series series, params PersonRole[] roles)
    {
        return series.Metadata?.People?
            .Where(p => roles.Contains(p.Role) && !string.IsNullOrWhiteSpace(p.Person?.Name))
            .Select(p => p.Person.Name)
            .ToList() ?? [];
    }

    private static HashSet<string> ExtractAuthorNames(string? raw)
    {
        return ParseCredits(raw).Where(c => !SupportRoleRegex().IsMatch(c.Role)).Select(c => c.Name).ToHashSet();
    }

    /// <summary>Reads the free-form author field into normalized names with their role. The role is empty when not given.</summary>
    private static List<(string Role, string Name)> ParseCredits(string? raw)
    {
        var credits = new List<(string Role, string Name)>();
        foreach (var segment in CreditSegmentRegex().Split(raw ?? string.Empty))
        {
            var colon = segment.IndexOf(':');
            var label = colon > 0 ? segment[..colon].Trim() : string.Empty;
            // Whatever stands before the colon is a label, also when the role is not a known one
            var hasLabel = label.Length > 0;

            foreach (var part in AuthorSeparatorRegex().Split(hasLabel ? segment[(colon + 1)..] : segment))
            {
                var trailing = AuthorRoleRegex().Match(part.Trim());
                var name = NormalizeBaseTitle(AuthorRoleRegex().Replace(part.Trim(), string.Empty));
                var role = hasLabel ? label : trailing.Groups["role"].Value;

                if (name.Length == 0)
                {
                    // "홍길동 (지은이)": the role belongs to the name before it
                    if (trailing.Success && !hasLabel && credits.Count > 0 && credits[^1].Role.Length == 0)
                    {
                        credits[^1] = (role, credits[^1].Name);
                    }

                    continue;
                }

                if (name is "미상" or "작자미상" or "저자미상" or "편집부") continue;
                credits.Add((role, name));
            }
        }

        return credits;
    }

    private static string NormalizePublisher(string? raw)
    {
        return NormalizeBaseTitle(PublisherNoiseRegex().Replace(raw ?? string.Empty, string.Empty));
    }

    public static List<RawSyndicationItem> ParseSyndicationXml(string xml)
    {
        var doc = XDocument.Load(new System.IO.StringReader(xml));
        var root = doc.Root;
        if (root == null) return [];

        var items = new List<RawSyndicationItem>();

        if (string.Equals(root.Name.LocalName, "feed", StringComparison.OrdinalIgnoreCase))
        {
            // Atom 1.0 feed
            foreach (var entry in root.Elements().Where(e => e.Name.LocalName == "entry"))
            {
                var title = WebUtility.HtmlDecode(GetChildValue(entry, "title")).Trim();
                if (string.IsNullOrEmpty(title)) continue;

                var linkElem = entry.Elements().FirstOrDefault(e =>
                                   e.Name.LocalName == "link" &&
                                   ((string?)e.Attribute("rel") is null or "alternate"))
                               ?? entry.Elements().FirstOrDefault(e => e.Name.LocalName == "link");
                var link = ((string?)linkElem?.Attribute("href") ?? linkElem?.Value ?? string.Empty).Trim();

                var rawDate = GetChildValue(entry, "published");
                if (string.IsNullOrEmpty(rawDate)) rawDate = GetChildValue(entry, "updated");

                var summaryRaw = GetChildValue(entry, "summary");
                if (string.IsNullOrEmpty(summaryRaw)) summaryRaw = GetChildValue(entry, "content");

                items.Add(new RawSyndicationItem(
                    Title: title,
                    Link: link,
                    RawPublishedDate: rawDate,
                    PublishedAtUtc: TryParseFeedDate(rawDate),
                    Summary: CleanFeedSummary(summaryRaw)));
            }

            return items;
        }

        // RSS 2.0 / RDF
        var itemElements = root.Descendants().Where(e => string.Equals(e.Name.LocalName, "item", StringComparison.OrdinalIgnoreCase));
        foreach (var item in itemElements)
        {
            var title = WebUtility.HtmlDecode(GetChildValue(item, "title")).Trim();
            if (string.IsNullOrEmpty(title)) continue;

            var link = GetChildValue(item, "link").Trim();
            if (string.IsNullOrEmpty(link))
            {
                link = GetChildValue(item, "guid").Trim();
            }

            var rawDate = GetChildValue(item, "pubDate");
            if (string.IsNullOrEmpty(rawDate)) rawDate = GetChildValue(item, "date");

            var desc = GetChildValue(item, "description");
            items.Add(new RawSyndicationItem(
                Title: title,
                Link: link,
                RawPublishedDate: rawDate,
                PublishedAtUtc: TryParseFeedDate(rawDate),
                Summary: CleanFeedSummary(desc)));
        }

        return items;
    }

    internal static OwnedVolumeSnapshot ExtractOwnedVolumes(Series series)
    {
        var numbers = new HashSet<float>();
        var sideStories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = new List<string>();
        var totalChapters = 0;

        foreach (var vol in series.Volumes.OrderBy(v => v.MinNumber))
        {
            totalChapters += vol.Chapters.Count;
            var isLooseLeaf = Math.Abs(vol.MinNumber - Parser.LooseLeafVolumeNumber) < 0.01f;
            var isSpecial = Math.Abs(vol.MaxNumber - Parser.SpecialVolumeNumber) < 0.01f;

            if (!isLooseLeaf && !isSpecial && vol.MinNumber > 0)
            {
                var start = (int)MathF.Floor(vol.MinNumber);
                var end = (int)MathF.Floor(Math.Max(vol.MinNumber, vol.MaxNumber));
                if (Math.Abs(vol.MinNumber - start) > 0.01f)
                {
                    numbers.Add(MathF.Round(vol.MinNumber, 2));
                }
                else
                {
                    for (var n = start; n <= Math.Min(end, start + 200); n++)
                    {
                        numbers.Add(n);
                    }
                }

                labels.Add($"{vol.Name}권");
            }

            foreach (var chap in vol.Chapters)
            {
                var titleText = !string.IsNullOrWhiteSpace(chap.TitleName) ? chap.TitleName : chap.Title;
                if (!string.IsNullOrWhiteSpace(titleText))
                {
                    var sideMatch = SideStoryRegex().Match(titleText);
                    if (sideMatch.Success)
                    {
                        var numPart = sideMatch.Groups[1].Value;
                        var sideLabel = string.IsNullOrEmpty(numPart) ? "외전" : $"외전 {numPart}";
                        if (sideStories.Add(sideLabel))
                        {
                            labels.Add(sideLabel);
                        }
                    }
                    else if (isLooseLeaf)
                    {
                        var volMatch = VolumeFromTextRegex().Match(titleText);
                        var rawNum = FirstNonEmpty(volMatch.Groups[1].Value, volMatch.Groups[2].Value, volMatch.Groups[3].Value);
                        if (float.TryParse(rawNum, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedVol) && parsedVol > 0)
                        {
                            if (numbers.Add(parsedVol))
                            {
                                labels.Add($"{rawNum}권");
                            }
                        }
                    }
                }
            }
        }

        var hasUnnumberedSingleBook = numbers.Count == 0 && sideStories.Count == 0 && totalChapters == 1;
        if (hasUnnumberedSingleBook)
        {
            labels.Add("단행본 1권");
        }

        var maxNum = numbers.Count > 0 ? numbers.Max() : (hasUnnumberedSingleBook ? 1f : 0f);
        return new OwnedVolumeSnapshot(numbers, sideStories, hasUnnumberedSingleBook, maxNum, labels);
    }

    private static bool IsCandidateOwned(ReleaseVolumeCandidate candidate, OwnedVolumeSnapshot owned)
    {
        if (candidate.IsSideStory)
        {
            if (owned.SideStories.Contains(candidate.VolumeLabel)) return true;
            if (candidate.VolumeLabel.StartsWith("외전 ", StringComparison.Ordinal) && owned.SideStories.Contains("외전") && owned.SideStories.Count == 1)
            {
                return false;
            }

            return false;
        }

        if (candidate.VolumeNumber is { } num)
        {
            if (owned.Numbers.Any(n => Math.Abs(n - num) < 0.01f)) return true;
            if (Math.Abs(num - 1f) < 0.01f && owned.HasUnnumberedSingleBook) return true;
            return false;
        }

        return owned.HasUnnumberedSingleBook || owned.Numbers.Contains(1f);
    }

    private static bool DoesDocMatchSeriesTitle(string normalizedQuery, string cleanTitle, string seriesTitle)
    {
        var normSeriesTitle = NormalizeBaseTitle(seriesTitle);
        if (!string.IsNullOrEmpty(normSeriesTitle) && string.Equals(normSeriesTitle, normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var strippedTitle = StripTrailingVolumeAndSubtitle(cleanTitle);
        var normStripped = NormalizeBaseTitle(strippedTitle);
        if (string.Equals(normStripped, normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var normFull = NormalizeBaseTitle(cleanTitle);
        if (!normFull.StartsWith(normalizedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remainder = normFull[normalizedQuery.Length..];
        if (remainder.Length == 0) return true;

        // Remainder must begin with a digit or side-story / edition marker, not another unrelated word (e.g. "해적" vs "해적왕")
        return char.IsDigit(remainder[0])
               || remainder.StartsWith("외전", StringComparison.Ordinal)
               || remainder.StartsWith("특별", StringComparison.Ordinal)
               || remainder.StartsWith("번외", StringComparison.Ordinal)
               || remainder.StartsWith("완결", StringComparison.Ordinal)
               || remainder.StartsWith("개정", StringComparison.Ordinal)
               || remainder.StartsWith("시즌", StringComparison.Ordinal)
               || remainder.StartsWith("부", StringComparison.Ordinal)
               || remainder.StartsWith("상", StringComparison.Ordinal)
               || remainder.StartsWith("중", StringComparison.Ordinal)
               || remainder.StartsWith("하", StringComparison.Ordinal)
               || remainder.StartsWith("vol", StringComparison.OrdinalIgnoreCase);
    }

    private static (float? VolumeNumber, bool IsSideStory, string VolumeLabel) ExtractVolumeDescriptor(
        string cleanTitle, string rawVol, string rawSeriesNo, string normalizedQuery)
    {
        var volTrim = (rawVol ?? string.Empty).Trim();

        // 1. Check side story in VOL or TITLE
        var sideInVol = SideStoryRegex().Match(volTrim);
        if (sideInVol.Success)
        {
            var n = sideInVol.Groups[1].Value;
            return (null, true, string.IsNullOrEmpty(n) ? "외전" : $"외전 {n}");
        }

        var sideInTitle = SideStoryRegex().Match(cleanTitle);
        if (sideInTitle.Success && !normalizedQuery.Contains("외전", StringComparison.Ordinal))
        {
            var n = sideInTitle.Groups[1].Value;
            return (null, true, string.IsNullOrEmpty(n) ? "외전" : $"외전 {n}");
        }

        // 2. Check explicit VOL field ("1", "2권", "14")
        var pureVol = PureVolumeFieldRegex().Match(volTrim);
        if (pureVol.Success && float.TryParse(pureVol.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var vNum) && vNum > 0)
        {
            return (vNum, false, $"{FormatVolNumber(vNum)}권");
        }

        var volInVolField = VolumeFromTextRegex().Match(volTrim);
        if (volInVolField.Success)
        {
            var raw = FirstNonEmpty(volInVolField.Groups[1].Value, volInVolField.Groups[2].Value, volInVolField.Groups[3].Value);
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var vfNum) && vfNum > 0)
            {
                return (vfNum, false, $"{FormatVolNumber(vfNum)}권");
            }
        }

        // 3. Check TITLE suffix
        var volInTitle = VolumeFromTextRegex().Match(cleanTitle);
        if (volInTitle.Success)
        {
            var raw = FirstNonEmpty(volInTitle.Groups[1].Value, volInTitle.Groups[2].Value, volInTitle.Groups[3].Value);
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var vtNum) && vtNum > 0)
            {
                return (vtNum, false, $"{FormatVolNumber(vtNum)}권");
            }
        }

        // 4. Check SERIES_NO if SERIES_TITLE matches query
        var pureSeriesNo = PureVolumeFieldRegex().Match((rawSeriesNo ?? string.Empty).Trim());
        if (pureSeriesNo.Success && float.TryParse(pureSeriesNo.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sNum) && sNum > 0)
        {
            return (sNum, false, $"{FormatVolNumber(sNum)}권");
        }

        return (null, false, "단행본");
    }

    private static string StripTrailingVolumeAndSubtitle(string title)
    {
        var s = title.Trim();
        var colonIdx = s.IndexOfAny([':', '：']);
        if (colonIdx > 1)
        {
            s = s[..colonIdx].Trim();
        }

        s = SideStoryRegex().Replace(s, string.Empty).Trim();
        s = VolumeFromTextRegex().Replace(s, string.Empty).Trim();
        return s.TrimEnd('-', '_', '.', ',', ' ');
    }

    private static string CleanDefaultSearchQuery(string seriesName)
    {
        var cleaned = LeadingCategoryTagRegex().Replace(seriesName ?? string.Empty, string.Empty).Trim();
        cleaned = Regex.Replace(cleaned, @"\s*(?:\((?:완결|연재중|소설|만화|웹소설|eBook)\)|\[(?:완결|연재중|소설|만화|웹소설|eBook)\])\s*$", string.Empty, RegexOptions.IgnoreCase);
        return cleaned.Trim();
    }

    private static string NormalizeBaseTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var stripped = LeadingCategoryTagRegex().Replace(value, string.Empty);
        var chars = stripped.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }

    private async Task<(List<RawSyndicationItem> Items, string? Error)> FetchRssFeedCachedAsync(
        ExternalRssFeedConfigDto feed, bool forceRefresh, CancellationToken ct)
    {
        if (!Uri.TryCreate(feed.Url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ([], "유효한 HTTP/HTTPS RSS 주소가 아닙니다.");
        }

        if (!forceRefresh && RssFeedCache.TryGetValue(feed.Url, out var cached) &&
            DateTime.UtcNow - cached.CachedAtUtc < RssCacheTtl)
        {
            return (cached.Items, cached.Error);
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.GetAsync(uri, ct);
            if (!response.IsSuccessStatusCode)
            {
                var err = $"HTTP {(int)response.StatusCode}";
                return ([], err);
            }

            var xml = await response.Content.ReadAsStringAsync(ct);
            var parsed = ParseSyndicationXml(xml);
            RssFeedCache[feed.Url] = (DateTime.UtcNow, parsed, null);
            return (parsed, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[ReleaseTracker] Failed fetching RSS feed '{FeedName}' ({Url})", feed.Name, feed.Url);
            return ([], ex.Message);
        }
    }

    private static List<(string NormalizedToken, string RawToken, SeriesMatchCandidate Series)> BuildSeriesMatchPatterns(
        IEnumerable<SeriesMatchCandidate> seriesList)
    {
        var patterns = new List<(string NormalizedToken, string RawToken, SeriesMatchCandidate Series)>();
        foreach (var s in seriesList)
        {
            foreach (var candidateName in new[] { s.Name, s.LocalizedName, s.OriginalName })
            {
                if (string.IsNullOrWhiteSpace(candidateName)) continue;
                var cleaned = CleanDefaultSearchQuery(candidateName);
                var norm = NormalizeBaseTitle(cleaned);
                if (norm.Length < 2) continue;
                // Require at least 4 chars for pure ASCII titles to avoid matching short English words
                if (norm.All(char.IsAscii) && norm.Length < 4) continue;
                patterns.Add((norm, cleaned, s));
            }
        }

        return patterns
            .OrderByDescending(p => p.NormalizedToken.Length)
            .ToList();
    }

    private static SeriesMatchCandidate? MatchFeedItemToSeries(
        string feedItemTitle,
        IReadOnlyList<(string NormalizedToken, string RawToken, SeriesMatchCandidate Series)> patterns)
    {
        if (string.IsNullOrWhiteSpace(feedItemTitle) || patterns.Count == 0) return null;
        var normItemTitle = NormalizeBaseTitle(feedItemTitle);
        if (normItemTitle.Length < 2) return null;

        foreach (var (token, _, series) in patterns)
        {
            if (normItemTitle.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return series;
            }
        }

        return null;
    }

    private static string StripFeedTitleNoise(string title)
    {
        var cleaned = LeadingCategoryTagRegex().Replace(title, string.Empty).Trim();
        return cleaned.Length > 60 ? cleaned[..60].Trim() : cleaned;
    }

    private static string BuildRidiSearchUrl(string query)
    {
        var q = string.IsNullOrWhiteSpace(query) ? string.Empty : query.Trim();
        return $"https://ridibooks.com/search?q={Uri.EscapeDataString(q)}";
    }

    private static List<ExternalRssFeedConfigDto> CleanRssFeeds(IEnumerable<ExternalRssFeedConfigDto>? feeds)
    {
        if (feeds == null) return [];
        var result = new List<ExternalRssFeedConfigDto>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in feeds)
        {
            var url = f.Url?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(url)) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            if (!seenUrls.Add(url)) continue;
            var name = string.IsNullOrWhiteSpace(f.Name) ? uri.Host : f.Name.Trim();
            var id = string.IsNullOrWhiteSpace(f.Id) ? Guid.NewGuid().ToString("N")[..8] : f.Id.Trim();
            result.Add(new ExternalRssFeedConfigDto
            {
                Id = id,
                Name = name,
                Url = url,
                Enabled = f.Enabled,
            });
        }

        return result;
    }

    private async Task<HashSet<int>> GetAccessibleLibraryIdsAsync(int userId, CancellationToken ct)
    {
        var ids = await unitOfWork.DataContext.AppUser
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .SelectMany(u => u.Libraries.Select(l => l.Id))
            .ToListAsync(ct);
        return ids.ToHashSet();
    }

    private async Task<Series?> LoadSeriesForReleaseCheckAsync(int seriesId, HashSet<int> accessibleLibraryIds, CancellationToken ct)
    {
        return await unitOfWork.DataContext.Series
            .AsNoTracking()
            .Include(s => s.Library)
            .Include(s => s.Metadata)
                .ThenInclude(m => m.People)
                .ThenInclude(p => p.Person)
            .Include(s => s.Volumes)
                .ThenInclude(v => v.Chapters)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == seriesId && accessibleLibraryIds.Contains(s.LibraryId), ct);
    }

    private async Task<List<ExternalRssFeedConfigDto>> LoadRssFeedsConfigAsync(CancellationToken ct)
    {
        var raw = await GetSettingValueAsync(ServerSettingKey.ExternalReleaseRssFeeds, ct);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<ExternalRssFeedConfigDto>>(raw) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private async Task<Dictionary<int, string>> LoadSeriesQueryOverridesAsync(CancellationToken ct)
    {
        var raw = await GetSettingValueAsync(ServerSettingKey.SeriesReleaseQueryOverrides, ct);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<int, string>>(raw) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private async Task<string> GetSettingValueAsync(ServerSettingKey key, CancellationToken ct)
    {
        var setting = await unitOfWork.DataContext.ServerSetting
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == key, ct);
        return setting?.Value ?? string.Empty;
    }

    private async Task UpsertSettingValueAsync(ServerSettingKey key, string value, CancellationToken ct)
    {
        var setting = await unitOfWork.DataContext.ServerSetting
            .FirstOrDefaultAsync(s => s.Key == key, ct);
        if (setting == null)
        {
            await unitOfWork.DataContext.ServerSetting.AddAsync(new ServerSetting
            {
                Key = key,
                Value = value
            }, ct);
        }
        else
        {
            setting.Value = value;
            unitOfWork.DataContext.Entry(setting).State = EntityState.Modified;
        }
    }

    private static string MaskApiKey(string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey)) return string.Empty;
        if (apiKey.Length <= 8) return new string('*', apiKey.Length);
        return $"{apiKey[..4]}...{apiKey[^4..]}";
    }

    private static string? TryGetString(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var val)) return null;
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
            _ => null
        };
    }

    private static DateTime? ParseCompactDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length >= 8 &&
            DateTime.TryParseExact(digits[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt;
        }

        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var general) ? general : null;
    }

    private static string FormatDateString(string? raw, DateTime? parsed)
    {
        if (parsed.HasValue) return parsed.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return raw?.Trim() ?? string.Empty;
    }

    private static string FormatVolNumber(float value)
    {
        var rounded = MathF.Round(value);
        return MathF.Abs(value - rounded) < 0.01f
            ? ((int)rounded).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
    }

    private static string GetChildValue(XElement parent, string localName)
    {
        return parent.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))?.Value ?? string.Empty;
    }

    private static DateTimeOffset? TryParseFeedDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            ? dto.ToUniversalTime()
            : null;
    }

    private static string CleanFeedSummary(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = WebUtility.HtmlDecode(HtmlTagRegex().Replace(html, " "));
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 220 ? text[..220].Trim() + "…" : text;
    }

    public sealed record NlkRawDoc(
        string Title,
        string Vol,
        string SeriesTitle,
        string SeriesNo,
        string Author,
        string Publisher,
        string PublishPredate,
        string EaIsbn,
        string SetIsbn,
        string Form,
        string AddCode = "",
        string Kdc = "");

    public sealed record RawSyndicationItem(
        string Title,
        string Link,
        string RawPublishedDate,
        DateTimeOffset? PublishedAtUtc,
        string Summary);

    public sealed record OwnedVolumeSnapshot(
        HashSet<float> Numbers,
        HashSet<string> SideStories,
        bool HasUnnumberedSingleBook,
        float MaxNumber,
        List<string> DisplayLabels);

    private sealed record ReleaseVolumeCandidate(
        string Key,
        float? VolumeNumber,
        bool IsSideStory,
        string VolumeLabel,
        string Title,
        string Author,
        string Publisher,
        string Isbn,
        DateTime? PublishDate,
        string RawDateString,
        bool IsEbook);

    private sealed record SeriesMatchCandidate(
        int Id,
        int LibraryId,
        string Name,
        string? LocalizedName,
        string? OriginalName);
}
