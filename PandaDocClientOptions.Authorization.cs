using System;

namespace PandaDocDotNetSDK
{

    /// <summary>OAuth, workspace credential, and webhook settings.</summary>
    public sealed partial class PandaDocClientOptions
    {

        /// <summary>Upper bound for <see cref="AccessTokenRefreshRetryDelay"/>.</summary>
        private static readonly TimeSpan MaxAccessTokenRefreshRetryDelay = TimeSpan.FromDays(1);

        /// <summary>Upper bound for <see cref="AuthorizationStateLifetime"/>.</summary>
        private static readonly TimeSpan MaxAuthorizationStateLifetime = TimeSpan.FromDays(1);

        /// <summary>Upper bound for <see cref="PendingAuthorizationLifetime"/>.</summary>
        private static readonly TimeSpan MaxPendingAuthorizationLifetime = TimeSpan.FromDays(30);

        /// <summary>Upper bound for <see cref="AuthorizationRateLimitDelay"/>.</summary>
        private static readonly TimeSpan MaxAuthorizationRateLimitDelay = TimeSpan.FromHours(1);

        /// <summary>Upper bound for <see cref="AuthorizationRateLimitRetries"/>.</summary>
        private const int MaxAuthorizationRateLimitRetries = 5;

        /// <summary>Upper bound for <see cref="TokenStoreWriteAttempts"/>.</summary>
        private const int MaxTokenStoreWriteAttempts = 10;

        /// <summary>Upper bound for <see cref="TokenStoreWriteRetryDelay"/>.</summary>
        private static readonly TimeSpan MaxTokenStoreWriteRetryDelay = TimeSpan.FromMinutes(1);

        /// <summary>Upper bound for <see cref="AuthorizationDrainTimeout"/>.</summary>
        private static readonly TimeSpan MaxAuthorizationDrainTimeout = TimeSpan.FromHours(1);

        /// <summary>
        /// After a proactive refresh fails while the current access token is still valid, how long the same credential waits
        /// before another refresh is tried. Calls keep using the current token meanwhile. The default is 1 minute; the ceiling is 1 day.
        /// </summary>
        public TimeSpan AccessTokenRefreshRetryDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How long an OAuth <c>state</c> from <see cref="PandaDocWorkspaces.Authorize"/> can be completed.
        /// A state is used once. The default is 15 minutes; the ceiling is 1 day. The authorization code itself still lasts 60 seconds.
        /// </summary>
        public TimeSpan AuthorizationStateLifetime { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(15);

        /// <summary>
        /// How long a grant exchanged by <see cref="PandaDocWorkspaces.CompleteAuthorizationAsync(string, string, PandaDocOAuthStart, string?, System.Threading.CancellationToken)"/>
        /// can wait for <see cref="PandaDocWorkspaces.RetryAuthorizationAsync"/> when <c>members/current</c> failed. Older pending grants are ignored and deleted.
        /// Measured from <see cref="PandaDocOAuthGrant.IssuedAt"/>. The default is 1 hour; the ceiling is 30 days.
        /// A process deletes only the expired pending grants it recorded; grants left by a stopped process stay in the store,
        /// so delete <c>pending:</c> rows older than this by <see cref="PandaDocOAuthGrant.IssuedAt"/> from the store itself.
        /// An abandoned approval is remembered in this process for the longer of this and <see cref="AuthorizationStateLifetime"/>, plus the longest
        /// a token POST already sent can still run (see <see cref="AuthorizationDrainTimeout"/>), so an exchange still running for it cannot revive it.
        /// </summary>
        public TimeSpan PendingAuthorizationLifetime { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromHours(1);

        /// <summary>
        /// How many times an OAuth token call or a <c>members/current</c> call is sent again after HTTP 429. The default is 1; the range is 0 through 5.
        /// </summary>
        public int AuthorizationRateLimitRetries { get; set { ThrowIfFrozen(); field = value; } } = 1;

        /// <summary>
        /// Wait before resending an OAuth token or <c>members/current</c> call after HTTP 429 when the response has no <c>Retry-After</c>
        /// and <see cref="RateLimitDelay"/> is null. Capped by <see cref="RateLimitMaxDelay"/>. The default is 1 second; the ceiling is 1 hour.
        /// </summary>
        public TimeSpan AuthorizationRateLimitDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The longest <see cref="PandaDocOAuth.Dispose"/> waits for token POSTs already sent, so the grants they rotate are stored.
        /// No new token POST starts once <see cref="PandaDocOAuth.Dispose"/> has begun.
        /// The wait is each try's attempt timeout plus each 429 wait that <see cref="AuthorizationRateLimitRetries"/> allows, plus the waits
        /// between token store write tries (<see cref="TokenStoreWriteAttempts"/> - 1 times <see cref="TokenStoreWriteRetryDelay"/>), capped by this.
        /// The cap can cut off a slow store write: the rotated grant is then kept only in memory and is lost when the process ends.
        /// It is also the attempt timeout of a token or <c>members/current</c> call when both the <see cref="PandaDocRetryClass.Once"/>
        /// attempt and overall timeouts are infinite, so such a call always ends. The default is 2 minutes; the ceiling is 1 hour.
        /// </summary>
        public TimeSpan AuthorizationDrainTimeout { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// How many times the token store write after a successful code exchange or refresh is tried before giving up.
        /// The response is the only copy of a rotated refresh token, so a failed write is retried. When every try fails,
        /// the grant is still used in memory by this <see cref="PandaDocOAuth"/>, the failure is reported once through <see cref="OnCall"/>,
        /// and the write is tried again on later calls for that credential until it succeeds, the store changes, or the credential is disconnected.
        /// The default is 3; the range is 1 through 10.
        /// </summary>
        public int TokenStoreWriteAttempts { get; set { ThrowIfFrozen(); field = value; } } = 3;

        /// <summary>
        /// Wait between tries of the token store write (<see cref="TokenStoreWriteAttempts"/>), and the least time between later
        /// tries of a grant that could not be stored. The default is 200 milliseconds; the ceiling is 1 minute.
        /// </summary>
        public TimeSpan TokenStoreWriteRetryDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMilliseconds(200);

        /// <summary>
        /// The attempt timeout of an OAuth token or <c>members/current</c> call: the <see cref="PandaDocRetryClass.Once"/> attempt timeout,
        /// else its overall timeout, else <see cref="AuthorizationDrainTimeout"/>. Always finite.
        /// </summary>
        internal TimeSpan AuthorizationAttemptTimeout()
        {
            var policy = PolicyFor(PandaDocRetryClass.Once);
            if (IsFinite(policy.AttemptTimeout))
            {
                return policy.AttemptTimeout;
            }

            return IsFinite(policy.OverallTimeout) ? policy.OverallTimeout : AuthorizationDrainTimeout;
        }

        /// <summary>
        /// How long a sent token POST can still run: every try's <see cref="AuthorizationAttemptTimeout"/> plus every 429 wait,
        /// plus the waits between token store write tries, capped by <see cref="AuthorizationDrainTimeout"/>.
        /// </summary>
        internal TimeSpan AuthorizationDrainWait()
        {
            var cap = AuthorizationDrainTimeout;
            var attempt = AuthorizationAttemptTimeout();
            var total = TimeSpan.Zero;
            for (var i = 1; i < TokenStoreWriteAttempts; i++)
            {
                if (TokenStoreWriteRetryDelay >= cap - total)
                {
                    return cap;
                }

                total += TokenStoreWriteRetryDelay;
            }

            for (var i = 0; i <= AuthorizationRateLimitRetries; i++)
            {
                if (i > 0)
                {
                    var wait = RateLimitMaxDelay;
                    if (wait == System.Threading.Timeout.InfiniteTimeSpan || wait >= cap - total)
                    {
                        return cap;
                    }

                    total += wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
                }

                if (attempt >= cap - total)
                {
                    return cap;
                }

                total += attempt;
            }

            return total;
        }

        private static bool IsFinite(TimeSpan value)
        {
            return value != System.Threading.Timeout.InfiniteTimeSpan && value > TimeSpan.Zero;
        }

        private void ValidateAuthorization()
        {
            CheckDuration(nameof(AuthorizationDrainTimeout), AuthorizationDrainTimeout, MaxAuthorizationDrainTimeout);
            CheckDuration(nameof(AccessTokenRefreshRetryDelay), AccessTokenRefreshRetryDelay, MaxAccessTokenRefreshRetryDelay);
            CheckDuration(nameof(AuthorizationStateLifetime), AuthorizationStateLifetime, MaxAuthorizationStateLifetime);
            CheckDuration(nameof(PendingAuthorizationLifetime), PendingAuthorizationLifetime, MaxPendingAuthorizationLifetime);
            if (AuthorizationRateLimitRetries < 0 || AuthorizationRateLimitRetries > MaxAuthorizationRateLimitRetries)
            {
                throw new ArgumentOutOfRangeException(nameof(AuthorizationRateLimitRetries), AuthorizationRateLimitRetries, "AuthorizationRateLimitRetries must be from 0 through " + MaxAuthorizationRateLimitRetries + ".");
            }

            if (TokenStoreWriteAttempts < 1 || TokenStoreWriteAttempts > MaxTokenStoreWriteAttempts)
            {
                throw new ArgumentOutOfRangeException(nameof(TokenStoreWriteAttempts), TokenStoreWriteAttempts, "TokenStoreWriteAttempts must be from 1 through " + MaxTokenStoreWriteAttempts + ".");
            }

            CheckDuration(nameof(TokenStoreWriteRetryDelay), TokenStoreWriteRetryDelay, MaxTokenStoreWriteRetryDelay);
            if (AuthorizationRateLimitDelay < TimeSpan.Zero || AuthorizationRateLimitDelay > MaxAuthorizationRateLimitDelay)
            {
                throw new ArgumentOutOfRangeException(nameof(AuthorizationRateLimitDelay), AuthorizationRateLimitDelay, "AuthorizationRateLimitDelay must be from zero through " + MaxAuthorizationRateLimitDelay + ".");
            }
        }

    }

}
