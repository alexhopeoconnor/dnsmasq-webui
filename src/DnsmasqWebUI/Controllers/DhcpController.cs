using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Queries.Abstractions;
using DnsmasqWebUI.Models.Dhcp;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace DnsmasqWebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DhcpController : ControllerBase
{
    private readonly IDhcpHostsQueryService _dhcpHostsQueryService;
    private readonly ILogger<DhcpController> _logger;

    public DhcpController(IDhcpHostsQueryService dhcpHostsQueryService, ILogger<DhcpController> logger)
    {
        _dhcpHostsQueryService = dhcpHostsQueryService;
        _logger = logger;
    }

    [HttpGet("hosts")]
    public async Task<ActionResult<IReadOnlyList<DhcpHostEntry>>> GetHosts(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Get DHCP hosts");
            var entries = await _dhcpHostsQueryService.GetAsync(ct);
            return Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get DHCP hosts failed");
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
