using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Apply.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Common.Process.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Dnsmasq.Apply;

public sealed class DnsmasqOperationCoordinatorTests
{
    [Fact]
    public async Task ExecuteAsync_SerializesOperationsAcrossCallers()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = coordinator.ExecuteAsync(async _ =>
        {
            firstEntered.SetResult();
            await allowFirstToComplete.Task;
            return 1;
        });
        await firstEntered.Task;

        var second = coordinator.ExecuteAsync(async _ =>
        {
            secondEntered.SetResult();
            await Task.CompletedTask;
            return 2;
        });

        await Task.Delay(100);
        Assert.False(secondEntered.Task.IsCompleted);

        allowFirstToComplete.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
    }

    [Fact]
    public async Task ExecuteAsync_QueuedCancellationDoesNotRunTheOperation()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coordinator.ExecuteAsync(async _ => await release.Task);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var invoked = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.ExecuteAsync(_ =>
            {
                invoked = true;
                return Task.CompletedTask;
            }, cancellation.Token));

        Assert.False(invoked);
        release.SetResult();
        await first;
    }

    [Fact]
    public async Task ExecuteAsync_ExceptionReleasesTheGate()
    {
        using var coordinator = new DnsmasqOperationCoordinator();

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ExecuteAsync<int>(_ =>
            throw new InvalidOperationException("expected")));

        var completed = await coordinator.ExecuteAsync(_ => Task.FromResult(true));
        Assert.True(completed);
    }

    [Fact]
    public async Task PublicReloadOperations_FromSeparateDependencyInjectionScopes_DoNotOverlap()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IDnsmasqOperationCoordinator, DnsmasqOperationCoordinator>()
            .AddSingleton<BlockingApplyExecutor>()
            .AddSingleton<IDnsmasqApplyCommandExecutor>(serviceProvider =>
                serviceProvider.GetRequiredService<BlockingApplyExecutor>())
            .AddScoped<IReloadService, ReloadService>()
            .BuildServiceProvider();
        var executor = provider.GetRequiredService<BlockingApplyExecutor>();

        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var firstService = firstScope.ServiceProvider.GetRequiredService<IReloadService>();
        var secondService = secondScope.ServiceProvider.GetRequiredService<IReloadService>();

        var first = firstService.ReloadAsync();
        await executor.FirstEntered.Task;
        var second = secondService.RestartAsync();

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, executor.CallCount);
        Assert.Equal(1, executor.MaximumConcurrentCalls);

        executor.ReleaseFirst.SetResult();
        Assert.True((await first).Success);
        Assert.True((await second).Success);
        Assert.Equal(2, executor.CallCount);
        Assert.Equal(1, executor.MaximumConcurrentCalls);
    }

    [Fact]
    public async Task PublicReloadQueuedBehindAnotherScope_CanBeCancelledWithoutStartingAnApply()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IDnsmasqOperationCoordinator, DnsmasqOperationCoordinator>()
            .AddSingleton<BlockingApplyExecutor>()
            .AddSingleton<IDnsmasqApplyCommandExecutor>(serviceProvider =>
                serviceProvider.GetRequiredService<BlockingApplyExecutor>())
            .AddScoped<IReloadService, ReloadService>()
            .BuildServiceProvider();
        var executor = provider.GetRequiredService<BlockingApplyExecutor>();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();

        var first = firstScope.ServiceProvider.GetRequiredService<IReloadService>().ReloadAsync();
        await executor.FirstEntered.Task;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var queued = secondScope.ServiceProvider.GetRequiredService<IReloadService>().RestartAsync(cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(1, executor.CallCount);

        executor.ReleaseFirst.SetResult();
        Assert.True((await first).Success);
    }

    [Fact]
    public async Task BlockedCoordinator_RejectsReloadAndRestartFromIndependentScopesWithoutRunningCommands()
    {
        using var coordinator = new DnsmasqOperationCoordinator();
        coordinator.BlockFurtherOperations("validation cleanup could not be confirmed");
        var runner = new RecordingProcessRunner();
        var options = Options.Create(new DnsmasqOptions
        {
            RestartCommand = "restart dnsmasq",
            ReloadCommand = "reload dnsmasq"
        });
        var first = new ReloadService(
            coordinator,
            new DnsmasqApplyCommandExecutor(
                runner, options, NullLogger<DnsmasqApplyCommandExecutor>.Instance, coordinator));
        var second = new ReloadService(
            coordinator,
            new DnsmasqApplyCommandExecutor(
                runner, options, NullLogger<DnsmasqApplyCommandExecutor>.Instance, coordinator));

        var reload = await first.ReloadAsync();
        var restart = await second.RestartAsync();

        Assert.False(reload.Success);
        Assert.False(restart.Success);
        Assert.False(reload.CleanupCompleted);
        Assert.False(restart.CleanupCompleted);
        Assert.Empty(runner.Commands);
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        public List<string?> Commands { get; } = [];

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, CancellationToken ct = default)
        {
            Commands.Add(command);
            return Task.FromResult(new ProcessRunResult(0, "", "", false));
        }

        public Task<ProcessRunResult> RunAsync(string? command, TimeSpan timeout, int? maxOutputChars, CancellationToken ct = default) =>
            RunAsync(command, timeout, ct);

        public Task<IProcessHandle> StartAsync(string command, int? maxOutputChars = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class BlockingApplyExecutor : IDnsmasqApplyCommandExecutor
    {
        private int _callCount;
        private int _activeCalls;
        private int _maximumConcurrentCalls;

        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RestartCommandConfigured => true;
        public bool ReloadCommandConfigured => true;
        public int CallCount => Volatile.Read(ref _callCount);
        public int MaximumConcurrentCalls => Volatile.Read(ref _maximumConcurrentCalls);

        public Task<ReloadResult> ReloadAsync(CancellationToken ct = default) => RunAsync(ct);

        public Task<ReloadResult> RestartAsync(CancellationToken ct = default) => RunAsync(ct);

        private async Task<ReloadResult> RunAsync(CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _callCount);
            var active = Interlocked.Increment(ref _activeCalls);
            UpdateMaximum(active);
            try
            {
                if (call == 1)
                {
                    FirstEntered.TrySetResult();
                    await ReleaseFirst.Task.WaitAsync(ct);
                }

                return new ReloadResult(true, 0, null, null);
            }
            finally
            {
                Interlocked.Decrement(ref _activeCalls);
            }
        }

        private void UpdateMaximum(int candidate)
        {
            while (true)
            {
                var observed = Volatile.Read(ref _maximumConcurrentCalls);
                if (candidate <= observed || Interlocked.CompareExchange(ref _maximumConcurrentCalls, candidate, observed) == observed)
                    return;
            }
        }
    }
}
