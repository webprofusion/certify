using System;
using System.Collections.Generic;

namespace Certify.Models
{
    /// <summary>
    /// Optional certificates still to be fetched for the current certificate of a managed certificate. A CA offers these
    /// with a Merkle Tree Certificate (the landmark-relative certificate), usually some time after the order completes.
    /// </summary>
    public class PendingOptionalCertificates
    {
        /// <summary>
        /// The ACME order the current certificate came from
        /// </summary>
        public string? OrderUri { get; set; }

        /// <summary>
        /// Storage key of the ACME account the order was placed with, the only account which can fetch the certificates
        /// </summary>
        public string? AccountStorageKey { get; set; }

        /// <summary>
        /// URLs which have not provided a certificate yet
        /// </summary>
        public List<string> CertificateUris { get; set; } = new();

        /// <summary>
        /// When to try next, as soon as possible if not set
        /// </summary>
        public DateTimeOffset? DateNextAttempt { get; set; }
    }

    /// <summary>
    /// Result of asking a CA for an optional certificate. It is not available yet if there are neither certificates nor an error
    /// </summary>
    public class OptionalCertificateResult
    {
        /// <summary>
        /// PEM encoded certificate properties, if the CA supplied any
        /// </summary>
        public string? Properties { get; set; }

        /// <summary>
        /// PEM encoded certificate path, starting with the end entity certificate
        /// </summary>
        public List<string> Certificates { get; set; } = new();

        /// <summary>
        /// The delay the CA asked for before trying again, zero if it did not say
        /// </summary>
        public int RetryAfterSeconds { get; set; }

        public string? ErrorMessage { get; set; }
    }
}
