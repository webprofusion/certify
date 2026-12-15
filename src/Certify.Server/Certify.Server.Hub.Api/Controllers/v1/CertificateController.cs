using System.Net;
using System.Text;
using Certify.Client;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Models.Reporting;
using Certify.Server.Hub.Api.Middleware;
using Certify.Server.Hub.Api.Services;
using Certify.Shared.Core.Utils.PKI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Certify.Server.Hub.Api.Controllers
{
    /// <summary>
    /// Provides managed certificate related operations
    /// </summary>
    [ApiController]
    [Route("internal/v1/[controller]")]
    public partial class CertificateController : ApiControllerBase
    {

        private readonly ILogger<CertificateController> _logger;

        private readonly ICertifyInternalApiClient _client;

        private ManagementAPI _mgmtAPI;

        private readonly TempCertificateDownloadStore _tempDownloadStore;

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="logger"></param>
        /// <param name="client"></param>
        /// <param name="mgmtApi"></param>
        /// <param name="tempDownloadStore"></param>
        public CertificateController(ILogger<CertificateController> logger, ICertifyInternalApiClient client, ManagementAPI mgmtApi, TempCertificateDownloadStore tempDownloadStore)
        {
            _logger = logger;
            _client = client;

            _mgmtAPI = mgmtApi;

            // the one store registered with the host: a controller is created per request, so a store of its own would
            // lose a prepared download before it could be fetched
            _tempDownloadStore = tempDownloadStore;
        }

        /// <summary>
        /// Download the latest certificate for the given managed certificate. For auth provide either a valid JWT via Authorization header or use an API token (using X-ClientID and X-Client-Secret HTTP headers).
        /// 
        /// </summary>
        /// <param name="instanceId">Instance to fetch managed certificate info from</param>
        /// <param name="managedCertId">Id of managed cert to fetch</param>
        /// <param name="format">pfx = PKCS#12 archive, pem_key = private key only, pem encoded, pem_fullchain = end-entity + intermediates chain, pem_fullchain_key = chain plus key, pem_fullchain_root = chain plus root, pem_fullchain_root_key = chain plus root and key </param>
        /// <returns>The certificate file in the chosen format</returns>
        [HttpGet]
        [Route("/api/v1/certificate/{instanceId}/download/{managedCertId}/{format?}")]
        [AuthorizedApi]
        [ProducesResponseType(typeof(FileContentResult), 200)]
        public async Task<IActionResult> Download(string instanceId, string managedCertId, string format)
        {
            // The caller downloads either as themselves, or as a managed instance collecting a certificate it subscribes
            // to. Which one is decided on the action alone, as the certificate is only fetched for a caller who could
            // download some certificate.
            var holdsDownload = (await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.Certificate, StandardResourceActions.CertificateDownload))).IsSuccess;

            string? instancePrincipalId = null;

            if (!holdsDownload)
            {
                var subscriber = await CheckManagedInstanceSubscriptionCaller();
                if (!subscriber.IsSuccess)
                {
                    return Problem(detail: subscriber.Message, statusCode: (int)HttpStatusCode.Unauthorized);
                }

                instancePrincipalId = subscriber.Result;
            }

            // default to PFX output
            if (format == null)
            {
                format = "pfx";
            }

            // fetch managed cert info an check if we have a cert available and if any of our caching headers are applicable
            var lookup = await _mgmtAPI.FetchManagedCertificate(instanceId, managedCertId);
            var managedCert = lookup.Value;

            if (managedCert == null)
            {
                return InstanceQueryProblem(lookup);
            }

            // A role assignment scoped to tags reaches only the certificates carrying them, and one restricted to
            // domains only those whose identifiers are all within them. Both are answered for this certificate by a
            // single check, so one assignment must permit both - as the subscription listing does when deciding what
            // to offer. A managed instance is checked against its own principal, which is the scope it subscribes with.
            var tags = await HubItemTags.GetItemTags(_client, TaggedItemTypes.ManagedCertificate, instanceId, managedCertId);
            var downloadCheck = CertificateDownloadCheck(instancePrincipalId, managedCert, tags, scopedAssignedRoles: null);

            var permitted = instancePrincipalId == null
                ? await IsAuthorized(_client, downloadCheck)
                : await _client.CheckSecurityPrincipalHasAccess(downloadCheck, new AuthContext { UserId = instancePrincipalId });

            if (!permitted)
            {
                return Problem(
                    detail: instancePrincipalId == null
                        ? "Not permitted to download this certificate: it is outside the tag scope or domain restrictions on your role assignments."
                        : "Managed instance is not permitted to download this subscribed certificate.",
                    statusCode: (int)HttpStatusCode.Unauthorized);
            }

            if (managedCert.DateRenewed == null)
            {
                // item exists but a cert is not yet available, set Retry-After header in RC1123 date format
                var nextAttempt = managedCert.DateNextScheduledRenewalAttempt ?? DateTimeOffset.UtcNow.AddHours(1);
                Response.Headers.RetryAfter = nextAttempt.ToString("r");
            }

            var headers = Request.GetTypedHeaders();

            // allow client to skip the download by sending an If-Modified-Since http header. If not renewed since that date return 304 Not Modified.
            if (headers.IfModifiedSince.HasValue && headers.IfModifiedSince.Value > managedCert.DateRenewed)
            {
                return StatusCode((int)HttpStatusCode.NotModified);
            }

            // allow client to skip the download by sending an If-None-Match header with a quote "<thumbprint hash>" of the cert they currently have. wildcard/weak tags not supported.
            if (headers.IfNoneMatch.Any(etag => string.Equals(etag.Tag.ToString().Replace("\"", ""), managedCert.CertificateThumbprintHash, StringComparison.InvariantCultureIgnoreCase)))
            {
                return StatusCode((int)HttpStatusCode.NotModified);
            }

            // perform the export from the instance holding the cert
            var strictExport = Request.Query["strictExport"].ToString() == "true";
            var export = await _mgmtAPI.FetchCertificateExport(instanceId, managedCertId, format, strictExport);

            if (!export.IsReplied)
            {
                return InstanceQueryProblem(export);
            }

            var exportResult = export.Value;

            //return the cert or cert component as a file
            if (exportResult?.IsSuccess == true && exportResult.Result != null)
            {
                if (!string.IsNullOrEmpty(managedCert.CertificateThumbprintHash))
                {
                    Response.Headers.Append("ETag", managedCert.CertificateThumbprintHash.ToLowerInvariant());
                }

                if (format == "pfx")
                {
                    return new FileContentResult(exportResult.Result, "application/x-pkcs12") { FileDownloadName = "certificate.pfx" };
                }
                else
                {
                    // for PEM formats, return as text/plain
                    return new FileContentResult(exportResult.Result, "text/plain") { FileDownloadName = $"{format}.pem" };
                }
            }
            else
            {
                return Problem(detail: exportResult?.Message ?? "The instance did not return the certificate export.", statusCode: (int)HttpStatusCode.BadRequest);
            }
        }

        /// <summary>
        /// Prepare a short-lived, capability-URL download for a managed certificate so consumers that cannot send Hub authentication headers
        /// (such as pull-only network appliances or scripts) can fetch the certificate directly.
        /// </summary>
        [HttpPost]
        [Route("/api/v1/certificate/{instanceId}/download/{managedCertId}/temp")]
        [AuthorizedApi]
        [ProducesResponseType(typeof(TempCertificateDownloadResponse), StatusCodes.Status200OK)]
        public async Task<IActionResult> PrepareTempDownload(string instanceId, string managedCertId, [FromBody] TempCertificateDownloadRequest? request)
        {
            request ??= new TempCertificateDownloadRequest();

            var holdsDownload = (await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.Certificate, StandardResourceActions.CertificateDownload))).IsSuccess;

            string? instancePrincipalId = null;
            string? callerInstanceId = null;

            if (!holdsDownload)
            {
                var caller = await CheckManagedInstanceCaller();
                if (!caller.IsSuccess)
                {
                    return Problem(detail: caller.Message, statusCode: (int)HttpStatusCode.Unauthorized);
                }

                instancePrincipalId = caller.Result.SecurityPrincipalId;
                callerInstanceId = caller.Result.InstanceId;
            }

            var lookup = await _mgmtAPI.FetchManagedCertificate(instanceId, managedCertId);
            var managedCert = lookup.Value;

            if (managedCert == null)
            {
                return InstanceQueryProblem(lookup);
            }

            var isOwnInstanceCertificate = !string.IsNullOrWhiteSpace(callerInstanceId)
                && string.Equals(callerInstanceId, instanceId, StringComparison.OrdinalIgnoreCase);

            if (!isOwnInstanceCertificate)
            {
                var tags = await HubItemTags.GetItemTags(_client, TaggedItemTypes.ManagedCertificate, instanceId, managedCertId);
                var downloadCheck = CertificateDownloadCheck(instancePrincipalId, managedCert, tags, scopedAssignedRoles: null);

                var permitted = instancePrincipalId == null
                    ? await IsAuthorized(_client, downloadCheck)
                    : await _client.CheckSecurityPrincipalHasAccess(downloadCheck, new AuthContext { UserId = instancePrincipalId });

                if (!permitted)
                {
                    return Problem(
                        detail: instancePrincipalId == null
                            ? "Not permitted to download this certificate: it is outside the tag scope or domain restrictions on your role assignments."
                            : "Managed instance is not permitted to download this certificate.",
                        statusCode: (int)HttpStatusCode.Unauthorized);
                }
            }

            var format = string.IsNullOrWhiteSpace(request.Format) ? "pfx" : request.Format.Trim().ToLowerInvariant();
            var wantsReencryptedPfx = format == "pfx" && (request.GeneratePassphrase || !string.IsNullOrEmpty(request.Passphrase));
            var exportFormat = wantsReencryptedPfx ? "pem_fullchain_key" : format;

            var export = await _mgmtAPI.FetchCertificateExport(instanceId, managedCertId, exportFormat, request.StrictExport);
            if (!export.IsReplied)
            {
                return InstanceQueryProblem(export);
            }

            var exportResult = export.Value;
            if (exportResult?.IsSuccess != true || exportResult.Result == null)
            {
                return Problem(detail: exportResult?.Message ?? "The instance did not return the certificate export.", statusCode: (int)HttpStatusCode.BadRequest);
            }

            byte[] payloadBytes;
            string? effectivePassphrase = null;

            if (wantsReencryptedPfx)
            {
                effectivePassphrase = request.GeneratePassphrase
                    ? TempCertificateDownloadStore.GeneratePassphrase()
                    : request.Passphrase;

                try
                {
                    payloadBytes = TempCertificateDownloadStore.BuildPkcs12FromPem(exportResult.Result, effectivePassphrase!);
                }
                catch (Exception ex)
                {
                    return Problem(detail: $"Could not package PKCS#12 certificate: {ex.Message}", statusCode: (int)HttpStatusCode.BadRequest);
                }
            }
            else
            {
                payloadBytes = exportResult.Result;
            }

            var ownerPrincipalId = instancePrincipalId ?? CurrentAuthContext?.UserId;
            var staged = _tempDownloadStore.Stage(
                payloadBytes,
                format,
                instanceId,
                managedCertId,
                ownerPrincipalId,
                request.TtlSeconds,
                request.MaxDownloads);

            if (staged == null)
            {
                return Problem(detail: "Too many active temporary certificate downloads. Try again shortly.", statusCode: (int)HttpStatusCode.TooManyRequests);
            }

            var relativeUrl = $"/api/v1/certificate/temp/{staged.Token}{staged.FileExtension}";
            var downloadUrl = Request?.Host.HasValue == true
                ? $"{Request.Scheme}://{Request.Host}{Request.PathBase}{relativeUrl}"
                : relativeUrl;

            _logger.LogInformation(
                "Prepared temporary certificate download for instance {InstanceId}, certificate {ManagedCertId}, format {Format}, maxDownloads {MaxDownloads}, expiresAt {ExpiresAt}",
                instanceId,
                managedCertId,
                format,
                staged.MaxDownloads,
                staged.ExpiresAt);

            return Ok(new TempCertificateDownloadResponse
            {
                Token = staged.Token,
                DownloadUrl = downloadUrl,
                RelativeUrl = relativeUrl,
                Passphrase = effectivePassphrase,
                ExpiresAt = staged.ExpiresAt,
                MaxDownloads = staged.MaxDownloads
            });
        }

        /// <summary>
        /// Download a previously prepared temporary certificate using its capability token.
        /// </summary>
        [HttpGet]
        [Route("/api/v1/certificate/temp/{token}")]
        [AllowAnonymous]
        [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult DownloadTemp(string token)
        {
            if (!_tempDownloadStore.TryConsume(token, out var payload) || payload == null)
            {
                return NotFound();
            }

            if (Response != null)
            {
                Response.Headers.CacheControl = "no-store, no-cache";
                Response.Headers.Pragma = "no-cache";
                Response.Headers["X-Content-Type-Options"] = "nosniff";
            }

            _logger.LogInformation(
                "Served temporary certificate download for instance {InstanceId}, certificate {ManagedCertId}, format {Format}, remoteIp {RemoteIp}",
                payload.InstanceId,
                payload.ManagedCertId,
                payload.Format,
                HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "unknown");

            return new FileContentResult(payload.Content, payload.ContentType)
            {
                FileDownloadName = payload.FileName
            };
        }

        /// <summary>
        /// Revoke a previously prepared temporary certificate download before it expires.
        /// </summary>
        [HttpDelete]
        [Route("/api/v1/certificate/temp/{token}")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<IActionResult> RevokeTempDownload(string token)
        {
            var holdsDownload = (await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.Certificate, StandardResourceActions.CertificateDownload))).IsSuccess;

            string? requiredOwnerPrincipalId = null;

            if (!holdsDownload)
            {
                var caller = await CheckManagedInstanceCaller();
                if (!caller.IsSuccess)
                {
                    return Problem(detail: caller.Message, statusCode: (int)HttpStatusCode.Unauthorized);
                }

                requiredOwnerPrincipalId = caller.Result.SecurityPrincipalId;
            }

            _tempDownloadStore.TryRevoke(token, requiredOwnerPrincipalId);
            return NoContent();
        }

        /// <summary>
        /// The response when the instance holding a certificate gave no usable answer, saying why: an instance which
        /// cannot be reached is reported as unavailable or timed out, so it is not mistaken for a missing certificate
        /// </summary>
        private ObjectResult InstanceQueryProblem<T>(InstanceQueryResult<T> result)
        {
            var statusCode = result.Outcome switch
            {
                InstanceQueryOutcome.InstanceNotConnected => HttpStatusCode.ServiceUnavailable,
                InstanceQueryOutcome.NoResponse => HttpStatusCode.GatewayTimeout,
                InstanceQueryOutcome.CommandFailed => HttpStatusCode.InternalServerError,
                _ => HttpStatusCode.NotFound
            };

            return Problem(detail: result.Message, statusCode: (int)statusCode);
        }

        /// <summary>
        /// Authenticate a managed instance collecting a certificate it subscribes to: a caller holding the hub joining
        /// credentials, whose request is signed by a registered instance. On success the result is the instance's own
        /// security principal, which is what the certificate is then checked against.
        /// </summary>
        private async Task<Certify.Models.Config.ActionResult<string>> CheckManagedInstanceSubscriptionCaller()
        {
            var caller = await CheckManagedInstanceCaller();
            if (!caller.IsSuccess)
            {
                return new Certify.Models.Config.ActionResult<string>(caller.Message, false);
            }

            return new Certify.Models.Config.ActionResult<string>("Authenticated as managed instance subscription consumer", true, caller.Result.SecurityPrincipalId);
        }

        private async Task<Certify.Models.Config.ActionResult<(string InstanceId, string SecurityPrincipalId)>> CheckManagedInstanceCaller()
        {
            // the caller's credentials were resolved by the authentication middleware, so this asks whether the
            // principal they authenticated as may join the hub - it does not resolve their token a second time
            if (!await IsAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceJoin)))
            {
                return new Certify.Models.Config.ActionResult<(string, string)>("Caller is not authorized to join the hub as a managed instance.", false);
            }

            var requestingInstanceId = Request.Headers["X-Certify-HubAssignedId"].ToString();
            if (string.IsNullOrWhiteSpace(requestingInstanceId))
            {
                return new Certify.Models.Config.ActionResult<(string, string)>("X-Certify-HubAssignedId header is required.", false);
            }

            var instanceAuth = await ValidateManagedInstanceRequestAuthAsync();
            if (!instanceAuth.IsSuccess)
            {
                return new Certify.Models.Config.ActionResult<(string, string)>(instanceAuth.Message, false);
            }

            var matchingInstance = instanceAuth.ManagedInstance;

            if (matchingInstance == null || string.IsNullOrWhiteSpace(matchingInstance.SecurityPrincipalId))
            {
                return new Certify.Models.Config.ActionResult<(string, string)>("Managed instance is not registered with a linked security principal.", false);
            }

            return new Certify.Models.Config.ActionResult<(string, string)>("Authenticated as managed instance", true, (matchingInstance.InstanceId, matchingInstance.SecurityPrincipalId));
        }

        [HttpGet]
        [Route("{instanceId}/{managedCertId}/decoded")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(object))]
        public async Task<object> GetDecodedCertificate(string instanceId, string managedCertId, bool strictExport)
        {
            // Decoding reports the public certificate and its chain. The export format used below is
            // pem_fullchain_root, which carries no private key, and the decoder reports only key metadata such as
            // algorithm and modulus length rather than key material. So this is a read of the managed item's
            // certificate detail, not a certificate download, and is gated as such.
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList));

            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemList, instanceId, managedCertId);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            var exportResult = await _mgmtAPI.ExportCertificate(instanceId, managedCertId, "pem_fullchain_root", strictExport, CurrentAuthContext);

            if (exportResult?.IsSuccess == true && exportResult.Result != null)
            {
                var pem = Encoding.ASCII.GetString(exportResult.Result ?? []);

                var attributes = CertUtils.DecodePemToAttributes(pem);

                return attributes != null
                    ? Ok(attributes)
                    : new BadRequestResult();
            }
            else
            {
                return Problem(detail: exportResult?.Message ?? "The instance did not return the certificate. It may not be connected.", statusCode: (int)HttpStatusCode.BadRequest);
            }
        }

        /// <summary>
        /// Download log entries for the given managed certificate
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="managedCertId"></param>
        /// <param name="maxLines"></param>
        /// <returns>Log file as LogItem list</returns>
        [HttpGet]
        [Route("{managedCertId}/log")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(LogResult))]
        public async Task<IActionResult> DownloadLog(string instanceId, string managedCertId, int maxLines = 1000)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemLogView));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemLogView, instanceId, managedCertId);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            if (maxLines > 1000)
            {
                maxLines = 1000;
            }

            var log = await _mgmtAPI.GetItemLog(instanceId, managedCertId, maxLines, CurrentAuthContext);

            return new OkObjectResult(new LogResult { Items = log });
        }

        /// <summary>
        /// Download text log for the given managed certificate
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="managedCertId"></param>
        /// <returns>Log file in text format</returns>
        [HttpGet]
        [Route("{managedCertId}/log/download")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(LogResult))]
        [ProducesResponseType(typeof(FileContentResult), 200)]
        public async Task<IActionResult> DownloadLogText(string instanceId, string managedCertId)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemLogView));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemLogView, instanceId, managedCertId);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            var log = await _mgmtAPI.GetItemLog(instanceId, managedCertId, -1, CurrentAuthContext);

            var content = string.Join("\r\n", log.Select(l => $"{l.EventDate?.ToLocalTime().ToString("yyyy-MM-dd H:mm")}\t[{l.LogLevel}]\t{l.Message}"));

            return new FileContentResult(Encoding.UTF8.GetBytes(content), "text/plain") { FileDownloadName = $"{managedCertId}.log" };
        }

        /// <summary>
        /// Get summary counts of all managed certs
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("summary")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(StatusSummary))]
        public async Task<IActionResult> GetManagedCertificateSummary()
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            // counted over the items the caller may see, as the item listing shows them
            var visibility = await ResourceScope.Resolve(_client, CurrentAuthContext, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList);

            return new OkObjectResult(await ManagedItemListing.GetSummary(_client, _mgmtAPI, visibility, instanceId: null, CurrentAuthContext));
        }

        /// <summary>
        /// Retrieves the summary of a managed certificate for a specific instance using the provided instance ID.
        /// </summary>
        /// <returns>Returns an IActionResult containing the summary of the managed certificate.</returns>
        [HttpGet]
        [Route("{instanceId}/summary")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(StatusSummary))]
        public async Task<IActionResult> GetInstanceManagedCertificateSummary(string instanceId)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            // counted over the items the caller may see, as the item listing shows them
            var visibility = await ResourceScope.Resolve(_client, CurrentAuthContext, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList);

            return new OkObjectResult(await ManagedItemListing.GetSummary(_client, _mgmtAPI, visibility, instanceId, CurrentAuthContext));
        }

        /// <summary>
        /// Gets the full settings for a specific managed certificate
        /// </summary>
        /// <param name="instanceId">target instance</param>
        /// <param name="managedCertId">managed item</param>
        /// <returns></returns>
        [HttpGet]
        [Route("{instanceId}/settings/{managedCertId}")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ManagedCertificate))]
        public async Task<IActionResult> GetManagedCertificateDetails(string instanceId, string managedCertId)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var managedCert = await _mgmtAPI.GetManagedCertificate(instanceId, managedCertId, CurrentAuthContext);

            // checked against the item as it is returned
            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemList, instanceId, managedCertId, managedCert);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            return new OkObjectResult(managedCert);
        }

        /// <summary>
        /// Add/update the full settings for a specific managed certificate
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        [HttpPost]
        [Route("{instanceId}/settings/update")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ManagedCertificate))]
        public async Task<IActionResult> UpdateManagedCertificateDetails(string instanceId, ManagedCertificate managedCertificate)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            // no editor saves an item without a name, and saving one would add an empty certificate or blank an existing one
            if (string.IsNullOrWhiteSpace(managedCertificate?.Name))
            {
                return Problem(detail: "A managed certificate name is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            var outOfScope = await CheckSubmittedManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemUpdate, instanceId, managedCertificate)
                ?? await CheckSubmittedManagedItemProgramExecution(_client, _mgmtAPI, instanceId, managedCertificate);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            var result = await _mgmtAPI.UpdateManagedCertificate(instanceId, managedCertificate, CurrentAuthContext);

            if (result.IsSuccess)
            {
                return new OkObjectResult(result.Result);
            }
            else
            {
                return Problem(detail: result.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        }

        /// <summary>
        /// Add a new managed certificate to the given target instance
        /// </summary>

        [HttpPost]
        [Route("/api/v1/certificate")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ManagedCertificateSummary))]
        [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> AddManagedCertificate([FromBody] ManagedCertificateAddRequest request)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemAdd));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            if (request == null)
            {
                return Problem(detail: "A request body is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (string.IsNullOrWhiteSpace(request.InstanceId))
            {
                return Problem(detail: "A target instanceId is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            var targetInstance = await _client.GetHubManagedInstance(request.InstanceId, CurrentAuthContext);
            if (targetInstance == null)
            {
                return Problem(detail: $"Managed instance '{request.InstanceId}' was not found.", statusCode: StatusCodes.Status404NotFound);
            }

            // a caller whose role is tag scoped or domain restricted adds items only to the instances within that scope
            var outOfScope = await CheckInstanceInScope(_client, _mgmtAPI, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemAdd, request.InstanceId);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            if (request.Identifiers == null || !request.Identifiers.Any())
            {
                return Problem(detail: "At least one domain or IP identifier is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            var identifierCheck = await CheckIdentifiersAuthorized(_client, StandardResourceActions.ManagedItemAdd, request.Identifiers.Select(i => i.Value));
            if (!identifierCheck.IsSuccess)
            {
                return Problem(detail: identifierCheck.Message, statusCode: StatusCodes.Status401Unauthorized);
            }

            var managedCertificate = new ManagedCertificate
            {
                Id = Guid.NewGuid().ToString(),
                InstanceId = request.InstanceId,
                IncludeInAutoRenew = true,
                ItemType = ManagedCertificateType.SSL_ACME
            };

            managedCertificate.InstanceId = request.InstanceId;
            managedCertificate.ItemType = ManagedCertificateType.SSL_ACME;

            managedCertificate.Name = !string.IsNullOrWhiteSpace(request.Title)
                ? request.Title.Trim()
                : managedCertificate.Name.WithDefault(request.Identifiers.FirstOrDefault()?.ToString() ?? "<no title>");

            managedCertificate.RequestConfig ??= new CertRequestConfig();
            managedCertificate.RequestConfig.PrimaryDomain = request.Identifiers.FirstOrDefault(i => i.IdentifierType == CertIdentifierType.Dns)?.Value?.Trim();
            managedCertificate.RequestConfig.SubjectAlternativeNames = [.. NormalizeIdentifierValues(request.Identifiers.Where(i => i.IdentifierType == CertIdentifierType.Dns).Select(i => i.Value).ToArray())];
            managedCertificate.RequestConfig.SubjectIPAddresses = [.. NormalizeIdentifierValues(request.Identifiers.Where(i => i.IdentifierType == CertIdentifierType.Ip).Select(i => i.Value).ToArray())];
            managedCertificate.RequestConfig.Challenges =
            [
                new CertRequestChallengeConfig { ChallengeProvider = "DNS01.API.CertifyManaged", ChallengeType = "dns-01", Parameters = [] },
            ];

            managedCertificate.UseStagingMode = false;

            // populate domain options with defaults from instance if not set in request

            managedCertificate.DomainOptions = [];
            foreach (var identifier in request.Identifiers)
            {
                var domainOption = new DomainOption
                {
                    Type = identifier.IdentifierType,
                    Domain = identifier.Value,
                    IsManualEntry = true,
                    IsSelected = true
                };
                managedCertificate.DomainOptions.Add(domainOption);
            }

            var updated = await _mgmtAPI.UpdateManagedCertificate(request.InstanceId, managedCertificate, CurrentAuthContext);
            if (!updated.IsSuccess || updated.Result == null)
            {
                return Problem(detail: updated.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            // starting the order needs the same permission as beginning one separately, the item is saved either way
            if (request.PerformRequest && !string.IsNullOrEmpty(updated.Result.Id) && await IsAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemRequest)))
            {
                await _mgmtAPI.PerformManagedCertificateRequest(request.InstanceId, updated.Result.Id, CurrentAuthContext);
            }

            return new OkObjectResult(ToManagedCertificateSummary(updated.Result, targetInstance));
        }

        [HttpPost]
        [Route("order")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<IActionResult> BeginOrder(string instanceId, string id)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemRequest));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemRequest, instanceId, id);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            await _mgmtAPI.PerformManagedCertificateRequest(instanceId, id, CurrentAuthContext);

            return new OkResult();
        }

        /// <summary>
        /// Perform default tests for the given configuration
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="item"></param>
        /// <returns></returns>
        [HttpPost]
        [Route("test")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(List<StatusMessage>))]
        public async Task<IActionResult> PerformConfigurationTest(string instanceId, ManagedCertificate item)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemTest));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckSubmittedManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemTest, instanceId, item)
                ?? await CheckSubmittedManagedItemProgramExecution(_client, _mgmtAPI, instanceId, item);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            var results = await _mgmtAPI.TestManagedCertificateConfiguration(instanceId, item, CurrentAuthContext);

            if (results != null)
            {
                return new OkObjectResult(results);
            }
            else
            {
                return new BadRequestResult();
            }
        }

        /// <summary>
        /// Reset status of a managed item to allow it to be re-processed.
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="id">managed item id</param>
        /// <returns></returns>
        [HttpPost]
        [Route("reset")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ManagedCertificate))]
        public async Task<IActionResult> ResetStatus(string instanceId, string id)
        {
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemUpdate, instanceId, id);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            var results = await _mgmtAPI.ResetManagedItemStatus(instanceId, id, CurrentAuthContext);

            if (results != null)
            {
                return new OkObjectResult(results);
            }
            else
            {
                return new BadRequestResult();
            }
        }

        /// <summary>
        /// Revoke the current certificate of a managed item with its certificate authority. This cannot be undone.
        /// </summary>
        /// <param name="instanceId"></param>
        /// <param name="id">managed item id</param>
        /// <returns>The outcome of the revocation</returns>
        [HttpPost]
        [Route("revoke")]
        [AuthorizedApi]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(StatusMessage))]
        public async Task<IActionResult> RevokeCertificate(string instanceId, string id)
        {
            // revocation is as irreversible as removing the item, so needs the same permission
            var accessCheck = await CheckRequestAuthorized(_client, new AccessCheck(default!, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemDelete));
            if (!accessCheck.IsSuccess)
            {
                return Problem(detail: accessCheck.Message, statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var outOfScope = await CheckManagedItemInScope(_client, _mgmtAPI, StandardResourceActions.ManagedItemDelete, instanceId, id);
            if (outOfScope != null)
            {
                return outOfScope;
            }

            var result = await _mgmtAPI.RevokeManagedItemCertificate(instanceId, id, CurrentAuthContext);

            return new OkObjectResult(result ?? new StatusMessage
            {
                IsOK = false,
                Message = "The instance did not respond in time. Check the certificate log to see if the certificate was revoked."
            });
        }

        private static List<string> NormalizeIdentifierValues(ICollection<string>? values)
        {
            return values?
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? [];
        }

        private static ManagedCertificateSummary ToManagedCertificateSummary(ManagedCertificate item, ManagedInstanceInfo? instance)
        {
            var identifiers = item.GetCertificateIdentifiers();

            return new ManagedCertificateSummary
            {
                InstanceId = item.InstanceId ?? string.Empty,
                InstanceTitle = instance?.DisplayTitle ?? instance?.Title ?? string.Empty,
                OS = instance?.OS ?? string.Empty,
                ClientDetails = instance != null ? $"{instance.ClientName} {instance.ClientVersion}".Trim() : string.Empty,
                Id = item.Id ?? string.Empty,
                Title = item.Name ?? string.Empty,
                PrimaryIdentifier = identifiers.FirstOrDefault(p => p.Value == item.RequestConfig.PrimaryDomain) ?? identifiers.FirstOrDefault(),
                Identifiers = identifiers,
                DateRenewed = item.DateRenewed,
                DateExpiry = item.DateExpiry,
                DateRetrieved = item.DateRetrieved,
                Status = item.Health.ToString(),
                Comments = item.Comments ?? string.Empty,
                HasCertificate = !string.IsNullOrEmpty(item.CertificatePath),
                IsExternallyManaged = item.IsExternallyManaged,
                IsSubscription = item.IsSubscription,
                IsManagedAcmeOrder = item.IsManagedAcmeOrder,
                MigrationState = item.MigrationInfo?.State
            };
        }
    }
}
