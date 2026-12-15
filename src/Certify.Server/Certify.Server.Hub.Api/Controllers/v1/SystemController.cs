using System.Net;
using System.Security.Claims;
using System.Text;
using Certify.Client;
using Certify.Models.Hub;
using Certify.Models.Reporting;
using Certify.Server.Hub.Api.Middleware;
using Certify.Server.Hub.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Certify.Server.Hub.Api.Controllers
{
    /// <summary>
    /// Provides general system level information (version etc)
    /// </summary>
    [ApiController]
    [Route("internal/v1/[controller]")]
    public partial class SystemController : ApiControllerBase
    {

        private readonly ILogger<SystemController> _logger;

        private readonly ICertifyInternalApiClient _client;

        private ManagementAPI _mgmtAPI;

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="logger"></param>
        /// <param name="client"></param>
        /// <param name="mgmtApi"></param>
        public SystemController(ILogger<SystemController> logger, ICertifyInternalApiClient client, ManagementAPI mgmtApi)
        {
            _logger = logger;
            _client = client;
            _mgmtAPI = mgmtApi;

        }

        /// <summary>
        /// Get the server software version
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("/api/v1/system/version")]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(VersionInfo))]
        public async Task<IActionResult> GetSystemVersion()
        {
            var versionInfo = await _client.GetAppVersion();
            var result = new VersionInfo { Version = versionInfo, Product = "Certify Management Hub" };
            return new OkObjectResult(result);
        }

        /// <summary>
        /// Check API is configured, responding and can connect to background service
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("/api/v1/system/health")]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(HubHealth))]
        public async Task<IActionResult> GetHealth()
        {
            var serviceAvailable = false;
            var isDataStoreAvailable = false;
            var versionInfo = "Not available. Cannot connect to core service.";
            var detail = string.Empty;

            try
            {
                versionInfo = await _client.GetAppVersion();
                serviceAvailable = true;
            }
            catch { }

            if (serviceAvailable)
            {
                try
                {
                    var dataStoreStatus = await _client.GetDataStoreStatus();
                    isDataStoreAvailable = !dataStoreStatus.IsDegradedMode;

                    if (dataStoreStatus.IsDegradedMode)
                    {
                        detail = dataStoreStatus.LastErrorMessage ?? "Data store is unavailable.";
                    }
                }
                catch { }
            }

            var status = serviceAvailable && isDataStoreAvailable ? "OK" : "Degraded";

#if DEBUG
            var health = new HubHealth { Status = status, Detail = detail, Version = versionInfo, ServiceAvailable = serviceAvailable, IsDataStoreAvailable = isDataStoreAvailable, env = Environment.GetEnvironmentVariables() };
#else
            var health = new HubHealth { Status = status, Detail = detail, Version = versionInfo, ServiceAvailable = serviceAvailable, IsDataStoreAvailable = isDataStoreAvailable };
#endif

            return new OkObjectResult(health);
        }

        /// <summary>
        /// Get managed instance summaries for public API consumers.
        /// </summary>
        [HttpGet]
        [Route("/api/v1/hub/instances")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ICollection<ManagedInstanceSummary>))]
        [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
        public async Task<IActionResult> GetPublicManagedInstances()
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList));

            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var instances = await _client.GetHubManagedInstances(CurrentAuthContext);
            var connectedInstances = _mgmtAPI.GetConnectedInstances();
            var categories = await _client.GetTagCategories(CurrentAuthContext);
            var categoriesByKey = categories?.ToDictionary(c => c.CategoryKey, c => c) ?? new Dictionary<string, TagCategory>();
            var allItemTags = await _client.GetAllHubItemTags(null, null, TaggedItemTypes.ManagedInstance, null, CurrentAuthContext);
            var tagsByInstanceId = allItemTags?
                .GroupBy(t => t.TaggedItemId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(t =>
                    {
                        categoriesByKey.TryGetValue(t.CategoryKey, out var category);

                        return new Tag
                        {
                            CategoryKey = t.CategoryKey,
                            Value = t.Value
                        };
                    }).ToList())
                ?? new Dictionary<string, List<Tag>>();

            // a caller whose role is tag scoped or domain restricted sees the instances within that scope
            var instanceScope = await ResourceScope.Resolve(_client, CurrentAuthContext, ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList);
            var instancesInScope = await GetInstancesInScope(_client, _mgmtAPI, instanceScope, instances.Select(i => i.InstanceId));

            var summaries = instances
                .Where(instance => instancesInScope.Contains(instance.InstanceId))
                .Select(instance =>
                {
                    var connected = connectedInstances.FirstOrDefault(c => c.InstanceId == instance.InstanceId);
                    var effective = connected ?? instance;
                    var tags = tagsByInstanceId.TryGetValue(instance.Id, out var instanceTags) ? instanceTags : [];

                    return new ManagedInstanceSummary
                    {
                        Id = instance.InstanceId,
                        DisplayTitle = instance.DisplayTitle,
                        Description = instance.Description,
                        OS = effective.OS,
                        OSVersion = effective.OSVersion,
                        ClientName = effective.ClientName,
                        ClientVersion = effective.ClientVersion,
                        Tags = tags,
                        DateLastReported = effective.DateLastReported
                    };
                })
                .OrderBy(i => i.DisplayTitle)
                .ToList();

            return new OkObjectResult(summaries);
        }

        /// <summary>
        /// Get the current data store connection status
        /// </summary>
        /// <returns>Data store status including connection state and any error information</returns>
        [HttpGet]
        [Route("datastore/status")]
        [Authorize]
        [NoResourceActionRequired("Break-glass: a resource action check resolves roles through the configuration data store, so requiring one here would deny an operator during the data store failure this endpoint exists to diagnose. Authentication is the whole gate, deliberately.")]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(DataStoreStatus))]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable, Type = typeof(DataStoreStatus))]
        public async Task<IActionResult> GetDataStoreStatus()
        {
            var status = await _client.GetDataStoreStatus(CurrentAuthContext);

            if (status.IsDegradedMode)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, status);
            }

            return new OkObjectResult(status);
        }

        /// <summary>
        /// Attempt to reconnect to the data store after a failure
        /// </summary>
        /// <returns>Result of the reconnection attempt</returns>
        [HttpPost]
        [Route("datastore/reconnect")]
        [NoResourceActionRequired("Break-glass: recovery from a data store failure, and a resource action check resolves roles through that same store, so requiring one would deny an operator during exactly the incident this endpoint is for. Authentication is the whole gate, deliberately.")]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(Certify.Models.Config.ActionResult))]
        [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(Certify.Models.Config.ActionResult))]
        public async Task<IActionResult> AttemptDataStoreReconnection()
        {
            var result = await _client.AttemptDataStoreReconnection(CurrentAuthContext);

            if (!result.IsSuccess)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, result);
            }

            return new OkObjectResult(result);
        }

        [HttpGet]
        [Route("/api/v1/{instanceId}/system/logs/download/{logName}")]
        [AuthorizedApi]
        [ProducesResponseType(typeof(FileContentResult), 200)]
        public async Task<IActionResult> DownloadSystemLog(string instanceId, string logName)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.System, StandardResourceActions.SystemLogList));

            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)System.Net.HttpStatusCode.Unauthorized);
            }

            var log = await _mgmtAPI.GetSystemLog(instanceId, logName, -1, CurrentAuthContext);
            var content = string.Join("\r\n", log);

            return new FileContentResult(Encoding.UTF8.GetBytes(content), "text/plain") { FileDownloadName = logName };
        }

        /// <summary>
        /// Attempt to register as a new instance with the management hub
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("/api/v1/hub/register")]
        [EnableRateLimiting(RateLimitingExtension.HubJoinPolicy)]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(HubJoiningInfo))]

        public async Task<IActionResult> Register()
        {
            return await CheckJoining(register: true);
        }

        /// <summary>
        /// Checks if a client can join a hub based on provided credentials and parameters.
        /// </summary>
        /// <remarks>
        /// A joining instance presents its client id and secret as request headers, so the ApiToken scheme
        /// authenticates it like any other API caller. The join action is still checked here: authenticating
        /// only establishes which principal is calling, not that it may join a hub.
        /// </remarks>
        /// <returns>Returns an IActionResult indicating the success or failure of the access check.</returns>
        [HttpGet]
        [Route("/api/v1/hub/joincheck/")]
        [EnableRateLimiting(RateLimitingExtension.HubJoinPolicy)]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(HubJoiningInfo))]
        public async Task<IActionResult> CheckJoining(bool? register = false, bool? reissueRequestAuthSecret = false)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceJoin));

            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var hubAssignedInstanceId = Request.Headers["X-Certify-HubAssignedId"].ToString(); ;
            var instanceTitle = Request.Headers["X-Certify-Trace-InstanceName"].ToString();
            // A request auth secret is always issued. This used to be conditional on the instance presenting an
            // X-Certify-InstanceVersion header, which meant a caller could register with no secret simply by omitting
            // that header, and then authenticate every subsequent request with an instance id and no signature.
            // An older instance which ignores the secret we return here will now fail signature validation, which is
            // the intended outcome - it must be upgraded, or the operator must explicitly opt in to the legacy path.
            var isKnownInstance = false;
            var requestAuthSecretReissued = false;
            var requestAuthSecretReissueRefused = false;
            string? requestAuthSecret = null;
            string? requestAuthSecretHash = null;

            // if hub assigned instance id is provided we will either check the supplied hub assigned instance id or create a new one

            // check if we know this instance, if so, check the supplied hub assigned instance ID
            if (!string.IsNullOrEmpty(hubAssignedInstanceId))
            {
                var instanceInfo = await _client.GetHubManagedInstance(hubAssignedInstanceId, CurrentAuthContext);

                if (instanceInfo == null)
                {
                    if (!Guid.TryParse(hubAssignedInstanceId, out _))
                    {
                        return Problem(detail: "Invalid hub assigned instance id format", statusCode: (int)HttpStatusCode.Unauthorized, type: "https://api.certifytheweb.com/problemtype/hub-unknown-instance-id");
                    }

                    requestAuthSecret = ManagedInstanceRequestAuth.GenerateSecret();
                    requestAuthSecretHash = ManagedInstanceRequestAuth.DeriveSecretHash(requestAuthSecret);

                    var newInstance = new ManagedInstanceInfo
                    {
                        Id = hubAssignedInstanceId,
                        InstanceId = hubAssignedInstanceId,
                        DateRegistered = DateTimeOffset.UtcNow,
                        DateLastReported = DateTimeOffset.UtcNow,
                        ConnectionStatus = ConnectionStatus.Disconnected,
                        IsAuthenticated = false,
                        Title = instanceTitle,
                        IsPendingConnection = true,
                        RequestAuthSecretHash = requestAuthSecretHash ?? string.Empty,
                        JoiningSecurityPrincipalId = CurrentAuthContext!.UserId
                    };

                    var addResult = await _client.AddHubManagedInstance(newInstance, CurrentAuthContext);
                    if (!addResult.IsSuccess || addResult.Result == null)
                    {
                        return Problem(detail: addResult.Message ?? "Could not register presented hub assigned instance id", statusCode: (int)HttpStatusCode.BadRequest);
                    }

                    hubAssignedInstanceId = addResult.Result.InstanceId;
                }
                else
                {
                    // The joining credentials are shared by every instance and the hub assigned id is not secret, so they
                    // do not show that the caller is this instance. Once the instance holds a request auth secret, a
                    // joincheck has to be signed with it to have the secret replaced, and, when the hub enforces signed
                    // joining checks, to be issued a joining token, which the management hub connection acts as this
                    // instance with. Instances before 7.3.0 do not sign their joincheck.
                    var hasSecret = !string.IsNullOrWhiteSpace(instanceInfo.RequestAuthSecretHash);
                    var isSignedByInstance = false;

                    if (hasSecret)
                    {
                        var instanceAuth = await ValidateManagedInstanceRequestAuthAsync();

                        isSignedByInstance = instanceAuth.IsSuccess
                            && string.Equals(instanceAuth.ManagedInstance?.InstanceId, hubAssignedInstanceId, StringComparison.OrdinalIgnoreCase);

                        if (!isSignedByInstance)
                        {
                            if (await IsSignedJoiningCheckEnforced())
                            {
                                _logger.LogWarning(
                                    "Refused joincheck for managed instance {instanceId}: the request was not signed with the instance's request auth secret ({reason}).",
                                    hubAssignedInstanceId,
                                    instanceAuth.Message);

                                return Problem(
                                    detail: "This hub enforces signed joining checks and this instance has a request auth secret, so its joincheck must be signed with it. Upgrade the instance to 7.3.0 or later, or if it has lost its secret, rejoin it from the hub to issue a new one.",
                                    statusCode: (int)HttpStatusCode.Unauthorized,
                                    type: "https://api.certifytheweb.com/problemtype/hub-joincheck-signature-required");
                            }

                            _logger.LogWarning(
                                "Allowing unsigned joincheck for managed instance {instanceId} because the hub does not enforce signed joining checks. While it does not, the joining credentials and an instance id are enough to connect as that instance.",
                                hubAssignedInstanceId);
                        }
                    }

                    // An instance with no secret is issued one: this self-heals instances previously registered without a
                    // secret, and those an administrator has had rejoin, which clears the hub's copy first. An existing
                    // secret is replaced only for a request signed with it.
                    if (hasSecret && reissueRequestAuthSecret == true && !isSignedByInstance)
                    {
                        requestAuthSecretReissueRefused = true;

                        _logger.LogWarning(
                            "Refused request auth secret reissue for managed instance {instanceId}: the request was not signed with the instance's current secret.",
                            hubAssignedInstanceId);
                    }

                    if (!hasSecret || (reissueRequestAuthSecret == true && isSignedByInstance))
                    {
                        requestAuthSecret = ManagedInstanceRequestAuth.GenerateSecret();
                        requestAuthSecretHash = ManagedInstanceRequestAuth.DeriveSecretHash(requestAuthSecret);

                        var stored = await _mgmtAPI.SetManagedInstanceRequestAuthSecretHash(hubAssignedInstanceId, requestAuthSecretHash);

                        if (!stored.IsSuccess)
                        {
                            return Problem(detail: stored.Message ?? "Could not store the request auth secret for this instance", statusCode: (int)HttpStatusCode.InternalServerError);
                        }

                        requestAuthSecretReissued = true;
                    }

                    // recorded only for a caller shown to be this instance, as the rest of this path treats the joining
                    // credentials as saying nothing about which instance is calling. This also picks up instances which
                    // joined before the principal was recorded.
                    if ((!hasSecret || isSignedByInstance) && instanceInfo.JoiningSecurityPrincipalId != CurrentAuthContext!.UserId)
                    {
                        var recorded = await _mgmtAPI.SetManagedInstanceJoiningPrincipal(hubAssignedInstanceId, CurrentAuthContext!.UserId);

                        if (!recorded.IsSuccess)
                        {
                            _logger.LogWarning("Could not record the joining principal for managed instance {instanceId}: {message}", hubAssignedInstanceId, recorded.Message);
                        }
                    }

                    isKnownInstance = true;
                }
            }
            else if (register == true)
            {
                // no assigned id provided, assign new one
                requestAuthSecret = ManagedInstanceRequestAuth.GenerateSecret();
                requestAuthSecretHash = ManagedInstanceRequestAuth.DeriveSecretHash(requestAuthSecret);

                var instanceInfo = new ManagedInstanceInfo
                {
                    DateRegistered = DateTimeOffset.UtcNow,
                    DateLastReported = DateTimeOffset.UtcNow,
                    ConnectionStatus = ConnectionStatus.Disconnected,
                    IsAuthenticated = false,
                    IsPendingConnection = true,
                    RequestAuthSecretHash = requestAuthSecretHash ?? string.Empty,
                    JoiningSecurityPrincipalId = CurrentAuthContext!.UserId
                };
                var r = await _client.AddHubManagedInstance(instanceInfo, CurrentAuthContext);
                hubAssignedInstanceId = r.Result!.InstanceId;
            }
            else
            {
                return Problem(detail: "X-Certify-HubAssignedId HTTP header missing in request", statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var joiningInfo = new HubJoiningInfo();

            var versionInfo = Management.Util.GetAppVersion().ToString();

            joiningInfo.Version = new VersionInfo
            {
                Version = versionInfo,
                Product = "Certify Management Hub",
            };

            joiningInfo.HubEndpoint = "api/internal/managementhub";
            joiningInfo.IsKnownInstance = isKnownInstance;
            joiningInfo.Message = requestAuthSecretReissued
                ? "Joining OK. Existing instance registration reused and request auth secret reissued."
                : requestAuthSecretReissueRefused
                    ? "Joining OK. Existing instance registration reused. The request auth secret was not reissued, as the request was not signed with the instance's current secret: an administrator can rejoin the instance from the hub to issue a new one."
                    : isKnownInstance ? "Joining OK. Existing instance registration reused." : "Joining OK. New instance registration created.";

            var _config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            var jwtService = new Hub.Api.Services.JwtService(_config);

            var additionalClaims = new List<Claim>
                {
                    new Claim(HubTokenPurposes.HubAssignedIdClaimType, hubAssignedInstanceId),
                    new Claim(ClaimTypes.Name, instanceTitle??""),

                    // marks this as a joining token, which the management hub connection requires and every other
                    // authenticated endpoint refuses. Without it a joining token is an ordinary bearer token signed
                    // with the same key, and was accepted anywhere one is.
                    new Claim(HubTokenPurposes.ClaimType, HubTokenPurposes.ManagementHubJoin),
                };

            // The subject is the security principal the joining credentials authenticated as, as it is in every
            // other token this hub issues. It used to be the API token's client id, which put a value from a
            // different namespace in the claim the rest of the system reads a principal id from.
            joiningInfo.JoiningToken = jwtService.GenerateSecurityToken(CurrentAuthContext!.UserId, additionalClaims: additionalClaims);
            joiningInfo.HubAssignedInstanceId = hubAssignedInstanceId!;
            joiningInfo.RequestAuthSecret = requestAuthSecret ?? string.Empty;

            return new OkObjectResult(joiningInfo);

        }

        private async Task<bool> IsSignedJoiningCheckEnforced()
            => (await _client.GetHubSettings(SystemAuthContext))?.InstanceConnections?.EnforceSignedJoiningChecks == true;
    }
}
