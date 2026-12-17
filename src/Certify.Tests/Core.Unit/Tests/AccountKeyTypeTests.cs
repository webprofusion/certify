using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Certify.ACME.Anvil;
using Certify.ACME.Anvil.Pkcs;
using Certify.Models;
using Certify.Providers.ACME.Anvil;
using Certify.Shared.Core.Utils.PKI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Core.Tests.Unit
{
    [TestClass]
    public class AccountKeyTypeTests
    {
        [TestMethod]
        public void ContactRegistrationDefaultsToEcdsa256()
        {
            var reg = new ContactRegistration();
            Assert.AreEqual(StandardKeyTypes.ECDSA256, reg.AccountKeyType);
            Assert.AreEqual(StandardKeyTypes.DefaultAccountKeyType, reg.AccountKeyType);
        }

        [TestMethod]
        [DataRow(StandardKeyTypes.ECDSA256, KeyAlgorithm.ES256, null)]
        [DataRow("ES256", KeyAlgorithm.ES256, null)]
        [DataRow(StandardKeyTypes.ECDSA384, KeyAlgorithm.ES384, null)]
        [DataRow("ES384", KeyAlgorithm.ES384, null)]
        [DataRow(StandardKeyTypes.ECDSA521, KeyAlgorithm.ES512, null)]
        [DataRow("ES512", KeyAlgorithm.ES512, null)]
        [DataRow(StandardKeyTypes.RSA256, KeyAlgorithm.RS256, 2048)]
        [DataRow(StandardKeyTypes.RSA256_3072, KeyAlgorithm.RS256, 3072)]
        [DataRow(StandardKeyTypes.RSA256_4096, KeyAlgorithm.RS256, 4096)]
        [DataRow(StandardKeyTypes.MLDSA44, KeyAlgorithm.MLDSA44, null)]
        [DataRow("ML-DSA-44", KeyAlgorithm.MLDSA44, null)]
        [DataRow(StandardKeyTypes.MLDSA65, KeyAlgorithm.MLDSA65, null)]
        [DataRow("ml-dsa-65", KeyAlgorithm.MLDSA65, null)]
        [DataRow(StandardKeyTypes.MLDSA87, KeyAlgorithm.MLDSA87, null)]
        [DataRow("ML-DSA-87", KeyAlgorithm.MLDSA87, null)]
        public void TryResolveKeyAlgorithmMapsSupportedTypes(string keyType, KeyAlgorithm expectedAlgorithm, int? expectedRsaKeySize)
        {
            Assert.IsTrue(AnvilACMEProvider.TryResolveKeyAlgorithm(keyType, out var alg, out var rsaSize));
            Assert.AreEqual(expectedAlgorithm, alg);
            Assert.AreEqual(expectedRsaKeySize, rsaSize);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        [DataRow("UNKNOWN_ALG")]
        public void TryResolveKeyAlgorithmRejectsUnknownTypes(string? keyType)
        {
            Assert.IsFalse(AnvilACMEProvider.TryResolveKeyAlgorithm(keyType, out _, out _));
        }

        [TestMethod]
        public void GeneratePrivateKeyPemRoundTripsAllAccountKeyTypes()
        {
            // null defaults to ES256 (ECDSA256)
            var defaultPem = CSRUtils.GeneratePrivateKeyPem(null);
            Assert.AreEqual(StandardKeyTypes.ECDSA256, CSRUtils.GetPrivateKeyType(defaultPem));

            foreach (var keyType in StandardKeyTypes.AccountKeyTypes)
            {
                var pem = CSRUtils.GeneratePrivateKeyPem(keyType);
                Assert.Contains("BEGIN PRIVATE KEY", pem);
                Assert.AreEqual(keyType, CSRUtils.GetPrivateKeyType(pem), $"Unexpected key type detected for {keyType}");

                // Ensure Anvil can also import the generated PEM and compute a JWK thumbprint
                var anvilKey = KeyFactory.FromPem(pem);
                Assert.AreEqual(keyType, AnvilACMEProvider.GetStandardKeyType(anvilKey));
                Assert.IsFalse(string.IsNullOrWhiteSpace(anvilKey.Thumbprint()));
            }
        }

        [TestMethod]
        [DataRow(StandardKeyTypes.RSA256)]
        [DataRow(StandardKeyTypes.RSA256_3072)]
        [DataRow(StandardKeyTypes.ECDSA256)]
        [DataRow(StandardKeyTypes.ECDSA384)]
        [DataRow(StandardKeyTypes.MLDSA44)]
        [DataRow(StandardKeyTypes.MLDSA65)]
        public void GetCsrKeyTypeDetectsSupportedKeyTypes(string keyType)
        {
            var pem = CSRUtils.GeneratePrivateKeyPem(keyType);
            var key = KeyFactory.FromPem(pem);
            var csrBuilder = new CertificationRequestBuilder(key);
            csrBuilder.AddName("CN", "example.com");
            var csrDer = csrBuilder.Generate();
            var csrPem = "-----BEGIN CERTIFICATE REQUEST-----\n" + Convert.ToBase64String(csrDer) + "\n-----END CERTIFICATE REQUEST-----";

            Assert.AreEqual(keyType, CSRUtils.GetCsrKeyType(csrPem));
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("not a csr")]
        public void GetCsrKeyTypeReturnsNullForInvalidInput(string? csrPem)
        {
            Assert.IsNull(CSRUtils.GetCsrKeyType(csrPem));
        }

        [TestMethod]
        [DataRow(StandardKeyTypes.MLDSA44)]
        [DataRow(StandardKeyTypes.MLDSA65)]
        [DataRow(StandardKeyTypes.MLDSA87)]
        public async Task AddNewAccountCanImportMlDsaAccountKey(string keyType)
        {
            var pem = CSRUtils.GeneratePrivateKeyPem(keyType);
            var tempDir = Path.Combine(Path.GetTempPath(), "certify-mldsa-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = "https://acme-staging-v02.api.letsencrypt.org/directory",
                    ServiceSettingsBasePath = tempDir,
                    LegacySettingsPath = tempDir
                });

                await provider.InitProvider();

                var result = await provider.AddNewAccountAndAcceptTOS(
                    log: null,
                    email: "test@example.com",
                    importAccountURI: "https://acme-staging-v02.api.letsencrypt.org/acme/acct/12345",
                    importAccountKey: pem);

                Assert.IsTrue(result.IsSuccess, result.Message);
                Assert.IsNotNull(result.Result);
                Assert.AreEqual(keyType, result.Result.AccountKeyType);
                Assert.StartsWith("SHA256 ", result.Result.AccountFingerprint);
                Assert.AreEqual(pem, result.Result.AccountKey);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task AddNewAccountRejectsUnsupportedAccountKeyType()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "certify-mldsa-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = "https://acme-staging-v02.api.letsencrypt.org/directory",
                    ServiceSettingsBasePath = tempDir,
                    LegacySettingsPath = tempDir
                });

                await provider.InitProvider();

                var result = await provider.AddNewAccountAndAcceptTOS(
                    log: null,
                    email: "test@example.com",
                    accountKeyType: "NOT_A_KEY_TYPE");

                Assert.IsFalse(result.IsSuccess);
                Assert.Contains("not supported", result.Message);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task ChangeAccountKeyRejectsUnsupportedKeyTypeAndInvalidPem()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "certify-mldsa-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = "https://acme-staging-v02.api.letsencrypt.org/directory",
                    ServiceSettingsBasePath = tempDir,
                    LegacySettingsPath = tempDir
                });

                await provider.InitProvider();

                var badTypeResult = await provider.ChangeAccountKey(log: null, newKeyPEM: null, newKeyType: "BAD_TYPE");
                Assert.IsFalse(badTypeResult.IsSuccess);
                Assert.Contains("not supported", badTypeResult.Message);

                var badPemResult = await provider.ChangeAccountKey(log: null, newKeyPEM: "not a valid pem", newKeyType: null);
                Assert.IsFalse(badPemResult.IsSuccess);
                Assert.Contains("Failed to use provided key", badPemResult.Message);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task ChangeAccountKeyReportsWhyItFailed()
        {
            // a CA which does not offer key change in its directory
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();

            await using var acmeServer = builder.Build();
            acmeServer.Urls.Add("http://127.0.0.1:0");
            acmeServer.Run(async context =>
            {
                var caUrl = $"http://{context.Request.Host}";
                context.Response.Headers["Replay-Nonce"] = Guid.NewGuid().ToString("N");
                await context.Response.WriteAsJsonAsync(new { newNonce = $"{caUrl}/nonce", newAccount = $"{caUrl}/new-account", newOrder = $"{caUrl}/new-order" });
            });
            await acmeServer.StartAsync();

            var baseUrl = acmeServer.Urls.Single();
            var tempDir = Directory.CreateTempSubdirectory("certify-keychange-test-").FullName;

            try
            {
                var log = new Loggy(NullLogger.Instance);
                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = $"{baseUrl}/directory",
                    ServiceSettingsBasePath = tempDir,
                    LegacySettingsPath = tempDir
                });

                await provider.InitProvider(log, new AccountDetails
                {
                    AccountKey = CSRUtils.GeneratePrivateKeyPem(null),
                    AccountURI = $"{baseUrl}/account/1"
                });

                var result = await provider.ChangeAccountKey(log, newKeyType: StandardKeyTypes.ECDSA384);

                Assert.IsFalse(result.IsSuccess);
                Assert.Contains("not supported by the CA", result.Message);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
