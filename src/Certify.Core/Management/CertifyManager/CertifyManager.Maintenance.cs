using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Models.Reporting;
using Certify.Models.Shared;

namespace Certify.Management
{
    public partial class CertifyManager
    {

        /// <summary>
        /// Set when startup skipped the settings upgrades because the data store was unavailable
        /// </summary>
        private bool _isSettingsUpgradePending;

        /// <summary>
        /// Upgrade/migrate settings from previous version if applicable
        /// </summary>
        /// <returns></returns>
        private async Task UpgradeSettings()
        {
            _serviceLog?.Information("Performing settings and db upgrades.");

            // known without the data store
            if (
                Environment.GetEnvironmentVariable("CERTIFY_ENABLE_MANAGEMENT_HUB")?.Equals("true", StringComparison.InvariantCultureIgnoreCase) == true
                || _serverConfig.IsManagementHub
                || _isDirectMgmtHubBackend
                )
            {
                // instance is running as a management hub backend (remote or direct)
                _isMgtmHubBackend = true;

                _serviceLog?.Information("Instance is a Management Hub.");
            }

            // Skip data-dependent upgrades if in degraded mode, they run once the data store reconnects
            if (IsInDegradedMode)
            {
                _isSettingsUpgradePending = true;
                _serviceLog?.Warning("Skipping settings upgrades - service is in degraded mode due to data store issues.");
                return;
            }

            _isSettingsUpgradePending = false;

            var systemVersion = Util.GetAppVersion().ToString();
            var previousVersion = CoreAppSettings.Current.CurrentServiceVersion;

            if (CoreAppSettings.Current.CurrentServiceVersion != systemVersion || Environment.GetEnvironmentVariable("CERTIFY_UPGRADE_SETTINGS") == "true")
            {
                _tc?.TrackEvent("ServiceUpgrade", new Dictionary<string, string> {
                    { "previousVersion", previousVersion },
                    { "currentVersion", systemVersion }
                });

                // service has been updated, run any required migrations
                await PerformServiceUpgrades();

                // update the system version
                CoreAppSettings.Current.CurrentServiceVersion = systemVersion;

                SettingsManager.SaveAppSettings();
            }

            try
            {
                await RecordMissingCertificateDetails();
            }
            catch (Exception exp)
            {
                _serviceLog?.Error($"Failed to record current certificate details. :: {exp}");
            }

            if (_isMgtmHubBackend)
            {
                _serviceLog?.Information("Hub: checking system roles etc.");

                // if we are a management hub backend, upgrade users and roles if required
                var accessControl = await GetCurrentAccessControl();
                var accessConfigResult = await ApplyStandardAccessConfig(accessControl);

                if (accessConfigResult?.IsFirstRun == true)
                {
                    // a new hub has no instances from before joining checks were signed, so it enforces signing from the start.
                    // An upgraded hub leaves it off until an administrator enables it, so existing instances keep connecting.
                    var hubSettings = await GetHubSettings();
                    hubSettings.InstanceConnections.EnforceSignedJoiningChecks = true;
                    await UpdateHubSettings(hubSettings);
                }

                // we are the hub backend instance directly connected, if we are not already a registered instance for ourself, register now

                var hubInstance = string.IsNullOrEmpty(_serverConfig.HubAssignedInstanceId) ? null : await GetHubManagedInstance(_serverConfig.HubAssignedInstanceId);

                if (hubInstance == null)
                {
                    var newInstance = GetManagedInstanceInfo();

                    newInstance.Description = "Primary Certify Manager Instance (Hub)";

                    var newHubInstanceResult = await AddHubManagedInstance(newInstance);
                    SetHubAssignedInstanceId(newHubInstanceResult.Result.InstanceId);
                }
                else
                {
                    // update instance details
                    var updatedInstance = GetManagedInstanceInfo();

                    hubInstance.OS = updatedInstance.OS;
                    hubInstance.OSVersion = updatedInstance.OSVersion;
                    hubInstance.Title = updatedInstance.Title;
                    hubInstance.ClientName = updatedInstance.ClientName;
                    hubInstance.ClientVersion = updatedInstance.ClientVersion;

                    await UpdateHubManagedInstance(hubInstance.Id, hubInstance, isHeartBeatInfo: true);
                }
            }

            if (Environment.GetEnvironmentVariable("CERTIFY_GENERATE_DEMO_ITEMS") == "true")
            {
                _serviceLog?.Information("Demo: creating test items.");
                var maxItems = Environment.GetEnvironmentVariable("CERTIFY_GENERATE_DEMO_ITEMS_MAX") ?? "500";
                await GenerateDemoItems(int.Parse(maxItems));
            }
        }

        /// <summary>
        /// Apply the standard roles, policies, resource actions and service principals to the access control store.
        ///
        /// This runs on every hub startup rather than only on a version change, so that a role which gained policies
        /// or actions in a new build is picked up by the principals and access tokens already assigned to it. It
        /// reports rather than throws: a hub which cannot start is harder to recover than one running with a stale
        /// permission set, and an operator needs to be able to sign in to fix it.
        /// </summary>
        private async Task<StandardAccessConfigResult?> ApplyStandardAccessConfig(Certify.Core.Management.Access.IAccessControl accessControl)
        {
            try
            {
                var result = await AccessControlConfig.ConfigureStandardUsersAndRoles(accessControl, _credentialsManager);

                _serviceLog?.Information("Hub: standard access config applied. {result}", result.ToString());

                foreach (var problem in result.IntegrityProblems)
                {
                    _serviceLog?.Error("Hub: access control config integrity problem: {problem}", problem);
                }

                foreach (var failure in result.Failures)
                {
                    _serviceLog?.Error("Hub: access control config failure: {failure}", failure);
                }

                if (!result.IsSuccess)
                {
                    AddSystemStatusItem(
                        SystemStatusCategories.SERVICE_CORE,
                        SystemStatusKeys.SERVICE_CORE_ACCESS_CONFIG,
                        title: "Access Control Config",
                        description: $"Standard roles and policies were not fully applied ({result}). Assigned roles and API access tokens may be missing permissions granted by this version. See the service log for details.",
                        hasError: true
                    );
                }
                else
                {
                    // a healthy status is what lets the hub resolve a problem reported before a restart
                    AddSystemStatusItem(
                        SystemStatusCategories.SERVICE_CORE,
                        SystemStatusKeys.SERVICE_CORE_ACCESS_CONFIG,
                        title: "Access Control Config",
                        description: "Standard roles and policies applied."
                    );
                }

                return result;
            }
            catch (Exception exp)
            {
                _serviceLog?.Error(exp, "Hub: failed to apply standard access config.");

                AddSystemStatusItem(
                    SystemStatusCategories.SERVICE_CORE,
                    SystemStatusKeys.SERVICE_CORE_ACCESS_CONFIG,
                    title: "Access Control Config",
                    description: $"Standard roles and policies could not be applied: {exp.Message}. Assigned roles and API access tokens may be missing permissions granted by this version.",
                    hasError: true
                );

                return null;
            }
        }

        /// <summary>
        /// When called, perform daily cache cleanup, cert cleanup, diagnostics and maintenance
        /// </summary>
        /// <returns></returns>
        public async Task<bool> PerformDailyMaintenanceTasks()
        {
            try
            {
                _serviceLog?.Information($"Checking for daily tasks..");

                _tc?.TrackEvent("ServiceDailyTaskCheck");

                // use latest settings
                SettingsManager.LoadAppSettings();

                // perform expired cert cleanup (if enabled)
                if (CoreAppSettings.Current.EnableCertificateCleanup)
                {
                    await PerformCertificateCleanup();
                }

                // perform diagnostics and status notifications if required
                await PerformScheduledDiagnostics();

                await CheckStoredCredentials();

                // perform item db maintenance when data store is available
                if (!IsInDegradedMode && _itemManager != null)
                {
                    await _itemManager.PerformMaintenance();
                }

                // PerformCAMaintenance();

                ApplyLatestAutoUpdateScript();

                // update current license check
                await RefreshCachedLicenseCheck();
            }
            catch (Exception exp)
            {
                _tc?.TrackException(exp);

                _serviceLog?.Error($"Exception during daily task check..: {exp}");

                return await Task.FromResult(false);
            }

            return await Task.FromResult(true);
        }

        public async Task<List<ActionResult>> PerformCertificateMaintenanceTasks(string managedItemId = null)
        {
            if (_isRenewAllInProgress)
            {
                return new List<ActionResult> { new ActionResult("Skipped OCSP and ARI Checks. Renewals in progress.", true) };
            }

            var steps = new List<ActionResult>();

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                cancellationTokenSource.CancelAfter(30 * 60 * 1000); // 30 min auto-cancellation
                await PerformCertificateStatusChecks(cancellationTokenSource.Token, managedItemId);
                steps.Add(new ActionResult("Performed OCSP and ARI Checks", true));
            }

            return steps;
        }

        private int _isStatusCheckInProgress = 0;

        /// <summary>
        /// When called, perform OCSP checks and ACME Renewal Info (ARI) checks on all managed certs or a subsample, or a single item
        /// </summary>
        private async Task PerformCertificateStatusChecks(CancellationToken cancelToken, string managedItemId = null)
        {
            if (IsInDegradedMode || _itemManager == null)
            {
                _serviceLog?.Warning("PerformCertificateStatusChecks: skipped while data store is unavailable.");
                return;
            }

            if (Interlocked.CompareExchange(ref _isStatusCheckInProgress, 1, 0) != 0)
            {
                _serviceLog?.Warning("PerformCertificateStatusChecks: already in progress, skipping..");
                return;
            }

            try
            {
                // perform OCSP checks for every active cert, possibly once per day. If revoked, immediately renew.
                // perform ARI RenewalInfo checks (where supported by the CA), possibly once per day, if suggested renewal much less than planned renewal then set planned renewal date in window or immediate
                _serviceLog?.Verbose("Performing Certificate Status Checks");

                var batchSize = 100;
                var checkThrottleMS = 2500;
                var lastCheckOlderThanMinutes = 12 * 60;
                var ocspItemsToCheck = await _itemManager.Find(new ManagedCertificateFilter { LastOCSPCheckMins = (managedItemId == null ? lastCheckOlderThanMinutes : (int?)null), MaxResults = batchSize, Id = managedItemId });

                var completedOcspUpdateChecks = new List<string>();
                var completedRenewalInfoChecks = new List<string>();
                var itemsWhichRequireRenewal = new List<string>();

                var itemsOcspRevoked = new List<string>();
                var itemsOcspExpired = new List<string>();
                var itemsViaARI = new Dictionary<string, DateTimeOffset>();

                var disableARIChecks = CoreAppSettings.Current.DisableARIChecks;

                if (ocspItemsToCheck?.Any() == true)
                {
                    _serviceLog?.Information(template: $"Checking OCSP (where available) for {ocspItemsToCheck.Count} items");

                    foreach (var item in ocspItemsToCheck)
                    {
                        if (cancelToken.IsCancellationRequested)
                        {
                            break;
                        }

                        await PerformOcspStatusCheck(_serviceLog, completedOcspUpdateChecks, itemsWhichRequireRenewal, itemsOcspRevoked, itemsOcspExpired, item);

                        try
                        {
                            await Task.Delay(checkThrottleMS, cancelToken);
                        }
                        catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }

                    _serviceLog?.Verbose("Completed OCSP status checks");
                }

                if (!disableARIChecks && !cancelToken.IsCancellationRequested)
                {
                    var renewalInfoItemsToCheck = await _itemManager.Find(new ManagedCertificateFilter { LastRenewalInfoCheckMins = (managedItemId == null ? lastCheckOlderThanMinutes : (int?)null), MaxResults = batchSize, Id = managedItemId });

                    if (renewalInfoItemsToCheck?.Any() == true)
                    {
                        _serviceLog?.Debug($"Performing Renewal Info checks for {renewalInfoItemsToCheck.Count} items");

                        var directoryInfoCache = new Dictionary<string, AcmeDirectoryInfo>();

                        foreach (var item in renewalInfoItemsToCheck)
                        {
                            if (cancelToken.IsCancellationRequested)
                            {
                                break;
                            }

                            await PerformRenewalInfoCheck(_serviceLog, completedRenewalInfoChecks, itemsWhichRequireRenewal, itemsViaARI, directoryInfoCache, item);

                            try
                            {
                                await Task.Delay(checkThrottleMS, cancelToken);
                            }
                            catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                            {
                                break;
                            }
                        }
                    }
                }
                else if (disableARIChecks)
                {
                    _serviceLog.Debug("ARI Checks are disabled.");
                }

                var allItemsToUpdate = new List<string>(completedOcspUpdateChecks);

                allItemsToUpdate.AddRange(completedRenewalInfoChecks);

                foreach (var i in allItemsToUpdate.Distinct())
                {
                    var item = await _itemManager.GetById(i);

                    if (item != null)
                    {
                        var previousScheduledRenewal = item.DateNextScheduledRenewalAttempt;
                        var wasRevoked = item.CertificateRevoked;
                        string expeditedReason = null;

                        // remember that we have checked these items recently
                        if (completedOcspUpdateChecks.Contains(i))
                        {
                            item.DateLastOcspCheck = DateTimeOffset.UtcNow;
                        }

                        if (completedRenewalInfoChecks.Contains(i))
                        {
                            item.DateLastRenewalInfoCheck = DateTimeOffset.UtcNow;
                        }

                        if (itemsViaARI.ContainsKey(item.Id))
                        {
                            item.DateNextScheduledRenewalAttempt = itemsViaARI[item.Id];
                        }

                        // if item requires immediate renewal, schedule next renewal attempt now.
                        if (itemsWhichRequireRenewal.Contains(item.Id) && item.IncludeInAutoRenew)
                        {
                            if (item.DateExpiry > DateTimeOffset.UtcNow.AddHours(1))
                            {
                                var reason = "Expiry";

                                if (itemsViaARI.ContainsKey(item.Id))
                                {
                                    reason = "ARI Suggested Window";
                                    item.DateNextScheduledRenewalAttempt = DateTimeOffset.UtcNow;
                                }
                                else if (itemsOcspRevoked.Contains(item.Id))
                                {
                                    reason = "OCSP status (Revoked)";
                                    item.CertificateRevoked = true;
                                    item.DateNextScheduledRenewalAttempt = DateTimeOffset.UtcNow;

                                    // a revoked certificate has to be replaced now, not after the wait an item which
                                    // has been failing is held for. Replacing it is new work rather than a repeat of
                                    // what was failing, so the count which paces retries starts again; should the
                                    // replacement fail in the same way the count climbs and the wait resumes
                                    item.RenewalFailureCount = 0;
                                }
                                else if (itemsOcspExpired.Contains(item.Id))
                                {
                                    reason = "OCSP status (Expired)";
                                    item.DateNextScheduledRenewalAttempt = DateTimeOffset.UtcNow;
                                }

                                _serviceLog.Information($"Expediting renewal for {item.Name} due to: {reason}");

                                expeditedReason = reason;
                            }
                        }

                        item.RenewalPlan = null;

                        await _itemManager.Update(item);

                        // a change to when the item will renew (or to its revocation) is reported like any other item
                        // update, so the hub and UI see it; the check dates alone are not worth reporting
                        if (previousScheduledRenewal != item.DateNextScheduledRenewalAttempt || wasRevoked != item.CertificateRevoked)
                        {
                            RecordManagedItemsChanged();

                            item.InstanceId = _serverConfig.HubAssignedInstanceId;
                            item.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(item, GetRenewalPrefs());

                            _ = _statusReporting?.ReportManagedCertificateUpdated(item);

                            ReportManagedItemUpdateToMgmtHub(item);
                        }

                        if (expeditedReason != null)
                        {
                            ReportRenewalBroughtForward(item, expeditedReason, isRevocation: itemsOcspRevoked.Contains(item.Id) || itemsOcspExpired.Contains(item.Id));
                        }
                    }
                    else
                    {
                        _serviceLog.Warning($"Status Checks: Item {i} was not present in database for update. ");
                    }
                }

                _serviceLog?.Verbose("Completed Certificate Status Checks");
            }
            catch (Exception ex)
            {
                _serviceLog?.Error(ex, "Certificate Status Checks Failed: {err}", ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _isStatusCheckInProgress, 0);
            }
        }

        public async Task<bool> PerformRenewalInfoCheck(ILog log, List<string> completedRenewalInfoChecks, List<string> itemsWhichRequireRenewal, Dictionary<string, DateTimeOffset> itemsViaARI, Dictionary<string, AcmeDirectoryInfo> directoryInfoCache, ManagedCertificate item)
        {
            var newAriRenewalScheduled = false;

            if (item.CertificateRevoked || item.DateExpiry < DateTimeOffset.UtcNow)
            {
                // skip items that are already revoked or expired
                log.Warning("Skipping renewal info check for item which is no longer valid: {itemName}", item.Name);
            }
            else
            {
                try
                {
                    var caAccount = await GetAccountDetails(item, allowFailover: false, isResumedOrder: true);
                    var provider = await GetACMEProvider(item, caAccount);

                    if (provider != null)
                    {
                        var providerKey = provider.GetAcmeBaseURI();
                        directoryInfoCache.TryGetValue(providerKey, out var directoryInfo);

                        if (directoryInfo == null)
                        {
                            directoryInfo = await provider?.GetAcmeDirectory();

                            if (directoryInfo != null && directoryInfo.NewAccount != null)
                            {
                                try
                                {
                                    directoryInfoCache.Add(providerKey, directoryInfo);
                                }
                                catch { }
                            }
                        }

                        if (directoryInfo?.RenewalInfo != null && !string.IsNullOrWhiteSpace(item.CertificateThumbprintHash))
                        {
                            log.Verbose($"Checking renewal info for {item.Name}");

                            if (item.ARICertificateId != null && !item.ARICertificateId.Contains("."))
                            {
                                // ARI certificate ID not current format, will need to be recomputed.
                                item.ARICertificateId = null;
                            }

                            var ariCertId = await ComputeARICertificateId(item);
                            var info = await provider.GetRenewalInfo(ariCertId);

                            var nextRenewal = RenewalScheduleCalculator.CalculateNextRenewalAttempt(item, GetRenewalPrefs());

                            if (info != null && nextRenewal?.DateNextRenewalAttempt != null)
                            {
                                // if planned next renewal is beyond the suggested window, set new scheduled renewal date. This allows the user to prefer their own earlier renewal but lets the CA suggest that an even earlier renewal is required (e.g. revocation)
                                // in the future would could add a pref for the user to "Let the CA decide when best to renew" in order to more strictly keep the renewal within the "suggested" window.
                                if (nextRenewal?.DateNextRenewalAttempt > info.SuggestedWindow?.End)
                                {
                                    if (item.DateNextScheduledRenewalAttempt != null && (item.DateNextScheduledRenewalAttempt >= info.SuggestedWindow?.Start && item.DateNextScheduledRenewalAttempt <= info.SuggestedWindow?.End))
                                    {
                                        // if we already have a scheduled renewal date
                                        log.Verbose($"Skipping ARI suggested renewal date for {item.Name} because scheduled renewal date {item.DateNextScheduledRenewalAttempt} already in same window.");
                                        newAriRenewalScheduled = false;
                                    }
                                    else if (info.SuggestedWindow?.Start != null && info.SuggestedWindow?.End != null)
                                    {
                                        var windowStart = info.SuggestedWindow.Start.Value;
                                        var windowEnd = info.SuggestedWindow.End.Value;

                                        // the CA suggested window can predate the current certificate (e.g. clock skew or a window computed for a previous certificate).
                                        // Never schedule a renewal before the certificate itself became valid.
                                        if (item.DateStart != null && windowStart < item.DateStart.Value)
                                        {
                                            log.Warning($"ARI suggested renewal window start {windowStart} for {item.Name} is before the certificate start date {item.DateStart}. Window start has been adjusted to the certificate start date.");
                                            windowStart = item.DateStart.Value;

                                            if (windowEnd < windowStart)
                                            {
                                                windowEnd = windowStart;
                                            }
                                        }

                                        var dateSpan = windowEnd - windowStart;
                                        var slotMinutes = (int)dateSpan.TotalMinutes;
                                        var randomMinsInSlot = slotMinutes > 0 ? new Random().Next(slotMinutes) : 0;

                                        var scheduledRenewalDate = (DateTimeOffset?)windowStart.AddMinutes(randomMinsInSlot);

                                        if (scheduledRenewalDate.HasValue)
                                        {

                                            item.DateNextScheduledRenewalAttempt = scheduledRenewalDate;
                                            log.Information($"Random renewal date {scheduledRenewalDate} within ARI renewal window [{info.SuggestedWindow?.Start} to {info.SuggestedWindow?.End}] has been set for {item.Name} ");

                                            itemsViaARI.Add(item.Id, scheduledRenewalDate.Value);

                                            if (scheduledRenewalDate < DateTimeOffset.UtcNow)
                                            {
                                                // item requires immediate renewal
                                                if (!itemsWhichRequireRenewal.Contains(item.Id))
                                                {
                                                    itemsWhichRequireRenewal.Add(item.Id);
                                                }
                                            }

                                            newAriRenewalScheduled = true;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                log.Verbose($"Renewal info unavailable or not supported for {item.Name}");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    log.Warning("Failed to perform renewal info check for {itemName} : {ex}", item.Name, ex);
                }
            }

            completedRenewalInfoChecks.Add(item.Id);

            return newAriRenewalScheduled;

        }

        public virtual async Task<string> ComputeARICertificateId(ManagedCertificate item)
        {

#if NET9_0_OR_GREATER
            var x509Cert2 = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(item.CertificatePath, await GetPfxPassword(item));
#else
            var x509Cert2 = new System.Security.Cryptography.X509Certificates.X509Certificate2(File.ReadAllBytes(item.CertificatePath), await GetPfxPassword(item));
#endif
            var ariCertId = item.ARICertificateId ?? Certify.Shared.Core.Utils.PKI.CertUtils.GetARICertIdBase64(x509Cert2);

            //cleanup cert so temp RSA keys get removed on disk
            x509Cert2?.Dispose();
            x509Cert2 = null;

            return ariCertId;
        }

        public async Task PerformOcspStatusCheck(ILog log, List<string> completedOcspUpdateChecks, List<string> itemsWhichRequireRenewal, List<string> itemsOcspRevoked, List<string> itemsOcspExpired, ManagedCertificate item)
        {
            if (!string.IsNullOrEmpty(item.CertificatePath) && File.Exists(item.CertificatePath))
            {
                // perform OCSP check
                log.Verbose($"OCSP checking {item.Name} : {item.Id} ");

                var ocspCheck = await CertificateManager.CheckOcspRevokedStatus(item.CertificatePath, await GetPfxPassword(item), _serviceLog);

                if (ocspCheck == Models.Certify.Models.CertificateStatusType.Revoked || ocspCheck == Models.Certify.Models.CertificateStatusType.Expired)
                {
                    // this item requires a renewal attempt
                    log.Verbose($"Item {item.Name} failed the OCSP check [{ocspCheck}] and will be queued for a renewal attempt");
                    if (!itemsWhichRequireRenewal.Contains(item.Id))
                    {
                        itemsWhichRequireRenewal.Add(item.Id);
                        if (ocspCheck == Models.Certify.Models.CertificateStatusType.Revoked)
                        {
                            itemsOcspRevoked.Add(item.Id);
                        }
                        else if (ocspCheck == Models.Certify.Models.CertificateStatusType.Expired)
                        {
                            itemsOcspExpired.Add(item.Id);
                        }
                    }
                }
                else if (ocspCheck != Models.Certify.Models.CertificateStatusType.TryLater && ocspCheck != Models.Certify.Models.CertificateStatusType.OcspNotSupported)
                {
                    completedOcspUpdateChecks.Add(item.Id);
                }
            }
        }

        /// <summary>
        /// //if _AutoUpdate.ps1 file exists, use it to replace AutoUpdate.ps1
        /// </summary>
        private void ApplyLatestAutoUpdateScript()
        {
            if (_useWindowsNativeFeatures)
            {
                var updateScriptLocation = Path.Combine(Environment.CurrentDirectory, "Scripts", "AutoUpdate");
                var pendingUpdateScript = Path.Combine(updateScriptLocation, "_AutoUpdate.ps1");
                if (File.Exists(pendingUpdateScript))
                {
                    try
                    {
                        // move update script
                        var destScript = Path.Combine(updateScriptLocation, "AutoUpdate.ps1");
                        if (File.Exists(destScript))
                        {
                            File.Delete(destScript);
                        }

                        File.Move(pendingUpdateScript, destScript);

                        _serviceLog.Information($"Pending update script {pendingUpdateScript} was found and moved to destination {updateScriptLocation}");
                    }
                    catch
                    {
                        _serviceLog.Warning($"Pending update script {pendingUpdateScript} was found but could not be moved to destination {updateScriptLocation}");
                    }
                }
            }
        }

        /// <summary>
        /// If applicable, perform CA trust store maintenance relevant to our supported set of certificate authorities
        /// </summary>
        private void PerformCAMaintenance()
        {
            if (_useWindowsNativeFeatures)
            {
                try
                {
                    foreach (var ca in _certificateAuthorities.Values)
                    {
                        // check for any intermediate to disable (by thumbprint)
                        if (ca.DisabledIntermediates?.Any() == true)
                        {
                            // check we have disabled usage on all required intermediates
                            foreach (var i in ca.DisabledIntermediates)
                            {
                                try
                                {
                                    // local machine store
                                    CertificateManager.DisableCertificateUsage(i, CertificateManager.CA_STORE_NAME, useMachineStore: true);

                                    // local user store (service user)
                                    CertificateManager.DisableCertificateUsage(i, CertificateManager.CA_STORE_NAME, useMachineStore: false);
                                }
                                catch (Exception ex)
                                {
                                    _serviceLog?.Error(ex, "CA Maintenance: Failed to disable CA certificate usage. {thumb}", i);
                                }

                                try
                                {
                                    // local machine store
                                    if (CertificateManager.MoveCertificate(i, CertificateManager.CA_STORE_NAME, CertificateManager.DISALLOWED_STORE_NAME, useMachineStore: true))
                                    {
                                        _serviceLog?.Information("CA Maintenance: Intermediate CA certificate moved to Disallowed (machine) store. {thumb}", i);
                                    }

                                    if (CertificateManager.MoveCertificate(i, CertificateManager.CA_STORE_NAME, CertificateManager.DISALLOWED_STORE_NAME, useMachineStore: false))
                                    {
                                        _serviceLog?.Information("CA Maintenance: Intermediate CA certificate moved to Disallowed (user) store. {thumb}", i);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _serviceLog?.Error(ex, "CA Maintenance: Failed to move intermediate to Disallowed store. {thumb}", i);
                                }
                            }
                        }

                        // check for any trusted roots to add
                        if (ca.TrustedRoots?.Any() == true)
                        {
                            foreach (var root in ca.TrustedRoots)
                            {
                                if (CertificateManager.GetCertificateByThumbprint(root.Key, CertificateManager.ROOT_STORE_NAME, useMachineStore: true) == null)
                                {
                                    CertificateManager.StoreCertificateFromPem(root.Value, CertificateManager.ROOT_STORE_NAME, useMachineStore: true);
                                }
                            }
                        }

                        // check for any intermediates to add
                        if (ca.Intermediates?.Any() == true)
                        {
                            foreach (var intermediate in ca.Intermediates)
                            {
                                if (CertificateManager.GetCertificateByThumbprint(intermediate.Key, CertificateManager.CA_STORE_NAME, useMachineStore: true) == null)
                                {
                                    CertificateManager.StoreCertificateFromPem(intermediate.Value, CertificateManager.CA_STORE_NAME, useMachineStore: true);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _serviceLog?.Error(ex, "Failed to perform CA maintenance");
                }
            }
        }

        /// <summary>
        /// Most status reports sent per diagnostic problem while the service is running, so that a forgotten machine
        /// (e.g. a VM clone nobody uses) does not notify forever.
        /// </summary>
        internal const int MaxDiagnosticReportsPerProblem = 10;

        /// <summary>
        /// Reports sent per diagnostic problem. Held in memory only, so a service restart starts reporting again.
        /// </summary>
        private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset LastSent)> _diagnosticReportLog = new();

        /// <summary>
        /// Perform a subset of diagnostics, report failures if status reporting is enabled.
        /// </summary>
        /// <returns></returns>
        public async Task PerformScheduledDiagnostics()
        {
            try
            {
                _serviceLog.Information("Performing system diagnostics.");

                var diagnosticResults = await PerformServiceDiagnostics();
                if (diagnosticResults.Any(d => d.IsSuccess == false))
                {
                    var reportingEmail = await GetNotificationEmailAddress();

                    foreach (var d in diagnosticResults.Where(di => di.IsSuccess == false && di.Result != null))
                    {
                        _serviceLog.Warning("Diagnostic Check Failed: " + d.Message);

                        await ReportDiagnosticFailure(d, reportingEmail);
                    }
                }
                else
                {
                    _serviceLog.Information("Diagnostics - OK.");
                }
            }
            catch (Exception ex)
            {
                _serviceLog.Error(ex, "Diagnostics Error");
            }
        }

        /// <summary>
        /// Report a failed diagnostic check (if status reporting is enabled), up to <see cref="MaxDiagnosticReportsPerProblem"/>
        /// times per problem. The email is optional, the API falls back to the dashboard owner of this instance.
        /// </summary>
        internal async Task ReportDiagnosticFailure(ActionResult diagnostic, string reportingEmail)
        {
            if (!CoreAppSettings.Current.EnableStatusReporting || _dashboardClient == null)
            {
                return;
            }

            var problem = diagnostic.Result.ToString();

            _diagnosticReportLog.TryGetValue(problem, out var lastReport);

            if (lastReport.Count >= MaxDiagnosticReportsPerProblem)
            {
                _serviceLog?.Information($"Diagnostic status report limit reached for {problem}, last sent {lastReport.LastSent:u}. Reports resume after a service restart.");
                return;
            }

            try
            {
                var reported = await _dashboardClient.ReportUserActionRequiredAsync(new Models.Shared.ItemActionRequired
                {
                    InstanceId = CoreAppSettings.Current.InstanceId,
                    ManagedItemId = null,
                    ItemTitle = "Diagnostic Check Failed",
                    ActionType = "diagnostic:" + problem,
                    InstanceTitle = Environment.MachineName,
                    Message = diagnostic.Message,
                    NotificationEmail = reportingEmail,
                    AppVersion = Util.GetAppVersion().ToString() + ";" + Environment.OSVersion.ToString()
                });

                if (reported)
                {
                    _diagnosticReportLog[problem] = (lastReport.Count + 1, DateTimeOffset.UtcNow);
                }
                else
                {
                    _serviceLog?.Warning("Failed to send diagnostic status report to API.");
                }
            }
            catch (Exception)
            {
                _serviceLog?.Warning("Failed to send diagnostic status report to API.");
            }
        }

        /// <summary>
        /// Perform certificate cleanup (files and store) as per cleanup preferences
        /// </summary>
        /// <returns></returns>
        public async Task PerformCertificateCleanup()
        {
            try
            {
                var mode = CoreAppSettings.Current.CertificateCleanupMode;
                if (mode == null)
                {
                    mode = CertificateCleanupMode.AfterExpiry;
                }

                if (mode != CertificateCleanupMode.None)
                {
                    var excludedCertThumprints = new List<string>();

                    // excluded thumbprints are all certs currently tracked as managed certs
                    var managedCerts = await GetManagedCertificates(ManagedCertificateFilter.ALL);

                    foreach (var c in managedCerts)
                    {
                        if (!string.IsNullOrEmpty(c.CertificateThumbprintHash))
                        {
                            excludedCertThumprints.Add(c.CertificateThumbprintHash.ToLower());
                        }
                    }

                    var inUseCertificatePaths = managedCerts
                        .Where(c => !string.IsNullOrWhiteSpace(c.CertificatePath))
                        .Select(c => c.CertificatePath)
                        .ToList();

                    var primaryAssetPath = Path.Combine(EnvironmentUtil.EnsuredAppDataPath(), "assets");
                    if (Directory.Exists(primaryAssetPath))
                    {
                        DeleteSupersededPfxFiles(primaryAssetPath, inUseCertificatePaths, keepNewest: 3);
                    }

                    if (mode == CertificateCleanupMode.FullCleanup)
                    {
                        // cleanup old pfx files in asset store(s), if any
                        var assetPath = Path.Combine(EnvironmentUtil.EnsuredAppDataPath(), "certes", "assets");
                        if (Directory.Exists(assetPath))
                        {
                            var ext = new List<string> { ".pfx" };
                            DeleteOldCertificateFiles(assetPath, ext, inUseCertificatePaths, DateTimeOffset.UtcNow.AddMonths(-12));
                        }

                        assetPath = Path.Combine(EnvironmentUtil.EnsuredAppDataPath(), "assets");
                        if (Directory.Exists(assetPath))
                        {
                            var ext = new List<string> { ".pfx", ".key", ".crt", ".pem" };
                            DeleteOldCertificateFiles(assetPath, ext, inUseCertificatePaths, DateTimeOffset.UtcNow.AddMonths(-12));
                        }
                    }

                    // this will only perform expiry cleanup, as no specific thumbprint provided
                    var certsRemoved = CertificateManager.PerformCertificateStoreCleanup(
                            (CertificateCleanupMode)mode,
                            DateTimeOffset.UtcNow,
                            matchingName: null,
                            excludedThumbprints: excludedCertThumprints,
                            log: _serviceLog,
                            CoreAppSettings.Current.DefaultCertificateStore ?? CertificateManager.DEFAULT_STORE_NAME
                        );
                }
            }
            catch (Exception exp)
            {
                // log exception
                _serviceLog?.Error("Failed to perform certificate cleanup: " + exp.ToString());
            }
        }

        /// <summary>
        /// Perform cleanup of old certificate asset files: those created before the cutoff, other than the current
        /// certificate of a managed certificate and the files alongside it with the same name. A subscription rewrites
        /// one file in place on each update, which keeps its original creation time, so its age alone does not say it
        /// is no longer in use.
        /// </summary>
        /// <param name="assetPath">folder to clean up, including subfolders</param>
        /// <param name="ext">file extensions to clean up</param>
        /// <param name="inUseCertificatePaths">the certificate paths of all managed certificates</param>
        /// <param name="createdBefore">files created before this are removed</param>
        internal static void DeleteOldCertificateFiles(string assetPath, List<string> ext, IEnumerable<string> inUseCertificatePaths, DateTimeOffset createdBefore)
        {
            foreach (var f in GetUnusedCertificateFiles(assetPath, ext, inUseCertificatePaths))
            {
                try
                {
                    var createdAt = System.IO.File.GetCreationTime(f);
                    if (createdAt < createdBefore)
                    {
                        //remove old file
                        System.IO.File.Delete(f);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// Remove superseded PFX files, and the credential list stored with any of them: in each asset folder, those older
        /// than the newest few, other than the current certificate of a managed certificate. Managed certificates with the same primary identifier share a folder, so a
        /// folder's newest files can all belong to other items while an older file is still the current certificate of another.
        /// </summary>
        /// <param name="assetPath">folder to clean up, including subfolders</param>
        /// <param name="inUseCertificatePaths">the certificate paths of all managed certificates</param>
        /// <param name="keepNewest">the number of the newest PFX files to keep in each folder, in use or not</param>
        internal static void DeleteSupersededPfxFiles(string assetPath, IEnumerable<string> inUseCertificatePaths, int keepNewest)
        {
            var superseded = GetUnusedCertificateFiles(assetPath, new List<string> { ".pfx" }, inUseCertificatePaths, keepNewestPerFolder: keepNewest);

            foreach (var f in superseded)
            {
                try
                {
                    System.IO.File.Delete(f);

                    var credentialListPath = Certify.Shared.Core.Utils.PKI.MerkleTreeCertificates.GetCredentialListPath(f);
                    if (credentialListPath != null)
                    {
                        System.IO.File.Delete(credentialListPath);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// Certificate files in the asset folder which are not the current certificate of a managed certificate (or a file
        /// alongside it with the same name), optionally leaving out the newest files of each folder
        /// </summary>
        private static IEnumerable<string> GetUnusedCertificateFiles(string assetPath, List<string> ext, IEnumerable<string> inUseCertificatePaths, int keepNewestPerFolder = 0)
        {
            var inUseFiles = new HashSet<string>(
                inUseCertificatePaths.Select(p => Path.ChangeExtension(Path.GetFullPath(p), null)),
                StringComparer.OrdinalIgnoreCase);

            return Directory.GetFiles(assetPath, "*.*", SearchOption.AllDirectories)
                 .Where(s => ext.Contains(Path.GetExtension(s)))
                 .GroupBy(s => Path.GetDirectoryName(s))
                 .SelectMany(folder => folder.OrderByDescending(System.IO.File.GetCreationTimeUtc).Skip(keepNewestPerFolder))
                 .Where(s => !inUseFiles.Contains(Path.ChangeExtension(Path.GetFullPath(s), null)))
                 .ToList();
        }

        /// <summary>
        /// Perform basic service diagnostics to check host machine configuration
        /// </summary>
        /// <returns></returns>
        public async Task<List<ActionResult>> PerformServiceDiagnostics()
        {
            return await Certify.Management.Util.PerformAppDiagnostics(includeTempFileCheck: true, ntpServer: CoreAppSettings.Current.NtpServer);
        }
    }
}
