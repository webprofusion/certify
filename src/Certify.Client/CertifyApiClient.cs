using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Models.Reporting;
using Certify.Providers;
using Certify.Models.Utils;
using Certify.Shared;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Polly;

namespace Certify.Client
{
    public class ServiceCommsException : Exception
    {
        public bool IsAccessDenied { get; set; } = false;

        /// <summary>
        /// The HTTP status the service responded with, if it responded
        /// </summary>
        public HttpStatusCode? StatusCode { get; set; }

        /// <summary>
        /// The service did not accept the caller's credentials, or the caller is not a service admin
        /// </summary>
        public bool IsAuthFailure => !IsAccessDenied && (StatusCode == HttpStatusCode.Unauthorized || StatusCode == HttpStatusCode.Forbidden);

        public ServiceCommsException()
        {
        }

        public ServiceCommsException(string message)
            : base(message)
        {
        }

        public ServiceCommsException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    public class HttpRetryMessageHandler : DelegatingHandler
    {
        public HttpRetryMessageHandler(HttpMessageHandler handler) : base(handler) { }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Policy
                .Handle<HttpRequestException>()
                .Or<TaskCanceledException>()
                // a refused request is not retried: it would be refused again, and resending it under windows auth gets a 400 instead
                .OrResult<HttpResponseMessage>(x => !x.IsSuccessStatusCode && x.StatusCode != HttpStatusCode.BadRequest && x.StatusCode != HttpStatusCode.InternalServerError
                    && x.StatusCode != HttpStatusCode.Unauthorized && x.StatusCode != HttpStatusCode.Forbidden && x.StatusCode != HttpStatusCode.Conflict)
                .WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(1))
                .ExecuteAsync(() =>
                    base.SendAsync(request, cancellationToken)
                );
    }

    public class AuthContext
    {
        public string UserId { get; set; }
        public string Token { get; set; }

        /// <summary>
        /// If set, the assigned role IDs this auth context is scoped to (from API token)
        /// </summary>
        public List<string> ScopedAssignedRoles { get; set; }
    }

    // This version of the client communicates with the Certify.Service instance on the local machine
    public partial class CertifyApiClient : ICertifyInternalApiClient
    {
        private HttpClient _client;
        private readonly string _baseUri = "";
        private readonly string _apiRoutePrefix = "/api/";
        internal Shared.ServerConnection _connectionConfig;
        internal Providers.IServiceConfigProvider _configProvider;

        internal string _authKey { get; set; } = "";
        internal string _accessToken { get; set; } = "";
        internal string _refreshToken { get; set; } = "";

        /// <summary>
        /// True when this client talks to the service over the local named pipe instead of TCP
        /// </summary>
        internal bool IsNamedPipeMode => _connectionConfig?.Mode == Shared.NamedPipeConnection.ConnectionMode;

        public CertifyApiClient(Providers.IServiceConfigProvider configProvider, Shared.ServerConnection connectionConfig = null)
        {
            _configProvider = configProvider;

            _connectionConfig = connectionConfig ?? new ServerConnection(configProvider.GetServiceConfig());

            if (IsNamedPipeMode)
            {
                // the pipe itself determines the endpoint, the host is only present so we can form
                // a valid absolute uri
                _baseUri = $"{Shared.NamedPipeConnection.RequestHost}{_apiRoutePrefix}";
            }
            else
            {
                _baseUri = $"{(_connectionConfig.UseHTTPS ? "https" : "http")}://{_connectionConfig.Host}:{_connectionConfig.Port}{_apiRoutePrefix}";
            }

            CreateHttpClient();

        }

        private void CreateHttpClient()
        {
            if (_client != null)
            {
                _client.Dispose();
                _client = null;
            }

            // named pipe mode has to be resolved before the auth modes below, the pipe carries the
            // caller identity itself so the http level auth settings do not apply to it
            if (IsNamedPipeMode)
            {
                if (!NamedPipeTransport.IsSupported)
                {
                    throw new PlatformNotSupportedException("This build cannot use a named pipe connection to the Certify service, use a direct (TCP) connection instead.");
                }

                // retry as per the TCP path, so a service restart does not immediately fail the call
                _client = new HttpClient(new HttpRetryMessageHandler(NamedPipeTransport.CreateHandler(Shared.NamedPipeConnection.GetPipeName())))
                {
                    BaseAddress = new Uri(Shared.NamedPipeConnection.RequestHost)
                };

                _client.DefaultRequestHeaders.Add("User-Agent", "Certify/App");
                _client.Timeout = new TimeSpan(0, 20, 0); // 20 min timeout on service api calls

                return;
            }

            var _httpClientHandler = new HttpClientHandler();

            if (_connectionConfig.UseHTTPS && _connectionConfig.AllowUntrusted)
            {
                // ignore all cert errors when validating URL response
#if NET9_0_OR_GREATER
                _httpClientHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
#else
                _httpClientHandler.ServerCertificateCustomValidationCallback =
                   (message, certificate, chain, sslPolicyErrors) => true;
#endif
            }

            if (_connectionConfig.Authentication == "default")
            {
                // use windows authentication
                _httpClientHandler.UseDefaultCredentials = true;

                _client = new HttpClient(new HttpRetryMessageHandler(_httpClientHandler));
            }
            else
            {
                //alternative auth (jwt)
                _client = new HttpClient(new HttpRetryMessageHandler(_httpClientHandler));

                if (!string.IsNullOrEmpty(_accessToken))
                {
                    SetClientAuthorizationBearerToken();
                }
            }

            _client.DefaultRequestHeaders.Add("User-Agent", "Certify/App");
            _client.Timeout = new TimeSpan(0, 20, 0); // 20 min timeout on service api calls
        }

        private void SetClientAuthorizationBearerToken()
        {
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        }

        public ServerConnection GetDefaultServerConnection()
        {
            var serviceCfg = _configProvider.GetServiceConfig();

            return new ServerConnection(serviceCfg);
        }

        public void SetConnectionAuthMode(string mode)
        {
            _connectionConfig.Authentication = mode;

            CreateHttpClient();
        }

        private void SetAuthContextForRequest(HttpRequestMessage request, AuthContext authContext)
        {
            if (authContext != null)
            {
                request.Headers.Add("X-Context-User-Id", authContext.UserId);
            }
        }

        private Uri FormatEndpointURI(string endpoint)
        {
            return new Uri($"{_baseUri.TrimEnd('/')}/{endpoint}");
        }

        private async Task<string> FetchAsync(string endpoint, AuthContext authContext)
        {
            try
            {
                var endpointURI = FormatEndpointURI(endpoint);

                using (var request = new HttpRequestMessage(HttpMethod.Get, endpointURI))
                {
                    SetAuthContextForRequest(request, authContext);

                    var response = await _client.SendAsync(request).ConfigureAwait(false);

                    if (response.IsSuccessStatusCode)
                    {
                        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        throw ServiceError(endpointURI.ToString(), response, error);
                    }
                }
            }
            catch (HttpRequestException exp)
            {
                throw new ServiceCommsException($"Failed to communicate with service: {_baseUri}{endpoint}: {exp} ");
            }
        }

        /// <summary>
        /// The service refused the request, e.g. a change only the management hub can make or a save while a certificate
        /// request is in progress, the message is shown to the user
        /// </summary>
        private static ServiceCommsException ChangeRefused(string endpoint, HttpResponseMessage response, string error)
            => new ServiceCommsException(string.IsNullOrWhiteSpace(error) ? $"API Access Denied: {endpoint}" : error) { IsAccessDenied = true, StatusCode = response.StatusCode };

        /// <summary>
        /// The service responded with an error status, the status is included as the response body is often empty (e.g. an auth failure)
        /// </summary>
        private static ServiceCommsException ServiceError(string endpoint, HttpResponseMessage response, string error)
            => new ServiceCommsException($"Service Error ({(int)response.StatusCode} {response.ReasonPhrase}): {endpoint}: {error}") { StatusCode = response.StatusCode };

        public class ServerErrorMsg
        {
            public string Message;
        }

        private async Task<HttpResponseMessage> PostAsync(string endpoint, object data, AuthContext authContext)
        {
            if (data != null)
            {
                var json = JsonConvert.SerializeObject(data);
                var content = new StringContent(json, System.Text.UnicodeEncoding.UTF8, "application/json");
                try
                {

                    using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri + endpoint)))
                    {
                        SetAuthContextForRequest(request, authContext);

                        request.Content = content;

                        var response = await _client.SendAsync(request).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            return response;
                        }
                        else
                        {
                            var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.Conflict)
                            {
                                throw ChangeRefused(endpoint, response, error);
                            }
                            else if (response.StatusCode == HttpStatusCode.InternalServerError && error.Contains("\"message\""))
                            {
                                var err = JsonConvert.DeserializeObject<ServerErrorMsg>(error);
                                throw ServiceError(endpoint, response, err.Message);
                            }
                            else
                            {
                                throw ServiceError(endpoint, response, error);
                            }
                        }
                    }
                }
                catch (HttpRequestException exp)
                {
                    throw new ServiceCommsException($"Failed to communicate with service: {_baseUri}{endpoint}: {exp}");
                }
            }
            else
            {
                var response = await _client.PostAsync(_baseUri + endpoint, new StringContent("")).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return response;
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    throw ServiceError(endpoint, response, error);
                }
            }
        }

        private async Task<HttpResponseMessage> DeleteAsync(string endpoint, AuthContext authContext)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(_baseUri + endpoint)))
            {
                SetAuthContextForRequest(request, authContext);

                var response = await _client.SendAsync(request).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return response;
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        throw ChangeRefused(endpoint, response, error);
                    }

                    throw ServiceError(endpoint, response, error);
                }
            }
        }

        private async Task<HttpResponseMessage> DeleteAsync(string endpoint, object data, AuthContext authContext)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(_baseUri + endpoint)))
            {
                SetAuthContextForRequest(request, authContext);

                if (data != null)
                {
                    var json = JsonConvert.SerializeObject(data);
                    request.Content = new StringContent(json, System.Text.UnicodeEncoding.UTF8, "application/json");
                }

                var response = await _client.SendAsync(request).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return response;
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    throw ServiceError(endpoint, response, error);
                }
            }
        }

        #region System

        public async Task<string> GetAppVersion(AuthContext authContext = null) => await FetchAsync("system/appversion", authContext);

        public async Task<UpdateCheck> CheckForUpdates(AuthContext authContext = null)
        {
            try
            {
                var result = await FetchAsync("system/updatecheck", authContext);
                return JsonConvert.DeserializeObject<UpdateCheck>(result);
            }
            catch (Exception)
            {
                //could not check for updates
                return null;
            }
        }

        public async Task<List<ActionResult>> PerformServiceDiagnostics(AuthContext authContext = null)
        {
            var result = await FetchAsync("system/diagnostics", authContext);
            return JsonConvert.DeserializeObject<List<ActionResult>>(result);
        }

        public async Task<ActionResult> JoinManagementHub(HubJoiningClientSecret joiningSecret, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/hub/join", joiningSecret, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> CheckManagementHubCredentials(HubJoiningClientSecret joiningSecret, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/hub/checkcreds", joiningSecret, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> CheckManagementHubConnectionStatus(AuthContext authContext = null)
        {
            var result = await FetchAsync($"system/hub/status", authContext);
            return JsonConvert.DeserializeObject<ActionResult>(result);
        }

        public async Task<List<ActionStep>> SetDefaultDataStore(string dataStoreId, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/datastores/setdefault/{dataStoreId}", null, authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(await result.Content.ReadAsStringAsync());
        }

        public async Task<List<ProviderDefinition>> GetDataStoreProviders(AuthContext authContext = null)
        {
            var result = await FetchAsync("system/datastores/providers", authContext);
            return JsonConvert.DeserializeObject<List<ProviderDefinition>>(result);
        }

        public async Task<List<DataStoreConnection>> GetDataStoreConnections(AuthContext authContext = null)
        {
            var result = await FetchAsync("system/datastores/", authContext);
            return JsonConvert.DeserializeObject<List<DataStoreConnection>>(result);
        }

        public async Task<List<ActionStep>> CopyDataStore(string sourceId, string targetId, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/datastores/copy/{sourceId}/{targetId}", null, authContext: authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(await result.Content.ReadAsStringAsync());
        }

        public async Task<List<ActionStep>> UpdateDataStoreConnection(DataStoreConnection dataStoreConnection, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/datastores/update", dataStoreConnection, authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(await result.Content.ReadAsStringAsync());
        }

        public async Task<List<ActionStep>> TestDataStoreConnection(DataStoreConnection dataStoreConnection, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/datastores/test", dataStoreConnection, authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(await result.Content.ReadAsStringAsync());
        }

        public async Task<DataStoreSchemaCheckResult> CheckDataStoreSchema(DataStoreConnection dataStoreConnection, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/datastores/schema/check", dataStoreConnection, authContext);
            return JsonConvert.DeserializeObject<DataStoreSchemaCheckResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<List<ActionStep>> ApplyDataStoreSchemaMigrations(DataStoreConnection dataStoreConnection, AuthContext authContext = null)
        {
            var result = await PostAsync($"system/datastores/schema/migrate", dataStoreConnection, authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(await result.Content.ReadAsStringAsync());
        }

        public async Task<DataStoreStatus> GetDataStoreStatus(AuthContext authContext = null)
        {
            var result = await FetchAsync("system/datastores/status", authContext);
            return JsonConvert.DeserializeObject<DataStoreStatus>(result);
        }

        public async Task<ActionResult> AttemptDataStoreReconnection(AuthContext authContext = null)
        {
            var result = await PostAsync("system/datastores/reconnect", null, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }
        #endregion System

        #region Server

        public async Task<bool> IsServerAvailable(StandardServerTypes serverType, AuthContext authContext = null)
        {
            var result = await FetchAsync($"server/isavailable/{serverType}", authContext);
            return bool.Parse(result);
        }

        public async Task<List<SiteInfo>> GetServerSiteList(StandardServerTypes serverType, string itemId = null, AuthContext authContext = null)
        {
            if (string.IsNullOrEmpty(itemId))
            {
                var result = await FetchAsync($"server/sitelist/{serverType}", authContext);
                return JsonConvert.DeserializeObject<List<SiteInfo>>(result);
            }
            else
            {
                var result = await FetchAsync($"server/sitelist/{serverType}/{itemId}", authContext);
                return JsonConvert.DeserializeObject<List<SiteInfo>>(result);
            }
        }

        public async Task<System.Version> GetServerVersion(StandardServerTypes serverType, AuthContext authContext = null)
        {
            var result = await FetchAsync($"server/version/{serverType}", authContext);

            var versionString = JsonConvert.DeserializeObject<string>(result, new Newtonsoft.Json.Converters.VersionConverter());
            var version = Version.Parse(versionString);
            return version;
        }

        public async Task<List<DomainOption>> GetServerSiteDomains(StandardServerTypes serverType, string serverSiteId, AuthContext authContext = null)
        {
            var result = await FetchAsync($"server/sitedomains/{serverType}/{serverSiteId}", authContext);
            return JsonConvert.DeserializeObject<List<DomainOption>>(result);
        }

        public async Task<List<ActionStep>> RunConfigurationDiagnostics(StandardServerTypes serverType, string serverSiteId, AuthContext authContext = null)
        {
            var results = await FetchAsync($"server/diagnostics/{serverType}/{serverSiteId}", authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(results);
        }

        #endregion Server

        #region Preferences

        public async Task<Preferences> GetPreferences(AuthContext authContext = null)
        {
            var result = await FetchAsync("preferences/", authContext);
            return JsonConvert.DeserializeObject<Preferences>(result);
        }

        public async Task<bool> SetPreferences(Preferences preferences, AuthContext authContext = null)
        {
            _ = await PostAsync("preferences/", preferences, authContext);
            return true;
        }

        #endregion Preferences

        #region Managed Certificates

        public async Task<List<ManagedCertificate>> GetManagedCertificates(ManagedCertificateFilter filter, AuthContext authContext = null)
        {
            var response = await PostAsync("managedcertificates/search/", filter, authContext);
            var serializer = new JsonSerializer();

            using (var sr = new StreamReader(await response.Content.ReadAsStreamAsync()))
            using (var reader = new JsonTextReader(sr))
            {
                var managedCertificateList = serializer.Deserialize<List<ManagedCertificate>>(reader);
                foreach (var s in managedCertificateList)
                {
                    s.IsChanged = false;
                }

                return managedCertificateList;
            }
        }

        /// <summary>
        /// Get search results, same as GetManagedCertificates but result has count of total results available as used when paging
        /// </summary>
        /// <param name="filter"></param>
        /// <returns></returns>
        public async Task<ManagedCertificateSearchResult> GetManagedCertificateSearchResult(ManagedCertificateFilter filter, AuthContext authContext = null)
        {
            var response = await PostAsync("managedcertificates/results/", filter, authContext).ConfigureAwait(false);
            var serializer = new JsonSerializer();

            using (var sr = new StreamReader(await response.Content.ReadAsStreamAsync().ConfigureAwait(false)))
            using (var reader = new JsonTextReader(sr))
            {
                var result = serializer.Deserialize<ManagedCertificateSearchResult>(reader);
                return result;
            }
        }

        public async Task<StatusSummary> GetManagedCertificateSummary(ManagedCertificateFilter filter, AuthContext authContext = null)
        {
            var response = await PostAsync("managedcertificates/summary/", filter, authContext);
            var serializer = new JsonSerializer();

            using (var sr = new StreamReader(await response.Content.ReadAsStreamAsync()))
            using (var reader = new JsonTextReader(sr))
            {
                var result = serializer.Deserialize<StatusSummary>(reader);
                return result;
            }
        }

        public async Task<ManagedCertificate> GetManagedCertificate(string managedItemId, AuthContext authContext = null)
        {
            var result = await FetchAsync($"managedcertificates/{managedItemId}", authContext);
            var site = JsonConvert.DeserializeObject<ManagedCertificate>(result);
            if (site != null)
            {
                site.IsChanged = false;
            }

            return site;
        }

        public async Task<ManagedCertificate> UpdateManagedCertificate(ManagedCertificate site, AuthContext authContext = null)
        {
            var response = await PostAsync("managedcertificates/update", site, authContext);
            var json = await response.Content.ReadAsStringAsync();
            return JsonConvert.DeserializeObject<ManagedCertificate>(json);
        }

        public async Task<bool> DeleteManagedCertificate(string managedItemId, AuthContext authContext = null)
        {
            var response = await DeleteAsync($"managedcertificates/delete/{managedItemId}", authContext);
            return JsonConvert.DeserializeObject<bool>(await response.Content.ReadAsStringAsync());
        }

        public async Task<Certify.Models.Config.ActionResult> QueueAllStatusReports(AuthContext authContext = null)
        {
            var response = await PostAsync("managedcertificates/statusreports/queueall", null, authContext);
            return JsonConvert.DeserializeObject<Certify.Models.Config.ActionResult>(await response.Content.ReadAsStringAsync());
        }

        public async Task<ManagedCertificate> ResetManagedCertificateStatus(string managedItemId, AuthContext authContext = null)
        {
            var result = await FetchAsync($"managedcertificates/reset/{managedItemId}", authContext);
            return JsonConvert.DeserializeObject<ManagedCertificate>(result);
        }

        public async Task<StatusMessage> RevokeManageSiteCertificate(string managedItemId, AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/revoke/{managedItemId}", authContext);
            return JsonConvert.DeserializeObject<StatusMessage>(response);
        }

        public async Task<List<CertificateRequestResult>> BeginAutoRenewal(RenewalSettings settings, AuthContext authContext)
        {
            var response = await PostAsync("managedcertificates/autorenew", settings, authContext);
            var serializer = new JsonSerializer();
            using (var sr = new StreamReader(await response.Content.ReadAsStreamAsync()))
            using (var reader = new JsonTextReader(sr))
            {
                var results = serializer.Deserialize<List<CertificateRequestResult>>(reader);
                return results;
            }
        }

        public async Task<CertificateRequestResult> BeginCertificateRequest(string managedItemId, bool resumePaused, bool isInteractive, AuthContext authContext = null)
        {
            try
            {
                var response = await FetchAsync($"managedcertificates/renewcert/{managedItemId}/{resumePaused}/{isInteractive}", authContext);
                return JsonConvert.DeserializeObject<CertificateRequestResult>(response);
            }
            catch (Exception exp)
            {
                return new CertificateRequestResult
                {
                    IsSuccess = false,
                    Message = exp.Message.ToString(),
                    Result = exp
                };
            }
        }

        public async Task<List<StatusMessage>> TestChallengeConfiguration(ManagedCertificate site, AuthContext authContext = null)
        {
            var response = await PostAsync($"managedcertificates/testconfig", site, authContext);
            return JsonConvert.DeserializeObject<List<StatusMessage>>(await response.Content.ReadAsStringAsync());
        }
        public async Task<List<StatusMessage>> PerformChallengeCleanup(ManagedCertificate site, AuthContext authContext = null)
        {
            var response = await PostAsync($"managedcertificates/challengecleanup", site, authContext);
            return JsonConvert.DeserializeObject<List<StatusMessage>>(await response.Content.ReadAsStringAsync());
        }
        public async Task<DnsZoneQueryResult> GetDnsProviderZones(string providerTypeId, string credentialId, AuthContext authContext = null)
        {
            var json = await FetchAsync($"managedcertificates/dnszones/{providerTypeId}/{credentialId}", authContext);
            return JsonConvert.DeserializeObject<DnsZoneQueryResult>(json);
        }

        public async Task<Models.Config.Migration.ExternalMigrationPlan> PreviewExternalItemMigration(string externalItemId, Models.Config.Migration.ExternalMigrationRequest request, AuthContext authContext = null)
        {
            var response = await PostAsync($"managedcertificates/migration/preview/{Uri.EscapeDataString(externalItemId)}", request ?? new Models.Config.Migration.ExternalMigrationRequest(), authContext);
            return JsonConvert.DeserializeObject<Models.Config.Migration.ExternalMigrationPlan>(await response.Content.ReadAsStringAsync());
        }

        public async Task<Models.Config.Migration.ExternalMigrationResult> PerformExternalItemImport(string externalItemId, Models.Config.Migration.ExternalMigrationRequest request, AuthContext authContext = null)
        {
            var response = await PostAsync($"managedcertificates/migration/import/{Uri.EscapeDataString(externalItemId)}", request, authContext);
            return JsonConvert.DeserializeObject<Models.Config.Migration.ExternalMigrationResult>(await response.Content.ReadAsStringAsync());
        }

        public Task<Models.Config.Migration.ExternalMigrationResult> TestExternalItemMigration(string managedItemId, AuthContext authContext = null)
            => PostMigrationStage("test", managedItemId, null, authContext);

        public Task<Models.Config.Migration.ExternalMigrationResult> CutOverExternalItemMigration(string managedItemId, AuthContext authContext = null)
            => PostMigrationStage("cutover", managedItemId, null, authContext);

        public Task<Models.Config.Migration.ExternalMigrationResult> RollbackExternalItemMigration(string managedItemId, AuthContext authContext = null)
            => PostMigrationStage("rollback", managedItemId, null, authContext);

        public Task<Models.Config.Migration.ExternalMigrationResult> RemoveExternalItemSource(string managedItemId, Models.Config.Migration.ExternalMigrationActionRequest request, AuthContext authContext = null)
            => PostMigrationStage("removesource", managedItemId, request ?? new Models.Config.Migration.ExternalMigrationActionRequest(), authContext);

        private async Task<Models.Config.Migration.ExternalMigrationResult> PostMigrationStage(string stage, string managedItemId, object body, AuthContext authContext)
        {
            var response = await PostAsync($"managedcertificates/migration/{stage}/{Uri.EscapeDataString(managedItemId)}", body ?? new { }, authContext);
            return JsonConvert.DeserializeObject<Models.Config.Migration.ExternalMigrationResult>(await response.Content.ReadAsStringAsync());
        }

        public async Task<List<ActionStep>> PreviewActions(ManagedCertificate site, AuthContext authContext = null)
        {
            var response = await PostAsync($"managedcertificates/preview", site, authContext);
            return JsonConvert.DeserializeObject<List<ActionStep>>(await response.Content.ReadAsStringAsync());
        }

        public async Task<List<CertificateRequestResult>> RedeployManagedCertificates(bool isPreviewOnly, bool includeDeploymentTasks, AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/redeploy/{isPreviewOnly}/{includeDeploymentTasks}", authContext);
            return JsonConvert.DeserializeObject<List<CertificateRequestResult>>(response);
        }

        public async Task<CertificateRequestResult> ReapplyCertificateBindings(string managedItemId, bool isPreviewOnly, bool includeDeploymentTasks, AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/reapply/{managedItemId}/{isPreviewOnly}/{includeDeploymentTasks}", authContext);
            return JsonConvert.DeserializeObject<CertificateRequestResult>(response);
        }

        public async Task<CertificateRequestResult> RefetchCertificate(string managedItemId, AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/fetch/{managedItemId}/{false}", authContext);
            return JsonConvert.DeserializeObject<CertificateRequestResult>(response);
        }

        public async Task<List<ChallengeProviderDefinition>> GetChallengeAPIList(AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/challengeapis/", authContext);
            return JsonConvert.DeserializeObject<List<ChallengeProviderDefinition>>(response);
        }

        public async Task<List<SimpleAuthorizationChallengeItem>> GetCurrentChallenges(string type, string key, AuthContext authContext = null)
        {
            var result = await FetchAsync($"managedcertificates/currentchallenges/{type}/{key}", authContext);
            return JsonConvert.DeserializeObject<List<SimpleAuthorizationChallengeItem>>(result);
        }

        public async Task<List<DeploymentProviderDefinition>> GetDeploymentProviderList(AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/deploymentproviders/", authContext);
            return JsonConvert.DeserializeObject<List<DeploymentProviderDefinition>>(response);
        }

        public async Task<DeploymentProviderDefinition> GetDeploymentProviderDefinition(string id, Config.DeploymentTaskConfig config, AuthContext authContext)
        {
            var response = await PostAsync($"managedcertificates/deploymentprovider/{id}", config, authContext);
            return JsonConvert.DeserializeObject<DeploymentProviderDefinition>(await response.Content.ReadAsStringAsync());
        }

        public async Task<List<ActionStep>> PerformDeployment(string managedCertificateId, string taskId, bool isPreviewOnly, bool forceTaskExecute, AuthContext authContext)
        {
            if (!forceTaskExecute)
            {
                if (string.IsNullOrEmpty(taskId))
                {
                    var response = await FetchAsync($"managedcertificates/performdeployment/{isPreviewOnly}/{managedCertificateId}", authContext);
                    return JsonConvert.DeserializeObject<List<ActionStep>>(response);
                }
                else
                {
                    var response = await FetchAsync($"managedcertificates/performdeployment/{isPreviewOnly}/{managedCertificateId}/{taskId}", authContext);
                    return JsonConvert.DeserializeObject<List<ActionStep>>(response);
                }
            }
            else
            {
                if (string.IsNullOrEmpty(taskId))
                {
                    var response = await FetchAsync($"managedcertificates/performforceddeployment/{isPreviewOnly}/{managedCertificateId}", authContext);
                    return JsonConvert.DeserializeObject<List<ActionStep>>(response);
                }
                else
                {
                    var response = await FetchAsync($"managedcertificates/performforceddeployment/{isPreviewOnly}/{managedCertificateId}/{taskId}", authContext);
                    return JsonConvert.DeserializeObject<List<ActionStep>>(response);
                }
            }
        }

        public async Task<List<ActionResult>> ValidateDeploymentTask(DeploymentTaskValidationInfo info, AuthContext authContext = null)
        {
            var result = await PostAsync($"managedcertificates/validatedeploymenttask", info, authContext);
            return JsonConvert.DeserializeObject<List<ActionResult>>(await result.Content.ReadAsStringAsync());
        }

        public async Task<LogItem[]> GetItemLog(string id, int limit, AuthContext authContext = null)
        {
            var response = await FetchAsync($"managedcertificates/log/{id}/{limit}", authContext);
            return JsonConvert.DeserializeObject<LogItem[]>(response);
        }

        public async Task<List<ActionResult>> PerformManagedCertMaintenance(string id = null, AuthContext authContext = null)
        {
            var result = await FetchAsync($"managedcertificates/maintenance/{id}", authContext);
            return JsonConvert.DeserializeObject<List<ActionResult>>(result);
        }

        #endregion Managed Certificates

        #region Accounts

        public async Task<List<CertificateAuthority>> GetCertificateAuthorities(AuthContext authContext = null)
        {
            var result = await FetchAsync("accounts/authorities", authContext);
            return JsonConvert.DeserializeObject<List<CertificateAuthority>>(result);
        }

        public async Task<ActionResult> UpdateCertificateAuthority(CertificateAuthority ca, AuthContext authContext = null)
        {
            var result = await PostAsync("accounts/authorities", ca, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> DeleteCertificateAuthority(string id, AuthContext authContext = null)
        {
            var result = await DeleteAsync("accounts/authorities/" + id, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<List<AccountDetails>> GetAccounts(AuthContext authContext = null)
        {
            var result = await FetchAsync("accounts", authContext);
            return JsonConvert.DeserializeObject<List<AccountDetails>>(result);
        }

        public async Task<List<Models.Shared.Validation.DnsPersistDirectoryInfo>> GetDnsPersistDirectoryInfo(AuthContext authContext = null)
        {
            var result = await FetchAsync("accounts/dnspersist", authContext);
            return JsonConvert.DeserializeObject<List<Models.Shared.Validation.DnsPersistDirectoryInfo>>(result);
        }

        public async Task<ActionResult> AddAccount(ContactRegistration contact, AuthContext authContext = null)
        {
            var result = await PostAsync("accounts", contact, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> UpdateAccountContact(ContactRegistration contact, AuthContext authContext = null)
        {
            var result = await PostAsync($"accounts/update/{contact.StorageKey}", contact, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> RemoveAccount(string storageKey, bool deactivate, AuthContext authContext = null)
        {
            var result = await DeleteAsync($"accounts/remove/{storageKey}/{deactivate}", authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> ChangeAccountKey(string storageKey, string newKeyPEM = null, string newKeyType = null, AuthContext authContext = null)
        {
            var result = await PostAsync($"accounts/changekey/{storageKey}", new { newKeyPem = newKeyPEM, newKeyType = newKeyType }, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        #endregion

        #region Credentials

        public async Task<List<StoredCredential>> GetCredentials(AuthContext authContext = null)
        {
            var result = await FetchAsync("credentials", authContext);
            return JsonConvert.DeserializeObject<List<StoredCredential>>(result);
        }

        public async Task<StoredCredential> UpdateCredentials(StoredCredential credential, AuthContext authContext = null)
        {
            var result = await PostAsync("credentials", credential, authContext);
            return JsonConvert.DeserializeObject<StoredCredential>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> DeleteCredential(string credentialKey, AuthContext authContext = null)
        {
            var result = await DeleteAsync($"credentials/{credentialKey}", authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        public async Task<ActionResult> TestCredentials(string credentialKey, AuthContext authContext = null)
        {
            var result = await PostAsync($"credentials/{credentialKey}/test", new { }, authContext);
            return JsonConvert.DeserializeObject<ActionResult>(await result.Content.ReadAsStringAsync());
        }

        #endregion

        #region Auth
        public async Task<string> GetAuthKeyWindows(AuthContext authContext)
        {
            var result = await FetchAsync("auth/windows", authContext);
            return JsonConvert.DeserializeObject<string>(result);
        }

        public async Task<string> GetAccessToken(string key, AuthContext authContext)
        {
            var result = await PostAsync("auth/token", new { Key = key }, authContext);
            _accessToken = JsonConvert.DeserializeObject<string>(await result.Content.ReadAsStringAsync());

            if (!string.IsNullOrEmpty(_accessToken))
            {
                SetClientAuthorizationBearerToken();
            }

            return _accessToken;
        }

        public async Task<string> GetAccessToken(string username, string password, AuthContext authContext = null)
        {
            var result = await PostAsync("auth/token", new { Username = username, Password = password }, authContext);
            _accessToken = JsonConvert.DeserializeObject<string>(await result.Content.ReadAsStringAsync());

            if (!string.IsNullOrEmpty(_accessToken))
            {
                SetClientAuthorizationBearerToken();
            }

            return _accessToken;
        }

        public async Task<string> RefreshAccessToken(AuthContext authContext)
        {
            var result = await PostAsync("auth/refresh", new { Token = _accessToken }, authContext);
            _accessToken = JsonConvert.DeserializeObject<string>(await result.Content.ReadAsStringAsync());

            if (!string.IsNullOrEmpty(_accessToken))
            {
                SetClientAuthorizationBearerToken();
            }

            return _refreshToken;
        }

        public async Task<List<SecurityPrincipal>> GetAccessSecurityPrincipals(AuthContext authContext)
        {
            var result = await FetchAsync("access/securityprincipals", authContext);
            return JsonToObject<List<SecurityPrincipal>>(result);
        }

        public async Task<Certify.Models.Config.ActionResult<AccessTokenAuthorizationContext>> CheckApiTokenHasAccess(AccessToken token, AccessCheck check, AuthContext authContext = null)
        {
            var result = await PostAsync("access/apitoken/check", new AccessTokenCheck { Check = check, Token = token }, authContext);
            return ToAccessTokenResult(await result.Content.ReadAsStringAsync());
        }

        public async Task<Certify.Models.Config.ActionResult<AccessTokenAuthorizationContext>> ResolveApiToken(AccessToken token, AuthContext authContext = null)
        {
            var result = await PostAsync("access/apitoken/resolve", token, authContext);
            return ToAccessTokenResult(await result.Content.ReadAsStringAsync());
        }

        /// <summary>
        /// Read a token resolution response into a typed result.
        ///
        /// The response carries the resolved principal in the untyped ActionResult.Result, so it arrives here as a
        /// JObject. This is the only place that is true - an in-process backend returns the principal already typed -
        /// so the conversion belongs here rather than in each caller, which is where it used to live.
        /// </summary>
        private static Certify.Models.Config.ActionResult<AccessTokenAuthorizationContext> ToAccessTokenResult(string json)
        {
            var result = JsonConvert.DeserializeObject<ActionResult>(json);

            if (result == null)
            {
                return new Certify.Models.Config.ActionResult<AccessTokenAuthorizationContext>("No response from access token resolution.", false);
            }

            return new Certify.Models.Config.ActionResult<AccessTokenAuthorizationContext>(result.Message, result.IsSuccess)
            {
                IsWarning = result.IsWarning,
                Result = (result.Result as JObject)?.ToObject<AccessTokenAuthorizationContext>()
            };
        }

        public async Task<HubInfo> GetHubInfo(AuthContext authContext = null)
        {
            var result = await FetchAsync("system/hub/info", authContext);
            return JsonToObject<HubInfo>(result);
        }

        public async Task<OidcProviderConfig> GetOidcProviderWithSecret(string id, AuthContext authContext = null)
        {
            var result = await FetchAsync($"oidcprovider/{id}/withsecret", authContext);
            return JsonToObject<OidcProviderConfig>(result);
        }

        public async Task<List<Models.Hub.ManagedCertificateSummary>> GetHubSubscribableManagedCertificates(AuthContext authContext = null)
        {
            var result = await FetchAsync("system/hub/subscribable", authContext);
            return JsonToObject<List<Models.Hub.ManagedCertificateSummary>>(result) ?? new();
        }

        #endregion

        private T JsonToObject<T>(string json)
        {
            return JsonConvert.DeserializeObject<T>(json);
        }
    }
}
