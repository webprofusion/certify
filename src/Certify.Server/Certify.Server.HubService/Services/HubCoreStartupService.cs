using Certify.Client;
using Certify.Management;
using Certify.Models;
using Certify.Server.Hub.Api.Services;
using Certify.Server.Hub.Api.SignalR;
using Certify.Server.Hub.Api.SignalR.ManagementHub;

namespace Certify.Server.HubService.Services
{
    /// <summary>
    /// Initializes the integrated primary instance (CertifyManager) and connects it to the management hub.
    /// Registered as the first hosted service, so it completes before the other hosted services and the web server start.
    /// Running as a hosted service rather than before the host starts matters on Windows: the service reports as running
    /// to the service control manager when the host starts, so a slow init (such as waiting for a database that is still
    /// starting after a reboot) is not cut short by the service start timeout.
    /// </summary>
    public class HubCoreStartupService : IHostedService
    {
        private readonly ICertifyManager _certifyManager;
        private readonly IInstanceManagementStateProvider _hubStateProvider;
        private readonly IServiceProvider _serviceProvider;
        private readonly UserInterfaceStatusBroadcaster _statusBroadcaster;
        private readonly ExternalSubscriberNotificationService _externalSubscriberNotificationService;

        /// <summary>
        /// Creates the startup service with the hub components the primary instance is connected to.
        /// </summary>
        public HubCoreStartupService(
            ICertifyManager certifyManager,
            IInstanceManagementStateProvider hubStateProvider,
            IServiceProvider serviceProvider,
            UserInterfaceStatusBroadcaster statusBroadcaster,
            ExternalSubscriberNotificationService externalSubscriberNotificationService)
        {
            _certifyManager = certifyManager;
            _hubStateProvider = hubStateProvider;
            _serviceProvider = serviceProvider;
            _statusBroadcaster = statusBroadcaster;
            _externalSubscriberNotificationService = externalSubscriberNotificationService;
        }

        /// <summary>
        /// Initializes the primary instance and connects it to the hub. An init failure (such as the data store staying
        /// unreachable) is thrown, which stops the host from starting.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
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

            statusReporting.OnManagedCertificateUpdated += OnManagedCertificateUpdated;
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
