using Bunit;
using DnsmasqWebUI.Components.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Client.Abstractions;
using DnsmasqWebUI.Infrastructure.Serialization.OptionHandlers;
using DnsmasqWebUI.Infrastructure.Serialization.OptionHandlers.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Dhcp;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Dhcp.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.DnsRecords;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.DnsRecords.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Filters;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Filters.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Hosts.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Metadata;
using DnsmasqWebUI.Infrastructure.Services.EffectiveConfig.Validation.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.UI.Notifications;
using DnsmasqWebUI.Infrastructure.Services.UI.Notifications.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.UI.Settings.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.UI.UnsavedWork;
using DnsmasqWebUI.Infrastructure.Services.UI.UnsavedWork.Abstractions;
using DnsmasqWebUI.Models.Config;
using DnsmasqWebUI.Models.Client;
using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Models.Dnsmasq;
using DnsmasqWebUI.Models.Dnsmasq.EffectiveConfig;
using DnsmasqWebUI.Models.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace DnsmasqWebUI.Tests.Components.Pages;

internal sealed class PageInteractionTestContext : BunitContext
{
    public EffectiveConfigEditSession Session { get; } = new(null!);
    public StubStatusClient StatusClient { get; } = new();
    public StubHostsClient HostsClient { get; } = new();
    public CountingCrossOptionValidator Validation { get; } = new();
    public UnsavedWorkRegistry UnsavedWork { get; }

    public PageInteractionTestContext()
    {
        UnsavedWork = new UnsavedWorkRegistry(Session);
        Services.AddLogging();
        Services.Configure<ApplicationOptions>(_ => { });
        Services.AddSingleton<IEffectiveConfigEditSession>(Session);
        Services.AddSingleton<IStatusClient>(StatusClient);
        Services.AddSingleton<IHostsClient>(HostsClient);
        Services.AddSingleton<IConfigSetClient, ThrowingConfigSetClient>();
        Services.AddSingleton<IReloadClient, StubReloadClient>();
        Services.AddSingleton<IDhcpHostsClient, StubDhcpHostsClient>();
        Services.AddSingleton<ILeasesClient, StubLeasesClient>();
        Services.AddSingleton<IClientSettingsService, StubClientSettingsService>();
        Services.AddSingleton<ISettingsModalService, StubSettingsModalService>();
        Services.AddSingleton<INotificationService, NotificationService>();
        Services.AddSingleton<IUnsavedWorkRegistry>(UnsavedWork);
        Services.AddSingleton<IEffectiveConfigDescriptorProvider, MxDescriptorProvider>();
        Services.AddSingleton<IEffectiveConfigCrossOptionValidationService>(Validation);
        Services.AddSingleton<IEffectiveConfigPageEditor, EffectiveConfigPageEditor>();
        Services.AddSingleton<IEffectiveMultiValueProjectionService, EffectiveMultiValueProjectionService>();
        Services.AddSingleton<IDhcpPageProjectionService, DhcpPageProjectionService>();
        Services.AddSingleton<IStructuredOptionValueHandlerRegistry, StubStructuredOptionValueHandlerRegistry>();
        Services.AddSingleton<IDnsRecordDirectiveCodecProvider, DnsRecordDirectiveCodecProvider>();
        Services.AddSingleton<IOptionSemanticValidator, NoopSemanticValidator>();
        Services.AddSingleton<IDnsRecordsPageProjectionService, DnsRecordsPageProjectionService>();
        Services.AddSingleton<IHostsPageProjectionService, HostsPageProjectionService>();
        Services.AddSingleton<IFilterPolicySummaryFormatter, FilterPolicySummaryFormatter>();
        Services.AddSingleton<IFiltersPageProjectionService, FiltersPageProjectionService>();
        // Exercise the specialized page and real shared draft without rendering the unrelated generic editor.
        ComponentFactories.AddStub<EffectiveConfigSection>();
        ComponentFactories.AddStub<DnsmasqWebUI.Components.Dnsmasq.Status.StatusSection>();
        ComponentFactories.AddStub<DnsmasqWebUI.Components.Dnsmasq.Logs.LogsSection>();
        ComponentFactories.AddStub<DnsmasqWebUI.Components.Dnsmasq.AppLogs.AppLogsSection>();
        var scroll = JSInterop.SetupModule("./js/modules/table-scroll-cue.js");
        scroll.SetupVoid("initTableScrollCue").SetVoidResult();
        scroll.SetupVoid("updateTableScrollCue").SetVoidResult();
        scroll.SetupVoid("disposeTableScrollCue").SetVoidResult();
    }

    public static DnsmasqServiceStatus EmptyStatus() => EmptyRecord<DnsmasqServiceStatus>() with
    {
        DnsmasqStatus = "active",
        ManagedFilePath = "/managed.conf",
        ManagedHostsFilePath = "/managed.hosts",
        EffectiveConfig = EmptyRecord<EffectiveDnsmasqConfig>(),
        EffectiveConfigSources = EmptyRecord<EffectiveConfigSources>(),
        DnsmasqVersionSupported = true,
        MinimumSupportedDnsmasqVersion = "2.91"
    };

    // These DTOs have hundreds of fields. Supply valid empty lists and scalar defaults, then
    // explicitly set the fields relevant to each page test rather than duplicate the full constructors.
    private static T EmptyRecord<T>()
    {
        var constructor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var arguments = constructor.GetParameters().Select(parameter =>
        {
            var type = parameter.ParameterType;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
                return (object?)Array.CreateInstance(type.GenericTypeArguments[0], 0);
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }).ToArray();
        return (T)constructor.Invoke(arguments);
    }

    internal sealed class StubStatusClient : IStatusClient
    {
        public DnsmasqServiceStatus Status { get; set; } = EmptyStatus();
        public Exception? Failure { get; set; }
        public Func<CancellationToken, Task<DnsmasqServiceStatus>>? Handler { get; set; }
        public int Calls { get; private set; }
        public Task<DnsmasqServiceStatus> GetStatusAsync(CancellationToken ct = default)
        {
            Calls++;
            if (Handler is not null) return Handler(ct);
            return Failure is null ? Task.FromResult(Status) : Task.FromException<DnsmasqServiceStatus>(Failure);
        }
    }

    internal sealed class StubHostsClient : IHostsClient
    {
        public IReadOnlyList<HostEntry> Entries { get; set; } = [];
        public Exception? Failure { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<HostEntry>>>? Handler { get; set; }
        public int GetHostsCalls { get; private set; }

        public Task<IReadOnlyList<HostEntry>> GetHostsAsync(CancellationToken ct = default)
        {
            GetHostsCalls++;
            if (Handler is not null)
                return Handler(ct);
            return Failure is null
                ? Task.FromResult(Entries)
                : Task.FromException<IReadOnlyList<HostEntry>>(Failure);
        }

        public Task<IReadOnlyList<ReadOnlyHostsFile>> GetReadOnlyHostsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ReadOnlyHostsFile>>([]);
        public Task<IReadOnlyList<HostSource>> GetSourcesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<HostSource>>([]);
        public Task<IReadOnlyList<HostsPageRow>> GetUnifiedRowsAsync(bool expandHosts, bool noHosts, string? managedHostsPath, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<HostsPageRow>>([]);
    }

    private sealed class ThrowingConfigSetClient : IConfigSetClient
    {
        public Task<DnsmasqConfigSet> GetConfigSetAsync(CancellationToken ct = default) =>
            Task.FromException<DnsmasqConfigSet>(new HttpRequestException("Config-set test stub is intentionally unavailable."));
    }

    private sealed class StubReloadClient : IReloadClient
    {
        public Task<DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions.ReloadResult> ReloadAsync(CancellationToken ct = default) =>
            Task.FromResult(new DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Reload.Abstractions.ReloadResult(true, 0, null, null));
    }

    private sealed class StubDhcpHostsClient : IDhcpHostsClient
    {
        public Task<IReadOnlyList<DhcpHostEntry>> GetDhcpHostsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DhcpHostEntry>>([]);
    }

    private sealed class StubLeasesClient : ILeasesClient
    {
        public Task<LeasesResult> GetLeasesAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new LeasesResult(true, [], null));
    }

    private sealed class StubClientSettingsService : IClientSettingsService
    {
        public Task<ClientSettings> LoadSettingsAsync() => Task.FromResult(new ClientSettings());
        public Task SaveSettingsAsync(ClientSettings settings) => Task.CompletedTask;
    }

    private sealed class StubSettingsModalService : ISettingsModalService
    {
        public event Action<DnsmasqWebUI.Models.Client.SettingsModalContext, string>? OpenRequested;
        public event Action? SettingsChanged;
        public void Open(DnsmasqWebUI.Models.Client.SettingsModalContext context, string title) => OpenRequested?.Invoke(context, title);
        public void NotifySettingsChanged() => SettingsChanged?.Invoke();
    }

    private sealed class StubStructuredOptionValueHandlerRegistry : IStructuredOptionValueHandlerRegistry
    {
        private readonly DhcpHostOptionValueHandler _dhcpHost = new();
        public bool IsStructured(string optionName) => string.Equals(optionName, _dhcpHost.OptionName, StringComparison.Ordinal);
        public IStructuredOptionValueHandler? Get(string optionName) => IsStructured(optionName) ? _dhcpHost : null;
        public IStructuredOptionValueHandler<T>? Get<T>(string optionName) => Get(optionName) as IStructuredOptionValueHandler<T>;
        public IStructuredOptionValueHandler<T> GetRequired<T>(string optionName) =>
            Get<T>(optionName) ?? throw new InvalidOperationException($"No test handler for {optionName}.");
    }

    internal sealed class CountingCrossOptionValidator : IEffectiveConfigCrossOptionValidationService
    {
        public int Calls { get; private set; }
        public IReadOnlyList<FieldIssue> Validate(DnsmasqServiceStatus? status, IReadOnlyList<PendingOptionChange> pending)
        {
            Calls++;
            return [];
        }
    }

    private sealed class MxDescriptorProvider : IEffectiveConfigDescriptorProvider
    {
        public IReadOnlyList<EffectiveConfigFieldDescriptor> GetAll(DnsmasqServiceStatus status) =>
        [
            Field(DnsmasqConfKeys.MxTarget, status, s => s?.EffectiveConfig?.MxTarget),
            Field(DnsmasqConfKeys.Localmx, status, s => s?.EffectiveConfig?.Localmx ?? false),
            Field(DnsmasqConfKeys.Selfmx, status, s => s?.EffectiveConfig?.Selfmx ?? false)
        ];

        private static EffectiveConfigFieldDescriptor Field(string name, DnsmasqServiceStatus status, Func<DnsmasqServiceStatus?, object?> value) =>
            new(EffectiveConfigSections.SectionDnsRecords, name, false, status, value, null, null);

        public IReadOnlyDictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> GetBySection(DnsmasqServiceStatus status, IReadOnlyList<EffectiveConfigSectionView> views) =>
            new Dictionary<string, IReadOnlyList<EffectiveConfigFieldDescriptor>> { [EffectiveConfigSections.SectionDnsRecords] = GetAll(status) };

        public EffectiveConfigFieldDescriptor? Resolve(DnsmasqServiceStatus status, EffectiveConfigFieldRef field) =>
            GetAll(status).FirstOrDefault(d => d.SectionId == field.SectionId && d.OptionName == field.OptionName);
    }

    private sealed class NoopSemanticValidator : IOptionSemanticValidator
    {
        public string? ValidateSingle(string optionName, object? value, OptionValidationSemantics semantics) => null;
        public string? ValidateMultiItem(string optionName, string? value, OptionValidationSemantics semantics) => null;
    }
}
