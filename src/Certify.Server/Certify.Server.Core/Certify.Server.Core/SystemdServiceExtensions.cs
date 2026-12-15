#nullable enable
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Logging.Console;

namespace Certify.Server.Core
{
    /// <summary>
    /// Configures Linux systemd hosting integration (ready/stopping notifications and journal log formatting).
    /// </summary>
    public static class SystemdServiceExtensions
    {
        /// <summary>
        /// Registers systemd host lifetime and notification support when running under systemd on Linux.
        /// </summary>
        /// <remarks>
        /// <see cref="SystemdHostBuilderExtensions.AddSystemd"/> only activates when <see cref="SystemdHelpers.IsSystemdService"/>
        /// returns <see langword="true"/>, which inspects <c>/proc/&lt;ppid&gt;/comm</c> for <c>systemd</c> when PID != 1 and ignores
        /// <c>NOTIFY_SOCKET</c>. On hosts where <c>/proc</c> is mounted with <c>hidepid</c>, <c>ProtectProc=invisible</c> is set,
        /// or PID 1 has a different comm name, <see cref="SystemdHelpers.IsSystemdService"/> silently returns <see langword="false"/>
        /// and <c>READY=1</c> is never sent, causing <c>Type=notify</c> units to time out. Falling back to <c>NOTIFY_SOCKET</c>
        /// ensures <see cref="SystemdLifetime"/> still activates in those environments.
        /// </remarks>
        public static IServiceCollection AddCertifySystemd(this IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            if (!OperatingSystem.IsLinux())
            {
                return services;
            }

            if (SystemdHelpers.IsSystemdService())
            {
                return services.AddSystemd();
            }

            if (ShouldUseSystemdFallback(isLinux: true, isSystemdService: false, Environment.GetEnvironmentVariable("NOTIFY_SOCKET")))
            {
                RegisterSystemdLifetime(services);
            }

            return services;
        }

        internal static bool ShouldUseSystemdFallback(bool isLinux, bool isSystemdService, string? notifySocket) =>
            isLinux && !isSystemdService && !string.IsNullOrWhiteSpace(notifySocket);

        internal static void RegisterSystemdLifetime(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            services.Configure<ConsoleLoggerOptions>(options =>
            {
                options.FormatterName = ConsoleFormatterNames.Systemd;
            });
            services.AddSingleton<ISystemdNotifier, SystemdNotifier>();
            services.AddSingleton<IHostLifetime, SystemdLifetime>();
        }
    }
}
