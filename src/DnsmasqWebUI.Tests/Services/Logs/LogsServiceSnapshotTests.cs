using DnsmasqWebUI.Infrastructure.Realtime.Hubs;
using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Logs;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Logs;

public sealed class LogsServiceSnapshotTests
{
    [Fact]
    public async Task NewlyJoinedDnsmasqSubscriberReceivesFullHistoryEvenWhenGlobalOutputHasAnOverlap()
    {
        using var fixture = new Fixture();
        fixture.Runner.Output = "first\nsecond";
        await fixture.Service.RunAndPushDnsmasqLogsAsync();
        await using var subscriber = fixture.Feed.Subscribe(LocalLogsStream.Dnsmasq);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscriber.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        fixture.Runner.Output = "second\nthird";
        await fixture.Service.RunAndPushDnsmasqLogsAsync();

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("replace", reader.Current.Mode);
        Assert.Equal("second\nthird", reader.Current.Content);
    }

    [Fact]
    public async Task OverflowResynchronizationReceivesSnapshotAndAnEmptyResultClearsOldLogs()
    {
        using var fixture = new Fixture();
        await using var subscriber = fixture.Feed.Subscribe(LocalLogsStream.Dnsmasq);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscriber.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        for (var i = 0; i < 65; i++)
        {
            fixture.Runner.Output = $"line-{i}\nline-{i + 1}";
            await fixture.Service.RunAndPushDnsmasqLogsAsync();
        }
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("resync", reader.Current.Mode);

        fixture.Runner.Output = "line-65\nline-66";
        await fixture.Service.RunAndPushDnsmasqLogsAsync();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("replace", reader.Current.Mode);
        Assert.Equal("line-65\nline-66", reader.Current.Content);

        fixture.Runner.Output = "";
        await fixture.Service.RunAndPushDnsmasqLogsAsync();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("replace", reader.Current.Mode);
        Assert.Empty(reader.Current.Content);
    }

    [Fact]
    public async Task IndependentCircuitsCannotRunOverlappingLogCommands()
    {
        using var fixture = new Fixture();
        var releaseFirst = new TaskCompletionSource<ProcessRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runner.Handler = call => call == 1
            ? releaseFirst.Task
            : Task.FromResult(new ProcessRunResult(0, "newer", "", false));
        await using var subscriber = fixture.Feed.Subscribe(LocalLogsStream.Dnsmasq);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscriber.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        var first = fixture.Service.RunAndPushDnsmasqLogsAsync();
        var second = fixture.Service.RunAndPushDnsmasqLogsAsync();
        Assert.Equal(1, fixture.Runner.Calls);
        releaseFirst.SetResult(new ProcessRunResult(0, "older", "", false));
        await Task.WhenAll(first, second);

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("older", reader.Current.Content);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("newer", reader.Current.Content);
    }

    [Fact]
    public async Task NonzeroLogCommandExitIsDisplayedAsFailure()
    {
        using var fixture = new Fixture();
        fixture.Runner.Handler = _ => Task.FromResult(new ProcessRunResult(1, "", "cannot read log", false));
        await using var subscriber = fixture.Feed.Subscribe(LocalLogsStream.Dnsmasq);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscriber.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        await fixture.Service.RunAndPushDnsmasqLogsAsync();

        Assert.True(await reader.MoveNextAsync());
        Assert.Contains("exit code 1", reader.Current.Content);
        Assert.Contains("cannot read log", reader.Current.Content);
    }

    [Fact]
    public async Task ApplicationPendingPushIncludesExistingHistoryForEachLocalSubscriber()
    {
        using var fixture = new Fixture();
        fixture.Buffer.Enqueue("earlier");
        await fixture.Service.PushAppLogsPendingAsync();
        await using var subscriber = fixture.Feed.Subscribe(LocalLogsStream.Application);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = subscriber.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        fixture.Buffer.Enqueue("later");
        await fixture.Service.PushAppLogsPendingAsync();

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("replace", reader.Current.Mode);
        Assert.Equal("earlier\nlater\n", reader.Current.Content);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services;
        public StubRunner Runner { get; } = new();
        public LocalLogsFeed Feed { get; } = new();
        public AppLogsBuffer Buffer { get; } = new();
        public LogsService Service { get; }

        public Fixture()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSignalR();
            services.AddSingleton<IProcessRunner>(Runner);
            _services = services.BuildServiceProvider();
            Service = new LogsService(
                _services.GetRequiredService<IHubContext<LogsHub>>(),
                _services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new DnsmasqOptions { LogsCommand = "logs-test" }),
                Buffer, Feed, NullLogger<LogsService>.Instance);
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class StubRunner : IProcessRunner
    {
        public string Output { get; set; } = "";
        public int Calls { get; private set; }
        public Func<int, Task<ProcessRunResult>>? Handler { get; set; }
        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default) =>
            RunAsync(command, timeout, null, ct);
        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default)
        {
            Calls++;
            return Handler?.Invoke(Calls) ?? Task.FromResult(new ProcessRunResult(0, Output, "", false));
        }
        public Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
