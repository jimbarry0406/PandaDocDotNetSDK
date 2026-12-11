using System;

namespace PandaDocDotNetSDK
{

    /// <summary>Pacing, retry, circuit, hold, and telemetry settings.</summary>
    public sealed partial class PandaDocClientOptions
    {

        /// <summary>Default for <see cref="MaxErrorBodyBytes"/>: 64 KiB.</summary>
        public const int DefaultMaxErrorBodyBytes = 64 * 1024;

        /// <summary>Default for <see cref="RateLimitJitterFactor"/>.</summary>
        public const double DefaultRateLimitJitterFactor = 0.2;

        /// <summary>Default for <see cref="BusyRetryAfter"/>: 1 second.</summary>
        public static readonly TimeSpan DefaultBusyRetryAfter = TimeSpan.FromSeconds(1);

        /// <summary>Default for <see cref="SharedStateIdleEviction"/>: two published quota windows, so every recorded hit has aged out.</summary>
        public static readonly TimeSpan DefaultSharedStateIdleEviction = TimeSpan.FromSeconds(2L * PandaDocPublishedLimits.WindowSeconds);

        /// <summary>Default for <see cref="CircuitHangEvidenceAfter"/>: 10 seconds, under every default attempt timeout.</summary>
        public static readonly TimeSpan DefaultCircuitHangEvidenceAfter = TimeSpan.FromSeconds(10);

        /// <summary>Longest value accepted for <see cref="RateLimitReserve"/>, <see cref="BusyRetryAfter"/>, <see cref="CircuitProbeLease"/>, <see cref="CircuitHangEvidenceAfter"/>, and <see cref="SharedStateIdleEviction"/>.</summary>
        public static readonly TimeSpan MaxResilienceDuration = TimeSpan.FromDays(1);

        /// <summary>
        /// Extra time added on top of a call's <see cref="PandaDocRetryPolicy.OverallTimeout"/> so 429 waits fit inside it.
        /// The default is <see cref="TimeSpan.Zero"/>: the configured OverallTimeout is a hard ceiling and a 429 wait that does not fit ends the call with
        /// <see cref="PandaDocTimeoutException"/>.
        /// A positive value is added as-is. Null adds, per call, <see cref="RateLimitRetries"/> times the 429 wait of that call's own bucket in the configured
        /// <see cref="Environment"/> (<see cref="RateLimitDelay"/>, or the published spacing), each capped at <see cref="RateLimitMaxDelay"/>.
        /// Zero or a positive duration through 1 day, or null.
        /// </summary>
        public TimeSpan? RateLimitReserve { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.Zero;

        /// <summary>
        /// Random extra wait added to each 429 back-off, as a fraction of that wait, so callers that were refused together do not return together.
        /// The extra wait never pushes the total past <see cref="RateLimitMaxDelay"/>. From 0 through 1. The default is 0.2.
        /// </summary>
        public double RateLimitJitterFactor { get; set { ThrowIfFrozen(); field = value; } } = DefaultRateLimitJitterFactor;

        /// <summary>
        /// Bytes of an error response body kept on <see cref="PandaDocApiException.Response"/> when a streamed download fails.
        /// The rest is discarded. From 1 byte through <see cref="MaxResponseBufferBytes"/>. The default is 64 KiB.
        /// </summary>
        public int MaxErrorBodyBytes { get; set { ThrowIfFrozen(); field = value; } } = DefaultMaxErrorBodyBytes;

        /// <summary>
        /// Largest JSON, text, or file response, in bytes, read into memory before the call returns, so a stalled body is covered by the attempt timeout.
        /// A larger text response is refused with <see cref="PandaDocRejectedException"/>. A larger file is streamed instead of buffered.
        /// From 1 byte through <see cref="Array.MaxLength"/>. The default is the published upload cap, 50 MB.
        /// </summary>
        public int MaxResponseBufferBytes { get; set { ThrowIfFrozen(); field = value; } } = PandaDocPublishedLimits.PdfUploadBytes;

        /// <summary>
        /// The <see cref="PandaDocBusyException.RetryAfter"/> reported when the local pipeline is full or a background call finds no free slot.
        /// A positive duration through 1 day. The default is <see cref="DefaultBusyRetryAfter"/>, 1 second.
        /// </summary>
        public TimeSpan BusyRetryAfter { get; set { ThrowIfFrozen(); field = value; } } = DefaultBusyRetryAfter;

        /// <summary>
        /// How long the single half-open probe call owns the circuit after <see cref="CircuitBreakDuration"/> ends.
        /// If the probe has not reported by then, for example because it is still waiting out a retry, the next call is admitted as a new probe.
        /// Calls that find a live probe are refused with <see cref="PandaDocUnavailableException"/> whose RetryAfter is the lease left.
        /// A positive duration through 1 day. The default is 30 seconds, the default attempt timeout.
        /// </summary>
        public TimeSpan CircuitProbeLease { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long PandaDoc must have held a whole request with no answer before a caller's cancellation counts as outage evidence for the circuit.
        /// The wait starts when the transport has read the last byte of the request body (for a request with no body, when the attempt is handed to the transport),
        /// so a connection-pool wait or a slow upload on the caller's own link never counts.
        /// A shorter wait says nothing about PandaDoc: it is not recorded, and a half-open probe is handed back. A longer one is recorded as a failure,
        /// so callers whose own deadlines are shorter than <see cref="PandaDocRetryPolicy.AttemptTimeout"/> still open the circuit when PandaDoc hangs.
        /// A request whose body the transport never finished reading leaves no evidence.
        /// Never applies to the <see cref="PandaDocRetryClass.Upload"/> and <see cref="PandaDocRetryClass.Download"/> classes: their legitimate durations run to minutes,
        /// so a caller giving up on one is not evidence; their own attempt timers still record a real hang.
        /// Not checked against the policies: a value at or above a policy's AttemptTimeout simply never applies to that policy, whose attempt timer records the outage first.
        /// A positive duration through 1 day. The default is <see cref="DefaultCircuitHangEvidenceAfter"/>, 10 seconds.
        /// </summary>
        public TimeSpan CircuitHangEvidenceAfter { get; set { ThrowIfFrozen(); field = value; } } = DefaultCircuitHangEvidenceAfter;

        /// <summary>
        /// How long a process-wide rate gate or create/send hold map with no client lease, nothing in flight, no live hold, no recent hit,
        /// and no open or half-open circuit is kept before it is dropped.
        /// The gates and hold maps are shared by every client in the process, so the process keeps the longest value any client's handler was built with.
        /// A positive duration through 1 day. The default is <see cref="DefaultSharedStateIdleEviction"/>, 2 minutes.
        /// </summary>
        public TimeSpan SharedStateIdleEviction { get; set { ThrowIfFrozen(); field = value; } } = DefaultSharedStateIdleEviction;

        private void ValidateResilience()
        {
            if (Environment != PandaDocEnvironment.Sandbox && Environment != PandaDocEnvironment.Production)
            {
                throw new ArgumentOutOfRangeException(nameof(Environment), Environment, "Environment must be Sandbox or Production.");
            }

            if (RateLimitReserve != null && (RateLimitReserve.Value < TimeSpan.Zero || RateLimitReserve.Value > MaxResilienceDuration))
            {
                throw new ArgumentOutOfRangeException(nameof(RateLimitReserve), RateLimitReserve.Value, "RateLimitReserve must be null, zero, or a positive duration through " + MaxResilienceDuration + ".");
            }

            if (double.IsNaN(RateLimitJitterFactor) || RateLimitJitterFactor < 0 || RateLimitJitterFactor > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(RateLimitJitterFactor), RateLimitJitterFactor, "RateLimitJitterFactor must be from 0 through 1.");
            }

            if (MaxResponseBufferBytes < 1 || MaxResponseBufferBytes > Array.MaxLength)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxResponseBufferBytes), MaxResponseBufferBytes, "MaxResponseBufferBytes must be from 1 through " + Array.MaxLength + ".");
            }

            if (MaxErrorBodyBytes < 1 || MaxErrorBodyBytes > MaxResponseBufferBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxErrorBodyBytes), MaxErrorBodyBytes, "MaxErrorBodyBytes must be from 1 through MaxResponseBufferBytes.");
            }

            CheckDuration(nameof(BusyRetryAfter), BusyRetryAfter, MaxResilienceDuration);
            CheckDuration(nameof(CircuitProbeLease), CircuitProbeLease, MaxResilienceDuration);
            CheckDuration(nameof(CircuitHangEvidenceAfter), CircuitHangEvidenceAfter, MaxResilienceDuration);
            CheckDuration(nameof(SharedStateIdleEviction), SharedStateIdleEviction, MaxResilienceDuration);
        }

    }

}
