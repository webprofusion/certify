using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Models.Reporting;
using Certify.Models.Shared;
using Certify.Providers.CertificateManagers;
using Certify.Shared.Core.Utils;
using Certify.Shared.Core.Utils.PKI;

namespace Certify.Management
{
    public partial class CertifyManager
    {
        /// <summary>
        /// Tracks when managed certificates are added, updated, or deleted to enable change detection
        /// </summary>
        private long _lastUpdateId = 0;
        private readonly object _lastUpdateIdLock = new object();

        /// <summary>
        /// Count a change to the managed items. The management hub compares the count between status summaries to tell
        /// when its copy of the items may be missing a change, including one it is not notified of such as an import.
        /// </summary>
        private void RecordManagedItemsChanged()
        {
            lock (_lastUpdateIdLock)
            {
                _lastUpdateId++;
            }
        }

        /// <summary>
        /// Get managed certificate details by ID
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<ManagedCertificate> GetManagedCertificate(string id)
        {
            var item = ManagedCertificate.IsExternalItemId(id)
                // look for item via external managed certificate provider
                ? _externallyManagedCertificatesCache.FirstOrDefault(i => i.Id == id)
                : await _itemManager.GetById(id);

            if (item != null)
            {
                // an externally managed item is not stored by this instance, but callers still need to know which
                // instance it belongs to (a hub client addresses per item operations such as log retrieval by instance)
                item.InstanceId = _serverConfig.HubAssignedInstanceId;
                item.DateRetrieved = DateTime.UtcNow;

                // this instance owns the renewal settings, so it reports the renewal plan with the item rather than
                // requiring each consumer (hub UI, desktop UI) to fetch and interpret those settings for itself
                item.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(item, GetRenewalPrefs());
            }

            return item;
        }

        /// <summary>
        /// The renewal preferences currently configured for this instance
        /// </summary>
        internal static RenewalPrefs GetRenewalPrefs()
        {
            return new RenewalPrefs
            {
                MaxRenewalRequests = CoreAppSettings.Current.MaxRenewalRequests,
                RenewalIntervalDays = CoreAppSettings.Current.RenewalIntervalDays,
                RenewalIntervalMode = CoreAppSettings.Current.RenewalIntervalMode ?? RenewalIntervalModes.PercentageLifetime,
                IncludeStoppedSites = !CoreAppSettings.Current.IgnoreStoppedSites,
                PerformParallelRenewals = CoreAppSettings.Current.EnableParallelRenewals,
                MaintenanceWindows = CoreAppSettings.Current.MaintenanceWindows ?? [],
                DefaultMaintenanceWindowId = CoreAppSettings.Current.DefaultMaintenanceWindowId
            };
        }

        /// <summary>
        /// Get list of managed certificates based on then given filter criteria
        /// </summary>
        /// <param name="filter"></param>
        /// <returns></returns>
        public async Task<List<ManagedCertificate>> GetManagedCertificates(ManagedCertificateFilter filter)
        {
            var list = await _itemManager.Find(filter);

            if (filter?.IncludeExternal == true)
            {
                var external = GetExternallyManagedCertificates(filter);
                if (external != null)
                {
                    list.AddRange(await external);
                }
            }

            var renewalPrefs = GetRenewalPrefs();

            list.ForEach(i =>
            {
                i.InstanceId = _serverConfig.HubAssignedInstanceId;
                i.DateRetrieved = DateTime.UtcNow;
                i.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(i, renewalPrefs);
            });

            if (!string.IsNullOrWhiteSpace(filter.Health) && filter.Health.ToLower() != "nocertificate")
            {
                list = list.Where(c => c.Health.ToString().ToLower() == filter.Health.ToLower()).ToList();
            }

            return list;
        }

        List<ManagedCertificate> _externallyManagedCertificatesCache = [];
        private DateTimeOffset _externallyManagedCacheUpdated = DateTimeOffset.MinValue;

        private async Task<List<ManagedCertificate>> GetExternallyManagedCertificates(ManagedCertificateFilter filter)
        {
            if (_externallyManagedCacheUpdated > DateTimeOffset.UtcNow.AddMinutes(-10))
            {
                // return cached results
                return _externallyManagedCertificatesCache;
            }

            return await RefreshExternalManagedCertificates();
        }

        private async Task<List<ManagedCertificate>> RefreshExternalManagedCertificates()
        {
            if (_pluginManager?.CertificateManagerProviders?.Any() == true)
            {
                List<ManagedCertificate> list = [];

                var prefs = SettingsManager.ToPreferences();
                var providerAdded = false;

                // check if we have any external sources of managed certificates
                foreach (var p in _pluginManager.CertificateManagerProviders)
                {
                    if (p != null)
                    {
                        try
                        {
                            var pluginType = p.GetType();
                            var providers = p.GetProviders(pluginType);
                            var loggerAdapter = new LogToILoggerAdapter(_serviceLog);

                            foreach (var cp in providers)
                            {
                                if (cp?.IsEnabled == true)
                                {
                                    try
                                    {
                                        var providerPrefs = prefs.CertificateManagers.FirstOrDefault(c => c.Id == cp.Id);

                                        if (providerPrefs?.IsEnabled == true || providerPrefs == null)
                                        {
                                            var certManager = p.GetProvider(pluginType, cp.Id);

                                            // Initialize or use the certificate manager with the specified config and log paths
                                            certManager.Init(loggerAdapter, providerPrefs);

                                            var certs = await certManager.GetManagedCertificates(new ManagedCertificateFilter { IncludeExternal = true });
                                            list.AddRange(certs);

                                            if (providerPrefs == null)
                                            {
                                                //add a default provider prefs if not already present
                                                prefs.CertificateManagers.Add(new CertificateManagerPreference
                                                {
                                                    Id = cp.Id,
                                                    IsEnabled = true,
                                                    ConfigPath = "",
                                                    LogPath = ""
                                                });

                                                providerAdded = true;
                                            }
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        _serviceLog?.Error($"Failed to query certificate manager plugin {cp.Title} {ex}");
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _serviceLog?.Error($"Failed to query certificate manager providers {ex}");
                        }
                    }
                    else
                    {
                        _serviceLog?.Error($"Failed to create one or more certificate manager plugins");
                    }
                }

                // certificate manager providers report the certificate itself, which gives its key type and issuer
                foreach (var item in list.Where(i => i.CertificateIssuer == null && !string.IsNullOrEmpty(i.CertificatePEM)))
                {
                    try
                    {
                        using var cert = X509Certificate2.CreateFromPem(item.CertificatePEM);
                        RecordCurrentCertificateDetails(item, cert);
                    }
                    catch (Exception)
                    {
                        // these details are only extra information
                    }
                }

                lock (_externallyManagedCertificatesCache)
                {
                    _externallyManagedCertificatesCache = list;
                }

                if (providerAdded)
                {
                    SettingsManager.FromPreferences(prefs);
                    try
                    {
                        SettingsManager.SaveAppSettings();
                    }
                    catch (Exception ex)
                    {
                        _serviceLog.Error(ex, "Error saving preferences");
                    }
                }
            }
            else
            {
                lock (_externallyManagedCertificatesCache)
                {
                    _externallyManagedCertificatesCache = [];
                }
            }

            _externallyManagedCacheUpdated = DateTimeOffset.UtcNow;

            return _externallyManagedCertificatesCache;
        }

        private async Task<ActionResult> RefreshExternalManagedCertificateCache()
        {
            _externallyManagedCacheUpdated = DateTimeOffset.MinValue;
            var refreshed = await RefreshExternalManagedCertificates();

            return new ActionResult($"Refreshed external certificate manager cache with {refreshed.Count} certificate{(refreshed.Count == 1 ? string.Empty : "s")}.", true);
        }

        /// <summary>
        /// Get list of managed certificates based on then given filter criteria, as search result with total count
        /// </summary>
        /// <param name="filter"></param>
        /// <returns></returns>
        public async Task<ManagedCertificateSearchResult> GetManagedCertificateResults(ManagedCertificateFilter filter)
        {
            var result = new ManagedCertificateSearchResult();

            var list = await _itemManager.Find(filter);
            var renewalPrefs = GetRenewalPrefs();

            list.ForEach(i =>
            {
                i.InstanceId = _serverConfig.HubAssignedInstanceId;
                i.DateRetrieved = DateTime.UtcNow;
                i.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(i, renewalPrefs);
            });

            result.Results = list;

            if (filter?.IncludeExternal == true)
            {
                // TODO: overall set still has to be paged and sorted
                var external = GetExternallyManagedCertificates(filter);

                if (external != null)
                {
                    list.AddRange(await external);
                    list.ForEach(i =>
                    {
                        i.InstanceId = _serverConfig.HubAssignedInstanceId;
                        i.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(i, renewalPrefs);
                    });
                    result.Results = list;
                }
            }

            // filter on health where health matches an applicable health state
            if (!string.IsNullOrWhiteSpace(filter.Health) && filter.Health.ToLower() != "nocertificate")
            {
                result.Results = result.Results.Where(c => c.Health.ToString().ToLower() == filter.Health.ToLower());
            }

            if (filter.PageSize > 0)
            {
                filter.PageSize = null;
                filter.PageIndex = null;
                result.TotalResults = await _itemManager.CountAll(filter);
            }

            return result;
        }

        public async Task<Certify.Models.Reporting.StatusSummary> GetManagedCertificateSummary(ManagedCertificateFilter filter)
        {
            var ms = await _itemManager.Find(filter);

            var summary = new StatusSummary();
            summary.InstanceId = _serverConfig.HubAssignedInstanceId;
            summary.Total = ms.Count;
            summary.Healthy = ms.Count(c => c.Health == ManagedCertificateHealth.OK);
            summary.Error = ms.Count(c => c.Health == ManagedCertificateHealth.Error);
            summary.Warning = ms.Count(c => c.Health == ManagedCertificateHealth.Warning);
            summary.AwaitingUser = ms.Count(c => c.Health == ManagedCertificateHealth.AwaitingUser);
            summary.NoCertificate = ms.Count(c => c.DateStart == null);

            if (_externallyManagedCertificatesCache.Any())
            {
                summary.ExternallyManaged = _externallyManagedCertificatesCache.Count;
                summary.Total += _externallyManagedCertificatesCache.Count;
                summary.Healthy += _externallyManagedCertificatesCache.Count(c => c.Health == ManagedCertificateHealth.OK);
                summary.Error += _externallyManagedCertificatesCache.Count(c => c.Health == ManagedCertificateHealth.Error);
                summary.Warning += _externallyManagedCertificatesCache.Count(c => c.Health == ManagedCertificateHealth.Warning);
                summary.AwaitingUser += _externallyManagedCertificatesCache.Count(c => c.Health == ManagedCertificateHealth.AwaitingUser);
                summary.NoCertificate += _externallyManagedCertificatesCache.Count(c => c.DateStart == null);
            }

            // count items with invalid config (e.g. multiple primary domains)
            summary.InvalidConfig = ms.Count(c => c.DomainOptions?.Count(d => d?.IsPrimaryDomain == true) > 1);

            summary.TotalDomains = ms.Sum(s => s.RequestConfig.SubjectAlternativeNames.Count());

            // Include the last update ID for change detection
            summary.LastUpdateId = _lastUpdateId;

            return summary;
        }

        /// <summary>
        /// Update the stored details for the given managed certificate and report update to client(s)
        /// </summary>
        /// <param name="managedCert"></param>
        /// <returns></returns>
        public async Task<ManagedCertificate> UpdateManagedCertificate(ManagedCertificate managedCert)
        {
            // migration state is only changed by the migration stages, which act on the source too, and pending optional
            // certificates only by certificate requests and the task which fetches them, so a saved edit keeps whatever is
            // stored rather than what the client sent
            if (!string.IsNullOrEmpty(managedCert.Id) && !ManagedCertificate.IsExternalItemId(managedCert.Id))
            {
                var storedItem = await _itemManager.GetById(managedCert.Id);

                managedCert.MigrationInfo = storedItem?.MigrationInfo;
                managedCert.PendingOptionalCertificates = storedItem?.PendingOptionalCertificates;
            }

            return await StoreManagedCertificate(managedCert);
        }

        /// <summary>
        /// Store the item as given, including its migration state and pending optional certificates
        /// </summary>
        private async Task<ManagedCertificate> StoreManagedCertificate(ManagedCertificate managedCert)
        {
            // an externally managed item is a read-only view of a certificate owned by an external certificate manager
            // provider, storing it here would create a duplicate this instance would then try to manage itself.
            // This is keyed on the id, the same signal DeleteManagedCertificate uses, because those items exist only in
            // the provider cache and are the only items carrying the external id prefix. Keying it on item type instead
            // would also reject a subscription whose source type has not been chosen yet, which is a stored item
            if (ManagedCertificate.IsExternalItemId(managedCert.Id))
            {
                _serviceLog?.Error("Ignoring attempt to store externally managed certificate {name} [{id}], it is owned by an external certificate manager provider.", managedCert.Name, managedCert.Id);
                return managedCert;
            }

            // migrate item settings as source can include legacy settings (e.g. CSV import) - TODO: remove when legacy sources no longer supported
            managedCert = MigrateManagedCertificateSettings(managedCert);

            // the renewal plan is derived state recalculated whenever the item is fetched, a stale copy sent back by a
            // client must not be stored with the item
            managedCert.RenewalPlan = null;

            // store managed cert in database store
            managedCert = await _itemManager.Update(managedCert);

            managedCert.InstanceId = _serverConfig.HubAssignedInstanceId;
            managedCert.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(managedCert, GetRenewalPrefs());

            RecordManagedItemsChanged();

            // report request state to status hub clients

            _statusReporting?.ReportManagedCertificateUpdated(managedCert);

            ReportManagedItemUpdateToMgmtHub(managedCert);

            return managedCert;
        }

        /// <summary>
        /// After a renewal attempt, update the "final" stored details and status for the given managed certificate and report update to client(s)
        /// </summary>
        /// <param name="managedCert"></param>
        /// <returns></returns>
        private async Task UpdateManagedCertificateStatus(ManagedCertificate managedCertificate, RequestState status,
            string msg = null, int? failureCount = null, bool incrementFailureCount = true, bool updateLastAttempt = true)
        {
            if (updateLastAttempt)
            {
                managedCertificate.DateLastRenewalAttempt = DateTimeOffset.UtcNow;
            }

            if (status == RequestState.Success)
            {
                managedCertificate.RenewalFailureCount = 0;
                managedCertificate.LastRenewalStatus = RequestState.Success;
                managedCertificate.RenewalFailureMessage = "";

                // the first certificate of its own after cut over verifies a migrated item
                if (managedCertificate.MigrationInfo?.RecordRenewalSuccess(managedCertificate.CertificateThumbprintHash, DateTimeOffset.UtcNow) == true)
                {
                    _serviceLog?.Information("Migration of {name} [{id}] from {source} is verified by a successful renewal.", managedCertificate.Name, managedCertificate.Id, managedCertificate.MigrationInfo.SourceProviderTitle);
                }
            }
            else if (status == RequestState.Paused)
            {
                managedCertificate.RenewalFailureCount = 0;
                managedCertificate.LastRenewalStatus = RequestState.Paused;
                managedCertificate.RenewalFailureMessage = msg;
            }
            else
            {
                if (incrementFailureCount)
                {
                    IncrementManagedCertificateRenewalFailureCount(managedCertificate, failureCount);
                }

                managedCertificate.RenewalFailureMessage = msg;

                managedCertificate.LastRenewalStatus = status;
            }

            try
            {
                // the renewal plan is derived state recalculated whenever the item is fetched, it is not stored with the item
                managedCertificate.RenewalPlan = null;

                managedCertificate = await _itemManager.Update(managedCertificate);
            }
            catch (Exception exp)
            {
                // failed to store update, e.g. database problem or disk space has run out
                managedCertificate.LastRenewalStatus = RequestState.Error;
                managedCertificate.RenewalFailureMessage = "Error: Cannot store certificate status update to the Data Store. Check there is enough disk space and permission for database writes. If this problem persists, contact support. " + exp;

                // the outcome of this request is now lost, so the item still looks like it needs the work which was
                // just done and is repeated on the next pass - for a successful certificate order that means ordering
                // it again, against the CA's duplicate certificate limits. When the store itself cannot be written to
                // that would happen for every item, so degraded mode stops processing until the store is reachable
                // again. A write which fails for a reason specific to this item must not stop every other item being
                // processed, so the store is probed before it is treated as unavailable
                if (await CheckForDataStoreWriteFailure() == null)
                {
                    _serviceLog?.Error(exp, "Failed to store status update for {name} [{id}]. The data store is writable, so the failure is specific to this item and its outcome has not been recorded.", managedCertificate.Name, managedCertificate.Id);
                }
                else
                {
                    _serviceLog?.Error(exp, "Failed to store status update for {name} [{id}]. Entering degraded mode until the data store is writable again.", managedCertificate.Name, managedCertificate.Id);

                    HandleDataStoreFailure($"Failed to store managed certificate status update: {exp.Message}", _dataStoreStatus.DataStoreId, _dataStoreStatus.DataStoreType);
                }
            }

            // the renewal plan is not stored, but those receiving the update (the hub's cached copy, the UI) expect it
            managedCertificate.RenewalPlan = RenewalScheduleCalculator.CalculateNextRenewalAttempt(managedCertificate, GetRenewalPrefs());

            // report request state to status hub clients
            _statusReporting?.ReportManagedCertificateUpdated(managedCertificate);

            // if reporting api enabled, send report

            if (managedCertificate.RequestConfig?.EnableFailureNotifications == true && CoreAppSettings.Current.EnableStatusReporting)
            {
                await ReportManagedCertificateStatus(managedCertificate);
            }

            ReportManagedItemUpdateToMgmtHub(managedCertificate);
        }

        private Task RecordPrimaryRequestSuccess(ManagedCertificate managedCertificate, string msg = null)
        {
            return UpdateManagedCertificateStatus(managedCertificate, RequestState.Success, msg);
        }

        private Task RecordPrimaryRequestFailure(ManagedCertificate managedCertificate, string msg, int? failureCount = null, RequestState status = RequestState.Error)
        {
            return UpdateManagedCertificateStatus(managedCertificate, status, msg, failureCount);
        }

        /// <summary>
        /// Record a failure to deploy the certificate the item holds, or to run its deployment tasks. The certificate is
        /// not in use where it should be, so this is a failed request, recorded the same way whichever pass hit it, and
        /// the item is selected for redeployment until a deployment succeeds. A warning would not do: item health treats
        /// a warning status as healthy, and the final status of a renewal driven request records an error for the same
        /// failure anyway
        /// </summary>
        private Task RecordDeploymentFailure(ManagedCertificate managedCertificate, string msg, int? failureCount = null)
        {
            return UpdateManagedCertificateStatus(managedCertificate, RequestState.Error, msg, failureCount);
        }

        /// <summary>
        /// Advance the consecutive failure count for an item which has just failed.
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <param name="failureCount">
        /// the count held before the current request began, where the caller preserved it. A single failed request can
        /// record its outcome more than once - a failed deployment task is recorded, then the overall request status is
        /// resolved and recorded - and one request must only advance the count by one, or the failure thresholds and the
        /// retry back off both progress at twice the intended rate. Applying the preserved count is idempotent, so
        /// every recording of the same request settles on the same value. Omitted where no count was preserved (the
        /// caller is the only place recording that failure), in which case the current count is simply incremented
        /// </param>
        internal static void IncrementManagedCertificateRenewalFailureCount(ManagedCertificate managedCertificate, int? failureCount = null)
        {
            if (failureCount != null)
            {
                managedCertificate.RenewalFailureCount = failureCount.Value + 1;
            }
            else
            {
                managedCertificate.RenewalFailureCount++;
            }
        }

        private ConcurrentDictionary<string, RenewalStatusReport> _statusReportQueue { get; set; } = new ConcurrentDictionary<string, RenewalStatusReport>();
        private bool _useStatusReportQueue { get; set; } = true;
        /// <summary>
        /// Optionally send current managed certificate status to the reporting dashboard
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        private async Task<string?> GetNotificationEmailAddress(ManagedCertificate? managedCertificate = null)
        {
            if (!string.IsNullOrWhiteSpace(CoreAppSettings.Current.NotificationEmail))
            {
                return CoreAppSettings.Current.NotificationEmail;
            }

            return (await GetAccountDetails(managedCertificate, allowFailover: false, logOnFailure: false))?.Email;
        }

        private async Task ReportManagedCertificateStatus(ManagedCertificate managedCertificate, bool removeReport = false)
        {
            var accountEmail = await GetNotificationEmailAddress(managedCertificate);
            var report = await CreateRenewalStatusReport(
                managedCertificate,
                CoreAppSettings.Current.InstanceId,
                Environment.MachineName,
                _isMgtmHubBackend ? "Certify Management Hub" : "Certify Certificate Manager",
                Util.GetAppVersion().ToString(),
                accountEmail,
                removeReport);

            if (!_useStatusReportQueue)
            {
                await SendStatusReport(report);
            }
            else
            {
                _statusReportQueue.AddOrUpdate(managedCertificate.Id, report, (k, v) => report);
            }
        }

        public async Task QueueAllManagedCertificateStatusReports()
        {
            if (_dashboardClient == null || CoreAppSettings.Current.EnableStatusReporting == false)
            {
                return;
            }

            var managedCertificates = await GetManagedCertificates(new ManagedCertificateFilter
            {
                IncludeExternal = !_isMgtmHubBackend && CoreAppSettings.Current.EnableExternalCertManagers,
                MaxResults = -1
            });

            foreach (var managedCertificate in managedCertificates.Where(c => c != null && !string.IsNullOrWhiteSpace(c.Id)))
            {
                await ReportManagedCertificateStatus(managedCertificate);
            }
        }

        private async Task<RenewalStatusReport> CreateRenewalStatusReport(ManagedCertificate managedCertificate, string instanceId, string machineName, string appName, string appVersion, string? primaryContactEmail, bool removeReport = false)
        {
            var reportedCert = Newtonsoft.Json.JsonConvert.DeserializeObject<ManagedCertificate>(Newtonsoft.Json.JsonConvert.SerializeObject(managedCertificate));

            if (reportedCert?.RequestConfig != null)
            {
                // remove anything we don't want to report to the dashboard
                reportedCert.RequestConfig.CustomCSR = null;
                reportedCert.RequestConfig.CustomPrivateKey = null;

                if (reportedCert.RequestConfig.Challenges != null)
                {
                    reportedCert.RequestConfig.Challenges
                        .Where(c => c.ChallengeProvider == "DNS01.API.CertifyDns")
                        .Select(s => s.Parameters
                            .Where(p => p.Key == "credentials_json").Select(p => p.Value = null));
                }
            }

            return new Models.Shared.RenewalStatusReport
            {
                InstanceId = instanceId,
                MachineName = machineName,
                PrimaryContactEmail = primaryContactEmail,
                ManagedSite = reportedCert,
                AppName = appName,
                AppVersion = appVersion,
                DateReported = DateTime.UtcNow,
                IsRemoved = removeReport
            };
        }

        /// <summary>
        /// Send a status report to the reporting dashboard, if reporting is enabled
        /// </summary>
        /// <param name="report"></param>
        /// <returns>false if the report could not be sent after one retry</returns>
        private async Task<bool> SendStatusReport(RenewalStatusReport report)
        {
            if (!CoreAppSettings.Current.EnableStatusReporting || _dashboardClient == null)
            {
                return true;
            }

            var failureReason = string.Empty;

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    if (await _dashboardClient.ReportRenewalStatusAsync(report))
                    {
                        return true;
                    }

                    failureReason = "the reporting service could not be reached or did not accept the report";
                }
                catch (Exception exp)
                {
                    failureReason = exp.Message;
                }
            }

            _serviceLog?.Warning("Failed to send renewal status report for {itemId}: {msg}", report?.ManagedSite?.Id, failureReason);
            LogMessage(report?.ManagedSite?.Id, "Failed to send renewal status report.", LogItemType.GeneralWarning);

            return false;
        }

        private async Task SendQueuedStatusReports()
        {
            try
            {
                if (_statusReportQueue.IsEmpty)
                {
                    return;
                }

                var itemsSent = 0;
                var itemsDropped = 0;

                foreach (var k in _statusReportQueue.Keys)
                {
                    if (!_statusReportQueue.TryRemove(k, out var report))
                    {
                        continue;
                    }

                    // a report which still fails after its retry is dropped rather than requeued, as outgoing https may be
                    // blocked permanently
                    if (await SendStatusReport(report))
                    {
                        itemsSent++;
                    }
                    else
                    {
                        itemsDropped++;
                    }
                }

                if (itemsSent > 0)
                {
                    _serviceLog?.Information($"Sent {itemsSent} queued status reports.");
                }

                if (itemsDropped > 0)
                {
                    _serviceLog?.Warning("{count} queued status report(s) could not be sent and were dropped.", itemsDropped);
                }
            }
            catch (Exception exp)
            {
                _serviceLog?.Error(exp, "Failed to send queued status reports.");
            }
        }

        /// <summary>
        /// Delete a given managed certificate
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<ActionResult> DeleteManagedCertificate(string id)
        {
            // an externally managed item is owned by an external certificate manager provider and is not ours to delete
            if (ManagedCertificate.IsExternalItemId(id))
            {
                return new ActionResult { IsSuccess = false, Message = "Externally managed certificates cannot be deleted here, remove the certificate using the tool which manages it." };
            }

            if (!string.IsNullOrEmpty(id))
            {
                var item = await _itemManager.GetById(id);
                if (item != null)
                {
                    await RestoreMigrationSourceBeforeDelete(item);

                    await _itemManager.Delete(item);

                    RecordManagedItemsChanged();

                    // report to status hub clients, such as the desktop app when the item was deleted through the hub
                    item.InstanceId = _serverConfig.HubAssignedInstanceId;
                    _statusReporting?.ReportManagedCertificateDeleted(item);

                    if (item.RequestConfig?.EnableFailureNotifications == true && CoreAppSettings.Current.EnableStatusReporting)
                    {
                        await ReportManagedCertificateStatus(item, removeReport: true);
                    }

                    ReportManagedItemDeleteToMgmtHub(id);

                    return new ActionResult { IsSuccess = true, Message = "Deleted" };
                }
            }

            return new ActionResult { IsSuccess = false, Message = "Delete failed." };
        }

        /// <summary>
        /// Reset failure and other current status for a managed certificate item
        /// </summary>
        /// <param name="id"></param>
        /// <returns>Updated managed item. Null if not found</returns>
        public async Task<ManagedCertificate> ResetManagedItemStatus(string id, bool updateStatusReports = false)
        {
            if (!string.IsNullOrEmpty(id))
            {
                var item = await _itemManager.GetById(id);

                if (item != null)
                {
                    item.RenewalFailureCount = 0;
                    item.RenewalFailureMessage = null;
                    item.LastPrimaryRequest = null;
                    item.LastBindingDeployment = null;
                    item.LastAttemptedCA = null;
                    item.CurrentOrderUri = null;
                    item.ARICertificateId = null;
                    item.DateNextScheduledRenewalAttempt = null;
                    item.DateLastOcspCheck = null;
                    item.DateLastRenewalInfoCheck = null;
                    item.DateLastRenewalAttempt = null;
                    item.LastRenewalStatus = Models.RequestState.Success;
                    await _itemManager.Update(item);

                    if (updateStatusReports && (item.RequestConfig?.EnableFailureNotifications == true && CoreAppSettings.Current.EnableStatusReporting))
                    {
                        await ReportManagedCertificateStatus(item);
                    }

                    ReportManagedItemUpdateToMgmtHub(item);

                    return item;
                }
            }

            return null;
        }

        /// <summary>
        /// Perform set of test challenges and configuration checks to determine if site appears
        /// valid for certificate requests
        /// </summary>
        /// <param name="log">Log to use</param>
        /// <param name="managedCertificate"> managed site to check </param>
        /// <param name="isPreviewMode"> 
        /// If true, perform full set of checks (DNS etc), if false performs minimal/basic checks
        /// </param>
        /// <param name="progress">Progress tracker</param>
        /// <returns>  </returns>
        public async Task<List<StatusMessage>> TestChallenge(ILog log, ManagedCertificate managedCertificate,
            bool isPreviewMode, IProgress<RequestProgressState> progress = null)
        {
            if (managedCertificate.IsExternalSourceItem)
            {
                return await TestSubscriptionAccess(log, managedCertificate, progress);
            }

            var results = new List<StatusMessage>();

            if (managedCertificate.RequestConfig.AuthorityTokens?.Any() == true)
            {
                ReportProgress(progress,
                    new RequestProgressState(RequestState.Success, "All Tests Completed OK", managedCertificate,
                        isPreviewMode));
                return results;
            }

            var serverProvider = GetTargetServerProvider(managedCertificate);

            if (managedCertificate.RequestConfig.PerformAutoConfig && managedCertificate.GetChallengeConfig(null).ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_HTTP)
            {
                var serverCheck = await serverProvider.RunConfigurationDiagnostics(managedCertificate.ServerSiteId);
                results.AddRange(serverCheck.ConvertAll(x => new StatusMessage
                {
                    IsOK = !x.HasError,
                    HasWarning = x.HasWarning,
                    Message = x.Description
                }));
            }

            var httpChallengeServerActive = false;
            if (managedCertificate.GetChallengeConfig(null).ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_HTTP)
            {
                if (CoreAppSettings.Current.EnableHttpChallengeServer)
                {
                    _httpChallengeServerAvailable = await StartHttpChallengeServer();

                    if (_httpChallengeServerAvailable)
                    {
                        results.Add(new StatusMessage
                        {
                            IsOK = true,
                            Message = "Http Challenge Server process available."
                        });

                        httpChallengeServerActive = true;
                    }
                    else
                    {
                        results.Add(new StatusMessage
                        {
                            IsOK = true,
                            HasWarning = true,
                            Message = "Built-in Http Challenge Server process unavailable or could not start. Challenge responses will fall back to the default web server process (if available)."
                        });
                    }
                }
            }

            // dns-persist-01 records are checked against the values of the account and CA the request will use, and
            // dns-account-01 record names are derived from that account
            var challengeAccount = await GetChallengeRecordAccount(managedCertificate);

            var dnsPersistDirectory = challengeAccount != null && managedCertificate.RequestConfig.Challenges.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS_PERSIST)
                ? await GetDnsPersistDirectoryInfo(challengeAccount)
                : null;

            results.AddRange(
                await _challengeResponseService.TestChallengeResponse(
                    log,
                    serverProvider,
                    managedCertificate,
                    isPreviewMode,
                    CoreAppSettings.Current.EnableDNSValidationChecks,
                    performCleanupOnly: false,
                    _credentialsManager,
                    progress,
                    dnsPersistDirectory,
                    challengeAccount?.AccountURI
                )
            );

            if (progress != null)
            {
                if (results.Any(r => r.IsOK == false))
                {
                    ReportProgress(progress,
                        new RequestProgressState(RequestState.Error, "One or more tests failed", managedCertificate,
                            isPreviewMode));
                }
                else
                {
                    ReportProgress(progress,
                        new RequestProgressState(RequestState.Success, "All Tests Completed OK", managedCertificate,
                            isPreviewMode));
                }
            }

            if (httpChallengeServerActive)
            {
                await StopHttpChallengeServer();
            }

            return results;
        }

        /// <summary>
        /// The ACME account a request for the item would use, when one of its challenges depends on it: dns-account-01
        /// record names are derived from the account URL, and dns-persist-01 records are checked against the account
        /// and its CA. Null if no challenge needs it, or the item has no account.
        /// </summary>
        private async Task<AccountDetails> GetChallengeRecordAccount(ManagedCertificate managedCertificate)
        {
            if (managedCertificate.RequestConfig.Challenges?.Any(c => c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS_ACCOUNT || c.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS_PERSIST) != true)
            {
                return null;
            }

            var caAccount = await GetAccountDetails(managedCertificate, logOnFailure: false);
            return string.IsNullOrEmpty(caAccount?.AccountURI) ? null : caAccount;
        }

        /// <summary>
        /// Perform a forced cleanup of challenges where possible. This is particularly useful for cleanup of stray DNS challenge TXT records.
        /// </summary>
        /// <param name="log">Log to use</param>
        /// <param name="managedCertificate"> managed site to perform cleanup for </param>
        /// <param name="progress">Progress tracker</param>
        /// <returns>  </returns>
        public async Task<List<StatusMessage>> PerformChallengeCleanup(ILog log, ManagedCertificate managedCertificate, IProgress<RequestProgressState> progress = null)
        {
            var results = new List<StatusMessage>();

            var serverProvider = GetTargetServerProvider(managedCertificate);

            results.AddRange(
               await _challengeResponseService.TestChallengeResponse(
                   log,
                   serverProvider,
                   managedCertificate,
                   isPreviewMode: false,
                   enableDnsChecks: false,
                   performCleanupOnly: true,
                   credentialsManager: _credentialsManager,
                   progress,
                   acmeAccountUri: (await GetChallengeRecordAccount(managedCertificate))?.AccountURI
               )
           );

            if (progress != null)
            {
                if (results.Any(r => r.IsOK == false))
                {
                    ReportProgress(progress, new RequestProgressState(RequestState.Error, "One or more challenge cleanup operations failed", managedCertificate, isPreviewMode: false));
                }
                else
                {
                    ReportProgress(progress, new RequestProgressState(RequestState.Success, "Challenge cleanup operations completed", managedCertificate, isPreviewMode: false));
                }
            }

            return results;
        }

        private async Task<bool> IsManagedCertificateRunning(string id)
        {
            var managedCertificate = await _itemManager.GetById(id);
            if (managedCertificate != null)
            {
                var serverProvider = GetTargetServerProvider(managedCertificate);
                try
                {
                    return await serverProvider.IsSiteRunning(managedCertificate.GroupId);
                }
                catch
                {
                    // by default we assume the site is running
                    return true;
                }
            }
            else
            {
                //site not identified, assume it is running
                return true;
            }
        }

        /// <summary>
        /// Generate a preview of the actions which will be performed on renewal of the given item
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        public async Task<List<ActionStep>> GeneratePreview(ManagedCertificate item)
        {
            var serverProvider = GetTargetServerProvider(item);
            return await new PreviewManager().GeneratePreview(item, serverProvider, this, _credentialsManager);
        }

        /// <summary>
        /// Prepare an export of a managed certificate in the given format (if certificate present)
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        public async Task<ActionResult<byte[]>> ExportCertificate(string managedCertId, string format, bool strictExport = false)
        {
            var item = await GetManagedCertificate(managedCertId);

            if (string.IsNullOrEmpty(item?.CertificatePath) || !File.Exists(item?.CertificatePath))
            {
                return new ActionResult<byte[]>("Source certificate file is not present. Export cannot continue.", false);
            }

            if (string.IsNullOrWhiteSpace(format))
            {
                format = "pfx";
            }

            try
            {
                var pfxData = File.ReadAllBytes(item.CertificatePath);

                var certPwd = "";

                // if credential used for private key, check if we can decrypt that (unless we exporting PFX which is just a file copy)
                if (!string.IsNullOrWhiteSpace(item.CertificatePasswordCredentialId) && format != "pfx")
                {
                    var cred = await GetCredentialsManager().GetUnlockedCredentialsDictionary(item.CertificatePasswordCredentialId);
                    if (cred != null)
                    {
                        certPwd = cred["password"];
                    }
                    else
                    {
                        return new ActionResult<byte[]>($"Export - the credentials for this export could not be unlocked or were not accessible {item.CertificatePasswordCredentialId}.", false);
                    }
                }

                return GetCertificateExportResult(format, strictExport, pfxData, certPwd);
            }
            catch (Exception exp)
            {
                return new ActionResult<byte[]>($"Export - {exp}", false);
            }
        }

        public static ActionResult<byte[]> GetCertificateExportResult(string format, bool strictExport, byte[] pfxData, string certPwd)
        {
            byte[] result = [];

            if (format == "pfx")
            {
                result = pfxData;
            }
            else if (format == "pem_key")
            {
                result = CertUtils.GetCertComponentsAsPEMBytes(pfxData, certPwd, ExportFlags.PrivateKey, strictExport);
            }
            else if (format == "pem_fullchain")
            {
                result = CertUtils.GetCertComponentsAsPEMBytes(pfxData, certPwd, ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates, strictExport);
            }
            else if (format == "pem_fullchain_key")
            {
                result = CertUtils.GetCertComponentsAsPEMBytes(pfxData, certPwd, ExportFlags.PrivateKey | ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates, strictExport);
            }
            else if (format == "pem_fullchain_root")
            {
                result = CertUtils.GetCertComponentsAsPEMBytes(pfxData, certPwd, ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates | ExportFlags.RootCertificate, strictExport);
            }
            else if (format == "pem_fullchain_root_key")
            {
                result = CertUtils.GetCertComponentsAsPEMBytes(pfxData, certPwd, ExportFlags.PrivateKey | ExportFlags.EndEntityCertificate | ExportFlags.IntermediateCertificates | ExportFlags.RootCertificate, strictExport);
            }

            if (result.Length == 0)
            {
                return new ActionResult<byte[]>($"Export - no files where selected for export or export could not be applied for source certificate.", false);
            }
            else
            {
                return new ActionResult<byte[]> { Result = result, IsSuccess = true };
            }
        }

        public async Task<DnsZoneQueryResult> GetDnsProviderZones(string providerTypeId, string credentialId)
        {
            var dnsHelper = new Core.Management.Challenges.DnsChallengeHelper(_credentialsManager);

            var result = await dnsHelper.GetDnsProvider(providerTypeId, credentialId, null, _credentialsManager, _serviceLog);

            if (result.Provider != null)
            {
                try
                {
                    var list = await result.Provider.GetZones();
                    return new DnsZoneQueryResult
                    {
                        IsSuccess = true,
                        Result = list?.OrderBy(x => x.Name).ToList() ?? []
                    };
                }
                catch (Exception exp)
                {
                    return new DnsZoneQueryResult
                    {
                        IsSuccess = false,
                        Message = $"Failed to Get DNS Zones using provider {result.Provider.ProviderTitle} : {exp.Message}"
                    };
                }
            }
            else
            {
                return new DnsZoneQueryResult
                {
                    IsSuccess = false,
                    Message = $"Failed to create provider while fetching DNS Zones using {result.Provider?.ProviderTitle ?? providerTypeId}"
                };
            }
        }

        public async Task<LogItem[]> GetItemLog(string id, int limit)
        {
            if (ManagedCertificate.IsExternalItemId(id))
            {
                return await GetExternalItemLog(id, limit);
            }

            var logPath = ManagedCertificateLog.GetLogPath(id);

            if (!string.IsNullOrEmpty(logPath) && System.IO.File.Exists(logPath))
            {
                try
                {
                    var logTail = LogParsing.ReadLogTail(logPath, limit);
                    var results = LogParsing.ParseLogItems(logTail);

                    return results;
                }
                catch (Exception exp)
                {
                    return
                    [
                        new LogItem
                        {
                            LogLevel = "ERR", EventDate = DateTime.Now, Message = $"Failed to read log: {exp}"
                        }
                    ];
                }
            }
            else
            {
                return await Task.FromResult(Array.Empty<LogItem>());
            }
        }

        /// <summary>
        /// Fetch log entries for an externally managed item from the certificate manager which owns it. Each
        /// external tool knows where its own logs are kept and how they are formatted, so the fetch is delegated
        /// to the provider rather than being resolved from the configured log path alone
        /// </summary>
        /// <param name="id"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        private async Task<LogItem[]> GetExternalItemLog(string id, int limit)
        {
            var externalItem = _externallyManagedCertificatesCache.FirstOrDefault(i => i.Id == id);

            if (externalItem == null)
            {
                // the item may not be cached yet, e.g. this service has restarted since the item list was fetched
                await RefreshExternalManagedCertificates();
                externalItem = _externallyManagedCertificatesCache.FirstOrDefault(i => i.Id == id);
            }

            if (externalItem == null || string.IsNullOrWhiteSpace(externalItem.SourceId))
            {
                _serviceLog?.Warning("External certificate log fetch: managed item {itemId} is not available from any certificate manager on this instance.", id);

                return ExternalLogMessage($"This certificate is no longer available from the certificate manager which reported it, so no log can be fetched.");
            }

            var provider = GetCertificateManagerProvider(externalItem.SourceId);

            if (provider == null)
            {
                _serviceLog?.Warning("External certificate log fetch: certificate manager {providerId} is not available on this instance.", externalItem.SourceId);

                return ExternalLogMessage($"The certificate manager {externalItem.SourceName ?? externalItem.SourceId} is not available on this instance, so no log can be fetched.");
            }

            try
            {
                return await provider.GetItemLog(externalItem, limit);
            }
            catch (Exception exp)
            {
                _serviceLog?.Error(exp, "External certificate log fetch: failed to fetch log for {itemId} from {providerId}", externalItem.Id, externalItem.SourceId);

                return ExternalLogMessage($"Failed to fetch the log from {externalItem.SourceName ?? externalItem.SourceId}: {exp.Message}", "ERR");
            }
        }

        /// <summary>
        /// Create and initialise the certificate manager provider with the given id, using the stored preferences
        /// for that provider
        /// </summary>
        /// <param name="providerId"></param>
        /// <returns></returns>
        private ICertificateManager GetCertificateManagerProvider(string providerId)
        {
            if (_pluginManager?.CertificateManagerProviders?.Any() != true)
            {
                return null;
            }

            var prefs = SettingsManager.ToPreferences();
            var providerPrefs = prefs.CertificateManagers?.FirstOrDefault(c => string.Equals(c.Id, providerId, StringComparison.OrdinalIgnoreCase));

            foreach (var p in _pluginManager.CertificateManagerProviders.Where(p => p != null))
            {
                try
                {
                    var provider = p.GetProvider(p.GetType(), providerId);

                    if (provider != null)
                    {
                        provider.Init(new LogToILoggerAdapter(_serviceLog), providerPrefs);
                        return provider;
                    }
                }
                catch (Exception exp)
                {
                    _serviceLog?.Error(exp, "Failed to create certificate manager provider {providerId}", providerId);
                }
            }

            return null;
        }

        /// <summary>
        /// Report why a log could not be fetched as a log entry, so the reason is visible to the user rather than
        /// appearing as an item with no log history
        /// </summary>
        /// <param name="message"></param>
        /// <param name="logLevel"></param>
        /// <returns></returns>
        private static LogItem[] ExternalLogMessage(string message, string logLevel = "WRN") =>
            [new LogItem { LogLevel = logLevel, EventDate = DateTime.UtcNow, Message = message }];

        /// <summary>
        /// Perform any one-time migrations of legacy managed certificate settings and deployment tasks etc
        /// </summary>
        /// <returns></returns>
        private async Task PerformManagedCertificateMigrations()
        {
            IEnumerable<ManagedCertificate> list = await GetManagedCertificates(ManagedCertificateFilter.ALL);

            list = list.Where(i => !string.IsNullOrEmpty(i.RequestConfig.WebhookUrl) || !string.IsNullOrEmpty(i.RequestConfig.PreRequestPowerShellScript) || !string.IsNullOrEmpty(i.RequestConfig.PostRequestPowerShellScript)
                                   || i.PostRequestTasks?.Any(t => t.TaskTypeId == StandardTaskTypes.POWERSHELL && t.Parameters?.Any(p => p.Key == "url") == true) == true);

            foreach (var i in list)
            {
                var result = MigrateDeploymentTasks(i);
                if (result.Item2 == true)
                {
                    // save change
                    await UpdateManagedCertificate(result.Item1);
                }
            }

            await MigrateSubscriptionItemTypes();
        }

        /// <summary>
        /// Record the details read from an item's current certificate: its key type and issuer
        /// </summary>
        internal static void RecordCurrentCertificateDetails(ManagedCertificate item, X509Certificate2 cert)
        {
            item.CertificateKeyType = CertUtils.GetKeyType(cert);
            item.CertificateIssuer = cert.Issuer;
        }

        /// <summary>
        /// Record the current certificate details of items which do not have them yet, such as those stored before the
        /// details were recorded with the certificate. Run at every startup rather than as a version upgrade, so it also
        /// applies where the version has not changed, and once recorded an item is not read again.
        /// </summary>
        /// <returns></returns>
        private async Task RecordMissingCertificateDetails()
        {
            var storedItems = await _itemManager.Find(ManagedCertificateFilter.ALL);

            // the issuer is always readable, unlike the key type, so it marks an item as done
            foreach (var item in storedItems.Where(i => i.CertificateIssuer == null && !string.IsNullOrEmpty(i.CertificatePath) && File.Exists(i.CertificatePath)))
            {
                try
                {
                    using var cert = CertificateManager.LoadCertificateWithoutKey(item.CertificatePath, await GetPfxPassword(item));

                    RecordCurrentCertificateDetails(item, cert);

                    await UpdateManagedCertificate(item);
                }
                catch (Exception ex)
                {
                    // retried at the next startup, so not a warning each time
                    _serviceLog?.Debug("Could not read the details of the certificate for {name} [{id}]: {error}", item.Name, item.Id, ex.Message);
                }
            }
        }

        /// <summary>
        /// Adopt the current item type for stored certificate subscriptions. These were originally stored using the
        /// same item type as externally managed certificates, distinguished only by having an external source configured
        /// </summary>
        /// <returns></returns>
        private async Task MigrateSubscriptionItemTypes()
        {
            // only stored items are migrated, externally managed items are not stored by this instance
            var storedItems = await _itemManager.Find(ManagedCertificateFilter.ALL);

            foreach (var item in storedItems)
            {
                if (item.NormalizeSubscriptionItemType())
                {
                    _serviceLog?.Information("Migrating certificate subscription {name} [{id}] to the certificate subscription item type.", item.Name, item.Id);
                    await UpdateManagedCertificate(item);
                }
            }
        }

        /// <summary>
        /// If required, migrate legacy setting for this managed certicate related to pre/post deployment tasks
        /// </summary>
        /// <param name="managedCert">The source managed certificate to be migrated</param>
        /// <returns>The updated managed certificate to be stored</returns>
        private ManagedCertificate MigrateManagedCertificateSettings(ManagedCertificate managedCert)
        {
            // an item stored with the legacy certificate subscription item type adopts the current one, so that a
            // subscription is not confused with an externally managed item
            managedCert.NormalizeSubscriptionItemType();

            // an external source configuration is only meaningful for an item which takes its certificate externally
            managedCert.NormalizeExternalSourceSettings();

            managedCert.NormalizeDomainOptions();

            if (
                !string.IsNullOrEmpty(managedCert.RequestConfig.WebhookUrl)
                || !string.IsNullOrEmpty(managedCert.RequestConfig.PreRequestPowerShellScript)
                || !string.IsNullOrEmpty(managedCert.RequestConfig.PostRequestPowerShellScript)
                || managedCert.PostRequestTasks?.Any(t => t.TaskTypeId == StandardTaskTypes.POWERSHELL && t.Parameters?.Any(p => p.Key == "url") == true) == true)
            {
                var result = MigrateDeploymentTasks(managedCert);
                if (result.Item2 == true)
                {
                    return result.Item1;
                }
                else
                {
                    return managedCert;
                }
            }
            else
            {
                return managedCert;
            }
        }

        /* http challenge response controls */

        private readonly System.Threading.SemaphoreSlim _httpChallengeServerSync = new(1, 1);

        /// <summary>
        /// process information for temporary http challenge response service
        /// </summary>
        private ProcessStartInfo _httpChallengeProcessInfo;

        private Process _httpChallengeProcess;
        private string _httpChallengeControlKey = Guid.NewGuid().ToString();
        private string _httpChallengeCheckKey = "configcheck";
        private System.Net.Http.HttpClient _httpChallengeServerClient = new System.Net.Http.HttpClient();
        private int _httpChallengePort = 80;

        /// <summary>
        /// Check if our temporary http challenge response service is running locally
        /// </summary>
        /// <returns></returns>
        private async Task<bool> IsHttpChallengeProcessStarted(bool allowRetry = false)
        {
            if (_httpChallengeServerClient == null)
            {
                return false;
            }

            var testUrl = $"http://127.0.0.1:{_httpChallengePort}/.well-known/acme-challenge/{_httpChallengeCheckKey}";
            var attempts = allowRetry ? 3 : 1;

            for (var i = 0; i < attempts; i++)
            {
                try
                {
                    using var response = await _httpChallengeServerClient.GetAsync(testUrl);
                    if (response.IsSuccessStatusCode)
                    {
                        var status = await response.Content.ReadAsStringAsync();

                        if (status == "OK")
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                    // server may still be starting up
                }

                if (i + 1 < attempts)
                {
                    await Task.Delay(1000);
                }
            }

            return false;
        }

        /// <summary>
        /// Start our temporary http challenge response server process
        /// </summary>
        /// <returns></returns>
        private async Task<bool> StartHttpChallengeServer()
        {
            await _httpChallengeServerSync.WaitAsync();
            try
            {
                if (await IsHttpChallengeProcessStarted(allowRetry: false))
                {
                    // already running and healthy, reuse it instead of terminating an active challenge server
                    return true;
                }

                _tc?.TrackEvent("ChallengeResponse_HttpChallengeServer_Start");

                var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

                var cliPath = System.IO.Path.Combine(AppContext.BaseDirectory, isWindows ? "Certify.exe" : "certify");

                if (!File.Exists(cliPath) && AppContext.BaseDirectory.IndexOf("service", StringComparison.InvariantCultureIgnoreCase) > -1)
                {
                    // if running as a deployed service in a subdirectory, adjust the path to the executable
                    cliPath = System.IO.Path.Combine(AppContext.BaseDirectory, "..", isWindows ? "certify.exe" : "certify");
                }

                if (!File.Exists(cliPath))
                {
                    _serviceLog?.Error($"Http Challenge Server process not found at {cliPath}");
                    DisposeHttpChallengeProcessLocked();
                    return false;
                }

                // Do not redirect stdout/stderr when we are not draining them; otherwise the child process
                // deadlocks once it fills the OS pipe buffer.
                _httpChallengeProcessInfo = new ProcessStartInfo(cliPath, $"httpchallenge keys={_httpChallengeControlKey},{_httpChallengeCheckKey}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };

                try
                {
                    DisposeHttpChallengeProcessLocked();

                    _httpChallengeProcess = new Process
                    {
                        StartInfo = _httpChallengeProcessInfo
                    };
                    _httpChallengeProcess.Start();
                    await Task.Delay(1000);
                }
                catch (Exception exp)
                {
                    // failed to start process
                    DisposeHttpChallengeProcessLocked();

                    _serviceLog?.Error($"Http Challenge Server process failed to start {cliPath} {exp}");
                    return false;
                }

                if (_httpChallengeServerClient == null)
                {
                    _httpChallengeServerClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                    _httpChallengeServerClient.DefaultRequestHeaders.Add("User-Agent", Util.GetUserAgent() + " CertifyManager");
                }

                var started = await IsHttpChallengeProcessStarted(allowRetry: true);

                if (!started)
                {
                    _serviceLog?.Error("Http Challenge Server process failed to start or respond within timeout period.");
                    TerminateHttpChallengeProcessLocked();
                    return false;
                }
                else
                {
                    _serviceLog?.Information("Http Challenge Server process started successfully.");
                    return true;
                }
            }
            finally
            {
                _httpChallengeServerSync.Release();
            }
        }

        /// <summary>
        /// Stop our temporary http challenge response service
        /// </summary>
        /// <returns></returns>
        private async Task StopHttpChallengeServer()
        {
            await _httpChallengeServerSync.WaitAsync();
            try
            {
                var stoppedGracefully = false;

                if (_httpChallengeServerClient != null)
                {
                    try
                    {
                        using var response = await _httpChallengeServerClient.GetAsync($"http://127.0.0.1:{_httpChallengePort}/.well-known/acme-challenge/{_httpChallengeControlKey}");
                        stoppedGracefully = response.IsSuccessStatusCode;
                    }
                    catch
                    {
                        // fall through to process termination fallback if still alive
                    }
                }

                if (!stoppedGracefully)
                {
                    TerminateHttpChallengeProcessLocked();
                }
                else
                {
                    DisposeHttpChallengeProcessLocked();
                }
            }
            finally
            {
                _httpChallengeServerSync.Release();
            }
        }

        private void TerminateHttpChallengeProcessLocked()
        {
            var process = _httpChallengeProcess;
            _httpChallengeProcess = null;

            if (process == null)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // process may have exited between check and Kill
            }
            finally
            {
                try { process.Dispose(); } catch { }
            }
        }

        private void DisposeHttpChallengeProcessLocked()
        {
            var process = _httpChallengeProcess;
            _httpChallengeProcess = null;

            if (process != null)
            {
                try { process.Dispose(); } catch { }
            }
        }
    }
}

