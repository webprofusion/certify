using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Certify.Config;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Plugins;
using Certify.Models.Providers;
using Certify.Providers;
using Certify.Providers.DeploymentTasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// Verifies that a newly issued certificate is persisted to the item store before post-request deployment tasks run,
    /// so tasks that export the certificate via the Management Hub or local API (such as Aruba ClearPass) serve the
    /// newly issued certificate instead of the previous one.
    /// </summary>
    [TestClass]
    public class PostRequestTaskCertificatePersistenceTests
    {
        private sealed class RecordingItemStore : IManagedItemStore
        {
            private readonly Dictionary<string, ManagedCertificate> _items = new(StringComparer.OrdinalIgnoreCase);

            public int UpdateCount { get; private set; }

            public RecordingItemStore(params ManagedCertificate[] items)
            {
                foreach (var item in items)
                {
                    _items[item.Id] = item.Clone();
                }
            }

            public Task<ManagedCertificate> Update(ManagedCertificate managedCertificate)
            {
                UpdateCount++;
                _items[managedCertificate.Id] = managedCertificate.Clone();
                return Task.FromResult(managedCertificate);
            }

            public Task<ManagedCertificate> GetById(string siteId)
                => Task.FromResult(_items.TryGetValue(siteId, out var item) ? item.Clone() : null);

            public Task<List<ManagedCertificate>> Find(ManagedCertificateFilter filter)
                => Task.FromResult(_items.Values.Select(i => i.Clone()).ToList());

            public bool Init(string connectionString, ILog log, string instanceId = null) => true;
            public Task<bool> IsInitialised() => Task.FromResult(true);
            public Task DeleteAll() => Task.CompletedTask;
            public Task StoreAll(IEnumerable<ManagedCertificate> list) => Task.CompletedTask;
            public Task Delete(ManagedCertificate site) => Task.CompletedTask;
            public Task DeleteByName(string nameStartsWith) => Task.CompletedTask;
            public Task<long> CountAll(ManagedCertificateFilter filter) => Task.FromResult((long)_items.Count);
            public Task PerformMaintenance() => Task.CompletedTask;
        }

        private sealed class ExportInspectingTaskProvider : IDeploymentTaskProvider
        {
            public const string ProviderId = "Certify.Providers.DeploymentTasks.TestExportInspector";

            private readonly Func<string, Task> _onExecute;

            public ExportInspectingTaskProvider(Func<string, Task> onExecute) => _onExecute = onExecute;

            public DeploymentProviderDefinition GetDefinition(DeploymentProviderDefinition currentDefinition = null) => new()
            {
                Id = ProviderId,
                Title = "Test Export Inspector",
                UsageType = DeploymentProviderUsage.PostRequest,
                SupportedContexts = DeploymentContextType.LocalAsService
            };

            public async Task<List<ActionResult>> Execute(DeploymentTaskExecutionParams execParams)
            {
                var managedCert = ManagedCertificate.GetManagedCertificate(execParams.Subject);
                await _onExecute(managedCert?.Id);
                return [new ActionResult("OK", true)];
            }

            public Task<List<ActionResult>> Validate(DeploymentTaskExecutionParams execParams)
                => Task.FromResult(new List<ActionResult>());
        }

        private sealed class SingleTaskPlugin : IDeploymentTaskProviderPlugin
        {
            private readonly IDeploymentTaskProvider _provider;

            public SingleTaskPlugin(IDeploymentTaskProvider provider) => _provider = provider;

            public List<DeploymentProviderDefinition> GetProviders(Type pluginType) => [_provider.GetDefinition()];

            public IDeploymentTaskProvider GetProvider(Type pluginType, string id)
                => string.Equals(id, _provider.GetDefinition().Id, StringComparison.OrdinalIgnoreCase) ? _provider : null;
        }

        private ILog _log;
        private string _tempDir;
        private string _oldPfxPath;
        private string _newPfxPath;
        private string _oldThumbprint;
        private string _newThumbprint;

        [TestInitialize]
        public void Setup()
        {
            _log = new Loggy(LoggerFactory.Create(builder => builder.AddDebug()).CreateLogger<PostRequestTaskCertificatePersistenceTests>());
            _tempDir = Path.Combine(Path.GetTempPath(), "certify-posttask-persist-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            (_oldPfxPath, _oldThumbprint) = CreateSelfSignedPfx(Path.Combine(_tempDir, "old.pfx"), "CN=old.example.com");
            (_newPfxPath, _newThumbprint) = CreateSelfSignedPfx(Path.Combine(_tempDir, "new.pfx"), "CN=new.example.com");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }

        private static (string Path, string Thumbprint) CreateSelfSignedPfx(string path, string subject)
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, ""));
            return (path, cert.Thumbprint);
        }

        private static void SetPrivateField(CertifyManager manager, string fieldName, object value)
        {
            var field = typeof(CertifyManager).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{fieldName} should be available for testing");
            field.SetValue(manager, value);
        }

        private static CertifyManager CreateManager(IManagedItemStore itemStore, IDeploymentTaskProvider taskProvider = null)
        {
            var manager = new CertifyManager();
            var pluginManager = new PluginManager();
            if (taskProvider != null)
            {
                pluginManager.DeploymentTaskProviders = [new SingleTaskPlugin(taskProvider)];
            }

            SetPrivateField(manager, "_itemManager", itemStore);
            SetPrivateField(manager, "_pluginManager", pluginManager);
            SetPrivateField(manager, "_serverConfig", new Certify.Shared.ServiceConfig());

            return manager;
        }

        private async Task<bool> PerformPostRequestTasks(CertifyManager manager, ManagedCertificate item, CertificateRequestResult result, bool isFinalRequestStage)
        {
            var method = typeof(CertifyManager).GetMethod("PerformPostRequestTasksIfApplicable", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(method, "PerformPostRequestTasksIfApplicable should be available for testing");

            return await (Task<bool>)method.Invoke(manager, [_log, item, result, false, item.RenewalFailureCount, isFinalRequestStage, null])!;
        }

        private ManagedCertificate CreateItem(string pfxPath, string thumbprint, string taskTypeId, TaskTriggerType trigger = TaskTriggerType.ON_SUCCESS)
        {
            return new ManagedCertificate
            {
                Id = "mc-clearpass-test",
                Name = "ClearPass Cert",
                IncludeInAutoRenew = true,
                ItemType = ManagedCertificateType.SSL_ACME,
                CertificatePath = pfxPath,
                CertificateThumbprintHash = thumbprint,
                DateStart = DateTimeOffset.UtcNow.AddHours(-1),
                DateExpiry = DateTimeOffset.UtcNow.AddDays(89),
                DateRenewed = DateTimeOffset.UtcNow,
                LastPrimaryRequest = new RequestStageStatus { Status = RequestState.Success, Message = "New certificate received OK." },
                LastBindingDeployment = new RequestStageStatus { Status = RequestState.Success, Message = "New certificate received OK." },
                RequestConfig = new CertRequestConfig { PrimaryDomain = "wifi.example.com", EnableFailureNotifications = false },
                PostRequestTasks = new ObservableCollection<DeploymentTaskConfig>
                {
                    new()
                    {
                        Id = "task-1",
                        TaskName = "Deploy to ClearPass",
                        TaskTypeId = taskTypeId,
                        TaskTrigger = trigger
                    }
                }
            };
        }

        [TestMethod]
        public async Task StandardRequestPersistsNewCertificateBeforePostRequestTasksSoExportServesNewCert()
        {
            // Store still holds the previous certificate, as happens right after CompleteCertificateRequest finishes.
            var storedItem = CreateItem(_oldPfxPath, _oldThumbprint, ExportInspectingTaskProvider.ProviderId);
            var itemStore = new RecordingItemStore(storedItem);

            // In-memory item now points to the newly issued certificate.
            var renewedItem = CreateItem(_newPfxPath, _newThumbprint, ExportInspectingTaskProvider.ProviderId);

            string exportedThumbprintDuringTask = null;
            CertifyManager manager = null;

            var taskProvider = new ExportInspectingTaskProvider(async managedCertId =>
            {
                var export = await manager!.ExportCertificate(managedCertId, "pfx");
                Assert.IsTrue(export.IsSuccess, export.Message);
                using var exportedCert = X509CertificateLoader.LoadPkcs12(export.Result, "");
                exportedThumbprintDuringTask = exportedCert.Thumbprint;
            });

            manager = CreateManager(itemStore, taskProvider);

            var requestResult = new CertificateRequestResult(renewedItem, isSuccess: true, "New certificate received OK.")
            {
                PrimaryRequest = new RequestStageStatus { Status = RequestState.Success, Message = "New certificate received OK." }
            };

            var tasksRan = await PerformPostRequestTasks(manager, renewedItem, requestResult, isFinalRequestStage: false);

            Assert.IsTrue(tasksRan);
            Assert.IsTrue(requestResult.IsSuccess);
            Assert.AreEqual(1, itemStore.UpdateCount, "The newly issued certificate should be persisted before post-request tasks run.");
            Assert.AreEqual(_newThumbprint, exportedThumbprintDuringTask, "ExportCertificate called during a post-request task must return the newly issued certificate, not the previous one.");
            Assert.AreNotEqual(_oldThumbprint, exportedThumbprintDuringTask);
        }

        [TestMethod]
        public async Task FailedPrimaryRequestDoesNotPersistBeforeOnErrorPostRequestTasks()
        {
            var storedItem = CreateItem(_oldPfxPath, _oldThumbprint, ExportInspectingTaskProvider.ProviderId, TaskTriggerType.ON_ERROR);
            var itemStore = new RecordingItemStore(storedItem);

            var observedUpdateCountDuringTask = -1;
            var taskProvider = new ExportInspectingTaskProvider(_ =>
            {
                observedUpdateCountDuringTask = itemStore.UpdateCount;
                return Task.CompletedTask;
            });

            var manager = CreateManager(itemStore, taskProvider);

            var requestResult = new CertificateRequestResult(storedItem, isSuccess: false, "Order failed")
            {
                PrimaryRequest = new RequestStageStatus { Status = RequestState.Error, Message = "Order failed" }
            };

            var tasksRan = await PerformPostRequestTasks(manager, storedItem, requestResult, isFinalRequestStage: false);

            Assert.IsTrue(tasksRan);
            Assert.AreEqual(0, observedUpdateCountDuringTask, "A failed primary request has no new certificate to persist before tasks run.");
        }

        [TestMethod]
        public async Task SubscriptionRequestDoesNotRedundantlyPersistBeforePostRequestTasks()
        {
            var storedItem = CreateItem(_newPfxPath, _newThumbprint, ExportInspectingTaskProvider.ProviderId);
            storedItem.ItemType = ManagedCertificateType.SSL_ExternalSubscription;
            var itemStore = new RecordingItemStore(storedItem);

            var observedUpdateCountDuringTask = -1;
            var taskProvider = new ExportInspectingTaskProvider(_ =>
            {
                observedUpdateCountDuringTask = itemStore.UpdateCount;
                return Task.CompletedTask;
            });

            var manager = CreateManager(itemStore, taskProvider);

            var requestResult = new CertificateRequestResult(storedItem, isSuccess: true, "Subscription deployed")
            {
                PrimaryRequest = new RequestStageStatus { Status = RequestState.Success, Message = "Subscription deployed" }
            };

            var tasksRan = await PerformPostRequestTasks(manager, storedItem, requestResult, isFinalRequestStage: true);

            Assert.IsTrue(tasksRan);
            Assert.AreEqual(0, observedUpdateCountDuringTask, "A subscription request has already persisted its certificate before post-request tasks run.");
            Assert.AreEqual(1, itemStore.UpdateCount, "A subscription request persists its final task run state after tasks complete.");
        }
    }
}
