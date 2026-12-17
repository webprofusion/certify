using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Certify.Management;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Providers.DeploymentTasks;
using Certify.Server.Hub.Api.Services;
using Certify.Shared;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Core.Unit.Tests
{
    [TestClass]
    public class DirectHubApiClientTests
    {
        private sealed class FakeDirectHubApiProvider : IDirectHubApiProvider
        {
            public List<(string BaseUrl, string InstanceId, string ManagedCertId, TempCertificateDownloadRequest Request)> PreparedCalls { get; } = [];
            public List<string> RevokedTokens { get; } = [];

            public Task<ActionResult<TempCertificateDownloadResponse>> PrepareTempDownloadAsync(
                string baseUrl,
                string instanceId,
                string managedCertId,
                TempCertificateDownloadRequest request,
                CancellationToken cancellationToken = default)
            {
                PreparedCalls.Add((baseUrl, instanceId, managedCertId, request));
                var token = "direct-token-1";
                var relativeUrl = $"/api/v1/certificate/temp/{token}.pfx";

                return Task.FromResult(new ActionResult<TempCertificateDownloadResponse>
                {
                    IsSuccess = true,
                    Result = new TempCertificateDownloadResponse
                    {
                        Token = token,
                        RelativeUrl = relativeUrl,
                        DownloadUrl = $"{baseUrl.TrimEnd('/')}{relativeUrl}",
                        Passphrase = "direct-passphrase",
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
                        MaxDownloads = request.MaxDownloads
                    }
                });
            }

            public bool TryRevokeTempDownload(string token)
            {
                RevokedTokens.Add(token);
                return true;
            }
        }

        private static void SetPrivateField(CertifyManager manager, string fieldName, object value)
        {
            var field = typeof(CertifyManager).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{fieldName} should exist on CertifyManager");
            field.SetValue(manager, value);
        }

        private static async Task<DeploymentContext> GetDeploymentContextAsync(CertifyManager manager)
        {
            var method = typeof(CertifyManager).GetMethod("GetDeploymentContextAsync", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(method, "GetDeploymentContextAsync should exist on CertifyManager");
            var task = (Task<DeploymentContext>)method.Invoke(manager, null)!;
            return await task;
        }

        [TestMethod]
        public async Task DirectHubDeploymentContextUsesInProcessTempDownload()
        {
            var provider = new FakeDirectHubApiProvider();

            using var manager = new CertifyManager();
            manager.EnableManagementHubBackend(isDirectHubBackend: true);
            manager.SetDirectHubApiProvider(provider);
            SetPrivateField(manager, "_serverConfig", new ServiceConfig
            {
                HubAssignedInstanceId = "hub-primary-1",
                ManagementServerHubAPI = "https://hub.example.com:8443"
            });

            var context = await GetDeploymentContextAsync(manager);

            Assert.IsTrue(context.IsManagementHubAvailable);
            Assert.IsTrue(context.IsManagementHub);
            Assert.AreEqual("hub-primary-1", context.HubAssignedInstanceId);

            var hubClient = context.ManagementHubApiClient as Certify.Server.Hub.Api.Client;
            Assert.IsNotNull(hubClient);
            Assert.AreEqual("https://hub.example.com:8443/", hubClient.BaseUrl);

            // Temp download preparation and revocation run in-process via IDirectHubApiProvider
            var prepared = await hubClient.PrepareTempDownloadAsync(
                "hub-primary-1",
                "cert-123",
                new TempCertificateDownloadRequest { Format = "pfx", GeneratePassphrase = true, MaxDownloads = 1 },
                CancellationToken.None);

            Assert.AreEqual("https://hub.example.com:8443/api/v1/certificate/temp/direct-token-1.pfx", prepared.DownloadUrl);
            Assert.AreEqual(1, provider.PreparedCalls.Count);

            await hubClient.RevokeTempDownloadAsync(prepared.Token, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "direct-token-1" }, provider.RevokedTokens);
        }

        [TestMethod]
        public async Task DirectHubDeploymentContextLeavesClientNullWhenHubApiUrlIsNotConfigured()
        {
            using var manager = new CertifyManager();
            manager.EnableManagementHubBackend(isDirectHubBackend: true);
            manager.SetDirectHubApiProvider(new FakeDirectHubApiProvider());
            SetPrivateField(manager, "_serverConfig", new ServiceConfig
            {
                HubAssignedInstanceId = "hub-primary-1",
                ManagementServerHubAPI = ""
            });

            var context = await GetDeploymentContextAsync(manager);

            Assert.IsTrue(context.IsManagementHubAvailable);
            Assert.IsTrue(context.IsManagementHub);
            Assert.IsNull(context.ManagementHubApiClient);
        }

        [TestMethod]
        public void PrepareStagedDownloadBuildsDownloadUrlFromBaseUrl()
        {
            var store = new TempCertificateDownloadStore();
            var outcome = store.PrepareStagedDownload(
                new byte[] { 1, 2, 3 },
                "hub-1",
                "cert-1",
                "hub-1",
                new TempCertificateDownloadRequest { Format = "pem_fullchain", TtlSeconds = 60, MaxDownloads = 1 },
                "https://hub.example.com:8443/");

            Assert.IsTrue(outcome.IsSuccess);
            Assert.IsNotNull(outcome.Response);
            StringAssert.StartsWith(outcome.Response.DownloadUrl, "https://hub.example.com:8443/api/v1/certificate/temp/");
            StringAssert.EndsWith(outcome.Response.DownloadUrl, ".pem");
            Assert.IsTrue(store.TryConsume(outcome.Response.Token, out _));
        }
    }
}
