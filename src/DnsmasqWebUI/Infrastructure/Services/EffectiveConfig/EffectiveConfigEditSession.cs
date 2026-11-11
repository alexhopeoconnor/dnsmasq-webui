using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;

public sealed class EffectiveConfigEditSession : IEffectiveConfigEditSession
{
    private readonly EffectiveConfigDraft _draft;
    private readonly EffectiveConfigUiState _ui;
    private int _updateDepth;
    private bool _changePending;

    public EffectiveConfigEditSession(IEffectiveConfigSaveService saveService)
    {
        _draft = new EffectiveConfigDraft(saveService);
        _ui = new EffectiveConfigUiState();
        _draft.Changed += OnChildChanged;
        _ui.Changed += OnChildChanged;
    }

    public event Action? Changed;

    public IEffectiveConfigDraft Draft => _draft;
    public IEffectiveConfigUiState Ui => _ui;

    public IDisposable BeginUpdate()
    {
        _updateDepth++;
        return new UpdateScope(this);
    }

    private void OnChildChanged()
    {
        if (_updateDepth > 0)
            _changePending = true;
        else
            Changed?.Invoke();
    }

    private void EndUpdate()
    {
        if (--_updateDepth == 0 && _changePending)
        {
            _changePending = false;
            Changed?.Invoke();
        }
    }

    private sealed class UpdateScope(EffectiveConfigEditSession session) : IDisposable
    {
        private EffectiveConfigEditSession? _session = session;

        public void Dispose()
        {
            var session = _session;
            _session = null;
            session?.EndUpdate();
        }
    }
}
