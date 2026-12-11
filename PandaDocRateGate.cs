using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Keeps one process inside a sliding-window quota. The window length is the
    /// published 60 seconds. Other processes that share the same user still need the 429 retry.
    /// </summary>
    public sealed class PandaDocRateGate
    {

        private static readonly ConcurrentDictionary<string, PandaDocRateGate> SharedGates = new ConcurrentDictionary<string, PandaDocRateGate>(StringComparer.Ordinal);

        private readonly object _gate = new object();

        private readonly Dictionary<string, BucketState> _buckets = new Dictionary<string, BucketState>(StringComparer.Ordinal);

        private readonly CircuitState _circuit = new CircuitState();

        private SemaphoreSlim? _sockets;

        /// <summary>
        /// True once a caller set the in-flight and queue limits and a client lease may still rely on them. Cleared when the last lease is released,
        /// so a client built after every earlier client was disposed configures the gate afresh instead of meeting a dead client's limits.
        /// </summary>
        private bool _limitsLocked;

        /// <summary>In-flight cap of a gate that was never given <see cref="UseLimits"/>.</summary>
        public const int DefaultInFlightLimit = 64;

        /// <summary>Queue cap of a gate that was never given <see cref="UseLimits"/>.</summary>
        public const int DefaultQueueLimit = 128;

        /// <summary>RetryAfter on a <see cref="PandaDocBusyException"/> from the overloads that take no explicit value. The client passes <see cref="PandaDocClientOptions.BusyRetryAfter"/>.</summary>
        public static readonly TimeSpan DefaultBusyRetryAfter = PandaDocClientOptions.DefaultBusyRetryAfter;

        /// <summary>
        /// The credential key of a request that carries no identifiable credential. Every such request shares one gate,
        /// so per-tenant state such as once-method holds must never be keyed on it.
        /// </summary>
        internal const string AnonymousCredential = "anonymous";

        private static long _idleEvictAfterMs = (long)PandaDocClientOptions.DefaultSharedStateIdleEviction.TotalMilliseconds;

        /// <summary>
        /// A shared gate or hold map with no lease, no activity, and nothing to remember is dropped after this long, in milliseconds.
        /// Set from <see cref="PandaDocClientOptions.SharedStateIdleEviction"/> by <see cref="UseIdleEviction"/>; the longest value asked for wins.
        /// </summary>
        internal static long SharedIdleEvictAfterMs => Interlocked.Read(ref _idleEvictAfterMs);

        /// <summary>
        /// Raises the process-wide idle eviction time to <paramref name="idle"/> when it is longer than the current one.
        /// Gates and hold maps are shared across clients, so the longest retention any client asked for applies; keeping state longer is always safe.
        /// </summary>
        internal static void UseIdleEviction(TimeSpan idle)
        {
            var wanted = (long)Math.Min(idle.TotalMilliseconds, long.MaxValue / 2);
            while (true)
            {
                var current = Interlocked.Read(ref _idleEvictAfterMs);
                if (wanted <= current || Interlocked.CompareExchange(ref _idleEvictAfterMs, wanted, current) == current)
                {
                    return;
                }
            }
        }

        /// <summary>How often a lookup of a shared gate or hold map scans for idle entries: once per published window.</summary>
        internal const long SharedSweepIntervalMs = PandaDocPublishedLimits.WindowSeconds * 1000L;

        private static long _nextSweep = Environment.TickCount64 + SharedSweepIntervalMs;

        private int _inFlightLimit = DefaultInFlightLimit;

        private int _queueLimit = DefaultQueueLimit;

        private const int UnlimitedRequestsPerMinute = 100_000;

        private int _leases;

        private long _lastUsed = Environment.TickCount64;

        private bool _evicted;

        private int _quotaShares = 1;

        private bool _sharesSet;

        private int _pending;

        private int _backgroundSockets;

        /// <summary>
        /// One gate per credential so two clients in this process share the published window.
        /// The dictionary key is a hash of the Authorization header, not the key itself.
        /// </summary>
        /// <remarks>
        /// A gate with no lease from <see cref="RetainShared"/>, nothing in flight or queued, no hit inside the window, no paused bucket,
        /// and a closed circuit is dropped after it has been idle for two windows, so a process that sees many credentials does not keep a gate per credential forever.
        /// </remarks>
        public static PandaDocRateGate Shared(HttpRequestMessage request)
        {
            var key = Credential(request);
            SweepIfDue(Environment.TickCount64);
            while (true)
            {
                var gate = SharedGates.GetOrAdd(key, _ => new PandaDocRateGate());
                if (gate.Touch(false))
                {
                    return gate;
                }

                SharedGates.TryRemove(new KeyValuePair<string, PandaDocRateGate>(key, gate));
            }
        }

        /// <summary>
        /// Keeps the shared gate for this request's credential, and its first-wins limits, while the lease is held. Dispose the lease when the client is disposed.
        /// </summary>
        internal static IDisposable RetainShared(HttpRequestMessage request)
        {
            var key = Credential(request);
            while (true)
            {
                var gate = SharedGates.GetOrAdd(key, _ => new PandaDocRateGate());
                if (gate.Touch(true))
                {
                    return new PandaDocLease(gate.ReleaseLease);
                }

                SharedGates.TryRemove(new KeyValuePair<string, PandaDocRateGate>(key, gate));
            }
        }

        /// <summary>Drops the shared gate for this request's credential if it is idle as of <paramref name="now"/>. For tests and the periodic sweep.</summary>
        internal static bool EvictIfIdle(HttpRequestMessage request, long now)
        {
            var key = Credential(request);
            return SharedGates.TryGetValue(key, out var gate) && gate.TryEvict(now) && SharedGates.TryRemove(new KeyValuePair<string, PandaDocRateGate>(key, gate));
        }

        internal static bool IsShared(HttpRequestMessage request)
        {
            return SharedGates.ContainsKey(Credential(request));
        }

        private static void SweepIfDue(long now)
        {
            var due = Interlocked.Read(ref _nextSweep);
            if (now < due || Interlocked.CompareExchange(ref _nextSweep, now + SharedSweepIntervalMs, due) != due)
            {
                return;
            }

            foreach (var pair in SharedGates)
            {
                if (pair.Value.TryEvict(now))
                {
                    SharedGates.TryRemove(pair);
                }
            }
        }

        private bool Touch(bool lease)
        {
            lock (_gate)
            {
                if (_evicted)
                {
                    return false;
                }

                _lastUsed = Environment.TickCount64;
                if (lease)
                {
                    _leases++;
                }

                return true;
            }
        }

        private void ReleaseLease()
        {
            lock (_gate)
            {
                if (_leases > 0)
                {
                    _leases--;
                }

                if (_leases == 0)
                {
                    // No client relies on the first-wins limits any more. Keep the window, pauses, and circuit; let the next client set its limits.
                    _limitsLocked = false;
                    _sharesSet = false;
                }

                _lastUsed = Environment.TickCount64;
            }
        }

        /// <summary>Called under the lock. True when no call holds or waits for a slot, so the in-flight semaphore can be replaced.</summary>
        private bool IsQuiet()
        {
            return Volatile.Read(ref _pending) == 0 && _backgroundSockets == 0 && (_sockets == null || _sockets.CurrentCount == _inFlightLimit);
        }

        private bool TryEvict(long now)
        {
            lock (_gate)
            {
                if (_evicted)
                {
                    return true;
                }

                if (_leases > 0 || now - _lastUsed < SharedIdleEvictAfterMs)
                {
                    return false;
                }

                if (!IsQuiet())
                {
                    return false;
                }

                var windowMs = PandaDocPublishedLimits.WindowSeconds * 1000d;
                foreach (var state in _buckets.Values)
                {
                    Purge(state.Hits, now, windowMs);
                    if (state.Hits.Count > 0 || state.Waiting > 0 || state.PausedUntil > now)
                    {
                        return false;
                    }
                }

                lock (_circuit.Gate)
                {
                    // An open circuit or a live probe lease is state worth keeping. One left open or half-open after both ran out is not:
                    // the next call would be admitted as a probe anyway.
                    if (_circuit.OpenUntil > now || _circuit.ProbeUntil > now)
                    {
                        return false;
                    }
                }

                _evicted = true;
                return true;
            }
        }

        /// <summary>
        /// The quota key: who PandaDoc counts this request against. Credentials of different workspaces can share one quota owner,
        /// so this key is for the rate gate and circuit only. Never use it to share results or holds; use <see cref="Tenant"/>.
        /// </summary>
        internal static string Credential(HttpRequestMessage request)
        {
            if (request != null && request.Options.TryGetValue(PandaDocCredential.QuotaOwnerOption, out var owner) && !string.IsNullOrWhiteSpace(owner))
            {
                return PandaDocCredential.Hash(owner);
            }

            return Tenant(request);
        }

        /// <summary>
        /// The per-credential key: one workspace credential, never shared with another workspace that has the same quota owner.
        /// The credential id when stamped, else a hash of the Authorization header (never the raw secret), else <see cref="AnonymousCredential"/>.
        /// Once-flights, hold maps, and hold leases are keyed on this.
        /// </summary>
        internal static string Tenant(HttpRequestMessage? request)
        {
            if (request != null && request.Options.TryGetValue(PandaDocCredential.IdOption, out var credentialId) && !string.IsNullOrWhiteSpace(credentialId))
            {
                return PandaDocCredential.Hash(credentialId);
            }

            if (request == null || !request.Headers.TryGetValues("Authorization", out var values))
            {
                return AnonymousCredential;
            }

            var builder = new StringBuilder();
            foreach (var value in values)
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(value);
            }

            if (builder.Length == 0)
            {
                return AnonymousCredential;
            }

            // Hash it exactly as a stamped credential is keyed: a legacy API key's id is Hash(header), and the stamped key is Hash(id).
            // A caller-built HttpClient with the same key in DefaultRequestHeaders then shares one rate gate, flight, and hold map with a stamped client.
            return PandaDocCredential.Hash(PandaDocCredential.Hash(builder.ToString()));
        }

        public void UseLimits(int inFlight, int queued)
        {
            if (inFlight < 1)
            {
                inFlight = 1;
            }

            if (queued < 0)
            {
                queued = 0;
            }

            lock (_gate)
            {
                if (_sockets != null && _inFlightLimit == inFlight && _queueLimit == queued)
                {
                    _limitsLocked = true;
                    return;
                }

                // Limits stay first-wins while a client lease relies on them, and while a call still holds or waits for a slot of the old semaphore.
                if (_sockets != null && (_limitsLocked || !IsQuiet()))
                {
                    throw new InvalidOperationException(
                        "PandaDoc already allows " + _inFlightLimit + " in flight and " + _queueLimit
                        + " queued. This client asked for " + inFlight + " in flight and " + queued + " queued.");
                }

                _inFlightLimit = inFlight;
                _queueLimit = queued;
                _sockets = new SemaphoreSlim(inFlight, inFlight);
                _limitsLocked = true;
            }
        }

        /// <summary>
        /// Divides the published quota across processes. The first caller for a key wins.
        /// A later caller with a different share throws and does not name the key.
        /// </summary>
        public void UseQuotaShares(int shares)
        {
            if (shares < 1)
            {
                shares = 1;
            }

            lock (_gate)
            {
                if (_sharesSet)
                {
                    if (_quotaShares == shares)
                    {
                        return;
                    }

                    throw new InvalidOperationException(
                        "PandaDoc already divides this quota by " + _quotaShares + ". This client asked to divide by " + shares + ".");
                }

                _quotaShares = shares;
                _sharesSet = true;
            }
        }

        /// <summary>The requests per minute this process may spend after <see cref="UseQuotaShares"/>.</summary>
        public int Pace(int requestsPerMinute)
        {
            if (requestsPerMinute > UnlimitedRequestsPerMinute)
            {
                return requestsPerMinute;
            }

            int shares;
            lock (_gate)
            {
                shares = _quotaShares;
            }

            if (shares <= 1 || requestsPerMinute < 1)
            {
                return requestsPerMinute;
            }

            var paced = requestsPerMinute / shares;
            return paced < 1 ? 1 : paced;
        }

        /// <summary>
        /// The wait a new caller would see. Does not record a hit, change the queue, or take a socket.
        /// </summary>
        public PandaDocAdmission Peek(string bucket, int requestsPerMinute, TimeSpan window, int failureThreshold, TimeSpan breakDuration)
        {
            if (requestsPerMinute > UnlimitedRequestsPerMinute)
            {
                return new PandaDocAdmission(TimeSpan.Zero, false);
            }

            requestsPerMinute = Pace(requestsPerMinute);

            if (string.IsNullOrEmpty(bucket))
            {
                throw new ArgumentException("A rate bucket needs a name.", nameof(bucket));
            }

            if (requestsPerMinute < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(requestsPerMinute));
            }

            if (window <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(window));
            }

            lock (_gate)
            {
                if (failureThreshold >= 1 && breakDuration > TimeSpan.Zero)
                {
                    lock (_circuit.Gate)
                    {
                        // Same refusal as admission: open, or half-open with a live probe.
                        if (Refused(Environment.TickCount64, out var refusedFor))
                        {
                            return new PandaDocAdmission(refusedFor, true);
                        }
                    }
                }

                var state = GetBucket(bucket);
                var clock = Environment.TickCount64;
                var windowMs = window.TotalMilliseconds;
                Purge(state.Hits, clock, windowMs);
                if (state.Hits.Count < requestsPerMinute && state.Waiting == 0 && state.PausedUntil <= clock)
                {
                    return new PandaDocAdmission(TimeSpan.Zero, false);
                }

                return new PandaDocAdmission(Projected(state, state.Waiting, requestsPerMinute, windowMs, clock), false);
            }
        }

        /// <summary>Counts one call against the in-flight plus queued cap. Throws <see cref="PandaDocBusyException"/> with <see cref="DefaultBusyRetryAfter"/> when full.</summary>
        public void AcquirePipeline()
        {
            AcquirePipeline(DefaultBusyRetryAfter);
        }

        /// <summary>Counts one call against the in-flight plus queued cap. Throws <see cref="PandaDocBusyException"/> with <paramref name="busyRetryAfter"/> when full.</summary>
        public void AcquirePipeline(TimeSpan busyRetryAfter)
        {
            EnsureSockets();
            var pending = Interlocked.Increment(ref _pending);
            if (pending > _inFlightLimit + _queueLimit)
            {
                Interlocked.Decrement(ref _pending);
                throw new PandaDocBusyException(busyRetryAfter);
            }
        }

        public void ReleasePipeline()
        {
            Interlocked.Decrement(ref _pending);
        }

        public Task AcquireSocketAsync(TimeSpan queueWait, CancellationToken cancellationToken)
        {
            return AcquireSocketAsync(queueWait, cancellationToken, false, 0);
        }

        /// <summary>
        /// Takes an in-flight slot. A background caller with a positive reserve fails immediately
        /// when its room is full or no slot is free, and does not enter the interactive wait.
        /// </summary>
        public Task AcquireSocketAsync(TimeSpan queueWait, CancellationToken cancellationToken, bool background, int interactiveReserve)
        {
            return AcquireSocketAsync(queueWait, cancellationToken, background, interactiveReserve, DefaultBusyRetryAfter);
        }

        /// <summary>
        /// Takes an in-flight slot. A refusal reports <paramref name="queueWait"/> as RetryAfter, or <paramref name="busyRetryAfter"/> when the caller does not queue.
        /// </summary>
        public Task AcquireSocketAsync(TimeSpan queueWait, CancellationToken cancellationToken, bool background, int interactiveReserve, TimeSpan busyRetryAfter)
        {
            return AcquireSocketSlotAsync(queueWait, cancellationToken, background, interactiveReserve, busyRetryAfter);
        }

        /// <summary>
        /// Takes an in-flight slot and returns the semaphore it came from. Release that same instance with <see cref="ReleaseSocket(SemaphoreSlim, bool)"/>:
        /// <see cref="UseLimits"/> may replace the semaphore while the gate is quiet, and a release on the new one would overfill it or hand out an extra slot.
        /// </summary>
        internal async Task<SemaphoreSlim> AcquireSocketSlotAsync(TimeSpan queueWait, CancellationToken cancellationToken, bool background, int interactiveReserve, TimeSpan busyRetryAfter)
        {
            var sockets = EnsureSockets();
            var busyAfter = queueWait > TimeSpan.Zero ? queueWait : busyRetryAfter;
            if (background && interactiveReserve > 0)
            {
                lock (_gate)
                {
                    var room = _inFlightLimit - interactiveReserve;
                    if (room < 0)
                    {
                        room = 0;
                    }

                    if (_backgroundSockets >= room || sockets.CurrentCount <= 0)
                    {
                        throw new PandaDocBusyException(busyAfter);
                    }

                    _backgroundSockets++;
                }

                var enteredNow = false;
                try
                {
                    enteredNow = await sockets.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    ReleaseBackground();
                    throw;
                }

                if (!enteredNow)
                {
                    ReleaseBackground();
                    throw new PandaDocBusyException(busyAfter);
                }

                return sockets;
            }

            var wait = queueWait;
            var max = TimeSpan.FromMilliseconds(int.MaxValue - 1);
            if (wait > max)
            {
                wait = max;
            }

            var entered = await sockets.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            if (!entered)
            {
                throw new PandaDocBusyException(busyAfter);
            }

            return sockets;
        }

        public void ReleaseSocket()
        {
            ReleaseSocket(false);
        }

        public void ReleaseSocket(bool background)
        {
            if (background)
            {
                ReleaseBackground();
            }

            EnsureSockets().Release();
        }

        /// <summary>Releases a slot to the semaphore <see cref="AcquireSocketSlotAsync"/> took it from, even if <see cref="UseLimits"/> has replaced it since.</summary>
        internal void ReleaseSocket(SemaphoreSlim sockets, bool background)
        {
            if (background)
            {
                ReleaseBackground();
            }

            sockets.Release();
        }

        private void ReleaseBackground()
        {
            lock (_gate)
            {
                if (_backgroundSockets > 0)
                {
                    _backgroundSockets--;
                }
            }
        }

        private SemaphoreSlim EnsureSockets()
        {
            if (_sockets != null)
            {
                return _sockets;
            }

            lock (_gate)
            {
                // Defaults only: this does not lock the limits, so a client configuring later is not refused.
                return _sockets ??= new SemaphoreSlim(_inFlightLimit, _inFlightLimit);
            }
        }

        public Task EnterAsync(string bucket, int requestsPerMinute, TimeSpan window, CancellationToken cancellationToken)
        {
            return EnterAsync(bucket, requestsPerMinute, window, null, null, cancellationToken);
        }

        /// <summary>
        /// Waits for a slot. <paramref name="maxWait"/> rejects the call when the projected wait is longer than the caller's budget.
        /// <paramref name="maxQueued"/> rejects it when that many callers are already waiting on this bucket.
        /// </summary>
        public async Task EnterAsync(string bucket, int requestsPerMinute, TimeSpan window, TimeSpan? maxWait, int? maxQueued, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(bucket))
            {
                throw new ArgumentException("A rate bucket needs a name.", nameof(bucket));
            }

            if (requestsPerMinute < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(requestsPerMinute));
            }

            // Above the test override, tracking every hit would allocate without bound.
            if (requestsPerMinute > UnlimitedRequestsPerMinute)
            {
                return;
            }

            requestsPerMinute = Pace(requestsPerMinute);

            if (window <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(window));
            }

            if (maxQueued != null && maxQueued.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxQueued));
            }

            var windowMs = window.TotalMilliseconds;
            var joined = false;
            var position = 0;
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TimeSpan wait;
                    lock (_gate)
                    {
                        var state = GetBucket(bucket);
                        var now = Environment.TickCount64;
                        Purge(state.Hits, now, windowMs);
                        if (state.PausedUntil <= now && state.Hits.Count < requestsPerMinute && (state.Waiting == 0 || joined))
                        {
                            if (joined)
                            {
                                state.Waiting--;
                                joined = false;
                            }

                            state.Hits.Enqueue(now);
                            return;
                        }

                        if (!joined)
                        {
                            if (maxQueued != null && state.Waiting >= maxQueued.Value)
                            {
                                throw new PandaDocBusyException(Projected(state, state.Waiting, requestsPerMinute, windowMs, now));
                            }

                            position = state.Waiting;
                            state.Waiting++;
                            joined = true;
                        }

                        wait = Projected(state, position, requestsPerMinute, windowMs, now);
                        if (maxWait != null && wait > maxWait.Value)
                        {
                            state.Waiting--;
                            joined = false;
                            throw new PandaDocBusyException(wait);
                        }
                    }

                    if (wait < TimeSpan.FromMilliseconds(1))
                    {
                        wait = TimeSpan.FromMilliseconds(1);
                    }

                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                if (joined)
                {
                    Leave(bucket);
                }

                throw;
            }
        }

        /// <summary>
        /// True when this call may proceed. False when the shared circuit is open, or half-open with a live probe.
        /// The probe this admits holds the circuit for <paramref name="breakDuration"/>; after that another call is admitted as the probe.
        /// </summary>
        public bool TryAdmit(int failureThreshold, TimeSpan breakDuration, out bool probe, out TimeSpan retryAfter)
        {
            return TryAdmit(failureThreshold, breakDuration, breakDuration, out probe, out retryAfter);
        }

        /// <summary>
        /// True when this call may proceed. False when the shared circuit is open, or half-open with a probe whose lease has not run out.
        /// When this call becomes the probe, <paramref name="probe"/> is true and it owns the circuit for <paramref name="probeLease"/>.
        /// A refusal sets <paramref name="retryAfter"/> to the pause or lease left.
        /// </summary>
        public bool TryAdmit(int failureThreshold, TimeSpan breakDuration, TimeSpan probeLease, out bool probe, out TimeSpan retryAfter)
        {
            var admitted = TryAdmitProbe(failureThreshold, breakDuration, probeLease, out var ticket, out retryAfter);
            probe = ticket != 0;
            return admitted;
        }

        internal bool TryAdmitProbe(int failureThreshold, TimeSpan breakDuration, TimeSpan probeLease, out long probeTicket, out TimeSpan retryAfter)
        {
            probeTicket = 0;
            retryAfter = TimeSpan.Zero;
            if (failureThreshold < 1 || breakDuration <= TimeSpan.Zero)
            {
                return true;
            }

            lock (_circuit.Gate)
            {
                var now = Environment.TickCount64;
                if (Refused(now, out retryAfter))
                {
                    return false;
                }

                if (_circuit.OpenUntil != 0)
                {
                    _circuit.ProbeUntil = now + ToMilliseconds(probeLease);
                    _circuit.ProbeTicket = ++_circuit.ProbeSerial;
                    probeTicket = _circuit.ProbeTicket;
                }

                return true;
            }
        }

        /// <summary>
        /// True when a call would be refused now: the circuit is open, or half-open with a live probe. Claims nothing.
        /// Lets a caller fail fast before it queues, and take the probe with <see cref="TryAdmit(int, TimeSpan, TimeSpan, out bool, out TimeSpan)"/> right before it sends.
        /// </summary>
        public bool IsPaused(int failureThreshold, TimeSpan breakDuration, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.Zero;
            if (failureThreshold < 1 || breakDuration <= TimeSpan.Zero)
            {
                return false;
            }

            lock (_circuit.Gate)
            {
                return Refused(Environment.TickCount64, out retryAfter);
            }
        }

        private bool Refused(long now, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.Zero;
            if (_circuit.OpenUntil > now)
            {
                retryAfter = TimeSpan.FromMilliseconds(_circuit.OpenUntil - now);
                return true;
            }

            if (_circuit.OpenUntil != 0 && _circuit.ProbeUntil > now)
            {
                retryAfter = TimeSpan.FromMilliseconds(_circuit.ProbeUntil - now);
                return true;
            }

            return false;
        }

        private static long ToMilliseconds(TimeSpan duration)
        {
            var ms = duration == Timeout.InfiniteTimeSpan ? int.MaxValue - 1 : Math.Min(duration.TotalMilliseconds, int.MaxValue - 1);
            return Math.Max(1, (long)ms);
        }

        /// <summary>
        /// Holds every caller on <paramref name="bucket"/> until <paramref name="duration"/> has passed, for example after PandaDoc answered HTTP 429.
        /// A longer pause already in place is kept. <see cref="EnterAsync(string, int, TimeSpan, TimeSpan?, int?, CancellationToken)"/> and <see cref="Peek"/> honour it.
        /// </summary>
        public void PauseBucket(string bucket, TimeSpan duration)
        {
            if (string.IsNullOrEmpty(bucket))
            {
                throw new ArgumentException("A rate bucket needs a name.", nameof(bucket));
            }

            if (duration <= TimeSpan.Zero)
            {
                return;
            }

            lock (_gate)
            {
                var state = GetBucket(bucket);
                var until = Environment.TickCount64 + ToMilliseconds(duration);
                if (until > state.PausedUntil)
                {
                    state.PausedUntil = until;
                }
            }
        }

        public void RecordSuccess(int failureThreshold, TimeSpan breakDuration)
        {
            if (failureThreshold < 1 || breakDuration <= TimeSpan.Zero)
            {
                return;
            }

            lock (_circuit.Gate)
            {
                var now = Environment.TickCount64;
                if (_circuit.OpenUntil > now)
                {
                    return;
                }

                _circuit.Failures = 0;
                _circuit.OpenUntil = 0;
                _circuit.ProbeUntil = 0;
            }
        }

        public void RecordFailure(int failureThreshold, TimeSpan breakDuration)
        {
            if (failureThreshold < 1 || breakDuration <= TimeSpan.Zero)
            {
                return;
            }

            lock (_circuit.Gate)
            {
                var now = Environment.TickCount64;
                if (_circuit.OpenUntil > now)
                {
                    return;
                }

                var halfOpen = _circuit.OpenUntil != 0;
                _circuit.ProbeUntil = 0;
                if (halfOpen)
                {
                    Open(breakDuration, now);
                    return;
                }

                _circuit.Failures++;
                if (_circuit.Failures >= failureThreshold)
                {
                    Open(breakDuration, now);
                    _circuit.Failures = 0;
                }
            }
        }

        private void Open(TimeSpan breakDuration, long now)
        {
            var pause = (long)Math.Min(breakDuration.TotalMilliseconds, int.MaxValue - 1);
            _circuit.OpenUntil = now + Math.Max(1, pause);
        }

        /// <summary>Releases the half-open probe without a result, so the next call may probe.</summary>
        public void AbandonProbe()
        {
            lock (_circuit.Gate)
            {
                _circuit.ProbeUntil = 0;
            }
        }

        /// <summary>Releases the probe only if <paramref name="probeTicket"/> still owns it; a probe whose lease was taken over leaves the new probe alone.</summary>
        internal void AbandonProbe(long probeTicket)
        {
            lock (_circuit.Gate)
            {
                if (probeTicket != 0 && _circuit.ProbeTicket == probeTicket)
                {
                    _circuit.ProbeUntil = 0;
                }
            }
        }

        private BucketState GetBucket(string bucket)
        {
            if (!_buckets.TryGetValue(bucket, out var state))
            {
                state = new BucketState();
                _buckets[bucket] = state;
            }

            return state;
        }

        private void Leave(string bucket)
        {
            lock (_gate)
            {
                if (_buckets.TryGetValue(bucket, out var state) && state.Waiting > 0)
                {
                    state.Waiting--;
                }
            }
        }

        private static void Purge(Queue<long> hits, long now, double windowMs)
        {
            while (hits.Count > 0 && now - hits.Peek() >= windowMs)
            {
                hits.Dequeue();
            }
        }

        private static TimeSpan Projected(BucketState state, int position, int requestsPerMinute, double windowMs, long now)
        {
            var wait = Estimate(state.Hits, position, requestsPerMinute, windowMs, now);
            if (state.PausedUntil <= now)
            {
                return wait;
            }

            var spacing = Math.Max(1d, windowMs / requestsPerMinute);
            var pausedMs = Math.Min((state.PausedUntil - now) + (position * spacing), int.MaxValue - 1);
            var paused = TimeSpan.FromMilliseconds(pausedMs);
            return paused > wait ? paused : wait;
        }

        private static TimeSpan Estimate(Queue<long> hits, int position, int requestsPerMinute, double windowMs, long now)
        {
            var spacing = Math.Max(1d, windowMs / requestsPerMinute);
            var waitMs = position * spacing;
            if (hits.Count >= requestsPerMinute && hits.Count > 0)
            {
                var oldestWait = windowMs - (now - hits.Peek());
                if (oldestWait > 0)
                {
                    waitMs += oldestWait;
                }
            }

            if (waitMs < 1)
            {
                waitMs = 1;
            }

            if (waitMs > int.MaxValue - 1)
            {
                waitMs = int.MaxValue - 1;
            }

            return TimeSpan.FromMilliseconds(waitMs);
        }

        private sealed class BucketState
        {

            public Queue<long> Hits { get; } = new Queue<long>();

            public int Waiting { get; set; }

            /// <summary>Environment.TickCount64 until which no caller enters this bucket. Zero when not paused.</summary>
            public long PausedUntil { get; set; }

        }

        private sealed class CircuitState
        {

            public object Gate { get; } = new object();

            public int Failures { get; set; }

            public long OpenUntil { get; set; }

            /// <summary>Environment.TickCount64 until which the half-open probe owns the circuit. Zero when no probe is out.</summary>
            public long ProbeUntil { get; set; }

            public long ProbeTicket { get; set; }

            public long ProbeSerial { get; set; }

        }

    }

}
