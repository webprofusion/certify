using Certify.Client;
using Certify.Config;
using Certify.Management;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Config.Migration;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Models.Reporting;
using Certify.Models.Utils;
using Certify.Providers;
using Certify.Shared;
using Microsoft.AspNetCore.DataProtection;
using ActionResultConfig = Certify.Models.Config.ActionResult;
using ServiceControllers = Certify.Service.Controllers;

namespace Certify.Server.HubService.Services
{
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.
    /// <summary>
    /// The HubService is a surrogate for the Certify Server Core Service, Service API and Client. The Hub hosts a Certify Server Core instead of talking to a Service instance over http, skipping a layer of abstraction and a communication layer.
    /// A further layer of abstraction can be skipped by implementing all controller logic in Certify.Core and using that directly
    /// </summary>
    public class CertifyDirectHubService : ICertifyInternalApiClient
    {
        private ICertifyManager _certifyManager;
        private IDataProtectionProvider _dataProtectionProvider;
        private IServiceProvider? _services;

        /// <summary>
        /// Initializes a new instance of the CertifyHubService class.
        /// </summary>
        /// <param name="certifyManager">Used to manage certification processes within the service.</param>
        /// <param name="dataProtectionProvider">Provides data protection functionalities for secure data handling.</param>
        /// <param name="services">
        /// optional, used to reach the hub activity recorder when it is needed. The recorder itself depends on this
        /// service, so it cannot be taken as a dependency here.
        /// </param>
        public CertifyDirectHubService(ICertifyManager certifyManager, IDataProtectionProvider dataProtectionProvider, IServiceProvider? services = null)
        {
            _certifyManager = certifyManager;
            _dataProtectionProvider = dataProtectionProvider;
            _services = services;
        }

        private ServiceControllers.AccessController _accessController(AuthContext authContext)
        {
            var controller = new ServiceControllers.AccessController(_certifyManager, _dataProtectionProvider);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.ManagedChallengeController _managedChallengeController(AuthContext authContext)
        {
            var controller = new ServiceControllers.ManagedChallengeController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.HubSettingsController _hubSettingsController(AuthContext authContext)
        {
            var controller = new ServiceControllers.HubSettingsController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.ManagedInstanceController _managedInstanceController(AuthContext authContext)
        {
            var controller = new ServiceControllers.ManagedInstanceController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.SystemController _systemController(AuthContext authContext)
        {
            var controller = new ServiceControllers.SystemController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.TagController _tagController(AuthContext authContext)
        {
            var controller = new ServiceControllers.TagController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.ManagedLicenseController _licenseController(AuthContext authContext)
        {
            var controller = new ServiceControllers.ManagedLicenseController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        private ServiceControllers.OidcProviderController __oidcProviderController(AuthContext authContext)
        {
            var controller = new ServiceControllers.OidcProviderController(_certifyManager);
            controller.SetCurrentAuthContext(authContext);
            return controller;
        }

        public Task<Preferences> GetPreferences(AuthContext? authContext = null) => Task.FromResult(new ServiceControllers.PreferencesController(_certifyManager).GetPreferences());

        public Task<ActionResult> AddSecurityPrincipal(SecurityPrincipal principal, AuthContext authContext) => _accessController(authContext).AddSecurityPrincipal(principal);
        /// <summary>
        /// Checks if the security principal has access to the specified resource.
        /// </summary>
        /// <param name="check">The access check details.</param>
        /// <param name="authContext">The authentication context.</param>
        /// <returns>A task that represents the asynchronous operation. The task result contains a boolean indicating whether the security principal has access.</returns>
        public Task<bool> CheckSecurityPrincipalHasAccess(AccessCheck check, AuthContext authContext) => _accessController(authContext).CheckSecurityPrincipalHasAccess(check);
        public Task<ResourceAccessScope> EvaluateAccessScope(AccessCheck check, AuthContext authContext) => _accessController(authContext).EvaluateAccessScope(check);
        public Task<ICollection<AssignedRole>> GetSecurityPrincipalAssignedRoles(string id, AuthContext authContext) => _accessController(authContext).GetSecurityPrincipalAssignedRoles(id);
        public Task<RoleStatus> GetSecurityPrincipalRoleStatus(string id, AuthContext authContext) => _accessController(authContext).GetSecurityPrincipalRoleStatus(id);
        public Task<ICollection<SecurityPrincipal>> GetSecurityPrincipals(AuthContext authContext) => _accessController(authContext).GetSecurityPrincipals();
        public Task<AssignedAccessTokenAddResult> AddAssignedAccessToken(AssignedAccessToken token, AuthContext authContext) => _accessController(authContext).AddAssignedccessToken(token);
        public Task<AssignedAccessTokenAddResult> AddManagedInstanceJoiningKey(ManagedInstanceJoiningKeyRequest request, AuthContext authContext) => _accessController(authContext).AddManagedInstanceJoiningKey(request);
        public Task<AccessTokenUnlockResult> UnlockAccessToken(string accessTokenId, AuthContext authContext) => _accessController(authContext).UnlockAccessToken(accessTokenId);
        public Task<ActionResult> UpdateAssignedAccessToken(AssignedAccessToken token, AuthContext authContext) => _accessController(authContext).UpdateAssignedAccessToken(token);
        public Task<ActionResult> RemoveAssignedAccessToken(string id, AuthContext authContext) => _accessController(authContext).RemoveAssignedAccessToken(id);
        public Task<ActionResult<AccessTokenAuthorizationContext>> CheckApiTokenHasAccess(AccessToken token, AccessCheck check, AuthContext authContext) => _accessController(authContext).CheckApiTokenHasAccess(new AccessTokenCheck { Check = check, Token = token });
        public Task<ActionResult<AccessTokenAuthorizationContext>> ResolveApiToken(AccessToken token, AuthContext authContext) => _accessController(authContext).ResolveApiToken(token);
        public Task<ICollection<AssignedAccessToken>> GetAssignedAccessTokens(AuthContext authContext) => _accessController(authContext).GetAssignedAccessTokens();
        public Task<ActionResult> RemoveSecurityPrincipal(string id, AuthContext authContext) => _accessController(authContext).DeleteSecurityPrincipal(id);
        public Task<ActionResult> UpdateSecurityPrincipal(SecurityPrincipal principal, AuthContext authContext) => _accessController(authContext).UpdateSecurityPrincipal(principal);
        public Task<ActionResult> UpdateSecurityPrincipalAssignedRoles(SecurityPrincipalAssignedRoleUpdate update, AuthContext authContext) => _accessController(authContext).UpdateSecurityPrincipalAssignedRoles(update);
        public Task<ActionResult> UpdateSecurityPrincipalPassword(SecurityPrincipalPasswordUpdate passwordUpdate, AuthContext authContext) => _accessController(authContext).UpdatePassword(passwordUpdate);
        public Task<SecurityPrincipalCheckResponse> ValidateSecurityPrincipalPassword(SecurityPrincipalPasswordCheck passwordCheck, AuthContext authContext) => _accessController(authContext).Validate(passwordCheck);
        public Task<ICollection<Role>> GetAccessRoles(AuthContext authContext) => _accessController(authContext).GetRoles();

        public Task<ICollection<ManagedChallenge>> GetManagedChallenges(AuthContext authContext) => _managedChallengeController(authContext).Get();
        public Task<ActionResult> UpdateManagedChallenge(ManagedChallenge update, AuthContext authContext) => _managedChallengeController(authContext).Update(update);
        public Task<ActionResult> CleanupManagedChallenge(AuthorizedManagedChallengeRequest authorized, AuthContext authContext) => _managedChallengeController(authContext).CleanupChallengeResponse(authorized);
        public Task<ActionResult> RemoveManagedChallenge(string id, AuthContext authContext) => _managedChallengeController(authContext).Delete(id);
        public Task<ActionResult> AuthorizeManagedChallengeIdentifiers(ManagedChallengeAuthorizationCheck check, AuthContext authContext) => _managedChallengeController(authContext).AuthorizeManagedChallengeIdentifiers(check);
        public Task<ManagedChallengeResult> PerformManagedChallenge(AuthorizedManagedChallengeRequest authorized, AuthContext authContext) => _managedChallengeController(authContext).PerformChallengeResponse(authorized);
        public Task<ManagedChallengeOperation> BeginManagedChallenge(AuthorizedManagedChallengeRequest authorized, AuthContext authContext) => _certifyManager.BeginManagedChallengeRequest(authorized);
        public Task<ManagedChallengeOperation?> GetManagedChallengeOperation(string operationId, AuthContext authContext) => _certifyManager.GetManagedChallengeOperation(operationId);
        public Task<HubSettings> GetHubSettings(AuthContext authContext) => _hubSettingsController(authContext).Get();
        public Task<ActionResult> UpdateHubSettings(HubSettings settings, AuthContext authContext) => _hubSettingsController(authContext).Update(settings);

        public Task<ManagedInstanceInfo> GetHubManagedInstance(string id, AuthContext authContext) => _managedInstanceController(authContext).Get(id);
        public Task<ActionResult<ManagedInstanceInfo>> AddHubManagedInstance(ManagedInstanceInfo item, AuthContext authContext) => _managedInstanceController(authContext).Add(item);
        public Task<ActionResult> UpdateHubManagedInstance(ManagedInstanceInfo item, AuthContext authContext) => _managedInstanceController(authContext).Update(item);
        public Task<ICollection<ManagedInstanceInfo>> GetHubManagedInstances(AuthContext authContext) => _managedInstanceController(authContext).List();
        public async Task<ActionResult> RemoveHubManagedInstance(string id, AuthContext authContext)
        {
            var activity = _services?.GetService<Certify.Server.Hub.Api.Services.Activity.ActivityRecorder>();

            // the instance's title is read while it is still known
            var title = activity != null ? await activity.GetInstanceTitleAsync(id) : null;

            // the instance forgets its joining credentials before its registration is removed, otherwise it would
            // reconnect with them and the hub would register it again
            var mgmtApi = _services?.GetService<Certify.Server.Hub.Api.Services.ManagementAPI>();
            var leaveResult = mgmtApi != null ? await mgmtApi.CommandManagedInstanceToLeaveHub(id) : null;

            var result = await _managedInstanceController(authContext).Remove(id);

            if (result?.IsSuccess == true && activity != null)
            {
                activity.NoteInstanceTitle(id, title);
                await activity.InstanceRemovedAsync(id, authContext);
            }

            if (result?.IsSuccess == true && leaveResult != null && (!leaveResult.IsSuccess || leaveResult.IsWarning))
            {
                return new ActionResult
                {
                    IsSuccess = true,
                    IsWarning = true,
                    Message = $"Managed instance removed from the hub. {leaveResult.Message}"
                };
            }

            return result!;
        }
        public Task<HubInfo> GetHubInfo(AuthContext authContext) => _systemController(authContext).GetHubInfo();

        public async Task<List<ManagedCertificateSummary>> GetHubSubscribableManagedCertificates(AuthContext authContext = null)
            => await _certifyManager.GetHubSubscribableManagedCertificates();

        public Task<ActionResult> AddAccount(ContactRegistration contact, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<CertificateRequestResult>> BeginAutoRenewal(RenewalSettings settings, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<CertificateRequestResult> BeginCertificateRequest(string managedItemId, bool resumePaused, bool isInteractive, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> ChangeAccountKey(string storageKey, string? newKeyPEM = null, string? newKeyType = null, AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<UpdateCheck> CheckForUpdates(AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<List<ActionStep>> CopyDataStore(string sourceId, string targetId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> DeleteCertificateAuthority(string id, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> DeleteCredential(string credentialKey, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<bool> DeleteManagedCertificate(string managedItemId, AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<List<AccountDetails>> GetAccounts(AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<Models.Shared.Validation.DnsPersistDirectoryInfo>> GetDnsPersistDirectoryInfo(AuthContext? authContext = null) => new ServiceControllers.AccountsController(_certifyManager).GetDnsPersistDirectoryInfo();
        public Task<string> GetAppVersion(AuthContext? authContext = null) => Task.FromResult(new ServiceControllers.SystemController(_certifyManager).GetAppVersion());

        public Task<List<CertificateAuthority>> GetCertificateAuthorities(AuthContext? authContext = null) => new ServiceControllers.AccountsController(_certifyManager).GetCertificateAuthorities();
        public Task<List<ChallengeProviderDefinition>> GetChallengeAPIList(AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<StoredCredential>> GetCredentials(AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<SimpleAuthorizationChallengeItem>> GetCurrentChallenges(string type, string key, AuthContext? authContext = null) => new ServiceControllers.ManagedCertificatesController(_certifyManager).GetCurrentChallenges(type, key);

        public Task<List<DataStoreConnection>> GetDataStoreConnections(AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ProviderDefinition>> GetDataStoreProviders(AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<DeploymentProviderDefinition> GetDeploymentProviderDefinition(string id, DeploymentTaskConfig config, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<DeploymentProviderDefinition>> GetDeploymentProviderList(AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<LogItem[]> GetItemLog(string id, int limit, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ManagedCertificate> GetManagedCertificate(string managedItemId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ManagedCertificate>> GetManagedCertificates(ManagedCertificateFilter filter, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ManagedCertificateSearchResult> GetManagedCertificateSearchResult(ManagedCertificateFilter filter, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<StatusSummary> GetManagedCertificateSummary(ManagedCertificateFilter filter, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<DomainOption>> GetServerSiteDomains(StandardServerTypes serverType, string serverSiteId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<SiteInfo>> GetServerSiteList(StandardServerTypes serverType, string? itemId = null, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<Version> GetServerVersion(StandardServerTypes serverType, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<bool> IsServerAvailable(StandardServerTypes serverType, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<StatusMessage>> PerformChallengeCleanup(ManagedCertificate site, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionStep>> PerformDeployment(string managedCertificateId, string taskId, bool isPreviewOnly, bool forceTaskExecute, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ImportExportPackage> PerformExport(ExportRequest exportRequest, AuthContext authContext) => throw new NotImplementedException();
        public Task<ICollection<ActionStep>> PerformImport(ImportRequest importRequest, AuthContext authContext) => throw new NotImplementedException();
        public Task<List<ActionResult>> PerformManagedCertMaintenance(string? id = null, AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<List<ActionResult>> PerformServiceDiagnostics(AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionStep>> PreviewActions(ManagedCertificate site, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<CertificateRequestResult> ReapplyCertificateBindings(string managedItemId, bool isPreviewOnly, bool includeDeploymentTasks, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<CertificateRequestResult>> RedeployManagedCertificates(bool isPreviewOnly, bool includeDeploymentTasks, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<CertificateRequestResult> RefetchCertificate(string managedItemId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> RemoveAccount(string storageKey, bool deactivate, AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<StatusMessage> RevokeManageSiteCertificate(string managedItemId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionStep>> RunConfigurationDiagnostics(StandardServerTypes serverType, string serverSiteId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionStep>> SetDefaultDataStore(string dataStoreId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<bool> SetPreferences(Preferences preferences, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<StatusMessage>> TestChallengeConfiguration(ManagedCertificate site, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> TestCredentials(string credentialKey, AuthContext? authContext = null) => throw new NotImplementedException();
#pragma warning disable CS8604 // Possible null reference argument.
        public Task<List<ActionStep>> TestDataStoreConnection(DataStoreConnection dataStoreConnection, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<DataStoreSchemaCheckResult> CheckDataStoreSchema(DataStoreConnection dataStoreConnection, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionStep>> ApplyDataStoreSchemaMigrations(DataStoreConnection dataStoreConnection, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<DataStoreStatus> GetDataStoreStatus(AuthContext? authContext = null) => Task.FromResult(_systemController(authContext).GetDataStoreStatus());
        public Task<ActionResult> AttemptDataStoreReconnection(AuthContext? authContext = null) => _systemController(authContext).AttemptDataStoreReconnection();
#pragma warning restore CS8604 // Possible null reference argument.
        public Task<ActionResult> UpdateAccountContact(ContactRegistration contact, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> UpdateCertificateAuthority(CertificateAuthority ca, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<StoredCredential> UpdateCredentials(StoredCredential credential, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionStep>> UpdateDataStoreConnection(DataStoreConnection dataStoreConnection, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ManagedCertificate> UpdateManagedCertificate(ManagedCertificate site, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<List<ActionResult>> ValidateDeploymentTask(DeploymentTaskValidationInfo info, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> JoinManagementHub(HubJoiningClientSecret hubJoiningClientSecret, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> CheckManagementHubCredentials(HubJoiningClientSecret hubJoiningClientSecret, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ActionResult> CheckManagementHubConnectionStatus(AuthContext? authContext = null) => throw new NotImplementedException();

        public Task<ActionResultConfig> AddHubItemTag(ItemTag tag, AuthContext authContext) => _tagController(authContext).AddTag(tag);
        public Task<ICollection<ItemTag>> GetHubItemTags(AuthContext authContext) => _tagController(authContext).GetTags();
        public Task<DnsZoneQueryResult> GetDnsProviderZones(string providerTypeId, string credentialId, AuthContext? authContext = null) => throw new NotImplementedException();
        public Task<ManagedCertificate> ResetManagedCertificateStatus(string managedItemId, AuthContext authContext = null) => throw new NotImplementedException();

        // migration stages reach the hub's own instance as hub commands, like other managed certificate operations
        public Task<ExternalMigrationPlan> PreviewExternalItemMigration(string externalItemId, ExternalMigrationRequest request, AuthContext authContext = null) => throw new NotImplementedException();
        public Task<ExternalMigrationResult> PerformExternalItemImport(string externalItemId, ExternalMigrationRequest request, AuthContext authContext = null) => throw new NotImplementedException();
        public Task<ExternalMigrationResult> TestExternalItemMigration(string managedItemId, AuthContext authContext = null) => throw new NotImplementedException();
        public Task<ExternalMigrationResult> CutOverExternalItemMigration(string managedItemId, AuthContext authContext = null) => throw new NotImplementedException();
        public Task<ExternalMigrationResult> RollbackExternalItemMigration(string managedItemId, AuthContext authContext = null) => throw new NotImplementedException();
        public Task<ExternalMigrationResult> RemoveExternalItemSource(string managedItemId, ExternalMigrationActionRequest request, AuthContext authContext = null) => throw new NotImplementedException();

        public Task<ActionResult> RemoveManagedLicense(string id, AuthContext authContext) => _licenseController(authContext).RemoveManagedLicense(id);
        public Task<ICollection<ManagedLicense>> GetManagedLicenses(AuthContext authContext) => _licenseController(authContext).GetManagedLicenses();
        public Task<ActionResult> AddManagedLicense(ManagedLicense item, AuthContext authContext) => _licenseController(authContext).AddManagedLicense(item);
        public Task<ActionResult> UpdateManagedLicense(ManagedLicense item, AuthContext authContext) => _licenseController(authContext).UpdateManagedLicense(item);

        public Task<ActionResult> RemoveOidcProvider(string id, AuthContext authContext) => __oidcProviderController(authContext).RemovOidcProvider(id);
        public Task<ICollection<OidcProviderConfig>> GetOidcProviders(AuthContext authContext) => __oidcProviderController(authContext).GetOidcProviders();
        public Task<ActionResult> AddOidcProvider(OidcProviderConfig item, AuthContext authContext) => __oidcProviderController(authContext).AddOidcProvider(item);
        public Task<ActionResult> UpdateOidcProvider(OidcProviderConfig item, AuthContext authContext) => __oidcProviderController(authContext).UpdateOidcProvider(item);
        public Task<OidcProviderConfig> GetOidcProviderWithSecret(string id, AuthContext authContext) => __oidcProviderController(authContext).GetOidcProvidersWithSecret(id);
        public Task<ICollection<TagCategory>> GetTagCategories(AuthContext authContext = null) => _tagController(authContext).GetTagCategories();

        public Task<TagCategory?> GetTagCategory(string categoryKey, AuthContext authContext = null) => _tagController(authContext).GetTagCategory(categoryKey);

        public Task<ActionResultConfig> AddOrUpdateTagCategory(TagCategory category, AuthContext authContext = null) => _tagController(authContext).AddOrUpdateTagCategory(category);
        public Task<ActionResultConfig> DeleteTagCategory(string categoryKey, AuthContext authContext = null) => _tagController(authContext).DeleteTagCategory(categoryKey);
        public Task<ICollection<TagValue>> GetTagValues(string categoryKey = null, AuthContext authContext = null) => _tagController(authContext).GetTagValues(categoryKey);
        public Task<TagValue?> GetOrCreateTagValue(TagValueRequest request, AuthContext authContext = null) => _tagController(authContext).GetOrCreateTagValue(request);
        public Task<ActionResultConfig> UpdateTagValue(TagValueUpdateRequest request, AuthContext authContext = null) => _tagController(authContext).UpdateTagValue(request);
        public Task<ActionResultConfig> DeleteTagValue(string valueId, AuthContext authContext = null) => _tagController(authContext).DeleteTagValue(valueId);
        public Task<ActionResultConfig> MergeTagValues(TagValueMergeRequest request, AuthContext authContext = null) => _tagController(authContext).MergeTagValues(request);
        public async Task<ICollection<ItemTag>> GetAllHubItemTags(string categoryKey = null, string value = null, string itemType = null, string instanceId = null, AuthContext authContext = null)
        {
            return await _tagController(authContext).GetItemTags(categoryKey, value, itemType, instanceId);
        }
        public Task<ICollection<TagSummary>> GetHubItemTags(string itemType, string itemId, AuthContext authContext = null) => _tagController(authContext).GetItemTags(itemType, itemId);
        public Task<ActionResultConfig> AddHubItemTags(ICollection<ItemTag> tags, AuthContext authContext = null) => _tagController(authContext).AddItemTags(tags);
        public Task<ActionResultConfig> RemoveHubItemTags(ICollection<string> tagIds, AuthContext authContext = null) => _tagController(authContext).RemoveItemTags(tagIds);
        public Task<ActionResultConfig> RemoveHubItemTagByKey(string itemId, string itemType, string categoryKey, string value, string instanceId = null, AuthContext authContext = null) => _tagController(authContext).RemoveItemTagByKey(itemType, itemId, categoryKey, value, instanceId);
        public Task<ICollection<ItemTag>> GetItemsByTagScopes(ICollection<TagScope> scopes, string itemType = null, bool requireAll = false, string instanceId = null, AuthContext authContext = null) => _certifyManager.GetItemsByTagScopes(scopes, itemType, requireAll, instanceId);
        public Task<ActionResultConfig> BulkTagOperation(BulkTagOperationRequest request, AuthContext authContext = null) => _tagController(authContext).BulkTagOperation(request);
        public Task<ScopePreviewResult> PreviewTagScope(ScopePreviewRequest request, AuthContext authContext = null) => _tagController(authContext).PreviewTagScope(request);
        public Task<ActionResultConfig> QueueAllStatusReports(AuthContext authContext = null) => throw new NotImplementedException();
        public Task<ICollection<ManagedInstanceSummary>> GetPublicManagedInstances(AuthContext authContext) => throw new NotImplementedException();
#pragma warning restore CS8625 // Cannot convert null literal to non-nullable reference type.
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member
    }
}
