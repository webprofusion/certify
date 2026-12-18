using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Certify.Management;
using Certify.Models.Config;
using Certify.Models.Plugins;
using Certify.Models.Providers;

namespace Certify.Core.Management.Challenges.DNS
{
    /// <summary>
    /// DNS Provider bridge to Posh-ACME DNS Scripts
    /// </summary>
    public class DnsProviderPoshACME : IDnsProvider
    {

        /*
            Implemented providers (Posh-ACME: https://github.com/rmbolger/Posh-ACME)
            [Akamai](https://poshac.me/docs/latest/Plugins/Akamai),
            [AutoDNS](https://poshac.me/docs/latest/Plugins/AutoDNS),
            [All-Inkl](https://poshac.me/docs/latest/Plugins/All-Inkl),
            [Bunny](https://poshac.me/docs/latest/Plugins/Bunny),
            [ClouDNS](https://poshac.me/docs/latest/Plugins/ClouDNS),
            [Combell](https://poshac.me/docs/latest/Plugins/Combell),
            [Constellix](https://poshac.me/docs/latest/Plugins/Constellix),
            [DMEasy](https://poshac.me/docs/latest/Plugins/DMEasy),
            [DNSExit](https://poshac.me/docs/latest/Plugins/DNSExit),
            [DNSPod](https://poshac.me/docs/latest/Plugins/DNSPod),
            [DNSimple](https://poshac.me/docs/latest/Plugins/DNSimple),
            [DomainOffensive](https://poshac.me/docs/latest/Plugins/DomainOffensive),
            [Domeneshop](https://poshac.me/docs/latest/Plugins/Domeneshop)
            [deSEC](https://poshac.me/docs/latest/Plugins/DeSEC),
            [DigitalOcean](https://poshac.me/docs/latest/Plugins/DOcean),
            [Dreamhost](https://poshac.me/docs/latest/Plugins/Dreamhost),
            [Dynu](https://poshac.me/docs/latest/Plugins/Dynu),
            [EasyDNS](https://poshac.me/docs/latest/Plugins/EasyDNS),
            [EuroDNSReseller](https://poshac.me/docs/latest/Plugins/EuroDNSReseller),
            [Gandi](https://poshac.me/docs/latest/Plugins/Gandi),
            [GoDaddy](https://poshac.me/docs/latest/Plugins/GoDaddy),
            [GoDaddyV3](https://poshac.me/docs/latest/Plugins/GoDaddyV3),
            [Google Cloud](https://poshac.me/docs/latest/Plugins/GCloud),
            [Google Domains](https://poshac.me/docs/latest/Plugins/GoogleDomains),
            [Hetzner](https://poshac.me/docs/latest/Plugins/Hetzner),
            [HetznerCloud](https://poshac.me/docs/latest/Plugins/HetznerCloud),
            [HostingDe](https://poshac.me/docs/latest/Plugins/HostingDe),
            [Hosting.nl](https://poshac.me/docs/latest/Plugins/HostingNL),
            [HostUp](https://github.com/rmbolger/Posh-ACME/blob/main/Posh-ACME/Plugins/HostUp.ps1),
            [Hurricane Electric](https://poshac.me/docs/latest/Plugins/HurricaneElectric),
            [Infoblox](https://poshac.me/docs/latest/Plugins/Infoblox),
            [Infomaniak](https://poshac.me/docs/latest/Plugins/Infomaniak)
            [InfomaniakV2](https://poshac.me/docs/latest/Plugins/InfomaniakV2),
            [INWX](https://poshac.me/docs/latest/Plugins/INWX)
            [IONOS](https://poshac.me/docs/latest/Plugins/IONOS)
            [IBM Cloud/SoftLayer](https://poshac.me/docs/latest/Plugins/IBMSoftLayer),
            [ISPConfig](https://poshac.me/docs/latest/Plugins/ISPConfig),
            [Leaseweb](https://poshac.me/docs/latest/Plugins/LeaseWeb/),
            [Linode](https://poshac.me/docs/latest/Plugins/Linode),
            [Loopia](https://poshac.me/docs/latest/Plugins/Loopia),
            [LuaDns](https://poshac.me/docs/latest/Plugins/LuaDns),
            [Microsoft DNS/Windows](https://poshac.me/docs/latest/Plugins/Windows),
            [mijn.host](https://poshac.me/docs/latest/Plugins/MijnHost),
            [name.com](https://poshac.me/docs/latest/Plugins/NameCom),
            [Namecheap](https://poshac.me/docs/latest/Plugins/Namecheap)
            [NameSilo](https://poshac.me/docs/latest/Plugins/NameSilo)
            [NS1](https://poshac.me/docs/latest/Plugins/NS1),
            [PointDNS](https://poshac.me/docs/latest/Plugins/PointDNS),
            [Porkbun](https://poshac.me/docs/latest/Plugins/Porkbun),
            [PowerDNS](https://poshac.me/docs/latest/Plugins/PowerDNS),
            [Rackspace](https://poshac.me/docs/latest/Plugins/Rackspace),
            [RFC2136](https://poshac.me/docs/latest/Plugins/RFC2136),
            [Selectel](https://poshac.me/docs/latest/Plugins/Selectel),
            [SimpleDNSPlus](https://poshac.me/docs/latest/Plugins/SimpleDNSPlus),
            [Simply](https://poshac.me/docs/latest/Plugins/Simply),
            [Spaceship](https://poshac.me/docs/latest/Plugins/Spaceship),
            [Technitium](https://poshac.me/docs/latest/Plugins/Technitium),
            [TencentDNS](https://poshac.me/docs/latest/Plugins/TencentDNS),
            [TotalUptime](https://poshac.me/docs/latest/Plugins/TotalUptime),
            [UKFast](https://poshac.me/docs/latest/Plugins/UKFast),
            [Yandex](https://poshac.me/docs/latest/Plugins/Yandex),
            [Zilore](https://poshac.me/docs/latest/Plugins/Zilore)
            [Zonomi](https://poshac.me/docs/latest/Plugins/Zonomi)

            Adding a new provider:
            - update the list above
            - add a new ChallengeProviderDefinition to the ExtendedProviders list
            - check that the expected parameters are defined in the provider definition 
            - check that the _paramIsSecureStringConfig config is included for secure string params (legacy entries might use alt config)
        */

        public class PoshACMEDnsProviderProvider : IDnsProviderProviderPlugin
        {

            public IDnsProvider GetProvider(Type pluginType, string id)
            {
                foreach (var provider in ExtendedProviders)
                {
                    if (provider.Id == id)
                    {
                        var appBasePath = AppContext.BaseDirectory;

                        var scriptPath = Path.Combine(new string[] { appBasePath, "Scripts", "DNS", "PoshACME" });

                        // TODO : move this out, shared config should be injected
                        var config = SharedUtils.ServiceConfigManager.GetAppServiceConfig();

                        // only enable the detailed PowerShell script diagnostics (Debug/Verbose stream output)
                        // when the configured log level is Debug or Verbose, to keep normal logs readable
                        var logLevel = config.LogLevel?.ToLower();
                        var enableDebug = logLevel == "debug" || logLevel == "verbose";
                        return new DnsProviderPoshACME(scriptPath, config.PowershellExecutionPolicy, enableDebug) { DelegateProviderDefinition = provider };
                    }
                }

                return null;
            }

            public List<ChallengeProviderDefinition> GetProviders(Type pluginType)
            {
                return ExtendedProviders.ToList();
            }
        }

        private const int DefaultPropagationDelay = 90;

        private ILog _log;

        int IDnsProvider.PropagationDelaySeconds => (_customPropagationDelay != null ? (int)_customPropagationDelay : Definition.PropagationDelaySeconds);

        string IDnsProvider.ProviderId => Definition.Id;

        string IDnsProvider.ProviderTitle => DelegateProviderDefinition?.Title ?? Definition.Title;

        string IDnsProvider.ProviderDescription => DelegateProviderDefinition?.Description ?? Definition.Description;

        string IDnsProvider.ProviderHelpUrl => DelegateProviderDefinition?.HelpUrl ?? Definition.HelpUrl;

        public bool IsTestModeSupported => Definition.IsTestModeSupported;

        List<ProviderParameter> IDnsProvider.ProviderParameters => Definition.ProviderParameters;

        private int? _customPropagationDelay = null;
        private bool _enableDebug = false;
        private Dictionary<string, string> _parameters;
        private Dictionary<string, string> _credentials;

        private string _poshAcmeScriptPath = @"Scripts\DNS\PoshACME";
        private string _scriptExecutionPolicy = "Unrestricted";

        private string[] ignoredCommandExceptions = { "Get-PAAccount", "Join-Path", "Test-Path" };

        private const string _paramAltKeyConfig = "{\"IsSecureString\": false, \"AltParamKey\":\"PARAMKEY\"}";
        private const string _paramIsSecureStringConfig = "{\"IsSecureString\": true}";
        private const string _paramIsSecureStringAltKeyConfig = "{\"IsSecureString\": true, \"AltParamKey\":\"PARAMKEY\"}";

        private static ProviderParameter _defaultPropagationDelayParam = new()
        {
            Key = "propagationdelay",
            Name = "Propagation Delay Seconds",
            IsRequired = false,
            IsPassword = false,
            Value = DefaultPropagationDelay.ToString(),
            IsCredential = false
        };

        /// <summary>
        /// if another provider uses this one as a base, consumer must set the delegate to override settings
        /// </summary>
        public ChallengeProviderDefinition DelegateProviderDefinition { get; set; }
        public static ChallengeProviderDefinition Definition => new()
        {
            Id = "DNS01.Powershell",
            Title = "Powershell/PoshACME DNS",
            Description = "Validates DNS challenges via a user provided custom powershell script",
            HelpUrl = "https://docs.certifytheweb.com/docs/dns/validation",
            PropagationDelaySeconds = DefaultPropagationDelay,
            ProviderParameters = [
                        new() { Key="args",Name="Script arguments", IsRequired=false, IsPassword=false, Value=DefaultPropagationDelay.ToString(), IsCredential=false },
                       _defaultPropagationDelayParam
                    ],
            ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
            Config = "Provider=Certify.Providers.DNS.Powershell",
            HandlerType = ChallengeHandlerType.POWERSHELL
        };

        /// <summary>
        /// List of definitions that use this provider as a base. Each defines the info, parameters, credentials and script to be run.
        /// </summary>

        public static List<ChallengeProviderDefinition> ExtendedProviders =
        [
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Akamai",
                Title = "Akamai DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Akamai/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "AKHost", Name = "Host", IsRequired = true, Description = "e.g. myhost.akamaiapis.net", IsCredential = false },
                    new() { Key = "AKClientToken", Name = "Client Token", IsRequired = true, IsCredential = true },
                    new() { Key = "AKClientSecretInsecure", Name = "Client Secret", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","AKClientSecret") },
                    new() { Key = "AKAccessToken", Name = "Access Token", IsRequired = true, IsCredential = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Akamai",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.AkamaiEdgeRC",
                Title = "Akamai DNS API with .edgerc file (using Posh-ACME)",
                Description = "Validates via DNS API using .edgerc file",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Akamai/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "AKUseEdgeRC", Name = "Use EdgeRC file", IsRequired = true, Description = "Set to true", Value="true", IsHidden=true, Type= OptionType.Boolean, IsCredential = false },
                    new() { Key = "AKEdgeRCFile", Name = "EdgeRC File Path", IsRequired = true, Description = "Full path to .edgerc", IsCredential = false },
                    new() { Key = "AKEdgeRCSection", Name = "EdgeRC Section", IsRequired = false, Description = "Section name in .edgerc file", Value="default", IsCredential = false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Akamai",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.All-Inkl",
                Title = "All-Inkl API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/All-Inkl/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "KasUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "KasPwd", Name = "Password", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=All-Inkl",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Aliyun",
                Title = "Aliyun (Alibaba Cloud) DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Aliyun/",
                PropagationDelaySeconds = 120,
                ProviderParameters =
                [
                    new() { Key = "AliKeyId", Name = "Access Key ID", IsRequired = true, IsCredential = true },
                    new() { Key = "AliSecret", Name = "Access Key Secret", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Aliyun",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.AutoDNS",
                Title = "AutoDNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/AutoDNS/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "AutoDNSUser", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "AutoDNSPasswordInsecure", Name = "Password", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","AutoDNSPassword") },
                    new() { Key = "AutoDNSContext", Name = "Context", IsRequired = true, IsCredential = false, Value="4" },
                    new() { Key = "AutoDNSGateway", Name = "Gateway Host", IsRequired = true, IsCredential = true, Value="gateway.autodns.com" }, // didn't need to be a credential but keeping to avoid breaking changes
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=AutoDNS",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
                 new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Bunny",
                Title = "Bunny.net DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Bunny/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "BunnyAccessKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Bunny",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.ClouDNS",
                Title = "ClouDNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/ClouDNS/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "CDUserType", Name = "User Type", IsRequired = true, IsCredential = false, Value="auth-id",  OptionsList="auth-id;sub-auth-id;sub-auth-user;" , Type= OptionType.Select },
                    new() { Key = "CDUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "CDPasswordInsecure", Name = "Password", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","CDPassword") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=ClouDNS",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Combell",
                Title = "Combell API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Combell/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "CombellApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    new() { Key = "CombellApiSecret", Name = "API Secret", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Combell",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Constellix",
                Title = "Constellix API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Constellix/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "ConstellixKey", Name = "API Key", IsRequired = true, IsCredential = true },
                    new() { Key = "ConstellixSecret", Name = "Password", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Constellix",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DMEasy",
                Title = "DNS Made Easy DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DMEasy/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DMEKey", Name = "API Key", IsRequired = true, IsCredential = true },
                    new() { Key = "DMESecret", Name = "API Secret", IsRequired = true, IsCredential = true, ExtendedConfig=_paramIsSecureStringConfig },
                    new() { Key = "DMEUseSandbox", Name = "Use Sandbox API", IsRequired = false, Description = "Optionally test against sandbox API", Value="false", IsHidden=false, Type= OptionType.Boolean, IsCredential = false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DMEasy",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,
                // DMEasy API responses currently redirect in a way that requires AllowInsecureRedirect
                AllowInsecureRedirect = true,
            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DNSExit",
                Title = "DNSExit DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DNSExit/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DNSExitApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    new() { Key = "DNSExitTTL", Name = "Record TTL (minutes)", IsRequired = false, IsCredential = false, Type = OptionType.Integer, Value = "0", Description = "Optional. DNSExit expresses TTL in minutes, not seconds." },
                    new() { Key = "DNSExitApiUri", Name = "API URL", IsRequired = false, IsCredential = false, Value = "https://api.dnsexit.com/dns/", Description = "Optional. Only change this if DNSExit change their API URL." },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DNSExit",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DNSPod",
                Title = "DNSPod DNS API (Deprecated - Use v2 instead)",
                Description = "Validates via DNS API using credentials. This provider is deprecated and you should switch to the V2 version.",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DNSPod/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DNSPodUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "DNSPodPwdInsecure", Name = "Password", IsRequired = true, IsCredential = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DNSPod",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DNSPod.v2",
                Title = "DNSPod (v2) DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DNSPod/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DNSPodKeyId", Name = "Key ID", IsRequired = true, IsCredential = true },
                    new() { Key = "DNSPodKeyTokenInsecure", Name = "Key Token", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DNSPodKeyToken")},
                    new() { Key = "DNSPodApiRoot", Name = "API Root", IsRequired = true, IsCredential = false, Value="https://api.dnspod.com" },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DNSPod",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DNSimple",
                Title = "DNSimple DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DNSimple/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DSTokenInsecure", Name = "Token", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DSToken")},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DNSimple",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DigitalOcean",
                Title = "DigitalOcean DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials (Personal Access Token)",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DOcean/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DOToken", Name = "Access Token", IsRequired = true, Description = "Personal Access Token", IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DOTokenSecure") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DOcean",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DeSEC",
                Title = "deSEC DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DeSEC/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DSTokenInsecure", Name = "Token", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DSCToken") },
                    new() { Key = "DSTTL", Name = "TTL", IsRequired = true, IsCredential = false, Type = OptionType.Integer, Value = "3600", ExtendedConfig= _paramAltKeyConfig.Replace("PARAMKEY","DSCTTL") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DeSEC",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.DomainOffensive",
                Title = "DomainOffensive DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/DomainOffensive/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DomOffTokenInsecure", Name = "Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DomOffToken") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=DomainOffensive",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Domeneshop",
                Title = "Domeneshop DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Domeneshop",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DomeneshopToken", Name = "Token", IsRequired = true, IsCredential = true },
                    new() { Key = "DomeneshopSecret", Name = "Secret", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Domeneshop",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Dreamhost",
                Title = "Dreamhost DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Dreamhost/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DreamhostApiKey", Name = "Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DreamhostApiKeySecure") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Dreamhost",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Dynu",
                Title = "Dynu DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Dynu/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DynuClientID", Name = "Client ID", IsRequired = true, IsCredential = true },
                    new() { Key = "DynuSecret", Name = "Secret", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DynuSecretSecure") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Dynu",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.EasyDNS",
                Title = "EasyDNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/EasyDNS/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "EDToken", Name = "Token", IsRequired = true, IsCredential = true },
                    new() { Key = "EDKey", Name = "Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","EDKeySecure") },
                    new() { Key = "EDUseSandbox", Name = "Use EasyDNS Sandbox API", Type= OptionType.Boolean,  Value="false", IsCredential=false, IsHidden=false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=EasyDNS",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.EuroDNSReseller",
                Title = "EuroDNS Reseller DNS API (using Posh-ACME)",
                Description = "Validates via EuroDNS reseller API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/EuroDNSReseller/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "EuroDNSAppId", Name = "App ID (X-APP-ID)", IsRequired = true, IsCredential = true },
                    new() { Key = "EuroDNSApiKey", Name = "API Key (X-API-KEY)", IsRequired = true, IsCredential = true, IsPassword = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=EuroDNSReseller;Credential=EuroDNSReseller_Creds,EuroDNSAppId,EuroDNSApiKey;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.GCloud",
                Title = "Google Cloud DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/GCloud/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "GCKeyFile", Name = "Key File Path", IsRequired = true, Description = "Full path to JSON account file", IsCredential = false },
                    new() { Key = "GCProjectId", Name = "Project IDs", IsRequired = false, Description = "Optional. Comma separated list of Project IDs to search for DNS zones. Defaults to the project in the key file. Include the key file project as well as any others you need.", IsCredential = false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=GCloud",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
               new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.GoogleDomains",
                Title = "Google Domains API (using Posh-ACME)",
                Description = "Validates via Google Domains DNS ACME Challenge API",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/GoogleDomains/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "RootDomain", Name = "Root Domain", IsRequired = true, IsCredential = false },
                    new() { Key = "AccessToken", Name = "Access Token", IsRequired = true, IsCredential = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=GoogleDomains;Credential=GDomCredential,RootDomain,AccessToken;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Gandi",
                Title = "Gandi DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Gandi/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "GandiTokenInsecure", Name = "Legacy API Key", IsRequired = false, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","GandiToken") },
                    new() { Key = "GandiPAT", Name = "Personal Access Token", IsRequired = false, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    new() { Key = "GandiApiBaseUrl", Name = "API Base URL", IsRequired = false, IsCredential = false, Value = "https://api.gandi.net/v5/livedns", Description = "Optional. Only change this if Gandi change their API URL." },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Gandi",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.GoDaddy",
                Title = "GoDaddy DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials. For Corporate/Brandsight, also set Customer ID.",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/GoDaddy/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "GDKey", Name = "API Key", IsRequired = true, IsCredential = true },
                    new() { Key = "GDSecretSecure", Name = "API Secret", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    new() { Key = "GDCustomerId", Name = "Customer ID", IsRequired = false, IsCredential = false, Description = "Optional Corporate/Brandsight Customer ID if applicable" },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=GoDaddy",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.GoDaddyV3",
                Title = "GoDaddy DNS API v3 (using Posh-ACME)",
                Description = "Validates via the GoDaddy v3 DNS API using a Personal Access Token",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/GoDaddyV3/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "GDPAT", Name = "Personal Access Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    new() { Key = "GDUseOTE", Name = "Use Test (OTE) Environment", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsHidden = false, IsCredential = false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=GoDaddyV3",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Hetzner",
                Title = "Hetzner DNS API (deprecated, using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Hetzner/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "HetznerTokenInsecure", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","HetznerToken")},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Hetzner",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.HetznerCloud",
                Title = "Hetzner Cloud DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/HetznerCloud/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "HCToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=HetznerCloud",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.HostingDE",
                Title = "Hosting.de DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/HostingDE/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "HDEToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=HostingDe",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false
            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.HostingNL",
                Title = "Hosting.nl DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/HostingNL/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "HNLToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=HostingNL",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false
            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.HostUp",
                Title = "HostUp DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/HostUp",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "HUToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=HostUp",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false
            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.HurricaneElectric",
                Title = "Hurricane Electric DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/HurricaneElectric/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    // HECredential is a PS Credential constructed from HEUsername and HEPassword
                    new() { Key = "HEUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "HEPassword", Name = "Password", IsRequired = true, IsCredential = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=HurricaneElectric;Credential=HECredential,HEUsername,HEPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.IBMSoftLayer",
                Title = "IBM Cloud/SoftLayer DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/IBMSoftLayer/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                      // IBMCredential is a PS Credential constructed from IBMUser and IBMKey
                    new() { Key = "IBMUser", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "IBMKey", Name = "Key", IsRequired = true, IsCredential = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=IBMSoftLayer;Credential=IBMCredential,IBMUser,IBMKey;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.ISPConfig",
                Title = "ISPConfig DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/ISPConfig/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    // IBCred is a PS Credential constructed from IBUsername and IBPassword
                    
                    new() { Key = "ISPConfigUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "ISPConfigPassword", Name = "Password", IsRequired = true, IsCredential = true, IsPassword=true },
                    new() { Key = "ISPConfigEndpoint", Name = "Server", IsRequired = true, IsCredential = false, Description="e.g. https://ispc.example.com:8080/remote/json.php"  },
                    new() { Key = "ISPConfigIgnoreCert", Name = "Skip Cert Validation", Type= OptionType.Boolean,  Value="true", IsCredential=false, IsHidden=false },

                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=ISPConfig;Credential=ISPConfigCredential,ISPConfigUsername,ISPConfigPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Infoblox",
                Title = "Infoblox DDI DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Infoblox/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    // IBCred is a PS Credential constructed from IBUsername and IBPassword
                    new() { Key = "IBServer", Name = "Server", IsRequired = true, IsCredential = false, Description="e.g. gridmaster.example.com"  },
                    new() { Key = "IBUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "IBPassword", Name = "Password", IsRequired = true, IsCredential = true, IsPassword=true },
                    new() { Key = "IBView", Name = "DNS View", IsRequired = true, IsCredential = false, Description="e.g. default", Value="default"},
                    new() { Key = "IBIgnoreCert", Name = "Skip Cert Validation", Type= OptionType.Boolean,  Value="true", IsCredential=false, IsHidden=false},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Infoblox;Credential=IBCred,IBUsername,IBPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
              new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Infomaniak",
                Title = "Infomaniak DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Infomaniak",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "InfomaniakToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Infomaniak;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.InfomaniakV2",
                Title = "Infomaniak DNS API v2 (using Posh-ACME)",
                Description = "Validates via the Infomaniak v2 DNS API. Requires an API token with the dns:read and dns:write scopes.",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/InfomaniakV2/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "InfomaniakToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=InfomaniakV2;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
             {
                 Id = "DNS01.API.PoshACME.INWX",
                 Title = "INWX API (using Posh-ACME)",
                 Description = "Validates via DNS API using credentials",
                 HelpUrl = "https://poshac.me/docs/latest/Plugins/INWX/",
                 PropagationDelaySeconds = DefaultPropagationDelay,
                 ProviderParameters =
                 [
                     new() { Key = "INWXUsername", Name = "API Username", IsRequired = true, IsCredential = true },
                     new() { Key = "INWXPassword", Name = "API Password", IsRequired = true, IsCredential = true, ExtendedConfig=_paramIsSecureStringConfig },
                     _defaultPropagationDelayParam
                 ],
                 ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                 Config = "Provider=Certify.Providers.DNS.PoshACME;Script=INWX",
                 HandlerType = ChallengeHandlerType.POWERSHELL,
                 IsTestModeSupported = false,

             },
              new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.IONOS",
                Title = "IONOS DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/IONOS",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "IONOSKeyPrefix", Name = "API Public Prefix", IsRequired = true, IsCredential = true },
                    new() { Key = "IONOSKeySecret", Name = "API Secret", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=IONOS;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
             new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.LeaseWeb",
                Title = "Leaseweb DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/LeaseWeb/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "LSWApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=LeaseWeb",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Linode",
                Title = "Linode DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Linode/",
                PropagationDelaySeconds = 1020,
                ProviderParameters =
                [
                    new() { Key = "LITokenInsecure", Name = "Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","LIToken") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Linode",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Loopia",
                Title = "Loopia DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Loopia/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "LoopiaUser", Name = "API Username", IsRequired = true, IsCredential = true },
                    new() { Key = "LoopiaPassInsecure", Name = "API User Password", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","LoopiaPass") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Loopia",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.LuaDns",
                Title = "LuaDns API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/LuaDns/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                     // LuaCredential is a PS Credential constructed from LuaUsername and LuaPassword
                    new() { Key = "LuaUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "LuaPassword", Name = "API Token", IsRequired = true, IsCredential = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=LuaDns;Credential=LuaCredential,LuaUsername,LuaPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.MijnHost",
                Title = "mijn.host DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/MijnHost/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "MijnHostApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=MijnHost",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.NameCheap",
                Title = "Namecheap DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Namecheap/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "NCUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "NCApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Namecheap",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.NameSilo",
                Title = "NameSilo DNS API (using Posh-ACME)",
                Description = "Validates via NameSilo DNS API using API key. Note that NameSilo requires a large (15min) propagation delay.",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/NameSilo/",
                PropagationDelaySeconds = 900,
                ProviderParameters =
                [
                    new() { Key = "NameSiloKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=NameSilo",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.NameCom",
                Title = "name.com DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/NameCom/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "NameComUserName", Name = "API Username", IsRequired = true, IsCredential = true },
                    new() { Key = "NameComToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","NameComTokenSecure") },
                    new() { Key = "NameComUseTestEnv", Name = "Use Test Environment", IsRequired = true, Value="false", Type= OptionType.Boolean, IsHidden=true, IsCredential=false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=NameCom",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.NS1",
                Title = "NS1 DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/NS1/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "NS1KeyInsecure", Name = "Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","NS1Key") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=NS1",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.PointDNS",
                Title = "PointDNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/PointDNS/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "PDUser", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "PDKeyInsecure", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","PDKey") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=PointDNS",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Porkbun",
                Title = "Porkbun API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Porkbun/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "PorkbunAPIKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig=_paramIsSecureStringConfig },
                    new() { Key = "PorkbunSecret", Name = "API Secret", IsRequired = true, IsCredential = true, ExtendedConfig=_paramIsSecureStringConfig },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Porkbun",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.PowerDNS",
                Title = "PowerDNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/PowerDNS/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "PowerDNSApiHost", Name = "API Host", IsRequired = true, IsCredential = false, Description="e.g. pdns.example.com (no http:// etc)" },
                    new() { Key = "PowerDNSApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    new() { Key = "PowerDNSUseTLS", Name = "Use TLS", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsCredential = false, Description = "Enable when using an HTTPS reverse proxy in front of PowerDNS." },
                    new() { Key = "PowerDNSPort", Name = "API Port", IsRequired = false, Value = "8081", IsCredential = false, Description = "Optional port override. Use 443 when connecting via HTTPS reverse proxy." },
                    new() { Key = "PowerDNSServerName", Name = "Server Name", IsRequired = false, Value = "localhost", IsCredential = false, Description = "Optional PowerDNS server name path segment. Default is localhost." },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=PowerDNS",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Rackspace",
                Title = "Rackspace Cloud DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Rackspace/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "RSUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "RSApiKeyInsecure", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","RSApiKey") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Rackspace",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.RFC2136",
                Title = "RFC2136 with nsupdate as DNS API (using Posh-ACME)",
                Description = "Validates via nsupdate, using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/RFC2136/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "DDNSNameserver", Name = "Nameserver", IsRequired = true, IsCredential = false, Description="e.g. ns.example.com" },
                    new() { Key = "DDNSExePath", Name = "Path to nsupdate exe", IsRequired = true, IsCredential = false, Description="e.g. C:\\BIND\\nsupdate.exe" },
                    new() { Key = "DDNSPort", Name = "DDNS Port", IsRequired = false, IsCredential = false, Description="e.g. 53 (optional)" },
                    new() { Key = "DDNSKeyType", Name = "Key Type", IsRequired = true, IsCredential = false, Value="hmac-sha256", OptionsList="hmac-md5;hmac-sha1;hmac-sha224;hmac-sha256;hmac-sha384;hmac-sha512"},
                    new() { Key = "DDNSKeyName", Name = "Key Name", IsRequired = true, IsCredential = true, Description="e.g. mykey" },
                    new() { Key = "DDNSKeyValueInsecure", Name = "DDNS Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","DDNSKeyValue") },
                    new() { Key = "DDNSZone", Name = "DDNS Zone", IsRequired = false, IsCredential = false, Description="e.g. myzone.domain.net (optional)" },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=RFC2136",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Selectel",
                Title = "Selectel DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Selectel/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "SelectelAdminTokenInsecure", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","SelectelAdminToken") },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Selectel",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.SimpleDNSPlus",
                Title = "SimpleDNSPlus DNS API (using Posh-ACME)",
                Description = "Validates via Simple DNS Plus HTTP API (v2). Leave credentials blank for anonymous access.",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/SimpleDNSPlus/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    // SdnsCred is a PS Credential constructed from SdnsUsername and SdnsPassword
                    new() { Key = "SdnsApiRoot", Name = "API Root URL", IsRequired = true, IsCredential = false, Description = "e.g. https://dns.example.com:8053/v2 or http://dns.example.com:8053/v2" },
                    new() { Key = "SdnsUsername", Name = "Username", IsRequired = false, IsCredential = true, Description = "Optional. Leave blank for anonymous API access." },
                    new() { Key = "SdnsPassword", Name = "Password", IsRequired = false, IsCredential = true, IsPassword = true },
                    new() { Key = "SdnsIgnoreCert", Name = "Ignore Certificate Errors", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsCredential = false, Description = "Enable if the Simple DNS Plus server uses a self-signed TLS certificate." },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=SimpleDNSPlus;Credential=SdnsCred,SdnsUsername,SdnsPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Simply",
                Title = "Simply.com DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/SimplyCom/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "SimplyAccount", Name = "Account", IsRequired = true, IsCredential = true, Description="e.g. S123456"},
                    new() { Key = "SimplyAPIKeyInsecure", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","SimplyAPIKey")},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=SimplyCom",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Spaceship",
                Title = "Spaceship DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Spaceship/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    // SpaceshipCredential is a PS Credential constructed from SpaceshipAPIKey and SpaceshipAPISecret
                    new() { Key = "SpaceshipAPIKey", Name = "API Key", IsRequired = true, IsCredential = true },
                    new() { Key = "SpaceshipAPISecret", Name = "API Secret", IsRequired = true, IsCredential = true, IsPassword = true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Spaceship;Credential=SpaceshipCredential,SpaceshipAPIKey,SpaceshipAPISecret;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Technitium",
                Title = "Technitium DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Technitium/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "TechnitiumToken", Name = "API Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig },
                    new() { Key = "TechnitiumServer", Name = "Server", IsRequired = true, IsCredential = false, Description = "e.g. dns.example.com:5380" },
                    new() { Key = "TechnitiumProtocol", Name = "Protocol", IsRequired = false, IsCredential = false, Value = "https", OptionsList = "https;http", Type = OptionType.Select },
                    new() { Key = "TechnitiumTTL", Name = "TTL", IsRequired = false, IsCredential = false, Type = OptionType.Integer, Value = "3600" },
                    new() { Key = "TechnitiumIgnoreCert", Name = "Ignore Certificate Errors", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsCredential = false, IsHidden = false },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Technitium",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.TencentDNS",
                Title = "Tencent DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/TencentDNS/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "TencentKeyId", Name = "Key ID", IsRequired = true, IsCredential = true },
                    new() { Key = "TencentSecret", Name = "Secret", IsRequired = true, IsCredential = true, ExtendedConfig=  _paramIsSecureStringConfig},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=TencentDNS;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.TotalUptime",
                Title = "TotalUptime Cloud DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/TotalUptime/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    // PS Credential constructed from Username and Password
                    new() { Key = "TotalUptimeUsername", Name = "API Username", IsRequired = true, IsCredential = true },
                    new() { Key = "TotalUptimePassword", Name = "API Password", IsRequired = true, IsCredential = true, IsPassword=true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=TotalUptime;Credential=TotalUptimeCredential,TotalUptimeUsername,TotalUptimePassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.UKFast",
                Title = "UKFast DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/UKFast/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "UKFastApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig= _paramIsSecureStringConfig},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=UKFast",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,
            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Windows",
                Title = "Microsoft DNS (using Posh-ACME)",
                Description = "Validates via a Microsoft (Windows) DNS server. Requires the DnsServer PowerShell module (RSAT DNS Server tools) on this machine.",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Windows/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "WinServer", Name = "DNS Server", IsRequired = true, IsCredential = false, Description = "Hostname or IP of the DNS server, e.g. dns1.example.com" },
                    new() { Key = "WinUsername", Name = "User Name", IsRequired = false, IsCredential = true, Description = "Optional. Leave blank to connect as the identity this service is running as." },
                    new() { Key = "WinPassword", Name = "Password", IsRequired = false, IsCredential = true, IsPassword = true },
                    new() { Key = "WinUseSSL", Name = "Connect using SSL", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsCredential = false },
                    new() { Key = "WinSkipCACheck", Name = "Skip Certificate Checks", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsCredential = false },
                    new() { Key = "WinNoCimSession", Name = "Do Not Use CIM Session", IsRequired = false, Value = "false", Type = OptionType.Boolean, IsCredential = false, Description = "Use the local DnsServer module directly instead of connecting via PowerShell remoting" },
                    new() { Key = "WinZoneScope", Name = "Zone Scope", IsRequired = false, IsCredential = false, Description = "Optional. Zone scope name for split-brain DNS, e.g. external" },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Windows;Credential=WinCred,WinUsername,WinPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Yandex",
                Title = "Yandex DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Yandex/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "YDAdminTokenInsecure", Name = "Token", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","YDAdminToken")},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Yandex",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Zonomi",
                Title = "Zonomi DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Zonomi/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "ZonomiApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","ZonomiKey")},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Zonomi",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.ZoneEdit",
                Title = "ZoneEdit DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/ZoneEdit/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "ZEUsername", Name = "Username", IsRequired = true, IsCredential = true },
                    new() { Key = "Domain", Name = "Domain", IsRequired = true, IsCredential = true },
                    new() { Key = "DomainToken", Name = "Domain Token", IsRequired = true, IsCredential = true, IsPassword=true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=ZoneEdit;Credential=ZEDynCredential,Domain,DomainToken;", // construct ZEDynCredential from Domain and DomainToken
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.RimuHosting",
                Title = "Rimu Hosting DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Zonomi/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "ZonomiApiKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringAltKeyConfig.Replace("PARAMKEY","ZonomiKey") },
                    new() { Key = "ZonomiApiUrl", Name = "API Url", IsRequired = true, IsCredential = false, Value="https://rimuhosting.com/dns/dyndns.jsp" },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Zonomi", // this uses the same plugin as Zonomi because they share the same API
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.WEDOS",
                Title = "WEDOS DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/WEDOS/",
                PropagationDelaySeconds = 600,
                ProviderParameters =
                [
                    new() { Key = "WEDOSUsername", Name = "API Username", IsRequired = true, IsCredential = true },
                    new() { Key = "WEDOSPassword", Name = "API Password", IsRequired = true, IsCredential = true, IsPassword=true },
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=WEDOS;Credential=WedosCredential,WEDOSUsername,WEDOSPassword;",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
            new ChallengeProviderDefinition
            {
                Id = "DNS01.API.PoshACME.Zilore",
                Title = "Zilore DNS API (using Posh-ACME)",
                Description = "Validates via DNS API using credentials",
                HelpUrl = "https://poshac.me/docs/latest/Plugins/Zilore/",
                PropagationDelaySeconds = DefaultPropagationDelay,
                ProviderParameters =
                [
                    new() { Key = "ZiloreKey", Name = "API Key", IsRequired = true, IsCredential = true, ExtendedConfig = _paramIsSecureStringConfig},
                    _defaultPropagationDelayParam
                ],
                ChallengeType = Models.SupportedChallengeTypes.CHALLENGE_TYPE_DNS,
                Config = "Provider=Certify.Providers.DNS.PoshACME;Script=Zilore",
                HandlerType = ChallengeHandlerType.POWERSHELL,
                IsTestModeSupported = false,

            },
        ];

        public DnsProviderPoshACME(string scriptPath, string scriptExecutionPolicy, bool enableDebug)
        {
            _scriptExecutionPolicy = scriptExecutionPolicy;

            if (scriptPath != null)
            {
                _poshAcmeScriptPath = scriptPath;
            }

            this._enableDebug = enableDebug;
        }

        private string FormatParamKeyValue(ProviderParameter parameterDefinition, KeyValuePair<string, string> paramKeyValue)
        {
            if (parameterDefinition == null)
            {
                return "";
            }

            var val = paramKeyValue.Value;
            var key = paramKeyValue.Key?.Trim() ?? parameterDefinition.Key?.Trim();

            if (paramKeyValue.Value == null)
            {
                // use default 
                val = parameterDefinition.Value;
            }

            if (val == null)
            {
                return null;
            }

            if (parameterDefinition.Type == OptionType.Boolean)
            {
                if (val == "on")
                {
                    val = "true";
                }

                if (val == "off")
                {
                    val = "false";
                }

                // boolean
                return key + "=" + (bool.Parse(val) == true ? "$true" : "$false");
            }
            else if (parameterDefinition.Type == OptionType.Integer)
            {
                // integer
                return key + "=" + val + "";
            }
            else
            {
                if (val.Contains("ConvertTo") || val.Contains("New-Object"))
                {
                    // raw converted object e.g. param=(ConvertTo-Something)
                    return key + "=" + val;
                }
                else
                {
                    // string
                    return key + "='" + val.Replace("'", "''") + "'";
                }
            }
        }

        public class ExtendedParamConfig
        {
            /// <summary>
            /// if true, param represents a secure string in powershell so should be converted
            /// </summary>
            public bool IsSecureString { get; set; }

            /// <summary>
            /// when parameter has migrated to a different name or a secure string with a different parameter name
            /// </summary>
            public string AltParamKey { get; set; }
        }

        private string PrepareScript(string action, string recordName, string recordValue)
        {
            var config = DelegateProviderDefinition.Config.Split(';');

            var script = config.FirstOrDefault(c => c.StartsWith("Script="))?.Split('=')[1];

            // get powershell credential fields spec if used, e.g MyCredentials=MyUsername,MyPassword - only used for some providers
            var psCredentialSpec = config.FirstOrDefault(c => c.StartsWith("Credential="))?.Split('=')[1].Split(',');

            var scriptFile = Path.Combine(_poshAcmeScriptPath, "Plugins", script);

            var wrapper = $" $PoshACMERoot = \"{_poshAcmeScriptPath}\" \r\n";
            // Only enable insecure redirects when the provider definition requires it (currently DMEasy)
            if (DelegateProviderDefinition?.AllowInsecureRedirect == true)
            {
                wrapper += " $AllowInsecureRedirect = $true \r\n";
            }

            wrapper += File.ReadAllText(Path.Combine(_poshAcmeScriptPath, "Posh-ACME-Wrapper.ps1"));

            var scriptContent = wrapper + "\r\n. \"" + scriptFile + ".ps1\" \r\n";

            KeyValuePair<string, string> GetMostSpecificParameterValue(ProviderParameter s)
            {
                if (s == null)
                {
                    return default;
                }

                ExtendedParamConfig cfg = null;
                if (s.ExtendedConfig != null)
                {
                    // if we have extended cofig we will need to check if parameter key has been renamed or become a secure string etc
                    cfg = Newtonsoft.Json.JsonConvert.DeserializeObject<ExtendedParamConfig>(s.ExtendedConfig);
                }

                // check if we have a parameter value in our configuration for this key, we also need to allow for old stored keys incorrectly having whitespace
                if (_parameters?.Keys.Any(k => k.Trim() == s.Key.Trim()) == true)
                {
                    var pa = _parameters.FirstOrDefault(p => p.Key.Trim() == s.Key.Trim());

                    // return parameter value key-pair, using alt key name if present
                    return new KeyValuePair<string, string>(cfg?.AltParamKey.Trim() ?? s.Key.Trim(), pa.Value);
                }
                else if (_credentials?.Keys.Any(k => k.Trim() == s.Key.Trim()) == true)
                {

                    if (cfg != null)
                    {
                        // convert credentials to secure string if required
                        if (cfg.IsSecureString == true)
                        {
                            // check if we have a credential value in our configuration for this key
                            var originalCredential = _credentials.FirstOrDefault(c => c.Key.Trim() == s.Key.Trim());
                            if (originalCredential.Value != null)
                            {
                                var escapedCred = originalCredential.Value?.Replace("'", "''");
                                var kv = new KeyValuePair<string, string>(cfg.AltParamKey ?? s.Key.Trim(), $"(ConvertTo-SecureString '{escapedCred}' -asPlainText -force)");
                                return kv;
                            }
                        }
                        else if (cfg.AltParamKey != null)
                        {
                            //migrate raw credential to new parameter name
                            var cred = _credentials.FirstOrDefault(c => c.Key.Trim() == s.Key.Trim());
                            return new KeyValuePair<string, string>(cfg.AltParamKey, cred.Value);
                        }
                    }

                    // by default return credential value in our configuration for this key
                    return _credentials.FirstOrDefault(c => c.Key.Trim() == s.Key.Trim());
                }
                else
                {
                    // use the default value for this parameter if we have no other value in our config
                    return new KeyValuePair<string, string>(s.Key.Trim(), s.Value);
                }
            }

            // arrange params and credentials into one ordered set of arguments
            var allArgumentKV = DelegateProviderDefinition
                      .ProviderParameters
                      .Where(p => p.Key != "propagationdelay")
                      .Select(p => new { Param = p, KV = GetMostSpecificParameterValue(p) })
                      .ToList();

            // if using PSCredential, convert legacy plaintext individual credentials to primary credential argument
            if (psCredentialSpec?.Length >= 3)
            {
                var credKey = psCredentialSpec[0];
                var credUser = allArgumentKV.FirstOrDefault(a => a.KV.Key == psCredentialSpec[1]).KV.Value;
                var credPwd = allArgumentKV.FirstOrDefault(a => a.KV.Key == psCredentialSpec[2]).KV.Value;

                // remove username/pwd from our list of used arguments as it will now be provided as a combined credential instead
                allArgumentKV.RemoveAll(a => a.KV.Key == psCredentialSpec[1]);
                allArgumentKV.RemoveAll(a => a.KV.Key == psCredentialSpec[2]);

                // a PSCredential can't be constructed without a username, so where the credential is optional
                // (e.g. the Windows plugin using the identity of the current process) we omit the argument entirely
                if (!string.IsNullOrEmpty(credUser))
                {
                    var credPSCredentials = $"(New-Object System.Management.Automation.PSCredential ('{credUser.Replace("'", "''")}', (ConvertTo-SecureString '{credPwd?.Replace("'", "''")}' -asPlainText -force)))";

                    allArgumentKV.Add(new { Param = new ProviderParameter { Key = credKey }, KV = new KeyValuePair<string, string>(credKey, credPSCredentials) });
                }
            }

            var formattedArgumentValues = allArgumentKV
                .Select(p => FormatParamKeyValue(p.Param, p.KV))
                .Where(i => i != null);

            var args = string.Join("; ", formattedArgumentValues.ToArray());

            scriptContent += " $PluginArgs= @{" + args + "} \r\n";

            if (_enableDebug)
            {
                scriptContent += " $DebugPreference = \"Continue\" \r\n";
            }

            scriptContent += $"{action} -RecordName '{recordName}' -TxtValue '{recordValue}' @PluginArgs \r\n";

            // commit pending changes, as Posh-ACME does after add/remove. Some plugins only stage changes in Add/Remove (e.g. EuroDNSReseller, WEDOS)
            scriptContent += " Save-DnsTxt @PluginArgs \r\n";

            return scriptContent;
        }

        public async Task<ActionResult> CreateRecord(DnsRecord request)
        {
            var scriptContent = PrepareScript("Add-DnsTxt", request.RecordName, request.RecordValue);

            var objParams = _parameters.ToDictionary(p => p.Key, p => p.Value as object);

            return await PowerShellManager.RunScript(new PowerShellScriptSettings
            {
                PowerShellExecutionPolicy = _scriptExecutionPolicy,
                Parameters = objParams,
                ScriptContent = scriptContent,
                IgnoredCommandExceptions = ignoredCommandExceptions,
                ExecutionMode = PowerShellExecutionMode.InProcess,
                VerboseStreamLogging = _enableDebug
            });
        }

        public async Task<ActionResult> DeleteRecord(DnsRecord request)
        {
            var scriptContent = PrepareScript("Remove-DnsTxt", request.RecordName, request.RecordValue);

            var objParams = _parameters.ToDictionary(p => p.Key, p => p.Value as object);

            return await PowerShellManager.RunScript(new PowerShellScriptSettings
            {
                PowerShellExecutionPolicy = _scriptExecutionPolicy,
                Parameters = objParams,
                ScriptContent = scriptContent,
                IgnoredCommandExceptions = ignoredCommandExceptions,
                ExecutionMode = PowerShellExecutionMode.InProcess,
                VerboseStreamLogging = _enableDebug
            });
        }

        Task<List<DnsZone>> IDnsProvider.GetZones() => Task.FromResult(new List<DnsZone>());

        Task<bool> IDnsProvider.InitProvider(Dictionary<string, string> credentials, Dictionary<string, string> parameters, IHttpClientProvider clientProvider, ILog log)
        {
            _log = log;

            _credentials = credentials;
            _parameters = parameters;

            if (parameters?.ContainsKey("propagationdelay") == true)
            {
                if (int.TryParse(parameters["propagationdelay"], out var customPropDelay))
                {
                    _customPropagationDelay = customPropDelay;
                }
            }

            return Task.FromResult(true);
        }

        Task<ActionResult> IDnsProvider.Test() => Task.FromResult(new ActionResult
        {
            IsSuccess = true,
            Message = "Test skipped for DNS updates via Posh-ACME. No test available."
        });
    }
}
