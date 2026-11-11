using System.Text;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace DnsmasqWebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LoggingController : ControllerBase
{
    private const int AppLogsDownloadMaxLines = 5000;

    private readonly IAppLogsBuffer _appLogsBuffer;
    private readonly ILoggingSettingsService _settings;
    private readonly ILogger<LoggingController> _logger;

    public LoggingController(
        IAppLogsBuffer appLogsBuffer,
        ILoggingSettingsService settings,
        ILogger<LoggingController> logger)
    {
        _appLogsBuffer = appLogsBuffer;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Download recent app logs from the in-memory buffer (up to AppLogsDownloadMaxLines).</summary>
    [HttpGet("logs/download")]
    public IActionResult GetAppLogsDownload()
    {
        var lines = _appLogsBuffer.GetRecent(maxLines: AppLogsDownloadMaxLines);
        var content = string.Join(Environment.NewLine, lines);
        if (lines.Count > 0 && !content.EndsWith(Environment.NewLine))
            content += Environment.NewLine;
        _logger.LogDebug("App logs download, lines={Count}", lines.Count);
        return File(Encoding.UTF8.GetBytes(content), "text/plain", "app.log");
    }

    [HttpGet("level")]
    public ActionResult<LogLevelResponse> GetLevel() => Ok(new LogLevelResponse(_settings.GetLevel()));

    [HttpPost("level")]
    public ActionResult<LogLevelResponse> SetLevel([FromBody] LogLevelRequest request)
    {
        try
        {
            var updated = _settings.SetLevel(request?.LogLevel);
            _logger.LogInformation("Log level changed to {Level}", updated);
            return Ok(new LogLevelResponse(updated));
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Set log level failed: invalid level requested");
            return BadRequest(new { error = "Invalid LogLevel. Use Trace, Debug, Information, Warning, Error, or Critical." });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to set log level");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("filters")]
    public ActionResult<FiltersResponse> GetFilters() => Ok(new FiltersResponse(_settings.GetFilters().ToList()));

    [HttpPost("filters")]
    public ActionResult<FiltersResponse> SetFilters([FromBody] FiltersRequest request)
    {
        try
        {
            var prefixes = _settings.SetFilters(request?.ExcludedCategoryPrefixes);
            _logger.LogInformation("App logs filters updated, count={Count}", prefixes.Count);
            return Ok(new FiltersResponse(prefixes.ToList()));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to set app log filters");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("filters/restore-defaults")]
    public ActionResult<FiltersResponse> RestoreFilterDefaults()
    {
        try
        {
            var defaults = _settings.RestoreFilterDefaults();
            _logger.LogInformation("App logs filters restored to defaults, count={Count}", defaults.Count);
            return Ok(new FiltersResponse(defaults.ToList()));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Failed to restore app log filters");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    public record LogLevelRequest(string? LogLevel);
    public record LogLevelResponse(string LogLevel);
    public record FiltersRequest(List<string>? ExcludedCategoryPrefixes);
    public record FiltersResponse(List<string> ExcludedCategoryPrefixes);
}
