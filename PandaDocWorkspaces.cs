using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace PandaDocDotNetSDK
{

    public sealed class PandaDocDocumentRef
    {

        public PandaDocDocumentRef(string workspaceId, string documentId)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                throw new ArgumentException("A workspace id is required.", nameof(workspaceId));
            }

            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("A document id is required.", nameof(documentId));
            }

            WorkspaceId = workspaceId.Trim();
            DocumentId = documentId.Trim();
        }

        public string WorkspaceId { get; }

        public string DocumentId { get; }

    }

    public sealed class PandaDocCreatedDocument
    {

        public required PandaDocDocumentRef Document { get; init; }

        public required DocumentCreateResponse Response { get; init; }

    }

    public sealed class PandaDocWorkspaceProvision
    {

        public required string Name { get; init; }

        public required string ServiceUserEmail { get; init; }

        public string FirstName { get; init; } = "Service";

        public string LastName { get; init; } = "Account";

        public UserLicenseEnum License { get; init; } = UserLicenseEnum.Full;

        public bool NotifyUser { get; init; }

        public bool NotifyWorkspaceAdmins { get; init; }

    }

    public sealed class PandaDocProvisionResult
    {

        public required string WorkspaceId { get; init; }

        public required string Name { get; init; }

        public required string UserId { get; init; }

        public required string Key { get; init; }

    }

    /// <summary>Why a registry-wide walk did not finish a workspace.</summary>
    public enum PandaDocSkipKind
    {

        /// <summary>The workspace's walk failed, for example with <see cref="PandaDocReauthorizationRequiredException"/> or an HTTP error.</summary>
        Failed,

        /// <summary>
        /// The workspace's walk filled its page cap. <see cref="PandaDocSkippedWorkspace.Error"/> is the <see cref="PandaDocPageLimitException"/>;
        /// its <see cref="PandaDocPageLimitException.ResumePage"/> is where to continue that workspace.
        /// </summary>
        Truncated

    }

    /// <summary>
    /// A workspace a registry-wide walk could not finish, and why. The walk went on with the next workspace.
    /// </summary>
    public sealed class PandaDocSkippedWorkspace
    {

        /// <summary>Creates the record. <see cref="Kind"/> is <see cref="PandaDocSkipKind.Truncated"/> for a <see cref="PandaDocPageLimitException"/>, else <see cref="PandaDocSkipKind.Failed"/>.</summary>
        public PandaDocSkippedWorkspace(string workspaceId, Exception error)
        {
            WorkspaceId = workspaceId;
            Error = error;
            Kind = error is PandaDocPageLimitException ? PandaDocSkipKind.Truncated : PandaDocSkipKind.Failed;
        }

        /// <summary>The PandaDoc workspace id.</summary>
        public string WorkspaceId { get; }

        /// <summary>Whether the workspace's walk failed or stopped at its page cap.</summary>
        public PandaDocSkipKind Kind { get; }

        /// <summary>What ended that workspace's walk, such as <see cref="PandaDocReauthorizationRequiredException"/> or <see cref="PandaDocPageLimitException"/>.</summary>
        public Exception Error { get; }

    }

    /// <summary>
    /// Thrown at the end of a registry-wide walk called without a skipped list when one or more workspaces failed or were truncated.
    /// Every event the walk could read was yielded first. <see cref="Skipped"/> names each workspace and why;
    /// <see cref="AggregateException.InnerExceptions"/> holds the same errors in the same order.
    /// </summary>
    public sealed class PandaDocWorkspaceWalkException : AggregateException
    {

        /// <summary>Creates the exception from the workspaces the walk did not finish.</summary>
        public PandaDocWorkspaceWalkException(IReadOnlyList<PandaDocSkippedWorkspace> skipped)
            : base(Describe(skipped), Errors(skipped))
        {
            Skipped = skipped;
        }

        /// <summary>The workspaces the walk did not finish, in walk order.</summary>
        public IReadOnlyList<PandaDocSkippedWorkspace> Skipped { get; }

        private static string Describe(IReadOnlyList<PandaDocSkippedWorkspace> skipped)
        {
            if (skipped == null)
            {
                throw new ArgumentNullException(nameof(skipped));
            }

            var parts = new List<string>(skipped.Count);
            foreach (var item in skipped)
            {
                parts.Add(item.WorkspaceId + " (" + (item.Kind == PandaDocSkipKind.Truncated ? "truncated" : "failed") + ")");
            }

            return "PandaDoc walk did not finish " + skipped.Count + " workspace(s): " + string.Join(", ", parts) + ".";
        }

        private static IEnumerable<Exception> Errors(IReadOnlyList<PandaDocSkippedWorkspace> skipped)
        {
            var errors = new List<Exception>(skipped.Count);
            foreach (var item in skipped)
            {
                errors.Add(item.Error);
            }

            return errors;
        }

    }

    /// <summary>
    /// A workspace this process has connected. There is no secret and no token.
    /// </summary>
    public sealed class PandaDocConnectedWorkspace
    {

        /// <summary>The PandaDoc workspace id.</summary>
        public required string WorkspaceId { get; init; }

        /// <summary>The host's log label. It is not sent to PandaDoc.</summary>
        public required string Name { get; init; }

        /// <summary>API key or OAuth bearer.</summary>
        public required PandaDocCredentialScheme Scheme { get; init; }

        /// <summary>The local rate-limit window. Save it and pass it on the next connect.</summary>
        public required string QuotaOwnerId { get; init; }

        /// <summary>The user <c>members/current</c> returned, or null.</summary>
        public string? UserId { get; init; }

        /// <summary>
        /// True when the stored OAuth grant can no longer be refreshed (<c>invalid_grant</c> or no refresh token).
        /// The SDK stops calling the token endpoint for this workspace; calls continue with the current access token until it expires,
        /// then throw <see cref="PandaDocReauthorizationRequiredException"/>. Approve the app again and connect to clear it.
        /// </summary>
        public bool NeedsReauthorization { get; init; }

    }

    /// <summary>
    /// The browser step for one OAuth approval. Pass this object back to
    /// <see cref="PandaDocWorkspaces.CompleteAuthorizationAsync(string, string, PandaDocOAuthStart, string?, CancellationToken)"/>.
    /// <see cref="ToString"/> never includes the state.
    /// </summary>
    public sealed class PandaDocOAuthStart
    {

        /// <summary>The state this app issued. It is accepted once, before <see cref="ExpiresAt"/>. Treat it as a secret until it is used.</summary>
        public required string State { get; init; }

        /// <summary>The authorize URL to open in the browser.</summary>
        public required Uri Url { get; init; }

        /// <summary>When the state stops being accepted. Set from <see cref="PandaDocClientOptions.AuthorizationStateLifetime"/>.</summary>
        public DateTimeOffset ExpiresAt { get; init; }

        /// <summary>Describes the start without its state.</summary>
        public override string ToString()
        {
            return "PandaDocOAuthStart(expires=" + ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

    }

    /// <summary>
    /// One organization client, and a workspace client per connected credential.
    /// Workspace clients share one in-flight cap. Each quota owner keeps its own published window.
    /// Token-store calls never run while the registry holds its in-memory lock; calls for one credential id are serialized by a per-credential lock.
    /// </summary>
    public sealed class PandaDocWorkspaces : IPandaDocWorkspaces, IDisposable
    {

        /// <summary>Prefix of a grant stored before its workspace is known.</summary>
        private const string PendingPrefix = PandaDocOAuthGrant.PendingCredentialPrefix;

        /// <summary>Path of the call that names the workspace a bearer belongs to.</summary>
        private const string MemberPath = "/public/v1/members/current";

        private readonly object _gate = new object();

        /// <summary>
        /// Serializes token-store transactions per credential id, so a read-modify-write for one credential cannot interleave
        /// and a slow store call for one workspace does not hold up another. Always taken before <see cref="_gate"/>, never while holding it.
        /// </summary>
        private readonly StoreLocks _storeLocks = new StoreLocks();

        /// <summary>The store as every refresh this registry starts sees it.</summary>
        private readonly GuardedStore _guarded;

        private readonly PandaDocClient _organization;

        private readonly PandaDocClientOptions _options;

        private readonly PandaDocResilienceHandler _resilience;

        private readonly PandaDocOAuth? _oauth;

        private readonly PandaDocOAuthApp? _app;

        private readonly IPandaDocTokenStoreAsync _store;

        private readonly IPandaDocTokenStore? _syncStore;

        private readonly IPandaDocOAuthStateStoreAsync _states;

        private readonly IPandaDocOAuthStateStore? _syncStates;

        private readonly HttpClient _probe;

        private readonly bool _ownsOrganization;

        private readonly Dictionary<string, WorkspaceEntry> _entries = new Dictionary<string, WorkspaceEntry>(StringComparer.Ordinal);

        private readonly LinkedList<string> _lru = new LinkedList<string>();

        private readonly ConcurrentDictionary<string, DateTimeOffset> _pending = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        /// <summary>
        /// Pending ids abandoned in this process, with when the tombstone lapses: the longer of <see cref="PandaDocClientOptions.PendingAuthorizationLifetime"/>
        /// and <see cref="PandaDocClientOptions.AuthorizationStateLifetime"/>, plus <see cref="PandaDocClientOptions.AuthorizationDrainWait"/>, after the abandon.
        /// An exchange still running for one deletes its <c>pending:</c> row instead of writing it, and a bind refuses it.
        /// Recorded only for an approval this registry knew (an issued state, a pending row, an indexed or in-memory grant, or a running exchange),
        /// so arbitrary abandon strings do not grow it. Process-local: another node's running exchange is not stopped by it.
        /// Changed under the pending id's store lock; lapsed entries are swept with the pending index.
        /// </summary>
        private readonly ConcurrentDictionary<string, DateTimeOffset> _abandoned = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        /// <summary>Pending ids with a <see cref="CompleteAuthorizationAsync(string, string, string, string?, CancellationToken)"/> running, with how many.</summary>
        private readonly ConcurrentDictionary<string, int> _exchanging = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// Exchanged grants whose <c>pending:</c> row could not be stored, by pending id, so <see cref="RetryAuthorizationAsync"/> can still bind them.
        /// Dropped on bind, abandon, dispose, or once <see cref="PandaDocClientOptions.PendingAuthorizationLifetime"/> passes (swept by authorize,
        /// complete, retry, and abandon). Process-local and lost on restart.
        /// </summary>
        private readonly ConcurrentDictionary<string, PandaDocOAuthGrant> _exchanged = new ConcurrentDictionary<string, PandaDocOAuthGrant>(StringComparer.Ordinal);

        /// <summary>Message when this process stored a pending row the bind can no longer read.</summary>
        internal const string PendingNotVisibleMessage =
            "The pending authorization this process just stored is not visible in the token store. If another server abandoned the approval, "
            + "it stays refused. Otherwise check that the token store is read-your-writes consistent, then call RetryAuthorizationAsync with the same state.";

        private int _disposed;

        /// <summary>A registry for API-key workspaces only, around an organization client the host owns.</summary>
        public PandaDocWorkspaces(PandaDocClient organization)
            : this(organization, organization == null ? null : organization.Options, null, null, null, null)
        {
        }

        /// <summary>
        /// A registry that can also connect OAuth workspaces. <paramref name="tokenStore"/> is required when <paramref name="oauth"/> is set.
        /// Issued OAuth states are kept in this process (<see cref="PandaDocMemoryOAuthStateStore"/>).
        /// </summary>
        public PandaDocWorkspaces(PandaDocClient organization, PandaDocOAuth? oauth, PandaDocOAuthApp? app, IPandaDocTokenStoreAsync? tokenStore)
            : this(organization, organization == null ? null : organization.Options, null, oauth, app, tokenStore)
        {
        }

        /// <summary>
        /// A registry that can also connect OAuth workspaces, with a shared <paramref name="stateStore"/> for issued OAuth states
        /// so the redirect can reach any instance.
        /// </summary>
        public PandaDocWorkspaces(PandaDocClient organization, PandaDocOAuth? oauth, PandaDocOAuthApp? app, IPandaDocTokenStoreAsync? tokenStore, IPandaDocOAuthStateStoreAsync? stateStore)
            : this(organization, organization == null ? null : organization.Options, null, oauth, app, tokenStore, false, stateStore)
        {
        }

        internal PandaDocWorkspaces(PandaDocClient organization, PandaDocClientOptions? options, HttpMessageHandler? workspaceTransport, PandaDocOAuth? oauth, PandaDocOAuthApp? app, IPandaDocTokenStoreAsync? tokenStore, bool ownsOrganization = false, IPandaDocOAuthStateStoreAsync? stateStore = null)
        {
            _organization = organization ?? throw new ArgumentNullException(nameof(organization));
            _options = options ?? organization.Options ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();
            if (oauth != null && app == null)
            {
                throw new ArgumentException("An OAuth app is required when an OAuth client is supplied.", nameof(app));
            }

            if (oauth != null && tokenStore == null)
            {
                throw new InvalidOperationException("PandaDoc OAuth requires a token store.");
            }

            _oauth = oauth;
            _app = app;
            _ownsOrganization = ownsOrganization;
            _store = tokenStore ?? new PandaDocMemoryTokenStore();
            _guarded = new GuardedStore(this);
            _syncStore = _store as IPandaDocTokenStore;
            _states = stateStore ?? new PandaDocMemoryOAuthStateStore();
            _syncStates = _states as IPandaDocOAuthStateStore;
            var transport = workspaceTransport ?? CreateTransport(_options);
            _resilience = new PandaDocResilienceHandler(_options, transport, processWideLimits: true);
            var probeInner = workspaceTransport == null
                ? (HttpMessageHandler)CreateTransport(_options)
                : new SharedTransportHandler(workspaceTransport);
            _probe = new HttpClient(probeInner, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        /// <summary>The organization client: workspaces, users, and API keys.</summary>
        public PandaDocClient Organization => _organization;

        IPandaDocClient IPandaDocWorkspaces.Organization => _organization;

        /// <summary>The OAuth token client, or null for an API-key-only registry.</summary>
        public PandaDocOAuth? OAuth => _oauth;

        /// <summary>
        /// The token store as a synchronous store. Throws <see cref="InvalidOperationException"/> when the registry was built over an
        /// async-only store; use <see cref="AsyncTokenStore"/> then.
        /// </summary>
        public IPandaDocTokenStore TokenStore => _syncStore ?? throw new InvalidOperationException("PandaDoc token store is async-only. Use AsyncTokenStore.");

        /// <summary>The token store.</summary>
        public IPandaDocTokenStoreAsync AsyncTokenStore => _store;

        /// <summary>Per-credential store locks held or awaited right now. For tests.</summary>
        internal int StoreLockCount => _storeLocks.Count;

        /// <summary>The store of OAuth states this registry issued.</summary>
        public IPandaDocOAuthStateStoreAsync AuthorizationStates => _states;

        /// <summary>Installs an API key for a workspace the host already knows. Does not call PandaDoc.</summary>
        public PandaDocConnectedWorkspace ConnectApiKey(string workspaceId, string name, string apiKey, string? quotaOwnerId = null)
        {
            var id = RequireWorkspace(workspaceId);
            var label = RequireName(name);
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var credential = PandaDocCredential.ApiKey(apiKey, credentialId, quotaOwnerId);
            lock (_gate)
            {
                ThrowIfDisposed();
                Store(id, label, credential, null, null);
                return Snapshot(_entries[id]);
            }
        }

        /// <summary>
        /// Installs the grant already stored for this workspace. Does not call PandaDoc.
        /// Needs a synchronous <see cref="IPandaDocTokenStore"/>; with an async-only store, call <see cref="ConnectOAuthAsync"/>.
        /// </summary>
        public PandaDocConnectedWorkspace ConnectOAuth(string workspaceId, string name, string? quotaOwnerId = null)
        {
            var id = RequireWorkspace(workspaceId);
            var label = RequireName(name);
            var store = RequireSyncStore(nameof(ConnectOAuthAsync));
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var held = _storeLocks.Enter(credentialId);
            try
            {
                ThrowIfDisposed();
                // Through the OAuth client: a raw read can return the grant an unsaved refresh replaced, whose refresh token is spent.
                // The raw store is passed, not the guarded one: this call already holds the credential's store lock.
                var stored = _oauth != null ? _oauth.ReadGrantAsync(store, credentialId, CancellationToken.None).AsTask().GetAwaiter().GetResult() : store.Read(credentialId);
                var grant = RequireStoredGrant(id, credentialId, stored);
                return Install(id, label, grant, credentialId, quotaOwnerId);
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>Installs the grant already stored for this workspace. Does not call PandaDoc.</summary>
        public async Task<PandaDocConnectedWorkspace> ConnectOAuthAsync(string workspaceId, string name, string? quotaOwnerId = null, CancellationToken cancellationToken = default)
        {
            var id = RequireWorkspace(workspaceId);
            var label = RequireName(name);
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var held = await _storeLocks.EnterAsync(cancellationToken, credentialId).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                // See ConnectOAuth: read through the OAuth client, over the raw store because the store lock is held.
                var stored = _oauth != null
                    ? await _oauth.ReadGrantAsync(_store, credentialId, cancellationToken).ConfigureAwait(false)
                    : await _store.ReadAsync(credentialId, cancellationToken).ConfigureAwait(false);
                var grant = RequireStoredGrant(id, credentialId, stored);
                return Install(id, label, grant, credentialId, quotaOwnerId);
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>
        /// Starts an authorization-code approval and records the state so only this state is accepted back, once, within
        /// <see cref="PandaDocClientOptions.AuthorizationStateLifetime"/>. The host opens <see cref="PandaDocOAuthStart.Url"/> and passes the redirect
        /// to <see cref="CompleteAuthorizationAsync(string, string, PandaDocOAuthStart, string?, CancellationToken)"/>.
        /// Needs a synchronous <see cref="IPandaDocOAuthStateStore"/> and <see cref="IPandaDocTokenStore"/> (it deletes expired pending grants);
        /// with an async-only store, call <see cref="AuthorizeAsync"/>.
        /// </summary>
        public PandaDocOAuthStart Authorize(string scope = PandaDocOAuth.DefaultScope)
        {
            var app = RequireOAuthApp();
            var store = RequireSyncStore(nameof(AuthorizeAsync));
            var issued = Issue(scope);
            if (_syncStates == null)
            {
                throw new InvalidOperationException("PandaDoc OAuth state store is async-only. Call AuthorizeAsync.");
            }

            SweepPending(store);
            _syncStates.Save(issued);
            return Start(app, issued);
        }

        /// <summary>
        /// Starts an authorization-code approval and records the state in <see cref="AuthorizationStates"/>.
        /// See <see cref="Authorize"/>.
        /// </summary>
        public async Task<PandaDocOAuthStart> AuthorizeAsync(string scope = PandaDocOAuth.DefaultScope, CancellationToken cancellationToken = default)
        {
            var app = RequireOAuthApp();
            var issued = Issue(scope);
            await SweepPendingAsync().ConfigureAwait(false);
            await _states.SaveAsync(issued, cancellationToken).ConfigureAwait(false);
            return Start(app, issued);
        }

        /// <summary>
        /// Exchanges one redirect and reads the member's current workspace. This is the first approval, not a reconnect.
        /// <paramref name="state"/> must be a state this registry issued from <see cref="Authorize"/> or <see cref="AuthorizeAsync"/>,
        /// not yet used and not expired; the redirect's own state must equal it. Otherwise this throws
        /// <see cref="PandaDocOAuthRedirectException"/> before any token call.
        /// </summary>
        public async Task<PandaDocConnectedWorkspace> CompleteAuthorizationAsync(string name, string redirect, string state, string? quotaOwnerId = null, CancellationToken cancellationToken = default)
        {
            var label = RequireName(name);
            var redirectUri = RequireRedirect(redirect);
            if (string.IsNullOrWhiteSpace(state))
            {
                throw new ArgumentException("A state is required.", nameof(state));
            }

            var app = RequireOAuthApp();
            var oauth = _oauth!;
            var expected = state.Trim();
            if (!PandaDocOAuthCode.StateMatches(redirectUri, expected))
            {
                throw PandaDocOAuthCode.StateMismatch();
            }

            var pendingId = PendingId(expected);
            SweepExchanged();
            // Marked running before the state is taken, so an abandon either takes the state first (this call then finds none)
            // or sees this exchange and leaves a tombstone. The mark is handed to the token POST just before it commits, so it lasts until the
            // pending row is written even when the caller cancels. The tombstone is process-local: an abandon on another node only takes the state.
            var hold = new ExchangeHold(this, pendingId);
            try
            {
                var issued = await _states.TakeAsync(expected, cancellationToken).ConfigureAwait(false);
                if (issued == null || !string.Equals(issued.State, expected, StringComparison.Ordinal) || issued.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    throw new PandaDocOAuthRedirectException("PandaDoc rejected the OAuth redirect because its state was not issued by this app, has expired, or was already used.");
                }

                if (IsAbandoned(pendingId))
                {
                    throw new PandaDocOAuthRedirectException("PandaDoc rejected the OAuth redirect because its approval was abandoned.");
                }

                var code = PandaDocOAuthCode.FromRedirect(redirectUri, expected);
                // The pending row is written through the guarded store, under the pending id's store lock (see LockedWriteAsync): an abandon that lands
                // while the POST runs leaves a tombstone, and the write then deletes the row instead. The index entry is recorded inside the exchange,
                // so a caller that cancels after the POST still leaves it indexed for the sweep; when every store write failed, the grant is also kept
                // in memory for RetryAuthorizationAsync until PendingAuthorizationLifetime passes.
                var grant = await oauth.ExchangeAsync(app, code, pendingId, _guarded, issued.Scope, exchanged => TrackPending(pendingId, exchanged), cancellationToken, hold.Claim).ConfigureAwait(false);
                return await BindGrantAsync(label, grant, pendingId, quotaOwnerId, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                hold.Release();
            }
        }

        /// <summary>Exchanges the redirect from <see cref="Authorize"/> and reads the member's current workspace.</summary>
        public Task<PandaDocConnectedWorkspace> CompleteAuthorizationAsync(string name, string redirect, PandaDocOAuthStart start, string? quotaOwnerId = null, CancellationToken cancellationToken = default)
        {
            if (start == null)
            {
                throw new ArgumentNullException(nameof(start));
            }

            return CompleteAuthorizationAsync(name, redirect, start.State, quotaOwnerId, cancellationToken);
        }

        /// <summary>
        /// Finishes a stored approval after <c>members/current</c> failed. Does not exchange the code again.
        /// A pending grant older than <see cref="PandaDocClientOptions.PendingAuthorizationLifetime"/> is deleted and rejected.
        /// When the exchange could not store the <c>pending:</c> row, the grant this process kept in memory is used instead; after a process restart
        /// that grant is gone and the member must approve the app again.
        /// </summary>
        public async Task<PandaDocConnectedWorkspace> RetryAuthorizationAsync(string name, string state, string? quotaOwnerId = null, CancellationToken cancellationToken = default)
        {
            var label = RequireName(name);
            if (string.IsNullOrWhiteSpace(state))
            {
                throw new ArgumentException("A state is required.", nameof(state));
            }

            var pendingId = PendingId(state);
            var grant = await _store.ReadAsync(pendingId, cancellationToken).ConfigureAwait(false);
            var inMemory = false;
            if ((grant == null || string.IsNullOrWhiteSpace(grant.AccessToken)) && _exchanged.TryGetValue(pendingId, out var held) && !IsAbandoned(pendingId))
            {
                grant = held;
                inMemory = true;
            }

            SweepExchanged();

            if (grant == null || string.IsNullOrWhiteSpace(grant.AccessToken))
            {
                throw new PandaDocRejectedException("PandaDoc has no pending authorization for that state.");
            }

            if (PendingExpired(grant))
            {
                if (!inMemory)
                {
                    await _store.DeleteAsync(pendingId, CancellationToken.None).ConfigureAwait(false);
                }

                ForgetPending(pendingId);
                throw new PandaDocRejectedException("PandaDoc pending authorization for that state has expired. Approve the app again.");
            }

            return await BindGrantAsync(label, grant, pendingId, quotaOwnerId, inMemory, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Abandons an approval: takes its issued state from <see cref="AuthorizationStates"/>, so no node accepts its redirect afterwards,
        /// and deletes its pending grant. Does not call PandaDoc. Returns false when there was no pending grant, stored or held in memory
        /// because its pending row could not be stored.
        /// An exchange already running in this process for the state is stopped from storing or binding its grant; one running on another node is not.
        /// Needs a synchronous <see cref="IPandaDocTokenStore"/> and <see cref="IPandaDocOAuthStateStore"/>; otherwise call <see cref="AbandonAuthorizationAsync"/>.
        /// </summary>
        public bool AbandonAuthorization(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
            {
                throw new ArgumentException("A state is required.", nameof(state));
            }

            var store = RequireSyncStore(nameof(AbandonAuthorizationAsync));
            var states = _syncStates ?? throw new InvalidOperationException("PandaDoc OAuth state store is async-only. Call AbandonAuthorizationAsync.");
            var pendingId = PendingId(state);
            SweepExchanged();
            var held = _storeLocks.Enter(pendingId);
            try
            {
                var taken = states.Take(state.Trim()) != null;
                var grant = store.Read(pendingId);
                if (taken || grant != null || KnowsPending(pendingId))
                {
                    Tombstone(pendingId);
                }

                if (grant != null)
                {
                    store.Delete(pendingId);
                }

                var inMemory = _exchanged.ContainsKey(pendingId);
                ForgetPending(pendingId);
                return grant != null || inMemory;
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>See <see cref="AbandonAuthorization"/>.</summary>
        public async Task<bool> AbandonAuthorizationAsync(string state, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(state))
            {
                throw new ArgumentException("A state is required.", nameof(state));
            }

            var pendingId = PendingId(state);
            SweepExchanged();
            var held = await _storeLocks.EnterAsync(cancellationToken, pendingId).ConfigureAwait(false);
            try
            {
                var taken = await _states.TakeAsync(state.Trim(), cancellationToken).ConfigureAwait(false) != null;
                var grant = await _store.ReadAsync(pendingId, cancellationToken).ConfigureAwait(false);
                if (taken || grant != null || KnowsPending(pendingId))
                {
                    Tombstone(pendingId);
                }

                if (grant != null)
                {
                    await _store.DeleteAsync(pendingId, CancellationToken.None).ConfigureAwait(false);
                }

                var inMemory = _exchanged.ContainsKey(pendingId);
                ForgetPending(pendingId);
                return grant != null || inMemory;
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>
        /// Binds a grant that has no workspace id yet. Reads <c>members/current</c> once.
        /// A grant stored under a pending id is moved to the workspace. A grant stored under another workspace's id is not moved:
        /// this throws <see cref="PandaDocRejectedException"/> and changes nothing. So does a pending grant whose approval was abandoned,
        /// and a grant stored under this workspace's own id when the token store now holds a different grant for it.
        /// </summary>
        public async Task<PandaDocConnectedWorkspace> ConnectOAuthGrantAsync(string name, PandaDocOAuthGrant grant, string? quotaOwnerId = null, CancellationToken cancellationToken = default)
        {
            var label = RequireName(name);
            if (grant == null)
            {
                throw new ArgumentNullException(nameof(grant));
            }

            if (string.IsNullOrWhiteSpace(grant.AccessToken))
            {
                throw new ArgumentException("An access token is required.", nameof(grant));
            }

            var member = await ReadMemberAsync(grant.AccessToken, cancellationToken).ConfigureAwait(false);
            var id = RequireMemberWorkspace(member);
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var source = string.IsNullOrWhiteSpace(grant.CredentialId) ? null : grant.CredentialId.Trim();
            var movePending = source != null && IsPending(source);
            if (source != null && !movePending && !string.Equals(source, credentialId, StringComparison.Ordinal))
            {
                throw new PandaDocRejectedException("PandaDoc members/current returned workspace " + id + ", but the grant is stored for " + source + ". The grant was not moved.");
            }

            var stored = CopyGrant(grant, credentialId);
            var owner = string.IsNullOrWhiteSpace(quotaOwnerId) ? MemberOwner(member, credentialId) : quotaOwnerId;
            var credential = PandaDocCredential.Bearer(stored.AccessToken, credentialId, owner);
            var held = await _storeLocks.EnterAsync(cancellationToken, movePending ? new[] { credentialId, source! } : new[] { credentialId }).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (movePending && IsAbandoned(source!))
                {
                    throw new PandaDocRejectedException("PandaDoc pending authorization " + source + " was abandoned. The grant was not connected.");
                }

                if (string.Equals(source, credentialId, StringComparison.Ordinal))
                {
                    // Another instance may have rotated or replaced the grant since the caller read it; its refresh token would be spent.
                    var current = await ReadForAdoptionAsync(credentialId, cancellationToken).ConfigureAwait(false);
                    if (current != null && !SameTokens(current, grant))
                    {
                        throw new PandaDocRejectedException("The token store holds a different grant for " + credentialId + " than the one passed in. "
                            + "It was not overwritten; read the stored grant again and connect that one.");
                    }
                }

                await _store.WriteAsync(credentialId, stored, CancellationToken.None).ConfigureAwait(false);
                if (movePending)
                {
                    await _store.DeleteAsync(source!, CancellationToken.None).ConfigureAwait(false);
                    ForgetPending(source!);
                }

                lock (_gate)
                {
                    ThrowIfDisposed();
                    Store(id, label, credential, stored, member.UserId);
                    return Snapshot(_entries[id]);
                }
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>Workspaces this process has connected, sorted by workspace id. Pending grants are not included.</summary>
        public IReadOnlyList<PandaDocConnectedWorkspace> Connected()
        {
            lock (_gate)
            {
                var list = new List<PandaDocConnectedWorkspace>(_entries.Count);
                foreach (var entry in _entries.Values)
                {
                    list.Add(Snapshot(entry));
                }

                list.Sort(static (left, right) => string.CompareOrdinal(left.WorkspaceId, right.WorkspaceId));
                return list;
            }
        }

        /// <summary>
        /// Drops the workspace from this process and deletes its stored grant. Does not call PandaDoc.
        /// Every client <see cref="For(string)"/> returned for it, cached or not, throws <see cref="ObjectDisposedException"/> on its next request;
        /// requests already sent finish. Needs a synchronous <see cref="IPandaDocTokenStore"/>; otherwise call <see cref="DisconnectAsync(string, CancellationToken)"/>.
        /// </summary>
        public bool Disconnect(string workspaceId)
        {
            var id = RequireWorkspace(workspaceId);
            var store = RequireSyncStore(nameof(DisconnectAsync));
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var held = _storeLocks.Enter(credentialId);
            try
            {
                var removed = Remove(id);
                var stored = store.Read(credentialId) != null;
                store.Delete(credentialId);
                _oauth?.Forget(credentialId);
                return removed || stored;
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>Drops the workspace from this process and deletes its stored grant. See <see cref="Disconnect(string)"/>.</summary>
        public bool Disconnect(PandaDocConnectedWorkspace workspace)
        {
            if (workspace == null)
            {
                throw new ArgumentNullException(nameof(workspace));
            }

            return Disconnect(workspace.WorkspaceId);
        }

        /// <summary>Drops the workspace from this process and deletes its stored grant. See <see cref="Disconnect(string)"/>.</summary>
        public async Task<bool> DisconnectAsync(string workspaceId, CancellationToken cancellationToken = default)
        {
            var id = RequireWorkspace(workspaceId);
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var held = await _storeLocks.EnterAsync(cancellationToken, credentialId).ConfigureAwait(false);
            try
            {
                var removed = Remove(id);
                var stored = await _store.ReadAsync(credentialId, CancellationToken.None).ConfigureAwait(false) != null;
                await _store.DeleteAsync(credentialId, CancellationToken.None).ConfigureAwait(false);
                _oauth?.Forget(credentialId);
                return removed || stored;
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>
        /// The client for a connected workspace. Clients are cached up to <see cref="PandaDocClientOptions.WorkspaceCacheCapacity"/>.
        /// Past that the least recently used one leaves the cache but is not closed: a caller still holding it keeps working,
        /// with the live credential and the same per-workspace cap, and the next call here returns that same client instead of building another.
        /// <see cref="Disconnect(string)"/> and <see cref="Dispose"/> close every client built for the workspace, each once its requests finish.
        /// A connect that changes the workspace's scheme or quota owner closes the clients built for the old one, each once its own requests finish;
        /// call this again for a client built for the new one.
        /// </summary>
        public PandaDocWorkspaceClient For(string workspaceId)
        {
            var id = RequireWorkspace(workspaceId);
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!_entries.TryGetValue(id, out var entry))
                {
                    throw new KeyNotFoundException("PandaDoc has no credential for workspace " + id + ".");
                }

                if (entry.Client != null)
                {
                    Touch(entry);
                    return entry.Client;
                }

                MakeRoom();
                var live = entry.Source.Current;
                var parked = entry.Open.FindLast(open => ReferenceEquals(open.BuiltFor, live));
                if (parked != null)
                {
                    entry.Client = parked;
                    entry.Node = _lru.AddFirst(id);
                    return parked;
                }

                var requests = new PandaDocWorkspaceSlots(0);
                var handler = new PandaDocWorkspaceHandler(_resilience, entry, _options, requests);
                var http = new HttpClient(handler, disposeHandler: true)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                PandaDocApiKeys.Attach(http, new PandaDocApiKey(entry.Source));
                PandaDocWorkspaceClient client;
                PandaDocClient? inner = null;
                try
                {
                    inner = new PandaDocClient(http, _options);
                    inner.ConfigureLimits();
                    client = new PandaDocWorkspaceClient(inner, http, id, entry.Name) { BuiltFor = live, Requests = requests };
                }
                catch
                {
                    // Releases a shared lease ConfigureLimits may already hold.
                    try
                    {
                        inner?.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    http.Dispose();
                    throw;
                }

                entry.Open.Add(client);
                entry.Client = client;
                entry.Node = _lru.AddFirst(id);
                return client;
            }
        }

        /// <summary>The client for a workspace this process has connected.</summary>
        public PandaDocWorkspaceClient For(PandaDocConnectedWorkspace workspace)
        {
            if (workspace == null)
            {
                throw new ArgumentNullException(nameof(workspace));
            }

            return For(workspace.WorkspaceId);
        }

        IPandaDocWorkspaceFlow IPandaDocWorkspaces.For(string workspaceId) => For(workspaceId);

        IPandaDocWorkspaceFlow IPandaDocWorkspaces.For(PandaDocConnectedWorkspace workspace) => For(workspace);

        /// <summary>The client for a connected workspace, or false when the workspace is not connected.</summary>
        public bool TryGet(string workspaceId, out PandaDocWorkspaceClient? client)
        {
            client = null;
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                return false;
            }

            lock (_gate)
            {
                if (_disposed != 0 || !_entries.ContainsKey(workspaceId.Trim()))
                {
                    return false;
                }

                client = For(workspaceId);
                return true;
            }
        }

        bool IPandaDocWorkspaces.TryGet(string workspaceId, out IPandaDocWorkspaceFlow? flow)
        {
            var found = TryGet(workspaceId, out var client);
            flow = client;
            return found;
        }

        /// <summary>Lists the organization's workspaces. Does not connect them.</summary>
        public async Task<IReadOnlyList<WorkspaceListItem>> ListAsync(CancellationToken cancellationToken = default)
        {
            var pageSize = _options.WorkspaceListPageSize;
            var maxPages = _options.WorkspaceListMaxPages;
            var all = new List<WorkspaceListItem>();
            // One page past the cap: an organization with exactly maxPages full pages ends on an empty page, which is not a truncation.
            for (var page = 1; page <= maxPages + 1; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = await _organization.ListWorkspacesAsync(new ListWorkspacesInput
                {
                    Count = pageSize,
                    Page = page
                }, cancellationToken).ConfigureAwait(false);
                if (response?.Results == null)
                {
                    // A 2xx without results is not an empty page: reading it as one would end the list as complete and skip workspaces.
                    // The typed call does not expose the 2xx status, so 200 is reported. The body is left out of the message.
                    var failure = new PandaDocApiException("PandaDoc answered the workspace list without results.", (int)HttpStatusCode.OK, null, new Dictionary<string, IEnumerable<string>>(), null);
                    PandaDocOutcome.NoteMethod(failure, "GET");
                    throw failure;
                }

                if (page > maxPages)
                {
                    if (response.Results.Count == 0)
                    {
                        return all;
                    }

                    break;
                }

                var count = 0;
                foreach (var item in response.Results)
                {
                    // Every row counts toward the page size, so a full page with a null row does not look like the last page.
                    count++;
                    if (item != null)
                    {
                        all.Add(item);
                    }
                }

                if (count < pageSize)
                {
                    return all;
                }
            }

            throw new PandaDocRejectedException("PandaDoc stopped after " + maxPages + " full pages of workspaces.");
        }

        /// <summary>
        /// Walks failed webhook deliveries for every connected workspace, in workspace id order.
        /// A workspace whose walk fails (for example <see cref="PandaDocReauthorizationRequiredException"/> or an HTTP error) or stops at its page cap
        /// (<see cref="PandaDocPageLimitException"/>) does not stop the others: the walk goes on, and after the last workspace it throws
        /// <see cref="PandaDocWorkspaceWalkException"/> naming every workspace it did not finish. To go on without the exception, pass a skipped list
        /// to the other overload. Cancellation or disposing the registry ends the walk at once.
        /// </summary>
        public IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> EnumerateFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to = null, CancellationToken cancellationToken = default)
        {
            return WalkFailedDeliveriesAsync(since, to, null, cancellationToken);
        }

        /// <summary>
        /// Walks failed webhook deliveries for every connected workspace, in workspace id order. Each workspace whose walk fails, or stops at its page cap,
        /// is added to <paramref name="skipped"/> with its exception and a <see cref="PandaDocSkippedWorkspace.Kind"/>, and the walk goes on; events it yielded
        /// before stopping stay yielded. With a null <paramref name="skipped"/> this behaves like the overload without it: it throws
        /// <see cref="PandaDocWorkspaceWalkException"/> after the last workspace when any was not finished.
        /// Cancelling <paramref name="cancellationToken"/> ends the walk with <see cref="OperationCanceledException"/>, and disposing the registry
        /// ends it with <see cref="ObjectDisposedException"/> before the next workspace. A workspace disconnected before its turn is left out and not reported.
        /// </summary>
        public IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> EnumerateFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to, ICollection<PandaDocSkippedWorkspace>? skipped, CancellationToken cancellationToken = default)
        {
            return WalkFailedDeliveriesAsync(since, to, skipped, cancellationToken);
        }

        private async IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> WalkFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to, ICollection<PandaDocSkippedWorkspace>? skipped, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Without a caller's list, what was not finished is collected and thrown at the end, so a partial walk never looks complete.
            var collected = skipped == null ? new List<PandaDocSkippedWorkspace>() : null;
            var report = skipped ?? collected!;
            string[] ids;
            lock (_gate)
            {
                ThrowIfDisposed();
                ids = new string[_entries.Count];
                _entries.Keys.CopyTo(ids, 0);
            }

            Array.Sort(ids, StringComparer.Ordinal);
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A dispose ends the walk; it is not a disconnect of every workspace left.
                ThrowIfDisposed();
                if (!TryGet(id, out var client) || client == null)
                {
                    // Disconnected since the walk started.
                    continue;
                }

                IAsyncEnumerator<WebhookEventItemResponse>? walk = null;
                try
                {
                    while (true)
                    {
                        WebhookEventItemResponse item;
                        try
                        {
                            walk ??= client.Client.EnumerateWebhookEventsAsync(since, to, failuresOnly: true, cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
                            if (!await walk.MoveNextAsync().ConfigureAwait(false))
                            {
                                break;
                            }

                            item = walk.Current;
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            // A dispose ends the walk; a workspace disconnected mid-walk is left out, like one disconnected before its turn.
                            ThrowIfDisposed();
                            if (!TryGet(id, out _))
                            {
                                break;
                            }

                            report.Add(new PandaDocSkippedWorkspace(id, ex));
                            break;
                        }

                        yield return (id, item);
                    }
                }
                finally
                {
                    if (walk != null)
                    {
                        try
                        {
                            await walk.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (Exception) when (!cancellationToken.IsCancellationRequested)
                        {
                        }
                    }
                }
            }

            ThrowIfDisposed();
            if (collected != null && collected.Count > 0)
            {
                throw new PandaDocWorkspaceWalkException(collected.ToArray());
            }
        }

        /// <summary>
        /// Creates a workspace, an admin service user, and an API key, then connects the key.
        /// Any failure after the workspace exists, cancellation included, throws <see cref="PandaDocProvisioningException"/> with the ids;
        /// the original exception, such as an <see cref="OperationCanceledException"/>, is its <see cref="Exception.InnerException"/>.
        /// A cancel during the key call can leave <see cref="PandaDocProvisioningException.ApiKeyCreated"/> false while PandaDoc issued a key:
        /// when the inner exception is a <see cref="PandaDocCanceledException"/> whose <c>Sent</c> is true, check the user's keys.
        /// </summary>
        public async Task<PandaDocProvisionResult> ProvisionApiKeyAsync(PandaDocWorkspaceProvision request, CancellationToken cancellationToken = default)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var name = RequireLabel(request.Name);
            var email = RequireLabel(request.ServiceUserEmail);
            var first = string.IsNullOrWhiteSpace(request.FirstName) ? "Service" : request.FirstName.Trim();
            var last = string.IsNullOrWhiteSpace(request.LastName) ? "Account" : request.LastName.Trim();
            var created = await _organization.CreateWorkspaceAsync(new CreateWorkspaceInput
            {
                Body = new WorkspaceCreateRequest { Name = name }
            }, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(created?.Id))
            {
                throw new PandaDocRejectedException("PandaDoc did not return a workspace id.");
            }

            var workspaceId = created.Id.Trim();
            string? userId = null;
            var keyCreated = false;
            try
            {
                var user = await _organization.CreateUserAsync(new CreateUserInput
                {
                    NotifyUser = request.NotifyUser,
                    NotifyWsAdmins = request.NotifyWorkspaceAdmins,
                    Body = new UserCreateRequest
                    {
                        User = new User2
                        {
                            Email = email,
                            FirstName = first,
                            LastName = last
                        },
                        License = request.License,
                        Workspaces = new List<UserCreateWorkspace>
                        {
                            new UserCreateWorkspace
                            {
                                WorkspaceId = workspaceId,
                                Role = WorkspaceMemberRoleEnum.Admin
                            }
                        }
                    }
                }, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(user?.UserId))
                {
                    throw new PandaDocRejectedException("PandaDoc did not return a user id for workspace " + workspaceId + ".");
                }

                userId = user.UserId.Trim();
                var key = await _organization.CreateApiKeyAsync(new CreateApiKeyInput
                {
                    WorkspaceId = workspaceId,
                    Body = new ApiKeyCreateRequest
                    {
                        UserId = userId,
                        Type = _options.Environment == PandaDocEnvironment.Production ? ApiKeyTypeEnum.Production : ApiKeyTypeEnum.Sandbox
                    }
                }, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(key?.Key))
                {
                    throw new PandaDocRejectedException("PandaDoc did not return an API key for workspace " + workspaceId + ".");
                }

                keyCreated = true;
                ConnectApiKey(workspaceId, name, key.Key, userId);
                return new PandaDocProvisionResult
                {
                    WorkspaceId = workspaceId,
                    Name = string.IsNullOrWhiteSpace(created.Name) ? name : created.Name,
                    UserId = userId,
                    Key = key.Key
                };
            }
            catch (Exception ex)
            {
                // Cancellation is wrapped too: once the workspace exists, the caller must learn its id, the user, and whether a key was issued.
                var detail = "PandaDoc created workspace " + workspaceId;
                if (!string.IsNullOrEmpty(userId))
                {
                    detail += " and user " + userId;
                }

                if (keyCreated)
                {
                    detail += " and an API key for that user";
                }

                detail += " but provisioning did not finish.";
                throw new PandaDocProvisioningException(detail, workspaceId, userId, keyCreated, ex);
            }
        }

        /// <summary>
        /// Closes every workspace client. A client a caller still holds throws <see cref="ObjectDisposedException"/> on its next request.
        /// Disposes the organization client and its <see cref="PandaDocOAuth"/> only when this registry was built by dependency injection; that
        /// <see cref="PandaDocOAuth.Dispose"/> first waits for a token POST already sent, so its rotated grant is stored.
        /// A refresh already sent when this runs still stores its grant, unless the workspace was disconnected or approved again meanwhile.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_gate)
            {
                foreach (var entry in _entries.Values)
                {
                    entry.Node = null;
                    RetireAndClose(entry);
                }

                _entries.Clear();
                _lru.Clear();
            }

            // Live tokens held only in memory go with the registry; stored pending rows are left for the store sweep.
            _exchanged.Clear();
            _pending.Clear();

            try
            {
                _probe.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                _resilience.Dispose();
            }
            catch (Exception)
            {
            }

            if (_ownsOrganization)
            {
                // Built together with the organization client by dependency injection; a host-supplied token client is the host's to dispose.
                _oauth?.Dispose();
                try
                {
                    _organization.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }

        private static SocketsHttpHandler CreateTransport(PandaDocClientOptions options)
        {
            return new SocketsHttpHandler
            {
                ConnectTimeout = options.ConnectTimeout,
                PooledConnectionLifetime = options.ConnectionLifetime,
                PooledConnectionIdleTimeout = options.ConnectionIdleTimeout,
                MaxConnectionsPerServer = options.MaxInFlight,
                EnableMultipleHttp2Connections = true
            };
        }

        private PandaDocConnectedWorkspace Install(string id, string label, PandaDocOAuthGrant grant, string credentialId, string? quotaOwnerId)
        {
            var credential = PandaDocCredential.Bearer(grant.AccessToken, credentialId, quotaOwnerId);
            lock (_gate)
            {
                ThrowIfDisposed();
                Store(id, label, credential, grant, null);
                return Snapshot(_entries[id]);
            }
        }

        private bool Remove(string id)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!_entries.Remove(id, out var entry) || entry == null)
                {
                    return false;
                }

                if (entry.Node != null)
                {
                    _lru.Remove(entry.Node);
                    entry.Node = null;
                }

                RetireAndClose(entry);
                return true;
            }
        }

        /// <summary>
        /// Retires the entry and closes every client built for it: now when no request is in flight, otherwise when the last held response is released.
        /// A client is never closed while one of its requests is still running. Called under <see cref="_gate"/>.
        /// </summary>
        private static void RetireAndClose(WorkspaceEntry entry)
        {
            var clients = entry.Open.ToArray();
            entry.Open.Clear();
            entry.Client = null;
            entry.Slots.Retire(() =>
            {
                foreach (var client in clients)
                {
                    client.Close();
                }
            });
        }

        private void Store(string workspaceId, string name, PandaDocCredential credential, PandaDocOAuthGrant? grant, string? userId)
        {
            var user = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
            if (_entries.TryGetValue(workspaceId, out var entry))
            {
                var current = entry.Source.Current;
                if (user == null && credential.Scheme == PandaDocCredentialScheme.Bearer && current.Scheme == PandaDocCredentialScheme.Bearer)
                {
                    user = entry.UserId;
                }

                var sameIdentity = current.Scheme == credential.Scheme && current.Id == credential.Id && current.QuotaOwnerId == credential.QuotaOwnerId;
                var sameSecret = string.Equals(current.Secret, credential.Secret, StringComparison.Ordinal);
                var sameGrant = SameGrant(entry.Grant, grant);
                entry.Name = name;
                entry.UserId = user;
                if (grant == null || (!SameTokens(entry.RefusedGrant, grant) && _oauth?.IsSpentGrant(credential.Id, grant) != true))
                {
                    // Connecting the very grant PandaDoc refused, or one whose refresh token is known spent, does not clear the flag;
                    // another grant, or an API key, does.
                    entry.NeedsReauthorization = false;
                    entry.RefusedGrant = null;
                }
                if (entry.Client != null)
                {
                    entry.Client.Name = name;
                }

                if (sameIdentity && sameSecret && sameGrant)
                {
                    return;
                }

                entry.Grant = grant;
                if (sameIdentity)
                {
                    current.Replace(credential.Secret);
                    entry.Rebind(current);
                    return;
                }

                entry.Source.Current = credential;
                entry.Rebind(credential);
                Evict(entry);
                Supersede(entry, credential);
                return;
            }

            _entries[workspaceId] = new WorkspaceEntry(this, workspaceId, name, new PandaDocCredentialSource(credential))
            {
                Grant = grant,
                UserId = user
            };
        }

        private void Evict(WorkspaceEntry entry)
        {
            if (entry.Node != null)
            {
                _lru.Remove(entry.Node);
                entry.Node = null;
            }

            entry.Client = null;
        }

        /// <summary>
        /// Closes the clients built for an earlier identity of the workspace (scheme or quota owner), each once its own requests finish.
        /// Their limits were leased for that identity, so <see cref="For(string)"/> never returns them again. Called under <see cref="_gate"/>.
        /// </summary>
        private static void Supersede(WorkspaceEntry entry, PandaDocCredential live)
        {
            for (var index = entry.Open.Count - 1; index >= 0; index--)
            {
                var client = entry.Open[index];
                if (ReferenceEquals(client.BuiltFor, live))
                {
                    continue;
                }

                entry.Open.RemoveAt(index);
                client.Requests.Retire(client.Close);
            }
        }

        private void MakeRoom()
        {
            while (_lru.Count >= _options.WorkspaceCacheCapacity && _lru.Last != null)
            {
                var oldest = _lru.Last;
                _lru.RemoveLast();
                if (_entries.TryGetValue(oldest.Value, out var entry) && ReferenceEquals(entry.Node, oldest))
                {
                    entry.Node = null;
                    entry.Client = null;
                }
            }
        }

        private void Touch(WorkspaceEntry entry)
        {
            if (entry.Node == null)
            {
                entry.Node = _lru.AddFirst(entry.WorkspaceId);
                return;
            }

            _lru.Remove(entry.Node);
            _lru.AddFirst(entry.Node);
        }

        private DateTimeOffset FreshUntil()
        {
            try
            {
                return DateTimeOffset.UtcNow + _options.AccessTokenRefreshLead;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MaxValue;
            }
        }

        private async Task EnsureFreshAsync(WorkspaceEntry entry, PandaDocCredential pinned, int generation, CancellationToken cancellationToken)
        {
            if (_oauth == null || _app == null || pinned.Scheme != PandaDocCredentialScheme.Bearer || !entry.Still(pinned, generation))
            {
                return;
            }

            if (_oauth.HasUnsavedGrant(pinned.Id))
            {
                // A refreshed grant the store write could not save: try the write again, and adopt it here if this entry missed it.
                // A store outage does not fail the call while this entry still holds a token that works.
                if (await ReadGrantOrKeepAsync(entry, pinned.Id).ConfigureAwait(false) is { } unsaved)
                {
                    FinishBearerWrite(entry, pinned, generation, unsaved, pinned.Secret);
                }
            }

            var known = entry.Grant;
            if (entry.NeedsReauthorization)
            {
                if (known == null || known.AccessExpiresAt == DateTimeOffset.MinValue || known.AccessExpiresAt > DateTimeOffset.UtcNow)
                {
                    // The token still works, so calls go on. Another instance may have won the refresh race or approved again since the flag
                    // was set: read the store (no token POST) at most once per AccessTokenRefreshRetryDelay so the flag does not outlive that grant.
                    if (!entry.ClaimStoreRecheck(_options.AccessTokenRefreshRetryDelay))
                    {
                        return;
                    }

                    try
                    {
                        if (!await AdoptStoredGrantAsync(entry, pinned, generation, cancellationToken).ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                    catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        // A store outage does not fail a call that still holds a working token; the next window tries again.
                        return;
                    }

                    known = entry.Grant;
                }
                else
                {
                    // Another instance sharing the store may have approved again or won a refresh race.
                    if (!await AdoptStoredGrantAsync(entry, pinned, generation, cancellationToken).ConfigureAwait(false))
                    {
                        throw Reauthorize(entry.WorkspaceId);
                    }

                    known = entry.Grant;
                }
            }

            if (known != null && (known.AccessExpiresAt == DateTimeOffset.MinValue || known.AccessExpiresAt > FreshUntil() || string.IsNullOrWhiteSpace(known.RefreshToken)))
            {
                return;
            }

            var beforeSecret = pinned.Secret;
            Exception? failure;
            try
            {
                failure = await _oauth.EnsureFreshCoreAsync(_app, pinned.Id, _guarded, known, cancellationToken).ConfigureAwait(false);
            }
            catch (PandaDocReauthorizationRequiredException refused)
            {
                if (!await MarkReauthorizationAsync(entry, pinned, generation, refused).ConfigureAwait(false))
                {
                    throw;
                }

                // Another instance stored a newer grant after the refused one was read; it was adopted.
                return;
            }

            if (failure is PandaDocReauthorizationRequiredException reported && await MarkReauthorizationAsync(entry, pinned, generation, reported).ConfigureAwait(false))
            {
                return;
            }

            var grant = await ReadGrantOrKeepAsync(entry, pinned.Id).ConfigureAwait(false);
            if (grant != null)
            {
                FinishBearerWrite(entry, pinned, generation, grant, beforeSecret);
            }
        }

        /// <summary>
        /// Reads the grant a refresh would use for <paramref name="credentialId"/>. When the token store read fails and the entry's grant
        /// still has an access token that has not expired, returns null so the entry keeps sending that token; otherwise the store error is thrown.
        /// </summary>
        private async Task<PandaDocOAuthGrant?> ReadGrantOrKeepAsync(WorkspaceEntry entry, string credentialId)
        {
            try
            {
                return await _oauth!.ReadGrantAsync(_guarded, credentialId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) when (PandaDocOAuth.StillValid(entry.Grant))
            {
                return null;
            }
        }

        private async Task<bool> RefreshAfterUnauthorizedAsync(WorkspaceEntry entry, PandaDocCredential pinned, int generation, string sentSecret, CancellationToken cancellationToken)
        {
            if (_oauth == null || _app == null || pinned.Scheme != PandaDocCredentialScheme.Bearer || !entry.Still(pinned, generation))
            {
                return false;
            }

            if (entry.NeedsReauthorization)
            {
                if (await AdoptStoredGrantAsync(entry, pinned, generation, cancellationToken).ConfigureAwait(false))
                {
                    return !string.Equals(pinned.Secret, sentSecret, StringComparison.Ordinal);
                }

                throw Reauthorize(entry.WorkspaceId);
            }

            var beforeSecret = pinned.Secret;
            PandaDocOAuthGrant grant;
            try
            {
                grant = await _oauth.RefreshCoreAsync(_app, pinned.Id, _guarded, sentSecret, false, cancellationToken).ConfigureAwait(false);
            }
            catch (PandaDocReauthorizationRequiredException refused)
            {
                if (!await MarkReauthorizationAsync(entry, pinned, generation, refused).ConfigureAwait(false))
                {
                    throw;
                }

                // Another instance stored a newer grant after the refused one was read; it was adopted, so resend when the token changed.
                return !string.Equals(pinned.Secret, sentSecret, StringComparison.Ordinal);
            }

            return FinishBearerWrite(entry, pinned, generation, grant, beforeSecret);
        }

        /// <summary>
        /// Handles <paramref name="error"/> for the entry. The refused grant is the one the token call actually sent (<see cref="PandaDocReauthorizationRequiredException.RefusedGrant"/>),
        /// not a later store read. When the store now holds a different grant (another instance rotated or reconnected after the refused one was read),
        /// that grant is adopted and true is returned. Otherwise the entry is flagged and remembers the refused grant, so a later, different grant
        /// in the shared store can clear the flag, and false is returned.
        /// </summary>
        private async Task<bool> MarkReauthorizationAsync(WorkspaceEntry entry, PandaDocCredential pinned, int generation, PandaDocReauthorizationRequiredException error)
        {
            PandaDocOAuthGrant? stored = null;
            try
            {
                stored = await ReadForAdoptionAsync(pinned.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            lock (_gate)
            {
                if (!entry.Still(pinned, generation))
                {
                    return false;
                }

                var refused = error.RefusedGrant;
                if (refused != null && TryAdoptLocked(entry, pinned, generation, stored, refused))
                {
                    return true;
                }

                entry.RefusedGrant = refused ?? stored ?? entry.Grant;
                entry.NeedsReauthorization = true;

                // The store was just read: the next read for a grant another instance stores waits one AccessTokenRefreshRetryDelay.
                entry.DelayStoreRecheck(_options.AccessTokenRefreshRetryDelay);
                return false;
            }
        }

        /// <summary>
        /// While <see cref="WorkspaceEntry.NeedsReauthorization"/> is set, reads the store once. When it holds a grant other than the refused one
        /// (another instance refreshed or reconnected), installs it and clears the flag. True when it did.
        /// </summary>
        private async Task<bool> AdoptStoredGrantAsync(WorkspaceEntry entry, PandaDocCredential pinned, int generation, CancellationToken cancellationToken)
        {
            var stored = await ReadForAdoptionAsync(pinned.Id, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                return TryAdoptLocked(entry, pinned, generation, stored, entry.RefusedGrant ?? entry.Grant);
            }
        }

        /// <summary>
        /// The grant a refresh would use: the stored grant, or a refreshed grant this process could not store yet.
        /// A raw store read could return the stale grant that unsaved grant replaced, whose refresh token is already spent.
        /// </summary>
        private ValueTask<PandaDocOAuthGrant?> ReadForAdoptionAsync(string credentialId, CancellationToken cancellationToken)
        {
            return _oauth != null ? _oauth.ReadGrantAsync(_guarded, credentialId, cancellationToken) : _store.ReadAsync(credentialId, cancellationToken);
        }

        /// <summary>
        /// Under <see cref="_gate"/>: when <paramref name="stored"/> is a usable grant for the pinned credential with tokens other than
        /// <paramref name="refused"/>, installs it on the live entry and clears the reauthorization flag. True when it did.
        /// </summary>
        private bool TryAdoptLocked(WorkspaceEntry entry, PandaDocCredential pinned, int generation, PandaDocOAuthGrant? stored, PandaDocOAuthGrant? refused)
        {
            if (stored == null || string.IsNullOrWhiteSpace(stored.AccessToken) || !string.Equals(stored.CredentialId, pinned.Id, StringComparison.Ordinal))
            {
                return false;
            }

            if (_disposed != 0 || !_entries.TryGetValue(entry.WorkspaceId, out var current) || !ReferenceEquals(current, entry) || !entry.Still(pinned, generation))
            {
                return false;
            }

            if (SameTokens(refused, stored) || _oauth?.IsSpentGrant(pinned.Id, stored) == true)
            {
                // A grant whose refresh token is known spent would only fail again: adopting it would loop on invalid_grant.
                return false;
            }

            entry.Grant = stored;
            entry.RefusedGrant = null;
            entry.NeedsReauthorization = false;
            if (!string.Equals(pinned.Secret, stored.AccessToken, StringComparison.Ordinal))
            {
                pinned.Replace(stored.AccessToken);
            }

            return true;
        }

        private static PandaDocReauthorizationRequiredException Reauthorize(string workspaceId)
        {
            return new PandaDocReauthorizationRequiredException("PandaDoc workspace " + workspaceId + " needs a new OAuth approval. The stored grant can no longer be refreshed.", workspaceId);
        }

        /// <summary>
        /// Adopts a refreshed grant in memory when the entry still holds the credential the refresh started from.
        /// The store itself was already written, or skipped, by <see cref="GuardedWriteAsync"/>. The in-memory secret is compared
        /// with <paramref name="beforeSecret"/>, the token this process actually held, so a grant another instance stored is adopted too.
        /// </summary>
        private bool FinishBearerWrite(WorkspaceEntry entry, PandaDocCredential pinned, int generation, PandaDocOAuthGrant? grant, string beforeSecret)
        {
            lock (_gate)
            {
                if (_disposed != 0 || grant == null || string.IsNullOrWhiteSpace(grant.AccessToken))
                {
                    return false;
                }

                if (!_entries.TryGetValue(entry.WorkspaceId, out var current) || !ReferenceEquals(current, entry) || !entry.Still(pinned, generation))
                {
                    return false;
                }

                if (!string.Equals(beforeSecret, grant.AccessToken, StringComparison.Ordinal) && string.Equals(pinned.Secret, beforeSecret, StringComparison.Ordinal))
                {
                    pinned.Replace(grant.AccessToken);
                }

                entry.Grant = grant;
                return true;
            }
        }

        /// <summary>
        /// The store write of a refresh. It runs when the token POST finishes, whether or not any caller is still waiting, and whether or not
        /// this registry was disposed meanwhile, under the store lock for <paramref name="credentialId"/>. It is a compare-and-swap on the store:
        /// it writes only while the stored grant still has the access and refresh tokens of <paramref name="spent"/>, the grant the POST sent.
        /// A disconnect (nothing stored) is never undone and a newer approval (another grant) is never overwritten; a dispose, a scheme switch,
        /// or a quota-owner change still stores the rotated refresh token, because the spent one would fail with <c>invalid_grant</c>.
        /// Adopting the grant in memory is separate and still follows the generation (<see cref="FinishBearerWrite"/>).
        /// </summary>
        /// <returns>True when it wrote; false when the stored grant was not <paramref name="spent"/> and nothing was written.</returns>
        private async ValueTask<bool> GuardedWriteAsync(string credentialId, PandaDocOAuthGrant spent, PandaDocOAuthGrant grant)
        {
            var held = await _storeLocks.EnterAsync(CancellationToken.None, credentialId).ConfigureAwait(false);
            try
            {
                var stored = await _store.ReadAsync(credentialId, CancellationToken.None).ConfigureAwait(false);
                if (stored == null
                    || !string.Equals(stored.AccessToken, spent.AccessToken, StringComparison.Ordinal)
                    || !string.Equals(stored.RefreshToken, spent.RefreshToken, StringComparison.Ordinal))
                {
                    return false;
                }

                await _store.WriteAsync(credentialId, grant, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            finally
            {
                held.Dispose();
            }
        }

        /// <summary>
        /// A plain store write for one credential, under its store lock. For a <c>pending:</c> id (a code exchange), the write is skipped and the row
        /// deleted when the approval was abandoned meanwhile; otherwise the pending index records it in the same lock.
        /// </summary>
        private async ValueTask LockedWriteAsync(string credentialId, PandaDocOAuthGrant grant)
        {
            var held = await _storeLocks.EnterAsync(CancellationToken.None, credentialId).ConfigureAwait(false);
            try
            {
                if (IsPending(credentialId) && IsAbandoned(credentialId))
                {
                    await _store.DeleteAsync(credentialId, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                await _store.WriteAsync(credentialId, grant, CancellationToken.None).ConfigureAwait(false);
                if (IsPending(credentialId))
                {
                    _pending[credentialId] = PendingExpiry(grant);
                }
            }
            finally
            {
                held.Dispose();
            }
        }

        private PandaDocOAuthApp RequireOAuthApp()
        {
            if (_app == null || _oauth == null)
            {
                throw new InvalidOperationException("PandaDoc OAuth is not configured.");
            }

            return _app;
        }

        private IPandaDocTokenStore RequireSyncStore(string asyncName)
        {
            return _syncStore ?? throw new InvalidOperationException("PandaDoc token store is async-only. Call " + asyncName + ".");
        }

        private PandaDocOAuthIssuedState Issue(string scope)
        {
            if (string.IsNullOrWhiteSpace(scope))
            {
                throw new ArgumentException("A scope is required.", nameof(scope));
            }

            return new PandaDocOAuthIssuedState
            {
                State = PandaDocOAuth.CreateState(),
                Scope = scope.Trim(),
                ExpiresAt = DateTimeOffset.UtcNow + _options.AuthorizationStateLifetime
            };
        }

        private static PandaDocOAuthStart Start(PandaDocOAuthApp app, PandaDocOAuthIssuedState issued)
        {
            return new PandaDocOAuthStart
            {
                State = issued.State,
                Url = PandaDocOAuth.BuildAuthorizeUrl(app, issued.State, issued.Scope),
                ExpiresAt = issued.ExpiresAt
            };
        }

        private DateTimeOffset PendingExpiry(PandaDocOAuthGrant grant)
        {
            try
            {
                return (grant.IssuedAt ?? DateTimeOffset.UtcNow) + _options.PendingAuthorizationLifetime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MaxValue;
            }
        }

        private bool PendingExpired(PandaDocOAuthGrant grant)
        {
            var now = DateTimeOffset.UtcNow;
            if (grant.IssuedAt != null)
            {
                return PendingExpiry(grant) <= now;
            }

            return grant.AccessExpiresAt != DateTimeOffset.MinValue && grant.AccessExpiresAt <= now;
        }

        /// <summary>
        /// Indexes an exchanged grant for the sweep, unless its approval was abandoned or the registry disposed. Runs inside the exchange after the store write,
        /// which already indexed it when it succeeded. When the write failed, the grant is also kept in memory for <see cref="RetryAuthorizationAsync"/>.
        /// </summary>
        /// <param name="pendingId">The pending id the exchange wrote, or tried to write.</param>
        /// <param name="grant">The exchanged grant.</param>
        /// <param name="afterCheck">For tests: runs between the first abandon check and the adds, where an abandon can land.</param>
        internal void TrackPending(string pendingId, PandaDocOAuthGrant grant, System.Action? afterCheck = null)
        {
            if (IsAbandoned(pendingId) || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            afterCheck?.Invoke();
            if (_pending.TryAdd(pendingId, PendingExpiry(grant)))
            {
                // Not indexed by LockedWriteAsync: every write of the pending row failed.
                _exchanged[pendingId] = grant;
            }

            // Runs outside the store lock: an abandon or dispose between the check above and the adds already cleared both maps, so clear again.
            if (IsAbandoned(pendingId) || Volatile.Read(ref _disposed) != 0)
            {
                ForgetPending(pendingId);
            }
        }

        /// <summary>Drops <paramref name="pendingId"/> from the pending index and the in-memory exchanged grants.</summary>
        private void ForgetPending(string pendingId)
        {
            _pending.TryRemove(pendingId, out _);
            _exchanged.TryRemove(pendingId, out _);
        }

        /// <summary>True when this process indexes, holds, or is exchanging a grant for <paramref name="pendingId"/>.</summary>
        private bool KnowsPending(string pendingId)
        {
            return _pending.ContainsKey(pendingId) || _exchanged.ContainsKey(pendingId) || _exchanging.ContainsKey(pendingId);
        }

        /// <summary>
        /// One running <see cref="CompleteAuthorizationAsync(string, string, string, string?, CancellationToken)"/> in <see cref="_exchanging"/>.
        /// The caller holds it until it returns, unless the token POST claimed it first, just before its commit; the POST then holds it until its
        /// store write is done, or releases it at once when every caller left before the commit and nothing was sent.
        /// </summary>
        private sealed class ExchangeHold : IDisposable
        {

            private const int CallerHolds = 0;

            private const int PostHolds = 1;

            private const int Released = 2;

            private readonly PandaDocWorkspaces _owner;

            private readonly string _pendingId;

            private int _state;

            public ExchangeHold(PandaDocWorkspaces owner, string pendingId)
            {
                _owner = owner;
                _pendingId = pendingId;
                owner.EnterExchange(pendingId);
            }

            /// <summary>Called by the token POST before it commits. Takes the caller's mark, or enters a new one when the caller already left.</summary>
            public IDisposable? Claim()
            {
                if (Interlocked.CompareExchange(ref _state, PostHolds, CallerHolds) == CallerHolds)
                {
                    return this;
                }

                return new ExchangeHold(_owner, _pendingId) { _state = PostHolds };
            }

            /// <summary>Called when the caller returns: leaves the mark unless the POST holds it.</summary>
            public void Release()
            {
                if (Interlocked.CompareExchange(ref _state, Released, CallerHolds) == CallerHolds)
                {
                    _owner.LeaveExchange(_pendingId);
                }
            }

            /// <summary>Called when the POST and its store write are done.</summary>
            public void Dispose()
            {
                if (Interlocked.CompareExchange(ref _state, Released, PostHolds) == PostHolds)
                {
                    _owner.LeaveExchange(_pendingId);
                }
            }

        }

        private void EnterExchange(string pendingId)
        {
            _exchanging.AddOrUpdate(pendingId, 1, static (_, count) => count + 1);
        }

        private void LeaveExchange(string pendingId)
        {
            while (_exchanging.TryGetValue(pendingId, out var count))
            {
                if (count <= 1 ? _exchanging.TryRemove(new KeyValuePair<string, int>(pendingId, count)) : _exchanging.TryUpdate(pendingId, count - 1, count))
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Records that <paramref name="pendingId"/> was abandoned. Call under its store lock. The tombstone outlives both a state that could still
        /// be redeemed and a pending grant that could still be bound, plus the longest a token POST already sent can still run.
        /// </summary>
        private void Tombstone(string pendingId)
        {
            SweepAbandoned();
            var hold = _options.PendingAuthorizationLifetime > _options.AuthorizationStateLifetime ? _options.PendingAuthorizationLifetime : _options.AuthorizationStateLifetime;
            DateTimeOffset lapse;
            try
            {
                lapse = DateTimeOffset.UtcNow + hold + _options.AuthorizationDrainWait();
            }
            catch (ArgumentOutOfRangeException)
            {
                lapse = DateTimeOffset.MaxValue;
            }
            catch (OverflowException)
            {
                lapse = DateTimeOffset.MaxValue;
            }

            _abandoned[pendingId] = lapse;
        }

        /// <summary>True while <paramref name="pendingId"/> carries an abandon tombstone that has not lapsed.</summary>
        private bool IsAbandoned(string pendingId)
        {
            return _abandoned.TryGetValue(pendingId, out var lapse) && lapse > DateTimeOffset.UtcNow;
        }

        /// <summary>Drops lapsed abandon tombstones.</summary>
        private void SweepAbandoned()
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in _abandoned)
            {
                if (pair.Value <= now)
                {
                    _abandoned.TryRemove(pair);
                }
            }
        }

        /// <summary>Abandon tombstones held. For tests.</summary>
        internal int AbandonedCount => _abandoned.Count;

        /// <summary>Exchanged grants held in memory because their pending row could not be stored. For tests.</summary>
        internal int ExchangedCount => _exchanged.Count;

        /// <summary>Drops in-memory exchanged grants older than <see cref="PandaDocClientOptions.PendingAuthorizationLifetime"/>.</summary>
        private void SweepExchanged()
        {
            foreach (var pair in _exchanged)
            {
                if (PendingExpired(pair.Value))
                {
                    _exchanged.TryRemove(pair);
                }
            }
        }

        /// <summary>
        /// Deletes expired pending grants this process recorded. An id leaves the index only after its delete succeeded; a failed delete is tried
        /// on the next sweep. Grants left by a process that stopped are not in any index: sweep the store by <see cref="PandaDocOAuthGrant.IssuedAt"/>.
        /// </summary>
        private void SweepPending(IPandaDocTokenStore store)
        {
            SweepAbandoned();
            SweepExchanged();
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in _pending)
            {
                if (pair.Value > now)
                {
                    continue;
                }

                try
                {
                    store.Delete(pair.Key);
                }
                catch (Exception)
                {
                    continue;
                }

                _pending.TryRemove(pair);
            }
        }

        /// <summary>See <see cref="SweepPending(IPandaDocTokenStore)"/>. The deletes do not observe the caller's token.</summary>
        private async Task SweepPendingAsync()
        {
            SweepAbandoned();
            SweepExchanged();
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in _pending)
            {
                if (pair.Value > now)
                {
                    continue;
                }

                try
                {
                    await _store.DeleteAsync(pair.Key, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    continue;
                }

                _pending.TryRemove(pair);
            }
        }

        private static PandaDocOAuthGrant RequireStoredGrant(string workspaceId, string credentialId, PandaDocOAuthGrant? grant)
        {
            if (grant == null || !string.Equals(grant.CredentialId, credentialId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(grant.AccessToken))
            {
                throw new PandaDocRejectedException("PandaDoc has no OAuth grant for workspace " + workspaceId + ".");
            }

            return grant;
        }

        /// <summary>
        /// Binds <paramref name="grant"/> to the member's workspace and stores it under the workspace's credential id.
        /// <paramref name="fromExchange"/> is true when the grant is the one the code exchange just returned: the <c>pending:</c> row may then be
        /// missing because every store write of it failed, and the grant in hand is bound as long as this process still holds it in memory
        /// (an abandoned or expired approval, or one whose stored row another node deleted, is not).
        /// </summary>
        private async Task<PandaDocConnectedWorkspace> BindGrantAsync(string name, PandaDocOAuthGrant grant, string pendingId, string? quotaOwnerId, bool fromExchange, CancellationToken cancellationToken)
        {
            var member = await ReadMemberAsync(grant.AccessToken, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(member.Workspace))
            {
                var cleanup = await _storeLocks.EnterAsync(CancellationToken.None, pendingId).ConfigureAwait(false);
                try
                {
                    if (await PendingMatchesAsync(pendingId, grant, fromExchange).ConfigureAwait(false))
                    {
                        await _store.DeleteAsync(pendingId, CancellationToken.None).ConfigureAwait(false);
                        ForgetPending(pendingId);
                    }
                }
                finally
                {
                    cleanup.Dispose();
                }

                throw new PandaDocRejectedException("PandaDoc did not return a workspace.");
            }

            var id = member.Workspace.Trim();
            var credentialId = PandaDocCredential.CredentialIdFor(id);
            var stored = CopyGrant(grant, credentialId);
            var owner = string.IsNullOrWhiteSpace(quotaOwnerId) ? MemberOwner(member, credentialId) : quotaOwnerId;
            var credential = PandaDocCredential.Bearer(stored.AccessToken, credentialId, owner);
            var held = await _storeLocks.EnterAsync(cancellationToken, credentialId, pendingId).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (!await PendingMatchesAsync(pendingId, grant, fromExchange).ConfigureAwait(false))
                {
                    if (fromExchange && !IsAbandoned(pendingId) && _pending.ContainsKey(pendingId))
                    {
                        // This process stored the row a moment ago and nothing here abandoned it. A store whose reads lag its writes,
                        // or another server's abandon, both look like this; the first is recoverable, so say how instead of "approve again".
                        throw new PandaDocRejectedException(PendingNotVisibleMessage);
                    }

                    throw new PandaDocRejectedException("PandaDoc has no pending authorization for that state.");
                }

                await _store.WriteAsync(credentialId, stored, CancellationToken.None).ConfigureAwait(false);
                if (!string.Equals(pendingId, credentialId, StringComparison.Ordinal))
                {
                    await _store.DeleteAsync(pendingId, CancellationToken.None).ConfigureAwait(false);
                }

                ForgetPending(pendingId);
                lock (_gate)
                {
                    ThrowIfDisposed();
                    Store(id, name, credential, stored, member.UserId);
                    return Snapshot(_entries[id]);
                }
            }
            finally
            {
                held.Dispose();
            }
        }

        private async Task<MemberDetailsResponse> ReadMemberAsync(string accessToken, CancellationToken cancellationToken)
        {
            if (accessToken.IndexOf('\r') >= 0 || accessToken.IndexOf('\n') >= 0 || accessToken.IndexOf('\0') >= 0)
            {
                throw new PandaDocRejectedException("PandaDoc access token is not valid for an Authorization header.");
            }

            var attemptTimeout = _options.AuthorizationAttemptTimeout();
            var rateLimitRetries = _options.AuthorizationRateLimitRetries;
            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, MemberUrl());
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Arm(timeout, attemptTimeout);
                HttpResponseMessage response;
                try
                {
                    response = await _probe.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new PandaDocTimeoutException("PandaDoc members call exceeded its attempt timeout of " + attemptTimeout + ".", true, ex);
                }

                using (response)
                {
                    string body;
                    try
                    {
                        body = response.Content == null ? "" : await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new PandaDocTimeoutException("PandaDoc members call exceeded its attempt timeout of " + attemptTimeout + ".", true, ex);
                    }

                    if (response.StatusCode == HttpStatusCode.TooManyRequests && rateLimitRetries > 0)
                    {
                        rateLimitRetries--;
                        await Task.Delay(MemberDelay(response), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        var failure = new PandaDocApiException("PandaDoc rejected the request.", (int)response.StatusCode, body, CopyHeaders(response), null);
                        PandaDocOutcome.NoteMethod(failure, "GET");
                        throw failure;
                    }

                    MemberDetailsResponse? member;
                    try
                    {
                        member = PandaDocOAuth.ParseJson<MemberDetailsResponse>(body);
                    }
                    catch (JsonException)
                    {
                        throw new PandaDocRejectedException("PandaDoc did not return a workspace.");
                    }

                    if (member == null)
                    {
                        throw new PandaDocRejectedException("PandaDoc did not return a workspace.");
                    }

                    return member;
                }
            }
        }

        private Uri MemberUrl()
        {
            return new Uri(PandaDocUrls.ApiRoot(_options.BaseUrl) + MemberPath);
        }

        private TimeSpan MemberDelay(HttpResponseMessage response)
        {
            var wait = PandaDocRetryClassifier.RetryAfter(response) ?? _options.RateLimitDelay ?? _options.AuthorizationRateLimitDelay;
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

        private static Dictionary<string, IEnumerable<string>> CopyHeaders(HttpResponseMessage response)
        {
            var headers = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
            {
                headers[header.Key] = header.Value;
            }

            return headers;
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

        private static string RequireMemberWorkspace(MemberDetailsResponse member)
        {
            if (member == null || string.IsNullOrWhiteSpace(member.Workspace))
            {
                throw new PandaDocRejectedException("PandaDoc did not return a workspace.");
            }

            return member.Workspace.Trim();
        }

        private static string? MemberOwner(MemberDetailsResponse member, string credentialId)
        {
            return string.IsNullOrWhiteSpace(member.UserId) ? credentialId : member.UserId.Trim();
        }

        /// <summary>
        /// True when the <c>pending:</c> row still holds <paramref name="grant"/>, or, for a grant in hand from the exchange
        /// (<paramref name="fromExchange"/>), when no row exists and this process holds that grant in memory because every write of its row failed.
        /// </summary>
        private async Task<bool> PendingMatchesAsync(string pendingId, PandaDocOAuthGrant grant, bool fromExchange)
        {
            if (IsAbandoned(pendingId))
            {
                // Abandoned: a row an exchange still wrote, or the grant in hand, is not bound.
                return false;
            }

            var pending = await _store.ReadAsync(pendingId, CancellationToken.None).ConfigureAwait(false);
            if (pending == null)
            {
                // Only a grant whose pending write failed (held in _exchanged) may bind without a row. When the row was stored and is now
                // gone, another node abandoned or bound it, so this one refuses. A delete that lands on another node between this read and the
                // workspace write is not seen: closing that window needs a compare-and-swap in the store, which this registry does not assume.
                return fromExchange
                    && _exchanged.TryGetValue(pendingId, out var held)
                    && string.Equals(held.AccessToken, grant.AccessToken, StringComparison.Ordinal);
            }

            return pending != null
                && string.Equals(pending.CredentialId, grant.CredentialId, StringComparison.Ordinal)
                && string.Equals(pending.AccessToken, grant.AccessToken, StringComparison.Ordinal);
        }

        private static bool SameTokens(PandaDocOAuthGrant? left, PandaDocOAuthGrant? right)
        {
            return left != null
                && right != null
                && string.Equals(left.AccessToken, right.AccessToken, StringComparison.Ordinal)
                && string.Equals(left.RefreshToken, right.RefreshToken, StringComparison.Ordinal);
        }

        private static bool SameGrant(PandaDocOAuthGrant? left, PandaDocOAuthGrant? right)
        {
            if (left == null || right == null)
            {
                return left == null && right == null;
            }

            return string.Equals(left.CredentialId, right.CredentialId, StringComparison.Ordinal)
                && string.Equals(left.AccessToken, right.AccessToken, StringComparison.Ordinal)
                && string.Equals(left.RefreshToken, right.RefreshToken, StringComparison.Ordinal)
                && left.AccessExpiresAt == right.AccessExpiresAt
                && string.Equals(left.Scope, right.Scope, StringComparison.Ordinal);
        }

        private static PandaDocOAuthGrant CopyGrant(PandaDocOAuthGrant grant, string credentialId)
        {
            return new PandaDocOAuthGrant
            {
                CredentialId = credentialId,
                AccessToken = grant.AccessToken,
                RefreshToken = grant.RefreshToken,
                AccessExpiresAt = grant.AccessExpiresAt,
                Scope = grant.Scope,
                IssuedAt = grant.IssuedAt
            };
        }

        private static bool IsPending(string credentialId)
        {
            return credentialId.StartsWith(PendingPrefix, StringComparison.Ordinal);
        }

        private static string PendingId(string state)
        {
            return PendingPrefix + state.Trim();
        }

        private static PandaDocConnectedWorkspace Snapshot(WorkspaceEntry entry)
        {
            var current = entry.Source.Current;
            return new PandaDocConnectedWorkspace
            {
                WorkspaceId = entry.WorkspaceId,
                Name = entry.Name,
                Scheme = current.Scheme,
                QuotaOwnerId = current.QuotaOwnerId,
                UserId = entry.UserId,
                NeedsReauthorization = entry.NeedsReauthorization
            };
        }

        private static Uri RequireRedirect(string redirect)
        {
            if (string.IsNullOrWhiteSpace(redirect) || !Uri.TryCreate(redirect.Trim(), UriKind.Absolute, out var uri))
            {
                throw new ArgumentException("A redirect is required.", nameof(redirect));
            }

            return uri;
        }

        private static string RequireName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("A name is required.", nameof(name));
            }

            return name.Trim();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed != 0)
            {
                throw new ObjectDisposedException(nameof(PandaDocWorkspaces));
            }
        }

        private static string RequireWorkspace(string workspaceId)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                throw new ArgumentException("A workspace id is required.", nameof(workspaceId));
            }

            return workspaceId.Trim();
        }

        private static string RequireLabel(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("A value is required.", nameof(value));
            }

            return value.Trim();
        }

        /// <summary>
        /// One connected workspace. Its handlers read the credential and generation from here without the registry lock,
        /// and share one in-flight count, so a client that left the cache still respects the workspace cap.
        /// </summary>
        private sealed class WorkspaceEntry : IPandaDocWorkspaceBinding
        {

            private readonly PandaDocWorkspaces _owner;

            private Binding _binding;

            private volatile bool _needsReauthorization;

            public WorkspaceEntry(PandaDocWorkspaces owner, string workspaceId, string name, PandaDocCredentialSource source)
            {
                _owner = owner;
                WorkspaceId = workspaceId;
                Name = name;
                Source = source;
                _binding = new Binding(source.Current, 1);
                Slots = new PandaDocWorkspaceSlots(owner._options.WorkspaceMaxInFlight);
            }

            public string WorkspaceId { get; }

            public string Name { get; set; }

            public string? UserId { get; set; }

            public PandaDocOAuthGrant? Grant
            {
                get => Volatile.Read(ref _grant);
                set => Volatile.Write(ref _grant, value);
            }

            private PandaDocOAuthGrant? _grant;

            public bool NeedsReauthorization
            {
                get => _needsReauthorization;
                set => _needsReauthorization = value;
            }

            public PandaDocCredentialSource Source { get; }

            public PandaDocWorkspaceSlots Slots { get; }

            public PandaDocWorkspaceClient? Client { get; set; }

            /// <summary>Every client built for this workspace and not yet closed, cached or not. Read and changed under the registry lock.</summary>
            public List<PandaDocWorkspaceClient> Open { get; } = new List<PandaDocWorkspaceClient>();

            /// <summary>The stored grant PandaDoc refused when <see cref="NeedsReauthorization"/> was set. Never logged.</summary>
            public PandaDocOAuthGrant? RefusedGrant { get; set; }

            /// <summary><see cref="Environment.TickCount64"/> before which a flagged entry with a working token does not read the store again.</summary>
            private long _storeRecheckAt;

            /// <summary>Pushes the next store read of a flagged entry one <paramref name="delay"/> out.</summary>
            public void DelayStoreRecheck(TimeSpan delay)
            {
                Volatile.Write(ref _storeRecheckAt, Environment.TickCount64 + (long)delay.TotalMilliseconds);
            }

            /// <summary>
            /// True for exactly one caller once the recheck time has passed, and moves it one <paramref name="delay"/> out;
            /// false before then or when another caller claimed this window.
            /// </summary>
            public bool ClaimStoreRecheck(TimeSpan delay)
            {
                var now = Environment.TickCount64;
                var due = Volatile.Read(ref _storeRecheckAt);
                return now >= due && Interlocked.CompareExchange(ref _storeRecheckAt, now + (long)delay.TotalMilliseconds, due) == due;
            }

            public LinkedListNode<string>? Node { get; set; }

            public bool CanRefresh => _owner._oauth != null && _owner._app != null;

            public void Rebind(PandaDocCredential credential)
            {
                var current = Volatile.Read(ref _binding);
                Volatile.Write(ref _binding, new Binding(credential, current.Generation + 1));
            }

            public (PandaDocCredential Credential, int Generation) Pin()
            {
                if (Slots.Retired)
                {
                    throw new ObjectDisposedException(nameof(PandaDocWorkspaceClient));
                }

                var binding = Volatile.Read(ref _binding);
                return (binding.Credential, binding.Generation);
            }

            public bool Still(PandaDocCredential credential, int generation)
            {
                if (Slots.Retired)
                {
                    return false;
                }

                var binding = Volatile.Read(ref _binding);
                return binding.Generation == generation && ReferenceEquals(binding.Credential, credential);
            }

            public Task EnsureFreshAsync(PandaDocCredential credential, int generation, CancellationToken cancellationToken)
            {
                return _owner.EnsureFreshAsync(this, credential, generation, cancellationToken);
            }

            public Task<bool> RefreshAfterUnauthorizedAsync(PandaDocCredential credential, int generation, string sentSecret, CancellationToken cancellationToken)
            {
                return _owner.RefreshAfterUnauthorizedAsync(this, credential, generation, sentSecret, cancellationToken);
            }

            private sealed class Binding
            {

                public Binding(PandaDocCredential credential, int generation)
                {
                    Credential = credential;
                    Generation = generation;
                }

                public PandaDocCredential Credential { get; }

                public int Generation { get; }

            }

        }

        /// <summary>
        /// The registry's token store as a refresh sees it: reads and deletes pass through, a refreshed grant goes through <see cref="GuardedWriteAsync"/>.
        /// </summary>
        private sealed class GuardedStore : IPandaDocTokenStoreAsync, IPandaDocGuardedTokenStore
        {

            private readonly PandaDocWorkspaces _owner;

            public GuardedStore(PandaDocWorkspaces owner)
            {
                _owner = owner;
            }

            public ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default)
            {
                return _owner._store.ReadAsync(credentialId, cancellationToken);
            }

            public ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
            {
                return _owner.LockedWriteAsync(credentialId, grant);
            }

            public ValueTask<bool> WriteIfCurrentAsync(string credentialId, PandaDocOAuthGrant spent, PandaDocOAuthGrant grant)
            {
                return _owner.GuardedWriteAsync(credentialId, spent, grant);
            }

            public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
            {
                return _owner._store.DeleteAsync(credentialId, cancellationToken);
            }

        }

        /// <summary>Store locks per credential id. A lock exists only while a caller holds or waits on it. Several ids are always taken in ordinal order.</summary>
        private sealed class StoreLocks
        {

            private readonly object _gate = new object();

            private readonly Dictionary<string, Slot> _slots = new Dictionary<string, Slot>(StringComparer.Ordinal);

            /// <summary>Locks currently held or awaited. For tests.</summary>
            public int Count
            {
                get
                {
                    lock (_gate)
                    {
                        return _slots.Count;
                    }
                }
            }

            public Held Enter(string id)
            {
                var held = new Held(this);
                try
                {
                    var slot = Take(id);
                    held.Add(id, slot);
                    slot.Semaphore.Wait();
                    held.Entered++;
                }
                catch
                {
                    held.Dispose();
                    throw;
                }

                return held;
            }

            public async Task<Held> EnterAsync(CancellationToken cancellationToken, params string[] ids)
            {
                var order = new List<string>(ids.Length);
                foreach (var id in ids)
                {
                    if (!order.Contains(id))
                    {
                        order.Add(id);
                    }
                }

                order.Sort(StringComparer.Ordinal);
                var held = new Held(this);
                try
                {
                    foreach (var id in order)
                    {
                        var slot = Take(id);
                        held.Add(id, slot);
                        await slot.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                        held.Entered++;
                    }
                }
                catch
                {
                    held.Dispose();
                    throw;
                }

                return held;
            }

            private Slot Take(string id)
            {
                lock (_gate)
                {
                    if (!_slots.TryGetValue(id, out var slot))
                    {
                        slot = new Slot();
                        _slots[id] = slot;
                    }

                    slot.Users++;
                    return slot;
                }
            }

            private void Drop(string id, Slot slot, bool entered)
            {
                lock (_gate)
                {
                    if (entered)
                    {
                        slot.Semaphore.Release();
                    }

                    slot.Users--;
                    if (slot.Users == 0 && _slots.TryGetValue(id, out var current) && ReferenceEquals(current, slot))
                    {
                        _slots.Remove(id);
                    }
                }
            }

            public sealed class Slot
            {

                public SemaphoreSlim Semaphore { get; } = new SemaphoreSlim(1, 1);

                public int Users { get; set; }

            }

            /// <summary>The locks one call took. Dispose releases them in reverse order, once.</summary>
            public sealed class Held : IDisposable
            {

                private readonly StoreLocks _owner;

                private readonly List<(string Id, Slot Slot)> _taken = new List<(string Id, Slot Slot)>(2);

                private int _disposed;

                public Held(StoreLocks owner)
                {
                    _owner = owner;
                }

                public int Entered { get; set; }

                public void Add(string id, Slot slot)
                {
                    _taken.Add((id, slot));
                }

                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    {
                        return;
                    }

                    for (var index = _taken.Count - 1; index >= 0; index--)
                    {
                        _owner.Drop(_taken[index].Id, _taken[index].Slot, index < Entered);
                    }
                }

            }

        }

        private sealed class SharedTransportHandler : DelegatingHandler
        {

            public SharedTransportHandler(HttpMessageHandler inner)
                : base(inner)
            {
            }

            protected override void Dispose(bool disposing)
            {
            }

        }

    }

}
