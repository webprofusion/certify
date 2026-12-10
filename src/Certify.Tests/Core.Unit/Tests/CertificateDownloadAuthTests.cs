using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Certify.Client;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.Controllers;
using Certify.Server.Hub.Api.Middleware;
using Certify.Server.Hub.Api.Services;
using Certify.Server.Hub.Api.SignalR.ManagementHub;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Core.Tests.Unit
{
    /// <summary>
    /// Authentication and authorization scenarios for the certificate download endpoint, driven through the
    /// controller rather than against the access control primitives underneath it.
    ///
    /// This endpoint hands out private keys and has two quite different authorization routes: an ordinary caller
    /// authorized by their own roles, and a managed instance collecting a certificate it subscribes to, which
    /// authorizes by signed request. Both are then subject to the domain restrictions on the roles of the principal
    /// they were authorized as. Whether each route applies the right ones of those is a property of the endpoint's
    /// wiring, so it is only visible from here.
    ///
    /// Also covers what an authorized caller is told when the instance holding the certificate cannot supply it.
    /// </summary>
    [TestClass]
    public class CertificateDownloadAuthTests
    {
        private const string InstanceId = "instance-1";
        private const string ManagedCertId = "cert-1";
        private static readonly byte[] CertificateBytes = [1, 2, 3, 4];

        #region API token caller

        [TestMethod]
        [Description("An API token whose roles grant certificate download and carry no domain restrictions gets the certificate")]
        public async Task Download_UnrestrictedApiToken_ReturnsCertificate()
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: true);
            var controller = CreateController(client.Object, ApiTokenPrincipal());

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertCertificateReturned(result);
        }

        [TestMethod]
        [Description("An API token whose role is scoped to a tag gets a certificate carrying it")]
        public async Task Download_TagScopedApiToken_ReturnsCertificateWithinItsTags()
        {
            var client = CreateTagScopedClient(certificateTag: "production");
            var controller = CreateController(client.Object, ApiTokenPrincipal());

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertCertificateReturned(result);
        }

        [TestMethod]
        [Description("An API token whose role is scoped to a tag is refused a certificate without it, although it holds the download action")]
        public async Task Download_TagScopedApiToken_IsRefusedOutsideItsTags()
        {
            var client = CreateTagScopedClient(certificateTag: "development");
            var controller = CreateController(client.Object, ApiTokenPrincipal());

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertUnauthorized(result);
        }

        [TestMethod]
        [Description("An API token restricted to a domain gets a certificate whose identifiers are all within it")]
        public async Task Download_DomainRestrictedApiToken_ReturnsCertificateWithinScope()
        {
            var client = CreateClient(domainRestriction: "*.example.com", grantsDownload: true);
            var controller = CreateController(client.Object, ApiTokenPrincipal());

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertCertificateReturned(result);
        }

        /// <summary>
        /// The reason the domain check cannot happen before the certificate is fetched: it is the identifiers on the
        /// certificate that are being checked, not anything on the request.
        /// </summary>
        [TestMethod]
        [Description("An API token restricted to a different domain is refused, even though its roles grant download")]
        public async Task Download_DomainRestrictedApiToken_IsRefusedOutsideItsScope()
        {
            var client = CreateClient(domainRestriction: "*.permitted.com", grantsDownload: true);
            var controller = CreateController(client.Object, ApiTokenPrincipal());

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertUnauthorized(result, "outside the tag scope or domain restrictions");
        }

        [TestMethod]
        [Description("A caller whose roles grant neither certificate download nor hub joining is refused")]
        public async Task Download_CallerWithoutDownloadAccess_IsRefused()
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: false);
            var controller = CreateController(client.Object, ApiTokenPrincipal());

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            // no certificate is fetched for a caller who cannot download one
            AssertUnauthorized(result);
        }

        #endregion

        #region Managed instance subscription caller

        /// <summary>
        /// A managed instance collecting a subscribed certificate holds the joining credentials, which do not grant
        /// certificate download. It authorizes by a separate route: the joining action, then a valid request
        /// signature, then its own principal's access to that specific certificate, and finally that principal's
        /// domain restrictions against the identifiers on the certificate.
        /// </summary>
        [TestMethod]
        [Description("A managed instance with a valid signature and access to the certificate gets it")]
        public async Task Download_SignedManagedInstance_ReturnsSubscribedCertificate()
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: false, grantsJoin: true, instancePrincipalMayDownload: true);
            var controller = CreateController(client.Object, JoiningPrincipal(), signRequest: true);

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertCertificateReturned(result);
        }

        [TestMethod]
        [Description("A managed instance whose own principal has no access to the certificate is refused")]
        public async Task Download_SignedManagedInstance_WithoutCertificateAccess_IsRefused()
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: false, grantsJoin: true, instancePrincipalMayDownload: false);
            var controller = CreateController(client.Object, JoiningPrincipal(), signRequest: true);

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertUnauthorized(result, "not permitted to download this subscribed certificate");
        }

        /// <summary>
        /// Holding the joining credentials is not enough on its own: without a valid signature the hub assigned id
        /// header is just a claim about who is calling.
        /// </summary>
        [TestMethod]
        [Description("The joining credentials alone, with no request signature, are refused")]
        public async Task Download_UnsignedManagedInstance_IsRefused()
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: false, grantsJoin: true, instancePrincipalMayDownload: true);
            var controller = CreateController(client.Object, JoiningPrincipal(), signRequest: false);

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertUnauthorized(result);
        }

        [TestMethod]
        [Description("A managed instance restricted to a domain gets a subscribed certificate within that scope")]
        public async Task Download_SignedManagedInstance_ReturnsSubscribedCertificateWithinScope()
        {
            var client = CreateClient(
                domainRestriction: "*.example.com",
                grantsDownload: false,
                grantsJoin: true,
                instancePrincipalMayDownload: true);

            var controller = CreateController(client.Object, JoiningPrincipal(), signRequest: true);

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertCertificateReturned(result);
        }

        /// <summary>
        /// The tag scope on the instance's role decides which certificates it is subscribed to, but a domain
        /// restriction on that role narrows it further, and the subscription listing already leaves out the
        /// certificates outside it. Knowing an instance id and a managed cert id must not get past that.
        /// </summary>
        [TestMethod]
        [Description("A managed instance restricted to a different domain is refused a certificate its tag scope allows")]
        public async Task Download_SignedManagedInstance_IsRefusedOutsideItsDomainScope()
        {
            var client = CreateClient(
                domainRestriction: "*.permitted.com",
                grantsDownload: false,
                grantsJoin: true,
                instancePrincipalMayDownload: true);

            var controller = CreateController(client.Object, JoiningPrincipal(), signRequest: true);

            var result = await controller.Download(InstanceId, ManagedCertId, "pfx");

            AssertUnauthorized(result, "not permitted to download this subscribed certificate");
        }

        #endregion

        #region Source instance cannot supply the certificate

        // A caller who may download the certificate is told why the instance holding it could not supply it, rather
        // than given a bare 404 for every case - an instance which cannot be reached would otherwise look like a
        // certificate which no longer exists

        [TestMethod]
        [Description("A certificate the instance does not hold is reported as not found on that instance")]
        public async Task Download_CertificateNotOnInstance_ReportsNotFound()
        {
            var result = await DownloadFrom(SourceState.CertificateMissing);

            AssertProblem(result, StatusCodes.Status404NotFound, $"Managed certificate {ManagedCertId} was not found on instance {InstanceId}");
        }

        [TestMethod]
        [Description("A registered instance which is not connected is reported as unavailable")]
        public async Task Download_InstanceNotConnected_ReportsServiceUnavailable()
        {
            var result = await DownloadFrom(SourceState.NotConnected);

            AssertProblem(result, StatusCodes.Status503ServiceUnavailable, $"Instance {InstanceId} is not currently connected to the hub");
        }

        [TestMethod]
        [Description("An instance id the hub has no registration for is reported as not registered")]
        public async Task Download_InstanceNotRegistered_ReportsNotFound()
        {
            var result = await DownloadFrom(SourceState.NotRegistered);

            AssertProblem(result, StatusCodes.Status404NotFound, $"Instance {InstanceId} is not registered with this hub");
        }

        [TestMethod]
        [Description("A connected instance which does not reply is reported as timed out")]
        public async Task Download_InstanceDoesNotRespond_ReportsGatewayTimeout()
        {
            var result = await DownloadFrom(SourceState.NoResponse);

            AssertProblem(result, StatusCodes.Status504GatewayTimeout, "did not respond in time");
        }

        [TestMethod]
        [Description("An instance which stops replying between the lookup and the export is reported as timed out")]
        public async Task Download_InstanceDoesNotRespondToExport_ReportsGatewayTimeout()
        {
            var result = await DownloadFrom(SourceState.ExportNoResponse);

            AssertProblem(result, StatusCodes.Status504GatewayTimeout, "did not respond in time");
        }

        private static async Task<IActionResult> DownloadFrom(SourceState source)
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: true);
            var controller = CreateController(client.Object, ApiTokenPrincipal(), source: source);

            return await controller.Download(InstanceId, ManagedCertId, "pfx");
        }

        #endregion

        #region Fixtures

        private static void AssertCertificateReturned(IActionResult result)
        {
            Assert.IsInstanceOfType<FileContentResult>(result, $"expected the certificate, got {Describe(result)}");
            CollectionAssert.AreEqual(CertificateBytes, ((FileContentResult)result).FileContents);
        }

        private static void AssertProblem(IActionResult result, int expectedStatusCode, string expectedDetail)
        {
            Assert.IsInstanceOfType<ObjectResult>(result, $"expected a problem response, got {Describe(result)}");

            var objectResult = (ObjectResult)result;
            Assert.AreEqual(expectedStatusCode, objectResult.StatusCode, Describe(result));

            var problem = objectResult.Value as ProblemDetails;
            Assert.IsNotNull(problem);
            StringAssert.Contains(problem!.Detail, expectedDetail);
        }

        private static void AssertUnauthorized(IActionResult result, string expectedDetail = null)
        {
            Assert.IsInstanceOfType<ObjectResult>(result, $"expected a refusal, got {Describe(result)}");

            var objectResult = (ObjectResult)result;
            Assert.AreEqual(StatusCodes.Status401Unauthorized, objectResult.StatusCode);

            if (expectedDetail != null)
            {
                var problem = objectResult.Value as ProblemDetails;
                Assert.IsNotNull(problem);
                StringAssert.Contains(problem!.Detail, expectedDetail);
            }
        }

        private static string Describe(IActionResult result)
        {
            return result is ObjectResult o && o.Value is ProblemDetails p
                ? $"{result.GetType().Name} ({o.StatusCode}): {p.Detail}"
                : result.GetType().Name;
        }

        /// <summary>
        /// The certificate the instance holds, with identifiers the domain restriction cases turn on.
        /// </summary>
        private static ManagedCertificate TestCertificate()
        {
            return new ManagedCertificate
            {
                Id = ManagedCertId,
                InstanceId = InstanceId,
                DateRenewed = DateTimeOffset.UtcNow.AddDays(-1),
                CertificateThumbprintHash = "abc123",
                RequestConfig = new CertRequestConfig
                {
                    PrimaryDomain = "www.example.com",
                    SubjectAlternativeNames = ["api.example.com"]
                }
            };
        }

        private static ClaimsPrincipal ApiTokenPrincipal()
        {
            return new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Sid, "sp-consumer"),
                    new Claim(ApiKeyAuthenticationDefaults.ApiClientIdClaimType, "client-id")
                ],
                ApiKeyAuthenticationDefaults.AuthenticationScheme));
        }

        /// <summary>
        /// The shared managed instance service principal, which the hub joining credentials belong to.
        /// </summary>
        private static ClaimsPrincipal JoiningPrincipal()
        {
            return new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Sid, AccessControlConfig.ManagedInstanceSecurityPrincipalId),
                    new Claim(ApiKeyAuthenticationDefaults.ApiClientIdClaimType, "joining-client-id")
                ],
                ApiKeyAuthenticationDefaults.AuthenticationScheme));
        }

        /// <summary>
        /// A backend which answers the access questions the endpoint asks, and serves the certificate.
        /// </summary>
        /// <param name="domainRestriction">Domain Match rule on the authorizing role, whichever principal is being evaluated, or null for none.</param>
        /// <param name="grantsDownload">Whether the caller's own roles grant certificate download.</param>
        /// <param name="grantsJoin">Whether the caller's own roles grant hub joining.</param>
        /// <param name="instancePrincipalMayDownload">Whether the instance's own principal may download this certificate.</param>
        private static Mock<ICertifyInternalApiClient> CreateClient(
            string domainRestriction,
            bool grantsDownload,
            bool grantsJoin = false,
            bool instancePrincipalMayDownload = false)
        {
            var client = new Mock<ICertifyInternalApiClient>();

            var authorizingRole = new AssignedRole
            {
                Id = "ar-1",
                RoleId = StandardRoles.CertificateConsumer.Id,
                SecurityPrincipalId = "sp-consumer",
                IncludedResources = domainRestriction == null
                    ? []
                    : [new Resource { Id = "res-1", ResourceType = ResourceTypes.Domain, Identifier = domainRestriction }]
            };

            var downloadScope = new ResourceAccessScope { HasAccess = true, AuthorizingRoles = [authorizingRole] };

            // answered as the access control store answers it: a check naming the certificate's tags and identifiers is
            // evaluated against the authorizing role, one without them only asks whether the action is held
            bool Permits(AccessCheck check, bool holdsAction)
                => holdsAction
                    && (check.ResourceTags == null && check.ResourceIdentifiers == null
                        || ResourceAccess.IsResourcePermitted(downloadScope, check.ResourceTags, check.ResourceIdentifiers));

            client.Setup(c => c.CheckSecurityPrincipalHasAccess(
                    It.Is<AccessCheck>(a => a.ResourceActionId == StandardResourceActions.CertificateDownload
                        && a.SecurityPrincipalId != "instance-sp"),
                    It.IsAny<AuthContext>()))
                .ReturnsAsync((AccessCheck check, AuthContext _) => Permits(check, grantsDownload));

            client.Setup(c => c.CheckSecurityPrincipalHasAccess(
                    It.Is<AccessCheck>(a => a.ResourceActionId == StandardResourceActions.ManagementHubInstanceJoin),
                    It.IsAny<AuthContext>()))
                .ReturnsAsync(grantsJoin);

            // the instance's own principal, asked about this specific certificate on the subscription route
            client.Setup(c => c.CheckSecurityPrincipalHasAccess(
                    It.Is<AccessCheck>(a => a.SecurityPrincipalId == "instance-sp"
                        && a.ResourceActionId == StandardResourceActions.CertificateDownload),
                    It.IsAny<AuthContext>()))
                .ReturnsAsync((AccessCheck check, AuthContext _) => Permits(check, instancePrincipalMayDownload));

            client.Setup(c => c.EvaluateAccessScope(It.IsAny<AccessCheck>(), It.IsAny<AuthContext>()))
                .ReturnsAsync(new ResourceAccessScope
                {
                    HasAccess = true,
                    IsUnrestricted = true,
                    AuthorizingRoles = [authorizingRole]
                });

            client.Setup(c => c.GetHubManagedInstance(InstanceId, It.IsAny<AuthContext>()))
                .ReturnsAsync(new ManagedInstanceInfo
                {
                    Id = InstanceId,
                    InstanceId = InstanceId,
                    SecurityPrincipalId = "instance-sp",
                    RequestAuthSecretHash = ManagedInstanceRequestAuth.DeriveSecretHash(InstanceSecret)
                });

            client.Setup(c => c.GetHubItemTags(TaggedItemTypes.ManagedCertificate, ManagedCertId, It.IsAny<AuthContext>()))
                .ReturnsAsync(new List<TagSummary>());

            return client;
        }

        /// <summary>
        /// A backend where the caller's certificate download role is scoped to the production environment tag, and
        /// the certificate carries the given environment tag. The download check is answered the way the access
        /// control store answers it: the tag scope is applied when the check carries the certificate's tags, and an
        /// action-level check without them succeeds on any role granting the action.
        /// </summary>
        private static Mock<ICertifyInternalApiClient> CreateTagScopedClient(string certificateTag)
        {
            var client = CreateClient(domainRestriction: null, grantsDownload: true);

            var tagScopedScope = new ResourceAccessScope
            {
                HasAccess = true,
                AuthorizingRoles =
                [
                    new AssignedRole
                    {
                        Id = "ar-1",
                        RoleId = StandardRoles.CertificateConsumer.Id,
                        SecurityPrincipalId = "sp-consumer",
                        ScopedTags = [new TagScope { CategoryKey = "environment", Value = "production" }]
                    }
                ]
            };

            client.Setup(c => c.CheckSecurityPrincipalHasAccess(
                    It.Is<AccessCheck>(a => a.ResourceActionId == StandardResourceActions.CertificateDownload
                        && a.SecurityPrincipalId == "sp-consumer"),
                    It.IsAny<AuthContext>()))
                .ReturnsAsync((AccessCheck check, AuthContext _) =>
                    check.ResourceTags == null || ResourceAccess.IsResourceInScope(tagScopedScope, check.ResourceTags));

            client.Setup(c => c.GetHubItemTags(TaggedItemTypes.ManagedCertificate, ManagedCertId, It.IsAny<AuthContext>()))
                .ReturnsAsync(new List<TagSummary> { new() { CategoryKey = "environment", Value = certificateTag } });

            return client;
        }

        private const string InstanceSecret = "instance-request-auth-secret";

        /// <summary>
        /// What the instance holding the certificate is doing when the hub asks it for the certificate
        /// </summary>
        private enum SourceState
        {
            /// <summary>Connected and holds the certificate</summary>
            Available,
            /// <summary>Connected but holds no certificate with the requested id</summary>
            CertificateMissing,
            /// <summary>Registered with the hub but not connected</summary>
            NotConnected,
            /// <summary>Not registered with the hub at all</summary>
            NotRegistered,
            /// <summary>Connected, but does not reply</summary>
            NoResponse,
            /// <summary>Connected and returns the certificate details, but does not reply when asked for the export</summary>
            ExportNoResponse
        }

        /// <summary>
        /// The command result an instance holding the certificate gives
        /// </summary>
        private static InstanceCommandResult InstanceReply(InstanceCommandRequest cmd, bool holdsCertificate = true)
        {
            return new InstanceCommandResult
            {
                CommandId = cmd.CommandId,
                CommandType = cmd.CommandType,
                Value = cmd.CommandType switch
                {
                    ManagementHubCommands.GetManagedItem => Serialize(holdsCertificate ? TestCertificate() : null),
                    ManagementHubCommands.ExportCertificate => Serialize(
                        new Models.Config.ActionResult<byte[]>("OK", true) { Result = CertificateBytes }),
                    _ => null
                }
            };
        }

        /// <summary>
        /// The endpoint reaches the instance holding the certificate through ManagementAPI. For an available source,
        /// pointing the state provider's hub instance id at the instance under test routes those commands to the
        /// in-process manager, which is where the certificate is served from below. Any other source is a remote
        /// instance, reached (or not) through its hub connection.
        /// </summary>
        private static CertificateController CreateController(
            ICertifyInternalApiClient client,
            ClaimsPrincipal caller,
            bool signRequest = false,
            SourceState source = SourceState.Available)
        {
            var isInProcess = source is SourceState.Available or SourceState.CertificateMissing;

            var certifyManager = new Mock<Certify.Management.ICertifyManager>();
            certifyManager.Setup(m => m.PerformHubCommandWithResult(It.IsAny<InstanceCommandRequest>()))
                .ReturnsAsync((InstanceCommandRequest cmd) => InstanceReply(cmd, holdsCertificate: source != SourceState.CertificateMissing));
            certifyManager.Setup(m => m.GetHubManagedInstance(InstanceId))
                .ReturnsAsync(source == SourceState.NotRegistered ? null : new ManagedInstanceInfo { Id = InstanceId, InstanceId = InstanceId });

            var stateProvider = new Mock<IInstanceManagementStateProvider>();
            stateProvider.Setup(s => s.GetManagementHubInstanceId()).Returns(isInProcess ? InstanceId : "hub-instance");

            var isConnected = source is SourceState.NoResponse or SourceState.ExportNoResponse;
            stateProvider.Setup(s => s.GetConnectionIdForInstance(InstanceId)).Returns(isConnected ? "conn-1" : null);
            stateProvider.Setup(s => s.ConsumeAwaitedCommandResult(It.IsAny<InstanceCommandRequest>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((InstanceCommandRequest cmd, TimeSpan? _, CancellationToken _) =>
                    source == SourceState.ExportNoResponse && cmd.CommandType == ManagementHubCommands.GetManagedItem
                        ? InstanceReply(cmd)
                        : null);

            var hubClients = new Mock<IHubClients<IInstanceManagementHub>>();
            hubClients.Setup(c => c.Client("conn-1")).Returns(Mock.Of<IInstanceManagementHub>());

            var hubContext = new Mock<IHubContext<InstanceManagementHub, IInstanceManagementHub>>();
            hubContext.SetupGet(h => h.Clients).Returns(hubClients.Object);

            var mgmtApi = new ManagementAPI(
                stateProvider.Object,
                hubContext.Object,
                certifyManager.Object,
                NullLogger<ManagementAPI>.Instance);

            var controller = new CertificateController(NullLogger<CertificateController>.Instance, client, mgmtApi, new TempCertificateDownloadStore())
            {
                ControllerContext = new ControllerContext { HttpContext = CreateRequestContext(caller, signRequest, client) }
            };

            return controller;
        }

        private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Certify.Shared.JsonOptions.DefaultJsonSerializerOptions);

        private static DefaultHttpContext CreateRequestContext(ClaimsPrincipal caller, bool signRequest, ICertifyInternalApiClient client)
        {
            var path = $"/api/v1/certificate/{InstanceId}/download/{ManagedCertId}/pfx";

            var context = new DefaultHttpContext { User = caller };
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = path;

            var services = new ServiceCollection();
            services.AddSingleton(new ManagedInstanceRequestAuthValidator(client, NullLogger<ManagedInstanceRequestAuthValidator>.Instance));
            services.AddProblemDetailsFactory();
            context.RequestServices = services.BuildServiceProvider();

            if (signRequest)
            {
                var timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var bodyHash = ManagedInstanceRequestAuth.ComputeBodyHash([]);

                context.Request.Headers[ManagedInstanceRequestAuth.HubAssignedIdHeaderName] = InstanceId;
                context.Request.Headers[ManagedInstanceRequestAuth.TimestampHeaderName] = timestamp;
                context.Request.Headers[ManagedInstanceRequestAuth.SignatureHeaderName] =
                    ManagedInstanceRequestAuth.ComputeSignatureFromSecret(InstanceSecret, InstanceId, timestamp, HttpMethods.Get, path, bodyHash);
                context.Items[ManagedInstanceRequestAuth.CachedBodyHashItemKey] = bodyHash;
            }

            return context;
        }

        #endregion
    }
}
