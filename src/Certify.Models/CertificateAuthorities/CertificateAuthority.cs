using System;
using System.Collections.Generic;

namespace Certify.Models
{
    public enum CertAuthorityAPIType
    {
        NONE,
        ACME_V1,
        ACME_V2
    }

    public enum CertAuthoritySupportedRequests
    {
        /// <summary>
        /// CA supports single domain certificates
        /// </summary>
        DOMAIN_SINGLE,
        /// <summary>
        /// CA supports single domain + www certificates
        /// </summary>
        DOMAIN_SINGLE_PLUS_WWW,
        /// <summary>
        /// CA support certificates with multiple SAN entries
        /// </summary>
        DOMAIN_MULTIPLE_SAN,
        /// <summary>
        /// CA supports wildcard certificates
        /// </summary>
        DOMAIN_WILDCARD,
        /// <summary>
        /// CA supports single IP address certificates
        /// </summary>
        IP_SINGLE,
        /// <summary>
        /// CA supports multiple IP address certificates
        /// </summary>
        IP_MULTIPLE,
        /// <summary>
        /// CA supports TnAuthList certificates
        /// </summary>
        TNAUTHLIST,
        /// <summary>
        /// CA supports optional lifetime/expiry days
        /// </summary>
        OPTIONAL_LIFETIME_DAYS
    }

    public static class StandardCertAuthorities
    {
        public const string LETS_ENCRYPT = "letsencrypt.org";
        public const string BUYPASS = "buypass.com";
        public const string ZEROSSL = "zerossl.com";
    }

    public static class StandardKeyTypes
    {
        /// <summary>
        /// Support all key types
        /// </summary>
        public const string ALL = "ALL";

        /// <summary>
        /// RSA256 with key size 2048
        /// </summary>
        /// 
        public const string RSA256 = "RS256";

        /// <summary>
        /// RSA256 with key size 3072
        /// </summary>
        public const string RSA256_3072 = "RS256_3072";

        /// <summary>
        /// RSA256 with key size 4096
        /// </summary>
        public const string RSA256_4096 = "RS256_4096";

        /// <summary>
        /// ECDSA 256
        /// </summary>
        public const string ECDSA256 = "ECDSA256";

        /// <summary>
        /// ECDSA 384
        /// </summary>
        public const string ECDSA384 = "ECDSA384";

        /// <summary>
        /// ECDSA 521
        /// </summary>
        public const string ECDSA521 = "ECDSA521";

        /// <summary>
        /// ML-DSA-44 (FIPS 204)
        /// </summary>
        public const string MLDSA44 = "MLDSA44";

        /// <summary>
        /// ML-DSA-65 (FIPS 204)
        /// </summary>
        public const string MLDSA65 = "MLDSA65";

        /// <summary>
        /// ML-DSA-87 (FIPS 204)
        /// </summary>
        public const string MLDSA87 = "MLDSA87";

        /// <summary>
        /// Returns true if the given key type is a post-quantum algorithm (such as ML-DSA).
        /// </summary>
        public static bool IsPostQuantum(string? keyType)
        {
            switch (keyType)
            {
                case MLDSA44:
                case MLDSA65:
                case MLDSA87:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Default key type for new certificates when no explicit key type is configured.
        /// </summary>
        public const string DefaultKeyType = RSA256_3072;

        /// <summary>
        /// Default key type for new ACME account keys when no explicit key type is configured (ECDSA P-256 / ES256).
        /// </summary>
        public const string DefaultAccountKeyType = ECDSA256;

        /// <summary>
        /// Key types supported for generating new ACME account keys.
        /// </summary>
        public static readonly IReadOnlyList<string> AccountKeyTypes = new[]
        {
            ECDSA256,
            ECDSA384,
            ECDSA521,
            RSA256,
            RSA256_3072,
            RSA256_4096,
            MLDSA44,
            MLDSA65,
            MLDSA87
        };

        /// <summary>
        /// Returns a recommended stronger key type when the given key type is below current CA recommendations
        /// (RSA 2048 to RSA 3072, ECDSA P-256 to ECDSA P-384), or null when no change is recommended.
        /// </summary>
        public static string? GetRecommendedKeyType(string? keyType)
        {
            switch (keyType)
            {
                case RSA256:
                    return RSA256_3072;
                case ECDSA256:
                    return ECDSA384;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Returns a user-facing recommendation when an instance default or managed certificate uses a key type
        /// below current CA recommendations, or null when no change is recommended.
        /// </summary>
        public static string? GetKeyTypeRecommendation(
            string? configuredKeyType,
            string? currentCertificateKeyType = null,
            string? instanceDefaultKeyType = null,
            bool isInstanceDefault = false)
        {
            const string compatibilityNote = "Changing key types can affect compatibility with some deployment targets.";

            static string RecommendedChoiceLabel(string keyType, string recommendedKeyType)
            {
                return keyType == RSA256
                    ? $"{GetDisplayName(recommendedKeyType)} (or {GetDisplayName(ECDSA384)})"
                    : GetDisplayName(recommendedKeyType);
            }

            if (isInstanceDefault)
            {
                var effectiveDefault = string.IsNullOrWhiteSpace(configuredKeyType) ? DefaultKeyType : configuredKeyType;
                var recommended = GetRecommendedKeyType(effectiveDefault);
                if (recommended == null)
                {
                    return null;
                }

                return $"{GetDisplayName(effectiveDefault)} is below current Certificate Authority recommendations. Consider switching the default to {RecommendedChoiceLabel(effectiveDefault!, recommended)}. {compatibilityNote}";
            }

            if (!string.IsNullOrWhiteSpace(configuredKeyType))
            {
                var recommended = GetRecommendedKeyType(configuredKeyType);
                if (recommended == null)
                {
                    return null;
                }

                return $"This certificate is configured to use {GetDisplayName(configuredKeyType)}, which is below current Certificate Authority recommendations. Consider switching to {RecommendedChoiceLabel(configuredKeyType!, recommended)}. {compatibilityNote}";
            }

            if (!string.IsNullOrWhiteSpace(instanceDefaultKeyType))
            {
                var recommended = GetRecommendedKeyType(instanceDefaultKeyType);
                if (recommended != null)
                {
                    return $"This certificate uses the instance default key type ({GetDisplayName(instanceDefaultKeyType)}), which is below current Certificate Authority recommendations. Consider switching to {RecommendedChoiceLabel(instanceDefaultKeyType!, recommended)} here or updating the instance default. {compatibilityNote}";
                }
            }

            if (!string.IsNullOrWhiteSpace(currentCertificateKeyType))
            {
                var recommended = GetRecommendedKeyType(currentCertificateKeyType);
                if (recommended != null)
                {
                    return $"The current certificate uses {GetDisplayName(currentCertificateKeyType)}, which is below current Certificate Authority recommendations. Consider selecting {RecommendedChoiceLabel(currentCertificateKeyType!, recommended)} here or ensuring the instance default is updated. {compatibilityNote}";
                }
            }

            return null;
        }

        /// <summary>
        /// A readable name for a key type, e.g. "RSA 2048" for RS256. RSA key sizes other than the standard ones are
        /// named RS256_{size}.
        /// </summary>
        public static string GetDisplayName(string? keyType)
        {
            switch (keyType)
            {
                case null:
                case "":
                    return "Unknown";
                case RSA256:
                    return "RSA 2048";
                case ECDSA256:
                    return "ECDSA P-256";
                case ECDSA384:
                    return "ECDSA P-384";
                case ECDSA521:
                    return "ECDSA P-521";
                case MLDSA44:
                    return "ML-DSA-44";
                case MLDSA65:
                    return "ML-DSA-65";
                case MLDSA87:
                    return "ML-DSA-87";
                default:
#if NETSTANDARD2_0
                    return keyType.StartsWith(RSA256 + "_", StringComparison.Ordinal) ? "RSA " + keyType.Substring(RSA256.Length + 1) : keyType;
#else
                    return keyType.StartsWith(RSA256 + "_", StringComparison.Ordinal) ? string.Concat("RSA ", keyType.AsSpan(RSA256.Length + 1)) : keyType;
#endif
            }
        }
    }

    public class CertificateAuthority
    {
        public static readonly List<CertificateAuthority> CoreCertificateAuthorities = new List<CertificateAuthority>
        {
            CertificateAuthorities.Definitions.Actalis.GetDefinition(),
            CertificateAuthorities.Definitions.BuyPass.GetDefinition(),
            CertificateAuthorities.Definitions.GlobalSign.GetDefinition(),
            CertificateAuthorities.Definitions.Google.GetDefinition(),
            CertificateAuthorities.Definitions.LetsEncrypt.GetDefinition(),
            CertificateAuthorities.Definitions.Martini.GetDefinition(),
            CertificateAuthorities.Definitions.PKIaaS.GetDefinition(),
            CertificateAuthorities.Definitions.SectigoDV.GetDefinition(),
            CertificateAuthorities.Definitions.SectigoEV.GetDefinition(),
            CertificateAuthorities.Definitions.SectigoEnterprise.GetDefinition(),
            CertificateAuthorities.Definitions.SectigoOV.GetDefinition(),
            CertificateAuthorities.Definitions.SSLDotcom.GetDefinition(),
            CertificateAuthorities.Definitions.ZeroSSL.GetDefinition()
        };

        public string? Id { get; set; }
        public string APIType { get; set; } = CertAuthorityAPIType.ACME_V2.ToString();
        public List<string> SupportedFeatures { get; set; } = [];
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string WebsiteUrl { get; set; } = string.Empty;
        public string PrivacyPolicyUrl { get; set; } = string.Empty;
        public string TermsAndConditionsUrl { get; set; } = string.Empty;
        public string StatusUrl { get; set; } = string.Empty;
        public string ProductionAPIEndpoint { get; set; } = string.Empty;
        public string StagingAPIEndpoint { get; set; } = string.Empty;
        public string DefaultPreferredChain { get; set; } = string.Empty;

        public bool IsEnabled { get; set; }
        public bool IsCustom { get; set; } = true;
        public int SANLimit { get; set; }

        public int StandardExpiryDays { get; set; }
        public bool RequiresEmailAddress { get; set; }
        public bool RequiresExternalAccountBinding { get; set; }
        public bool AllowUntrustedTls { get; set; }
        public bool AllowInternalHostnames { get; set; }
        public bool RequiresCN { get; set; }
        public bool SupportsCachedValidations { get; set; } = true;
        public string EabInstructions { get; set; } = string.Empty;
        public List<string> SupportedKeyTypes { get; set; } = [];

        /// <summary>
        /// If set, lists intermediate cert for this CA which should be disabled or removed
        /// </summary>
        public List<string> DisabledIntermediates { get; set; } = [];

        /// <summary>
        /// Optional list of Trusted Root certificates to install for chain building and verification
        /// </summary>
        public Dictionary<string, string> TrustedRoots { get; set; } = [];

        /// <summary>
        /// Optional list of Intermediate certificates to install for chain building and verification
        /// </summary>
        public Dictionary<string, string> Intermediates { get; set; } = [];
    }
}
