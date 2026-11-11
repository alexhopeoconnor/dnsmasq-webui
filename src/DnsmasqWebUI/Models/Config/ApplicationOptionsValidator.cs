using DnsmasqWebUI.Extensions.Hosting;
using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Models.Config;

/// <summary>Validates application-level hosting settings before the server starts listening.</summary>
public sealed class ApplicationOptionsValidator : IApplicationOptionsValidator<ApplicationOptions>
{
    public ValidateOptionsResult Validate(string? name, ApplicationOptions options)
    {
        try
        {
            _ = PathBaseExtensions.Normalize(options.PathBase);
            return ValidateOptionsResult.Success;
        }
        catch (Exception ex)
        {
            return ValidateOptionsResult.Fail(ex.Message);
        }
    }
}
