using System.Threading;
using System.Threading.Tasks;
using Kavita.Models.Entities.Enums;

namespace Kavita.API.Services;

public interface IEpubMetadataSettingsService
{
    Task<(bool WriteEnabled, bool BackupEnabled)> GetLibrarySettingsAsync(int libraryId, CancellationToken ct = default);
    Task<bool> IsWriteEnabledForLibraryAsync(int libraryId, CancellationToken ct = default);
    Task<bool> IsBackupEnabledForLibraryAsync(int libraryId, CancellationToken ct = default);
    Task UpdateLibrarySettingsAsync(int libraryId, LibraryType libraryType, bool? writeMetadataToEpub,
        bool? backupEpubBeforeWrite, CancellationToken ct = default);
    Task RemoveLibraryAsync(int libraryId, CancellationToken ct = default);
}
