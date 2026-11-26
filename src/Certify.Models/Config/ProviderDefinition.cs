using System;
using System.Collections.Generic;

namespace Certify.Models.Config
{
    public enum ChallengeHandlerType
    {
        MANUAL = 1,
        CUSTOM_SCRIPT = 2,
        PYTHON_HELPER = 3,
        PLUGIN = 4,
        INTERNAL = 5,
        POWERSHELL = 6
    }

    public class ProviderDefinition
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Description { get; set; } = string.Empty;
        public string? HelpUrl { get; set; } = string.Empty;
        public List<ProviderParameter>? ProviderParameters { get; set; } = new();
        public string? Config { get; set; }
        public bool IsExperimental { get; set; }

        /// <summary>
        /// If not enabled, provider will be skipped when loading
        /// </summary>
        public bool IsEnabled { get; set; } = true;
        public bool IsTestModeSupported { get; set; } = true;
        public bool HasDynamicParameters { get; set; }

        public string ProviderCategoryId { get; set; } = string.Empty;

        public bool IsCredentialOptional { get; set; }

        public ProviderDefinition()
        {
            ProviderParameters = new List<ProviderParameter>();
        }
    }

    public class ChallengeProviderDefinition : ProviderDefinition
    {
        public string? ChallengeType { get; set; } = String.Empty;
        public ChallengeHandlerType HandlerType { get; set; }
        public int PropagationDelaySeconds { get; set; }

        /// <summary>
        /// When true, PowerShell HTTP helpers may follow HTTPS to HTTP redirects.
        /// Only enable for providers that require it (e.g. DNS Made Easy / DMEasy).
        /// </summary>
        public bool AllowInsecureRedirect { get; set; }

        public ChallengeProviderDefinition() : base()
        {

        }
    }

    [Flags]
    public enum DeploymentProviderUsage
    {
        Any = 0,
        PreRequest = 1,
        PostRequest = 2,
        Disabled = 8
    }

    [Flags]
    public enum DeploymentContextType
    {
        LocalAsService = 0,
        LocalAsUser = 2,
        WindowsNetwork = 4,
        SSH = 8,
        ExternalCredential = 16
    }

    public class DeploymentProviderDefinition : ProviderDefinition
    {
        /// <summary>
        /// Stable icon name used by clients to render this task type.
        /// </summary>
        public string? Icon { get; set; }

        /// <summary>
        /// Default title for a new task of this type
        /// </summary>
        public string? DefaultTitle { get; set; } = string.Empty;

        /// <summary>
        /// Flags for allowed usage types
        /// </summary>
        public DeploymentProviderUsage UsageType { get; set; } = DeploymentProviderUsage.Any;

        /// <summary>
        /// Flags for supported execution context (local, local as user, windows network, remote ssh)
        /// </summary>
        public DeploymentContextType SupportedContexts { get; set; } = DeploymentContextType.LocalAsService;

        /// <summary>
        /// If true, task type supports running against remote hosts
        /// </summary>
        public bool SupportsRemoteTarget { get; set; }

        /// <summary>
        /// If set, challenge type of external credential required
        /// </summary>
        public string? ExternalCredentialType { get; set; }

        /// <summary>
        /// If true, the task only runs on a Management Hub or an instance joined to one
        /// </summary>
        public bool RequiresManagementHub { get; set; }

        public const string RequiresManagementHubMessage = "This task requires an instance joined to Certify Management Hub.";

        public const string ManagementHubNotConnectedMessage = "Management Hub not connected. This task requires an instance which has connected to Certify Management Hub within the last 30 days.";
    }

    public static class DeploymentTaskProviderCategories
    {
        public const string WebServers = "web-servers";
        public const string Windows = "windows";
        public const string Vaults = "vaults";
        public const string Cloud = "cloud";
        public const string LoadBalancers = "load-balancers";
        public const string Firewalls = "firewalls";
        public const string Files = "files";
        public const string Automation = "automation";
        public const string Other = "other";

        private static readonly Dictionary<string, string> Titles = new()
        {
            [WebServers] = "Web and application servers",
            [Windows] = "Microsoft Windows services",
            [Vaults] = "Secrets vaults",
            [Cloud] = "Cloud services",
            [LoadBalancers] = "Load balancers and application delivery",
            [Firewalls] = "Firewalls and VPN gateways",
            [Files] = "Certificate files",
            [Automation] = "Scripts, webhooks and services",
            [Other] = "Other tasks"
        };

        public static readonly IReadOnlyList<string> Order =
        [
            WebServers,
            Windows,
            Vaults,
            Cloud,
            LoadBalancers,
            Firewalls,
            Files,
            Automation,
            Other
        ];

        public static string GetTitle(string? categoryId) =>
            categoryId != null && Titles.TryGetValue(categoryId, out var title) ? title : Titles[Other];

        public static int GetOrder(string? categoryId)
        {
            if (categoryId == null)
            {
                return Order.Count;
            }

            var index = 0;
            foreach (var category in Order)
            {
                if (category == categoryId)
                {
                    return index;
                }

                index++;
            }

            return Order.Count;
        }
    }
}
