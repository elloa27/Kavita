using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kavita.API.Database;
using Kavita.API.Services;
using Kavita.Models.Entities;
using Kavita.Models.Entities.Enums;
using Microsoft.EntityFrameworkCore;

namespace Kavita.Services.Metadata;

public class EpubMetadataSettingsService(IUnitOfWork unitOfWork) : IEpubMetadataSettingsService
{
    public async Task<(bool WriteEnabled, bool BackupEnabled)> GetLibrarySettingsAsync(int libraryId,
        CancellationToken ct = default)
    {
        var settings = await unitOfWork.DataContext.ServerSetting
            .AsNoTracking()
            .Where(s => s.Key == ServerSettingKey.EpubMetadataWriteLibraryIds
                        || s.Key == ServerSettingKey.EpubMetadataBackupLibraryIds)
            .ToListAsync(ct);

        var writeRow = settings.FirstOrDefault(s => s.Key == ServerSettingKey.EpubMetadataWriteLibraryIds);
        var backupRow = settings.FirstOrDefault(s => s.Key == ServerSettingKey.EpubMetadataBackupLibraryIds);

        var writeIds = ParseIds(writeRow?.Value);
        var backupIds = ParseIds(backupRow?.Value);

        return (writeIds.Contains(libraryId), backupIds.Contains(libraryId));
    }

    public async Task<bool> IsWriteEnabledForLibraryAsync(int libraryId, CancellationToken ct = default)
    {
        var (writeEnabled, _) = await GetLibrarySettingsAsync(libraryId, ct);
        return writeEnabled;
    }

    public async Task<bool> IsBackupEnabledForLibraryAsync(int libraryId, CancellationToken ct = default)
    {
        var (_, backupEnabled) = await GetLibrarySettingsAsync(libraryId, ct);
        return backupEnabled;
    }

    public async Task UpdateLibrarySettingsAsync(int libraryId, LibraryType libraryType, bool? writeMetadataToEpub,
        bool? backupEpubBeforeWrite, CancellationToken ct = default)
    {
        if (libraryId <= 0) return;

        var isBook = libraryType == LibraryType.Book;
        var changed = false;

        if (!isBook || writeMetadataToEpub.HasValue)
        {
            var enableWrite = isBook && writeMetadataToEpub == true;
            changed |= await UpsertIdInSettingAsync(ServerSettingKey.EpubMetadataWriteLibraryIds, libraryId, enableWrite, ct);
        }

        if (!isBook || backupEpubBeforeWrite.HasValue)
        {
            var enableBackup = isBook && backupEpubBeforeWrite == true;
            changed |= await UpsertIdInSettingAsync(ServerSettingKey.EpubMetadataBackupLibraryIds, libraryId, enableBackup, ct);
        }

        if (changed)
        {
            await unitOfWork.CommitAsync(ct);
        }
    }

    public async Task RemoveLibraryAsync(int libraryId, CancellationToken ct = default)
    {
        if (libraryId <= 0) return;

        var changed = false;
        changed |= await UpsertIdInSettingAsync(ServerSettingKey.EpubMetadataWriteLibraryIds, libraryId, false, ct);
        changed |= await UpsertIdInSettingAsync(ServerSettingKey.EpubMetadataBackupLibraryIds, libraryId, false, ct);

        if (changed)
        {
            await unitOfWork.CommitAsync(ct);
        }
    }

    private async Task<bool> UpsertIdInSettingAsync(ServerSettingKey key, int libraryId, bool enabled,
        CancellationToken ct)
    {
        var setting = await unitOfWork.DataContext.ServerSetting
            .FirstOrDefaultAsync(s => s.Key == key, ct);

        var ids = ParseIds(setting?.Value);
        var updated = enabled ? ids.Add(libraryId) : ids.Remove(libraryId);

        var serialized = SerializeIds(ids);
        if (setting == null)
        {
            if (!enabled) return false;
            unitOfWork.DataContext.ServerSetting.Add(new ServerSetting
            {
                Key = key,
                Value = serialized
            });
            return true;
        }

        if (!updated && setting.Value == serialized) return false;

        setting.Value = serialized;
        unitOfWork.SettingsRepository.Update(setting);
        return true;
    }

    public static HashSet<int> ParseIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        try
        {
            var list = JsonSerializer.Deserialize<List<int>>(json);
            return list == null ? [] : list.Where(id => id > 0).ToHashSet();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string SerializeIds(IEnumerable<int> ids)
    {
        var sorted = ids.Where(id => id > 0).Distinct().OrderBy(id => id).ToArray();
        return JsonSerializer.Serialize(sorted);
    }
}
