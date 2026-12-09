using Certify.Models;
using Certify.Models.Reporting;
using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Microsoft.Extensions.Primitives;

namespace Certify.Server.HubService.Services
{
    /// <summary>
    /// Watches Kestrel HTTPS certificate files referenced in <c>hubservice.json</c> and touches the config file
    /// when a certificate changes so Kestrel reloads it. Serializes reload/disposal so concurrent configuration
    /// reloads can never race with <see cref="FileSystemWatcher"/> callbacks or throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    internal sealed class KestrelCertificateReloadWatcher : IHostedService, IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly string _configPath;
        private readonly string _contentRootPath;
        private readonly IInstanceManagementStateProvider _hubStateProvider;
        private readonly ILogger<KestrelCertificateReloadWatcher> _logger;

        private readonly object _sync = new();
        private readonly List<FileSystemWatcher> _watchers = [];
        private readonly List<Timer> _timers = [];
        private IDisposable? _reloadRegistration;
        private bool _disposed;

        public KestrelCertificateReloadWatcher(
            IConfiguration configuration,
            string configPath,
            string contentRootPath,
            IInstanceManagementStateProvider hubStateProvider,
            ILogger<KestrelCertificateReloadWatcher> logger)
        {
            _configuration = configuration;
            _configPath = configPath;
            _contentRootPath = contentRootPath;
            _hubStateProvider = hubStateProvider;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            RefreshWatchers();

            lock (_sync)
            {
                if (!_disposed)
                {
                    _reloadRegistration = ChangeToken.OnChange(
                        () => _configuration.GetReloadToken(),
                        RefreshWatchers);
                }
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Dispose();
            return Task.CompletedTask;
        }

        internal void RefreshWatchers()
        {
            try
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    DisposeWatchersLocked();

                    if (string.IsNullOrWhiteSpace(_configPath) || !File.Exists(_configPath))
                    {
                        return;
                    }

                    var certificatePaths = _configuration
                        .GetSection("Kestrel:Endpoints")
                        .GetChildren()
                        .Select(endpoint => endpoint.GetSection("Certificate")["Path"])
                        .Concat(_configuration.GetSection("Kestrel:Certificates").GetChildren().Select(certificate => certificate["Path"]))
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Select(path =>
                        {
                            try
                            {
                                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path!), _contentRootPath);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Invalid Kestrel certificate path configured: {CertificatePath}", path);
                                return null;
                            }
                        })
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Distinct(StringComparer.OrdinalIgnoreCase);

                    foreach (var certificatePath in certificatePaths)
                    {
                        ConfigureSingleWatcherLocked(certificatePath!);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to refresh Kestrel HTTPS certificate reload watchers.");
            }
        }

        private void ConfigureSingleWatcherLocked(string certificatePath)
        {
            var directory = Path.GetDirectoryName(certificatePath);
            var fileName = Path.GetFileName(certificatePath);

            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(directory))
            {
                _hubStateProvider.AddOrUpdateSystemStatusItem(new ActionStep(
                    $"kestrel-cert-watch-{certificatePath}",
                    SystemStatusCategories.HUB_API,
                    title: "Kestrel HTTPS Certificate Watch",
                    description: $"Certificate file watcher not configured because path directory does not exist: {certificatePath}",
                    hasError: false,
                    hasWarning: true
                ));

                return;
            }

            var reloadTimer = new Timer(_ =>
            {
                try
                {
                    // attempt to "touch" the hubservice.json file time so Kestrel reloads the config
                    File.SetLastWriteTimeUtc(_configPath, DateTime.UtcNow);
                }
                catch
                {
                    // best effort; configuration reload will occur on the next hubservice.json change
                }
            });

            void ScheduleReload()
            {
                lock (_sync)
                {
                    if (_disposed || !_timers.Contains(reloadTimer))
                    {
                        return;
                    }

                    try
                    {
                        reloadTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                        // watcher set was recycled concurrently
                    }
                }
            }

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(directory, fileName)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                };

                watcher.Changed += (_, _) => ScheduleReload();
                watcher.Created += (_, _) => ScheduleReload();
                watcher.Deleted += (_, _) => ScheduleReload();
                watcher.Renamed += (_, _) => ScheduleReload();
                watcher.Error += (_, e) => _logger.LogWarning(e.GetException(), "FileSystemWatcher error for Kestrel certificate {CertificatePath}", certificatePath);
                watcher.EnableRaisingEvents = true;

                _watchers.Add(watcher);
                _timers.Add(reloadTimer);

                _hubStateProvider.AddOrUpdateSystemStatusItem(new ActionStep(
                    $"kestrel-cert-watch-{certificatePath}",
                    SystemStatusCategories.HUB_API,
                    title: "Kestrel HTTPS Certificate Watch",
                    description: $"Watching Kestrel HTTPS certificate file for reload: {certificatePath}",
                    hasError: false,
                    hasWarning: false
                ));
            }
            catch (Exception ex)
            {
                try { watcher?.Dispose(); } catch { }
                try { reloadTimer.Dispose(); } catch { }

                _logger.LogWarning(ex, "Could not start Kestrel HTTPS certificate file watcher for {CertificatePath}", certificatePath);

                _hubStateProvider.AddOrUpdateSystemStatusItem(new ActionStep(
                    $"kestrel-cert-watch-{certificatePath}",
                    SystemStatusCategories.HUB_API,
                    title: "Kestrel HTTPS Certificate Watch",
                    description: $"Could not watch Kestrel HTTPS certificate file {certificatePath}: {ex.Message}",
                    hasError: false,
                    hasWarning: true
                ));
            }
        }

        private void DisposeWatchersLocked()
        {
            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch
                {
                    // best effort
                }
            }

            _watchers.Clear();

            foreach (var timer in _timers)
            {
                try
                {
                    timer.Dispose();
                }
                catch
                {
                    // best effort
                }
            }

            _timers.Clear();
        }

        public void Dispose()
        {
            IDisposable? reloadRegistration;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                reloadRegistration = _reloadRegistration;
                _reloadRegistration = null;
                DisposeWatchersLocked();
            }

            try
            {
                reloadRegistration?.Dispose();
            }
            catch
            {
                // best effort
            }
        }
    }
}
