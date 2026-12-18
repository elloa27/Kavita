using System.IO.Abstractions;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using AutoMapper;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.API.Services.Metadata;
using Kavita.API.Services.Plus;
using Kavita.API.Services.ReadingLists;
using Kavita.API.Services.Scanner;
using Kavita.API.Services.SignalR;
using Kavita.Database.Tests;
using Kavita.Models;
using Kavita.Models.AutoMapper;
using Kavita.Models.Builders;
using Kavita.Models.Entities;
using Kavita.Models.Entities.Enums;
using Kavita.Models.Entities.Person;
using Kavita.Models.Parser;
using Kavita.Services.Builders;
using Kavita.Services.Metadata;
using Kavita.Services.Reading;
using Kavita.Services.Scanner;
using Kavita.Services.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;
using Xunit.Abstractions;

namespace Kavita.Services.Tests.Metadata;

public class EpubMetadataWriterTests(ITestOutputHelper testOutputHelper) : AbstractDbTest(testOutputHelper)
{
    private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";

    private static BookService CreateBookService(IUnitOfWork? uow = null)
    {
        var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), new FileSystem());
        return new BookService(
            Substitute.For<ILogger<BookService>>(),
            ds,
            Substitute.For<IMediaErrorService>(),
            uow ?? Substitute.For<IUnitOfWork>());
    }

    private static EpubMetadataWriter CreateWriter(IUnitOfWork? uow = null, IDirectoryService? ds = null)
    {
        var unitOfWork = uow ?? Substitute.For<IUnitOfWork>();
        var dirService = ds ?? new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), new FileSystem());
        var settingsService = new EpubMetadataSettingsService(unitOfWork);
        return new EpubMetadataWriter(
            unitOfWork,
            dirService,
            settingsService,
            Substitute.For<ICacheService>(),
            Substitute.For<ILogger<EpubMetadataWriter>>());
    }

    [Fact]
    public async Task RoundTrip_Epub2_WritesAllFieldsAndPreservesUnrelatedMetadata()
    {
        var tempDir = CreateScratchDirectory();
        try
        {
            var epubPath = Path.Join(tempDir, "epub2-book.epub");
            CreateSyntheticEpub(epubPath, epubVersion: "2.0", opfZipPath: "content.opf", includeCover: true, includeCalibreExtras: false);

            var writer = CreateWriter();
            var bookService = CreateBookService();

            var request = new EpubMetadataWriteRequest
            {
                Title = "수정된 1권 제목",
                Summary = "수정된 줄거리 내용입니다.",
                Language = "ko",
                UpdateReleaseDate = true,
                ReleaseDate = new DateTime(2024, 8, 15),
                Publishers = ["문학동네", "민음사"],
                Creators = new EpubCreatorsInput
                {
                    Writers = ["김작가", "이공저"],
                    Translators = ["박번역"],
                    Editors = ["최편집"],
                    Illustrators = ["정일러"],
                    CoverArtists = ["한표지"],
                    Colorists = ["윤채색"],
                },
                Subjects = ["판타지", "모험", "회귀"],
                Isbn = "9788937460470",
                SeriesName = "위대한 연대기",
                SeriesSortName = "연대기, 위대한",
                VolumeIndex = "2",
            };

            var ok = await writer.WriteMetadataToFileAsync(epubPath, request);
            Assert.True(ok);

            AssertMimetypeStoredFirst(epubPath);

            var info = bookService.GetComicInfo(epubPath, out var strictOpenError);
            Assert.Null(strictOpenError);
            Assert.NotNull(info);

            Assert.Equal("수정된 1권 제목", info.Title);
            Assert.Equal("수정된 줄거리 내용입니다.", info.Summary);
            Assert.Equal("ko", info.LanguageISO);
            Assert.Equal(2024, info.Year);
            Assert.Equal(8, info.Month);
            Assert.Equal(15, info.Day);
            Assert.Equal("문학동네,민음사", info.Publisher);
            Assert.Equal("김작가,이공저", info.Writer.TrimEnd(','));
            Assert.Equal("박번역", info.Translator.TrimEnd(','));
            Assert.Equal("최편집", info.Editor.TrimEnd(','));
            Assert.Equal("정일러", info.Inker.TrimEnd(','));
            Assert.Equal("한표지", info.CoverArtist.TrimEnd(','));
            Assert.Equal("윤채색", info.Colorist.TrimEnd(','));
            Assert.Equal("판타지,모험,회귀", info.Genre);
            Assert.Equal("9788937460470", info.Isbn);
            Assert.Equal("위대한 연대기", info.Series);
            Assert.Equal("연대기, 위대한", info.SeriesSort);
            Assert.Equal("2", info.Volume);

            // Verify EPUB 2 opf:role attributes AND preserved unrelated tags
            var opfDoc = ReadOpfFromEpub(epubPath, "content.opf");
            var metadata = opfDoc.Root!.Element(OpfNs + "metadata")!;
            Assert.Equal("Public domain notice", metadata.Element(DcNs + "rights")?.Value);
            Assert.Equal("2020-01-01T00:00:00Z",
                metadata.Elements(DcNs + "date").FirstOrDefault(d => (string?)d.Attribute(OpfNs + "event") == "conversion")?.Value);
            Assert.Contains(metadata.Elements(DcNs + "creator"),
                c => c.Value == "박번역" && (string?)c.Attribute(OpfNs + "role") == "trl");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RoundTrip_Epub3_WritesRefinesAndOpensStrictly()
    {
        var tempDir = CreateScratchDirectory();
        try
        {
            var epubPath = Path.Join(tempDir, "epub3-book.epub");
            CreateSyntheticEpub(epubPath, epubVersion: "3.0", opfZipPath: "OEBPS/content.opf", includeCover: true, includeCalibreExtras: false);

            var writer = CreateWriter();
            var bookService = CreateBookService();

            var request = new EpubMetadataWriteRequest
            {
                Title = "EPUB3 챕터 제목",
                Summary = "EPUB3 줄거리",
                Language = "ja",
                UpdateReleaseDate = true,
                ReleaseDate = new DateTime(2025, 3, 21),
                Publishers = ["카도카와"],
                Creators = new EpubCreatorsInput
                {
                    Writers = ["미아키 스가루"],
                    Translators = ["현정수"],
                    CoverArtists = ["E9L"],
                },
                Subjects = ["라이트노벨", "드라마"],
                Isbn = "9788926799017",
                SeriesName = "삼일간의 행복 시리즈",
                SeriesSortName = "행복 시리즈, 삼일간의",
                VolumeIndex = "1",
            };

            Assert.True(await writer.WriteMetadataToFileAsync(epubPath, request));
            AssertMimetypeStoredFirst(epubPath);

            var info = bookService.GetComicInfo(epubPath, out var strictOpenError);
            Assert.Null(strictOpenError);
            Assert.NotNull(info);

            Assert.Equal("EPUB3 챕터 제목", info.Title);
            Assert.Equal("EPUB3 줄거리", info.Summary);
            Assert.Equal("ja", info.LanguageISO);
            Assert.Equal(2025, info.Year);
            Assert.Equal(3, info.Month);
            Assert.Equal(21, info.Day);
            Assert.Equal("카도카와", info.Publisher);
            Assert.Equal("미아키 스가루", info.Writer.TrimEnd(','));
            Assert.Equal("현정수", info.Translator.TrimEnd(','));
            Assert.Equal("E9L", info.CoverArtist.TrimEnd(','));
            Assert.Equal("라이트노벨,드라마", info.Genre);
            Assert.Equal("9788926799017", info.Isbn);
            Assert.Equal("삼일간의 행복 시리즈", info.Series);
            Assert.Equal("행복 시리즈, 삼일간의", info.SeriesSort);
            Assert.Equal("1", info.Volume);

            var parsed = bookService.ParseInfo(epubPath);
            Assert.NotNull(parsed);
            Assert.Equal("삼일간의 행복 시리즈", parsed.Series);
            Assert.Equal("1", parsed.Volumes);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CalibreEpub_PreservesCalibreSpecificTagsAndBookProducer()
    {
        var tempDir = CreateScratchDirectory();
        try
        {
            var epubPath = Path.Join(tempDir, "calibre-book.epub");
            CreateSyntheticEpub(epubPath, epubVersion: "2.0", opfZipPath: "content.opf", includeCover: true, includeCalibreExtras: true);

            var writer = CreateWriter();
            var bookService = CreateBookService();

            var request = new EpubMetadataWriteRequest
            {
                Title = "칼리버 도서 수정본",
                SeriesName = "칼리버 시리즈",
                VolumeIndex = "3",
                Subjects = ["SF", "우주"],
            };

            Assert.True(await writer.WriteMetadataToFileAsync(epubPath, request));

            var info = bookService.GetComicInfo(epubPath, out var strictOpenError);
            Assert.Null(strictOpenError);
            Assert.NotNull(info);
            Assert.Equal("칼리버 도서 수정본", info.Title);
            Assert.Equal("칼리버 시리즈", info.Series);
            Assert.Equal("3", info.Volume);
            Assert.Equal(8.0f, info.UserRating); // calibre:rating preserved!

            var opfDoc = ReadOpfFromEpub(epubPath, "content.opf");
            var metadata = opfDoc.Root!.Element(OpfNs + "metadata")!;
            Assert.Contains(metadata.Elements(DcNs + "contributor"),
                c => c.Value.Contains("calibre", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(metadata.Elements(OpfNs + "meta"),
                m => (string?)m.Attribute("name") == "calibre:user_categories");
            Assert.Contains(metadata.Elements(OpfNs + "meta"),
                m => (string?)m.Attribute("name") == "calibre:timestamp");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task EpubWithoutCover_AndNestedOpfSubfolder_AddsAndReplacesCover()
    {
        var tempDir = CreateScratchDirectory();
        try
        {
            var epubPath = Path.Join(tempDir, "nested-no-cover.epub");
            CreateSyntheticEpub(epubPath, epubVersion: "3.0", opfZipPath: "OPS/package/sub/book.opf", includeCover: false, includeCalibreExtras: false);

            var newCoverPath = Path.Join(tempDir, "uploaded-cover.png");
            CreateSolidPng(newCoverPath, width: 120, height: 180, r: 40, g: 120, b: 220);

            var writer = CreateWriter();
            var bookService = CreateBookService();

            // 1. Add cover to an EPUB that originally had NO cover and has OPF deep in OPS/package/sub/
            Assert.True(await writer.WriteMetadataToFileAsync(epubPath, new EpubMetadataWriteRequest
            {
                Title = "표지 추가 테스트",
                CoverImagePath = newCoverPath
            }));

            var info = bookService.GetComicInfo(epubPath, out var strictOpenError);
            Assert.Null(strictOpenError);
            Assert.Equal("표지 추가 테스트", info!.Title);

            using (var openedCover = bookService.OpenCover(epubPath))
            {
                Assert.NotNull(openedCover);
                using var ms = new MemoryStream();
                ((Models.Images.ImageSource.FromStream)openedCover.Source).Stream.CopyTo(ms);
                using var img = Image.NewFromBuffer(ms.ToArray());
                Assert.Equal(120, img.Width);
                Assert.Equal(180, img.Height);
            }

            // 2. Replace existing JPEG cover on an EPUB using a PNG with alpha channel
            var jpgCoverEpub = Path.Join(tempDir, "existing-jpg-cover.epub");
            CreateSyntheticEpub(jpgCoverEpub, epubVersion: "2.0", opfZipPath: "OEBPS/content.opf", includeCover: true, includeCalibreExtras: false);

            var replacementPng = Path.Join(tempDir, "replacement-rgba.png");
            CreateSolidPng(replacementPng, width: 160, height: 240, r: 200, g: 50, b: 60, alpha: 180);

            Assert.True(await writer.WriteMetadataToFileAsync(jpgCoverEpub, new EpubMetadataWriteRequest
            {
                CoverImagePath = replacementPng
            }));

            using (var openedReplaced = bookService.OpenCover(jpgCoverEpub))
            {
                Assert.NotNull(openedReplaced);
                using var ms = new MemoryStream();
                ((Models.Images.ImageSource.FromStream)openedReplaced.Source).Stream.CopyTo(ms);
                using var img = Image.NewFromBuffer(ms.ToArray());
                Assert.Equal(160, img.Width);
                Assert.Equal(240, img.Height);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("not-a-zip")]
    [InlineData("missing-container")]
    [InlineData("malformed-opf")]
    public async Task CorruptedEpub_LeavesOriginalFileBytesAndTimestampUntouched(string corruptionKind)
    {
        var tempDir = CreateScratchDirectory();
        try
        {
            var epubPath = Path.Join(tempDir, $"corrupt-{corruptionKind}.epub");
            CreateCorruptedEpub(epubPath, corruptionKind);

            var fixedTimeUtc = new DateTime(2023, 5, 10, 12, 30, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(epubPath, fixedTimeUtc);
            var originalBytes = await File.ReadAllBytesAsync(epubPath);

            var writer = CreateWriter();
            var result = await writer.WriteMetadataToFileAsync(epubPath, new EpubMetadataWriteRequest
            {
                Title = "이 제목은 기록되면 안 됨"
            });

            Assert.False(result);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(epubPath));
            Assert.Equal(fixedTimeUtc, File.GetLastWriteTimeUtc(epubPath));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task EndToEnd_LibraryToggle_BackupOnce_AndScannerUnchangedCheck()
    {
        var (unitOfWork, context, _) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "library");
            var seriesFolder = Path.Join(libraryRoot, "MySeries");
            var configRoot = Path.Join(tempDir, "config");
            var epubBackupDir = Path.Join(configRoot, "epub-backups");
            Directory.CreateDirectory(seriesFolder);
            Directory.CreateDirectory(configRoot);

            var epubPath = Path.Join(seriesFolder, "vol1.epub");
            CreateSyntheticEpub(epubPath, epubVersion: "3.0", opfZipPath: "OEBPS/content.opf", includeCover: true, includeCalibreExtras: false);
            var originalBytes = await File.ReadAllBytesAsync(epubPath);
            var initialWriteUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(epubPath, initialWriteUtc);

            var ds = Substitute.For<IDirectoryService>();
            ds.EpubBackupDirectory.Returns(epubBackupDir);
            ds.CoverImageDirectory.Returns(Path.Join(configRoot, "covers"));

            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var cacheService = Substitute.For<ICacheService>();
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService, cacheService,
                Substitute.For<ILogger<EpubMetadataWriter>>());
            var bookService = CreateBookService(unitOfWork);

            var bookLibrary = new LibraryBuilder("MyBooks", LibraryType.Book)
                .WithFolderPath(new FolderPathBuilder(libraryRoot).Build())
                .Build();
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();

            var mangaFile = new MangaFileBuilder(epubPath, MangaFormat.Epub, 1)
                .WithBytes(originalBytes.Length)
                .Build();
            mangaFile.FileLastWriteTimeUtc = initialWriteUtc;

            var chapter = new ChapterBuilder("1")
                .WithTitle("원래 제목")
                .WithFile(mangaFile)
                .Build();
            chapter.TitleName = "변경된 챕터 제목";
            chapter.TitleNameLocked = true;
            chapter.SummaryLocked = false;

            var series = new SeriesBuilder("새로운 시리즈 이름")
                .WithFormat(MangaFormat.Epub)
                .WithVolume(new VolumeBuilder("1")
                    .WithChapter(chapter)
                    .Build())
                .Build();
            series.Library = bookLibrary;
            series.LibraryId = bookLibrary.Id;
            series.FolderPath = Parser.NormalizePath(seriesFolder);
            series.UpdateLastFolderScanned(initialWriteUtc.ToLocalTime().AddMinutes(5));
            series.Metadata.Summary = "시리즈 전체 줄거리";
            series.Metadata.Genres.Add(new GenreBuilder("판타지").Build());

            unitOfWork.SeriesRepository.Add(series);
            await unitOfWork.CommitAsync();

            // 1. Toggle is OFF -> epub file & modification time MUST NOT change
            await writer.WriteChapterMetadataAsync(chapter.Id);
            Assert.Equal(initialWriteUtc, File.GetLastWriteTimeUtc(epubPath));
            Assert.False(Directory.Exists(epubBackupDir));

            // 2. Enable Toggle + Backup -> First write backs up original & updates epub + MangaFile timestamps
            await settingsService.UpdateLibrarySettingsAsync(bookLibrary.Id, LibraryType.Book,
                writeMetadataToEpub: true, backupEpubBeforeWrite: true);

            await writer.WriteChapterMetadataAsync(chapter.Id);

            var expectedBackupPath = Path.Join(epubBackupDir, bookLibrary.Id.ToString(), "MySeries", "vol1.epub");
            Assert.True(File.Exists(expectedBackupPath));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(expectedBackupPath));

            // 3. Second write (Series metadata) -> Updates epub WITHOUT overwriting the original backup, and preserves chapter locks
            await writer.WriteSeriesMetadataAsync(series.Id, includeSeriesMetadata: true);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(expectedBackupPath));

            var reloadedChapter = await context.Chapter.Include(c => c.Files).SingleAsync(c => c.Id == chapter.Id);
            var reloadedSeries = await context.Series.SingleAsync(s => s.Id == series.Id);
            var reloadedFile = reloadedChapter.Files.Single();

            Assert.True(reloadedChapter.TitleNameLocked);
            Assert.False(reloadedChapter.SummaryLocked);

            // Verify FolderChangeCheck sees the file as UNCHANGED so next scan skips re-reading
            var diskInfo = new FileInfo(epubPath);
            var onDiskStamp = new FileStamp(Parser.NormalizePath(epubPath), diskInfo.Length, diskInfo.LastWriteTimeUtc);
            var knownFile = new KnownFile(reloadedFile.Id, Parser.NormalizePath(epubPath), reloadedFile.Bytes, reloadedFile.FileLastWriteTimeUtc);
            Assert.True(FolderChangeCheck.IsFileUnchanged(onDiskStamp, knownFile, reloadedSeries.LastFolderScanned));

            // Verify reading back from disk matches both Chapter Title and Series Metadata
            var comicInfo = bookService.GetComicInfo(epubPath, out var strictErr);
            Assert.Null(strictErr);
            Assert.NotNull(comicInfo);
            Assert.Equal("변경된 챕터 제목", comicInfo.Title);
            Assert.Equal("새로운 시리즈 이름", comicInfo.Series);
            Assert.Equal("시리즈 전체 줄거리", comicInfo.Summary);
            Assert.Equal("판타지", comicInfo.Genre);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RealFixtures_RoleRefinementAndTitleWithVolume_KeepReaderPagesAndStrictValidity()
    {
        var tempDir = CreateScratchDirectory();
        try
        {
            var fixturesDir = Path.Join(Directory.GetCurrentDirectory(), "../../../Test Data/BookService");
            var roleEpub = Path.Join(tempDir, "Role Refinement.epub");
            var volEpub = Path.Join(tempDir, "TitleWithVolume.epub");
            File.Copy(Path.Join(fixturesDir, "Role Refinement.epub"), roleEpub);
            File.Copy(Path.Join(fixturesDir, "TitleWithVolume.epub"), volEpub);

            var writer = CreateWriter();
            var bookService = CreateBookService();

            var pagesBefore = bookService.GetNumberOfPages(roleEpub);
            Assert.True(pagesBefore > 0);

            Assert.True(await writer.WriteMetadataToFileAsync(roleEpub, new EpubMetadataWriteRequest
            {
                Title = "삼일간의 행복 개정판",
                Creators = new EpubCreatorsInput
                {
                    Writers = ["미아키 스가루"],
                    Translators = ["현정수"],
                    CoverArtists = ["E9L"],
                },
                Subjects = ["소설", "로맨스"],
            }));

            var info = bookService.GetComicInfo(roleEpub, out var strictError);
            Assert.Null(strictError);
            Assert.NotNull(info);
            Assert.Equal("삼일간의 행복 개정판", info.Title);
            Assert.Equal("미아키 스가루", info.Writer.TrimEnd(','));
            Assert.Equal("현정수", info.Translator.TrimEnd(','));
            Assert.Equal("E9L", info.CoverArtist.TrimEnd(','));
            Assert.Equal(pagesBefore, bookService.GetNumberOfPages(roleEpub));

            using (var cover = bookService.OpenCover(roleEpub))
            {
                Assert.NotNull(cover);
            }

            Assert.True(await writer.WriteMetadataToFileAsync(volEpub, new EpubMetadataWriteRequest
            {
                Title = "액셀 월드 2권",
                SeriesName = "액셀 월드",
                VolumeIndex = "2",
            }));

            var volInfo = bookService.GetComicInfo(volEpub, out var volStrictError);
            Assert.Null(volStrictError);
            Assert.Equal("액셀 월드 2권", volInfo!.Title);
            Assert.Equal("액셀 월드", volInfo.Series);
            Assert.Equal("2", volInfo.Volume);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task FullScannerIntegration_NormalScanSkips_AndForceScanPreservesUpdatedMetadata()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "BookLib");
            var seriesFolder = Path.Join(libraryRoot, "TestBookSeries");
            Directory.CreateDirectory(seriesFolder);

            var epubPath = Path.Join(seriesFolder, "book1.epub");
            CreateSyntheticEpub(epubPath, epubVersion: "3.0", opfZipPath: "OEBPS/content.opf", includeCover: true, includeCalibreExtras: false);
            ScannerHelper.Backdate(libraryRoot, TimeSpan.FromMinutes(10));

            var bookLibrary = new LibraryBuilder("NovelLibrary", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("bookadmin", "bookadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);

            // 1. Initial scan imports the epub
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            await settingsService.UpdateLibrarySettingsAsync(bookLibrary.Id, LibraryType.Book, true, false);

            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            // 2. Simulate user editing Chapter Title, Series Name, and Genre in Kavita UI (unlocked fields to prove even unlocked fields match!)
            var importedSeries = await context.Series
                .Include(s => s.Metadata).ThenInclude(m => m.Genres)
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .SingleAsync(s => s.LibraryId == bookLibrary.Id);

            importedSeries.Name = "변경된 시리즈명";
            importedSeries.NormalizedName = Parser.Normalize(importedSeries.Name);
            importedSeries.SortName = "변경된 시리즈명";
            importedSeries.Metadata.Genres.Clear();
            importedSeries.Metadata.Genres.Add(new GenreBuilder("미스터리").Build());

            var importedChapter = importedSeries.Volumes.SelectMany(v => v.Chapters).Single();
            importedChapter.TitleName = "변경된 1권 제목";
            await unitOfWork.CommitAsync();

            await writer.WriteChapterMetadataAsync(importedChapter.Id);
            await writer.WriteSeriesMetadataAsync(importedSeries.Id, includeSeriesMetadata: true);
            context.ChangeTracker.Clear();

            // 3. Normal library scan -> FolderChangeCheck sees unchanged file and skips rescanning!
            var scannedAtBeforeNormalScan = (await context.Series.AsNoTracking().SingleAsync(s => s.Id == importedSeries.Id)).LastFolderScanned;
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            var scannedAtAfterNormalScan = (await context.Series.AsNoTracking().SingleAsync(s => s.Id == importedSeries.Id)).LastFolderScanned;
            Assert.Equal(scannedAtBeforeNormalScan, scannedAtAfterNormalScan);

            // 4. Force scan -> Re-reads the epub from disk and preserves all updated values!
            context.ChangeTracker.Clear();
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: true);
            context.ChangeTracker.Clear();

            var afterForceSeries = await context.Series
                .AsNoTracking()
                .Include(s => s.Metadata).ThenInclude(m => m.Genres)
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .SingleAsync(s => s.LibraryId == bookLibrary.Id);

            Assert.Equal("변경된 시리즈명", afterForceSeries.Name);
            var afterForceChapter = afterForceSeries.Volumes.SelectMany(v => v.Chapters).Single();
            Assert.Equal("변경된 1권 제목", afterForceChapter.TitleName);
            Assert.Contains(afterForceSeries.Metadata.Genres, g => g.NormalizedTitle == Parser.Normalize("미스터리"));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RegroupScannerIntegration_GroupTwoStandaloneBooksAcrossFolders_IntoNewSeries()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "BookLib");
            var folderA = Path.Join(libraryRoot, "BookA");
            var folderB = Path.Join(libraryRoot, "BookB");
            Directory.CreateDirectory(folderA);
            Directory.CreateDirectory(folderB);

            var epubA = Path.Join(folderA, "alpha.epub");
            var epubB = Path.Join(folderB, "beta.epub");
            CreateSyntheticEpub(epubA, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);
            CreateSyntheticEpub(epubB, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            await writer.WriteMetadataToFileAsync(epubA, new EpubMetadataWriteRequest { Title = "외톨이 소녀" });
            await writer.WriteMetadataToFileAsync(epubB, new EpubMetadataWriteRequest { Title = "외톨이 소년" });
            ScannerHelper.Backdate(libraryRoot, TimeSpan.FromMinutes(10));

            var bookLibrary = new LibraryBuilder("NovelLibrary", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("bookadmin", "bookadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();
            await settingsService.UpdateLibrarySettingsAsync(bookLibrary.Id, LibraryType.Book, true, false);

            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            var initialSeries = await context.Series
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .Where(s => s.LibraryId == bookLibrary.Id)
                .ToListAsync();
            Assert.Equal(2, initialSeries.Count);

            var chapA = initialSeries.Single(s => s.Name == "외톨이 소녀").Volumes.SelectMany(v => v.Chapters).Single();
            var chapB = initialSeries.Single(s => s.Name == "외톨이 소년").Volumes.SelectMany(v => v.Chapters).Single();

            var infoBefore = await writer.GetChapterEpubSeriesInfoAsync(chapA.Id);
            Assert.NotNull(infoBefore);
            Assert.True(infoBefore!.WriteMetadataEnabled);
            Assert.Equal(string.Empty, infoBefore.SeriesName);
            Assert.Equal(string.Empty, infoBefore.VolumeIndex);

            // Group first book into a brand-new series as Volume 1
            Assert.True(await writer.ApplyChapterMetadataAndRegroupIfNeededAsync(chapA.Id, "청춘 연대기", "1"));
            context.ChangeTracker.Clear();
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            context.ChangeTracker.Clear();

            // Group second book into the same series leaving VolumeIndex blank -> auto-assigned Volume 2
            var chapBAfterFirstScan = await context.Series
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .Where(s => s.LibraryId == bookLibrary.Id && s.Name == "외톨이 소년")
                .SelectMany(s => s.Volumes.SelectMany(v => v.Chapters))
                .SingleAsync();

            Assert.True(await writer.ApplyChapterMetadataAndRegroupIfNeededAsync(chapBAfterFirstScan.Id, "청춘 연대기", ""));
            context.ChangeTracker.Clear();
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            context.ChangeTracker.Clear();

            var finalSeries = await context.Series
                .AsNoTracking()
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .Where(s => s.LibraryId == bookLibrary.Id)
                .ToListAsync();

            var merged = Assert.Single(finalSeries);
            Assert.Equal("청춘 연대기", merged.Name);
            Assert.Equal(["1", "2"], merged.Volumes.OrderBy(v => v.MinNumber).Select(v => v.Name).ToArray());
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RegroupScannerIntegration_AddBookToExistingLooseLeafSeries_AndMergeSeriesIntoExisting()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "BookLib");
            var f1 = Path.Join(libraryRoot, "Dungeon1");
            var f2 = Path.Join(libraryRoot, "Dungeon2");
            var f3 = Path.Join(libraryRoot, "Dungeon3");
            Directory.CreateDirectory(f1);
            Directory.CreateDirectory(f2);
            Directory.CreateDirectory(f3);

            var epub1 = Path.Join(f1, "d1.epub");
            var epub2 = Path.Join(f2, "d2.epub");
            var epub3 = Path.Join(f3, "d3.epub");
            CreateSyntheticEpub(epub1, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);
            CreateSyntheticEpub(epub2, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);
            CreateSyntheticEpub(epub3, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            await writer.WriteMetadataToFileAsync(epub1, new EpubMetadataWriteRequest { Title = "던전 탐험기" });
            await writer.WriteMetadataToFileAsync(epub2, new EpubMetadataWriteRequest { Title = "던전 탐험기 외전" });
            await writer.WriteMetadataToFileAsync(epub3, new EpubMetadataWriteRequest { Title = "던전 탐험기 완결편" });
            ScannerHelper.Backdate(libraryRoot, TimeSpan.FromMinutes(10));

            var bookLibrary = new LibraryBuilder("NovelLibrary", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("bookadmin", "bookadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();
            await settingsService.UpdateLibrarySettingsAsync(bookLibrary.Id, LibraryType.Book, true, false);

            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            // 1. Add "던전 탐험기 외전" to existing standalone "던전 탐험기" via Chapter edit
            var chap2 = await context.Series
                .Where(s => s.LibraryId == bookLibrary.Id && s.Name == "던전 탐험기 외전")
                .SelectMany(s => s.Volumes.SelectMany(v => v.Chapters))
                .SingleAsync();

            Assert.True(await writer.ApplyChapterMetadataAndRegroupIfNeededAsync(chap2.Id, "던전 탐험기", ""));
            context.ChangeTracker.Clear();
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            context.ChangeTracker.Clear();

            // 2. Merge "던전 탐험기 완결편" into "던전 탐험기" via Series rename merge
            var series3 = await context.Series.SingleAsync(s => s.LibraryId == bookLibrary.Id && s.Name == "던전 탐험기 완결편");
            var mergedTargetId = await writer.MergeSeriesIntoExistingAsync(series3.Id, "던전 탐험기");
            Assert.NotNull(mergedTargetId);

            context.ChangeTracker.Clear();
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            context.ChangeTracker.Clear();

            var remaining = await context.Series
                .AsNoTracking()
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .Where(s => s.LibraryId == bookLibrary.Id)
                .ToListAsync();

            var merged = Assert.Single(remaining);
            Assert.Equal("던전 탐험기", merged.Name);
            Assert.Equal(["1", "2", "3"], merged.Volumes.OrderBy(v => v.MinNumber).Select(v => v.Name).ToArray());
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task RegroupScannerIntegration_SplitBookWithVolumeInTitleOutOfSeries_StaysStandaloneEvenOnForceScan()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "BookLib");
            var seriesFolder = Path.Join(libraryRoot, "Overlord");
            Directory.CreateDirectory(seriesFolder);

            var epub1 = Path.Join(seriesFolder, "Overlord Vol. 1.epub");
            var epub2 = Path.Join(seriesFolder, "Overlord Vol. 2.epub");
            CreateSyntheticEpub(epub1, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);
            CreateSyntheticEpub(epub2, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            await writer.WriteMetadataToFileAsync(epub1, new EpubMetadataWriteRequest
            {
                Title = "오버로드 Vol. 1",
                SeriesName = "오버로드",
                VolumeIndex = "1",
            });
            await writer.WriteMetadataToFileAsync(epub2, new EpubMetadataWriteRequest
            {
                Title = "오버로드 Vol. 2",
                SeriesName = "오버로드",
                VolumeIndex = "2",
            });
            ScannerHelper.Backdate(libraryRoot, TimeSpan.FromMinutes(10));

            var bookLibrary = new LibraryBuilder("NovelLibrary", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("bookadmin", "bookadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();
            await settingsService.UpdateLibrarySettingsAsync(bookLibrary.Id, LibraryType.Book, true, false);

            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            var grouped = await context.Series
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .SingleAsync(s => s.LibraryId == bookLibrary.Id);
            Assert.Equal("오버로드", grouped.Name);
            Assert.Equal(2, grouped.Volumes.Count);

            var vol2Chapter = grouped.Volumes.Single(v => v.Name == "2").Chapters.Single();
            var vol2Info = await writer.GetChapterEpubSeriesInfoAsync(vol2Chapter.Id);
            Assert.Equal("오버로드", vol2Info!.SeriesName);
            Assert.Equal("2", vol2Info.VolumeIndex);

            // Split Vol. 2 out to standalone by clearing SeriesName
            Assert.True(await writer.ApplyChapterMetadataAndRegroupIfNeededAsync(vol2Chapter.Id, "", ""));
            context.ChangeTracker.Clear();

            // Incremental scan splits it into a standalone series
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            context.ChangeTracker.Clear();

            var afterIncremental = await context.Series
                .AsNoTracking()
                .Include(s => s.Volumes)
                .Where(s => s.LibraryId == bookLibrary.Id)
                .OrderBy(s => s.Name)
                .ToListAsync();

            Assert.Equal(2, afterIncremental.Count);
            Assert.Contains(afterIncremental, s => s.Name == "오버로드" && s.Volumes.Count == 1);
            Assert.Contains(afterIncremental, s => s.Name == "오버로드 Vol. 2" && s.Volumes.All(v => Math.Abs(v.MinNumber - Parser.LooseLeafVolumeNumber) < 0.01f));

            // Force scan must NOT re-merge "오버로드 Vol. 2" back into "오버로드" despite "Vol. 2" in title & filename!
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: true);
            context.ChangeTracker.Clear();

            var afterForce = await context.Series
                .AsNoTracking()
                .Include(s => s.Volumes)
                .Where(s => s.LibraryId == bookLibrary.Id)
                .ToListAsync();

            Assert.Equal(2, afterForce.Count);
            Assert.Contains(afterForce, s => s.Name == "오버로드" && s.Volumes.Count == 1);
            Assert.Contains(afterForce, s => s.Name == "오버로드 Vol. 2");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task LegacyCp949AndShiftJisOpf_RecoversCleanTitleAndWriter_WithoutReplacementChars()
    {
        var (unitOfWork, _, _) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            EpubEncodingHelper.EnsureRegistered();
            var cp949Epub = Path.Join(tempDir, "mercedes_1.epub");
            CreateSyntheticEpub(cp949Epub, "2.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);

            // Overwrite OEBPS/content.opf with raw CP949 bytes while misdeclaring encoding="utf-8" (real-world broken EPUB pattern!)
            var cp949OpfXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" xmlns:dc="http://purl.org/dc/elements/1.1/" version="2.0" unique-identifier="bookid">
              <metadata>
                <dc:identifier id="bookid">urn:uuid:12345678-1234-1234-1234-1234567890ab</dc:identifier>
                <dc:title>이지러진 달의 메르세데스 1</dc:title>
                <dc:creator>호노오 아타마(염두)</dc:creator>
                <dc:language>ko</dc:language>
              </metadata>
              <manifest>
                <item id="chap1" href="chapter1.xhtml" media-type="application/xhtml+xml"/>
                <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
              </manifest>
              <spine toc="ncx"><itemref idref="chap1"/></spine>
            </package>
            """;
            using (var zip = ZipFile.Open(cp949Epub, ZipArchiveMode.Update))
            {
                zip.GetEntry("OEBPS/content.opf")!.Delete();
                var entry = zip.CreateEntry("OEBPS/content.opf");
                using var s = entry.Open();
                var cp949Bytes = Encoding.GetEncoding(949).GetBytes(cp949OpfXml.Trim());
                s.Write(cp949Bytes);
            }

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var bookService = new BookService(Substitute.For<ILogger<BookService>>(), ds, Substitute.For<IMediaErrorService>(), unitOfWork);

            var parsed = bookService.ParseInfo(cp949Epub);
            Assert.NotNull(parsed);
            Assert.Equal("이지러진 달의 메르세데스 1", parsed!.Title);
            Assert.DoesNotContain('\uFFFD', parsed.Title);

            var comicInfo = bookService.GetComicInfo(cp949Epub, out _);
            Assert.NotNull(comicInfo);
            Assert.Equal("이지러진 달의 메르세데스 1", comicInfo!.Title);
            Assert.Equal("호노오 아타마(염두)", comicInfo.Writer);

            // Writer must also rewrite legacy CP949 OPF into clean UTF-8 without throwing XmlException
            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            Assert.True(await writer.WriteMetadataToFileAsync(cp949Epub, new EpubMetadataWriteRequest
            {
                SeriesName = "이지러진 달의 메르세데스",
                VolumeIndex = "1",
            }));

            var afterWrite = bookService.ParseInfo(cp949Epub);
            Assert.Equal("이지러진 달의 메르세데스", afterWrite!.Series);
            Assert.Equal("1", afterWrite.Volumes);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BatchMergeSeries_HealsGarbledTitles_ExtractsTrailingNumbers_AndMergesAllIntoOneSeries()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "BookLib");
            var fOther = Path.Join(libraryRoot, "OtherBook");
            var f1 = Path.Join(libraryRoot, "\uFFFD\uFFFD_A");
            var f3 = Path.Join(libraryRoot, "\uFFFD\uFFFD_B");
            Directory.CreateDirectory(fOther);
            Directory.CreateDirectory(f1);
            Directory.CreateDirectory(f3);

            var epubOther = Path.Join(fOther, "other.epub");
            var epub1 = Path.Join(f1, "\uFFFD\uFFFD\uFFFD 1.epub");
            var epub3 = Path.Join(f3, "\uFFFD\uFFFD\uFFFD 3.epub");
            CreateSyntheticEpub(epubOther, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);
            CreateSyntheticEpub(epub1, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);
            CreateSyntheticEpub(epub3, "3.0", "OEBPS/content.opf", includeCover: false, includeCalibreExtras: false);

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            await writer.WriteMetadataToFileAsync(epubOther, new EpubMetadataWriteRequest { Title = "무관한 다른 소설" });
            await writer.WriteMetadataToFileAsync(epub1, new EpubMetadataWriteRequest { Title = "\uFFFD\uFFFD\uFFFD\uFFFD 1" });
            await writer.WriteMetadataToFileAsync(epub3, new EpubMetadataWriteRequest { Title = "\uFFFD\uFFFD\uFFFD\uFFFD 3" });
            ScannerHelper.Backdate(libraryRoot, TimeSpan.FromMinutes(10));

            var bookLibrary = new LibraryBuilder("NovelLibrary", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("bookadmin", "bookadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();
            await settingsService.UpdateLibrarySettingsAsync(bookLibrary.Id, LibraryType.Book, true, false);

            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            var brokenSeries = await context.Series
                .Where(s => s.LibraryId == bookLibrary.Id && s.Name != "무관한 다른 소설")
                .ToListAsync();
            Assert.Equal(2, brokenSeries.Count);

            var written = await writer.BatchMergeSeriesAsync(
                bookLibrary.Id,
                "이지러진 달의 메르세데스",
                brokenSeries.Select(s => s.Id).ToList());
            Assert.Equal(2, written);

            context.ChangeTracker.Clear();
            await scanner.ScanLibrary(bookLibrary.Id, forceUpdate: false);
            context.ChangeTracker.Clear();

            var finalSeries = await context.Series
                .AsNoTracking()
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .Where(s => s.LibraryId == bookLibrary.Id)
                .ToListAsync();

            Assert.Equal(2, finalSeries.Count);
            Assert.Contains(finalSeries, s => s.Name == "무관한 다른 소설");

            var merged = Assert.Single(finalSeries, s => s.Name == "이지러진 달의 메르세데스");
            Assert.Equal(["1", "3"], merged.Volumes.OrderBy(v => v.MinNumber).Select(v => v.Name).ToArray());
            var allChapterTitles = merged.Volumes.OrderBy(v => v.MinNumber).SelectMany(v => v.Chapters).Select(c => c.TitleName).ToArray();
            Assert.Equal(["이지러진 달의 메르세데스 1", "이지러진 달의 메르세데스 3"], allChapterTitles);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task StartupSelfHeal_RecoversExistingGarbledDbSeriesAndLegacyBodyHtml_WithoutManualForceScan()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "HealLib");
            var bookFolder = Path.Join(libraryRoot, "BookA");
            Directory.CreateDirectory(bookFolder);

            // Create an EPUB whose OPF was corrupted with U+FFFD, while its CP949 toc.ncx and XHTML body remain intact
            var epubPath = Path.Join(bookFolder, "\uFFFD\uFFFD_01.epub");
            var cp949 = Encoding.GetEncoding(949);
            using (var zipFs = new FileStream(epubPath, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(zipFs, ZipArchiveMode.Create))
            {
                var mime = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
                using (var ms = mime.Open())
                {
                    ms.Write(Encoding.ASCII.GetBytes("application/epub+zip"));
                }

                WriteTextEntry(zip, "META-INF/container.xml", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                      <rootfiles>
                        <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
                      </rootfiles>
                    </container>
                    """);

                WriteTextEntry(zip, "OEBPS/content.opf", $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <package xmlns="http://www.idpf.org/2007/opf" unique-identifier="BookId" version="2.0">
                      <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                        <dc:identifier id="BookId">urn:uuid:11111111-2222-3333-4444-555555555555</dc:identifier>
                        <dc:title>{"\uFFFD\uFFFD\uFFFD\uFFFD"} 1</dc:title>
                        <dc:creator>{"\uFFFD\uFFFD\uFFFD"}({"\uFFFD\uFFFD"})</dc:creator>
                        <dc:language>ko</dc:language>
                      </metadata>
                      <manifest>
                        <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
                        <item id="ch1" href="chapter1.xhtml" media-type="application/xhtml+xml"/>
                      </manifest>
                      <spine toc="ncx">
                        <itemref idref="ch1"/>
                      </spine>
                    </package>
                    """);

                var ncxEntry = zip.CreateEntry("OEBPS/toc.ncx", CompressionLevel.Optimal);
                using (var ns = ncxEntry.Open())
                {
                    const string ncxText = """
                        <?xml version="1.0" encoding="euc-kr"?>
                        <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
                          <docTitle><text>이지러진 달의 메르세데스 1권</text></docTitle>
                          <docAuthor><text>파이어헤드</text></docAuthor>
                          <navMap>
                            <navPoint id="np-1" playOrder="1">
                              <navLabel><text>제1장 달빛의 시작</text></navLabel>
                              <content src="chapter1.xhtml"/>
                            </navPoint>
                          </navMap>
                        </ncx>
                        """;
                    ns.Write(cp949.GetBytes(ncxText));
                }

                var htmlEntry = zip.CreateEntry("OEBPS/chapter1.xhtml", CompressionLevel.Optimal);
                using (var hs = htmlEntry.Open())
                {
                    const string htmlText = """
                        <html>
                          <head><meta charset="euc-kr"/><title>이지러진 달의 메르세데스 1권</title></head>
                          <body><p>한글 본문이 깨지지 않고 정상 출력됩니다.</p></body>
                        </html>
                        """;
                    hs.Write(cp949.GetBytes(htmlText));
                }
            }

            // Verify legacy CP949 body HTML decoding produces zero U+FFFD replacement chars
            var rawHtmlBytes = cp949.GetBytes("<html><head><meta charset=\"euc-kr\"/></head><body><p>한글 본문 정상 복구</p></body></html>");
            var decodedHtml = EpubEncodingHelper.DecodeTextBytesSmart(rawHtmlBytes, out var wasRecovered);
            Assert.True(wasRecovered);
            Assert.Contains("한글 본문 정상 복구", decodedHtml);
            Assert.DoesNotContain("\uFFFD", decodedHtml);

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            var bookLibrary = new LibraryBuilder("HealBookLibrary", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("healadmin", "healadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();

            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            // Now simulate pre-existing garbled database state from an older container version
            var existingSeries = await context.Series
                .Include(s => s.Metadata).ThenInclude(m => m.People).ThenInclude(mp => mp.Person)
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters).ThenInclude(c => c.People).ThenInclude(cp => cp.Person)
                .SingleAsync(s => s.LibraryId == bookLibrary.Id);

            existingSeries.Name = "\uFFFD\uFFFD\uFFFD\uFFFD 1";
            existingSeries.NormalizedName = "1";
            existingSeries.SortName = "\uFFFD\uFFFD\uFFFD\uFFFD 1";
            existingSeries.OriginalName = "\uFFFD\uFFFD\uFFFD\uFFFD 1";
            existingSeries.Metadata.People.Clear();
            var garbledPerson = new Kavita.Models.Builders.PersonBuilder("\uFFFD\uFFFD\uFFFD(\uFFFD\uFFFD)").Build();
            context.Person.Add(garbledPerson);
            await unitOfWork.CommitAsync();

            existingSeries.Metadata.People.Add(new Kavita.Models.Entities.Person.SeriesMetadataPeople
            {
                PersonId = garbledPerson.Id,
                Person = garbledPerson,
                SeriesMetadataId = existingSeries.Metadata.Id,
                SeriesMetadata = existingSeries.Metadata,
                Role = PersonRole.Writer
            });
            foreach (var ch in existingSeries.Volumes.SelectMany(v => v.Chapters))
            {
                ch.Title = "\uFFFD\uFFFD\uFFFD\uFFFD 1";
                ch.TitleName = "\uFFFD\uFFFD\uFFFD\uFFFD 1";
                ch.People.Clear();
            }
            await unitOfWork.CommitAsync();
            context.ChangeTracker.Clear();

            // Run startup self-healer
            var healedCount = await writer.HealGarbledEntitiesOnStartupAsync();
            Assert.Equal(1, healedCount);
            context.ChangeTracker.Clear();

            var healedSeries = await context.Series
                .AsNoTracking()
                .Include(s => s.Metadata).ThenInclude(m => m.People).ThenInclude(mp => mp.Person)
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .SingleAsync(s => s.Id == existingSeries.Id);

            Assert.Equal("이지러진 달의 메르세데스 1권", healedSeries.Name);
            Assert.DoesNotContain("\uFFFD", healedSeries.SortName);
            Assert.All(healedSeries.Volumes.SelectMany(v => v.Chapters), c => Assert.Equal("이지러진 달의 메르세데스 1권", c.TitleName));
            Assert.Contains(healedSeries.Metadata.People, mp => mp.Person.Name == "파이어헤드" && mp.Role == PersonRole.Writer);
            Assert.DoesNotContain(healedSeries.Metadata.People, mp => mp.Person.Name.Contains('\uFFFD'));
            Assert.False(await context.Person.AnyAsync(p => p.Name.Contains("\uFFFD")));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task NonStandardCp949ZipEntries_TextHtmlSpine_CountsPages_ExtractsCover_CountsWords_AndHealsZeroPageChapters()
    {
        var (unitOfWork, context, mapper) = await CreateDatabase();
        var tempDir = CreateScratchDirectory();
        try
        {
            var libraryRoot = Path.Join(tempDir, "QuirkLib");
            var seriesFolder = Path.Join(libraryRoot, "InstantCheat");
            Directory.CreateDirectory(seriesFolder);

            var epubPath = Path.Join(seriesFolder, "즉사 치트 01.epub");
            var cp949 = Encoding.GetEncoding(949);

            // Create a Windows-style CP949 ZIP entry archive with:
            // - Korean CP949 ZIP entry filenames ("OEBPS/본문1.html", "OEBPS/표지.jpg")
            // - CP949 content.opf with duplicate manifest IDs, bare '&', and text/html spine item
            // - Broken NCX pointing to a missing file
            using (var zipFs = new FileStream(epubPath, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(zipFs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: cp949))
            {
                var mime = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
                using (var ms = mime.Open())
                {
                    ms.Write(Encoding.ASCII.GetBytes("application/epub+zip"));
                }

                WriteTextEntry(zip, "META-INF/container.xml", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                      <rootfiles>
                        <rootfile full-path="oebps\content.opf" media-type="application/oebps-package+xml"/>
                      </rootfiles>
                    </container>
                    """);

                var opfEntry = zip.CreateEntry("OEBPS/content.opf", CompressionLevel.Optimal);
                using (var os = opfEntry.Open())
                {
                    const string opfXml = """
                        <?xml version="1.0" encoding="euc-kr"?>
                        <package xmlns="http://www.idpf.org/2007/opf" unique-identifier="BookId" version="2.0.1">
                          <metadata xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:opf="http://www.idpf.org/2007/opf">
                            <dc:identifier id="BookId">urn:uuid:99999999-8888-7777-6666-555555555555</dc:identifier>
                            <dc:title>즉사 치트 1 & 외전</dc:title>
                            <dc:creator>Tsuyoshi Fujitaka</dc:creator>
                            <dc:publisher>서울문화사</dc:publisher>
                            <dc:language>ko</dc:language>
                            <meta name="calibre:series" content="즉사 치트가 너무 최강이라"/>
                            <meta name="calibre:series_index" content="1"/>
                            <meta name="cover" content="cover-img"/>
                          </metadata>
                          <manifest>
                            <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
                            <item id="cover-img" href="표지.jpg" media-type="image/jpeg"/>
                            <item id="cover-img" href="표지.jpg" media-type="image/jpeg"/>
                            <item id="ch1" href="본문1.html" media-type="text/html"/>
                          </manifest>
                          <spine toc="ncx">
                            <itemref idref="ch1"/>
                            <itemref idref="missing-spine-item"/>
                          </spine>
                        </package>
                        """;
                    os.Write(cp949.GetBytes(opfXml));
                }

                var ncxEntry = zip.CreateEntry("OEBPS/toc.ncx", CompressionLevel.Optimal);
                using (var ns = ncxEntry.Open())
                {
                    const string ncxXml = """
                        <?xml version="1.0" encoding="euc-kr"?>
                        <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
                          <docTitle><text>즉사 치트 1</text></docTitle>
                          <navMap>
                            <navPoint playOrder="1">
                              <navLabel><text>프롤로그 & 제1장</text></navLabel>
                              <content src="missing_nav_target.xhtml"/>
                            </navPoint>
                          </navMap>
                        </ncx>
                        """;
                    ns.Write(cp949.GetBytes(ncxXml));
                }

                var coverEntry = zip.CreateEntry("OEBPS/표지.jpg", CompressionLevel.Optimal);
                using (var cs = coverEntry.Open())
                {
                    cs.Write(CreateSolidJpegBytes(80, 120));
                }

                var htmlEntry = zip.CreateEntry("OEBPS/본문1.html", CompressionLevel.Optimal);
                using (var hs = htmlEntry.Open())
                {
                    var bodySentence = string.Concat(Enumerable.Repeat("이세계에서 시작되는 이야기 본문 텍스트입니다. ", 25));
                    var htmlText = $"<html><head><meta charset=\"euc-kr\"/></head><body><p>{bodySentence}</p></body></html>";
                    hs.Write(cp949.GetBytes(htmlText));
                }
            }

            var fs = new FileSystem();
            var ds = new DirectoryService(Substitute.For<ILogger<DirectoryService>>(), fs);
            var mediaErrorService = Substitute.For<IMediaErrorService>();
            var bookService = new BookService(Substitute.For<ILogger<BookService>>(), ds, mediaErrorService, unitOfWork);

            // 1. Page count must be 1 (not 0 / "읽을 수 없음") and cover must open cleanly
            Assert.Equal(1, bookService.GetNumberOfPages(epubPath));
            using (var cover = bookService.OpenCover(epubPath))
            {
                Assert.NotNull(cover);
            }

            // 2. Full scanner + WordCountAnalyzerService must succeed with positive WordCount and zero errors
            var bookLibrary = new LibraryBuilder("QuirkBookLib", LibraryType.Book)
                .WithFolders([new FolderPath { Path = libraryRoot }])
                .Build();
            var admin = new AppUserBuilder("quirkadmin", "quirkadmin@kavita.com", Defaults.DefaultThemes[0])
                .WithLibrary(bookLibrary)
                .Build();
            unitOfWork.UserRepository.Add(admin);
            unitOfWork.LibraryRepository.Add(bookLibrary);
            await unitOfWork.CommitAsync();

            var scanner = CreateBookScannerService(unitOfWork, ds, fs, mapper);
            await scanner.ScanLibrary(bookLibrary.Id);
            context.ChangeTracker.Clear();

            var scannedSeries = await context.Series
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .SingleAsync(s => s.LibraryId == bookLibrary.Id);
            Assert.Equal(1, scannedSeries.Pages);

            var eventHub = Substitute.For<IEventHub>();
            var wordAnalyzer = new WordCountAnalyzerService(
                Substitute.For<ILogger<WordCountAnalyzerService>>(),
                unitOfWork, eventHub, mediaErrorService, ds);
            await wordAnalyzer.ScanSeries(bookLibrary.Id, scannedSeries.Id, forceUpdate: true);
            context.ChangeTracker.Clear();

            var afterWords = await context.Series.AsNoTracking().SingleAsync(s => s.Id == scannedSeries.Id);
            Assert.True(afterWords.WordCount > 50, $"Expected WordCount > 50, got {afterWords.WordCount}");

            // 3. Simulate pre-existing Pages == 0 ("읽을 수 없음") & stale MediaError row, then verify startup self-healer fixes both
            var trackedSeries = await context.Series
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters).ThenInclude(c => c.Files)
                .SingleAsync(s => s.Id == scannedSeries.Id);
            trackedSeries.Pages = 0;
            foreach (var v in trackedSeries.Volumes)
            {
                v.Pages = 0;
                foreach (var c in v.Chapters)
                {
                    c.Pages = 0;
                    foreach (var mf in c.Files) mf.Pages = 0;
                }
            }
            context.MediaError.Add(new MediaError
            {
                Extension = ".epub",
                FilePath = epubPath,
                Details = "NoPages",
                LibraryId = bookLibrary.Id,
                Producer = MediaErrorProducer.BookService,
                Reason = MediaErrorReason.NoPages
            });
            await unitOfWork.CommitAsync();
            context.ChangeTracker.Clear();

            var settingsService = new EpubMetadataSettingsService(unitOfWork);
            var writer = new EpubMetadataWriter(unitOfWork, ds, settingsService,
                Substitute.For<ICacheService>(), Substitute.For<ILogger<EpubMetadataWriter>>());

            var healed = await writer.HealGarbledEntitiesOnStartupAsync();
            Assert.True(healed >= 1);
            context.ChangeTracker.Clear();

            var healedSeries = await context.Series
                .AsNoTracking()
                .Include(s => s.Volumes).ThenInclude(v => v.Chapters)
                .SingleAsync(s => s.Id == scannedSeries.Id);
            Assert.Equal(1, healedSeries.Pages);
            Assert.All(healedSeries.Volumes.SelectMany(v => v.Chapters), c => Assert.Equal(1, c.Pages));
            Assert.False(await context.MediaError.AnyAsync(e => e.FilePath == epubPath));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    private static ScannerService CreateBookScannerService(IUnitOfWork unitOfWork, DirectoryService ds, IFileSystem fs, IMapper mapper)
    {
        var eventHub = Substitute.For<IEventHub>();
        var mediaErrorService = Substitute.For<IMediaErrorService>();
        var archiveService = new ArchiveService(Substitute.For<ILogger<ArchiveService>>(), ds, mediaErrorService);
        var bookService = new BookService(Substitute.For<ILogger<BookService>>(), ds, mediaErrorService, unitOfWork);
        var readingItemService = new ReadingItemService(archiveService, bookService, ds, Substitute.For<ILogger<ReadingItemService>>());

        var processSeries = new ProcessSeries(unitOfWork, Substitute.For<ILogger<ProcessSeries>>(),
            eventHub, ds, readingItemService, new FileService(fs),
            Substitute.For<IReadingListService>(), Substitute.For<IExternalMetadataService>());

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IUnitOfWork)).Returns(unitOfWork);
        serviceProvider.GetService(typeof(IProcessSeries)).Returns(processSeries);
        serviceProvider.GetService(typeof(IMetadataService)).Returns(Substitute.For<IMetadataService>());
        serviceProvider.GetService(typeof(IWordCountAnalyzerService)).Returns(Substitute.For<IWordCountAnalyzerService>());

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        return new ScannerService(unitOfWork, Substitute.For<ILogger<ScannerService>>(),
            Substitute.For<IMetadataService>(), Substitute.For<ICacheService>(),
            eventHub, ds, readingItemService, scopeFactory, mapper);
    }

    private static string CreateScratchDirectory()
    {
        var path = Path.Join(Path.GetTempPath(), $"KavitaEpubWriterTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void AssertMimetypeStoredFirst(string epubPath)
    {
        using var zip = ZipFile.OpenRead(epubPath);
        Assert.NotEmpty(zip.Entries);
        var first = zip.Entries[0];
        Assert.Equal("mimetype", first.FullName);
        Assert.Equal(first.Length, first.CompressedLength);
        using var reader = new StreamReader(first.Open(), Encoding.ASCII);
        Assert.Equal("application/epub+zip", reader.ReadToEnd());
    }

    private static XDocument ReadOpfFromEpub(string epubPath, string opfEntryPath)
    {
        using var zip = ZipFile.OpenRead(epubPath);
        var entry = zip.GetEntry(opfEntryPath)!;
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }

    private static void CreateSolidPng(string path, int width, int height, byte r, byte g, byte b, byte alpha = 255)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = alpha;
        }

        using var img = Image.NewFromMemory(pixels, width, height, 4, Enums.BandFormat.Uchar);
        img.WriteToFile(path);
    }

    private static byte[] CreateSolidJpegBytes(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (var i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = 90;
            pixels[i + 1] = 140;
            pixels[i + 2] = 190;
        }

        using var img = Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
        return img.WriteToBuffer(".jpg");
    }

    private static void CreateSyntheticEpub(string epubPath, string epubVersion, string opfZipPath,
        bool includeCover, bool includeCalibreExtras)
    {
        var isEpub3 = epubVersion.StartsWith('3');
        var opfDir = opfZipPath.Contains('/') ? opfZipPath[..(opfZipPath.LastIndexOf('/') + 1)] : string.Empty;

        using var fs = new FileStream(epubPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var mime = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
        using (var s = mime.Open())
        {
            s.Write(Encoding.ASCII.GetBytes("application/epub+zip"));
        }

        var containerXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="{opfZipPath}" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """;
        WriteTextEntry(zip, "META-INF/container.xml", containerXml);

        var coverMeta = includeCover && !isEpub3 ? """<meta name="cover" content="cover-img"/>""" : string.Empty;
        var coverItem = includeCover
            ? (isEpub3
                ? """<item id="cover-img" href="images/cover.jpg" media-type="image/jpeg" properties="cover-image"/>"""
                : """<item id="cover-img" href="images/cover.jpg" media-type="image/jpeg"/>""")
            : string.Empty;
        var navItem = isEpub3
            ? """<item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>"""
            : string.Empty;
        var ncxAttr = isEpub3 ? string.Empty : """ toc="ncx" """;
        var ncxItem = isEpub3 ? string.Empty : """<item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>""";

        var calibreMeta = includeCalibreExtras
            ? """
              <dc:contributor opf:role="bkp">calibre (7.0.0) [https://calibre-ebook.com]</dc:contributor>
              <meta name="calibre:timestamp" content="2024-01-01T00:00:00+00:00"/>
              <meta name="calibre:user_categories" content="{}"/>
              <meta name="calibre:rating" content="8.0"/>
              """
            : string.Empty;

        var convDate = isEpub3
            ? """<meta property="dcterms:modified">2024-01-01T00:00:00Z</meta>"""
            : """<dc:date opf:event="conversion">2020-01-01T00:00:00Z</dc:date>""";

        var opfXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:opf="http://www.idpf.org/2007/opf" version="{epubVersion}" unique-identifier="bookid">
              <metadata>
                <dc:identifier id="bookid">urn:uuid:12345678-1234-1234-1234-1234567890ab</dc:identifier>
                <dc:title>Original Title</dc:title>
                <dc:language>en</dc:language>
                <dc:creator>Original Author</dc:creator>
                <dc:rights>Public domain notice</dc:rights>
                {convDate}
                {calibreMeta}
                {coverMeta}
              </metadata>
              <manifest>
                <item id="chap1" href="chapter1.xhtml" media-type="application/xhtml+xml"/>
                {navItem}
                {ncxItem}
                {coverItem}
              </manifest>
              <spine{ncxAttr}>
                <itemref idref="chap1"/>
              </spine>
            </package>
            """;
        WriteTextEntry(zip, opfZipPath, opfXml);

        const string chapterXhtml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml">
              <head><title>Chapter 1</title></head>
              <body><p>Hello EPUB world.</p></body>
            </html>
            """;
        WriteTextEntry(zip, opfDir + "chapter1.xhtml", chapterXhtml);

        if (isEpub3)
        {
            const string navXhtml = """
                <?xml version="1.0" encoding="UTF-8"?>
                <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops">
                  <head><title>Navigation</title></head>
                  <body>
                    <nav epub:type="toc"><ol><li><a href="chapter1.xhtml">Chapter 1</a></li></ol></nav>
                  </body>
                </html>
                """;
            WriteTextEntry(zip, opfDir + "nav.xhtml", navXhtml);
        }
        else
        {
            const string ncxXml = """
                <?xml version="1.0" encoding="UTF-8"?>
                <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
                  <head><meta name="dtb:uid" content="urn:uuid:12345678-1234-1234-1234-1234567890ab"/></head>
                  <docTitle><text>Original Title</text></docTitle>
                  <navMap>
                    <navPoint id="np-1" playOrder="1">
                      <navLabel><text>Chapter 1</text></navLabel>
                      <content src="chapter1.xhtml"/>
                    </navPoint>
                  </navMap>
                </ncx>
                """;
            WriteTextEntry(zip, opfDir + "toc.ncx", ncxXml);
        }

        if (includeCover)
        {
            var coverEntry = zip.CreateEntry(opfDir + "images/cover.jpg", CompressionLevel.Optimal);
            using var s = coverEntry.Open();
            s.Write(CreateSolidJpegBytes(80, 120));
        }
    }

    private static void CreateCorruptedEpub(string epubPath, string corruptionKind)
    {
        if (corruptionKind == "not-a-zip")
        {
            File.WriteAllText(epubPath, "this is definitely not a valid epub archive");
            return;
        }

        using var fs = new FileStream(epubPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        if (corruptionKind == "missing-container")
        {
            WriteTextEntry(zip, "dummy.txt", "no container.xml here");
            return;
        }

        WriteTextEntry(zip, "META-INF/container.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);
        WriteTextEntry(zip, "content.opf", "<package><metadata><unclosed>");
    }

    private static void WriteTextEntry(ZipArchive zip, string entryPath, string content)
    {
        var entry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(new UTF8Encoding(false).GetBytes(content.Trim()));
    }
}
