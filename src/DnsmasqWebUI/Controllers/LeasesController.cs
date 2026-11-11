using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dhcp;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LeasesController : ControllerBase
{
    private readonly ILeasesQueryService _leasesQueryService;
    private readonly ILogger<LeasesController> _logger;

    public LeasesController(ILeasesQueryService leasesQueryService, ILogger<LeasesController> logger)
    {
        _leasesQueryService = leasesQueryService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<LeasesResult>> Get([FromQuery] bool refresh, CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get leases, refresh={Refresh}", refresh);
            return Ok(await _leasesQueryService.GetAsync(refresh, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get leases failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
