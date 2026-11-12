using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using Microsoft.AspNetCore.Components;

namespace DnsmasqWebUI.Components.Dnsmasq.Status;

/// <summary>
/// Service status block: polls StatusShowCommand output at its own interval and re-renders only itself.
/// </summary>
public partial class StatusSection : IDisposable
{
    private DnsmasqServiceStatus? _status;
    private bool _refreshing;
    private string? _loadError;
    private bool _disposed;
    private int _intervalSeconds;
    private readonly CancellationTokenSource _cts = new();
    private Timer? _timer;

    [Parameter] public int RefreshIntervalSeconds { get; set; } = 15;

    [Parameter] public bool IsReloading { get; set; }

    /// <summary>When set and reload is configured, show a "Reload config" button next to Refresh.</summary>
    [Parameter] public EventCallback OnReloadRequested { get; set; }

    [Parameter] public bool ReloadCommandConfigured { get; set; }

    [Parameter] public EventCallback OnOpenSettings { get; set; }

    [Inject] private IStatusClient StatusClient { get; set; } = null!;

    protected override async Task OnInitializedAsync()
    {
        _intervalSeconds = RefreshIntervalSeconds;
        await RefreshAsync();
        RestartTimer();
    }

    protected override void OnParametersSet()
    {
        if (RefreshIntervalSeconds == _intervalSeconds) return;
        _intervalSeconds = RefreshIntervalSeconds;
        RestartTimer();
    }

    private void RestartTimer()
    {
        _timer?.Dispose();
        if (_disposed) return;
        _timer = new Timer(
            _ => _ = InvokeAsync(OnRefreshTick),
            null,
            TimeSpan.FromSeconds(Math.Max(1, _intervalSeconds)),
            TimeSpan.FromSeconds(Math.Max(1, _intervalSeconds)));
    }

    private async Task OnRefreshTick()
    {
        if (_disposed) return;
        await RefreshAsync();
    }

    private Task InvokeReloadAsync() => OnReloadRequested.InvokeAsync();

    private async Task RefreshAsync()
    {
        if (_disposed || _refreshing) return;
        var token = _cts.Token;
        _refreshing = true;
        _loadError = null;
        StateHasChanged();
        try
        {
            var next = await StatusClient.GetStatusAsync(token);
            if (!_disposed && !token.IsCancellationRequested)
                _status = next;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            if (!_disposed)
                _loadError = _status == null
                    ? "Could not load service status. Try again."
                    : "Could not refresh service status. Showing previously loaded data. Try again.";
        }
        finally
        {
            _refreshing = false;
            if (!_disposed)
                await InvokeAsync(StateHasChanged);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
        _timer = null;
        _cts.Cancel();
        _cts.Dispose();
    }
}
