using Certify.Client;
using Certify.Datastore.SQLite;
using Certify.Management;
using Certify.Models;
using Certify.Models.Reporting;
using Certify.Server.Hub.Api.Services;
using Certify.Server.Hub.Api.Services.Acme;
using Certify.Server.Hub.Api.Services.Activity;
using Certify.Server.Hub.Api.SignalR;
using Certify.Server.Hub.Api.SignalR.ManagementHub;

namespace Certify.Server.HubService.Services
{
    /// <summary>
    /// Initializes the integrated primary instance (CertifyManager) and hub secondary stores, and connects the primary
    /// instance to the management hub. Registered as the first hosted service, so it completes before the other hosted
    /// services and the web server start. Running as a hosted service rather than before the host starts matters on
    /// Windows: the service reports as running to the service control manager when the host starts, so a slow init
    /// (such as waiting for a database that is still starting after a reboot) is not cut short by the service start timeout.
    /// </summary>
    public class HubCoreStartupService : IHostedService
    {
        private readonly ICertifyManager _certifyManager;
        private readonly IInstanceManagementStateProvider _hubStateProvider;
        private readonly IServiceProvider _serviceProvider;
        private readonly UserInterfaceStatusBroadcaster _statusBroadcaster;
        private readonly ExternalSubscriberNotificationService _externalSubscriberNotificationService;
        private readonly SQLiteConfigurationStore _acmeStore;
        private readonly AcmeServerConfig _acmeServerState;
        private readonly ActivityStore _activityStore;
        private readonly ILogger<HubCoreStartupService> _logger;

        /// <summary>
        /// Creates the startup service with the hub components the primary instance is connected to.
        /// </summary>
        public HubCoreStartupService(
            ICertifyManager certifyManager,
            IInstanceManagementStateProvider hubStateProvider,
            IServiceProvider serviceProvider,
            UserInterfaceStatusBroadcaster statusBroadcaster,
            ExternalSubscriberNotificationService externalSubscriberNotificationService,
            SQLiteConfigurationStore acmeStore,
            AcmeServerConfig acmeServerState,
            ActivityStore activityStore,
            ILogger<HubCoreStartupService> logger)
        {
            _certifyManager = certifyManager;
            _hubStateProvider = hubStateProvider;
            _serviceProvider = serviceProvider;
            _statusBroadcaster = statusBroadcaster;
            _externalSubscriberNotificationService = externalSubscriberNotificationService;
            _acmeStore = acmeStore;
            _acmeServerState = acmeServerState;
            _activityStore = activityStore;
            _logger = logger;
        }

        /// <summary>
        /// Initializes secondary hub stores (non-fatal on transient failure) and the primary instance, then connects
        /// it to the hub. A primary CertifyManager init failure (such as the primary data store staying unreachable)
        /// is thrown, which stops the host from starting so the OS service manager can retry cleanly.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await InitializeSecondaryStoresAsync();

            // setup signalr message forwarding, message received from internal service will be resent to our connected clients via our own SignalR hub
            var statusReporting = new UserInterfaceStatusHubReporting(_statusBroadcaster);

            _certifyManager.EnableManagementHubBackend(isDirectHubBackend: true);

            // wire up status reporting before init, so that diagnostics raised during startup (such as the data store being
            // unreachable) reach connected clients
            _certifyManager.SetStatusReporting(statusReporting);

            // initialize the CertifyManager instance, this includes initial setup of hub assigned instance id
            await _certifyManager.Init();

            // inform the management hub of our assigned backend instance id, so we can tell when we are interacting with the mgmt hub vs a normal instance.
            // Set before the direct client, which sends the activity held during init straight away.
            _hubStateProvider.SetManagementHubInstanceId(_certifyManager.GetManagedInstanceInfo().InstanceId);

            // setup direct management client, this tells the primary backend CertifyManager instance to talk directly to the management hub instead of via SignalR.
            // Resolved only now: creating it reads the instance info, which is not available until init has completed.
            _certifyManager.SetDirectManagementClient(_serviceProvider.GetRequiredService<IManagementServerClient>());
            _certifyManager.SetDirectHubApiProvider(_serviceProvider.GetRequiredService<IDirectHubApiProvider>());

            statusReporting.OnManagedCertificateUpdated += OnManagedCertificateUpdated;
        }

        private async Task InitializeSecondaryStoresAsync()
        {
            try
            {
                await _acmeStore.PerformMaintenance();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ACME config store maintenance failed during startup; continuing.");
                _hubStateProvider.AddOrUpdateSystemStatusItem(new ActionStep(
                    "hub-acme-store-maintenance",
                    SystemStatusCategories.HUB_API,
                    title: "ACME Config Store Maintenance",
                    description: $"Maintenance failed during startup: {ex.Message}",
                    hasError: false,
                    hasWarning: true));
            }

            try
            {
                await _acmeServerState.MigrateSavedState();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ACME saved state migration failed during startup; continuing.");
                _hubStateProvider.AddOrUpdateSystemStatusItem(new ActionStep(
                    "hub-acme-state-migration",
                    SystemStatusCategories.HUB_API,
                    title: "ACME State Migration",
                    description: $"Saved ACME state migration failed during startup: {ex.Message}",
                    hasError: false,
                    hasWarning: true));
            }

            try
            {
                await _activityStore.InitAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hub activity store initialization failed during startup; activity history will retry on demand.");
                _hubStateProvider.AddOrUpdateSystemStatusItem(new ActionStep(
                    "hub-activity-store-init",
                    SystemStatusCategories.HUB_API,
                    title: "Hub Activity History Store",
                    description: $"Activity database could not be initialized at startup: {ex.Message}",
                    hasError: false,
                    hasWarning: true));
            }
        }

        /// <summary>
        /// Nothing to stop, the primary instance is shut down with the host.
        /// </summary>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private void OnManagedCertificateUpdated(ManagedCertificate item)
        {
            if (item.InstanceId == null)
            {
                return;
            }

            var previousManagedCertificate = _hubStateProvider.GetManagedInstanceItems().TryGetValue(item.InstanceId, out var instanceItems)
                ? instanceItems.Items?.FirstOrDefault(i => string.Equals(i.Id, item.Id, StringComparison.OrdinalIgnoreCase))
                : null;

            _hubStateProvider.UpdateCachedManagedInstanceItem(item.InstanceId, item);

            if (_externalSubscriberNotificationService.HasManagedCertificateVersionChanged(previousManagedCertificate, item))
            {
                _ = _externalSubscriberNotificationService.NotifyExternalSubscribersOfManagedItemUpdateAsync(item);
            }
        }
    }
}
