using System;
using System.Collections.Generic;
using System.Net.Http;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Timeouts, retry classes, and pacing for one <see cref="PandaDocClient"/>.
    /// Set these values in the configure callback (or before constructing the client), then share that client across the app.
    /// A client takes a validated copy and freezes it, so <see cref="PandaDocClient.Options"/> is read-only:
    /// assigning a property on it throws <see cref="InvalidOperationException"/> instead of being half applied.
    /// Changing your own instance after construction has no effect on a client that already exists.
    /// </summary>
    public sealed partial class PandaDocClientOptions
    {

        /// <summary>API root, for a proxy or a test server. Null uses https://api.pandadoc.com/. The default is null.</summary>
        public string? BaseUrl { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// Sandbox is the default because a sandbox key shares 10 requests per minute across every endpoint.
        /// Set Production for a production key so each endpoint uses its own published quota.
        /// </summary>
        public PandaDocEnvironment Environment { get; set { ThrowIfFrozen(); field = value; } } = PandaDocEnvironment.Sandbox;

        /// <summary>
        /// How many times a 429 is retried. This applies to every endpoint, including send and other calls that are not otherwise retried.
        /// A 429 means PandaDoc refused the call, so repeating it does not create a second document or send a second email.
        /// </summary>
        public int RateLimitRetries { get; set { ThrowIfFrozen(); field = value; } } = PandaDocPublishedLimits.DefaultRetries;

        /// <summary>
        /// How long to wait after a 429. Null uses the published quota: at least one second, otherwise the spacing of that endpoint's requests-per-minute limit inside the 60 second window.
        /// </summary>
        public TimeSpan? RateLimitDelay { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>Upper bound on a single 429 wait, including a Retry-After value.</summary>
        public TimeSpan RateLimitMaxDelay { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(PandaDocPublishedLimits.WindowSeconds);

        /// <summary>Replaces the published requests-per-minute value for every bucket. Leave null to use the limits page.</summary>
        public int? RequestsPerMinuteOverride { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>How long opening a TCP and TLS connection may take. The default is 10 seconds.</summary>
        public TimeSpan ConnectTimeout { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(10);

        /// <summary>How long a pooled connection is reused before it is replaced, which keeps DNS changes visible. The default is 5 minutes.</summary>
        public TimeSpan ConnectionLifetime { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(5);

        /// <summary>Closes a pooled connection that has been idle this long, so a dead socket is not reused.</summary>
        public TimeSpan ConnectionIdleTimeout { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// How many calls may be talking to PandaDoc at once for this client.
        /// Further callers wait in <see cref="MaxQueuedRequests"/>, then receive <see cref="PandaDocBusyException"/>.
        /// The default is the sandbox cap. <see cref="PandaDocClient.ForProduction"/> raises it.
        /// </summary>
        public int MaxInFlight { get; set { ThrowIfFrozen(); field = value; } } = PandaDocClient.SandboxMaxInFlight;

        /// <summary>How many callers may wait behind <see cref="MaxInFlight"/> before new calls fail immediately.</summary>
        public int MaxQueuedRequests { get; set { ThrowIfFrozen(); field = value; } } = PandaDocClient.SandboxMaxQueued;

        /// <summary>How long a caller waits for a local slot before <see cref="PandaDocBusyException"/>.</summary>
        public TimeSpan MaxQueueWait { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How many in-flight slots stay available for interactive calls.
        /// Background work marked with <see cref="PandaDocLane.Background"/> cannot take these slots and does not wait ahead of an interactive call.
        /// Zero shares the pool. The initializer is 0. <see cref="PandaDocClient.ForProduction"/> sets 8 and <see cref="PandaDocClient.ForSandbox"/> sets 1.
        /// </summary>
        public int InteractiveReserve { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// How many calls one workspace client may have in flight.
        /// Zero applies only the process <see cref="MaxInFlight"/>. A lower number stops one workspace from filling that cap.
        /// </summary>
        public int WorkspaceMaxInFlight { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// Consecutive timeouts and server errors that pause new calls. Zero turns the pause off.
        /// A refused call (429) and a normal client error do not count. The default is 8.
        /// </summary>
        public int CircuitFailureThreshold { get; set { ThrowIfFrozen(); field = value; } } = 8;

        /// <summary>How long new calls stay paused after <see cref="CircuitFailureThreshold"/>. Zero turns the pause off.</summary>
        public TimeSpan CircuitBreakDuration { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromSeconds(15);

        /// <summary>
        /// How many processes share one API key. Each process paces at the published quota divided by this number.
        /// Every client for that key in a process must use the same value.
        /// </summary>
        public int QuotaShares { get; set { ThrowIfFrozen(); field = value; } } = 1;

        /// <summary>
        /// Longest <c>WaitUntilDocumentAsync</c> deadline. Raise this only for a wait you intend to keep polling.
        /// </summary>
        public TimeSpan MaxStatusWait { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(5);

        /// <summary>How long an uncertain create blocks another POST for the same token in this process.</summary>
        public TimeSpan CreateHoldFor { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// How many creates in progress and uncertain creates this process tracks at once, per key. A full map refuses the next POST with
        /// <see cref="PandaDocBusyException"/>; nothing is sent. Successful creates are remembered separately, up to <see cref="CreateRememberCapacity"/>.
        /// From 1 through <see cref="MaxCountCeiling"/>. The default is 256.
        /// </summary>
        public int CreateHoldCapacity { get; set { ThrowIfFrozen(); field = value; } } = 256;

        /// <summary>
        /// How many creates in progress and successful creates this process remembers at once, per key, each for <see cref="CreateHoldFor"/>.
        /// Derived, not set: the larger of <see cref="CreateHoldCapacity"/> and the published create rate this client paces at
        /// (in production the template and PDF create buckets together: each <see cref="RequestsPerMinuteOverride"/>, else its published quota;
        /// in sandbox the one sandbox bucket: the override, else the sandbox quota)
        /// times <see cref="CreateHoldFor"/> divided by <see cref="QuotaShares"/>, rounded up, capped at <see cref="MaxCountCeiling"/>.
        /// So a same-token retry within CreateHoldFor always finds its remembered success: a success is never dropped before it expires,
        /// and a map that cannot remember another refuses the next create as busy instead of risking a duplicate.
        /// </summary>
        public int CreateRememberCapacity
        {
            get
            {
                // Production paces template and PDF creates in separate buckets, each at its own rate (or the override), so both can run at once: their sum.
                // Sandbox paces every call in one bucket.
                double perMinute = Environment == PandaDocEnvironment.Sandbox
                    ? RequestsPerMinuteOverride ?? PandaDocPublishedLimits.SandboxRequestsPerMinute
                    : (double)(RequestsPerMinuteOverride ?? PandaDocPublishedLimits.CreateDocumentFromTemplatePerMinute)
                        + (RequestsPerMinuteOverride ?? PandaDocPublishedLimits.CreateDocumentFromPdfPerMinute);
                var shares = Math.Max(1, QuotaShares);
                var windows = Math.Max(0, CreateHoldFor.TotalSeconds) / PandaDocPublishedLimits.WindowSeconds;
                var floor = Math.Ceiling(Math.Max(0, perMinute) * windows / shares);
                var derived = floor >= MaxCountCeiling ? MaxCountCeiling : (int)floor;
                return Math.Min(MaxCountCeiling, Math.Max(CreateHoldCapacity, derived));
            }
        }

        /// <summary>How long an uncertain send or manual reminder blocks another POST for that document in this process.</summary>
        public TimeSpan SendHoldFor { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(2);

        /// <summary>How many uncertain sends and reminders this process remembers at once. A full map refuses the next POST.</summary>
        public int SendHoldCapacity { get; set { ThrowIfFrozen(); field = value; } } = 256;

        /// <summary>The PandaDoc list endpoint accepts at most this many documents per page.</summary>
        public const int DocumentListPageSizeLimit = 100;

        /// <summary>Page size for <c>EnumerateDocumentsAsync</c> and the default for a metadata list.</summary>
        public int DocumentListPageSize { get; set { ThrowIfFrozen(); field = value; } } = DocumentListPageSizeLimit;

        /// <summary>Full pages of documents after which a walk stops instead of returning a partial export.</summary>
        public int DocumentListMaxPages { get; set { ThrowIfFrozen(); field = value; } } = DefaultMaxPages;

        /// <summary>
        /// How far before the caller's cursor <see cref="PandaDocClient.EnumerateDocumentChangesAsync"/> still asks for documents.
        /// The default is 2 minutes. Zero starts at the cursor. The stored cursor is the time the caller passed, not the overlapped time.
        /// </summary>
        public TimeSpan SyncOverlap { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromMinutes(2);

        /// <summary>Page size for a webhook delivery walk. The published example is 10.</summary>
        public int WebhookEventPageSize { get; set { ThrowIfFrozen(); field = value; } } = 10;

        /// <summary>Full pages of webhook deliveries after which a walk stops.</summary>
        public int WebhookEventMaxPages { get; set { ThrowIfFrozen(); field = value; } } = DefaultMaxPages;

        /// <summary>
        /// How many document-details calls <c>EnrichDocumentsAsync</c> runs at once.
        /// The default is 4. The value is a count from 1 through 1000.
        /// The call uses the smaller of this value, <see cref="MaxInFlight"/>, and the slots left after <see cref="InteractiveReserve"/>.
        /// </summary>
        public int DocumentEnrichMaxInFlight { get; set { ThrowIfFrozen(); field = value; } } = 4;

        /// <summary>
        /// How long a recipient signing link from <c>CreateSigningLinkAsync</c> stays valid.
        /// The default is 1 hour. The call sends whole seconds. The ceiling is one second under a year.
        /// </summary>
        public TimeSpan SigningLinkLifetime { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromHours(1);

        /// <summary>
        /// Absolute http or https prefix for a recipient signing link, without a query or a fragment.
        /// Null uses <see cref="PandaDocSigningLinkLimits.DefaultBaseUrl"/>. The session id is appended as one path segment.
        /// </summary>
        public string? SigningLinkBaseUrl { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>Shared ceiling for document and webhook walks.</summary>
        public const int DefaultMaxPages = 200;

        /// <summary>
        /// How long before an access token expires <c>EnsureFreshAsync</c> refreshes it.
        /// The default is 1 day. The authorization code itself lasts 60 seconds and is not this value.
        /// </summary>
        public TimeSpan AccessTokenRefreshLead { get; set { ThrowIfFrozen(); field = value; } } = TimeSpan.FromDays(1);

        /// <summary>How many workspace HTTP clients stay open. The least recently used idle client is closed past this.</summary>
        public int WorkspaceCacheCapacity { get; set { ThrowIfFrozen(); field = value; } } = 64;

        /// <summary>Page size for a workspace list. The published ceiling is <see cref="DocumentListPageSizeLimit"/>.</summary>
        public int WorkspaceListPageSize { get; set { ThrowIfFrozen(); field = value; } } = 50;

        /// <summary>Full pages of workspaces after which a walk stops.</summary>
        public int WorkspaceListMaxPages { get; set { ThrowIfFrozen(); field = value; } } = DefaultMaxPages;

        /// <summary>
        /// When true, call meters include a <c>workspace</c> tag. The call notice carries the workspace id either way.
        /// </summary>
        public bool MeterWorkspaceTag { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// When true, call meters include a <c>correlation</c> tag. The call notice carries <see cref="PandaDocCorrelation"/> either way.
        /// Leave this off unless the id set is small. A request id per user call creates one series per id.
        /// </summary>
        public bool MeterCorrelationTag { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// Request bodies larger than this are not retried. The first send still happens.
        /// JSON bodies are far under the default. A multi-megabyte upload is sent once.
        /// </summary>
        public int MaxRetryBufferBytes { get; set { ThrowIfFrozen(); field = value; } } = PandaDocPublishedLimits.PdfUploadBytes;

        /// <summary>
        /// Retry policy per retry class (<see cref="PandaDocRetryClass"/>). Keys ignore case. Edit the existing entries; a client needs every built-in class.
        /// Read-only once a client owns these options.
        /// </summary>
        public IDictionary<string, PandaDocRetryPolicy> Policies { get; private set; } = CreatePolicies();

        /// <summary>
        /// Path rules that move a call to another retry class. The first match wins. Read-only once a client owns these options.
        /// </summary>
        public IList<PandaDocRetryRule> Rules { get; private set; } = new List<PandaDocRetryRule>();

        /// <summary>Fires before each retry with the reason and delay. A throwing callback is ignored. Logging wraps it when <see cref="LoggerFactory"/> is set.</summary>
        public Action<PandaDocRetryNotice>? OnRetry { get; set { ThrowIfFrozen(); field = value; } }

        /// <summary>
        /// Fires once when a call finishes, including success, refusal, pause, and cancel.
        /// A throwing callback is ignored.
        /// </summary>
        public Action<PandaDocCallNotice>? OnCall { get; set { ThrowIfFrozen(); field = value; } }

        public static PandaDocClientOptions CreateDefault()
        {
            return new PandaDocClientOptions();
        }

        /// <summary>True once a client owns these options. Every setter then throws.</summary>
        public bool IsFrozen => _frozen;

        private bool _frozen;

        private Action<PandaDocCallNotice>? _callerOnCall;

        private Action<PandaDocRetryNotice>? _callerOnRetry;

        private Microsoft.Extensions.Logging.ILoggerFactory? _callerLoggerFactory;

        internal const string FrozenMessage = "These PandaDocClientOptions belong to a client and cannot change. Set values in the configure callback, or call Clone() and build another client.";

        /// <summary>
        /// A deep, unfrozen copy: every settable value, each retry policy, each retry rule, and the callbacks.
        /// Use it to build a second client from <see cref="PandaDocClient.Options"/> with one value changed.
        /// Clients on the same key share one rate gate and hold maps, so <see cref="MaxInFlight"/>, <see cref="MaxQueuedRequests"/>, <see cref="QuotaShares"/>,
        /// and the create and send hold settings must match every live client on that key; a different value throws when the client is built.
        /// </summary>
        public PandaDocClientOptions Clone()
        {
            var copy = new PandaDocClientOptions();
            foreach (var property in typeof(PandaDocClientOptions).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0 && property.SetMethod!.IsPublic)
                {
                    property.SetValue(copy, property.GetValue(this));
                }
            }

            copy.Policies = new Dictionary<string, PandaDocRetryPolicy>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Policies)
            {
                copy.Policies[pair.Key] = pair.Value?.Clone()!;
            }

            copy.Rules = new List<PandaDocRetryRule>();
            foreach (var rule in Rules)
            {
                copy.Rules.Add(rule?.Clone()!);
            }

            // A sealed copy holds logging wrappers in its callbacks. A clone gets the caller's own callbacks and logger back,
            // so a client built from it logs once, not twice.
            if (_frozen)
            {
                copy.OnCall = _callerOnCall;
                copy.OnRetry = _callerOnRetry;
                copy.LoggerFactory = _callerLoggerFactory;
            }

            return copy;
        }

        /// <summary>Validates a private copy and freezes it. A client calls this once with the options it was given.</summary>
        internal static PandaDocClientOptions Seal(PandaDocClientOptions? options)
        {
            if (options is { _frozen: true })
            {
                // Already validated and frozen by a client: share it, so the handler and the client read one object.
                return options;
            }

            var copy = (options ?? CreateDefault()).Clone();
            copy.Validate();
            copy._callerOnCall = copy.OnCall;
            copy._callerOnRetry = copy.OnRetry;
            copy._callerLoggerFactory = copy.LoggerFactory;
            PandaDocLogging.Attach(copy);
            copy.LoggerFactory = null;
            foreach (var policy in copy.Policies.Values)
            {
                policy.Freeze();
            }

            foreach (var rule in copy.Rules)
            {
                rule.Freeze();
            }

            copy.Policies = new System.Collections.ObjectModel.ReadOnlyDictionary<string, PandaDocRetryPolicy>(copy.Policies);
            copy.Rules = new System.Collections.ObjectModel.ReadOnlyCollection<PandaDocRetryRule>(copy.Rules);
            copy._frozen = true;
            return copy;
        }

        private void ThrowIfFrozen()
        {
            if (_frozen)
            {
                throw new InvalidOperationException(FrozenMessage);
            }
        }

        public PandaDocRetryPolicy PolicyFor(string retryClass)
        {
            if (string.IsNullOrWhiteSpace(retryClass) || !Policies.TryGetValue(retryClass, out var policy) || policy == null)
            {
                throw new InvalidOperationException("No retry policy is configured for class '" + retryClass + "'.");
            }

            policy.Validate(retryClass);
            return policy;
        }

        /// <summary>Sanity ceiling for concurrency counts such as <see cref="MaxInFlight"/>. Not a PandaDoc limit.</summary>
        public const int MaxConcurrencyCeiling = 1000;

        /// <summary>Sanity ceiling for queue lengths and quota shares.</summary>
        public const int MaxQueueCeiling = 10_000;

        /// <summary>Sanity ceiling for hold capacities and page caps.</summary>
        public const int MaxCountCeiling = 100_000;

        /// <summary>Longest hold or overlap a setting accepts.</summary>
        public static readonly TimeSpan MaxHoldCeiling = TimeSpan.FromDays(1);

        /// <summary>Longest token refresh lead a setting accepts.</summary>
        public static readonly TimeSpan MaxRefreshLeadCeiling = TimeSpan.FromDays(30);

        /// <summary>Longest status wait a setting accepts.</summary>
        public static readonly TimeSpan MaxWaitCeiling = TimeSpan.FromDays(7);

        public void Validate()
        {
            if (MaxRetryBufferBytes < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxRetryBufferBytes), MaxRetryBufferBytes, "MaxRetryBufferBytes must be at least 1.");
            }

            if (RateLimitRetries < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(RateLimitRetries), RateLimitRetries, "RateLimitRetries cannot be negative.");
            }

            if (RateLimitDelay != null && RateLimitDelay.Value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(RateLimitDelay), RateLimitDelay.Value, "RateLimitDelay cannot be negative.");
            }

            if (RateLimitMaxDelay < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(RateLimitMaxDelay), RateLimitMaxDelay, "RateLimitMaxDelay cannot be negative.");
            }

            if (RequestsPerMinuteOverride != null && RequestsPerMinuteOverride.Value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(RequestsPerMinuteOverride), RequestsPerMinuteOverride.Value, "RequestsPerMinuteOverride must be at least 1.");
            }

            if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout == System.Threading.Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(ConnectTimeout), ConnectTimeout, "ConnectTimeout must be a positive duration.");
            }

            if (ConnectionLifetime <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(ConnectionLifetime), ConnectionLifetime, "ConnectionLifetime must be a positive duration.");
            }

            if (ConnectionIdleTimeout <= TimeSpan.Zero || ConnectionIdleTimeout == System.Threading.Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(ConnectionIdleTimeout), ConnectionIdleTimeout, "ConnectionIdleTimeout must be a positive duration.");
            }

            if (MaxInFlight < 1 || MaxInFlight > MaxConcurrencyCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxInFlight), MaxInFlight, "MaxInFlight must be from 1 through " + MaxConcurrencyCeiling + ".");
            }

            if (InteractiveReserve < 0 || InteractiveReserve > MaxInFlight)
            {
                throw new ArgumentOutOfRangeException(nameof(InteractiveReserve), InteractiveReserve, "InteractiveReserve must be from 0 through MaxInFlight.");
            }

            if (WorkspaceMaxInFlight < 0 || WorkspaceMaxInFlight > MaxInFlight)
            {
                throw new ArgumentOutOfRangeException(nameof(WorkspaceMaxInFlight), WorkspaceMaxInFlight, "WorkspaceMaxInFlight must be 0 or from 1 through MaxInFlight.");
            }

            if (MaxQueuedRequests < 0 || MaxQueuedRequests > MaxQueueCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxQueuedRequests), MaxQueuedRequests, "MaxQueuedRequests must be from 0 through " + MaxQueueCeiling + ".");
            }

            if (MaxQueueWait < TimeSpan.Zero || MaxQueueWait == System.Threading.Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxQueueWait), MaxQueueWait, "MaxQueueWait must be zero or a positive duration.");
            }

            if (CircuitFailureThreshold < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(CircuitFailureThreshold), CircuitFailureThreshold, "CircuitFailureThreshold cannot be negative.");
            }

            if (CircuitBreakDuration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(CircuitBreakDuration), CircuitBreakDuration, "CircuitBreakDuration cannot be negative.");
            }

            if (QuotaShares < 1 || QuotaShares > MaxQueueCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(QuotaShares), QuotaShares, "QuotaShares must be from 1 through " + MaxQueueCeiling + ".");
            }

            CheckDuration(nameof(MaxStatusWait), MaxStatusWait, MaxWaitCeiling);
            CheckDuration(nameof(CreateHoldFor), CreateHoldFor, MaxHoldCeiling);
            CheckDuration(nameof(SendHoldFor), SendHoldFor, MaxHoldCeiling);

            if (CreateHoldCapacity < 1 || CreateHoldCapacity > MaxCountCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(CreateHoldCapacity), CreateHoldCapacity, "CreateHoldCapacity must be from 1 through " + MaxCountCeiling + ".");
            }

            if (SendHoldCapacity < 1 || SendHoldCapacity > MaxCountCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(SendHoldCapacity), SendHoldCapacity, "SendHoldCapacity must be from 1 through " + MaxCountCeiling + ".");
            }

            if (DocumentListPageSize < 1 || DocumentListPageSize > DocumentListPageSizeLimit)
            {
                throw new ArgumentOutOfRangeException(nameof(DocumentListPageSize), DocumentListPageSize, "DocumentListPageSize must be from 1 through " + DocumentListPageSizeLimit + ".");
            }

            if (WebhookEventPageSize < 1 || WebhookEventPageSize > DocumentListPageSizeLimit)
            {
                throw new ArgumentOutOfRangeException(nameof(WebhookEventPageSize), WebhookEventPageSize, "WebhookEventPageSize must be from 1 through " + DocumentListPageSizeLimit + ".");
            }

            if (DocumentListMaxPages < 1 || DocumentListMaxPages > MaxCountCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(DocumentListMaxPages), DocumentListMaxPages, "DocumentListMaxPages must be from 1 through " + MaxCountCeiling + ".");
            }

            if (SyncOverlap < TimeSpan.Zero || SyncOverlap == System.Threading.Timeout.InfiniteTimeSpan || SyncOverlap > MaxHoldCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(SyncOverlap), SyncOverlap, "SyncOverlap must be zero or a positive duration through 1 day.");
            }

            if (WebhookEventMaxPages < 1 || WebhookEventMaxPages > MaxCountCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(WebhookEventMaxPages), WebhookEventMaxPages, "WebhookEventMaxPages must be from 1 through " + MaxCountCeiling + ".");
            }

            if (DocumentEnrichMaxInFlight < 1 || DocumentEnrichMaxInFlight > MaxConcurrencyCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(DocumentEnrichMaxInFlight), DocumentEnrichMaxInFlight, "DocumentEnrichMaxInFlight must be from 1 through " + MaxConcurrencyCeiling + ".");
            }

            if (SigningLinkLifetime < TimeSpan.FromSeconds(1) || SigningLinkLifetime > PandaDocSigningLinkLimits.MaxLifetime)
            {
                throw new ArgumentOutOfRangeException(nameof(SigningLinkLifetime), SigningLinkLifetime, "SigningLinkLifetime must be from 1 second through " + PandaDocSigningLinkLimits.MaxLifetime + ".");
            }

            if (!string.IsNullOrWhiteSpace(SigningLinkBaseUrl))
            {
                PandaDocSigningLinkLimits.CheckBase(SigningLinkBaseUrl, nameof(SigningLinkBaseUrl));
            }
            else if (SigningLinkBaseUrl != null)
            {
                throw new ArgumentException("A signing link base URL is required when it is set.", nameof(SigningLinkBaseUrl));
            }

            CheckDuration(nameof(AccessTokenRefreshLead), AccessTokenRefreshLead, MaxRefreshLeadCeiling);

            if (WorkspaceCacheCapacity < 1 || WorkspaceCacheCapacity > MaxQueueCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(WorkspaceCacheCapacity), WorkspaceCacheCapacity, "WorkspaceCacheCapacity must be from 1 through " + MaxQueueCeiling + ".");
            }

            if (WorkspaceListPageSize < 1 || WorkspaceListPageSize > DocumentListPageSizeLimit)
            {
                throw new ArgumentOutOfRangeException(nameof(WorkspaceListPageSize), WorkspaceListPageSize, "WorkspaceListPageSize must be from 1 through " + DocumentListPageSizeLimit + ".");
            }

            if (WorkspaceListMaxPages < 1 || WorkspaceListMaxPages > MaxCountCeiling)
            {
                throw new ArgumentOutOfRangeException(nameof(WorkspaceListMaxPages), WorkspaceListMaxPages, "WorkspaceListMaxPages must be from 1 through " + MaxCountCeiling + ".");
            }

            ValidateResilience();
            ValidateAuthorization();
            ValidateSurface();

            foreach (var pair in Policies)
            {
                if (pair.Value == null)
                {
                    throw new ArgumentException("Retry class '" + pair.Key + "' has no policy.", nameof(Policies));
                }

                pair.Value.Validate(pair.Key);
            }

            foreach (var rule in Rules)
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.Path))
                {
                    throw new ArgumentException("A retry rule needs a path.", nameof(Rules));
                }

                if (!Policies.ContainsKey(rule.RetryClass))
                {
                    throw new ArgumentException("Retry rule for " + rule.Path + " uses unknown class '" + rule.RetryClass + "'.", nameof(Rules));
                }
            }
        }

        private static void CheckDuration(string name, TimeSpan value, TimeSpan max)
        {
            if (value <= TimeSpan.Zero || value == System.Threading.Timeout.InfiniteTimeSpan || value > max)
            {
                throw new ArgumentOutOfRangeException(name, value, name + " must be a positive duration through " + max + ".");
            }
        }

        private static IDictionary<string, PandaDocRetryPolicy> CreatePolicies()
        {
            var transient = new HashSet<int> { 408, 500, 502, 503, 504 };
            var processing = new HashSet<int>(transient) { 409 };
            return new Dictionary<string, PandaDocRetryPolicy>(StringComparer.OrdinalIgnoreCase)
            {
                [PandaDocRetryClass.Read] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 4,
                    BaseDelay = TimeSpan.FromMilliseconds(200),
                    MaxDelay = TimeSpan.FromSeconds(5),
                    AttemptTimeout = TimeSpan.FromSeconds(30),
                    OverallTimeout = TimeSpan.FromSeconds(90),
                    RetryOnTimeout = true,
                    RetryOnTransportError = true,
                    RetryStatusCodes = transient
                },
                [PandaDocRetryClass.Write] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 1,
                    AttemptTimeout = TimeSpan.FromSeconds(30),
                    OverallTimeout = TimeSpan.FromMinutes(2)
                },
                [PandaDocRetryClass.Delete] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 4,
                    BaseDelay = TimeSpan.FromMilliseconds(200),
                    MaxDelay = TimeSpan.FromSeconds(5),
                    AttemptTimeout = TimeSpan.FromSeconds(30),
                    OverallTimeout = TimeSpan.FromSeconds(90),
                    RetryOnTimeout = true,
                    RetryOnTransportError = true,
                    RetryStatusCodes = new HashSet<int>(transient)
                },
                [PandaDocRetryClass.Upload] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 1,
                    AttemptTimeout = TimeSpan.FromMinutes(5),
                    OverallTimeout = TimeSpan.FromMinutes(10)
                },
                [PandaDocRetryClass.Download] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 4,
                    BaseDelay = TimeSpan.FromMilliseconds(200),
                    MaxDelay = TimeSpan.FromSeconds(5),
                    AttemptTimeout = TimeSpan.FromMinutes(2),
                    OverallTimeout = TimeSpan.FromMinutes(5),
                    RetryOnTimeout = true,
                    RetryOnTransportError = true,
                    RetryStatusCodes = new HashSet<int>(transient)
                },
                [PandaDocRetryClass.Processing] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 5,
                    BaseDelay = TimeSpan.FromSeconds(1),
                    MaxDelay = TimeSpan.FromSeconds(4),
                    AttemptTimeout = TimeSpan.FromSeconds(15),
                    OverallTimeout = TimeSpan.FromSeconds(60),
                    RetryOnTimeout = true,
                    RetryOnTransportError = true,
                    RetryStatusCodes = processing
                },
                [PandaDocRetryClass.Once] = new PandaDocRetryPolicy
                {
                    MaxAttempts = 1,
                    AttemptTimeout = TimeSpan.FromSeconds(30),
                    OverallTimeout = TimeSpan.FromMinutes(2)
                }
            };
        }

    }

}
