using DnsmasqWebUI.Extensions.Interop;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Logs;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DnsmasqWebUI.Components.Dnsmasq.Logs;

/// <summary>
/// Recent dnsmasq logs for an interactive-server circuit. Updates are consumed from a local,
/// per-circuit feed rather than by opening a second SignalR connection through the public URL.
/// </summary>
public partial class LogsSection : IAsyncDisposable
{
    private const string LogsPreId = "dnsmasq-logs-pre";

    private DnsmasqServiceStatus? _status;
    private bool _refreshing;
    private bool _justUpdated;
    private bool _logsContentReceived;
    private bool _listening;
    private bool _disposed;
    private int _intervalSeconds;
    private ILocalLogsSubscription? _subscription;
    private Task? _receiveTask;
    private IJSObjectReference? _logsJs;
    private Timer? _pollTimer;
    private Timer? _justUpdatedResetTimer;
    private readonly CancellationTokenSource _cts = new();

    [Parameter] public DnsmasqServiceStatus? Status { get; set; }
    [Parameter] public int RefreshIntervalSeconds { get; set; } = 15;
    [Parameter] public int LogsMaxLines { get; set; } = 500;
    [Parameter] public bool LogsAutoScroll { get; set; } = true;
    [Parameter] public EventCallback OnOpenSettings { get; set; }

    private object LogsOptions => new { maxLines = LogsMaxLines, autoScroll = LogsAutoScroll };
    private string _initialPlaceholder => _listening ? "Waiting for logs…" : "Connecting…";

    protected override void OnParametersSet()
    {
        _status = Status;
        if (RefreshIntervalSeconds == _intervalSeconds) return;
        _intervalSeconds = RefreshIntervalSeconds;
        RestartPollTimer();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        _intervalSeconds = RefreshIntervalSeconds;
        _status = Status;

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
            Logger.LogDebug("LogsSection: logs JS module unavailable (prerender, disconnect, or import failure)");
            return;
        }
        _logsJs = logsJs;

        _subscription = LocalLogsFeed.Subscribe(LocalLogsStream.Dnsmasq);
        _receiveTask = ReceiveUpdatesAsync(_subscription);
        _listening = true;
        RestartPollTimer();
        await RequestRefreshAsync();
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

    private async Task RequestRefreshAsync()
    {
        if (_disposed || _cts.Token.IsCancellationRequested || _logsJs == null)
            return;
        _refreshing = true;
        StateHasChanged();
        try
        {
            await LogsService.RunAndPushDnsmasqLogsAsync(_cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Could not refresh dnsmasq logs for this circuit");
        }
        finally
        {
            _refreshing = false;
            if (!_disposed)
                StateHasChanged();
        }
    }

    private async Task ReceiveUpdatesAsync(ILocalLogsSubscription subscription)
    {
        try
        {
            await foreach (var payload in subscription.ReadAllAsync(_cts.Token))
            {
                if (payload.Mode == "resync")
                {
                    await InvokeAsync(RequestRefreshAsync);
                    continue;
                }
                await ApplyUpdateAsync(payload);
            }
        }
        catch (OperationCanceledException) when (_disposed || _cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Dnsmasq log feed stopped unexpectedly");
        }
    }

    private Task ApplyUpdateAsync(LogsUpdatePayload payload) => InvokeAsync(async () =>
    {
        if (_disposed || _logsJs == null) return;
        if (payload.Mode == "replace")
            await _logsJs.InvokeVoidAsyncSafe("replaceLogs", LogsPreId, payload.Content, LogsOptions);
        else
            await _logsJs.InvokeVoidAsyncSafe("appendLogs", LogsPreId, payload.Content, LogsOptions);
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
