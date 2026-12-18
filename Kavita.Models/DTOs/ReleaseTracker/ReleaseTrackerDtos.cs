using System;
using System.Collections.Generic;

namespace Kavita.Models.DTOs.Releases;

#nullable enable

public sealed record ExternalRssFeedConfigDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
}

public sealed record ReleaseTrackerSettingsDto
{
    public bool HasNlkApiKey { get; init; }
    public string MaskedNlkApiKey { get; init; } = string.Empty;
    public bool IncludePaperBooks { get; init; }
    public IList<ExternalRssFeedConfigDto> RssFeeds { get; init; } = [];
}

public sealed record UpdateReleaseTrackerSettingsDto
{
    public string? NlkApiKey { get; init; }
    public bool KeepExistingApiKey { get; init; } = true;
    public bool IncludePaperBooks { get; init; }
    public IList<ExternalRssFeedConfigDto> RssFeeds { get; init; } = [];
}

public sealed record TestNlkApiKeyRequestDto
{
    public string? NlkApiKey { get; init; }
}

public sealed record NlkTestResultDto
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public int SampleTotalCount { get; init; }
}

public sealed record ReleaseVolumeItemDto
{
    public string VolumeLabel { get; init; } = string.Empty;
    public float? VolumeNumber { get; init; }
    public bool IsSideStory { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string Isbn { get; init; } = string.Empty;
    public string PublishDate { get; init; } = string.Empty;
    public bool IsEbook { get; init; } = true;
    public bool IsOwned { get; init; }
    /// <summary>
    /// "owned" | "missing" | "new" | "upcoming"
    /// </summary>
    public string Status { get; init; } = "new";
    public string RidiSearchUrl { get; init; } = string.Empty;
}

public sealed record RssMatchedItemDto
{
    public string FeedId { get; init; } = string.Empty;
    public string FeedName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Link { get; init; } = string.Empty;
    public string PublishedAt { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public int? MatchedSeriesId { get; init; }
    public string? MatchedSeriesName { get; init; }
    public int? MatchedLibraryId { get; init; }
    public string RidiSearchUrl { get; init; } = string.Empty;
}

public sealed record SeriesReleaseCheckDto
{
    public int SeriesId { get; init; }
    public int LibraryId { get; init; }
    public string LibraryName { get; init; } = string.Empty;
    public string SeriesName { get; init; } = string.Empty;
    public string SearchQuery { get; init; } = string.Empty;
    public string CustomQueryOverride { get; init; } = string.Empty;
    public bool HasNlkApiKey { get; init; }
    public string? ErrorMessage { get; init; }
    public IList<string> OwnedVolumeLabels { get; init; } = [];
    public float MaxOwnedVolume { get; init; }
    public float LatestPublishedVolume { get; init; }
    public int MissingCount { get; init; }
    public int NewCount { get; init; }
    public int UpcomingCount { get; init; }
    public IList<ReleaseVolumeItemDto> Items { get; init; } = [];
    public IList<RssMatchedItemDto> MatchedRssItems { get; init; } = [];
    public DateTime CheckedAtUtc { get; init; }
    public string SeriesRidiSearchUrl { get; init; } = string.Empty;
}

public sealed record LibraryReleaseScanResultDto
{
    public bool HasNlkApiKey { get; init; }
    public int ScannedSeriesCount { get; init; }
    public int SeriesWithUpdatesCount { get; init; }
    public string? ErrorMessage { get; init; }
    public IList<SeriesReleaseCheckDto> SeriesResults { get; init; } = [];
}

public sealed record RssFeedResponseDto
{
    public int ConfiguredFeedCount { get; init; }
    public int TotalItems { get; init; }
    public int MatchedItemsCount { get; init; }
    public IList<string> Errors { get; init; } = [];
    public IList<RssMatchedItemDto> Items { get; init; } = [];
}

public sealed record UpdateSeriesReleaseQueryDto
{
    public int SeriesId { get; init; }
    public string SearchQuery { get; init; } = string.Empty;
}
