using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.UI.UnsavedWork.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.UI.UnsavedWork;

public sealed class UnsavedWorkRegistry : IUnsavedWorkRegistry, IDisposable
{
    private readonly IEffectiveConfigEditSession _session;
    private readonly Dictionary<long, bool> _localEditors = [];
    private long _nextId;
    private bool _disposed;

    public UnsavedWorkRegistry(IEffectiveConfigEditSession session)
    {
        _session = session;
        _session.Changed += OnSessionChanged;
    }

    public event Action? Changed;

    public bool HasSharedStagedChanges => _session.Draft.PendingChanges.Count > 0;

    public bool HasLocalEditorInput
    {
        get
        {
            lock (_localEditors)
                return _localEditors.Values.Any(dirty => dirty);
        }
    }

    public bool HasAnyUnsavedWork => HasSharedStagedChanges || HasLocalEditorInput;

    public ILocalUnsavedWorkRegistration RegisterLocalEditor()
    {
        ThrowIfDisposed();
        long id;
        lock (_localEditors)
        {
            id = ++_nextId;
            _localEditors.Add(id, false);
        }
        return new Registration(this, id);
    }

    private void SetDirty(long id, bool isDirty)
    {
        var changed = false;
        lock (_localEditors)
        {
            if (_localEditors.TryGetValue(id, out var old) && old != isDirty)
            {
                _localEditors[id] = isDirty;
                changed = true;
            }
        }
        if (changed)
            Changed?.Invoke();
    }

    private void Remove(long id)
    {
        var changed = false;
        lock (_localEditors)
            changed = _localEditors.Remove(id);
        if (changed)
            Changed?.Invoke();
    }

    private void OnSessionChanged() => Changed?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        lock (_localEditors)
            _localEditors.Clear();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(UnsavedWorkRegistry));
    }

    private sealed class Registration(UnsavedWorkRegistry owner, long id) : ILocalUnsavedWorkRegistration
    {
        private UnsavedWorkRegistry? _owner = owner;

        public void SetDirty(bool isDirty) => _owner?.SetDirty(id, isDirty);

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Remove(id);
        }
    }
}
