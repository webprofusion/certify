using System.Collections.Generic;
using System.Threading.Tasks;
using Certify.Client;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Core.Tests.Unit
{
    /// <summary>
    /// The default admin password is public knowledge, so the hub API issues no tokens for it. These cover the sign in
    /// endpoint requiring it to be changed, and refusing to continue a sign in for a disabled principal.
    /// </summary>
    [TestClass]
    public class DefaultPasswordSignInTests
    {
        private const string TestUserId = "sp-1";
        private const string NewPassword = "a-replacement-password";

        private static IConfiguration CreateConfig()
        {
            return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:secret"] = "unit-test-signing-secret-value-which-is-long-enough",
                ["JwtSettings:issuer"] = "Certify.Server.Hub.Api",
                ["JwtSettings:authTokenExpirationInMinutes"] = "20",
                ["JwtSettings:refreshTokenExpirationInMinutes"] = "600"
            }).Build();
        }

        private static AuthController CreateController(Mock<ICertifyInternalApiClient> client)
        {
            return new AuthController(
                NullLogger<AuthController>.Instance,
                client.Object,
                CreateConfig(),
                new MemoryCache(new MemoryCacheOptions()))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        private static Mock<ICertifyInternalApiClient> CreateClient(bool isPasswordChangeRequired, bool isPasswordUpdateAccepted = true)
        {
            var client = new Mock<ICertifyInternalApiClient>(MockBehavior.Loose);

            client.Setup(c => c.ValidateSecurityPrincipalPassword(It.IsAny<SecurityPrincipalPasswordCheck>(), It.IsAny<AuthContext>()))
                .ReturnsAsync(new SecurityPrincipalCheckResponse
                {
                    IsSuccess = true,
                    IsPasswordChangeRequired = isPasswordChangeRequired,
                    SecurityPrincipal = new SecurityPrincipal { Id = TestUserId, Username = "admin" }
                });

            client.Setup(c => c.UpdateSecurityPrincipalPassword(It.IsAny<SecurityPrincipalPasswordUpdate>(), It.IsAny<AuthContext>()))
                .ReturnsAsync(new Certify.Models.Config.ActionResult { IsSuccess = isPasswordUpdateAccepted });

            client.Setup(c => c.GetSecurityPrincipalRoleStatus(It.IsAny<string>(), It.IsAny<AuthContext>()))
                .ReturnsAsync(new RoleStatus());

            return client;
        }

        private static AuthResponse GetAuthResponse(IActionResult result)
        {
            var ok = result as OkObjectResult;
            Assert.IsNotNull(ok, "An OK response carrying the auth response is expected.");

            var response = ok.Value as AuthResponse;
            Assert.IsNotNull(response);

            return response;
        }

        [TestMethod]
        public async Task Login_IssuesNoTokens_WhenTheDefaultPasswordIsUsed()
        {
            var client = CreateClient(isPasswordChangeRequired: true);
            var controller = CreateController(client);

            var response = GetAuthResponse(await controller.Login(new AuthRequest { Username = "admin", Password = AccessControlConfig.DefaultAdminPassword }));

            Assert.IsFalse(response.IsSuccess);
            Assert.IsTrue(response.IsPasswordChangeRequired);
            Assert.AreEqual(string.Empty, response.AccessToken, "No access token may be issued for the default password.");
            Assert.AreEqual(string.Empty, response.RefreshToken, "No refresh token may be issued for the default password.");
            Assert.IsNull(response.SecurityPrincipal);

            client.Verify(c => c.UpdateSecurityPrincipalPassword(It.IsAny<SecurityPrincipalPasswordUpdate>(), It.IsAny<AuthContext>()), Times.Never);
        }

        [TestMethod]
        public async Task Login_ChangesThePasswordAndSignsIn_WhenANewPasswordIsSupplied()
        {
            var client = CreateClient(isPasswordChangeRequired: true);
            var controller = CreateController(client);

            var response = GetAuthResponse(await controller.Login(new AuthRequest { Username = "admin", Password = AccessControlConfig.DefaultAdminPassword, NewPassword = NewPassword }));

            Assert.IsTrue(response.IsSuccess);
            Assert.IsFalse(response.IsPasswordChangeRequired);
            Assert.IsFalse(string.IsNullOrEmpty(response.AccessToken));
            Assert.IsFalse(string.IsNullOrEmpty(response.RefreshToken));

            // the change is made as the user themselves, confirming the password they signed in with
            client.Verify(
                c => c.UpdateSecurityPrincipalPassword(
                    It.Is<SecurityPrincipalPasswordUpdate>(u => u.SecurityPrincipalId == TestUserId && u.Password == AccessControlConfig.DefaultAdminPassword && u.NewPassword == NewPassword),
                    It.Is<AuthContext>(a => a.UserId == TestUserId)),
                Times.Once);
        }

        [TestMethod]
        public async Task Login_IssuesNoTokens_WhenTheNewPasswordIsRefused()
        {
            var client = CreateClient(isPasswordChangeRequired: true, isPasswordUpdateAccepted: false);
            var controller = CreateController(client);

            var response = GetAuthResponse(await controller.Login(new AuthRequest { Username = "admin", Password = AccessControlConfig.DefaultAdminPassword, NewPassword = "short" }));

            Assert.IsFalse(response.IsSuccess);
            Assert.IsTrue(response.IsPasswordChangeRequired);
            Assert.AreEqual(string.Empty, response.AccessToken);
        }

        [TestMethod]
        public async Task Login_IgnoresANewPassword_WhenNoChangeIsRequired()
        {
            var client = CreateClient(isPasswordChangeRequired: false);
            var controller = CreateController(client);

            var response = GetAuthResponse(await controller.Login(new AuthRequest { Username = "admin", Password = "correct-horse", NewPassword = NewPassword }));

            Assert.IsTrue(response.IsSuccess);

            client.Verify(c => c.UpdateSecurityPrincipalPassword(It.IsAny<SecurityPrincipalPasswordUpdate>(), It.IsAny<AuthContext>()), Times.Never, "Sign in is not a way to change a password which does not have to be changed.");
        }

        [TestMethod]
        public async Task Refresh_IsRefused_OnceThePrincipalIsDisabled()
        {
            var client = CreateClient(isPasswordChangeRequired: false);
            var controller = CreateController(client);

            var signedIn = GetAuthResponse(await controller.Login(new AuthRequest { Username = "admin", Password = "correct-horse" }));

            client.Setup(c => c.GetSecurityPrincipals(It.IsAny<AuthContext>()))
                .ReturnsAsync(new List<SecurityPrincipal> { new SecurityPrincipal { Id = TestUserId, Username = "admin", IsDisabled = true } });

            var result = await controller.Refresh(signedIn.RefreshToken);

            Assert.IsInstanceOfType(result, typeof(UnauthorizedResult), "A sign in must not be continued for a disabled principal.");
        }
    }
}
