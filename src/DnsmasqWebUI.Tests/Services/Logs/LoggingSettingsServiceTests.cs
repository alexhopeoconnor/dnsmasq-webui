using System.Text.Json.Nodes;
using DnsmasqWebUI.Extensions.DependencyInjection;
using DnsmasqWebUI.Infrastructure.Services.Logs;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Tests.Services.Logs;

public sealed class LoggingSettingsServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "dnsmasq-logging-settings-" + Guid.NewGuid().ToString("N"));
    private string OverridesPath => Path.Combine(_directory, "overrides.json");

    [Fact]
    public void Level_and_filter_updates_preserve_unrelated_configuration_and_permissions()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(OverridesPath, """
            {"Logging":{"LogLevel":{"Default":"Warning","My.Category":"Error"},"Console":{"Enabled":false}},
             "AppLogs":{"MaxLines":321,"ExcludedCategoryPrefixes":["default"]},"Custom":{"Value":"keep"}}
            """);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(OverridesPath, (UnixFileMode)0x1a0);
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().AddJsonFile(OverridesPath).Build();
        var service = new LoggingSettingsService(configuration, Options.Create(new RuntimeOverridesOptions { FilePath = OverridesPath }));

        service.SetLevel("Debug");
        service.SetFilters(["custom-prefix"]);

        var root = JsonNode.Parse(File.ReadAllText(OverridesPath))!;
        Assert.Equal("Debug", (string?)root["Logging"]?["LogLevel"]?["Default"]);
        Assert.Equal("Error", (string?)root["Logging"]?["LogLevel"]?["My.Category"]);
        Assert.False((bool)root["Logging"]!["Console"]!["Enabled"]!);
        Assert.Equal(321, (int)root["AppLogs"]!["MaxLines"]!);
        Assert.Equal("keep", (string?)root["Custom"]?["Value"]);
        Assert.Equal("custom-prefix", (string?)root["AppLogs"]?["ExcludedCategoryPrefixesOverrides"]?[0]);
        if (OperatingSystem.IsLinux()) Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(OverridesPath));

        service.RestoreFilterDefaults();
        root = JsonNode.Parse(File.ReadAllText(OverridesPath))!;
        Assert.Null(root["AppLogs"]?["ExcludedCategoryPrefixesOverrides"]);
        Assert.Equal(321, (int)root["AppLogs"]!["MaxLines"]!);
        Assert.Equal("Debug", service.GetLevel());
    }

    [Fact]
    public void Configuration_key_casing_comments_and_trailing_commas_do_not_create_duplicate_sections()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(OverridesPath, """
            { // This syntax is accepted by the application's JSON configuration provider.
              "logging":{"loglevel":{"default":"Warning","Category":"Error",}},
              "applogs":{"maxlines":123,},
            }
            """);
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().AddJsonFile(OverridesPath).Build();
        var service = new LoggingSettingsService(configuration, Options.Create(new RuntimeOverridesOptions { FilePath = OverridesPath }));

        service.SetLevel("Debug");
        service.SetFilters(["prefix"]);

        Assert.Equal("Debug", configuration["Logging:LogLevel:Default"]);
        Assert.Equal("Error", configuration["Logging:LogLevel:Category"]);
        Assert.Equal("123", configuration["AppLogs:MaxLines"]);
        var root = JsonNode.Parse(File.ReadAllText(OverridesPath))!.AsObject();
        Assert.Single(root, entry => entry.Key.Equals("Logging", StringComparison.OrdinalIgnoreCase));
        Assert.Single(root, entry => entry.Key.Equals("AppLogs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Independent_request_scopes_keep_both_concurrent_settings_changes()
    {
        Directory.CreateDirectory(_directory);
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().AddJsonFile(OverridesPath, optional: true).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IOptions<RuntimeOverridesOptions>>(Options.Create(new RuntimeOverridesOptions { FilePath = OverridesPath }));
        services.AddApplicationServices();
        using var provider = services.BuildServiceProvider();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var first = firstScope.ServiceProvider.GetRequiredService<ILoggingSettingsService>();
        var second = secondScope.ServiceProvider.GetRequiredService<ILoggingSettingsService>();

        await Task.WhenAll(Task.Run(() => first.SetLevel("Error")), Task.Run(() => second.SetFilters(["keep-me"])));

        var root = JsonNode.Parse(File.ReadAllText(OverridesPath))!;
        Assert.Equal("Error", (string?)root["Logging"]?["LogLevel"]?["Default"]);
        Assert.Equal("keep-me", (string?)root["AppLogs"]?["ExcludedCategoryPrefixesOverrides"]?[0]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"Logging\":42}")]
    public void Unexpected_document_shape_is_rejected_without_overwriting_it(string original)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(OverridesPath, original);
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().Build();
        var service = new LoggingSettingsService(configuration, Options.Create(new RuntimeOverridesOptions { FilePath = OverridesPath }));

        Assert.Throws<InvalidOperationException>(() => service.SetLevel("Debug"));
        Assert.Equal(original, File.ReadAllText(OverridesPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
