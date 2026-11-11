using System.Text;
using DnsmasqWebUI.Models.Dhcp;
using DnsmasqWebUI.Infrastructure.Serialization.Parsers.DnsmasqConfig;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Config.Abstractions;
using DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Leases.Abstractions;

namespace DnsmasqWebUI.Infrastructure.Services.Dnsmasq.Leases;

/// <summary>
/// Singleton cache for the leases file with a <see cref="FileSystemWatcher"/> so we re-read only when the file changes.
/// Falls back to treating cache as dirty after <see cref="StaleCacheSeconds"/> so missed watcher events still get fresh data.
/// </summary>
public sealed class LeasesCache : ILeasesCache, IDisposable
{
    /// <summary>After this many seconds, cached data is treated as stale and re-read on next request (fallback if FileSystemWatcher missed an event).</summary>
    private const int StaleCacheSeconds = 120;

    private readonly IConfigSetCache _configSetCache;
    private string? _path;
    private readonly ILogger<LeasesCache> _logger;
    private FileSystemWatcher? _watcher;
    private readonly object _lock = new();
    private (bool Available, IReadOnlyList<LeaseEntry>? Entries)? _cache;
    private DateTime? _lastReadUtc;
    private bool _dirty = true;

    public LeasesCache(IConfigSetCache configSetCache, ILogger<LeasesCache> logger)
    {
        _configSetCache = configSetCache;
        _logger = logger;
    }

    private void SetPath(string? path)
    {
        lock (_lock)
        {
            if (string.Equals(_path, path, StringComparison.Ordinal))
                return;

            _watcher?.Dispose();
            _watcher = null;
            _path = path;
            _cache = null;
            _lastReadUtc = null;
            _dirty = true;

            if (string.IsNullOrEmpty(path))
            {
                _logger.LogDebug("Leases path not configured; no file watcher");
                return;
            }

            var dir = Path.GetDirectoryName(path);
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName))
            {
                _logger.LogDebug("Invalid leases path for watcher: {Path}", path);
                return;
            }

            try
            {
                if (!Directory.Exists(dir))
                {
                    _logger.LogDebug("Leases directory does not exist yet: {Dir}", dir);
                    return;
                }
                _watcher = new FileSystemWatcher(dir)
                {
                    Filter = fileName,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
                };
                _watcher.Changed += OnFileChanged;
                _watcher.Created += OnFileChanged;
                _watcher.EnableRaisingEvents = true;
                _logger.LogDebug("Watching leases file: {Path}", path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not create file watcher for leases: {Path}", path);
            }
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        lock (_lock)
        {
            _dirty = true;
        }
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _dirty = true;
        }
    }

    private (bool Available, IReadOnlyList<LeaseEntry>? Entries) GetOrRefresh(string path, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_dirty && _cache.HasValue && _lastReadUtc.HasValue)
            {
                var ageSeconds = (DateTime.UtcNow - _lastReadUtc.Value).TotalSeconds;
                if (ageSeconds < StaleCacheSeconds)
                    return _cache.Value;
                _dirty = true;
            }

            if (!File.Exists(path))
            {
                _logger.LogDebug("Leases file not found: {Path}", path);
                _cache = (true, Array.Empty<LeaseEntry>());
                _lastReadUtc = DateTime.UtcNow;
                _dirty = false;
                return _cache.Value;
            }
            try
            {
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                var entries = new List<LeaseEntry>();
                foreach (var line in lines)
                {
                    var entry = DnsmasqLeasesFileLineParser.ParseLine(line);
                    if (entry != null)
                        entries.Add(entry);
                }
                _cache = (true, entries);
                _lastReadUtc = DateTime.UtcNow;
                _dirty = false;
                return _cache.Value;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read leases file: {Path}", path);
                _cache = (true, null);
                _lastReadUtc = DateTime.UtcNow;
                _dirty = false;
                return _cache.Value;
            }
        }
    }

    public async Task<(bool Available, IReadOnlyList<LeaseEntry>? Entries)> GetOrRefreshAsync(CancellationToken ct = default)
    {
        // Do not synchronously block a component or request thread while the config snapshot is
        // cold. The old constructor-time GetLeasesPath() call did exactly that and could leave
        // the DHCP route waiting indefinitely for a worker needed to produce the snapshot.
        var snapshot = await _configSetCache.GetSnapshotAsync(ct).ConfigureAwait(false);
        var path = snapshot.Config.DhcpLeaseFilePath;
        if (string.IsNullOrEmpty(path))
            return (false, null);

        SetPath(path);
        // Run file I/O on thread pool to avoid blocking
        return await Task.Run(() => GetOrRefresh(path, ct), ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }
}
