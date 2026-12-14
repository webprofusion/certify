namespace Certify.Server.Hub.Api.Middleware
{
    /// <summary>
    /// Optional HTTP Strict Transport Security (HSTS) header, configured under an Hsts section. Off by default: the hub
    /// listens on plain http unless an https endpoint is configured, and HSTS applies to every port on the host name,
    /// so turning it on while the UI is still used over http would make browsers refuse to load it.
    ///
    /// The header is only sent on https requests, and not for localhost. Where a reverse proxy terminates TLS the hub
    /// only sees http requests, so the proxy has to send the header instead.
    /// </summary>
    public static class HstsExtension
    {
        private const string ConfigSection = "Hsts";

        /// <summary>
        /// Registers the HSTS options (max age, includeSubDomains, preload) from configuration.
        /// </summary>
        public static IServiceCollection AddHubHsts(this IServiceCollection services, IConfiguration config)
        {
            var section = config.GetSection(ConfigSection);

            return services.AddHsts(options =>
            {
                // 0 is allowed, as it tells browsers to forget a previously sent policy
                options.MaxAge = TimeSpan.FromDays(Math.Max(0, section.GetValue<int?>("maxAgeDays") ?? 365));
                options.IncludeSubDomains = section.GetValue<bool?>("includeSubDomains") ?? false;
                options.Preload = section.GetValue<bool?>("preload") ?? false;
            });
        }

        /// <summary>
        /// Adds the HSTS middleware when Hsts:enabled is true. Read at startup, so a change needs a service restart.
        /// </summary>
        public static IApplicationBuilder UseHubHsts(this IApplicationBuilder app, IConfiguration config)
        {
            if (config.GetSection(ConfigSection).GetValue<bool?>("enabled") == true)
            {
                app.UseHsts();
            }

            return app;
        }
    }
}
