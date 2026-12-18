using System.Threading;
using System.Threading.Tasks;
using Kavita.Models.DTOs.Releases;

namespace Kavita.API.Services;

#nullable enable

public interface IReleaseTrackerService
{
    Task<ReleaseTrackerSettingsDto> GetSettingsAsync(CancellationToken ct = default);
    Task<ReleaseTrackerSettingsDto> UpdateSettingsAsync(UpdateReleaseTrackerSettingsDto dto, CancellationToken ct = default);
    Task<NlkTestResultDto> TestNlkApiKeyAsync(string? candidateApiKey, CancellationToken ct = default);

    Task<SeriesReleaseCheckDto?> CheckSeriesReleasesAsync(int seriesId, int userId, bool forceRefresh = false, CancellationToken ct = default);
    Task<SeriesReleaseCheckDto?> UpdateSeriesQueryOverrideAsync(int seriesId, int userId, string? customQuery, CancellationToken ct = default);
    Task<LibraryReleaseScanResultDto> ScanUserSeriesReleasesAsync(int userId, int? libraryId = null, bool forceRefresh = false, CancellationToken ct = default);

    Task<RssFeedResponseDto> GetRssFeedItemsAsync(int userId, bool onlyMatched = false, bool forceRefresh = false, CancellationToken ct = default);
}
