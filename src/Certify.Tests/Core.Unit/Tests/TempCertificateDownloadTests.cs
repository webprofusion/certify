using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Certify.Server.Hub.Api.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Core.Tests.Unit
{
    [TestClass]
    public class TempCertificateDownloadTests
    {
        private sealed class FakeTimeProvider : TimeProvider
        {
            private DateTimeOffset _now;
            public FakeTimeProvider(DateTimeOffset start) => _now = start;
            public override DateTimeOffset GetUtcNow() => _now;
            public void Advance(TimeSpan delta) => _now = _now.Add(delta);
        }

        [TestMethod]
        public void SingleUseTokenServesOnceAndRemovesEntry()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
            var store = new TempCertificateDownloadStore(clock);

            var staged = store.Stage(
                new byte[] { 1, 2, 3, 4 },
                "pfx",
                "inst-1",
                "cert-1",
                "principal-1",
                ttlSeconds: 60,
                maxDownloads: 1);

            Assert.IsNotNull(staged);
            Assert.AreEqual(".pfx", staged.FileExtension);
            Assert.AreEqual(1, staged.MaxDownloads);

            Assert.IsTrue(store.TryConsume($"{staged.Token}.pfx", out var payload));
            Assert.IsNotNull(payload);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, payload.Content);
            Assert.AreEqual("application/x-pkcs12", payload.ContentType);

            // Second download must fail
            Assert.IsFalse(store.TryConsume(staged.Token, out _));
        }

        [TestMethod]
        public void MultiDownloadBudgetAllowsConfiguredCount()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
            var store = new TempCertificateDownloadStore(clock);

            var staged = store.Stage(new byte[] { 9, 8 }, "pem_fullchain", "inst-1", "cert-1", "p1", ttlSeconds: 60, maxDownloads: 2);
            Assert.IsNotNull(staged);
            Assert.AreEqual(".pem", staged.FileExtension);

            Assert.IsTrue(store.TryConsume($"{staged.Token}.pem", out _));
            Assert.IsTrue(store.TryConsume(staged.Token, out _));
            Assert.IsFalse(store.TryConsume(staged.Token, out _));
        }

        [TestMethod]
        public void ExpiredTokenIsRejected()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
            var store = new TempCertificateDownloadStore(clock);

            var staged = store.Stage(new byte[] { 1 }, "pfx", "inst-1", "cert-1", "p1", ttlSeconds: 30, maxDownloads: 5);
            Assert.IsNotNull(staged);

            clock.Advance(TimeSpan.FromSeconds(30));

            Assert.IsFalse(store.TryConsume(staged.Token, out _));
        }

        [TestMethod]
        public void RevokeRespectsOwnerAndRemovesEntry()
        {
            var store = new TempCertificateDownloadStore();
            var staged = store.Stage(new byte[] { 1 }, "pfx", "inst-1", "cert-1", "owner-a", ttlSeconds: 120, maxDownloads: 5);
            Assert.IsNotNull(staged);

            Assert.IsFalse(store.TryRevoke(staged.Token, requiredOwnerPrincipalId: "owner-b"));
            Assert.IsTrue(store.TryRevoke($"{staged.Token}.pfx", requiredOwnerPrincipalId: "owner-a"));
            Assert.IsFalse(store.TryConsume(staged.Token, out _));
        }

        [TestMethod]
        public void TtlAndMaxDownloadsAreCapped()
        {
            Assert.AreEqual(TempCertificateDownloadStore.DefaultTtlSeconds, TempCertificateDownloadStore.NormalizeTtlSeconds(0));
            Assert.AreEqual(TempCertificateDownloadStore.MaxTtlSeconds, TempCertificateDownloadStore.NormalizeTtlSeconds(9999));
            Assert.AreEqual(TempCertificateDownloadStore.DefaultMaxDownloads, TempCertificateDownloadStore.NormalizeMaxDownloads(0));
            Assert.AreEqual(TempCertificateDownloadStore.MaxDownloadsLimit, TempCertificateDownloadStore.NormalizeMaxDownloads(999));
        }

        [TestMethod]
        public void BuildPkcs12FromPemSupportsRsaAndEcdsa()
        {
            var passphrase = TempCertificateDownloadStore.GeneratePassphrase();

            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=rsa.example.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                var pem = cert.ExportCertificatePem() + "\n" + rsa.ExportPkcs8PrivateKeyPem();

                var pfxBytes = TempCertificateDownloadStore.BuildPkcs12FromPem(Encoding.UTF8.GetBytes(pem), passphrase);
                using var loaded = X509CertificateLoader.LoadPkcs12(pfxBytes, passphrase);

                Assert.IsTrue(loaded.HasPrivateKey);
                Assert.AreEqual(cert.Thumbprint, loaded.Thumbprint);
                Assert.ThrowsExactly<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(pfxBytes, "wrong-password"));
            }

            using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var req = new CertificateRequest("CN=ec.example.com", ecdsa, HashAlgorithmName.SHA256);
                using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                var pem = cert.ExportCertificatePem() + "\n" + ecdsa.ExportPkcs8PrivateKeyPem();

                var pfxBytes = TempCertificateDownloadStore.BuildPkcs12FromPem(Encoding.UTF8.GetBytes(pem), passphrase);
                using var loaded = X509CertificateLoader.LoadPkcs12(pfxBytes, passphrase);

                Assert.IsTrue(loaded.HasPrivateKey);
                Assert.AreEqual(cert.Thumbprint, loaded.Thumbprint);
            }
        }
    }
}
