using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

        public partial class PandaDocClient : IDisposable, IPandaDocClient, IPandaDocDocumentFlow
    {

        private readonly bool _ownsHttpClient;

        private readonly PandaDocApiKey? _apiKey;

        private readonly object _headerLock = new object();

        private int _disposed;

        /// <summary>
        /// The validated, frozen copy of the options this client was built with. Read it; assigning a value throws.
        /// Call <see cref="PandaDocClientOptions.Clone"/> to start another client from these values.
        /// </summary>
        public PandaDocClientOptions Options { get; private set; } = PandaDocClientOptions.Seal(null);

        /// <summary>
        /// The underlying transport. Do not change its default headers or timeout: credentials are applied per request,
        /// and attempt and overall timeouts come from <see cref="Options"/>.
        /// </summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public HttpClient HttpClient => _http;

        /// <summary>
        /// Creates a client with sandbox limits (10 requests per minute shared across every endpoint).
        /// A production key would be throttled to that rate, so name the environment instead.
        /// </summary>
        [Obsolete("Name the environment: use PandaDocClient.ForProduction(apiKey), PandaDocClient.ForSandbox(apiKey), or new PandaDocClient(apiKey, environment).")]
        public PandaDocClient(string apiKey)
            : this(apiKey, PandaDocClientOptions.CreateDefault())
        {
        }

        /// <summary>
        /// Creates a client for <paramref name="environment"/> with the same limits as <see cref="ForProduction"/> or <see cref="ForSandbox"/>.
        /// </summary>
        /// <param name="apiKey">The PandaDoc API key. Surrounding space is removed.</param>
        /// <param name="environment">Sandbox or Production. It selects the published quota table, so it must match the key.</param>
        /// <param name="configure">Optional changes applied before the options are validated and frozen.</param>
        public PandaDocClient(string apiKey, PandaDocEnvironment environment, Action<PandaDocClientOptions>? configure = null)
            : this(RequireKey(apiKey), BuildOptions(environment, configure))
        {
        }

        /// <summary>
        /// A sandbox client: 4 calls in flight, 5 waiting, 1 slot kept for interactive calls, and the shared sandbox quota.
        /// </summary>
        /// <param name="apiKey">A sandbox API key.</param>
        /// <param name="configure">Optional changes applied before the options are validated and frozen.</param>
        public static PandaDocClient ForSandbox(string apiKey, Action<PandaDocClientOptions>? configure = null)
        {
            return Create(apiKey, PandaDocEnvironment.Sandbox, configure);
        }

        /// <summary>
        /// Production allows 64 calls in flight and 32 waiting, and keeps 8 of those slots for interactive calls.
        /// A burst past that throws <see cref="PandaDocBusyException"/>.
        /// A report walks pages one at a time on this same client, inside <see cref="PandaDocLane.Background"/>.
        /// </summary>
        /// <param name="apiKey">A production API key.</param>
        /// <param name="configure">Optional changes applied before the options are validated and frozen.</param>
        public static PandaDocClient ForProduction(string apiKey, Action<PandaDocClientOptions>? configure = null)
        {
            return Create(apiKey, PandaDocEnvironment.Production, configure);
        }

        /// <summary>
        /// Replaces the key on the next request. A create, send, wait, or walk that has already started keeps the key it captured.
        /// The rate-gate id does not change.
        /// </summary>
        public void UseApiKey(string apiKey)
        {
            if (_apiKey == null || _apiKey.Credential.Scheme != PandaDocCredentialScheme.ApiKey)
            {
                throw new InvalidOperationException("PandaDoc can replace the API key on a client created with an API key.");
            }

            _apiKey.Replace(apiKey);
        }

        /// <summary>
        /// Replaces the bearer token on the next request. A call that has already captured its token keeps that token.
        /// The rate-gate id does not change.
        /// </summary>
        public void UseBearer(string accessToken)
        {
            if (_apiKey == null || _apiKey.Credential.Scheme != PandaDocCredentialScheme.Bearer)
            {
                throw new InvalidOperationException("PandaDoc can replace a bearer token only on a bearer client.");
            }

            _apiKey.Credential.Replace(accessToken);
        }

        /// <summary>
        /// Creates a client from explicit options. The client keeps a validated, frozen copy; later changes to <paramref name="options"/> have no effect.
        /// <see cref="PandaDocClientOptions.Environment"/> defaults to Sandbox, so set it for a production key.
        /// </summary>
        public PandaDocClient(string apiKey, PandaDocClientOptions? options)
            : this(CreateHttpClient(apiKey, options = PandaDocClientOptions.Seal(options)))
        {
            _ownsHttpClient = true;
            try
            {
                Options = options;
                if (PandaDocApiKeys.TryGet(_http, out var key))
                {
                    _apiKey = key;
                }

                if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                {
                    UseBaseUrl(options.BaseUrl);
                }

                InstallLimits();
            }
            catch
            {
                Interlocked.Exchange(ref _sharedLease, null)?.Dispose();
                DisposeWebhookSubscriptionGate();
                _http.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Uses a transport you built, usually with <see cref="PandaDocResilienceHandler"/> in its pipeline. Its <see cref="HttpClient.Timeout"/> must be infinite.
        /// The client keeps a validated, frozen copy of <paramref name="options"/>. The caller still owns and disposes <paramref name="httpClient"/>.
        /// A handler in that pipeline keeps reading the options object it was built with, so build it with options you no longer change.
        /// <see cref="PandaDocClientOptions.LoggerFactory"/> is not supported here, because logging runs in that handler: use the other constructors,
        /// or log from <see cref="PandaDocClientOptions.OnCall"/>.
        /// </summary>
        /// <exception cref="ArgumentException"><see cref="PandaDocClientOptions.LoggerFactory"/> is set.</exception>
        public PandaDocClient(HttpClient httpClient, PandaDocClientOptions options)
            : this(httpClient)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            if (options.LoggerFactory != null)
            {
                throw new ArgumentException("LoggerFactory is not supported with a caller-built HttpClient. Log from OnCall, or let the client build its own transport.", nameof(options));
            }

            options = PandaDocClientOptions.Seal(options);
            Options = options;
            if (PandaDocApiKeys.TryGet(_http, out var key))
            {
                _apiKey = key;
            }

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                UseBaseUrl(options.BaseUrl);
            }

            // The caller's pipeline may add the credential later. Configure the shared per-key state now only when the key is
            // already known, so an unidentified client never claims the process-wide anonymous entry.
            if (_apiKey != null || _http.DefaultRequestHeaders.Authorization != null || _http.DefaultRequestHeaders.Contains("Authorization"))
            {
                try
                {
                    InstallLimits();
                }
                catch
                {
                    Interlocked.Exchange(ref _sharedLease, null)?.Dispose();
                    DisposeWebhookSubscriptionGate();
                    throw;
                }
            }
        }

        private IDisposable? _sharedLease;

        /// <summary>Trims and checks an API root: absolute, https (http only for localhost), so keys never travel in plain text.</summary>
        private static string RequireBaseUrl(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("A base URL is required.", nameof(baseUrl));
            }

            var trimmed = baseUrl.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var root) || !PandaDocUrls.IsSecure(root))
            {
                throw new ArgumentException("The base URL must be an absolute https URL (http is allowed only for localhost).", nameof(baseUrl));
            }

            return trimmed;
        }

        /// <summary>Releases the connection pool when the client owns it, and its hold on the shared per-key rate and hold state.</summary>
        public virtual void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Interlocked.Exchange(ref _sharedLease, null)?.Dispose();
            if (_ownsHttpClient)
            {
                _http.Dispose();
            }

            DisposeWebhookSubscriptionGate();
        }

        private static PandaDocClient Create(string apiKey, PandaDocEnvironment environment, Action<PandaDocClientOptions>? configure)
        {
            return new PandaDocClient(RequireKey(apiKey), BuildOptions(environment, configure));
        }

        private static string RequireKey(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new ArgumentException("An API key is required.", nameof(apiKey));
            }

            return apiKey.Trim();
        }

        /// <summary>The environment defaults that <see cref="ForSandbox"/> and <see cref="ForProduction"/> apply before the caller's callback.</summary>
        internal static PandaDocClientOptions BuildOptions(PandaDocEnvironment environment, Action<PandaDocClientOptions>? configure)
        {
            var options = environment switch
            {
                PandaDocEnvironment.Sandbox => new PandaDocClientOptions
                {
                    Environment = PandaDocEnvironment.Sandbox,
                    MaxInFlight = SandboxMaxInFlight,
                    MaxQueuedRequests = SandboxMaxQueued,
                    InteractiveReserve = SandboxInteractiveReserve
                },
                PandaDocEnvironment.Production => new PandaDocClientOptions
                {
                    Environment = PandaDocEnvironment.Production,
                    MaxInFlight = ProductionMaxInFlight,
                    MaxQueuedRequests = ProductionMaxQueued,
                    InteractiveReserve = ProductionInteractiveReserve
                },
                _ => throw new ArgumentOutOfRangeException(nameof(environment), environment, "Environment must be Sandbox or Production.")
            };
            configure?.Invoke(options);
            options.Validate();
            return options;
        }

        /// <summary>Calls in flight that <see cref="ForSandbox"/> allows. The sandbox shares 10 requests per minute.</summary>
        public const int SandboxMaxInFlight = 4;

        /// <summary>Callers that may wait behind <see cref="SandboxMaxInFlight"/>.</summary>
        public const int SandboxMaxQueued = 5;

        /// <summary>Sandbox slots kept for interactive calls.</summary>
        public const int SandboxInteractiveReserve = 1;

        /// <summary>Calls in flight that <see cref="ForProduction"/> allows.</summary>
        public const int ProductionMaxInFlight = 64;

        /// <summary>Callers that may wait behind <see cref="ProductionMaxInFlight"/>.</summary>
        public const int ProductionMaxQueued = 32;

        /// <summary>Production slots kept for interactive calls.</summary>
        public const int ProductionInteractiveReserve = 8;

        /// <summary>
        /// The Authorization this operation keeps: this client's own pin when the flow already holds one, else its current credential or header.
        /// A pin another client entered is ignored, so a call made inside that client's operation still goes to this client's workspace.
        /// </summary>
        private string? CaptureAuthorization()
        {
            var pinned = PandaDocAuthorization.CurrentFor(OwnTenant());
            if (!string.IsNullOrEmpty(pinned))
            {
                return pinned;
            }

            if (_apiKey != null)
            {
                return _apiKey.Credential.HeaderValue;
            }

            lock (_headerLock)
            {
                if (_http.DefaultRequestHeaders.TryGetValues("Authorization", out var values))
                {
                    foreach (var value in values)
                    {
                        if (!string.IsNullOrEmpty(value))
                        {
                            return value;
                        }
                    }
                }
            }

            return null;
        }

        internal void ConfigureLimits()
        {
            InstallLimits();
        }

        /// <summary>This client's tenant key from its own credential or header, never from a pin: the owner a pin it enters carries.</summary>
        private string OwnTenant()
        {
            return OnceKey(null);
        }

        /// <summary>Pins <paramref name="authorization"/> for this client only. Use for every pin of a captured Authorization.</summary>
        private IDisposable PinAuthorization(string? authorization)
        {
            return PandaDocAuthorization.Enter(authorization, OwnTenant());
        }

        private void Stamp(HttpRequestMessage probe, string? authorization)
        {
            if (_apiKey != null)
            {
                _apiKey.Stamp(probe);
            }

            if (!string.IsNullOrEmpty(authorization))
            {
                probe.Headers.Remove("Authorization");
                probe.Headers.TryAddWithoutValidation("Authorization", authorization);
                return;
            }

            if (_apiKey != null)
            {
                probe.Headers.Remove("Authorization");
                probe.Headers.TryAddWithoutValidation("Authorization", _apiKey.Credential.HeaderValue);
                return;
            }

            if (_http.DefaultRequestHeaders.TryGetValues("Authorization", out var values))
            {
                probe.Headers.TryAddWithoutValidation("Authorization", values);
            }
        }

        private void InstallLimits()
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
            Stamp(probe, null);
            if (string.Equals(PandaDocRateGate.Credential(probe), PandaDocRateGate.AnonymousCredential, StringComparison.Ordinal))
            {
                // No identity yet (a caller-built pipeline adds it later): never configure the process-wide anonymous entry.
                Interlocked.Exchange(ref _sharedLease, null)?.Dispose();
                return;
            }

            // Lease first so the shared entries cannot be evicted between lookup and configuration.
            // A key change re-leases the new credential and releases the old one.
            var lease = PandaDocSharedLease.Acquire(probe);
            Interlocked.Exchange(ref _sharedLease, lease)?.Dispose();
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _sharedLease, null)?.Dispose();
                return;
            }

            var gate = PandaDocRateGate.Shared(probe);
            gate.UseLimits(Options.MaxInFlight, Options.MaxQueuedRequests);
            gate.UseQuotaShares(Options.QuotaShares);
            var tenant = PandaDocRateGate.Tenant(probe);
            PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, tenant).UseLimits(Options.CreateHoldCapacity, Options.CreateHoldFor);
            PandaDocHoldMap.For(PandaDocSharedLease.SendScope, tenant).UseLimits(Options.SendHoldCapacity, Options.SendHoldFor);
        }

        /// <summary>CancelAfter accepts at most int.MaxValue - 1 milliseconds (a runtime limit).</summary>
        private const int MaxTimerMilliseconds = int.MaxValue - 1;

        private async Task<byte[]> ReadDownloadAsync(Stream stream, CancellationToken cancellationToken)
        {
            var timeout = Options.PolicyFor(PandaDocRetryClass.Download).AttemptTimeout;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout != Timeout.InfiniteTimeSpan && timeout > TimeSpan.Zero)
            {
                var max = TimeSpan.FromMilliseconds(MaxTimerMilliseconds);
                linked.CancelAfter(timeout > max ? max : timeout);
            }

            using var buffer = new MemoryStream();
            try
            {
                await stream.CopyToAsync(buffer, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PandaDocTimeoutException("PandaDoc download body timed out after " + timeout + ".", true);
            }

            return buffer.ToArray();
        }

        /// <summary>
        /// Builds the transport a client uses: a pooled <see cref="SocketsHttpHandler"/> (connection lifetime and idle timeout from the options,
        /// which also keeps DNS fresh) behind <see cref="PandaDocResilienceHandler"/>, with an infinite <see cref="HttpClient.Timeout"/>.
        /// The key is applied to each request by the handler, never to <see cref="HttpClient.DefaultRequestHeaders"/>.
        /// </summary>
        public static HttpClient CreateHttpClient(string apiKey, PandaDocClientOptions? options = null)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new ArgumentException("An API key is required.", nameof(apiKey));
            }

            options ??= PandaDocClientOptions.CreateDefault();
            options.Validate();
            SocketsHttpHandler? sockets = null;
            PandaDocResilienceHandler? handler = null;
            try
            {
                sockets = new SocketsHttpHandler
                {
                    ConnectTimeout = options.ConnectTimeout,
                    PooledConnectionLifetime = options.ConnectionLifetime,
                    PooledConnectionIdleTimeout = options.ConnectionIdleTimeout,
                    MaxConnectionsPerServer = options.MaxInFlight,
                    EnableMultipleHttp2Connections = true
                };
                handler = new PandaDocResilienceHandler(options, sockets);
                sockets = null;
                var key = new PandaDocApiKey(apiKey);
                handler.ApiKey = key;
                var http = new HttpClient(handler, disposeHandler: true)
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                handler = null;
                PandaDocApiKeys.Attach(http, key);
                return http;
            }
            catch
            {
                handler?.Dispose();
                sockets?.Dispose();
                throw;
            }
        }

    }

}
