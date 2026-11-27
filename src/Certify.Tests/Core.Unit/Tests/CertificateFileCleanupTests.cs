using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Certify.Management;
using Certify.Models;
using Certify.Providers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// Full certificate cleanup removes old certificate files from the asset folders. A subscription rewrites one file in
    /// place on each update, which keeps its original creation time, so a file in use must not be removed for its age
    /// </summary>
    [TestClass]
    public class CertificateFileCleanupTests
    {
        private string _assetPath;

        [TestInitialize]
        public void Setup()
        {
            _assetPath = Path.Combine(Path.GetTempPath(), "certify-cleanup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_assetPath, "external"));
        }

        [TestCleanup]
        public void Cleanup() => Directory.Delete(_assetPath, recursive: true);

        private string CreateFile(string relativePath, DateTime createdAt)
        {
            var path = Path.Combine(_assetPath, relativePath);
            File.WriteAllText(path, "certificate");
            File.SetCreationTime(path, createdAt);
            return path;
        }

        private void Clean(params string[] inUse)
        {
            CertifyManager.DeleteOldCertificateFiles(_assetPath, new List<string> { ".pfx", ".key", ".crt", ".pem" }, inUse, DateTimeOffset.UtcNow.AddMonths(-12));
        }

        [TestMethod, Description("An old certificate file no managed certificate uses is removed")]
        public void OldUnusedFileIsRemoved()
        {
            var unused = CreateFile("old.pfx", DateTime.Now.AddYears(-2));

            Clean();

            Assert.IsFalse(File.Exists(unused));
        }

        [TestMethod, Description("A recent certificate file is kept")]
        public void RecentFileIsKept()
        {
            var recent = CreateFile("recent.pfx", DateTime.Now.AddMonths(-1));

            Clean();

            Assert.IsTrue(File.Exists(recent));
        }

        [TestMethod, Description("An old subscription asset still in use is kept, however long ago it was first created")]
        public void OldFileInUseIsKept()
        {
            var subscriptionAsset = CreateFile(Path.Combine("external", "subscriber-item.pfx"), DateTime.Now.AddYears(-2));

            Clean(subscriptionAsset);

            Assert.IsTrue(File.Exists(subscriptionAsset));
        }

        [TestMethod, Description("Files alongside an in use certificate with the same name are kept, matching the path regardless of case")]
        public void CompanionFilesOfCertificateInUseAreKept()
        {
            var pfx = CreateFile("cert.pfx", DateTime.Now.AddYears(-2));
            var key = CreateFile("cert.key", DateTime.Now.AddYears(-2));

            Clean(pfx.ToUpperInvariant());

            Assert.IsTrue(File.Exists(pfx));
            Assert.IsTrue(File.Exists(key));
        }

        [TestMethod, Description("Items with the same primary identifier share a folder: an older PFX another item still uses is kept when newer files push it out of the newest few")]
        public void SupersededPfx_InUseByAnotherItem_IsKept()
        {
            Directory.CreateDirectory(Path.Combine(_assetPath, "test.example.com"));

            var otherItemCurrent = CreateFile(Path.Combine("test.example.com", "a.pfx"), DateTime.Now.AddDays(-20));
            var superseded = CreateFile(Path.Combine("test.example.com", "b.pfx"), DateTime.Now.AddDays(-10));
            var newer = new[]
            {
                CreateFile(Path.Combine("test.example.com", "c.pfx"), DateTime.Now.AddDays(-3)),
                CreateFile(Path.Combine("test.example.com", "d.pfx"), DateTime.Now.AddDays(-2)),
                CreateFile(Path.Combine("test.example.com", "e.pfx"), DateTime.Now.AddDays(-1))
            };

            CertifyManager.DeleteSupersededPfxFiles(_assetPath, new[] { otherItemCurrent }, keepNewest: 3);

            Assert.IsTrue(File.Exists(otherItemCurrent), "the current certificate of another item must be kept");
            Assert.IsFalse(File.Exists(superseded), "an older unused PFX beyond the newest few is removed");
            foreach (var f in newer)
            {
                Assert.IsTrue(File.Exists(f), "the newest PFX files are kept");
            }
        }

        [TestMethod, Description("Superseded PFX files are counted per folder, so a folder's newest files are kept even when another folder has newer ones")]
        public void SupersededPfx_CountedPerFolder()
        {
            Directory.CreateDirectory(Path.Combine(_assetPath, "one.example.com"));
            Directory.CreateDirectory(Path.Combine(_assetPath, "two.example.com"));

            var one = CreateFile(Path.Combine("one.example.com", "a.pfx"), DateTime.Now.AddDays(-30));
            for (var i = 0; i < 4; i++)
            {
                CreateFile(Path.Combine("two.example.com", $"{i}.pfx"), DateTime.Now.AddDays(-i));
            }

            CertifyManager.DeleteSupersededPfxFiles(_assetPath, Array.Empty<string>(), keepNewest: 3);

            Assert.IsTrue(File.Exists(one));
            Assert.AreEqual(3, Directory.GetFiles(Path.Combine(_assetPath, "two.example.com")).Length);
        }

        [TestMethod, DoNotParallelize, Description("The maintenance cleanup removes superseded PFX files with the default cleanup mode, whether or not the certificate store can be used (e.g. Linux with no writable home folder)")]
        public async Task MaintenanceCleanup_RemovesSupersededPfx_WithDefaultMode()
        {
            var previousAppData = Environment.GetEnvironmentVariable("CERTIFY_APPDATA_PATH");
            var previousMode = CoreAppSettings.Current.CertificateCleanupMode;

            // the app data folder is the test folder, so its assets are in an "assets" subfolder
            Environment.SetEnvironmentVariable("CERTIFY_APPDATA_PATH", _assetPath);
            CoreAppSettings.Current.CertificateCleanupMode = CertificateCleanupMode.AfterExpiry;

            try
            {
                var folder = Path.Combine("assets", "test.example.com");
                Directory.CreateDirectory(Path.Combine(_assetPath, folder));

                var inUse = CreateFile(Path.Combine(folder, "a.pfx"), DateTime.Now.AddDays(-20));
                var superseded = CreateFile(Path.Combine(folder, "b.pfx"), DateTime.Now.AddDays(-10));
                for (var i = 1; i <= 3; i++)
                {
                    CreateFile(Path.Combine(folder, $"new{i}.pfx"), DateTime.Now.AddDays(-i));
                }

                // no thumbprint, so the store step has no certificates of its own to keep and removes none
                var item = new ManagedCertificate { Id = "item-1", Name = "item", CertificatePath = inUse, RequestConfig = new CertRequestConfig() };
                var itemStore = new Mock<IManagedItemStore>();
                itemStore.Setup(s => s.Find(It.IsAny<ManagedCertificateFilter>())).ReturnsAsync(() => new List<ManagedCertificate> { item });

                var manager = new CertifyManager();
                typeof(CertifyManager).GetField("_itemManager", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(manager, itemStore.Object);
                typeof(CertifyManager).GetField("_serverConfig", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(manager, new Certify.Shared.ServiceConfig());

                await manager.PerformCertificateCleanup();

                Assert.IsTrue(File.Exists(inUse), "the item's current certificate is kept");
                Assert.IsFalse(File.Exists(superseded), "the superseded PFX is removed");
                Assert.AreEqual(4, Directory.GetFiles(Path.Combine(_assetPath, folder)).Length);
            }
            finally
            {
                Environment.SetEnvironmentVariable("CERTIFY_APPDATA_PATH", previousAppData);
                CoreAppSettings.Current.CertificateCleanupMode = previousMode;
            }
        }
    }
}
