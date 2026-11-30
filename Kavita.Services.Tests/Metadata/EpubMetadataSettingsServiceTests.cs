using Kavita.Database.Tests;
using Kavita.Models.Builders;
using Kavita.Models.Entities.Enums;
using Kavita.Services.Metadata;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Kavita.Services.Tests.Metadata;

public class EpubMetadataSettingsServiceTests(ITestOutputHelper testOutputHelper) : AbstractDbTest(testOutputHelper)
{
    [Fact]
    public async Task BookLibrary_ShouldPersistAndPopulateLibraryDto()
    {
        var (unitOfWork, context, _) = await CreateDatabase();
        var service = new EpubMetadataSettingsService(unitOfWork);

        var bookLib = new LibraryBuilder("Books", LibraryType.Book)
            .WithFolderPath(new FolderPathBuilder(DataDirectory).Build())
            .Build();
        unitOfWork.LibraryRepository.Add(bookLib);
        await unitOfWork.CommitAsync();

        var initialDto = await unitOfWork.LibraryRepository.GetLibraryDtoByIdAsync(bookLib.Id);
        Assert.NotNull(initialDto);
        Assert.False(initialDto.WriteMetadataToEpub);
        Assert.False(initialDto.BackupEpubBeforeWrite);

        await service.UpdateLibrarySettingsAsync(bookLib.Id, LibraryType.Book, true, true);

        Assert.True(await service.IsWriteEnabledForLibraryAsync(bookLib.Id));
        Assert.True(await service.IsBackupEnabledForLibraryAsync(bookLib.Id));

        var writeSetting = await context.ServerSetting
            .AsNoTracking()
            .SingleAsync(s => s.Key == ServerSettingKey.EpubMetadataWriteLibraryIds);
        Assert.Equal($"[{bookLib.Id}]", writeSetting.Value);

        var updatedDto = await unitOfWork.LibraryRepository.GetLibraryDtoByIdAsync(bookLib.Id);
        Assert.NotNull(updatedDto);
        Assert.True(updatedDto.WriteMetadataToEpub);
        Assert.True(updatedDto.BackupEpubBeforeWrite);
    }

    [Fact]
    public async Task NonBookLibrary_ShouldIgnoreAndClearSettings()
    {
        var (unitOfWork, _, _) = await CreateDatabase();
        var service = new EpubMetadataSettingsService(unitOfWork);

        var mangaLib = new LibraryBuilder("Manga2", LibraryType.Manga)
            .WithFolderPath(new FolderPathBuilder(DataDirectory).Build())
            .Build();
        var bookLib = new LibraryBuilder("Books", LibraryType.Book)
            .WithFolderPath(new FolderPathBuilder(DataDirectory).Build())
            .Build();
        unitOfWork.LibraryRepository.Add(mangaLib);
        unitOfWork.LibraryRepository.Add(bookLib);
        await unitOfWork.CommitAsync();

        await service.UpdateLibrarySettingsAsync(mangaLib.Id, LibraryType.Manga, true, true);
        Assert.False(await service.IsWriteEnabledForLibraryAsync(mangaLib.Id));
        Assert.False(await service.IsBackupEnabledForLibraryAsync(mangaLib.Id));

        await service.UpdateLibrarySettingsAsync(bookLib.Id, LibraryType.Book, true, true);
        Assert.True(await service.IsWriteEnabledForLibraryAsync(bookLib.Id));

        // Changing library type away from Book clears stored IDs
        await service.UpdateLibrarySettingsAsync(bookLib.Id, LibraryType.LightNovel, true, true);
        Assert.False(await service.IsWriteEnabledForLibraryAsync(bookLib.Id));
        Assert.False(await service.IsBackupEnabledForLibraryAsync(bookLib.Id));
    }

    [Fact]
    public async Task RemoveLibrary_ShouldRemoveOnlyTargetLibrary()
    {
        var (unitOfWork, _, _) = await CreateDatabase();
        var service = new EpubMetadataSettingsService(unitOfWork);

        await service.UpdateLibrarySettingsAsync(10, LibraryType.Book, true, true);
        await service.UpdateLibrarySettingsAsync(20, LibraryType.Book, true, false);

        await service.RemoveLibraryAsync(10);

        Assert.False(await service.IsWriteEnabledForLibraryAsync(10));
        Assert.False(await service.IsBackupEnabledForLibraryAsync(10));
        Assert.True(await service.IsWriteEnabledForLibraryAsync(20));
        Assert.False(await service.IsBackupEnabledForLibraryAsync(20));
    }
}
