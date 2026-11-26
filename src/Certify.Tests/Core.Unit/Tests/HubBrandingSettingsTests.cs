using System.Threading.Tasks;
using Certify.Management;
using Certify.Models.Hub;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Core.Unit.Tests
{
    [TestClass]
    public class HubBrandingSettingsTests
    {
        [TestMethod]
        [DataRow(null, null)]
        [DataRow("", null)]
        [DataRow("   ", null)]
        [DataRow("Our Cert Manager", "Our Cert Manager")]
        [DataRow("  MegaCorp   Cert\r\nManager \t", "MegaCorp Cert Manager")]
        public void NormalizeSystemTitle(string? title, string? expected)
        {
            Assert.AreEqual(expected, BrandingSettings.NormalizeSystemTitle(title));
        }

        [TestMethod]
        [DataRow("Our Cert Manager", true)]
        [DataRow("MegaCorp Certificate Managers for Production Sites", true)]
        [DataRow("  MegaCorp   Certificate Managers for Production Sites  ", true)]
        [DataRow("MegaCorp Certificate Manager for Production Servers", false)]
        public async Task UpdateHubSettingsLimitsSystemTitleLength(string title, bool expectSaved)
        {
            var manager = new CertifyManager();
            typeof(CertifyManager)
                .GetField("_configStore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?.SetValue(manager, new MemoryObjectStore());

            // a new object, as the API sends, since GetHubSettings hands back the cached instance
            var settings = new HubSettings { Branding = new BrandingSettings { SystemTitle = title } };

            var result = await manager.UpdateHubSettings(settings);

            Assert.AreEqual(expectSaved, result.IsSuccess, result.Message);
            Assert.AreEqual(expectSaved ? BrandingSettings.NormalizeSystemTitle(title) : null, (await manager.GetHubSettings()).Branding.SystemTitle);
        }
    }
}
