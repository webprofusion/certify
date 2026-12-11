using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Hub;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// The account private key and EAB key are only used by the instance holding an ACME account, so the instance does
    /// not send them to the hub when it lists its accounts. The account key is only sent when an account is exported.
    /// </summary>
    [TestClass]
    public class HubAcmeAccountSecretsTests
    {
        private const string AccountKey = "-----BEGIN PRIVATE KEY-----";
        private const string EabKey = "eab-hmac";

        private static CertifyManager CreateManager()
        {
            var account = new AccountDetails
            {
                StorageKey = "acct-1",
                ID = "acct-1",
                Email = "admin@example.com",
                AccountURI = "https://acme.example.com/acct/1",
                AccountFingerprint = "ab:cd",
                AccountKey = AccountKey,
                EabKeyId = "eab-1",
                EabKey = EabKey
            };

            var credentials = new Mock<ICredentialsManager>();
            credentials
                .Setup(c => c.GetCredentials(StandardAuthTypes.STANDARD_ACME_ACCOUNT, null))
                .ReturnsAsync([new StoredCredential { StorageKey = "acct-1", Title = "Account 1" }]);
            credentials
                .Setup(c => c.GetUnlockedCredential("acct-1"))
                .ReturnsAsync(() => JsonConvert.SerializeObject(account));

            var manager = new CertifyManager();

            var field = typeof(CertifyManager).GetField("_credentialsManager", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "_credentialsManager should be available for testing");
            field.SetValue(manager, credentials.Object);

            return manager;
        }

        [TestMethod]
        public async Task GetAcmeAccountsCommand_DoesNotSendAccountKeyOrEabKey()
        {
            var manager = CreateManager();

            var result = await manager.PerformHubCommandWithResult(new InstanceCommandRequest(ManagementHubCommands.GetAcmeAccounts));

            Assert.IsFalse(result.Value.Contains(AccountKey), "the account private key should not be sent to the hub");
            Assert.IsFalse(result.Value.Contains(EabKey), "the EAB key should not be sent to the hub");

            var account = ((List<AccountDetails>)result.ObjectValue).Single();
            Assert.AreEqual(string.Empty, account.AccountKey);
            Assert.IsNull(account.EabKey);
            Assert.AreEqual("https://acme.example.com/acct/1", account.AccountURI);
            Assert.AreEqual("ab:cd", account.AccountFingerprint);
            Assert.AreEqual("eab-1", account.EabKeyId);
        }

        [TestMethod]
        public async Task ExportAcmeAccountCommand_SendsAccountKeyWithoutEabKey()
        {
            // an existing account is added to another instance from its account URI and key alone
            var manager = CreateManager();

            var result = await manager.PerformHubCommandWithResult(new InstanceCommandRequest(ManagementHubCommands.ExportAcmeAccount, [new("storageKey", "acct-1")]));

            Assert.IsFalse(result.Value.Contains(EabKey), "the EAB key should not be sent to the hub");

            var export = (AcmeAccountExportResult)result.ObjectValue;
            Assert.IsTrue(export.IsSuccess, export.Message);
            Assert.AreEqual("https://acme.example.com/acct/1", export.Result.AccountURI);
            Assert.AreEqual(AccountKey, export.Result.AccountKey);
            Assert.IsNull(export.Result.EabKey);
        }

        [TestMethod]
        public async Task ExportAcmeAccountCommand_UnknownAccount_ReportsNotFound()
        {
            var manager = CreateManager();

            var result = await manager.PerformHubCommandWithResult(new InstanceCommandRequest(ManagementHubCommands.ExportAcmeAccount, [new("storageKey", "not-an-account")]));

            var export = (AcmeAccountExportResult)result.ObjectValue;
            Assert.IsFalse(export.IsSuccess);
            Assert.AreEqual("Account not found.", export.Message);
            Assert.IsNull(export.Result);
        }

        [TestMethod]
        public async Task GetAccountRegistrations_StillReturnsAccountKeyAndEabKey()
        {
            // the local service and desktop app use both keys, for account export and editing
            var manager = CreateManager();

            await manager.PerformHubCommandWithResult(new InstanceCommandRequest(ManagementHubCommands.GetAcmeAccounts));

            var account = (await manager.GetAccountRegistrations()).Single();
            Assert.AreEqual(AccountKey, account.AccountKey);
            Assert.AreEqual(EabKey, account.EabKey);
        }

        [TestMethod]
        public async Task UpdateAcmeAccountCommand_UpdatesCustomTitleWithoutCallingCaWhenEmailUnchanged()
        {
            var storedJson = JsonConvert.SerializeObject(new AccountDetails
            {
                StorageKey = "acct-1",
                ID = "acct-1",
                CertificateAuthorityId = StandardCertAuthorities.LETS_ENCRYPT,
                IsStagingAccount = true,
                Email = "admin@example.com",
                AccountURI = "https://acme.example.com/acct/1",
                AccountFingerprint = "ab:cd",
                AccountKey = AccountKey
            });
            StoredCredential? savedCredential = null;

            var credentials = new Mock<ICredentialsManager>();
            credentials
                .Setup(c => c.GetCredentials(StandardAuthTypes.STANDARD_ACME_ACCOUNT, null))
                .ReturnsAsync([new StoredCredential { StorageKey = "acct-1", Title = "letsencrypt.org_Staging" }]);
            credentials
                .Setup(c => c.GetUnlockedCredential("acct-1"))
                .ReturnsAsync(() => storedJson);
            credentials
                .Setup(c => c.Update(It.IsAny<StoredCredential>()))
                .Callback<StoredCredential>(c =>
                {
                    savedCredential = c;
                    storedJson = c.Secret;
                })
                .ReturnsAsync((StoredCredential c) => c);

            var manager = new CertifyManager();
            typeof(CertifyManager).GetField("_credentialsManager", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, credentials.Object);

            var registration = new ContactRegistration
            {
                StorageKey = "acct-1",
                Title = "Staging ML-DSA Test",
                EmailAddress = "admin@example.com",
                AgreedToTermsAndConditions = true
            };

            var cmd = new InstanceCommandRequest(ManagementHubCommands.UpdateAcmeAccount, [
                new("storageKey", "acct-1"),
                new("registration", System.Text.Json.JsonSerializer.Serialize(registration))
            ]);

            var result = await manager.PerformHubCommandWithResult(cmd);

            var action = (ActionResult)result.ObjectValue;
            Assert.IsTrue(action.IsSuccess, action.Message);
            Assert.IsNotNull(savedCredential);
            Assert.AreEqual("Staging ML-DSA Test", savedCredential.Title);

            var savedAccount = JsonConvert.DeserializeObject<AccountDetails>(savedCredential.Secret);
            Assert.IsNotNull(savedAccount);
            Assert.AreEqual("Staging ML-DSA Test", savedAccount.Title);
            Assert.AreEqual("admin@example.com", savedAccount.Email);
        }

        [TestMethod]
        public async Task ChangeAcmeAccountKeyCommand_ReturnsPlainActionResultWithoutSecrets()
        {
            var manager = CreateManager();

            var cmd = new InstanceCommandRequest(ManagementHubCommands.ChangeAcmeAccountKey, [
                new("storageKey", "acct-1"),
                new("request", System.Text.Json.JsonSerializer.Serialize(new AccountKeyChangeRequest { NewKeyType = StandardKeyTypes.MLDSA44 }))
            ]);

            var result = await manager.PerformHubCommandWithResult(cmd);

            Assert.IsInstanceOfType<ActionResult>(result.ObjectValue);
            Assert.IsFalse(result.ObjectValue is ActionResult<AccountDetails>, "key change hub reply should never carry AccountDetails/secrets");
            Assert.IsFalse(result.Value.Contains(AccountKey));
        }
    }
}
