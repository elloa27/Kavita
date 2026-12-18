using System.Collections.Generic;

namespace Kavita.Models.DTOs;

#nullable enable

public sealed record LibrarySeriesCandidateDto
{
    public int SeriesId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string SuggestedVolumeIndex { get; init; } = string.Empty;
}

public sealed record ChapterEpubSeriesInfoDto
{
    public bool WriteMetadataEnabled { get; init; }
    public string SeriesName { get; init; } = string.Empty;
    public string VolumeIndex { get; init; } = string.Empty;
    public string SuggestedBaseSeriesName { get; init; } = string.Empty;
    public string SuggestedVolumeIndex { get; init; } = string.Empty;
    public IList<string> ExistingLibrarySeriesNames { get; init; } = [];
    public IList<LibrarySeriesCandidateDto> LibrarySeriesCandidates { get; init; } = [];
}

public sealed record UpdateChapterEpubSeriesDto
{
    public int ChapterId { get; init; }
    public string SeriesName { get; init; } = string.Empty;
    public string VolumeIndex { get; init; } = string.Empty;
}

public sealed record BatchMergeSeriesDto
{
    public int LibraryId { get; init; }
    public string TargetSeriesName { get; init; } = string.Empty;
    public IList<int> SeriesIds { get; init; } = [];
}

public sealed record EnableLibraryEpubWriteDto
{
    public int LibraryId { get; init; }
}
