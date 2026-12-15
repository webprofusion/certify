#nullable enable
using Certify.Models;

namespace Certify.Server.Core
{
    /// <summary>
    /// Registers process-wide last-resort exception handlers shared by the agent service and hub service hosts.
    /// </summary>
    public static class ServiceProcessDiagnostics
    {
        private static int _registered;

        /// <summary>
        /// Attaches <see cref="AppDomain.UnhandledException"/> and <see cref="TaskScheduler.UnobservedTaskException"/>
        /// handlers once per process so fatal crashes and unobserved task failures are recorded to
        /// <c>logs/unhandled_exceptions.log</c> and unobserved task exceptions are marked observed.
        /// </summary>
        public static void RegisterGlobalExceptionHandlers(string? serviceName = null)
        {
            if (Interlocked.Exchange(ref _registered, 1) != 0)
            {
                return;
            }

            var prefix = string.IsNullOrWhiteSpace(serviceName) ? string.Empty : $"[{serviceName}] ";

            // Last-resort diagnostics: if any exception ever escapes to this point the process is about to be
            // terminated by the runtime, so log full exception details before that happens. Without this, a crash
            // only shows up as a generic "unhandled exception" Application Error in the Windows Event Log with no
            // further detail.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                WriteLogLine($"{DateTime.Now}: {prefix}IsTerminating={e.IsTerminating} : {e.ExceptionObject}");
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                WriteLogLine($"{DateTime.Now}: {prefix}Unobserved Task Exception : {e.Exception}");
                e.SetObserved();
            };
        }

        private static void WriteLogLine(string message)
        {
            try
            {
                var logPath = EnvironmentUtil.EnsuredAppDataPath("logs");
                File.AppendAllText(Path.Combine(logPath, "unhandled_exceptions.log"), $"{message}\r\n");
            }
            catch
            {
                // best effort only, never throw from within a global exception handler
            }
        }
    }
}
