using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Certify.ACME.Anvil;
using Certify.ACME.Anvil.Acme;
using Certify.ACME.Anvil.Acme.Resource;
using Certify.ACME.Anvil.Jws;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Providers;
using Certify.Models.Shared;
using Certify.Models.Shared.Validation;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.X509;

namespace Certify.Providers.ACME.Anvil
{

    public class AnvilACMEProviderSettings
    {
        /// <summary>
        /// ACME Directory URI
        /// </summary>
        public string AcmeBaseUri { get; set; }

        /// <summary>
        /// Base path for general service settings
        /// </summary>
        public string ServiceSettingsBasePath { get; set; }

        /// <summary>
        /// Directory path for legacy provider settings
        /// </summary>
        public string LegacySettingsPath { get; set; }

        /// <summary>
        /// User Agent name to use in http requests
        /// </summary>
        public string UserAgentName { get; set; } = "Certify Certificate Manager";

        /// <summary>
        /// Optionally allow ACME service to use an untrusted TLS certificate, e.g. internal CAs
        /// </summary>
        public bool AllowUntrustedTls { get; set; } = false;

        /// <summary>
        /// If set, customizes the ACME retry interval for operations such as polling order status where Retry After not supported by CA
        /// </summary>
        public int DefaultACMERetryIntervalSeconds { get; set; }

        /// <summary>
        /// If true, known/trusted issuers are loaded from system and may be used in cert chain build
        /// </summary>
        public bool EnableIssuerCache { get; set; } = false;

        /// <summary>
        /// If false, cert chain build will require known/trusted roots
        /// </summary>
        public bool AllowUnknownCARoots { get; set; } = true;

        public int HttpChallengePort { get; set; } = 80;
        public string HttpChallengePathSuffix { get; set; } = "/.well-known/acme-challenge/";

    }

    /// <summary>
    /// ACME Provider using Anvil https://github.com/webprofusion/anvil which is a fork based on https://github.com/fszlin/certes
    /// </summary>
    public class AnvilACMEProvider : IACMEClientProvider
    {
        private AcmeContext _acme;

        private Uri _serviceUri = null;

        private AnvilSettings _settings = null;
        private ConcurrentDictionary<string, IOrderContext> _currentOrders;
        private IdnMapping _idnMapping = new IdnMapping();
        private DateTimeOffset _lastInitDateTime = new DateTimeOffset();
        private readonly bool _newContactUseCurrentAccountKey = false;

        private AcmeHttpClient _httpClient;
        private LoggingHandler _loggingHandler;

        private ILog _log = null;

        private List<byte[]> _issuerCertCache = new List<byte[]>();

        private ACMECompatibilityMode _compatibilityMode = ACMECompatibilityMode.Standard;

        /// <summary>
        /// Standard ms to wait before attempting to check for an attempted challenge to be validated etc (e.g. an HTTP check or DNS lookup)
        /// </summary>

        private int _operationRetryWaitMS = 3000;

        /// <summary>
        /// Default output when finalizing a certificate download: pfx (single file container), pem (multiple files), all (pfx, pem etc)
        /// </summary>
        public string DefaultCertificateFormat { get; set; } = "pfx";

        /// <summary>
        /// Cache for last retrieved copy of ACME drectory info
        /// </summary>
        private AcmeDirectoryInfo _dir;

        private AnvilACMEProviderSettings _providerSettings = null;

        public AnvilACMEProvider(AnvilACMEProviderSettings providerSettings)
        {
            _providerSettings = providerSettings;
            _serviceUri = new Uri(providerSettings.AcmeBaseUri);

            // optionally 
            if (providerSettings.DefaultACMERetryIntervalSeconds > 0)
            {
                _operationRetryWaitMS = providerSettings.DefaultACMERetryIntervalSeconds * 1000;
                if (_operationRetryWaitMS < 1000)
                {
                    _operationRetryWaitMS = 1000;
                }
                else if (_operationRetryWaitMS > 20000)
                {
                    _operationRetryWaitMS = 20000;
                }
            }
        }

        public string GetProviderName() => "Anvil";

        public string GetAcmeBaseURI() => _serviceUri?.ToString();

        /// <summary>
        /// setup the basic settings before we init the acme context
        /// </summary>
        /// <param name="acmeDirectoryUrl"></param>
        private void PreInitAcmeContext()
        {
            _lastInitDateTime = DateTimeOffset.UtcNow;

            var httpHandler = new HttpClientHandler();

            if (_providerSettings.AllowUntrustedTls)
            {
#if NET9_0_OR_GREATER
                httpHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
#else
                httpHandler.ServerCertificateCustomValidationCallback = (message, certificate, chain, sslPolicyErrors) => true;
#endif
            }

            // Apply proxy configuration from environment if configured
            Certify.Shared.Net.ProxyHelper.ApplyProxyIfConfigured(httpHandler);

            _loggingHandler = new LoggingHandler(httpHandler, _log, maxRequestsPerSecond: 2);
            var customHttpClient = new System.Net.Http.HttpClient(_loggingHandler);

            customHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd(_providerSettings.UserAgentName);

            _httpClient = new AcmeHttpClient(_serviceUri, customHttpClient);
        }

        /// <summary>
        /// Initialise provider settings, loading current account key if present
        /// </summary>
        public async Task<bool> InitProvider(ILog log = null, AccountDetails account = null)
        {
            if (log != null)
            {
                _log = log;
            }

            PreInitAcmeContext();

            if (_settings?.AccountKey == null)
            {
                if (account == null)
                {
                    // if initalising without a known account, attempt to load details from storage
                    var settingsFilePath = Path.Combine(_providerSettings.LegacySettingsPath, "c-settings.json");
                    if (File.Exists(settingsFilePath))
                    {
                        var json = File.ReadAllText(settingsFilePath);
                        _settings = Newtonsoft.Json.JsonConvert.DeserializeObject<AnvilSettings>(json);
                    }
                    else
                    {
                        _settings = new AnvilSettings();
                    }

                    if (!string.IsNullOrEmpty(_settings.AccountKey))
                    {
                        if (File.Exists(Path.Combine(_providerSettings.LegacySettingsPath, "c-acc.key")))
                        {
                            //remove legacy key info
                            File.Delete(Path.Combine(_providerSettings.LegacySettingsPath, "c-acc.key"));
                        }

                        SetAcmeContextAccountKey(_settings.AccountKey);
                    }
                    else
                    {
                        // no account key in settings, check .key (legacy key file)
                        if (File.Exists(Path.Combine(_providerSettings.LegacySettingsPath, "c-acc.key")))
                        {
                            var pem = File.ReadAllText(Path.Combine(_providerSettings.LegacySettingsPath, "c-acc.key"));
                            SetAcmeContextAccountKey(pem);
                        }
                    }
                }
                else
                {
                    _settings = new AnvilSettings
                    {
                        AccountEmail = account.Email,
                        AccountKey = account.AccountKey,
                        AccountUri = account.AccountURI
                    };

                    SetAcmeContextAccountKey(_settings.AccountKey);

                }
            }
            else
            {
                SetAcmeContextAccountKey(_settings.AccountKey);
            }

            if (!string.IsNullOrEmpty(_settings.AccountUri))
            {
                // account uri may be invalid even on an otherwise valid account
                if (Uri.TryCreate(_settings.AccountUri, UriKind.Absolute, out var accountUri))
                {
                    _acme.SetAccountUri(accountUri);
                }
            }

            if (_currentOrders == null)
            {
                _currentOrders = new ConcurrentDictionary<string, IOrderContext>();
            }

            RefreshIssuerCertCache();

            return await Task.FromResult(true);
        }

        private async Task<string> CheckAcmeAccount()
        {
            // check our current account ID and key match the values LE expects
            if (_acme == null)
            {
                return "none";
            }

            try
            {
                var accountContext = await _acme.Account();
                var account = await accountContext.Resource();

                if (account.Status == AccountStatus.Valid)
                {
                    if (account.TermsOfServiceAgreed == false)
                    {
                        return "tos-required";
                    }
                    else
                    {
                        // all good
                        return "ok";
                    }
                }
                else
                {
                    if (account.Status == AccountStatus.Revoked)
                    {
                        return "account-revoked";
                    }

                    if (account.Status == AccountStatus.Deactivated)
                    {
                        return "account-deactivated";
                    }
                }

                return "unknown";
            }
            catch (AcmeRequestException exp)
            {
                if (exp.Error.Type == "urn:ietf:params:acme:error:accountDoesNotExist")
                {
                    return "account-doesnotexist";
                }
                else
                {
                    return "account-error";
                }
            }
            catch (Exception)
            {
                // we failed to check the account status, probably because of connectivity. Assume OK
                return "ok";
            }
        }

        public async Task<bool> DeactivateAccount(ILog log)
        {
            var acc = await _acme.Account();
            var result = await acc.Deactivate();

            if (result.Status == AccountStatus.Deactivated)
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        public async Task<ActionResult<AccountDetails>> UpdateAccount(ILog log, string email, bool termsAgreed)
        {
            log?.Information($"Updating account {email} with certificate authority");
            try
            {
                var acc = await _acme.Account();
                var trimmedEmail = email?.Trim() ?? string.Empty;
                var contacts = string.IsNullOrEmpty(trimmedEmail)
                    ? Array.Empty<string>()
                    : new[] { trimmedEmail.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? trimmedEmail : "mailto:" + trimmedEmail };

                var results = await acc.Update(contacts, termsAgreed);
                if (results.Status == AccountStatus.Valid)
                {

                    log?.Information($"Account updated.");
                    await PopulateSettingsFromCurrentAccount();
                    _settings.AccountEmail = trimmedEmail;

                    return new ActionResult<AccountDetails>
                    {
                        IsSuccess = true,
                        Result = new AccountDetails
                        {
                            AccountKey = _settings.AccountKey,
                            AccountKeyType = GetStandardKeyType(_acme.AccountKey),
                            Email = _settings.AccountEmail,
                            AccountURI = _settings.AccountUri,
                            ID = _settings.AccountUri.Split('/').Last(),
                            AccountFingerprint = GetAccountFingerprintHex(_acme.AccountKey)
                        }
                    };
                }

                else
                {
                    var msg = $"Failed to update account contact. {results.Status}";
                    log?.Warning(msg);
                    return new ActionResult<AccountDetails> { IsSuccess = false, Message = msg };
                }
            }
            catch (Exception ex)
            {
                var (exceptionHandled, abandonRequest, message, unwrappedException) = HandleAndLogAcmeException(log, ex);
                return new ActionResult<AccountDetails> { IsSuccess = false, Message = message };
            }
        }

        public async Task<ActionResult<AccountDetails>> ChangeAccountKey(ILog log, string newKeyPEM = null, string newKeyType = null)
        {
            try
            {
                IKey newKey;

                if (!string.IsNullOrWhiteSpace(newKeyPEM))
                {
                    try
                    {
                        newKey = KeyFactory.FromPem(newKeyPEM);
                    }
                    catch
                    {
                        return new ActionResult<AccountDetails>("Failed to use provided key for account rollover. A PEM (text) format RSA, ECDSA, or ML-DSA private key is required.", false);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(newKeyType))
                {
                    if (!TryResolveKeyAlgorithm(newKeyType, out var keyAlg, out var rsaKeySize))
                    {
                        return new ActionResult<AccountDetails>($"The specified account key type '{newKeyType}' is not supported.", false);
                    }

                    newKey = KeyFactory.NewKey(keyAlg, rsaKeySize);
                }
                else
                {
                    newKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
                }

                await _acme.ChangeKey(newKey);

                await PopulateSettingsFromCurrentAccount();

                return new ActionResult<AccountDetails>
                {
                    IsSuccess = true,
                    Message = "Completed account key rollover",
                    Result = new AccountDetails
                    {
                        AccountKey = newKey.ToPem(),
                        AccountKeyType = GetStandardKeyType(_acme.AccountKey),
                        AccountFingerprint = GetAccountFingerprintHex(_acme.AccountKey)
                    }
                };

            }
            catch (Exception exp)
            {
                var (exceptionHandled, _, message, unwrappedException) = HandleAndLogAcmeException(log, exp);
                return new ActionResult<AccountDetails>($"Failed to perform account key rollover. {(exceptionHandled ? message : unwrappedException.Message)}", false);
            }
        }

        private async Task PopulateSettingsFromCurrentAccount()
        {
            var pem = _acme.AccountKey.ToPem();

            _settings.AccountKey = pem;
            _settings.AccountUri = (await _acme.GetAccountUri())?.ToString();
        }

        /// <summary>
        /// Determine if we have a currently registered account with the ACME CA (e.g. Let's Encrypt)
        /// </summary>
        /// <returns>  </returns>
        public bool IsAccountRegistered()
        {
            if (!string.IsNullOrEmpty(_settings.AccountEmail))
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// Set a new account key from PEM encoded text
        /// </summary>
        /// <param name="pem">  </param>
        private void SetAcmeContextAccountKey(string pem)
        {
            var accountkey = KeyFactory.FromPem(pem);

            _acme = new AcmeContext(_serviceUri, accountkey, _httpClient);

            if (_settings.AccountKey != pem)
            {
                _settings.AccountKey = pem;
            }
        }

        public AccountDetails GetCurrentAcmeAccount()
        {
            if (!string.IsNullOrEmpty(_settings.AccountUri))
            {
                return new AccountDetails
                {
                    ID = _settings.AccountUri.Split('/').Last(),
                    AccountKey = _settings.AccountKey,
                    AccountKeyType = GetStandardKeyType(_acme.AccountKey),
                    AccountURI = _settings.AccountUri,
                    Email = _settings.AccountEmail,
                    AccountFingerprint = GetAccountFingerprintHex(_acme.AccountKey)
                };
            }
            else
            {
                return null;
            }
        }

        public async Task<AcmeDirectoryInfo> GetAcmeDirectory()
        {
            // if we have a valid cached copy, use that
            if (_dir != null && _dir.NewOrder != null)
            {
                return _dir;
            }

            try
            {
                var tempAcmeContext = new AcmeContext(_serviceUri, null, _httpClient);

                var dir = await tempAcmeContext.GetDirectory(true);

                _dir = new AcmeDirectoryInfo
                {
                    NewAccount = dir.NewAccount,
                    NewNonce = dir.NewNonce,
                    NewOrder = dir.NewOrder,
                    RevokeCert = dir.RevokeCert,
                    KeyChange = dir.KeyChange,
                    Meta = new AcmeDirectoryInfo.AcmeDirectoryMeta
                    {
                        TermsOfService = dir.Meta?.TermsOfService,
                        Website = dir.Meta?.Website,
                        CaaIdentities = dir.Meta?.CaaIdentities,
                        ExternalAccountRequired = dir.Meta?.ExternalAccountRequired,
                        IssuerDomainNames = dir.Meta?.IssuerDomainNames,
                        AccountHashPrefix = dir.Meta?.AccountHashPrefix
                    },
                    RenewalInfo = dir.RenewalInfo
                };

                return _dir;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Register a new account with the ACME CA (e.g. Let's Encrypt), accepting terms and conditions
        /// </summary>
        /// <param name="log">  </param>
        /// <param name="email">  </param>
        /// <returns>  </returns>
        public async Task<ActionResult<AccountDetails>> AddNewAccountAndAcceptTOS(ILog log, string email, string eabKeyId = null, string eabKey = null, string eabKeyAlg = null, string importAccountURI = null, string importAccountKey = null, string accountKeyType = null)
        {

            try
            {
                if (!string.IsNullOrEmpty(importAccountURI) && string.IsNullOrEmpty(importAccountKey))
                {
                    return new ActionResult<AccountDetails>("To import account details both the existing account URI and account key in PEM format are required. ", false);
                }

                if (!string.IsNullOrEmpty(importAccountURI) && !string.IsNullOrEmpty(importAccountKey))
                {
                    // use imported account details

                    try
                    {
                        SetAcmeContextAccountKey(importAccountKey);
                    }
                    catch
                    {
                        return new ActionResult<AccountDetails>("The provided account key was invalid or not supported for import. A PEM (text) format RSA, ECDSA, or ML-DSA private key is required.", false);
                    }

                    _settings.AccountUri = importAccountURI;
                    _settings.AccountEmail = email;

                    _acme.SetAccountUri(new Uri(importAccountURI));

                    return new ActionResult<AccountDetails>
                    {
                        IsSuccess = true,
                        Result = new AccountDetails
                        {
                            AccountKey = _settings.AccountKey,
                            AccountKeyType = GetStandardKeyType(_acme.AccountKey),
                            Email = _settings.AccountEmail,
                            AccountURI = _settings.AccountUri,
                            ID = _settings.AccountUri.Split('/').Last(),
                            AccountFingerprint = GetAccountFingerprintHex(_acme.AccountKey)
                        }
                    };
                }
                else
                {
                    IKey accKey = null;

                    if (!string.IsNullOrEmpty(importAccountKey))
                    {
                        try
                        {
                            // using a custom or pre-generated account key
                            SetAcmeContextAccountKey(importAccountKey);
                        }
                        catch
                        {
                            return new ActionResult<AccountDetails>("The provided account key was invalid or not supported. A PEM (text) format RSA, ECDSA, or ML-DSA private key is required.", false);
                        }
                    }
                    else
                    {
                        // use current account key if enabled or generate a new one of the requested key type (defaulting to ES256)
                        if (_newContactUseCurrentAccountKey && !string.IsNullOrEmpty(_settings.AccountKey))
                        {
                            accKey = KeyFactory.FromPem(_settings.AccountKey);
                        }
                        else if (!string.IsNullOrWhiteSpace(accountKeyType))
                        {
                            if (!TryResolveKeyAlgorithm(accountKeyType, out var accountKeyAlg, out var accountRsaKeySize))
                            {
                                return new ActionResult<AccountDetails>($"The specified account key type '{accountKeyType}' is not supported.", false);
                            }

                            accKey = KeyFactory.NewKey(accountKeyAlg, accountRsaKeySize);
                        }

                        // start new account context, create new account (with new key, if not enabled)
                        _acme = new AcmeContext(_serviceUri, accKey, _httpClient, accountUri: _settings.AccountUri != null ? new Uri(_settings.AccountUri) : null);
                    }

                    try
                    {
                        _ = await _acme.GetDirectory(throwOnError: true);
                    }
                    catch
                    {
                        return new ActionResult<AccountDetails>("Failed to communicate with the Certificate Authority. Check their status page for service announcements and ensure your system can make outgoing https requests.", false);
                    }

                    var account = await _acme.NewAccount(email, true, eabKeyId, eabKey, eabKeyAlg);

                    _settings.AccountEmail = email;

                    await PopulateSettingsFromCurrentAccount();

                    log?.Information($"Registering account {email} with certificate authority");

                    return new ActionResult<AccountDetails>
                    {
                        IsSuccess = true,
                        Result = new AccountDetails
                        {
                            AccountKey = _settings.AccountKey,
                            AccountKeyType = GetStandardKeyType(_acme.AccountKey),
                            Email = _settings.AccountEmail,
                            AccountURI = _settings.AccountUri,
                            ID = _settings.AccountUri.Split('/').Last(),
                            AccountFingerprint = GetAccountFingerprintHex(_acme.AccountKey)
                        }
                    };
                }
            }
            catch (Exception exp)
            {
                log?.Error($"Failed to register account with certificate authority: {exp.Message}");
                return new ActionResult<AccountDetails> { IsSuccess = false, Message = $"Failed to register account with certificate authority: {exp.Message}" };
            }
        }

        private string GetAccountFingerprintHex(IKey accKey)
        {
            // populate account SHA256 fingerprint as hex e.g. SHA256 56:3E:CF:AE:83:CA:4D:15:B0:29:FF:1B:71:D3:BA:B9:19:81:F8:50:9B:DF:4A:D4:39:72:E2:B1:F0:B9:38:E3
            // as used by some ACME extensions
            var accountFingerprintBytes = JwsConvert.FromBase64String(accKey.Thumbprint());
            var accountFingerprintHex = $"SHA256 {BitConverter.ToString(accountFingerprintBytes).Replace("-", ":").ToUpper()}";
            return accountFingerprintHex;
        }

        /// <summary>
        /// Maps a <see cref="StandardKeyTypes"/> identifier (or common JOSE algorithm alias such as ES256 or ML-DSA-65)
        /// to an Anvil <see cref="KeyAlgorithm"/> and optional RSA key size.
        /// </summary>
        public static bool TryResolveKeyAlgorithm(string keyType, out KeyAlgorithm algorithm, out int? rsaKeySize)
        {
            algorithm = default;
            rsaKeySize = null;

            if (string.IsNullOrWhiteSpace(keyType))
            {
                return false;
            }

            switch (keyType.Trim().ToUpperInvariant())
            {
                case StandardKeyTypes.RSA256:
                case "RSA2048":
                    algorithm = KeyAlgorithm.RS256;
                    rsaKeySize = 2048;
                    return true;
                case StandardKeyTypes.RSA256_3072:
                case "RSA3072":
                    algorithm = KeyAlgorithm.RS256;
                    rsaKeySize = 3072;
                    return true;
                case StandardKeyTypes.RSA256_4096:
                case "RSA4096":
                    algorithm = KeyAlgorithm.RS256;
                    rsaKeySize = 4096;
                    return true;
                case StandardKeyTypes.ECDSA256:
                case "ES256":
                    algorithm = KeyAlgorithm.ES256;
                    return true;
                case StandardKeyTypes.ECDSA384:
                case "ES384":
                    algorithm = KeyAlgorithm.ES384;
                    return true;
                case StandardKeyTypes.ECDSA521:
                case "ES512":
                    algorithm = KeyAlgorithm.ES512;
                    return true;
                case StandardKeyTypes.MLDSA44:
                case "ML-DSA-44":
                    algorithm = KeyAlgorithm.MLDSA44;
                    return true;
                case StandardKeyTypes.MLDSA65:
                case "ML-DSA-65":
                    algorithm = KeyAlgorithm.MLDSA65;
                    return true;
                case StandardKeyTypes.MLDSA87:
                case "ML-DSA-87":
                    algorithm = KeyAlgorithm.MLDSA87;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Returns the <see cref="StandardKeyTypes"/> identifier for an Anvil <see cref="IKey"/>.
        /// </summary>
        public static string GetStandardKeyType(IKey key)
        {
            if (key == null)
            {
                return null;
            }

            switch (key.Algorithm)
            {
                case KeyAlgorithm.ES256:
                    return StandardKeyTypes.ECDSA256;
                case KeyAlgorithm.ES384:
                    return StandardKeyTypes.ECDSA384;
                case KeyAlgorithm.ES512:
                    return StandardKeyTypes.ECDSA521;
                case KeyAlgorithm.MLDSA44:
                    return StandardKeyTypes.MLDSA44;
                case KeyAlgorithm.MLDSA65:
                    return StandardKeyTypes.MLDSA65;
                case KeyAlgorithm.MLDSA87:
                    return StandardKeyTypes.MLDSA87;
                case KeyAlgorithm.RS256:
                    return Certify.Shared.Core.Utils.PKI.CSRUtils.GetPrivateKeyType(key.ToPem()) ?? StandardKeyTypes.RSA256;
                default:
                    return null;
            }
        }

        private (bool exceptionHandled, bool abandonRequest, string message, Exception unwrappedException) HandleAndLogAcmeException(ILog itemLog, Exception exp)
        {
            // unwrap actual exception if required 
            if (exp.InnerException != null)
            {
                itemLog.Verbose($"{exp.Message} [{exp.GetType().Name}] ");
                return HandleAndLogAcmeException(itemLog, exp.InnerException);
            }

            if (exp is System.Net.Sockets.SocketException)
            {
                var msg = $"Communication with the Certificate Authority API failed: [{exp.GetType().Name}] {exp.Message}";
                itemLog?.Error(msg);
                return (exceptionHandled: true, abandonRequest: true, message: msg, exp);
            }

            if (exp is TaskCanceledException)
            {
                itemLog.Warning($"{exp.GetType().Name} {exp.Message}");
                return (exceptionHandled: true, abandonRequest: true, message: "Timeout while communicating with the ACME API.", exp);
            }

            if (exp is AcmeRequestException)
            {
                var err = (exp as AcmeRequestException).Error;

                itemLog?.Warning(exp.Message);

                // log error detail

                // e.g. urn:ietf:params:acme:error:userActionRequired

                if (err != null)
                {
                    var orderErrorMsg = $"{err.Type} :: {err.Detail}";

                    if (err?.Subproblems?.Any() == true)
                    {
                        orderErrorMsg += string.Join("; ", err.Subproblems.Select(a => $" [Subproblem] {a.Type} :: {a.Detail}"));
                    }

                    var abandonRequest = true;

                    // Add additional explanation for common error types
                    if ((int)err.Status == 429)
                    {
                        // hit an ACME API rate limit 
                        itemLog.Warning($"Encountered a rate limit while communicating with the ACME API");
                    }
                    else if (err.Status == System.Net.HttpStatusCode.Conflict)
                    {
                        abandonRequest = false;
                        itemLog.Warning($"Encountered an order conflict. Action maybe re-attempted by resolving the conflict.");
                    }
                    else if (err.Status == System.Net.HttpStatusCode.Unauthorized)
                    {
                        abandonRequest = false;
                        itemLog.Warning($"Order 'Unauthorized' problem. Order will be reattempted if applicable : {err.Detail}");
                    }
                    else if (err.Type?.EndsWith("accountDoesNotExist") == true)
                    {
                        // wrong account details, probably used staging for prod or vice versa
                        itemLog.Warning($"Attempted to use invalid account details with the ACME API");
                    }

                    return (exceptionHandled: true, abandonRequest: abandonRequest, message: orderErrorMsg, exp);
                }
                else
                {
                    itemLog?.Error($"Exception not handled: {exp}");
                    return (exceptionHandled: false, abandonRequest: false, message: "Exception not handled. Please report this to Certify The Web support.", exp);
                }
            }
            else
            {
                itemLog?.Error($"Exception not handled: {exp}");
                return (exceptionHandled: false, abandonRequest: false, message: "Exception not handled. Please report this to Certify The Web support.", exp);
            }
        }
        /// <summary>
        /// Begin order for new certificate for one or more domains, fetching the required challenges
        /// to complete
        /// </summary>
        /// <param name="log">  </param>
        /// <param name="managedCertificate"> </param>
        /// <param name="resumeExistingOrder">Use uri of existing order to resume</param>
        /// <returns>  </returns>
        public async Task<PendingOrder> BeginCertificateOrder(ILog log, ManagedCertificate managedCertificate, bool resumeExistingOrder)
        {
            if (DateTimeOffset.UtcNow.Subtract(_lastInitDateTime).TotalMinutes > 30)
            {
                // our acme context is stale, start a new one
                // Note: this was originally added to avoid re-using stale replay nonce values and should no longer be required
                await InitProvider(_log);
            }

            var isResumedOrder = false;
            var pendingOrder = new PendingOrder { IsPendingAuthorizations = true };
            var orderUri = managedCertificate.CurrentOrderUri;

            // prepare a list of all pending authorization we need to complete, or those we have already satisfied
            var authzList = new List<PendingAuthorization>();

            var config = managedCertificate.RequestConfig;

            var certificateIdentifiers = GetOrderIdentifiers(config);

            try
            {
                IOrderContext order = null;
                var remainingAttempts = 3;
                var orderCreated = false;
                var orderAttemptAbandoned = false;
                object lastException = null;

                var caSupportsARI = false;

                var caSupportsRequestedProfile = false;
                var profile = managedCertificate.RequestConfig.AcmeProfile?.Trim();

                try
                {
                    // first check we can access the ACME API
                    try
                    {
                        var dir = await _acme.GetDirectory(throwOnError: true);
                        if (dir.RenewalInfo != null)
                        {
                            caSupportsARI = true;
                        }

                        if (!string.IsNullOrWhiteSpace(profile) && dir.Meta?.Profiles?.ContainsKey(profile) == true)
                        {
                            caSupportsRequestedProfile = true;
                            log?.Information($"The CA supports the specified ACME Profile [{profile}].");
                        }
                        else if (!string.IsNullOrWhiteSpace(profile))
                        {
                            log?.Error($"CA does not support the specified ACME Profile [{profile}]. The order will continue without a specific profile.");
                        }
                    }
                    catch (Exception exp)
                    {
                        var (exceptionHandled, abandonRequest, message, unwrappedException) = HandleAndLogAcmeException(log, exp);

                        return new PendingOrder($"Failed to begin certificate order. The CA ACME directory was not accessible: {message}");
                    }

                    try
                    {
                        await _acme.HttpClient.ConsumeNonce();
                    }
                    catch (Exception ex)
                    {
                        log.Information($"Could not refresh replay nonce value during new order. {ex.Message}");
                    }

                    // attempt to start our certificate order

                    var skipAriReplace = false;

                    while (!orderCreated && !orderAttemptAbandoned && remainingAttempts >= 0)
                    {
                        string ariReplacesCertId = null;

                        try
                        {
                            log.Debug($"Creating/retrieving order. Attempts remaining:{remainingAttempts}");

                            if (resumeExistingOrder && managedCertificate.CurrentOrderUri != null)
                            {
                                order = _acme.Order(new Uri(managedCertificate.CurrentOrderUri));
                                isResumedOrder = true;
                            }
                            else
                            {
                                isResumedOrder = false;

                                // begin new order, with optional preference for the expiry

                                DateTimeOffset? notAfter = null;
                                if (config.PreferredExpiryDays > 0)
                                {
                                    // some CAs like BuyPass reject notAfter if it includes minutes (fractions of an hour).
                                    var notAfterDate = DateTime.UtcNow.AddDays(config.PreferredExpiryDays.Value);
                                    notAfter = new DateTimeOffset(notAfterDate.Year, notAfterDate.Month, notAfterDate.Day, notAfterDate.Hour, 0, 0, TimeSpan.Zero);
                                }

                                // if the CA supports ARI, the last CA is the same one we are attempting and the certificate id appears to have a valid value, provide that in the new order to replace the old cert via ARI
                                // for safety we also stop trying to provide the replaces ID if we have failed repeatedly for any reason, as the order could be failing due to trying to provide an invalid Replaces ID.
                                ariReplacesCertId = GetAriReplacesCertIdIfApplicable(managedCertificate, caSupportsARI, skipAriReplace);

                                order = await _acme.NewOrder(identifiers: certificateIdentifiers, notAfter: notAfter, ariReplacesCertId: ariReplacesCertId, profile: caSupportsRequestedProfile ? profile : null);
                            }

                            if (order != null)
                            {
                                orderCreated = true;
                            }
                        }
                        catch (Exception exp)
                        {
                            var (exceptionHandled, abandonRequest, message, unwrappedException) = HandleAndLogAcmeException(log, exp);

                            lastException = unwrappedException;

                            if (!string.IsNullOrWhiteSpace(ariReplacesCertId) && !skipAriReplace)
                            {
                                if (unwrappedException is AcmeRequestException acmeExp)
                                {
                                    log?.Warning($"Failed to begin certificate order using ARI replace certificate id. Retrying without ARI Replace as a precaution: {acmeExp.Error?.Type} :: {acmeExp.Error?.Detail}");
                                }
                                else
                                {
                                    log?.Warning("Failed to begin certificate order using ARI replace certificate id. Retrying without ARI Replace as a precaution.");
                                }

                                skipAriReplace = true;
                                abandonRequest = false;
                            }

                            if (resumeExistingOrder && managedCertificate.CurrentOrderUri != null)
                            {
                                // we were trying to resume an existing order but failed, abandon the original order so we can start a new one
                                managedCertificate.CurrentOrderUri = null;
                                resumeExistingOrder = false;
                            }

                            if (abandonRequest || remainingAttempts == 0)
                            {
                                log?.Error(message);

                                if (abandonRequest)
                                {
                                    orderAttemptAbandoned = true;
                                }
                            }
                            else
                            {
                                log.Warning(message);

                                // pause before next attempt
                                await Task.Delay(_operationRetryWaitMS);
                            }
                        }

                        remainingAttempts--;
                    }
                }
                catch (NullReferenceException exp)
                {
                    var msg = $"Failed to begin certificate order (account problem or API is not currently available): {exp.Message}";

                    log?.Error(msg);

                    return new PendingOrder(msg);
                }

                // if our order failed, report the final error we encountered
                if (order == null || order.Location == null)
                {
                    var msg = "";

                    if (lastException is AcmeException)
                    {
                        if (lastException is AcmeRequestException)
                        {
                            var err = (lastException as AcmeRequestException).Error;

                            msg += $"{err.Type} :: {err.Detail}";
                        }
                        else
                        {
                            msg += $"{(lastException as AcmeException).Message}";
                        }
                    }

                    if (string.IsNullOrEmpty(msg))
                    {
                        msg = "Could not begin certificate order. The specific error is unknown.";
                    }

                    return new PendingOrder("Error creating Order with Certificate Authority: " + msg);
                }

                orderUri = order.Location.ToString();

                pendingOrder.OrderUri = orderUri;

                log.Information($"{(isResumedOrder ? "Resumed" : "Created")} ACME Order: {orderUri}");

                // track current order in memory, keyed on order Uri
                try
                {
                    _currentOrders.AddOrUpdate(orderUri, order, (key, oldValue) => order);
                }
                catch (Exception)
                {
                    pendingOrder.IsFailure = true;
                    pendingOrder.FailureMessage = $"Could not begin tracking order {orderUri}. Please retry. If running in parallel consider limiting items in batch.";

                    log.Warning(pendingOrder.FailureMessage);

                    _currentOrders.TryRemove(orderUri, out var existingOrderContext);

                    return pendingOrder;
                }

                // handle order status 'Ready' if all authorizations are already valid
                var requireAuthzFetch = true;
                Order orderDetails;

                try
                {
                    orderDetails = await order.Resource();

                    if (orderDetails.Status == OrderStatus.Ready)
                    {
                        pendingOrder.IsPendingAuthorizations = false;
                        requireAuthzFetch = false;
                        log?.Information("Order is ready and valid. Auth challenges will not be re-attempted.");
                    }
                    else if (orderDetails.Status == OrderStatus.Valid)
                    {
                        pendingOrder.IsPendingAuthorizations = false;
                        requireAuthzFetch = false;
                        log?.Information("Order is already valid and cert previously issued. Auth challenges will not be re-attempted.");
                    }

                    if (_compatibilityMode == ACMECompatibilityMode.Standard)
                    {
                        if (orderDetails.Status == OrderStatus.Valid)
                        {
                            pendingOrder.IsPendingAuthorizations = false;
                            requireAuthzFetch = false;
                        }
                    }
                }
                catch (AcmeRequestException ex)
                {
                    // order may no longer be valid
                    pendingOrder.IsFailure = true;
                    pendingOrder.FailureMessage = ex.Message;

                    log.Warning($"Order {orderUri} could not be retrieved. Order may have expired or the order URI is invalid for this account.");

                    _currentOrders.TryRemove(orderUri, out var existingOrderContext);
                    return pendingOrder;
                }

                if (requireAuthzFetch)
                {
                    // get all required pending (or already valid) authorizations for this order

                    log.Verbose($"Fetching Authorizations.");

                    var orderAuthorizations = await order.Authorizations();

                    var useAuthzForChallengeStatus = true;

                    // get the challenges for each authorization
                    foreach (var authContext in orderAuthorizations)
                    {

                        string authzDomain = null;
                        var authIdentifierType = IdentifierType.Dns;

                        log.Debug($"Fetching Authz Challenges: {authContext.Location}");

                        IList<Challenge> allIdentifierChallenges;

                        try
                        {
                            var res = await authContext.Resource();

                            authzDomain = res?.Identifier.Value;

                            if (res.Wildcard == true)
                            {
                                authzDomain = "*." + authzDomain;
                            }

                            authIdentifierType = res.Identifier.Type;
                            allIdentifierChallenges = res.Challenges;
                        }
                        catch
                        {
                            log?.Error("Failed to fetch auth challenge details from ACME API.");
                            break;
                        }

                        var challenges = new List<AuthorizationChallengeItem>();

                        // determine if we are interested in each challenge type before fetching the challenge details, some APIs hang when you fetch a validated auth
                        var includeHttp01 = true;
                        var includeDns01 = true;
                        var includeTkAuth01 = true;
                        var includeDnsPersist01 = config.Challenges?.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS_PERSIST) == true;
                        var includeDnsAccount01 = config.Challenges?.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS_ACCOUNT) == true;

                        if (_compatibilityMode == ACMECompatibilityMode.AltProvider1)
                        {
                            if (config.Challenges?.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_HTTP) != true)
                            {
                                includeHttp01 = false;
                            }

                            if (config.Challenges?.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS) != true)
                            {
                                includeDns01 = false;
                            }

                            if (config.Challenges?.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_TKAUTH) != true)
                            {
                                includeTkAuth01 = false;
                            }

                            if (includeDns01 == false && includeHttp01 == false)
                            {
                                // if neither challenge is enabled, use both
                                includeHttp01 = true;
                                includeDns01 = true;
                            }
                        }

                        // add http challenge (if any)
                        if (includeHttp01)
                        {
                            IChallengeContext httpChallenge = null;
                            try
                            {
                                httpChallenge = await authContext.Http();
                            }
                            catch (Exception)
                            {
                                log.Information("Could not fetch an http-01 challenge for this identifier: " + authzDomain);
                            }

                            if (httpChallenge != null)
                            {
                                try
                                {
                                    Challenge httpChallengeStatus;

                                    if (useAuthzForChallengeStatus)
                                    {
                                        // some ACME providers don't support /challenge/ to get challenge status so retrieve all from the /authz/ instead
                                        httpChallengeStatus = allIdentifierChallenges.FirstOrDefault(c => c.Type == ChallengeTypes.Http01);
                                    }
                                    else
                                    {
                                        // fetch status directly from /challenge/ api
                                        httpChallengeStatus = await httpChallenge.Resource();
                                    }

                                    log.Information($"Got http-01 challenge {httpChallengeStatus.Url}");

                                    if (httpChallengeStatus.Status == ChallengeStatus.Invalid)
                                    {
                                        log?.Error($"HTTP challenge has an invalid status");
                                    }

                                    challenges.Add(new AuthorizationChallengeItem
                                    {
                                        ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_HTTP,
                                        Key = httpChallenge.Token,
                                        Value = httpChallenge.KeyAuthz,
                                        ChallengeContext = httpChallenge,
                                        ResourceUri = $"http://{authzDomain.Replace("*.", "")}:{_providerSettings.HttpChallengePort}{_providerSettings.HttpChallengePathSuffix}{httpChallenge.Token}",
                                        ResourcePath = Path.Join(".well-known", "acme-challenge", httpChallenge.Token),
                                        IsValidated = (httpChallengeStatus.Status == ChallengeStatus.Valid)
                                    });
                                }
                                catch (Exception exp)
                                {
                                    var msg = $"Could not fetch http-01 challenge details from ACME server (timeout) : {exp.Message}";

                                    log?.Error(msg);

                                    _currentOrders.TryRemove(orderUri, out var existingOrderContext);
                                    return new PendingOrder(msg);
                                }
                            }
                        }

                        // add dns challenge (if any)
                        if (includeDns01)
                        {
                            IChallengeContext dnsChallenge = null;
                            try
                            {
                                dnsChallenge = await authContext.Dns();
                            }
                            catch (Exception)
                            {
                                log.Information("Could not fetch a dns-01 challenge for this identifier: " + authzDomain);
                            }

                            if (dnsChallenge != null)
                            {
                                Challenge dnsChallengeStatus;
                                if (useAuthzForChallengeStatus)
                                {
                                    // some ACME providers don't support /challenge/ to get challenge status so retrieve all from the /authz/ instead
                                    dnsChallengeStatus = allIdentifierChallenges.FirstOrDefault(c => c.Type == ChallengeTypes.Dns01);
                                }
                                else
                                {
                                    // fetch status directly from /challenge/ api
                                    dnsChallengeStatus = await dnsChallenge.Resource();
                                }

                                log.Information($"Got dns-01 challenge {dnsChallengeStatus.Url}");

                                if (dnsChallengeStatus.Status == ChallengeStatus.Invalid)
                                {
                                    log?.Error($"DNS challenge has an invalid status");
                                }

                                var dnsValue = _acme.AccountKey.DnsTxt(dnsChallenge.Token);
                                var dnsKey = $"_acme-challenge.{authzDomain}".Replace("*.", "");

                                challenges.Add(new AuthorizationChallengeItem
                                {
                                    ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                                    Key = dnsKey,
                                    Value = dnsValue,
                                    ChallengeContext = dnsChallenge,
                                    IsValidated = (dnsChallengeStatus.Status == ChallengeStatus.Valid)
                                });
                            }
                        }

                        // add dns-account-01 challenge (if any) - draft-ietf-acme-dns-account-label. The TXT value is as for
                        // dns-01, the record name has an account specific label: _{label}._acme-challenge.{domain}
                        if (includeDnsAccount01)
                        {
                            IChallengeContext dnsAccountChallenge = null;
                            try
                            {
                                var allChallenges = await authContext.Challenges();
                                dnsAccountChallenge = allChallenges.FirstOrDefault(ch => ch.Type == ChallengeTypes.DnsAccount01);
                            }
                            catch (Exception)
                            {
                                log.Information("Could not fetch a dns-account-01 challenge for this identifier: " + authzDomain);
                            }

                            if (dnsAccountChallenge == null)
                            {
                                log.Warning($"The CA did not offer a dns-account-01 challenge for {authzDomain}.");
                            }
                            else
                            {
                                var dnsAccountChallengeStatus = useAuthzForChallengeStatus
                                    ? allIdentifierChallenges.FirstOrDefault(c => c.Type == ChallengeTypes.DnsAccount01)
                                    : await dnsAccountChallenge.Resource();

                                if (dnsAccountChallengeStatus != null)
                                {
                                    log.Information($"Got dns-account-01 challenge {dnsAccountChallengeStatus.Url}");

                                    if (dnsAccountChallengeStatus.Status == ChallengeStatus.Invalid)
                                    {
                                        log?.Error($"dns-account-01 challenge has an invalid status");
                                    }

                                    var accountUri = _settings?.AccountUri ?? (await _acme.GetAccountUri())?.ToString();

                                    challenges.Add(new AuthorizationChallengeItem
                                    {
                                        ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_DNS_ACCOUNT,
                                        Key = DnsAccountLabel.GetRecordName(accountUri, authzDomain),
                                        Value = _acme.AccountKey.DnsTxt(dnsAccountChallenge.Token),
                                        ChallengeContext = dnsAccountChallenge,
                                        IsValidated = (dnsAccountChallengeStatus.Status == ChallengeStatus.Valid)
                                    });
                                }
                            }
                        }

                        // add TkAuth challenge (if any)
                        if (includeTkAuth01)
                        {
                            IChallengeContext tkAuthChallenge = null;

                            try
                            {
                                var c = await authContext.Challenges();
                                tkAuthChallenge = c.FirstOrDefault(ch => ch.Type == ChallengeTypes.TkAuth01);
                            }
                            catch (Exception)
                            {
                                log.Information("Could not fetch a tkauth-01 challenge for this identifier: " + authzDomain);
                            }

                            if (tkAuthChallenge != null)
                            {
                                Challenge authorityTokenChallenge;
                                if (useAuthzForChallengeStatus)
                                {
                                    // some ACME providers don't support /challenge/ to get challenge status so retrieve all from the /authz/ instead
                                    authorityTokenChallenge = allIdentifierChallenges.FirstOrDefault(c => c.Type == ChallengeTypes.TkAuth01);
                                }
                                else
                                {
                                    // fetch status directly from /challenge/ api
                                    authorityTokenChallenge = await tkAuthChallenge.Resource();
                                }

                                log.Information($"Got tkauth-01 challenge {authorityTokenChallenge.Url}");

                                if (authorityTokenChallenge.Status == ChallengeStatus.Invalid)
                                {
                                    log?.Error($"tkauth-01 challenge has an invalid status");
                                }

                                var authToken = config.AuthorityTokens.FirstOrDefault(a => CertRequestConfig.GetParsedAtc(a.Token).TkValue == authzDomain);

                                challenges.Add(new AuthorizationChallengeItem
                                {
                                    ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_TKAUTH,
                                    Key = authzDomain,
                                    Value = authToken?.Token,
                                    ChallengeContext = tkAuthChallenge,
                                    IsValidated = (authorityTokenChallenge.Status == ChallengeStatus.Valid)
                                });
                            }
                        }

                        // add dns-persist-01 challenge (if any) - draft-ietf-acme-dns-persist
                        if (includeDnsPersist01)
                        {
                            IChallengeContext dnsPersistChallenge = null;
                            try
                            {
                                var allChallenges = await authContext.Challenges();
                                dnsPersistChallenge = allChallenges.FirstOrDefault(ch => ch.Type == ChallengeTypes.DnsPersist01);
                            }
                            catch (Exception)
                            {
                                log.Information("Could not fetch a dns-persist-01 challenge for this identifier: " + authzDomain);
                            }

                            if (dnsPersistChallenge != null)
                            {
                                Challenge dnsPersistChallengeStatus;
                                if (useAuthzForChallengeStatus)
                                {
                                    dnsPersistChallengeStatus = allIdentifierChallenges.FirstOrDefault(c => c.Type == ChallengeTypes.DnsPersist01);
                                }
                                else
                                {
                                    dnsPersistChallengeStatus = await dnsPersistChallenge.Resource();
                                }

                                if (dnsPersistChallengeStatus != null)
                                {
                                    log.Information($"Got dns-persist-01 challenge {dnsPersistChallengeStatus.Url}");

                                    if (dnsPersistChallengeStatus.Status == ChallengeStatus.Invalid)
                                    {
                                        log?.Error($"dns-persist-01 challenge has an invalid status");
                                    }

                                    var isValidated = dnsPersistChallengeStatus.Status == ChallengeStatus.Valid;

                                    var currentAccountUri = _settings?.AccountUri ?? (await _acme.GetAccountUri())?.ToString();

                                    // draft-01 includes accounturi in the challenge object, which must identify the current account
                                    if (!string.IsNullOrWhiteSpace(dnsPersistChallengeStatus.AccountUri)
                                        && !string.Equals(dnsPersistChallengeStatus.AccountUri, currentAccountUri, StringComparison.Ordinal))
                                    {
                                        var msg = $"dns-persist-01 challenge accounturi does not match the current ACME account for {authzDomain}.";
                                        log?.Error(msg);

                                        _currentOrders.TryRemove(orderUri, out var existingOrderContext);
                                        return new PendingOrder(msg);
                                    }

                                    var directoryMeta = (await _acme.GetDirectory())?.Meta;

                                    var persistInfo = new DnsPersistChallengeInfo
                                    {
                                        Variant = DnsPersistRecordBuilder.DetectVariant(directoryMeta?.AccountHashPrefix),
                                        IssuerDomainNames = DnsPersistRecordBuilder.NormalizeDomainNames(dnsPersistChallengeStatus.IssuerDomainNames),
                                        DirectoryIssuerDomainNames = DnsPersistRecordBuilder.NormalizeDomainNames(directoryMeta?.IssuerDomainNames),
                                        AccountHashPrefix = directoryMeta?.AccountHashPrefix,
                                        AccountUrl = currentAccountUri,
                                        AccountThumbprint = _acme.AccountKey?.Thumbprint()
                                    };

                                    var issuerProblem = DnsPersistRecordBuilder.ValidateIssuerDomainNames(dnsPersistChallengeStatus.IssuerDomainNames, directoryMeta?.IssuerDomainNames, directoryMeta?.CaaIdentities);

                                    if (issuerProblem != null && !isValidated)
                                    {
                                        var msg = $"{issuerProblem} [{authzDomain}]";
                                        log?.Error(msg);

                                        _currentOrders.TryRemove(orderUri, out var existingOrderContext);
                                        return new PendingOrder(msg);
                                    }

                                    // the record to create, before checking DNS for an existing record (see ChallengeResponseService)
                                    var persistRecord = DnsPersistRecordBuilder.Build(new DnsPersistRecordOptions
                                    {
                                        Variant = persistInfo.Variant,
                                        Domain = authzDomain,
                                        IssuerDomainName = DnsPersistRecordBuilder.ChooseIssuerDomainName(persistInfo.IssuerDomainNames, persistInfo.DirectoryIssuerDomainNames, null),
                                        AccountUrl = persistInfo.AccountUrl,
                                        AccountThumbprint = persistInfo.AccountThumbprint,
                                        AccountHashPrefix = persistInfo.AccountHashPrefix,
                                        PolicyWildcard = DnsPersistRecordBuilder.IsWildcard(authzDomain)
                                    });

                                    log.Information($"dns-persist-01 ({persistInfo.Variant}): the CA accepts a TXT record at '{persistRecord.Name}' for any of [{string.Join(", ", persistInfo.IssuerDomainNames)}], such as '{persistRecord.Value}'");

                                    challenges.Add(new AuthorizationChallengeItem
                                    {
                                        ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_DNS_PERSIST,
                                        Key = persistRecord.Name,
                                        Value = persistRecord.Value,
                                        DnsPersist = persistInfo,
                                        ChallengeContext = dnsPersistChallenge,
                                        IsValidated = isValidated
                                    });
                                }
                            }
                        }

                        // report back on the challenges we now may need to attempt
                        authzList.Add(
                         new PendingAuthorization
                         {
                             Challenges = challenges,
                             Identifier = new CertIdentifierItem
                             {
                                 Value = (authIdentifierType == IdentifierType.Dns) ? authzDomain.Trim().ToLowerInvariant() : authzDomain,
                                 IdentifierType = authIdentifierType.ToString(),
                                 IsAuthorizationPending = !challenges.Any(c => c.IsValidated) // auth is pending if we have no challenges already validated
                             },
                             AuthorizationContext = authContext,
                             IsValidated = challenges.Any(c => c.IsValidated),
                             OrderUri = orderUri
                         });
                    }

                    pendingOrder.Authorizations = authzList;
                }

                return pendingOrder;
            }
            catch (AcmeRequestException exp)
            {
                // failed to register one or more domain identifier with LE (invalid, rate limit or
                // CAA fail?)

                var msg = $"Could not begin certificate order: {exp.Error?.Detail}";

                log?.Error(msg);

                if (!string.IsNullOrEmpty(orderUri))
                {
                    _currentOrders.TryRemove(orderUri, out var existingOrderContext);
                }

                return new PendingOrder(msg);
            }
        }

        /// <summary>
        /// Returns the certid we are replacing if the CA supports ARI, the last attempted CA is the same as the current CA,
        /// we have a valid cert id for the current cert and we haven't had any renewal failures yet. 
        /// This is to help ensure we only attempt to use ARI when it's likely to succeed, as some CAs will fail 
        /// the entire order if you provide an invalid ARI cert id.
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <param name="caSupportsARI"></param>
        /// <param name="skipAriReplace"></param>
        /// <returns></returns>
        private static string GetAriReplacesCertIdIfApplicable(ManagedCertificate managedCertificate, bool caSupportsARI, bool skipAriReplace)
        {
            if (!caSupportsARI || skipAriReplace)
            {
                return null;
            }

            if (managedCertificate.CertificateCurrentCA != managedCertificate.LastAttemptedCA)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(managedCertificate.ARICertificateId))
            {
                return null;
            }

            if (!managedCertificate.ARICertificateId.Contains("."))
            {
                return null;
            }

            if (managedCertificate.RenewalFailureCount != 0)
            {
                return null;
            }

            return managedCertificate.ARICertificateId;
        }

        /// <summary>
        /// Get the ACME order identifiers for the certificate identifiers in the request config
        /// </summary>
        private List<Identifier> GetOrderIdentifiers(CertRequestConfig config)
        {
            return config.GetCertificateIdentifiers()
                .Select(i => new Identifier
                {
                    Value = i.IdentifierType == CertIdentifierType.Dns ? _idnMapping.GetAscii(i.Value) : i.Value,
                    Type = i.IdentifierType == CertIdentifierType.Dns ? IdentifierType.Dns :
                        i.IdentifierType == CertIdentifierType.Ip ? IdentifierType.Ip :
                        i.IdentifierType == CertIdentifierType.TnAuthList ? IdentifierType.TNAuthList :
                        IdentifierType.Dns // default
                }).ToList();
        }

        /// <summary>
        /// Get the DNS and IP identifiers which are not present in the other set of identifiers, used to compare the requested identifiers with the order identifiers reported by the CA.
        /// </summary>
        private static List<Identifier> GetIdentifiersNotIn(IEnumerable<Identifier> identifiers, IEnumerable<Identifier> others)
        {
            string normalise(Identifier i) => i.Type == IdentifierType.Ip && System.Net.IPAddress.TryParse(i.Value, out var ip) ? ip.ToString() : i.Value?.ToLowerInvariant();

            var otherSet = new HashSet<(IdentifierType, string)>(
                (others ?? Enumerable.Empty<Identifier>()).Select(i => (i.Type, normalise(i)))
            );

            return (identifiers ?? Enumerable.Empty<Identifier>())
                .Where(i => i.Type == IdentifierType.Dns || i.Type == IdentifierType.Ip)
                .Where(i => !otherSet.Contains((i.Type, normalise(i))))
                .ToList();
        }

        /// <summary>
        /// if not already validate, ask ACME CA to check we have answered the nominated challenges correctly
        /// </summary>
        /// <param name="log">  </param>
        /// <param name="challengeType">  </param>
        /// <param name="attemptedChallenge">  </param>
        /// <returns>  </returns>
        public async Task<StatusMessage> SubmitChallenge(ILog log, string challengeType, PendingAuthorization pendingAuthorization)
        {
            if (pendingAuthorization.AttemptedChallenge == null)
            {
                return new StatusMessage
                {
                    IsOK = false,
                    Message = "Challenge could not be submitted. No matching attempted challenge. Check the CA supports the configured challenge type."
                };
            }

            if (!pendingAuthorization.AttemptedChallenge.IsValidated)
            {
                try
                {
                    await _acme.HttpClient.ConsumeNonce();
                }
                catch (Exception)
                {
                    return new StatusMessage
                    {
                        IsOK = false,
                        Message = "Failed to resume communication with Certificate Authority API. Try again later."
                    };
                }

                var challenge = pendingAuthorization.AttemptedChallenge.ChallengeContext as IChallengeContext;
                try
                {
                    object payload = null;

                    // Authority Token challenge passes the original JWT as the payload
                    if (pendingAuthorization.AttemptedChallenge.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_TKAUTH)
                    {
                        payload = new { atc = pendingAuthorization.AttemptedChallenge.Value };
                    }

                    // submit challenge to ACME CA to validate
                    var result = await challenge.Validate(payload);

                    return new StatusMessage
                    {
                        IsOK = result.Status != ChallengeStatus.Invalid,
                        Message = "Challenge Submitted for Validation"
                    };
                }
                catch (AcmeRequestException exp)
                {
                    var msg = $"Submitting the challenge response to the Certificate Authority failed. This may indicate a temporary fault in their system: {exp.Error?.Type} {exp.Error?.Detail}";

                    log?.Error(msg);

                    return new StatusMessage
                    {
                        IsOK = false,
                        Message = msg
                    };
                }
                catch (Exception exp) when (exp is HttpRequestException || exp is TaskCanceledException)
                {
                    // Some CAs (e.g. step-ca) validate before responding and drop the connection if that takes too long, usually
                    // because they can't reach the identifier. The CA may still have recorded the outcome, so this is not treated
                    // as a failure here: the authorization status check which follows gets the actual result.
                    var msg = $"The connection to the Certificate Authority failed or timed out while waiting for a response to the submitted challenge. The CA may be unable to reach {pendingAuthorization.Identifier?.Value} to validate it. Checking the authorization status. [{exp.GetBaseException().Message}]";

                    log?.Warning(msg);

                    return new StatusMessage
                    {
                        IsOK = true,
                        HasWarning = true,
                        Message = msg
                    };
                }
            }
            else
            {
                return new StatusMessage
                {
                    IsOK = true,
                    Message = "Validated"
                };
            }
        }

        /// <summary>
        /// After we have asked the CA to check we have responded to the required challenges, check
        /// the result to see if they are now valid
        /// </summary>
        /// <param name="log">  </param>
        /// <param name="challengeType">  </param>
        /// <param name="pendingAuthorization">  </param>
        /// <returns>  </returns>
        public async Task<PendingAuthorization> CheckValidationCompleted(ILog log, string challengeType, PendingAuthorization pendingAuthorization)
        {
            var authz = (IAuthorizationContext)pendingAuthorization.AuthorizationContext;

            await _acme.HttpClient.ConsumeNonce();

            // wait a couple of seconds to allow CA to complete validation
            await Task.Delay(_operationRetryWaitMS);

            var res = await authz.Resource();

            var attempts = 10;

            while (attempts > 0 && (res.Status != AuthorizationStatus.Valid && res.Status != AuthorizationStatus.Invalid))
            {
                var challenge = res.Challenges.FirstOrDefault(c => c.Type == challengeType);

                log.Information($"Waiting for the CA to validate the {challengeType} challenge response for: {res.Identifier.Value} [{challenge?.Url}]");

                res = await authz.Resource();

                attempts--;

                // if status is not yet valid or invalid, wait a sec and try again
                if (attempts > 0 && res.Status != AuthorizationStatus.Valid && res.Status != AuthorizationStatus.Invalid)
                {
                    log.Verbose("Validation not yet completed. Pausing..");
                    await Task.Delay(_operationRetryWaitMS);
                }
            }

            if (res.Status == AuthorizationStatus.Valid)
            {
                pendingAuthorization.Identifier.IsAuthorizationPending = false;
                pendingAuthorization.Identifier.Status = IdentifierStatus.Valid;
                pendingAuthorization.IsValidated = true;
            }
            else
            {

                if (attempts == 0)
                {
                    pendingAuthorization.AuthorizationError = "The CA did not respond with a valid status for this identifier authorization within the time allowed [" + res.Status.ToString() + "]";
                }

                pendingAuthorization.Identifier.Status = IdentifierStatus.Invalid;

                //determine error
                try
                {
                    var challenge = res.Challenges.FirstOrDefault(c => c.Type == challengeType);
                    if (challenge != null)
                    {
                        if (challenge.Error != null)
                        {
                            log.Verbose($"Failed auth: {challenge.Url}");
                            pendingAuthorization.AuthorizationError = $"Response from Certificate Authority: {challenge.Error.Detail} [{challenge.Error.Status} :: {challenge.Error.Type}]";
                        }
                    }
                }
                catch
                {
                    log.Warning("Failed to determine error message for failed authorization.");
                }

                pendingAuthorization.IsValidated = false;
            }

            return pendingAuthorization;
        }

        /// <summary>
        /// Once validation has completed for our requested domains we can complete the certificate
        /// request by submitting a Certificate Signing Request (CSR) to the CA
        /// </summary>
        /// <param name="log">  </param>
        /// <param name="config">  </param>
        /// <returns>  </returns>
        public async Task<ProcessStepResult> CompleteCertificateRequest(ILog log, ManagedCertificate managedCertificate, string orderId, string pwd, string preferredChain, string defaultKeyType, bool useModernPFXBuildAlgs, bool caRequiresCN, bool strictOrderIdentifiers)
        {
            if (!_currentOrders.TryGetValue(orderId, out var orderContext))
            {
                log.Warning($"Order context was not cached: {orderId}");
                // didn't have cached info
                orderContext = _acme.Order(new Uri(orderId));
            }

            // check order status, if it's not 'ready' then try a few more times before giving up
            var order = await orderContext.Resource();

            var attempts = 5;
            while (attempts > 0 && (order?.Status != OrderStatus.Ready && order?.Status != OrderStatus.Valid))
            {
                await Task.Delay(_operationRetryWaitMS);
                order = await orderContext.Resource();
                attempts--;
            }

            if (order?.Status != OrderStatus.Ready && order?.Status != OrderStatus.Valid)
            {
                return new ProcessStepResult { IsSuccess = false, ErrorMessage = "Certificate Request did not complete. Order did not reach Ready status in the time allowed.", Result = order };
            }

            // the CSR always includes our requested identifiers, even if the CA has dropped some from its order (e.g. a wildcard).
            // Identifiers the CA has added to its order (e.g. www) are also included unless strict order identifiers are required.
            var requestedIdentifiers = GetOrderIdentifiers(managedCertificate.RequestConfig);
            var missingFromOrder = GetIdentifiersNotIn(requestedIdentifiers, order.Identifiers);
            var notRequested = GetIdentifiersNotIn(order.Identifiers, requestedIdentifiers);

            var csrIdentifiers = strictOrderIdentifiers ? requestedIdentifiers : requestedIdentifiers.Concat(notRequested).ToList();

            string list(IEnumerable<Identifier> ids) => string.Join(", ", ids?.Select(i => i.Value) ?? Enumerable.Empty<string>());

            if (!strictOrderIdentifiers && notRequested.Any())
            {
                log?.Warning($"The Certificate Authority has added identifiers to the order which were not requested: [{list(notRequested)}]. These will be included in the CSR.");
            }

            // note any difference to help diagnose a finalize rejection
            string orderMismatchWarning = null;
            if (missingFromOrder.Any() || notRequested.Any())
            {
                orderMismatchWarning = $"The Certificate Authority's order identifiers [{list(order.Identifiers)}] do not match the requested identifiers [{list(requestedIdentifiers)}] (missing from order: [{list(missingFromOrder)}], not requested: [{list(notRequested)}]). The CSR includes [{list(csrIdentifiers)}], which may be why the CA rejected it.";
            }

            // generate temp keypair for signing CSR, default to RSA 256, 3072. Popular Microsoft products such as Exchange do not support ECDSA keys
            var keyAlg = KeyAlgorithm.RS256;
            int? rsaKeySize = 3072;

            var config = managedCertificate.RequestConfig;

            // use item specific key type if set, or global default key type setting if present 
            var preferredKeyType = !string.IsNullOrEmpty(config.CSRKeyAlg) ? config.CSRKeyAlg : defaultKeyType;

            if (TryResolveKeyAlgorithm(preferredKeyType, out var resolvedKeyAlg, out var resolvedRsaKeySize))
            {
                keyAlg = resolvedKeyAlg;
                rsaKeySize = resolvedRsaKeySize;
            }

            IKey csrKey = null;

            var primaryIdentifierAsPath = CertificateManager.GetPrimaryIdentifierAsPath(config, managedCertificate.Id);

            if (!string.IsNullOrEmpty(config.CustomPrivateKey))
            {
                csrKey = KeyFactory.FromPem(config.CustomPrivateKey);
            }
            else if (config.ReusePrivateKey)
            {
                // check if we have a stored private key already and want to use it again
                var savedKey = LoadSavedPrivateKey(primaryIdentifierAsPath);

                if (savedKey != null)
                {
                    csrKey = savedKey;
                }
            }

            if (csrKey == null)
            {
                csrKey = KeyFactory.NewKey(keyAlg, rsaKeySize);
            }

            var certDisplayIdentifier = !string.IsNullOrWhiteSpace(config.PrimaryDomain) ? config.PrimaryDomain : config.GetCertificateIdentifiers()?.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Value))?.Value;

            var certFriendlyName = $"{certDisplayIdentifier} [Certify] ";

            // generate cert
            CertificateChain certificateChain = null;
            X509Certificate2 cert = null;

            DateTime? certExpiration = null;

            if (config.AuthorityTokens?.Any() == true)
            {
                DefaultCertificateFormat = "all";
            }

            var csrKeyType = config.IsCustomCSRUsedAsIs
                ? Certify.Shared.Core.Utils.PKI.CSRUtils.GetCsrKeyType(config.CustomCSR)
                : GetStandardKeyType(csrKey);

            if (!string.IsNullOrWhiteSpace(csrKeyType))
            {
                log?.Information($"Finalizing certificate order using CSR key type: {StandardKeyTypes.GetDisplayName(csrKeyType)}");
            }

            try
            {

                if (config.IsCustomCSRUsedAsIs)
                {

                    // read custom CSR as pem, convert to bytes/der
                    var pemString = string.Join("",
                            config.CustomCSR
                            .Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                            .Where(s => !s.Contains("BEGIN ") && !s.Contains("END ")).ToArray()
                            );

                    var csrBytes = Convert.FromBase64String(pemString);

                    order = await orderContext.Finalize(csrBytes);
                }
                else
                {
                    if (config.AuthorityTokens?.Any() == true)
                    {
                        // CSR is for TnAuthList
                        var csrBuilder = await orderContext.CreateCsr(csrKey);

                        foreach (var token in config.AuthorityTokens)
                        {
                            var parsedToken = CertRequestConfig.GetParsedAtc(token.Token);
                            var tokenValueBytes = CertRequestConfig.GetAuthorityTokenValueBytes(token);
                            if (tokenValueBytes != null)
                            {
                                csrBuilder.CrlDistributionPoints.Add(new Uri(token.Crl));
                                csrBuilder.TnAuthList.Add(tokenValueBytes);
                            }
                        }

                        var csrBytes = csrBuilder.Generate();

                        order = await orderContext.Finalize(csrBytes);
                    }
                    else
                    {
                        var commonNameIsDns = managedCertificate.GetCertificateIdentifiers().Exists(d => d.Value == config.PrimaryDomain && d.IdentifierType == CertIdentifierType.Dns);

                        var csrInfo = new CsrInfo
                        {
                            RequireOcspMustStaple = config.RequireOcspMustStaple
                        };

                        if (!string.IsNullOrEmpty(config.CustomCSR))
                        {
                            // copy subject fields (O, L, C etc) from the custom CSR, our own identifiers and key are used
                            csrInfo.SubjectFields = Certify.Shared.Core.Utils.PKI.CSRUtils.GetCsrSubjectFields(config.CustomCSR);
                        }

                        if (config.IncludeCN == true || caRequiresCN)
                        {
                            if (caRequiresCN)
                            {
                                log?.Warning($"The CA requires a Common Name to be included in the CSR, so it will be automatically included. This is deprecated by the CA/B Forum and should only be used if absolutely necessary.");
                            }

                            csrInfo.CommonName = commonNameIsDns ? _idnMapping.GetAscii(config.PrimaryDomain) : config.PrimaryDomain;
                        }

                        order = await orderContext.Finalize(csrInfo, csrKey, csrIdentifiers);
                    }
                }

                if (order == null)
                {
                    // the CA responded to finalize without an order, fetch the order to see whether finalization took place
                    log?.Warning("The Certificate Authority did not return the order in response to finalization, checking the order status.");

                    order = await orderContext.Resource();

                    if (order == null)
                    {
                        return new ProcessStepResult { ErrorMessage = "Failed to finalize certificate order: the Certificate Authority did not return the order details.", IsSuccess = false };
                    }
                }

                //Theoretically we can remove this as ACME lib now provides this functionality, so we shouldn't hit the Processing state, however we still do for some custom CAs
                if (order.Status == OrderStatus.Processing)
                {
                    // some CAs enter the processing state while they generate the final certificate, so we may need to check the status a few times
                    // https://tools.ietf.org/html/rfc8555#section-7.1.6

                    attempts = 10;

                    while (attempts > 0 && order.Status == OrderStatus.Processing)
                    {
                        var waitMS = _operationRetryWaitMS;
                        if (orderContext.RetryAfter > 0 && orderContext.RetryAfter < 60)
                        {
                            waitMS = orderContext.RetryAfter * 1000;
                        }

                        await Task.Delay(waitMS);

                        order = await orderContext.Resource();
                        attempts--;
                    }
                }

                if (order.Status != OrderStatus.Valid)
                {
                    return new ProcessStepResult { ErrorMessage = $"The CA did not to finalise the certificate order in the allowed time. The final order status was \"{order.Status}\". Your CA can allow more time for order processing by setting the RetryAfter header in their service implementation.", IsSuccess = false };
                }

                certificateChain = await orderContext.Download(preferredChain);

                // Log if the preferred chain was not matched
                if (!string.IsNullOrEmpty(preferredChain) && !certificateChain.MatchesPreferredChain(preferredChain))
                {
                    log?.Warning($"The downloaded certificate chain did not match the requested preferred chain: '{preferredChain}'");
                }

#if NET9_0_OR_GREATER
                cert = X509CertificateLoader.LoadCertificate(certificateChain.Certificate.ToDer());
#else
                cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(certificateChain.Certificate.ToDer());
#endif

                certExpiration = cert.NotAfter;
                certFriendlyName += $"{cert.GetEffectiveDateString()} to {cert.GetExpirationDateString()}";

            }
            catch (AcmeRequestException exp)
            {
                var msg = $"Failed to finalize certificate order:  {exp.Error?.Detail ?? exp.InnerException?.Message ?? exp.Message}";
                log?.Error(msg);

                if (orderMismatchWarning != null)
                {
                    log?.Warning(orderMismatchWarning);
                }

                var subproblems = "";
                if (exp.Error?.Subproblems?.Any() == true)
                {
                    foreach (var sub in exp.Error.Subproblems)
                    {
                        subproblems += $"[{sub.Type}] {sub.Detail}; ";
                    }

                    msg += " [Subproblem Details] " + subproblems;
                }

                return new ProcessStepResult { ErrorMessage = msg, IsSuccess = false, Result = exp.Error };
            }
            catch (TaskCanceledException exp)
            {
                var msg = "Failed to complete certificate request because the request to the CAs ACME API timed out. API may be temporarily unavailable or inaccessible.";
                log?.Error(msg);
                return new ProcessStepResult { ErrorMessage = msg, IsSuccess = false, Result = exp };
            }

            // file will be named as {expiration yyyyMMdd}_{guid} e.g. 20290301_4fd1b2ea-7b6e-4dca-b5d9-e0e7254e568b
            var certId = certExpiration.Value.ToString("yyyyMMdd") + "_" + Guid.NewGuid().ToString().Substring(0, 8);

            if (config.ReusePrivateKey)
            {
                SavePrivateKey(csrKey, primaryIdentifierAsPath);
            }

            var primaryCertOutputFile = string.Empty;

            if (DefaultCertificateFormat == "pem" || DefaultCertificateFormat == "all")
            {
                var pemOutputFile = ExportFullCertPEM(csrKey, certificateChain, primaryIdentifierAsPath);

                if (string.IsNullOrEmpty(primaryCertOutputFile))
                {
                    primaryCertOutputFile = pemOutputFile;
                }
            }

            try
            {
                if (DefaultCertificateFormat == "pfx" || DefaultCertificateFormat == "all")
                {
                    primaryCertOutputFile = ExportFullCertPFX(certFriendlyName, pwd, csrKey, certificateChain, certId, primaryIdentifierAsPath, useModernKeyAlgorithms: useModernPFXBuildAlgs, itemLog: log);
                }
            }
            catch (Exception ex)
            {
                if (DefaultCertificateFormat == "all")
                {
                    // allow PFX build to fail but log it
                    log?.Warning($"The PFX build process failed but the overall request completed OK. This problem should be investigate and resolved if PFX output is required: {ex}");
                }
                else
                {
                    throw;
                }
            }

            return new ProcessStepResult
            {
                IsSuccess = true,
                Result = primaryCertOutputFile,
                SupportingData = cert,
                OptionalCertificateUris = Certify.Shared.Core.Utils.PKI.CertUtils.IsMerkleTreeCertificate(cert)
                    ? await StoreMerkleTreeCredential(log, orderContext, certificateChain, primaryCertOutputFile, preferredChain)
                    : null
            };
        }

        /// <summary>
        /// Store a standalone Merkle Tree Certificate as a PEM credential list alongside its PFX, which can't hold the
        /// certificate properties or the landmark-relative certificate. The order is already complete, so a failure is only logged
        /// </summary>
        /// <returns>URLs of the optional certificates to add to the list once they are available, if any</returns>
        private async Task<List<string>> StoreMerkleTreeCredential(ILog log, IOrderContext orderContext, CertificateChain certificateChain, string certificatePath, string preferredChain)
        {
            var credentialListPath = Certify.Shared.Core.Utils.PKI.MerkleTreeCertificates.GetCredentialListPath(certificatePath);

            if (credentialListPath == null)
            {
                return null;
            }

            var properties = certificateChain.Properties;
            var optionalAlternates = certificateChain.OptionalAlternates;

            try
            {
                // properties are only requested once we know this is a Merkle Tree Certificate, other orders don't need them
                var chainWithProperties = await orderContext.Download(preferredChain, includeProperties: true);

                if (chainWithProperties.Certificate.ToDer().SequenceEqual(certificateChain.Certificate.ToDer()))
                {
                    properties = chainWithProperties.Properties;
                    optionalAlternates = optionalAlternates.Union(chainWithProperties.OptionalAlternates).ToList();
                }
                else
                {
                    log?.Warning("The CA returned a different certificate when asked for the certificate properties, the certificate will be stored without them.");
                }
            }
            catch (Exception exp)
            {
                log?.Warning($"The certificate properties could not be downloaded, the certificate will be stored without them: {exp.Message}");
            }

            try
            {
                File.WriteAllText(credentialListPath, Certify.Shared.Core.Utils.PKI.MerkleTreeCertificates.FormatCredential(properties, GetCertificatesAsPem(certificateChain)));
            }
            catch (Exception exp)
            {
                log?.Warning($"The Merkle Tree Certificate could not be stored as a PEM credential list: {exp.Message}");
                return null;
            }

            return optionalAlternates.Select(u => u.AbsoluteUri).ToList();
        }

        private static List<string> GetCertificatesAsPem(CertificateChain chain) => new[] { chain.Certificate }.Concat(chain.Issuers).Select(c => c.ToPem()).ToList();

        public async Task<OptionalCertificateResult> GetOptionalCertificate(string orderId, string certificateUri)
        {
            try
            {
                var result = await _acme.Order(new Uri(orderId)).DownloadOptionalAlternate(new Uri(certificateUri));

                return new OptionalCertificateResult
                {
                    Properties = result.Chain?.Properties,
                    Certificates = result.Chain == null ? new List<string>() : GetCertificatesAsPem(result.Chain),
                    RetryAfterSeconds = result.RetryAfter
                };
            }
            catch (AcmeRequestException exp)
            {
                return new OptionalCertificateResult { ErrorMessage = exp.Error?.Detail ?? exp.Message, RetryAfterSeconds = exp.RetryAfter };
            }
            catch (Exception exp)
            {
                return new OptionalCertificateResult { ErrorMessage = exp.Message };
            }
        }

        private byte[] GetCACertsFromStore(System.Security.Cryptography.X509Certificates.StoreName storeName)
        {
            // get list of known CAs as Issuer certs from cert store
            // derived from PR idea by @pkiguy https://github.com/webprofusion/certify/pull/340

            try
            {
                var store = new System.Security.Cryptography.X509Certificates.X509Store(
                    storeName,
                    System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);

                store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
                var allCACerts = store.Certificates;

                using (var writer = new StringWriter())
                {
                    var pemWriter = new PemWriter(writer);
                    var certParser = new X509CertificateParser();

                    var certAdded = false;
                    foreach (var c in allCACerts)
                    {
                        try
                        {
                            var parsedCert = certParser.ReadCertificate(c.GetRawCertData());
                            pemWriter.WriteObject(parsedCert);
                            certAdded = true;
                        }
                        catch (Exception exp)
                        {
                            // failed to parse a cert
                            _log?.Error($"Failed to parse CA or intermediate cert: {c.FriendlyName} :: {exp}");
                        }
                    }

                    writer.Flush();

                    if (certAdded)
                    {
                        return System.Text.Encoding.ASCII.GetBytes(writer.ToString());
                    }
                    else
                    {
                        return null;
                    }
                }
            }
            catch (Exception exp)
            {
                _log?.Error($"ACME Provider: failed to prepare CA issuer cache: {exp}");
                return null;
            }
        }

        private byte[] GetCustomCaCertsFromFileStore()
        {
            try
            {
                var customCertPemPath = Path.Combine(_providerSettings.ServiceSettingsBasePath, "custom_ca_certs", "pem");
                var customCertDerPath = Path.Combine(_providerSettings.ServiceSettingsBasePath, "custom_ca_certs", "der");

                var x509CertificateParser = new X509CertificateParser();

                var discoveredCerts = new List<Org.BouncyCastle.X509.X509Certificate>();

                if (System.IO.Directory.Exists(customCertPemPath))
                {

                    var files = System.IO.Directory.GetFiles(customCertPemPath);
                    foreach (var f in files)
                    {
                        try
                        {

                            var cert = x509CertificateParser.ReadCertificate(File.ReadAllBytes(f));
                            discoveredCerts.Add(cert);
                        }
                        catch
                        {
                            // failed to parse this file as a cert
                            _log?.Warning("Invalid Custom CA Cert file found in " + customCertPemPath);
                        }
                    }
                }

                if (System.IO.Directory.Exists(customCertDerPath))
                {

                    var files = System.IO.Directory.GetFiles(customCertDerPath);
                    foreach (var f in files)
                    {
                        try
                        {

                            var cert = x509CertificateParser.ReadCertificate(File.ReadAllBytes(f));
                            discoveredCerts.Add(cert);
                        }
                        catch
                        {
                            // failed to parse this file as a cert
                            _log?.Warning("Invalid Custom CA Cert file found in " + customCertDerPath);
                        }
                    }
                }

                // attempt to parse and add each cert
                using (var writer = new StringWriter())
                {
                    var pemWriter = new PemWriter(writer);

                    var certsAdded = false;
                    foreach (var c in discoveredCerts)
                    {
                        pemWriter.WriteObject(c);
                        certsAdded = true;
                    }

                    writer.Flush();

                    if (certsAdded)
                    {
                        return System.Text.Encoding.ASCII.GetBytes(writer.ToString());
                    }
                    else
                    {
                        return null;
                    }
                }
            }
            catch (Exception exp)
            {
                _log?.Error("GetcustomCACerts: Failed to read custom ca certs. " + exp);
                return null;
            }
        }

        /// <summary>
        /// Compile cache of root and intermediate CAs which may be in use to sign certs
        /// </summary>
        private void RefreshIssuerCertCache()
        {
            if (_providerSettings.EnableIssuerCache)
            {
                try
                {
                    _issuerCertCache = new List<byte[]>();

                    var rootCAs = GetCACertsFromStore(System.Security.Cryptography.X509Certificates.StoreName.Root);
                    if (rootCAs != null)
                    {
                        _issuerCertCache.Add(rootCAs);
                    }

                    var intermediates = GetCACertsFromStore(System.Security.Cryptography.X509Certificates.StoreName.CertificateAuthority);
                    if (intermediates != null)
                    {
                        _issuerCertCache.Add(intermediates);
                    }

                    // custom CA roots
                    var customCARoots = GetCustomCaCertsFromFileStore();
                    if (customCARoots != null)
                    {
                        _issuerCertCache.Add(customCARoots);
                    }

                    // well known CA certs
                    var knownCAs = CertificateAuthority.CoreCertificateAuthorities;
                    foreach (var ca in knownCAs)
                    {
                        foreach (var cert in ca.TrustedRoots)
                        {
                            using (TextReader textReader = new StringReader(cert.Value))
                            {
                                using (var pemReader = new PemReader(textReader))
                                {

                                    var pemObj = pemReader.ReadPemObject();

                                    var certBytes = pemObj.Content;
                                    _issuerCertCache.Add(certBytes);
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    _log?.Warning("AnvilAcmeProvider: Failed to properly cache issuer certs.");
                }
            }
        }

        private IKey LoadSavedPrivateKey(string primaryIdentifierAsPath)
        {
            try
            {
                var storedPrivateKey = Path.GetFullPath(Path.Combine(new string[] { _providerSettings.ServiceSettingsBasePath, "assets", primaryIdentifierAsPath, "privkey.pem" }));

                if (File.Exists(storedPrivateKey))
                {
                    var pem = File.ReadAllText(storedPrivateKey);
                    var key = KeyFactory.FromPem(pem);

                    return key;
                }
                else
                {
                    return null;
                }
            }
            catch (Exception ex)
            {
                _log?.Error(ex, "Failed to load saved private key. File may have been removed, access denied or is invalid PEM");
                return null;
            }
        }

        private bool SavePrivateKey(IKey key, string primaryIdentifierAsPath)
        {
            try
            {
                var storePath = Path.GetFullPath(Path.Combine(new string[] { _providerSettings.ServiceSettingsBasePath, "assets", primaryIdentifierAsPath }));

                if (!System.IO.Directory.Exists(storePath))
                {
                    System.IO.Directory.CreateDirectory(storePath);
                }

                var storedPrivateKey = Path.GetFullPath(Path.Combine(new string[] { _providerSettings.ServiceSettingsBasePath, "assets", primaryIdentifierAsPath, "privkey.pem" }));

                if (!File.Exists(storedPrivateKey))
                {
                    var pem = key.ToPem();
                    File.WriteAllText(storedPrivateKey, pem);

                    return true;
                }
                else
                {
                    _log?.Information("Saved private key file already exists, key file will not be modified.");
                    return false;
                }
            }
            catch (Exception ex)
            {
                _log?.Error(ex, "Failed to save private key.");
                return false;
            }
        }

        /// <remarks>
        /// Old files are removed by the certificate cleanup in maintenance, which knows which files managed certificates still
        /// use. Items with the same primary identifier share this folder, so its newest files are not necessarily this item's.
        /// </remarks>
        private string ExportFullCertPFX(string certFriendlyName, string pwd, IKey csrKey, CertificateChain certificateChain, string certId, string primaryIdentifierPath, bool useModernKeyAlgorithms = false, ILog itemLog = null)
        {
            var storePath = Path.GetFullPath(Path.Combine(new string[] { _providerSettings.ServiceSettingsBasePath, "assets", primaryIdentifierPath }));

            if (!System.IO.Directory.Exists(storePath))
            {
                System.IO.Directory.CreateDirectory(storePath);
            }

            var pfxFile = certId + ".pfx";
            var pfxPath = Path.Combine(storePath, pfxFile);
            var failedBuildMsg = "Failed to build certificate as PFX. Check system date/time is correct and that the issuing CA is a trusted root CA on this machine (or in custom_ca_certs). :";

            if (useModernKeyAlgorithms)
            {
                _log?.Verbose("PFX Build: using modern algorithms");
            }
            else
            {
                _log?.Verbose("PFX Build: using legacy algorithms");
            }

            byte[] pfxBytes;

            try
            {
                var pfx = certificateChain.ToPfx(csrKey);

                // attempt to build pfx cert chain using known issuers and known roots, if this fails it throws an AcmeException
                pfxBytes = pfx.Build(certFriendlyName, pwd, useLegacyKeyAlgorithms: !useModernKeyAlgorithms, skipChainBuild: false);
                File.WriteAllBytes(pfxPath, pfxBytes);
            }
            catch (Exception)
            {
                // if build failed, try refreshing issuer certs and rebuild
                RefreshIssuerCertCache();

                var pfx = certificateChain.ToPfx(csrKey);

                if (_issuerCertCache.Any())
                {
                    foreach (var c in _issuerCertCache)
                    {
                        pfx.AddIssuers(c);
                    }
                }

                try
                {
                    pfxBytes = pfx.Build(certFriendlyName, pwd, useLegacyKeyAlgorithms: !useModernKeyAlgorithms, skipChainBuild: false);
                    File.WriteAllBytes(pfxPath, pfxBytes);
                }
                catch (Exception buildExp)
                {
                    itemLog?.Warning("Failed to build PFX using full chain, build will be attempted using end entity only: {exp}", buildExp.Message);

                    try
                    {
                        pfxBytes = pfx.Build(certFriendlyName, pwd, useLegacyKeyAlgorithms: !useModernKeyAlgorithms, skipChainBuild: true);
                        File.WriteAllBytes(pfxPath, pfxBytes);
                    }
                    catch (Exception ex)
                    {
                        throw new Exception($"{failedBuildMsg} {ex.Message}");
                    }
                }
            }

            return pfxPath;

        }

        private string ExportFullCertPEM(IKey csrKey, CertificateChain certificateChain, string primaryIdentifierPath)
        {
            var storePath = Path.GetFullPath(Path.Combine(new string[] { _providerSettings.ServiceSettingsBasePath, "assets", primaryIdentifierPath }));

            if (!System.IO.Directory.Exists(storePath))
            {
                System.IO.Directory.CreateDirectory(storePath);
            }

            if (!System.IO.Directory.Exists(storePath))
            {
                System.IO.Directory.CreateDirectory(storePath);
            }

            // output standard components: privkey.pem, fullchain.pem

            // privkey.pem
            var privateKeyPath = Path.GetFullPath(Path.Combine(new string[] { storePath, "privkey.pem" }));

            if (!File.Exists(privateKeyPath))
            {
                File.WriteAllText(privateKeyPath, csrKey.ToPem());
            }

            // fullchain.pem - full chain without key
            var fullchainPath = Path.GetFullPath(Path.Combine(new string[] { storePath, "fullchain.pem" }));
            File.WriteAllText(fullchainPath, certificateChain.ToPem());

            return fullchainPath;
        }

        public async Task<StatusMessage> RevokeCertificate(ILog log, ManagedCertificate managedCertificate)
        {
            // get current PFX, extract DER bytes
            try
            {
                var pkcs = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();
                pkcs.Load(File.Open(managedCertificate.CertificatePath, FileMode.Open, FileAccess.Read), "".ToCharArray());

                var certAliases = pkcs.Aliases.GetEnumerator();
                certAliases.MoveNext();

                var certEntry = pkcs.GetCertificate(certAliases.Current.ToString());
                var certificate = certEntry.Certificate;

                // revoke certificate
                var der = certificate.GetEncoded();

                try
                {
                    await _acme.HttpClient.ConsumeNonce();
                }
                catch (Exception)
                {
                    return new StatusMessage
                    {
                        IsOK = false,
                        Message = "Failed to resume communication with Certificate Authority API. Try again later."
                    };
                }

                await _acme.RevokeCertificate(der, RevocationReason.Unspecified, null);
            }
            catch (Exception exp)
            {
                return new StatusMessage { IsOK = false, Message = $"Failed to revoke certificate: {exp.Message}" };
            }

            return new StatusMessage { IsOK = true, Message = "Certificate revoked" };
        }

        public Task<string> GetAcmeAccountStatus() => throw new NotImplementedException();

        public async Task<RenewalInfo> GetRenewalInfo(string certificateId)
        {
            if (string.IsNullOrEmpty(certificateId))
            {
                return null;
            }

            var info = await _acme.GetRenewalInfo(certificateId);

            if (info != null)
            {
                return new RenewalInfo
                {
                    ExplanationURL = info.ExplanationURL,
                    SuggestedWindow = new RenewalWindow
                    {
                        Start = info.SuggestedWindow.Start,
                        End = info.SuggestedWindow.End
                    }
                };
            }
            else
            {
                return null;
            }
        }
    }
}
