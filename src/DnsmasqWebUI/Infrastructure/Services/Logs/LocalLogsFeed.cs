using System.Runtime.CompilerServices;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Logs;

namespace DnsmasqWebUI.Infrastructure.Services.Logs;

/// <inheritdoc cref="ILocalLogsFeed" />
public sealed class LocalLogsFeed : ILocalLogsFeed
{
    private readonly object _gate = new();
    private readonly HashSet<Subscription> _subscriptions = [];

    public ILocalLogsSubscription Subscribe(LocalLogsStream stream)
    {
        var subscription = new Subscription(this, stream);
        lock (_gate)
            _subscriptions.Add(subscription);
        return subscription;
    }

    public ValueTask PublishAsync(LocalLogsStream stream, LogsUpdatePayload payload, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Subscription[] subscribers;
        lock (_gate)
            subscribers = _subscriptions.Where(subscription => subscription.Stream == stream).ToArray();
        foreach (var subscription in subscribers)
            subscription.Enqueue(payload);
        return ValueTask.CompletedTask;
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
            _subscriptions.Remove(subscription);
    }

    private sealed class Subscription : ILocalLogsSubscription
    {
        private const int Capacity = 64;
        private static readonly LogsUpdatePayload ResyncPayload = new("resync", "");
        private readonly LocalLogsFeed _owner;
        private readonly object _gate = new();
        private readonly Queue<LogsUpdatePayload> _pending = [];
        private readonly SemaphoreSlim _available = new(0);
        private bool _disposed;
        private bool _resyncQueued;

        public Subscription(LocalLogsFeed owner, LocalLogsStream stream)
        {
            _owner = owner;
            Stream = stream;
        }

        public LocalLogsStream Stream { get; }

        public void Enqueue(LogsUpdatePayload payload)
        {
            var shouldSignal = false;
            lock (_gate)
            {
                if (_disposed || _resyncQueued)
                    return;

                if (_pending.Count >= Capacity)
                {
                    // A stale incremental sequence is not useful. Drop it and ask this one
                    // subscriber to rehydrate from its local snapshot on the next render.
                    _pending.Clear();
                    _pending.Enqueue(ResyncPayload);
                    _resyncQueued = true;
                    shouldSignal = true;
                }
                else
                {
                    _pending.Enqueue(payload);
                    shouldSignal = true;
                }
            }

            if (shouldSignal)
                _available.Release();
        }

        public async IAsyncEnumerable<LogsUpdatePayload> ReadAllAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            while (true)
            {
                await _available.WaitAsync(ct);
                LogsUpdatePayload? payload = null;
                lock (_gate)
                {
                    if (_disposed)
                        yield break;
                    if (_pending.Count > 0)
                    {
                        payload = _pending.Dequeue();
                        if (payload.Mode == "resync")
                            _resyncQueued = false;
                    }
                }

                if (payload != null)
                    yield return payload;
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                if (_disposed)
                    return ValueTask.CompletedTask;
                _disposed = true;
                _pending.Clear();
            }
            _owner.Remove(this);
            _available.Release();
            return ValueTask.CompletedTask;
        }
    }
}
