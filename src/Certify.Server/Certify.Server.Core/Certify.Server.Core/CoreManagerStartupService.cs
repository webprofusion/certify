using Certify.Management;
using Microsoft.AspNetCore.SignalR;

namespace Certify.Server.Core
{
    /// <summary>
    /// Initializes <see cref="ICertifyManager"/> during host startup so the service reports as starting/running to
    /// Windows SCM and systemd before a slow database startup retry window can hit the OS service start timeout.
    /// Registered as the first hosted service so initialization completes before Kestrel starts accepting requests.
    /// </summary>
    public class CoreManagerStartupService : IHostedService
    {
        private readonly ICertifyManager _certifyManager;
        private readonly IHubContext<Service.StatusHub> _statusHubContext;

        public CoreManagerStartupService(
            ICertifyManager certifyManager,
            IHubContext<Service.StatusHub> statusHubContext)
        {
            _certifyManager = certifyManager;
            _statusHubContext = statusHubContext;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // Wire status reporting before Init so startup diagnostics (e.g. unreachable data store) are reported.
            _certifyManager.SetStatusReporting(new Service.StatusHubReporting(_statusHubContext));

            await _certifyManager.Init();
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
