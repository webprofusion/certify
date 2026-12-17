using Certify.Management;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Server.Hub.Api.Services;

namespace Certify.Server.HubService.Services
{
    /// <summary>
    /// Provides in-process Management Hub operations (temporary certificate download staging)
    /// for deployment tasks running directly on the Hub's integrated primary instance.
    /// </summary>
    public sealed class DirectHubApiProvider : IDirectHubApiProvider
    {
        private readonly ICertifyManager _certifyManager;
        private readonly TempCertificateDownloadStore _tempDownloadStore;
        private readonly ILogger<DirectHubApiProvider> _logger;

        /// <summary>
        /// Initializes a new instance of <see cref="DirectHubApiProvider"/>.
        /// </summary>
        public DirectHubApiProvider(
            ICertifyManager certifyManager,
            TempCertificateDownloadStore tempDownloadStore,
            ILogger<DirectHubApiProvider> logger)
        {
            _certifyManager = certifyManager;
            _tempDownloadStore = tempDownloadStore;
            _logger = logger;
        }

        /// <inheritdoc/>
        public async Task<ActionResult<TempCertificateDownloadResponse>> PrepareTempDownloadAsync(
            string baseUrl,
            string instanceId,
            string managedCertId,
            TempCertificateDownloadRequest request,
            CancellationToken cancellationToken = default)
        {
            request ??= new TempCertificateDownloadRequest();

            var hubInstanceId = _certifyManager.GetManagedInstanceInfo()?.InstanceId;
            if (string.IsNullOrWhiteSpace(hubInstanceId)
                || !string.Equals(hubInstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
            {
                return new ActionResult<TempCertificateDownloadResponse>(
                    "Direct Management Hub temporary download can only stage certificates belonging to the Hub instance.",
                    false);
            }

            var (format, exportFormat, _) = TempCertificateDownloadStore.ResolveExportFormat(request);

            var exportResult = await _certifyManager.ExportCertificate(managedCertId, exportFormat, request.StrictExport);
            if (exportResult?.IsSuccess != true || exportResult.Result == null)
            {
                return new ActionResult<TempCertificateDownloadResponse>(
                    exportResult?.Message ?? "The Hub instance did not return the certificate export.",
                    false);
            }

            var outcome = _tempDownloadStore.PrepareStagedDownload(
                exportResult.Result,
                instanceId,
                managedCertId,
                ownerPrincipalId: hubInstanceId,
                request,
                baseUrl);

            if (!outcome.IsSuccess || outcome.Response == null)
            {
                return new ActionResult<TempCertificateDownloadResponse>(
                    outcome.ErrorMessage ?? "Could not prepare temporary certificate download.",
                    false);
            }

            _logger.LogInformation(
                "Prepared direct temporary certificate download for Hub instance {InstanceId}, certificate {ManagedCertId}, format {Format}, maxDownloads {MaxDownloads}, expiresAt {ExpiresAt}",
                instanceId,
                managedCertId,
                format,
                outcome.Response.MaxDownloads,
                outcome.Response.ExpiresAt);

            return new ActionResult<TempCertificateDownloadResponse>
            {
                IsSuccess = true,
                Result = outcome.Response
            };
        }

        /// <inheritdoc/>
        public bool TryRevokeTempDownload(string token)
        {
            return _tempDownloadStore.TryRevoke(token);
        }
    }
}
