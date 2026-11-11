using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Client.Server;

public sealed class ServerLoggingClient(ILoggingSettingsService settings) : ILoggingClient
{
    public Task<string> GetLevelAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(settings.GetLevel());
    }

    public Task<string> SetLevelAsync(string logLevel, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(settings.SetLevel(logLevel));
    }

    public Task<IReadOnlyList<string>> GetFiltersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(settings.GetFilters());
    }

    public Task<IReadOnlyList<string>> SetFiltersAsync(IReadOnlyList<string> excludedCategoryPrefixes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(settings.SetFilters(excludedCategoryPrefixes));
    }

    public Task<IReadOnlyList<string>> RestoreFilterDefaultsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(settings.RestoreFilterDefaults());
    }
}
