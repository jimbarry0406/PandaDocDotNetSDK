using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace PandaDocDotNetSDK
{

    /// <summary>An OAuth app registered with PandaDoc. <see cref="ToString"/> never includes the secret.</summary>
    public sealed class PandaDocOAuthApp
    {

        /// <summary>
        /// Creates the app. <paramref name="redirectUri"/> must be absolute https; plain http is accepted only for localhost or a loopback address,
        /// because the redirect carries the authorization code.
        /// </summary>
        public PandaDocOAuthApp(string clientId, string clientSecret, string redirectUri)
        {
            ClientId = Require(clientId, "A client id is required.", nameof(clientId));
            ClientSecret = Require(clientSecret, "A client secret is required.", nameof(clientSecret));
            if (string.IsNullOrWhiteSpace(redirectUri) || !Uri.TryCreate(redirectUri.Trim(), UriKind.Absolute, out var uri))
            {
                throw new ArgumentException("RedirectUri must be an absolute https URI.", nameof(redirectUri));
            }

            RedirectUri = PandaDocUrls.RequireSecure(uri, nameof(redirectUri), "RedirectUri");
        }

        /// <summary>The app's client id.</summary>
        public string ClientId { get; }

        /// <summary>The app's client secret. Never log it.</summary>
        public string ClientSecret { get; }

        /// <summary>The redirect PandaDoc sends the browser back to.</summary>
        public Uri RedirectUri { get; }

        /// <summary>Describes the app without its secret.</summary>
        public override string ToString()
        {
            return "PandaDocOAuthApp(client_id=" + ClientId + ")";
        }

        private static string Require(string value, string message, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(message, name);
            }

            return value.Trim();
        }

    }

    /// <summary>An authorization code read from a redirect. <see cref="ToString"/> never includes the code.</summary>
    public sealed class PandaDocOAuthCode
    {

        /// <summary>Longest provider <c>error</c> value copied into an exception. A longer or non-token value is reported as <c>error</c>.</summary>
        private const int MaxErrorCodeLength = 64;

        private PandaDocOAuthCode(string code, string state)
        {
            Value = code;
            State = state;
        }

        /// <summary>The authorization code. It works once, within 60 seconds. Never log it.</summary>
        public string Value { get; }

        internal string State { get; }

        /// <summary>Describes the code without its value.</summary>
        public override string ToString()
        {
            return "PandaDocOAuthCode";
        }

        /// <summary>
        /// Reads the code from a redirect after checking its <c>state</c> against <paramref name="expectedState"/>.
        /// Throws <see cref="PandaDocOAuthRedirectException"/> on a state mismatch, a provider error, or a missing code.
        /// This checks only the value the caller passes; application code uses <see cref="PandaDocWorkspaces.CompleteAuthorizationAsync(string, string, PandaDocOAuthStart, string?, CancellationToken)"/>,
        /// which also requires a state the app issued, once, before it expired.
        /// </summary>
        public static PandaDocOAuthCode FromRedirect(Uri redirect, string expectedState)
        {
            if (redirect == null)
            {
                throw new ArgumentNullException(nameof(redirect));
            }

            if (string.IsNullOrWhiteSpace(expectedState))
            {
                throw new ArgumentException("A state value is required.", nameof(expectedState));
            }

            if (!StateMatches(redirect, expectedState))
            {
                throw StateMismatch();
            }

            var query = PandaDocQuery.Parse(redirect.Query);
            var error = PandaDocQuery.Joined(query, "error");
            if (!string.IsNullOrWhiteSpace(error))
            {
                var safe = SafeCode(error);
                throw new PandaDocOAuthRedirectException("PandaDoc rejected the OAuth redirect (" + safe + ").", safe);
            }

            var code = PandaDocQuery.Joined(query, "code");
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new PandaDocOAuthRedirectException("PandaDoc rejected the OAuth redirect because it had no authorization code.");
            }

            return new PandaDocOAuthCode(code, expectedState);
        }

        /// <summary>True when the redirect's <c>state</c> equals <paramref name="expectedState"/>, compared in fixed time.</summary>
        internal static bool StateMatches(Uri redirect, string expectedState)
        {
            var query = PandaDocQuery.Parse(redirect.Query);
            return FixedEquals(PandaDocQuery.Joined(query, "state"), expectedState);
        }

        internal static PandaDocOAuthRedirectException StateMismatch()
        {
            return new PandaDocOAuthRedirectException("PandaDoc rejected the OAuth redirect because the state did not match.");
        }

        private static bool FixedEquals(string actual, string expected)
        {
            var left = Encoding.UTF8.GetBytes(actual ?? "");
            var right = Encoding.UTF8.GetBytes(expected ?? "");
            if (left.Length != right.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(left, right);
        }

        private static string SafeCode(string error)
        {
            if (error.Length > MaxErrorCodeLength)
            {
                return "error";
            }

            foreach (var character in error)
            {
                if (character is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                {
                    return "error";
                }
            }

            return error;
        }

    }

    /// <summary>One stored OAuth grant. <see cref="ToString"/> never includes a token.</summary>
    public sealed class PandaDocOAuthGrant
    {

        /// <summary>The credential id the grant is stored under: <c>ws:{workspaceId}</c>, or <c>pending:{state}</c> before the workspace is known.</summary>
        public required string CredentialId { get; init; }

        /// <summary>The access token. Never log it.</summary>
        public required string AccessToken { get; init; }

        /// <summary>The refresh token. It is rotated on refresh. Never log it.</summary>
        public required string RefreshToken { get; init; }

        /// <summary>When the access token expires, or <see cref="DateTimeOffset.MinValue"/> when PandaDoc did not say.</summary>
        public required DateTimeOffset AccessExpiresAt { get; init; }

        /// <summary>The granted scope.</summary>
        public required string Scope { get; init; }

        /// <summary>When the SDK received the grant, or null for a grant stored by an older version. Pending grants expire from this time.</summary>
        public DateTimeOffset? IssuedAt { get; init; }

        /// <summary>The prefix of a credential id stored before the workspace is known.</summary>
        internal const string PendingCredentialPrefix = "pending:";

        /// <summary>What <see cref="ToString"/> shows in place of a pending grant's state.</summary>
        private const string RedactedMark = "\u2026";

        /// <summary>Describes the grant without its tokens or, for a pending grant, its state.</summary>
        public override string ToString()
        {
            // A pending id carries the OAuth state, which completes the approval, so only its prefix is shown.
            var credential = CredentialId != null && CredentialId.StartsWith(PendingCredentialPrefix, StringComparison.Ordinal)
                ? PendingCredentialPrefix + RedactedMark
                : CredentialId;
            return "PandaDocOAuthGrant(credential=" + credential + ", expires=" + AccessExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

    }

    /// <summary>
    /// A token store that writes a refreshed grant only while the grant the refresh spent is still the stored one.
    /// A disconnect (nothing stored) or a newer approval (another grant stored) is then never overwritten,
    /// and any other change, such as a dispose or a scheme switch, still keeps the rotated refresh token.
    /// </summary>
    internal interface IPandaDocGuardedTokenStore
    {

        /// <summary>
        /// Writes <paramref name="grant"/> when the stored grant still has the access and refresh tokens of <paramref name="spent"/>.
        /// Returns true when it wrote, false when the stored grant was something else and nothing was written.
        /// </summary>
        ValueTask<bool> WriteIfCurrentAsync(string credentialId, PandaDocOAuthGrant spent, PandaDocOAuthGrant grant);

    }

    /// <summary>
    /// The OAuth token endpoint: code exchange and refresh, one in flight per credential.
    /// Application code uses <see cref="PandaDocWorkspaces"/>, which calls this.
    /// </summary>
    public sealed class PandaDocOAuth : IDisposable
    {

        /// <summary>PandaDoc authorization codes last 60 seconds and work once.</summary>
        public const int AuthorizationCodeLifetimeSeconds = 60;

        /// <summary>The scope <see cref="PandaDocWorkspaces.Authorize"/> sends when the caller does not pass one. The wire value is <c>read write</c>.</summary>
        public const string DefaultScope = "read write";

        /// <summary>Random bytes in one OAuth state. The state is their lowercase hex.</summary>
        internal const int StateBytes = 32;

        /// <summary>The only token type PandaDoc issues.</summary>
        private const string BearerTokenType = "Bearer";

        /// <summary>OAuth error code for a spent, revoked, or expired code or refresh token (RFC 6749 section 5.2).</summary>
        private const string InvalidGrantError = "invalid_grant";

        /// <summary>Token endpoint path.</summary>
        internal const string TokenPath = "/oauth2/access_token";

        /// <summary>Browser authorize endpoint.</summary>
        private const string AuthorizeEndpoint = "https://app.pandadoc.com/oauth2/authorize";

        /// <summary>Single-flight key prefix for a refresh. A code exchange never joins a refresh for the same credential.</summary>
        private const string RefreshFlightPrefix = "refresh\n";

        /// <summary>Single-flight key prefix for a code exchange.</summary>
        private const string ExchangeFlightPrefix = "exchange\n";

        private static readonly HttpRequestOptionsKey<StrongBox<bool>> StartedOption = new HttpRequestOptionsKey<StrongBox<bool>>("PandaDoc.TokenStarted");

        private readonly PandaDocClientOptions _options;

        private readonly HttpClient _http;

        private readonly object _flightLock = new object();

        private readonly Dictionary<string, PandaDocSingleFlight<PandaDocOAuthGrant>> _flights = new Dictionary<string, PandaDocSingleFlight<PandaDocOAuthGrant>>(StringComparer.Ordinal);

        /// <summary>One POST at a time per credential. Read and changed under <see cref="_flightLock"/>; a gate leaves when no caller holds or waits on it.</summary>
        private readonly Dictionary<string, PostGate> _postGates = new Dictionary<string, PostGate>(StringComparer.Ordinal);

        /// <summary>Token POSTs past their send point that have not stored their grant yet. Read and changed under <see cref="_flightLock"/>.</summary>
        private readonly HashSet<Task> _committed = new HashSet<Task>();

        private readonly ConcurrentDictionary<string, long> _refreshRetryAt = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, ScopeMemory> Scopes = new ConcurrentDictionary<string, ScopeMemory>(StringComparer.Ordinal);

        /// <summary>Grants PandaDoc issued that the store write could not save, by credential id. See <see cref="PandaDocClientOptions.TokenStoreWriteAttempts"/>.</summary>
        private readonly ConcurrentDictionary<string, UnsavedGrant> _unsaved = new ConcurrentDictionary<string, UnsavedGrant>(StringComparer.Ordinal);

        /// <summary>
        /// Stored grants whose refresh tokens are known spent, by credential id: the grants an unsaved grant replaced, once PandaDoc refused
        /// that unsaved grant with <c>invalid_grant</c>. Never adopted or refreshed; dropped when the store holds anything else.
        /// </summary>
        private readonly ConcurrentDictionary<string, PandaDocOAuthGrant[]> _spent = new ConcurrentDictionary<string, PandaDocOAuthGrant[]>(StringComparer.Ordinal);

        private int _disposed;

        /// <summary>Set by <see cref="Dispose"/>: no token POST is sent after this. Read and changed under <see cref="_flightLock"/>.</summary>
        private bool _closing;

        /// <summary>
        /// Creates the token client with its own connection pool, using the connect timeout, connection lifetime, and idle timeout from <paramref name="options"/>.
        /// The client keeps a validated, frozen copy of <paramref name="options"/>; later changes to the caller's object have no effect.
        /// </summary>
        public PandaDocOAuth(PandaDocClientOptions options)
            : this(options, CreateTransport(options))
        {
        }

        internal PandaDocOAuth(PandaDocClientOptions options, HttpMessageHandler transport)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (transport == null)
            {
                throw new ArgumentNullException(nameof(transport));
            }

            _options = PandaDocClientOptions.Seal(options);
            var marker = new TokenSendHandler(transport);
            _http = new HttpClient(marker, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        /// <summary>Application code starts at <see cref="PandaDocWorkspaces.Authorize"/>.</summary>
        public static string CreateState()
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(StateBytes)).ToLowerInvariant();
        }

        /// <summary>
        /// Application code starts at <see cref="PandaDocWorkspaces.Authorize"/>, which records the state so only that state is accepted back.
        /// This low-level form remembers the scope for <see cref="ExchangeAsync(PandaDocOAuthApp, PandaDocOAuthCode, string, IPandaDocTokenStoreAsync, CancellationToken)"/> in this process only.
        /// </summary>
        public static Uri AuthorizeUrl(PandaDocOAuthApp app, string state, string scope = DefaultScope)
        {
            var url = BuildAuthorizeUrl(app, state, scope);
            RememberScope(state, scope.Trim());
            return url;
        }

        internal static Uri BuildAuthorizeUrl(PandaDocOAuthApp app, string state, string scope)
        {
            if (app == null)
            {
                throw new ArgumentNullException(nameof(app));
            }

            if (string.IsNullOrWhiteSpace(state))
            {
                throw new ArgumentException("A state value is required.", nameof(state));
            }

            if (string.IsNullOrWhiteSpace(scope))
            {
                throw new ArgumentException("A scope is required.", nameof(scope));
            }

            var url = AuthorizeEndpoint + "?client_id="
                + Uri.EscapeDataString(app.ClientId)
                + "&redirect_uri=" + Uri.EscapeDataString(app.RedirectUri.AbsoluteUri)
                + "&scope=" + Uri.EscapeDataString(scope.Trim())
                + "&response_type=code&state=" + Uri.EscapeDataString(state);
            return new Uri(url);
        }

        /// <summary>
        /// Application code uses <see cref="PandaDocWorkspaces.CompleteAuthorizationAsync(string, string, PandaDocOAuthStart, string?, CancellationToken)"/>.
        /// The SDK does not retry a spent code. A spent or expired code throws <see cref="PandaDocReauthorizationRequiredException"/>.
        /// </summary>
        public Task<PandaDocOAuthGrant> ExchangeAsync(PandaDocOAuthApp app, PandaDocOAuthCode code, string credentialId, IPandaDocTokenStoreAsync store, CancellationToken cancellationToken = default)
        {
            if (code == null)
            {
                throw new ArgumentNullException(nameof(code));
            }

            var state = code.State;
            return ExchangeCoreAsync(app, code, credentialId, store, PeekScope(state), exchanged => Scopes.TryRemove(state, out _), cancellationToken);
        }

        internal Task<PandaDocOAuthGrant> ExchangeAsync(PandaDocOAuthApp app, PandaDocOAuthCode code, string credentialId, IPandaDocTokenStoreAsync store, string scope, CancellationToken cancellationToken)
        {
            return ExchangeAsync(app, code, credentialId, store, scope, null, cancellationToken);
        }

        /// <summary>
        /// Exchanges a code for a state the registry issued. <paramref name="exchanged"/> runs once the grant is stored, inside the exchange,
        /// so it runs even when the caller cancelled after the POST was sent. <paramref name="sending"/>, when set, runs just before the POST is committed,
        /// so its mark is held across the commit; what it returns is disposed after the store write and <paramref name="exchanged"/>, whether or not any
        /// caller is still waiting, or at once when every caller left before the commit and nothing was sent.
        /// </summary>
        internal Task<PandaDocOAuthGrant> ExchangeAsync(PandaDocOAuthApp app, PandaDocOAuthCode code, string credentialId, IPandaDocTokenStoreAsync store, string scope, Action<PandaDocOAuthGrant>? exchanged, CancellationToken cancellationToken, Func<IDisposable?>? sending = null)
        {
            return ExchangeCoreAsync(app, code, credentialId, store, string.IsNullOrWhiteSpace(scope) ? DefaultScope : scope.Trim(), exchanged, cancellationToken, sending);
        }

        /// <summary>
        /// Refreshes the stored grant. Overlapping calls for one credential send one POST.
        /// When another caller already replaced the access token this caller read, the stored grant is returned without a POST,
        /// so a rotated refresh token is never sent twice. No stored refresh token, or <c>invalid_grant</c>, throws <see cref="PandaDocReauthorizationRequiredException"/>.
        /// </summary>
        public async Task<PandaDocOAuthGrant> RefreshAsync(PandaDocOAuthApp app, string credentialId, IPandaDocTokenStoreAsync store, CancellationToken cancellationToken = default)
        {
            if (app == null)
            {
                throw new ArgumentNullException(nameof(app));
            }

            var id = RequireId(credentialId);
            if (store == null)
            {
                throw new ArgumentNullException(nameof(store));
            }

            var seen = await ReadGrantAsync(store, id, cancellationToken).ConfigureAwait(false);
            if (seen == null || string.IsNullOrWhiteSpace(seen.RefreshToken))
            {
                throw NoRefreshToken(id, seen);
            }

            return await RefreshCoreAsync(app, id, store, seen.AccessToken, false, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Refreshes when the stored access token expires within <see cref="PandaDocClientOptions.AccessTokenRefreshLead"/>.
        /// Does nothing when there is no grant or no refresh token. When the refresh fails but the current access token has not expired,
        /// the failure is reported through <see cref="PandaDocClientOptions.OnCall"/>, this returns normally, and the credential waits
        /// <see cref="PandaDocClientOptions.AccessTokenRefreshRetryDelay"/> before trying again.
        /// </summary>
        public async Task EnsureFreshAsync(PandaDocOAuthApp app, string credentialId, IPandaDocTokenStoreAsync store, CancellationToken cancellationToken = default)
        {
            await EnsureFreshCoreAsync(app, credentialId, store, null, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// <see cref="EnsureFreshAsync"/>, returning the refresh failure that was reported and not thrown, or null.
        /// <paramref name="inUse"/> is the grant the caller is sending with, when it has one: when the store read fails and that grant's access token
        /// has not expired, the read failure is handled like a refresh failure (reported, retry wait set, returned) instead of thrown.
        /// </summary>
        internal async Task<Exception?> EnsureFreshCoreAsync(PandaDocOAuthApp app, string credentialId, IPandaDocTokenStoreAsync store, PandaDocOAuthGrant? inUse, CancellationToken cancellationToken)
        {
            if (store == null)
            {
                throw new ArgumentNullException(nameof(store));
            }

            var id = RequireId(credentialId);
            var readStarted = Environment.TickCount64;
            PandaDocOAuthGrant? grant;
            try
            {
                // Also retries the store write of a grant that could not be saved earlier.
                grant = await ReadGrantAsync(store, id, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (StillValid(inUse))
            {
                // The store is down but the token in use still works: keep sending it, and report the outage once per retry wait.
                var now = Environment.TickCount64;
                if (!_refreshRetryAt.TryGetValue(id, out var waitUntil) || now >= waitUntil)
                {
                    _refreshRetryAt[id] = now + (long)_options.AccessTokenRefreshRetryDelay.TotalMilliseconds;
                    Report(id, readStarted, ex);
                }

                return ex;
            }

            if (grant == null || string.IsNullOrWhiteSpace(grant.RefreshToken) || grant.AccessExpiresAt == DateTimeOffset.MinValue)
            {
                return null;
            }

            if (grant.AccessExpiresAt > FreshUntil())
            {
                return null;
            }

            if (app == null)
            {
                throw new ArgumentNullException(nameof(app));
            }

            var stillValid = grant.AccessExpiresAt > DateTimeOffset.UtcNow;
            if (_refreshRetryAt.TryGetValue(id, out var retryAt))
            {
                if (Environment.TickCount64 >= retryAt)
                {
                    // The wait is over: drop the entry so an idle credential does not keep one.
                    _refreshRetryAt.TryRemove(new KeyValuePair<string, long>(id, retryAt));
                }
                else if (stillValid)
                {
                    return null;
                }
            }

            var started = Environment.TickCount64;
            try
            {
                await RefreshCoreAsync(app, id, store, grant.AccessToken, true, cancellationToken).ConfigureAwait(false);
                _refreshRetryAt.TryRemove(id, out _);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (stillValid)
            {
                _refreshRetryAt[id] = Environment.TickCount64 + (long)_options.AccessTokenRefreshRetryDelay.TotalMilliseconds;
                Report(id, started, ex);
                return ex;
            }
        }

        /// <summary>
        /// One refresh inside the single-flight for <paramref name="credentialId"/>. The stored grant is read again inside the flight:
        /// when its access token is no longer <paramref name="seenAccessToken"/>, or <paramref name="onlyIfStale"/> and it is fresh, it is returned without a POST.
        /// </summary>
        internal Task<PandaDocOAuthGrant> RefreshCoreAsync(PandaDocOAuthApp app, string credentialId, IPandaDocTokenStoreAsync store, string? seenAccessToken, bool onlyIfStale, CancellationToken cancellationToken)
        {
            if (app == null)
            {
                throw new ArgumentNullException(nameof(app));
            }

            if (store == null)
            {
                throw new ArgumentNullException(nameof(store));
            }

            var id = RequireId(credentialId);
            return ShareAsync(RefreshFlightPrefix + id, cancellationToken, async flight =>
            {
                var token = flight.Token;
                // One POST per credential at a time, across flights: a flight whose callers all left keeps its POST running,
                // and the next flight waits for it, then reads the rotated grant instead of resending the spent refresh token.
                var gate = EnterGate(id);
                try
                {
                    await gate.Semaphore.WaitAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    LeaveGate(id, gate, false);
                    throw;
                }

                try
                {
                    var stored = await ReadGrantAsync(store, id, token).ConfigureAwait(false);
                    if (stored == null || string.IsNullOrWhiteSpace(stored.RefreshToken))
                    {
                        throw NoRefreshToken(id, stored);
                    }

                    if (IsSpentGrant(id, stored))
                    {
                        // Its refresh token was already rotated by a grant PandaDoc has since refused: resending it only repeats invalid_grant.
                        throw new PandaDocReauthorizationRequiredException("PandaDoc rejected the OAuth grant (" + InvalidGrantError + "). Approve the app again.", PandaDocCredential.WorkspaceIdOf(id))
                        {
                            RefusedGrant = stored
                        };
                    }

                    if (seenAccessToken != null && !string.Equals(stored.AccessToken, seenAccessToken, StringComparison.Ordinal))
                    {
                        return stored;
                    }

                    if (onlyIfStale && stored.AccessExpiresAt != DateTimeOffset.MinValue && stored.AccessExpiresAt > FreshUntil())
                    {
                        return stored;
                    }

                    // From here the POST and the store write ignore the callers' cancellation: once PandaDoc rotates the refresh token,
                    // the response is the only copy of the new grant. Callers stop waiting through the single-flight; the attempt timeout still applies.
                    // A flight whose callers all left, or that reaches this point after Dispose began, does not spend the refresh token.
                    return await CommittedAsync(flight, () => PostRefreshAsync(app, id, store, stored)).ConfigureAwait(false);
                }
                finally
                {
                    LeaveGate(id, gate, true);
                }
            });
        }

        /// <summary>
        /// Sends one refresh. On <c>invalid_grant</c> the store is read again: when another process already rotated the grant
        /// (its refresh or access token is no longer the one sent), that stored grant is returned instead of failing.
        /// A stored grant known spent, or one the refused grant replaced, is not such a rotation: the refusal is thrown with the sent grant.
        /// </summary>
        private async Task<PandaDocOAuthGrant> PostRefreshAsync(PandaDocOAuthApp app, string id, IPandaDocTokenStoreAsync store, PandaDocOAuthGrant sent)
        {
            var scope = string.IsNullOrWhiteSpace(sent.Scope) ? DefaultScope : sent.Scope;
            try
            {
                return await PostAsync(store, id, scope, new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = app.ClientId,
                    ["client_secret"] = app.ClientSecret,
                    ["refresh_token"] = sent.RefreshToken,
                    ["scope"] = scope
                }, sent).ConfigureAwait(false);
            }
            catch (PandaDocReauthorizationRequiredException refused)
            {
                // The grant PandaDoc refused is the one sent, not whatever the store holds by the time a caller looks.
                refused.RefusedGrant ??= sent;
                IReadOnlyList<PandaDocOAuthGrant> predecessors = Array.Empty<PandaDocOAuthGrant>();
                if (_unsaved.TryGetValue(id, out var unsaved) && SameTokens(unsaved.Grant, sent))
                {
                    predecessors = unsaved.Replaces;
                    if (_unsaved.TryRemove(new KeyValuePair<string, UnsavedGrant>(id, unsaved)))
                    {
                        // The grant this process never stored is dead, and so is every grant it replaced: their refresh tokens were rotated.
                        _spent[id] = unsaved.Replaces.ToArray();
                    }
                }

                PandaDocOAuthGrant? current = null;
                try
                {
                    current = await ReadGrantAsync(store, id, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }

                if (current != null
                    && !string.IsNullOrWhiteSpace(current.AccessToken)
                    && !string.IsNullOrWhiteSpace(current.RefreshToken)
                    && (!string.Equals(current.RefreshToken, sent.RefreshToken, StringComparison.Ordinal) || !string.Equals(current.AccessToken, sent.AccessToken, StringComparison.Ordinal))
                    // A grant the refused one replaced is not another process's rotation: its refresh token was spent to issue the refused grant.
                    && !IsSpentGrant(id, current)
                    && !predecessors.Any(old => SameTokens(old, current)))
                {
                    return current;
                }


                throw;
            }
        }

        /// <summary>
        /// Closes the token client's connections. From the moment this starts, no new token POST is sent: a refresh or exchange that has not
        /// sent its POST throws <see cref="ObjectDisposedException"/> without calling PandaDoc. A token POST already sent is waited for first,
        /// so the grant it rotated is stored: up to the attempt timeout for each try and the 429 wait between tries that
        /// <see cref="PandaDocClientOptions.AuthorizationRateLimitRetries"/> allows, plus the waits between token store write tries
        /// (<see cref="PandaDocClientOptions.TokenStoreWriteAttempts"/>), never longer than <see cref="PandaDocClientOptions.AuthorizationDrainTimeout"/>.
        /// That cap can cut off a slow store write, leaving the rotated grant unstored. A POST still running at that deadline is aborted and its caller gets <see cref="ObjectDisposedException"/>.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_flightLock)
            {
                // A POST registers in _committed under this lock only while _closing is false, so after this every POST that can still be sent is in _committed.
                _closing = true;
            }

            var deadline = Environment.TickCount64 + (long)_options.AuthorizationDrainWait().TotalMilliseconds;
            while (true)
            {
                Task[] committed;
                lock (_flightLock)
                {
                    committed = new Task[_committed.Count];
                    _committed.CopyTo(committed);
                }

                var remaining = deadline - Environment.TickCount64;
                if (committed.Length == 0 || remaining <= 0)
                {
                    break;
                }

                try
                {
                    Task.WaitAll(committed, TimeSpan.FromMilliseconds(remaining));
                }
                catch (Exception)
                {
                }
            }

            _http.Dispose();
        }

        /// <summary>
        /// Drops what this client remembers for <paramref name="credentialId"/>: its proactive-refresh wait and, when no POST holds it, its POST gate.
        /// Called when the credential is disconnected or deleted.
        /// </summary>
        internal void Forget(string credentialId)
        {
            if (string.IsNullOrWhiteSpace(credentialId))
            {
                return;
            }

            var id = credentialId.Trim();
            _refreshRetryAt.TryRemove(id, out _);
            _unsaved.TryRemove(id, out _);
            _spent.TryRemove(id, out _);
            lock (_flightLock)
            {
                if (_postGates.TryGetValue(id, out var gate) && gate.Users == 0)
                {
                    _postGates.Remove(id);
                }
            }
        }

        /// <summary>Credentials with a POST gate, a refresh wait, or a grant not yet stored. For tests.</summary>
        internal int RememberedCredentials
        {
            get
            {
                lock (_flightLock)
                {
                    return _postGates.Count + _refreshRetryAt.Count + _unsaved.Count + _spent.Count;
                }
            }
        }

        private PostGate EnterGate(string id)
        {
            lock (_flightLock)
            {
                if (!_postGates.TryGetValue(id, out var gate))
                {
                    gate = new PostGate();
                    _postGates[id] = gate;
                }

                gate.Users++;
                return gate;
            }
        }

        /// <summary>Takes the POST gate for <paramref name="id"/> only when it is free. Null when a refresh or another write holds it.</summary>
        private PostGate? TryEnterGate(string id)
        {
            var gate = EnterGate(id);
            if (gate.Semaphore.Wait(0))
            {
                return gate;
            }

            LeaveGate(id, gate, false);
            return null;
        }

        private void LeaveGate(string id, PostGate gate, bool held)
        {
            lock (_flightLock)
            {
                if (held)
                {
                    gate.Semaphore.Release();
                }

                gate.Users--;
                if (gate.Users == 0 && _postGates.TryGetValue(id, out var current) && ReferenceEquals(current, gate))
                {
                    _postGates.Remove(id);
                }
            }
        }

        /// <summary>
        /// Commits <paramref name="flight"/> and runs its POST, and the store write after it, as work <see cref="Dispose"/> waits for.
        /// Throws <see cref="ObjectDisposedException"/>, not sent, once <see cref="Dispose"/> has begun, and <see cref="OperationCanceledException"/>, not sent,
        /// when every caller left before the send point. <paramref name="sending"/>, when set, runs before the commit, so what it marks is already held
        /// when the flight commits and no caller cancel can fall between the two; what it returns is disposed once <paramref name="post"/> finishes,
        /// or at once when the commit fails.
        /// </summary>
        private async Task<PandaDocOAuthGrant> CommittedAsync(PandaDocFlightWork flight, Func<Task<PandaDocOAuthGrant>> post, Func<IDisposable?>? sending = null)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_flightLock)
            {
                if (_closing)
                {
                    throw new ObjectDisposedException(nameof(PandaDocOAuth), "PandaDoc OAuth token client was disposed before the token call was sent. Nothing was sent.");
                }

                _committed.Add(done.Task);
            }

            IDisposable? running = null;
            try
            {
                running = sending?.Invoke();
                if (!flight.Commit())
                {
                    // Every caller left before the POST: do not spend the refresh token or the code.
                    throw new OperationCanceledException(flight.Token);
                }

                // MarkSent returns false only before Commit; after a successful Commit it always succeeds.
                flight.MarkSent();
                return await post().ConfigureAwait(false);
            }
            finally
            {
                running?.Dispose();
                lock (_flightLock)
                {
                    _committed.Remove(done.Task);
                }

                done.TrySetResult();
            }
        }

        private static SocketsHttpHandler CreateTransport(PandaDocClientOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            options.Validate();
            return new SocketsHttpHandler
            {
                ConnectTimeout = options.ConnectTimeout,
                PooledConnectionLifetime = options.ConnectionLifetime,
                PooledConnectionIdleTimeout = options.ConnectionIdleTimeout
            };
        }

        private async Task<PandaDocOAuthGrant> ExchangeCoreAsync(PandaDocOAuthApp app, PandaDocOAuthCode code, string credentialId, IPandaDocTokenStoreAsync store, string scope, Action<PandaDocOAuthGrant>? exchanged, CancellationToken cancellationToken, Func<IDisposable?>? sending = null)
        {
            if (app == null)
            {
                throw new ArgumentNullException(nameof(app));
            }

            if (code == null)
            {
                throw new ArgumentNullException(nameof(code));
            }

            if (store == null)
            {
                throw new ArgumentNullException(nameof(store));
            }

            var id = RequireId(credentialId);
            return await ShareAsync(ExchangeFlightPrefix + id, cancellationToken, async flight =>
            {
                // The code is spent once sent, so the POST and the store write run to completion even when the caller leaves.
                return await CommittedAsync(flight, async () =>
                {
                    var grant = await PostAsync(store, id, scope, new Dictionary<string, string>
                    {
                        ["grant_type"] = "authorization_code",
                        ["client_id"] = app.ClientId,
                        ["client_secret"] = app.ClientSecret,
                        ["code"] = code.Value,
                        ["scope"] = scope
                    }, null).ConfigureAwait(false);
                    try
                    {
                        exchanged?.Invoke(grant);
                    }
                    catch (Exception)
                    {
                    }

                    return grant;
                }, sending).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private async Task<PandaDocOAuthGrant> PostAsync(IPandaDocTokenStoreAsync store, string credentialId, string scope, Dictionary<string, string> fields, PandaDocOAuthGrant? previous)
        {
            // Never observes a caller's token: see RefreshCoreAsync. Only the attempt timeout, which is always finite, ends a send.
            var cancellationToken = CancellationToken.None;
            var url = PandaDocUrls.ApiRoot(_options.BaseUrl) + TokenPath;
            var attempt = _options.AuthorizationAttemptTimeout();
            var rateLimitRetries = _options.AuthorizationRateLimitRetries;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Content = new FormUrlEncodedContent(fields);
                request.Headers.Remove("Authorization");
                var started = new StrongBox<bool>(false);
                request.Options.Set(StartedOption, started);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Arm(limit, attempt);
                HttpResponseMessage response;
                string body;
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                    try
                    {
                        body = response.Content == null ? "" : await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    if (!limit.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
                    {
                        // Dispose closed the connection after its drain wait: report that, not an attempt timeout.
                        throw new ObjectDisposedException("PandaDoc OAuth token client was disposed while the token call was running" + (started.Value ? "; the call was sent and any grant it rotated was not stored." : "; nothing was sent."), ex);
                    }

                    throw new PandaDocTimeoutException("PandaDoc OAuth token call exceeded its attempt timeout of " + attempt + ".", started.Value, ex);
                }

                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.TooManyRequests && rateLimitRetries > 0)
                    {
                        rateLimitRetries--;
                        await Task.Delay(TokenDelay(response), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        ThrowTokenFailure(credentialId, (int)response.StatusCode, body, response);
                    }

                    OAuth2AccessTokenResponse? parsed;
                    try
                    {
                        parsed = ParseJson<OAuth2AccessTokenResponse>(body);
                    }
                    catch (JsonException)
                    {
                        throw new PandaDocRejectedException("PandaDoc token response was not JSON.");
                    }

                    if (parsed == null || string.IsNullOrWhiteSpace(parsed.AccessToken))
                    {
                        throw new PandaDocRejectedException("PandaDoc token response did not include an access token.");
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.TokenType) && !string.Equals(parsed.TokenType, BearerTokenType, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new PandaDocRejectedException("PandaDoc token response used an unexpected token type.");
                    }

                    var refresh = previous?.RefreshToken ?? "";
                    if (!string.IsNullOrWhiteSpace(parsed.RefreshToken))
                    {
                        refresh = parsed.RefreshToken;
                    }

                    var grant = new PandaDocOAuthGrant
                    {
                        CredentialId = credentialId,
                        AccessToken = parsed.AccessToken,
                        RefreshToken = refresh,
                        AccessExpiresAt = ExpiresAt(parsed.ExpiresIn),
                        Scope = string.IsNullOrWhiteSpace(parsed.Scope) ? scope : parsed.Scope,
                        IssuedAt = DateTimeOffset.UtcNow
                    };
                    await StoreIssuedAsync(store, credentialId, previous, grant).ConfigureAwait(false);
                    return grant;
                }
            }
        }

        /// <summary>
        /// Stores a grant PandaDoc just issued, trying <see cref="PandaDocClientOptions.TokenStoreWriteAttempts"/> times
        /// <see cref="PandaDocClientOptions.TokenStoreWriteRetryDelay"/> apart. When every try fails, the failure is reported through
        /// <see cref="PandaDocClientOptions.OnCall"/> and the grant is still returned: the response is the only copy of a rotated refresh token.
        /// A refreshed grant is also kept in memory, and <see cref="ReadGrantAsync"/> returns it and tries the write again.
        /// An exchanged grant is only returned; the registry binds the workspace from the grant in hand and writes it under the workspace's credential id.
        /// A refresh runs this under the credential's POST gate, and <see cref="ReadGrantAsync"/> writes an unsaved grant only under that gate,
        /// so two writes for one credential never race.
        /// </summary>
        private async Task StoreIssuedAsync(IPandaDocTokenStoreAsync store, string credentialId, PandaDocOAuthGrant? previous, PandaDocOAuthGrant grant)
        {
            var started = Environment.TickCount64;
            var attempts = _options.TokenStoreWriteAttempts;
            IReadOnlyList<PandaDocOAuthGrant> replaces = Array.Empty<PandaDocOAuthGrant>();
            for (var attempt = 1; ; attempt++)
            {
                // Read again on every try: the store can hold the sent grant or, when the sent grant was never stored, any grant it replaced.
                replaces = Predecessors(credentialId, previous);
                try
                {
                    if (await PersistAsync(store, credentialId, grant, replaces).ConfigureAwait(false))
                    {
                        _unsaved.TryRemove(credentialId, out _);
                    }

                    // Otherwise the store holds none of the grants this one replaces: a disconnect or a newer approval, which the store keeps.
                    return;
                }
                catch (Exception) when (attempt < attempts)
                {
                    await Task.Delay(_options.TokenStoreWriteRetryDelay).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (previous != null)
                    {
                        // A refresh: the spent refresh token is useless, so this process keeps the new grant and keeps trying to store it.
                        _unsaved[credentialId] = new UnsavedGrant(grant, replaces, Environment.TickCount64 + (long)_options.TokenStoreWriteRetryDelay.TotalMilliseconds);
                    }

                    Report(credentialId, started, ex);
                    return;
                }
            }
        }

        /// <summary>
        /// The grants a refresh of <paramref name="previous"/> may overwrite: <paramref name="previous"/> itself and, when it was never stored,
        /// the grants it replaced. Empty for a code exchange.
        /// </summary>
        private IReadOnlyList<PandaDocOAuthGrant> Predecessors(string credentialId, PandaDocOAuthGrant? previous)
        {
            if (previous == null)
            {
                return Array.Empty<PandaDocOAuthGrant>();
            }

            var list = new List<PandaDocOAuthGrant> { previous };
            if (_unsaved.TryGetValue(credentialId, out var earlier) && SameTokens(earlier.Grant, previous))
            {
                list.AddRange(earlier.Replaces);
            }

            return list;
        }

        /// <summary>
        /// Writes <paramref name="grant"/>. With a guarded store and known predecessors, writes only over one of <paramref name="replaces"/>.
        /// True when the store now holds <paramref name="grant"/>; false when a guarded write was skipped because the store holds something else.
        /// </summary>
        private static async Task<bool> PersistAsync(IPandaDocTokenStoreAsync store, string credentialId, PandaDocOAuthGrant grant, IReadOnlyList<PandaDocOAuthGrant> replaces)
        {
            if (replaces.Count == 0 || store is not IPandaDocGuardedTokenStore guarded)
            {
                await store.WriteAsync(credentialId, grant, CancellationToken.None).ConfigureAwait(false);
                return true;
            }

            foreach (var spent in replaces)
            {
                if (await guarded.WriteIfCurrentAsync(credentialId, spent, grant).ConfigureAwait(false))
                {
                    return true;
                }
            }

            return SameTokens(await store.ReadAsync(credentialId, CancellationToken.None).ConfigureAwait(false), grant);
        }

        /// <summary>
        /// Reads the stored grant for <paramref name="credentialId"/>. When an issued grant could not be stored (<see cref="StoreIssuedAsync"/>),
        /// returns that grant while the store still holds a grant it replaces, and tries the write again at most once per
        /// <see cref="PandaDocClientOptions.TokenStoreWriteRetryDelay"/>, only when the credential's POST gate is free (a refresh in flight writes its own grant).
        /// When the store holds something else (another process, a disconnect, a new approval), the unsaved grant is dropped and the store wins.
        /// When the store read throws and an unsaved grant is held, that grant is returned; otherwise the store error is thrown.
        /// </summary>
        internal async ValueTask<PandaDocOAuthGrant?> ReadGrantAsync(IPandaDocTokenStoreAsync store, string credentialId, CancellationToken cancellationToken)
        {
            PandaDocOAuthGrant? stored;
            try
            {
                stored = await store.ReadAsync(credentialId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && _unsaved.TryGetValue(credentialId, out var held))
            {
                // The store is down, and this process holds the newest grant: the one the store could not save. Keep using it.
                return held.Grant;
            }

            if (_spent.TryGetValue(credentialId, out var spent) && !spent.Any(old => SameTokens(old, stored)))
            {
                _spent.TryRemove(new KeyValuePair<string, PandaDocOAuthGrant[]>(credentialId, spent));
            }

            if (!_unsaved.TryGetValue(credentialId, out var pending))
            {
                return stored;
            }

            if (SameTokens(stored, pending.Grant) || !pending.Replaces.Any(old => SameTokens(stored, old)))
            {
                _unsaved.TryRemove(new KeyValuePair<string, UnsavedGrant>(credentialId, pending));
                return stored;
            }

            if (Environment.TickCount64 >= pending.RetryAt)
            {
                var gate = TryEnterGate(credentialId);
                if (gate != null)
                {
                    try
                    {
                        // Under the gate no refresh can write; still write only the grant that is unsaved now.
                        if (_unsaved.TryGetValue(credentialId, out var current) && ReferenceEquals(current, pending))
                        {
                            if (await PersistAsync(store, credentialId, pending.Grant, pending.Replaces).ConfigureAwait(false))
                            {
                                _unsaved.TryRemove(new KeyValuePair<string, UnsavedGrant>(credentialId, pending));
                            }
                            else
                            {
                                pending.RetryAt = Environment.TickCount64 + (long)_options.TokenStoreWriteRetryDelay.TotalMilliseconds;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Reported once when the grant was issued; keep using it and try again later.
                        pending.RetryAt = Environment.TickCount64 + (long)_options.TokenStoreWriteRetryDelay.TotalMilliseconds;
                    }
                    finally
                    {
                        LeaveGate(credentialId, gate, true);
                    }
                }
            }

            return pending.Grant;
        }

        /// <summary>
        /// True when <paramref name="grant"/> is a stored grant whose refresh token is known spent: one an unsaved grant replaced,
        /// or one replaced by an unsaved grant PandaDoc then refused. Such a grant is never adopted.
        /// </summary>
        internal bool IsSpentGrant(string credentialId, PandaDocOAuthGrant? grant)
        {
            if (grant == null || string.IsNullOrWhiteSpace(credentialId))
            {
                return false;
            }

            var id = credentialId.Trim();
            if (_unsaved.TryGetValue(id, out var pending) && pending.Replaces.Any(old => SameTokens(old, grant)))
            {
                return true;
            }

            return _spent.TryGetValue(id, out var spent) && spent.Any(old => SameTokens(old, grant));
        }

        /// <summary>True when <paramref name="grant"/> has an access token that has not expired (or whose expiry is unknown).</summary>
        internal static bool StillValid(PandaDocOAuthGrant? grant)
        {
            return grant != null
                && !string.IsNullOrWhiteSpace(grant.AccessToken)
                && (grant.AccessExpiresAt == DateTimeOffset.MinValue || grant.AccessExpiresAt > DateTimeOffset.UtcNow);
        }

        /// <summary>True when an issued grant for <paramref name="credentialId"/> is waiting to be stored.</summary>
        internal bool HasUnsavedGrant(string credentialId)
        {
            return !string.IsNullOrWhiteSpace(credentialId) && _unsaved.ContainsKey(credentialId.Trim());
        }

        private static bool SameTokens(PandaDocOAuthGrant? left, PandaDocOAuthGrant? right)
        {
            return left != null
                && right != null
                && string.Equals(left.AccessToken, right.AccessToken, StringComparison.Ordinal)
                && string.Equals(left.RefreshToken, right.RefreshToken, StringComparison.Ordinal);
        }

        private void Report(string credentialId, long started, Exception error)
        {
            try
            {
                using var notice = new HttpRequestMessage(HttpMethod.Post, PandaDocUrls.ApiRoot(_options.BaseUrl) + TokenPath);
                var workspaceId = PandaDocCredential.WorkspaceIdOf(credentialId);
                if (workspaceId != null)
                {
                    notice.Options.Set(PandaDocCredential.WorkspaceOption, workspaceId);
                }

                PandaDocResilienceHandler.Publish(_options, notice, started, 0, "POST " + TokenPath, 1, "", null, error, PandaDocCorrelation.Current);
            }
            catch (Exception)
            {
            }
        }

        private DateTimeOffset FreshUntil()
        {
            var now = DateTimeOffset.UtcNow;
            try
            {
                return now + _options.AccessTokenRefreshLead;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MaxValue;
            }
        }

        private TimeSpan TokenDelay(HttpResponseMessage response)
        {
            var wait = PandaDocRetryClassifier.RetryAfter(response)
                ?? _options.RateLimitDelay
                ?? _options.AuthorizationRateLimitDelay;
            if (wait < TimeSpan.Zero)
            {
                wait = TimeSpan.Zero;
            }

            if (wait > _options.RateLimitMaxDelay)
            {
                wait = _options.RateLimitMaxDelay;
            }

            return wait;
        }

        private static PandaDocReauthorizationRequiredException NoRefreshToken(string credentialId, PandaDocOAuthGrant? read)
        {
            return new PandaDocReauthorizationRequiredException("PandaDoc has no refresh token for this credential. Approve the app again.", PandaDocCredential.WorkspaceIdOf(credentialId))
            {
                RefusedGrant = read
            };
        }

        private static void ThrowTokenFailure(string credentialId, int status, string body, HttpResponseMessage response)
        {
            if (status == (int)HttpStatusCode.BadRequest || status == (int)HttpStatusCode.Unauthorized)
            {
                string? error = null;
                try
                {
                    error = ParseJson<OAuth2AccessTokenError>(body)?.Error;
                }
                catch (JsonException)
                {
                }

                if (string.Equals(error, InvalidGrantError, StringComparison.Ordinal))
                {
                    throw new PandaDocReauthorizationRequiredException("PandaDoc rejected the OAuth grant (" + InvalidGrantError + "). Approve the app again.", PandaDocCredential.WorkspaceIdOf(credentialId));
                }
            }

            var headers = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
            {
                headers[header.Key] = header.Value;
            }

            var failure = new PandaDocApiException("The HTTP status code of the response was not expected (" + status + ").", status, body, headers, null);
            PandaDocOutcome.NoteMethod(failure, "POST");
            throw failure;
        }

        /// <summary>
        /// Settings for the hand-written token and member parses. A serializer built with <see cref="JsonSerializer.Create(JsonSerializerSettings)"/>
        /// ignores <see cref="JsonConvert.DefaultSettings"/>, so a host's global settings (missing-member errors, type names) never apply here.
        /// Dates stay strings: none of the parsed fields is a date type.
        /// </summary>
        private static readonly JsonSerializerSettings ParseSettings = new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Ignore,
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            DateParseHandling = DateParseHandling.None,
            CheckAdditionalContent = true
        };

        /// <summary>Parses <paramref name="body"/> with <see cref="ParseSettings"/>, never the host's global JSON settings. Throws <see cref="JsonException"/> on bad JSON.</summary>
        internal static T? ParseJson<T>(string body)
            where T : class
        {
            var serializer = JsonSerializer.Create(ParseSettings);
            using var reader = new JsonTextReader(new System.IO.StringReader(body ?? ""));
            return serializer.Deserialize<T>(reader);
        }

        private static DateTimeOffset ExpiresAt(double? expiresIn)
        {
            if (expiresIn == null || !double.IsFinite(expiresIn.Value) || expiresIn.Value <= 0 || expiresIn.Value > TimeSpan.MaxValue.TotalSeconds)
            {
                return DateTimeOffset.MinValue;
            }

            try
            {
                return DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value);
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MaxValue;
            }
        }

        private static void Arm(CancellationTokenSource source, TimeSpan timeout)
        {
            if (timeout == Timeout.InfiniteTimeSpan || timeout <= TimeSpan.Zero)
            {
                return;
            }

            var max = TimeSpan.FromMilliseconds(int.MaxValue - 1);
            source.CancelAfter(timeout > max ? max : timeout);
        }

        private static string RequireId(string credentialId)
        {
            if (string.IsNullOrWhiteSpace(credentialId))
            {
                throw new ArgumentException("A credential id is required.", nameof(credentialId));
            }

            return credentialId.Trim();
        }

        private static void RememberScope(string state, string scope)
        {
            var now = Environment.TickCount64;
            var limit = ScopeLifetime();
            foreach (var pair in Scopes)
            {
                if (now - pair.Value.CreatedAt >= limit)
                {
                    Scopes.TryRemove(pair.Key, out _);
                }
            }

            Scopes[state] = new ScopeMemory(scope, now);
        }

        private static string PeekScope(string state)
        {
            if (string.IsNullOrEmpty(state) || !Scopes.TryGetValue(state, out var remembered) || string.IsNullOrWhiteSpace(remembered.Scope))
            {
                return DefaultScope;
            }

            if (Environment.TickCount64 - remembered.CreatedAt >= ScopeLifetime())
            {
                Scopes.TryRemove(state, out _);
                return DefaultScope;
            }

            return remembered.Scope;
        }

        private static long ScopeLifetime()
        {
            return (long)TimeSpan.FromSeconds(AuthorizationCodeLifetimeSeconds).TotalMilliseconds;
        }

        private Task<PandaDocOAuthGrant> ShareAsync(string credentialId, CancellationToken cancellationToken, Func<PandaDocFlightWork, Task<PandaDocOAuthGrant>> work)
        {
            // One shared helper: a caller never joins a flight whose work was cancelled.
            return PandaDocSingleFlight.ShareWorkAsync(_flightLock, _flights, credentialId, cancellationToken, work);
        }

        /// <summary>A refreshed grant PandaDoc issued that the store write could not save, and the grants the store may still hold that it replaces.</summary>
        private sealed class UnsavedGrant
        {

            private long _retryAt;

            public UnsavedGrant(PandaDocOAuthGrant grant, IReadOnlyList<PandaDocOAuthGrant> replaces, long retryAt)
            {
                Grant = grant;
                Replaces = replaces;
                _retryAt = retryAt;
            }

            public PandaDocOAuthGrant Grant { get; }

            /// <summary>The sent grant, newest first, then the grants it replaced when it was never stored either. Never empty.</summary>
            public IReadOnlyList<PandaDocOAuthGrant> Replaces { get; }

            /// <summary><see cref="Environment.TickCount64"/> before which the write is not tried again.</summary>
            public long RetryAt
            {
                get => Volatile.Read(ref _retryAt);
                set => Volatile.Write(ref _retryAt, value);
            }

        }

        private sealed class PostGate
        {

            public SemaphoreSlim Semaphore { get; } = new SemaphoreSlim(1, 1);

            /// <summary>Callers holding or waiting on <see cref="Semaphore"/>. Changed under the flight lock.</summary>
            public int Users { get; set; }

        }

        private readonly struct ScopeMemory
        {

            public ScopeMemory(string scope, long createdAt)
            {
                Scope = scope;
                CreatedAt = createdAt;
            }

            public string Scope { get; }

            public long CreatedAt { get; }

        }

        private sealed class TokenSendHandler : DelegatingHandler
        {

            public TokenSendHandler(HttpMessageHandler inner)
                : base(inner)
            {
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Options.TryGetValue(StartedOption, out var started) && started != null)
                {
                    started.Value = true;
                }

                request.Headers.Remove("Authorization");
                return base.SendAsync(request, cancellationToken);
            }

        }

    }

}
