using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Certify.Config;
using Certify.Core.Management.DeploymentTasks;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Plugins;
using Certify.Providers.DeploymentTasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// Tasks which require a Management Hub only run on the hub or an instance joined to one
    /// </summary>
    [TestClass]
    public class DeploymentTaskHubRequirementTests
    {
        private const string HubOnlyTaskId = "Certify.Tests.DeploymentTasks.HubOnly";

        private sealed class HubOnlyTask : IDeploymentTaskProvider
        {
            public int ExecuteCount { get; private set; }

            public DeploymentProviderDefinition GetDefinition(DeploymentProviderDefinition currentDefinition = null) => new DeploymentProviderDefinition
            {
                Id = HubOnlyTaskId,
                Title = "Hub Only",
                RequiresManagementHub = true
            };

            public Task<List<ActionResult>> Execute(DeploymentTaskExecutionParams execParams)
            {
                ExecuteCount++;
                return Task.FromResult(new List<ActionResult> { new ActionResult("Deployed", true) });
            }

            public Task<List<ActionResult>> Validate(DeploymentTaskExecutionParams execParams) => Task.FromResult(new List<ActionResult>());
        }

        private sealed class HubOnlyPlugin : IDeploymentTaskProviderPlugin
        {
            public HubOnlyTask Task { get; } = new HubOnlyTask();

            public List<DeploymentProviderDefinition> GetProviders(Type pluginType) => new List<DeploymentProviderDefinition> { Task.GetDefinition() };

            public IDeploymentTaskProvider GetProvider(Type pluginType, string id) => id.Equals(HubOnlyTaskId, StringComparison.OrdinalIgnoreCase) ? Task : null;
        }

        private static async Task<(List<ActionStep> Steps, DeploymentTaskConfig Config, HubOnlyTask Task)> Run(string managementHubUnavailableMessage)
        {
            var plugin = new HubOnlyPlugin();
            var runner = new DeploymentTaskRunner(
                deploymentTaskProviders: new List<IDeploymentTaskProviderPlugin> { plugin },
                credentialsManager: null,
                context: new DeploymentContext { ManagementHubUnavailableMessage = managementHubUnavailableMessage });

            var config = new DeploymentTaskConfig
            {
                Id = Guid.NewGuid().ToString(),
                TaskTypeId = HubOnlyTaskId,
                TaskName = "Deploy to device",
                TaskTrigger = TaskTriggerType.ANY_STATUS,
                Parameters = new List<ProviderParameterSetting>()
            };

            var log = new Loggy(LoggerFactory.Create(builder => builder.AddDebug()).CreateLogger<DeploymentTaskHubRequirementTests>());
            var result = new CertificateRequestResult(new ManagedCertificate { Id = Guid.NewGuid().ToString(), Name = "test" });

            var steps = await runner.Run(log, isPreviewOnly: false, skipDeferredTasks: true, result, new[] { config }, forceTaskExecute: false, evaluateAgainstPrimaryRequestStatus: false);

            return (steps, config, plugin.Task);
        }

        [TestMethod, Description("A hub-only task fails without running, with the reason the hub is unavailable")]
        [DataRow(DeploymentProviderDefinition.RequiresManagementHubMessage)]
        [DataRow(DeploymentProviderDefinition.ManagementHubNotConnectedMessage)]
        public async Task HubOnlyTaskFailsWithoutHub(string unavailableMessage)
        {
            var (steps, config, task) = await Run(unavailableMessage);

            Assert.AreEqual(0, task.ExecuteCount, "The task must not run");
            var step = steps.Find(s => s.Key == config.Id);
            Assert.IsNotNull(step);
            Assert.IsTrue(step.HasError);
            Assert.AreEqual(unavailableMessage, step.Description);
            Assert.AreEqual(RequestState.Error, config.LastRunStatus);
        }

        [TestMethod, Description("A hub-only task runs on the hub or an instance joined to one")]
        public async Task HubOnlyTaskRunsWithHub()
        {
            var (steps, config, task) = await Run(managementHubUnavailableMessage: null);

            Assert.AreEqual(1, task.ExecuteCount);
            var step = steps.Find(s => s.Key == config.Id);
            Assert.IsNotNull(step);
            Assert.IsFalse(step.HasError, step.Description);
        }

        private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

        [TestMethod, Description("A hub, or an instance connected to its hub now, can run hub-only tasks")]
        public void HubOrConnectedInstanceIsAvailable()
        {
            Assert.IsNull(CertifyManager.GetManagementHubUnavailableMessage(isManagementHub: true, isJoined: false, isConnected: false, lastConnected: null, Now));
            Assert.IsNull(CertifyManager.GetManagementHubUnavailableMessage(isManagementHub: false, isJoined: true, isConnected: true, lastConnected: Now.AddDays(-365), Now));
        }

        [TestMethod, Description("An instance which is not joined to a hub can't run hub-only tasks")]
        public void UnjoinedInstanceIsUnavailable()
        {
            Assert.AreEqual(DeploymentProviderDefinition.RequiresManagementHubMessage,
                CertifyManager.GetManagementHubUnavailableMessage(isManagementHub: false, isJoined: false, isConnected: false, lastConnected: Now, Now));
        }

        [TestMethod, Description("A joined instance which is not connected can run hub-only tasks until it has gone a month without connecting")]
        public void DisconnectedInstanceIsAvailableWithinGracePeriod()
        {
            var grace = CertifyManager.ManagementHubConnectionGracePeriod;

            Assert.IsNull(CertifyManager.GetManagementHubUnavailableMessage(false, true, false, Now - grace, Now));
            Assert.IsNull(CertifyManager.GetManagementHubUnavailableMessage(false, true, false, lastConnected: null, Now), "Not yet known, the grace period starts now");

            Assert.AreEqual(DeploymentProviderDefinition.ManagementHubNotConnectedMessage,
                CertifyManager.GetManagementHubUnavailableMessage(false, true, false, Now - grace - TimeSpan.FromMinutes(1), Now));
        }
    }
}
