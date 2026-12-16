using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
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
    /// Some CAs (e.g. step-ca) validate while the challenge submission request is still open, and drop the connection
    /// if that takes too long. The outcome is then only available from the authorization.
    /// </summary>
    [TestClass]
    public class ChallengeSubmissionTests
    {
        private const string CAErrorDetail = "The server could not connect to validation target";

        [TestMethod]
        [DataRow("pending", false, DisplayName = "CA recorded an error but left the authorization pending")]
        [DataRow("valid", true, DisplayName = "CA completed validation after the connection was dropped")]
        [Description("If the CA drops the connection during challenge submission, the result comes from the authorization status")]
        public async Task DroppedConnection_UsesAuthorizationStatus(string statusAfterSubmission, bool expectValidated)
        {
            var settingsPath = Directory.CreateTempSubdirectory("certify-challenge-test-").FullName;

            await using var acmeServer = await StartAcmeServer(statusAfterSubmission);
            var baseUrl = acmeServer.Urls.Single();

            try
            {
                var log = new Loggy(NullLogger.Instance);

                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = $"{baseUrl}/directory",
                    ServiceSettingsBasePath = settingsPath,
                    LegacySettingsPath = settingsPath,
                    DefaultACMERetryIntervalSeconds = 1
                });

                await provider.InitProvider(log, new AccountDetails
                {
                    AccountKey = CSRUtils.GeneratePrivateKeyPem(null),
                    AccountURI = $"{baseUrl}/account/1"
                });

                var managedCertificate = new ManagedCertificate
                {
                    Name = "Challenge submission test",
                    CurrentOrderUri = $"{baseUrl}/order/1",
                    RequestConfig = new CertRequestConfig { PrimaryDomain = "example.com" }
                };

                var order = await provider.BeginCertificateOrder(log, managedCertificate, resumeExistingOrder: true);
                Assert.IsFalse(order.IsFailure, order.FailureMessage);

                var authorization = order.Authorizations.Single();
                authorization.AttemptedChallenge = authorization.Challenges.Single();

                var submission = await provider.SubmitChallenge(log, SupportedChallengeTypes.CHALLENGE_TYPE_HTTP, authorization);

                Assert.IsTrue(submission.IsOK, submission.Message);
                Assert.IsTrue(submission.HasWarning, "the dropped connection is reported as a warning");
                Assert.Contains("example.com", submission.Message);

                authorization = await provider.CheckValidationCompleted(log, SupportedChallengeTypes.CHALLENGE_TYPE_HTTP, authorization);

                Assert.AreEqual(expectValidated, authorization.IsValidated);

                if (!expectValidated)
                {
                    Assert.Contains(CAErrorDetail, authorization.AuthorizationError);
                }
            }
            finally
            {
                Directory.Delete(settingsPath, recursive: true);
            }
        }

        /// <summary>
        /// Minimal ACME server with one pending http-01 challenge, which drops the connection when the challenge is submitted
        /// </summary>
        private static async Task<WebApplication> StartAcmeServer(string statusAfterSubmission)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));

            var app = builder.Build();
            var submitted = false;

            app.Run(async context =>
            {
                var baseUrl = $"http://{context.Request.Host}";

                if (context.Request.Path == "/challenge/1")
                {
                    using var reader = new StreamReader(context.Request.Body);
                    var body = System.Text.Json.JsonDocument.Parse(await reader.ReadToEndAsync());

                    // an empty payload is a fetch of the challenge (POST-as-GET), otherwise it's a submission
                    if (!string.IsNullOrEmpty(body.RootElement.GetProperty("payload").GetString()))
                    {
                        submitted = true;
                        context.Abort();
                        return;
                    }
                }

                var status = submitted ? statusAfterSubmission : "pending";

                var error = submitted && status != "valid"
                    ? new { type = "urn:ietf:params:acme:error:connection", detail = CAErrorDetail }
                    : null;

                var challenge = new { type = "http-01", url = $"{baseUrl}/challenge/1", status, token = "test-token-0123456789", error };

                context.Response.Headers["Replay-Nonce"] = Guid.NewGuid().ToString("N");

                object response = context.Request.Path.Value switch
                {
                    "/directory" => new { newNonce = $"{baseUrl}/nonce", newAccount = $"{baseUrl}/new-account", newOrder = $"{baseUrl}/new-order" },
                    "/nonce" => new { },
                    "/order/1" => new { status = "pending", identifiers = new[] { new { type = "dns", value = "example.com" } }, authorizations = new[] { $"{baseUrl}/authz/1" } },
                    "/authz/1" => new { status, identifier = new { type = "dns", value = "example.com" }, challenges = new[] { challenge } },
                    "/challenge/1" => challenge,
                    _ => null
                };

                if (response == null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await context.Response.WriteAsJsonAsync(response);
            });

            await app.StartAsync();

            return app;
        }
    }
}
