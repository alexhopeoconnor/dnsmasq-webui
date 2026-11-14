using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;
using Xunit;

namespace DnsmasqWebUI.BrowserTests;

/// <summary>Owns an isolated browser context, trace, and failure diagnostics for one scenario.</summary>
public abstract class BrowserScenarioTest : IAsyncLifetime
{
    private static readonly TimeSpan DiagnosticOperationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BrowserShutdownTimeout = TimeSpan.FromSeconds(5);
    // xUnit collection scheduling is normally sufficient, but every scenario mutates the same
    // real dnsmasq fixture. Keep a lifecycle-level gate as a defense in depth for runners that
    // schedule custom Fact-derived tests concurrently.
    private static readonly SemaphoreSlim ScenarioGate = new(1, 1);
    private readonly List<string> _console = [];
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IBrowserContext? _context;
    private IPage? _page;
    private bool _failed;
    private bool _scenarioGateHeld;
    private string? _artifactDirectory;

    protected BrowserHarnessSettings Settings { get; private set; } = null!;
    protected IPage Page => _page ?? throw new InvalidOperationException("The browser page has not been initialized.");

    public async Task InitializeAsync()
    {
        Settings = BrowserHarnessSettings.FromEnvironment();
        if (!Settings.Enabled)
        {
            throw new InvalidOperationException(
                "Disabled browser tests must be skipped at discovery. Check BrowserFactAttribute.");
        }

        await ScenarioGate.WaitAsync();
        _scenarioGateHeld = true;
        try
        {
            _artifactDirectory = Path.Combine(
                Settings.ArtifactsDirectory,
                GetType().Name,
                DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"),
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_artifactDirectory);

            try
            {
                _playwright = await Playwright.CreateAsync();
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = true,
                    Channel = Settings.BrowserChannel
                });
            }
            catch (PlaywrightException ex)
            {
                await DisposeBrowserAsync();
                var guidance = Settings.BrowserChannel == null
                    ? "Build this project, run its Playwright install command for Chromium, then retry " +
                      "the explicitly enabled browser suite."
                    : $"The explicitly requested browser channel '{Settings.BrowserChannel}' was unavailable. " +
                      "Install that browser channel or unset DNSMASQ_WEBUI_BROWSER_CHANNEL; no fallback channel is used.";
                throw new InvalidOperationException(
                    $"Chromium could not launch with the requested settings. {guidance}", ex);
            }

            await WriteBrowserMetadataAsync();

            try
            {
                _context = await _browser.NewContextAsync(new BrowserNewContextOptions
                {
                    BaseURL = Settings.Target.ToString(),
                    StorageStatePath = Settings.StorageStatePath,
                    HttpCredentials = Settings.HttpUsername == null
                        ? null
                        : new HttpCredentials
                        {
                            Username = Settings.HttpUsername,
                            Password = Settings.HttpPassword!
                        }
                });
                _context.SetDefaultTimeout((float)Settings.Timeout.TotalMilliseconds);
                _context.SetDefaultNavigationTimeout((float)Settings.Timeout.TotalMilliseconds);
                await _context.Tracing.StartAsync(new TracingStartOptions
                {
                    Screenshots = true,
                    Snapshots = true,
                    Sources = true
                });
                _page = await _context.NewPageAsync();
                _page.Console += (_, message) => _console.Add($"{message.Type}: {message.Text}");
                _page.PageError += (_, message) => _console.Add($"pageerror: {message}");
                await _page.GotoAsync(Settings.Target.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                _failed = true;
                await CaptureFailureAsync();
                await DisposeBrowserAsync();
                throw new InvalidOperationException(
                    $"The explicitly configured browser target '{Settings.Target}' was unavailable or did not load. " +
                    "Start the isolated harness first, or disable this opt-in suite.", ex);
            }
        }
        catch
        {
            await DisposeBrowserAsync();
            ReleaseScenarioGate();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        try
        {
            await DisposeBrowserAsync();
        }
        finally
        {
            ReleaseScenarioGate();
        }
    }

    private void ReleaseScenarioGate()
    {
        if (!_scenarioGateHeld)
            return;

        _scenarioGateHeld = false;
        ScenarioGate.Release();
    }

    protected async Task RunScenarioAsync(Func<Task> scenario)
    {
        try
        {
            await scenario();
        }
        catch (Exception ex)
        {
            _failed = true;
            await CaptureFailureAsync();
            ex.Data["BrowserArtifacts"] = _artifactDirectory;
            throw;
        }
    }

    protected async Task NavigateAsync(string route)
    {
        await Page.GotoAsync(Settings.Route(route).ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
    }

    protected async Task RequireConfiguredCommandAsync(string? command, string variable)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new InvalidOperationException(
                $"This enabled browser scenario requires {variable} for its isolated harness control.");
        }

        await RunCommandAsync(command);
    }

    protected async Task VerifyDnsAsync(string name, string address)
    {
        if (string.IsNullOrWhiteSpace(Settings.DnsVerificationCommand))
            return;
        await RunCommandAsync(Interpolate(Settings.DnsVerificationCommand, name, address));
    }

    protected async Task VerifyDnsAbsentAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(Settings.DnsAbsenceVerificationCommand))
            return;
        await RunCommandAsync(Interpolate(Settings.DnsAbsenceVerificationCommand, name, null));
    }

    protected async Task VerifyConfigAppliedAsync()
    {
        if (!string.IsNullOrWhiteSpace(Settings.ConfigApplyCommand))
            await RunCommandAsync(Settings.ConfigApplyCommand);
    }

    protected Task ControlManualRestoreFixtureAsync(string action, string name, string address)
    {
        var command = Settings.ManualRestoreFixtureCommand;
        if (string.IsNullOrWhiteSpace(command))
            throw new InvalidOperationException("Manual restore acceptance requires DNSMASQ_WEBUI_BROWSER_MANUAL_RESTORE_COMMAND.");
        return RunCommandAsync(Interpolate(command, name, address)
            .Replace("{action}", ShellQuote(action), StringComparison.Ordinal));
    }

    protected Task ControlHoldApplyAsync(string action)
    {
        var command = Settings.HoldApplyCommand;
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new InvalidOperationException(
                "The busy-save browser scenario requires DNSMASQ_WEBUI_BROWSER_HOLD_APPLY_COMMAND.");
        }

        return RunCommandAsync(command.Replace("{action}", ShellQuote(action), StringComparison.Ordinal));
    }

    protected Task ControlLeasePollFixtureAsync(string action, string name, string address)
    {
        var command = Settings.LeasePollCommand;
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new InvalidOperationException(
                "The lease-poll browser scenario requires DNSMASQ_WEBUI_BROWSER_LEASE_POLL_COMMAND.");
        }

        var interpolated = Interpolate(command, name, address)
            .Replace("{action}", ShellQuote(action), StringComparison.Ordinal);
        return RunCommandAsync(interpolated);
    }

    protected void RequireExpectedPathBase()
    {
        if (Settings.ExpectedPathBase == null)
        {
            throw new InvalidOperationException(
                "This enabled browser scenario requires DNSMASQ_WEBUI_BROWSER_EXPECTED_PATH_BASE.");
        }
    }

    protected void AssertWithinExpectedPathBase()
    {
        RequireExpectedPathBase();
        var actualPath = new Uri(Page.Url).AbsolutePath;
        var expected = Settings.ExpectedPathBase!;
        var matches = string.Equals(actualPath, expected, StringComparison.Ordinal) ||
                      actualPath.StartsWith(expected + "/", StringComparison.Ordinal);
        Xunit.Assert.True(matches, $"Expected '{actualPath}' to be served below path base '{expected}'.");
    }

    private async Task WriteBrowserMetadataAsync()
    {
        var artifactDirectory = _artifactDirectory;
        if (artifactDirectory == null)
            return;

        // Record the browser actually used for every scenario, including successful ones. The
        // requested channel is explicit so an acceptance report can distinguish the bundled
        // Chromium from a caller-selected system browser.
        var metadata = new
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Scenario = GetType().Name,
            Target = Settings.Target.ToString(),
            ExpectedPathBase = Settings.ExpectedPathBase,
            TimeoutSeconds = Settings.Timeout.TotalSeconds,
            RequestedChannel = Settings.BrowserChannel,
            ActualBrowserVersion = _browser?.Version
        };
        await File.WriteAllTextAsync(
            Path.Combine(artifactDirectory, "browser.json"),
            JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
    }

    private async Task CaptureFailureAsync()
    {
        var artifactDirectory = _artifactDirectory;
        var page = _page;
        if (artifactDirectory == null || page == null)
            return;

        await IgnoreCaptureFailureAsync(() => page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(artifactDirectory, "failure.png"),
            FullPage = true
        }));
        await IgnoreCaptureFailureAsync(() =>
            File.WriteAllLinesAsync(Path.Combine(artifactDirectory, "browser-console.log"), _console));
        await IgnoreCaptureFailureAsync(() =>
            File.WriteAllTextAsync(Path.Combine(artifactDirectory, "page-url.txt"), page.Url));
        await IgnoreCaptureFailureAsync(async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(artifactDirectory, "page.html"), await page.ContentAsync());
        });

        var metadata = new
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Target = Settings.Target.ToString(),
            ActualUrl = page.Url,
            Settings.ExpectedPathBase,
            TimeoutSeconds = Settings.Timeout.TotalSeconds,
            RequestedChannel = Settings.BrowserChannel,
            ActualBrowserVersion = _browser?.Version
        };
        await IgnoreCaptureFailureAsync(() =>
            File.WriteAllTextAsync(
                Path.Combine(artifactDirectory, "metadata.json"),
                JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true })));

        if (!string.IsNullOrWhiteSpace(Settings.LogCaptureCommand))
        {
            await IgnoreCaptureFailureAsync(async () =>
            {
                var logs = await RunCommandCaptureAsync(Settings.LogCaptureCommand);
                await File.WriteAllTextAsync(
                    Path.Combine(artifactDirectory, "harness-logs.txt"),
                    $"exit code: {logs.ExitCode}\n\nstdout:\n{logs.StandardOutput}\n\nstderr:\n{logs.StandardError}");
            });
        }
    }

    private static async Task IgnoreCaptureFailureAsync(Func<Task> action)
    {
        try { await action().WaitAsync(DiagnosticOperationTimeout); }
        catch { /* Diagnostic capture must not hide the original test failure. */ }
    }

    private async Task RunCommandAsync(string command)
    {
        var result = await RunCommandCaptureAsync(command);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Browser-harness control command failed ({result.ExitCode}):\n" +
                $"stdout:\n{result.StandardOutput}\n\nstderr:\n{result.StandardError}");
        }
    }

    private async Task<CommandResult> RunCommandCaptureAsync(string command)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start an isolated browser-harness control command.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(Settings.Timeout);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            try { await process.WaitForExitAsync().WaitAsync(BrowserShutdownTimeout); }
            catch (TimeoutException) { }
            throw new TimeoutException(
                $"Browser-harness control command exceeded {Settings.Timeout.TotalSeconds:0} seconds.");
        }

        try { await Task.WhenAll(stdout, stderr).WaitAsync(BrowserShutdownTimeout); }
        catch (TimeoutException)
        {
            throw new TimeoutException("Browser-harness control command left its output streams open after exit.");
        }
        return new CommandResult(process.ExitCode, await stdout, await stderr);
    }

    private async Task DisposeBrowserAsync()
    {
        if (_context != null)
        {
            try
            {
                if (_failed && _artifactDirectory != null)
                {
                    await _context.Tracing.StopAsync(new TracingStopOptions
                    {
                        Path = Path.Combine(_artifactDirectory, "trace.zip")
                    }).WaitAsync(BrowserShutdownTimeout);
                }
                else
                {
                    await _context.Tracing.StopAsync(new TracingStopOptions()).WaitAsync(BrowserShutdownTimeout);
                }
            }
            catch
            {
                // Never replace a useful test failure with trace shutdown noise.
            }

            try { await _context.CloseAsync(new BrowserContextCloseOptions()).WaitAsync(BrowserShutdownTimeout); }
            catch { }
            _context = null;
        }

        if (_browser != null)
        {
            try { await _browser.CloseAsync(new BrowserCloseOptions()).WaitAsync(BrowserShutdownTimeout); }
            catch { }
            _browser = null;
        }

        _page = null;
        var playwright = _playwright;
        _playwright = null;
        if (playwright != null)
        {
            // The transport process normally exits as part of browser shutdown. Do not let an
            // unhealthy driver make an otherwise useful acceptance failure (and its artifacts)
            // unreportable forever.
            try { await Task.Run(playwright.Dispose).WaitAsync(BrowserShutdownTimeout); }
            catch { }
        }
    }

    private static string Interpolate(string command, string name, string? address) =>
        command
            .Replace("{name}", ShellQuote(name), StringComparison.Ordinal)
            .Replace("{address}", ShellQuote(address ?? string.Empty), StringComparison.Ordinal);

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);
}
