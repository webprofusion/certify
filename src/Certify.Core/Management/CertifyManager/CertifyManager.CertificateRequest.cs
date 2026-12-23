using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Certify.Core.Management;
using Certify.Locales;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Models.Shared;

namespace Certify.Management
{
    public partial class CertifyManager
    {
        /// <summary>
        /// Internet identifier name ASCII > Unicode mapping provider
        /// </summary>
        private IdnMapping _idnMapping = new IdnMapping();

        private int _renewAllInProgress = 0;

        /// <summary>
        /// True while a Renew All batch is running. Scheduled passes can overlap, so the flag is only ever taken with
        /// <see cref="Interlocked.CompareExchange(ref int, int, int)"/> in <see cref="PerformRenewAll"/> - a plain
        /// check then set allows two passes to both start a batch
        /// </summary>
        private bool _isRenewAllInProgress => Volatile.Read(ref _renewAllInProgress) != 0;
        private ConcurrentDictionary<string, DateTimeOffset?> _renewalsInProgress = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset?>();

        /// <summary>
        /// Take the item's place in <see cref="_renewalsInProgress"/> for a request which is about to start, so no other
        /// request runs against the item meanwhile. Returns false if a request for the item is already in progress, in
        /// which case the caller skips the item. A place held for longer than <see cref="_maxRequestInProgressAge"/> is
        /// treated as a stuck request and given up, so a request which never finished cannot block the item for good.
        /// The caller removes the place once its request completes
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        private bool TryBeginRequest(ManagedCertificate managedCertificate)
        {
            if (_renewalsInProgress.TryGetValue(managedCertificate.Id, out var existingRequest) && existingRequest.HasValue)
            {
                var elapsed = DateTimeOffset.Now - existingRequest.Value;

                if (elapsed <= _maxRequestInProgressAge)
                {
                    return false;
                }

                // if we have a stuck request, let the user start it again
                _serviceLog?.Warning("A certificate request for {Name} [{Id}] has been in progress for {elapsed} and is being treated as stuck, so a new request can start.", managedCertificate.Name, managedCertificate.Id, elapsed);

                _renewalsInProgress.TryRemove(managedCertificate.Id, out _);
            }

            // taken atomically, because two callers can both pass the check above before either records its request
            return _renewalsInProgress.TryAdd(managedCertificate.Id, DateTimeOffset.Now);
        }

        /// <summary>
        /// Why a save of the item made by a user (through the hub or locally) is refused while a certificate request for it
        /// is in progress
        /// </summary>
        public const string RequestInProgressSaveRefusal = "A certificate request is in progress for this managed certificate, so the changes were not saved. Save them again once the request has finished.";

        /// <summary>
        /// True while a certificate request for the item is in progress. The request stores the copy of the item it started
        /// with when it finishes, so a change saved meanwhile would be overwritten. A request treated as stuck by
        /// <see cref="TryBeginRequest"/> does not count.
        /// </summary>
        public bool IsCertificateRequestInProgress(string managedCertificateId)
        {
            return !string.IsNullOrEmpty(managedCertificateId)
                && _renewalsInProgress.TryGetValue(managedCertificateId, out var started)
                && started.HasValue
                && DateTimeOffset.Now - started.Value <= _maxRequestInProgressAge;
        }

        /// <summary>
        /// How long a renewal batch is waited for before it is abandoned. Abandoning the batch only stops waiting for
        /// it: the requests it started are not interrupted and run to completion, recording their outcome as usual
        /// </summary>
        private static readonly TimeSpan _renewalBatchTimeout = TimeSpan.FromHours(3);

        /// <summary>
        /// How long a request may be in progress before a new request for the same item treats it as stuck and starts
        /// anyway. This has to sit above any realistic request duration - several dns-01 identifiers each waiting for
        /// propagation, followed by slow deployment tasks, take far longer than a few minutes - because starting a
        /// second request for an item which is still working means two concurrent certificate orders for it.
        /// It also has to sit well above <see cref="_renewalBatchTimeout"/>: a request started early in a batch which
        /// is abandoned is still running when the next batch starts, and were the two limits the same the next batch
        /// would treat it as stuck and order again while it was still working
        /// </summary>
        private static readonly TimeSpan _maxRequestInProgressAge = _renewalBatchTimeout + _renewalBatchTimeout;

        private static async Task<T> TaskWithTimeoutAndException<T>(Task<T> task, TimeSpan timeout)
        {
            using (var timeoutCancellation = new CancellationTokenSource())
            {
                var timeoutTask = Task.Delay(timeout, timeoutCancellation.Token);
                var completedTask = await Task.WhenAny(task, timeoutTask);

                if (completedTask == timeoutTask)
                {
                    throw new TimeoutException();
                }

                timeoutCancellation.Cancel();
                return await task;
            }
        }

        private async Task LogTimedOutRenewals(string context)
        {
            var timedOutRenewals = _renewalsInProgress.ToArray();

            if (!timedOutRenewals.Any())
            {
                _serviceLog?.Warning("{context}: Renewal batch timeout occurred but no in-progress managed certificates were tracked.", context);
                return;
            }

            foreach (var timedOutRenewal in timedOutRenewals)
            {
                var managedCertificateId = timedOutRenewal.Key;
                var startedAt = timedOutRenewal.Value;
                var elapsed = startedAt.HasValue ? DateTimeOffset.UtcNow - startedAt.Value : (TimeSpan?)null;
                var elapsedDescription = elapsed.HasValue
                    ? $"{Math.Max(0, (int)elapsed.Value.TotalMinutes)}m {Math.Max(0, elapsed.Value.Seconds)}s"
                    : "unknown duration";

                var managedCertificate = await _itemManager.GetById(managedCertificateId);
                var managedCertificateName = managedCertificate?.Name ?? "(unknown managed certificate)";

                _serviceLog?.Error("{context}: Renewal timed out for managed certificate '{name}' [{id}] after approximately {elapsed}.", context, managedCertificateName, managedCertificateId, elapsedDescription);
                LogMessage(managedCertificateId, $"[Progress] Renewal timed out after approximately {elapsedDescription}. Batch exceeded the allowed time.", LogItemType.GeneralError);
            }
        }

        /// <summary>
        /// When called, look for periodic maintenance tasks we can perform such as renewal
        /// </summary>
        /// <returns>  </returns>
        public async Task<bool> PerformRenewalTasks(CancellationToken cancellationToken)
        {
            // results cannot be recorded without the data store, and a renewal whose outcome is not stored is repeated
            // on the next pass. The subscription and deployment retry passes already stand down for the same reason
            if (IsInDegradedMode)
            {
                _serviceLog?.Warning("Skipping renewal tasks - service is in degraded mode due to data store issues.");
                return false;
            }

            var renewalPerformedOK = false;

            // perform next renewal batch (if any)
            using (var renewalCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                try
                {
                    SettingsManager.LoadAppSettings();

                    await PerformRenewAll(new RenewalSettings { }, RequestTrigger.Schedule, renewalCancellationSource.Token);

                    renewalPerformedOK = true;
                }
                catch (TimeoutException)
                {
                    renewalCancellationSource.Cancel();

                    await LogTimedOutRenewals("PerformRenewalTasks");
                    _serviceLog?.Error("PerformRenewalTasks: Timeout while performing renewal tasks. Batch exceeded the allowed time.");
                    renewalPerformedOK = false;
                }
                catch (Exception exp)
                {
                    renewalCancellationSource.Cancel();

                    _tc?.TrackException(exp);
                    _serviceLog?.Error(exp, "PerformRenewalTasks: Error performing periodic renewal tasks: {exp}", exp);
                    renewalPerformedOK = false;
                }
            }

            // send queued status reports (if any)
            using (var statusReportingCancellationSource = new CancellationTokenSource())
            {
                try
                {
                    // flush status report queue
                    await SendQueuedStatusReports();
                }
                catch (TimeoutException)
                {
                    statusReportingCancellationSource.Cancel();

                    _serviceLog?.Error("PerformRenewalTasks: Timeout sending queued status reports. Batch exceeded the allowed time.");
                    return false;
                }
                catch (Exception exp)
                {
                    statusReportingCancellationSource.Cancel();

                    _tc?.TrackException(exp);
                    _serviceLog?.Error(exp, "PerformRenewalTasks: Error sending queued status reports: {exp}", exp);
                    return false;
                }
            }

            return renewalPerformedOK;
        }

        /// <summary>
        /// Perform Renew All: identify all items to renew then initiate renewal process
        /// </summary>
        /// <param name="autoRenewalOnly">  </param>
        /// <param name="progressTrackers">  </param>
        /// <returns>  </returns>
        public Task<List<CertificateRequestResult>> PerformRenewAll(RenewalSettings settings, CancellationToken cancellationToken)
        {
            // a renewal pass asked for (rather than the scheduled pass), or a request for specific items
            var trigger = settings?.TargetManagedCertificates?.Any() == true ? RequestTrigger.User : RequestTrigger.RenewAll;

            return PerformRenewAll(settings, trigger, cancellationToken);
        }

        private async Task<List<CertificateRequestResult>> PerformRenewAll(RenewalSettings settings, RequestTrigger trigger, CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _renewAllInProgress, 1, 0) != 0)
            {
                _serviceLog?.Information("Renew All operation is already is progress, skipping..");
                return [];
            }

            // groups the runs of this pass, and reports its totals when it finishes
            var renewalPass = settings?.IsPreviewMode == true ? null : BeginRenewalPass(trigger);

            try
            {
                _serviceLog?.Verbose($"Performing Renew All for all applicable managed certificates.");

                var prefs = GetRenewalPrefs();
                prefs.SuppressSkippedItems = true;

                using (var renewalCancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    try
                    {
                        var renewalTask = RenewalManager.PerformRenewAll(
                                                _serviceLog,
                                                _itemManager,
                                                settings,
                                                prefs,
                                                ReportProgress, IsManagedCertificateRunning,
                                                (ManagedCertificate item, IProgress<RequestProgressState> progress, bool isPreview, string reason, bool redeployOnly) =>
                                                {
                                                    return PerformCertificateRequest(null, item, progress, isPreview: isPreview, reason: reason, redeployOnly: redeployOnly);
                                                },
                                                renewalCancellationSource.Token,
                                                reportDeferred: settings.IsPreviewMode ? null : ReportRenewalDeferred);

                        return await TaskWithTimeoutAndException(renewalTask, _renewalBatchTimeout);
                    }
                    catch (TimeoutException)
                    {
                        renewalCancellationSource.Cancel();

                        await LogTimedOutRenewals("PerformRenewAll");
                        _serviceLog?.Error("PerformRenewAll: Timeout while performing renewal tasks. Batch exceeded the allowed time.");

                        return [];
                    }
                    catch (Exception exp)
                    {
                        renewalCancellationSource.Cancel();

                        _tc?.TrackException(exp);

                        _serviceLog?.Error(exp, "PerformRenewalTasks: Error performing periodic renewal tasks: {exp}", exp);

                        return [];
                    }
                }
            }
            finally
            {
                EndRenewalPass(renewalPass);

                Interlocked.Exchange(ref _renewAllInProgress, 0);
            }
        }

        /// <summary>
        /// Test dummy method for async UI testing etc
        /// </summary>
        /// <param name="vaultManager">  </param>
        /// <param name="managedCertificate">  </param>
        /// <param name="progress">  </param>
        /// <returns>  </returns>
        public async Task<CertificateRequestResult> PerformDummyCertificateRequest(ManagedCertificate managedCertificate, IProgress<RequestProgressState> progress = null)
        {
#pragma warning disable IDE0022 // Use expression body for methods
            return await Task.Run(async () =>
            {
                for (var i = 0; i < 6; i++)
                {
                    ReportProgress(progress, new RequestProgressState(RequestState.Running, "Step " + i, managedCertificate));
                    var time = new Random().Next(2000);
                    await Task.Delay(time);
                }

                await Task.Delay(500);

                ReportProgress(progress, new RequestProgressState(RequestState.Success, CoreSR.Finish, managedCertificate));

                return new CertificateRequestResult(managedCertificate, true, "OK");
            });
#pragma warning restore IDE0022 // Use expression body for methods
        }

        /// <summary>
        /// Initiate or resume the certificate request workflow for a given managed certificate
        /// </summary>
        /// <param name="log">  </param>
        /// <param name="managedCertificate">  </param>
        /// <param name="progress">  </param>
        /// <param name="resumePaused">  </param>
        /// <param name="skipRequest">if true, the certificate order itself is not attempted  </param>
        /// <param name="failOnSkip">  </param>
        /// <param name="skipTasks">if true, pre-request and post-request deployment tasks are not performed  </param>
        /// <param name="isInteractive">true when the request was explicitly started by a user rather than by scheduled renewal  </param>
        /// <param name="reason">  </param>
        /// <param name="redeployOnly">
        /// if true, the certificate the item already holds is deployed again and its deployment tasks run, without
        /// requesting a new certificate. Used for an item whose certificate was obtained but not fully deployed
        /// </param>
        /// <param name="isPreview">
        /// if true, the request is only previewed: no certificate is ordered, deployment is previewed rather than
        /// performed, deployment tasks are not run, and nothing about the item is stored or changed
        /// </param>
        /// <returns>  </returns>
        public async Task<CertificateRequestResult> PerformCertificateRequest(
                ILog log, ManagedCertificate managedCertificate,
                IProgress<RequestProgressState> progress = null,
                bool resumePaused = false,
                bool skipRequest = false,
                bool failOnSkip = false,
                bool skipTasks = false,
                bool isInteractive = false,
                string reason = null,
                bool redeployOnly = false,
                bool isPreview = false
            )
        {

            // the outcome of a request cannot be recorded while the data store is unavailable, and a request whose
            // outcome is not recorded is repeated on the next pass - for a certificate order, against the CA's duplicate
            // certificate limits. The scheduled passes already stand down in degraded mode, but degraded mode is entered
            // from a failed status write part way through a batch, so the requests still to come in that batch (and any
            // request started by a user or the hub in the meantime) have to stop here
            if (IsInDegradedMode)
            {
                var degradedMessage = "Certificate request skipped: the data store is unavailable, so the outcome of a request could not be recorded. The request will be attempted again once the data store is available.";

                _serviceLog?.Warning("Skipping certificate request for {Name} [{Id}] - service is in degraded mode due to data store issues.", managedCertificate.Name, managedCertificate.Id);

                ReportProgress(progress, new RequestProgressState(RequestState.Warning, degradedMessage, managedCertificate) { IsFinal = true });

                _runTracker.DiscardQueued(managedCertificate.Id);

                return new CertificateRequestResult { Abort = true, IsSuccess = false, ManagedItem = managedCertificate, Message = degradedMessage };
            }

            // check if we have an existing request in progress, if so skip for now
            if (!TryBeginRequest(managedCertificate))
            {
                _runTracker.DiscardQueued(managedCertificate.Id);

                return new CertificateRequestResult { Abort = true, IsSuccess = false, ManagedItem = managedCertificate, Message = "Certificate request already in progress." };
            }

            if (isPreview)
            {
                // a preview reports what a request would do without doing it: no certificate is ordered, deployment
                // is only previewed, deployment tasks are not run, and nothing about the item is stored. It works on
                // its own copy of the item, so the state built up while previewing is never seen by anything else
                // holding the item
                managedCertificate = managedCertificate.Clone();
                skipRequest = true;
                skipTasks = true;
            }

            // begin tracking this attempt as a request run (continuing the run a renewal pass queued, if any)
            var hadCertificateBefore = !string.IsNullOrEmpty(managedCertificate.CertificatePath);
            _runTracker.Begin(managedCertificate, isInteractive ? RequestTrigger.User : RequestTrigger.Unknown, reason, isPreview, redeployOnly);

            _serviceLog?.Information("{mode} Certificate Request: {Name} [{Id}]", isPreview ? "Previewing" : "Performing", managedCertificate.Name, managedCertificate.Id);

            // Perform pre-request checks and scripting hooks, invoke main request process, then
            // perform an post request scripting hooks
            if (log == null)
            {
                log = ManagedCertificateLog.GetLogger(managedCertificate.Id, _loggingLevelSwitch);
            }

            log.Information("---- Beginning Request [{Name}] ----", managedCertificate.Name);

            if (reason != null)
            {
                log.Information("Renewal Reason: {reason}", reason);
            }

            // start with a failure result, set to success when succeeding
            var requestResult = new CertificateRequestResult(managedCertificate);

            // routing is decided by what the item is, not by how completely it is configured - an unconfigured
            // subscription must be skipped, never fall through to ordering its own certificate.
            // Deploying the certificate already held is the same for every kind of item, so a redeploy is routed as a
            // standard request and resolves its final status the same way
            var isSubscriptionRequest = managedCertificate.IsSubscription && !redeployOnly;

            managedCertificate.RenewalFailureMessage = ""; // clear any previous renewal error or instructions
            var currentFailureCount = managedCertificate.RenewalFailureCount; // preserve current failure count if we encounter a new failure later in the process
            ClearPrimaryAndBindingRequestStatus(managedCertificate);

            try
            {
                // pre-request tasks prepare for the certificate request itself, so a redeploy does not run them
                if (!skipTasks && !redeployOnly && managedCertificate.PreRequestTasks?.Any() == true && managedCertificate.Health != ManagedCertificateHealth.AwaitingUser)
                {
                    // run pre-request tasks, currently if any of these fail the request will abort

                    log.Information($"Performing Pre-Request Tasks..");

                    EnterRequestStage(managedCertificate, RequestStage.PreRequestTasks);

                    var results = await PerformTaskList(log, isPreviewOnly: false, skipDeferredTasks: true, requestResult, managedCertificate.PreRequestTasks, forceTaskExecute: false, evaluateAgainstPrimaryRequestStatus: false,
                        reportTaskProgress: (msg, state) => ReportProgress(progress, new RequestProgressState(state, msg, managedCertificate), logThisEvent: false));

                    // log results
                    var preRequestTasks = new ActionStep
                    {
                        Category = "Pre-Request Tasks",
                        Key = "PreRequestTasks",
                        Substeps = new List<ActionStep>(),
                        HasError = results.Any(r => r.HasError),
                        HasWarning = results.Any(r => r.HasWarning),
                    };

                    foreach (var r in results)
                    {
                        r.Category = "Pre-Request Tasks";
                        preRequestTasks.Substeps.Add(r);
                    }

                    requestResult.Actions.Add(preRequestTasks);

                    if (results.Any(r => r.HasError))
                    {
                        requestResult.Abort = true;

                        var msg = $"Request was aborted due to failed Pre-Request Task.";

                        requestResult.Message = msg;
                        SetPrimaryRequestStatus(managedCertificate, requestResult, RequestState.Error, msg);
                    }
                }

                if (redeployOnly)
                {
                    // the certificate already held was obtained but not fully deployed, so only its deployment is
                    // repeated: the certificate store and binding deployment here, then the deployment tasks once the
                    // outcome is known. The primary request is the one which obtained the certificate, so it is recorded
                    // as successful and the deployment tasks are evaluated against that
                    log.Information("Deploying the certificate already held. No new certificate is requested.");

                    EnterRequestStage(managedCertificate, RequestStage.Deployment);

                    SetPrimaryRequestStatus(managedCertificate, requestResult, RequestState.Success, "The certificate already held is being deployed again.");

                    var deployResult = await DeployCertificate(managedCertificate, progress, isPreviewOnly: skipRequest, includeDeploymentTasks: false);

                    if (!deployResult.IsSuccess)
                    {
                        // a deployment which could not start (e.g. the certificate file is missing) records nothing
                        // itself, and the failure has to be recorded for the final status to reflect it. A preview
                        // records it too, against its own copy of the item, so a preview which would fail says so
                        SetBindingDeploymentStatus(managedCertificate, RequestState.Error, deployResult.Message);
                    }

                    requestResult.IsSuccess = deployResult.IsSuccess;
                    requestResult.Message = deployResult.Message;
                    requestResult.Actions.AddRange(deployResult.Actions);
                }
                else if (!isSubscriptionRequest && !requestResult.Abort)
                {
                    // the request is skipped if a pre-request task has asked for it to be aborted

                    if (!skipRequest && managedCertificate.SkipCertificateRequest != true)
                    {
                        if (resumePaused && managedCertificate.Health == ManagedCertificateHealth.AwaitingUser)
                        {
                            // resume a previously paused request
                            managedCertificate.LastRenewalStatus = RequestState.Running;
                            CertificateRequestResult result;

                            // If mixing manual dns with acme-dns, manual challenges need to be checked without re-challenging
                            if (managedCertificate.RequestConfig.Challenges?.Any(c => c.ChallengeProvider == "DNS01.Manual") == true)
                            {
                                // resume manual dns requests etc
                                result = await CompleteCertificateRequest(log, managedCertificate, progress, null);
                            }
                            else
                            {
                                // perform normal certificate challenge/response/renewal (acme-dns etc)
                                result = await PerformCoreCertificateRequest(log, managedCertificate, progress, requestResult, isInteractive, resumeExistingOrder: true);
                            }

                            // copy result from sub-request, preserve existing logged actions
                            requestResult.ApplyChanges(result);

                        }
                        else
                        {
                            if (managedCertificate.Health != ManagedCertificateHealth.AwaitingUser)
                            {
                                // perform normal certificate challenge/response/renewal
                                var result = await PerformCoreCertificateRequest(log, managedCertificate, progress, requestResult, isInteractive, resumeExistingOrder: false);
                                requestResult.ApplyChanges(result);
                            }
                            else
                            {
                                // request is waiting on user input but has been automatically initiated,
                                // therefore skip for now
                                requestResult.Abort = true;
                                log.Information("Certificate Request Skipped, Awaiting User Input: {Name}", managedCertificate.Name);
                            }
                        }
                    }
                    else
                    {
                        // caller asked to skip the actual certificate request (e.g. unit testing)

                        if (failOnSkip)
                        {
                            requestResult.Message = $"Certificate Request Skipped (on demand, marked as failed): {managedCertificate.Name}";
                            requestResult.IsSuccess = false;
                            SetPrimaryRequestStatus(managedCertificate, requestResult, RequestState.Error, requestResult.Message);
                        }
                        else if (isPreview)
                        {
                            // the request would be made, which is what the preview reports. It is not a failure, whatever
                            // the outcome of the last real request was
                            requestResult.Message = $"[Preview Mode] Certificate request would be performed: {managedCertificate.Name}";
                            requestResult.IsSuccess = true;
                            SetPrimaryRequestStatus(managedCertificate, requestResult, RequestState.Success, requestResult.Message);
                        }
                        else
                        {
                            requestResult.Message = $"Certificate Request Skipped (on demand): {managedCertificate.Name}";
                            requestResult.IsSuccess = managedCertificate.LastRenewalStatus == RequestState.Success;
                            SetPrimaryRequestStatus(managedCertificate, requestResult, requestResult.IsSuccess ? RequestState.Success : RequestState.Skipped, requestResult.Message);
                        }

                        ReportProgress(progress, new RequestProgressState(RequestState.Success, requestResult.Message, managedCertificate, isPreviewMode: isPreview));
                    }
                }

                if (isSubscriptionRequest)
                {
                    if (isPreview)
                    {
                        // a request against the source fetches and deploys whatever it supplies, none of which a preview
                        // does. The item is left exactly as it is, and no deployment tasks apply
                        requestResult.IsSubscriptionUpdateDeferred = true;
                        requestResult.IsSuccess = true;
                        requestResult.Message = $"[Preview Mode] External certificate subscription would be checked for an update, and any update deployed: {managedCertificate.Name}";

                        ReportProgress(progress, new RequestProgressState(RequestState.Success, requestResult.Message, managedCertificate, isPreviewMode: true));
                    }
                    else if (managedCertificate.IsActionableSubscription)
                    {
                        // interactive requests explicitly fetch the latest external certificate;
                        // non-interactive renewals and subscription passes follow the automatic due/pending checks.
                        requestResult = await PerformSubscriptionRequest(managedCertificate, progress, isInteractive ? SubscriptionRequestMode.Manual : SubscriptionRequestMode.Automatic);
                    }
                    else
                    {
                        log?.Information($"Certificate request is an external subscription [{managedCertificate.ExternalSource?.SourceType}] but is not currently enabled. Request skipped.");

                        // nothing was attempted for this request, so no deployment or deployment tasks apply
                        requestResult.IsSubscriptionUpdateDeferred = true;
                    }
                }
            }
            catch (Exception exp)
            {
                // overall exception thrown during process

                requestResult.IsSuccess = false;
                requestResult.Abort = true;

                try
                {
                    // attempt to log error

                    log?.Error(exp, $"Certificate request process failed: {exp}");

                    requestResult.Message = string.Format(Certify.Locales.CoreSR.CertifyManager_RequestFailed, managedCertificate.Name, exp.Message, exp);

                    log?.Error(requestResult.Message);

                    ReportProgress(progress, new RequestProgressState(RequestState.Error, requestResult.Message, managedCertificate, isPreviewMode: isPreview), logThisEvent: false);

                    if (!isPreview)
                    {
                        await UpdateManagedCertificateStatus(managedCertificate, RequestState.Error, requestResult.Message, currentFailureCount);
                    }
                }
                catch { }
            }
            finally
            {
                // an external subscription request reloads the managed certificate from the store and updates it with the
                // newly deployed certificate details, so the refreshed copy is used from here on. Using the stale instance
                // supplied by the caller would run deployment tasks against the previous certificate and would discard the
                // updated certificate details when the item is stored.
                if (isSubscriptionRequest && requestResult.ManagedItem != null)
                {
                    managedCertificate = requestResult.ManagedItem;
                }

                requestResult.ManagedItem = managedCertificate;

                // if request is not paused and there are any post-request tasks, evaluate each task trigger now
                var tasksRan = await PerformPostRequestTasksIfApplicable(log, managedCertificate, requestResult, skipTasks, currentFailureCount, isFinalRequestStage: isSubscriptionRequest, progress: progress);

                RequestRun completedRun;

                if (!isSubscriptionRequest)
                {
                    var finalState = ResolveOverallRenewalStatus(managedCertificate, requestResult, tasksRan);
                    requestResult.Message = ResolveOverallRenewalMessage(managedCertificate, requestResult, finalState, tasksRan);

                    requestResult.IsSuccess = finalState == RequestState.Success;

                    completedRun = _runTracker.Complete(managedCertificate.Id, finalState, requestResult.Message);

                    ReportProgress(progress, CreateFinalProgressState(finalState, requestResult.Message, managedCertificate, isPreview, completedRun), logThisEvent: false);

                    // nothing about a preview is stored: it did no work, so it has no outcome to record against the item
                    if (!isPreview)
                    {
                        await UpdateManagedCertificateStatus(managedCertificate, finalState, requestResult.Message, currentFailureCount);
                    }
                }
                else
                {
                    // the subscription request has already recorded and reported its outcome (and any deployment task
                    // failure since), this marks the run finished
                    var finalState = requestResult.IsSuccess
                        ? RequestState.Success
                        : managedCertificate.Health == ManagedCertificateHealth.AwaitingUser ? RequestState.Paused : RequestState.Error;

                    completedRun = _runTracker.Complete(managedCertificate.Id, finalState, requestResult.Message);

                    ReportProgress(progress, CreateFinalProgressState(finalState, requestResult.Message, managedCertificate, isPreview, completedRun), logThisEvent: false);
                }

                ReportRequestRunCompleted(completedRun, managedCertificate, requestResult, hadCertificateBefore);

                _renewalsInProgress.TryRemove(managedCertificate.Id, out _);
            }

            if (isInteractive)
            {
                await SendQueuedStatusReports();
            }

            return requestResult;
        }

        private static string FormatWaitDuration(TimeSpan wait)
        {
            if (wait.TotalSeconds < 120)
            {
                return $"{Math.Round(wait.TotalSeconds)} seconds";
            }

            var minutes = Math.Floor(wait.TotalMinutes);
            var seconds = wait.Seconds;

            return seconds > 0 ? $"{minutes} minutes {seconds} seconds" : $"{minutes} minutes";
        }

        /// <summary>
        /// Why the order cannot proceed when the CA did not offer the configured challenge type for an identifier still
        /// to be validated (e.g. dns-account-01 from a CA which does not support it), or null when every pending
        /// authorization has a challenge of its configured type. Checked before any challenge response is prepared.
        /// </summary>
        internal static string GetUnavailableChallengeTypeMessage(ManagedCertificate managedCertificate, IEnumerable<PendingAuthorization> authorizations)
        {
            var idnMapping = new IdnMapping();
            var problems = new List<string>();

            foreach (var identifier in managedCertificate.GetCertificateIdentifiers())
            {
                var authKey = identifier.IdentifierType == CertIdentifierType.Dns ? idnMapping.GetAscii(identifier.Value).ToLower() : identifier.Value;

                var authorization = authorizations.FirstOrDefault(a => a.Identifier?.Value == authKey && a.Identifier?.IdentifierType.ToLower() == identifier.IdentifierType.ToLower());

                // an authorization which is already valid needs no challenge
                if (authorization?.Identifier == null || authorization.IsValidated || authorization.Identifier.IsAuthorizationPending == false)
                {
                    continue;
                }

                var challengeType = managedCertificate.GetChallengeConfig(identifier).ChallengeType;

                if (authorization.Challenges?.Any(c => c.ChallengeType == challengeType) != true)
                {
                    var offered = authorization.Challenges?.Select(c => c.ChallengeType).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList() ?? [];

                    problems.Add($"The Certificate Authority did not offer a {challengeType} challenge for {identifier.Value}"
                        + (offered.Any() ? $" (challenge types available include {string.Join(", ", offered)})." : "."));
                }
            }

            if (!problems.Any())
            {
                return null;
            }

            return string.Join(" ", problems) + " Choose a challenge type this CA supports, or a CA which supports the configured challenge type.";
        }

        /// <summary>
        /// Describe what a person must do for each challenge awaiting them. The DNS record to create is given in full
        /// where it is known exactly; with a challenge delegation rule the record is somewhere else, which only the
        /// instructions describe.
        /// </summary>
        internal static List<RequestUserAction> GetRequiredUserActions(ManagedCertificate managedCertificate, IEnumerable<PendingAuthorization> authorizations)
        {
            var actions = new List<RequestUserAction>();

            foreach (var authorization in authorizations.Where(a => a.AttemptedChallenge?.IsAwaitingUser == true))
            {
                var challenge = authorization.AttemptedChallenge;

                var action = new RequestUserAction
                {
                    Identifier = authorization.Identifier?.Value,
                    Title = "Action required",
                    Instructions = challenge.ChallengeResultMsg
                };

                var hasDelegation = authorization.Identifier != null
                    && !string.IsNullOrEmpty(managedCertificate.GetChallengeConfig(authorization.Identifier)?.ChallengeDelegationRule);

                if (SupportedChallengeTypes.UsesDnsProvider(challenge.ChallengeType) && !hasDelegation && !string.IsNullOrEmpty(challenge.Key))
                {
                    action.Title = "Create DNS record";
                    action.RecordName = challenge.Key;
                    action.RecordType = "TXT";
                    action.RecordValue = challenge.Value;
                }

                actions.Add(action);
            }

            return actions;
        }

        /// <summary>
        /// The last progress message of a request run, carrying its outcome and completed stages
        /// </summary>
        private static RequestProgressState CreateFinalProgressState(RequestState finalState, string message, ManagedCertificate managedCertificate, bool isPreview, RequestRun completedRun)
        {
            var state = new RequestProgressState(finalState, message, managedCertificate, isPreviewMode: isPreview);

            RequestRunTracker.StampFinal(state, completedRun);

            state.IsFinal = true;

            return state;
        }

        /// <summary>
        /// Get (cached) list of expected challenges and responses, used for dynamic challenge response services
        /// </summary>
        /// <param name="challengeType"></param>
        /// <param name="key"></param>
        /// <returns></returns>
        public Task<List<SimpleAuthorizationChallengeItem>> GetCurrentChallengeResponses(string challengeType, string key = null)
        {
            var challengeResponses = _currentChallenges
                .Where(c => c.Value.ChallengeType == challengeType && (key == null || (key != null && c.Value.Key == key)))
                .Select(a => a.Value).ToList();

            return Task.FromResult(challengeResponses);
        }

        /// <summary>
        /// Begin or resume an certificate order request
        /// </summary>
        /// <param name="log"></param>
        /// <param name="managedCertificate"></param>
        /// <param name="progress"></param>
        /// <param name="result"></param>
        /// <param name="config"></param>
        /// <param name="isInteractive"></param>
        /// <returns></returns>
        private async Task<CertificateRequestResult> PerformCoreCertificateRequest(ILog log, ManagedCertificate managedCertificate, IProgress<RequestProgressState> progress, CertificateRequestResult result, bool isInteractive, bool resumeExistingOrder)
        {
            //primary identifier and each subject alternative name must now be registered as an identifier with ACME CA and validated
            log?.Information($"{Util.GetUserAgent()}");

            var caAccount = await GetAccountDetails(managedCertificate, allowFailover: CoreAppSettings.Current.EnableAutomaticCAFailover);
            var acmeClientProvider = await GetACMEProvider(managedCertificate, caAccount);

            if (caAccount == null || acmeClientProvider == null)
            {
                result.IsSuccess = false;
                result.Abort = true;
                result.Message = $"There is no matching ACME account for the currently selected Certificate Authority. Check you have added a {(managedCertificate.UseStagingMode ? "Staging" : "Production")} account for the CA under the app Settings.";

                return result;
            }

            if (!resumeExistingOrder)
            {
                managedCertificate.CurrentOrderUri = null;
            }

            log?.Information("Beginning certificate request process: {Name} using ACME provider {Provider}", managedCertificate.Name, acmeClientProvider.GetProviderName());

            _certificateAuthorities.TryGetValue(caAccount?.CertificateAuthorityId, out var certAuthority);

            if (caAccount.IsFailoverSelection)
            {
                log?.Warning("Due to previous renewal failures an alternative CA account has been selected for failover: {Title}", certAuthority?.Title);
            }
            else
            {
                log?.Information("The selected Certificate Authority is: {Title}", certAuthority?.Title);
            }

            if (managedCertificate.RequestConfig.PreferredExpiryDays > 0)
            {
                log?.Information("Requested certificate lifetime is {Days} days.", managedCertificate.RequestConfig.PreferredExpiryDays);

            }

            log?.Information("Requested identifiers to include on certificate: {Identifiers}", string.Join(";", managedCertificate.GetCertificateIdentifiers()));

            EnterRequestStage(managedCertificate, RequestStage.Order);

            ReportProgress(progress,
                new RequestProgressState(RequestState.Running, CoreSR.CertifyManager_RegisterDomainIdentity, managedCertificate, false), logThisEvent: false
            );

#pragma warning disable CS0618 // Type or member is obsolete
            var config = managedCertificate.RequestConfig;

            if (config.ChallengeType == null && (config.Challenges == null || !config.Challenges.Any()))
            {
                config.Challenges = new ObservableCollection<CertRequestChallengeConfig>(
                    new List<CertRequestChallengeConfig> {
                       new CertRequestChallengeConfig{
                           ChallengeType = SupportedChallengeTypes.CHALLENGE_TYPE_HTTP
                            }
                        });
            }
#pragma warning restore CS0618 // Type or member is obsolete

            var identifierAuthorizations = new List<PendingAuthorization>();

            managedCertificate.LastAttemptedCA = caAccount.CertificateAuthorityId;

            // begin authorization by registering the cert order. The response will include a list of
            // authorizations per identifier. Authorizations may already be validated or we may still
            // have to complete the authorization challenge. When rate limits are encountered, this
            // step may fail.
            var pendingOrder = await acmeClientProvider.BeginCertificateOrder(log, managedCertificate, resumeExistingOrder);

            if (pendingOrder.IsFailure)
            {
                result.IsSuccess = false;
                result.Abort = true;
                result.Message = pendingOrder.FailureMessage;
                SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                return result;
            }

            if (pendingOrder.IsPendingAuthorizations)
            {
                var authorizations = pendingOrder.Authorizations;

                if (authorizations.Any(a => a.IsFailure))
                {
                    //failed to begin the order
                    result.IsSuccess = false;
                    result.Abort = true;
                    result.Message = $"{authorizations.FirstOrDefault(a => a.IsFailure)?.AuthorizationError}";
                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                    ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate) { Result = result }, logThisEvent: false);

                    return result;
                }
                else
                {
                    // store the Order Uri so we can resume the order later if required
                    managedCertificate.CurrentOrderUri = pendingOrder.OrderUri;
                }

                // the configured challenge type must be one the CA offered, otherwise nothing can be prepared or submitted
                var unavailableChallengeMessage = GetUnavailableChallengeTypeMessage(managedCertificate, authorizations);
                if (unavailableChallengeMessage != null)
                {
                    log?.Error(unavailableChallengeMessage);

                    result.IsSuccess = false;
                    result.Abort = true;
                    result.Message = unavailableChallengeMessage;
                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                    ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate) { Result = result }, logThisEvent: false);

                    return result;
                }

                // perform all automated challenges (creating either http resources within the identifier
                // sites or creating DNS TXT records, depending on the challenge types)
                // the challenge is not yet submitted for checking by the CA

                await PrepareAutomatedChallengeResponses(log, managedCertificate, authorizations, result, config, progress);

                // if any challenge responses require a manual step, pause our request here and wait
                // for user intervention
                if (authorizations.Any(a => a.AttemptedChallenge?.IsAwaitingUser == true))
                {
                    var instructions = "";
                    foreach (var a in authorizations.Where(auth => auth.AttemptedChallenge?.IsAwaitingUser == true))
                    {
                        instructions += a.AttemptedChallenge.ChallengeResultMsg + "\r\n";
                    }

                    ReportProgress(
                        progress,
                        new RequestProgressState(RequestState.Paused, instructions, managedCertificate)
                        {
                            UserActions = GetRequiredUserActions(managedCertificate, authorizations)
                        },
                        logThisEvent: true
                    );

                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Paused, instructions);

                    await UpdateManagedCertificateStatus(managedCertificate, RequestState.Paused, instructions);

                    // if manual DNS and notification enabled, inform user (one or more)
                    if (CoreAppSettings.Current.EnableStatusReporting)
                    {
                        if (_dashboardClient != null)
                        {
                            // fire notification via API if user not interactive
                            if (!isInteractive)
                            {
                                await _dashboardClient.ReportUserActionRequiredAsync(new Models.Shared.ItemActionRequired
                                {
                                    InstanceId = CoreAppSettings.Current.InstanceId,
                                    ManagedItemId = managedCertificate.Id,
                                    ItemTitle = managedCertificate.Name,
                                    ActionType = "manualdns",
                                    InstanceTitle = Environment.MachineName,
                                    Message = instructions,
                                    NotificationEmail = await GetNotificationEmailAddress(managedCertificate),
                                    AppVersion = Util.GetAppVersion().ToString() + ";" + Environment.OSVersion.ToString()
                                });
                            }
                        }
                    }

                    // return now and let user action the paused request
                    return result;
                }

                if (authorizations.Any(a => a.IsFailure == true))
                {
                    result.IsSuccess = false;
                    result.Abort = true;
                    result.Message = $"{authorizations.FirstOrDefault(a => a.IsFailure)?.AuthorizationError}";
                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                    log?.Error(result.Message);

                    ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate) { Result = result }, logThisEvent: false);

                    return result;
                }

                // if any of our authorizations require a delay for challenge response propagation, wait now.
                var propagationSecondsRequired = authorizations.Max(a => a.AttemptedChallenge?.PropagationSeconds);

                if (authorizations.Any() && propagationSecondsRequired > 0)
                {
                    // reported once with the time the wait ends, so clients show a countdown rather than the service
                    // sending (and screen readers announcing) a new message for every second of the wait
                    var wait = TimeSpan.FromSeconds(propagationSecondsRequired.Value);
                    var waitUntil = DateTimeOffset.UtcNow.Add(wait);

                    EnterRequestStage(managedCertificate, RequestStage.Propagation);

                    ReportProgress(
                        progress,
                        new RequestProgressState(RequestState.Paused, $"Waiting {FormatWaitDuration(wait)} for challenge responses to propagate (until {waitUntil.ToLocalTime():HH:mm:ss}).", managedCertificate)
                        {
                            WaitUntil = waitUntil
                        },
                        logThisEvent: false
                        );

                    await Task.Delay(wait);
                }
            }
            else
            {
                ReportProgress(
                           progress,
                           new RequestProgressState(RequestState.Running, $"Order authorizations already completed.", managedCertificate),
                           logThisEvent: true
                           );
            }

            // store the Order Uri, so we can refer to the order later if required
            if (!string.IsNullOrEmpty(pendingOrder.OrderUri))
            {
                managedCertificate.CurrentOrderUri = pendingOrder.OrderUri;
            }

            // perform any pending authorizations (submit challenges for validation) and complete processing
            return await CompleteCertificateRequest(log, managedCertificate, progress, pendingOrder);
        }

        /// <summary>
        /// For the given managed certificate get the applicable target server provider
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        private ITargetWebServer GetTargetServerProvider(ManagedCertificate managedCertificate)
        {
            var serverType = managedCertificate.RequestConfig.DeploymentTargetType ?? "iis";

            var sp = _serverProviders.FirstOrDefault(s => s.GetServerTypeInfo().ServerType.ToString().ToLower() == serverType);

            if (sp == null)
            {
                return _serverProviders.First();
            }
            else
            {
                return sp;
            }
        }

        private static bool IsPrimaryCertificateRequestSuccessful(CertificateRequestResult result)
        {
            return result?.PrimaryRequest?.Status == RequestState.Success;
        }

        private static void SetPrimaryRequestStatus(ManagedCertificate managedCertificate, CertificateRequestResult result, RequestState status, string message)
        {
            if (result != null)
            {
                result.PrimaryRequest ??= new RequestStageStatus();
                result.PrimaryRequest.Status = status;
                result.PrimaryRequest.Message = message;
            }

            managedCertificate.LastPrimaryRequest ??= new RequestStageStatus();
            managedCertificate.LastPrimaryRequest.Status = status;
            managedCertificate.LastPrimaryRequest.Message = message;
        }

        private static void ClearPrimaryAndBindingRequestStatus(ManagedCertificate managedCertificate)
        {
            managedCertificate.LastPrimaryRequest = null;
            managedCertificate.LastBindingDeployment = null;
        }

        private static void SetBindingDeploymentStatus(ManagedCertificate managedCertificate, RequestState status, string message)
        {
            managedCertificate.LastBindingDeployment ??= new RequestStageStatus();
            managedCertificate.LastBindingDeployment.Status = status;
            managedCertificate.LastBindingDeployment.Message = message;
        }

        private static RequestState ResolveOverallRenewalStatus(ManagedCertificate managedCertificate, CertificateRequestResult result, bool postRequestTasksRan)
        {
            if (managedCertificate.Health == ManagedCertificateHealth.AwaitingUser)
            {
                return RequestState.Paused;
            }

            if (!IsPrimaryCertificateRequestSuccessful(result))
            {
                return RequestState.Error;
            }

            if (managedCertificate.LastBindingDeployment?.Status == RequestState.Error)
            {
                return RequestState.Error;
            }

            if (postRequestTasksRan && ManagedCertificate.HasFailedDeploymentTasks(managedCertificate))
            {
                return RequestState.Error;
            }

            return RequestState.Success;
        }

        private static string GetDeploymentTaskFailureMessage(ManagedCertificate managedCertificate)
        {
            var failedTasks = ManagedCertificate.GetFailedDeploymentTasks(managedCertificate);

            if (!failedTasks.Any())
            {
                return string.Empty;
            }

            if (failedTasks.Count == 1)
            {
                var task = failedTasks.First();
                return string.IsNullOrWhiteSpace(task.LastResult) ? $"Deployment Task failed: {task.TaskName}" : task.LastResult;
            }

            return $"Deployment Tasks failed: {string.Join(", ", failedTasks.Select(t => t.TaskName))}";
        }

        private static string ResolveOverallRenewalMessage(ManagedCertificate managedCertificate, CertificateRequestResult result, RequestState finalState, bool postRequestTasksRan)
        {
            if (finalState == RequestState.Success)
            {
                return string.IsNullOrWhiteSpace(result.Message) ? "Renewal completed OK." : result.Message;
            }

            if (finalState == RequestState.Paused)
            {
                return string.IsNullOrWhiteSpace(result.Message) ? managedCertificate.RenewalFailureMessage : result.Message;
            }

            if (!IsPrimaryCertificateRequestSuccessful(result))
            {
                return result.PrimaryRequest?.Message.AsNullWhenBlank()
                    ?? result.Message.AsNullWhenBlank()
                    ?? managedCertificate.RenewalFailureMessage;
            }

            if (managedCertificate.LastBindingDeployment?.Status == RequestState.Error)
            {
                return managedCertificate.LastBindingDeployment?.Message.AsNullWhenBlank()
                    ?? result.Message.AsNullWhenBlank()
                    ?? managedCertificate.RenewalFailureMessage;
            }

            if (postRequestTasksRan && ManagedCertificate.HasFailedDeploymentTasks(managedCertificate))
            {
                return GetDeploymentTaskFailureMessage(managedCertificate).AsNullWhenBlank()
                    ?? result.Message.AsNullWhenBlank()
                    ?? managedCertificate.RenewalFailureMessage;
            }

            return result.Message.AsNullWhenBlank() ?? managedCertificate.RenewalFailureMessage;
        }

        /// <summary>
        /// Resume processing the current order for a managed certificate, submitting challenges and verifying status. Authorization challenge responses must have been prepared first.
        /// </summary>
        /// <param name="log"></param>
        /// <param name="managedCertificate"></param>
        /// <param name="progress"></param>
        /// <param name="pendingOrder"></param>
        /// <returns></returns>
        private async Task<CertificateRequestResult> CompleteCertificateRequest(ILog log, ManagedCertificate managedCertificate, IProgress<RequestProgressState> progress, PendingOrder pendingOrder)
        {
            var result = new CertificateRequestResult(managedCertificate);

            var caAccount = await GetAccountDetails(managedCertificate, allowFailover: false, isResumedOrder: true);
            var _acmeClientProvider = await GetACMEProvider(managedCertificate, caAccount);

            _certificateAuthorities.TryGetValue(caAccount?.CertificateAuthorityId, out var certAuthority);

            log?.Information($"Resuming certificate request using CA: {certAuthority?.Title}");

            // if we don't have a pending order, load the details of the most recent order (can be used to re-fetch the existing cert)
            if (pendingOrder == null && managedCertificate.CurrentOrderUri != null)
            {
                pendingOrder = await _acmeClientProvider.BeginCertificateOrder(log, managedCertificate, resumeExistingOrder: true);

                if (pendingOrder.IsFailure)
                {
                    result.IsSuccess = false;
                    result.Message = pendingOrder.FailureMessage;
                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                    return result;
                }
            }
            else
            {
                if (pendingOrder == null)
                {
                    throw new Exception("No pending certificate order.");
                }
            }

            var validationFailed = false;
            var failureSummaryMessage = "";
            var cleanupChallengesLast = CoreAppSettings.Current.PerformChallengeCleanupsLast;

            if (pendingOrder.IsPendingAuthorizations)
            {
                var authorizations = pendingOrder.Authorizations;

                var distinctIdentifiers = managedCertificate.GetCertificateIdentifiers();

                if (!authorizations.All(a => a.IsValidated))
                {
                    EnterRequestStage(managedCertificate, RequestStage.Validation);

                    // resume process, ask CA to check our challenge responses
                    foreach (var identifier in distinctIdentifiers)
                    {
                        var normalisedKey = identifier.IdentifierType == CertIdentifierType.Dns ? _idnMapping.GetAscii(identifier.Value).ToLower() : identifier.Value;

                        var authorization = authorizations.FirstOrDefault(a => a.Identifier?.Value == normalisedKey && a.Identifier?.IdentifierType.ToLower() == identifier.IdentifierType.ToLower());

                        if (authorization?.IsValidated == true)
                        {
                            //skip already verified
                            log?.Information(string.Format(CoreSR.CertifyManager_DomainValidationSkipVerifed, identifier.Value));
                        }
                        else
                        {
                            var challengeConfig = managedCertificate.GetChallengeConfig(identifier);

                            if (authorization?.Identifier != null)
                            {
                                var msg = $"Attempting challenge response validation for: {identifier}";

                                log?.Information(msg);

                                ReportProgress(progress, new RequestProgressState(RequestState.Running, msg, managedCertificate), logThisEvent: false);

                                // check if authorization is pending, it may already be valid if an
                                // existing authorization was reused
                                if (authorization.Identifier.IsAuthorizationPending)
                                {
                                    ReportProgress(progress,
                                        new RequestProgressState(
                                            RequestState.Running,
                                            $"Checking automated challenge response for: {identifier}",
                                            managedCertificate
                                        )
                                    );

                                    // ask CA to check our answer to their authorization challenge
                                    // (http-01 or dns-01), ACME CA will then attempt to fetch our answer,
                                    // if all accessible and correct (authorized) ACME CA will then allow us
                                    // to request a certificate
                                    // note: rate limits apply to pending authorizations which have not yet been submitted so a
                                    // pending authorization for each identifier must be submitted even if others have already failed

                                    try
                                    {
                                        // ask ACME CA to validate our challenge response

                                        // this strategy could be optimised by submitting all challenges first, then checking the overall order authz, rather than polling each one

                                        if (authorization.AttemptedChallenge == null)
                                        {
                                            authorization.AttemptedChallenge = authorization.Challenges.FirstOrDefault(c => c.ChallengeType == challengeConfig.ChallengeType);
                                        }

                                        log?.Information($"Submitting challenge for validation: {identifier} {authorization?.AttemptedChallenge?.ResourceUri}");

                                        var submissionStatus = await _acmeClientProvider.SubmitChallenge(log, challengeConfig.ChallengeType, authorization);

                                        if (submissionStatus.IsOK)
                                        {
                                            authorization = await _acmeClientProvider.CheckValidationCompleted(log, challengeConfig.ChallengeType, authorization);

                                            if (!authorization.IsValidated)
                                            {
                                                var identifierInfo = authorization.Identifier;
                                                var errorMsg = authorization.AuthorizationError;

                                                failureSummaryMessage = string.Format(CoreSR.CertifyManager_DomainValidationFailed, identifier, errorMsg);

                                                ReportProgress(progress, new RequestProgressState(RequestState.Error, failureSummaryMessage, managedCertificate));

                                                validationFailed = true;
                                            }
                                            else
                                            {
                                                ReportProgress(progress, new RequestProgressState(RequestState.Running, string.Format(CoreSR.CertifyManager_DomainValidationCompleted, identifier), managedCertificate));
                                            }
                                        }
                                        else
                                        {
                                            failureSummaryMessage = submissionStatus.Message;
                                            ReportProgress(progress, new RequestProgressState(RequestState.Error, submissionStatus.Message, managedCertificate));
                                            validationFailed = true;
                                        }
                                    }
                                    catch (Exception exp)
                                    {
                                        failureSummaryMessage = $"A problem occurred while checking challenge responses: {exp.ToString()}";

                                        log?.Error(failureSummaryMessage);
                                        validationFailed = true;
                                    }
                                    finally
                                    {
                                        // clean up challenge answers (.well-known/acme-challenge/* files or DNS entries)
                                        // for http-01 or dns-01)

                                        if (authorization.Cleanup != null && !cleanupChallengesLast)
                                        {
                                            await authorization.Cleanup();
                                        }
                                    }
                                }
                                else
                                {
                                    // we already have a completed authorization, check it's valid
                                    if (authorization.IsValidated)
                                    {
                                        log?.Information(string.Format(CoreSR.CertifyManager_DomainValidationSkipVerifed, identifier));
                                    }
                                    else
                                    {
                                        var errorMsg = "Failed";

                                        failureSummaryMessage = $"Validation failed: {identifier} \r\n{errorMsg}";

                                        log?.Error(failureSummaryMessage);

                                        validationFailed = true;
                                    }
                                }
                            }
                            else
                            {
                                // could not begin authorization

                                log?.Error($"Could not complete authorization for domain with the Certificate Authority: [{identifier}] {(authorization?.AuthorizationError ?? "Could not register domain identifier")}");

                                failureSummaryMessage = $"[{identifier}] : {authorization?.AuthorizationError}";

                                validationFailed = true;
                            }
                        }
                    }

                    if (cleanupChallengesLast)
                    {
                        // perform cleanups as batch
                        log?.Information($"Performing challenge cleanups.");

                        foreach (var authCleanup in authorizations)
                        {
                            if (authCleanup.Cleanup != null)
                            {
                                await authCleanup.Cleanup();
                            }
                        }
                    }
                }
            }

            if (!validationFailed)
            {
                EnterRequestStage(managedCertificate, RequestStage.Certificate);

                if (managedCertificate.RequestConfig.Challenges.Any(c => c.ChallengeProvider == "ManagedAcme") && string.IsNullOrEmpty(managedCertificate.RequestConfig.CustomCSR))
                {
                    // pause order here so CME proxy can finalize using custom csr
                    managedCertificate.LastRenewalStatus = RequestState.Paused;
                    ReportProgress(progress, new RequestProgressState(RequestState.Paused, CoreSR.CertifyManager_RequestCertificate, managedCertificate));

                    return new CertificateRequestResult(managedCertificate)
                    {
                        IsSuccess = true,
                        Message = "Certificate request paused, waiting for custom CSR to be provided using finalize."
                    };
                }

                // all identifiers validated, request the certificate
                ReportProgress(progress, new RequestProgressState(RequestState.Running, CoreSR.CertifyManager_RequestCertificate, managedCertificate));

                // check item or settings for preferred chain option, prefer most specific first in order of: Managed Cert config, Account Settings config, CA Default config
                var preferredChain = managedCertificate.RequestConfig.PreferredChain?.Trim();

                if (string.IsNullOrEmpty(preferredChain) && !string.IsNullOrEmpty(caAccount.PreferredChain))
                {
                    preferredChain = caAccount.PreferredChain?.Trim();
                }

                if (string.IsNullOrEmpty(preferredChain) && !string.IsNullOrEmpty(certAuthority?.DefaultPreferredChain))
                {
                    preferredChain = certAuthority.DefaultPreferredChain?.Trim();
                }

                var (pfxPwd, missingPwdCredentialMessage) = await FindPfxPassword(managedCertificate);

                if (missingPwdCredentialMessage != null)
                {
                    // finalizing now would build the PFX without the password the item asks for. The order stays ready, so
                    // it is resumed once the credential is fixed
                    result.IsSuccess = false;
                    result.Message = missingPwdCredentialMessage;
                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                    log?.Error(result.Message);

                    ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate), logThisEvent: false);

                    return result;
                }

                var originalIncludeCN = managedCertificate.RequestConfig.IncludeCN;
                var instanceCsrCommonNameMode = CoreAppSettings.Current.CsrCommonNameMode ?? CsrCommonNameModes.IncludeInCsr;

                if (instanceCsrCommonNameMode == CsrCommonNameModes.IncludeInCsr)
                {
                    managedCertificate.RequestConfig.IncludeCN = true;
                }

                ProcessStepResult certRequestResult;

                try
                {
                    certRequestResult = await _acmeClientProvider.CompleteCertificateRequest(log,
                        managedCertificate, pendingOrder.OrderUri, pfxPwd, preferredChain,
                        CoreAppSettings.Current.DefaultKeyType, useModernPFXBuildAlgs: CoreAppSettings.Current.UseModernPFXAlgs,
                        caRequiresCN: (certAuthority?.RequiresCN == true),
                        strictOrderIdentifiers: CoreAppSettings.Current.StrictAcmeOrderIdentifiers);
                }
                finally
                {
                    managedCertificate.RequestConfig.IncludeCN = originalIncludeCN;
                }

                if (certRequestResult.IsSuccess)
                {
                    ReportProgress(progress, new RequestProgressState(RequestState.Success, CoreSR.CertifyManager_CompleteRequest, managedCertificate));

                    var primaryCertFilePath = certRequestResult.Result.ToString();

                    var certCleanupName = "";
                    string parseFailureMessage = null;

                    // update managed site summary
                    try
                    {

                        X509Certificate2 certInfo = null;
                        string certFriendlyName = null;
                        if (!string.IsNullOrWhiteSpace(primaryCertFilePath) && primaryCertFilePath.EndsWith(".pfx", StringComparison.InvariantCultureIgnoreCase))
                        {
                            certInfo = CertificateManager.LoadCertificateWithoutKey(primaryCertFilePath, pfxPwd, out certFriendlyName);
                        }
                        else if (certRequestResult.SupportingData is X509Certificate2)
                        {
                            certInfo = certRequestResult.SupportingData as X509Certificate2;
                            certFriendlyName = certInfo.FriendlyName;
                        }

                        // PFX only has friendly name in the exported file version, if available this is then used for the cleanup later
                        certCleanupName = CertificateManager.GetCertificateCleanupName(certFriendlyName, managedCertificate.RequestConfig.PrimaryDomain);

                        managedCertificate.DateStart = new DateTimeOffset(certInfo.NotBefore);
                        managedCertificate.DateExpiry = new DateTimeOffset(certInfo.NotAfter);
                        managedCertificate.DateRenewed = DateTimeOffset.UtcNow;
                        managedCertificate.DateLastOcspCheck = DateTimeOffset.UtcNow;
                        managedCertificate.DateLastRenewalInfoCheck = DateTimeOffset.UtcNow;
                        managedCertificate.DateNextScheduledRenewalAttempt = null;

                        managedCertificate.CertificatePath = primaryCertFilePath;
                        managedCertificate.CertificatePreviousThumbprintHash = managedCertificate.CertificateThumbprintHash;
                        managedCertificate.CertificateThumbprintHash = certInfo.Thumbprint;
                        managedCertificate.CertificateRevoked = false;

                        managedCertificate.PendingOptionalCertificates = certRequestResult.OptionalCertificateUris?.Any() == true
                            ? new PendingOptionalCertificates
                            {
                                OrderUri = pendingOrder.OrderUri,
                                AccountStorageKey = caAccount.StorageKey,
                                CertificateUris = certRequestResult.OptionalCertificateUris
                            }
                            : null;

                        managedCertificate.ARICertificateId = Certify.Shared.Core.Utils.PKI.CertUtils.GetARICertIdBase64(certInfo);
                        managedCertificate.CertificateCurrentCA = managedCertificate.LastAttemptedCA;
                        RecordCurrentCertificateDetails(managedCertificate, certInfo);

                        certInfo.Dispose();
                    }
                    catch (Exception exp)
                    {
                        log?.Error("Failed to parse certificate: {exp}", exp);

                        parseFailureMessage = $"The certificate was issued but could not be read from the certificate file, so it has not been recorded or deployed: {exp.Message}";
                    }

                    if (parseFailureMessage != null)
                    {
                        // the order completed but the file built from it cannot be read, so the item has no new
                        // certificate to record or deploy. This is a failed request: recording it as a success would
                        // report a certificate the item does not hold, and would deploy an unreadable file, while the
                        // item's dates stay as they were and a new order is placed on the next pass regardless. Recorded
                        // as a failure, the next order is paced by the failure count like any other failing request
                        result.IsSuccess = false;
                        result.Message = parseFailureMessage;
                        SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, parseFailureMessage);

                        ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate), logThisEvent: false);

                        return result;
                    }

                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Success, "New certificate received OK.");

                    // Install certificate into certificate store and bind to matching sites on server
                    var deploymentManager = new BindingDeploymentManager();

                    // select required target service provider (e.g. IIS)
                    var serverProvider = GetTargetServerProvider(managedCertificate);

                    EnterRequestStage(managedCertificate, RequestStage.Deployment);

                    // deploy certificate as required
                    if (managedCertificate.RequestConfig.DeploymentSiteOption != DeploymentOption.NoDeployment && managedCertificate.RequestConfig.DeploymentSiteOption != DeploymentOption.DeploymentStoreOnly)
                    {
                        ReportProgress(progress, new RequestProgressState(RequestState.Running, CoreSR.CertifyManager_AutoBinding, managedCertificate));
                    }

                    var actions = await deploymentManager.StoreAndDeploy(
                            serverProvider.GetDeploymentTarget(),
                            managedCertificate,
                            primaryCertFilePath,
                            pfxPwd,
                            isPreviewOnly: false,
                            CoreAppSettings.Current.DefaultCertificateStore,
                            CoreAppSettings.Current.StoreCertificateIntermediates,
                            CoreAppSettings.Current.WindowsKeyStorageProvider,
                            log,
                            allowMerkleTreeBindingDeployment: CoreAppSettings.Current.EnableMerkleTreeBindingDeployment
                        );

                    log?.Debug("Performing post request cleanup as required");

                    if (!actions.Any(a => a.HasError))
                    {

                        result.IsSuccess = true;

                        // depending on the deployment type the final result will vary
                        result.Message = "New certificate received and standard deployment performed OK.";

                        LogSubsteps(log, actions);

                        if (managedCertificate.RequestConfig.DeploymentSiteOption == DeploymentOption.DeploymentStoreOnly)
                        {
                            result.Message = IsCertificateStored(actions) ? "New certificate received and stored OK." : "New certificate received OK.";
                        }
                        else if (managedCertificate.RequestConfig.DeploymentSiteOption == DeploymentOption.NoDeployment)
                        {
                            result.Message = "New certificate received OK.";
                        }
                        else
                        {
                            // certificate deployment was completed, log success
                            log?.Information(CoreSR.CertifyManager_CompleteRequestAndUpdateBinding);
                        }

                        SetBindingDeploymentStatus(managedCertificate, RequestState.Success, result.Message);

                        ReportProgress(progress, new RequestProgressState(RequestState.Success, result.Message, managedCertificate, false));

                        // perform cert cleanup (if enabled)
                        var cleanupStore = CoreAppSettings.Current.DefaultCertificateStore ?? CertificateManager.DEFAULT_STORE_NAME;
                        log?.Debug($"Cleanup processing: Windows {_useWindowsNativeFeatures} Enabled {CoreAppSettings.Current.EnableCertificateCleanup} Current Thumbprint {managedCertificate.CertificateThumbprintHash} Cleanup Name: {certCleanupName} CleanupStore: {cleanupStore}");
                        if (_useWindowsNativeFeatures && CoreAppSettings.Current.EnableCertificateCleanup && !string.IsNullOrEmpty(managedCertificate.CertificateThumbprintHash))
                        {
                            try
                            {

                                var mode = CoreAppSettings.Current.CertificateCleanupMode;

                                // if pref is for full cleanup, use After Renewal just for this renewal cleanup
                                if (mode == CertificateCleanupMode.FullCleanup)
                                {
                                    mode = CertificateCleanupMode.AfterRenewal;
                                }

                                if (mode == CertificateCleanupMode.AfterRenewal)
                                {
                                    _serviceLog.Information($"Checking for previous certs matching cleanup mode.");

                                    // cleanup certs based on the given cleanup mode
                                    var certsRemoved = CertificateManager.PerformCertificateStoreCleanup(
                                        mode ?? CertificateCleanupMode.AfterExpiry,
                                        DateTimeOffset.UtcNow,
                                        matchingName: certCleanupName,
                                        excludedThumbprints: new List<string> { managedCertificate.CertificateThumbprintHash },
                                        log: _serviceLog,
                                        storeName: cleanupStore
                                    );

                                    if (certsRemoved.Any())
                                    {
                                        foreach (var c in certsRemoved)
                                        {
                                            _serviceLog?.Information($"Cleanup removed cert: {c}");
                                        }
                                    }
                                    else
                                    {
                                        _serviceLog?.Debug($"No previous certs removed during cleanup.");
                                        log?.Debug($"No previous certs removed during cleanup.");
                                    }
                                }
                            }
                            catch (Exception exp)
                            {
                                // log exception
                                _serviceLog?.Error("Failed to perform certificate cleanup: " + exp.ToString());
                            }
                        }
                        else
                        {
                            _serviceLog?.Warning("Certificate cleanup on renewal is not enabled.");
                        }
                    }
                    else
                    {
                        log?.Debug($"One or more deployment failures. Previous certificate cleanup skipped.");

                        // we failed to install this cert or create/update the https binding
                        var msg = string.Join("\r\n",
                            actions.Where(s => s.HasError)
                           .Select(s => s.Description).ToArray()
                           );

                        result.Message = msg;

                        SetBindingDeploymentStatus(managedCertificate, RequestState.Error, result.Message);

                        log?.Error(result.Message);
                    }
                }
                else
                {
                    log?.Debug($"Request Failed. Previous certificate cleanup skipped.");

                    // certificate request failed
                    result.IsSuccess = false;
                    result.Message = $"The certificate order failed to complete. {certRequestResult.ErrorMessage ?? ""}";
                    SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                    log?.Error(result.Message);

                    ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate), logThisEvent: false);
                }
            }
            else
            {
                log?.Debug($"Failed to validate. Previous certificate cleanup skipped.");

                //failed to validate all identifiers
                result.IsSuccess = false;
                result.Message = string.Format(CoreSR.CertifyManager_ValidationForChallengeNotSuccess, (failureSummaryMessage ?? ""));
                SetPrimaryRequestStatus(managedCertificate, result, RequestState.Error, result.Message);

                log?.Error(result.Message);

                ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate), logThisEvent: false);
            }

            log?.Debug($"End of CompleteCertificateRequest.");

            return result;
        }

        private static void LogSubsteps(ILog log, List<ActionStep> actions)
        {
            if (actions != null)
            {
                foreach (var a in actions)
                {
                    LogStep(log, a);
                    if (a.Substeps != null)
                    {
                        foreach (var b in a.Substeps)
                        {
                            LogStep(log, b);
                        }
                    }
                }
            }
        }

        private static void LogStep(ILog log, ActionStep step)
        {
            if (step.HasError)
            {
                log?.Error("{category}: {title} - {description}", step.Category, step.Title, step.Description);
            }
            else if (step.HasWarning)
            {
                log?.Warning("{category}: {title} - {description}", step.Category, step.Title, step.Description);
            }
            else
            {
                log?.Information("{category}: {title} - {description}", step.Category, step.Title, step.Description);
            }
        }

        /// <summary>
        /// True if the deployment actions stored the certificate (a storage step which was skipped has a warning)
        /// </summary>
        private static bool IsCertificateStored(List<ActionStep> actions)
        {
            return actions.Any(a =>
                string.Equals(a.Category, "CertificateStorage", StringComparison.OrdinalIgnoreCase)
                && !a.HasError
                && !a.HasWarning);
        }

        public static bool ShouldUseDefaultPfxPasswordCredential(ManagedCertificate managedCertificate)
        {
            // a subscription takes its PFX from the source, which may use its own password credential
            return !managedCertificate.IsSubscription;
        }

        /// <summary>
        /// Get the decrypted PFX password for a given managed certificate (may be blank or a specific string from a stored credential)
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        private async Task<string> GetPfxPassword(ManagedCertificate managedCertificate) => (await FindPfxPassword(managedCertificate)).Password;

        /// <summary>
        /// Get the decrypted PFX password for a given managed certificate, and whether the password credential it uses (if any) could be read.
        /// When it cannot, the password is blank, which must not be used to build or read the item's PFX.
        /// </summary>
        private async Task<(string Password, string MissingCredentialMessage)> FindPfxPassword(ManagedCertificate managedCertificate)
        {
            var pwdCredentialId = managedCertificate.CertificatePasswordCredentialId?.AsNullWhenBlank();

            if (pwdCredentialId == null && ShouldUseDefaultPfxPasswordCredential(managedCertificate))
            {
                pwdCredentialId = CoreAppSettings.Current.DefaultKeyCredentials?.AsNullWhenBlank();
            }

            // if pwd specified for pfx (a default or specific to this managed cert), fetch from credentials store
            if (string.IsNullOrEmpty(pwdCredentialId))
            {
                return ("", null);
            }

            var cred = await _credentialsManager.GetUnlockedCredentialsDictionary(pwdCredentialId);
            if (cred != null && cred.TryGetValue("password", out var pfxPwd))
            {
                return (pfxPwd, null);
            }

            return ("", $"The certificate (PFX) password credential [{pwdCredentialId}] could not be read from the credential store, it may have been deleted. Select a password credential for the certificate, or none.");
        }

        /// <summary>
        /// For each identifier in the current certificate order, prepare/implement the required automated challenge responses (DNS updates, http challenge responses)
        /// </summary>
        /// <param name="log"></param>
        /// <param name="managedCertificate"></param>
        /// <param name="authorizations"></param>
        /// <param name="result"></param>
        /// <param name="config"></param>
        /// <param name="progress"></param>
        /// <returns></returns>
        internal async Task PrepareAutomatedChallengeResponses(ILog log, ManagedCertificate managedCertificate, List<PendingAuthorization> authorizations, CertificateRequestResult result, CertRequestConfig config, IProgress<RequestProgressState> progress)
        {
            EnterRequestStage(managedCertificate, RequestStage.Challenges);

            var failureSummaryMessage = "";

            var identifiers = managedCertificate.GetCertificateIdentifiers();

            foreach (var identifier in identifiers)
            {

                var authKey = identifier.IdentifierType == CertIdentifierType.Dns ? _idnMapping.GetAscii(identifier.Value).ToLower() : identifier.Value;

                var authorization = authorizations.FirstOrDefault(a => a.Identifier?.Value == authKey && a.Identifier?.IdentifierType.ToLower() == identifier.IdentifierType.ToLower());

                var challengeConfig = managedCertificate.GetChallengeConfig(identifier);

                // if our challenge takes a while to propagate, wait
                if (SupportedChallengeTypes.UsesDnsProvider(challengeConfig.ChallengeType))
                {
                    result.ChallengeResponsePropagationSeconds = 60;
                }

                if (challengeConfig.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_DNS_PERSIST)
                {
                    // persistent record may already exist; allow propagation time for newly created records
                    result.ChallengeResponsePropagationSeconds = 60;
                }

                if (challengeConfig.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_HTTP)
                {
                    // startup http challenge server if required
                    if (CoreAppSettings.Current.EnableHttpChallengeServer)
                    {
                        // a server which is already running and healthy is reused
                        _httpChallengeServerAvailable = await StartHttpChallengeServer();

                        if (_httpChallengeServerAvailable)
                        {
                            log?.Information($"Http Challenge Server process available.");
                        }
                        else
                        {
                            log?.Warning($"Http Challenge Server process enabled but unavailable (port 80 may be in use).");

                            _tc?.TrackEvent("ChallengeResponse_HttpChallengeServer_Unavailable");
                        }
                    }
                    else
                    {
                        log?.Information($"Http Challenge Server process is disabled. Only filesystem based validation via system web server will be possible.");
                    }
                }

                if (authorization?.Identifier != null)
                {

                    // check if authorization is pending, it may already be valid if an existing
                    // authorization was reused
                    if (!authorization.IsValidated)
                    {
                        var logmsg = $"Preparing automated challenge responses for: {identifier}";

                        log?.Information(logmsg);

                        ReportProgress(progress, new RequestProgressState(RequestState.Running, logmsg, managedCertificate), logThisEvent: false);

                        // store cache of normalisedKey/value responses for http challenge server use
                        var rc = authorization.Challenges?.FirstOrDefault(c => c.ChallengeType == challengeConfig.ChallengeType);
                        if (rc != null)
                        {
                            _currentChallenges.TryAdd(rc.Key,
                                new SimpleAuthorizationChallengeItem
                                {
                                    ChallengeType = rc.ChallengeType,
                                    Key = rc.Key,
                                    Value = rc.Value,
                                    Created = DateTimeOffset.UtcNow
                                });
                        }

                        var providerDesc = challengeConfig.ChallengeProvider ?? challengeConfig.ChallengeType;

                        _tc?.TrackEvent($"PerformChallengeResponse_{providerDesc}");

                        // perform our challenge response (http or dns)

                        if (challengeConfig.ChallengeProvider == "ManagedAcme" || challengeConfig.ChallengeProvider == "DNS01.ManagedChallengeHub")
                        {
                            // attempt to complete challenge using internal managed challenge provider
                            await PrepareManagedChallengeResponse(managedCertificate, challengeConfig, authorization, rc);
                        }
                        else
                        {
                            var serverProvider = GetTargetServerProvider(managedCertificate);

                            authorization = await _challengeResponseService.PrepareAutomatedChallengeResponse(log, serverProvider, managedCertificate, authorization, _credentialsManager);

                            // if we had automated checks configured and they failed more than twice in a
                            // row, fail and report error here
                            if (
                                managedCertificate.RenewalFailureCount > 2
                                &&
                                (
                                    (challengeConfig.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_HTTP &&
                                     config.PerformExtensionlessConfigChecks &&
                                     !authorization.AttemptedChallenge?.ConfigCheckedOK == true) ||
                                    (challengeConfig.ChallengeType == SupportedChallengeTypes.CHALLENGE_TYPE_SNI &&
                                     config.PerformTlsSniBindingConfigChecks &&
                                     !authorization.AttemptedChallenge?.ConfigCheckedOK == true)
                                 )
                            )
                            {
                                //if we failed the config checks, report any errors
                                var msg = string.Format(CoreSR.CertifyManager_FailedPrerequisiteCheck, managedCertificate.ItemType);

                                if (authorization?.AttemptedChallenge?.ChallengeResultMsg != null)
                                {
                                    msg += ":: " + authorization.AttemptedChallenge.ChallengeResultMsg;
                                }

                                log?.Error(msg);
                                result.Message = msg;

                                switch (challengeConfig.ChallengeType)
                                {
                                    case SupportedChallengeTypes.CHALLENGE_TYPE_HTTP:
                                        result.Message =
                                            string.Format(CoreSR.CertifyManager_AutomateConfigurationCheckFailed_HTTP, identifier);
                                        break;

                                    case SupportedChallengeTypes.CHALLENGE_TYPE_SNI:
                                        result.Message = Certify.Locales.CoreSR.CertifyManager_AutomateConfigurationCheckFailed_SNI;
                                        break;
                                }

                                ReportProgress(progress, new RequestProgressState(RequestState.Error, result.Message, managedCertificate) { Result = result }, logThisEvent: false);

                                return;
                            }
                        }
                    }
                    else
                    {
                        log?.Information($"Authorization already valid for {identifier}");
                    }
                }
                else
                {
                    // could not begin authorization

                    log?.Error($"Could not begin authorization for identifier with the Certificate Authority: [{identifier}] {(authorization?.AuthorizationError ?? "Could not register identifier")} ");

                    failureSummaryMessage = $"[{identifier}] : {authorization?.AuthorizationError}";
                }
            }
        }

        /// <summary>
        /// Perform the challenge response for one authorization using this instance's own managed challenges, recording
        /// the outcome on the authorization as for any other challenge response. The propagation wait is left to the
        /// request's Propagation stage, which waits once for all identifiers rather than once per identifier.
        /// </summary>
        private async Task PrepareManagedChallengeResponse(ManagedCertificate managedCertificate, CertRequestChallengeConfig challengeConfig, PendingAuthorization authorization, AuthorizationChallengeItem challenge)
        {
            if (challenge == null)
            {
                return;
            }

            var request = new Models.Hub.AuthorizedManagedChallengeRequest
            {
                Request = new Models.Hub.ManagedChallengeRequest
                {
                    ChallengeType = challengeConfig.ChallengeType,
                    Identifier = authorization.Identifier.Value,
                    ResponseKey = challenge.Key,
                    ResponseValue = challenge.Value,
                    ManagedCertId = managedCertificate.Id
                },
                Caller = new Models.Hub.ManagedChallengeCaller
                {
                    SecurityPrincipalId = managedCertificate.ManagedAcmeOrder?.SecurityPrincipalId,
                    ScopedAssignedRoles = managedCertificate.ManagedAcmeOrder?.ScopedAssignedRoles?.Count > 0
                        ? managedCertificate.ManagedAcmeOrder.ScopedAssignedRoles
                        : null,

                    // fulfilling an order which was already authorized as a whole, so the principal is
                    // checked against the managed ACME order action rather than the per-request ones
                    Origin = Models.Hub.ManagedChallengeRequestOrigins.ManagedAcme
                }
            };

            var (challengeResult, propagationSeconds) = await ExecuteManagedChallengeRequest(request);

            authorization.AttemptedChallenge = challenge;
            challenge.IsFailure = !challengeResult.IsSuccess;
            challenge.ChallengeResultMsg = challengeResult.Message;
            challenge.PropagationSeconds = propagationSeconds;
            authorization.IsFailure = !challengeResult.IsSuccess;
            authorization.AuthorizationError = authorization.IsFailure ? $"Could not complete automated challenge response using managed challenge: {challengeResult.Message}" : "";
        }

        /// <summary>
        /// Perform deployment for one or all managed certificates
        /// </summary>
        /// <param name="filter"></param>
        /// <param name="progress"></param>
        /// <param name="isPreviewOnly"></param>
        /// <param name="includeDeploymentTasks"></param>
        /// <returns></returns>
        public async Task<List<CertificateRequestResult>> RedeployManagedCertificates(ManagedCertificateFilter filter, IProgress<RequestProgressState> progress = null, bool isPreviewOnly = false, bool includeDeploymentTasks = false)
        {
            _tc?.TrackEvent("RedeployCertificates");

            var managedCerts = await GetManagedCertificates(filter);

            var results = new List<CertificateRequestResult>();

            foreach (var managedCertificate in managedCerts)
            {
                if (!string.IsNullOrEmpty(managedCertificate.CertificatePath) && File.Exists(managedCertificate.CertificatePath))
                {
                    var result = await DeployCertificate(managedCertificate, progress, isPreviewOnly, includeDeploymentTasks);

                    results.Add(result);
                }
            }

            return results;
        }

        /// <summary>
        /// Perform automated deployment (if any)
        /// </summary>
        /// <param name="managedCertificate"></param>
        /// <param name="progress"></param>
        /// <param name="isPreviewOnly"></param>
        /// <returns></returns>
        public async Task<CertificateRequestResult> DeployCertificate(ManagedCertificate managedCertificate, IProgress<RequestProgressState> progress = null, bool isPreviewOnly = false, bool includeDeploymentTasks = false)
        {
            var logPrefix = "";

            if (!isPreviewOnly)
            {
                _tc?.TrackEvent("DeployCertificate");
            }
            else
            {
                logPrefix = "[Preview Mode] ";
            }

            var log = ManagedCertificateLog.GetLogger(managedCertificate.Id, _loggingLevelSwitch);
            log?.Information("{mode} Certificate Deployment: {name}", (isPreviewOnly ? "Previewing" : "Performing"), managedCertificate.Name);

            if (!isPreviewOnly)
            {
                _serviceLog?.Information("Performing Certificate Deployment: {name}", managedCertificate.Name);
            }

            var result = new CertificateRequestResult(managedCertificate);
            var config = managedCertificate.RequestConfig;
            var pfxPath = managedCertificate.CertificatePath;

            // preserve the failure count from before this deployment. A successful binding deployment records success
            // and resets the count, so a deployment task which then fails must continue the existing back off rather
            // than restarting it from zero on every attempt
            var currentFailureCount = managedCertificate.RenewalFailureCount;

            // perform required deployment
            if (!isPreviewOnly)
            {

                if (!System.IO.File.Exists(pfxPath))
                {
                    var missingFileMessage = $"[{managedCertificate.Name}] Certificate path is invalid or file does not exist. Cannot deploy certificate.";
                    log?.Error("{message} {path}", missingFileMessage, pfxPath);

                    return new CertificateRequestResult(managedCertificate, isSuccess: false, msg: missingFileMessage);
                }

                EnterRequestStage(managedCertificate, RequestStage.Deployment);

                ReportProgress(progress, new RequestProgressState(RequestState.Running, CoreSR.CertifyManager_AutoBinding, managedCertificate));
            }

            var (pfxPwd, missingPwdCredentialMessage) = await FindPfxPassword(managedCertificate);

            if (missingPwdCredentialMessage != null && !isPreviewOnly)
            {
                log?.Error(missingPwdCredentialMessage);

                return new CertificateRequestResult(managedCertificate, isSuccess: false, msg: missingPwdCredentialMessage);
            }

            // Install certificate into certificate store and bind to IIS site
            var deploymentManager = new BindingDeploymentManager();

            var serverProvider = GetTargetServerProvider(managedCertificate);

            var actions = await deploymentManager.StoreAndDeploy(
                    serverProvider.GetDeploymentTarget(),
                    managedCertificate,
                    pfxPath,
                    pfxPwd,
                    isPreviewOnly: isPreviewOnly,
                    CoreAppSettings.Current.DefaultCertificateStore,
                    CoreAppSettings.Current.StoreCertificateIntermediates,
                    CoreAppSettings.Current.WindowsKeyStorageProvider,
                    log,
                    allowMerkleTreeBindingDeployment: CoreAppSettings.Current.EnableMerkleTreeBindingDeployment
                );

            result.Actions = actions;

            if (!actions.Any(a => a.HasError))
            {

                LogSubsteps(log, actions);

                //all done
                LogMessage(managedCertificate.Id, logPrefix + CoreSR.CertifyManager_CompleteRequestAndUpdateBinding, LogItemType.CertificateRequestSuccessful);

                result.IsSuccess = true;

                var hasBindingDeploymentActions = actions.Any(a =>
                    (!string.IsNullOrWhiteSpace(a.Category) && a.Category.StartsWith("Deployment.", StringComparison.OrdinalIgnoreCase))
                    || string.Equals(a.Category, "Deploy.AddOrUpdateBindings", StringComparison.OrdinalIgnoreCase));

                if (hasBindingDeploymentActions)
                {
                    result.Message = logPrefix + string.Format(CoreSR.CertifyManager_CertificateInstalledAndBindingUpdated, config.PrimaryDomain);
                }
                else if (IsCertificateStored(actions))
                {
                    result.Message = logPrefix + string.Format(CoreSR.CertifyManager_CertificateStoredNoBindingUpdate, config.PrimaryDomain);
                }
                else
                {
                    result.Message = logPrefix + string.Format(CoreSR.CertifyManager_CertificateCreatedForBinding, config.PrimaryDomain);
                }

                if (!isPreviewOnly)
                {
                    // record the outcome of this deployment stage, so an item which previously failed to deploy is no
                    // longer reported as undeployed and is not re-attempted by the deployment retry pass
                    SetBindingDeploymentStatus(managedCertificate, RequestState.Success, result.Message);

                    // a successful redeployment must not mask a recorded primary request failure;
                    // only mark the overall status as success if the last primary request did not explicitly fail
                    if (managedCertificate.LastPrimaryRequest?.Status == RequestState.Error)
                    {
                        await UpdateManagedCertificateStatus(managedCertificate, RequestState.Error, managedCertificate.LastPrimaryRequest?.Message ?? managedCertificate.RenewalFailureMessage, incrementFailureCount: false, updateLastAttempt: false);
                    }
                    else
                    {
                        await UpdateManagedCertificateStatus(managedCertificate, RequestState.Success);
                    }

                    ReportProgress(progress, new RequestProgressState(RequestState.Success, result.Message, managedCertificate));
                }

                // optionally perform deployment tasks
                if (includeDeploymentTasks && managedCertificate.PostRequestTasks?.Any() == true)
                {

                    // run applicable deployment tasks (whether success or failed), powershell
                    LogMessage(managedCertificate.Id, $"Performing Post-Request (Deployment) Tasks..");

                    // this is an explicit (re)deployment of the certificate we already hold rather than the outcome of a
                    // certificate request, so there is no primary request status to judge. Tasks are evaluated as if
                    // the request succeeded: ON_SUCCESS tasks run (they are the deployment being asked for) and
                    // ON_ERROR tasks do not, because there is no failed request for them to react to
                    var results = await PerformTaskList(log, isPreviewOnly: isPreviewOnly, skipDeferredTasks: true, result, managedCertificate.PostRequestTasks, forceTaskExecute: false, evaluateAgainstPrimaryRequestStatus: false);

                    // log results
                    var postRequestTasks = new ActionStep
                    {
                        Category = "Post-Request Tasks",
                        Key = "PostRequestTasks",
                        Substeps = new List<ActionStep>(),
                        HasError = results.Any(r => r.HasError),
                        HasWarning = results.Any(r => r.HasWarning),
                    };

                    foreach (var r in results)
                    {
                        LogMessage(managedCertificate.Id, $"{r.Title} :: {r.Description}", (r.HasError || r.HasWarning) ? LogItemType.CertificateRequestAttentionRequired : LogItemType.GeneralInfo);

                        r.Category = "Post-Request Tasks";
                        postRequestTasks.Substeps.Add(r);

                    }

                    result.Actions.Add(postRequestTasks);

                    // a task which failed leaves the certificate not fully deployed, which is recorded as a failed request
                    if (results.Any(r => r.HasError))
                    {
                        result.IsSuccess = false;

                        var msg = $"Deployment Tasks did not complete successfully.";
                        result.Message = msg;

                        if (!isPreviewOnly)
                        {
                            await RecordDeploymentFailure(managedCertificate, msg, currentFailureCount);
                        }
                    }
                    else if (!isPreviewOnly)
                    {
                        // the task run state (last executed, last run status, last result) is only held in memory at this
                        // point, because the status update above ran before the tasks did. Without storing it here a
                        // previously failed task would still be recorded as failed after a run which succeeded
                        await UpdateManagedCertificate(managedCertificate);
                    }
                }
            }
            else
            {
                // certificate install failed, report what failed rather than assuming the certificate file is the problem
                var errors = string.Join("\r\n", actions.Where(a => a.HasError).Select(a => a.Description).Where(d => !string.IsNullOrWhiteSpace(d)));
                result.Message = logPrefix + (string.IsNullOrEmpty(errors) ? string.Format(CoreSR.CertifyManager_CertificateInstallFailed, pfxPath) : errors);
                if (!isPreviewOnly)
                {
                    // recording the failed deployment stage is what allows the deployment retry pass to identify an item
                    // which holds a certificate it could not deploy
                    SetBindingDeploymentStatus(managedCertificate, RequestState.Error, result.Message);

                    await UpdateManagedCertificateStatus(managedCertificate, RequestState.Error, result.Message);
                }

                LogMessage(managedCertificate.Id, result.Message, LogItemType.GeneralError);
            }

            return result;
        }

        /// <summary>
        /// Perform certificate revocation via ACME
        /// </summary>
        /// <param name="log"></param>
        /// <param name="managedCertificate"></param>
        /// <returns></returns>
        public async Task<StatusMessage> RevokeCertificate(ILog log, ManagedCertificate managedCertificate)
        {
            _serviceLog?.Information($"Performing Certificate Revoke: {managedCertificate.Name}");

            if (log == null)
            {
                log = ManagedCertificateLog.GetLogger(managedCertificate.Id, _loggingLevelSwitch);
            }

            _tc?.TrackEvent("RevokeCertificate");

            log?.Warning($"Revoking certificate: {managedCertificate.Name}");

            var caAccount = await GetAccountDetails(managedCertificate, allowFailover: false, isResumedOrder: true);
            var acmeClientProvider = await GetACMEProvider(managedCertificate, caAccount);

            if (acmeClientProvider == null)
            {
                log?.Error($"Could not revoke certificate as no matching valid ACME account could be found.");
                return new StatusMessage { IsOK = false, Message = "Could not revoke certificate. No matching valid ACME account could be found" };
            }

            var result = await acmeClientProvider.RevokeCertificate(log, managedCertificate);

            if (result.IsOK)
            {
                log?.Information($"Certificate revocation completed: {managedCertificate.Name}");
                managedCertificate.CertificateRevoked = true;

                await UpdateManagedCertificateStatus(managedCertificate, RequestState.Error);
            }
            else
            {
                log?.Warning(result.Message);
            }

            return result;
        }
    }
}
