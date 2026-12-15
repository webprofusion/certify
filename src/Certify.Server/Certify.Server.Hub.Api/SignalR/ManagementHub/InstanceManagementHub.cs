using Certify.Client;
using Certify.Management;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Models.Reporting;
using Certify.Providers;
using Certify.Server.Hub.Api.Middleware;
using Certify.Server.Hub.Api.Services.Activity;
using Certify.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Certify.Server.Hub.Api.SignalR.ManagementHub
{

    /// <summary>
    /// Individual backend/agent instances connect as clients to this hub to send back managed item updates, progress reports, config settings. 
    /// Instances receive commands (managed item updates etc, config updates)
    /// This also uses direct communication with certifyManager if talking to the local management hub instance
    /// This works in conjunction with the InstanceManagementStateProvider to track instance connections and state and Management API to send commands to instances
    ///
    /// Connections are authenticated by the JWT bearer middleware during the negotiate/handshake request, so an instance presenting
    /// a missing, invalid or expired token is rejected with a 401 and never establishes a connection. This avoids the hub having to
    /// notify an instance of an auth failure over a connection it is about to abort.
    ///
    /// The attribute names the joining token policy rather than being a bare [Authorize]. MapHub copies it onto the endpoint, where
    /// it is combined with the policy the hub is mapped with, and a bare one resolves to the default policy - which refuses joining
    /// tokens. The two would then combine into requirements no token can satisfy at once and every negotiate would be a 403. The
    /// attribute also gates each hub method invocation, which only a connected instance makes.
    /// </summary>
    [Authorize(Policy = HubTokenPurposes.ManagementHubJoinPolicy)]
    public class InstanceManagementHub : Hub<IInstanceManagementHub>, IInstanceManagementHub
    {
        private IInstanceManagementStateProvider _stateProvider;
        private ILogger<InstanceManagementHub> _logger;
        private UserInterfaceStatusBroadcaster _uiStatus;
        private ICertifyManager? _certifyManager;
        private ICertifyInternalApiClient? _backendClient;
        private readonly ActivityRecorder? _activity;
        private readonly string _localInstanceId = default!;
        private bool _hasLocalInstance => _certifyManager != null;

        /// <summary>
        /// Set up instance management hub
        /// </summary>
        /// <param name="stateProvider"></param>
        /// <param name="logger"></param>
        /// <param name="uiStatus"></param>
        /// <param name="backendClient"></param>
        /// <param name="certifyManager"></param>
        /// <param name="activity">optional, records instance activity in the hub activity history</param>
        public InstanceManagementHub(
            IInstanceManagementStateProvider stateProvider,
            ILogger<InstanceManagementHub> logger,
            UserInterfaceStatusBroadcaster uiStatus,
            ICertifyInternalApiClient backendClient,
            ICertifyManager? certifyManager = null,
            ActivityRecorder? activity = null
            )
        {
            _stateProvider = stateProvider;
            _logger = logger;
            _uiStatus = uiStatus;
            _certifyManager = certifyManager;
            _activity = activity;
            _backendClient = backendClient;

            // If we have a local certify manager, register it as a special local instance
            // this is so we can talk to it directly without going via SignalR
            if (_hasLocalInstance)
            {
                // Create a unique local instance connection id
                _localInstanceId = _certifyManager!.GetManagedInstanceInfo().InstanceId;
            }
        }

        /// <summary>
        /// Handle connection event from an instance using SignalR
        /// </summary>
        /// <returns></returns>
        public override async Task OnConnectedAsync()
        {
            _logger?.LogDebug("InstanceManagementHub: Remote instance connected to management hub..");

            // the hub requires authorization, so the joining instances token has already been validated (signature, issuer and lifetime)
            // by the authentication middleware during the negotiate request and the claims are available on the connection context
            var hubAssignedId = GetAdmittedInstanceId();

            if (string.IsNullOrEmpty(hubAssignedId))
            {
                _logger?.LogWarning("InstanceManagementHub: Instance connected to management hub with no Hub ID assigned.");
                await base.OnConnectedAsync();
                return;
            }

            // begin tracking connection
            _logger?.LogInformation("InstanceManagementHub: Instance connected to management hub. Assigned Hub ID: {hubId}", hubAssignedId);
            _stateProvider.UpdateInstanceConnectionInfo(Context.ConnectionId, new ManagedInstanceInfo
            {
                Id = hubAssignedId,
                InstanceId = hubAssignedId,
                ConnectionStatus = ConnectionStatus.Connected,
                DateLastReported = DateTimeOffset.UtcNow,
                IsAuthenticated = true
            }
           );

            if (_activity != null)
            {
                _ = _activity.InstanceConnectedAsync(hubAssignedId);
            }

            // at this stage we don't know which instance id this is, we need to issue a command for it to identify itself before it can participate
            await IssueCommandViaSignalR(new InstanceCommandRequest(ManagementHubCommands.GetInstanceInfo));

            await base.OnConnectedAsync();
        }

        private async Task IssueCommandViaSignalR(InstanceCommandRequest cmd)
        {
            _stateProvider.AddAwaitedCommandRequest(cmd);

            try
            {
                await Clients.Caller.SendCommandRequest(cmd);
            }
            catch (Exception ex)
            {
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);
                _logger?.LogWarning(ex, "InstanceManagementHub: failed to send command {cmdId} {cmdType} via SignalR.", cmd.CommandId, cmd.CommandType);
            }
        }

        /// <summary>
        /// Issue command directly to the local instance
        /// </summary>
        private async Task IssueCommandDirectly(InstanceCommandRequest cmd)
        {
            if (!_hasLocalInstance)
            {
                _logger?.LogWarning("Attempted direct command but local instance not available");
                return;
            }

            _stateProvider.AddAwaitedCommandRequest(cmd);

            InstanceCommandResult? result;
            try
            {
                result = await _certifyManager!.PerformHubCommandWithResult(cmd);
            }
            catch (Exception ex)
            {
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);
                _logger?.LogError(ex, "Direct command {cmdId} {cmdType} threw an exception.", cmd.CommandId, cmd.CommandType);
                return;
            }

            if (result != null)
            {
                result.CommandType = cmd.CommandType;
                result.CommandId = cmd.CommandId;
                result.InstanceId = _stateProvider.GetInstanceIdForConnection(_localInstanceId);

                await ReceiveCommandResult(result);
            }
            else
            {
                _logger?.LogWarning("Attempted direct command but result was null {cmdType}", cmd.CommandType);
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);
            }
        }

        private async Task IssueInstanceCommand(string instanceId, string commandType)
        {
            await IssueInstanceCommand(instanceId, new InstanceCommandRequest(commandType));
        }

        private async Task IssueInstanceCommand(string instanceId, InstanceCommandRequest cmd)
        {
            if (_hasLocalInstance && instanceId == _localInstanceId)
            {
                await IssueCommandDirectly(cmd);
            }
            else
            {
                // send command to instance via SignalR on the current caller context
                await IssueCommandViaSignalR(cmd);
            }
        }

        /// <summary>
        /// Handle SignalR disconnection event
        /// </summary>
        /// <param name="exception"></param>
        /// <returns></returns>
        public override Task OnDisconnectedAsync(Exception? exception)
        {
            var instanceId = _stateProvider.GetInstanceIdForConnection(Context.ConnectionId);

            if (instanceId != null)
            {
                _stateProvider.UpdateConnectionStatus(Context.ConnectionId, ConnectionStatus.Disconnected);

                // a later connection by the same instance (e.g. an automatic reconnect which replaced this one) means it
                // is not actually disconnected
                if (_activity != null && !_stateProvider.GetConnectedInstances().Any(i => string.Equals(i.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)))
                {
                    _ = _activity.InstanceDisconnectedAsync(instanceId, exception?.Message);
                }

                if (exception != null)
                {
                    _logger?.LogError("InstanceManagementHub: Instance {instanceId} disconnected unexpectedly from instance management hub. {exp}", instanceId, exception);
                }
                else
                {
                    _logger?.LogInformation("InstanceManagementHub: Instance {instanceId} disconnected from instance management hub, with no error.", instanceId);
                }
            }

            return base.OnDisconnectedAsync(exception);
        }

        /// <summary>
        /// Receive results from a previously issued command
        /// </summary>
        /// <param name="result"></param>
        /// <returns></returns>
        public async Task ReceiveCommandResult(InstanceCommandResult result)
        {
            var instanceId = _stateProvider.GetInstanceIdForConnection(Context?.ConnectionId ?? _localInstanceId);
            result.Received = DateTimeOffset.Now;

            // check we are awaiting this result
            var cmd = _stateProvider.GetAwaitedCommandRequest(result.CommandId);

            _logger?.LogDebug("[InstanceManagementHub.ReceiveCommandResult] Received instance command result {result} {instance}", result.CommandType, instanceId);

            if (cmd == null && !result.IsCommandResponse)
            {
                // message was not requested and has been sent by the instance (e.g. heartbeat)
                cmd = new InstanceCommandRequest { CommandId = result.CommandId, CommandType = result.CommandType };
            }

            if (cmd != null)
            {

                // for all other command results we need to resolve which instance id we are communicating with

                result.InstanceId = instanceId;

                if (!string.IsNullOrWhiteSpace(instanceId))
                {
                    await ProcessInstanceCommandResult(result, cmd, instanceId);
                }
                else
                {
                    _logger?.LogError("Received instance command result for an unknown instance {result}", result.CommandType);
                }
            }
            else
            {
                _logger?.LogDebug("Received instance command result for a command not requested {cmdId} {result}", result.CommandId, result.CommandType);
            }
        }

        private T? TryDeserializePayload<T>(string? json, string commandType, string instanceId)
        {
            if (string.IsNullOrEmpty(json))
            {
                return default;
            }

            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<T>(json, JsonOptions.DefaultJsonSerializerOptions);
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger?.LogWarning(ex, "InstanceManagementHub: invalid JSON payload for {cmdType} from instance {instanceId}.", commandType, instanceId);
                return default;
            }
        }

        /// <summary>
        /// Processes the result of a command sent to an instance, handling various command types accordingly.
        /// </summary>
        /// <param name="result">Contains the outcome of the command executed on the instance.</param>
        /// <param name="cmd">Represents the command that was sent to the instance.</param>
        /// <param name="instanceId">Identifies the specific instance being processed.</param>
        private async Task ProcessInstanceCommandResult(InstanceCommandResult result, InstanceCommandRequest cmd, string instanceId)
        {
            // action this message from this instance
            _logger?.LogDebug("[ProcessInstanceCommandResult] Received instance command result {instanceId} {cmdType}", instanceId, cmd.CommandType);

            if (!cmd.IsResultAwaited && cmd.CommandType == ManagementHubCommands.GetManagedItems && result.Value != null)
            {
                // remove awaited command now it's been handled
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);

                // got items from an instance
                var val = TryDeserializePayload<ManagedInstanceItems>(result.Value, cmd.CommandType, instanceId);
                if (val?.Items != null)
                {
                    _stateProvider.UpdateInstanceItemInfo(instanceId, val.Items);

                    // the items name their CA by id, and custom CAs are defined on the instance, so fetch its CA titles too
                    await IssueInstanceCommand(instanceId, ManagementHubCommands.GetCertificateAuthorities);
                }
            }
            else if (!cmd.IsResultAwaited && cmd.CommandType == ManagementHubCommands.GetCertificateAuthorities && result.Value != null)
            {
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);

                var val = TryDeserializePayload<List<CertificateAuthority>>(result.Value, cmd.CommandType, instanceId);

                if (val != null)
                {
                    _stateProvider.UpdateInstanceCertificateAuthorities(instanceId, val);
                }
            }
            else if (!cmd.IsResultAwaited && cmd.CommandType == ManagementHubCommands.GetStatusSummary && result.Value != null)
            {
                // remove awaited command now it's been handled
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);

                // got status summary
                var val = TryDeserializePayload<StatusSummary>(result.Value, cmd.CommandType, instanceId);
                if (val != null)
                {
                    _stateProvider.UpdateInstanceStatusSummary(instanceId, val);
                }
            }
            else if (!cmd.IsResultAwaited && cmd.CommandType == ManagementHubCommands.GetSystemStatusItems && result.Value != null)
            {
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);

                var val = TryDeserializePayload<List<ActionStep>>(result.Value, cmd.CommandType, instanceId);

                if (val != null && _activity != null)
                {
                    await _activity.InstanceStatusReceivedAsync(instanceId, val);
                }
            }
            else if (!cmd.IsResultAwaited && cmd.CommandType == ManagementHubCommands.GetInstanceInfo)
            {
                // the instance's reply to the identify request issued when it connected, or its heartbeat
                _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);

                await ProcessInstanceInfoResult(result);
            }
            else if (result.IsCommandResponse)
            {
                if (cmd.IsResultAwaited)
                {
                    _stateProvider.AddAwaitedCommandResult(result);
                }
                else
                {
                    _stateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);
                }
            }
            else
            {
                // item was not requested, queue for processing
                if (result.CommandType == ManagementHubCommands.NotificationUpdatedManagedItem && result.Value != null)
                {
                    var updatedManagedCertificate = TryDeserializePayload<ManagedCertificate>(result.Value, result.CommandType, instanceId);
                    if (updatedManagedCertificate != null)
                    {
                        // the item belongs to the instance on this connection, whatever it reports
                        updatedManagedCertificate.InstanceId = instanceId;

                        var previousManagedCertificate = GetCachedManagedCertificate(instanceId, updatedManagedCertificate.Id);

                        // Update hub cache first so a UI broadcast issue can never leave cache stale or skip push notifications
                        _stateProvider.UpdateCachedManagedInstanceItem(instanceId, updatedManagedCertificate);

                        await _uiStatus.SendManagedItemUpdated(updatedManagedCertificate);

                        if (HasManagedCertificateVersionChanged(previousManagedCertificate, updatedManagedCertificate))
                        {
                            await NotifyExternalSubscribersOfManagedItemUpdate(instanceId, updatedManagedCertificate);
                        }
                    }
                }
                else if (result.CommandType == ManagementHubCommands.NotificationManagedItemRequestProgress && result.Value != null)
                {
                    var progressState = TryDeserializePayload<RequestProgressState>(result.Value, result.CommandType, instanceId);
                    if (progressState != null)
                    {
                        if (progressState.ManagedCertificate != null)
                        {
                            progressState.ManagedCertificate.InstanceId = instanceId;
                        }

                        await _uiStatus.SendRequestProgress(progressState);
                    }
                }
                else if (result.CommandType == ManagementHubCommands.NotificationRemovedManagedItem && result.Value != null)
                {

                    string managedItemId;
                    try
                    {
                        // normalize the id by deserializing it, in case it was serialized as a string with quotes etc
                        managedItemId = System.Text.Json.JsonSerializer.Deserialize<string>(result.Value, JsonOptions.DefaultJsonSerializerOptions)
                            ?? result.Value;
                    }
                    catch
                    {
                        managedItemId = result.Value.Trim().Trim('"');
                    }

                    var removedItem = GetCachedManagedCertificate(instanceId, managedItemId);

                    _stateProvider.DeleteCachedManagedInstanceItem(instanceId, managedItemId);

                    await _uiStatus.SendManagedItemRemoved(instanceId, managedItemId, removedItem);
                }
                else if (result.CommandType == ManagementHubCommands.NotificationRequestSubscriptionUpdate && result.Value != null)
                {
                    await HandleSubscriptionUpdateRequest(instanceId, result.Value);
                }
                else if (result.CommandType == ManagementHubCommands.NotificationActivityEvent && result.Value != null && _activity != null)
                {
                    var activityEvent = TryDeserializePayload<ActivityEvent>(result.Value, result.CommandType, instanceId);

                    if (activityEvent != null)
                    {
                        await _activity.RecordFromInstanceAsync(instanceId, activityEvent);
                    }
                }
                else if (result.CommandType == ManagementHubCommands.NotificationRequestRun && result.Value != null && _activity != null)
                {
                    var run = TryDeserializePayload<RequestRun>(result.Value, result.CommandType, instanceId);

                    if (run != null)
                    {
                        await _activity.RecordRunFromInstanceAsync(instanceId, run);
                    }
                }
            }
        }

        private async Task HandleSubscriptionUpdateRequest(string requestingInstanceId, string serializedRequest)
        {
            var request = TryDeserializePayload<SubscriptionUpdateRequest>(serializedRequest, ManagementHubCommands.NotificationRequestSubscriptionUpdate, requestingInstanceId);

            if (request == null || string.IsNullOrWhiteSpace(request.TargetManagedCertificateId))
            {
                _logger?.LogWarning("Ignored external managed certificate request from {instanceId}: missing target managed certificate id.", requestingInstanceId);
                return;
            }

            // the current version of the source certificate is included where the hub knows it, so a subscriber which
            // already holds that version can tell without fetching it. Without a version the subscriber checks the
            // source, which is the right fallback when the hub has no record of the source certificate
            var sourceCert = string.IsNullOrWhiteSpace(request.SourceInstanceId)
                ? null
                : GetCachedManagedCertificate(request.SourceInstanceId, request.SourceManagedCertificateId);

            var payload = new SubscriptionUpdate
            {
                ManagedCertificateId = request.TargetManagedCertificateId,
                SourceVersion = GetSubscriptionSourceVersion(sourceCert)
            };

            var command = new InstanceCommandRequest(ManagementHubCommands.PushSubscriptionUpdate)
            {
                Value = System.Text.Json.JsonSerializer.Serialize(payload)
            };

            await SendCommandToInstance(requestingInstanceId, command);

            _logger?.LogInformation(
                "External managed certificate push requested by {instanceId} for target {targetManagedCertificateId} and source {sourceInstanceId}/{sourceManagedCertificateId}.",
                requestingInstanceId,
                request.TargetManagedCertificateId,
                request.SourceInstanceId,
                request.SourceManagedCertificateId);
        }

        /// <summary>
        /// The version identifier pushed to subscribers for a source certificate. This is the lower case thumbprint,
        /// because that is the ETag the certificate download returns and so the version a subscriber records once it
        /// has fetched the certificate. A push carrying the same value therefore lets a subscriber see it already holds
        /// that certificate without fetching it again. The renewal date is used only for a source with no thumbprint
        /// </summary>
        /// <param name="source">the source certificate, or null if the hub has no record of it</param>
        /// <returns>the version, or null if it cannot be determined</returns>
        internal static string? GetSubscriptionSourceVersion(ManagedCertificate? source)
        {
            if (source == null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(source.CertificateThumbprintHash))
            {
                return source.CertificateThumbprintHash.ToLowerInvariant();
            }

            return source.DateRenewed?.UtcDateTime.Ticks.ToString();
        }

        private async Task NotifyExternalSubscribersOfManagedItemUpdate(string sourceInstanceId, ManagedCertificate updatedManagedCertificate)
        {
            if (string.IsNullOrWhiteSpace(sourceInstanceId) || string.IsNullOrWhiteSpace(updatedManagedCertificate.Id))
            {
                return;
            }

            var sourceVersion = GetSubscriptionSourceVersion(updatedManagedCertificate);
            var managedItemsByInstance = _stateProvider.GetManagedInstanceItems();
            var targets = GetExternalPushSubscriptionTargets(sourceInstanceId, updatedManagedCertificate, managedItemsByInstance);

            if (targets.Count == 0)
            {
                return;
            }

            foreach (var target in targets)
            {
                var payload = new SubscriptionUpdate
                {
                    ManagedCertificateId = target.TargetManagedCertificateId,
                    SourceVersion = sourceVersion
                };

                var command = new InstanceCommandRequest(ManagementHubCommands.PushSubscriptionUpdate)
                {
                    Value = System.Text.Json.JsonSerializer.Serialize(payload)
                };

                try
                {
                    await SendCommandToInstance(target.TargetInstanceId, command);
                    _logger?.LogInformation("Queued external certificate push update for target {targetInstanceId} item {targetItemId} from source {sourceInstanceId}/{sourceItemId}.", target.TargetInstanceId, target.TargetManagedCertificateId, sourceInstanceId, updatedManagedCertificate.Id);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to queue external certificate push update for target {targetInstanceId} item {targetItemId} from source {sourceInstanceId}/{sourceItemId}.", target.TargetInstanceId, target.TargetManagedCertificateId, sourceInstanceId, updatedManagedCertificate.Id);
                }
            }

            if (_activity != null)
            {
                await _activity.SubscriptionPushedAsync(sourceInstanceId, updatedManagedCertificate, targets.Count);
            }
        }

        internal static bool HasManagedCertificateVersionChanged(ManagedCertificate? previousManagedCertificate, ManagedCertificate updatedManagedCertificate)
        {
            if (updatedManagedCertificate == null || string.IsNullOrWhiteSpace(updatedManagedCertificate.Id))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(updatedManagedCertificate.CertificateThumbprintHash))
            {
                return !string.Equals(previousManagedCertificate?.CertificateThumbprintHash, updatedManagedCertificate.CertificateThumbprintHash, StringComparison.OrdinalIgnoreCase);
            }

            if (updatedManagedCertificate.DateRenewed.HasValue)
            {
                return previousManagedCertificate?.DateRenewed != updatedManagedCertificate.DateRenewed;
            }

            return false;
        }

        private ManagedCertificate? GetCachedManagedCertificate(string instanceId, string? managedCertificateId)
        {
            if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(managedCertificateId))
            {
                return null;
            }

            if (_stateProvider.GetManagedInstanceItems().TryGetValue(instanceId, out var instanceItems))
            {
                return instanceItems.Items?.FirstOrDefault(i => string.Equals(i.Id, managedCertificateId, StringComparison.OrdinalIgnoreCase));
            }

            return null;
        }

        internal static List<(string TargetInstanceId, string TargetManagedCertificateId)> GetExternalPushSubscriptionTargets(
            string sourceInstanceId,
            ManagedCertificate updatedManagedCertificate,
            IEnumerable<KeyValuePair<string, ManagedInstanceItems>> managedItemsByInstance)
        {
            var targets = new List<(string TargetInstanceId, string TargetManagedCertificateId)>();

            if (string.IsNullOrWhiteSpace(sourceInstanceId)
                || string.IsNullOrWhiteSpace(updatedManagedCertificate.Id)
                || managedItemsByInstance == null)
            {
                return targets;
            }

            foreach (var instanceItems in managedItemsByInstance)
            {
                var targetInstanceId = instanceItems.Key;
                var items = instanceItems.Value?.Items;

                if (items == null || items.Count == 0)
                {
                    continue;
                }

                foreach (var item in items)
                {
                    if (!IsPushSubscriberForSource(item, sourceInstanceId, updatedManagedCertificate.Id))
                    {
                        continue;
                    }

                    if (targetInstanceId == sourceInstanceId && item.Id == updatedManagedCertificate.Id)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(item.Id))
                    {
                        targets.Add((targetInstanceId, item.Id));
                    }
                }
            }

            return targets;
        }

        private async Task SendCommandToInstance(string instanceId, InstanceCommandRequest command)
        {
            if (_hasLocalInstance && instanceId == _localInstanceId)
            {
                await _certifyManager!.PerformHubCommandWithResult(command);
                return;
            }

            var connectionId = _stateProvider.GetConnectionIdForInstance(instanceId);
            if (string.IsNullOrWhiteSpace(connectionId))
            {
                throw new InvalidOperationException($"Cannot send command to instance '{instanceId}' because no current connection exists.");
            }

            try
            {
                var targetClient = Clients.Client(connectionId);
                await targetClient.SendCommandRequest(command);
            }
            catch (Exception ex)
            {
                // the connection may have dropped between resolving the connection id and sending, and a send can also
                // fail for other reasons, so the exception detail matters here
                _logger?.LogWarning(ex, "Failed to send command {cmd} to instance '{instanceId}'. The target SignalR client may no longer be connected.", command.CommandType, instanceId);
            }
        }

        private static bool IsPushSubscriberForSource(ManagedCertificate managedCertificate, string sourceInstanceId, string sourceManagedCertificateId)
        {
            var source = managedCertificate.ExternalSource;
            if (source == null)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(source.ExternalReference))
            {
                return false;
            }

            if (!string.Equals(source.SourceType, ExternalCertificateSourceTypes.ManagementHub, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!IsPushMode(source.RetrievalMode))
            {
                return false;
            }

            return ManagedCertificate.TryParseManagementHubReference(source.ExternalReference, out var referencedInstanceId, out var referencedManagedCertificateId)
                && string.Equals(referencedInstanceId, sourceInstanceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(referencedManagedCertificateId, sourceManagedCertificateId, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPushMode(string? retrievalMode)
        {
            return string.Equals(retrievalMode, ExternalCertificateRetrievalModes.Push, StringComparison.OrdinalIgnoreCase)
                || string.Equals(retrievalMode, ExternalCertificateRetrievalModes.Auto, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The managed instance a connection was admitted as: the one its joining token was issued for, or the hub's own
        /// instance for the direct local connection, which has no SignalR context.
        /// </summary>
        private string? GetAdmittedInstanceId()
            => Context?.ConnectionId != null
                ? Context.User?.FindFirst(HubTokenPurposes.HubAssignedIdClaimType)?.Value
                : _localInstanceId;

        private async Task ProcessInstanceInfoResult(InstanceCommandResult result)
        {
            var instanceInfo = TryDeserializePayload<ManagedInstanceInfo>(result.Value, ManagementHubCommands.GetInstanceInfo, result.InstanceId ?? "unknown");

            if (instanceInfo != null)
            {
                // Which instance a connection is for was settled when its joining token was issued, so the instance
                // cannot name itself here. Accepting a reported id would let one connection take over another
                // instance's commands, and the item state the hub holds for it.
                var admittedInstanceId = GetAdmittedInstanceId();

                if (string.IsNullOrWhiteSpace(admittedInstanceId)
                    || !string.Equals(instanceInfo.InstanceId, admittedInstanceId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger?.LogWarning(
                        "InstanceManagementHub: refused instance info reporting instance {reportedInstanceId} on a connection admitted as {admittedInstanceId}.",
                        instanceInfo.InstanceId,
                        admittedInstanceId);

                    Context?.Abort();
                    return;
                }

                instanceInfo.Id = admittedInstanceId;
                instanceInfo.InstanceId = admittedInstanceId;
                instanceInfo.DateLastReported = DateTimeOffset.Now;
                instanceInfo.IsPendingConnection = false;

                // The security principal an instance acts as is decided by the hub alone: taking it from the report
                // would let an instance link itself to any principal, and so be authorized as it.
                instanceInfo.SecurityPrincipalId = string.Empty;

                // update our stored instance info for this instance while preserving persistent metadata fields
                ManagedInstanceInfo? storedInstance = null;
                var loadedStoredInstance = false;
                if (_backendClient != null)
                {
                    try
                    {
                        storedInstance = await _backendClient.GetHubManagedInstance(admittedInstanceId, null);
                        loadedStoredInstance = true;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "InstanceManagementHub: failed to load stored instance {instanceId}; continuing heartbeat update.", admittedInstanceId);
                    }
                }

                if (storedInstance != null)
                {
                    // preserve custom title and security principal id from our store if not provided by the instance heartbeat etc
                    instanceInfo.CustomTitle = storedInstance.CustomTitle;
                    instanceInfo.SecurityPrincipalId = storedInstance.SecurityPrincipalId;
                    instanceInfo.DateRegistered = storedInstance.DateRegistered;
                    instanceInfo.Description = storedInstance.Description;
                    instanceInfo.IsPendingConnection = false;
                }

                // compared with what was stored before it is updated below, to record the instance joining or changing
                // version or licence
                if (_activity != null && loadedStoredInstance)
                {
                    await _activity.InstanceInfoReceivedAsync(storedInstance, instanceInfo);
                }

                // update our cached instance info even if the backend store had a transient read error
                _stateProvider.UpdateInstanceConnectionInfo(Context?.ConnectionId ?? _localInstanceId, instanceInfo);

                _logger?.LogDebug("Received instance {instanceId} {instanceTitle} for mgmt hub connection.", instanceInfo.InstanceId, instanceInfo.Title);

                if (_backendClient != null && loadedStoredInstance)
                {
                    try
                    {
                        if (storedInstance != null)
                        {
                            // update stored instance with any new info from the instance, but preserve existing metadata fields
                            storedInstance.OS = instanceInfo.OS;
                            storedInstance.OSVersion = instanceInfo.OSVersion;
                            storedInstance.ClientName = instanceInfo.ClientName;
                            storedInstance.ClientVersion = instanceInfo.ClientVersion;
                            storedInstance.Title = instanceInfo.Title;
                            storedInstance.DateLastReported = instanceInfo.DateLastReported;
                            storedInstance.License = instanceInfo.License;

                            if (!string.IsNullOrWhiteSpace(instanceInfo.InternalInstanceId))
                            {
                                storedInstance.InternalInstanceId = instanceInfo.InternalInstanceId;
                            }

                            storedInstance.IsPendingConnection = false;

                            await _backendClient.UpdateHubManagedInstance(storedInstance, null);
                        }
                        else
                        {
                            await _backendClient.AddHubManagedInstance(instanceInfo, null);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "InstanceManagementHub: failed to persist instance info for {instanceId}.", admittedInstanceId);
                    }
                }

                // if we don't yet have any managed items for this instance, ask for them
                if (!_stateProvider.HasItemsForManagedInstance(instanceInfo.InstanceId))
                {
                    await IssueInstanceCommand(instanceInfo.InstanceId, ManagementHubCommands.GetManagedItems);
                }

                // if we don't have a status summary, ask for that
                if (!_stateProvider.HasStatusSummaryForManagedInstance(instanceInfo.InstanceId))
                {
                    await IssueInstanceCommand(instanceInfo.InstanceId, ManagementHubCommands.GetStatusSummary);
                }

                // problems the instance reported before may have gone without it reporting them resolved (e.g. fixed by a
                // restart), so ask for its current status to check
                if (_activity != null && await _activity.ShouldRecheckOpenProblemsAsync(instanceInfo.InstanceId))
                {
                    await IssueInstanceCommand(instanceInfo.InstanceId, ManagementHubCommands.GetSystemStatusItems);
                }
            }
        }

        /// <summary>
        /// Receives a message from an instance and logs the message details.
        /// </summary>
        /// <param name="message">The message received from the instance.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public Task ReceiveInstanceMessage(InstanceMessage message)
        {
            var instanceId = _stateProvider.GetInstanceIdForConnection(Context?.ConnectionId ?? _localInstanceId);
            if (instanceId != null)
            {
                // action this message from this instance
                _logger?.LogDebug("Received instance message {msg}", message);
            }
            else
            {
                _logger?.LogError("[ReceiveInstanceMessage] Received Instance Message result for an unknown instance {msgType}", message.MessageType);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Sends a command request either via SignalR or directly to a local instance based on the connection context.
        /// </summary>
        /// <param name="cmd">Contains the details of the command to be executed.</param>
        /// <returns>This method does not return a value.</returns>
        public async Task SendCommandRequest(InstanceCommandRequest cmd)
        {
            // If called in SignalR context, send to caller
            if (Context?.ConnectionId != null)
            {
                await IssueCommandViaSignalR(cmd);
            }
            // Otherwise attempt direct communication with local instance
            else if (_hasLocalInstance)
            {
                await IssueCommandDirectly(cmd);
            }
            else
            {
                _logger?.LogError("SendCommandRequest: No connection context and no local instance available");
            }
        }
    }
}
