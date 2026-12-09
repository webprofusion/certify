using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.Services;
using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Core.Tests.Unit
{
    /// <summary>
    /// What the hub answers when asked to run a deployment task on a remote instance. The caller shows the task as
    /// running until it has an outcome, so it has to be able to tell a task which is still running from one which was
    /// never started.
    /// </summary>
    [TestClass]
    public class DeploymentTaskExecutionReplyTests
    {
        private const string InstanceId = "instance-1";

        [TestMethod]
        [Description("The steps an instance replies with are passed on as they are")]
        public async Task InstanceReplies_ReturnsItsSteps()
        {
            var steps = await Execute(InstanceState.Replies);

            Assert.AreEqual(1, steps.Count);
            Assert.AreEqual("Task: Upload", steps.First().Title);
            Assert.AreNotEqual(ActionStep.TaskStillRunningKey, steps.First().Key);
        }

        [TestMethod]
        [Description("A task the instance has not finished by the time the hub stops waiting is reported as still running, not as failed")]
        public async Task InstanceDoesNotReplyInTime_ReportsStillRunning()
        {
            var steps = await Execute(InstanceState.NoResponse);

            Assert.AreEqual(1, steps.Count);
            Assert.AreEqual(ActionStep.TaskStillRunningKey, steps.First().Key);
            Assert.IsFalse(steps.First().HasError);
        }

        [TestMethod]
        [Description("An instance which is not connected was never sent the task, so that is an error rather than a task still running")]
        public async Task InstanceNotConnected_ReportsError()
        {
            var steps = await Execute(InstanceState.NotConnected);

            Assert.AreEqual(1, steps.Count);
            Assert.IsTrue(steps.First().HasError);
            Assert.AreNotEqual(ActionStep.TaskStillRunningKey, steps.First().Key);
            StringAssert.Contains(steps.First().Description, "is not currently connected to the hub");
        }

        [TestMethod]
        [Description("An instance the hub has no registration for was never sent the task, so that is an error rather than a task still running")]
        public async Task InstanceNotRegistered_ReportsError()
        {
            var steps = await Execute(InstanceState.NotRegistered);

            Assert.AreEqual(1, steps.Count);
            Assert.IsTrue(steps.First().HasError);
            Assert.AreNotEqual(ActionStep.TaskStillRunningKey, steps.First().Key);
            StringAssert.Contains(steps.First().Description, "is not registered with this hub");
        }

        private enum InstanceState
        {
            /// <summary>Connected, and replies with the steps of the task it ran</summary>
            Replies,
            /// <summary>Connected, but has not replied by the time the hub stops waiting</summary>
            NoResponse,
            /// <summary>Registered with the hub but not connected</summary>
            NotConnected,
            /// <summary>Not registered with the hub at all</summary>
            NotRegistered
        }

        private static async Task<ICollection<ActionStep>> Execute(InstanceState state)
        {
            var certifyManager = new Mock<Certify.Management.ICertifyManager>();
            certifyManager.Setup(m => m.GetHubManagedInstance(InstanceId))
                .ReturnsAsync(state == InstanceState.NotRegistered ? null : new ManagedInstanceInfo { Id = InstanceId, InstanceId = InstanceId });

            var isConnected = state is InstanceState.Replies or InstanceState.NoResponse;

            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(s => s.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(s => s.GetConnectionIdForInstance(InstanceId)).Returns(isConnected ? "conn-1" : null);
            stateProvider.Setup(s => s.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>()))
                .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _) => state != InstanceState.Replies ? null : new InstanceCommandResult
                {
                    CommandId = cmd.CommandId,
                    CommandType = cmd.CommandType,
                    Value = JsonSerializer.Serialize(
                        new List<ActionStep> { new() { Key = "task-1", Title = "Task: Upload", Description = "Task Completed OK" } },
                        Certify.Shared.JsonOptions.DefaultJsonSerializerOptions)
                });

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(c => c.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(h => h.Clients).Returns(hubClients.Object);

            var mgmtApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                certifyManager.Object,
                NullLogger<ManagementAPI>.Instance);

            var steps = await mgmtApi.ExecuteDeploymentTask(InstanceId, "cert-1", "task-1", null);

            Assert.IsNotNull(steps);

            return steps;
        }
    }
}
