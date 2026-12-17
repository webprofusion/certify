using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Providers;
using Certify.Models.Utils;
using Certify.Shared;

namespace Certify.UI.ViewModel
{
    public partial class AppViewModel : BindableBase
    {
        /// <summary>
        /// Cached list of known certificate authorities
        /// </summary>
        public ObservableCollection<CertificateAuthority> CertificateAuthorities = [];

        /// <summary>
        /// Refresh cached list of Certificate Authorities
        /// </summary>
        /// <returns></returns>
        public async Task RefreshCertificateAuthorityList()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            var list = await client.GetCertificateAuthorities();

            CertificateAuthorities.Clear();

            foreach (var a in list)
            {
                CertificateAuthorities.Add(a);
            }

            RaisePropertyChangedEvent(nameof(CertificateAuthorities));
        }

        /// <summary>
        /// Save updated details for a certificate authority via service
        /// </summary>
        /// <param name="ca"></param>
        /// <returns></returns>
        public async Task<ActionResult> UpdateCertificateAuthority(CertificateAuthority ca)
        {
            var result = await _certifyClient.UpdateCertificateAuthority(ca, authContext: null);

            if (result.IsSuccess)
            {
                await RefreshCertificateAuthorityList();
            }

            return result;
        }

        /// <summary>
        /// Delete specific certificate authority via service
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<ActionResult> DeleteCertificateAuthority(string id)
        {
            var result = await _certifyClient.DeleteCertificateAuthority(id);

            if (result.IsSuccess)
            {
                await RefreshCertificateAuthorityList();
            }

            return result;
        }

        /// <summary>
        /// Refresh all data from our data store
        /// </summary>
        /// <returns></returns>
        public async Task RefreshAllDataStoreItems()
        {
            if (!TryGetAvailableCertifyClient(out _))
            {
                return;
            }

            await RefreshCertificateAuthorityList();
            await RefreshStoredCredentialsList();
            await RefreshAccountsList();
            await RefreshManagedCertificates();
        }
        /// <summary>
        /// Cached list of current ACME accounts
        /// </summary>
        public ObservableCollection<AccountDetails> AccountDetails = [];

        private string GetAccountCATitle(AccountDetails account)
        {
            var ca = CertificateAuthorities.FirstOrDefault(c => c.Id == account.CertificateAuthorityId);
            return $"{ca?.Title.AsNullWhenBlank() ?? "[Unknown CA]"} [{(account.IsStagingAccount ? "Staging" : "Production")}]";
        }

        /// <summary>
        /// The CA an account is for and whether it is staging or production, followed by the custom title if it has one
        /// </summary>
        public string GetAccountDisplayTitle(AccountDetails account)
        {
            var caTitle = GetAccountCATitle(account);
            return string.IsNullOrWhiteSpace(account.Title) ? caTitle : $"{caTitle} - {account.Title}";
        }

        /// <summary>
        /// Refresh cached list of ACME accounts
        /// </summary>
        /// <returns></returns>
        public async Task RefreshAccountsList()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            var list = await client.GetAccounts();

            _dnsPersistDirectories = null;

            AccountDetails.Clear();

            // not sorted by custom title: accounts for the same CA stay in service order, as a request uses the first one
            foreach (var a in list.OrderBy(GetAccountCATitle))
            {
                AccountDetails.Add(a);
            }
        }

        private List<Models.Shared.Validation.DnsPersistDirectoryInfo> _dnsPersistDirectories;

        /// <summary>
        /// What each ACME account's CA publishes about dns-persist-01. This contacts the CAs, so the result is kept
        /// until the accounts change. Null if it could not be read, so a later call tries again.
        /// </summary>
        public async Task<List<Models.Shared.Validation.DnsPersistDirectoryInfo>> GetDnsPersistDirectoryInfo()
        {
            if (_dnsPersistDirectories != null)
            {
                return _dnsPersistDirectories;
            }

            if (!TryGetAvailableCertifyClient(out var client))
            {
                return null;
            }

            try
            {
                _dnsPersistDirectories = await client.GetDnsPersistDirectoryInfo() ?? new List<Models.Shared.Validation.DnsPersistDirectoryInfo>();
            }
            catch
            {
                // the service may be unavailable, or an older one may not provide this, in which case records use the plain account URL
                return null;
            }

            return _dnsPersistDirectories;
        }

        /// <summary>
        /// True if one or more ACME accounts registered
        /// </summary>
        public virtual bool HasRegisteredContacts => AccountDetails.Any();

        /// <summary>
        /// Add ACME contaxt registration via service
        /// </summary>
        /// <param name="reg"></param>
        /// <returns></returns>
        internal async Task<ActionResult> AddContactRegistration(ContactRegistration reg)
        {
            try
            {
                var result = await _certifyClient.AddAccount(reg);

                RaisePropertyChangedEvent(nameof(HasRegisteredContacts));
                return result;
            }
            catch (Exception exp)
            {
                return new ActionResult("Contact Registration could not be completed. [" + exp.Message + "]", false);
            }
        }

        internal async Task<ActionResult> UpdateContactRegistration(ContactRegistration reg)
        {
            try
            {
                var result = await _certifyClient.UpdateAccountContact(reg);

                RaisePropertyChangedEvent(nameof(HasRegisteredContacts));
                return result;
            }
            catch (Exception exp)
            {
                return new ActionResult("Account update could not be completed. [" + exp.Message + "]", false);
            }
        }

        /// <summary>
        /// Remove stored ACME account registration and refresh cached list
        /// </summary>
        /// <param name="storageKey"></param>
        /// <param name="deactivate"></param>
        /// <returns></returns>
        internal async Task<ActionResult> RemoveAccount(string storageKey, bool deactivate)
        {
            var result = await _certifyClient.RemoveAccount(storageKey, deactivate);

            await RefreshAccountsList();
            RaisePropertyChangedEvent(nameof(HasRegisteredContacts));
            RaisePropertyChangedEvent(nameof(AccountDetails));
            return result;
        }

        internal async Task<ActionResult> ChangeAccountKey(string storageKey, string newKeyPem, string newKeyType = null)
        {
            var result = await _certifyClient.ChangeAccountKey(storageKey, newKeyPem, newKeyType);

            if (result?.IsSuccess == true)
            {
                await RefreshAccountsList();
            }

            return result;
        }

        /* Stored Credentials */

        private object _storedCredentialsLock = new object();

        /// <summary>
        /// Cached collection of stored credentials
        /// </summary>
        public ObservableCollection<StoredCredential> StoredCredentials { get; set; } = [];

        /// <summary>
        /// Update a given stored credential via service
        /// </summary>
        /// <param name="credential"></param>
        /// <returns></returns>
        public async Task<StoredCredential> UpdateCredential(StoredCredential credential)
        {
            var result = await _certifyClient.UpdateCredentials(credential);
            await RefreshStoredCredentialsList();

            return result;
        }

        /// <summary>
        /// Delete a given credential via service
        /// </summary>
        /// <param name="credentialKey"></param>
        /// <returns></returns>
        public async Task<ActionResult> DeleteCredential(string credentialKey)
        {
            if (credentialKey == null)
            {
                return new ActionResult("Cannot delete. Credential key not specified", isSuccess: false);
            }

            var result = await _certifyClient.DeleteCredential(credentialKey);
            await RefreshStoredCredentialsList();

            return result;
        }

        /// <summary>
        /// Test a given credential (if the credential type supports it)
        /// </summary>
        /// <param name="credentialKey"></param>
        /// <returns></returns>
        public async Task<ActionResult> TestCredentials(string credentialKey)
        {
            var result = await _certifyClient.TestCredentials(credentialKey);

            return result;
        }

        /// <summary>
        /// Refresh cached list of stored credentials
        /// </summary>
        /// <returns></returns>
        public async Task RefreshStoredCredentialsList()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            var list = await client.GetCredentials();

            if (StoredCredentials == null)
            {
                StoredCredentials = [];
                System.Windows.Data.BindingOperations.EnableCollectionSynchronization(StoredCredentials, _storedCredentialsLock);
            }

            StoredCredentials.Clear();
            foreach (var c in list)
            {
                StoredCredentials.Add(c);
            }

            RaisePropertyChangedEvent(nameof(StoredCredentials));
        }

        /// <summary>
        /// Cached list of challenge API providers (DNS providers etc)
        /// </summary>
        public ObservableCollection<ChallengeProviderDefinition> ChallengeAPIProviders { get; set; } = new ObservableCollection<ChallengeProviderDefinition> { };

        /// <summary>
        /// Refresh cached list of challenge API providers via service
        /// </summary>
        /// <returns></returns>
        public async Task RefreshChallengeAPIList()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            var list = await client.GetChallengeAPIList();
            System.Windows.Application.Current.Dispatcher.Invoke(delegate
            {
                ChallengeAPIProviders = new ObservableCollection<ChallengeProviderDefinition>(list);
            });
        }
        /// <summary>
        /// Get list of DNS zone for a given DNS provider and credentials key
        /// </summary>
        /// <param name="challengeProvider"></param>
        /// <param name="challengeCredentialKey"></param>
        /// <returns></returns>
        public async Task<DnsZoneQueryResult> GetDnsProviderZones(string challengeProvider, string challengeCredentialKey) => await _certifyClient.GetDnsProviderZones(challengeProvider, challengeCredentialKey);

        /// <summary>
        /// Cached list of Deployment Task types
        /// </summary>
        public ObservableCollection<DeploymentProviderDefinition> DeploymentTaskProviders { get; set; } = [];

        /// <summary>
        /// Refresh cached list of deployment task types via service
        /// </summary>
        /// <returns></returns>
        public async Task RefreshDeploymentTaskProviderList()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            var list = await client.GetDeploymentProviderList();
            System.Windows.Application.Current.Dispatcher.Invoke(delegate
            {
                DeploymentTaskProviders = new ObservableCollection<DeploymentProviderDefinition>(list.OrderBy(l => l.Title));
            });
        }

        /// <summary>
        /// Get a specific deployment task provider definition dynamically
        /// </summary>
        /// <returns></returns>
        public async Task<DeploymentProviderDefinition> GetDeploymentTaskProviderDefinition(string id, Config.DeploymentTaskConfig config = null)
        {
            var definition = await _certifyClient.GetDeploymentProviderDefinition(id, config);
            if (definition != null)
            {
                System.Windows.Application.Current.Dispatcher.Invoke(delegate
                {

                    var orig = DeploymentTaskProviders.FirstOrDefault(i => i.Id == definition.Id);
                    var index = DeploymentTaskProviders.IndexOf(orig);

                    if (orig != null)
                    {
                        DeploymentTaskProviders.Remove(orig);
                    }

                    // replace definition in list
                    DeploymentTaskProviders.Insert(index >= 0 ? index : 0, definition);
                });
            }

            return definition;
        }

        /// <summary>
        /// Perform validation for a given deployment task configuration via the providers own validation method
        /// </summary>
        /// <param name="deploymentTaskValidationInfo"></param>
        /// <returns></returns>
        public async Task<List<ActionResult>> ValidateDeploymentTask(DeploymentTaskValidationInfo deploymentTaskValidationInfo) => await _certifyClient.ValidateDeploymentTask(deploymentTaskValidationInfo);

        /// <summary>
        /// Change the current default data store for the service
        /// </summary>
        /// <param name="dataStoreId"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        internal async Task<List<ActionStep>> SetDefaultDataStore(string dataStoreId, CancellationToken token)
        {
            var results = await _certifyClient.SetDefaultDataStore(dataStoreId);

            if (!results.Any(c => c.HasError))
            {
                await RefreshAllDataStoreItems();
            }

            return results;
        }

        /// <summary>
        /// Get the list of supported data store providers
        /// </summary>
        /// <returns></returns>
        internal async Task<List<ProviderDefinition>> GetDataStoreProviders()
        {
            return await _certifyClient.GetDataStoreProviders();
        }

        /// <summary>
        /// Get the current configured data store connections to choose from
        /// </summary>
        /// <returns></returns>
        internal async Task<List<DataStoreConnection>> GetDataStoreConnections()
        {
            return await _certifyClient.GetDataStoreConnections();
        }

        /// <summary>
        /// Copy data from one data store to another
        /// </summary>
        /// <param name="sourceId"></param>
        /// <param name="targetId"></param>
        /// <returns></returns>
        internal async Task<List<ActionStep>> CopyDataStore(string sourceId, string targetId)
        {
            return await _certifyClient.CopyDataStore(sourceId, targetId);
        }

        /// <summary>
        /// Update/add the settings for the given data store connection
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        internal async Task<List<ActionStep>> SaveDataStoreConnection(DataStoreConnection item)
        {
            return await _certifyClient.UpdateDataStoreConnection(item);
        }

        /// <summary>
        /// Test the settings for the given data store connection
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        internal async Task<List<ActionStep>> TestDataStoreConnection(DataStoreConnection item)
        {
            return await _certifyClient.TestDataStoreConnection(item);
        }

        /// <summary>
        /// Check whether the database schema for the given data store connection needs migrating
        /// </summary>
        internal async Task<Certify.Providers.DataStoreSchemaCheckResult> CheckDataStoreSchema(DataStoreConnection item)
        {
            return await _certifyClient.CheckDataStoreSchema(item);
        }

        /// <summary>
        /// Create or upgrade the database schema for the given data store connection. The credentials on the
        /// connection must have schema modification rights.
        /// </summary>
        internal async Task<List<ActionStep>> ApplyDataStoreSchemaMigrations(DataStoreConnection item)
        {
            return await _certifyClient.ApplyDataStoreSchemaMigrations(item);
        }

        public async Task<List<Models.Hub.ManagedCertificateSummary>> GetHubSubscribableManagedCertificates()
        {
            return await _certifyClient.GetHubSubscribableManagedCertificates();
        }
    }
}
