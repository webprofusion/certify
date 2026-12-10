using Certify.Management;
using Microsoft.AspNetCore.SignalR;

namespace Certify.Server.Core
{
    /// <summary>
    /// Initializes <see cref="ICertifyManager"/> during host startup. On Windows the service reports as running to
    /// the service control manager when the host starts, so a slow database startup retry window is not cut short by
    /// the service start timeout. systemd is only told the service is ready once startup has finished, so the unit
    /// files set TimeoutStartSec to cover it.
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
