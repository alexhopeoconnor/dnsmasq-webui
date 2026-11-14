namespace DnsmasqWebUI.BrowserTests;

/// <summary>
/// Explicit opt-in settings for black-box browser acceptance tests. The project never starts
/// Docker and refuses to run unless the caller has acknowledged that its target is isolated.
/// </summary>
public sealed record BrowserHarnessSettings(
    bool Enabled,
    Uri Target,
    string ArtifactsDirectory,
    string? StorageStatePath,
    string? HttpUsername,
    string? HttpPassword,
    string? DnsVerificationCommand,
    string? DnsAbsenceVerificationCommand,
    string? ExternalEditCommand,
    string? FaultInjectionCommand,
    string? ApplyFailureCommand,
    string? ManualRestoreFixtureCommand,
    string? ConfigApplyCommand,
    string? LogCaptureCommand,
    string? ExpectedPathBase,
    TimeSpan Timeout)
{
    /// <summary>
    /// Optional Playwright Chromium channel. It is intentionally an init-only property rather
    /// than a positional constructor parameter so the existing settings shape stays stable.
    /// </summary>
    public string? BrowserChannel { get; init; }

    /// <summary>
    /// Optional isolated-fixture control for deterministically holding the restart helper while
    /// the browser observes the busy save state. The command receives one quoted {action}.
    /// </summary>
    public string? HoldApplyCommand { get; init; }

    /// <summary>
    /// Optional isolated-fixture control for appending and removing one uniquely owned lease row
    /// so a browser scenario can observe the real server-side lease poll without fixed sleeps.
    /// </summary>
    public string? LeasePollCommand { get; init; }

    public static BrowserHarnessSettings FromEnvironment()
    {
        var enabled = IsEnabledForCurrentProcess();
        var rawTarget = Optional("DNSMASQ_WEBUI_BROWSER_URL");

        // An inert default makes disabled test discovery predictable. It is never navigated to.
        if (!enabled)
            return Create(false, rawTarget ?? "http://127.0.0.1:8080/", null);

        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            throw new InvalidOperationException(
                "DNSMASQ_WEBUI_BROWSER_URL is required when browser acceptance tests are enabled.");
        }

        if (!IsTrue("DNSMASQ_WEBUI_BROWSER_ISOLATED_TARGET"))
        {
            throw new InvalidOperationException(
                "Refusing to mutate an unacknowledged target. Set " +
                "DNSMASQ_WEBUI_BROWSER_ISOLATED_TARGET=true only for a disposable harness.");
        }

        var storageState = Optional("DNSMASQ_WEBUI_BROWSER_STORAGE_STATE");
        if (storageState != null && !File.Exists(storageState))
        {
            throw new InvalidOperationException(
                "DNSMASQ_WEBUI_BROWSER_STORAGE_STATE does not point to a readable Playwright storage-state file.");
        }

        return Create(true, rawTarget, storageState);
    }

    internal static bool IsEnabledForCurrentProcess() => IsTrue("DNSMASQ_WEBUI_BROWSER_ENABLED");

    public Uri Route(string relative) => new(Target, relative.TrimStart('/'));

    private static BrowserHarnessSettings Create(bool enabled, string rawTarget, string? storageState)
    {
        if (!Uri.TryCreate(EnsureTrailingSlash(rawTarget), UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("DNSMASQ_WEBUI_BROWSER_URL must be an absolute http(s) URL.");
        }

        var artifacts = Optional("DNSMASQ_WEBUI_BROWSER_ARTIFACTS");
        if (string.IsNullOrEmpty(artifacts))
            artifacts = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", "browser");

        var username = Optional("DNSMASQ_WEBUI_BROWSER_HTTP_USERNAME");
        var password = Optional("DNSMASQ_WEBUI_BROWSER_HTTP_PASSWORD");
        if ((username == null) != (password == null))
        {
            throw new InvalidOperationException(
                "DNSMASQ_WEBUI_BROWSER_HTTP_USERNAME and DNSMASQ_WEBUI_BROWSER_HTTP_PASSWORD must be set together.");
        }

        return new BrowserHarnessSettings(
            enabled,
            target,
            Path.GetFullPath(artifacts),
            storageState,
            username,
            password,
            Optional("DNSMASQ_WEBUI_BROWSER_DNS_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_DNS_ABSENT_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_EXTERNAL_EDIT_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_FAULT_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_APPLY_FAILURE_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_MANUAL_RESTORE_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_CONFIG_APPLY_COMMAND"),
            Optional("DNSMASQ_WEBUI_BROWSER_LOG_COMMAND"),
            NormalizePathBase(Optional("DNSMASQ_WEBUI_BROWSER_EXPECTED_PATH_BASE")),
            TimeSpan.FromSeconds(PositiveSeconds("DNSMASQ_WEBUI_BROWSER_TIMEOUT_SECONDS", 30)))
        {
            BrowserChannel = Optional("DNSMASQ_WEBUI_BROWSER_CHANNEL"),
            HoldApplyCommand = Optional("DNSMASQ_WEBUI_BROWSER_HOLD_APPLY_COMMAND"),
            LeasePollCommand = Optional("DNSMASQ_WEBUI_BROWSER_LEASE_POLL_COMMAND")
        };
    }

    private static string? Optional(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static bool IsTrue(string name) => string.Equals(
        Environment.GetEnvironmentVariable(name),
        "true",
        StringComparison.OrdinalIgnoreCase);

    private static int PositiveSeconds(string name, int fallback)
    {
        var value = Optional(name);
        if (value == null)
            return fallback;
        if (int.TryParse(value, out var seconds) && seconds > 0)
            return seconds;
        throw new InvalidOperationException($"{name} must be a positive number of seconds.");
    }

    private static string EnsureTrailingSlash(string value) => value.EndsWith("/", StringComparison.Ordinal) ? value : value + "/";

    private static string? NormalizePathBase(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
            return null;
        if (!path.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("DNSMASQ_WEBUI_BROWSER_EXPECTED_PATH_BASE must start with '/'.");
        return path.TrimEnd('/');
    }
}
