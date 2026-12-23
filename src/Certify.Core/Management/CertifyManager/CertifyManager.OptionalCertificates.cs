using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Certify.Models;
using Certify.Models.Providers;
using Certify.Shared.Core.Utils.PKI;

namespace Certify.Management
{
    public partial class CertifyManager
    {
        /// <summary>
        /// How long to wait before asking for an optional certificate again when the CA does not say
        /// </summary>
        private static readonly TimeSpan _optionalCertificateRetryInterval = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Fetch any optional certificates which are due, such as the landmark-relative form of a Merkle Tree Certificate.
        /// The certificate they belong to is already in use, so nothing here affects the renewal status of an item
        /// </summary>
        internal async Task PerformOptionalCertificateTasks(CancellationToken cancellationToken)
        {
            var dueItems = (await _itemManager.Find(ManagedCertificateFilter.ALL))
                .Where(i => i.PendingOptionalCertificates != null && !(i.PendingOptionalCertificates.DateNextAttempt > DateTimeOffset.UtcNow))
                .ToList();

            foreach (var item in dueItems)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (IsCertificateRequestInProgress(item.Id))
                {
                    // the certificate may be about to be replaced, and the outcome could not be stored meanwhile
                    continue;
                }

                try
                {
                    var log = ManagedCertificateLog.GetLogger(item.Id, _loggingLevelSwitch);

                    var remaining = await FetchOptionalCertificates(item, log);

                    await StorePendingOptionalCertificates(item, remaining);
                }
                catch (Exception exp)
                {
                    // carry on with other items, this one is tried again on the next pass
                    _serviceLog?.Error(exp, "Failed to fetch optional certificates for {name} [{id}]", item.Name, item.Id);
                }
            }
        }

        /// <summary>
        /// Ask the CA for each pending certificate and add those which are ready to the item's stored credential list
        /// </summary>
        /// <returns>The certificates still pending, or null if there is nothing left to fetch</returns>
        private async Task<PendingOptionalCertificates> FetchOptionalCertificates(ManagedCertificate item, ILog log)
        {
            var pending = item.PendingOptionalCertificates;

            if (item.CertificateRevoked || item.DateExpiry <= DateTimeOffset.UtcNow)
            {
                log?.Information("The current certificate is no longer valid, its optional certificates will not be fetched.");
                return null;
            }

            var credentialListPath = MerkleTreeCertificates.GetCredentialListPath(item.CertificatePath);

            if (credentialListPath == null || !File.Exists(credentialListPath))
            {
                log?.Warning("The PEM credential list for the current certificate was not found, its optional certificates will not be fetched.");
                return null;
            }

            // only the account which placed the order can fetch its certificates, whatever the item is now set to use
            var (_, _, provider) = await GetAccountAndACMEProvider(pending.AccountStorageKey);

            if (provider == null)
            {
                log?.Warning("The ACME account used to order the current certificate is not available, its optional certificates will not be fetched.");
                return null;
            }

            var remainingUris = new List<string>();
            var retryAfterSeconds = 0;

            foreach (var uri in pending.CertificateUris)
            {
                var result = await provider.GetOptionalCertificate(pending.OrderUri, uri);

                if (result.ErrorMessage != null)
                {
                    log?.Warning("An optional certificate could not be fetched and will be tried again later: {message}", result.ErrorMessage);
                }
                else if (result.Certificates.Any() && TryAddToCredentialList(credentialListPath, result, log))
                {
                    continue;
                }

                remainingUris.Add(uri);
                retryAfterSeconds = Math.Max(retryAfterSeconds, result.RetryAfterSeconds);
            }

            if (!remainingUris.Any())
            {
                return null;
            }

            var nextAttempt = DateTimeOffset.UtcNow.Add(retryAfterSeconds > 0 ? TimeSpan.FromSeconds(retryAfterSeconds) : _optionalCertificateRetryInterval);

            log?.Information("{count} optional certificate(s) not available yet, next attempt after {nextAttempt}", remainingUris.Count, nextAttempt);

            return new PendingOptionalCertificates
            {
                OrderUri = pending.OrderUri,
                AccountStorageKey = pending.AccountStorageKey,
                CertificateUris = remainingUris,
                DateNextAttempt = nextAttempt
            };
        }

        /// <summary>
        /// Add a landmark-relative certificate to the credential list which already holds its standalone certificate. One which
        /// can't be used is discarded, as the CA would only supply the same certificate again
        /// </summary>
        /// <returns>False if the file could not be read or updated, which is worth trying again</returns>
        private static bool TryAddToCredentialList(string credentialListPath, OptionalCertificateResult certificate, ILog log)
        {
            try
            {
                var credentialList = File.ReadAllText(credentialListPath);

                var standaloneStart = credentialList.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal);

                var problem = standaloneStart < 0
                    ? $"{credentialListPath} does not contain the certificate it belongs to"
                    : MerkleTreeCertificates.GetLandmarkRelativeProblem(credentialList.Substring(standaloneStart), certificate.Certificates.First(), certificate.Properties);

                if (problem != null)
                {
                    log?.Warning("An optional certificate from the CA was not used because {problem}.", problem);
                    return true;
                }

                var credential = MerkleTreeCertificates.FormatCredential(certificate.Properties, certificate.Certificates);

                if (credentialList.Contains(credential))
                {
                    return true;
                }

                // replaced in one step, so nothing reads a partly written file
                var tempPath = credentialListPath + ".tmp";

                try
                {
                    File.WriteAllText(tempPath, credentialList + credential);
                    File.Move(tempPath, credentialListPath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch { }
                }

                log?.Information("The landmark-relative form of the current certificate was added to {path}", credentialListPath);

                return true;
            }
            catch (Exception exp)
            {
                log?.Warning("{path} could not be updated and will be tried again later: {message}", credentialListPath, exp.Message);
                return false;
            }
        }

        /// <summary>
        /// Record which optional certificates an item is still waiting for, unless a certificate request has changed the item or
        /// is about to
        /// </summary>
        private async Task StorePendingOptionalCertificates(ManagedCertificate item, PendingOptionalCertificates remaining)
        {
            // held so a request can't start with, and later store, the copy of the item from before this change
            if (!TryBeginRequest(item))
            {
                return;
            }

            try
            {
                var current = await _itemManager.GetById(item.Id);

                if (current?.PendingOptionalCertificates?.OrderUri == item.PendingOptionalCertificates.OrderUri)
                {
                    current.PendingOptionalCertificates = remaining;
                    await StoreManagedCertificate(current);
                }
            }
            finally
            {
                _renewalsInProgress.TryRemove(item.Id, out _);
            }
        }
    }
}
