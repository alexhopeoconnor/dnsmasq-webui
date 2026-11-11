using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;

/// <summary>Application-level logging settings used by both the public API and server-rendered UI.</summary>
public interface ILoggingSettingsService : IApplicationScopedService
{
    string GetLevel();
    string SetLevel(string? logLevel);
    IReadOnlyList<string> GetFilters();
    IReadOnlyList<string> SetFilters(IReadOnlyList<string>? excludedCategoryPrefixes);
    IReadOnlyList<string> RestoreFilterDefaults();
}
