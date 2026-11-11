using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Hosts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class HostsController : ControllerBase
{
    private readonly IHostsQueryService _hostsQueryService;
    private readonly ILogger<HostsController> _logger;

    public HostsController(
        IHostsQueryService hostsQueryService,
        ILogger<HostsController> logger)
    {
        _hostsQueryService = hostsQueryService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<HostEntry>>> Get(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get hosts");
            var entries = await _hostsQueryService.GetManagedAsync(ct);
            return Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get hosts failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Returns non-managed source files. Inactive, missing, and unreadable configured sources are retained
    /// with metadata so clients can explain why they do not produce rows.
    /// </summary>
    [HttpGet("readonly")]
    public async Task<ActionResult<IReadOnlyList<ReadOnlyHostsFile>>> GetReadOnly(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get readonly hosts");
            return Ok(await _hostsQueryService.GetReadOnlyAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get readonly hosts failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>Returns the complete source inventory, including configured directories and the managed path.</summary>
    [HttpGet("sources")]
    public async Task<ActionResult<IReadOnlyList<HostSource>>> GetSources(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get hosts sources");
            return Ok(await _hostsQueryService.GetSourcesAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get hosts sources failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>Returns unified rows for the Hosts page, preserving source awareness.</summary>
    [HttpGet("unified")]
    public async Task<ActionResult<IReadOnlyList<HostsPageRow>>> GetUnified(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get unified hosts rows");
            var rows = await _hostsQueryService.GetUnifiedRowsAsync(ct);
            return Ok(rows);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get unified hosts failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
