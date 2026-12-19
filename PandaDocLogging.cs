using System;
using Microsoft.Extensions.Logging;

namespace PandaDocDotNetSDK
{

    /// <summary>Structured logging for <see cref="PandaDocClientOptions.LoggerFactory"/>.</summary>
    public static class PandaDocLogging
    {

        /// <summary>The logger category every PandaDoc client writes to.</summary>
        public const string Category = "PandaDoc.Client";

        private static readonly Action<ILogger, string, string, PandaDocOutcomeKind, int?, int, double, Exception?> CallFinished =
            LoggerMessage.Define<string, string, PandaDocOutcomeKind, int?, int, double>(
                LogLevel.Debug,
                new EventId(1, "PandaDocCall"),
                "PandaDoc {Method} {Operation} finished {Kind} status {StatusCode} after {Attempts} attempt(s) in {ElapsedMs} ms");

        private static readonly Action<ILogger, string, string, PandaDocOutcomeKind, int?, int, double, Exception?> CallFailed =
            LoggerMessage.Define<string, string, PandaDocOutcomeKind, int?, int, double>(
                LogLevel.Warning,
                new EventId(2, "PandaDocCallFailed"),
                "PandaDoc {Method} {Operation} failed {Kind} status {StatusCode} after {Attempts} attempt(s) in {ElapsedMs} ms");

        private static readonly Action<ILogger, string, string, int, int, int?, double, Exception?> Retrying =
            LoggerMessage.Define<string, string, int, int, int?, double>(
                LogLevel.Information,
                new EventId(3, "PandaDocRetry"),
                "PandaDoc {Method} {Path} retry {Attempt} of {MaxAttempts} after status {StatusCode}, waiting {DelayMs} ms");

        /// <summary>
        /// Chains logging in front of the existing <see cref="PandaDocClientOptions.OnCall"/> and <see cref="PandaDocClientOptions.OnRetry"/> callbacks.
        /// Runs once, on the client's private copy, before it is frozen.
        /// </summary>
        internal static void Attach(PandaDocClientOptions options)
        {
            var factory = options.LoggerFactory;
            if (factory == null)
            {
                return;
            }

            var logger = factory.CreateLogger(Category);
            var call = options.OnCall;
            options.OnCall = notice =>
            {
                try
                {
                    var failed = notice.Kind != PandaDocOutcomeKind.Succeeded;
                    var level = failed ? LogLevel.Warning : LogLevel.Debug;
                    if (logger.IsEnabled(level))
                    {
                        var write = failed ? CallFailed : CallFinished;
                        write(logger, notice.Method, notice.Operation, notice.Kind, notice.StatusCode, notice.Attempts, notice.Elapsed.TotalMilliseconds, null);
                    }
                }
                catch (Exception)
                {
                    // A logging provider failure never fails the call.
                }

                call?.Invoke(notice);
            };

            var retry = options.OnRetry;
            options.OnRetry = notice =>
            {
                try
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        Retrying(logger, notice.Method, notice.Path, notice.Attempt, notice.MaxAttempts, notice.StatusCode, notice.Delay.TotalMilliseconds, null);
                    }
                }
                catch (Exception)
                {
                    // A logging provider failure never fails the call.
                }

                retry?.Invoke(notice);
            };
        }

    }

}
