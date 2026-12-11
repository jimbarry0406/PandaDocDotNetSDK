using System;
using System.Net.Http;
using System.Threading;

namespace PandaDocDotNetSDK
{

    public readonly struct PandaDocAdmission
    {

        public PandaDocAdmission(TimeSpan delay, bool paused)
        {
            Delay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
            Paused = paused;
        }

        public TimeSpan Delay { get; }

        public bool Paused { get; }

    }

    public partial class PandaDocClient
    {

        /// <summary>
        /// Estimates the quota wait a new call would see. It does not send, take a slot, or change the circuit.
        /// It does not include the local in-flight queue. A template create peeks at the PDF quota because the body is not available yet.
        /// The number is stale as soon as another caller takes the slot.
        /// </summary>
        public PandaDocAdmission PeekAdmission(HttpMethod method, string path, string? mediaType = null)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            if (!IsAbsolutePath(path))
            {
                throw new ArgumentException("An absolute path is required.", nameof(path));
            }

            Uri address;
            try
            {
                address = new Uri("https://api.pandadoc.com" + path, UriKind.Absolute);
            }
            catch (UriFormatException ex)
            {
                throw new ArgumentException("An absolute path is required.", nameof(path), ex);
            }

            using var request = new HttpRequestMessage(method, address);
            Stamp(request, CaptureAuthorization());

            var budget = PandaDocRateBudget.Select(method.Method, path, mediaType, null, Options.Environment);
            if (Options.RequestsPerMinuteOverride != null)
            {
                budget = new PandaDocRateBudget(budget.Bucket, Options.RequestsPerMinuteOverride.Value);
            }

            // No side effects: a disposed client or one without an identity yet must not create or configure shared state.
            if (Volatile.Read(ref _disposed) != 0
                || string.Equals(PandaDocRateGate.Credential(request), PandaDocRateGate.AnonymousCredential, StringComparison.Ordinal))
            {
                return new PandaDocAdmission(TimeSpan.Zero, false);
            }

            var gate = PandaDocRateGate.Shared(request);
            return gate.Peek(
                budget.Bucket,
                budget.RequestsPerMinute,
                TimeSpan.FromSeconds(PandaDocPublishedLimits.WindowSeconds),
                Options.CircuitFailureThreshold,
                Options.CircuitBreakDuration);
        }

        private static bool IsAbsolutePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || path[0] != '/')
            {
                return false;
            }

            if (path.Length > 1 && path[1] == '/')
            {
                return false;
            }

            foreach (var character in path)
            {
                if (character is '?' or '#' or '\\' or '@' || char.IsWhiteSpace(character) || char.IsControl(character))
                {
                    return false;
                }
            }

            return true;
        }

    }

}
