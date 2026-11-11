using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ReloadController : ControllerBase
{
    private readonly IReloadOperationService _reloadOperationService;
    private readonly ILogger<ReloadController> _logger;

    public ReloadController(IReloadOperationService reloadOperationService, ILogger<ReloadController> logger)
    {
        _reloadOperationService = reloadOperationService;
        _logger = logger;
    }

    [HttpPost]
    public async Task<ActionResult<ReloadResult>> Post(CancellationToken ct)
    {
        try
        {
            var result = await _reloadOperationService.ReloadAsync(ct);
            _logger.LogInformation("Hosts-data reload requested, success={Success}", result.Success);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reload request failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
