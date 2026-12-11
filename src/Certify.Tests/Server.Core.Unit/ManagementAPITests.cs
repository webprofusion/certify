using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Certify.Core.Management.Access;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Config.Migration;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.Services;
using Certify.Server.Hub.Api.Services.Activity;
using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Tests.Server.Core.Unit
{
    [TestClass]
    public class ManagementAPITests
    {
        [TestMethod]
        public async Task RejoinManagedInstance_ReturnsWarning_WhenInstanceIsNotConnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectedInstances()).Returns([]);

            var hubClient = new Mock<IInstanceManagementHub>();
            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.RejoinManagedInstance("remote-1", null);

            Assert.IsFalse(result.IsSuccess);
            Assert.IsTrue(result.IsWarning);
            Assert.AreEqual("Managed instance is not currently connected, so the rejoin command could not be sent.", result.Message);
            hubClient.Verify(x => x.SendCommandRequest(It.IsAny<InstanceCommandRequest>()), Times.Never);
        }

        [TestMethod]
        public async Task RejoinAllManagedInstances_SendsRejoinCommandToEligibleConnectedInstances()
        {
            var connectedInstances = new List<ManagedInstanceInfo>
            {
                new() { Id = "hub-instance", InstanceId = "hub-instance", Title = "Hub" },
                new() { Id = "remote-1", InstanceId = "remote-1", Title = "Remote 1" }
            };

            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectedInstances()).Returns(connectedInstances);
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-1");

            var hubClient = new Mock<IInstanceManagementHub>();
            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(hubClient.Object);

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var manager = CreateManagerMock();

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                manager.Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.RejoinAllManagedInstances(null);

            Assert.IsTrue(result.IsSuccess == false ? result.IsWarning : true);
            Assert.IsTrue(result.Message.Contains("Rejoin requested for 1 managed instance", StringComparison.Ordinal));

            hubClient.Verify(x => x.SendCommandRequest(It.Is<InstanceCommandRequest>(cmd =>
                cmd.CommandType == ManagementHubCommands.RejoinManagementHub
                && HasExpectedRejoinPayload(cmd, "join-client", "join-secret"))), Times.Once);

            // the instance is told to ask for a new request auth secret, which the hub only issues unsigned once its
            // copy of the old one is cleared
            manager.Verify(x => x.SetHubManagedInstanceRequestAuthSecretHash("remote-1", null), Times.Once);
            manager.Verify(x => x.SetHubManagedInstanceRequestAuthSecretHash("hub-instance", It.IsAny<string?>()), Times.Never);
        }

        [TestMethod]
        public async Task RefreshExternalManagedCertificates_ReturnsWarning_WhenInstanceIsNotConnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectedInstances()).Returns([]);

            var hubClient = new Mock<IInstanceManagementHub>();
            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.RefreshExternalManagedCertificates("remote-1", null);

            Assert.IsFalse(result.IsSuccess);
            Assert.IsTrue(result.IsWarning);
            Assert.AreEqual("Managed instance is not currently connected, so the external certificate refresh command could not be sent.", result.Message);
            hubClient.Verify(x => x.SendCommandRequest(It.IsAny<InstanceCommandRequest>()), Times.Never);
        }

        [TestMethod]
        public async Task RefreshExternalManagedCertificates_SendsCommandToIntegratedHubInstance()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectedInstances()).Returns([]);

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            // the in-process instance runs the command in the background, as a remote instance would
            var commandRun = new TaskCompletionSource<InstanceCommandRequest>(TaskCreationOptions.RunContinuationsAsynchronously);

            var manager = CreateManagerMock();
            manager
                .Setup(x => x.PerformHubCommandWithResult(It.IsAny<InstanceCommandRequest>()))
                .Callback<InstanceCommandRequest>(cmd => commandRun.TrySetResult(cmd))
                .ReturnsAsync(new InstanceCommandResult { ObjectValue = new ActionResult("Queued", true), Value = "{}" });

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                manager.Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.RefreshExternalManagedCertificates("hub-instance", null);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("External managed certificate refresh requested for 'integrated management hub instance'.", result.Message);
            await commandRun.Task.WaitAsync(TimeSpan.FromSeconds(10));
            manager.Verify(x => x.PerformHubCommandWithResult(It.Is<InstanceCommandRequest>(cmd => cmd.CommandType == ManagementHubCommands.RefreshExternalManagedCertificates)), Times.Once);
        }

        [TestMethod]
        public async Task CommandManagedInstanceToLeaveHub_ReturnsWarning_WhenInstanceIsNotConnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.CommandManagedInstanceToLeaveHub("remote-1");

            Assert.IsFalse(result.IsSuccess);
            Assert.IsTrue(result.IsWarning);
            hubClients.Verify(x => x.Client(It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task CommandManagedInstanceToLeaveHub_SendsLeaveCommandAndReturnsInstanceResult()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-1");
            stateProvider
                .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _, CancellationToken _) => new InstanceCommandResult
                {
                    CommandId = cmd.CommandId,
                    Value = JsonSerializer.Serialize(new ActionResult("Instance has forgotten its hub joining credentials.", true))
                });

            var hubClient = new Mock<IInstanceManagementHub>();
            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(hubClient.Object);

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.CommandManagedInstanceToLeaveHub("remote-1");

            Assert.IsTrue(result.IsSuccess);
            Assert.IsFalse(result.IsWarning);
            hubClient.Verify(x => x.SendCommandRequest(It.Is<InstanceCommandRequest>(cmd => cmd.CommandType == ManagementHubCommands.LeaveManagementHub)), Times.Once);
        }

        [TestMethod]
        public async Task CommandManagedInstanceToLeaveHub_ReturnsWarning_WhenInstanceDoesNotConfirm()
        {
            // an instance which predates the command replies with no result
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-1");
            stateProvider
                .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _, CancellationToken _) => new InstanceCommandResult { CommandId = cmd.CommandId, Value = "null" });

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.CommandManagedInstanceToLeaveHub("remote-1");

            Assert.IsFalse(result.IsSuccess);
            Assert.IsTrue(result.IsWarning);
        }

        [TestMethod]
        public async Task RemoveAcmeAccount_ReturnsAFailedResult_WhenTheInstanceDoesNotReply()
        {
            // no result at all becomes an empty API response, which the caller cannot tell from a completed removal
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-1");
            stateProvider
                .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((InstanceCommandResult?)null);

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.RemoveAcmeAccount("remote-1", "acct-1", deactivate: true, null);

            Assert.IsNotNull(result);
            Assert.IsFalse(result.IsSuccess);
            StringAssert.Contains(result.Message, "did not respond in time");
        }

        [TestMethod]
        public async Task AddAcmeAccount_WaitsLongerThanTheDefault_AndReturnsAFailedResult_WhenTheInstanceDoesNotReply()
        {
            // registering with the certificate authority can take far longer than the default wait for an instance
            TimeSpan? waited = null;

            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-1");
            stateProvider
                .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Callback<InstanceCommandRequest, TimeSpan?, CancellationToken>((_, timeout, _) => waited = timeout)
                .ReturnsAsync((InstanceCommandResult?)null);

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.AddAcmeAccount("remote-1", new ContactRegistration { EmailAddress = "admin@example.com" }, null);

            Assert.IsNotNull(result);
            Assert.IsFalse(result.IsSuccess);
            StringAssert.Contains(result.Message, "did not respond in time");
            Assert.IsTrue(waited >= TimeSpan.FromSeconds(60), "the wait should allow for a slow certificate authority");
        }

        [TestMethod]
        public async Task ExportAcmeAccount_ReturnsAFailedResult_WhenTheInstanceDoesNotKnowTheCommand()
        {
            // an instance from before account export replies to the command with no value
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");

            var manager = CreateManagerMock();
            manager.Setup(x => x.PerformHubCommandWithResult(It.Is<InstanceCommandRequest>(c => c.CommandType == ManagementHubCommands.ExportAcmeAccount)))
                .ReturnsAsync(new InstanceCommandResult { Value = "null" });

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                Mock.Of<IHubContext<InstanceManagementHub, IInstanceManagementHub>>(),
                manager.Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.ExportAcmeAccount("hub-instance", "acct-1", null);

            Assert.IsNotNull(result);
            Assert.IsFalse(result.IsSuccess);
            Assert.IsNull(result.Result);
        }

        [TestMethod]
        public async Task UpdateManagedCertificate_ReportsWhyTheInstanceRefusedTheSave()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetManagedInstanceItems(It.IsAny<string?>())).Returns(new ConcurrentDictionary<string, ManagedInstanceItems>());

            var manager = CreateManagerMock();
            manager.Setup(x => x.PerformHubCommandWithResult(It.Is<InstanceCommandRequest>(c => c.CommandType == ManagementHubCommands.UpdateManagedItem)))
                .ReturnsAsync(new InstanceCommandResult { Value = "null", Message = CertifyManager.RequestInProgressSaveRefusal });

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                Mock.Of<IHubContext<InstanceManagementHub, IInstanceManagementHub>>(),
                manager.Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.UpdateManagedCertificate("hub-instance", new ManagedCertificate { Id = "item-1", Name = "Item 1" }, null!);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(CertifyManager.RequestInProgressSaveRefusal, result.Message, "The instance's reason should reach the caller, rather than a guess that it did not respond.");
            stateProvider.Verify(x => x.UpdateCachedManagedInstanceItem(It.IsAny<string>(), It.IsAny<ManagedCertificate>()), Times.Never);
        }

        [TestMethod]
        public async Task UpdateManagedCertificate_SaysTheSaveMayHaveApplied_WhenTheInstanceDisconnectsWhileWaiting()
        {
            // the instance was connected when the save was sent, then dropped before replying
            string? connectionId = "conn-1";

            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetManagedInstanceItems(It.IsAny<string?>())).Returns(new ConcurrentDictionary<string, ManagedInstanceItems>());
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns(() => connectionId);
            stateProvider
                .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    connectionId = null;
                    return (InstanceCommandResult?)null;
                });

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.UpdateManagedCertificate("remote-1", new ManagedCertificate { Id = "item-1", Name = "Item 1" }, null!);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("The instance did not confirm the save in time. It may still be saved, so check the certificate before trying again.", result.Message);
        }

        [TestMethod]
        public async Task UpdateManagedCertificate_SaysTheSaveWasNotApplied_WhenTheInstanceIsNotConnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetManagedInstanceItems(It.IsAny<string?>())).Returns(new ConcurrentDictionary<string, ManagedInstanceItems>());

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var result = await managementApi.UpdateManagedCertificate("remote-1", new ManagedCertificate { Id = "item-1", Name = "Item 1" }, null!);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("The instance is not connected to the hub, so the changes were not saved.", result.Message);
            hubClients.Verify(x => x.Client(It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task GetAcmeAccounts_RemovesAccountKeyAndEabKey()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-1");
            stateProvider
                .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _, CancellationToken _) => new InstanceCommandResult
                {
                    CommandId = cmd.CommandId,
                    Value = JsonSerializer.Serialize(new List<AccountDetails>
                    {
                        new()
                        {
                            ID = "acct-1",
                            Email = "admin@example.com",
                            AccountURI = "https://acme.example.com/acct/1",
                            AccountFingerprint = "ab:cd",
                            AccountKey = "-----BEGIN PRIVATE KEY-----",
                            EabKeyId = "eab-1",
                            EabKey = "eab-hmac"
                        }
                    })
                });

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(x => x.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var managementApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                CreateManagerMock().Object,
                Mock.Of<ILogger<ManagementAPI>>());

            var accounts = await managementApi.GetAcmeAccounts("remote-1", null);

            Assert.IsNotNull(accounts);
            var account = accounts.Single();
            Assert.AreEqual(string.Empty, account.AccountKey);
            Assert.IsNull(account.EabKey);
            Assert.AreEqual("https://acme.example.com/acct/1", account.AccountURI);
            Assert.AreEqual("ab:cd", account.AccountFingerprint);
            Assert.AreEqual("eab-1", account.EabKeyId);
        }

        [TestMethod]
        public async Task RejoinAllManagedInstances_SendsEachInstanceTheKeyItJoinedWith()
        {
            var (managementApi, hubClients, manager) = CreateConnectedInstances("remote-1", "remote-2");

            manager.Setup(x => x.GetHubManagedInstance("remote-2"))
                .ReturnsAsync(new ManagedInstanceInfo { Id = "remote-2", InstanceId = "remote-2", JoiningSecurityPrincipalId = "environment-principal" });

            var accessControl = Mock.Get(await manager.Object.GetCurrentAccessControl());
            accessControl
                .Setup(x => x.GetLatestManagedInstanceJoiningKey(It.IsAny<string>(), "environment-principal"))
                .ReturnsAsync(new AccessToken { ClientId = "environment-principal", Secret = "environment-secret" });

            var result = await managementApi.RejoinAllManagedInstances(null);

            Assert.IsTrue(result.IsSuccess, result.Message);

            hubClients["remote-1"].Verify(x => x.SendCommandRequest(It.Is<InstanceCommandRequest>(cmd => HasExpectedRejoinPayload(cmd, "join-client", "join-secret"))), Times.Once);
            hubClients["remote-2"].Verify(x => x.SendCommandRequest(It.Is<InstanceCommandRequest>(cmd => HasExpectedRejoinPayload(cmd, "environment-principal", "environment-secret"))), Times.Once);
        }

        [TestMethod]
        [Description("An instance whose key has gone is left alone, rather than being moved to the shared key or losing its request auth secret")]
        public async Task RejoinAllManagedInstances_SkipsAnInstanceWhoseKeyHasGone()
        {
            var (managementApi, hubClients, manager) = CreateConnectedInstances("remote-1", "remote-2");

            manager.Setup(x => x.GetHubManagedInstance("remote-2"))
                .ReturnsAsync(new ManagedInstanceInfo { Id = "remote-2", InstanceId = "remote-2", JoiningSecurityPrincipalId = "environment-principal" });

            var accessControl = Mock.Get(await manager.Object.GetCurrentAccessControl());
            accessControl
                .Setup(x => x.GetLatestManagedInstanceJoiningKey(It.IsAny<string>(), "environment-principal"))
                .ReturnsAsync((AccessToken?)null);

            var result = await managementApi.RejoinAllManagedInstances(null);

            Assert.IsFalse(result.IsSuccess);
            Assert.IsTrue(result.IsWarning);
            StringAssert.Contains(result.Message, "Rejoin requested for 1 managed instance.");
            StringAssert.Contains(result.Message, "Failed to send 1 command.");

            hubClients["remote-1"].Verify(x => x.SendCommandRequest(It.IsAny<InstanceCommandRequest>()), Times.Once);
            hubClients["remote-2"].Verify(x => x.SendCommandRequest(It.IsAny<InstanceCommandRequest>()), Times.Never);
            manager.Verify(x => x.SetHubManagedInstanceRequestAuthSecretHash("remote-2", It.IsAny<string?>()), Times.Never);
        }

        [TestMethod]
        public async Task RejoinManagedInstance_ReturnsFailure_WhenTheInstancesKeyHasGone()
        {
            var (managementApi, hubClients, manager) = CreateConnectedInstances("remote-1");

            var accessControl = Mock.Get(await manager.Object.GetCurrentAccessControl());
            accessControl
                .Setup(x => x.GetLatestManagedInstanceJoiningKey(It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync((AccessToken?)null);

            var result = await managementApi.RejoinManagedInstance("remote-1", null);

            Assert.IsFalse(result.IsSuccess);
            hubClients["remote-1"].Verify(x => x.SendCommandRequest(It.IsAny<InstanceCommandRequest>()), Times.Never);
            manager.Verify(x => x.SetHubManagedInstanceRequestAuthSecretHash("remote-1", It.IsAny<string?>()), Times.Never);
        }

        [TestMethod]
        public async Task PerformExternalItemImport_RefreshesItemsOnlyOnSuccess_AndRecordsActivity()
        {
            var activityDb = Path.Combine(Path.GetTempPath(), $"certify-mgmtapi-activity-{Guid.NewGuid():N}.db");
            try
            {
                var commands = new List<string>();
                var replyToSend = new ExternalMigrationResult(true, "Imported") { ManagedCertificateId = "new-item-1", State = ExternalMigrationState.Imported };

                var stateProvider = new Mock<IInstanceManagementStateProvider>();
                stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
                stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-remote-1");
                stateProvider.Setup(x => x.GetManagedInstanceItems()).Returns(new ConcurrentDictionary<string, ManagedInstanceItems>());
                stateProvider.Setup(x => x.GetConnectedInstances()).Returns([]);
                stateProvider
                    .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _, CancellationToken _) =>
                    {
                        commands.Add(cmd.CommandType);
                        return cmd.CommandType switch
                        {
                            ManagementHubCommands.PerformExternalItemImport => new InstanceCommandResult { CommandId = cmd.CommandId, Value = JsonSerializer.Serialize(replyToSend) },
                            ManagementHubCommands.GetManagedItems => new InstanceCommandResult { CommandId = cmd.CommandId, Value = JsonSerializer.Serialize(new ManagedInstanceItems { InstanceId = "remote-1", Items = [] }) },
                            ManagementHubCommands.GetCertificateAuthorities => new InstanceCommandResult { CommandId = cmd.CommandId, Value = JsonSerializer.Serialize(new List<CertificateAuthority>()) },
                            _ => new InstanceCommandResult { CommandId = cmd.CommandId, Value = "{}" }
                        };
                    });

                var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
                hubClients.Setup(x => x.Client("conn-remote-1")).Returns(Mock.Of<IInstanceManagementHub>());
                var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
                hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

                var activityStore = new ActivityStore(activityDb);
                var activityRecorder = new ActivityRecorder(activityStore, stateProvider.Object);
                var api = new ManagementAPI(stateProvider.Object, hubContext.Object, CreateManagerMock().Object, Mock.Of<ILogger<ManagementAPI>>(), activityRecorder);

                var success = await api.PerformExternalItemImport("remote-1", "ext-win-acme-1", new ExternalMigrationRequest { SourceFileHash = "HASH" }, null);

                Assert.IsTrue(success.IsSuccess);
                Assert.AreEqual("new-item-1", success.ManagedCertificateId);
                CollectionAssert.Contains(commands, ManagementHubCommands.PerformExternalItemImport);
                CollectionAssert.Contains(commands, ManagementHubCommands.GetManagedItems, "Successful stage refreshes the instance's managed items on the hub");

                var events = await activityStore.GetEventsAsync(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), [ActivityEventTypes.ItemMigration]);
                Assert.AreEqual(1, events.Count);
                Assert.AreEqual("new-item-1", events[0].ManagedItemId);
                StringAssert.Contains(events[0].Detail, "Import: succeeded.");

                // Failure should not refresh items, and should still record the failed stage
                commands.Clear();
                replyToSend = new ExternalMigrationResult(false, "Blocked");

                var failed = await api.PerformExternalItemImport("remote-1", "ext-win-acme-1", new ExternalMigrationRequest(), null);

                Assert.IsFalse(failed.IsSuccess);
                CollectionAssert.DoesNotContain(commands, ManagementHubCommands.GetManagedItems, "A failed stage must not trigger an item refresh");
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (File.Exists(activityDb))
                {
                    File.Delete(activityDb);
                }
            }
        }

        [TestMethod]
        public async Task RemoveExternalItemSource_SkipsActivityWhenPreviewOnly_AndRecordsDeletedFilesWhenExecuted()
        {
            var activityDb = Path.Combine(Path.GetTempPath(), $"certify-mgmtapi-remove-{Guid.NewGuid():N}.db");
            try
            {
                var stateProvider = new Mock<IInstanceManagementStateProvider>();
                stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
                stateProvider.Setup(x => x.GetConnectionIdForInstance("remote-1")).Returns("conn-remote-1");
                stateProvider.Setup(x => x.GetManagedInstanceItems()).Returns(new ConcurrentDictionary<string, ManagedInstanceItems>());
                stateProvider.Setup(x => x.GetConnectedInstances()).Returns([]);
                stateProvider
                    .Setup(x => x.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _, CancellationToken _) => cmd.CommandType switch
                    {
                        ManagementHubCommands.RemoveExternalItemSource => new InstanceCommandResult
                        {
                            CommandId = cmd.CommandId,
                            Value = JsonSerializer.Serialize(new ExternalMigrationResult(true, "Deleted")
                            {
                                ManagedCertificateId = "item-1",
                                State = ExternalMigrationState.SourceRemoved,
                                Steps = [new ActionStep("Delete", "Delete", "cf.renewal.json.certify-migrated")]
                            })
                        },
                        ManagementHubCommands.GetManagedItems => new InstanceCommandResult { CommandId = cmd.CommandId, Value = JsonSerializer.Serialize(new ManagedInstanceItems { InstanceId = "remote-1", Items = [] }) },
                        ManagementHubCommands.GetCertificateAuthorities => new InstanceCommandResult { CommandId = cmd.CommandId, Value = JsonSerializer.Serialize(new List<CertificateAuthority>()) },
                        _ => new InstanceCommandResult { CommandId = cmd.CommandId, Value = "{}" }
                    });

                var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
                hubClients.Setup(x => x.Client("conn-remote-1")).Returns(Mock.Of<IInstanceManagementHub>());
                var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
                hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

                var activityStore = new ActivityStore(activityDb);
                var activityRecorder = new ActivityRecorder(activityStore, stateProvider.Object);
                var api = new ManagementAPI(stateProvider.Object, hubContext.Object, CreateManagerMock().Object, Mock.Of<ILogger<ManagementAPI>>(), activityRecorder);

                var preview = await api.RemoveExternalItemSource("remote-1", "item-1", new ExternalMigrationActionRequest { PreviewOnly = true }, null);
                Assert.IsTrue(preview.IsSuccess);
                Assert.AreEqual(0, (await activityStore.GetEventsAsync(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), [ActivityEventTypes.ItemMigration])).Count, "Preview-only removal writes no activity event");

                var executed = await api.RemoveExternalItemSource("remote-1", "item-1", new ExternalMigrationActionRequest { PreviewOnly = false }, null);
                Assert.IsTrue(executed.IsSuccess);

                var events = await activityStore.GetEventsAsync(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5), [ActivityEventTypes.ItemMigration]);
                Assert.AreEqual(1, events.Count);
                StringAssert.Contains(events[0].Detail, "Remove source: succeeded.");
                StringAssert.Contains(events[0].Detail, "cf.renewal.json.certify-migrated");
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (File.Exists(activityDb))
                {
                    File.Delete(activityDb);
                }
            }
        }

        [TestMethod]
        public async Task ExternalMigrationStage_ReturnsFailure_WhenInstanceIsDisconnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            var api = new ManagementAPI(stateProvider.Object, hubContext.Object, CreateManagerMock().Object, Mock.Of<ILogger<ManagementAPI>>());

            var result = await api.CutOverExternalItemMigration("remote-offline", "item-1", null);

            Assert.IsFalse(result.IsSuccess);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.Message));
        }

        [TestMethod]
        public async Task UpdateAcmeAccount_ReturnsFailure_WhenInstanceIsDisconnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            var api = new ManagementAPI(stateProvider.Object, hubContext.Object, CreateManagerMock().Object, Mock.Of<ILogger<ManagementAPI>>());

            var result = await api.UpdateAcmeAccount("remote-offline", "acct-1", new ContactRegistration { Title = "Custom" }, null);

            Assert.IsNotNull(result);
            Assert.IsFalse(result.IsSuccess);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.Message));
        }

        [TestMethod]
        public async Task ChangeAcmeAccountKey_ReturnsFailure_WhenInstanceIsDisconnected()
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            var api = new ManagementAPI(stateProvider.Object, hubContext.Object, CreateManagerMock().Object, Mock.Of<ILogger<ManagementAPI>>());

            var result = await api.ChangeAcmeAccountKey("remote-offline", "acct-1", new AccountKeyChangeRequest { NewKeyType = StandardKeyTypes.MLDSA44 }, null);

            Assert.IsNotNull(result);
            Assert.IsFalse(result.IsSuccess);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.Message));
        }

        private static (ManagementAPI Api, Dictionary<string, Mock<IInstanceManagementHub>> HubClients, Mock<ICertifyManager> Manager) CreateConnectedInstances(params string[] instanceIds)
        {
            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(x => x.GetManagementHubInstanceId()).Returns("hub-instance");
            stateProvider.Setup(x => x.GetConnectedInstances())
                .Returns(instanceIds.Select(id => new ManagedInstanceInfo { Id = id, InstanceId = id, Title = id }).ToList());

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            var instanceClients = new Dictionary<string, Mock<IInstanceManagementHub>>();

            foreach (var id in instanceIds)
            {
                instanceClients[id] = new Mock<IInstanceManagementHub>();
                stateProvider.Setup(x => x.GetConnectionIdForInstance(id)).Returns($"conn-{id}");
                hubClients.Setup(x => x.Client($"conn-{id}")).Returns(instanceClients[id].Object);
            }

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(x => x.Clients).Returns(hubClients.Object);

            var manager = CreateManagerMock();

            return (new ManagementAPI(stateProvider.Object, hubContext.Object, manager.Object, Mock.Of<ILogger<ManagementAPI>>()), instanceClients, manager);
        }

        private static bool HasExpectedRejoinPayload(InstanceCommandRequest command, string clientId, string secret)
        {
            var payload = JsonSerializer.Deserialize<ManagementHubRejoinRequest>(command.Value ?? "{}", Certify.Shared.JsonOptions.DefaultJsonSerializerOptions);
            return payload?.JoiningCredential.ClientId == clientId
                && payload.JoiningCredential.Secret == secret
                && payload.ReissueRequestAuthSecret;
        }

        private static Mock<ICertifyManager> CreateManagerMock()
        {
            var accessControl = new Mock<IAccessControl>();
            accessControl
                .Setup(x => x.GetLatestManagedInstanceJoiningKey(It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(new AccessToken
                {
                    ClientId = "join-client",
                    Secret = "join-secret",
                    DateCreated = DateTimeOffset.UtcNow
                });

            var manager = new Mock<ICertifyManager>();
            manager.Setup(x => x.GetCurrentAccessControl()).ReturnsAsync(accessControl.Object);
            manager.Setup(x => x.SetHubManagedInstanceRequestAuthSecretHash(It.IsAny<string>(), It.IsAny<string?>()))
                .ReturnsAsync(new ActionResult("Updated", true));
            return manager;
        }
    }
}
