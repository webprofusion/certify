using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Microsoft.AspNetCore.SignalR;

namespace Certify.Server.Hub.Api.Services
{
    /// <summary>
    /// Background worker to monitor connected instances, evict stale state, and run periodic activity maintenance.
    /// </summary>
    public class ManagementWorker : BackgroundService
    {
        private readonly ILogger<ManagementWorker> _logger;
        private readonly IHubContext<InstanceManagementHub> _hubContext;
        private readonly IInstanceManagementStateProvider _stateProvider;

        private readonly ManagementAPI _mgmtAPI;
        private readonly Activity.ActivityRecorder? _activityRecorder;
        private readonly Activity.HubActivityService? _activityService;

        private const int StaleInstanceCacheExpiryMinutes = 30;

        /// <summary>
        /// The least time between full refreshes of an instance's items, as a busy instance changes items continuously
        /// </summary>
        private static readonly TimeSpan ManagedItemsMinRefreshInterval = TimeSpan.FromMinutes(2);

        private static readonly TimeSpan UpdateFrequency = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan PendingCommandMaxAge = TimeSpan.FromMinutes(15);
        private const string ServiceName = "[Management Worker]";

        private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(6);

        /// <summary>
        /// How long to leave activity maintenance which failed before trying it again, so a store which stays
        /// unavailable is not retried (and logged) on every pass
        /// </summary>
        private static readonly TimeSpan MaintenanceRetryInterval = TimeSpan.FromMinutes(5);

        private readonly HashSet<string> _unresponsiveInstances = new(StringComparer.OrdinalIgnoreCase);
        private DateTimeOffset _lastSnapshot = DateTimeOffset.MinValue;
        private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

        /// <summary>
        /// Create a new instance of the management worker
        /// </summary>
        /// <param name="logger"></param>
        /// <param name="hubContext"></param>
        /// <param name="stateProvider"></param>
        /// <param name="mgmtAPI"></param>
        /// <param name="activityRecorder">optional, records instances which stop and resume responding</param>
        /// <param name="activityService">optional, records status snapshots and removes expired activity history</param>
        public ManagementWorker(ILogger<ManagementWorker> logger, IHubContext<InstanceManagementHub> hubContext, IInstanceManagementStateProvider stateProvider, ManagementAPI mgmtAPI,
            Activity.ActivityRecorder? activityRecorder = null, Activity.HubActivityService? activityService = null)
        {
            _logger = logger;
            _hubContext = hubContext;
            _stateProvider = stateProvider;
            _mgmtAPI = mgmtAPI;
            _activityRecorder = activityRecorder;
            _activityService = activityService;
        }

        /// <summary>
        /// Record instances which have stopped (or resumed) sending their regular heartbeat while connected
        /// </summary>
        internal async Task CheckInstanceResponsiveness(IEnumerable<Certify.Models.Hub.ManagedInstanceInfo> connectedInstances, DateTimeOffset now)
        {
            if (_activityRecorder == null)
            {
                return;
            }

            var connectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var instance in connectedInstances)
            {
                if (string.IsNullOrWhiteSpace(instance.InstanceId) || !connectedIds.Add(instance.InstanceId))
                {
                    continue;
                }

                var isStale = now - instance.DateLastReported > Activity.HubActivityService.UnresponsiveAfter;

                if (isStale && _unresponsiveInstances.Add(instance.InstanceId))
                {
                    await _activityRecorder.InstanceResponsivenessChangedAsync(instance.InstanceId, isResponsive: false, instance.DateLastReported);
                }
                else if (!isStale && _unresponsiveInstances.Remove(instance.InstanceId))
                {
                    await _activityRecorder.InstanceResponsivenessChangedAsync(instance.InstanceId, isResponsive: true, instance.DateLastReported);
                }
            }

            // an instance which disconnected is recorded as disconnected, not as having recovered
            _unresponsiveInstances.RemoveWhere(id => !connectedIds.Contains(id));
        }

        private async Task PerformActivityMaintenance(DateTimeOffset now)
        {
            if (_activityService == null)
            {
                return;
            }

            if (now - _lastSnapshot > SnapshotInterval)
            {
                try
                {
                    await _activityService.RecordStatusSnapshotsAsync();
                    _lastSnapshot = now;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{svc} activity status snapshot failed", ServiceName);
                    _lastSnapshot = now - SnapshotInterval + MaintenanceRetryInterval;
                }
            }

            if (now - _lastPurge > PurgeInterval)
            {
                try
                {
                    await _activityService.PurgeExpiredHistoryAsync();
                    _lastPurge = now;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{svc} activity history purge failed", ServiceName);
                    _lastPurge = now - PurgeInterval + MaintenanceRetryInterval;
                }
            }
        }

        /// <inheritdoc/>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("{svc} running.", ServiceName);

            using var timer = new PeriodicTimer(UpdateFrequency);

            try
            {
                // Run once immediately at startup, matching the previous Timer(dueTime: Zero) behavior.
                await RunBatchAsync(stoppingToken);

                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await RunBatchAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // expected on shutdown
            }

            _logger.LogInformation("{svc} is stopping.", ServiceName);
        }

        /// <summary>
        /// Perform one monitoring pass across connected instances and maintenance tasks.
        /// </summary>
        internal async Task RunBatchAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                _stateProvider.SweepExpiredPendingCommands(PendingCommandMaxAge);

                var instances = _stateProvider.GetConnectedInstances();
                _logger.LogDebug("{svc} connected instances: {count}", ServiceName, instances.Count);

                var staleCutoff = DateTimeOffset.UtcNow.AddMinutes(-StaleInstanceCacheExpiryMinutes);
                var staleInstances = _stateProvider.GetInstancesNotSeenSince(staleCutoff).ToList();

                foreach (var staleInstance in staleInstances)
                {
                    _stateProvider.RemoveManagedInstanceRuntimeState(staleInstance.InstanceId);
                }

                if (staleInstances.Count > 0)
                {
                    _logger.LogInformation(
                        "{svc} evicted cached managed items for {count} instance(s) not seen since {cutoff}.",
                        ServiceName,
                        staleInstances.Count,
                        staleCutoff);
                }

                var staleInstanceIds = staleInstances
                    .Select(i => i.InstanceId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                List<string> instancesToRefresh = [];

                foreach (var instance in instances)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(instance.InstanceId) || staleInstanceIds.Contains(instance.InstanceId))
                    {
                        continue;
                    }

                    // Refresh status summary for each instance. A summary showing the instance's items have changed
                    // since the previous one marks its cached items as due a full refresh.
                    _ = RefreshManagedCertificateSummarySafe(instance.InstanceId);

                    if (_stateProvider.TakeItemRefreshIfDue(instance.InstanceId, ManagedItemsMinRefreshInterval))
                    {
                        instancesToRefresh.Add(instance.InstanceId);
                    }
                }

                foreach (var instanceId in instancesToRefresh)
                {
                    _logger.LogInformation("{svc} Instance {instanceId} has updated items, scheduling full refresh of managed items", ServiceName, instanceId);

                    _ = RefreshInstanceManagedItems(instanceId);
                }

                var now = DateTimeOffset.UtcNow;

                await CheckInstanceResponsiveness(instances, now);
                await PerformActivityMaintenance(now);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // expected on shutdown
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{svc} background worker error", ServiceName);
            }
        }

        private async Task RefreshManagedCertificateSummarySafe(string instanceId)
        {
            try
            {
                await _mgmtAPI.RefreshManagedCertificateSummary(instanceId, null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{svc} Instance {instanceId} status summary refresh failed.", ServiceName, instanceId);
            }
        }

        private async Task RefreshInstanceManagedItems(string instanceId)
        {
            try
            {
                if (await _mgmtAPI.RefreshInstanceManagedItems(instanceId, null))
                {
                    return;
                }

                _logger.LogWarning("{svc} Instance {instanceId} did not send its managed items, the refresh will be tried again", ServiceName, instanceId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{svc} Instance {instanceId} managed items refresh failed, the refresh will be tried again", ServiceName, instanceId);
            }

            _stateProvider.MarkItemRefreshDue(instanceId);
        }
    }
}
