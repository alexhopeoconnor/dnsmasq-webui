using DnsmasqWebUI.Extensions.Interop;
using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Logs;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DnsmasqWebUI.Components.Dnsmasq.AppLogs;

/// <summary>
/// App log panel for an interactive-server circuit. It snapshots the local ring buffer and uses
/// a bounded local fan-out feed; it never creates a second SignalR client connection to itself.
/// </summary>
public partial class AppLogsSection : IAsyncDisposable
{
    private const string AppLogsPreId = "app-logs-pre";

    [Inject] private ILoggingClient LoggingClient { get; set; } = null!;

    private bool _justUpdated;
    private bool _logsContentReceived;
    private bool _refreshing;
    private bool _listening;
    private bool _disposed;
    private int _intervalSeconds;
    private string _logLevel = "Information";
    private bool _logLevelDisabled;
    private bool _filtersModalVisible;
    private ILocalLogsSubscription? _subscription;
    private Task? _receiveTask;
    private IJSObjectReference? _logsJs;
    private Timer? _pollTimer;
    private Timer? _justUpdatedResetTimer;
    private readonly CancellationTokenSource _cts = new();

    [Parameter] public int RefreshIntervalSeconds { get; set; } = 15;
    [Parameter] public int LogsMaxLines { get; set; } = 500;
    [Parameter] public bool LogsAutoScroll { get; set; } = true;
    [Parameter] public EventCallback OnOpenSettings { get; set; }

    private string _initialPlaceholder => _listening ? "Waiting for logs…" : "Connecting…";
    private object LogsOptions => new { maxLines = LogsMaxLines, autoScroll = LogsAutoScroll };

    protected override void OnParametersSet()
    {
        if (RefreshIntervalSeconds == _intervalSeconds) return;
        _intervalSeconds = RefreshIntervalSeconds;
        RestartPollTimer();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        _intervalSeconds = RefreshIntervalSeconds;

        var logsJs = await JSRuntime.InvokeAsyncSafe<IJSObjectReference>("import", default, "./js/logs.js");
        if (_disposed)
        {
            // The circuit navigated away while the module import was pending. Dispose the late
            // module and never attach a subscription or timer to the disposed component.
            await logsJs.DisposeAsyncSafe();
            return;
        }
        if (logsJs == null)
        {
            Logger.LogDebug("AppLogsSection: logs JS module unavailable (prerender, disconnect, or import failure)");
            return;
        }
        _logsJs = logsJs;

        _subscription = LocalLogsFeed.Subscribe(LocalLogsStream.Application);
        _receiveTask = ReceiveUpdatesAsync(_subscription);
        _listening = true;
        RestartPollTimer();

        try
        {
            _logLevel = await LoggingClient.GetLevelAsync(_cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.LogDebug(ex, "Could not load app log level"); }

        if (_disposed)
            return;
        await RequestRefreshAsync();
    }

    private void OpenFiltersModal() => _filtersModalVisible = true;
    private void CloseFiltersModal() => _filtersModalVisible = false;

    private async Task RequestRefreshAsync()
    {
        if (_disposed || _cts.Token.IsCancellationRequested || _logsJs == null)
            return;
        _refreshing = true;
        StateHasChanged();
        try
        {
            var lines = AppLogsBuffer.GetRecent(maxLines: 1000);
            var content = string.Join("\n", lines);
            if (content.Length > 0 && !content.EndsWith('\n'))
                content += "\n";
            await ApplyUpdateAsync(new LogsUpdatePayload("replace", content));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Could not refresh app logs for this circuit");
        }
        finally
        {
            _refreshing = false;
            if (!_disposed)
                StateHasChanged();
        }
    }

    private async Task OnLogLevelChanged()
    {
        if (_disposed || string.IsNullOrEmpty(_logLevel)) return;
        _logLevelDisabled = true;
        try
        {
            _logLevel = await LoggingClient.SetLevelAsync(_logLevel, _cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.LogDebug(ex, "Could not update app log level"); }
        finally
        {
            _logLevelDisabled = false;
            if (!_disposed)
                StateHasChanged();
        }
    }

    private void RestartPollTimer()
    {
        if (_disposed)
            return;
        _pollTimer?.Dispose();
        _pollTimer = new Timer(
            _ => _ = InvokeAsync(PollTick),
            null,
            TimeSpan.FromSeconds(_intervalSeconds),
            TimeSpan.FromSeconds(_intervalSeconds));
    }

    private Task PollTick() =>
        _disposed || _cts.Token.IsCancellationRequested ? Task.CompletedTask : RequestRefreshAsync();

    private async Task ReceiveUpdatesAsync(ILocalLogsSubscription subscription)
    {
        try
        {
            await foreach (var payload in subscription.ReadAllAsync(_cts.Token))
            {
                // Treat a local notification as a request for the current buffer snapshot.
                // A queued payload may predate a manual refresh, so applying it directly can
                // temporarily replace newer lines or duplicate lines already in that snapshot.
                await InvokeAsync(RequestRefreshAsync);
            }
        }
        catch (OperationCanceledException) when (_disposed || _cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "App log feed stopped unexpectedly");
        }
    }

    private Task ApplyUpdateAsync(LogsUpdatePayload payload) => InvokeAsync(async () =>
    {
        if (_disposed || _logsJs == null) return;
        if (payload.Mode == "replace")
            await _logsJs.InvokeVoidAsyncSafe("replaceLogs", AppLogsPreId, payload.Content, LogsOptions);
        else
            await _logsJs.InvokeVoidAsyncSafe("appendLogs", AppLogsPreId, payload.Content, LogsOptions);
        if (_disposed)
            return;
        _logsContentReceived = true;
        SetJustUpdated();
        StateHasChanged();
    });

    private void SetJustUpdated()
    {
        if (_disposed)
            return;
        _justUpdated = true;
        _justUpdatedResetTimer?.Dispose();
        _justUpdatedResetTimer = new Timer(_ =>
        {
            _justUpdatedResetTimer?.Dispose();
            _justUpdatedResetTimer = null;
            _ = InvokeAsync(() =>
            {
                if (_disposed)
                    return;
                _justUpdated = false;
                StateHasChanged();
            });
        }, null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _pollTimer?.Dispose();
        _justUpdatedResetTimer?.Dispose();
        _cts.Cancel();
        if (_subscription != null)
            await _subscription.DisposeAsync();
        if (_receiveTask != null)
        {
            try { await _receiveTask; }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) when (_disposed) { }
        }
        _cts.Dispose();
        await _logsJs.DisposeAsyncSafe();
        _logsJs = null;
    }
}
