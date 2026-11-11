using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DnsmasqWebUI.Extensions.Hosting;

public static class PathBaseExtensions
{
    /// <summary>
    /// Applies an explicitly configured public prefix. Both proxy conventions are supported:
    /// forwarding <c>/dns/…</c> unchanged and stripping <c>/dns</c> before forwarding. This is
    /// configuration, not a blindly trusted request header.
    /// </summary>
    public static IApplicationBuilder UseConfiguredPathBase(this IApplicationBuilder app, IConfiguration configuration)
    {
        var configured = Normalize(configuration["Application:PathBase"]);
        if (!configured.HasValue)
            return app;

        // Let ASP.NET Core's purpose-built middleware consume a preserved public prefix. In
        // particular, it updates both Path and PathBase before endpoint matching, which is
        // required for interactive component and _blazor endpoints below a prefix.
        app.UsePathBase(configured);

        app.Use(async (context, next) =>
        {
            if (!context.Request.PathBase.StartsWithSegments(configured))
            {
                // A common authenticated-proxy configuration strips the public prefix. Retain
                // it in generated links and the Blazor circuit endpoint without trusting any
                // unvalidated X-Forwarded-Prefix header.
                context.Request.PathBase = context.Request.PathBase.Add(configured);
            }

            await next();
        });
        return app;
    }

    public static PathString Normalize(string? pathBase)
    {
        if (string.IsNullOrWhiteSpace(pathBase) || pathBase.Trim() == "/")
            return PathString.Empty;

        var value = pathBase.Trim();
        if (!value.StartsWith("/", StringComparison.Ordinal) || value.Contains('?') || value.Contains('#'))
            throw new InvalidOperationException("Application:PathBase must be an absolute path without a query string or fragment (for example '/dns').");
        return new PathString(value.TrimEnd('/'));
    }
}
