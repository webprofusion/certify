using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Certify.Config;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Providers;
using Certify.Providers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// A managed certificate can use a stored credential for its PFX password as well as for its challenges, tasks and
    /// subscription source. A credential it uses must not be deleted, and a missing password credential must not lead to a
    /// PFX built or read with a blank password
    /// </summary>
    [TestClass]
    public class PfxPasswordCredentialTests
    {
        private static ManagedCertificate CreateItem() => new()
        {
            Id = Guid.NewGuid().ToString(),
            Name = "pfx password test",
            RequestConfig = new CertRequestConfig
            {
                PrimaryDomain = "test.example.com",
                Challenges = new ObservableCollection<CertRequestChallengeConfig> { new() { ChallengeCredentialKey = "challenge-cred" } }
            },
            PreRequestTasks = new ObservableCollection<DeploymentTaskConfig> { new() { ChallengeCredentialKey = "pre-task-cred" } },
            PostRequestTasks = new ObservableCollection<DeploymentTaskConfig> { new() { ChallengeCredentialKey = "post-task-cred" } },
            CertificatePasswordCredentialId = "pfx-cred",
            ExternalSource = new ExternalCertificateSubscription { CredentialKey = "source-cred" }
        };

        [TestMethod, Description("Every credential an item references is listed once, and blank references are left out")]
        public void StoredCredentialKeys_IncludeAllReferences()
        {
            var item = CreateItem();
            item.PostRequestTasks.Add(new DeploymentTaskConfig { ChallengeCredentialKey = "" });
            item.PostRequestTasks.Add(new DeploymentTaskConfig { ChallengeCredentialKey = "pre-task-cred" });

            CollectionAssert.AreEquivalent(
                new[] { "challenge-cred", "pre-task-cred", "post-task-cred", "pfx-cred", "source-cred" },
                item.GetStoredCredentialKeys().ToArray());
        }

        [TestMethod, Description("An item with no tasks, challenges or source lists no credentials")]
        public void StoredCredentialKeys_EmptyItem()
        {
            Assert.IsFalse(new ManagedCertificate().GetStoredCredentialKeys().Any());
        }

        private static IManagedItemStore StoreOf(params ManagedCertificate[] items)
        {
            var store = new Mock<IManagedItemStore>();
            store.Setup(s => s.Find(It.IsAny<ManagedCertificateFilter>())).ReturnsAsync(items.ToList());
            return store.Object;
        }

        [TestMethod, Description("A credential used only as an item's PFX password is in use")]
        public async Task PfxPasswordCredential_IsInUse()
        {
            var store = StoreOf(new ManagedCertificate { Id = "item-1", Name = "item", CertificatePasswordCredentialId = "pfx-cred", RequestConfig = new CertRequestConfig() });

            Assert.IsTrue(await CredentialsUtil.IsCredentialInUse(store, "pfx-cred"));
            Assert.IsFalse(await CredentialsUtil.IsCredentialInUse(store, "unused-cred"));
        }

        [TestMethod, Description("A credential used only by a deployment task is in use")]
        public async Task TaskCredential_IsInUse()
        {
            Assert.IsTrue(await CredentialsUtil.IsCredentialInUse(StoreOf(CreateItem()), "post-task-cred"));
        }

        [TestMethod, Description("The default PFX password credential cannot be deleted")]
        public async Task DefaultPfxPasswordCredential_IsNotDeleted()
        {
            var previous = CoreAppSettings.Current.DefaultKeyCredentials;
            CoreAppSettings.Current.DefaultKeyCredentials = "default-pfx-cred";

            try
            {
                var inner = new Mock<ICredentialsManager>();
                var manager = new LinkedCredentialsManager(inner.Object, null);

                var result = await manager.Delete(StoreOf(), "default-pfx-cred");

                Assert.IsFalse(result.IsSuccess);
                inner.Verify(m => m.Delete(It.IsAny<IManagedItemStore>(), It.IsAny<string>()), Times.Never);
            }
            finally
            {
                CoreAppSettings.Current.DefaultKeyCredentials = previous;
            }
        }

        [TestMethod, Description("Redeploying an item whose PFX password credential is missing fails with a message naming the credential, rather than reading the PFX with a blank password")]
        public async Task Deploy_WithMissingPasswordCredential_Fails()
        {
            var pfxPath = Path.Combine(Path.GetTempPath(), $"certify-pfxpwd-{Guid.NewGuid():N}.pfx");
            File.WriteAllText(pfxPath, "certificate");

            try
            {
                var credentials = new Mock<ICredentialsManager>();
                credentials.Setup(c => c.GetUnlockedCredentialsDictionary("pfx-cred")).ReturnsAsync((Dictionary<string, string>)null);

                var manager = new CertifyManager();
                typeof(CertifyManager).GetField("_credentialsManager", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(manager, credentials.Object);

                var item = CreateItem();
                item.CertificatePath = pfxPath;

                var result = await manager.DeployCertificate(item);

                Assert.IsFalse(result.IsSuccess);
                StringAssert.Contains(result.Message, "[pfx-cred] could not be read");
            }
            finally
            {
                File.Delete(pfxPath);
            }
        }
    }
}
