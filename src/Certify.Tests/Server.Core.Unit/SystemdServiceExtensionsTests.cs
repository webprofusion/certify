using Certify.Server.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Server.Core.Unit
{
    [TestClass]
    public class SystemdServiceExtensionsTests
    {
        [TestMethod]
        [DataRow(true, false, "/run/systemd/notify", true)]
        [DataRow(true, false, "@/run/systemd/notify", true)]
        [DataRow(true, true, "/run/systemd/notify", false)]
        [DataRow(true, false, null, false)]
        [DataRow(true, false, "", false)]
        [DataRow(true, false, "   ", false)]
        [DataRow(false, false, "/run/systemd/notify", false)]
        public void ShouldUseSystemdFallback_MatchesExpectedConditions(
            bool isLinux,
            bool isSystemdService,
            string notifySocket,
            bool expected)
        {
            var result = SystemdServiceExtensions.ShouldUseSystemdFallback(isLinux, isSystemdService, notifySocket);

            Assert.AreEqual(expected, result);
        }

        [TestMethod]
        public void RegisterSystemdLifetime_OverridesConsoleLifetimeAndConfiguresSystemdLogging()
        {
            var builder = WebApplication.CreateBuilder();

            SystemdServiceExtensions.RegisterSystemdLifetime(builder.Services);

            using var app = builder.Build();
            var lifetime = app.Services.GetRequiredService<IHostLifetime>();
            var notifier = app.Services.GetRequiredService<ISystemdNotifier>();
            var consoleOptions = app.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value;

            Assert.IsInstanceOfType<SystemdLifetime>(lifetime);
            Assert.IsInstanceOfType<SystemdNotifier>(notifier);
            Assert.AreEqual(ConsoleFormatterNames.Systemd, consoleOptions.FormatterName);
        }
    }
}
