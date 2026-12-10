using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models.Hub;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Certify.Client
{
    /// <summary>
    /// Implements hub communication with a central management server
    /// </summary>
    public class ManagementServerClient : IManagementServerClient, IAsyncDisposable, IDisposable
    {
        private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

        public event Action OnConnectionReconnecting;

        public event Action OnConnectionReconnected;

        public event Action OnConnectionClosed;

        public event Func<ManagedInstanceItems> OnGetInstanceItems;

        public event Func<InstanceCommandRequest, Task<InstanceCommandResult>> OnGetCommandResult;

        private HubConnection _connection;
        private readonly SemaphoreSlim _connectionSync = new SemaphoreSlim(1, 1);

        private readonly string _hubUri;
        private readonly Action<string> _logCallback;

        private ManagedInstanceInfo _instanceInfo;
        private int _disposed;

        public ManagementServerClient(string hubUri, ManagedInstanceInfo instanceInfo, Action<string> logCallback = null)
        {
            _hubUri = $"{hubUri}";
            _instanceInfo = instanceInfo;
            _logCallback = logCallback;
        }

        private void Log(string msg)
        {
            System.Diagnostics.Debug.WriteLine($"[{DateTimeOffset.UtcNow:HH:mm:ss} INF] {msg}");
            try
            {
                _logCallback?.Invoke(msg);
            }
            catch
            {
                // never let logging break connection management
            }
        }

        public bool IsConnected()
        {
            return _connection?.State == HubConnectionState.Connected;
        }

        public async Task ConnectAsync(Func<CancellationToken, Task<string>> hubConnectionTokenFactory)
        {
            if (hubConnectionTokenFactory == null)
            {
                throw new ArgumentNullException(nameof(hubConnectionTokenFactory));
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            using var connectTimeoutCts = new CancellationTokenSource(OperationTimeout);

            if (!await _connectionSync.WaitAsync(OperationTimeout, connectTimeoutCts.Token))
            {
                throw new TimeoutException($"Timed out waiting to acquire management hub connection lock for {_hubUri}.");
            }

            try
            {
                if (_connection?.State == HubConnectionState.Connected
                    || _connection?.State == HubConnectionState.Connecting
                    || _connection?.State == HubConnectionState.Reconnecting)
                {
                    return;
                }

                // discard any previous connection (e.g. one closed by the hub) before replacing it
                await DisposeCurrentConnection();

                var allowUntrusted = !HubCertificateTrust.IsTrustedCertificateRequired;

                var connection = new HubConnectionBuilder()

                .WithUrl(_hubUri, opts =>
                {
                    opts.HttpMessageHandlerFactory = (message) =>
                    {
                        if (message is System.Net.Http.HttpClientHandler clientHandler)
                        {
                            if (allowUntrusted)
                            {
                                // allow invalid/untrusted tls cert
#if NET9_0_OR_GREATER
                                clientHandler.ServerCertificateCustomValidationCallback = System.Net.Http.HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
#else
                                clientHandler.ServerCertificateCustomValidationCallback =
                                    (sender, certificate, chain, sslPolicyErrors) => true;
#endif
                            }
                        }

                        return message;
                    };

                    opts.UseStatefulReconnect = true;

                    // called for each connect and reconnect attempt, so an expired token is replaced with a fresh one
                    // rather than the same stale token being presented until the hub rejects the connection
                    opts.AccessTokenProvider = async () => await hubConnectionTokenFactory(CancellationToken.None) ?? "";

                })
                .WithAutomaticReconnect()
                .AddMessagePackProtocol()
                .Build();

                // the client handles one hub message at a time, so each command is run separately. Otherwise a long one,
                // such as a certificate request, holds up every command after it, and a save from the hub times out.
                connection.On<InstanceCommandRequest>(ManagementHubMessages.SendCommandRequest, cmd =>
                {
                    _ = Task.Run(() => PerformRequestedCommand(cmd));
                    return Task.CompletedTask;
                });

                // Wire up connection lifecycle events with error isolation so subscriber errors never break reconnects or queue flushes
                connection.Reconnecting += (error) =>
                {
                    Log($"[ManagementServerClient] Reconnecting to hub. Error: {error?.Message}");
                    InvokeEventSafe(OnConnectionReconnecting, nameof(OnConnectionReconnecting));
                    return Task.CompletedTask;
                };

                connection.Reconnected += (connectionId) =>
                {
                    Log($"[ManagementServerClient] Reconnected to hub. ConnectionId: {connectionId}");
                    InvokeEventSafe(OnConnectionReconnected, nameof(OnConnectionReconnected));
                    _ = FlushQueuedNotificationsAsync();
                    return Task.CompletedTask;
                };

                connection.Closed += (error) =>
                {
                    Log($"[ManagementServerClient] Connection closed. Error: {error?.Message}");

                    // rely on delegate to organize reconnect
                    InvokeEventSafe(OnConnectionClosed, nameof(OnConnectionClosed));
                    return Task.CompletedTask;
                };

                try
                {
                    await connection.StartAsync(connectTimeoutCts.Token);
                }
                catch
                {
                    // the handshake can fail (e.g. an unauthorized token is rejected with a 401), don't leak the unusable connection
                    try { await connection.DisposeAsync(); } catch { }
                    throw;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    // disposed while connecting, nothing is left to own the new connection
                    try { await connection.DisposeAsync(); } catch { }
                    return;
                }

                _connection = connection;
            }
            finally
            {
                _connectionSync.Release();
            }

            // anything held while disconnected goes now the connection is up
            await FlushQueuedNotificationsAsync();
        }

        private void InvokeEventSafe(Action handler, string eventName)
        {
            if (handler == null)
            {
                return;
            }

            try
            {
                handler.Invoke();
            }
            catch (Exception ex)
            {
                Log($"[ManagementServerClient] Unhandled exception in {eventName} handler: {ex.Message}");
            }
        }

        public async Task Disconnect()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!await _connectionSync.WaitAsync(OperationTimeout))
            {
                Log("[ManagementServerClient] Timed out waiting to acquire lock during Disconnect; forcing connection teardown.");
                await DisposeCurrentConnection();
                return;
            }

            try
            {
                await DisposeCurrentConnection();
            }
            finally
            {
                _connectionSync.Release();
            }
        }

        /// <summary>
        /// Stop and dispose the current connection, if any.
        /// </summary>
        private async Task DisposeCurrentConnection()
        {
            var connection = Interlocked.Exchange(ref _connection, null);

            if (connection == null)
            {
                return;
            }

            try
            {
                using var stopTimeoutCts = new CancellationTokenSource(OperationTimeout);
                await connection.StopAsync(stopTimeoutCts.Token);
            }
            catch (Exception ex)
            {
                Log($"[ManagementServerClient] Error stopping hub connection: {ex.Message}");
            }
            finally
            {
                try
                {
                    await connection.DisposeAsync();
                }
                catch (Exception ex)
                {
                    Log($"[ManagementServerClient] Error disposing hub connection: {ex.Message}");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await DisposeCurrentConnection();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                DisposeCurrentConnection().Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // best effort
            }
        }

        private async Task PerformRequestedCommand(InstanceCommandRequest cmd)
        {
            if (_connection?.State != HubConnectionState.Connected)
            {
                Log($"[ManagementServerClient.PerformRequestedCommand] Not Connected [{_connection?.State}], cannot send command. {cmd.CommandId} {cmd.CommandType}");
                return;
            }

            try
            {
                var resultTask = OnGetCommandResult?.Invoke(cmd);

                if (resultTask == null)
                {
                    return;
                }

                var result = await resultTask;

                // Reconnect commands re-establish the connection and do not return a response
                if (cmd.CommandType == ManagementHubCommands.Reconnect)
                {
                    return;
                }

                if (result == null)
                {
                    Log($"[ManagementServerClient.PerformRequestedCommand] No result produced for command {cmd.CommandId} {cmd.CommandType}");
                    return;
                }

                result.IsCommandResponse = true;
                result.CommandType = cmd.CommandType;
                result.CommandId = cmd.CommandId;

                // the handler itself may have torn down the connection (e.g. a re-authentication command), so re-check before replying
                var connection = _connection;
                if (connection?.State != HubConnectionState.Connected)
                {
                    Log($"[ManagementServerClient.PerformRequestedCommand] Connection no longer active [{connection?.State}], dropping result for {cmd.CommandId} {cmd.CommandType}");
                    return;
                }

                using var sendTimeoutCts = new CancellationTokenSource(OperationTimeout);
                await connection.SendAsync(ManagementHubMessages.ReceiveCommandResult, result, sendTimeoutCts.Token);

                // the instance has forgotten its hub credentials, the connection is closed once the hub has its reply
                if (cmd.CommandType == ManagementHubCommands.LeaveManagementHub)
                {
                    _ = Task.Run(Disconnect);
                }
            }
            catch (Exception ex)
            {
                Log($"[ManagementServerClient.PerformRequestedCommand] Error handling command {cmd.CommandId} {cmd.CommandType}: {ex.Message}");
            }
        }

        /// <summary>
        /// Send instance info back to the management hub
        /// </summary>
        /// <param name="commandId">Unique ID for this command, New Guid if command is not a response</param>
        /// <param name="isCommandResponse">If false, message is not being sent in response to an existing query </param>
        public void SendInstanceInfo(Guid commandId, bool isCommandResponse = true)
        {
            var connection = _connection;

            if (connection?.State != HubConnectionState.Connected)
            {
                Log($"[ManagementServerClient] Cannot send instance info - not connected (State: {connection?.State})");
                return;
            }

            var result = new InstanceCommandResult
            {
                CommandId = commandId,
                CommandType = ManagementHubCommands.GetInstanceInfo,
                Value = System.Text.Json.JsonSerializer.Serialize(_instanceInfo),
                IsCommandResponse = isCommandResponse,
                ObjectValue = _instanceInfo
            };

            _ = SendResultSafeAsync(connection, result, "instance info");
        }

        /// <summary>
        /// Send mgmt hub a general notification message to be actioned
        /// </summary>
        public void SendNotificationToManagementHub(string msgCommandType, object updateMsg)
        {
            var connection = _connection;

            if (connection?.State != HubConnectionState.Connected)
            {
                Log($"[ManagementServerClient] Cannot send notification - not connected (State: {connection?.State})");
                return;
            }

            var result = CreateNotificationResult(msgCommandType, updateMsg);
            _ = SendResultSafeAsync(connection, result, $"notification ({msgCommandType})");
        }

        private InstanceCommandResult CreateNotificationResult(string msgCommandType, object updateMsg)
        {
            return new InstanceCommandResult
            {
                CommandId = Guid.NewGuid(),
                InstanceId = _instanceInfo.InstanceId,
                CommandType = msgCommandType,
                Value = System.Text.Json.JsonSerializer.Serialize(updateMsg),
                ObjectValue = updateMsg,
                IsCommandResponse = false
            };
        }

        private async Task SendResultSafeAsync(HubConnection connection, InstanceCommandResult result, string description)
        {
            try
            {
                using var sendTimeoutCts = new CancellationTokenSource(OperationTimeout);
                await connection.SendAsync(ManagementHubMessages.ReceiveCommandResult, result, sendTimeoutCts.Token);
            }
            catch (Exception ex)
            {
                Log($"[ManagementServerClient] Error sending {description}: {ex.Message}");
            }
        }

        /// <summary>
        /// The most notifications held while disconnected. Older ones are discarded first, as a long outage is better
        /// represented by its most recent activity than by none at all.
        /// </summary>
        internal const int MaxQueuedNotifications = 500;

        private readonly ConcurrentQueue<(string CommandType, object Message)> _queuedNotifications = new ConcurrentQueue<(string, object)>();
        private int _isFlushingQueue = 0;

        /// <summary>
        /// Send a notification which must not be lost to a disconnection. If not connected it is held and sent (in
        /// order) once the connection is available again.
        /// </summary>
        public void QueueNotificationToManagementHub(string msgCommandType, object updateMsg)
        {
            _queuedNotifications.Enqueue((msgCommandType, updateMsg));

            while (_queuedNotifications.Count > MaxQueuedNotifications)
            {
                _queuedNotifications.TryDequeue(out _);
            }

            if (_connection?.State == HubConnectionState.Connected)
            {
                _ = FlushQueuedNotificationsAsync();
            }
        }

        /// <summary>
        /// Number of notifications currently held waiting for a connection
        /// </summary>
        public int QueuedNotificationCount => _queuedNotifications.Count;

        private async Task FlushQueuedNotificationsAsync()
        {
            // one flush at a time, so notifications are sent in the order they were queued
            if (Interlocked.CompareExchange(ref _isFlushingQueue, 1, 0) != 0)
            {
                return;
            }

            try
            {
                while (_queuedNotifications.TryPeek(out var next))
                {
                    var connection = _connection;
                    if (connection?.State != HubConnectionState.Connected)
                    {
                        return;
                    }

                    try
                    {
                        var result = CreateNotificationResult(next.CommandType, next.Message);
                        using var sendTimeoutCts = new CancellationTokenSource(OperationTimeout);
                        await connection.SendAsync(ManagementHubMessages.ReceiveCommandResult, result, sendTimeoutCts.Token);
                    }
                    catch (Exception ex)
                    {
                        // left queued for the next attempt
                        Log($"[ManagementServerClient] Error sending queued notification ({next.CommandType}): {ex.Message}");
                        return;
                    }

                    _queuedNotifications.TryDequeue(out _);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _isFlushingQueue, 0);
            }
        }

        public void UpdateCachedInstanceInfo(ManagedInstanceInfo instanceInfo)
        {
            _instanceInfo = instanceInfo;
        }
    }
}
