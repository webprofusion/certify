using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Certify.ACME.Anvil;
using Certify.ACME.Anvil.Acme;
using Certify.ACME.Anvil.Jws;
using Certify.Core.Tests;
using Certify.Management;
using Certify.Models;
using Certify.Models.Providers;
using Certify.Providers;
using Certify.Providers.ACME.Anvil;
using Certify.Shared.Core.Utils.PKI;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// Merkle Tree Certificates: storing the standalone certificate with its properties, then fetching and adding the
    /// landmark-relative certificate once the CA has it (draft-ietf-plants-merkle-tree-certs-09)
    /// </summary>
    [TestClass]
    public class OptionalCertificateTests
    {
        private const string OrderUrl = "http://acme.test/order/1";
        private const string CertUrl = "http://acme.test/cert/1";
        private const string OrderAccountKey = "order-account";
        private const string LandmarkUrl = "http://acme.test/cert/1/landmark";
        private const string PropertiesMediaType = "application/pem-certificate-chain-with-properties";

        // landmark 42 of the log
        private static readonly byte[] LandmarkId = [.. MerkleTreeTestCertificate.CaId, 1, MerkleTreeTestCertificate.LogNumber, 42];

        private readonly ILog _log = new Loggy(LoggerFactory.Create(builder => builder.AddDebug()).CreateLogger<OptionalCertificateTests>());

        private string _tempDir;

        [TestInitialize]
        public void Setup() => _tempDir = Directory.CreateTempSubdirectory("certify-mtc-").FullName;

        [TestCleanup]
        public void Cleanup() => Directory.Delete(_tempDir, recursive: true);

        /// <summary>
        /// A minimal ACME server which issues Merkle Tree Certificates for the submitted CSR
        /// </summary>
        private class MerkleTreeCa : HttpMessageHandler
        {
            private CertificateRequest _request;

            public HttpStatusCode LandmarkStatus { get; set; } = HttpStatusCode.Accepted;
            public bool FailPropertiesRequest { get; set; }
            public bool IssueStandardCertificate { get; set; }
            public List<string> Requests { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri.AbsoluteUri;
                var acceptsProperties = request.Headers.Accept.Any(a => a.MediaType == PropertiesMediaType);

                if (request.Method == HttpMethod.Post)
                {
                    Requests.Add(url + (acceptsProperties ? " properties" : ""));
                }

                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };

                if (url == OrderUrl + "/finalize")
                {
                    var payload = JObject.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).Value<string>("payload");
                    var csr = JObject.Parse(Encoding.UTF8.GetString(JwsConvert.FromBase64String(payload))).Value<string>("csr");
                    _request = CertificateRequest.LoadSigningRequest(JwsConvert.FromBase64String(csr), HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
                }

                switch (url)
                {
                    case "http://acme.test/directory":
                        response.Content = Json("""{"newNonce":"http://acme.test/nonce","newAccount":"http://acme.test/acct","newOrder":"http://acme.test/order"}""");
                        break;

                    case OrderUrl:
                    case OrderUrl + "/finalize":
                        response.Content = Json($$"""{"status":"{{(_request == null ? "ready" : "valid")}}","identifiers":[{"type":"dns","value":"mtc.example.com"}],"authorizations":[],"finalize":"{{OrderUrl}}/finalize","certificate":{{(_request == null ? "null" : $"\"{CertUrl}\"")}}}""");
                        break;

                    case CertUrl when acceptsProperties && FailPropertiesRequest:
                        response.StatusCode = HttpStatusCode.InternalServerError;
                        break;

                    case CertUrl:
                        response.Content = new StringContent((acceptsProperties ? MerkleTreeTestCertificate.CreateProperties(MerkleTreeTestCertificate.CaId) + "\n" : "") + Issue(proof: 1));
                        response.Headers.TryAddWithoutValidation("Link", $"<{LandmarkUrl}>;rel=\"acme-optional-alternate\"");
                        break;

                    case LandmarkUrl:
                        response.StatusCode = LandmarkStatus;
                        response.Headers.TryAddWithoutValidation("Retry-After", "1200");
                        if (LandmarkStatus == HttpStatusCode.OK)
                        {
                            response.Content = new StringContent(MerkleTreeTestCertificate.CreateProperties(LandmarkId) + "\n" + Issue(proof: 2));
                        }

                        break;
                }

                response.RequestMessage = request;
                response.Headers.Add("Replay-Nonce", "nonce");
                return response;
            }

            private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

            private string Issue(byte proof)
            {
                if (IssueStandardCertificate)
                {
                    using var key = RSA.Create(2048);
                    using var standard = _request.Create(new X500DistinguishedName("CN=Test CA"), X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1), DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(6), [1]);
                    return standard.ExportCertificatePem();
                }

                using var cert = MerkleTreeTestCertificate.Issue(_request, proof);
                return cert.ExportCertificatePem();
            }
        }

        private AnvilACMEProvider CreateProvider(MerkleTreeCa ca)
        {
            var directoryUri = new Uri("http://acme.test/directory");
            var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings { AcmeBaseUri = directoryUri.AbsoluteUri, ServiceSettingsBasePath = _tempDir });
            var http = new AcmeHttpClient(directoryUri, new HttpClient(ca));

            SetPrivateField(provider, "_acme", new AcmeContext(directoryUri, KeyFactory.NewKey(KeyAlgorithm.ES256), http, accountUri: new Uri("http://acme.test/acct/1")));
            SetPrivateField(provider, "_currentOrders", new System.Collections.Concurrent.ConcurrentDictionary<string, IOrderContext>());

            return provider;
        }

        private static void SetPrivateField(object target, string fieldName, object value)
        {
            var field = target.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{fieldName} should be available for testing");
            field.SetValue(target, value);
        }

        private Task<Certify.Models.Config.ProcessStepResult> CompleteRequest(AnvilACMEProvider provider)
        {
            var item = new ManagedCertificate { Id = "mtc", RequestConfig = new CertRequestConfig { PrimaryDomain = "mtc.example.com" } };

            return provider.CompleteCertificateRequest(_log, item, OrderUrl, "", null, StandardKeyTypes.ECDSA256, useModernPFXBuildAlgs: true, caRequiresCN: false, strictOrderIdentifiers: false);
        }

        private static CertificateRequest CreateRequest(string subject = "CN=mtc.example.com") => new(subject, ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256);

        /// <summary>
        /// A manager using the given provider for its only item, whose certificate has a landmark-relative form to fetch
        /// </summary>
        private (CertifyManager Manager, Func<ManagedCertificate> GetStored, Mock<IManagedItemStore> Store) CreateManager(IACMEClientProvider provider, string certificatePath, Action<ManagedCertificate> configure = null)
        {
            var stored = new ManagedCertificate
            {
                Id = "test-optional-certificate",
                Name = "MTC",
                CertificatePath = certificatePath,
                CertificateThumbprintHash = "standalone",
                DateExpiry = DateTimeOffset.UtcNow.AddDays(6),
                PendingOptionalCertificates = new PendingOptionalCertificates { OrderUri = OrderUrl, AccountStorageKey = OrderAccountKey, CertificateUris = [LandmarkUrl] }
            };
            configure?.Invoke(stored);

            var store = new Mock<IManagedItemStore>();
            store.Setup(s => s.Find(It.IsAny<ManagedCertificateFilter>())).ReturnsAsync(() => [stored.Clone()]);
            store.Setup(s => s.GetById(It.IsAny<string>())).ReturnsAsync(() => stored.Clone());
            store.Setup(s => s.Update(It.IsAny<ManagedCertificate>())).ReturnsAsync((ManagedCertificate m) =>
            {
                stored = m.Clone();
                return m;
            });

            var manager = new Mock<CertifyManager> { CallBase = true };
            manager.Setup(m => m.GetAccountAndACMEProvider(OrderAccountKey)).ReturnsAsync((new AccountDetails(), new CertificateAuthority(), provider));

            foreach (var (name, value) in new (string, object)[] { ("_itemManager", store.Object), ("_serverConfig", new Certify.Shared.ServiceConfig()) })
            {
                typeof(CertifyManager).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(manager.Object, value);
            }

            return (manager.Object, () => stored, store);
        }

        private static int CountCertificates(string path) => File.ReadAllText(path).Split("-----BEGIN CERTIFICATE-----").Length - 1;

        [TestMethod, Description("An order stores the standalone certificate with its properties, then the landmark-relative certificate is added when the CA has it")]
        public async Task OrderThenLandmarkRelative()
        {
            var ca = new MerkleTreeCa();
            var provider = CreateProvider(ca);

            var result = await CompleteRequest(provider);

            Assert.IsTrue(result.IsSuccess, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { LandmarkUrl }, result.OptionalCertificateUris);
            Assert.DoesNotContain(LandmarkUrl, string.Join(' ', ca.Requests), "the order must not wait for the optional certificate");

            var pfxPath = result.Result.ToString();
            var credentialListPath = Path.ChangeExtension(pfxPath, ".pem");
            var standalone = File.ReadAllText(credentialListPath);

            Assert.StartsWith("-----BEGIN CERTIFICATE PROPERTIES-----", standalone);
            Assert.AreEqual(1, CountCertificates(credentialListPath));
            Assert.DoesNotContain("PRIVATE KEY", standalone);

            var pfxBefore = File.ReadAllBytes(pfxPath);
            var (manager, getStored, _) = CreateManager(provider, pfxPath);

            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            var pending = getStored().PendingOptionalCertificates;
            Assert.IsNotNull(pending, "still pending after a 202");
            Assert.IsTrue(Math.Abs((pending.DateNextAttempt.Value - DateTimeOffset.UtcNow).TotalSeconds - 1200) < 60, "the CA decides the delay");

            // not due yet, so the CA isn't asked again
            var requestCount = ca.Requests.Count;
            ca.LandmarkStatus = HttpStatusCode.OK;
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);
            Assert.HasCount(requestCount, ca.Requests);

            getStored().PendingOptionalCertificates.DateNextAttempt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.IsNull(getStored().PendingOptionalCertificates);
            Assert.AreEqual("standalone", getStored().CertificateThumbprintHash, "the certificate identity is unchanged");
            CollectionAssert.AreEqual(pfxBefore, File.ReadAllBytes(pfxPath));

            var credentialList = File.ReadAllText(credentialListPath);
            Assert.StartsWith(standalone, credentialList, "the standalone certificate stays first");
            Assert.AreEqual(2, CountCertificates(credentialListPath));
            Assert.Contains(MerkleTreeTestCertificate.CreateProperties(LandmarkId), credentialList);
        }

        [TestMethod, Description("An order still completes when the certificate properties can't be downloaded, using an empty property list")]
        public async Task OrderWithoutProperties()
        {
            var result = await CompleteRequest(CreateProvider(new MerkleTreeCa { FailPropertiesRequest = true }));

            Assert.IsTrue(result.IsSuccess, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { LandmarkUrl }, result.OptionalCertificateUris);
            Assert.StartsWith("-----BEGIN CERTIFICATE PROPERTIES-----\nAAA=\n-----END CERTIFICATE PROPERTIES-----\n-----BEGIN CERTIFICATE-----\n", File.ReadAllText(Path.ChangeExtension(result.Result.ToString(), ".pem")));
        }

        [TestMethod, Description("Other certificates are downloaded once, without asking for properties or storing a credential list")]
        public async Task StandardCertificateIsUnaffected()
        {
            var ca = new MerkleTreeCa { IssueStandardCertificate = true };

            var result = await CompleteRequest(CreateProvider(ca));

            Assert.IsTrue(result.IsSuccess, result.ErrorMessage);
            Assert.IsNull(result.OptionalCertificateUris);
            Assert.AreEqual(1, ca.Requests.Count(r => r.StartsWith(CertUrl, StringComparison.Ordinal)));
            Assert.IsFalse(File.Exists(Path.ChangeExtension(result.Result.ToString(), ".pem")));
        }

        [TestMethod, Description("An error from the CA is tried again later")]
        [DataRow(HttpStatusCode.ServiceUnavailable)]
        [DataRow(HttpStatusCode.NotFound)]
        public async Task CaErrorIsTriedAgain(HttpStatusCode status)
        {
            var ca = new MerkleTreeCa();
            var provider = CreateProvider(ca);
            var pfxPath = (await CompleteRequest(provider)).Result.ToString();
            ca.LandmarkStatus = status;

            var (manager, getStored, _) = CreateManager(provider, pfxPath);
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            CollectionAssert.AreEqual(new[] { LandmarkUrl }, getStored().PendingOptionalCertificates.CertificateUris);
            Assert.IsTrue(getStored().PendingOptionalCertificates.DateNextAttempt > DateTimeOffset.UtcNow);
            Assert.AreEqual(1, CountCertificates(Path.ChangeExtension(pfxPath, ".pem")));
        }

        [TestMethod, Description("Nothing is requested once the certificate has expired or been revoked, or its credential list is missing")]
        [DataRow("expired")]
        [DataRow("revoked")]
        [DataRow("missing")]
        public async Task GivesUpWhenNotUsable(string reason)
        {
            var provider = new Mock<IACMEClientProvider>(MockBehavior.Strict);
            var pfxPath = Path.Combine(_tempDir, "cert.pfx");

            if (reason != "missing")
            {
                File.WriteAllText(Path.ChangeExtension(pfxPath, ".pem"), "");
            }

            var (manager, getStored, _) = CreateManager(provider.Object, pfxPath, item =>
            {
                item.DateExpiry = DateTimeOffset.UtcNow.AddDays(reason == "expired" ? -1 : 6);
                item.CertificateRevoked = reason == "revoked";
            });

            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.IsNull(getStored().PendingOptionalCertificates);
        }

        [TestMethod, Description("An item renewed while its optional certificate was being fetched keeps the state of the new order")]
        public async Task RenewalDuringFetchIsKept()
        {
            const string newOrder = "http://acme.test/order/2";

            var pfxPath = Path.Combine(_tempDir, "cert.pfx");
            File.WriteAllText(Path.ChangeExtension(pfxPath, ".pem"), "");

            Func<ManagedCertificate> getStored = null;
            var provider = new Mock<IACMEClientProvider>();
            provider.Setup(p => p.GetOptionalCertificate(OrderUrl, LandmarkUrl)).ReturnsAsync(() =>
            {
                getStored().PendingOptionalCertificates = new PendingOptionalCertificates { OrderUri = newOrder, CertificateUris = ["http://acme.test/cert/2/landmark"] };
                return new OptionalCertificateResult();
            });

            CertifyManager manager;
            Mock<IManagedItemStore> store;
            (manager, getStored, store) = CreateManager(provider.Object, pfxPath);

            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.AreEqual(newOrder, getStored().PendingOptionalCertificates.OrderUri);
            store.Verify(s => s.Update(It.IsAny<ManagedCertificate>()), Times.Never);
        }

        [TestMethod, Description("An item renewed after a pass which had nothing to do is picked up by the next pass, however the renewal is stored")]
        public async Task RenewalAfterIdlePassIsFetched()
        {
            var ca = new MerkleTreeCa();
            var provider = CreateProvider(ca);
            var pfxPath = (await CompleteRequest(provider)).Result.ToString();
            ca.LandmarkStatus = HttpStatusCode.OK;

            var (manager, getStored, store) = CreateManager(provider, pfxPath, item => item.PendingOptionalCertificates = null);
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);
            Assert.AreEqual(1, CountCertificates(Path.ChangeExtension(pfxPath, ".pem")));

            // a request stores its outcome directly rather than with UpdateManagedCertificate
            var renewed = getStored().Clone();
            renewed.PendingOptionalCertificates = new PendingOptionalCertificates { OrderUri = OrderUrl, AccountStorageKey = OrderAccountKey, CertificateUris = [LandmarkUrl] };
            await store.Object.Update(renewed);

            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.IsNull(getStored().PendingOptionalCertificates);
            Assert.AreEqual(2, CountCertificates(Path.ChangeExtension(pfxPath, ".pem")));
        }

        [TestMethod, Description("Saving an edit keeps the stored state, whether the client did not send it or sent it from before it changed")]
        public async Task SavedEditKeepsPendingState()
        {
            var (manager, getStored, _) = CreateManager(new Mock<IACMEClientProvider>().Object, "cert.pfx");

            var edited = getStored().Clone();
            edited.Name = "Edited";
            edited.PendingOptionalCertificates = null;
            await manager.UpdateManagedCertificate(edited);

            Assert.AreEqual("Edited", getStored().Name);
            Assert.AreEqual(OrderUrl, getStored().PendingOptionalCertificates?.OrderUri);

            var openedBeforeFetch = getStored().Clone();
            getStored().PendingOptionalCertificates = null;
            await manager.UpdateManagedCertificate(openedBeforeFetch);

            Assert.IsNull(getStored().PendingOptionalCertificates);
        }

        [TestMethod, Description("The account which placed the order is used, even if the item has since been switched to staging")]
        public async Task UsesOrderAccountAfterStagingChange()
        {
            var ca = new MerkleTreeCa();
            var provider = CreateProvider(ca);
            var pfxPath = (await CompleteRequest(provider)).Result.ToString();
            ca.LandmarkStatus = HttpStatusCode.OK;

            var (manager, getStored, _) = CreateManager(provider, pfxPath, item => item.UseStagingMode = true);
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.IsNull(getStored().PendingOptionalCertificates);
            Assert.AreEqual(2, CountCertificates(Path.ChangeExtension(pfxPath, ".pem")));
        }

        [TestMethod, Description("A credential list without its certificate can't be added to, so the optional certificate is not requested again")]
        public async Task GivesUpOnUnusableCredentialList()
        {
            var ca = new MerkleTreeCa();
            var provider = CreateProvider(ca);
            var pfxPath = (await CompleteRequest(provider)).Result.ToString();
            var credentialListPath = Path.ChangeExtension(pfxPath, ".pem");
            File.WriteAllText(credentialListPath, "");
            ca.LandmarkStatus = HttpStatusCode.OK;

            var (manager, getStored, _) = CreateManager(provider, pfxPath);
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.IsNull(getStored().PendingOptionalCertificates);
            Assert.AreEqual("", File.ReadAllText(credentialListPath));
        }

        [TestMethod, Description("A credential list which can't be replaced is tried again later")]
        public async Task FailedUpdateIsTriedAgain()
        {
            var ca = new MerkleTreeCa();
            var provider = CreateProvider(ca);
            var pfxPath = (await CompleteRequest(provider)).Result.ToString();
            var credentialListPath = Path.ChangeExtension(pfxPath, ".pem");
            ca.LandmarkStatus = HttpStatusCode.OK;

            // a folder in place of the temporary file fails the write on every platform
            Directory.CreateDirectory(credentialListPath + ".tmp");

            var (manager, getStored, _) = CreateManager(provider, pfxPath);
            await manager.PerformOptionalCertificateTasks(CancellationToken.None);

            Assert.IsNotNull(getStored().PendingOptionalCertificates);
            Assert.AreEqual(1, CountCertificates(credentialListPath));
        }

        [TestMethod, Description("A landmark-relative certificate has to be the same issuance, with a trust anchor ID for a landmark of its log")]
        public void LandmarkRelativeChecks()
        {
            var request = CreateRequest();
            var standalone = MerkleTreeTestCertificate.Issue(request, proof: 1).ExportCertificatePem();
            var relative = MerkleTreeTestCertificate.Issue(request, proof: 2).ExportCertificatePem();
            var otherEntry = MerkleTreeTestCertificate.Issue(request, proof: 2, logIndex: 6).ExportCertificatePem();
            var otherKey = MerkleTreeTestCertificate.Issue(CreateRequest(), proof: 2).ExportCertificatePem();

            string Check(string candidate, params byte[] trustAnchorId) => MerkleTreeCertificates.GetLandmarkRelativeProblem(standalone, candidate, MerkleTreeTestCertificate.CreateProperties(trustAnchorId));

            byte[] caId = MerkleTreeTestCertificate.CaId;

            Assert.IsNull(Check(relative, LandmarkId));
            Assert.IsNull(Check(relative, [.. caId, 1, 8, 0x82, 0x2C]), "landmark number 300");

            Assert.IsNotNull(Check(otherEntry, LandmarkId));
            Assert.IsNotNull(Check(otherKey, LandmarkId));
            Assert.IsNotNull(Check(relative, caId), "the ID of the standalone form");
            Assert.IsNotNull(Check(relative, [.. caId, 1, 9, 42]), "another log");
            Assert.IsNotNull(Check(relative, [.. caId, 2, 8, 42]), "a landmark group");
            Assert.IsNotNull(Check(relative, [.. caId, 1, 8]), "no landmark");
            Assert.IsNotNull(Check(relative, [.. caId, 1, 8, 42, 1]), "an extra component");
            Assert.IsNotNull(MerkleTreeCertificates.GetLandmarkRelativeProblem(standalone, relative, null), "no properties");
            Assert.IsNotNull(MerkleTreeCertificates.GetLandmarkRelativeProblem(standalone, relative, PemEncoding.WriteString("CERTIFICATE PROPERTIES", [0, 9, 0])), "invalid properties");
            Assert.IsNotNull(MerkleTreeCertificates.GetLandmarkRelativeProblem(standalone, "not a certificate", MerkleTreeTestCertificate.CreateProperties(LandmarkId)));
        }

        [TestMethod, Description("The credential list of a superseded certificate is removed with its PFX")]
        public void SupersededCredentialListIsRemoved()
        {
            foreach (var name in new[] { "old", "current" })
            {
                File.WriteAllText(Path.Combine(_tempDir, name + ".pfx"), "");
                File.WriteAllText(Path.Combine(_tempDir, name + ".pem"), "");
            }

            CertifyManager.DeleteSupersededPfxFiles(_tempDir, [Path.Combine(_tempDir, "current.pfx")], keepNewest: 0);

            CollectionAssert.AreEquivalent(new[] { "current.pfx", "current.pem" }, Directory.GetFiles(_tempDir).Select(Path.GetFileName).ToArray());
        }
    }
}
