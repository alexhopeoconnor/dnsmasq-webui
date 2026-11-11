using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DnsmasqWebUI.Extensions.Hosting;

/// <summary>
/// Middleware configuration from app settings (forwarded headers, HTTPS, CORS).
/// </summary>
public static class WebApplicationExtensions
{
    /// <summary>
    /// Uses forwarded headers from explicitly trusted proxy addresses/networks when
    /// <c>ForwardedHeaders:Enabled</c> is true. By default only loopback proxies are trusted.
    /// </summary>
    public static IApplicationBuilder UseForwardedHeadersFromConfiguration(this IApplicationBuilder app, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
            return app;

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            KnownIPNetworks = { new System.Net.IPNetwork(IPAddress.Loopback, 8) },
        };

        foreach (var proxy in configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        {
            if (!IPAddress.TryParse(proxy, out var address))
                throw new InvalidOperationException($"ForwardedHeaders:KnownProxies contains an invalid IP address: '{proxy}'.");
            options.KnownProxies.Add(address);
        }
        foreach (var network in configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
        {
            if (!System.Net.IPNetwork.TryParse(network, out var parsed))
                throw new InvalidOperationException($"ForwardedHeaders:KnownNetworks contains an invalid CIDR network: '{network}'.");
            options.KnownIPNetworks.Add(parsed);
        }

        app.UseForwardedHeaders(options);

        return app;
    }

    /// <summary>
    /// Uses HTTPS redirection and HSTS when Https:UseRedirectAndHsts is true.
    /// </summary>
    public static IApplicationBuilder UseHttpsFromConfiguration(this IApplicationBuilder app, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Https:UseRedirectAndHsts"))
            return app;

        app.UseHttpsRedirection();
        app.UseHsts();

        return app;
    }

    /// <summary>
    /// Maps the readiness health check at /healthz/ready (checks with tag "ready", returns JSON status).
    /// </summary>
    public static IEndpointRouteBuilder MapReadyHealthCheck(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks("/healthz/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready"),
            ResponseWriter = static async (context, report) =>
            {
                context.Response.ContentType = "application/json";
                var status = report.Status == HealthStatus.Healthy ? "ok" : "unhealthy";
                await context.Response.WriteAsync($"{{\"status\":\"{status}\"}}", context.RequestAborted);
            }
        });
        return endpoints;
    }
}
