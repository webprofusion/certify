using System;
using System.Collections.Generic;
using Certify.Models.Config;

namespace Certify.Models
{
    public enum CertificateCleanupMode
    {
        None = 0,
        /// <summary>
        /// Clean up [Certify] expired certificates
        /// </summary>
        AfterExpiry = 1,
        /// <summary>
        /// Clean up [Certify] renewed certificates
        /// </summary>
        AfterRenewal = 2,
        /// <summary>
        /// Clean up all [Certify] certificates not currently managed
        /// </summary>
        FullCleanup = 3
    }

    public enum ProxyMode
    {
        /// <summary>
        /// No proxy configured
        /// </summary>
        None = 0,
        /// <summary>
        /// Use system default proxy settings
        /// </summary>
        System = 1,
        /// <summary>
        /// Use environment variables (HTTP_PROXY, HTTPS_PROXY, NO_PROXY)
        /// </summary>
        Environment = 2,
        /// <summary>
        /// Use custom proxy configuration
        /// </summary>
        Custom = 3
    }

    /// <summary>
    /// Restricts the changes which can be made locally on an instance (desktop app, CLI, local service API) rather than
    /// through the management hub
    /// </summary>
    public enum LocalChangeRestriction
    {
        /// <summary>
        /// No restriction, the instance can be configured locally
        /// </summary>
        None = 0,
        /// <summary>
        /// Only the deployment tasks of existing managed certificates can be modified locally, other configuration is
        /// not restricted
        /// </summary>
        DeploymentTasksOnly = 1,
        /// <summary>
        /// The instance configuration is read only locally and can only be changed through the management hub
        /// </summary>
        ReadOnly = 2
    }

    public static class RenewalIntervalModes
    {
        /// <summary>
        /// Renew certs N days after last renewal
        /// </summary>
        [Obsolete("DaysAfterLastRenewal is deprecated. Use PercentageLifetime instead for better compatibility with varying certificate lifetimes.")]
        public const string DaysAfterLastRenewal = "DaysAfterLastRenewal";

        /// <summary>
        /// Renew certs N days before expiry
        /// </summary>
        [Obsolete("DaysBeforeExpiry is deprecated. Use PercentageLifetime instead for better compatibility with varying certificate lifetimes.")]
        public const string DaysBeforeExpiry = "DaysBeforeExpiry";

        /// <summary>
        /// Renews after n% of certificate lifetime has elapsed
        /// </summary>
        public const string PercentageLifetime = "PercentageLifetime";

        /// <summary>
        /// Lowest percentage of certificate lifetime which can be selected as a renewal target
        /// </summary>
        public const int MinPercentageLifetime = 1;

        /// <summary>
        /// Highest percentage of certificate lifetime which can be selected as a renewal target
        /// </summary>
        public const int MaxPercentageLifetime = 99;

        /// <summary>
        /// The percentage of lifetime renewal target used when no other target is known
        /// </summary>
        public const int DefaultPercentageLifetime = 75;

        /// <summary>
        /// True if the given renewal interval mode is one of the deprecated day count based modes. New configuration
        /// uses <see cref="PercentageLifetime"/>, but existing configuration may still specify a day based mode.
        /// </summary>
        public static bool IsDeprecatedMode(string? mode) => !string.IsNullOrEmpty(mode) && mode != PercentageLifetime;

        /// <summary>
        /// Constrain a percentage of lifetime renewal target to the range the UI allows
        /// </summary>
        public static int ClampPercentageLifetime(float value)
        {
            if (value < MinPercentageLifetime)
            {
                return MinPercentageLifetime;
            }

            if (value > MaxPercentageLifetime)
            {
                return MaxPercentageLifetime;
            }

            return (int)value;
        }

        /// <summary>
        /// The percentage of lifetime target implied by an existing renewal interval, used as the starting point when
        /// an item is first given a custom renewal target of its own.
        /// </summary>
        public static int GetDefaultPercentageLifetime(string? mode, int interval)
        {
            return string.IsNullOrEmpty(mode) || mode == PercentageLifetime
                ? ClampPercentageLifetime(interval)
                : DefaultPercentageLifetime;
        }

        /// <summary>
        /// Describe a renewal interval and mode for display, e.g. "75% of certificate lifetime"
        /// </summary>
        public static string GetIntervalDescription(string? mode, float interval)
        {
            if (string.IsNullOrEmpty(mode) || mode == PercentageLifetime)
            {
                return $"{interval:0.##}% of certificate lifetime";
            }

#pragma warning disable CS0618 // the deprecated modes are no longer offered but existing configuration is still described
            if (mode == DaysBeforeExpiry)
            {
                return $"{interval:0.##} days before expiry";
            }

            if (mode == DaysAfterLastRenewal)
            {
                return $"{interval:0.##} days after last renewal";
            }
#pragma warning restore CS0618

            return $"{interval:0.##} ({mode})";
        }
    }

    public static class CsrCommonNameModes
    {
        /// <summary>
        /// Always include the Common Name in generated CSRs for this instance.
        /// </summary>
        public const string IncludeInCsr = "IncludeInCsr";

        /// <summary>
        /// Use the per-managed-certificate IncludeCN option to decide whether the Common Name is included.
        /// </summary>
        public const string Optional = "Optional";
    }

    /// <summary>
    /// Windows CSP/CNG key storage providers a certificate private key can be imported into when storing a certificate
    /// in the windows certificate store.
    /// </summary>
    /// <remarks>
    /// The system default is CNG (<see cref="SoftwareKeyStorageProvider"/>). Consumers which only speak legacy CryptoAPI
    /// (java SunMSCAPI as used by VMware Horizon, older Exchange versions, various vendor certificate utilities) cannot
    /// see CNG keys, and tools which expect a plain text exportable key also require a legacy CSP.
    /// Note that ECDSA keys can only be stored in a CNG provider.
    /// </remarks>
    public static class WindowsKeyStorageProviders
    {
        /// <summary>
        /// CNG. The default for new certificates and the only provider which supports ECDSA keys.
        /// </summary>
        public const string SoftwareKeyStorageProvider = "Microsoft Software Key Storage Provider";

        /// <summary>
        /// Legacy CryptoAPI CSP. RSA only.
        /// </summary>
        public const string EnhancedCryptographicProvider = "Microsoft Enhanced Cryptographic Provider v1.0";

        /// <summary>
        /// Legacy CryptoAPI CSP, commonly required by Exchange and other schannel consumers. RSA only.
        /// </summary>
        public const string RsaSChannelCryptographicProvider = "Microsoft RSA SChannel Cryptographic Provider";
    }

    /// <summary>
    /// Note the settings specified here are mapped to CoreAppSettings
    /// </summary>
    public class Preferences : BindableBase
    {
        public bool EnableAppTelematics { get; set; } = true;

        public bool IgnoreStoppedSites { get; set; }

        public bool EnableValidationProxyAPI { get; set; } = true;

        public bool EnableDNSValidationChecks { get; set; }

        public string? RenewalIntervalMode { get; set; } = RenewalIntervalModes.PercentageLifetime;

        public int RenewalIntervalDays { get; set; }

        public int MaxRenewalRequests { get; set; }

        public string? InstanceId { get; set; }

        public bool IsInstanceRegistered { get; set; }

        public string? Language { get; set; }

        public bool EnableHttpChallengeServer { get; set; } = true;

        public bool EnableCertificateCleanup { get; set; } = true;

        public CertificateCleanupMode? CertificateCleanupMode { get; set; }

        public string? DefaultCertificateStore { get; set; }

        public bool EnableStatusReporting { get; set; } = true;

        /// <summary>
        /// Optional per-instance notification email address used for status reports and dashboard notifications.
        /// If blank, the service falls back to the ACME account email where applicable.
        /// </summary>
        public string? NotificationEmail { get; set; }

        /// <summary>
        /// ID of default CA
        /// </summary>
        public string? DefaultCertificateAuthority { get; set; }

        /// <summary>
        /// Id of default credentials (password) to use for private keys etc
        /// </summary>
        public string? DefaultKeyCredentials { get; set; }

        /// <summary>
        /// If true, the app will decide which Certificate Authority to choose from the list of supported providers.
        /// The preferred provider will be chosen first, with fallback to any other supported (and configured) providers if a failure occurs.
        /// </summary>
        public bool EnableAutomaticCAFailover { get; set; }

        /// <summary>
        /// If true, PFX build favours older key store algorithms compatible with older OpenSSL etc
        /// </summary>
        public bool UseModernPFXAlgs { get; set; }

        /// <summary>
        /// Windows only: the CSP or CNG key storage provider certificate private keys should be imported into when
        /// storing a certificate in the windows certificate store. Null/empty uses the system default (CNG).
        /// See <see cref="WindowsKeyStorageProviders"/>.
        /// </summary>
        public string? WindowsKeyStorageProvider { get; set; }

        /// <summary>
        /// If true, will allow plugins to load from appdata
        /// </summary>
        public bool IncludeExternalPlugins { get; set; }

        public string[] FeatureFlags { get; set; } = System.Array.Empty<string>();

        /// <summary>
        /// Server to use for Ntp time diagnostics
        /// </summary>
        public string? NtpServer { get; set; }

        /// <summary>
        /// If enabled, certificate manager plugins are used to check for ACME certificates managed outside of Certify on same machine
        /// </summary>
        public bool EnableExternalCertManagers { get; set; }

        /// <summary>
        /// Id of the data store connection configuration to use. 0 is the default scheme using local SQLite
        /// </summary>
        public string? ConfigDataStoreConnectionId { get; set; } = "(default)";

        /// <summary>
        /// If set, defines the default key type used for private keys
        /// </summary>
        public string? DefaultKeyType { get; set; }

        /// <summary>
        /// Defines how Common Name (CN) should be handled for generated CSRs.
        /// </summary>
        public string? CsrCommonNameMode { get; set; } = CsrCommonNameModes.IncludeInCsr;

        public bool EnableParallelRenewals { get; set; }

        /// <summary>
        /// If set, customizes the ACME retry interval for operations such as polling order status where Retry After not supported by CA
        /// </summary>
        public int DefaultACMERetryInterval { get; set; }

        /// <summary>
        /// If true, Windows certificate store deployment will also add included intermediate certificates to the Local Machine CA store
        /// </summary>
        public bool StoreCertificateIntermediates { get; set; }

        /// <summary>
        /// If true, allows automatic binding deployment (e.g. IIS) for Merkle Tree Certificates. Disabled by default until Windows/IIS supports them.
        /// </summary>
        public bool EnableMerkleTreeBindingDeployment { get; set; }

        /// <summary>
        /// If true, SSH deployment tasks refuse to connect to a server whose host key is not the one remembered for it. Otherwise they connect and report a warning
        /// </summary>
        public bool RefuseChangedSshHostKeys { get; set; }

        /// <summary>
        /// If true, system CA roots etc are loaded during chain build to help validate chain
        /// </summary>
        public bool EnableIssuerCache { get; set; }

        /// <summary>
        /// If true, ARI checks will not be performed during periodic maintenance
        /// </summary>
        public bool DisableARIChecks { get; set; }

        /// <summary>
        /// If true, identifiers the CA adds to an ACME order which were not requested (e.g. www) are not included in the CSR
        /// </summary>
        public bool StrictAcmeOrderIdentifiers { get; set; }

        /// <summary>
        /// Preferences for external certificate managers (enable/disable, config/log paths)
        /// </summary>
        public List<CertificateManagerPreference> CertificateManagers { get; set; } = new List<CertificateManagerPreference>();

        /// <summary>
        /// If true, proxy configuration is enabled for outbound HTTP requests
        /// </summary>
        public bool ProxyEnabled { get; set; }

        /// <summary>
        /// Proxy mode: None, System, Environment, or Custom
        /// </summary>
        public ProxyMode ProxyMode { get; set; } = ProxyMode.None;

        /// <summary>
        /// Custom proxy URI (e.g., http://proxy.example.com:8080)
        /// </summary>
        public string? ProxyUri { get; set; }

        /// <summary>
        /// If true, bypass proxy for local addresses
        /// </summary>
        public bool ProxyBypassOnLocal { get; set; } = true;

        /// <summary>
        /// Comma-separated list of addresses to bypass proxy (e.g., localhost,127.0.0.1,*.local)
        /// </summary>
        public string? ProxyBypassList { get; set; }

        /// <summary>
        /// If true, use default network credentials for proxy authentication
        /// </summary>
        public bool ProxyUseDefaultCredentials { get; set; }

        /// <summary>
        /// Storage key for proxy credentials (references a StoredCredential)
        /// </summary>
        public string? ProxyCredentialKey { get; set; }

        /// <summary>
        /// Collection of named maintenance windows defining when renewals can occur
        /// </summary>
        public List<MaintenanceWindow> MaintenanceWindows { get; set; } = new List<MaintenanceWindow>();

        /// <summary>
        /// If set, the ID of the default maintenance window to use for certificates that don't specify their own
        /// </summary>
        public string? DefaultMaintenanceWindowId { get; set; }

        /// <summary>
        /// Restricts changes made locally, for instances which are administered through the management hub. Only the
        /// hub can change this setting.
        /// </summary>
        public LocalChangeRestriction LocalChangeRestriction { get; set; }
    }

    public static class FeatureFlags
    {
        /// <summary>
        /// Enable import/export UI
        /// </summary>
        public const string IMPORT_EXPORT = "IMPORT_EXPORT";

        /// <summary>
        /// Enable options for PFX pwd (global and per item credentials)
        /// </summary>
        public const string PRIVKEY_PWD = "PRIVKEY_PWD";

        /// <summary>
        /// Enable editor for custom Certificate Authorities
        /// </summary>
        public const string CA_EDITOR = "CA_EDITOR";

        /// <summary>
        /// Enable options for auto CA Failover
        /// </summary>
        public const string CA_FAILOVER = "CA_FAILOVER";

        /// <summary>
        /// Enable options for external cert managers
        /// </summary>
        public const string EXTERNAL_CERT_MANAGERS = "EXTERNAL_CERT_MANAGERS";

        /// <summary>
        /// Enable server connection UI
        /// </summary>
        public const string SERVER_CONNECTIONS = "SERVER_CONNECTIONS";

        /// <summary>
        /// Enable data store UI
        /// </summary>
        public const string DATA_STORES = "DATA_STORES";
    }
}
