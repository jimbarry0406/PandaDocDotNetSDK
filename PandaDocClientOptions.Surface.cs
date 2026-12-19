using System;
using Microsoft.Extensions.Logging;

namespace PandaDocDotNetSDK
{

    /// <summary>Settings for the public call surface: the high-level flows and logging.</summary>
    public sealed partial class PandaDocClientOptions
    {

        /// <summary>
        /// How long <see cref="PandaDocClient.CreateAndSendDocumentAsync"/> waits for a new document to leave <c>document.uploaded</c>
        /// and reach <c>document.draft</c> before it sends. PandaDoc usually finishes in a few seconds.
        /// The default is 2 minutes. It cannot exceed <see cref="MaxStatusWait"/>.
        /// </summary>
        public TimeSpan DraftReadyWait { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// When set, the client logs through category <see cref="PandaDocLogging.Category"/>: every finished call at Debug
        /// (Warning when it failed), and every retry at Information. Messages carry the method, the path template,
        /// the outcome kind, status, attempts and elapsed time; never keys, tokens, query strings or bodies.
        /// <see cref="OnCall"/> and <see cref="OnRetry"/> still run. <c>AddPandaDocClient</c> fills this from the container.
        /// </summary>
        public ILoggerFactory? LoggerFactory { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// How long <see cref="PandaDocClient.EnsureWebhookSubscriptionAsync"/> waits after it creates a subscription before it lists again
        /// to find same-name creates from other replicas. A longer wait lets more of them become visible, so fewer replicas return a key
        /// that a later call deletes. Zero lists again at once. The default is 2 seconds; it cannot exceed <see cref="WebhookSubscriptionSettleDelayCeiling"/>.
        /// </summary>
        public TimeSpan WebhookSubscriptionSettleDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(2);

        /// <summary>Longest <see cref="WebhookSubscriptionSettleDelay"/> a setting accepts.</summary>
        public static readonly TimeSpan WebhookSubscriptionSettleDelayCeiling = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The shortest time between two subscription lists made by one <see cref="PandaDocWebhookKeyRing"/> after a signature mismatch.
        /// A forged or stale delivery can trigger at most one list per interval. The first mismatch after the ring is built lists at once.
        /// The default is 1 minute. It must be positive and cannot exceed <see cref="WebhookKeyRefreshIntervalCeiling"/>.
        /// </summary>
        public TimeSpan WebhookKeyRefreshInterval { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(1);

        /// <summary>Longest <see cref="WebhookKeyRefreshInterval"/> a setting accepts.</summary>
        public static readonly TimeSpan WebhookKeyRefreshIntervalCeiling = TimeSpan.FromHours(1);

        private void ValidateSurface()
        {
            if (WebhookSubscriptionSettleDelay < TimeSpan.Zero || WebhookSubscriptionSettleDelay > WebhookSubscriptionSettleDelayCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(WebhookSubscriptionSettleDelay), WebhookSubscriptionSettleDelay, "WebhookSubscriptionSettleDelay must be from zero through " + WebhookSubscriptionSettleDelayCeiling + ".");
            }

            if (WebhookKeyRefreshInterval <= TimeSpan.Zero || WebhookKeyRefreshInterval > WebhookKeyRefreshIntervalCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(WebhookKeyRefreshInterval), WebhookKeyRefreshInterval, "WebhookKeyRefreshInterval must be positive and no longer than " + WebhookKeyRefreshIntervalCeiling + ".");
            }

            // Keys, bearer tokens, and OAuth secrets travel to BaseUrl, so it must be https (plain http only to this machine).
            if (!string.IsNullOrWhiteSpace(BaseUrl)
                && (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var root) || !PandaDocUrls.IsSecure(root)))
            {
                throw new ArgumentException("BaseUrl must be an absolute https URL (http is allowed only for localhost).", nameof(BaseUrl));
            }

            if (DraftReadyWait <= TimeSpan.Zero || DraftReadyWait == System.Threading.Timeout.InfiniteTimeSpan || DraftReadyWait > MaxStatusWait)
            {
                throw new ArgumentOutOfRangeException(nameof(DraftReadyWait), DraftReadyWait, "DraftReadyWait must be a positive duration no longer than MaxStatusWait.");
            }
        }

    }

}
