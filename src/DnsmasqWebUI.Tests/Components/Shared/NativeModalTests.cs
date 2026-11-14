using Bunit;
using DnsmasqWebUI.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace DnsmasqWebUI.Tests.Components.Shared;

public class NativeModalTests
{
    [Fact]
    public async Task DismissRequest_UsesCurrentCanDismissAndSuppressesDuplicateWhilePending()
    {
        await using var context = new BunitContext();
        var js = new RecordingJSRuntime(completeImportImmediately: true);
        context.Services.AddLogging();
        context.Services.AddSingleton<IJSRuntime>(js);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dismissals = 0;
        var onDismiss = EventCallback.Factory.Create(this, async () =>
        {
            dismissals++;
            started.TrySetResult();
            await release.Task;
        });

        var modal = context.Render<NativeModal>(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, true)
            .Add(p => p.OnDismissRequested, onDismiss));

        var firstRequest = modal.InvokeAsync(() => modal.Instance.OnDismissRequestedAsync());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        modal.Render(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, false)
            .Add(p => p.OnDismissRequested, onDismiss));
        await modal.InvokeAsync(() => modal.Instance.OnDismissRequestedAsync());
        Assert.Equal(1, dismissals);

        release.SetResult();
        await firstRequest;

        await modal.InvokeAsync(() => modal.Instance.OnDismissRequestedAsync());
        Assert.Equal(1, dismissals);

        modal.Render(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, true)
            .Add(p => p.OnDismissRequested, onDismiss));
        await modal.InvokeAsync(() => modal.Instance.OnDismissRequestedAsync());
        Assert.Equal(2, dismissals);
    }

    [Fact]
    public async Task DisposeAsync_RemovesListenersBeforeModuleDisposalAndIsIdempotent()
    {
        await using var context = new BunitContext();
        var js = new RecordingJSRuntime(completeImportImmediately: true);
        context.Services.AddLogging();
        context.Services.AddSingleton<IJSRuntime>(js);

        var modal = context.Render<NativeModal>(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, true)
            .AddChildContent("<h2 id=\"native-modal-title\" tabindex=\"-1\" data-modal-initial-focus>Title</h2>"));
        modal.WaitForAssertion(() => Assert.Contains("showManagedDialog", js.Module.Calls));

        await modal.InvokeAsync(() => modal.Instance.DisposeAsync().AsTask());
        await modal.InvokeAsync(() => modal.Instance.DisposeAsync().AsTask());

        Assert.Single(js.Module.Calls, call => call == "disposeManagedDialog");
        Assert.Single(js.Module.Calls, call => call == "moduleDispose");
        var calls = js.Module.Calls.ToArray();
        Assert.True(
            Array.IndexOf(calls, "disposeManagedDialog") < Array.IndexOf(calls, "moduleDispose"),
            "Listeners must be removed before the JS module is disposed.");
    }

    [Fact]
    public async Task LateImport_AfterDisposal_DisposesModuleWithoutInitializingDialog()
    {
        await using var context = new BunitContext();
        var js = new RecordingJSRuntime(completeImportImmediately: false);
        context.Services.AddLogging();
        context.Services.AddSingleton<IJSRuntime>(js);

        var modal = context.Render<NativeModal>(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, true)
            .AddChildContent("<h2 id=\"native-modal-title\" tabindex=\"-1\" data-modal-initial-focus>Title</h2>"));
        await modal.InvokeAsync(() => modal.Instance.DisposeAsync().AsTask());

        await modal.InvokeAsync(() =>
        {
            js.CompleteImport();
            return Task.CompletedTask;
        });
        await js.Module.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain("initManagedDialog", js.Module.Calls);
        Assert.DoesNotContain("showManagedDialog", js.Module.Calls);
    }

    [Fact]
    public async Task ConcurrentRender_WhileImportPending_ImportsAndInitializesOnce()
    {
        await using var context = new BunitContext();
        var js = new RecordingJSRuntime(completeImportImmediately: false);
        context.Services.AddLogging();
        context.Services.AddSingleton<IJSRuntime>(js);

        var onDismiss = EventCallback.Factory.Create(this, () => Task.CompletedTask);
        var modal = context.Render<NativeModal>(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, true)
            .Add(p => p.OnDismissRequested, onDismiss)
            .AddChildContent("<h2 id=\"native-modal-title\" tabindex=\"-1\" data-modal-initial-focus>Title</h2>"));

        modal.Render(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, false)
            .Add(p => p.OnDismissRequested, onDismiss)
            .AddChildContent("<h2 id=\"native-modal-title\" tabindex=\"-1\" data-modal-initial-focus>Title</h2>"));

        Assert.Equal(1, js.ImportCalls);

        await modal.InvokeAsync(() =>
        {
            js.CompleteImport();
            return Task.CompletedTask;
        });
        modal.WaitForAssertion(() => Assert.Contains("showManagedDialog", js.Module.Calls));
        Assert.Single(js.Module.Calls, call => call == "initManagedDialog");
        Assert.Single(js.Module.Calls, call => call == "showManagedDialog");
    }

    [Fact]
    public void RendersOpenableDialogLabelledByHeading()
    {
        using var context = new BunitContext();
        var js = new RecordingJSRuntime(completeImportImmediately: true);
        context.Services.AddLogging();
        context.Services.AddSingleton<IJSRuntime>(js);

        var modal = context.Render<NativeModal>(parameters => parameters
            .Add(p => p.TitleId, "native-modal-title")
            .Add(p => p.CanDismiss, true)
            .AddChildContent("<h2 id=\"native-modal-title\" tabindex=\"-1\" data-modal-initial-focus>Title</h2>"));

        var dialog = modal.Find("dialog");
        Assert.Equal("native-modal-title", dialog.GetAttribute("aria-labelledby"));
        Assert.Equal("true", dialog.GetAttribute("aria-modal"));
        Assert.Equal("-1", dialog.GetAttribute("tabindex"));
        modal.WaitForAssertion(() => Assert.Contains("showManagedDialog", js.Module.Calls));
    }

    private sealed class RecordingJSRuntime : IJSRuntime
    {
        private readonly TaskCompletionSource<IJSObjectReference> _import =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _importCalls;

        public RecordingJSRuntime(bool completeImportImmediately)
        {
            if (completeImportImmediately)
                _import.TrySetResult(Module);
        }

        public FakeModule Module { get; } = new();

        public int ImportCalls => Volatile.Read(ref _importCalls);

        public void CompleteImport() => _import.TrySetResult(Module);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            if (identifier == "import")
            {
                Interlocked.Increment(ref _importCalls);
                return AwaitImportAsync<TValue>(_import.Task);
            }

            throw new InvalidOperationException($"Unexpected JS runtime invocation '{identifier}'.");
        }

        private static async ValueTask<TValue> AwaitImportAsync<TValue>(Task<IJSObjectReference> import)
        {
            var module = await import;
            return (TValue)(object)module;
        }
    }

    private sealed class FakeModule : IJSObjectReference
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_calls)
                    return _calls.ToArray();
            }
        }

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Record(identifier);
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => InvokeAsync<TValue>(identifier, args);

        public ValueTask<IJSObjectReference> InvokeConstructorAsync(string identifier, object?[]? args) =>
            throw new NotSupportedException();

        public ValueTask<IJSObjectReference> InvokeConstructorAsync(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => throw new NotSupportedException();

        public ValueTask<TValue> GetValueAsync<TValue>(string identifier) => throw new NotSupportedException();

        public ValueTask<TValue> GetValueAsync<TValue>(string identifier, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask SetValueAsync<TValue>(string identifier, TValue value) => throw new NotSupportedException();

        public ValueTask SetValueAsync<TValue>(
            string identifier,
            TValue value,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Record("moduleDispose");
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private void Record(string call)
        {
            lock (_calls)
                _calls.Add(call);
        }
    }
}
