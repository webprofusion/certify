using System.Collections.Concurrent;
using System.Text.Json;
using Certify.Client;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Config.Migration;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Models.Reporting;
using Certify.Models.Shared;
using Certify.Providers.Internal;
using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Certify.Shared;
using Microsoft.AspNetCore.SignalR;
using Registration.Core.Models.Shared;

namespace Certify.Server.Hub.Api.Services
{
    /// <summary>
    /// Management Hub API for handling commands and requests. This sends commands to instances (local ICertifyManager instance or remote) and handles the results.
    /// </summary>
    public partial class ManagementAPI
    {
        IInstanceManagementStateProvider _mgmtStateProvider;
        IHubContext<InstanceManagementHub, IInstanceManagementHub> _mgmtHubContext;
        Certify.Management.ICertifyManager _certifyManager = default!;
        private readonly Activity.ActivityRecorder? _activity;
        private readonly Activity.HubActivityService? _activityService;

        ILogger<ManagementAPI> _log;

        /// <summary>
        /// How long to wait for an instance to save or remove a managed certificate. A write the hub stops waiting for
        /// may still be applied, so it is given longer than a read.
        /// </summary>
        private static readonly TimeSpan ManagedItemWriteTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Initializes a new instance of the <see cref="ManagementAPI"/> class.
        /// </summary>
        /// <param name="mgmtStateProvider">The instance management state provider.</param>
        /// <param name="mgmtHubContext">The management hub context for SignalR or Direct communication.</param>
        /// <param name="log"></param>
        public ManagementAPI(IInstanceManagementStateProvider mgmtStateProvider, IHubContext<InstanceManagementHub, IInstanceManagementHub> mgmtHubContext, ILogger<ManagementAPI> log)
        {
            _mgmtStateProvider = mgmtStateProvider;
            _mgmtHubContext = mgmtHubContext;
            _log = log;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ManagementAPI"/> class with a Certify manager.
        /// </summary>
        /// <param name="mgmtStateProvider">The instance management state provider.</param>
        /// <param name="mgmtHubContext">The management hub context for SignalR communication.</param>
        /// <param name="certifyManager">The in-process Certify manager instance.</param>
        /// <param name="log"></param>
        /// <param name="activity">optional, records changes made through the hub in the hub activity history</param>
        /// <param name="activityService">optional, answers the hub activity and overview queries</param>
        public ManagementAPI(IInstanceManagementStateProvider mgmtStateProvider, IHubContext<InstanceManagementHub, IInstanceManagementHub> mgmtHubContext, Certify.Management.ICertifyManager certifyManager, ILogger<ManagementAPI> log,
            Activity.ActivityRecorder? activity = null, Activity.HubActivityService? activityService = null)
        {
            _mgmtStateProvider = mgmtStateProvider;
            _mgmtHubContext = mgmtHubContext;
            _log = log;
            _certifyManager = certifyManager;
            _activity = activity;
            _activityService = activityService;
        }

        public async Task<ActionResult> RejoinManagedInstance(string instanceId, AuthContext? currentAuthContext)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                return new ActionResult("Managed instance id is required.", false);
            }

            if (string.Equals(instanceId, _mgmtStateProvider.GetManagementHubInstanceId(), StringComparison.Ordinal))
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = "The integrated management hub instance cannot be commanded to rejoin from the instances list."
                };
            }

            var joiningCredential = await ResolveLatestJoiningCredential(instanceId, currentAuthContext);
            if (!joiningCredential.IsSuccess || joiningCredential.Result == null)
            {
                return new ActionResult(joiningCredential.Message, false);
            }

            var connectedInstance = _mgmtStateProvider
                .GetConnectedInstances()
                .FirstOrDefault(i => string.Equals(i.InstanceId, instanceId, StringComparison.Ordinal));

            if (connectedInstance == null)
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = "Managed instance is not currently connected, so the rejoin command could not be sent."
                };
            }

            // The rejoin command has the instance drop its request auth secret and ask for a new one. A reissue is only
            // answered for an unsigned request once the hub no longer holds a key for the instance, so it is cleared first.
            var cleared = await SetManagedInstanceRequestAuthSecretHash(instanceId, null);
            if (!cleared.IsSuccess)
            {
                return new ActionResult($"Could not reset the request auth secret for the instance: {cleared.Message}", false);
            }

            try
            {
                await SendCommandWithNoResult(instanceId, CreateRejoinCommand(joiningCredential.Result));

                return new ActionResult($"Rejoin requested for managed instance '{connectedInstance.DisplayTitle}'.", true);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Failed to dispatch management hub rejoin command to instance {instanceId}.", instanceId);
                return new ActionResult($"Failed to send rejoin command: {ex.Message}", false);
            }
        }

        public async Task<ActionResult> RejoinAllManagedInstances(AuthContext? currentAuthContext)
        {
            var hubInstanceId = _mgmtStateProvider.GetManagementHubInstanceId();
            var connectedInstances = _mgmtStateProvider
                .GetConnectedInstances()
                .Where(i => !string.IsNullOrWhiteSpace(i.InstanceId))
                .GroupBy(i => i.InstanceId)
                .Select(g => g.First())
                .ToList();

            if (!connectedInstances.Any())
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = "No connected managed instances are currently available to rejoin."
                };
            }

            var dispatched = 0;
            var skipped = 0;
            var failed = 0;

            foreach (var instance in connectedInstances)
            {
                if (string.Equals(instance.InstanceId, hubInstanceId, StringComparison.Ordinal))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    // resolved per instance, as each one rejoins with the key it joined with
                    var joiningCredential = await ResolveLatestJoiningCredential(instance.InstanceId, currentAuthContext);
                    if (!joiningCredential.IsSuccess || joiningCredential.Result == null)
                    {
                        failed++;
                        _log.LogWarning("Could not resolve a joining key for instance {instanceId}: {message}", instance.InstanceId, joiningCredential.Message);
                        continue;
                    }

                    // cleared first so the instance is issued a new request auth secret, as for a single rejoin
                    var cleared = await SetManagedInstanceRequestAuthSecretHash(instance.InstanceId, null);
                    if (!cleared.IsSuccess)
                    {
                        failed++;
                        _log.LogWarning("Could not reset the request auth secret for instance {instanceId}: {message}", instance.InstanceId, cleared.Message);
                        continue;
                    }

                    await SendCommandWithNoResult(instance.InstanceId, CreateRejoinCommand(joiningCredential.Result));
                    dispatched++;
                }
                catch (Exception ex)
                {
                    failed++;
                    _log.LogError(ex, "Failed to dispatch management hub rejoin command to instance {instanceId}.", instance.InstanceId);
                }
            }

            if (dispatched == 0)
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = skipped > 0,
                    Message = skipped > 0
                        ? "No eligible connected managed instances were available to rejoin after excluding the integrated management hub instance."
                        : "No managed instances were successfully sent a rejoin command."
                };
            }

            var detail = $"Rejoin requested for {dispatched} managed instance{(dispatched == 1 ? string.Empty : "s")}.";
            if (skipped > 0)
            {
                detail += $" Skipped {skipped} integrated management hub instance{(skipped == 1 ? string.Empty : "s")}.";
            }

            if (failed > 0)
            {
                detail += $" Failed to send {failed} command{(failed == 1 ? string.Empty : "s")}.";
            }

            return new ActionResult
            {
                IsSuccess = failed == 0,
                IsWarning = skipped > 0 || failed > 0,
                Message = detail
            };
        }

        /// <summary>
        /// Command a managed instance which is being removed from the hub to forget its hub joining credentials, so it
        /// does not reconnect and register itself again. Only a connected instance can be told.
        /// </summary>
        public async Task<ActionResult> CommandManagedInstanceToLeaveHub(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId) || string.Equals(instanceId, _mgmtStateProvider.GetManagementHubInstanceId(), StringComparison.Ordinal))
            {
                return new ActionResult("The integrated management hub instance does not hold hub joining credentials.", true);
            }

            if (_mgmtStateProvider.GetConnectionIdForInstance(instanceId) == null)
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = "The instance is not connected, so it could not be told to forget its hub joining credentials and will register with the hub again when it next connects."
                };
            }

            try
            {
                var result = await PerformInstanceCommandTaskWithResult<ActionResult>(instanceId, [], ManagementHubCommands.LeaveManagementHub, TimeSpan.FromSeconds(15));

                return result ?? new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = "The instance did not confirm it has forgotten its hub joining credentials (it may need to be updated), so it may register with the hub again."
                };
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Failed to send leave hub command to instance {instanceId}.", instanceId);

                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = $"The instance could not be told to forget its hub joining credentials: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Set or clear the key a managed instance signs its requests with (the hash of its request auth secret). Clearing
        /// it means the instance is issued a new secret when it next checks in.
        /// </summary>
        public async Task<ActionResult> SetManagedInstanceRequestAuthSecretHash(string instanceId, string? requestAuthSecretHash)
        {
            if (_certifyManager == null)
            {
                return new ActionResult("The hub backend is not available to update the managed instance.", false);
            }

            return await _certifyManager.SetHubManagedInstanceRequestAuthSecretHash(instanceId, requestAuthSecretHash)
                ?? new ActionResult("The managed instance request auth secret could not be updated.", false);
        }

        /// <summary>
        /// Record the security principal whose joining key a managed instance is using.
        /// </summary>
        public async Task<ActionResult> SetManagedInstanceJoiningPrincipal(string instanceId, string securityPrincipalId)
        {
            if (_certifyManager == null)
            {
                return new ActionResult("The hub backend is not available to update the managed instance.", false);
            }

            return await _certifyManager.SetHubManagedInstanceJoiningPrincipal(instanceId, securityPrincipalId)
                ?? new ActionResult("The managed instance joining principal could not be updated.", false);
        }

        public async Task<ActionResult> RefreshExternalManagedCertificates(string instanceId, AuthContext? currentAuthContext)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                return new ActionResult("Managed instance id is required.", false);
            }

            var hubInstanceId = _mgmtStateProvider.GetManagementHubInstanceId();
            var connectedInstance = _mgmtStateProvider
                .GetConnectedInstances()
                .FirstOrDefault(i => string.Equals(i.InstanceId, instanceId, StringComparison.Ordinal));

            var isHubInstance = string.Equals(instanceId, hubInstanceId, StringComparison.Ordinal);
            if (!isHubInstance && connectedInstance == null)
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    IsWarning = true,
                    Message = "Managed instance is not currently connected, so the external certificate refresh command could not be sent."
                };
            }

            try
            {
                await SendCommandWithNoResult(instanceId, new InstanceCommandRequest(ManagementHubCommands.RefreshExternalManagedCertificates));

                var displayTitle = connectedInstance?.DisplayTitle;
                if (string.IsNullOrWhiteSpace(displayTitle) && isHubInstance)
                {
                    displayTitle = "integrated management hub instance";
                }

                return new ActionResult($"External managed certificate refresh requested for '{displayTitle ?? instanceId}'.", true);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Failed to dispatch external managed certificate refresh command to instance {instanceId}.", instanceId);
                return new ActionResult($"Failed to send external certificate refresh command: {ex.Message}", false);
            }
        }

        /// <summary>
        /// Sends a command request to the target instance and retrieves the command result.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="cmd">The command request to send.</param>
        /// <param name="timeout">How long to wait for a remote instance to respond, the default wait if not given.</param>
        /// <param name="cancellationToken">Token used to cancel waiting for the command result.</param>
        /// <returns>An <see cref="InstanceCommandResult"/> that contains the result of the command if available.</returns>
        private async Task<InstanceCommandResult?> GetCommandResult(string instanceId, InstanceCommandRequest cmd, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (_certifyManager != null && instanceId == _mgmtStateProvider.GetManagementHubInstanceId())
            {
                // get command result directly from in-process instance
                return await _certifyManager.PerformHubCommandWithResult(cmd);
            }
            else
            {
                var connectionId = _mgmtStateProvider.GetConnectionIdForInstance(instanceId);

                if (connectionId == null)
                {
                    _log.LogError("Instance connection info not known for {instanceId}, cannot send command {cmdId} {cmdType} to instance.", instanceId, cmd.CommandId, cmd.CommandType);
                    return null;
                }

                _mgmtStateProvider.AddAwaitedCommandRequest(cmd);

                try
                {
                    await _mgmtHubContext.Clients.Client(connectionId).SendCommandRequest(cmd);
                }
                catch (Exception ex)
                {
                    _mgmtStateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);
                    _log.LogWarning(ex, "Failed to send command {cmdId} {cmdType} to instance {instanceId}.", cmd.CommandId, cmd.CommandType, instanceId);
                    return null;
                }

                return await _mgmtStateProvider.ConsumeAwaitedCommandResult(cmd, timeout, cancellationToken);
            }
        }

        /// <summary>
        /// Sends a command request to the target instance without waiting for a response.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="cmd">The command request to send.</param>
        /// <param name="isOptionallyAwaited">if true, command will be added to awaited command requests as we may or may not get a result later</param>
        /// 
        private async Task SendCommandWithNoResult(string instanceId, InstanceCommandRequest cmd, bool isOptionallyAwaited = false)
        {
            if (_certifyManager != null && instanceId == _mgmtStateProvider.GetManagementHubInstanceId())
            {
                // run on the in-process instance without waiting, as for a remote instance. A command such as a
                // certificate order can take minutes, longer than a proxy in front of the hub holds an API call open.
                var certifyManager = _certifyManager;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await certifyManager.PerformHubCommandWithResult(cmd);
                    }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Hub instance command {cmdId} {cmdType} failed.", cmd.CommandId, cmd.CommandType);
                    }
                });
            }
            else
            {
                var connectionId = _mgmtStateProvider.GetConnectionIdForInstance(instanceId);

                if (connectionId == null)
                {
                    throw new Exception("Instance connection info not known, cannot send commands to instance.");
                }

                if (isOptionallyAwaited)
                {
                    _mgmtStateProvider.AddAwaitedCommandRequest(cmd);
                }

                try
                {
                    await _mgmtHubContext.Clients.Client(connectionId).SendCommandRequest(cmd);
                }
                catch
                {
                    if (isOptionallyAwaited)
                    {
                        _mgmtStateProvider.RemoveAwaitedCommandRequest(cmd.CommandId);
                    }

                    throw;
                }
            }
        }

        private static InstanceCommandRequest CreateRejoinCommand(HubJoiningClientSecret joiningCredential)
        {
            return new InstanceCommandRequest(ManagementHubCommands.RejoinManagementHub)
            {
                Value = JsonSerializer.Serialize(new ManagementHubRejoinRequest
                {
                    JoiningCredential = new HubJoiningClientSecret
                    {
                        Url = joiningCredential.Url,
                        ClientId = joiningCredential.ClientId,
                        Secret = joiningCredential.Secret
                    },
                    ReissueRequestAuthSecret = true
                })
            };
        }

        private async Task<ActionResult<HubJoiningClientSecret>> ResolveLatestJoiningCredential(string instanceId, AuthContext? currentAuthContext)
        {
            if (_certifyManager == null)
            {
                return new ActionResult<HubJoiningClientSecret>("Management hub instance is unavailable.", false);
            }

            var instance = await _certifyManager.GetHubManagedInstance(instanceId);

            var accessControl = await _certifyManager.GetCurrentAccessControl();
            var latestToken = await accessControl.GetLatestManagedInstanceJoiningKey(currentAuthContext?.UserId ?? StandardSecurityPrincipals.System, instance?.JoiningSecurityPrincipalId);

            if (latestToken == null)
            {
                return new ActionResult<HubJoiningClientSecret>("No active management hub joining key could be resolved for this instance.", false);
            }

            return new ActionResult<HubJoiningClientSecret>(
                "Latest management hub joining key resolved.",
                true,
                new HubJoiningClientSecret
                {
                    ClientId = latestToken.ClientId,
                    Secret = latestToken.Secret
                });
        }

        /// <summary>
        /// Performs an instance command task and returns the result deserialized to the specified type.
        /// </summary>
        /// <typeparam name="T">The type to which the command result should be deserialized.</typeparam>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="args">The key value pair arguments to send with the command.</param>
        /// <param name="commandType">The command type identifier.</param>
        /// <param name="timeout">How long to wait for a remote instance to respond, the default wait if not given.</param>
        /// <returns>The deserialized result as type <typeparamref name="T"/> if available; otherwise, default.</returns>
        private async Task<T?> PerformInstanceCommandTaskWithResult<T>(string instanceId, KeyValuePair<string, string>[] args, string commandType, TimeSpan? timeout = null)
        {
            return (await QueryInstance<T>(instanceId, args, commandType, timeout)).Value;
        }

        /// <summary>
        /// Send a query to an instance and await its reply. When there is none, the result says why: the instance is
        /// not registered with the hub, is not connected, or did not answer in time
        /// </summary>
        private async Task<InstanceQueryResult<T>> QueryInstance<T>(string instanceId, KeyValuePair<string, string>[] args, string commandType, TimeSpan? timeout = null)
        {
            // decided before sending, as an instance which disconnects while the reply is awaited was still sent the query
            var isSent = IsInstanceConnected(instanceId);

            var cmd = new InstanceCommandRequest(commandType, args)
            {
                IsResultAwaited = true
            };

            var result = await GetCommandResult(instanceId, cmd, timeout);

            if (result?.Value != null)
            {
                try
                {
                    return new(InstanceQueryOutcome.Replied, JsonSerializer.Deserialize<T>(result.Value, Certify.Shared.JsonOptions.DefaultJsonSerializerOptions), result.Message);
                }
                catch (JsonException ex)
                {
                    _log.LogWarning(ex, "Instance {instanceId} returned invalid JSON for command {cmdId} {cmdType}.", instanceId, cmd.CommandId, commandType);
                    return new(InstanceQueryOutcome.NoResponse, default, $"Instance {instanceId} returned an unreadable response for {commandType}.");
                }
            }

            if (result != null)
            {
                // a completed command always carries a value, so a reply without one is the instance reporting a failure
                _log.LogWarning("Instance {instanceId} failed command {cmdId} {cmdType}: {message}", instanceId, cmd.CommandId, commandType, result.Message);

                return new(InstanceQueryOutcome.CommandFailed, default, result.Message ?? $"Instance {instanceId} could not complete {commandType}.");
            }

            if (isSent)
            {
                _log.LogWarning("Instance {instanceId} did not reply to command {cmdId} {cmdType} in time.", instanceId, cmd.CommandId, commandType);

                return new(InstanceQueryOutcome.NoResponse, default, $"Instance {instanceId} is connected to the hub but did not respond in time. It may be busy, or its connection may have just dropped.");
            }

            if (_certifyManager != null && await _certifyManager.GetHubManagedInstance(instanceId) == null)
            {
                return new(InstanceQueryOutcome.InstanceNotRegistered, default, $"Instance {instanceId} is not registered with this hub.");
            }

            return new(InstanceQueryOutcome.InstanceNotConnected, default, $"Instance {instanceId} is not currently connected to the hub. Check the Certify service is running on that instance and that it can reach the hub.");
        }

        /// <summary>
        /// Fetches managed certificate details from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>A <see cref="ManagedCertificate"/> if found; otherwise, null.</returns>
        public async Task<ManagedCertificate?> GetManagedCertificate(string instanceId, string managedCertId, AuthContext? authContext)
        {
            return (await FetchManagedCertificate(instanceId, managedCertId)).Value;
        }

        /// <summary>
        /// Fetches managed certificate details from the target instance, or why they could not be fetched.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <returns>The <see cref="ManagedCertificate"/> when the instance holds it, otherwise the reason it was not returned.</returns>
        public async Task<InstanceQueryResult<ManagedCertificate>> FetchManagedCertificate(string instanceId, string managedCertId)
        {
            // get managed cert via local api or via management hub

            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCertId", managedCertId)
                    };

            var result = await QueryInstance<ManagedCertificate>(instanceId, args, ManagementHubCommands.GetManagedItem);

            if (!result.IsReplied)
            {
                return result;
            }

            // the instance answers with nothing when it holds no item with this id
            if (result.Value == null)
            {
                return result with
                {
                    Outcome = InstanceQueryOutcome.ItemNotFound,
                    Message = $"Managed certificate {managedCertId} was not found on instance {instanceId}. It may have been removed from that instance."
                };
            }

            // update local cache
            _mgmtStateProvider.UpdateCachedManagedInstanceItem(instanceId, result.Value);

            return result;
        }

        /// <summary>
        /// Issue request for updated status summary from this instance
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="currentAuthContext"></param>
        /// <returns></returns>
        public async Task RefreshManagedCertificateSummary(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                 new("instanceId", instanceId)
             };

            var result = await PerformInstanceCommandTaskWithResult<StatusSummary?>(instanceId, args, ManagementHubCommands.GetStatusSummary);
            if (result != null)
            {
                _mgmtStateProvider.UpdateInstanceStatusSummary(instanceId, result);
            }
        }

        /// <summary>
        /// Refreshes the collection of managed items for the specified instance.
        /// </summary>
        /// <param name="instanceId">The unique identifier of the instance whose managed items are to be refreshed. Cannot be null or empty.</param>
        /// <param name="currentAuthContext">The authentication context to use for the operation. If null, the default authentication context is applied.</param>
        /// <returns>True if the instance sent its items, false if it did not respond in time.</returns>
        public async Task<bool> RefreshInstanceManagedItems(string instanceId, AuthContext? currentAuthContext)
        {
            var changeSequence = _mgmtStateProvider.GetItemChangeSequence();

            // an instance with many items can take a while to send them all
            var result = await PerformInstanceCommandTaskWithResult<ManagedInstanceItems>(instanceId, [], ManagementHubCommands.GetManagedItems, TimeSpan.FromSeconds(60));

            if (result?.Items == null)
            {
                return false;
            }

            _mgmtStateProvider.UpdateInstanceItemInfo(instanceId, result.Items, changeSequence);

            // the items name their CA by id, and custom CAs are defined on the instance, so fetch its CA titles too
            var certificateAuthorities = await PerformInstanceCommandTaskWithResult<List<CertificateAuthority>>(instanceId, [], ManagementHubCommands.GetCertificateAuthorities);

            if (certificateAuthorities != null)
            {
                _mgmtStateProvider.UpdateInstanceCertificateAuthorities(instanceId, certificateAuthorities);
            }

            return true;
        }

        public ICollection<ManagedInstanceInfo> GetConnectedInstances()
        {
            return _mgmtStateProvider.GetConnectedInstances();
        }

        /// <summary>
        /// True if commands can be sent to the instance, which is always the case for the hub's own instance
        /// </summary>
        public bool IsInstanceConnected(string instanceId)
        {
            return (_certifyManager != null && instanceId == _mgmtStateProvider.GetManagementHubInstanceId())
                || _mgmtStateProvider.GetConnectionIdForInstance(instanceId) != null;
        }

        public ConcurrentDictionary<string, ManagedInstanceItems> GetManagedInstanceItems()
        {
            return _mgmtStateProvider.GetManagedInstanceItems();
        }

        /// <summary>
        /// The hub's cached copy of a managed item, as its instance last reported it, or null when it is not cached
        /// </summary>
        public ManagedCertificate? GetCachedManagedCertificate(string instanceId, string managedCertId)
        {
            return _mgmtStateProvider.GetManagedInstanceItems().TryGetValue(instanceId, out var instanceItems)
                ? instanceItems.Items?.FirstOrDefault(i => string.Equals(i.Id, managedCertId, StringComparison.OrdinalIgnoreCase))
                : null;
        }

        /// <summary>
        /// Exports a managed certificate from the target instance in the specified format.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="format">The export format (e.g. PFX, PEM).</param>
        /// <param name="strictExport"></param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>An <see cref="ActionResult{T}"/> that wraps the exported certificate as a byte array, or why it was not exported.</returns>
        public async Task<ActionResult<byte[]?>> ExportCertificate(string instanceId, string managedCertId, string format, bool? strictExport, AuthContext? authContext)
        {
            var result = await FetchCertificateExport(instanceId, managedCertId, format, strictExport);

            return result.Value ?? new ActionResult<byte[]?>(result.Message ?? "The instance did not return the certificate export.", false);
        }

        /// <summary>
        /// Exports a managed certificate from the target instance in the specified format, or says why the instance did
        /// not answer.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="format">The export format (e.g. PFX, PEM).</param>
        /// <param name="strictExport"></param>
        /// <returns>The instance's export result, or the reason there is none.</returns>
        public async Task<InstanceQueryResult<ActionResult<byte[]?>>> FetchCertificateExport(string instanceId, string managedCertId, string format, bool? strictExport)
        {
            // get managed cert via local api or via management hub

            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCertId", managedCertId),
                        new("format", format),
                        new("strictExport", strictExport?.ToString() ?? string.Empty)
                    };

            return await QueryInstance<ActionResult<byte[]?>>(instanceId, args, ManagementHubCommands.ExportCertificate);
        }

        /// <summary>
        /// Adds or updates a managed certificate on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCert">The managed certificate to add or update.</param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>The updated <see cref="ManagedCertificate"/>, or why it was not saved.</returns>
        public async Task<ActionResult<ManagedCertificate>> UpdateManagedCertificate(string instanceId, ManagedCertificate managedCert, AuthContext? authContext)
        {
            // update managed cert via management hub

            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCert", JsonSerializer.Serialize(managedCert))
                    };

            var isNewItem = string.IsNullOrWhiteSpace(managedCert.Id) || GetCachedManagedCertificate(instanceId, managedCert.Id) == null;

            // decided before sending, as an instance which disconnects while the save is awaited may still apply it
            var isSent = IsInstanceConnected(instanceId);

            var cmd = new InstanceCommandRequest(ManagementHubCommands.UpdateManagedItem, args) { IsResultAwaited = true };
            var commandResult = await GetCommandResult(instanceId, cmd, ManagedItemWriteTimeout);

            var result = commandResult?.Value != null
                ? JsonSerializer.Deserialize<ManagedCertificate?>(commandResult.Value, Certify.Shared.JsonOptions.DefaultJsonSerializerOptions)
                : null;

            if (result == null)
            {
                return new ActionResult<ManagedCertificate>(commandResult?.Message ?? GetManagedItemSaveFailure(isSent), false);
            }

            _mgmtStateProvider.UpdateCachedManagedInstanceItem(instanceId, result);

            if (_activity != null && !string.IsNullOrWhiteSpace(result.Id))
            {
                await _activity.ItemChangedAsync(instanceId, result.Id, result.Name, isNewItem ? ActivityEventTypes.ItemAdded : ActivityEventTypes.ItemUpdated, authContext);
            }

            return new ActionResult<ManagedCertificate>("Saved", true, result);
        }

        /// <summary>
        /// Why an instance which did not give a reason did not return the managed certificate it was asked to save
        /// </summary>
        private static string GetManagedItemSaveFailure(bool isSent)
        {
            return isSent
                ? "The instance did not confirm the save in time. It may still be saved, so check the certificate before trying again."
                : "The instance is not connected to the hub, so the changes were not saved.";
        }

        /// <summary>
        /// Removes a managed certificate from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier to remove.</param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the removal was successful.</returns>
        public async Task<ActionResult> RemoveManagedCertificate(string instanceId, string managedCertId, AuthContext authContext)
        {
            // delete managed cert via management hub

            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCertId", managedCertId)
                    };

            var removedTitle = GetCachedManagedCertificate(instanceId, managedCertId)?.Name;

            // decided before sending, as an instance which disconnects while the removal is awaited may still apply it
            var isSent = IsInstanceConnected(instanceId);

            var result = await PerformInstanceCommandTaskWithResult<ActionResult>(instanceId, args, ManagementHubCommands.RemoveManagedItem, ManagedItemWriteTimeout);

            if (result == null)
            {
                return new ActionResult(isSent
                    ? "The instance did not respond in time. The managed certificate may still be removed."
                    : "The instance is not connected to the hub, so the managed certificate was not removed.", false);
            }

            if (result.IsSuccess)
            {
                // recorded while the item is still known, so it can be decided who may see the removal
                if (_activity != null)
                {
                    await _activity.ItemChangedAsync(instanceId, managedCertId, removedTitle, ActivityEventTypes.ItemRemoved, authContext);
                }

                _mgmtStateProvider.DeleteCachedManagedInstanceItem(instanceId, managedCertId);
                await RemoveHubItemTagsForItem(TaggedItemTypes.ManagedCertificate, managedCertId, instanceId);
            }

            return result;
        }

        /// <summary>
        /// Gets a summary of the statuses of all managed certificates.
        /// </summary>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A <see cref="StatusSummary"/> summarizing certificate statuses.</returns>
        public async Task<StatusSummary> GetManagedCertificateSummary(AuthContext? currentAuthContext)
        {
            var allSummary = _mgmtStateProvider.GetManagedInstanceStatusSummaries();
            var sum = new StatusSummary();

            // summarize info for each instance, skipping temporary instance reports from initial connections etc
            foreach (var item in allSummary.Where(i => i.Value != null && i.Key == i.Value.InstanceId))
            {
                if (item.Value != null && item.Key == item.Value.InstanceId)
                {
                    sum.Total += item.Value.Total;
                    sum.Error += item.Value.Error;
                    sum.Warning += item.Value.Warning;
                    sum.AwaitingUser += item.Value.AwaitingUser;
                    sum.Healthy += item.Value.Healthy;
                    sum.NoCertificate += item.Value.NoCertificate;
                    sum.InvalidConfig += item.Value.InvalidConfig;
                    sum.ExternallyManaged += item.Value.ExternallyManaged;
                    sum.TotalDomains += item.Value.TotalDomains;
                }
            }

            return await Task.FromResult(sum);
        }

        /// <summary>
        /// Gets a summary of the statuses of all managed certificates.
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A <see cref="StatusSummary"/> summarizing certificate statuses.</returns>
        public async Task<StatusSummary?> GetManagedCertificateSummary(string instanceId, AuthContext? currentAuthContext)
        {
            var summary = _mgmtStateProvider.GetManagedInstanceStatusSummary(instanceId);

            return await Task.FromResult(summary);
        }

        /// <summary>
        /// Retrieves the certificate authorities from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="CertificateAuthority"/> objects, or null if none found.</returns>
        public async Task<ICollection<CertificateAuthority>?> GetCertificateAuthorities(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId)
                    };

            var result = await PerformInstanceCommandTaskWithResult<ICollection<CertificateAuthority>>(instanceId, args, ManagementHubCommands.GetCertificateAuthorities);

            if (result != null)
            {
                _mgmtStateProvider.UpdateInstanceCertificateAuthorities(instanceId, result);
            }

            return result;
        }

        /// <summary>
        /// CA titles keyed by CA id, as the instance last reported them, or null if it has not reported them
        /// </summary>
        public IReadOnlyDictionary<string, string>? GetInstanceCertificateAuthorityTitles(string instanceId)
        {
            return _mgmtStateProvider.GetInstanceCertificateAuthorityTitles(instanceId);
        }

        /// <summary>
        /// Updates a certificate authority on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="certificateAuthority">The certificate authority to update.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the update succeeded.</returns>
        public async Task<ActionResult?> UpdateCertificateAuthority(string instanceId, CertificateAuthority certificateAuthority, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("certificateAuthority", JsonSerializer.Serialize(certificateAuthority))
                    };

            return await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.UpdateCertificateAuthority);
        }

        /// <summary>
        /// Removes a certificate authority from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="caId">The certificate authority identifier to remove.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the removal succeeded.</returns>
        public async Task<ActionResult?> RemoveCertificateAuthority(string instanceId, string caId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("id", caId)
                    };

            return await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.RemoveCertificateAuthority);
        }

        /// <summary>
        /// Retrieves ACME accounts from the target instance. The account private key and EAB key are only used by the
        /// instance itself, so they are removed before the accounts are returned, including from instances which still
        /// send them.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="AccountDetails"/> objects, or null if none found.</returns>
        public async Task<ICollection<AccountDetails>?> GetAcmeAccounts(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId)
                    };

            var accounts = await PerformInstanceCommandTaskWithResult<ICollection<AccountDetails>>(instanceId, args, ManagementHubCommands.GetAcmeAccounts);

            foreach (var account in accounts ?? [])
            {
                account.ClearSecrets();
            }

            return accounts;
        }

        /// <summary>
        /// Adds an ACME account to the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="registration">The contact registration details for the ACME account.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the operation succeeded.</returns>
        public async Task<ActionResult?> AddAcmeAccount(string instanceId, ContactRegistration registration, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("registration", JsonSerializer.Serialize(registration))
                    };

            // registration calls out to the certificate authority, which can take far longer than the default wait. This
            // stays under the UI's 100 second HTTP timeout so the caller is always told the outcome.
            var result = await QueryInstance<ActionResult>(instanceId, args, ManagementHubCommands.AddAcmeAccount, TimeSpan.FromSeconds(90));

            return result.Value ?? new ActionResult(result.Message ?? "The instance did not confirm that the account was added.", false);
        }

        /// <summary>
        /// Updates an existing ACME account on the target instance (title and/or contact email).
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key identifying the ACME account.</param>
        /// <param name="registration">The updated account details.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the update succeeded.</returns>
        public async Task<ActionResult?> UpdateAcmeAccount(string instanceId, string storageKey, ContactRegistration registration, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("storageKey", storageKey),
                        new("registration", JsonSerializer.Serialize(registration))
                    };

            // changing contact email calls out to the certificate authority
            var result = await QueryInstance<ActionResult>(instanceId, args, ManagementHubCommands.UpdateAcmeAccount, TimeSpan.FromSeconds(90));

            return result.Value ?? new ActionResult(result.Message ?? "The instance did not confirm that the account was updated. It may need to be updated to support editing ACME accounts.", false);
        }

        /// <summary>
        /// Rolls over the key of an existing ACME account on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key identifying the ACME account.</param>
        /// <param name="request">The key change parameters (optional custom PEM key or target key type).</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the key change succeeded.</returns>
        public async Task<ActionResult?> ChangeAcmeAccountKey(string instanceId, string storageKey, AccountKeyChangeRequest request, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("storageKey", storageKey),
                        new("request", JsonSerializer.Serialize(request ?? new AccountKeyChangeRequest()))
                    };

            // account key rollover calls out to the certificate authority
            var result = await QueryInstance<ActionResult>(instanceId, args, ManagementHubCommands.ChangeAcmeAccountKey, TimeSpan.FromSeconds(90));

            return result.Value ?? new ActionResult(result.Message ?? "The instance did not confirm that the account key was changed. It may need to be updated to support ACME account key rollover.", false);
        }

        /// <summary>
        /// Removes an ACME account from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key identifying the ACME account.</param>
        /// <param name="deactivate">A boolean indicating whether to deactivate the account.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the removal succeeded.</returns>
        public async Task<ActionResult?> RemoveAcmeAccount(string instanceId, string storageKey, bool deactivate, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("storageKey", storageKey),
                        new("deactivate", deactivate.ToString())
                    };

            var result = await QueryInstance<ActionResult>(instanceId, args, ManagementHubCommands.RemoveAcmeAccount);

            // an instance which does not reply still gets a result, with the reason, rather than an empty response
            return result.Value ?? new ActionResult(result.Message ?? "The instance did not confirm that the account was removed.", false);
        }

        /// <summary>
        /// Fetches an ACME account from the target instance with its account key, to add the same account to another instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key identifying the ACME account.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>The account with its account key, or why it was not returned.</returns>
        public async Task<AcmeAccountExportResult> ExportAcmeAccount(string instanceId, string storageKey, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("storageKey", storageKey)
                    };

            var result = await QueryInstance<AcmeAccountExportResult>(instanceId, args, ManagementHubCommands.ExportAcmeAccount);

            // an instance which does not know this command replies with no value
            return result.Value ?? new AcmeAccountExportResult { IsSuccess = false, Message = result.Message ?? "The instance did not return the account. It may need to be updated to support account export." };
        }

        /// <summary>
        /// Retrieves challenge provider definitions from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="ChallengeProviderDefinition"/> objects, or null if none found.</returns>
        public async Task<ICollection<ChallengeProviderDefinition>?> GetChallengeProviders(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId)
                    };
            return await PerformInstanceCommandTaskWithResult<ICollection<ChallengeProviderDefinition>>(instanceId, args, ManagementHubCommands.GetChallengeProviders);
        }

        /// <summary>
        /// Retrieves deployment provider definitions from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="DeploymentProviderDefinition"/> objects, or null if none found.</returns>
        public async Task<ICollection<DeploymentProviderDefinition>?> GetDeploymentProviders(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId)
                    };
            return await PerformInstanceCommandTaskWithResult<ICollection<DeploymentProviderDefinition>>(instanceId, args, ManagementHubCommands.GetDeploymentProviders);
        }

        /// <summary>
        /// Retrieves a deployment provider definition from the target instance, including dynamic parameters.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="id">The deployment provider identifier.</param>
        /// <param name="config">The current deployment task configuration.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A <see cref="DeploymentProviderDefinition"/> if found; otherwise, null.</returns>
        public async Task<DeploymentProviderDefinition?> GetDeploymentProviderDefinition(string instanceId, string id, Certify.Config.DeploymentTaskConfig config, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("id", id),
                        new("config", JsonSerializer.Serialize(config))
                    };
            return await PerformInstanceCommandTaskWithResult<DeploymentProviderDefinition>(instanceId, args, ManagementHubCommands.GetDeploymentProviderDefinition);
        }

        /// <summary>
        /// Validates a deployment task configuration on the target instance, using the task provider's own checks.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="info">The managed certificate (which may not be saved yet) and the task configuration to validate.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>The validation results; any result which is not a success describes a problem with the task.</returns>
        public async Task<ICollection<ActionResult>?> ValidateDeploymentTask(string instanceId, Certify.Models.Utils.DeploymentTaskValidationInfo info, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("info", JsonSerializer.Serialize(info))
                    };
            return await PerformInstanceCommandTaskWithResult<ICollection<ActionResult>>(instanceId, args, ManagementHubCommands.ValidateDeploymentTask);
        }

        /// <summary>
        /// Executes a deployment task for the specified managed certificate on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertificateId">The managed certificate identifier.</param>
        /// <param name="taskId">The deployment task identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="ActionStep"/> objects representing the deployment steps, or null if none found.</returns>
        public async Task<ICollection<ActionStep>?> ExecuteDeploymentTask(string instanceId, string managedCertificateId, string taskId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("managedCertificateId", managedCertificateId),
                        new("taskId", taskId)
                };

            if (_activity != null)
            {
                var taskName = GetCachedManagedCertificate(instanceId, managedCertificateId)?
                    .PostRequestTasks?.FirstOrDefault(t => t.Id == taskId)?.TaskName;

                await _activity.ItemChangedAsync(instanceId, managedCertificateId, null, ActivityEventTypes.ItemTaskExecuted, currentAuthContext,
                    detail: string.IsNullOrWhiteSpace(taskName) ? null : $"Task \"{taskName}\"");
            }

            var result = await QueryInstance<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.ExecuteDeploymentTask);

            if (result.Value != null)
            {
                return result.Value;
            }

            if (result.Outcome is InstanceQueryOutcome.InstanceNotRegistered or InstanceQueryOutcome.InstanceNotConnected)
            {
                // the instance was never sent the task, so there is no run to wait for
                return new List<ActionStep> { new ActionStep("Task Not Run", result.Message ?? "The instance could not be reached to run the task.", hasError: true) };
            }

            if (result.Outcome == InstanceQueryOutcome.CommandFailed)
            {
                return new List<ActionStep> { new ActionStep("Task Failed", result.Message ?? "The instance could not run the task.", hasError: true) };
            }

            // a deployment task may take more time to execute than the hub waits for a reply. The task carries on, and
            // the instance stores its outcome against the task, so the caller is told it has not finished yet.
            return new List<ActionStep>
            {
                new ActionStep("Task Still Running", "The deployment task is still running and took longer than the default wait time. Check logs for task status.", hasError: false)
                {
                    Key = ActionStep.TaskStillRunningKey
                }
            };
        }

        /// <summary>
        /// Retrieves the DNS zones available for the specified provider and credential on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="providerTypeId">The provider type identifier.</param>
        /// <param name="credentialId">The credential identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="DnsZone"/> objects, or null if none found.</returns>
        public async Task<DnsZoneQueryResult?> GetDnsZones(string instanceId, string providerTypeId, string credentialId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId),
                        new("providerTypeId", providerTypeId),
                        new("credentialId", credentialId)
                    };

            return await PerformInstanceCommandTaskWithResult<DnsZoneQueryResult>(instanceId, args, ManagementHubCommands.GetDnsZones);
        }

        /// <summary>
        /// Retrieves stored credentials from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="StoredCredential"/> objects, or null if none found.</returns>
        public async Task<ICollection<StoredCredential>?> GetStoredCredentials(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId)
                    };

            return await PerformInstanceCommandTaskWithResult<ICollection<StoredCredential>>(instanceId, args, ManagementHubCommands.GetStoredCredentials);
        }

        /// <summary>
        /// Updates a stored credential on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="item">The stored credential to update.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the update succeeded.</returns>
        public async Task<ActionResult?> UpdateStoredCredential(string instanceId, StoredCredential item, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("item", JsonSerializer.Serialize(item))
                    };

            return await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.UpdateStoredCredential);
        }

        /// <summary>
        /// Removes a stored credential from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key of the credential to remove.</param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the removal succeeded.</returns>
        public async Task<ActionResult?> RemoveStoredCredential(string instanceId, string storageKey, AuthContext authContext)
        {
            // delete stored credential via management hub

            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("storageKey",storageKey)
                    };

            var result = await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.RemoveStoredCredential);

            if (result?.IsSuccess == true)
            {
                await RemoveHubItemTagsForItem(TaggedItemTypes.StoredCredential, storageKey, instanceId);
            }

            return result;
        }

        /// <summary>
        /// An item has been removed from an instance, so remove the hub tags which applied to it there. A tag recorded for
        /// another instance belongs to an item on that instance under the same id, and a tag recorded without an instance
        /// is kept while another instance still holds a managed item with that id.
        /// </summary>
        private async Task RemoveHubItemTagsForItem(string itemType, string itemId, string instanceId)
        {
            if (string.IsNullOrWhiteSpace(itemType) || string.IsNullOrWhiteSpace(itemId) || _certifyManager == null)
            {
                return;
            }

            var tags = await _certifyManager.GetAllHubItemTags(itemTypeId: itemType);

            var heldElsewhere = itemType == TaggedItemTypes.ManagedCertificate
                && GetManagedInstanceItems().Values.Any(i =>
                    !string.Equals(i.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)
                    && i.Items?.Any(item => string.Equals(item.Id, itemId, StringComparison.OrdinalIgnoreCase)) == true);

            var tagsToRemove = tags?
                .Where(t => string.Equals(t.TaggedItemId, itemId, StringComparison.OrdinalIgnoreCase))
                .Where(t => string.IsNullOrWhiteSpace(t.InstanceId)
                    ? !heldElsewhere
                    : string.Equals(t.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Id)
                .ToList();

            if (tagsToRemove?.Any() == true)
            {
                await _certifyManager.RemoveHubItemTags(tagsToRemove);
            }
        }

        /// <summary>
        /// Unlocks (decrypts and fetches) a stored credential from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key of the credential to unlock.</param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>An <see cref="StoredCredentialUnlockResult"/> decrypted stored credential result.</returns>
        public async Task<StoredCredentialUnlockResult?> UnlockStoredCredential(string instanceId, string storageKey, AuthContext authContext)
        {
            // return populated stored credential via management hub

            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("storageKey",storageKey)
                    };

            return await PerformInstanceCommandTaskWithResult<StoredCredentialUnlockResult?>(instanceId, args, ManagementHubCommands.UnlockStoredCredential);
        }

        /// <summary>
        /// Gets the storage keys of the stored credentials a stored credential on the target instance takes secret values from.
        /// An instance which does not support linked secrets returns none.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="storageKey">The storage key of the credential.</param>
        /// <param name="authContext">The authentication context.</param>
        public async Task<List<string>> GetStoredCredentialLinks(string instanceId, string storageKey, AuthContext? authContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("storageKey",storageKey)
                    };

            return await PerformInstanceCommandTaskWithResult<List<string>?>(instanceId, args, ManagementHubCommands.GetStoredCredentialLinks) ?? [];
        }

        /// <summary>
        /// Retrieves the log entries of a managed certificate from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="maxLines">The maximum number of log lines to retrieve.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An array of <see cref="LogItem"/> objects representing the log entries.</returns>
        public async Task<LogItem[]> GetItemLog(string instanceId, string managedCertId, int maxLines, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCertId",managedCertId),
                        new("limit",maxLines.ToString())
                    };

            return await PerformInstanceCommandTaskWithResult<LogItem[]>(instanceId, args, ManagementHubCommands.GetManagedItemLog) ?? [];
        }

        /// <summary>
        /// Tests the configuration of a managed certificate on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCert">The managed certificate to test.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A list of status messages detailing the result of the configuration test.</returns>
        internal async Task<List<StatusMessage>> TestManagedCertificateConfiguration(string instanceId, ManagedCertificate managedCert, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCert",JsonSerializer.Serialize(managedCert))
                    };

            // tests call out to web servers and DNS APIs, which can take far longer than the default wait. This stays under
            // the UI's 100 second HTTP timeout so the caller is always told the outcome.
            var results = await PerformInstanceCommandTaskWithResult<List<StatusMessage>>(instanceId, args, ManagementHubCommands.TestManagedItemConfiguration, TimeSpan.FromSeconds(90));

            return results ?? [new StatusMessage
            {
                IsOK = false,
                Message = "The instance did not return test results in time. The test may still be running, check the certificate log for its outcome."
            }];
        }

        /// <summary>
        /// Retrieves a preview of the renewal actions for a managed certificate.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCert">The managed certificate for which to get preview actions.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A list of <see cref="ActionStep"/> objects representing the renewal preview actions.</returns>
        internal async Task<List<ActionStep>> GetPreviewActions(string instanceId, ManagedCertificate managedCert, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCert",JsonSerializer.Serialize(managedCert))
                    };

            return await PerformInstanceCommandTaskWithResult<List<ActionStep>>(instanceId, args, ManagementHubCommands.GetManagedItemRenewalPreview) ?? [];
        }

        /// <summary>
        /// Performs a certificate request for the specified managed certificate on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        internal async Task PerformManagedCertificateRequest(string instanceId, string managedCertId, AuthContext? currentAuthContext)
        {
            var cmd = await CreateManagedCertificateRequestCommand(instanceId, managedCertId, currentAuthContext);

            await SendCommandWithNoResult(instanceId, cmd);
        }

        /// <summary>
        /// Performs a certificate request for the specified managed certificate on the target instance, and waits for it to finish.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <param name="cancellationToken">Token used to cancel waiting for the certificate request.</param>
        internal async Task PerformManagedCertificateRequestAndWait(string instanceId, string managedCertId, AuthContext? currentAuthContext, CancellationToken cancellationToken = default)
        {
            var cmd = await CreateManagedCertificateRequestCommand(instanceId, managedCertId, currentAuthContext);
            cmd.IsResultAwaited = true;

            // an order can wait on challenge validation for some time
            await GetCommandResult(instanceId, cmd, TimeSpan.FromMinutes(10), cancellationToken);
        }

        private async Task<InstanceCommandRequest> CreateManagedCertificateRequestCommand(string instanceId, string managedCertId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("managedCertId",managedCertId)
                    };

            // recorded before the command is sent, so the run which follows is credited to whoever asked for it
            if (_activity != null)
            {
                await _activity.ItemChangedAsync(instanceId, managedCertId, null, ActivityEventTypes.ItemRequested, currentAuthContext);
            }

            return new InstanceCommandRequest(ManagementHubCommands.PerformManagedItemRequest, args);
        }

        internal async Task<ManagedCertificate?> ResetManagedItemStatus(string instanceId, string managedCertId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                 new("instanceId", instanceId) ,
                 new("managedCertId",managedCertId)
             };

            var result = await PerformInstanceCommandTaskWithResult<ManagedCertificate?>(instanceId, args, ManagementHubCommands.ResetManagedItemStatus);

            if (result != null && _activity != null)
            {
                await _activity.ItemChangedAsync(instanceId, managedCertId, result.Name, ActivityEventTypes.ItemStatusReset, currentAuthContext);
            }

            return result;
        }

        /// <summary>
        /// Revokes the current certificate for a managed certificate with its certificate authority, on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="managedCertId">The managed certificate identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>The outcome of the revocation, or null if the instance did not respond.</returns>
        internal async Task<StatusMessage?> RevokeManagedItemCertificate(string instanceId, string managedCertId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                 new("instanceId", instanceId) ,
                 new("managedCertId",managedCertId)
             };

            // revocation calls out to the certificate authority, which can take far longer than the default wait
            var result = await PerformInstanceCommandTaskWithResult<StatusMessage?>(instanceId, args, ManagementHubCommands.RevokeManagedItemCertificate, TimeSpan.FromSeconds(60));

            if (result?.IsOK == true && _activity != null)
            {
                await _activity.ItemChangedAsync(instanceId, managedCertId, null, ActivityEventTypes.ItemRevoked, currentAuthContext);
            }

            return result;
        }

        /// <summary>
        /// Performs an import operation on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="importRequest">The import request details.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A list of <see cref="ActionStep"/> objects representing the import process outcomes.</returns>
        internal async Task<List<ActionStep>> PerformInstanceImport(string instanceId, ImportRequest importRequest, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("importRequest", JsonSerializer.Serialize(importRequest))
                    };

            return await PerformInstanceCommandTaskWithResult<List<ActionStep>>(instanceId, args, ManagementHubCommands.PerformImport) ?? [];
        }

        /// <summary>
        /// Performs an export operation on the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="exportRequest">The export request details.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ImportExportPackage"/> containing the exported configuration.</returns>
        internal async Task<ImportExportPackage?> PerformInstanceExport(string instanceId, ExportRequest exportRequest, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                        new("instanceId", instanceId) ,
                        new("exportRequest", JsonSerializer.Serialize(exportRequest))
                    };

            return await PerformInstanceCommandTaskWithResult<ImportExportPackage>(instanceId, args, ManagementHubCommands.PerformExport);
        }

        /// <summary>
        /// Retrieves System Status items from the target instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A collection of <see cref="ActionStep"/> objects, or null if none found.</returns>
        public async Task<ICollection<ActionStep>?> GetInstanceStatusItems(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                     new("instanceId", instanceId)
                 };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.GetSystemStatusItems);
        }

        public async Task<ICollection<SystemLogFileInfo>> GetSystemLogFiles(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                     new("instanceId", instanceId)
                 };

            return await PerformInstanceCommandTaskWithResult<ICollection<SystemLogFileInfo>>(instanceId, args, ManagementHubCommands.GetSystemLogFiles) ?? [];
        }

        public async Task<string[]> GetSystemLog(string instanceId, string logName, int maxLines, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                     new("instanceId", instanceId),
                     new("logName", logName),
                     new("limit", maxLines.ToString())
                 };

            return await PerformInstanceCommandTaskWithResult<string[]>(instanceId, args, ManagementHubCommands.GetSystemLog) ?? [];
        }

        public async Task<ICollection<ProviderDefinition>?> GetDataStoreProviders(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId)
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ProviderDefinition>>(instanceId, args, ManagementHubCommands.GetDataStoreProviders);
        }

        public async Task<ICollection<DataStoreConnection>?> GetDataStores(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId)
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<DataStoreConnection>>(instanceId, args, ManagementHubCommands.GetDataStores);
        }

        public async Task<ICollection<ActionStep>?> TestDataStore(string instanceId, DataStoreConnection dataStore, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId),
                new("dataStore", JsonSerializer.Serialize(dataStore))
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.TestDataStore) ?? [];
        }

        public async Task<ICollection<ActionStep>?> ApplyDataStoreSchemaMigrations(string instanceId, DataStoreConnection dataStore, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId),
                new("dataStore", JsonSerializer.Serialize(dataStore))
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.ApplyDataStoreSchemaMigrations) ?? [];
        }

        public async Task<ICollection<ActionStep>?> UpdateDataStore(string instanceId, DataStoreConnection dataStore, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId),
                new("dataStore", JsonSerializer.Serialize(dataStore))
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.UpdateDataStore) ?? [];
        }

        public async Task<ICollection<ActionStep>?> SetDefaultDataStore(string instanceId, string dataStoreId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId),
                new("dataStoreId", dataStoreId)
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.SetDefaultDataStore) ?? [];
        }

        public async Task<ICollection<ActionStep>?> CopyDataStoreToTarget(string instanceId, string sourceId, string destId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId),
                new("sourceId", sourceId),
                new("destId", destId)
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.CopyDataStoreToTarget) ?? [];
        }

        public async Task<ICollection<ActionStep>?> RemoveDataStore(string instanceId, string dataStoreId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId),
                new("dataStoreId", dataStoreId)
            };

            return await PerformInstanceCommandTaskWithResult<ICollection<ActionStep>>(instanceId, args, ManagementHubCommands.RemoveDataStore) ?? [];
        }

        /// <summary>
        /// Retrieves the service configuration for the specified instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>A <see cref="ServiceConfig"/> object containing the service configuration, or null if not found.</returns>
        public async Task<ServiceConfig?> GetServiceConfig(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
                new("instanceId", instanceId)
            };

            return await PerformInstanceCommandTaskWithResult<ServiceConfig>(instanceId, args, ManagementHubCommands.GetServiceConfig);
        }

        /// <summary>
        /// Retrieves service core settings for a specified instance asynchronously.
        /// </summary>
        /// <param name="instanceId">Identifies the specific instance for which the settings are being retrieved.</param>
        /// <param name="currentAuthContext">Provides the authentication context necessary for accessing the service settings.</param>
        /// <returns>Returns the preferences associated with the service core settings or null if not found.</returns>
        public async Task<Preferences?> GetServiceCoreSettings(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
               new("instanceId", instanceId)
            };

            return await PerformInstanceCommandTaskWithResult<Preferences>(instanceId, args, ManagementHubCommands.GetServiceCoreSettings);
        }

        /// <summary>
        /// Updates the core settings of a service instance based on provided preferences and authentication context.
        /// </summary>
        /// <param name="instanceId">Identifies the specific service instance to be updated.</param>
        /// <param name="prefs">Contains the new preferences to apply to the service instance.</param>
        /// <param name="currentAuthContext">Holds the current authentication context for authorization during the update.</param>
        /// <returns>Returns the result of the update operation, which may indicate success or failure.</returns>
        public async Task<ActionResult?> UpdateServiceCoreSettings(string instanceId, Preferences prefs, AuthContext? currentAuthContext)
        {

            prefs.ConfigDataStoreConnectionId ??= "(default)";
            prefs.FeatureFlags ??= [];

            var args = new KeyValuePair<string, string>[] {
                     new("instanceId", instanceId) ,
                     new("prefs", JsonSerializer.Serialize(prefs))
                 };

            return await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.UpdateServiceCoreSettings);
        }

        /// <summary>
        /// Updates the configuration of a specified service instance asynchronously.
        /// </summary>
        /// <param name="instanceId">Identifies the specific service instance to be updated.</param>
        /// <param name="config">Contains the new configuration settings for the service instance.</param>
        /// <param name="currentAuthContext">Represents the current authentication context for authorization checks.</param>
        /// <returns>Returns the result of the update operation, which may indicate success or failure.</returns>
        public async Task<ActionResult?> UpdateServiceConfig(string instanceId, ServiceConfig config, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
               new("instanceId", instanceId) ,
               new("config", JsonSerializer.Serialize(config))
           };

            return await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.UpdateServiceConfig);
        }

        public async Task<ManagedInstanceInfo?> GetManagedInstanceInfo(string instanceId, AuthContext? currentAuthContext)
        {
            var args = new KeyValuePair<string, string>[] {
             new("instanceId", instanceId)
         };

            var update = await PerformInstanceCommandTaskWithResult<ManagedInstanceInfo>(instanceId, args, ManagementHubCommands.GetInstanceInfo);

            return update;
        }

        public async Task<ActionResult> RegisterManagedInstanceWithDashboard(string instanceId, AuthContext? currentAuthContext)
        {
            if (_certifyManager == null)
            {
                return new ActionResult("Management hub instance is unavailable.", false);
            }

            var result = await _certifyManager.RegisterManagedInstanceWithDashboard(instanceId);

            if (!result.IsSuccess)
            {
                return result;
            }

            var queueResult = await QueueManagedInstanceStatusReportsForDashboard(instanceId);

            var updateSettingsResult = await UpdateManagedInstanceDashboardRegistration(instanceId, true, currentAuthContext);

            if (updateSettingsResult?.IsSuccess != true)
            {
                var message = "Dashboard registration completed, but enabling dashboard reporting on the instance failed.";

                if (!queueResult.IsSuccess)
                {
                    message += " Initial dashboard status report queueing also failed.";
                }

                return new ActionResult
                {
                    IsSuccess = true,
                    IsWarning = true,
                    Message = message
                };
            }

            if (!queueResult.IsSuccess)
            {
                return new ActionResult
                {
                    IsSuccess = true,
                    IsWarning = true,
                    Message = "Managed instance added to the dashboard and dashboard reporting enabled, but initial dashboard status report queueing failed."
                };
            }

            return result;
        }

        public async Task<ActionResult> RemoveManagedInstanceFromDashboard(string instanceId, AuthContext? currentAuthContext)
        {
            if (_certifyManager == null)
            {
                return new ActionResult("Management hub instance is unavailable.", false);
            }

            var result = await _certifyManager.RemoveManagedInstanceFromDashboard(instanceId);

            if (!result.IsSuccess)
            {
                return result;
            }

            var updateSettingsResult = await UpdateManagedInstanceDashboardRegistration(instanceId, false, currentAuthContext);

            if (updateSettingsResult?.IsSuccess != true)
            {
                return new ActionResult
                {
                    IsSuccess = true,
                    IsWarning = true,
                    Message = "Managed instance removed from the dashboard, but disabling dashboard reporting on the instance failed. Reconnect the instance and remove it again if it reappears."
                };
            }

            return new ActionResult("Managed instance removed from the dashboard.", true);
        }

        private async Task<ActionResult> QueueManagedInstanceStatusReportsForDashboard(string instanceId)
        {
            try
            {
                await SendCommandWithNoResult(instanceId, new InstanceCommandRequest(ManagementHubCommands.QueueAllStatusReports));
                return new ActionResult("Dashboard status reports queued.", true);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to queue dashboard status reports for managed instance {instanceId}.", instanceId);
                return new ActionResult("Initial dashboard status report queueing failed.", false);
            }
        }

        private async Task<ActionResult?> UpdateManagedInstanceDashboardRegistration(string instanceId, bool isDashboardEnabled, AuthContext? currentAuthContext)
        {
            var prefs = await GetServiceCoreSettings(instanceId, currentAuthContext);

            if (prefs == null)
            {
                return null;
            }

            prefs.IsInstanceRegistered = isDashboardEnabled;

            return await UpdateServiceCoreSettings(instanceId, prefs, currentAuthContext);
        }

        public async Task<ActionResult?> ActivateManagedLicense(string instanceId, string licenseId, AuthContext? currentAuthContext)
        {
            var licenses = await _certifyManager.GetManagedLicenses();

            var instances = _mgmtStateProvider.GetConnectedInstances();

            var license = licenses.FirstOrDefault(l => l.Id == licenseId);

            if (license == null)
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    Message = "License not found."
                };
            }

            var instance = instances.FirstOrDefault(i => i.InstanceId == instanceId);

            if (instance == null)
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    Message = "Instance not found."
                };
            }

            var licensing = new LicensingManager();

            var isHub = (instance.InstanceId == _mgmtStateProvider.GetManagementHubInstanceId());

            var instanceInfo = new RegisteredInstance
            {
                InstanceId = instanceId,
                AppVersion = instance.ClientVersion,
                AppName = instance.ClientName,
                MachineName = instance.DisplayTitle,
                OS = instance.OS
            };

            var productTypeId = 1; // CCM

            if (isHub)
            {
                productTypeId = 2; // CMH
            }

            var activationResult = await licensing.RegisterInstall(productTypeId, license.Email, license.ProductKey, instanceInfo);

            if (activationResult.IsSuccess)
            {
                activationResult.ManagedLicenceId = license.Id;

                // install activated, now apply to instance
                var args = new KeyValuePair<string, string>[] {
                    new("activation", JsonSerializer.Serialize(activationResult))
                };

                var result = await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, args, ManagementHubCommands.ApplyLicense);

                return result;
            }
            else
            {
                return new ActionResult
                {
                    IsSuccess = false,
                    Message = activationResult.Message ?? "Activation Failed"
                };
            }
        }

        /// <summary>
        /// Deactivates the managed license for the specified instance.
        /// </summary>
        /// <param name="instanceId">The target instance identifier.</param>
        /// <param name="currentAuthContext">The current authentication context.</param>
        /// <returns>An <see cref="ActionResult"/> indicating whether the deactivation succeeded.</returns>
        public async Task<ActionResult?> DeactivateManagedLicense(string instanceId, AuthContext? currentAuthContext)
        {

            var result = await PerformInstanceCommandTaskWithResult<ActionResult?>(instanceId, [], ManagementHubCommands.DeactivateLicense);

            return result;
        }

        public async Task<LicenseCheckResult?> GetManagedLicenseStatus(string licenseId, AuthContext? currentAuthContext)
        {
            var licenses = await _certifyManager.GetManagedLicenses();

            var license = licenses.FirstOrDefault(l => l.Id == licenseId);

            if (license == null)
            {
                return null;
            }

            var licensing = new LicensingManager();

            var status = await licensing.Validate(1, license.Email, license.ProductKey);

            return status;
        }
    }
}

