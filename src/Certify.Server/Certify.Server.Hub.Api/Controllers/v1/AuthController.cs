using System.Security.Claims;
using System.Text.Json;
using Certify.Client;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.Middleware;
using Certify.Server.Hub.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;

namespace Certify.Server.Hub.Api.Controllers
{
    /// <summary>
    /// Provides auth related operations
    /// </summary>
    [ApiController]
    [Route("api/v1/[controller]")]
    public partial class AuthController : ApiControllerBase
    {
        private readonly ILogger<AuthController> _logger;
        private readonly ICertifyInternalApiClient _client;
        private IConfiguration _config;

        private readonly IMemoryCache _memoryCache;

        /// <summary>
        /// Controller for Auth operations
        /// </summary>
        /// <param name="logger"></param>
        /// <param name="client"></param>
        /// <param name="config"></param>
        /// <param name="memoryCache"></param>
        public AuthController(ILogger<AuthController> logger, ICertifyInternalApiClient client, IConfiguration config, IMemoryCache memoryCache)
        {
            _logger = logger;
            _client = client;
            _config = config;

            _memoryCache = memoryCache;
        }

        /// <summary>
        /// Operations to check current auth status for the given presented authentication tokens
        /// </summary>
        /// <returns></returns>
        [AuthorizedApi]
        [NoResourceActionRequired("Reports whether the presented credentials authenticate, which is the whole purpose of the endpoint. It returns no data.")]
        [HttpGet]
        [Route("status")]
        public async Task<IActionResult> CheckAuthStatus()
        {
            return await Task.FromResult(new OkResult());
        }

        /// <summary>
        /// Strip credential material from a security principal before it is returned in an API response.
        /// The backend already clears the stored password hash, this is the boundary check so that a principal
        /// built or fetched by any other route cannot leak a hash or a generated password to the caller.
        /// </summary>
        private static SecurityPrincipal? WithoutCredentials(SecurityPrincipal? principal)
        {
            if (principal != null)
            {
                principal.Password = null;
            }

            return principal;
        }

        private const string RefreshTokenCacheKeyPrefix = "RefreshToken_";

        /// <summary>
        /// Marker retained after a refresh token is redeemed, so that a second presentation of the same token is
        /// recognised as reuse rather than looking identical to an unknown or expired token.
        /// </summary>
        private const string RedeemedRefreshTokenCacheKeyPrefix = "RefreshTokenRedeemed_";

        private TimeSpan RefreshTokenLifetime
        {
            get
            {
                var refreshTokenExpiryMinutes = int.Parse(_config["JwtSettings:refreshTokenExpirationInMinutes"] ?? "600");
                return new TimeSpan(0, refreshTokenExpiryMinutes, 0);
            }
        }

        private void CacheRefreshToken(string userId, string refreshToken)
        {
            _memoryCache.Set(RefreshTokenCacheKeyPrefix + refreshToken, userId, RefreshTokenLifetime);
        }

        /// <summary>
        /// Invalidate a refresh token so it cannot be redeemed again, and remember that it was redeemed for the
        /// remainder of its original lifetime so reuse can be detected.
        /// </summary>
        private void ConsumeRefreshToken(string refreshToken, string userId)
        {
            _memoryCache.Remove(RefreshTokenCacheKeyPrefix + refreshToken);
            _memoryCache.Set(RedeemedRefreshTokenCacheKeyPrefix + refreshToken, userId, RefreshTokenLifetime);
        }

        /// <summary>
        /// Perform login using username and password
        /// </summary>
        /// <remarks>
        /// Rejected outright when the hub is configured for external (OIDC) sign in only, see <see cref="Services.AuthSettings"/>.
        /// </remarks>
        /// <param name="login">Login credentials</param>
        /// <returns>Response contains access token and refresh token for API operations.</returns>
        [HttpPost]
        [Route("login")]
        [EnableRateLimiting(RateLimitingExtension.AuthPolicy)]
        [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
        public async Task<IActionResult> Login(AuthRequest login)
        {
            if (!Services.AuthSettings.IsPasswordLoginEnabled(_config))
            {
                // Reported as a failed login rather than a 404, so that an older client or a UI which still shows the
                // sign in form gets a message explaining why the credentials were not accepted.
                _logger.LogWarning("Username/password login attempted while password login is disabled for this hub.");

                return Problem(
                    type: "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                    title: "Login Failed",
                    detail: "Username and password sign in is disabled for this hub. Sign in using a configured single sign on provider.",
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            // check users login, if valid issue new JWT access token and refresh token based on their identity
            var validation = await _client.ValidateSecurityPrincipalPassword(new SecurityPrincipalPasswordCheck() { Username = login.Username, Password = login.Password }, CurrentAuthContext);

            if (validation.IsSuccess && validation.SecurityPrincipal != null)
            {
                if (validation.IsPasswordChangeRequired)
                {
                    // The default password was used. No tokens are issued for it: the same request has to carry
                    // its replacement, so the account cannot be used at all until the password has been changed.
                    var passwordChange = await ChangeRequiredPassword(validation.SecurityPrincipal, login);

                    if (passwordChange != null)
                    {
                        return Ok(passwordChange);
                    }
                }

                var jwt = new Hub.Api.Services.JwtService(_config);

                var refreshToken = jwt.GenerateRefreshToken();

                CacheRefreshToken(validation.SecurityPrincipal.Id, refreshToken);

                var jwtExpiryMinutes = double.Parse(_config["JwtSettings:authTokenExpirationInMinutes"] ?? "20");
                var newJwt = jwt.GenerateSecurityToken(validation.SecurityPrincipal.Id, jwtExpiryMinutes);

                var authContext = new AuthContext
                {
                    UserId = validation.SecurityPrincipal.Id,
                    Token = newJwt
                };

                var authResponse = new AuthResponse
                {
                    IsSuccess = true,
                    Detail = "OK",
                    AccessToken = newJwt,
                    RefreshToken = refreshToken,
                    SecurityPrincipal = WithoutCredentials(validation.SecurityPrincipal),
                    RoleStatus = await _client.GetSecurityPrincipalRoleStatus(validation.SecurityPrincipal.Id, authContext)
                };

                return Ok(authResponse);
            }
            else
            {
                //return Unauthorized("Invalid username or password");
                return Problem(
                   type: "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                   title: "Login Failed",
                   detail: "Invalid username or password",
                   statusCode: StatusCodes.Status401Unauthorized);

            }
        }

        /// <summary>
        /// Replace a password which has to be changed with the new one supplied in the login request.
        /// </summary>
        /// <returns>null when the password was changed, otherwise the response telling the caller a change is required</returns>
        private async Task<AuthResponse?> ChangeRequiredPassword(SecurityPrincipal principal, AuthRequest login)
        {
            if (string.IsNullOrEmpty(login.NewPassword))
            {
                return new AuthResponse
                {
                    IsSuccess = false,
                    IsPasswordChangeRequired = true,
                    Detail = "The default password must be changed before you can sign in."
                };
            }

            var updated = await _client.UpdateSecurityPrincipalPassword(
                new SecurityPrincipalPasswordUpdate(principal.Id, login.Password, login.NewPassword),
                new AuthContext { UserId = principal.Id });

            if (updated?.IsSuccess == true)
            {
                _logger.LogInformation("The default password for security principal {userId} was changed at sign in.", principal.Id);
                return null;
            }

            return new AuthResponse
            {
                IsSuccess = false,
                IsPasswordChangeRequired = true,
                Detail = $"The new password was not accepted. It must be at least {AccessControlConfig.MinimumPasswordLength} characters and cannot be the default password."
            };
        }

        /// <summary>
        /// Refresh users current auth token using refresh token
        /// </summary>
        /// <remarks>
        /// Deliberately reachable without an access token: a caller refreshes precisely because the one it holds
        /// has expired, so requiring a valid one would make the endpoint useless. The refresh token itself is the
        /// credential, and it is single use.
        /// </remarks>
        /// <param name="refreshToken"></param>
        /// <returns></returns>
        [AllowAnonymous]
        [HttpPost]
        [Route("refresh")]
        [EnableRateLimiting(RateLimitingExtension.TokenRefreshPolicy)]
        [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
        public async Task<IActionResult> Refresh(string refreshToken)
        {
            try
            {
                // validate token and issue new one
                if (_memoryCache.TryGetValue(RefreshTokenCacheKeyPrefix + refreshToken, out string? userId))
                {
                    // we have a valid refresh token, refresh and auth user

                    // Retire the presented token before issuing a replacement. Without this a captured refresh token
                    // stays redeemable for its full lifetime, no matter how many times it has already been used.
                    ConsumeRefreshToken(refreshToken, userId!);

                    var spList = await _client.GetSecurityPrincipals(CurrentAuthContext);
                    var sp = spList.Single(s => s.Id == userId);

                    if (sp.IsDisabled)
                    {
                        _logger.LogWarning("Refresh token presented for disabled security principal {userId}.", userId);
                        return Unauthorized();
                    }

                    var jwtExpiryMinutes = double.Parse(_config["JwtSettings:authTokenExpirationInMinutes"] ?? "20");
                    var jwt = new Hub.Api.Services.JwtService(_config);
                    var newJwt = jwt.GenerateSecurityToken(sp.Id, jwtExpiryMinutes);

                    var newRefreshToken = jwt.GenerateRefreshToken();

                    CacheRefreshToken(sp.Id, newRefreshToken);

                    var authContext = new AuthContext
                    {
                        UserId = sp.Id,
                        Token = newJwt
                    };

                    var authResponse = new AuthResponse
                    {
                        IsSuccess = true,
                        Detail = "OK",
                        AccessToken = newJwt,
                        RefreshToken = newRefreshToken,
                        SecurityPrincipal = WithoutCredentials(sp),
                        RoleStatus = await _client.GetSecurityPrincipalRoleStatus(sp.Id, authContext)
                    };

                    return Ok(authResponse);
                }
                else
                {
                    if (_memoryCache.TryGetValue(RedeemedRefreshTokenCacheKeyPrefix + refreshToken, out string? redeemedByUserId))
                    {
                        // A token which has already been redeemed is being presented again. Either the holder replayed
                        // it, or it was captured and used by someone else, so it is worth surfacing rather than being
                        // reported as an ordinary expired token.
                        _logger.LogWarning("Refresh token reuse detected for security principal {userId}. The token had already been redeemed and is no longer valid.", redeemedByUserId);
                    }

                    // no valid refresh token found
                    return Unauthorized();
                }
            }
            catch
            {
                return Unauthorized();
            }
        }

        /// <summary>
        /// Initiate OIDC login flow
        /// </summary>
        /// <param name="provider">OIDC provider identifier</param>
        /// <param name="returnUrl">URL to return to after authentication</param>
        /// <returns>Authorization URL for client redirect</returns>
        [HttpGet]
        [Route("oidc/login")]
        [EnableRateLimiting(RateLimitingExtension.AuthPolicy)]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(OidcLoginResponse))]
        public async Task<IActionResult> BeginOidcLogin(string? provider = "default", string? returnUrl = null)
        {
            try
            {
                var oidcConfig = await GetOidcProviderWithSecret(provider);
                if (oidcConfig == null)
                {
                    return BadRequest($"OIDC provider '{provider}' not configured");
                }

                // only fetch discovery when the authorize endpoint has not been configured explicitly
                var discovery = string.IsNullOrWhiteSpace(oidcConfig.AuthorizeEndpoint)
                    ? await OidcSignIn.GetConfigurationManager(oidcConfig).GetConfigurationAsync(HttpContext.RequestAborted)
                    : null;

                var authorizationEndpoint = OidcSignIn.GetAuthorizationEndpoint(oidcConfig, discovery);

                // Generate state, nonce and PKCE verifier for security
                var state = GenerateSecureToken();
                var nonce = GenerateSecureToken();
                var codeVerifier = OidcSignIn.CreateCodeVerifier();

                // Store them for validation when the callback arrives
                _memoryCache.Set($"oidc_state_{state}", JsonSerializer.Serialize(new OidcState
                {
                    Provider = provider ?? string.Empty,
                    Nonce = nonce,
                    CodeVerifier = codeVerifier,
                    ReturnUrl = returnUrl,
                    Timestamp = DateTimeOffset.UtcNow
                }), TimeSpan.FromMinutes(2));

                var authUrl = OidcSignIn.BuildAuthorizationUrl(oidcConfig, authorizationEndpoint, state, nonce, OidcSignIn.CreateCodeChallenge(codeVerifier));

                return Ok(new OidcLoginResponse { AuthUrl = authUrl, State = state });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initiating OIDC login for provider {Provider}", provider);
                return StatusCode(500, "Failed to initiate OIDC login");
            }
        }

        /// <summary>
        /// Handle OIDC callback and complete authentication
        /// </summary>
        /// <param name="msg">Authorization code, state, or error returned to the redirect URI by the OIDC provider</param>
        /// <returns>Authentication result</returns>
        [HttpPost]
        [Route("oidc/login-callback")]
        [EnableRateLimiting(RateLimitingExtension.AuthPolicy)]
        [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(AuthResponse))]
        public async Task<IActionResult> CompleteOidcLogin([FromBody] OidcCallbackBody msg)
        {
            try
            {

                // Only non-secret fields are logged. The callback body carries the authorization code, and this log is
                // written to file and retained, so it must not be destructured wholesale.
                _logger.LogInformation(
                    "OIDC authentication CompleteOidcLogin: state {state}, has code: {hasCode}",
                    msg.state,
                    !string.IsNullOrEmpty(msg.code));

                // Handle OIDC errors
                if (!string.IsNullOrEmpty(msg.error))
                {
                    _logger.LogWarning("OIDC authentication error: {Error} - {Description}", msg.error, msg.error_description);
                    return BadRequest(new AuthResponse
                    {
                        IsSuccess = false,
                        Detail = msg.error_description ?? msg.error
                    });
                }

                // Validate state parameter
                if (string.IsNullOrEmpty(msg.state))
                {
                    _logger.LogWarning("OIDC authentication error: callback body message missing state");
                    return BadRequest(new AuthResponse { IsSuccess = false, Detail = "missing_state" });
                }

                var stateJson = _memoryCache.Get($"oidc_state_{msg.state}") as string;

                if (string.IsNullOrEmpty(stateJson))
                {
                    _logger.LogWarning("OIDC authentication error: callback body message missing state");
                    return BadRequest(new AuthResponse { IsSuccess = false, Detail = "invalid_state" });
                }
                else
                {
                    // cleanup used state
                    _memoryCache.Remove($"oidc_state_{msg.state}");
                }

                var oidcState = JsonSerializer.Deserialize<OidcState>(stateJson);
                if (oidcState == null || oidcState.Timestamp.AddMinutes(10) < DateTimeOffset.UtcNow)
                {
                    return BadRequest(new OidcCallbackResponse { Success = false, Error = "expired_state" });
                }

                var oidcConfig = await GetOidcProviderWithSecret(oidcState.Provider);
                if (oidcConfig == null)
                {
                    return BadRequest(new AuthResponse { IsSuccess = false, Detail = "invalid_provider" });
                }

                if (string.IsNullOrEmpty(msg.code))
                {
                    return BadRequest(new AuthResponse { IsSuccess = false, Detail = "missing_code" });
                }

                var userClaims = await HandleAuthorizationCodeFlow(oidcConfig, msg.code, oidcState);

                if (userClaims == null)
                {
                    return BadRequest(new AuthResponse { IsSuccess = false, Detail = "authentication_failed" });
                }

                // Create or validate user in your system
                var authResult = await ProcessUserAuthentication(userClaims, oidcState.Provider);

                return authResult.IsSuccess ? Ok(authResult) : BadRequest(authResult);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error completing OIDC login");
                return StatusCode(500, new AuthResponse { IsSuccess = false, Detail = "internal_error" });
            }
        }

        private async Task<OidcProviderConfig?> GetOidcProviderWithSecret(string? provider)
        {
            return await _client.GetOidcProviderWithSecret(provider, CurrentAuthContext);
        }

        private static readonly HttpClient _tokenHttpClient = new HttpClient();

        private async Task<ClaimsPrincipal?> HandleAuthorizationCodeFlow(OidcProviderConfig config, string code, OidcState oidcState)
        {
            var configManager = OidcSignIn.GetConfigurationManager(config);
            var discovery = await configManager.GetConfigurationAsync(HttpContext.RequestAborted);

            // Exchange code for tokens
            var tokenResponse = await _tokenHttpClient.PostAsync(
                OidcSignIn.GetTokenEndpoint(config, discovery),
                new FormUrlEncodedContent(OidcSignIn.CreateTokenRequest(config, code, oidcState.CodeVerifier)),
                HttpContext.RequestAborted);

            if (!tokenResponse.IsSuccessStatusCode)
            {
                var tokenError = OidcSignIn.DescribeTokenError(await tokenResponse.Content.ReadAsStringAsync(HttpContext.RequestAborted));
                _logger.LogError("Token exchange failed: {StatusCode} {TokenError}", tokenResponse.StatusCode, tokenError ?? "(no OAuth error in response)");
                return null;
            }

            var tokenJson = await tokenResponse.Content.ReadAsStringAsync();
            var tokenData = JsonSerializer.Deserialize<JsonElement>(tokenJson);

            if (!tokenData.TryGetProperty("id_token", out var idTokenElement))
            {
                _logger.LogError("No id_token in token response");
                return null;
            }

            try
            {
                return OidcSignIn.ValidateIdToken(config, discovery, idTokenElement.GetString()!, oidcState.Nonce);
            }
            catch (SecurityTokenSignatureKeyNotFoundException ex)
            {
                // the provider may have rolled its signing keys since discovery was cached, so the next attempt refetches them
                configManager.RequestRefresh();
                _logger.LogError(ex, "ID token validation failed");
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ID token validation failed");
                return null;
            }
        }

        private async Task<AuthResponse> ProcessUserAuthentication(ClaimsPrincipal claims, string provider)
        {
            // Extract user information from claims
            var email = claims.FindFirst(ClaimTypes.Email)?.Value ??
                       claims.FindFirst("email")?.Value;
            var name = claims.FindFirst(ClaimTypes.Name)?.Value ??
                      claims.FindFirst("name")?.Value;
            var subject = claims.FindFirst(ClaimTypes.NameIdentifier)?.Value ??
                         claims.FindFirst("sub")?.Value;

            // Entra only issues an email claim for users with a mail attribute, so fall back to their sign in name
            var signInName = claims.FindFirst("preferred_username")?.Value ??
                            claims.FindFirst(ClaimTypes.Upn)?.Value ??
                            claims.FindFirst("upn")?.Value;

            if (string.IsNullOrEmpty(subject))
            {
                throw new InvalidOperationException("No subject claim found in token");
            }

            // Create external identifier
            var externalId = $"{provider}:{subject}";

            // Check if user exists in your system by external identifier

            var spList = await _client.GetSecurityPrincipals(CurrentAuthContext);
            var sp = spList.SingleOrDefault(s => s.ExternalIdentifier == externalId && s.Provider == provider);

            // the username identifies a user at password sign in, so skip one already used by another principal
            var username = new[] { email, signInName }
                .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u) && !spList.Any(s => s.Id != sp?.Id && string.Equals(s.Username, u, StringComparison.OrdinalIgnoreCase)))
                ?? externalId;

            if (sp?.IsDisabled == true)
            {
                _logger.LogWarning("OIDC sign in attempted for disabled security principal {userId}.", sp.Id);
                return new AuthResponse { IsSuccess = false, Detail = "account_disabled" };
            }

            if (sp != null && sp.Username == externalId && username != externalId)
            {
                // users added before their token carried an email or sign in name were given the external identifier
                if (sp.Title == externalId)
                {
                    sp.Title = name ?? username;
                }

                sp.Username = username;
                sp.Email ??= email;

                var updated = await _client.UpdateSecurityPrincipal(sp, SystemAuthContext);
                if (!updated.IsSuccess)
                {
                    _logger.LogWarning("Failed to update username for OIDC user {PrincipalId}: {Message}", sp.Id, updated.Message);
                }
            }

            if (sp == null)
            {
                sp = new SecurityPrincipal
                {
                    Id = Guid.NewGuid().ToString(),
                    Username = username,
                    Email = email,
                    Title = name ?? username,
                    ExternalIdentifier = externalId,
                    Provider = provider,
                    IsBuiltIn = false,
                    PrincipalType = SecurityPrincipalType.User,
                    Password = Guid.NewGuid().ToString()
                };

                // If user does not exist, create a new user with no permissions
                var added = await _client.AddSecurityPrincipal(sp, SystemAuthContext);

                if (!added.IsSuccess)
                {
                    throw new InvalidOperationException("Failed to create user account");
                }
            }

            var jwtExpiryMinutes = double.Parse(_config["JwtSettings:authTokenExpirationInMinutes"] ?? "20");

            var jwt = new Hub.Api.Services.JwtService(_config);

            var accessToken = jwt.GenerateSecurityToken(sp.Id, jwtExpiryMinutes);
            var refreshToken = jwt.GenerateRefreshToken();
            CacheRefreshToken(sp.Id, refreshToken);

            return new AuthResponse
            {
                IsSuccess = true,
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                SecurityPrincipal = WithoutCredentials(sp),
                RoleStatus = await _client.GetSecurityPrincipalRoleStatus(sp.Id, new AuthContext { UserId = sp.Id, Token = accessToken })
            };
        }

        private static string GenerateSecureToken()
        {
            return Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                .Replace("+", "-").Replace("/", "_").Replace("=", "");
        }
    }
}
