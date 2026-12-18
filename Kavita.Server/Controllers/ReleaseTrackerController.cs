using System.Threading.Tasks;
using Kavita.API.Services;
using Kavita.Models.Constants;
using Kavita.Models.DTOs.Releases;
using Kavita.Server.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Kavita.Server.Controllers;

#nullable enable

[Route("api/release-tracker")]
public class ReleaseTrackerController(IReleaseTrackerService releaseTrackerService) : BaseApiController
{
    [HttpGet("settings")]
    public async Task<ActionResult<ReleaseTrackerSettingsDto>> GetSettings()
    {
        return Ok(await releaseTrackerService.GetSettingsAsync(HttpContext.RequestAborted));
    }

    [HttpPost("settings")]
    [Authorize(Policy = PolicyGroups.AdminPolicy)]
    public async Task<ActionResult<ReleaseTrackerSettingsDto>> UpdateSettings(UpdateReleaseTrackerSettingsDto dto)
    {
        return Ok(await releaseTrackerService.UpdateSettingsAsync(dto, HttpContext.RequestAborted));
    }

    [HttpPost("test-nlk")]
    [Authorize(Policy = PolicyGroups.AdminPolicy)]
    public async Task<ActionResult<NlkTestResultDto>> TestNlkKey(TestNlkApiKeyRequestDto dto)
    {
        return Ok(await releaseTrackerService.TestNlkApiKeyAsync(dto.NlkApiKey, HttpContext.RequestAborted));
    }

    [SeriesAccess]
    [HttpGet("series/{seriesId:int}")]
    public async Task<ActionResult<SeriesReleaseCheckDto>> CheckSeries(int seriesId, [FromQuery] bool forceRefresh = false)
    {
        var res = await releaseTrackerService.CheckSeriesReleasesAsync(seriesId, UserId, forceRefresh, HttpContext.RequestAborted);
        if (res == null) return NotFound();
        return Ok(res);
    }

    [HttpPost("series-query")]
    [Authorize(Policy = PolicyGroups.AdminPolicy)]
    public async Task<ActionResult<SeriesReleaseCheckDto>> UpdateSeriesQuery(UpdateSeriesReleaseQueryDto dto)
    {
        var res = await releaseTrackerService.UpdateSeriesQueryOverrideAsync(dto.SeriesId, UserId, dto.SearchQuery, HttpContext.RequestAborted);
        if (res == null) return NotFound();
        return Ok(res);
    }

    [HttpGet("scan")]
    public async Task<ActionResult<LibraryReleaseScanResultDto>> ScanLibraryReleases(
        [FromQuery] int? libraryId = null,
        [FromQuery] bool forceRefresh = false)
    {
        return Ok(await releaseTrackerService.ScanUserSeriesReleasesAsync(UserId, libraryId, forceRefresh, HttpContext.RequestAborted));
    }

    [HttpGet("rss")]
    public async Task<ActionResult<RssFeedResponseDto>> GetRssFeedItems(
        [FromQuery] bool onlyMatched = false,
        [FromQuery] bool forceRefresh = false)
    {
        return Ok(await releaseTrackerService.GetRssFeedItemsAsync(UserId, onlyMatched, forceRefresh, HttpContext.RequestAborted));
    }
}
