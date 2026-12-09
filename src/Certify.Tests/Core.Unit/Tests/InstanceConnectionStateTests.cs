using System;
using System.Linq;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Core.Tests.Unit
{
    /// <summary>
    /// A dropped instance was reported as connected until the hub restarted, because marking it disconnected
    /// went back through the connection update, which always set the status to connected.
    /// </summary>
    [TestClass]
    public class InstanceConnectionStateTests
    {
        private const string InstanceId = "instance-1";

        private static InstanceManagementStateProvider CreateConnectedProvider()
        {
            var stateProvider = new InstanceManagementStateProvider(NullLogger<InstanceManagementStateProvider>.Instance);

            stateProvider.UpdateInstanceConnectionInfo("conn-1", new ManagedInstanceInfo
            {
                InstanceId = InstanceId,
                ConnectionStatus = ConnectionStatus.Connected,
                DateLastReported = DateTimeOffset.UtcNow
            });

            return stateProvider;
        }

        [TestMethod]
        public void Disconnect_ExcludesInstanceFromConnectedInstances()
        {
            var stateProvider = CreateConnectedProvider();

            stateProvider.UpdateInstanceConnectionStatus(InstanceId, ConnectionStatus.Disconnected);

            Assert.AreEqual(0, stateProvider.GetConnectedInstances().Count);
            Assert.IsNull(stateProvider.GetConnectionIdForInstance(InstanceId), "Commands should not be sent to a disconnected instance.");
            Assert.AreEqual(1, stateProvider.GetInstancesNotSeenSince(DateTimeOffset.UtcNow.AddMinutes(1)).Count(), "A disconnected instance should still be tracked so its cached state can expire.");
        }

        [TestMethod]
        public void Reconnect_OnNewConnection_ReportsConnected()
        {
            var stateProvider = CreateConnectedProvider();

            stateProvider.UpdateInstanceConnectionStatus(InstanceId, ConnectionStatus.Disconnected);
            stateProvider.UpdateInstanceConnectionInfo("conn-2", new ManagedInstanceInfo
            {
                InstanceId = InstanceId,
                ConnectionStatus = ConnectionStatus.Connected,
                DateLastReported = DateTimeOffset.UtcNow
            });

            var connected = stateProvider.GetConnectedInstances();

            Assert.AreEqual(1, connected.Count);
            Assert.AreEqual(ConnectionStatus.Connected, connected[0].ConnectionStatus);
            Assert.AreEqual("conn-2", stateProvider.GetConnectionIdForInstance(InstanceId));
        }

        [TestMethod]
        public void LateUpdate_FromDisconnectedConnection_DoesNotReportConnected()
        {
            var stateProvider = CreateConnectedProvider();

            stateProvider.UpdateInstanceConnectionStatus(InstanceId, ConnectionStatus.Disconnected);
            stateProvider.UpdateInstanceConnectionInfo("conn-1", new ManagedInstanceInfo
            {
                InstanceId = InstanceId,
                DateLastReported = DateTimeOffset.UtcNow
            });

            Assert.AreEqual(0, stateProvider.GetConnectedInstances().Count);
        }

        [TestMethod]
        [Description("An older connection disconnecting after a newer connection replaced it must not mark the new connection disconnected")]
        public void OldConnectionDisconnect_AfterReconnect_LeavesNewConnectionConnected()
        {
            var stateProvider = CreateConnectedProvider();

            // New connection replaces conn-1 before conn-1's OnDisconnectedAsync runs
            stateProvider.UpdateInstanceConnectionInfo("conn-2", new ManagedInstanceInfo
            {
                InstanceId = InstanceId,
                ConnectionStatus = ConnectionStatus.Connected,
                DateLastReported = DateTimeOffset.UtcNow
            });

            // Late disconnect event for conn-1 arrives
            stateProvider.UpdateConnectionStatus("conn-1", ConnectionStatus.Disconnected);

            var connected = stateProvider.GetConnectedInstances();
            Assert.AreEqual(1, connected.Count, "New connection should remain connected.");
            Assert.AreEqual("conn-2", stateProvider.GetConnectionIdForInstance(InstanceId));
        }

        [TestMethod]
        [Description("Evicting stale runtime state removes disconnected connection entries so decommissioned instances do not accumulate")]
        public void RemoveManagedInstanceRuntimeState_RemovesDisconnectedConnectionEntry()
        {
            var stateProvider = CreateConnectedProvider();
            stateProvider.UpdateConnectionStatus("conn-1", ConnectionStatus.Disconnected);

            stateProvider.RemoveManagedInstanceRuntimeState(InstanceId);

            Assert.AreEqual(0, stateProvider.GetInstancesNotSeenSince(DateTimeOffset.UtcNow.AddMinutes(1)).Count());
        }

        [TestMethod]
        [Description("Awaited command results resolve immediately, clean up after consumption, and ignore late/unawaited results")]
        public async System.Threading.Tasks.Task PendingCommands_ResolveAndDoNotLeak()
        {
            var stateProvider = new InstanceManagementStateProvider(NullLogger<InstanceManagementStateProvider>.Instance);
            var cmd = new InstanceCommandRequest(ManagementHubCommands.GetStatusSummary) { IsResultAwaited = true };
            stateProvider.AddAwaitedCommandRequest(cmd);

            var expected = new InstanceCommandResult { CommandId = cmd.CommandId, CommandType = cmd.CommandType, Value = "{}" };
            stateProvider.AddAwaitedCommandResult(expected);

            var actual = await stateProvider.ConsumeAwaitedCommandResult(cmd, TimeSpan.FromSeconds(2));
            Assert.AreSame(expected, actual);
            Assert.IsNull(stateProvider.GetAwaitedCommandRequest(cmd.CommandId), "Consumed command request should be removed.");

            // Unsolicited / late result for unknown command ID should not accumulate
            var late = new InstanceCommandResult { CommandId = Guid.NewGuid(), CommandType = ManagementHubCommands.GetStatusSummary, Value = "{}" };
            stateProvider.AddAwaitedCommandResult(late);
            Assert.IsNull(stateProvider.GetAwaitedCommandRequest(late.CommandId));

            // Sweep removes unanswered pending commands older than maxAge
            var staleCmd = new InstanceCommandRequest(ManagementHubCommands.GetInstanceInfo);
            stateProvider.AddAwaitedCommandRequest(staleCmd);
            stateProvider.SweepExpiredPendingCommands(TimeSpan.Zero);
            Assert.IsNull(stateProvider.GetAwaitedCommandRequest(staleCmd.CommandId));
        }
    }
}
