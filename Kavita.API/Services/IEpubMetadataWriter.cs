using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kavita.Models.DTOs;

namespace Kavita.API.Services;

public sealed record EpubCreatorsInput
{
    public IReadOnlyList<string> Writers { get; init; } = [];
    public IReadOnlyList<string> Translators { get; init; } = [];
    public IReadOnlyList<string> Editors { get; init; } = [];
    public IReadOnlyList<string> Illustrators { get; init; } = [];
    public IReadOnlyList<string> CoverArtists { get; init; } = [];
    public IReadOnlyList<string> Colorists { get; init; } = [];
}

public sealed record EpubMetadataWriteRequest
{
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? Language { get; init; }
    public bool UpdateReleaseDate { get; init; }
    public DateTime? ReleaseDate { get; init; }
    public IReadOnlyList<string>? Publishers { get; init; }
    public EpubCreatorsInput? Creators { get; init; }
    public IReadOnlyList<string>? Subjects { get; init; }
    public string? Isbn { get; init; }
    public string? SeriesName { get; init; }
    public string? SeriesSortName { get; init; }
    public string? VolumeIndex { get; init; }
    public bool ForceStandalone { get; init; }
    public string? CoverImagePath { get; init; }
}

public interface IEpubMetadataWriter
{
    void EnqueueChapterMetadataWrite(int chapterId);
    void EnqueueSeriesMetadataWrite(int seriesId, bool includeSeriesMetadata);
    void EnqueueChapterCoverWrite(int chapterId);

    Task WriteChapterMetadataAsync(int chapterId, long expectedVersion = 0, CancellationToken ct = default);
    Task WriteSeriesMetadataAsync(int seriesId, bool includeSeriesMetadata = true, long expectedVersion = 0, CancellationToken ct = default);
    Task WriteChapterCoverAsync(int chapterId, long expectedVersion = 0, CancellationToken ct = default);

    Task<ChapterEpubSeriesInfoDto?> GetChapterEpubSeriesInfoAsync(int chapterId, CancellationToken ct = default);
    Task<bool> ApplyChapterMetadataAndRegroupIfNeededAsync(int chapterId, string? epubSeriesName, string? epubVolumeIndex, CancellationToken ct = default);
    Task<int?> MergeSeriesIntoExistingAsync(int sourceSeriesId, string targetSeriesName, CancellationToken ct = default);
    Task<int> BatchMergeSeriesAsync(int libraryId, string targetSeriesName, IReadOnlyCollection<int> seriesIds, CancellationToken ct = default);
    Task<int> HealGarbledEntitiesOnStartupAsync(CancellationToken ct = default);

    Task<bool> WriteMetadataToFileAsync(string epubPath, EpubMetadataWriteRequest request,
        string? backupDestinationPath = null, CancellationToken ct = default);
}
