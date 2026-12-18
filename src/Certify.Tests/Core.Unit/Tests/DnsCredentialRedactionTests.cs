using System.Collections.Generic;
using Certify.Core.Management.Challenges;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Core.Unit.Tests
{
    [TestClass]
    public class DnsCredentialRedactionTests
    {
        [TestMethod, Description("Raw credential values are hidden")]
        public void TestRawValue()
        {
            var credentials = new Dictionary<string, string> { { "DMEKey", "abc123key" }, { "DMESecret", "s3cr3t-value" } };

            var result = DnsChallengeHelper.RedactCredentialValues("key abc123key secret s3cr3t-value", credentials);

            Assert.AreEqual("key [redacted] secret [redacted]", result);
        }

        [TestMethod, Description("PowerShell quoted, JSON escaped and URL encoded forms are hidden")]
        public void TestEncodedForms()
        {
            var credentials = new Dictionary<string, string> { { "Password", "p'a\"ss w+rd/=" } };

            Assert.AreEqual("$PluginArgs= @{Password='[redacted]'}", DnsChallengeHelper.RedactCredentialValues("$PluginArgs= @{Password='p''a\"ss w+rd/='}", credentials));
            Assert.AreEqual("{\"password\":\"[redacted]\"}", DnsChallengeHelper.RedactCredentialValues("{\"password\":\"p'a\\\"ss w+rd/=\"}", credentials));
            Assert.AreEqual("GET /api?pwd=[redacted]", DnsChallengeHelper.RedactCredentialValues("GET /api?pwd=p%27a%22ss%20w%2Brd%2F%3D", credentials));
            Assert.AreEqual("POST pwd=[redacted]", DnsChallengeHelper.RedactCredentialValues("POST pwd=p%27a%22ss+w%2Brd%2F%3D", credentials));
            Assert.AreEqual("POST pwd=[redacted]", DnsChallengeHelper.RedactCredentialValues("POST pwd=p%27a%22ss+w%2brd%2f%3d", credentials));
        }

        [TestMethod, Description("A credential containing another is hidden whole, and the replacement text is not redacted again")]
        public void TestOverlappingValues()
        {
            var credentials = new Dictionary<string, string> { { "User", "red" }, { "Token", "red-token-123" } };

            var result = DnsChallengeHelper.RedactCredentialValues("user red token red-token-123", credentials);

            Assert.AreEqual("user [redacted] token [redacted]", result);
        }

        [TestMethod, Description("Empty messages and credentials are left as they are")]
        public void TestNothingToRedact()
        {
            Assert.AreEqual(string.Empty, DnsChallengeHelper.RedactCredentialValues(null, new Dictionary<string, string> { { "Key", "abc" } }));
            Assert.AreEqual("message", DnsChallengeHelper.RedactCredentialValues("message", null));
            Assert.AreEqual("message", DnsChallengeHelper.RedactCredentialValues("message", new Dictionary<string, string> { { "Key", "" }, { "Other", null } }));
        }
    }
}
