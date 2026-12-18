using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Certify.Shared.Core.Utils.PKI;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Org.BouncyCastle.OpenSsl;

namespace Certify.Tests.Core.Unit.Tests
{
    [TestClass]
    public class CertUtilsTests
    {
        private const string TEST_PASSWORD = "";//"test123";

        /// <summary>
        /// Helper to count PEM certificates in a string
        /// </summary>
        private static int CountPemCertificates(string pem)
        {
            if (string.IsNullOrWhiteSpace(pem))
            {
                return 0;
            }

            return pem.Split(new[] { "-----BEGIN CERTIFICATE-----" }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        /// <summary>
        /// Helper to check if PEM contains a private key
        /// </summary>
        private static bool ContainsPrivateKey(string pem)
        {
            return pem.Contains("-----BEGIN") &&
                   (pem.Contains("PRIVATE KEY-----") || pem.Contains("RSA PRIVATE KEY-----") || pem.Contains("EC PRIVATE KEY-----"));
        }

        /// <summary>
        /// Helper to extract certificate subjects from PEM
        /// </summary>
        private string[] GetCertificateSubjects(string pem)
        {
            var subjects = new System.Collections.Generic.List<string>();
            using (var reader = new StringReader(pem))
            {
                var pemReader = new PemReader(reader);
                object obj;
                while ((obj = pemReader.ReadObject()) != null)
                {
                    if (obj is Org.BouncyCastle.X509.X509Certificate cert)
                    {
                        subjects.Add(cert.SubjectDN.ToString());
                    }
                }
            }

            return subjects.ToArray();
        }

        [TestMethod, Description("Test export with only end entity certificate flag")]
        public void TestExportEndEntityOnly()
        {
            // Load a test PFX file (this requires a pre-existing test PFX in Assets folder)
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.EndEntityCertificate
            );

            Assert.IsNotNull(pem);
            Assert.IsFalse(string.IsNullOrWhiteSpace(pem));

            // Should contain at least 1 certificate
            Assert.IsGreaterThanOrEqualTo(1, CountPemCertificates(pem), "Should contain at least the end entity certificate");

            // Should not contain private key
            Assert.IsFalse(ContainsPrivateKey(pem));
        }

        [TestMethod, Description("Test export with private key and end entity certificate")]
        public void TestExportWithPrivateKey()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.PrivateKey | ExportFlags.EndEntityCertificate
            );

            Assert.IsNotNull(pem);

            // Should contain private key
            Assert.IsTrue(ContainsPrivateKey(pem), "Should contain private key");

            // Should contain at least 1 certificate
            Assert.IsGreaterThanOrEqualTo(1, CountPemCertificates(pem), "Should contain at least one certificate");

            // Private key should come before certificate
            var keyIndex = pem.IndexOf("PRIVATE KEY-----");
            var certIndex = pem.IndexOf("-----BEGIN CERTIFICATE-----");
            Assert.IsGreaterThanOrEqualTo(0, keyIndex, "Should contain private key");
            Assert.IsGreaterThanOrEqualTo(0, certIndex, "Should contain certificate");
            Assert.IsLessThan(certIndex, keyIndex, "Private key should appear before certificate");
        }

        [TestMethod, Description("Test export full chain from PFX")]
        public void TestExportFullChainFromPfx()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates | ExportFlags.RootCertificate
            );

            Assert.IsNotNull(pem);

            // Should contain at least the leaf certificate
            // May contain more depending on what's in the test PFX and system store
            var certCount = CountPemCertificates(pem);
            Assert.IsGreaterThanOrEqualTo(1, certCount, $"Should contain at least leaf certificate, got {certCount}");
        }

        [TestMethod, Description("Test export intermediates only")]
        public void TestExportIntermediatesOnly()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.IntermediateCertificates
            );

            Assert.IsNotNull(pem);

            // May or may not have intermediates depending on the test certificate
            // This test validates the method doesn't crash and returns valid PEM format
            if (!string.IsNullOrWhiteSpace(pem))
            {
                Assert.IsFalse(ContainsPrivateKey(pem), "Should not contain private key");
            }
        }

        [TestMethod, Description("Test export with empty password fallback")]
        public void TestExportWithEmptyPassword()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            // Try with correct password
            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.EndEntityCertificate
            );

            Assert.IsNotNull(pem);
            Assert.IsGreaterThanOrEqualTo(1, CountPemCertificates(pem), "Should contain certificate");
        }

        [TestMethod, Description("Test PEM output format is valid")]
        public void TestPemOutputFormat()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.PrivateKey | ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates
            );

            Assert.IsNotNull(pem);

            // Validate PEM format markers
            Assert.Contains("-----BEGIN", pem, "Should contain PEM BEGIN markers");
            Assert.Contains("-----END", pem, "Should contain PEM END markers");

            // Should be able to parse as PEM
            using (var reader = new StringReader(pem))
            {
                var pemReader = new PemReader(reader);
                var firstObject = pemReader.ReadObject();
                Assert.IsNotNull(firstObject, "Should be able to parse PEM content");
            }

            // Debug output: decode PEM to attributes
            var attributes = CertUtils.DecodePemToAttributes(pem);
            Assert.IsNotNull(attributes, "Should be able to decode PEM to attributes");
            Assert.IsTrue(attributes.Count > 0, "Should have at least one object in PEM");
        }

        [TestMethod, Description("Test GetCertComponentsAsPEMBytes returns valid bytes")]
        public void TestGetCertComponentsAsPEMBytes()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var pemBytes = CertUtils.GetCertComponentsAsPEMBytes(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.EndEntityCertificate
            );

            Assert.IsNotNull(pemBytes);
            Assert.IsNotEmpty(pemBytes);

            var pemString = System.Text.Encoding.ASCII.GetString(pemBytes);
            Assert.Contains("-----BEGIN CERTIFICATE-----", pemString);
            Assert.Contains("-----END CERTIFICATE-----", pemString);
        }

        /// <summary>
        /// Create a PFX whose certificate has a signature algorithm the OS does not know, as Merkle Tree Certificates do
        /// </summary>
        private static byte[] CreatePfxWithUnknownSignatureAlgorithm()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=unknown-sig.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var signed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));

            // swap sha256WithRSAEncryption (1.2.840.113549.1.1.11) for the unassigned 1.2.840.113549.1.1.99
            var der = Convert.ToHexString(signed.RawData).Replace("06092A864886F70D01010B", "06092A864886F70D010163");

            using var cert = X509CertificateLoader.LoadCertificate(Convert.FromHexString(der));
            Assert.AreEqual("1.2.840.113549.1.1.99", cert.SignatureAlgorithm.Value);

            using var certWithKey = cert.CopyWithPrivateKey(key);
            return certWithKey.Export(X509ContentType.Pfx, TEST_PASSWORD);
        }

        [TestMethod, Description("Test PEM export of a certificate the OS cannot build a chain for")]
        [DataRow(ExportFlags.PrivateKey, 0, true)]
        [DataRow(ExportFlags.EndEntityCertificate, 1, false)]
        [DataRow(ExportFlags.IntermediateCertificates, 0, false)]
        [DataRow(ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates, 1, false)]
        [DataRow(ExportFlags.PrivateKey | ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates | ExportFlags.RootCertificate, 1, true)]
        public void TestExportWithUnknownSignatureAlgorithm(ExportFlags flags, int expectedCerts, bool expectKey)
        {
            var pem = CertUtils.GetCertComponentsAsPEMString(CreatePfxWithUnknownSignatureAlgorithm(), TEST_PASSWORD, flags);

            Assert.HasCount(expectedCerts, GetCertificateSubjects(pem));
            Assert.AreEqual(expectKey, ContainsPrivateKey(pem));
        }

        [TestMethod, Description("Test CertDerToPem conversion")]
        public void TestCertDerToPem()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password: TEST_PASSWORD, keyStorageFlags: X509KeyStorageFlags.EphemeralKeySet);

            var derBytes = cert.Export(X509ContentType.Cert);
            var pem = CertUtils.CertDerToPem(derBytes);

            Assert.IsNotNull(pem);
            Assert.Contains("-----BEGIN CERTIFICATE-----", pem);
            Assert.Contains("-----END CERTIFICATE-----", pem);

            // Should be able to parse back
            using (var reader = new StringReader(pem))
            {
                var pemReader = new PemReader(reader);
                var parsedCert = pemReader.ReadObject();
                Assert.IsNotNull(parsedCert);
                Assert.IsInstanceOfType(parsedCert, typeof(Org.BouncyCastle.X509.X509Certificate));
            }
        }

        [TestMethod, Description("Test private key extraction")]
        public void TestGetCertKeyPem()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            var keyPem = CertUtils.GetCertKeyPem(pfxBytes, TEST_PASSWORD);

            Assert.IsNotNull(keyPem);
            Assert.Contains("-----BEGIN", keyPem, "Should contain PEM BEGIN marker");
            Assert.Contains("PRIVATE KEY", keyPem, "Should contain PRIVATE KEY marker");
            Assert.Contains("-----END", keyPem, "Should contain PEM END marker");
        }

        [TestMethod, Description("Test private key extraction as a password protected PKCS#8 key")]
        public void TestGetCertKeyPemWithExportPassword()
        {
            var pfxBytes = File.ReadAllBytes("Assets/dummycert.pfx");

            var keyPem = CertUtils.GetCertKeyPem(pfxBytes, TEST_PASSWORD, exportPwd: "export-pwd");

            Assert.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", keyPem, "Key should be encrypted PKCS#8");

            using var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, TEST_PASSWORD, X509KeyStorageFlags.EphemeralKeySet);
            using AsymmetricAlgorithm publicKey = (AsymmetricAlgorithm)cert.GetRSAPublicKey() ?? cert.GetECDsaPublicKey();
            using AsymmetricAlgorithm privateKey = publicKey is RSA ? RSA.Create() : ECDsa.Create();

            Assert.Throws<CryptographicException>(() => privateKey.ImportFromEncryptedPem(keyPem, "wrong-pwd"), "Key should not decrypt with the wrong password");

            privateKey.ImportFromEncryptedPem(keyPem, "export-pwd");

            CollectionAssert.AreEqual(publicKey.ExportSubjectPublicKeyInfo(), privateKey.ExportSubjectPublicKeyInfo(), "Decrypted key should match the certificate public key");
        }

        [TestMethod, Description("Test PEM export with a key export password only encrypts the private key")]
        public void TestExportWithPrivateKeyAndExportPassword()
        {
            var pfxBytes = File.ReadAllBytes("Assets/dummycert.pfx");

            var pem = CertUtils.GetCertComponentsAsPEMString(pfxBytes, TEST_PASSWORD, ExportFlags.PrivateKey | ExportFlags.EndEntityCertificate, keyExportPwd: "export-pwd");

            Assert.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", pem, "Key should be encrypted PKCS#8");
            Assert.IsGreaterThanOrEqualTo(1, CountPemCertificates(pem), "Should contain the end entity certificate");
        }

        [TestMethod, Description("Test PFX re-export with a new password")]
        [DataRow(false)]
        [DataRow(true)]
        public void TestGetPfxWithNewPassword(bool useModernAlgorithms)
        {
            var pfxBytes = File.ReadAllBytes("Assets/dummycert.pfx");

            // re-encrypt twice so a source password other than blank is also covered
            var firstPfx = CertUtils.GetPfxWithNewPassword(pfxBytes, TEST_PASSWORD, "first-pwd", useModernAlgorithms);
            var newPfx = CertUtils.GetPfxWithNewPassword(firstPfx, "first-pwd", "export-pwd", useModernAlgorithms);

            Assert.Throws<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(newPfx, "first-pwd", X509KeyStorageFlags.EphemeralKeySet), "PFX should not load with the previous password");

            using var original = X509CertificateLoader.LoadPkcs12(pfxBytes, TEST_PASSWORD, X509KeyStorageFlags.EphemeralKeySet);
            using var exported = X509CertificateLoader.LoadPkcs12(newPfx, "export-pwd", X509KeyStorageFlags.EphemeralKeySet);

            Assert.AreEqual(original.Thumbprint, exported.Thumbprint);
            Assert.IsTrue(exported.HasPrivateKey, "Exported PFX should include the private key");

            var originalCollection = X509CertificateLoader.LoadPkcs12Collection(pfxBytes, TEST_PASSWORD, X509KeyStorageFlags.EphemeralKeySet);
            var exportedCollection = X509CertificateLoader.LoadPkcs12Collection(newPfx, "export-pwd", X509KeyStorageFlags.EphemeralKeySet);

            Assert.HasCount(originalCollection.Count, exportedCollection, "Exported PFX should include the same certificates");
        }

        [TestMethod, Description("Test ARI CertID generation from X509Certificate2")]
        public void TestGetARICertIdBase64FromX509Certificate2()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password: TEST_PASSWORD, keyStorageFlags: X509KeyStorageFlags.EphemeralKeySet);

            var certId = CertUtils.GetARICertIdBase64(cert);

            // CertID may be null if the cert doesn't have an Authority Key Identifier
            // This is valid behavior
            if (certId != null)
            {
                Assert.Contains(".", certId, "CertID should contain a dot separator");

                // Should be base64url encoded (no + / = characters)
                Assert.DoesNotContain("+", certId, "Should use base64url encoding");
                Assert.DoesNotContain("/", certId, "Should use base64url encoding");
                Assert.DoesNotContain("=", certId, "Should use base64url encoding");
            }
        }

        [TestMethod, Description("Test component blending - original chain preferred over built chain")]
        public void TestComponentBlending()
        {
            var pfxPath = "Assets/dummycert.pfx";
            Assert.IsTrue(File.Exists(pfxPath), $"Test PFX file not found: {pfxPath}");

            var pfxBytes = File.ReadAllBytes(pfxPath);

            // Export with all components
            var pem = CertUtils.GetCertComponentsAsPEMString(
                pfxBytes,
                TEST_PASSWORD,
                ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates | ExportFlags.RootCertificate
            );

            Assert.IsNotNull(pem);

            // The method should successfully blend components from PFX and built chain
            // Exact certificate count depends on what's in the PFX and system store
            var certCount = CountPemCertificates(pem);
            Assert.IsGreaterThanOrEqualTo(1, certCount, "Should contain at least the end entity certificate");
        }

        [TestMethod, Description("Merkle Tree Certificates are identified by their signature algorithm")]
        public void TestIsMerkleTreeCertificate()
        {
            using var merkleTreeCert = X509CertificateLoader.LoadPkcs12(Certify.Core.Tests.MerkleTreeTestCertificate.CreatePfx("mtc.example.com", TEST_PASSWORD), TEST_PASSWORD, X509KeyStorageFlags.EphemeralKeySet);
            using var standardCert = X509CertificateLoader.LoadPkcs12FromFile("Assets/dummycert.pfx", TEST_PASSWORD, X509KeyStorageFlags.EphemeralKeySet);

            Assert.IsTrue(CertUtils.IsMerkleTreeCertificate(merkleTreeCert));
            Assert.IsFalse(CertUtils.IsMerkleTreeCertificate(standardCert));
            Assert.IsFalse(CertUtils.IsMerkleTreeCertificate(null));
        }
    }
}
