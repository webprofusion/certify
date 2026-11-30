#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Certify.Datastore.SQLite;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Config.Migration;
using Certify.Models.Hub;
using Certify.Models.Plugins;
using Certify.Models.Providers;
using Certify.Providers;
using Certify.Providers.CertificateManagers;
using Certify.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Core.Tests
{
    /// <summary>
    /// End-to-end integration tests for migrating externally managed certificates (win-acme, simple-acme, certbot,
    /// acme.sh) through CertifyManager, real certificate manager plugins, and real SQLite item/credential stores
    /// using isolated temporary folders.
    /// </summary>
    [TestClass]
    public class ExternalMigrationIntegrationTests
    {
        private string _root = string.Empty;
        private string _appData = string.Empty;
        private string _sourcesRoot = string.Empty;
        private string? _previousAppDataEnv;
        private List<CertificateManagerPreference>? _previousCertManagerPrefs;
        private PluginManager? _previousPluginManager;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"certify-ext-mig-int-{Guid.NewGuid():N}");
            _appData = Path.Combine(_root, "appdata");
            _sourcesRoot = Path.Combine(_root, "sources");
            Directory.CreateDirectory(_appData);
            Directory.CreateDirectory(_sourcesRoot);

            _previousAppDataEnv = Environment.GetEnvironmentVariable("CERTIFY_APPDATA_PATH");
            _previousCertManagerPrefs = CoreAppSettings.Current.CertificateManagers;
            _previousPluginManager = PluginManager.CurrentInstance;
            Environment.SetEnvironmentVariable("CERTIFY_APPDATA_PATH", _appData);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Environment.SetEnvironmentVariable("CERTIFY_APPDATA_PATH", _previousAppDataEnv);
            CoreAppSettings.Current.CertificateManagers = _previousCertManagerPrefs;
            SetCurrentPluginManager(_previousPluginManager);

            if (Directory.Exists(_root))
            {
                try
                {
                    Directory.Delete(_root, true);
                }
                catch (IOException)
                {
                    // best effort cleanup of temp folder
                }
            }
        }

        private async Task<(CertifyManager Manager, SQLiteManagedItemStore ItemStore, SQLiteCredentialStore CredStore)> CreateManager(
            Dictionary<string, string> providerPaths,
            ICertificateManagerProviderPlugin? customPlugin = null,
            IManagedItemStore? overrideItemStore = null)
        {
            CoreAppSettings.Current.CertificateManagers = providerPaths.Select(kv => new CertificateManagerPreference
            {
                Id = kv.Key,
                ConfigPath = kv.Value,
                LogPath = kv.Value,
                IsEnabled = true
            }).ToList();
            CoreAppSettings.Current.EnableHttpChallengeServer = false;
            CoreAppSettings.Current.DefaultCertificateAuthority = StandardCertAuthorities.LETS_ENCRYPT;
            SettingsManager.SaveAppSettings();

            var log = new Loggy(LoggerFactory.Create(b => b.AddDebug()).CreateLogger<ExternalMigrationIntegrationTests>());
            var itemStore = new SQLiteManagedItemStore(storageSubfolder: null, log: log);
            var credStore = new SQLiteCredentialStore(storageSubfolder: null, log: log);

            // Seed a production Let's Encrypt account in the real credential store so plans map onto an existing account
            var account = new AccountDetails
            {
                ID = "test-le-account",
                StorageKey = "test-le-account",
                CertificateAuthorityId = StandardCertAuthorities.LETS_ENCRYPT,
                IsStagingAccount = false,
                Email = "admin@example.com",
                AccountURI = "https://acme-v02.api.letsencrypt.org/acme/acct/1",
                AccountKey = "dummy-key"
            };
            await credStore.Update(new StoredCredential
            {
                StorageKey = account.StorageKey,
                ProviderType = StandardAuthTypes.STANDARD_ACME_ACCOUNT,
                Title = "Let's Encrypt Test Account",
                Secret = Newtonsoft.Json.JsonConvert.SerializeObject(account)
            });

            var manager = new CertifyManager();
            var pluginManager = new PluginManager
            {
                CertificateManagerProviders = [customPlugin ?? new Certify.Plugin.CertificateManagers.Plugin()],
                DeploymentTaskProviders = [],
                DnsProviderProviders = [new Certify.Providers.DNS.Cloudflare.DnsProviderCloudflareProvider()]
            };

            // challenge provider lookups read the static current instance rather than the manager's plugin manager
            SetCurrentPluginManager(pluginManager);

            var cas = new ConcurrentDictionary<string, CertificateAuthority>();
            foreach (var ca in CertificateAuthority.CoreCertificateAuthorities)
            {
                cas[ca.Id] = ca;
            }

            SetField(manager, "_itemManager", overrideItemStore ?? itemStore);
            SetField(manager, "_credentialsManager", credStore);
            SetField(manager, "_pluginManager", pluginManager);
            SetField(manager, "_certificateAuthorities", cas);
            SetField(manager, "_serverProviders", new List<ITargetWebServer> { new Certify.Core.Management.ServerProviderMock() });
            SetField(manager, "_serviceLog", log);
            SetField(manager, "_serverConfig", new ServiceConfig { HubAssignedInstanceId = "test-instance" });
            SetField(manager, "_challengeResponseService", new Certify.Core.Management.Challenges.ChallengeResponseService(enableProxyAPI: false));

            return (manager, itemStore, credStore);
        }

        private static void SetCurrentPluginManager(PluginManager? pluginManager) =>
            typeof(PluginManager).GetProperty(nameof(PluginManager.CurrentInstance), BindingFlags.Public | BindingFlags.Static)!.SetValue(null, pluginManager);

        private static void SetField(object target, string memberName, object value)
        {
            var field = target.GetType().GetField(memberName, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                field.SetValue(target, value);
                return;
            }

            var prop = target.GetType().GetProperty(memberName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(prop, $"Field or property {memberName} not found on {target.GetType().Name}");
            prop.SetValue(target, value);
        }

        private static string Protect(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        private static (byte[] Pfx, string CertPem, string KeyPem, string ChainPem, string Thumbprint) CreateSelfSignedCert(string domain, string pfxPassword = "")
        {
            using var ecKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={domain}", ecKey, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(domain);
            request.CertificateExtensions.Add(san.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(60));

            using var issuerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var issuer = new CertificateRequest("CN=Test Intermediate", issuerKey, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(60));

            var pfx = cert.Export(X509ContentType.Pfx, pfxPassword);
            return (pfx, cert.ExportCertificatePem(), ecKey.ExportPkcs8PrivateKeyPem(), issuer.ExportCertificatePem(), cert.Thumbprint);
        }

        [TestMethod]
        public async Task WinAcme_FullLifecycle_PreviewImportTestCutOverVerifyAndRemoveSource()
        {
            var wacsRoot = Path.Combine(_sourcesRoot, "win-acme");
            var server = Path.Combine(wacsRoot, "acme-v02.api.letsencrypt.org");
            var cache = Path.Combine(server, "Certificates");
            Directory.CreateDirectory(cache);

            var pfxPassword = "wacs-cache-password";
            var (pfx, _, _, _, thumbprint) = CreateSelfSignedCert("main.example.com", pfxPassword);
            var mainCacheFile = Path.Combine(cache, "main-main-abc.pfx");
            var otherCacheFile = Path.Combine(cache, "other-main-abc.pfx");
            File.WriteAllBytes(mainCacheFile, pfx);
            File.WriteAllText(otherCacheFile, "other");

            var mainRenewal = Path.Combine(server, "main.renewal.json");
            var otherRenewal = Path.Combine(server, "other.renewal.json");

            File.WriteAllText(mainRenewal, $$"""
            {
              "Id": "main",
              "LastFriendlyName": "[Manual] main.example.com",
              "PfxPasswordProtected": "{{Protect(pfxPassword)}}",
              "TargetPluginOptions": { "CommonName": "main.example.com", "AlternativeNames": [ "main.example.com" ], "Plugin": "e239db3b-b42f-48aa-b64f-46d4f3e9941b" },
              "ValidationPluginOptions": { "Plugin": "e45d62b9-f9a8-441e-b95f-c5ee0dcd8040" },
              "CsrPluginOptions": { "ReusePrivateKey": true, "Plugin": "9aadcf71-5241-4c4f-aee1-bfe3f6be3489" },
              "StorePluginOptions": [],
              "InstallationPluginOptions": [],
              "History": [ { "Date": "2025-06-01T00:00:00Z", "Success": true, "OrderResults": [ { "Name": "main", "Success": true, "ExpireDate": "2025-08-30T00:00:00Z", "Thumbprint": "{{thumbprint}}" } ] } ]
            }
            """);

            File.WriteAllText(otherRenewal, """
            {
              "Id": "other",
              "LastFriendlyName": "[Manual] other.example.com",
              "TargetPluginOptions": { "CommonName": "other.example.com", "AlternativeNames": [ "other.example.com" ], "Plugin": "e239db3b-b42f-48aa-b64f-46d4f3e9941b" },
              "ValidationPluginOptions": { "Plugin": "e45d62b9-f9a8-441e-b95f-c5ee0dcd8040" },
              "CsrPluginOptions": { "Plugin": "b9060d4b-c2d3-49ac-b37f-962e7c3cbe9d" },
              "StorePluginOptions": [],
              "InstallationPluginOptions": []
            }
            """);

            var (manager, itemStore, _) = await CreateManager(new Dictionary<string, string> { ["win-acme"] = wacsRoot });
            using (manager)
            {
                // 1. Discovery
                var listed = await manager.GetManagedCertificates(new ManagedCertificateFilter { IncludeExternal = true });
                Assert.IsTrue(listed.Any(i => i.Id == "ext-win-acme-main"));
                Assert.IsTrue(listed.Any(i => i.Id == "ext-win-acme-other"));

                // 2. Preview
                var plan = await manager.PreviewExternalItemMigration("ext-win-acme-main", new ExternalMigrationRequest());
                Assert.IsTrue(plan.CanImport, string.Join("; ", plan.Findings.Where(f => f.IsUnresolved).Select(f => f.Description)));
                Assert.IsTrue(plan.CanAdoptCurrentCertificate);
                Assert.AreEqual(thumbprint, plan.CurrentCertificateThumbprint);

                // 3. Import (adopts PFX, seeds privkey.pem, persists to SQLite)
                var imported = await manager.PerformExternalItemImport("ext-win-acme-main", new ExternalMigrationRequest
                {
                    SourceFileHash = plan.SourceFileHash,
                    AcknowledgeAssumptions = true,
                    AdoptCurrentCertificate = true
                });
                Assert.IsTrue(imported.IsSuccess, imported.Message);
                Assert.AreEqual(ExternalMigrationState.Imported, imported.State);
                Assert.IsNotNull(imported.ManagedCertificateId);

                var stored = await itemStore.GetById(imported.ManagedCertificateId);
                Assert.IsNotNull(stored);
                Assert.IsFalse(stored.IncludeInAutoRenew);
                Assert.AreEqual(ExternalMigrationState.Imported, stored.MigrationInfo?.State);
                Assert.AreEqual(thumbprint, stored.CertificateThumbprintHash);
                Assert.IsTrue(File.Exists(stored.CertificatePath), "Adopted PFX is written into appdata assets");
                Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(stored.CertificatePath)!, "privkey.pem")), "ReusePrivateKey seeds privkey.pem from adopted certificate");

                // Client edits via UpdateManagedCertificate cannot tamper with server-side MigrationInfo
                stored.Name = "Renamed After Import";
                stored.MigrationInfo = null;
                await manager.UpdateManagedCertificate(stored);
                var afterEdit = await itemStore.GetById(imported.ManagedCertificateId);
                Assert.AreEqual(ExternalMigrationState.Imported, afterEdit.MigrationInfo?.State);

                // Re-previewing now recognizes it as already imported
                var rePreview = await manager.PreviewExternalItemMigration("ext-win-acme-main", new ExternalMigrationRequest());
                Assert.AreEqual(imported.ManagedCertificateId, rePreview.ExistingMigratedItemId);

                // 4. Cut over refused before tests pass
                var prematureCutOver = await manager.CutOverExternalItemMigration(imported.ManagedCertificateId);
                Assert.IsFalse(prematureCutOver.IsSuccess);

                // 5. Test passes (DNS01.Manual + GeneratePreview)
                var tested = await manager.TestExternalItemMigration(imported.ManagedCertificateId);
                Assert.IsTrue(tested.IsSuccess, tested.Message);
                Assert.AreEqual(ExternalMigrationState.Tested, tested.State);

                // 6. Cut over disables source renewal and turns on auto renewal
                var cutOver = await manager.CutOverExternalItemMigration(imported.ManagedCertificateId);
                Assert.IsTrue(cutOver.IsSuccess, cutOver.Message);
                Assert.AreEqual(ExternalMigrationState.CutOver, cutOver.State);
                Assert.IsFalse(File.Exists(mainRenewal));
                Assert.IsTrue(File.Exists(mainRenewal + ".certify-migrated"));

                var afterCutOver = await itemStore.GetById(imported.ManagedCertificateId);
                Assert.IsTrue(afterCutOver.IncludeInAutoRenew);

                // External item cache is refreshed after cut over
                var listedAfterCutOver = await manager.GetManagedCertificates(new ManagedCertificateFilter { IncludeExternal = true });
                Assert.IsFalse(listedAfterCutOver.Any(i => i.Id == "ext-win-acme-main"), "Disabled win-acme item drops out of listing");
                Assert.IsTrue(listedAfterCutOver.Any(i => i.Id == "ext-win-acme-other"));

                // 7. Source removal blocked before verification unless confirmed; preview writes nothing
                var unverifiedRemove = await manager.RemoveExternalItemSource(imported.ManagedCertificateId, new ExternalMigrationActionRequest { ConfirmUnverified = false });
                Assert.IsFalse(unverifiedRemove.IsSuccess);

                var previewRemove = await manager.RemoveExternalItemSource(imported.ManagedCertificateId, new ExternalMigrationActionRequest { PreviewOnly = true, ConfirmUnverified = true });
                Assert.IsTrue(previewRemove.IsSuccess);
                Assert.IsTrue(File.Exists(mainRenewal + ".certify-migrated"), "Preview-only removal leaves files untouched");

                // 8. Renewal with a new certificate verifies the migration
                afterCutOver.CertificateThumbprintHash = "NEWTHUMBPRINT999";
                var updateStatus = typeof(CertifyManager).GetMethod("UpdateManagedCertificateStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
                await (Task)updateStatus.Invoke(manager, [afterCutOver, RequestState.Success, "Renewed", null, false, true])!;

                var verified = await itemStore.GetById(imported.ManagedCertificateId);
                Assert.AreEqual(ExternalMigrationState.Verified, verified.MigrationInfo?.State);

                // 9. Verified source removal deletes only this renewal's files
                var removed = await manager.RemoveExternalItemSource(imported.ManagedCertificateId, new ExternalMigrationActionRequest { ConfirmUnverified = false });
                Assert.IsTrue(removed.IsSuccess, removed.Message);
                Assert.AreEqual(ExternalMigrationState.SourceRemoved, removed.State);
                Assert.IsFalse(File.Exists(mainRenewal + ".certify-migrated"));
                Assert.IsFalse(File.Exists(mainCacheFile));
                Assert.IsTrue(File.Exists(otherRenewal) && File.Exists(otherCacheFile), "Other renewals are untouched");

                var finalStored = await itemStore.GetById(imported.ManagedCertificateId);
                Assert.IsTrue(finalStored.MigrationInfo?.SourceRemovalReport?.Count > 0);
            }
        }

        [TestMethod]
        public async Task SimpleAcme_ImportCreatesReusesAndRollsBackCredentialsInRealStore()
        {
            var simpleRoot = Path.Combine(_sourcesRoot, "simple-acme");
            var server = Path.Combine(simpleRoot, "acme-v02.api.letsencrypt.org");
            Directory.CreateDirectory(server);

            var token = "cf-shared-secret-token";
            File.WriteAllText(Path.Combine(server, "secrets.json"), $$"""[ { "Key": "cf", "Secret": "{{Protect(token)}}" } ]""");

            void WriteSimpleRenewal(string id, string tokenRef)
            {
                File.WriteAllText(Path.Combine(server, $"{id}.renewal.json"), $$"""
                {
                  "Id": "{{id}}",
                  "LastFriendlyName": "[Manual] {{id}}.example.com",
                  "TargetPluginOptions": { "CommonName": "{{id}}.example.com", "AlternativeNames": [ "{{id}}.example.com" ], "Plugin": "e239db3b-b42f-48aa-b64f-46d4f3e9941b" },
                  "ValidationPluginOptions": { "ApiToken": "{{tokenRef}}", "Plugin": "73af2c2e-4cf1-4198-a4c8-1129003cfb75" },
                  "CsrPluginOptions": { "Plugin": "b9060d4b-c2d3-49ac-b37f-962e7c3cbe9d" },
                  "StorePluginOptions": [],
                  "InstallationPluginOptions": []
                }
                """);
            }

            WriteSimpleRenewal("one", "vault://json/cf");
            WriteSimpleRenewal("two", "vault://json/cf");
            WriteSimpleRenewal("fail", Protect("orphan-token-should-be-deleted"));

            var (manager, itemStore, credStore) = await CreateManager(new Dictionary<string, string> { ["simple-acme"] = simpleRoot });
            using (manager)
            {
                var planOne = await manager.PreviewExternalItemMigration("ext-simple-acme-one", new ExternalMigrationRequest());
                Assert.IsTrue(planOne.CanImport, string.Join("; ", planOne.Findings.Where(f => f.IsUnresolved).Select(f => f.Description)));

                var importOne = await manager.PerformExternalItemImport("ext-simple-acme-one", new ExternalMigrationRequest
                {
                    SourceFileHash = planOne.SourceFileHash,
                    AcknowledgeAssumptions = true,
                    AdoptCurrentCertificate = false
                });
                Assert.IsTrue(importOne.IsSuccess, importOne.Message);

                var storedOne = await itemStore.GetById(importOne.ManagedCertificateId);
                var credKey = storedOne.RequestConfig.Challenges.Single().ChallengeCredentialKey;
                Assert.IsFalse(string.IsNullOrWhiteSpace(credKey));
                Assert.IsFalse(ExternalMigrationCredentialDraft.IsDraftKey(credKey));

                var decrypted = await credStore.GetUnlockedCredentialsDictionary(credKey);
                Assert.AreEqual(token, decrypted["apitoken"], "Credential is saved to SQLite with a storage key and decrypts cleanly");

                // Second import with the same vault reference reuses the existing stored credential
                var planTwo = await manager.PreviewExternalItemMigration("ext-simple-acme-two", new ExternalMigrationRequest());
                var importTwo = await manager.PerformExternalItemImport("ext-simple-acme-two", new ExternalMigrationRequest
                {
                    SourceFileHash = planTwo.SourceFileHash,
                    AcknowledgeAssumptions = true,
                    AdoptCurrentCertificate = false
                });
                Assert.IsTrue(importTwo.IsSuccess, importTwo.Message);

                var storedTwo = await itemStore.GetById(importTwo.ManagedCertificateId);
                Assert.AreEqual(credKey, storedTwo.RequestConfig.Challenges.Single().ChallengeCredentialKey, "Shared vault secret reuses the credential created by the first import");

                var cfCredsBeforeFail = (await credStore.GetCredentials("DNS01.API.Cloudflare")).Count;
                Assert.AreEqual(1, cfCredsBeforeFail);

                // If storing the imported item throws after credential creation, the newly created credential is deleted
                var failingStore = new FaultingItemStore(itemStore) { ThrowOnUpdate = true };
                SetField(manager, "_itemManager", failingStore);

                var planFail = await manager.PreviewExternalItemMigration("ext-simple-acme-fail", new ExternalMigrationRequest());
                var importFail = await manager.PerformExternalItemImport("ext-simple-acme-fail", new ExternalMigrationRequest
                {
                    SourceFileHash = planFail.SourceFileHash,
                    AcknowledgeAssumptions = true,
                    AdoptCurrentCertificate = false
                });

                Assert.IsFalse(importFail.IsSuccess);
                Assert.AreEqual(cfCredsBeforeFail, (await credStore.GetCredentials("DNS01.API.Cloudflare")).Count, "Credential created for a failed import must be cleaned up");
            }
        }

        [TestMethod]
        public async Task WinAcme_SplitRenewal_CoordinatesGroupCutOverRollbackAndDeleteRestore()
        {
            var wacsRoot = Path.Combine(_sourcesRoot, "win-acme-split");
            var server = Path.Combine(wacsRoot, "acme-v02.api.letsencrypt.org");
            var cache = Path.Combine(server, "Certificates");
            Directory.CreateDirectory(cache);

            void WriteCsr(string orderName)
            {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var req = new CertificateRequest($"CN={orderName}", key, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(orderName);
                req.CertificateExtensions.Add(san.Build());
                File.WriteAllText(Path.Combine(cache, $"split-{orderName}-abcdef-csr.pem"), req.CreateSigningRequestPem());
            }

            WriteCsr("a.example.com");
            WriteCsr("b.example.com");

            var renewalFile = Path.Combine(server, "split.renewal.json");
            File.WriteAllText(renewalFile, """
            {
              "Id": "split",
              "LastFriendlyName": "[IIS] Split Site",
              "TargetPluginOptions": { "CommonName": "a.example.com", "IncludeSiteIds": [ 1 ], "Plugin": "54deb3ee-b5df-4381-8485-fe386054055b" },
              "OrderPluginOptions": { "Plugin": "874a86e4-29c7-4294-9ab6-6908866847a0" },
              "ValidationPluginOptions": { "Plugin": "e45d62b9-f9a8-441e-b95f-c5ee0dcd8040" },
              "CsrPluginOptions": { "Plugin": "b9060d4b-c2d3-49ac-b37f-962e7c3cbe9d" },
              "StorePluginOptions": [],
              "InstallationPluginOptions": [],
              "History": [
                { "Date": "2025-06-01T00:00:00Z", "Success": true, "OrderResults": [
                  { "Name": "a.example.com", "Success": true, "ExpireDate": "2025-08-30T00:00:00Z", "Thumbprint": "AAAA" },
                  { "Name": "b.example.com", "Success": true, "ExpireDate": "2025-08-30T00:00:00Z", "Thumbprint": "BBBB" }
                ] }
              ]
            }
            """);

            var (manager, itemStore, _) = await CreateManager(new Dictionary<string, string> { ["win-acme"] = wacsRoot });
            using (manager)
            {
                var external = (await manager.GetManagedCertificates(new ManagedCertificateFilter { IncludeExternal = true }))
                    .Where(i => i.SourceId == "win-acme")
                    .OrderBy(i => i.Name)
                    .ToList();
                Assert.AreEqual(2, external.Count);

                var planA = await manager.PreviewExternalItemMigration(external[0].Id!, new ExternalMigrationRequest());
                var importA = await manager.PerformExternalItemImport(external[0].Id!, new ExternalMigrationRequest { SourceFileHash = planA.SourceFileHash, AcknowledgeAssumptions = true, AdoptCurrentCertificate = false });
                Assert.IsTrue(importA.IsSuccess, importA.Message);
                Assert.IsTrue((await manager.TestExternalItemMigration(importA.ManagedCertificateId!)).IsSuccess);

                // Cut over refused while sibling B is not imported
                var missingSibling = await manager.CutOverExternalItemMigration(importA.ManagedCertificateId!);
                Assert.IsFalse(missingSibling.IsSuccess);
                StringAssert.Contains(missingSibling.Message, "Import and test");

                // Import sibling B, but leave it untested -> cut over still refused
                var planB = await manager.PreviewExternalItemMigration(external[1].Id!, new ExternalMigrationRequest());
                var importB = await manager.PerformExternalItemImport(external[1].Id!, new ExternalMigrationRequest { SourceFileHash = planB.SourceFileHash, AcknowledgeAssumptions = true, AdoptCurrentCertificate = false });
                Assert.IsTrue(importB.IsSuccess, importB.Message);

                var untestedSibling = await manager.CutOverExternalItemMigration(importA.ManagedCertificateId!);
                Assert.IsFalse(untestedSibling.IsSuccess);
                StringAssert.Contains(untestedSibling.Message, "Test");

                // Test B, then cut over A -> both move to CutOver together
                Assert.IsTrue((await manager.TestExternalItemMigration(importB.ManagedCertificateId!)).IsSuccess);
                var cutOver = await manager.CutOverExternalItemMigration(importA.ManagedCertificateId!);
                Assert.IsTrue(cutOver.IsSuccess, cutOver.Message);
                Assert.IsTrue(File.Exists(renewalFile + ".certify-migrated"));
                Assert.AreEqual(ExternalMigrationState.CutOver, (await itemStore.GetById(importA.ManagedCertificateId!)).MigrationInfo?.State);
                Assert.AreEqual(ExternalMigrationState.CutOver, (await itemStore.GetById(importB.ManagedCertificateId!)).MigrationInfo?.State);

                // Roll back A -> source restored and both rolled back
                var rollback = await manager.RollbackExternalItemMigration(importA.ManagedCertificateId!);
                Assert.IsTrue(rollback.IsSuccess, rollback.Message);
                Assert.IsTrue(File.Exists(renewalFile));
                Assert.AreEqual(ExternalMigrationState.RolledBack, (await itemStore.GetById(importA.ManagedCertificateId!)).MigrationInfo?.State);
                Assert.AreEqual(ExternalMigrationState.RolledBack, (await itemStore.GetById(importB.ManagedCertificateId!)).MigrationInfo?.State);

                // Cut over again, then delete A -> source automatically restored and sibling B rolled back
                Assert.IsTrue((await manager.TestExternalItemMigration(importA.ManagedCertificateId!)).IsSuccess);
                Assert.IsTrue((await manager.TestExternalItemMigration(importB.ManagedCertificateId!)).IsSuccess);
                Assert.IsTrue((await manager.CutOverExternalItemMigration(importA.ManagedCertificateId!)).IsSuccess);
                Assert.IsFalse(File.Exists(renewalFile));

                var deleted = await manager.DeleteManagedCertificate(importA.ManagedCertificateId!);
                Assert.IsTrue(deleted.IsSuccess);
                Assert.IsTrue(File.Exists(renewalFile), "Deleting a cut-over item restores its disabled source so nothing is left unrenewed");

                var siblingAfterDelete = await itemStore.GetById(importB.ManagedCertificateId!);
                Assert.AreEqual(ExternalMigrationState.RolledBack, siblingAfterDelete.MigrationInfo?.State);
                Assert.IsFalse(siblingAfterDelete.IncludeInAutoRenew);
            }
        }

        [TestMethod]
        [DataRow(true, DisplayName = "Source restore succeeds, already-stored sibling is reverted")]
        [DataRow(false, DisplayName = "Source restore fails, already-stored sibling stays active and warning is reported")]
        public async Task CutOver_MidGroupStoreFailure_RecoversOrReportsUnrestoredSource(bool restoreSucceeds)
        {
            var fakeSource = new FakeMigrationSource { RestoreSucceeds = restoreSucceeds };
            var plugin = new FakeMigrationPlugin(fakeSource);

            var baseStore = new SQLiteManagedItemStore(storageSubfolder: null);
            var faultingStore = new FaultingItemStore(baseStore);

            var (manager, _, _) = await CreateManager(new Dictionary<string, string>(), customPlugin: plugin, overrideItemStore: faultingStore);
            using (manager)
            {
                var itemA = await baseStore.Update(new ManagedCertificate
                {
                    Id = "group-a",
                    Name = "Group A",
                    IncludeInAutoRenew = false,
                    RequestConfig = new CertRequestConfig { PrimaryDomain = "a.example.com" },
                    MigrationInfo = new ExternalMigrationInfo
                    {
                        SourceProviderId = fakeSource.ProviderId,
                        SourceProviderTitle = "Fake Tool",
                        SourceItemId = "ext-fake-a",
                        RelatedSourceItemIds = ["ext-fake-b"],
                        State = ExternalMigrationState.Tested,
                        LastTestPassed = true
                    }
                });

                var itemB = await baseStore.Update(new ManagedCertificate
                {
                    Id = "group-b",
                    Name = "Group B",
                    IncludeInAutoRenew = false,
                    RequestConfig = new CertRequestConfig { PrimaryDomain = "b.example.com" },
                    MigrationInfo = new ExternalMigrationInfo
                    {
                        SourceProviderId = fakeSource.ProviderId,
                        SourceProviderTitle = "Fake Tool",
                        SourceItemId = "ext-fake-b",
                        RelatedSourceItemIds = ["ext-fake-a"],
                        State = ExternalMigrationState.Tested,
                        LastTestPassed = true
                    }
                });

                // Let the first member's Update succeed, fail on the second member
                faultingStore.FailOnUpdateId = itemB.Id;

                var result = await manager.CutOverExternalItemMigration(itemA.Id);

                Assert.IsFalse(result.IsSuccess);
                Assert.AreEqual(1, fakeSource.DisableCalls);
                Assert.AreEqual(1, fakeSource.RestoreCalls);

                var storedA = await baseStore.GetById(itemA.Id);
                if (restoreSucceeds)
                {
                    StringAssert.Contains(result.Message, "source was restored");
                    Assert.IsFalse(storedA.IncludeInAutoRenew, "Reverted back to off because source is active again");
                    Assert.AreEqual(ExternalMigrationState.Tested, storedA.MigrationInfo?.State);
                }
                else
                {
                    StringAssert.Contains(result.Message, "could not be restored");
                    Assert.IsTrue(storedA.IncludeInAutoRenew, "Kept active so the certificate is not left unrenewed while source is disabled");
                    Assert.AreEqual(ExternalMigrationState.CutOver, storedA.MigrationInfo?.State);
                }
            }
        }

        [TestMethod]
        public async Task CertbotAndAcmeSh_EndToEnd_HubCommandsAndDefaultCaFallback()
        {
            // Certbot lineage fixture
            var certbotRoot = Path.Combine(_sourcesRoot, "certbot");
            var live = Path.Combine(certbotRoot, "live", "cb.example.com");
            var archive = Path.Combine(certbotRoot, "archive", "cb.example.com");
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(archive);
            Directory.CreateDirectory(Path.Combine(certbotRoot, "renewal"));

            var (_, cbCert, cbKey, cbChain, cbThumb) = CreateSelfSignedCert("cb.example.com");
            File.WriteAllText(Path.Combine(live, "cert.pem"), cbCert);
            File.WriteAllText(Path.Combine(live, "privkey.pem"), cbKey);
            File.WriteAllText(Path.Combine(live, "chain.pem"), cbChain);
            File.WriteAllText(Path.Combine(live, "fullchain.pem"), cbCert + cbChain);
            File.WriteAllText(Path.Combine(archive, "cert1.pem"), cbCert);

            var cbConf = Path.Combine(certbotRoot, "renewal", "cb.example.com.conf");
            File.WriteAllText(cbConf, $"""
                version = 2.11.0
                archive_dir = {archive}
                cert = {Path.Combine(live, "cert.pem")}
                privkey = {Path.Combine(live, "privkey.pem")}
                chain = {Path.Combine(live, "chain.pem")}
                fullchain = {Path.Combine(live, "fullchain.pem")}

                [renewalparams]
                account = 0123abcd
                server = https://acme-v02.api.letsencrypt.org/directory
                authenticator = manual
                pref_challs = dns-01,
                autorenew = True
                """);

            // acme.sh fixture with an unrecognised ACME server (must pick default CA via inputs)
            var acmeShRoot = Path.Combine(_sourcesRoot, "acme.sh");
            var acmeDomainDir = Path.Combine(acmeShRoot, "as.example.com");
            Directory.CreateDirectory(acmeDomainDir);

            var (_, asCert, asKey, asChain, asThumb) = CreateSelfSignedCert("as.example.com");
            File.WriteAllText(Path.Combine(acmeDomainDir, "as.example.com.cer"), asCert);
            File.WriteAllText(Path.Combine(acmeDomainDir, "as.example.com.key"), asKey);
            File.WriteAllText(Path.Combine(acmeDomainDir, "ca.cer"), asChain);
            File.WriteAllText(Path.Combine(acmeDomainDir, "fullchain.cer"), asCert + asChain);

            var asConf = Path.Combine(acmeDomainDir, "as.example.com.conf");
            File.WriteAllText(asConf, """
                Le_Domain='as.example.com'
                Le_API='https://unknown-ca.example.net/directory'
                Le_Webroot='dns'
                """);

            var (manager, itemStore, _) = await CreateManager(new Dictionary<string, string>
            {
                ["certbot"] = certbotRoot,
                ["acme.sh"] = acmeShRoot
            });

            using (manager)
            {
                var external = await manager.GetManagedCertificates(new ManagedCertificateFilter { IncludeExternal = true });
                var cbExternal = external.Single(i => i.SourceId == "certbot");
                var asExternal = external.Single(i => i.SourceId == "acme.sh");

                // Drive Certbot through PerformExternalMigrationCommand (the Hub-to-Instance JSON dispatcher)
                var dispatch = typeof(CertifyManager).GetMethod("PerformExternalMigrationCommand", BindingFlags.NonPublic | BindingFlags.Instance)!;

                async Task<T> RunCommand<T>(string commandType, string itemId, object? request = null)
                {
                    var args = new List<KeyValuePair<string, string>> { new("managedCertId", itemId) };
                    if (request != null)
                    {
                        args.Add(new("request", JsonSerializer.Serialize(request, JsonOptions.DefaultJsonSerializerOptions)));
                    }

                    var cmd = new InstanceCommandRequest(commandType, args.ToArray());
                    var result = await (Task<object>)dispatch.Invoke(manager, [cmd])!;
                    return (T)result;
                }

                // Preview & import Certbot (remove deployment-provider blocker by focusing on no-install/manual DNS; certbot adds export tasks only if deployment provider exists, so stub CertificateExport provider)
                var pluginManager = (PluginManager)typeof(CertifyManager).GetField("_pluginManager", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
                pluginManager.DeploymentTaskProviders = [new FakeExportDeploymentTaskPlugin()];

                var cbPlan = await RunCommand<ExternalMigrationPlan>(ManagementHubCommands.PreviewExternalItemMigration, cbExternal.Id!, new ExternalMigrationRequest());
                Assert.IsTrue(cbPlan.CanImport, string.Join("; ", cbPlan.Findings.Where(f => f.IsUnresolved).Select(f => f.Description)));

                var cbImport = await RunCommand<ExternalMigrationResult>(ManagementHubCommands.PerformExternalItemImport, cbExternal.Id!, new ExternalMigrationRequest
                {
                    SourceFileHash = cbPlan.SourceFileHash,
                    AcknowledgeAssumptions = true,
                    AdoptCurrentCertificate = true
                });
                Assert.IsTrue(cbImport.IsSuccess, cbImport.Message);

                var cbStored = await itemStore.GetById(cbImport.ManagedCertificateId!);
                Assert.AreEqual(cbThumb, cbStored.CertificateThumbprintHash);
                Assert.IsTrue(cbStored.PostRequestTasks.All(t => t.ChallengeProvider == StandardAuthTypes.STANDARD_AUTH_LOCAL));

                var cbTest = await RunCommand<ExternalMigrationResult>(ManagementHubCommands.TestExternalItemMigration, cbImport.ManagedCertificateId!);
                Assert.IsTrue(cbTest.IsSuccess, cbTest.Message);

                var cbCutOver = await RunCommand<ExternalMigrationResult>(ManagementHubCommands.CutOverExternalItemMigration, cbImport.ManagedCertificateId!);
                Assert.IsTrue(cbCutOver.IsSuccess, cbCutOver.Message);
                StringAssert.Contains(File.ReadAllText(cbConf), "autorenew = False");

                var cbRollback = await RunCommand<ExternalMigrationResult>(ManagementHubCommands.RollbackExternalItemMigration, cbImport.ManagedCertificateId!);
                Assert.IsTrue(cbRollback.IsSuccess, cbRollback.Message);
                StringAssert.Contains(File.ReadAllText(cbConf), "autorenew = True");

                // Drive acme.sh with unrecognised CA -> choose instance default CA -> import -> test -> cut over -> rollback
                var asBlocked = await manager.PreviewExternalItemMigration(asExternal.Id!, new ExternalMigrationRequest());
                Assert.IsFalse(asBlocked.CanImport, "Unrecognised CA blocks until a replacement CA is selected");

                var caInputs = new Dictionary<string, string> { ["ca"] = ExternalMigrationChoices.Default };
                var asPlan = await manager.PreviewExternalItemMigration(asExternal.Id!, new ExternalMigrationRequest { Inputs = caInputs });
                Assert.IsTrue(asPlan.CanImport, string.Join("; ", asPlan.Findings.Where(f => f.IsUnresolved).Select(f => f.Description)));
                Assert.IsNull(asPlan.SourceCertificateAuthorityId);

                var asImport = await manager.PerformExternalItemImport(asExternal.Id!, new ExternalMigrationRequest
                {
                    SourceFileHash = asPlan.SourceFileHash,
                    Inputs = caInputs,
                    AcknowledgeAssumptions = true,
                    AdoptCurrentCertificate = true
                });
                Assert.IsTrue(asImport.IsSuccess, asImport.Message);

                var asStored = await itemStore.GetById(asImport.ManagedCertificateId!);
                Assert.IsNull(asStored.CertificateAuthorityId, "Choosing default leaves CertificateAuthorityId unset");
                Assert.IsNull(asStored.CertificateCurrentCA, "Adopted cert from unrecognised CA does not claim the replacement CA issued it");
                Assert.AreEqual(asThumb, asStored.CertificateThumbprintHash);

                Assert.IsTrue((await manager.TestExternalItemMigration(asImport.ManagedCertificateId!)).IsSuccess);
                Assert.IsTrue((await manager.CutOverExternalItemMigration(asImport.ManagedCertificateId!)).IsSuccess);
                Assert.IsTrue(File.Exists(asConf + ".removed"));

                Assert.IsTrue((await manager.RollbackExternalItemMigration(asImport.ManagedCertificateId!)).IsSuccess);
                Assert.IsTrue(File.Exists(asConf));
            }
        }

        private sealed class FaultingItemStore : IManagedItemStore
        {
            private readonly IManagedItemStore _inner;
            public bool ThrowOnUpdate { get; set; }
            public string? FailOnUpdateId { get; set; }

            public FaultingItemStore(IManagedItemStore inner) => _inner = inner;

            public bool Init(string connectionString, ILog log, string? instanceId = null) => _inner.Init(connectionString, log, instanceId);
            public Task<bool> IsInitialised() => _inner.IsInitialised();
            public Task DeleteAll() => _inner.DeleteAll();
            public Task StoreAll(IEnumerable<ManagedCertificate> list) => _inner.StoreAll(list);
            public Task Delete(ManagedCertificate site) => _inner.Delete(site);
            public Task DeleteByName(string nameStartsWith) => _inner.DeleteByName(nameStartsWith);
            public Task<ManagedCertificate> GetById(string siteId) => _inner.GetById(siteId);
            public Task<List<ManagedCertificate>> Find(ManagedCertificateFilter filter) => _inner.Find(filter);
            public Task<long> CountAll(ManagedCertificateFilter filter) => _inner.CountAll(filter);
            public Task PerformMaintenance() => _inner.PerformMaintenance();

            public Task<ManagedCertificate> Update(ManagedCertificate managedCertificate)
            {
                if (ThrowOnUpdate || (FailOnUpdateId != null && managedCertificate.Id == FailOnUpdateId))
                {
                    throw new IOException("Simulated store failure");
                }

                return _inner.Update(managedCertificate);
            }
        }

        private sealed class FakeMigrationPlugin : ICertificateManagerProviderPlugin
        {
            private readonly FakeMigrationSource _source;
            public FakeMigrationPlugin(FakeMigrationSource source) => _source = source;

            public List<ProviderDefinition> GetProviders(Type pluginType) => [new ProviderDefinition { Id = _source.ProviderId, Title = "Fake Tool" }];
            public ICertificateManager GetProvider(Type pluginType, string id) => id == _source.ProviderId ? _source : null!;
        }

        private sealed class FakeMigrationSource : ICertificateManager, ICertificateManagerMigrationSource
        {
            public string ProviderId => "fake-tool";
            public bool RestoreSucceeds { get; set; } = true;
            public int DisableCalls { get; private set; }
            public int RestoreCalls { get; private set; }

            public void Init(ILogger logger, CertificateManagerPreference prefs) { }
            public ProviderDefinition GetProviderDefinition() => new() { Id = ProviderId, Title = "Fake Tool" };
            public Task<bool> IsPresent() => Task.FromResult(true);
            public Task<List<ManagedCertificate>> GetManagedCertificates(ManagedCertificateFilter? filter = null) => Task.FromResult(new List<ManagedCertificate>());
            public Task<LogItem[]> GetItemLog(ManagedCertificate item, int limit = 1000) => Task.FromResult(Array.Empty<LogItem>());
            public Task<string> ResolveLogPath() => Task.FromResult("");
            public Task<ManagedCertificate> GetManagedCertificate(string id) => Task.FromResult<ManagedCertificate>(null!);
            public Task<ManagedCertificate> UpdateManagedCertificate(ManagedCertificate site) => Task.FromResult(site);
            public Task DeleteManagedCertificate(string id) => Task.CompletedTask;
            public Task<List<AccountDetails>> GetAccountRegistrations() => Task.FromResult(new List<AccountDetails>());
            public Task<CertificateRequestResult> PerformCertificateRequest(ILog log, ManagedCertificate managedCertificate, IProgress<RequestProgressState>? progress = null, bool resumePaused = false, bool skipRequest = false, bool failOnSkip = false) => Task.FromResult<CertificateRequestResult>(null!);
            public Task<List<CertificateRequestResult>> PerformRenewalAllManagedCertificates(RenewalSettings settings, Dictionary<string, Progress<RequestProgressState>>? progressTrackers = null) => Task.FromResult(new List<CertificateRequestResult>());
            public Task PerformCertificateCleanup() => Task.CompletedTask;
            public MigrationSourceCapabilities GetMigrationCapabilities() => new() { CanDisableSingleItem = false };
            public Task<ExternalMigrationPlan?> PrepareMigrationPlan(string itemId, ExternalMigrationContext context, IDictionary<string, string>? inputs) => Task.FromResult<ExternalMigrationPlan?>(null);
            public Task<Dictionary<string, string>> ResolveCredentialValues(string itemId, ExternalMigrationCredentialDraft draft) => Task.FromResult(new Dictionary<string, string>());
            public Task<SourceCertificateMaterial?> GetCurrentCertificate(string itemId) => Task.FromResult<SourceCertificateMaterial?>(null);
            public Task<SourceAccountMaterial?> GetAccount(string itemId) => Task.FromResult<SourceAccountMaterial?>(null);
            public Task<SourceChangeResult> DisableSourceItem(string itemId) { DisableCalls++; return Task.FromResult(new SourceChangeResult(true, "Disabled")); }
            public Task<SourceChangeResult> RestoreSourceItem(string itemId) { RestoreCalls++; return Task.FromResult(new SourceChangeResult(RestoreSucceeds, RestoreSucceeds ? "Restored" : "Disk locked")); }
            public Task<SourceRemovalManifest> PlanSourceRemoval(string itemId) => Task.FromResult(new SourceRemovalManifest { SourceItemId = itemId });
            public Task<SourceChangeResult> RemoveSourceItem(string itemId, SourceRemovalManifest manifest) => Task.FromResult(new SourceChangeResult(true, "Removed"));
        }

        private sealed class FakeExportDeploymentTaskPlugin : IDeploymentTaskProviderPlugin
        {
            private static readonly DeploymentProviderDefinition Def = new()
            {
                Id = "Certify.Providers.DeploymentTasks.CertificateExport",
                Title = "Export Certificate"
            };

            public List<DeploymentProviderDefinition> GetProviders(Type pluginType) => [Def];
            public Certify.Providers.DeploymentTasks.IDeploymentTaskProvider GetProvider(Type pluginType, string id) => id == Def.Id ? new FakeExportTaskProvider() : null!;

            private sealed class FakeExportTaskProvider : Certify.Providers.DeploymentTasks.IDeploymentTaskProvider
            {
                public DeploymentProviderDefinition GetDefinition(DeploymentProviderDefinition? currentDefinition = null) => Def;
                public Task<List<ActionResult>> Execute(Certify.Providers.DeploymentTasks.DeploymentTaskExecutionParams execParams) => Task.FromResult(new List<ActionResult> { new("OK", true) });
                public Task<List<ActionResult>> Validate(Certify.Providers.DeploymentTasks.DeploymentTaskExecutionParams execParams) => Task.FromResult(new List<ActionResult>());
            }
        }
    }
}
