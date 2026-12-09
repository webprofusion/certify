using System.Collections.Concurrent;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Models.Reporting;

namespace Certify.Server.Hub.Api.SignalR.ManagementHub
{
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
    public interface IInstanceManagementStateProvider
    {
        void SetManagementHubInstanceId(string instanceId);
        string GetManagementHubInstanceId();
        void UpdateInstanceConnectionInfo(string connectionId, ManagedInstanceInfo instanceInfo);
        void UpdateInstanceStatusSummary(string instanceId, StatusSummary summary);

        /// <summary>
        /// Note that an instance's cached item list may be missing changes and should be fetched again in full
        /// </summary>
        void MarkItemRefreshDue(string instanceId);

        /// <summary>
        /// True, and no longer due, if the instance's item list is due a full refresh and one was not taken within the
        /// given interval
        /// </summary>
        bool TakeItemRefreshIfDue(string instanceId, TimeSpan minInterval);

        string GetConnectionIdForInstance(string instanceId);
        string? GetInstanceIdForConnection(string connectionId);
        List<ManagedInstanceInfo> GetConnectedInstances();
        void AddAwaitedCommandRequest(InstanceCommandRequest command);

        /// <summary>
        /// Remove an awaited command so we don't keep waiting on the result
        /// </summary>
        /// <param name="commandId"></param>
        void RemoveAwaitedCommandRequest(Guid commandId);
        InstanceCommandRequest? GetAwaitedCommandRequest(Guid commandId);
        void AddAwaitedCommandResult(InstanceCommandResult result);

        /// <summary>
        /// Wait for a command result to be available
        /// </summary>
        /// <param name="cmd"></param>
        /// <param name="timeout">how long to wait for the result, 5 seconds if not given</param>
        /// <returns></returns>
        Task<InstanceCommandResult?> ConsumeAwaitedCommandResult(InstanceCommandRequest cmd, TimeSpan? timeout = null);

        /// <summary>
        /// Wait for a command result to be available with cancellation support
        /// </summary>
        Task<InstanceCommandResult?> ConsumeAwaitedCommandResult(InstanceCommandRequest cmd, TimeSpan? timeout, CancellationToken cancellationToken)
            => ConsumeAwaitedCommandResult(cmd, timeout);

        /// <summary>
        /// Remove pending command requests older than <paramref name="maxAge"/> so unanswered fire-and-forget commands cannot accumulate
        /// </summary>
        void SweepExpiredPendingCommands(TimeSpan maxAge) { }
        /// <summary>
        /// Replace an instance's cached items with a full list. Given the <see cref="GetItemChangeSequence"/> from when the
        /// list was requested, single item changes cached since are kept in place of the listed copies.
        /// </summary>
        void UpdateInstanceItemInfo(string instanceId, List<ManagedCertificate> items, long? changeSequence = null);

        /// <summary>
        /// The count of single item changes made so far, to give <see cref="UpdateInstanceItemInfo"/> with a list requested now
        /// </summary>
        long GetItemChangeSequence();

        ConcurrentDictionary<string, ManagedInstanceItems> GetManagedInstanceItems(string? instanceId = null);
        void UpdateCachedManagedInstanceItem(string instanceId, ManagedCertificate managedCertificate);
        void DeleteCachedManagedInstanceItem(string instanceId, string managedCertificateId);
        void RemoveManagedInstanceRuntimeState(string instanceId);
        bool HasItemsForManagedInstance(string instanceId);

        /// <summary>
        /// Record the CAs an instance reported, so its items can name their CA, including custom CAs the hub does not have
        /// </summary>
        void UpdateInstanceCertificateAuthorities(string instanceId, IEnumerable<CertificateAuthority> certificateAuthorities);

        /// <summary>
        /// CA titles keyed by CA id, as last reported by the instance, or null if it has not reported them
        /// </summary>
        IReadOnlyDictionary<string, string>? GetInstanceCertificateAuthorityTitles(string instanceId);

        bool HasStatusSummaryForManagedInstance(string instanceId);
        ConcurrentDictionary<string, StatusSummary> GetManagedInstanceStatusSummaries();
        StatusSummary? GetManagedInstanceStatusSummary(string instanceId);
        void UpdateInstanceConnectionStatus(string instanceId, string status);
        void UpdateConnectionStatus(string connectionId, string status);

        IEnumerable<ManagedInstanceInfo> GetInstancesNotSeenSince(DateTimeOffset cutoff);

        void AddOrUpdateSystemStatusItem(ActionStep status);
        List<ActionStep> GetSystemStatusItems();
    }
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member

    /// <summary>
    /// Track state across pool of instance connections to the management hub
    /// </summary>
    public class InstanceManagementStateProvider : IInstanceManagementStateProvider
    {
        private sealed class PendingCommand
        {
            public PendingCommand(InstanceCommandRequest request)
            {
                Request = request;
                CreatedAt = DateTimeOffset.UtcNow;
                Completion = new TaskCompletionSource<InstanceCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public InstanceCommandRequest Request { get; }
            public DateTimeOffset CreatedAt { get; }
            public TaskCompletionSource<InstanceCommandResult> Completion { get; }
        }

        private ConcurrentDictionary<string, ManagedInstanceInfo> _instanceConnections = [];
        private ConcurrentDictionary<Guid, PendingCommand> _pendingCommands = [];

        private ConcurrentDictionary<string, ManagedInstanceItems> _managedInstanceItems = [];
        private readonly object _managedInstanceItemsChangeLock = new();

        /// <summary>
        /// Counts single item changes to the cached items. Guarded by <see cref="_managedInstanceItemsChangeLock"/>.
        /// </summary>
        private long _itemChangeSequence;

        /// <summary>
        /// The latest single item change to each item not yet known to be in a full list, by instance and item id: when it
        /// was made, and the item or null once removed. Guarded by <see cref="_managedInstanceItemsChangeLock"/>.
        /// </summary>
        private readonly Dictionary<string, Dictionary<string, (long Sequence, ManagedCertificate? Item)>> _itemChanges = [];

        private ConcurrentDictionary<string, StatusSummary> _managedInstanceStatusSummary = [];
        private ConcurrentDictionary<string, bool> _itemRefreshesDue = [];
        private ConcurrentDictionary<string, DateTimeOffset> _itemRefreshesTaken = [];
        private ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _instanceCertificateAuthorityTitles = new(StringComparer.OrdinalIgnoreCase);

        private ConcurrentDictionary<string, ActionStep> _systemStatusItems = new(StringComparer.OrdinalIgnoreCase);

        private ILogger<InstanceManagementStateProvider> _logger;
        private string _mgmtHubInstanceId = string.Empty;

        /// <summary>
        /// Create a new instance of the state provider
        /// </summary>
        /// <param name="logger"></param>
        public InstanceManagementStateProvider(ILogger<InstanceManagementStateProvider> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Set the instance ID of the management hub
        /// </summary>
        /// <param name="instanceId"></param>
        public void SetManagementHubInstanceId(string instanceId)
        {
            _mgmtHubInstanceId = instanceId;
        }

        /// <summary>
        /// Get the instance ID of the management hub
        /// </summary>
        /// <returns></returns>
        public string GetManagementHubInstanceId()
        {
            return _mgmtHubInstanceId;
        }

        /// <summary>
        /// Get a list of all connected instances. Disconnected instances stay tracked until they reconnect so their cached state can still expire, but are not included.
        /// </summary>
        /// <returns></returns>
        public List<ManagedInstanceInfo> GetConnectedInstances()
        {
            return _instanceConnections.Values.Where(i => i.ConnectionStatus != ConnectionStatus.Disconnected).ToList();
        }

        /// <summary>
        /// Track the instance info associated with a hub connection
        /// </summary>
        /// <param name="connectionId"></param>
        /// <param name="instanceInfo"></param>
        public void UpdateInstanceConnectionInfo(string connectionId, ManagedInstanceInfo instanceInfo)
        {
            var existingOther = _instanceConnections.FirstOrDefault(a => a.Value.InstanceId == instanceInfo.InstanceId && a.Key != connectionId);

            if (existingOther.Value != null)
            {
                _logger.LogWarning("[InstanceManagementStateProvider] Connection ID for instance {instance} changed to {connection}", instanceInfo.Title, connectionId);
                _instanceConnections.Remove(existingOther.Key, out _);
            }

            _instanceConnections.AddOrUpdate(connectionId, instanceInfo, (i, oldValue) =>
            {
                // connection ids are not reused, so a late update from a dropped connection must not mark it connected again
                instanceInfo.ConnectionStatus = oldValue.ConnectionStatus == ConnectionStatus.Disconnected ? ConnectionStatus.Disconnected : ConnectionStatus.Connected;
                return instanceInfo;
            });
        }

        /// <summary>
        /// Update the status summary for a given instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="summary"></param>
        public void UpdateInstanceStatusSummary(string instanceId, StatusSummary summary)
        {
            if (summary == null)
            {
                // we don't store null summary updates, keep latest if any
                return;
            }

            var previousSummary = _managedInstanceStatusSummary.TryGetValue(instanceId, out var existing) ? existing : null;

            _managedInstanceStatusSummary.AddOrUpdate(instanceId, summary, (i, oldValue) => summary);

            // the instance counts its item changes. The per item notifications it sends can be lost, for example while
            // it is reconnecting, and some changes are not notified at all, so a change in the count means the cached
            // list may be out of date. A restarted instance counts from zero again, which also differs.
            if (previousSummary != null && previousSummary.LastUpdateId != summary.LastUpdateId)
            {
                _logger.LogDebug("Instance {instanceId} LastUpdateId changed from {oldId} to {newId}, its managed items are due a full refresh.",
                    instanceId, previousSummary.LastUpdateId, summary.LastUpdateId);

                MarkItemRefreshDue(instanceId);
            }

            // Cleanup any mismatched entries where the key doesn't match the summary's InstanceId, these can appear if instance id was temporary while verifying connection
            var keysToRemove = _managedInstanceStatusSummary
                .Where(kvp => kvp.Key != kvp.Value.InstanceId)
                .Select(kvp => kvp.Key)
                .ToList();

            if (keysToRemove.Count > 0)
            {
                _logger.LogInformation("Cleaning up {count} mismatched managed instance status summary entries.", keysToRemove.Count);
            }

            foreach (var key in keysToRemove)
            {
                _managedInstanceStatusSummary.TryRemove(key, out _);
            }
        }

        /// <summary>
        /// Note that an instance's cached item list may be missing changes and should be fetched again in full
        /// </summary>
        /// <param name="instanceId"></param>
        public void MarkItemRefreshDue(string instanceId)
        {
            _itemRefreshesDue[instanceId] = true;
        }

        /// <summary>
        /// True, and no longer due, if the instance's item list is due a full refresh and one was not taken within the
        /// given interval. The interval limits how often a busy instance with many items is asked for its whole list,
        /// and how often an instance which did not respond is asked again.
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="minInterval"></param>
        /// <returns></returns>
        public bool TakeItemRefreshIfDue(string instanceId, TimeSpan minInterval)
        {
            if (!_itemRefreshesDue.ContainsKey(instanceId))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;

            if (_itemRefreshesTaken.TryGetValue(instanceId, out var taken) && taken > now - minInterval)
            {
                return false;
            }

            if (!_itemRefreshesDue.TryRemove(instanceId, out _))
            {
                return false;
            }

            _itemRefreshesTaken[instanceId] = now;

            return true;
        }

        /// <summary>
        /// Get the current connection ID we haev associated with the given instance id
        /// </summary>
        /// <param name="instanceId"></param>
        /// <returns></returns>
        public string GetConnectionIdForInstance(string instanceId)
        {
            // TODO: of instances use the same instanceid accidentally they will clobber each other
            var info = _instanceConnections.FirstOrDefault(k => k.Value.InstanceId == instanceId && k.Value.ConnectionStatus != ConnectionStatus.Disconnected);

            return info.Key;
        }

        /// <summary>
        /// Get the instance ID associated with a given connection ID
        /// </summary>
        /// <param name="connectionId"></param>
        /// <returns></returns>
        public string? GetInstanceIdForConnection(string connectionId)
        {
            if (connectionId == _mgmtHubInstanceId)
            {
                // directly connected instance
                return _mgmtHubInstanceId;
            }

            _instanceConnections.TryGetValue(connectionId, out var managedInstanceInfo);

            if (managedInstanceInfo != null)
            {
                return managedInstanceInfo.InstanceId;
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// Track command requests we are waiting on responses for.
        /// </summary>
        /// <param name="command"></param>
        public void AddAwaitedCommandRequest(InstanceCommandRequest command)
        {
            _logger.LogDebug("[AddAwaitedCommandRequest] Issued command {commandId} {cmdType}.", command.CommandId, command.CommandType);

            _pendingCommands[command.CommandId] = new PendingCommand(command);
        }

        /// <summary>
        /// Get command request we are waiting on a response for
        /// </summary>
        /// <param name="commandId"></param>
        /// <returns></returns>
        public InstanceCommandRequest? GetAwaitedCommandRequest(Guid commandId)
        {
            return _pendingCommands.TryGetValue(commandId, out var pending) ? pending.Request : null;
        }

        /// <summary>
        /// Add a command result we are waiting for. Unsolicited or late results for commands no longer awaited are ignored.
        /// </summary>
        /// <param name="result"></param>
        public void AddAwaitedCommandResult(InstanceCommandResult result)
        {
            if (_pendingCommands.TryGetValue(result.CommandId, out var pending))
            {
                _logger.LogDebug("[AddAwaitedCommandResult] {commandId} {cmdType}.", result.CommandId, result.CommandType);
                pending.Completion.TrySetResult(result);
            }
            else
            {
                _logger.LogDebug("[AddAwaitedCommandResult] Ignored late or unawaited result {commandId} {cmdType}.", result.CommandId, result.CommandType);
            }
        }

        /// <summary>
        /// Wait for a command result to be available
        /// </summary>
        /// <param name="cmd"></param>
        /// <param name="timeout">how long to wait for the result, 5 seconds if not given</param>
        /// <returns></returns>
        public Task<InstanceCommandResult?> ConsumeAwaitedCommandResult(InstanceCommandRequest cmd, TimeSpan? timeout = null)
            => ConsumeAwaitedCommandResult(cmd, timeout, CancellationToken.None);

        /// <summary>
        /// Wait for a command result to be available with cancellation support
        /// </summary>
        public async Task<InstanceCommandResult?> ConsumeAwaitedCommandResult(InstanceCommandRequest cmd, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            _logger.LogDebug("[ConsumeAwaitedCommandResult] Waiting for command result {commandId}..", cmd.CommandId);

            if (!_pendingCommands.TryGetValue(cmd.CommandId, out var pending))
            {
                return null;
            }

            try
            {
                var waitTimeout = timeout ?? TimeSpan.FromSeconds(5);
                var cmdResult = await pending.Completion.Task.WaitAsync(waitTimeout, cancellationToken);
                _logger.LogDebug("[ConsumeAwaitedCommandResult] Received and consumed command result {commandId} {cmdType}..", cmd.CommandId, cmd.CommandType);
                return cmdResult;
            }
            catch (TimeoutException)
            {
                _logger.LogDebug("[ConsumeAwaitedCommandResult] Gave up waiting for command result {commandId} {cmdType}..", cmd.CommandId, cmd.CommandType);
                return null;
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("[ConsumeAwaitedCommandResult] Cancelled waiting for command result {commandId} {cmdType}..", cmd.CommandId, cmd.CommandType);
                return null;
            }
            finally
            {
                RemoveAwaitedCommandRequest(cmd.CommandId);
            }
        }

        /// <summary>
        /// Remove a command request we have received a response for
        /// </summary>
        /// <param name="commandId"></param>
        public void RemoveAwaitedCommandRequest(Guid commandId)
        {
            if (_pendingCommands.TryRemove(commandId, out var pending))
            {
                pending.Completion.TrySetCanceled();
                _logger.LogDebug("[RemoveAwaitedCommandRequest] Removed awaited command request {commandId} {cmdType}..", pending.Request.CommandId, pending.Request.CommandType);
            }
        }

        /// <summary>
        /// Remove pending command requests older than <paramref name="maxAge"/> so unanswered commands do not accumulate.
        /// </summary>
        public void SweepExpiredPendingCommands(TimeSpan maxAge)
        {
            var cutoff = DateTimeOffset.UtcNow - maxAge;
            foreach (var kvp in _pendingCommands)
            {
                if (kvp.Value.CreatedAt <= cutoff)
                {
                    if (_pendingCommands.TryRemove(kvp.Key, out var removed))
                    {
                        removed.Completion.TrySetCanceled();
                    }
                }
            }
        }

        /// <summary>
        /// Update the managed certificate items for a given instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="items"></param>
        /// <param name="changeSequence">
        /// The <see cref="GetItemChangeSequence"/> when the list was requested, if known. The instance may report a change
        /// to an item while it puts the list together, so a list which arrives after that report would otherwise put the
        /// older copy back. Single item changes made since are kept in place of the listed copies.
        /// </param>
        public void UpdateInstanceItemInfo(string instanceId, List<ManagedCertificate> items, long? changeSequence = null)
        {
            lock (_managedInstanceItemsChangeLock)
            {
                if (changeSequence != null && _itemChanges.TryGetValue(instanceId, out var changes))
                {
                    foreach (var change in changes.ToList())
                    {
                        if (change.Value.Sequence > changeSequence)
                        {
                            items = WithItemChange(items, change.Key, change.Value.Item);
                        }
                        else
                        {
                            // made before the list was requested, so the list includes it
                            changes.Remove(change.Key);
                        }
                    }
                }

                var info = new ManagedInstanceItems { InstanceId = instanceId, Items = items, LastRefreshed = DateTimeOffset.UtcNow };
                _managedInstanceItems.AddOrUpdate(instanceId, info, (k, old) => info);
            }
        }

        /// <summary>
        /// The count of single item changes made so far, to give <see cref="UpdateInstanceItemInfo"/> with a list requested now
        /// </summary>
        public long GetItemChangeSequence()
        {
            lock (_managedInstanceItemsChangeLock)
            {
                return _itemChangeSequence;
            }
        }

        /// <summary>
        /// Get the current managed certificate items for a given instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <returns></returns>
        public ConcurrentDictionary<string, ManagedInstanceItems> GetManagedInstanceItems(string? instanceId = null)
        {
            return _managedInstanceItems;
        }

        /// <summary>
        /// Get the current status summaries for all managed instances
        /// </summary>
        /// <returns></returns>
        public ConcurrentDictionary<string, StatusSummary> GetManagedInstanceStatusSummaries()
        {
            return _managedInstanceStatusSummary;
        }

        /// <summary>
        /// Retrieves the status summary of a managed instance based on its identifier.
        /// </summary>
        /// <param name="instanceId">The identifier used to locate the specific managed instance's status summary.</param>
        /// <returns>Returns the status summary associated with the specified managed instance, or null if not found.</returns>
        public StatusSummary? GetManagedInstanceStatusSummary(string instanceId)
        {
            return _managedInstanceStatusSummary.FirstOrDefault(s => s.Key == instanceId).Value;
        }

        /// <summary>
        /// Update a cached managed certificate item for a given instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="managedCertificate"></param>
        public void UpdateCachedManagedInstanceItem(string instanceId, ManagedCertificate managedCertificate)
        {
            ApplyCachedItemChange(instanceId, managedCertificate.Id, managedCertificate);
        }

        private const int MaxTrackedItemChangesPerInstance = 1000;

        /// <summary>
        /// Change one item of an instance's cached item list, by replacing the list with a changed copy. Requests read the
        /// list while item notifications change it, so a list is never changed once it is cached and a reader carries on
        /// with the copy it already has. Changes are made one at a time so none of them is lost, and recorded so that a
        /// full list fetched meanwhile does not undo them.
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="itemId"></param>
        /// <param name="item">the item's new copy, or null to remove it</param>
        private void ApplyCachedItemChange(string instanceId, string itemId, ManagedCertificate? item)
        {
            lock (_managedInstanceItemsChangeLock)
            {
                _itemChangeSequence++;

                if (!_itemChanges.TryGetValue(instanceId, out var changes))
                {
                    changes = [];
                    _itemChanges[instanceId] = changes;
                }

                changes[itemId] = (_itemChangeSequence, item);

                // Bound per-instance change tracking so instances that only send single-item updates (e.g. transient
                // Managed ACME items) cannot accumulate historical entries indefinitely between full refreshes.
                if (changes.Count > MaxTrackedItemChangesPerInstance)
                {
                    var excess = changes.Count - MaxTrackedItemChangesPerInstance;
                    foreach (var oldestKey in changes.OrderBy(c => c.Value.Sequence).Take(excess).Select(c => c.Key).ToList())
                    {
                        changes.Remove(oldestKey);
                    }
                }

                if (_managedInstanceItems.TryGetValue(instanceId, out var instance) && instance.Items != null)
                {
                    instance.Items = WithItemChange(instance.Items, itemId, item);
                }
            }
        }

        /// <summary>
        /// A copy of the list with the item replaced at the same position, added if new, or removed if null
        /// </summary>
        private static List<ManagedCertificate> WithItemChange(List<ManagedCertificate> items, string itemId, ManagedCertificate? item)
        {
            if (item == null)
            {
                return items.Where(i => i.Id != itemId).ToList();
            }

            var updated = new List<ManagedCertificate>(items);

            var idx = updated.FindIndex(i => i.Id == itemId);
            if (idx > -1)
            {
                updated[idx] = item;
            }
            else
            {
                updated.Add(item);
            }

            return updated;
        }

        /// <summary>
        /// Check if we have any items cached for a given managed instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <returns></returns>
        public bool HasItemsForManagedInstance(string instanceId)
        {
            return _managedInstanceItems.ContainsKey(instanceId);
        }

        /// <summary>
        /// Check if we have a status summary for a given managed instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <returns></returns>
        public bool HasStatusSummaryForManagedInstance(string instanceId)
        {
            return _managedInstanceStatusSummary.ContainsKey(instanceId);
        }

        /// <summary>
        /// Remove a cached managed certificate item for a given instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="managedCertificateId"></param>
        public void DeleteCachedManagedInstanceItem(string instanceId, string managedCertificateId)
        {
            ApplyCachedItemChange(instanceId, managedCertificateId, null);
        }

        /// <summary>
        /// Remove cached runtime state for a managed instance.
        /// </summary>
        /// <param name="instanceId"></param>
        public void RemoveManagedInstanceRuntimeState(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                return;
            }

            var removedItems = _managedInstanceItems.TryRemove(instanceId, out var managedItems);
            var removedSummary = _managedInstanceStatusSummary.TryRemove(instanceId, out _);
            _itemRefreshesDue.TryRemove(instanceId, out _);
            _itemRefreshesTaken.TryRemove(instanceId, out _);
            _instanceCertificateAuthorityTitles.TryRemove(instanceId, out _);

            lock (_managedInstanceItemsChangeLock)
            {
                _itemChanges.Remove(instanceId);
            }

            // Evict disconnected connection entries for this stale instance so decommissioned instances do not
            // remain tracked and re-trigger eviction every worker tick, while leaving active connections intact.
            var disconnectedKeys = _instanceConnections
                .Where(kvp => string.Equals(kvp.Value.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)
                    && kvp.Value.ConnectionStatus == ConnectionStatus.Disconnected)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in disconnectedKeys)
            {
                _instanceConnections.TryRemove(key, out _);
            }

            if (removedItems || removedSummary || disconnectedKeys.Count > 0)
            {
                _logger.LogInformation(
                    "Removed cached runtime state for managed instance {instanceId}. RemovedItems: {removedItems}. RemovedItemCount: {itemCount}. RemovedSummary: {removedSummary}.",
                    instanceId,
                    removedItems,
                    managedItems?.Items?.Count ?? 0,
                    removedSummary);
            }
        }

        /// <summary>
        /// Record the CAs an instance reported, so its items can name their CA
        /// </summary>
        public void UpdateInstanceCertificateAuthorities(string instanceId, IEnumerable<CertificateAuthority> certificateAuthorities)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                return;
            }

            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ca in certificateAuthorities)
            {
                if (!string.IsNullOrEmpty(ca.Id) && !string.IsNullOrEmpty(ca.Title))
                {
                    titles[ca.Id] = ca.Title;
                }
            }

            _instanceCertificateAuthorityTitles[instanceId] = titles;
        }

        /// <summary>
        /// CA titles keyed by CA id, as last reported by the instance, or null if it has not reported them
        /// </summary>
        public IReadOnlyDictionary<string, string>? GetInstanceCertificateAuthorityTitles(string instanceId)
        {
            return _instanceCertificateAuthorityTitles.TryGetValue(instanceId, out var titles) ? titles : null;
        }

        /// <summary>
        /// Get tracked instances that have not reported since the specified cutoff.
        /// </summary>
        /// <param name="cutoff"></param>
        /// <returns></returns>
        public IEnumerable<ManagedInstanceInfo> GetInstancesNotSeenSince(DateTimeOffset cutoff)
        {
            return _instanceConnections.Values
                .Where(i => !string.IsNullOrWhiteSpace(i.InstanceId) && i.DateLastReported != default && i.DateLastReported <= cutoff)
                .GroupBy(i => i.InstanceId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(i => i.DateLastReported).First());
        }

        /// <summary>  
        /// Update the connection status for a given instance.  
        /// </summary>  
        /// <param name="instanceId">The ID of the instance.</param>  
        /// <param name="status">The new connection status.</param>  
        public void UpdateInstanceConnectionStatus(string instanceId, string status)
        {
            var info = _instanceConnections.FirstOrDefault(k => k.Value.InstanceId == instanceId);
            if (info.Value != null)
            {
                info.Value.ConnectionStatus = status;
            }
        }

        /// <summary>
        /// Update the connection status for a specific SignalR connection ID so an older disconnecting connection
        /// cannot overwrite the status of a newer reconnected connection for the same instance.
        /// </summary>
        /// <param name="connectionId">The SignalR connection ID.</param>
        /// <param name="status">The new connection status.</param>
        public void UpdateConnectionStatus(string connectionId, string status)
        {
            if (string.IsNullOrWhiteSpace(connectionId))
            {
                return;
            }

            if (_instanceConnections.TryGetValue(connectionId, out var info))
            {
                info.ConnectionStatus = status;
            }
        }

        /// <summary>
        /// Adds a new system status item or updates an existing one in the collection.
        /// </summary>
        /// <param name="status">Represents the action step to be added or updated in the system status items.</param>
        public void AddOrUpdateSystemStatusItem(ActionStep status)
        {
            if (status == null || string.IsNullOrWhiteSpace(status.Key))
            {
                return;
            }

            _systemStatusItems[status.Key] = status;
        }

        /// <summary>
        /// Retrieves a list of action steps representing the current system status.
        /// </summary>
        /// <returns>Returns a List of ActionStep objects.</returns>
        public List<ActionStep> GetSystemStatusItems()
        {
            return _systemStatusItems.Values.ToList();
        }
    }
}
