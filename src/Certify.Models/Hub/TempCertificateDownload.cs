using System;

namespace Certify.Models.Hub
{
    /// <summary>
    /// Request to prepare a short-lived, capability-URL certificate download on the Management Hub.
    /// </summary>
    public class TempCertificateDownloadRequest
    {
        /// <summary>
        /// Certificate export format (e.g. pfx, pem_fullchain, pem_key, pem_fullchain_key). Defaults to pfx.
        /// </summary>
        public string Format { get; set; } = "pfx";

        /// <summary>
        /// Optional passphrase to encrypt a pfx export with. Ignored when GeneratePassphrase is true or format is not pfx.
        /// </summary>
        public string? Passphrase { get; set; }

        /// <summary>
        /// When true for a pfx export, the Hub generates a random per-download passphrase, encrypts the PKCS#12 with it,
        /// and returns the passphrase in the response.
        /// </summary>
        public bool GeneratePassphrase { get; set; }

        /// <summary>
        /// Lifetime of the temporary download URL in seconds. Defaults to 120, capped by the Hub.
        /// </summary>
        public int TtlSeconds { get; set; } = 120;

        /// <summary>
        /// Maximum number of times the temporary URL may be downloaded before it is removed. Defaults to 1, capped by the Hub.
        /// </summary>
        public int MaxDownloads { get; set; } = 1;

        /// <summary>
        /// If true, uses strict certificate export.
        /// </summary>
        public bool StrictExport { get; set; }
    }

    /// <summary>
    /// Result of preparing a short-lived certificate download URL on the Management Hub.
    /// </summary>
    public class TempCertificateDownloadResponse
    {
        /// <summary>
        /// Opaque capability token identifying the staged download (used to revoke it early via DELETE).
        /// </summary>
        public string Token { get; set; } = string.Empty;

        /// <summary>
        /// Absolute URL that a consumer can fetch without Hub authentication headers.
        /// </summary>
        public string DownloadUrl { get; set; } = string.Empty;

        /// <summary>
        /// Relative path on the Hub (e.g. /api/v1/certificate/temp/{token}.pfx), for callers substituting their own Hub base URL.
        /// </summary>
        public string RelativeUrl { get; set; } = string.Empty;

        /// <summary>
        /// Passphrase protecting the staged PKCS#12 bundle, when generated or supplied for a pfx export.
        /// </summary>
        public string? Passphrase { get; set; }

        /// <summary>
        /// UTC timestamp when the temporary URL expires.
        /// </summary>
        public DateTimeOffset ExpiresAt { get; set; }

        /// <summary>
        /// Maximum number of downloads permitted before the staged payload is removed.
        /// </summary>
        public int MaxDownloads { get; set; }
    }
}
