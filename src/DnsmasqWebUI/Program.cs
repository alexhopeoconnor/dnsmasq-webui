using DnsmasqWebUI.Components;
using DnsmasqWebUI.Infrastructure.Realtime.Hubs;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Version;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Extensions.DependencyInjection;
using DnsmasqWebUI.Extensions.Hosting;
using DnsmasqWebUI.Infrastructure.Helpers.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

// Installer preflight must never create the host or touch dnsmasq configuration.
if (args.Length == 1 && args[0] == "--version")
{
    var assembly = typeof(Program).Assembly;
    var version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString() ?? "unknown";
    Console.WriteLine($"dnsmasq-webui {version}");
    return;
}

// When not in Development, use the app's directory (not CWD) so static assets work when run via symlink or from any CWD.
var isDevelopment = string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);
var builder = isDevelopment
    ? WebApplication.CreateBuilder(args)
    : WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Args = args });

// Runtime overrides file (Logging.LogLevel.Default, etc.) — add as config source so startup uses actual log level.
var overridesPath = builder.Configuration["RuntimeOverrides:FilePath"]?.Trim();
if (string.IsNullOrEmpty(overridesPath))
    overridesPath = Path.Combine(AppContext.BaseDirectory, RuntimeOverridesOptions.DefaultFileName);
builder.Configuration.AddJsonFile(overridesPath, optional: true, reloadOnChange: true);

// ---- Application options (title, etc.) ----
builder.Services.AddOptions<ApplicationOptions>()
    .Bind(builder.Configuration.GetSection(ApplicationOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddOptions<AppLogsOptions>()
    .Bind(builder.Configuration.GetSection(AppLogsOptions.SectionName));
builder.Services.AddOptions<RuntimeOverridesOptions>()
    .Bind(builder.Configuration.GetSection(RuntimeOverridesOptions.SectionName));
builder.Services.AddOptions<UpdateCheckOptions>()
    .Bind(builder.Configuration.GetSection(UpdateCheckOptions.SectionName));

// ---- Dnsmasq options (required paths validated at startup) ----
builder.Services.AddOptions<DnsmasqOptions>()
    .Bind(builder.Configuration.GetSection(DnsmasqOptions.SectionName))
    .ValidateOnStart();

// ---- Application services (assembly-scanned: IApplicationScopedService, IApplicationSingleton, IValidateOptions<>, etc.) ----
builder.Services.AddApplicationServices();
builder.Services.AddHttpContextAccessor();
builder.Services.AddDnsmasqApiHttpClients();

builder.Services.AddHealthChecks()
    .AddCheck<DnsmasqVersionHealthCheck>("dnsmasq_version", failureStatus: HealthStatus.Unhealthy, tags: new[] { "ready" });

builder.Services.AddControllers()
    .AddJsonOptions(o => ApiJsonOptions.ConfigureServer(o.JsonSerializerOptions));
builder.Services.AddSignalR();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Logging.AddAppLogs(builder.Configuration);
builder.Services.AddCorsFromConfiguration(builder.Configuration);

var app = builder.Build();

// ---- Fail fast: validate Dnsmasq options and exit with clear message if invalid ----
try
{
    _ = app.Services.GetRequiredService<IOptions<ApplicationOptions>>().Value;
    _ = app.Services.GetRequiredService<IOptions<DnsmasqOptions>>().Value;
}
catch (OptionsValidationException ex)
{
    WriteValidationFailure(ex);
    Environment.Exit(1);
}

// ---- Middleware ----
if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);

app.UseForwardedHeadersFromConfiguration(builder.Configuration);
app.UseConfiguredPathBase(builder.Configuration);
app.UseHttpsFromConfiguration(builder.Configuration);
app.UseCorsFromConfiguration(builder.Configuration);
app.UseAntiforgery();

// ---- Endpoints ----
app.MapControllers();
app.MapReadyHealthCheck();
app.MapHub<LogsHub>("/hubs/logs");
// UseStaticFiles: MapStaticAssets returns 0-byte responses for fingerprinted assets (known bug). Serve from wwwroot directly.
app.UseStaticFiles();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Lifetime.ApplicationStarted.Register(() =>
{
    try
    {
        InstallerStartupReceipt.WriteIfRequested(app.Environment.ContentRootPath, Environment.ProcessId);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Could not acknowledge installer startup; activation cannot be verified");
    }
});

app.Run();

static void WriteValidationFailure(OptionsValidationException ex)
{
    var err = Console.Error;
    err.WriteLine();
    err.WriteLine("*** DNSMASQ-WEBUI CONFIGURATION ERROR ***");
    err.WriteLine();
    foreach (var failure in ex.Failures)
        err.WriteLine("  • " + failure);
    err.WriteLine();
    err.WriteLine("Fix the configuration (appsettings.json or Dnsmasq__* environment variables) and restart.");
    err.WriteLine();
}
