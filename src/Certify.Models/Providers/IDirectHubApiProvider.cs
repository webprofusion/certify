using System.Threading;
using System.Threading.Tasks;
using Certify.Models.Config;
using Certify.Models.Hub;

namespace Certify.Management
{
    /// <summary>
    /// In-process Management Hub API operations used by the Hub's own integrated primary instance
    /// when deployment tasks prepare temporary certificate downloads.
    /// </summary>
    public interface IDirectHubApiProvider
    {
        /// <summary>
        /// Stages a short-lived temporary certificate download directly in the Hub's download store
        /// and builds the download URL using <paramref name="baseUrl"/>.
        /// </summary>
        Task<ActionResult<TempCertificateDownloadResponse>> PrepareTempDownloadAsync(
            string baseUrl,
            string instanceId,
            string managedCertId,
            TempCertificateDownloadRequest request,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Revokes a previously staged temporary certificate download token directly in the Hub's download store.
        /// </summary>
        bool TryRevokeTempDownload(string token);
    }
}
