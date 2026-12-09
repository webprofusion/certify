#pragma warning disable CS0067 // Event is never used

using Certify.Management;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.SignalR.ManagementHub;

namespace Certify.Server.HubService.Services
{
    /// <summary>
    /// Client for direct management server communication.
    /// </summary>
    public class DirectManagementServerClient : Client.IManagementServerClient
    {
        /// <summary>
        /// Event triggered when the connection is closed.
        /// </summary>
        public event Action? OnConnectionClosed;

        /// <summary>
        /// Event triggered when the connection is reconnected.
        /// </summary>
        public event Action? OnConnectionReconnected;

        /// <summary>
        /// Event triggered when the connection is reconnecting.
        /// </summary>
        public event Action? OnConnectionReconnecting;

        /// <summary>
        /// Event triggered to get the command result.
        /// </summary>
        public event Func<InstanceCommandRequest, Task<InstanceCommandResult>>? OnGetCommandResult;

        /// <summary>
        /// Event triggered to get the instance items.
        /// </summary>
        public event Func<ManagedInstanceItems>? OnGetInstanceItems;

        private readonly IInstanceManagementHub _managementHub;
        private readonly ILogger<DirectManagementServerClient>? _logger;
        private ManagedInstanceInfo? _instanceInfo;

        /// <summary>
        /// Initializes a new instance of the <see cref="DirectManagementServerClient"/> class.
        /// </summary>
        /// <param name="serviceProvider">The service provider.</param>
        /// <param name="instanceManagementHub">The instance management hub.</param>
        /// <param name="logger">Optional logger.</param>
        public DirectManagementServerClient(
            IServiceProvider serviceProvider,
            IInstanceManagementHub instanceManagementHub,
            ILogger<DirectManagementServerClient>? logger = null)
        {
            _managementHub = instanceManagementHub;
            _logger = logger;
        }

        /// <inheritdoc/>
        public Task ConnectAsync(Func<CancellationToken, Task<string>> hubConnectionTokenFactory) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task Disconnect() => Task.CompletedTask;

        /// <inheritdoc/>
        public bool IsConnected() => true;

        /// <inheritdoc/>
        public void SendInstanceInfo(Guid commandId, bool isCommandResponse)
        {
            var instanceInfo = _instanceInfo;
            if (instanceInfo == null)
            {
                _logger?.LogWarning("DirectManagementServerClient: cannot send instance info before UpdateCachedInstanceInfo has been called.");
                return;
            }

            var result = new InstanceCommandResult
            {
                CommandId = commandId,
                InstanceId = instanceInfo.InstanceId,
                CommandType = ManagementHubCommands.GetInstanceInfo,
                Value = System.Text.Json.JsonSerializer.Serialize(instanceInfo),
                IsCommandResponse = isCommandResponse,
                ObjectValue = instanceInfo
            };

            _ = ForwardCommandResultSafe(result);
        }

        /// <inheritdoc/>
        public void SendNotificationToManagementHub(string msgCommandType, object updateMsg)
        {
            var instanceInfo = _instanceInfo;
            if (instanceInfo == null)
            {
                _logger?.LogWarning("DirectManagementServerClient: cannot send notification {cmdType} before UpdateCachedInstanceInfo has been called.", msgCommandType);
                return;
            }

            var result = new InstanceCommandResult
            {
                CommandId = Guid.NewGuid(),
                InstanceId = instanceInfo.InstanceId,
                CommandType = msgCommandType,
                Value = System.Text.Json.JsonSerializer.Serialize(updateMsg),
                ObjectValue = updateMsg,
                IsCommandResponse = false
            };

            _ = ForwardCommandResultSafe(result);
        }

        private async Task ForwardCommandResultSafe(InstanceCommandResult result)
        {
            try
            {
                await _managementHub.ReceiveCommandResult(result);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "DirectManagementServerClient: failed to forward direct command result {cmdType} ({cmdId}).", result.CommandType, result.CommandId);
            }
        }

        /// <inheritdoc/>
        /// <remarks>The hub's own instance is always connected, so nothing is ever held back</remarks>
        public void QueueNotificationToManagementHub(string msgCommandType, object updateMsg) => SendNotificationToManagementHub(msgCommandType, updateMsg);

        /// <summary>
        /// Updates the cached instance information.
        /// </summary>
        /// <param name="instanceInfo">The updated instance information.</param>
        public void UpdateCachedInstanceInfo(ManagedInstanceInfo instanceInfo)
        {
            _instanceInfo = instanceInfo;
        }
    }
}

#pragma warning restore CS0067
