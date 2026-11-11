using DnsmasqWebUI.Infrastructure.Services.Registration.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.UI.UnsavedWork.Abstractions;

/// <summary>
/// Circuit-scoped record of work that can be lost by leaving the page. Shared effective-config
/// changes intentionally survive internal navigation; local editor registrations represent only
/// transient component input and are disposed with their owning component.
/// </summary>
public interface IUnsavedWorkRegistry : IApplicationScopedService
{
    event Action? Changed;

    bool HasSharedStagedChanges { get; }
    bool HasLocalEditorInput { get; }
    bool HasAnyUnsavedWork { get; }

    ILocalUnsavedWorkRegistration RegisterLocalEditor();
}

public interface ILocalUnsavedWorkRegistration : IDisposable
{
    void SetDirty(bool isDirty);
}
