using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Hangfire;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.Common.Extensions;
using Kavita.Common.Helpers;
using Kavita.Models.DTOs;
using Kavita.Models.Entities;
using Kavita.Models.Entities.Enums;
using Kavita.Models.Entities.Person;
using Kavita.Services.Helpers;
using Kavita.Services.Scanner;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nager.ArticleNumber;
using NetVips;
using VersOne.Epub;

namespace Kavita.Services.Metadata;

public partial class EpubMetadataWriter(
    IUnitOfWork unitOfWork,
    IDirectoryService directoryService,
    IEpubMetadataSettingsService epubSettingsService,
    ICacheService cacheService,
    ILogger<EpubMetadataWriter> logger) : IEpubMetadataWriter
{
    [GeneratedRegex(@"^(?<base>.+?)(?:[\s\-_]+(?:제?\s*(?<v1>\d+(?:\.\d+)?)\s*(?:권|巻)|(?:vol\.?|volume|v)\s*(?<v2>\d+(?:\.\d+)?)|[\(\[](?<v3>\d+(?:\.\d+)?)[\)\]]|(?<v4>\d{1,3})))(?:\s*(?:\((?:완결|완)\)|\[(?:완결|완)\]))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingBookVolumeRegex();
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> ManagedMarcRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "aut", "author", "creator", "cre",
        "trl", "translator",
        "edt", "editor",
        "ill", "illustrator",
        "art", "artist",
        "clr", "colorist"
    };

    private static readonly HashSet<string> PublisherMarcRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "pbl", "publisher"
    };

    private static long _versionSequence;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, long> PendingChapterVersions = new();
    private static readonly ConcurrentDictionary<int, long> CompletedChapterVersions = new();
    private static readonly ConcurrentDictionary<int, long> PendingSeriesVersions = new();
    private static readonly ConcurrentDictionary<int, long> CompletedSeriesVersions = new();
    private static readonly ConcurrentDictionary<int, bool> PendingSeriesIncludeMetadata = new();
    private static readonly ConcurrentDictionary<int, long> PendingCoverVersions = new();
    private static readonly ConcurrentDictionary<int, long> CompletedCoverVersions = new();

    public void EnqueueChapterMetadataWrite(int chapterId)
    {
        if (chapterId <= 0) return;
        var version = Interlocked.Increment(ref _versionSequence);
        UpdateMaxVersion(PendingChapterVersions, chapterId, version);
        BackgroundJob.Enqueue<IEpubMetadataWriter>(w => w.WriteChapterMetadataAsync(chapterId, version, CancellationToken.None));
    }

    public void EnqueueSeriesMetadataWrite(int seriesId, bool includeSeriesMetadata)
    {
        if (seriesId <= 0) return;
        if (includeSeriesMetadata)
        {
            PendingSeriesIncludeMetadata[seriesId] = true;
        }
        else
        {
            PendingSeriesIncludeMetadata.TryAdd(seriesId, false);
        }

        var version = Interlocked.Increment(ref _versionSequence);
        UpdateMaxVersion(PendingSeriesVersions, seriesId, version);
        BackgroundJob.Enqueue<IEpubMetadataWriter>(w =>
            w.WriteSeriesMetadataAsync(seriesId, includeSeriesMetadata, version, CancellationToken.None));
    }

    public void EnqueueChapterCoverWrite(int chapterId)
    {
        if (chapterId <= 0) return;
        var version = Interlocked.Increment(ref _versionSequence);
        UpdateMaxVersion(PendingCoverVersions, chapterId, version);
        BackgroundJob.Enqueue<IEpubMetadataWriter>(w => w.WriteChapterCoverAsync(chapterId, version, CancellationToken.None));
    }

    public async Task WriteChapterMetadataAsync(int chapterId, long expectedVersion = 0, CancellationToken ct = default)
    {
        if (expectedVersion > 0 && CompletedChapterVersions.GetValueOrDefault(chapterId) >= expectedVersion)
        {
            return;
        }

        var runVersion = expectedVersion > 0
            ? Math.Max(expectedVersion, PendingChapterVersions.GetValueOrDefault(chapterId))
            : 0;

        var chapter = await LoadChapterGraphAsync(chapterId, ct);
        if (chapter == null) return;

        var series = chapter.Volume.Series;
        var library = series.Library;
        if (library.Type != LibraryType.Book) return;

        var (writeEnabled, backupEnabled) = await epubSettingsService.GetLibrarySettingsAsync(library.Id, ct);
        if (!writeEnabled) return;

        var epubFiles = chapter.Files
            .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
            .ToList();
        if (epubFiles.Count == 0) return;

        var request = BuildChapterWriteRequest(chapter, chapter.Volume, series);
        var anyWritten = false;

        foreach (var mangaFile in epubFiles)
        {
            var backupPath = backupEnabled ? ResolveBackupPath(library, mangaFile) : null;
            if (await WriteMetadataToFileAsync(mangaFile.FilePath, request, backupPath, ct))
            {
                UpdateMangaFileTimestamps(mangaFile, chapter, series);
                anyWritten = true;
            }
        }

        if (anyWritten)
        {
            await unitOfWork.CommitAsync(ct);
            cacheService.CleanupChapters([chapter.Id]);
        }

        if (runVersion > 0)
        {
            UpdateMaxVersion(CompletedChapterVersions, chapterId, runVersion);
        }
    }

    public async Task WriteSeriesMetadataAsync(int seriesId, bool includeSeriesMetadata = true, long expectedVersion = 0,
        CancellationToken ct = default)
    {
        if (expectedVersion > 0 && CompletedSeriesVersions.GetValueOrDefault(seriesId) >= expectedVersion)
        {
            return;
        }

        var runVersion = expectedVersion > 0
            ? Math.Max(expectedVersion, PendingSeriesVersions.GetValueOrDefault(seriesId))
            : 0;
        if (expectedVersion > 0 && PendingSeriesIncludeMetadata.TryRemove(seriesId, out var latchedInclude))
        {
            includeSeriesMetadata |= latchedInclude;
        }

        var series = await LoadSeriesGraphAsync(seriesId, ct);
        if (series == null || series.Library.Type != LibraryType.Book) return;

        var (writeEnabled, backupEnabled) = await epubSettingsService.GetLibrarySettingsAsync(series.LibraryId, ct);
        if (!writeEnabled) return;

        var allChapters = series.Volumes.SelectMany(v => v.Chapters).ToList();
        var updatedChapterIds = new List<int>();
        var anyDbChanges = false;

        if (includeSeriesMetadata && series.Metadata != null)
        {
            anyDbChanges |= await SyncUnlockedChapterFieldsFromSeriesAsync(series, allChapters, ct);
        }

        foreach (var volume in series.Volumes)
        {
            foreach (var chapter in volume.Chapters)
            {
                var epubFiles = chapter.Files
                    .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
                    .ToList();
                if (epubFiles.Count == 0) continue;

                var request = BuildSeriesWriteRequestForChapter(series, volume, chapter, includeSeriesMetadata, allChapters);
                var chapterWritten = false;

                foreach (var mangaFile in epubFiles)
                {
                    var backupPath = backupEnabled ? ResolveBackupPath(series.Library, mangaFile) : null;
                    if (await WriteMetadataToFileAsync(mangaFile.FilePath, request, backupPath, ct))
                    {
                        UpdateMangaFileTimestamps(mangaFile, chapter, series);
                        chapterWritten = true;
                        anyDbChanges = true;
                    }
                }

                if (chapterWritten)
                {
                    updatedChapterIds.Add(chapter.Id);
                }
            }
        }

        if (updatedChapterIds.Count > 0 && !string.Equals(series.OriginalName, series.Name, StringComparison.Ordinal))
        {
            series.OriginalName = series.Name;
            series.NormalizedOriginalName = series.NormalizedName;
            unitOfWork.SeriesRepository.Update(series);
            anyDbChanges = true;
        }

        if (anyDbChanges)
        {
            await unitOfWork.CommitAsync(ct);
        }

        if (updatedChapterIds.Count > 0)
        {
            cacheService.CleanupChapters(updatedChapterIds.ToArray());
        }

        if (runVersion > 0)
        {
            UpdateMaxVersion(CompletedSeriesVersions, seriesId, runVersion);
        }
    }

    public async Task WriteChapterCoverAsync(int chapterId, long expectedVersion = 0, CancellationToken ct = default)
    {
        if (expectedVersion > 0 && CompletedCoverVersions.GetValueOrDefault(chapterId) >= expectedVersion)
        {
            return;
        }

        var runVersion = expectedVersion > 0
            ? Math.Max(expectedVersion, PendingCoverVersions.GetValueOrDefault(chapterId))
            : 0;

        var chapter = await LoadChapterGraphAsync(chapterId, ct);
        if (chapter?.CoverImageFile == null || string.IsNullOrWhiteSpace(chapter.CoverImageFile.FileName)) return;

        var series = chapter.Volume.Series;
        var library = series.Library;
        if (library.Type != LibraryType.Book) return;

        var (writeEnabled, backupEnabled) = await epubSettingsService.GetLibrarySettingsAsync(library.Id, ct);
        if (!writeEnabled) return;

        var coverPath = Path.Join(directoryService.CoverImageDirectory, Path.GetFileName(chapter.CoverImageFile.FileName));
        if (!File.Exists(coverPath))
        {
            logger.LogWarning("[EpubMetadataWriter] Cover file {CoverPath} not found for Chapter {ChapterId}", coverPath, chapterId);
            return;
        }

        var epubFiles = chapter.Files
            .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
            .ToList();
        if (epubFiles.Count == 0) return;

        var request = new EpubMetadataWriteRequest { CoverImagePath = coverPath };
        var anyWritten = false;

        foreach (var mangaFile in epubFiles)
        {
            var backupPath = backupEnabled ? ResolveBackupPath(library, mangaFile) : null;
            if (await WriteMetadataToFileAsync(mangaFile.FilePath, request, backupPath, ct))
            {
                UpdateMangaFileTimestamps(mangaFile, chapter, series);
                anyWritten = true;
            }
        }

        if (anyWritten)
        {
            await unitOfWork.CommitAsync(ct);
            cacheService.CleanupChapters([chapter.Id]);
        }

        if (runVersion > 0)
        {
            UpdateMaxVersion(CompletedCoverVersions, chapterId, runVersion);
        }
    }

    public async Task<ChapterEpubSeriesInfoDto?> GetChapterEpubSeriesInfoAsync(int chapterId, CancellationToken ct = default)
    {
        var chapter = await LoadChapterGraphAsync(chapterId, ct);
        if (chapter == null) return null;

        var series = chapter.Volume.Series;
        if (series.Library.Type != LibraryType.Book)
        {
            return new ChapterEpubSeriesInfoDto { WriteMetadataEnabled = false };
        }

        var writeEnabled = await epubSettingsService.IsWriteEnabledForLibraryAsync(series.LibraryId, ct);
        var totalChaptersInSeries = await unitOfWork.DataContext.Chapter
            .AsNoTracking()
            .CountAsync(c => c.Volume.SeriesId == series.Id, ct);

        var (currentSeriesName, currentVolumeIndex, isGrouped) =
            GetCurrentChapterSeriesState(chapter, chapter.Volume, series, totalChaptersInSeries);

        var (suggestedBase, suggestedVol) = ExtractSuggestedBaseAndVolume(chapter, chapter.Volume, series.Name);

        var otherSeriesRows = await unitOfWork.DataContext.Series
            .AsNoTracking()
            .Where(s => s.LibraryId == series.LibraryId)
            .OrderBy(s => s.Name)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync(ct);

        var existingNames = otherSeriesRows
            .Where(s => isGrouped || s.Id != series.Id)
            .Select(s => s.Name)
            .Distinct()
            .ToList();

        var normBase = !EpubEncodingHelper.IsGarbledWithReplacementChars(suggestedBase)
            ? suggestedBase.ToNormalized()
            : string.Empty;

        var candidates = otherSeriesRows
            .Where(s => s.Id != series.Id)
            .Select(s =>
            {
                var (_, volGuess) = SplitTitleIntoBaseAndVolume(s.Name);
                var similarity = ComputePrefixSimilarity(normBase, s.Name.ToNormalized());
                return (Similarity: similarity, Dto: new LibrarySeriesCandidateDto
                {
                    SeriesId = s.Id,
                    Name = s.Name,
                    SuggestedVolumeIndex = volGuess ?? string.Empty,
                });
            })
            .OrderByDescending(x => x.Similarity)
            .ThenBy(x => x.Dto.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => x.Dto)
            .ToList();

        return new ChapterEpubSeriesInfoDto
        {
            WriteMetadataEnabled = writeEnabled,
            SeriesName = currentSeriesName,
            VolumeIndex = currentVolumeIndex,
            SuggestedBaseSeriesName = EpubEncodingHelper.IsGarbledWithReplacementChars(suggestedBase) ? string.Empty : suggestedBase,
            SuggestedVolumeIndex = suggestedVol ?? string.Empty,
            ExistingLibrarySeriesNames = existingNames,
            LibrarySeriesCandidates = candidates,
        };
    }

    public async Task<bool> ApplyChapterMetadataAndRegroupIfNeededAsync(int chapterId, string? epubSeriesName,
        string? epubVolumeIndex, CancellationToken ct = default)
    {
        if (epubSeriesName == null && epubVolumeIndex == null)
        {
            EnqueueChapterMetadataWrite(chapterId);
            return false;
        }

        var chapter = await LoadChapterGraphAsync(chapterId, ct);
        if (chapter == null) return false;

        var series = chapter.Volume.Series;
        var library = series.Library;
        if (library.Type != LibraryType.Book) return false;

        var (writeEnabled, backupEnabled) = await epubSettingsService.GetLibrarySettingsAsync(library.Id, ct);
        if (!writeEnabled) return false;

        var epubFiles = chapter.Files
            .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
            .ToList();
        if (epubFiles.Count == 0) return false;

        var totalChaptersInSeries = await unitOfWork.DataContext.Chapter
            .AsNoTracking()
            .CountAsync(c => c.Volume.SeriesId == series.Id, ct);

        var (currentSeriesName, currentVolumeIndex, _) =
            GetCurrentChapterSeriesState(chapter, chapter.Volume, series, totalChaptersInSeries);

        var targetSeriesName = (epubSeriesName ?? currentSeriesName).Trim();
        var requestedVolIndex = (epubVolumeIndex ?? currentVolumeIndex).Trim();

        Series? existingTargetSeries = null;
        string effectiveSeriesName;
        string effectiveVolIndex;

        if (string.IsNullOrEmpty(targetSeriesName))
        {
            effectiveSeriesName = string.Empty;
            effectiveVolIndex = string.Empty;
        }
        else
        {
            existingTargetSeries = await FindExistingSeriesByTargetNameAsync(library.Id, targetSeriesName, excludeSeriesId: null, ct);
            effectiveSeriesName = existingTargetSeries?.Name ?? targetSeriesName;

            if (!string.IsNullOrEmpty(requestedVolIndex))
            {
                effectiveVolIndex = requestedVolIndex;
            }
            else
            {
                var inferredVol = ExtractLikelyVolumeIndexFromBook(chapter, chapter.Volume, series.Name);
                effectiveVolIndex = !string.IsNullOrEmpty(inferredVol)
                    ? inferredVol
                    : await NextAvailableVolumeIndexAsync(library.Id, existingTargetSeries, series.Id, chapter.Id, ct);
            }
        }

        var regroupNeeded = !string.Equals(effectiveSeriesName, currentSeriesName, StringComparison.Ordinal) ||
                            !string.Equals(effectiveVolIndex, currentVolumeIndex, StringComparison.Ordinal);

        if (!regroupNeeded)
        {
            EnqueueChapterMetadataWrite(chapterId);
            return false;
        }

        var baseRequest = BuildChapterWriteRequest(chapter, chapter.Volume, series);
        var repairedTitle = ResolveCleanTitleForRegroupedChapter(chapter, epubFiles[0].FilePath, effectiveSeriesName, effectiveVolIndex);
        if (!string.IsNullOrWhiteSpace(repairedTitle))
        {
            baseRequest = baseRequest with { Title = repairedTitle };
        }

        var request = string.IsNullOrEmpty(effectiveSeriesName)
            ? baseRequest with
            {
                SeriesName = string.Empty,
                SeriesSortName = null,
                VolumeIndex = string.Empty,
                ForceStandalone = true,
            }
            : baseRequest with
            {
                SeriesName = effectiveSeriesName,
                SeriesSortName = existingTargetSeries?.SortName,
                VolumeIndex = effectiveVolIndex,
                ForceStandalone = false,
            };

        var updatedChapterIds = new List<int>();
        var anyWritten = false;

        foreach (var mangaFile in epubFiles)
        {
            var backupPath = backupEnabled ? ResolveBackupPath(library, mangaFile) : null;
            if (await WriteMetadataToFileAsync(mangaFile.FilePath, request, backupPath, ct))
            {
                MarkMangaFileDirtyForRescan(mangaFile);
                anyWritten = true;
            }
        }

        if (!anyWritten) return false;
        updatedChapterIds.Add(chapter.Id);

        if (existingTargetSeries != null && existingTargetSeries.Id != series.Id)
        {
            var targetUpdatedIds = await EnsureTargetSeriesPreparedForMergeAsync(
                existingTargetSeries.Id, backupEnabled, promoteSingleLooseLeafToVolOne: effectiveVolIndex != "1", ct);
            updatedChapterIds.AddRange(targetUpdatedIds);
        }

        await unitOfWork.CommitAsync(ct);
        cacheService.CleanupChapters(updatedChapterIds.Distinct().ToArray());
        TryEnqueueLibraryRescan(library.Id);
        return true;
    }

    public async Task<int?> MergeSeriesIntoExistingAsync(int sourceSeriesId, string targetSeriesName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetSeriesName)) return null;

        var sourceSeries = await LoadSeriesGraphAsync(sourceSeriesId, ct);
        if (sourceSeries == null || sourceSeries.Library.Type != LibraryType.Book) return null;

        var (writeEnabled, backupEnabled) = await epubSettingsService.GetLibrarySettingsAsync(sourceSeries.LibraryId, ct);
        if (!writeEnabled) return null;

        var targetStub = await FindExistingSeriesByTargetNameAsync(
            sourceSeries.LibraryId, targetSeriesName.Trim(), excludeSeriesId: sourceSeriesId, ct);
        if (targetStub == null) return null;

        var targetSeries = await LoadSeriesGraphAsync(targetStub.Id, ct);
        if (targetSeries == null) return null;

        var updatedChapterIds = new List<int>();
        var promotedIds = await EnsureTargetSeriesPreparedForMergeAsync(
            targetSeries.Id, backupEnabled, promoteSingleLooseLeafToVolOne: true, ct);
        updatedChapterIds.AddRange(promotedIds);

        var usedVolumes = targetSeries.Volumes
            .Where(v => !v.MinNumber.Is(Parser.LooseLeafVolumeNumber) && !v.MaxNumber.Is(Parser.SpecialVolumeNumber) && v.MinNumber > 0)
            .Select(v => v.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (promotedIds.Count > 0 && usedVolumes.Count == 0)
        {
            var targetFirstChap = targetSeries.Volumes.SelectMany(v => v.Chapters).FirstOrDefault();
            var targetFirstVol = targetSeries.Volumes.FirstOrDefault();
            var promotedVol = targetFirstChap != null && targetFirstVol != null
                ? ExtractLikelyVolumeIndexFromBook(targetFirstChap, targetFirstVol, targetSeries.Name) ?? "1"
                : "1";
            usedVolumes.Add(promotedVol);
        }

        var maxTargetVol = usedVolumes
            .Select(v => float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0f)
            .DefaultIfEmpty(0f)
            .Max();
        var nextVol = Math.Max(1, (int)MathF.Floor(maxTargetVol) + 1);

        var orderedSourceChapters = sourceSeries.Volumes
            .OrderBy(v => v.MinNumber.Is(Parser.LooseLeafVolumeNumber) ? float.MaxValue : v.MinNumber)
            .SelectMany(v => v.Chapters.OrderBy(c => c.SortOrder).ThenBy(c => c.Id).Select(c => (Volume: v, Chapter: c)))
            .ToList();

        var anySourceWritten = false;
        foreach (var (volume, chapter) in orderedSourceChapters)
        {
            var epubFiles = chapter.Files
                .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
                .ToList();
            if (epubFiles.Count == 0) continue;

            var candidateVol = ExtractLikelyVolumeIndexFromBook(chapter, volume, sourceSeries.Name);
            string assignedVol;
            if (!string.IsNullOrEmpty(candidateVol) && usedVolumes.Add(candidateVol))
            {
                assignedVol = candidateVol;
            }
            else
            {
                while (!usedVolumes.Add(nextVol.ToString(CultureInfo.InvariantCulture)))
                {
                    nextVol++;
                }

                assignedVol = nextVol.ToString(CultureInfo.InvariantCulture);
                nextVol++;
            }

            var repairedTitle = ResolveCleanTitleForRegroupedChapter(chapter, epubFiles[0].FilePath, targetSeries.Name, assignedVol);
            var request = new EpubMetadataWriteRequest
            {
                Title = repairedTitle,
                SeriesName = targetSeries.Name,
                SeriesSortName = targetSeries.SortName,
                VolumeIndex = assignedVol,
                ForceStandalone = false,
            };

            var chapterWritten = false;
            foreach (var mangaFile in epubFiles)
            {
                var backupPath = backupEnabled ? ResolveBackupPath(sourceSeries.Library, mangaFile) : null;
                if (await WriteMetadataToFileAsync(mangaFile.FilePath, request, backupPath, ct))
                {
                    MarkMangaFileDirtyForRescan(mangaFile);
                    chapterWritten = true;
                    anySourceWritten = true;
                }
            }

            if (chapterWritten)
            {
                updatedChapterIds.Add(chapter.Id);
            }
        }

        if (!anySourceWritten) return null;

        await unitOfWork.CommitAsync(ct);
        cacheService.CleanupChapters(updatedChapterIds.Distinct().ToArray());
        TryEnqueueLibraryRescan(sourceSeries.LibraryId);
        return targetSeries.Id;
    }

    public async Task<int> BatchMergeSeriesAsync(int libraryId, string targetSeriesName,
        IReadOnlyCollection<int> seriesIds, CancellationToken ct = default)
    {
        var trimmedTarget = targetSeriesName?.Trim() ?? string.Empty;
        if (libraryId <= 0 || string.IsNullOrEmpty(trimmedTarget) || seriesIds.Count == 0) return 0;

        var (_, backupEnabled) = await epubSettingsService.GetLibrarySettingsAsync(libraryId, ct);
        var existingTarget = await FindExistingSeriesByTargetNameAsync(libraryId, trimmedTarget, excludeSeriesId: null, ct);
        var effectiveSeriesName = existingTarget?.Name ?? trimmedTarget;
        var effectiveSortName = existingTarget?.SortName;

        var allTargetIds = seriesIds.ToHashSet();
        if (existingTarget != null)
        {
            allTargetIds.Add(existingTarget.Id);
        }

        var loadedSeriesList = new List<Series>();
        foreach (var sid in allTargetIds)
        {
            var s = await LoadSeriesGraphAsync(sid, ct);
            if (s != null && s.LibraryId == libraryId && s.Library.Type == LibraryType.Book)
            {
                loadedSeriesList.Add(s);
            }
        }

        if (loadedSeriesList.Count == 0) return 0;

        var chapterItems = loadedSeriesList
            .SelectMany(s => s.Volumes.SelectMany(v => v.Chapters.Select(c =>
            {
                var inferred = ExtractLikelyVolumeIndexFromBook(c, v, s.Name);
                var parsedNum = float.TryParse(inferred, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n > 0
                    ? n
                    : (float?)null;
                return (Series: s, Volume: v, Chapter: c, InferredVol: inferred, ParsedNum: parsedNum);
            })))
            .OrderBy(x => x.ParsedNum ?? float.MaxValue)
            .ThenBy(x => x.Series.SortName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.Chapter.SortOrder)
            .ThenBy(x => x.Chapter.Id)
            .ToList();

        var usedVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSequential = 1;
        var updatedChapterIds = new List<int>();
        var filesWritten = 0;

        foreach (var item in chapterItems)
        {
            var epubFiles = item.Chapter.Files
                .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
                .ToList();
            if (epubFiles.Count == 0) continue;

            string assignedVol;
            if (!string.IsNullOrEmpty(item.InferredVol) && usedVolumes.Add(item.InferredVol))
            {
                assignedVol = item.InferredVol;
            }
            else
            {
                while (!usedVolumes.Add(nextSequential.ToString(CultureInfo.InvariantCulture)))
                {
                    nextSequential++;
                }

                assignedVol = nextSequential.ToString(CultureInfo.InvariantCulture);
                nextSequential++;
            }

            var repairedTitle = ResolveCleanTitleForRegroupedChapter(item.Chapter, epubFiles[0].FilePath, effectiveSeriesName, assignedVol);
            var req = new EpubMetadataWriteRequest
            {
                Title = repairedTitle,
                SeriesName = effectiveSeriesName,
                SeriesSortName = effectiveSortName,
                VolumeIndex = assignedVol,
                ForceStandalone = false,
            };

            var chapterWritten = false;
            foreach (var mf in epubFiles)
            {
                var backupPath = backupEnabled ? ResolveBackupPath(item.Series.Library, mf) : null;
                if (await WriteMetadataToFileAsync(mf.FilePath, req, backupPath, ct))
                {
                    MarkMangaFileDirtyForRescan(mf);
                    filesWritten++;
                    chapterWritten = true;
                }
            }

            if (chapterWritten)
            {
                updatedChapterIds.Add(item.Chapter.Id);
            }
        }

        if (filesWritten > 0)
        {
            await unitOfWork.CommitAsync(ct);
            cacheService.CleanupChapters(updatedChapterIds.Distinct().ToArray());
            TryEnqueueLibraryRescan(libraryId);
        }

        return filesWritten;
    }

    public async Task<int> HealGarbledEntitiesOnStartupAsync(CancellationToken ct = default)
    {
        const string fffd = "\uFFFD";
        var garbledSeriesIds = await unitOfWork.DataContext.Series
            .Where(s => s.Format == MangaFormat.Epub && (
                s.Name.Contains(fffd)
                || (s.SortName != null && s.SortName.Contains(fffd))
                || (s.LocalizedName != null && s.LocalizedName.Contains(fffd))
                || (s.OriginalName != null && s.OriginalName.Contains(fffd))
                || s.Metadata.People.Any(mp => mp.Person.Name.Contains(fffd))
                || s.Volumes.Any(v => v.Chapters.Any(c =>
                    (c.Title != null && c.Title.Contains(fffd))
                    || (c.TitleName != null && c.TitleName.Contains(fffd))
                    || c.People.Any(cp => cp.Person.Name.Contains(fffd))))))
            .Select(s => s.Id)
            .ToListAsync(ct);

        var healedCount = 0;
        var librariesNeedingRescan = new HashSet<int>();

        foreach (var seriesId in garbledSeriesIds)
        {
            var series = await LoadSeriesGraphAsync(seriesId, ct);
            if (series == null) continue;

            var changed = false;
            string? primaryRecoveredSeries = null;
            string? primaryRecoveredTitle = null;
            var recoveredWriters = new List<string>();

            foreach (var chapter in series.Volumes.SelectMany(v => v.Chapters))
            {
                var garbledChapterPeople = chapter.People
                    .Where(cp => EpubEncodingHelper.ContainsReplacementChar(cp.Person.Name))
                    .ToList();
                if (garbledChapterPeople.Count > 0)
                {
                    foreach (var cp in garbledChapterPeople)
                    {
                        chapter.People.Remove(cp);
                    }

                    changed = true;
                }

                var epubFile = chapter.Files.FirstOrDefault(f => IsEpubExtension(f.FilePath) && File.Exists(f.FilePath));
                if (epubFile == null) continue;

                var recovered = EpubEncodingHelper.TryExtractCleanOpfMetadata(epubFile.FilePath);
                var fileDerived = EpubEncodingHelper.TryDeriveCleanTitleFromFilePath(epubFile.FilePath);

                var cleanChapterTitle = !string.IsNullOrWhiteSpace(recovered?.Title) && !EpubEncodingHelper.IsGarbledWithReplacementChars(recovered.Title)
                    ? recovered.Title.Trim()
                    : fileDerived;

                if (!string.IsNullOrWhiteSpace(cleanChapterTitle))
                {
                    primaryRecoveredTitle ??= cleanChapterTitle;
                    if (EpubEncodingHelper.ContainsReplacementChar(chapter.Title))
                    {
                        chapter.Title = cleanChapterTitle;
                        changed = true;
                    }

                    if (EpubEncodingHelper.ContainsReplacementChar(chapter.TitleName))
                    {
                        chapter.TitleName = cleanChapterTitle;
                        changed = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(recovered?.Series) && !EpubEncodingHelper.IsGarbledWithReplacementChars(recovered.Series))
                {
                    primaryRecoveredSeries ??= recovered.Series.Trim();
                }

                if (recovered?.Creators is { Count: > 0 })
                {
                    foreach (var creator in recovered.Creators.Where(c => !string.IsNullOrWhiteSpace(c) && !EpubEncodingHelper.ContainsReplacementChar(c)))
                    {
                        recoveredWriters.Add(creator.Trim());
                    }
                }
            }

            var garbledSeriesPeople = series.Metadata.People
                .Where(mp => EpubEncodingHelper.ContainsReplacementChar(mp.Person.Name))
                .ToList();
            if (garbledSeriesPeople.Count > 0)
            {
                foreach (var mp in garbledSeriesPeople)
                {
                    series.Metadata.People.Remove(mp);
                }

                changed = true;
            }

            foreach (var writerName in recoveredWriters.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var normWriter = writerName.ToNormalized();
                if (string.IsNullOrEmpty(normWriter)) continue;

                var person = await unitOfWork.DataContext.Person
                    .FirstOrDefaultAsync(p => p.NormalizedName == normWriter, ct);
                if (person == null)
                {
                    person = new Kavita.Models.Builders.PersonBuilder(writerName).Build();
                    unitOfWork.DataContext.Person.Add(person);
                    await unitOfWork.CommitAsync(ct);
                }

                if (!series.Metadata.People.Any(mp => mp.PersonId == person.Id && mp.Role == PersonRole.Writer))
                {
                    series.Metadata.People.Add(new SeriesMetadataPeople
                    {
                        PersonId = person.Id,
                        Person = person,
                        SeriesMetadataId = series.Metadata.Id,
                        SeriesMetadata = series.Metadata,
                        Role = PersonRole.Writer
                    });
                    changed = true;
                }

                foreach (var chapter in series.Volumes.SelectMany(v => v.Chapters))
                {
                    if (!chapter.People.Any(cp => cp.PersonId == person.Id && cp.Role == PersonRole.Writer))
                    {
                        chapter.People.Add(new ChapterPeople
                        {
                            PersonId = person.Id,
                            Person = person,
                            ChapterId = chapter.Id,
                            Chapter = chapter,
                            Role = PersonRole.Writer
                        });
                        changed = true;
                    }
                }
            }

            var candidateSeriesName = primaryRecoveredSeries ?? primaryRecoveredTitle;
            if (!string.IsNullOrWhiteSpace(candidateSeriesName) && EpubEncodingHelper.ContainsReplacementChar(series.Name))
            {
                var cleanNorm = candidateSeriesName.ToNormalized();
                if (!string.IsNullOrEmpty(cleanNorm))
                {
                    var collidesWithOther = await unitOfWork.DataContext.Series
                        .AnyAsync(s => s.LibraryId == series.LibraryId && s.Id != series.Id && s.NormalizedName == cleanNorm, ct);
                    if (!collidesWithOther)
                    {
                        series.Name = candidateSeriesName;
                        series.NormalizedName = cleanNorm;
                        if (string.IsNullOrWhiteSpace(series.SortName) || EpubEncodingHelper.ContainsReplacementChar(series.SortName))
                        {
                            series.SortName = candidateSeriesName;
                        }

                        if (string.IsNullOrWhiteSpace(series.OriginalName) || EpubEncodingHelper.ContainsReplacementChar(series.OriginalName))
                        {
                            series.OriginalName = candidateSeriesName;
                            series.NormalizedOriginalName = cleanNorm;
                        }

                        changed = true;
                    }
                    else
                    {
                        foreach (var mf in series.Volumes.SelectMany(v => v.Chapters).SelectMany(c => c.Files))
                        {
                            MarkMangaFileDirtyForRescan(mf);
                        }

                        librariesNeedingRescan.Add(series.LibraryId);
                        changed = true;
                    }
                }
            }

            if (EpubEncodingHelper.ContainsReplacementChar(series.LocalizedName))
            {
                series.LocalizedName = string.Empty;
                series.NormalizedLocalizedName = string.Empty;
                changed = true;
            }

            if (EpubEncodingHelper.ContainsReplacementChar(series.SortName) && !EpubEncodingHelper.ContainsReplacementChar(series.Name))
            {
                series.SortName = series.Name;
                changed = true;
            }

            if (changed)
            {
                unitOfWork.SeriesRepository.Update(series);
                await unitOfWork.CommitAsync(ct);
                healedCount++;
            }
        }

        // Remove orphaned Person rows containing U+FFFD
        var orphanGarbledPeople = await unitOfWork.DataContext.Person
            .Where(p => p.Name.Contains(fffd) && !p.SeriesMetadataPeople.Any() && !p.ChapterPeople.Any())
            .ToListAsync(ct);
        if (orphanGarbledPeople.Count > 0)
        {
            unitOfWork.DataContext.Person.RemoveRange(orphanGarbledPeople);
            await unitOfWork.CommitAsync(ct);
        }

        // Heal existing EPUB chapters stuck at Pages == 0 ("읽을 수 없음") and recoverable EPUB MediaError rows
        var zeroPageSeriesIds = await unitOfWork.DataContext.Series
            .Where(s => s.Format == MangaFormat.Epub && s.Volumes.Any(v => v.Chapters.Any(c => c.Pages == 0)))
            .Select(s => s.Id)
            .ToListAsync(ct);

        var recoveredFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var zeroSeriesId in zeroPageSeriesIds)
        {
            var zeroSeries = await LoadSeriesGraphAsync(zeroSeriesId, ct);
            if (zeroSeries == null) continue;

            var seriesPagesFixed = false;
            foreach (var volume in zeroSeries.Volumes)
            {
                foreach (var chapter in volume.Chapters.Where(c => c.Pages == 0))
                {
                    var totalChapterPages = 0;
                    foreach (var mf in chapter.Files.Where(f => IsEpubExtension(f.FilePath) && File.Exists(f.FilePath)))
                    {
                        try
                        {
                            using var opened = EpubEncodingHelper.OpenBookSmart(mf.FilePath);
                            var count = opened.GetReadingOrder().Count;
                            if (count > 0)
                            {
                                mf.Pages = count;
                                mf.AnalyzedFileWriteTimeUtc = null;
                                MarkMangaFileDirtyForRescan(mf);
                                totalChapterPages += count;
                                recoveredFilePaths.Add(mf.FilePath);
                            }
                        }
                        catch
                        {
                            // Genuinely unreadable file; leave untouched to avoid rescan loops
                        }
                    }

                    if (totalChapterPages > 0)
                    {
                        chapter.Pages = totalChapterPages;
                        seriesPagesFixed = true;
                    }
                }

                if (seriesPagesFixed)
                {
                    volume.Pages = volume.Chapters.Sum(c => c.Pages);
                }
            }

            if (seriesPagesFixed)
            {
                zeroSeries.Pages = zeroSeries.Volumes.Sum(v => v.Pages);
                unitOfWork.SeriesRepository.Update(zeroSeries);
                await unitOfWork.CommitAsync(ct);
                librariesNeedingRescan.Add(zeroSeries.LibraryId);
                healedCount++;
            }
        }

        // Clear stale EPUB MediaError entries that OpenBookSmart can now open cleanly
        var epubErrors = await unitOfWork.DataContext.MediaError
            .Where(e => e.Extension == ".epub" || e.FilePath.EndsWith(".epub"))
            .ToListAsync(ct);
        var clearedErrors = new List<MediaError>();
        foreach (var err in epubErrors)
        {
            if (recoveredFilePaths.Contains(err.FilePath))
            {
                clearedErrors.Add(err);
                if (err.LibraryId is > 0) librariesNeedingRescan.Add(err.LibraryId.Value);
                continue;
            }

            if (!File.Exists(err.FilePath)) continue;
            try
            {
                using var opened = EpubEncodingHelper.OpenBookSmart(err.FilePath);
                if (opened.GetReadingOrder().Count > 0)
                {
                    clearedErrors.Add(err);
                    if (err.LibraryId is > 0) librariesNeedingRescan.Add(err.LibraryId.Value);
                }
            }
            catch
            {
                // Keep legitimate media error for truly corrupt archive
            }
        }

        if (clearedErrors.Count > 0)
        {
            unitOfWork.DataContext.MediaError.RemoveRange(clearedErrors);
            await unitOfWork.CommitAsync(ct);
        }

        foreach (var libId in librariesNeedingRescan)
        {
            TryEnqueueLibraryRescan(libId);
        }

        if (healedCount > 0 || clearedErrors.Count > 0)
        {
            logger.LogInformation(
                "[EpubMetadataWriter] Automatically healed {HealedCount} EPUB series and cleared {ClearedErrors} stale EPUB media errors on startup",
                healedCount, clearedErrors.Count);
        }

        return healedCount;
    }

    public async Task<bool> WriteMetadataToFileAsync(string epubPath, EpubMetadataWriteRequest request,
        string? backupDestinationPath = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(epubPath) || !IsEpubExtension(epubPath) || !File.Exists(epubPath))
        {
            logger.LogWarning("[EpubMetadataWriter] Skipping invalid or missing epub file: {FilePath}", epubPath);
            return false;
        }

        var normalizedKey = Parser.NormalizePath(Path.GetFullPath(epubPath));
        var fileLock = FileLocks.GetOrAdd(normalizedKey, _ => new SemaphoreSlim(1, 1));
        await fileLock.WaitAsync(ct);

        var parentDir = Path.GetDirectoryName(Path.GetFullPath(epubPath))!;
        var tempPath = Path.Join(parentDir, $".kavita-epub-{Guid.NewGuid():N}.tmp");

        try
        {
            byte[] updatedOpfBytes;
            string opfZipPath;
            CoverReplacementPlan? coverPlan = null;

            using (var sourceStream = new FileStream(epubPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sourceZip = EpubEncodingHelper.OpenZipArchiveSmart(sourceStream, leaveOpen: false))
            {
                opfZipPath = FindOpfZipPath(sourceZip);
                var opfEntry = FindZipEntry(sourceZip, opfZipPath)
                               ?? throw new InvalidDataException($"OPF entry '{opfZipPath}' not found in '{epubPath}'.");
                opfZipPath = opfEntry.FullName;

                XDocument opfDoc;
                await using (var opfReadStream = opfEntry.Open())
                {
                    opfDoc = EpubEncodingHelper.LoadOpfDocumentSmart(opfReadStream, out _);
                }

                var package = opfDoc.Root;
                if (package == null || package.Name.LocalName != "package")
                {
                    throw new InvalidDataException($"Invalid OPF root element in '{epubPath}'.");
                }

                if (!string.IsNullOrWhiteSpace(request.CoverImagePath))
                {
                    coverPlan = PrepareCoverReplacement(package, opfZipPath, sourceZip, request.CoverImagePath);
                }

                ApplyOpfMetadataUpdates(package, request, coverPlan);
                updatedOpfBytes = SerializeXmlDocument(opfDoc);

                await WriteTempEpubArchiveAsync(sourceZip, tempPath, opfZipPath, updatedOpfBytes, coverPlan, ct);
            }

            // Re-open with OpenBookSmart to validate before replacing original
            using (var validatedBook = EpubEncodingHelper.OpenBookSmart(tempPath))
            {
                _ = validatedBook.Schema.Package.Metadata;
            }

            if (!string.IsNullOrWhiteSpace(backupDestinationPath) && !File.Exists(backupDestinationPath))
            {
                var backupDir = Path.GetDirectoryName(backupDestinationPath);
                if (!string.IsNullOrEmpty(backupDir))
                {
                    Directory.CreateDirectory(backupDir);
                }

                File.Copy(epubPath, backupDestinationPath, overwrite: false);
            }

            PreserveUnixFilePermissions(epubPath, tempPath);
            File.Move(tempPath, epubPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[EpubMetadataWriter] Failed to write metadata to epub '{FilePath}'. Original file kept intact", epubPath);
            TryDeleteTempFile(tempPath);
            return false;
        }
        finally
        {
            fileLock.Release();
        }
    }

    private static string FindOpfZipPath(ZipArchive zip)
    {
        var containerEntry = FindZipEntry(zip, "META-INF/container.xml")
                             ?? throw new InvalidDataException("Missing META-INF/container.xml in epub.");

        using var stream = containerEntry.Open();
        var containerDoc = EpubEncodingHelper.LoadOpfDocumentSmart(stream, out _);
        var rootFile = containerDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile");
        var fullPath = (string?)rootFile?.Attribute("full-path");
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new InvalidDataException("Missing rootfile full-path in META-INF/container.xml.");
        }

        return fullPath.Replace('\\', '/').TrimStart('/');
    }

    private static ZipArchiveEntry? FindZipEntry(ZipArchive zip, string entryPath)
    {
        var normalized = entryPath.Replace('\\', '/').TrimStart('/');
        var unescaped = Uri.UnescapeDataString(normalized);

        return zip.GetEntry(normalized)
               ?? zip.GetEntry(unescaped)
               ?? zip.Entries.FirstOrDefault(e =>
                   string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), normalized, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(Uri.UnescapeDataString(e.FullName.Replace('\\', '/').TrimStart('/')), unescaped, StringComparison.OrdinalIgnoreCase));
    }

    private static void ApplyOpfMetadataUpdates(XElement package, EpubMetadataWriteRequest request, CoverReplacementPlan? coverPlan)
    {
        var pkgNs = package.Name.Namespace;
        var version = ((string?)package.Attribute("version"))?.Trim() ?? "2.0";
        var isEpub3 = version.StartsWith("3", StringComparison.Ordinal);

        var metadata = package.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
        if (metadata == null)
        {
            metadata = new XElement(pkgNs + "metadata");
            package.AddFirst(metadata);
        }

        EnsureNamespacePrefix(package, metadata, "dc", DcNs);
        if (!isEpub3)
        {
            EnsureNamespacePrefix(package, metadata, "opf", OpfNs);
        }

        var usedIds = CollectExistingIds(package);

        // 1. Title (dc:title)
        var mainTitle = FindMainTitleElement(metadata);
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var trimmedTitle = request.Title.Trim();
            if (mainTitle == null)
            {
                mainTitle = new XElement(DcNs + "title", trimmedTitle);
                metadata.AddFirst(mainTitle);
            }
            else
            {
                mainTitle.Value = trimmedTitle;
                RemoveDuplicateMainTitles(metadata, mainTitle);
            }
        }

        // 2. Summary (dc:description)
        if (request.Summary != null)
        {
            var descriptions = metadata.Elements(DcNs + "description").ToList();
            if (string.IsNullOrWhiteSpace(request.Summary))
            {
                RemoveElementsAndRefines(metadata, descriptions);
            }
            else
            {
                var firstDesc = descriptions.FirstOrDefault();
                if (firstDesc == null)
                {
                    metadata.Add(new XElement(DcNs + "description", request.Summary));
                }
                else
                {
                    firstDesc.Value = request.Summary;
                    RemoveElementsAndRefines(metadata, descriptions.Skip(1));
                }
            }
        }

        // 3. Language (dc:language) - keep existing if empty so strict OPF validity is preserved
        if (!string.IsNullOrWhiteSpace(request.Language))
        {
            var trimmedLang = request.Language.Trim();
            var languages = metadata.Elements(DcNs + "language").ToList();
            var firstLang = languages.FirstOrDefault();
            if (firstLang == null)
            {
                metadata.Add(new XElement(DcNs + "language", trimmedLang));
            }
            else
            {
                firstLang.Value = trimmedLang;
                RemoveElementsAndRefines(metadata, languages.Skip(1));
            }
        }

        // 4. Release Date (dc:date)
        if (request.UpdateReleaseDate)
        {
            var pubDates = metadata.Elements(DcNs + "date")
                .Where(IsPublicationOrUntypedDate)
                .ToList();

            if (request.ReleaseDate is not { Year: > 1 } validDate)
            {
                RemoveElementsAndRefines(metadata, pubDates);
            }
            else
            {
                var formattedDate = validDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var targetDate = pubDates.FirstOrDefault();
                if (targetDate == null)
                {
                    targetDate = new XElement(DcNs + "date", formattedDate);
                    if (!isEpub3)
                    {
                        targetDate.SetAttributeValue(OpfNs + "event", "publication");
                    }

                    metadata.Add(targetDate);
                }
                else
                {
                    targetDate.Value = formattedDate;
                    if (isEpub3)
                    {
                        targetDate.SetAttributeValue(OpfNs + "event", null);
                    }
                    else if (GetEventAttribute(targetDate) == null)
                    {
                        targetDate.SetAttributeValue(OpfNs + "event", "publication");
                    }

                    RemoveElementsAndRefines(metadata, pubDates.Skip(1));
                }
            }
        }

        // 5. Publishers (dc:publisher)
        if (request.Publishers != null)
        {
            var existingPublishers = metadata.Elements(DcNs + "publisher").ToList();
            RemoveElementsAndRefines(metadata, existingPublishers);

            // Also remove dc:creator with pbl/publisher role so BookService does not double-read publishers
            var creatorPublishers = metadata.Elements(DcNs + "creator")
                .Where(c => IsCreatorInRoleSet(metadata, c, PublisherMarcRoles))
                .ToList();
            RemoveElementsAndRefines(metadata, creatorPublishers);

            foreach (var publisher in CleanDistinctValues(request.Publishers))
            {
                metadata.Add(new XElement(DcNs + "publisher", publisher));
            }
        }

        // 6. Creators + Role Refines (aut, trl, edt, ill, art, clr)
        if (request.Creators != null)
        {
            var managedCreators = metadata.Elements(DcNs + "creator")
                .Where(c => IsManagedCreator(metadata, c))
                .ToList();
            RemoveElementsAndRefines(metadata, managedCreators);

            AppendCreatorsForRole(metadata, pkgNs, isEpub3, usedIds, request.Creators.Writers, "aut");
            AppendCreatorsForRole(metadata, pkgNs, isEpub3, usedIds, request.Creators.Translators, "trl");
            AppendCreatorsForRole(metadata, pkgNs, isEpub3, usedIds, request.Creators.Editors, "edt");
            AppendCreatorsForRole(metadata, pkgNs, isEpub3, usedIds, request.Creators.Illustrators, "ill");
            AppendCreatorsForRole(metadata, pkgNs, isEpub3, usedIds, request.Creators.CoverArtists, "art");
            AppendCreatorsForRole(metadata, pkgNs, isEpub3, usedIds, request.Creators.Colorists, "clr");
        }

        // 7. Genres & Tags (dc:subject)
        if (request.Subjects != null)
        {
            var existingSubjects = metadata.Elements(DcNs + "subject").ToList();
            RemoveElementsAndRefines(metadata, existingSubjects);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in request.Subjects)
            {
                var subject = raw?.Trim();
                if (string.IsNullOrEmpty(subject) || !seen.Add(subject)) continue;
                metadata.Add(new XElement(DcNs + "subject", subject));
            }
        }

        // 8. ISBN (dc:identifier)
        if (request.Isbn != null)
        {
            var uniqueIdName = (string?)package.Attribute("unique-identifier");
            var cleanIsbn = NormalizeIsbn(request.Isbn);
            var existingIsbns = metadata.Elements(DcNs + "identifier")
                .Where(idElem => IsIsbnIdentifierElement(metadata, idElem))
                .ToList();

            if (string.IsNullOrEmpty(cleanIsbn))
            {
                // Never delete the package unique-identifier element
                var removable = existingIsbns
                    .Where(e => string.IsNullOrEmpty(uniqueIdName) || (string?)e.Attribute("id") != uniqueIdName)
                    .ToList();
                RemoveElementsAndRefines(metadata, removable);
            }
            else if (ArticleNumberHelper.IsValidIsbn10(cleanIsbn) || ArticleNumberHelper.IsValidIsbn13(cleanIsbn))
            {
                var primaryIsbn = existingIsbns.FirstOrDefault(e => !string.IsNullOrEmpty(uniqueIdName) && (string?)e.Attribute("id") == uniqueIdName)
                                  ?? existingIsbns.FirstOrDefault();

                if (primaryIsbn == null)
                {
                    var isbnElem = isEpub3
                        ? new XElement(DcNs + "identifier", $"urn:isbn:{cleanIsbn}")
                        : new XElement(DcNs + "identifier", new XAttribute(OpfNs + "scheme", "ISBN"), cleanIsbn);
                    metadata.Add(isbnElem);
                }
                else
                {
                    if (isEpub3)
                    {
                        primaryIsbn.SetAttributeValue(OpfNs + "scheme", null);
                        primaryIsbn.SetAttributeValue("scheme", null);
                        primaryIsbn.Value = $"urn:isbn:{cleanIsbn}";
                    }
                    else
                    {
                        primaryIsbn.SetAttributeValue(OpfNs + "scheme", "ISBN");
                        primaryIsbn.Value = cleanIsbn;
                    }

                    var extras = existingIsbns.Where(e => e != primaryIsbn && (string.IsNullOrEmpty(uniqueIdName) || (string?)e.Attribute("id") != uniqueIdName));
                    RemoveElementsAndRefines(metadata, extras);
                }
            }
        }

        // 9. Series Name, Volume Index, and Sort Name
        ApplySeriesAndVolumeMetadata(metadata, pkgNs, usedIds, mainTitle ?? FindMainTitleElement(metadata), request);

        // 10. Cover manifest & meta updates (if new cover item was added or updated)
        if (coverPlan != null)
        {
            ApplyCoverManifestUpdates(package, metadata, pkgNs, isEpub3, coverPlan);
        }
    }

    private static void ApplySeriesAndVolumeMetadata(XElement metadata, XNamespace pkgNs, HashSet<string> usedIds,
        XElement? mainTitle, EpubMetadataWriteRequest request)
    {
        var existingCollections = metadata.Elements()
            .Where(e => e.Name.LocalName == "meta" && (string?)e.Attribute("property") == "belongs-to-collection")
            .Where(e => request.ForceStandalone || IsSeriesCollectionMeta(metadata, e))
            .ToList();

        string? collectionId = (string?)existingCollections.FirstOrDefault()?.Attribute("id");

        if (request.SeriesName != null)
        {
            RemoveLegacyMetaByName(metadata, "calibre:series");
            RemoveElementsAndRefines(metadata, existingCollections, preserveGroupPosition: request.VolumeIndex == null && !request.ForceStandalone,
                preservedGroupPositionOut: out var preservedGroupPos);

            var trimmedSeries = request.SeriesName.Trim();
            if (!string.IsNullOrEmpty(trimmedSeries))
            {
                RemoveLegacyMetaByName(metadata, "kavita:standalone");

                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("name", "calibre:series"),
                    new XAttribute("content", trimmedSeries)));

                collectionId = AllocateId(usedIds, "kavita-series");
                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("property", "belongs-to-collection"),
                    new XAttribute("id", collectionId),
                    trimmedSeries));
                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("refines", $"#{collectionId}"),
                    new XAttribute("property", "collection-type"),
                    "series"));

                if (request.VolumeIndex == null && !string.IsNullOrWhiteSpace(preservedGroupPos))
                {
                    metadata.Add(new XElement(pkgNs + "meta",
                        new XAttribute("refines", $"#{collectionId}"),
                        new XAttribute("property", "group-position"),
                        preservedGroupPos));
                }
            }
            else
            {
                collectionId = null;
                if (request.ForceStandalone)
                {
                    RemoveLegacyMetaByName(metadata, "kavita:standalone");
                    metadata.Add(new XElement(pkgNs + "meta",
                        new XAttribute("name", "kavita:standalone"),
                        new XAttribute("content", "true")));

                    var titleId = (string?)mainTitle?.Attribute("id");
                    if (!string.IsNullOrWhiteSpace(titleId))
                    {
                        RemoveRefinesByProperty(metadata, $"#{titleId}", "file-as");
                    }
                }
            }
        }

        if (request.VolumeIndex != null)
        {
            RemoveLegacyMetaByName(metadata, "calibre:series_index");
            var groupPositions = metadata.Elements()
                .Where(e => e.Name.LocalName == "meta" && (string?)e.Attribute("property") == "group-position")
                .ToList();
            foreach (var gp in groupPositions) gp.Remove();

            var trimmedVol = request.VolumeIndex.Trim();
            if (!string.IsNullOrEmpty(trimmedVol))
            {
                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("name", "calibre:series_index"),
                    new XAttribute("content", trimmedVol)));

                var gpElem = new XElement(pkgNs + "meta",
                    new XAttribute("property", "group-position"),
                    trimmedVol);
                if (!string.IsNullOrEmpty(collectionId))
                {
                    gpElem.SetAttributeValue("refines", $"#{collectionId}");
                }

                metadata.Add(gpElem);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.SeriesSortName))
        {
            var trimmedSort = request.SeriesSortName.Trim();

            if (!string.IsNullOrEmpty(collectionId))
            {
                RemoveRefinesByProperty(metadata, $"#{collectionId}", "file-as");
                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("refines", $"#{collectionId}"),
                    new XAttribute("property", "file-as"),
                    trimmedSort));
            }

            // BookService.ExtractSortTitle reads SeriesSort from file-as refining main dc:title (placed after belongs-to-collection)
            if (mainTitle != null)
            {
                var titleId = (string?)mainTitle.Attribute("id");
                if (string.IsNullOrWhiteSpace(titleId))
                {
                    titleId = AllocateId(usedIds, "kavita-title");
                    mainTitle.SetAttributeValue("id", titleId);
                }

                var targetRef = $"#{titleId}";
                RemoveRefinesByProperty(metadata, targetRef, "title-type");
                RemoveRefinesByProperty(metadata, targetRef, "file-as");

                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("refines", targetRef),
                    new XAttribute("property", "title-type"),
                    "main"));
                metadata.Add(new XElement(pkgNs + "meta",
                    new XAttribute("refines", targetRef),
                    new XAttribute("property", "file-as"),
                    trimmedSort));
            }
        }
    }

    private static CoverReplacementPlan PrepareCoverReplacement(XElement package, string opfZipPath,
        ZipArchive sourceZip, string coverImagePath)
    {
        var manifest = package.Elements().FirstOrDefault(e => e.Name.LocalName == "manifest")
                       ?? throw new InvalidDataException("Missing manifest element in OPF.");
        var metadata = package.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");

        var existingCoverItem = FindExistingCoverManifestItem(manifest, metadata);
        var opfDir = GetZipDirectory(opfZipPath);

        if (existingCoverItem != null)
        {
            var itemId = (string?)existingCoverItem.Attribute("id") ?? "kavita-cover-image";
            var href = (string?)existingCoverItem.Attribute("href") ?? "cover.png";
            var ext = Path.GetExtension(Uri.UnescapeDataString(href)).ToLowerInvariant();

            if (ext is ".jpg" or ".jpeg" or ".png" or ".webp")
            {
                var convertedBytes = EncodeImageForExtension(coverImagePath, ext, out var mediaType);
                var resolvedZipPath = ResolveManifestHrefToZipPath(opfDir, href, sourceZip);
                return new CoverReplacementPlan(
                    IsNewManifestItem: false,
                    ItemId: itemId,
                    ManifestHref: href,
                    MediaType: mediaType,
                    ZipEntryPath: resolvedZipPath,
                    OldZipEntryPathToRemove: null,
                    ImageBytes: convertedBytes);
            }

            // Existing cover is SVG/BMP/GIF or unknown extension: replace with PNG
            var oldZipPath = ResolveManifestHrefToZipPath(opfDir, href, sourceZip);
            var newHref = "kavita-cover.png";
            var newZipPath = CombineZipPath(opfDir, newHref);
            var pngBytes = EncodeImageForExtension(coverImagePath, ".png", out var pngMime);
            return new CoverReplacementPlan(
                IsNewManifestItem: false,
                ItemId: itemId,
                ManifestHref: newHref,
                MediaType: pngMime,
                ZipEntryPath: newZipPath,
                OldZipEntryPathToRemove: string.Equals(oldZipPath, newZipPath, StringComparison.Ordinal) ? null : oldZipPath,
                ImageBytes: pngBytes);
        }

        // No cover exists in the EPUB yet
        var usedIds = CollectExistingIds(package);
        var newId = AllocateId(usedIds, "kavita-cover-image");
        var srcExt = Path.GetExtension(coverImagePath).ToLowerInvariant();
        var targetExt = srcExt is ".jpg" or ".jpeg" ? ".jpg" : ".png";
        var baseName = $"kavita-cover{targetExt}";
        var zipPath = CombineZipPath(opfDir, baseName);
        while (FindZipEntry(sourceZip, zipPath) != null)
        {
            baseName = $"kavita-cover-{Guid.NewGuid():N}{targetExt}";
            zipPath = CombineZipPath(opfDir, baseName);
        }

        var bytes = EncodeImageForExtension(coverImagePath, targetExt, out var mime);
        return new CoverReplacementPlan(
            IsNewManifestItem: true,
            ItemId: newId,
            ManifestHref: baseName,
            MediaType: mime,
            ZipEntryPath: zipPath,
            OldZipEntryPathToRemove: null,
            ImageBytes: bytes);
    }

    private static void ApplyCoverManifestUpdates(XElement package, XElement metadata, XNamespace pkgNs, bool isEpub3,
        CoverReplacementPlan plan)
    {
        var manifest = package.Elements().First(e => e.Name.LocalName == "manifest");
        if (plan.IsNewManifestItem)
        {
            var item = new XElement(pkgNs + "item",
                new XAttribute("id", plan.ItemId),
                new XAttribute("href", plan.ManifestHref),
                new XAttribute("media-type", plan.MediaType));
            if (isEpub3)
            {
                item.SetAttributeValue("properties", "cover-image");
            }

            manifest.Add(item);
        }
        else
        {
            var existing = manifest.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "item" && (string?)e.Attribute("id") == plan.ItemId);
            if (existing != null)
            {
                existing.SetAttributeValue("id", plan.ItemId);
                existing.SetAttributeValue("href", plan.ManifestHref);
                existing.SetAttributeValue("media-type", plan.MediaType);
                if (isEpub3)
                {
                    var props = ((string?)existing.Attribute("properties") ?? string.Empty)
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    if (!props.Contains("cover-image", StringComparer.Ordinal))
                    {
                        props.Add("cover-image");
                        existing.SetAttributeValue("properties", string.Join(' ', props));
                    }
                }
            }
        }

        var coverMeta = metadata.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "meta" &&
                                 string.Equals((string?)e.Attribute("name"), "cover", StringComparison.OrdinalIgnoreCase));
        if (coverMeta == null)
        {
            metadata.Add(new XElement(pkgNs + "meta",
                new XAttribute("name", "cover"),
                new XAttribute("content", plan.ItemId)));
        }
        else
        {
            coverMeta.SetAttributeValue("content", plan.ItemId);
        }
    }

    private static byte[] EncodeImageForExtension(string sourceImagePath, string targetExt, out string mediaType)
    {
        mediaType = targetExt switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png"
        };

        var srcExt = Path.GetExtension(sourceImagePath).ToLowerInvariant();
        var isSameFormat = (targetExt is ".jpg" or ".jpeg" && srcExt is ".jpg" or ".jpeg")
                           || (targetExt == ".png" && srcExt == ".png")
                           || (targetExt == ".webp" && srcExt == ".webp");
        if (isSameFormat)
        {
            return File.ReadAllBytes(sourceImagePath);
        }

        using var image = Image.NewFromFile(sourceImagePath, access: Enums.Access.Sequential);
        if (targetExt is ".jpg" or ".jpeg" && image.HasAlpha())
        {
            using var flattened = image.Flatten(background: [255.0, 255.0, 255.0]);
            return flattened.WriteToBuffer(".jpg");
        }

        var vipsExt = targetExt == ".jpeg" ? ".jpg" : targetExt;
        return image.WriteToBuffer(vipsExt);
    }

    private static async Task WriteTempEpubArchiveAsync(ZipArchive sourceZip, string tempPath, string opfZipPath,
        byte[] updatedOpfBytes, CoverReplacementPlan? coverPlan, CancellationToken ct)
    {
        await using var tempStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var destZip = new ZipArchive(tempStream, ZipArchiveMode.Create, leaveOpen: false);

        // EPUB specification requires "mimetype" to be the very first entry, uncompressed
        var mimetypeEntry = destZip.CreateEntry("mimetype", CompressionLevel.NoCompression);
        await using (var mimeStream = mimetypeEntry.Open())
        {
            var mimeBytes = Encoding.ASCII.GetBytes("application/epub+zip");
            await mimeStream.WriteAsync(mimeBytes, ct);
        }

        var coverWritten = false;
        foreach (var srcEntry in sourceZip.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (string.Equals(srcEntry.FullName, "mimetype", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (coverPlan?.OldZipEntryPathToRemove != null &&
                ZipPathsEqual(srcEntry.FullName, coverPlan.OldZipEntryPathToRemove))
            {
                continue;
            }

            if (ZipPathsEqual(srcEntry.FullName, opfZipPath))
            {
                var opfDest = destZip.CreateEntry(srcEntry.FullName, CompressionLevel.Optimal);
                TryCopyEntryTimestamp(srcEntry, opfDest);
                await using var outStream = opfDest.Open();
                await outStream.WriteAsync(updatedOpfBytes, ct);
                continue;
            }

            if (coverPlan != null && ZipPathsEqual(srcEntry.FullName, coverPlan.ZipEntryPath))
            {
                var coverDest = destZip.CreateEntry(srcEntry.FullName, CompressionLevel.Optimal);
                await using var outStream = coverDest.Open();
                await outStream.WriteAsync(coverPlan.ImageBytes, ct);
                coverWritten = true;
                continue;
            }

            // Directory entry
            if (srcEntry.FullName.EndsWith('/') && srcEntry.Length == 0)
            {
                var dirDest = destZip.CreateEntry(srcEntry.FullName, CompressionLevel.NoCompression);
                TryCopyEntryTimestamp(srcEntry, dirDest);
                continue;
            }

            var level = srcEntry.Length > 0 && srcEntry.CompressedLength == srcEntry.Length
                ? CompressionLevel.NoCompression
                : CompressionLevel.Optimal;
            var copiedEntry = destZip.CreateEntry(srcEntry.FullName, level);
            TryCopyEntryTimestamp(srcEntry, copiedEntry);

            await using var inStream = srcEntry.Open();
            await using var destStream = copiedEntry.Open();
            await inStream.CopyToAsync(destStream, 81920, ct);
        }

        if (coverPlan != null && !coverWritten)
        {
            var newCoverEntry = destZip.CreateEntry(coverPlan.ZipEntryPath, CompressionLevel.Optimal);
            await using var outStream = newCoverEntry.Open();
            await outStream.WriteAsync(coverPlan.ImageBytes, ct);
        }
    }

    private static EpubMetadataWriteRequest BuildChapterWriteRequest(Chapter chapter, Volume volume, Series series)
    {
        var volumeIndex = ResolveChapterVolumeIndex(chapter, volume);
        var subjects = chapter.Genres.Select(g => g.Title)
            .Concat(chapter.Tags.Select(t => t.Title))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        return new EpubMetadataWriteRequest
        {
            Title = !string.IsNullOrWhiteSpace(chapter.TitleName) ? chapter.TitleName : null,
            Summary = chapter.Summary ?? string.Empty,
            Language = chapter.Language,
            UpdateReleaseDate = true,
            ReleaseDate = chapter.ReleaseDate,
            Publishers = GetChapterPeopleForRole(chapter, PersonRole.Publisher),
            Creators = new EpubCreatorsInput
            {
                Writers = GetChapterPeopleForRole(chapter, PersonRole.Writer),
                Translators = GetChapterPeopleForRole(chapter, PersonRole.Translator),
                Editors = GetChapterPeopleForRole(chapter, PersonRole.Editor),
                Illustrators = GetChapterPeopleForRole(chapter, PersonRole.Inker),
                CoverArtists = GetChapterPeopleForRole(chapter, PersonRole.CoverArtist),
                Colorists = GetChapterPeopleForRole(chapter, PersonRole.Colorist),
            },
            Subjects = subjects,
            Isbn = chapter.ISBN ?? string.Empty,
            SeriesName = !string.IsNullOrEmpty(volumeIndex) ? series.Name : null,
            SeriesSortName = !string.IsNullOrEmpty(volumeIndex) ? series.SortName : null,
            VolumeIndex = volumeIndex,
        };
    }

    private static EpubMetadataWriteRequest BuildSeriesWriteRequestForChapter(Series series, Volume volume,
        Chapter chapter, bool includeSeriesMetadata, IReadOnlyList<Chapter> allChapters)
    {
        var volumeIndex = ResolveSeriesWriteVolumeIndex(series, volume, chapter, allChapters);

        if (!includeSeriesMetadata || series.Metadata == null)
        {
            return new EpubMetadataWriteRequest
            {
                SeriesName = series.Name,
                SeriesSortName = series.SortName,
                VolumeIndex = volumeIndex,
            };
        }

        var metadata = series.Metadata;
        var summary = chapter.SummaryLocked ? chapter.Summary : metadata.Summary ?? string.Empty;

        var genres = chapter.GenresLocked
            ? chapter.Genres.Select(g => g.Title)
            : metadata.Genres.Select(g => g.Title);
        var tags = chapter.TagsLocked
            ? chapter.Tags.Select(t => t.Title)
            : metadata.Tags.Select(t => t.Title);

        return new EpubMetadataWriteRequest
        {
            Summary = summary,
            Publishers = SelectRoleNames(chapter, metadata, PersonRole.Publisher),
            Creators = new EpubCreatorsInput
            {
                Writers = SelectRoleNames(chapter, metadata, PersonRole.Writer),
                Translators = SelectRoleNames(chapter, metadata, PersonRole.Translator),
                Editors = SelectRoleNames(chapter, metadata, PersonRole.Editor),
                Illustrators = SelectRoleNames(chapter, metadata, PersonRole.Inker),
                CoverArtists = SelectRoleNames(chapter, metadata, PersonRole.CoverArtist),
                Colorists = SelectRoleNames(chapter, metadata, PersonRole.Colorist),
            },
            Subjects = genres.Concat(tags).Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            SeriesName = series.Name,
            SeriesSortName = series.SortName,
            VolumeIndex = volumeIndex,
        };
    }

    private async Task<bool> SyncUnlockedChapterFieldsFromSeriesAsync(Series series, IReadOnlyList<Chapter> chapters,
        CancellationToken ct)
    {
        var metadata = series.Metadata;
        var changed = false;

        var managedRoles = new[]
        {
            PersonRole.Publisher,
            PersonRole.Writer,
            PersonRole.Translator,
            PersonRole.Editor,
            PersonRole.Inker,
            PersonRole.CoverArtist,
            PersonRole.Colorist
        };

        var seriesGenreTitles = metadata.Genres.Select(g => g.Title).ToList();
        var seriesTagTitles = metadata.Tags.Select(t => t.Title).ToList();

        foreach (var chapter in chapters)
        {
            if (!chapter.Files.Any(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath)))
            {
                continue;
            }

            if (!chapter.SummaryLocked && chapter.Summary != metadata.Summary)
            {
                chapter.Summary = metadata.Summary;
                changed = true;
            }

            if (!chapter.GenresLocked)
            {
                await TagHelper.UpdateEntityTags(chapter.Genres, seriesGenreTitles, unitOfWork.DataContext.Genre, unitOfWork);
                changed = true;
            }

            if (!chapter.TagsLocked)
            {
                await TagHelper.UpdateEntityTags(chapter.Tags, seriesTagTitles, unitOfWork.DataContext.Tag, unitOfWork);
                changed = true;
            }

            foreach (var role in managedRoles)
            {
                if (chapter.IsPersonRoleLocked(role)) continue;
                var roleNames = GetSeriesPeopleForRole(metadata, role);
                if (await PersonHelper.UpdateChapterPeopleAsync(chapter, roleNames, role, unitOfWork))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                unitOfWork.ChapterRepository.Update(chapter);
            }
        }

        return changed;
    }

    private static string? ResolveChapterVolumeIndex(Chapter chapter, Volume volume)
    {
        if (chapter.SortOrderLocked && chapter.SortOrder > 0)
        {
            return FormatSeriesIndex(chapter.SortOrder);
        }

        if (!volume.MinNumber.Is(Parser.LooseLeafVolumeNumber) && !volume.MaxNumber.Is(Parser.SpecialVolumeNumber) && volume.MinNumber > 0)
        {
            return volume.Name;
        }

        if (!chapter.MinNumber.Is(Parser.DefaultChapterNumber) && !chapter.IsSpecial && chapter.MinNumber > 0)
        {
            return chapter.Range;
        }

        return null;
    }

    private static string? ResolveSeriesWriteVolumeIndex(Series series, Volume volume, Chapter chapter,
        IReadOnlyList<Chapter> allChapters)
    {
        var explicitIndex = ResolveChapterVolumeIndex(chapter, volume);
        if (!string.IsNullOrEmpty(explicitIndex))
        {
            return explicitIndex;
        }

        // BookService.ParseInfo requires a non-empty series_index/group-position to honor series name when Series.Name != dc:title
        var chapterTitle = !string.IsNullOrWhiteSpace(chapter.TitleName) ? chapter.TitleName.Trim() : chapter.Title?.Trim();
        if (!string.Equals(series.Name.Trim(), chapterTitle, StringComparison.Ordinal))
        {
            if (allChapters.Count == 1)
            {
                return "1";
            }

            var idx = allChapters
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.Id)
                .ToList()
                .FindIndex(c => c.Id == chapter.Id);
            return (idx >= 0 ? idx + 1 : 1).ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static string FormatSeriesIndex(float value)
    {
        var rounded = MathF.Round(value);
        return MathF.Abs(value - rounded) < 0.0001f
            ? ((int)rounded).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private void UpdateMangaFileTimestamps(MangaFile mangaFile, Chapter chapter, Series series)
    {
        var fileInfo = new FileInfo(mangaFile.FilePath);
        if (!fileInfo.Exists) return;

        var writeTimeUtc = fileInfo.LastWriteTimeUtc;
        mangaFile.Bytes = fileInfo.Length;
        mangaFile.FileLastWriteTimeUtc = writeTimeUtc;
        mangaFile.KoreaderHash = KoreaderHelper.HashContents(mangaFile.FilePath);

        if (mangaFile.AnalyzedFileWriteTimeUtc != null)
        {
            mangaFile.AnalyzedFileWriteTimeUtc = writeTimeUtc;
        }

        if (chapter.CoverFileWriteTimeUtc != null)
        {
            chapter.CoverFileWriteTimeUtc = writeTimeUtc;
        }

        // FolderChangeCheck.IsWrittenBeforeScan requires series.LastFolderScanned to be strictly in a later second than writeTimeUtc.ToLocalTime()
        var minScannedLocal = writeTimeUtc.ToLocalTime().Truncate(TimeSpan.TicksPerSecond).AddSeconds(1);
        if (series.LastFolderScanned < minScannedLocal)
        {
            series.UpdateLastFolderScanned(minScannedLocal);
            unitOfWork.SeriesRepository.Update(series);
        }

        unitOfWork.DataContext.Entry(mangaFile).State = EntityState.Modified;
        unitOfWork.ChapterRepository.Update(chapter);
    }

    private void MarkMangaFileDirtyForRescan(MangaFile mangaFile)
    {
        // Setting Bytes = -1 forces FolderChangeCheck.IsUnchanged and ParseFiles to re-parse this epub on incremental scan
        mangaFile.Bytes = -1;
        if (File.Exists(mangaFile.FilePath))
        {
            mangaFile.KoreaderHash = KoreaderHelper.HashContents(mangaFile.FilePath);
        }

        unitOfWork.DataContext.Entry(mangaFile).State = EntityState.Modified;
    }

    private void TryEnqueueLibraryRescan(int libraryId)
    {
        try
        {
            lock (TaskScheduler.ScanRequestLock)
            {
                ScanJobQueue.Enqueue<ITaskScheduler>(t => t.EnqueueScanLibrary(libraryId, false));
            }
        }
        catch (InvalidOperationException ex)
        {
            logger.LogDebug(ex, "[EpubMetadataWriter] Hangfire JobStorage not initialized; skipping automatic rescan enqueue for library {LibraryId}", libraryId);
        }
    }

    private static (string SeriesName, string VolumeIndex, bool IsGrouped) GetCurrentChapterSeriesState(
        Chapter chapter, Volume volume, Series series, int totalChaptersInSeries)
    {
        var effectiveTitle = !string.IsNullOrWhiteSpace(chapter.TitleName)
            ? chapter.TitleName.Trim()
            : chapter.Title?.Trim();
        var explicitVol = ResolveChapterVolumeIndex(chapter, volume);

        var isGrouped = !volume.MinNumber.Is(Parser.LooseLeafVolumeNumber)
                        || totalChaptersInSeries > 1
                        || (!string.IsNullOrWhiteSpace(effectiveTitle) &&
                            !string.Equals(series.Name.Trim(), effectiveTitle, StringComparison.Ordinal));

        if (!isGrouped)
        {
            return (string.Empty, string.Empty, false);
        }

        return (series.Name, explicitVol ?? string.Empty, true);
    }

    private async Task<string> NextAvailableVolumeIndexAsync(int libraryId, Series? existingTargetSeries,
        int currentSeriesId, int currentChapterId, CancellationToken ct)
    {
        if (existingTargetSeries == null)
        {
            return "1";
        }

        var volumes = await unitOfWork.DataContext.Volume
            .AsNoTracking()
            .Include(v => v.Chapters)
            .Where(v => v.SeriesId == existingTargetSeries.Id)
            .ToListAsync(ct);

        var numberedMax = volumes
            .Where(v => !v.MinNumber.Is(Parser.LooseLeafVolumeNumber) && !v.MaxNumber.Is(Parser.SpecialVolumeNumber) && v.MinNumber > 0)
            .Where(v => v.Chapters.Any(c => c.Id != currentChapterId))
            .Select(v => v.MaxNumber)
            .DefaultIfEmpty(0f)
            .Max();

        if (numberedMax > 0f)
        {
            return ((int)MathF.Floor(numberedMax) + 1).ToString(CultureInfo.InvariantCulture);
        }

        if (existingTargetSeries.Id != currentSeriesId && volumes.SelectMany(v => v.Chapters).Any(c => c.Id != currentChapterId))
        {
            // Target series currently holds an unnumbered loose-leaf book which will be promoted to Volume 1
            return "2";
        }

        return "1";
    }

    private async Task<List<int>> EnsureTargetSeriesPreparedForMergeAsync(int targetSeriesId, bool backupEnabled,
        bool promoteSingleLooseLeafToVolOne, CancellationToken ct)
    {
        var updatedIds = new List<int>();
        var targetSeries = await LoadSeriesGraphAsync(targetSeriesId, ct);
        if (targetSeries == null) return updatedIds;

        var allChapters = targetSeries.Volumes.SelectMany(v => v.Chapters).ToList();
        var isSingleLooseLeaf = allChapters.Count == 1 &&
                                targetSeries.Volumes.All(v => v.MinNumber.Is(Parser.LooseLeafVolumeNumber));

        if (promoteSingleLooseLeafToVolOne && isSingleLooseLeaf)
        {
            var chapter = allChapters[0];
            var volume = targetSeries.Volumes.First();
            var epubFiles = chapter.Files
                .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
                .ToList();

            var promotedVol = ExtractLikelyVolumeIndexFromBook(chapter, volume, targetSeries.Name) ?? "1";
            var repairedTitle = epubFiles.Count > 0
                ? ResolveCleanTitleForRegroupedChapter(chapter, epubFiles[0].FilePath, targetSeries.Name, promotedVol)
                : null;

            var promoteReq = new EpubMetadataWriteRequest
            {
                Title = repairedTitle,
                SeriesName = targetSeries.Name,
                SeriesSortName = targetSeries.SortName,
                VolumeIndex = promotedVol,
                ForceStandalone = false,
            };

            var promoted = false;
            foreach (var mf in epubFiles)
            {
                var backupPath = backupEnabled ? ResolveBackupPath(targetSeries.Library, mf) : null;
                if (await WriteMetadataToFileAsync(mf.FilePath, promoteReq, backupPath, ct))
                {
                    MarkMangaFileDirtyForRescan(mf);
                    promoted = true;
                }
            }

            if (promoted)
            {
                if (!string.Equals(targetSeries.OriginalName, targetSeries.Name, StringComparison.Ordinal))
                {
                    targetSeries.OriginalName = targetSeries.Name;
                    targetSeries.NormalizedOriginalName = targetSeries.NormalizedName;
                    unitOfWork.SeriesRepository.Update(targetSeries);
                }

                updatedIds.Add(chapter.Id);
            }

            return updatedIds;
        }

        if (!string.Equals(targetSeries.OriginalName, targetSeries.Name, StringComparison.Ordinal))
        {
            foreach (var volume in targetSeries.Volumes)
            {
                foreach (var chapter in volume.Chapters)
                {
                    var epubFiles = chapter.Files
                        .Where(f => f.Format == MangaFormat.Epub && IsEpubExtension(f.FilePath))
                        .ToList();
                    if (epubFiles.Count == 0) continue;

                    var req = BuildSeriesWriteRequestForChapter(targetSeries, volume, chapter, includeSeriesMetadata: false, allChapters);
                    var written = false;
                    foreach (var mf in epubFiles)
                    {
                        var backupPath = backupEnabled ? ResolveBackupPath(targetSeries.Library, mf) : null;
                        if (await WriteMetadataToFileAsync(mf.FilePath, req, backupPath, ct))
                        {
                            UpdateMangaFileTimestamps(mf, chapter, targetSeries);
                            written = true;
                        }
                    }

                    if (written)
                    {
                        updatedIds.Add(chapter.Id);
                    }
                }
            }

            targetSeries.OriginalName = targetSeries.Name;
            targetSeries.NormalizedOriginalName = targetSeries.NormalizedName;
            unitOfWork.SeriesRepository.Update(targetSeries);
        }

        return updatedIds;
    }

    private async Task<Series?> FindExistingSeriesByTargetNameAsync(int libraryId, string targetSeriesName,
        int? excludeSeriesId, CancellationToken ct)
    {
        var trimmed = targetSeriesName.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        var normalizedTarget = trimmed.ToNormalized();
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            return await unitOfWork.DataContext.Series
                .AsNoTracking()
                .FirstOrDefaultAsync(s =>
                    s.LibraryId == libraryId &&
                    (excludeSeriesId == null || s.Id != excludeSeriesId.Value) &&
                    s.Name == trimmed, ct);
        }

        return await unitOfWork.DataContext.Series
            .AsNoTracking()
            .FirstOrDefaultAsync(s =>
                s.LibraryId == libraryId &&
                (excludeSeriesId == null || s.Id != excludeSeriesId.Value) &&
                (s.NormalizedName == normalizedTarget ||
                 (!string.IsNullOrEmpty(s.NormalizedLocalizedName) && s.NormalizedLocalizedName == normalizedTarget)), ct);
    }

    private static string? ExtractLikelyVolumeIndexFromBook(Chapter chapter, Volume volume, string? seriesName)
    {
        var explicitVol = ResolveChapterVolumeIndex(chapter, volume);
        if (!string.IsNullOrEmpty(explicitVol)) return explicitVol;

        foreach (var candidateText in new[]
                 {
                     chapter.TitleName,
                     chapter.Title,
                     seriesName,
                     Path.GetFileNameWithoutExtension(chapter.Files.FirstOrDefault()?.FilePath ?? string.Empty)
                 })
        {
            var (_, volGuess) = SplitTitleIntoBaseAndVolume(candidateText);
            if (!string.IsNullOrEmpty(volGuess))
            {
                return volGuess;
            }
        }

        return null;
    }

    private static (string BaseSeriesName, string? VolumeIndex) ExtractSuggestedBaseAndVolume(
        Chapter chapter, Volume volume, string seriesName)
    {
        var explicitVol = ResolveChapterVolumeIndex(chapter, volume);
        foreach (var candidateText in new[]
                 {
                     seriesName,
                     chapter.TitleName,
                     chapter.Title,
                     Path.GetFileNameWithoutExtension(chapter.Files.FirstOrDefault()?.FilePath ?? string.Empty)
                 })
        {
            if (string.IsNullOrWhiteSpace(candidateText)) continue;
            var (baseTitle, volGuess) = SplitTitleIntoBaseAndVolume(candidateText);
            if (!EpubEncodingHelper.IsGarbledWithReplacementChars(baseTitle) && !string.IsNullOrEmpty(baseTitle))
            {
                return (baseTitle, explicitVol ?? volGuess);
            }
        }

        return (seriesName.Trim(), explicitVol);
    }

    private static (string BaseTitle, string? VolumeIndex) SplitTitleIntoBaseAndVolume(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (string.Empty, null);
        var trimmed = text.Trim();

        var m = TrailingBookVolumeRegex().Match(trimmed);
        if (!m.Success)
        {
            return (trimmed, null);
        }

        var rawNum = new[] { m.Groups["v1"].Value, m.Groups["v2"].Value, m.Groups["v3"].Value, m.Groups["v4"].Value }
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (string.IsNullOrEmpty(rawNum) ||
            !float.TryParse(rawNum, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            return (trimmed, null);
        }

        // Guard against 4-digit years if somehow matched
        if (parsed >= 1900 && parsed <= 2099 && m.Groups["v4"].Success)
        {
            return (trimmed, null);
        }

        var baseTitle = m.Groups["base"].Value.TrimEnd(' ', '-', '_', '.', ',');
        return (string.IsNullOrEmpty(baseTitle) ? trimmed : baseTitle, FormatSeriesIndex(parsed));
    }

    private static int ComputePrefixSimilarity(string normBase, string candidateNorm)
    {
        if (string.IsNullOrEmpty(normBase) || string.IsNullOrEmpty(candidateNorm)) return 0;
        if (candidateNorm.StartsWith(normBase, StringComparison.OrdinalIgnoreCase) ||
            normBase.StartsWith(candidateNorm, StringComparison.OrdinalIgnoreCase))
        {
            return 1000 + Math.Min(normBase.Length, candidateNorm.Length);
        }

        var max = Math.Min(normBase.Length, candidateNorm.Length);
        var common = 0;
        while (common < max && char.ToLowerInvariant(normBase[common]) == char.ToLowerInvariant(candidateNorm[common]))
        {
            common++;
        }

        return common >= 3 ? common : 0;
    }

    private static string? ResolveCleanTitleForRegroupedChapter(Chapter chapter, string epubPath,
        string effectiveSeriesName, string effectiveVolIndex)
    {
        var currentTitle = !string.IsNullOrWhiteSpace(chapter.TitleName) ? chapter.TitleName.Trim() : chapter.Title?.Trim();
        if (!string.IsNullOrEmpty(currentTitle) && !EpubEncodingHelper.ContainsReplacementChar(currentTitle))
        {
            return null;
        }

        var recovered = EpubEncodingHelper.TryExtractCleanOpfMetadata(epubPath);
        if (recovered != null && !string.IsNullOrWhiteSpace(recovered.Title) &&
            !EpubEncodingHelper.IsGarbledWithReplacementChars(recovered.Title))
        {
            return recovered.Title.Trim();
        }

        var fileDerived = EpubEncodingHelper.TryDeriveCleanTitleFromFilePath(epubPath);
        if (!string.IsNullOrWhiteSpace(fileDerived) && !EpubEncodingHelper.IsGarbledWithReplacementChars(fileDerived))
        {
            return fileDerived;
        }

        if (!string.IsNullOrWhiteSpace(effectiveSeriesName) && !EpubEncodingHelper.IsGarbledWithReplacementChars(effectiveSeriesName))
        {
            return !string.IsNullOrWhiteSpace(effectiveVolIndex)
                ? $"{effectiveSeriesName} {effectiveVolIndex}"
                : effectiveSeriesName;
        }

        return null;
    }

    private string ResolveBackupPath(Library library, MangaFile mangaFile)
    {
        var fullFilePath = Path.GetFullPath(mangaFile.FilePath);
        var normalizedFile = Parser.NormalizePath(fullFilePath);

        foreach (var folder in library.Folders)
        {
            var rootFull = Parser.NormalizePath(Path.GetFullPath(folder.Path)).TrimEnd('/');
            if (normalizedFile.StartsWith(rootFull + "/", StringComparison.Ordinal))
            {
                var relative = normalizedFile[(rootFull.Length + 1)..]
                    .Replace('/', Path.DirectorySeparatorChar);
                return Path.Join(directoryService.EpubBackupDirectory, library.Id.ToString(CultureInfo.InvariantCulture), relative);
            }
        }

        var fallbackName = $"{mangaFile.Id}_{Path.GetFileName(fullFilePath)}";
        return Path.Join(directoryService.EpubBackupDirectory, library.Id.ToString(CultureInfo.InvariantCulture), fallbackName);
    }

    private async Task<Chapter?> LoadChapterGraphAsync(int chapterId, CancellationToken ct)
    {
        return await unitOfWork.DataContext.Chapter
            .Include(c => c.Files)
            .Include(c => c.Genres)
            .Include(c => c.Tags)
            .Include(c => c.CoverImageFile)
            .Include(c => c.People)
                .ThenInclude(cp => cp.Person)
            .Include(c => c.Volume)
                .ThenInclude(v => v.Series)
                    .ThenInclude(s => s.Library)
                        .ThenInclude(l => l.Folders)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == chapterId, ct);
    }

    private async Task<Series?> LoadSeriesGraphAsync(int seriesId, CancellationToken ct)
    {
        return await unitOfWork.DataContext.Series
            .Include(s => s.Library)
                .ThenInclude(l => l.Folders)
            .Include(s => s.Metadata)
                .ThenInclude(m => m.Genres)
            .Include(s => s.Metadata)
                .ThenInclude(m => m.Tags)
            .Include(s => s.Metadata)
                .ThenInclude(m => m.People)
                    .ThenInclude(sp => sp.Person)
            .Include(s => s.Volumes)
                .ThenInclude(v => v.Chapters)
                    .ThenInclude(c => c.Files)
            .Include(s => s.Volumes)
                .ThenInclude(v => v.Chapters)
                    .ThenInclude(c => c.Genres)
            .Include(s => s.Volumes)
                .ThenInclude(v => v.Chapters)
                    .ThenInclude(c => c.Tags)
            .Include(s => s.Volumes)
                .ThenInclude(v => v.Chapters)
                    .ThenInclude(c => c.People)
                        .ThenInclude(cp => cp.Person)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == seriesId, ct);
    }

    private static List<string> GetChapterPeopleForRole(Chapter chapter, PersonRole role)
    {
        return chapter.People
            .Where(cp => cp.Role == role && cp.Person != null && !string.IsNullOrWhiteSpace(cp.Person.Name))
            .OrderBy(cp => cp.OrderWeight)
            .Select(cp => cp.Person.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> GetSeriesPeopleForRole(Models.Entities.Metadata.SeriesMetadata metadata, PersonRole role)
    {
        return metadata.People
            .Where(sp => sp.Role == role && sp.Person != null && !string.IsNullOrWhiteSpace(sp.Person.Name))
            .OrderBy(sp => sp.OrderWeight)
            .Select(sp => sp.Person.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<string> SelectRoleNames(Chapter chapter, Models.Entities.Metadata.SeriesMetadata metadata, PersonRole role)
    {
        return chapter.IsPersonRoleLocked(role)
            ? GetChapterPeopleForRole(chapter, role)
            : GetSeriesPeopleForRole(metadata, role);
    }

    private static XElement? FindExistingCoverManifestItem(XElement manifest, XElement? metadata)
    {
        var items = manifest.Elements().Where(e => e.Name.LocalName == "item").ToList();

        // 1. EPUB 3 properties="cover-image"
        var epub3Cover = items.FirstOrDefault(item =>
        {
            var props = (string?)item.Attribute("properties");
            return !string.IsNullOrWhiteSpace(props) &&
                   props.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("cover-image", StringComparer.Ordinal);
        });
        if (epub3Cover != null && IsImageMediaType((string?)epub3Cover.Attribute("media-type")))
        {
            return epub3Cover;
        }

        // 2. EPUB 2 <meta name="cover" content="itemId"/>
        var coverMetaId = metadata?.Elements()
            .Where(e => e.Name.LocalName == "meta" &&
                        string.Equals((string?)e.Attribute("name"), "cover", StringComparison.OrdinalIgnoreCase))
            .Select(e => (string?)e.Attribute("content"))
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

        if (!string.IsNullOrWhiteSpace(coverMetaId))
        {
            var epub2Cover = items.FirstOrDefault(i => (string?)i.Attribute("id") == coverMetaId);
            if (epub2Cover != null && IsImageMediaType((string?)epub2Cover.Attribute("media-type")))
            {
                return epub2Cover;
            }
        }

        return null;
    }

    private static bool IsImageMediaType(string? mediaType)
    {
        return !string.IsNullOrWhiteSpace(mediaType) &&
               mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveManifestHrefToZipPath(string opfDir, string href, ZipArchive sourceZip)
    {
        var rawCombined = CombineZipPath(opfDir, href);
        var unescapedCombined = CombineZipPath(opfDir, Uri.UnescapeDataString(href));

        if (sourceZip.GetEntry(rawCombined) != null) return rawCombined;
        if (sourceZip.GetEntry(unescapedCombined) != null) return unescapedCombined;

        var matched = FindZipEntry(sourceZip, unescapedCombined);
        return matched?.FullName ?? unescapedCombined;
    }

    private static string GetZipDirectory(string zipEntryPath)
    {
        var normalized = zipEntryPath.Replace('\\', '/').TrimStart('/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash < 0 ? string.Empty : normalized[..(lastSlash + 1)];
    }

    private static string CombineZipPath(string baseDir, string relativeHref)
    {
        var combined = (baseDir + relativeHref.Replace('\\', '/')).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(combined.Length);
        foreach (var segment in combined)
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(segment);
        }

        return string.Join('/', stack);
    }

    private static bool ZipPathsEqual(string a, string b)
    {
        return string.Equals(
            a.Replace('\\', '/').TrimStart('/'),
            b.Replace('\\', '/').TrimStart('/'),
            StringComparison.Ordinal);
    }

    private static XElement? FindMainTitleElement(XElement metadata)
    {
        var titles = metadata.Elements(DcNs + "title").ToList();
        if (titles.Count == 0) return null;

        var collectionTitleIds = metadata.Elements()
            .Where(e => e.Name.LocalName == "meta"
                        && (string?)e.Attribute("property") == "title-type"
                        && string.Equals(e.Value.Trim(), "collection", StringComparison.OrdinalIgnoreCase))
            .Select(e => ((string?)e.Attribute("refines"))?.TrimStart('#'))
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.Ordinal);

        var mainRefinedId = metadata.Elements()
            .Where(e => e.Name.LocalName == "meta"
                        && (string?)e.Attribute("property") == "title-type"
                        && string.Equals(e.Value.Trim(), "main", StringComparison.OrdinalIgnoreCase))
            .Select(e => ((string?)e.Attribute("refines"))?.TrimStart('#'))
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));

        if (!string.IsNullOrEmpty(mainRefinedId))
        {
            var matched = titles.FirstOrDefault(t => (string?)t.Attribute("id") == mainRefinedId);
            if (matched != null) return matched;
        }

        return titles.FirstOrDefault(t =>
        {
            var id = (string?)t.Attribute("id");
            return string.IsNullOrEmpty(id) || !collectionTitleIds.Contains(id);
        });
    }

    private static void RemoveDuplicateMainTitles(XElement metadata, XElement keptMainTitle)
    {
        var collectionTitleIds = metadata.Elements()
            .Where(e => e.Name.LocalName == "meta"
                        && (string?)e.Attribute("property") == "title-type"
                        && string.Equals(e.Value.Trim(), "collection", StringComparison.OrdinalIgnoreCase))
            .Select(e => ((string?)e.Attribute("refines"))?.TrimStart('#'))
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.Ordinal);

        var extras = metadata.Elements(DcNs + "title")
            .Where(t => t != keptMainTitle)
            .Where(t =>
            {
                var id = (string?)t.Attribute("id");
                return string.IsNullOrEmpty(id) || !collectionTitleIds.Contains(id);
            })
            .ToList();

        RemoveElementsAndRefines(metadata, extras);
    }

    private static bool IsPublicationOrUntypedDate(XElement dateElem)
    {
        var ev = GetEventAttribute(dateElem);
        return string.IsNullOrWhiteSpace(ev) || string.Equals(ev.Trim(), "publication", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetEventAttribute(XElement elem)
    {
        return (string?)elem.Attribute(OpfNs + "event") ?? (string?)elem.Attribute("event");
    }

    private static bool IsManagedCreator(XElement metadata, XElement creatorElem)
    {
        var roles = GetCreatorRoles(metadata, creatorElem);
        // Unrefined dc:creator defaults to writer (aut) in both EPUB spec and BookService.ApplyCreators
        if (roles.Count == 0) return true;
        return roles.Any(r => ManagedMarcRoles.Contains(r));
    }

    private static bool IsCreatorInRoleSet(XElement metadata, XElement creatorElem, HashSet<string> roleSet)
    {
        var roles = GetCreatorRoles(metadata, creatorElem);
        return roles.Count > 0 && roles.Any(roleSet.Contains);
    }

    private static List<string> GetCreatorRoles(XElement metadata, XElement creatorElem)
    {
        var roles = new List<string>();
        var opfRole = (string?)creatorElem.Attribute(OpfNs + "role") ?? (string?)creatorElem.Attribute("role");
        if (!string.IsNullOrWhiteSpace(opfRole))
        {
            roles.Add(opfRole.Trim());
        }

        var id = (string?)creatorElem.Attribute("id");
        if (!string.IsNullOrWhiteSpace(id))
        {
            var target = $"#{id}";
            var refinedRoles = metadata.Elements()
                .Where(e => e.Name.LocalName == "meta"
                            && (string?)e.Attribute("refines") == target
                            && (string?)e.Attribute("property") == "role")
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v));
            roles.AddRange(refinedRoles);
        }

        return roles;
    }

    private static void AppendCreatorsForRole(XElement metadata, XNamespace pkgNs, bool isEpub3, HashSet<string> usedIds,
        IReadOnlyList<string> names, string marcRole)
    {
        foreach (var name in CleanDistinctValues(names))
        {
            var cleanName = name.Replace(",", string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanName)) continue;

            var creatorId = AllocateId(usedIds, $"kavita-{marcRole}");
            var creatorElem = new XElement(DcNs + "creator",
                new XAttribute("id", creatorId),
                cleanName);

            if (!isEpub3)
            {
                creatorElem.SetAttributeValue(OpfNs + "role", marcRole);
            }

            metadata.Add(creatorElem);
            metadata.Add(new XElement(pkgNs + "meta",
                new XAttribute("refines", $"#{creatorId}"),
                new XAttribute("property", "role"),
                new XAttribute("scheme", "marc:relators"),
                marcRole));
        }
    }

    private static bool IsIsbnIdentifierElement(XElement metadata, XElement idElem)
    {
        var scheme = (string?)idElem.Attribute(OpfNs + "scheme") ?? (string?)idElem.Attribute("scheme");
        if (!string.IsNullOrWhiteSpace(scheme) && scheme.Equals("ISBN", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var val = idElem.Value.Trim();
        if (val.StartsWith("isbn:", StringComparison.OrdinalIgnoreCase) ||
            val.StartsWith("urn:isbn:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var id = (string?)idElem.Attribute("id");
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (id.Equals("pub-id", StringComparison.OrdinalIgnoreCase) &&
                (ArticleNumberHelper.IsValidIsbn10(val) || ArticleNumberHelper.IsValidIsbn13(val)))
            {
                return true;
            }

            var target = $"#{id}";
            var idType = metadata.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "meta"
                                     && (string?)e.Attribute("refines") == target
                                     && (string?)e.Attribute("property") == "identifier-type");
            if (idType != null && (idType.Value.Trim() == "15" || idType.Value.Trim().Equals("isbn", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeIsbn(string raw)
    {
        return raw.Trim()
            .Replace("urn:isbn:", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("isbn:", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("-", string.Empty)
            .Trim();
    }

    private static bool IsSeriesCollectionMeta(XElement metadata, XElement collectionMeta)
    {
        var id = (string?)collectionMeta.Attribute("id");
        if (string.IsNullOrWhiteSpace(id)) return true;

        var typeMeta = metadata.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "meta"
                                 && (string?)e.Attribute("refines") == $"#{id}"
                                 && (string?)e.Attribute("property") == "collection-type");
        if (typeMeta == null) return true;
        return string.Equals(typeMeta.Value.Trim(), "series", StringComparison.OrdinalIgnoreCase);
    }

    private static void RemoveElementsAndRefines(XElement metadata, IEnumerable<XElement> elements)
    {
        RemoveElementsAndRefines(metadata, elements, preserveGroupPosition: false, out _);
    }

    private static void RemoveElementsAndRefines(XElement metadata, IEnumerable<XElement> elements,
        bool preserveGroupPosition, out string? preservedGroupPositionOut)
    {
        preservedGroupPositionOut = null;
        var list = elements.ToList();
        if (list.Count == 0) return;

        var refTargets = list
            .Select(e => (string?)e.Attribute("id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => $"#{id}")
            .ToHashSet(StringComparer.Ordinal);

        if (refTargets.Count > 0)
        {
            var refines = metadata.Elements()
                .Where(e => e.Name.LocalName == "meta" && refTargets.Contains((string?)e.Attribute("refines") ?? string.Empty))
                .ToList();

            if (preserveGroupPosition)
            {
                preservedGroupPositionOut = refines
                    .FirstOrDefault(e => (string?)e.Attribute("property") == "group-position")?.Value.Trim();
            }

            foreach (var r in refines) r.Remove();
        }

        foreach (var e in list) e.Remove();
    }

    private static void RemoveLegacyMetaByName(XElement metadata, string metaName)
    {
        var items = metadata.Elements()
            .Where(e => e.Name.LocalName == "meta" &&
                        string.Equals((string?)e.Attribute("name"), metaName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var item in items) item.Remove();
    }

    private static void RemoveRefinesByProperty(XElement metadata, string refinesTarget, string propertyName)
    {
        var items = metadata.Elements()
            .Where(e => e.Name.LocalName == "meta"
                        && (string?)e.Attribute("refines") == refinesTarget
                        && (string?)e.Attribute("property") == propertyName)
            .ToList();
        foreach (var item in items) item.Remove();
    }

    private static void EnsureNamespacePrefix(XElement package, XElement metadata, string prefix, XNamespace ns)
    {
        if (package.GetPrefixOfNamespace(ns) != null || metadata.GetPrefixOfNamespace(ns) != null)
        {
            return;
        }

        metadata.SetAttributeValue(XNamespace.Xmlns + prefix, ns.NamespaceName);
    }

    private static HashSet<string> CollectExistingIds(XElement package)
    {
        return package.DescendantsAndSelf()
            .Select(e => (string?)e.Attribute("id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string AllocateId(HashSet<string> usedIds, string prefix)
    {
        var index = 1;
        while (true)
        {
            var candidate = $"{prefix}-{index}";
            if (usedIds.Add(candidate))
            {
                return candidate;
            }

            index++;
        }
    }

    private static IEnumerable<string> CleanDistinctValues(IEnumerable<string> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in values)
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                yield return trimmed;
            }
        }
    }

    private static byte[] SerializeXmlDocument(XDocument doc)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = Utf8NoBom,
            Indent = true,
            OmitXmlDeclaration = false
        };
        using (var writer = XmlWriter.Create(ms, settings))
        {
            doc.Save(writer);
        }

        return ms.ToArray();
    }

    private static void TryCopyEntryTimestamp(ZipArchiveEntry source, ZipArchiveEntry dest)
    {
        try
        {
            dest.LastWriteTime = source.LastWriteTime;
        }
        catch
        {
            // Ignore out-of-range ZIP DOS timestamps on malformed archives
        }
    }

    private static void PreserveUnixFilePermissions(string existingPath, string tempPath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        try
        {
            var mode = File.GetUnixFileMode(existingPath);
            File.SetUnixFileMode(tempPath, mode);
        }
        catch
        {
            // Best effort on filesystems that don't support POSIX modes (e.g. CIFS/FAT mounts)
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    private static bool IsEpubExtension(string? filePath)
    {
        return !string.IsNullOrWhiteSpace(filePath) &&
               string.Equals(Path.GetExtension(filePath), ".epub", StringComparison.OrdinalIgnoreCase);
    }

    private static void UpdateMaxVersion(ConcurrentDictionary<int, long> dict, int id, long version)
    {
        while (true)
        {
            if (!dict.TryGetValue(id, out var existing))
            {
                if (dict.TryAdd(id, version)) return;
                continue;
            }

            if (existing >= version) return;
            if (dict.TryUpdate(id, version, existing)) return;
        }
    }

    private sealed record CoverReplacementPlan(
        bool IsNewManifestItem,
        string ItemId,
        string ManifestHref,
        string MediaType,
        string ZipEntryPath,
        string? OldZipEntryPathToRemove,
        byte[] ImageBytes);
}
