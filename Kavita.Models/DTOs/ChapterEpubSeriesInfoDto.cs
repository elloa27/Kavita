using System.Collections.Generic;

namespace Kavita.Models.DTOs;

#nullable enable

public sealed record ChapterEpubSeriesInfoDto
{
    public bool WriteMetadataEnabled { get; init; }
    public string SeriesName { get; init; } = string.Empty;
    public string VolumeIndex { get; init; } = string.Empty;
    public IList<string> ExistingLibrarySeriesNames { get; init; } = [];
}

public sealed record UpdateChapterEpubSeriesDto
{
    public int ChapterId { get; init; }
    public string SeriesName { get; init; } = string.Empty;
    public string VolumeIndex { get; init; } = string.Empty;
}
