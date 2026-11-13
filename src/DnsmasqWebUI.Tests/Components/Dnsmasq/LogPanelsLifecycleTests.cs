using System.Runtime.CompilerServices;
using Bunit;
using DnsmasqWebUI.Components.Dnsmasq.AppLogs;
using DnsmasqWebUI.Components.Dnsmasq.Logs;
using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Logs;
using DnsmasqWebUI.Tests.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace DnsmasqWebUI.Tests.Components.Dnsmasq;

public class LogPanelsLifecycleTests
{
    [Fact]
    public async Task LogsSection_DeferredModuleImportAfterRemoval_DoesNotResubscribeOrFault()
    {
        await using var context = new BunitContext();
        context.Services.AddLogging();
        var runtime = new DelayedImportJSRuntime();
        var feed = new StubLocalLogsFeed();
        context.Services.AddSingleton<IJSRuntime>(runtime);
        context.Services.AddSingleton<ILocalLogsFeed>(feed);
        context.Services.AddSingleton<ILogsService, StubLogsService>();

        var host = context.Render<LogsHost>(parameters => parameters
            .Add(component => component.Status, PageInteractionTestContext.EmptyStatus()));
        await runtime.ImportRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));

        host.Find("#remove-logs-panel").Click();
        host.WaitForAssertion(() => Assert.Empty(host.FindComponents<LogsSection>()));
        var module = new FakeJSObjectReference();
        runtime.Import.SetResult(module);

        await AssertNoPostDisposeActivityAsync(context, feed, module, "LogsSection");
    }

    [Fact]
    public async Task AppLogsSection_DeferredModuleImportAfterRemoval_DoesNotResubscribeOrFault()
    {
        await using var context = new BunitContext();
        context.Services.AddLogging();
        var runtime = new DelayedImportJSRuntime();
        var feed = new StubLocalLogsFeed();
        context.Services.AddSingleton<IJSRuntime>(runtime);
        context.Services.AddSingleton<ILocalLogsFeed>(feed);
        context.Services.AddSingleton<IAppLogsBuffer, StubAppLogsBuffer>();
        context.Services.AddSingleton<ILoggingClient, StubLoggingClient>();

        var host = context.Render<AppLogsHost>();
        await runtime.ImportRequested.Task.WaitAsync(TimeSpan.FromSeconds(2));

        host.Find("#remove-app-logs-panel").Click();
        host.WaitForAssertion(() => Assert.Empty(host.FindComponents<AppLogsSection>()));
        var module = new FakeJSObjectReference();
        runtime.Import.SetResult(module);

        await AssertNoPostDisposeActivityAsync(context, feed, module, "AppLogsSection");
    }

    private static async Task AssertNoPostDisposeActivityAsync(
        BunitContext context,
        StubLocalLogsFeed feed,
        FakeJSObjectReference module,
        string panel)
    {
        var completed = await Task.WhenAny(
            feed.SubscribeCalled.Task,
            context.Renderer.UnhandledException,
            module.DisposeCalled.Task,
            Task.Delay(TimeSpan.FromSeconds(2)));

        if (completed == feed.SubscribeCalled.Task)
            Assert.Fail($"{panel} created a new local-log subscription after its component was removed.");
        if (completed == context.Renderer.UnhandledException)
        {
            var exception = await context.Renderer.UnhandledException;
            Assert.Fail($"{panel} surfaced an unhandled lifecycle exception: {exception}");
        }
        if (completed != module.DisposeCalled.Task)
            Assert.Fail($"{panel} did not finish disposing the late-arriving JS module after removal.");

        Assert.Equal(0, feed.SubscribeCalls);
    }

    private sealed class LogsHost : ComponentBase
    {
        private bool _show = true;

        [Parameter] public DnsmasqServiceStatus? Status { get; set; }

        private void Remove() => _show = false;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "id", "remove-logs-panel");
            builder.AddAttribute(2, "onclick", EventCallback.Factory.Create(this, Remove));
            builder.AddContent(3, "remove");
            builder.CloseElement();

            if (!_show)
                return;

            builder.OpenComponent<LogsSection>(4);
            builder.AddAttribute(5, nameof(LogsSection.Status), Status);
            builder.AddAttribute(6, nameof(LogsSection.RefreshIntervalSeconds), 3600);
            builder.CloseComponent();
        }
    }

    private sealed class AppLogsHost : ComponentBase
    {
        private bool _show = true;

        private void Remove() => _show = false;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "id", "remove-app-logs-panel");
            builder.AddAttribute(2, "onclick", EventCallback.Factory.Create(this, Remove));
            builder.AddContent(3, "remove");
            builder.CloseElement();

            if (!_show)
                return;

            builder.OpenComponent<AppLogsSection>(4);
            builder.AddAttribute(5, nameof(AppLogsSection.RefreshIntervalSeconds), 3600);
            builder.CloseComponent();
        }
    }

    private sealed class DelayedImportJSRuntime : IJSRuntime
    {
        public TaskCompletionSource ImportRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<IJSObjectReference> Import { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            if (!string.Equals(identifier, "import", StringComparison.Ordinal))
                return default!;

            ImportRequested.TrySetResult();
            var module = await Import.Task.WaitAsync(cancellationToken);
            return (TValue)(object)module;
        }
    }

    private sealed class FakeJSObjectReference : IJSObjectReference
    {
        public TaskCompletionSource DisposeCalled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync()
        {
            DisposeCalled.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);
    }

    private sealed class StubLocalLogsFeed : ILocalLogsFeed
    {
        public int SubscribeCalls { get; private set; }

        public TaskCompletionSource SubscribeCalled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILocalLogsSubscription Subscribe(LocalLogsStream stream)
        {
            SubscribeCalls++;
            SubscribeCalled.TrySetResult();
            return new StubLocalLogsSubscription();
        }

        public ValueTask PublishAsync(
            LocalLogsStream stream,
            LogsUpdatePayload payload,
            CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class StubLocalLogsSubscription : ILocalLogsSubscription
    {
        public async IAsyncEnumerable<LogsUpdatePayload> ReadAllAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubLogsService : ILogsService
    {
        public Task RunAndPushDnsmasqLogsAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PushAppLogsSnapshotAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PushAppLogsPendingAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubAppLogsBuffer : IAppLogsBuffer
    {
        public IReadOnlyList<string> GetRecent(int maxLines = 500) => [];
        public void Enqueue(string line) { }
        public IReadOnlyList<string> DrainPending() => [];
    }

    private sealed class StubLoggingClient : ILoggingClient
    {
        public Task<string> GetLevelAsync(CancellationToken ct = default) => Task.FromResult("Information");

        public Task<string> SetLevelAsync(string logLevel, CancellationToken ct = default) =>
            Task.FromResult(logLevel);

        public Task<IReadOnlyList<string>> GetFiltersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> SetFiltersAsync(
            IReadOnlyList<string> excludedCategoryPrefixes,
            CancellationToken ct = default) =>
            Task.FromResult(excludedCategoryPrefixes);

        public Task<IReadOnlyList<string>> RestoreFilterDefaultsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
