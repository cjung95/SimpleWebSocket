// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;

namespace Jung.SimpleWebSocket.IntegrationTests
{
    /// <summary>
    /// Runs the soak test. It needs no input, so it can run unattended. See <see cref="SoakTest"/> for the settings.
    /// </summary>
    public class Program
    {
        /// <summary>
        /// Main entry point for the application.
        /// </summary>
        /// <returns>0 when the run was flat, 1 when a metric grew or the test could not run.</returns>
        public static async Task<int> Main()
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Warning()
                .WriteTo.File($"soak-{DateTime.Now:yyyyMMdd-HHmmss}.log")
                .WriteTo.Console(Serilog.Events.LogEventLevel.Warning, outputTemplate: "{Level:u3}: {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            using var loggerFactory = new SerilogLoggerFactory(Log.Logger, dispose: true);
            var logger = loggerFactory.CreateLogger<SoakTest>();

            try
            {
                await new SoakTest(logger).RunAsync();
                return Environment.ExitCode;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "The soak test failed.");
                return 1;
            }
        }
    }
}
