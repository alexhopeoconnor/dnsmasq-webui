using System.Text.Json;
using System.Text.Json.Nodes;
using DnsmasqWebUI.Infrastructure.Logging;
using DnsmasqWebUI.Infrastructure.Services.Logs.Abstractions;
using DnsmasqWebUI.Models.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace DnsmasqWebUI.Infrastructure.Services.Logs;

public sealed class LoggingSettingsService : ILoggingSettingsService
{
    private readonly IConfiguration _configuration;
    private readonly IConfigurationRoot _configurationRoot;
    private readonly RuntimeOverridesOptions _overridesOptions;

    public LoggingSettingsService(IConfiguration configuration, IOptions<RuntimeOverridesOptions> overridesOptions)
    {
        _configuration = configuration;
        _configurationRoot = configuration as IConfigurationRoot
            ?? throw new InvalidOperationException("Runtime configuration does not support reload.");
        _overridesOptions = overridesOptions.Value;
    }

    public string GetLevel() => LevelName(ParseLevel(_configuration["Logging:LogLevel:Default"]) ?? LogLevel.Information);

    public string SetLevel(string? logLevel)
    {
        var level = ParseLevel(logLevel)
            ?? throw new ArgumentException("Invalid LogLevel. Use Trace, Debug, Information, Warning, Error, or Critical.", nameof(logLevel));
        UpdateOverrides(GetOverridesPath(), logLevel: level, excludedPrefixes: null);
        _configurationRoot.Reload();
        return LevelName(level);
    }

    public IReadOnlyList<string> GetFilters() => AppLogsConfigHelper.GetEffectiveExcludedPrefixes(_configuration);

    public IReadOnlyList<string> SetFilters(IReadOnlyList<string>? excludedCategoryPrefixes)
    {
        var prefixes = (excludedCategoryPrefixes ?? []).ToList();
        UpdateOverrides(GetOverridesPath(), logLevel: null, excludedPrefixes: prefixes);
        _configurationRoot.Reload();
        return prefixes;
    }

    public IReadOnlyList<string> RestoreFilterDefaults()
    {
        var path = GetOverridesPath();
        try
        {
            var root = LoadOverrides(path);
            if (root["AppLogs"] is JsonObject appLogs)
            {
                appLogs.Remove("ExcludedCategoryPrefixesOverrides");
                if (appLogs.Count == 0)
                    root.Remove("AppLogs");
            }
            WriteOverrides(path, root);
            _configurationRoot.Reload();
            return AppLogsConfigHelper.GetDefaultExcludedPrefixes(_configuration);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException("Failed to update overrides file.", ex);
        }
    }

    private string GetOverridesPath()
    {
        var path = _overridesOptions.FilePath?.Trim();
        return string.IsNullOrEmpty(path)
            ? Path.Combine(AppContext.BaseDirectory, RuntimeOverridesOptions.DefaultFileName)
            : path;
    }

    private void UpdateOverrides(string filePath, LogLevel? logLevel, List<string>? excludedPrefixes)
    {
        try
        {
            var root = LoadOverrides(filePath);
            if (logLevel.HasValue)
            {
                root["Logging"] = new JsonObject
                {
                    ["LogLevel"] = new JsonObject { ["Default"] = LevelName(logLevel.Value) }
                };
            }

            if (excludedPrefixes != null)
            {
                JsonNode?[] values = excludedPrefixes.Count == 0
                    ? [JsonValue.Create(AppLogsConfigHelper.ExplicitlyEmptySentinel)]
                    : excludedPrefixes.Select(prefix => (JsonNode?)JsonValue.Create(prefix)).ToArray();
                root["AppLogs"] = new JsonObject
                {
                    ["ExcludedCategoryPrefixesOverrides"] = new JsonArray(values)
                };
            }

            WriteOverrides(filePath, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException("Failed to write overrides file.", ex);
        }
    }

    private static void WriteOverrides(string filePath, JsonObject root)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(filePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static JsonObject LoadOverrides(string filePath)
    {
        if (!File.Exists(filePath))
            return new JsonObject();
        var node = JsonNode.Parse(File.ReadAllText(filePath));
        return node as JsonObject ?? new JsonObject();
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "Trace",
        LogLevel.Debug => "Debug",
        LogLevel.Information => "Information",
        LogLevel.Warning => "Warning",
        LogLevel.Error => "Error",
        LogLevel.Critical => "Critical",
        _ => "Information"
    };

    private static LogLevel? ParseLevel(string? value) => value?.Trim() switch
    {
        "Trace" => LogLevel.Trace,
        "Debug" => LogLevel.Debug,
        "Information" or "Info" => LogLevel.Information,
        "Warning" or "Warn" => LogLevel.Warning,
        "Error" => LogLevel.Error,
        "Critical" => LogLevel.Critical,
        _ => null
    };
}
