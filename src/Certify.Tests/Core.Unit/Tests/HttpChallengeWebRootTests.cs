using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Certify.Core.Management.Challenges;
using Certify.Models;
using Certify.Providers.ACME.Anvil;
using Certify.Shared.Core.Utils.PKI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Core.Tests.Unit
{
    /// <summary>
    /// The http-01 challenge response file for an ACME order is written where a web server will serve it from,
    /// whichever path separator the platform uses.
    /// </summary>
    [TestClass]
    public class HttpChallengeWebRootTests
    {
        private const string Token = "test-token-0123456789";

        [TestMethod]
        [Description("An http-01 order writes its response to .well-known/acme-challenge/{token} under the web root, and cleans it up")]
        public async Task Http01Order_WritesResponseFileUnderWebRoot()
        {
            var webRoot = Directory.CreateTempSubdirectory("certify-webroot-test-").FullName;

            await using var acmeServer = await StartAcmeServer();
            var baseUrl = acmeServer.Urls.Single();

            try
            {
                var log = new Loggy(NullLogger.Instance);

                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = $"{baseUrl}/directory",
                    ServiceSettingsBasePath = webRoot,
                    LegacySettingsPath = webRoot
                });

                await provider.InitProvider(log, new AccountDetails
                {
                    AccountKey = CSRUtils.GeneratePrivateKeyPem(null),
                    AccountURI = $"{baseUrl}/account/1"
                });

                var managedCertificate = new ManagedCertificate
                {
                    Name = "Web root test",
                    CurrentOrderUri = $"{baseUrl}/order/1",
                    RequestConfig = new CertRequestConfig
                    {
                        PrimaryDomain = "example.com",
                        PerformExtensionlessConfigChecks = false,
                        Challenges =
                        [
                            new CertRequestChallengeConfig
                            {
                                ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_HTTP,
                                ChallengeRootPath = webRoot
                            }
                        ]
                    }
                };

                var order = await provider.BeginCertificateOrder(log, managedCertificate, resumeExistingOrder: true);
                Assert.IsFalse(order.IsFailure, order.FailureMessage);

                var authorization = await new ChallengeResponseService(enableProxyAPI: false)
                    .PrepareAutomatedChallengeResponse(log, null, managedCertificate, order.Authorizations.Single(), null);

                var expectedFile = Path.Combine(webRoot, ".well-known", "acme-challenge", Token);
                var files = Directory.GetFiles(webRoot, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });

                CollectionAssert.AreEqual(new[] { expectedFile }, files);
                Assert.AreEqual(authorization.AttemptedChallenge.Value, File.ReadAllText(expectedFile));

                await authorization.Cleanup();
                Assert.IsFalse(File.Exists(expectedFile), "the response file is removed on cleanup");
            }
            finally
            {
                Directory.Delete(webRoot, recursive: true);
            }
        }

        /// <summary>
        /// Minimal ACME server with one pending order, which has one http-01 challenge
        /// </summary>
        private static async Task<WebApplication> StartAcmeServer()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));

            var app = builder.Build();

            app.Run(context =>
            {
                var baseUrl = $"http://{context.Request.Host}";
                var challenge = new { type = "http-01", url = $"{baseUrl}/challenge/1", status = "pending", token = Token };

                context.Response.Headers["Replay-Nonce"] = Guid.NewGuid().ToString("N");

                object response = context.Request.Path.Value switch
                {
                    "/directory" => new { newNonce = $"{baseUrl}/nonce", newAccount = $"{baseUrl}/new-account", newOrder = $"{baseUrl}/new-order" },
                    "/nonce" => new { },
                    "/order/1" => new { status = "pending", identifiers = new[] { new { type = "dns", value = "example.com" } }, authorizations = new[] { $"{baseUrl}/authz/1" } },
                    "/authz/1" => new { status = "pending", identifier = new { type = "dns", value = "example.com" }, challenges = new[] { challenge } },
                    "/challenge/1" => challenge,
                    _ => null
                };

                if (response == null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }

                return context.Response.WriteAsJsonAsync(response);
            });

            await app.StartAsync();

            return app;
        }
    }
}
