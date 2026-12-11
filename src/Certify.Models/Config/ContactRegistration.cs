namespace Certify.Models
{
    public class ContactRegistration
    {
        public string? StorageKey { get; set; }

        /// <summary>
        /// Optional custom display title for this ACME account.
        /// </summary>
        public string? Title { get; set; }

        public string? EmailAddress { get; set; } = string.Empty;

        public bool AgreedToTermsAndConditions { get; set; }

        public string CertificateAuthorityId { get; set; } = StandardCertAuthorities.LETS_ENCRYPT;
        public bool IsStaging { get; set; }

        public string? EabKeyId { get; set; }
        public string? EabKey { get; set; }
        public string? EabKeyAlgorithm { get; set; }
        public string? PreferredChain { get; set; }

        public string ImportedAccountURI { get; set; } = string.Empty;
        public string ImportedAccountKey { get; set; } = string.Empty;

        /// <summary>
        /// Optional key type for generating a new ACME account key (see <see cref="StandardKeyTypes"/>).
        /// Defaults to <see cref="StandardKeyTypes.DefaultAccountKeyType"/> (ECDSA P-256 / ES256).
        /// </summary>
        public string? AccountKeyType { get; set; } = StandardKeyTypes.DefaultAccountKeyType;
    }
}
