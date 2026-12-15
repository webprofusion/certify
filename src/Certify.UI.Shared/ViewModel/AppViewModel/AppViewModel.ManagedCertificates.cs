using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Certify.Locales;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Models.Reporting;
using Certify.Models.Shared.Validation;
using Certify.UI.Shared;
using PropertyChanged;

namespace Certify.UI.ViewModel
{
    public partial class AppViewModel : BindableBase
    {
        /// <summary>
        /// If set, there are one or more vault items available to be imported as managed sites 
        /// </summary>
        public ObservableCollection<ManagedCertificate> ImportedManagedCertificates { get; set; }

        /// <summary>
        /// If true, import from vault/iis scan will merge multi domain sites into one managed site 
        /// </summary>
        public bool IsImportSANMergeMode { get; set; }

        /// <summary>
        /// If true, one or more items uses a deprecated or unsupported challenge type
        /// </summary>
        public bool HasDeprecatedChallengeTypes { get; set; }

        private ManagedCertificate _selectedItem;

        /// <summary>
        /// Model for currently selected managed certificate details
        /// </summary>
        public ManagedCertificate SelectedItem
        {
            get => _selectedItem;
            set
            {
                if (value?.Id != null && !ManagedCertificates.Contains(value))
                {
                    value = ManagedCertificates.FirstOrDefault(s => s.Id == value.Id);
                }

                if (!ReferenceEquals(_selectedItem, value))
                {
                    IsSelectedItemUpdatedElsewhere = false;
                }

                _selectedItem = value;
            }
        }

        /// <summary>
        /// True when the selected item was updated elsewhere (a renewal, a change made in another session or the
        /// management hub etc) while it had unsaved changes. The changes are kept, discarding them loads the latest version.
        /// </summary>
        public bool IsSelectedItemUpdatedElsewhere { get; set; }

        /// <summary>
        /// Id of the item currently being saved, whose own update reported by the service is not a change made elsewhere
        /// </summary>
        private string _saveInProgressItemId;

        private object _managedCertificatesLock = new object();
        private ObservableCollection<ManagedCertificate> _managedCertificates;

        /// <summary>
        /// Cached list of all the sites we currently manage 
        /// </summary>
        public ObservableCollection<ManagedCertificate> ManagedCertificates
        {
            get
            {
                lock (_managedCertificatesLock)
                {
                    return _managedCertificates;
                }
            }

            set
            {
                _managedCertificates = value;

                System.Windows.Data.BindingOperations.EnableCollectionSynchronization(_managedCertificates, _managedCertificatesLock);
            }
        }

        public long TotalManagedCertificates { get; set; }

        /// <summary>
        /// Cached count of the number of managed certificate (not counting external certificate managers)
        /// </summary>
        [DependsOn(nameof(ManagedCertificates))]
        public int NumManagedCerts
        {
            get { return ManagedCertificates?.Where(c => string.IsNullOrEmpty(c.SourceId)).Count() ?? 0; }
        }

        int _filterPageIndex = 0;
        int _filterPageSize = 25;

        public string FilterKeyword { get; set; } = string.Empty;

        public string FilterHealth { get; set; } = string.Empty;
        /// <summary>
        /// If true, more managed certificates are currently being loaded
        /// </summary>
        public bool IsLoadingMore { get; set; }

        /// <summary>
        /// Refresh the cached list of managed certs via the connected service
        /// </summary>
        /// <returns></returns>
        public virtual async Task RefreshManagedCertificates()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            // Reset page index at the start of refresh to ensure we load from page 0
            _filterPageIndex = 0;

            var filter = new ManagedCertificateFilter();

            // include external managed certs if enabled
            filter.IncludeExternal = IsFeatureEnabled(FeatureFlags.EXTERNAL_CERT_MANAGERS) && Preferences.EnableExternalCertManagers;
            filter.PageSize = _filterPageSize;
            filter.PageIndex = _filterPageIndex;

            filter.Keyword = string.IsNullOrWhiteSpace(FilterKeyword) ? null : FilterKeyword;
            filter.Health = string.IsNullOrWhiteSpace(FilterHealth) ? null : FilterHealth;

            var result = await client.GetManagedCertificateSearchResult(filter);

            // the item being edited stays in the list in place of its refreshed copy while it has unsaved changes
            ManagedCertificates = new ObservableCollection<ManagedCertificate>(result.Results.Select(r => CertificateEditorService.KeepUnsavedChanges(r, SelectedItem)));
            TotalManagedCertificates = result.TotalResults;

            // show the refreshed copy of the selected item. A selected item missing from these results (filtered out, or on
            // another page) stays selected, a refresh does not change which item is being edited
            var refreshedSelectedItem = SelectedItem?.Id != null ? ManagedCertificates.FirstOrDefault(i => i.Id == SelectedItem.Id) : null;
            if (refreshedSelectedItem != null)
            {
                SelectedItem = refreshedSelectedItem;
            }
        }

        /// <summary>
        /// Load the next page of managed certificates and append to the current list
        /// </summary>
        /// <returns></returns>
        public async Task LoadNextManagedCertificatesPage()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return;
            }

            // Check if there are more results to load
            if (ManagedCertificates == null || ManagedCertificates.Count >= TotalManagedCertificates)
            {
                return;
            }

            _filterPageIndex++;

            var filter = new ManagedCertificateFilter();
            filter.IncludeExternal = IsFeatureEnabled(FeatureFlags.EXTERNAL_CERT_MANAGERS) && Preferences.EnableExternalCertManagers;
            filter.PageSize = _filterPageSize;
            filter.PageIndex = _filterPageIndex;
            filter.Keyword = string.IsNullOrWhiteSpace(FilterKeyword) ? null : FilterKeyword;
            filter.Health = string.IsNullOrWhiteSpace(FilterHealth) ? null : FilterHealth;

            var result = await client.GetManagedCertificateSearchResult(filter);

            if (result?.Results != null && result.Results.Any())
            {
                await _managedCertCacheSemaphore.WaitAsync();
                try
                {
                    // Append new results to existing collection
                    foreach (var cert in result.Results)
                    {
                        if (!ManagedCertificates.Any(c => c.Id == cert.Id))
                        {
                            ManagedCertificates.Add(cert);
                        }
                    }
                }
                finally
                {
                    _managedCertCacheSemaphore.Release();
                }
            }
        }

        public async Task<StatusSummary> GetManagedCertificateSummary()
        {
            if (!TryGetAvailableCertifyClient(out var client))
            {
                return null;
            }

            var filter = new ManagedCertificateFilter();

            return await client.GetManagedCertificateSummary(filter);
        }

        public async Task ManagedCertificatesNextPage()
        {
            if (ManagedCertificates.Count() >= _filterPageSize)
            {
                _filterPageIndex++;
                await RefreshManagedCertificates();
                RaisePropertyChangedEvent(nameof(ResultPageDescription));
            }
        }

        public async Task ManagedCertificatesPrevPage()
        {
            if (_filterPageIndex > 0)
            {
                _filterPageIndex--;
                await RefreshManagedCertificates();
                RaisePropertyChangedEvent(nameof(ResultPageDescription));
            }
        }

        /// <summary>
        /// Formatted description of the current page index in the result set
        /// </summary>
        public string ResultPageDescription
        {
            get { return $"Page {_filterPageIndex + 1} of {Math.Ceiling((decimal)TotalManagedCertificates / _filterPageSize)}"; }
        }

        /// <summary>
        /// True if there are more managed certificates than the current result set batch size
        /// </summary>
        public bool HasPagesOfResults => TotalManagedCertificates > _filterPageSize;

        /// <summary>
        /// Add/Update a managed certificate via service
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        public async Task<ManagedCertificate> AddOrUpdateManagedCertificate(ManagedCertificate item)
        {
            // get existing

            ManagedCertificate existing = null;

            if (!string.IsNullOrWhiteSpace(item?.Id))
            {
                existing = await _certifyClient.GetManagedCertificate(item.Id);
            }

            if (existing != null && existing.CertificateAuthorityId != item.CertificateAuthorityId)
            {
                // invalidate current order uri if CA has changed
                item.CurrentOrderUri = null;
            }

            ManagedCertificate cachedManagedCertificate;

            // the service reports the saved item as updated, which can arrive before the save completes
            _saveInProgressItemId = item.Id;
            try
            {
                // the item is sent as it is now, so an edit made while the save is in progress marks it as changed again
                item.ResetIsChanged(false);

                ManagedCertificate updatedManagedCertificate;

                try
                {
                    updatedManagedCertificate = await _certifyClient.UpdateManagedCertificate(item);
                }
                catch
                {
                    // nothing was saved, so the changes are still unsaved
                    item.ResetIsChanged(true);
                    throw;
                }

                updatedManagedCertificate.IsChanged = false;

                // add/update site in our local cache, replacing the changes which have now been saved. Edits made since the
                // save was sent are kept, and saved next time.
                var isEditedDuringSave = item.IsChanged && item.Id != null && item.Id == updatedManagedCertificate.Id;

                cachedManagedCertificate = await UpdatedCachedManagedCertificate(updatedManagedCertificate, discardUnsavedChanges: !isEditedDuringSave);
            }
            finally
            {
                _saveInProgressItemId = null;
            }

            RaisePropertyChangedEvent(nameof(ManagedCertificates));
            return cachedManagedCertificate;
        }

        /// <summary>
        /// Delete given managed cert via service
        /// </summary>
        /// <param name="selectedItem"></param>
        /// <returns></returns>
        public static bool IsDeleteBlockedForManagedCertificate(ManagedCertificate managedCertificate)
        {
            return managedCertificate != null && !string.IsNullOrWhiteSpace(managedCertificate.SourceId);
        }

        public async Task<bool> DeleteManagedCertificate(ManagedCertificate selectedItem)
        {
            // the selected item stays selected when a refreshed or filtered list no longer includes it, so it may not be in the list
            var existing = ManagedCertificates.FirstOrDefault(s => s.Id == selectedItem.Id) ?? selectedItem;
            if (existing != null)
            {
                if (IsDeleteBlockedForManagedCertificate(existing))
                {
                    MessageBox.Show("This item is externally managed and cannot be deleted by this app.");

                    return false;
                }

                if (MessageBox.Show(SR.ManagedCertificateSettings_ConfirmDelete, SR.ConfirmDelete, MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                {
                    existing.Deleted = true;

                    // a new item which has not been saved yet only exists in this app, there is nothing for the service to delete
                    if (selectedItem.Id == null)
                    {
                        return true;
                    }

                    var deletedOK = await _certifyClient.DeleteManagedCertificate(selectedItem.Id);
                    if (deletedOK)
                    {
                        await RemoveCachedManagedCertificate(selectedItem.Id);
                    }

                    return deletedOK;
                }
            }

            return false;
        }

        /// <summary>
        /// Begin Certificate order process for the given managed certificate
        /// </summary>
        /// <param name="managedItemId"></param>
        /// <param name="resumePaused"></param>
        /// <returns></returns>
        public async Task<CertificateRequestResult> BeginCertificateRequest(string managedItemId, bool resumePaused = true)
        {
            //begin request process
            var managedCertificate = ManagedCertificates.FirstOrDefault(s => s.Id == managedItemId);

            if (managedCertificate != null)
            {
                MainUITabIndex = (int)PrimaryUITabs.CurrentProgress;

                ClearRequestProgressResults();

                TrackProgress(managedCertificate);

                // start request (interactive)
                return await _certifyClient.BeginCertificateRequest(managedCertificate.Id, resumePaused, true);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// If true, one or more requests are currently in progress
        /// </summary>
        [DependsOn(nameof(ProgressResults))]
        public bool HasRequestsInProgress => (ProgressResults != null && ProgressResults.Any());

        /// <summary>
        /// Cached list of current request operations in progress
        /// </summary>
        public ObservableCollection<RequestProgressState> ProgressResults { get; set; }

        /// <summary>
        /// Begin tracking progress info for a given managed certificate
        /// </summary>
        /// <param name="managedCertificate"></param>
        public void TrackProgress(ManagedCertificate managedCertificate)
        {
            //add request to observable list of progress state
            var progressState = new RequestProgressState(RequestState.Running, "Starting..", managedCertificate);

            //begin monitoring progress
            UpdateRequestTrackingProgress(progressState);
        }

        /// <summary>
        /// Action performed when a managed certificate update is received from the service
        /// </summary>
        /// <param name="obj"></param>
        private async void CertifyClient_OnManagedCertificateUpdated(ManagedCertificate obj) => await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            // a managed site has been updated, update it in our view
            await UpdatedCachedManagedCertificate(obj);
        });

        /// <summary>
        /// Action performed when the service reports a managed certificate deleted, by this app or elsewhere such as the management hub
        /// </summary>
        /// <param name="managedCertificateId"></param>
        private async void CertifyClient_OnManagedCertificateDeleted(string managedCertificateId) => await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            await RemoveCachedManagedCertificate(managedCertificateId);
        });

        /// <summary>
        /// Remove a deleted managed certificate from the list, and from the editor if it is selected. Does nothing if it has
        /// already been removed.
        /// </summary>
        /// <param name="managedCertificateId"></param>
        private async Task RemoveCachedManagedCertificate(string managedCertificateId)
        {
            await _managedCertCacheSemaphore.WaitAsync();

            try
            {
                // the selected item stays selected when a refreshed or filtered list no longer includes it, so it may not be in the list
                var existing = ManagedCertificates.FirstOrDefault(s => s.Id == managedCertificateId)
                    ?? (SelectedItem?.Id == managedCertificateId ? SelectedItem : null);

                if (existing == null)
                {
                    return;
                }

                existing.Deleted = true;

                ManagedCertificates.Remove(existing);
                RaisePropertyChangedEvent(nameof(ManagedCertificates));

                // removing a selected item from the list selects its neighbour, one which was not in the list has no neighbour
                if (SelectedItem == existing)
                {
                    SelectedItem = null;
                }
            }
            finally
            {
                _managedCertCacheSemaphore.Release();
            }
        }

        private static SemaphoreSlim _managedCertCacheSemaphore = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Update the memory cached version of a given managed certificate, replacing the current SelectedItem if it matches.
        /// If the SelectedItem has unsaved changes it is kept instead, and flagged as updated elsewhere.
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <param name="reload"></param>
        /// <param name="discardUnsavedChanges">replace the SelectedItem even if it has unsaved changes, as they have been saved or discarded</param>
        /// <returns>the item now cached</returns>
        public async Task<ManagedCertificate> UpdatedCachedManagedCertificate(ManagedCertificate managedCertificate, bool reload = false, bool discardUnsavedChanges = false)
        {
            await _managedCertCacheSemaphore.WaitAsync();

            try
            {
                var newItem = managedCertificate;

                // optional reload managed site details (for refresh)
                if (reload)
                {
                    newItem = await _certifyClient.GetManagedCertificate(managedCertificate.Id);
                }

                if (newItem == null)
                {
                    return null;
                }

                newItem.IsChanged = false;

                // the service reports an item being saved as updated, which is the save itself. The copy being edited is kept
                // until the save completes, as it may be edited meanwhile
                var isBeingSaved = !discardUnsavedChanges && newItem.Id == _saveInProgressItemId && SelectedItem?.Id == newItem.Id;

                var cachedItem = discardUnsavedChanges ? newItem
                    : isBeingSaved ? SelectedItem
                    : CertificateEditorService.KeepUnsavedChanges(newItem, SelectedItem);

                if (cachedItem != newItem && !isBeingSaved)
                {
                    IsSelectedItemUpdatedElsewhere = true;
                }

                // update our cached copy of the managed site details
                var existing = ManagedCertificates.FirstOrDefault(i => i.Id == newItem.Id);
                if (existing == null)
                {
                    ManagedCertificates.Add(cachedItem);
                }
                else if (existing != cachedItem)
                {
                    ManagedCertificates[ManagedCertificates.IndexOf(existing)] = cachedItem;
                }

                // refresh SelectedItem value if it matches our updated item
                if (SelectedItem != null && SelectedItem.Id == cachedItem.Id)
                {
                    SelectedItem = cachedItem;
                }

                RaisePropertyChangedEvent(nameof(ManagedCertificates));

                return cachedItem;
            }
            finally
            {
                _managedCertCacheSemaphore.Release();
            }
        }

        /// <summary>
        /// Perform batch renewal of all matching certificates for given renewal settings
        /// </summary>
        /// <param name="settings"></param>
        public async void RenewAll(RenewalSettings settings)
        {
            if (_certifyClient == null)
            {
                return;
            }

            try
            {
                ClearRequestProgressResults();

                settings.AwaitResults = false;

                _ = await _certifyClient.BeginAutoRenewal(settings);
            }
            catch (TaskCanceledException exp)
            {
                // very long running renewal may timeout on task await
                Log?.Warning("Auto Renewal UI task cancelled (timeout) " + exp.ToString());
            }
        }

        /// <summary>
        /// Process progress state message from service
        /// </summary>
        /// <param name="state"></param>
        private void UpdateRequestTrackingProgress(RequestProgressState state)
        {
            System.Windows.Application.Current.Dispatcher.Invoke(delegate
            {
                var existing = ProgressResults.FirstOrDefault(p => p.ManagedCertificate.Id == state.ManagedCertificate.Id);

                if (existing != null)
                {
                    //replace state of progress request
                    var index = ProgressResults.IndexOf(existing);
                    ProgressResults[index] = state;
                }
                else
                {
                    ProgressResults.Add(state);
                }

                RaisePropertyChangedEvent(nameof(HasRequestsInProgress));
                RaisePropertyChangedEvent(nameof(ProgressResults));
            });
        }

        /// <summary>
        ///  Clear previous progress results
        /// </summary>
        public void ClearRequestProgressResults()
        {
            ProgressResults = new ObservableCollection<RequestProgressState>();
            RaisePropertyChangedEvent(nameof(HasRequestsInProgress));
            RaisePropertyChangedEvent(nameof(ProgressResults));
        }

        /// <summary>
        /// For a given managed certificate get preview of the actions to be performed on next renewal
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        public async Task<List<ActionStep>> GetPreviewActions(ManagedCertificate item) => await _certifyClient.PreviewActions(item);

        /// <summary>
        /// Perform set of challenge response tests for the given managed certificate
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        internal async Task<List<StatusMessage>> TestChallengeConfiguration(ManagedCertificate managedCertificate)
        {
            try
            {
                return await _certifyClient.TestChallengeConfiguration(managedCertificate);
            }
            catch (TaskCanceledException)
            {
                return new List<StatusMessage>
                {
                    new StatusMessage
                    {
                        IsOK = false, Message = "The test took too long to complete and has timed out. Please check and try again."
                    }
                };
            }
        }

        internal async Task<List<StatusMessage>> PerformChallengeCleanup(ManagedCertificate managedCertificate)
        {
            try
            {
                return await _certifyClient.PerformChallengeCleanup(managedCertificate);
            }
            catch (TaskCanceledException)
            {
                return new List<StatusMessage>
                {
                    new StatusMessage
                    {
                        IsOK = false, Message = "The operation took too long to complete and has timed out. Please check and try again."
                    }
                };
            }
        }

        internal async Task<ManagedCertificate> ResetManagedCertificateStatus(string id)
        {
            var result = await _certifyClient.ResetManagedCertificateStatus(id);
            if (result != null)
            {
                // refresh managed cert in UI
                var updatedManagedCertificate = await _certifyClient.GetManagedCertificate(id);
                updatedManagedCertificate.IsChanged = false;
                // add/update site in our local cache
                await UpdatedCachedManagedCertificate(updatedManagedCertificate);

                return updatedManagedCertificate;
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// Perform revoke for given managed certificate
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        internal async Task<StatusMessage> RevokeManageSiteCertificate(string id)
        {
            var result = await _certifyClient.RevokeManageSiteCertificate(id);

            if (result.IsOK)
            {
                // refresh managed cert in UI
                var updatedManagedCertificate = await _certifyClient.GetManagedCertificate(id);
                updatedManagedCertificate.IsChanged = false;

                // add/update site in our local cache
                await UpdatedCachedManagedCertificate(updatedManagedCertificate);
            }

            return result;
        }

        /// <summary>
        /// Re-deploy all managed certificates to any applicable bindings (re-store etc as applicable), optionally including Tasks
        /// </summary>
        /// <param name="isPreviewOnly"></param>
        /// <returns></returns>
        internal async Task<List<CertificateRequestResult>> RedeployManagedCertificates(bool isPreviewOnly, bool includeDeploymentTasks)
        {
            return await _certifyClient.RedeployManagedCertificates(isPreviewOnly, includeDeploymentTasks);
        }

        /// <summary>
        /// Re-apply the current certificate to any applicable bindings (re-store etc as applicable)
        /// </summary>
        /// <param name="managedItemId"></param>
        /// <param name="isPreviewOnly"></param>
        /// <returns></returns>
        internal async Task<CertificateRequestResult> ReapplyCertificateBindings(string managedItemId, bool isPreviewOnly, bool includeDeploymentTasks)
        {
            return await _certifyClient.ReapplyCertificateBindings(managedItemId, isPreviewOnly, includeDeploymentTasks);
        }

        /// <summary>
        /// Perform a single deployment task for the given managed certificate
        /// </summary>
        /// <param name="managedCertificateId"></param>
        /// <param name="taskId"></param>
        /// <param name="isPreviewOnly"></param>
        /// <param name="forceTaskExecute"></param>
        /// <returns></returns>
        public async Task<List<ActionStep>> PerformDeployment(string managedCertificateId, string taskId, bool isPreviewOnly, bool forceTaskExecute) => await _certifyClient.PerformDeployment(managedCertificateId, taskId, isPreviewOnly, forceTaskExecute);

        /// <summary>
        /// Get log file per-line for given managed certificate
        /// </summary>
        /// <param name="id"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        public async Task<LogItem[]> GetItemLog(string id, int limit)
        {
            var result = await _certifyClient.GetItemLog(id, limit);
            return result;
        }

        private ICommand _renewAllCommand;

        /// <summary>
        /// UI command for Renew All button
        /// </summary>
        public ICommand RenewAllCommand => _renewAllCommand ??= new RelayCommand<RenewalSettings>(RenewAll);
    }
}
