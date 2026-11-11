using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class StatusController : ControllerBase
{
    private readonly IDnsmasqConfigSetService _configSetService;
    private readonly IStatusQueryService _statusQueryService;
    private readonly ILogger<StatusController> _logger;

    public StatusController(
        IDnsmasqConfigSetService configSetService,
        IStatusQueryService statusQueryService,
        ILogger<StatusController> logger)
    {
        _configSetService = configSetService;
        _statusQueryService = statusQueryService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<DnsmasqServiceStatus>> Get(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get status");
            return Ok(await _statusQueryService.GetAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get status failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>Returns the full log file from the path in effective config (log-facility). Untruncated.</summary>
    [HttpGet("logs/download")]
    public Task<IActionResult> GetLogsDownload(CancellationToken ct)
    {
        var (effectiveConfig, _) = _configSetService.GetEffectiveConfigWithSources();
        var logsPath = EffectiveDnsmasqConfig.GetLogsPath(effectiveConfig);
        if (string.IsNullOrEmpty(logsPath))
            return Task.FromResult<IActionResult>(NotFound());

        try
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogDebug("Get status logs download");
            var fullPath = Path.IsPathRooted(logsPath)
                ? Path.GetFullPath(logsPath)
                : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), logsPath));
            if (!System.IO.File.Exists(fullPath))
                return Task.FromResult<IActionResult>(NotFound());

            var fileName = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(fileName)) fileName = "dnsmasq.log";
            var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult<IActionResult>(File(stream, "text/plain; charset=utf-8", fileName));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Status logs download failed");
            return Task.FromResult<IActionResult>(StatusCode(500, new { error = ex.Message }));
        }
    }
}
