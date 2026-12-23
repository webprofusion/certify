using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Providers;
using Certify.Models.Reporting;
using Certify.Models.Shared.Validation;
using Certify.Providers.ACME.Anvil;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Certify.Management
{
    public partial class CertifyManager
    {
        private static object _accountsLock = new object();
        private List<AccountDetails> _accounts;

        /// <summary>
        /// used to set a specific account for testing, instead of loading from config
        /// </summary>
        public AccountDetails OverrideAccountDetails { get; set; }

        /// <summary>
        /// Get the ACME client applicable for the given managed certificate
        /// </summary>
        /// <param name="managedItem"></param>
        /// <returns></returns>
        public virtual async Task<IACMEClientProvider> GetACMEProvider(ManagedCertificate managedItem, AccountDetails caAccount)
        {
            // determine account to use for the given managed cert

            if (caAccount != null)
            {
                _certificateAuthorities.TryGetValue(caAccount?.CertificateAuthorityId, out var ca);

                if (ca != null)
                {
                    var acmeBaseUrl = managedItem.UseStagingMode ? ca.StagingAPIEndpoint : ca.ProductionAPIEndpoint;

                    return await GetACMEProvider(caAccount.StorageKey, acmeBaseUrl, caAccount, ca.AllowUntrustedTls);
                }
                else
                {
                    // Unknown acme CA. May have been removed from CA list.
                    return null;
                }
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// Get the ACME client for the given storage key or create and add a new one
        /// </summary>
        /// <param name="storageKey"></param>
        /// <param name="acmeApiEndpoint"></param>
        /// <param name="account"></param>
        /// <param name="allowUntrustedTls"></param>
        /// <returns></returns>
        private async Task<IACMEClientProvider> GetACMEProvider(string storageKey, string acmeApiEndpoint = null, AccountDetails account = null, bool allowUntrustedTls = false)
        {
            // get or init acme provider required for the given account
            if (_acmeClientProviders.TryGetValue(storageKey, out var provider))
            {
                return provider;
            }
            else
            {
                var userAgent = Util.GetUserAgent();
                var settingBaseFolder = EnvironmentUtil.EnsuredAppDataPath();
                var providerPath = Path.Combine(settingBaseFolder, "certes_" + storageKey);

                var newProvider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = acmeApiEndpoint,
                    ServiceSettingsBasePath = settingBaseFolder,
                    LegacySettingsPath = providerPath,
                    UserAgentName = userAgent,
                    AllowUntrustedTls = allowUntrustedTls,
                    DefaultACMERetryIntervalSeconds = CoreAppSettings.Current.DefaultACMERetryInterval,
                    EnableIssuerCache = CoreAppSettings.Current.EnableIssuerCache
                });

                if (!_useWindowsNativeFeatures)
                {
                    newProvider.DefaultCertificateFormat = "all";
                }

                await newProvider.InitProvider(_serviceLog, account);

                _acmeClientProviders.TryAdd(storageKey, newProvider);

                return newProvider;
            }
        }

        /// <summary>
        /// Get the applicable Account Details for this managed item
        /// </summary>
        /// <param name="item">managed certificate to determine account details for</param>
        /// <param name="allowCache">if true, allow use of cached account list</param>
        /// <param name="allowFailover">if true, select a fallback CA account if item has recently failed renewal, if false use same account as last renewal/attempt</param>
        /// <param name="logOnFailure">if true, log when no matching ACME account can be found</param>
        /// <returns>Account Details or null if there is no matching account</returns>
        public virtual async Task<AccountDetails> GetAccountDetails(ManagedCertificate item, bool allowCache = true, bool allowFailover = false, bool isResumedOrder = false, bool logOnFailure = true)
        {
            if (OverrideAccountDetails != null)
            {
                return OverrideAccountDetails;
            }

            List<AccountDetails> accounts = null;

            if (allowCache)
            {
                if (_accounts?.Any() != true)
                {
                    accounts = await GetAccountRegistrations();

                    lock (_accountsLock)
                    {
                        if (accounts?.Any() == true)
                        {
                            _accounts = accounts?.ToList();
                        }
                    }
                }
                else
                {
                    accounts = _accounts;
                }
            }
            else
            {
                accounts = await GetAccountRegistrations();
            }

            if (item == null)
            {
                // if not using a specific managed item, get first account details we have
                var a = accounts
                    .Where(ac => ac.IsStagingAccount == false && !string.IsNullOrEmpty(ac.Email))
                    .FirstOrDefault();

                if (a != null)
                {
                    return a;
                }
                else
                {
                    // fallback to first staging account
                    return accounts.Where(ac => ac.IsStagingAccount == true).FirstOrDefault();
                }
            }

            var currentCA = GetCurrentCAId(item);
            var reusingLastCA = false;

            if (isResumedOrder && !allowFailover && !string.IsNullOrEmpty(item.LastAttemptedCA) && currentCA != item.LastAttemptedCA)
            {
                // if we have a last attempted CA and we are not looking to failover, use the same CA as last time (e.g. when resuming orders after completing challenges)
                // TODO: if item has previously failed over the CA will stick with the last one rather than the default.
                currentCA = item.LastAttemptedCA;
                reusingLastCA = true;
            }

            // get current account details for this CA (depending on whether this managed certificate uses staging mode or not)
            var defaultMatchingAccount = accounts.FirstOrDefault(a => a.CertificateAuthorityId == currentCA && a.IsStagingAccount == item.UseStagingMode);

            if (defaultMatchingAccount == null && reusingLastCA)
            {
                // CA used last no longer has an account, determine default
                currentCA = GetCurrentCAId(item);
                defaultMatchingAccount = accounts.FirstOrDefault(a => a.CertificateAuthorityId == currentCA && a.IsStagingAccount == item.UseStagingMode);
            }

            if (CoreAppSettings.Current.EnableAutomaticCAFailover && allowFailover && item.RequestConfig?.DisableCAFailover != true)
            {
                //If failover enabled check if we want to use this or a fallback account
                defaultMatchingAccount = RenewalManager.SelectCAWithFailover(_certificateAuthorities.Values, accounts, item, defaultMatchingAccount);
            }

            if (defaultMatchingAccount == null)
            {
                if (logOnFailure)
                {
                    var log = ManagedCertificateLog.GetLogger(item.Id, LogLevel.Error);
                    log?.Error($"Failed to match ACME account for managed certificate. Cannot continue request. :: {item.Name} CA: {currentCA} {(item.UseStagingMode ? "[Staging Mode]" : "[Production]")}");
                }

                return null;
            }
            else
            {
                // We have a matching CA account. 

                return defaultMatchingAccount;
            }
        }

        private string GetCurrentCAId(ManagedCertificate item)
        {
            // determine the current CA which is either the app default, the global CA pref, or specific to this managed cert

            var currentCA = CoreAppSettings.Current.DefaultCertificateAuthority ?? StandardCertAuthorities.LETS_ENCRYPT;

            if (item != null)
            {
                if (!string.IsNullOrEmpty(item.CertificateAuthorityId))
                {
                    currentCA = item.CertificateAuthorityId;
                }
            }

            return currentCA;
        }

        /// <summary>
        /// Get decrypted ACME accounts details
        /// </summary>
        /// <param name="credential"></param>
        /// <returns></returns>
        private async Task<AccountDetails> GetAccountDetailsFromCredential(Models.Config.StoredCredential credential)
        {
            var json = await _credentialsManager.GetUnlockedCredential(credential.StorageKey);

            if (!string.IsNullOrEmpty(json))
            {
                var account = JsonConvert.DeserializeObject<AccountDetails>(json);

                if (account.CertificateAuthorityId == null)
                {
                    account.CertificateAuthorityId = StandardCertAuthorities.LETS_ENCRYPT;
                }

                if (string.IsNullOrEmpty(account.AccountKeyType) && !string.IsNullOrEmpty(account.AccountKey))
                {
                    account.AccountKeyType = Certify.Shared.Core.Utils.PKI.CSRUtils.GetPrivateKeyType(account.AccountKey);
                }

                return account;
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// Get decrypted list of all ACME accounts
        /// </summary>
        /// <returns></returns>
        public Task<List<AccountDetails>> GetAccountRegistrations() => GetAccountRegistrations(includeUnreadable: false);

        /// <summary>
        /// Get decrypted list of all ACME accounts
        /// </summary>
        /// <param name="includeUnreadable">if true, an account which cannot be decrypted is listed by its stored title with <see cref="AccountDetails.IsUnreadable"/> set, so that it can be shown and removed</param>
        /// <returns></returns>
        private async Task<List<AccountDetails>> GetAccountRegistrations(bool includeUnreadable)
        {
            var list = new List<AccountDetails>();

            var acmeCredentials = await _credentialsManager.GetCredentials(StandardAuthTypes.STANDARD_ACME_ACCOUNT);
            if (acmeCredentials.Any())
            {

                // got stored acme accounts
                foreach (var c in acmeCredentials)
                {
                    try
                    {
                        var acc = await GetAccountDetailsFromCredential(c);
                        if (acc != null)
                        {
                            list.Add(acc);
                        }
                    }
                    catch (Exception exp)
                    {
                        _serviceLog?.Error($"Failed to decrypt Account Credentials [{c.Title}] {exp.Message}");

                        if (includeUnreadable)
                        {
                            list.Add(new AccountDetails { ID = c.StorageKey, StorageKey = c.StorageKey, Title = c.Title, IsUnreadable = true });
                        }
                    }
                }
            }
            else
            {
                // no stored acme accounts, need to migrate or there are no existing accounts
            }

            return list;
        }

        /// <summary>
        /// Perform an ACME account registration and store the new account as a stored credential
        /// </summary>
        /// <param name="reg"></param>
        /// <returns></returns>
        public async Task<Models.Config.ActionResult> AddAccount(ContactRegistration reg)
        {
            // there is one registered contact per account type (per CA, Prod or Staging)

            // attempt to register the new contact
            if (reg.AgreedToTermsAndConditions)
            {

                // new provider needed for this new account
                var storageKey = Guid.NewGuid().ToString();

                _certificateAuthorities.TryGetValue(reg.CertificateAuthorityId, out var certAuthority);

                if (certAuthority == null)
                {
                    return new ActionResult("Invalid Certificate Authority specified.", false);
                }

                var acmeProvider = await GetACMEProvider(storageKey, reg.IsStaging ? certAuthority.StagingAPIEndpoint : certAuthority.ProductionAPIEndpoint, null, certAuthority.AllowUntrustedTls);

                _serviceLog?.Information($"Registering account with ACME CA {acmeProvider.GetAcmeBaseURI()}]: {reg.EmailAddress}");

                var addedAccount = await acmeProvider.AddNewAccountAndAcceptTOS(_serviceLog, reg.EmailAddress, reg.EabKeyId, reg.EabKey, reg.EabKeyAlgorithm, reg.ImportedAccountURI, reg.ImportedAccountKey, reg.AccountKeyType);

                if (addedAccount.IsSuccess)
                {
                    // store new account details as credentials
                    addedAccount.Result.ID = storageKey;
                    addedAccount.Result.StorageKey = storageKey;
                    addedAccount.Result.Title = reg.Title?.Trim() ?? string.Empty;
                    addedAccount.Result.CertificateAuthorityId = certAuthority.Id;
                    addedAccount.Result.IsStagingAccount = reg.IsStaging;

                    addedAccount.Result.EabKeyId = reg.EabKeyId;
                    addedAccount.Result.EabKey = reg.EabKey;
                    addedAccount.Result.EabKeyAlgorithm = reg.EabKeyAlgorithm;
                    addedAccount.Result.PreferredChain = reg.PreferredChain;

                    await StoreAccountAsCredential(addedAccount.Result);
                }

                // invalidate accounts cache
                lock (_accountsLock)
                {
                    _accounts?.Clear();
                }

                return addedAccount;
            }
            else
            {
                // did not agree to terms
                return new ActionResult("You must agree to the terms and conditions of the Certificate Authority to register with them.", false);
            }
        }

        /// <summary>
        /// Perform an ACME account registration and store the new account as a stored credential
        /// </summary>
        /// <param name="reg"></param>
        /// <returns></returns>
        public async Task<Models.Config.ActionResult> UpdateAccountContact(string storageKey, ContactRegistration reg)
        {
            if (reg == null)
            {
                return new ActionResult("Account details are required.", false);
            }

            // attempt to update the account
            if (reg.AgreedToTermsAndConditions)
            {
                var (account, certAuthority, acmeProvider) = await GetAccountAndACMEProvider(storageKey);

                if (account != null)
                {
                    var newEmail = reg.EmailAddress?.Trim() ?? string.Empty;
                    var existingEmail = account.Email?.Trim() ?? string.Empty;
                    var emailChanged = !string.Equals(existingEmail, newEmail, StringComparison.OrdinalIgnoreCase);

                    if (emailChanged)
                    {
                        if (certAuthority?.RequiresEmailAddress == true && string.IsNullOrWhiteSpace(newEmail))
                        {
                            return new ActionResult("An email address is required by this Certificate Authority.", false);
                        }

                        if (acmeProvider == null)
                        {
                            return new ActionResult("Failed to match account to known ACME provider.", false);
                        }

                        _serviceLog?.Information($"Updating account with ACME CA {certAuthority?.Title}]: {newEmail}");

                        var updatedAccount = await acmeProvider.UpdateAccount(_serviceLog, newEmail, reg.AgreedToTermsAndConditions);

                        if (!updatedAccount.IsSuccess)
                        {
                            return updatedAccount;
                        }

                        account.Email = newEmail;
                        account.AccountKey = updatedAccount.Result.AccountKey;
                        account.AccountKeyType = updatedAccount.Result.AccountKeyType ?? account.AccountKeyType;
                        account.AccountFingerprint = updatedAccount.Result.AccountFingerprint;
                    }

                    account.Title = reg.Title?.Trim() ?? string.Empty;
                    if (reg.PreferredChain != null)
                    {
                        account.PreferredChain = reg.PreferredChain;
                    }

                    await StoreAccountAsCredential(account);

                    // invalidate accounts cache
                    lock (_accountsLock)
                    {
                        _accounts?.Clear();
                    }

                    return new ActionResult("Account updated.", true);
                }
                else
                {
                    return new ActionResult("Account not found.", false);
                }
            }
            else
            {
                // did not agree to terms
                return new ActionResult("You must agree to the terms and conditions of the Certificate Authority to register with them.", false);
            }
        }

        /// <summary>
        /// Store an ACME account as a Stored Credential
        /// </summary>
        /// <param name="account"></param>
        /// <returns></returns>
        private async Task StoreAccountAsCredential(AccountDetails account)
        {
            await _credentialsManager.Update(new Models.Config.StoredCredential
            {
                StorageKey = account.ID ?? Guid.NewGuid().ToString(),
                ProviderType = StandardAuthTypes.STANDARD_ACME_ACCOUNT,
                Secret = JsonConvert.SerializeObject(account),
                Title = !string.IsNullOrWhiteSpace(account.Title)
                    ? account.Title
                    : $"{account.CertificateAuthorityId}_{(account.IsStagingAccount ? "Staging" : "Production")}"
            });
        }

        /// <summary>
        /// Delete an ACME account from stored credentials
        /// </summary>
        /// <param name="storageKey"></param>
        /// <returns></returns>
        public async Task<ActionResult> RemoveAccount(string storageKey, bool includeAccountDeactivation = false)
        {
            var (account, certAuthority, acmeProvider) = await GetAccountAndACMEProvider(storageKey);

            // an account which cannot be decrypted is not found above, but its stored credential can still be removed
            var isUnreadable = account == null && (await _credentialsManager.GetCredential(storageKey))?.ProviderType == StandardAuthTypes.STANDARD_ACME_ACCOUNT;

            if (account != null || isUnreadable)
            {
                _serviceLog?.Information($"Deleting account {storageKey}: " + (account?.AccountURI ?? "(could not be decrypted)"));

                var result = await _credentialsManager.Delete(_itemManager, storageKey);

                // invalidate accounts cache
                lock (_accountsLock)
                {
                    _accounts?.Clear();
                }

                if (isUnreadable && result.IsSuccess)
                {
                    // the account no longer counts towards the stored credentials warning
                    await CheckStoredCredentials();
                }

                // attempt acme account deactivation. The account is already removed here and the outcome is only logged,
                // so the caller does not wait on a CA which may be slow or unreachable.
                if (result.IsSuccess && includeAccountDeactivation && acmeProvider != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var resultOK = await acmeProvider.DeactivateAccount(_serviceLog);

                            if (resultOK)
                            {
                                _serviceLog?.Information($"Deactivated account {storageKey} with CA {certAuthority.Id}");
                            }
                            else
                            {
                                _serviceLog?.Error($"Error deactivating account with CA {storageKey} {certAuthority.Id} ");
                            }
                        }
                        catch (Exception ex)
                        {
                            _serviceLog?.Error(ex, $"Error deactivating account {storageKey}: " + ex.Message);
                        }
                    });
                }

                return new ActionResult("RemoveAccount", result.IsSuccess);
            }
            else
            {
                return new ActionResult("Account not found.", false);
            }
        }

        /// <summary>
        /// Get an ACME account with its account key, to add the same account to another instance. The EAB key is left
        /// out, as an existing account is added from its account URI and key alone.
        /// </summary>
        /// <param name="storageKey"></param>
        /// <returns></returns>
        public async Task<AcmeAccountExportResult> ExportAccount(string storageKey)
        {
            var account = (await GetAccountRegistrations()).FirstOrDefault(a => a.StorageKey == storageKey);

            if (account == null)
            {
                return new AcmeAccountExportResult { IsSuccess = false, Message = "Account not found." };
            }

            _serviceLog?.Warning($"Exporting account {storageKey}: {account.AccountURI}");

            account.EabKey = null;

            return new AcmeAccountExportResult { IsSuccess = true, Message = "OK", Result = account };
        }

        /// <summary>
        /// Return the account details and acme provider for the given account storage key
        /// </summary>
        /// <param name="storageKey"></param>
        /// <returns></returns>
        public virtual async Task<(AccountDetails account, CertificateAuthority certAuthority, IACMEClientProvider acmeProvider)> GetAccountAndACMEProvider(string storageKey)
        {
            var accounts = await GetAccountRegistrations();

            AccountDetails account = accounts.FirstOrDefault(a => a.StorageKey == storageKey);
            IACMEClientProvider acmeProvider = null;
            CertificateAuthority certAuthority = null;

            if (account != null)
            {
                _certificateAuthorities.TryGetValue(account?.CertificateAuthorityId, out certAuthority);

                if (certAuthority != null)
                {
                    acmeProvider = await GetACMEProvider(storageKey, account.IsStagingAccount ? certAuthority.StagingAPIEndpoint : certAuthority.ProductionAPIEndpoint, account, certAuthority.AllowUntrustedTls);
                }
            }

            return (account, certAuthority, acmeProvider);

        }

        /// <summary>
        /// The dns-persist-01 values each ACME account's CA publishes in its directory, used to build and check
        /// _validation-persist records. Each account's ACME provider caches the directory once fetched.
        /// </summary>
        public async Task<List<DnsPersistDirectoryInfo>> GetDnsPersistDirectoryInfo()
        {
            var accounts = await GetAccountRegistrations();

            return (await Task.WhenAll(accounts.Select(GetDnsPersistDirectoryInfo))).ToList();
        }

        private async Task<DnsPersistDirectoryInfo> GetDnsPersistDirectoryInfo(AccountDetails account)
        {
            var info = new DnsPersistDirectoryInfo
            {
                AccountUri = account.AccountURI,
                CertificateAuthorityId = account.CertificateAuthorityId,
                IsStagingAccount = account.IsStagingAccount,
                AccountThumbprint = DnsPersistRecordBuilder.GetThumbprintFromFingerprint(account.AccountFingerprint)
            };

            try
            {
                if (_certificateAuthorities.TryGetValue(account.CertificateAuthorityId ?? string.Empty, out var certAuthority) && !string.IsNullOrEmpty(account.StorageKey))
                {
                    var acmeProvider = await GetACMEProvider(account.StorageKey, account.IsStagingAccount ? certAuthority.StagingAPIEndpoint : certAuthority.ProductionAPIEndpoint, account, certAuthority.AllowUntrustedTls);

                    // a CA which does not answer must not hold up the values of every other account
                    var directory = await TaskWithTimeoutAndException(acmeProvider.GetAcmeDirectory(), _dnsPersistDirectoryTimeout);

                    if (directory?.Meta != null)
                    {
                        info.IsDirectoryAvailable = true;
                        info.IssuerDomainNames = directory.Meta.IssuerDomainNames?.ToList();
                        info.AccountHashPrefix = directory.Meta.AccountHashPrefix;
                        info.CaaIdentities = directory.Meta.CaaIdentities?.ToList();
                    }
                    else if (directory != null)
                    {
                        info.IsDirectoryAvailable = true;
                    }
                }
            }
            catch (TimeoutException)
            {
                _serviceLog?.Warning($"Could not fetch the ACME directory for account {account.AccountURI}: the CA did not respond within {_dnsPersistDirectoryTimeout.TotalSeconds} seconds.");
            }
            catch (Exception ex)
            {
                _serviceLog?.Warning($"Could not fetch the ACME directory for account {account.AccountURI}: {ex.Message}");
            }

            return info;
        }

        /// <summary>
        /// How long to wait for a CA's directory when reading its dns-persist-01 values
        /// </summary>
        private static readonly TimeSpan _dnsPersistDirectoryTimeout = TimeSpan.FromSeconds(10);

        public async Task<ActionResult<AccountDetails>> ChangeAccountKey(string storageKey, string newKeyPEM = null, string newKeyType = null)
        {
            var (account, certAuthority, acmeProvider) = await GetAccountAndACMEProvider(storageKey);

            if (account != null && acmeProvider != null)
            {
                // perform account key change
                _serviceLog?.Information($"Changing account key for {storageKey}: " + account.AccountURI);

                try
                {
                    var result = await acmeProvider.ChangeAccountKey(_serviceLog, newKeyPEM, newKeyType);

                    if (!result.IsSuccess)
                    {
                        // failed
                        _serviceLog?.Error(result.Message);
                        return result;
                    }
                    else
                    {
                        // ok, store updated account details
                        account.AccountFingerprint = result.Result.AccountFingerprint;
                        account.AccountKey = result.Result.AccountKey;
                        account.AccountKeyType = result.Result.AccountKeyType ?? account.AccountKeyType;

                        await StoreAccountAsCredential(account);

                        // invalidate accounts cache
                        lock (_accountsLock)
                        {
                            _accounts?.Clear();
                        }

                        result.Result = account;
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    var msg = $"Failed to performing account key rollover {storageKey}: " + ex.Message;
                    _serviceLog?.Error(ex, msg);
                    return new ActionResult<AccountDetails>(msg, false);
                }
            }
            else
            {
                return new ActionResult<AccountDetails>("Failed to match account to known ACME provider", false);
            }
        }

        /// <summary>
        /// Upgrade legacy storage of ACME account details and convert to stored credentials
        /// </summary>
        /// <returns></returns>
        private async Task PerformAccountUpgrades()
        {
            // check if there are no registered contacts, if so see if we are upgrading from a vault

            var accounts = await GetAccountRegistrations();

            if (!accounts.Any())
            {
                // if we have no accounts we need to check for required upgrades
                // contacts may be JSON or legacy vault 

                // create provider pointing to legacy storage
                var apiEndpoint = _certificateAuthorities[StandardCertAuthorities.LETS_ENCRYPT].ProductionAPIEndpoint;
                var settingBaseFolder = EnvironmentUtil.EnsuredAppDataPath();
                var providerPath = System.IO.Path.Combine(settingBaseFolder, "certes");
                var provider = new AnvilACMEProvider(new AnvilACMEProviderSettings
                {
                    AcmeBaseUri = apiEndpoint,
                    ServiceSettingsBasePath = settingBaseFolder,
                    LegacySettingsPath = providerPath,
                    UserAgentName = Util.GetUserAgent(),
                    DefaultACMERetryIntervalSeconds = CoreAppSettings.Current.DefaultACMERetryInterval,
                    EnableIssuerCache = CoreAppSettings.Current.EnableIssuerCache
                });

                await provider.InitProvider(_serviceLog);

                var acc = provider.GetCurrentAcmeAccount();
                if (acc != null)
                {
                    // we have a legacy certes account to migrate to the newer account store
                    var newId = Guid.NewGuid().ToString();
                    acc.ID = newId;
                    acc.StorageKey = newId;
                    acc.IsStagingAccount = false;
                    acc.CertificateAuthorityId = StandardCertAuthorities.LETS_ENCRYPT;
                    accounts.Add(acc);
                    await StoreAccountAsCredential(acc);
                }
            }

            // invalidate accounts cache
            lock (_accountsLock)
            {
                _accounts?.Clear();
            }
        }

        /// <summary>
        /// Refresh cached list of known certificate authorities and return the current list
        /// </summary>
        /// <returns></returns>
        public async Task<List<CertificateAuthority>> GetCertificateAuthorities()
        {
            LoadCertificateAuthorities();

            return await Task.FromResult(_certificateAuthorities.Values.OrderBy(a => a.Title).ToList());
        }

        /// <summary>
        /// Discard cached ACME provider instances for the given CA, so that a change to the CA config
        /// (such as an edited ACME directory URL) applies on next use instead of requiring a service restart.
        /// </summary>
        /// <param name="certificateAuthorityId"></param>
        private async Task DiscardCachedACMEProviders(string certificateAuthorityId)
        {
            if (string.IsNullOrEmpty(certificateAuthorityId))
            {
                return;
            }

            try
            {
                // providers are cached per account, so discard the provider for each account belonging to this CA
                var accounts = await GetAccountRegistrations();

                foreach (var storageKey in accounts
                    .Where(a => a.CertificateAuthorityId == certificateAuthorityId && !string.IsNullOrEmpty(a.StorageKey))
                    .Select(a => a.StorageKey))
                {
                    _acmeClientProviders.TryRemove(storageKey, out _);
                }
            }
            catch (Exception exp)
            {
                // if accounts can't be enumerated we can't discard selectively, so discard all cached providers
                _serviceLog?.Warning($"Could not identify ACME accounts for {certificateAuthorityId}, discarding all cached ACME providers: {exp.Message}");

                _acmeClientProviders.Clear();
            }
        }

        /// <summary>
        /// Add/Update details of a custom ACME CA
        /// </summary>
        /// <param name="certificateAuthority"></param>
        /// <returns></returns>
        public async Task<ActionResult> UpdateCertificateAuthority(CertificateAuthority certificateAuthority)
        {

            try
            {
                if (_certificateAuthorities.Any(c => c.Key == certificateAuthority.Id && c.Value.IsCustom == false))
                {
                    // can't modify built in CAs
                    return new ActionResult("Default Certificate Authorities cannot be modified.", false);
                }

                var customCAs = SettingsManager.GetCustomCertificateAuthorities();

                var customCa = customCAs.FirstOrDefault(c => c.Id == certificateAuthority.Id);

                if (customCa != null)
                {
                    // replace
                    customCAs.Remove(customCa);
                }

                customCAs.Add(certificateAuthority);

                //store updated CAs
                if (SettingsManager.SaveCustomCertificateAuthorities(customCAs))
                {
                    // apply the updated config in memory. Note the previously cached copy is a different object
                    // instance (custom CAs are deserialized from disk on each read) so this is a set, not a TryUpdate.
                    _certificateAuthorities[certificateAuthority.Id] = certificateAuthority;

                    await DiscardCachedACMEProviders(certificateAuthority.Id);

                    return new ActionResult("OK", true);
                }
                else
                {
                    return new ActionResult($"The certificate authority could not be updated.", false);
                }
            }
            catch (Exception exp)
            {
                // failed to load custom CAs
                _serviceLog?.Error(exp.Message);

                return await Task.FromResult(new ActionResult($"An error occurred saving the updated Certificate Authorities list: {exp.Message}", false));

            }
        }

        /// <summary>
        /// Remove a custom ACME CA
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<ActionResult> RemoveCertificateAuthority(string id)
        {
            var customCAs = SettingsManager.GetCustomCertificateAuthorities();

            var customCa = customCAs.FirstOrDefault(c => c.Id == id);

            if (customCa != null)
            {
                customCAs.Remove(customCa);

                if (SettingsManager.SaveCustomCertificateAuthorities(customCAs))
                {
                    _certificateAuthorities.TryRemove(id, out _);

                    await DiscardCachedACMEProviders(id);

                    return new ActionResult("OK", true);
                }
                else
                {
                    return new ActionResult($"An error occurred removing the indicated Custom CA {id} from the Certificate Authorities list.", false);
                }
            }
            else
            {
                return new ActionResult($"The certificate authority {id} was not found in the list of custom CAs and could not be removed.", false);
            }
        }

        /// <summary>
        /// Load cached set of ACME Certificate authorities
        /// </summary>
        private void LoadCertificateAuthorities()
        {
            bool alreadyLoaded = _certificateAuthorities.Any();

            _certificateAuthorities.Clear();

            // load core CAs and custom CAs
            foreach (var ca in CertificateAuthority.CoreCertificateAuthorities)
            {
                _certificateAuthorities.TryAdd(ca.Id, ca);
            }

            try
            {
                var customCAs = SettingsManager.GetCustomCertificateAuthorities();

                foreach (var ca in customCAs)
                {
                    _certificateAuthorities.TryAdd(ca.Id, ca);
                }

                if (!alreadyLoaded)
                {
                    AddSystemStatusItem(
                        SystemStatusCategories.SERVICE_CORE,
                        SystemStatusKeys.SERVICE_CORE_CA_CUSTOM_LOAD,
                        title: "Core Service Load Custom CAs",
                        description: $"Loaded custom Certificate Authority config"
                    );
                }
            }
            catch (Exception exp)
            {
                // failed to load custom CAs
                _serviceLog?.Error(exp.Message);

                AddSystemStatusItem(
                    SystemStatusCategories.SERVICE_CORE,
                    SystemStatusKeys.SERVICE_CORE_CA_CUSTOM_LOAD,
                    title: "Core Service Load Custom CAs",
                    description: $"Failed to load one or more custom CA configurations",
                    hasError: true
                );
            }
        }
    }
}
