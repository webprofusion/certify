using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models.Hub;

namespace Certify.Management
{
    public partial class CertifyManager
    {
        private sealed class HubApiRequestContext
        {
            public required string ClientId { get; init; }
            public required string Secret { get; init; }
            public string? HubAssignedInstanceId { get; init; }
            public string? InstanceVersion { get; init; }
            public string? RequestAuthSecret { get; init; }
            public string? IfNoneMatch { get; init; }
            public string? TraceInstanceName { get; init; }
        }

        private static HttpClientHandler CreateHubApiMessageHandler()
        {
            var handler = new HttpClientHandler();

            if (!Models.Hub.HubCertificateTrust.IsTrustedCertificateRequired)
            {
                // leaving the callback unset applies the platform's normal validation, so accepting the hub's
                // certificate without it has to be done explicitly
                handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            }

            return handler;
        }

        private Certify.Server.Hub.Api.Client GetHubApiClient(string hubApiBase)
        {
            var normalizedBaseUrl = hubApiBase.TrimEnd('/') + "/";

            if (_hubApiHttpClient == null || _hubApiClient == null)
            {
                // a supplied handler is owned by whoever supplied it, so it is not disposed along with the client
                _hubApiHttpClient = _hubApiMessageHandler != null
                    ? new HttpClient(_hubApiMessageHandler, disposeHandler: false)
                    : new HttpClient(CreateHubApiMessageHandler());
                _hubApiClient = new Certify.Server.Hub.Api.Client(_hubApiHttpClient)
                {
                    BaseUrl = normalizedBaseUrl
                };
            }
            else if (!string.Equals(_hubApiClient.BaseUrl, normalizedBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                _hubApiClient.BaseUrl = normalizedBaseUrl;
            }

            return _hubApiClient;
        }

        private async Task<T> UseHubApiClient<T>(string hubApiBase, HubApiRequestContext requestContext, Func<Certify.Server.Hub.Api.Client, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        {
            // we lock the client so that each request can optionally use different credentials.

            await _hubApiClientLock.WaitAsync(cancellationToken);

            try
            {
                var client = GetHubApiClient(hubApiBase);

                _hubApiHttpClient!.DefaultRequestHeaders.Remove("X-Client-ID");
                _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Client-Secret");
                _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Certify-HubAssignedId");
                _hubApiHttpClient.DefaultRequestHeaders.Remove(Models.Hub.ManagedInstanceRequestAuth.InstanceVersionHeaderName);
                _hubApiHttpClient.DefaultRequestHeaders.Remove("If-None-Match");
                _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Certify-Trace-InstanceName");

                _hubApiHttpClient.DefaultRequestHeaders.Add("X-Client-ID", requestContext.ClientId);
                _hubApiHttpClient.DefaultRequestHeaders.Add("X-Client-Secret", requestContext.Secret);

                client.ManagedInstanceRequestAuthInstanceId = requestContext.HubAssignedInstanceId;
                client.ManagedInstanceRequestAuthSecret = requestContext.RequestAuthSecret;

                if (!string.IsNullOrWhiteSpace(requestContext.HubAssignedInstanceId))
                {
                    _hubApiHttpClient.DefaultRequestHeaders.Add("X-Certify-HubAssignedId", requestContext.HubAssignedInstanceId);
                }

                if (!string.IsNullOrWhiteSpace(requestContext.InstanceVersion))
                {
                    _hubApiHttpClient.DefaultRequestHeaders.TryAddWithoutValidation(Models.Hub.ManagedInstanceRequestAuth.InstanceVersionHeaderName, requestContext.InstanceVersion);
                }

                if (!string.IsNullOrWhiteSpace(requestContext.IfNoneMatch))
                {
                    _hubApiHttpClient.DefaultRequestHeaders.TryAddWithoutValidation("If-None-Match", requestContext.IfNoneMatch);
                }

                if (!string.IsNullOrWhiteSpace(requestContext.TraceInstanceName))
                {
                    _hubApiHttpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-Certify-Trace-InstanceName", requestContext.TraceInstanceName);
                }

                return await action(client, cancellationToken);
            }
            finally
            {
                if (_hubApiClient != null)
                {
                    _hubApiClient.ManagedInstanceRequestAuthInstanceId = null;
                    _hubApiClient.ManagedInstanceRequestAuthSecret = null;
                }

                if (_hubApiHttpClient != null)
                {
                    _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Client-ID");
                    _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Client-Secret");
                    _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Certify-HubAssignedId");
                    _hubApiHttpClient.DefaultRequestHeaders.Remove(Models.Hub.ManagedInstanceRequestAuth.InstanceVersionHeaderName);
                    _hubApiHttpClient.DefaultRequestHeaders.Remove("If-None-Match");
                    _hubApiHttpClient.DefaultRequestHeaders.Remove("X-Certify-Trace-InstanceName");
                }

                _hubApiClientLock.Release();
            }
        }

        private async Task<byte[]> ReadHubApiFileResponse(Certify.Server.Hub.Api.FileResponse response, CancellationToken cancellationToken)
        {
            await using var stream = response.Stream;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            return ms.ToArray();
        }

        private static string? GetHubApiHeaderValue(Certify.Server.Hub.Api.FileResponse response, string headerName)
        {
            if (response.Headers.TryGetValue(headerName, out var values))
            {
                return values?.FirstOrDefault()?.Replace("\"", string.Empty);
            }

            return null;
        }

        /// <summary>
        /// Hub API client for the Hub's own integrated instance, which has no joining credentials to call the Hub API with:
        /// temporary downloads are prepared and revoked in-process. The base URL is only used to build the download URL.
        /// </summary>
        private sealed class DirectManagementHubApiClient : Certify.Server.Hub.Api.Client
        {
            private readonly IDirectHubApiProvider _provider;

            public DirectManagementHubApiClient(HttpClient httpClient, IDirectHubApiProvider provider, string baseUrl)
                : base(httpClient)
            {
                _provider = provider;
                BaseUrl = baseUrl.TrimEnd('/') + "/";
            }

            public override async Task<TempCertificateDownloadResponse> PrepareTempDownloadAsync(
                string instanceId,
                string managedCertId,
                TempCertificateDownloadRequest body,
                CancellationToken cancellationToken)
            {
                var result = await _provider.PrepareTempDownloadAsync(
                    BaseUrl,
                    instanceId,
                    managedCertId,
                    body ?? new TempCertificateDownloadRequest(),
                    cancellationToken);

                if (result?.IsSuccess == true && result.Result != null)
                {
                    return result.Result;
                }

                var message = result?.Message ?? "Failed to prepare temporary certificate download on Management Hub.";
                throw new Certify.Server.Hub.Api.ApiException(
                    message,
                    (int)HttpStatusCode.BadRequest,
                    message,
                    new Dictionary<string, IEnumerable<string>>(),
                    null);
            }

            public override Task RevokeTempDownloadAsync(string token, CancellationToken cancellationToken)
            {
                _provider.TryRevokeTempDownload(token);
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Creates a Management Hub API client configured with this instance's resolved Management Hub URL
        /// and Managed Instance identity credentials (or in-process Hub provider when running on the Hub itself),
        /// for use by deployment tasks that need to call the Hub API.
        /// Returns null when the Hub URL (or joining credentials, for a joined instance) is not configured.
        /// </summary>
        private async Task<Certify.Server.Hub.Api.Client?> CreateManagedInstanceHubApiClientAsync()
        {
            var hubApiBase = ResolveManagementHubUri().Api?.Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(hubApiBase))
            {
                return null;
            }

            if (_isDirectMgmtHubBackend)
            {
                return _directHubApiProvider == null
                    ? null
                    : new DirectManagementHubApiClient(new HttpClient(CreateHubApiMessageHandler()), _directHubApiProvider, hubApiBase);
            }

            var secret = await GetHubClientSecret(null);
            if (secret == null || string.IsNullOrWhiteSpace(secret.ClientId) || string.IsNullOrWhiteSpace(secret.Secret))
            {
                return null;
            }

            var requestContext = await CreateManagementHubRequestContext(
                hubApiBase,
                secret,
                useHubJoiningCredentials: true,
                ifNoneMatch: null);

            var httpClient = _hubApiMessageHandler != null
                ? new HttpClient(_hubApiMessageHandler, disposeHandler: false)
                : new HttpClient(CreateHubApiMessageHandler());

            httpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-Client-ID", requestContext.ClientId);
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-Client-Secret", requestContext.Secret);

            if (!string.IsNullOrWhiteSpace(requestContext.HubAssignedInstanceId))
            {
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation(Models.Hub.ManagedInstanceRequestAuth.HubAssignedIdHeaderName, requestContext.HubAssignedInstanceId);
            }

            if (!string.IsNullOrWhiteSpace(requestContext.InstanceVersion))
            {
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation(Models.Hub.ManagedInstanceRequestAuth.InstanceVersionHeaderName, requestContext.InstanceVersion);
            }

            return new Certify.Server.Hub.Api.Client(httpClient)
            {
                BaseUrl = hubApiBase + "/",
                ManagedInstanceRequestAuthInstanceId = requestContext.HubAssignedInstanceId,
                ManagedInstanceRequestAuthSecret = requestContext.RequestAuthSecret
            };
        }
    }
}
