using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using Newtonsoft.Json;

namespace PandaDocDotNetSDK
{

    internal enum PandaDocHoldReserve
    {
        /// <summary>The token is now reserved for this call.</summary>
        Reserved,

        /// <summary>No room: every entry is a live hold or reservation. Nothing was sent.</summary>
        Full,

        /// <summary>The token holds an uncertain failure; throw the replayed exception.</summary>
        Replay,

        /// <summary>
        /// Another call with this token holds the reservation: a flight whose callers all cancelled but whose work may still be writing.
        /// Report it as a sent timeout (<see cref="PandaDocHoldMap.InProgress"/>) so the caller retries with this same token rather than a new one.
        /// </summary>
        InProgress,

        /// <summary>A success for this token is remembered; the recalled copy is returned in place of a write.</summary>
        Remembered
    }

    /// <summary>A lease on one hold map instance. <see cref="Map"/> stays the shared map, and is not evicted, until this is disposed.</summary>
    internal sealed class PandaDocHoldLease : IDisposable
    {

        private readonly IDisposable _lease;

        public PandaDocHoldLease(PandaDocHoldMap map, IDisposable lease)
        {
            Map = map;
            _lease = lease;
        }

        public PandaDocHoldMap Map { get; }

        public void Dispose()
        {
            _lease.Dispose();
        }

    }

    /// <summary>
    /// Process-local memory of uncertain creates, sends, and reminders, and of recent successful creates.
    /// No live entry is ever dropped to make room: a reservation lasts until its call finishes, a held failure and a remembered success until they expire.
    /// Reservations and held failures are capped at the hold capacity; reservations and remembered successes at the remember capacity,
    /// so every reservation that succeeds can be remembered. A map with no room answers Full.
    /// A success found by lookup (<see cref="RememberFound"/>) is only a shortcut, not needed for duplicate safety: it takes no room from creates,
    /// is kept in its own FIFO bounded by the remember capacity, and the oldest is dropped first.
    /// </summary>
    internal sealed class PandaDocHoldMap
    {

        private static readonly ConcurrentDictionary<string, PandaDocHoldMap> Maps = new ConcurrentDictionary<string, PandaDocHoldMap>(StringComparer.Ordinal);

        private readonly object _gate = new object();

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        private int _capacity;

        private int _rememberCapacity;

        /// <summary>Successes remembered from a lookup, oldest first. May hold stale pairs (expired or replaced); its count bounds the live ones.</summary>
        private readonly Queue<KeyValuePair<string, Entry>> _found = new Queue<KeyValuePair<string, Entry>>();

        private long _durationMs;

        private bool _configured;

        /// <summary>True while a lease may rely on the configured limits. Cleared when the last lease is released, so the next client sets its own.</summary>
        private bool _limitsLocked;

        private int _leases;

        private long _lastUsed = Environment.TickCount64;

        private bool _evicted;

        private static long _nextSweep = Environment.TickCount64 + PandaDocRateGate.SharedSweepIntervalMs;

        public static PandaDocHoldMap For(string scope, string credential)
        {
            var key = scope + "\n" + credential;
            SweepIfDue(Environment.TickCount64);
            while (true)
            {
                var map = Maps.GetOrAdd(key, _ => new PandaDocHoldMap());
                if (map.Touch(false))
                {
                    return map;
                }

                Maps.TryRemove(new KeyValuePair<string, PandaDocHoldMap>(key, map));
            }
        }

        /// <summary>
        /// Keeps the map for this scope and credential, and its first-wins limits, while the lease is held.
        /// Without a lease, a map with no live hold that has been idle for <see cref="PandaDocRateGate.SharedIdleEvictAfterMs"/> is dropped.
        /// </summary>
        public static IDisposable Retain(string scope, string credential)
        {
            var key = scope + "\n" + credential;
            SweepIfDue(Environment.TickCount64);
            while (true)
            {
                var map = Maps.GetOrAdd(key, _ => new PandaDocHoldMap());
                if (map.Touch(true))
                {
                    return new PandaDocLease(map.ReleaseLease);
                }

                Maps.TryRemove(new KeyValuePair<string, PandaDocHoldMap>(key, map));
            }
        }

        /// <summary>
        /// Leases the map for this scope and credential and hands back that one instance, so a once-operation that awaits a lookup
        /// reserves, holds, and releases on the same map, and the map cannot be evicted until the lease is disposed.
        /// </summary>
        public static PandaDocHoldLease Acquire(string scope, string credential)
        {
            var key = scope + "\n" + credential;
            // Sweep here too: a host that only runs once-operations under rotating tenant keys never calls For, and idle maps would pile up.
            SweepIfDue(Environment.TickCount64);
            while (true)
            {
                var map = Maps.GetOrAdd(key, _ => new PandaDocHoldMap());
                if (map.Touch(true))
                {
                    return new PandaDocHoldLease(map, new PandaDocLease(map.ReleaseLease));
                }

                Maps.TryRemove(new KeyValuePair<string, PandaDocHoldMap>(key, map));
            }
        }

        /// <summary>Drops this one map if it is idle as of <paramref name="now"/>. For tests and the periodic sweep.</summary>
        internal static bool EvictIfIdle(string scope, string credential, long now)
        {
            var key = scope + "\n" + credential;
            return Maps.TryGetValue(key, out var map) && map.TryEvict(now) && Maps.TryRemove(new KeyValuePair<string, PandaDocHoldMap>(key, map));
        }

        internal static bool Contains(string scope, string credential)
        {
            return Maps.ContainsKey(scope + "\n" + credential);
        }

        private static void SweepIfDue(long now)
        {
            var due = Interlocked.Read(ref _nextSweep);
            if (now < due || Interlocked.CompareExchange(ref _nextSweep, now + PandaDocRateGate.SharedSweepIntervalMs, due) != due)
            {
                return;
            }

            foreach (var pair in Maps)
            {
                if (pair.Value.TryEvict(now))
                {
                    Maps.TryRemove(pair);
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
                    // No client relies on the first-wins limits any more. Held and remembered entries stay, with the expiry they were given.
                    _limitsLocked = false;
                }

                _lastUsed = Environment.TickCount64;
            }
        }

        private bool TryEvict(long now)
        {
            lock (_gate)
            {
                if (_evicted)
                {
                    return true;
                }

                if (_leases > 0 || now - _lastUsed < PandaDocRateGate.SharedIdleEvictAfterMs)
                {
                    return false;
                }

                Purge(now);
                if (_entries.Count > 0)
                {
                    return false;
                }

                _evicted = true;
                return true;
            }
        }

        /// <summary>Lowest HTTP success status.</summary>
        private const int FirstSuccessStatus = 200;

        /// <summary>First status past the HTTP success range.</summary>
        private const int PastSuccessStatus = 300;

        /// <summary>
        /// True when a failed create, send, or reminder may have reached PandaDoc and must be held:
        /// a timeout or caller cancellation after the send, a transport failure other than one that happened before any byte was sent
        /// (DNS, connect, or TLS), an HTTP 408, 500, 502, 503, or 504 answer, after which PandaDoc may still have acted on the write,
        /// or a 2xx answer the generated client could not read (an unknown enum value, a null body, an unexpected success code), where PandaDoc did act on it.
        /// </summary>
        internal static bool IsUncertain(Exception exception)
        {
            switch (exception)
            {
                case PandaDocApiException api:
                    return IsSuccessStatus(api.StatusCode) || PandaDocOutcome.IsServerStatus(api.StatusCode);
                case PandaDocTimeoutException timeout:
                    return timeout.Sent;
                case OperationCanceledException canceled:
                    return PandaDocCanceledException.Find(canceled)?.Sent == true;
                case HttpRequestException transport:
                    return !NeverSent(transport);
                case PandaDocRejectedException rejected:
                    // An answer too large to keep: the write was sent, and a 2xx or server error may mean it happened.
                    return PandaDocOutcome.AnsweredStatus(rejected) is int answered && (IsSuccessStatus(answered) || PandaDocOutcome.IsServerStatus(answered));
                default:
                    return false;
            }
        }

        /// <summary>True for an HTTP 2xx status.</summary>
        internal static bool IsSuccessStatus(int status)
        {
            return status >= FirstSuccessStatus && status < PastSuccessStatus;
        }

        /// <summary>
        /// Thrown for <see cref="PandaDocHoldReserve.InProgress"/>: an earlier call with this token still owns the reservation and may be writing.
        /// Sent is true so the caller keeps the token and retries later instead of switching tokens and writing twice.
        /// </summary>
        internal static PandaDocTimeoutException InProgress()
        {
            return new PandaDocTimeoutException(
                "An earlier call with this token is still in flight and may reach PandaDoc. Retry later with the same token.",
                true);
        }

        /// <summary>The connection was never established, so the request was not sent.</summary>
        internal static bool NeverSent(HttpRequestException exception)
        {
            return exception.HttpRequestError is HttpRequestError.NameResolutionError
                or HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError;
        }

        public void UseLimits(int capacity, TimeSpan duration)
        {
            UseLimits(capacity, duration, capacity);
        }

        /// <summary>
        /// Sets the hold capacity and duration, first-wins while any client relies on them, and how many reservations and remembered successes the map keeps at once,
        /// never below the hold capacity. The remember capacity is a floor for duplicate safety, so a client with the same hold limits can only raise it while the limits are locked:
        /// the map keeps the largest any live client derived, whatever order they arrive in, and never shrinks it under a client that relies on it.
        /// </summary>
        public void UseLimits(int capacity, TimeSpan duration, int rememberCapacity)
        {
            var durationMs = (long)duration.TotalMilliseconds;
            var remember = Math.Max(capacity, rememberCapacity);
            lock (_gate)
            {
                if (_configured && _limitsLocked)
                {
                    if (_capacity == capacity && _durationMs == durationMs)
                    {
                        _rememberCapacity = Math.Max(_rememberCapacity, remember);
                        return;
                    }

                    throw new InvalidOperationException(
                        "PandaDoc holds are already capped at " + _capacity + " for " + TimeSpan.FromMilliseconds(_durationMs)
                        + ". This client asked for " + capacity + " for " + duration + ".");
                }

                _capacity = capacity;
                _rememberCapacity = remember;
                _durationMs = durationMs;
                _configured = true;
                _limitsLocked = true;
            }
        }

        public bool TryReplay(string token, out Exception exception)
        {
            lock (_gate)
            {
                Purge(Environment.TickCount64);
                if (_entries.TryGetValue(token, out var entry) && !entry.Reserved && entry.Type != null)
                {
                    exception = Recreate(entry);
                    return true;
                }
            }

            exception = new InvalidOperationException("PandaDoc has no held call for this token.");
            return false;
        }

        public PandaDocHoldReserve TryReserve(string token, out Exception? replay)
        {
            return TryReserve<object>(token, out replay, out _);
        }

        /// <summary>
        /// Reserves the token, or reports why not: a held failure to replay, a remembered success of type <typeparamref name="T"/> (a fresh copy in <paramref name="remembered"/>),
        /// a reservation another call still owns, or no room. Full means only a real capacity limit.
        /// </summary>
        public PandaDocHoldReserve TryReserve<T>(string token, out Exception? replay, out T? remembered) where T : class
        {
            lock (_gate)
            {
                ThrowIfUnusable();
                var now = Environment.TickCount64;
                _lastUsed = now;
                Purge(now);
                replay = null;
                remembered = null;
                if (_entries.TryGetValue(token, out var existing))
                {
                    if (existing.Reserved)
                    {
                        return PandaDocHoldReserve.InProgress;
                    }

                    if (existing.ResultJson != null)
                    {
                        remembered = Thaw<T>(existing);
                        return PandaDocHoldReserve.Remembered;
                    }

                    replay = Recreate(existing);
                    return PandaDocHoldReserve.Replay;
                }

                if (!HasRoom(true))
                {
                    return PandaDocHoldReserve.Full;
                }

                _entries[token] = new Entry { Reserved = true };
                return PandaDocHoldReserve.Reserved;
            }
        }

        /// <summary>
        /// True when the map can answer this token without a lookup going to waste: the token already has an entry (remembered, held, or reserved),
        /// or a reservation would fit now. Checked before the lookup, so a full map refuses a create without spending a list call.
        /// </summary>
        public bool HasRoomFor(string token)
        {
            lock (_gate)
            {
                ThrowIfUnusable();
                var now = Environment.TickCount64;
                _lastUsed = now;
                Purge(now);
                return _entries.ContainsKey(token) || HasRoom(true);
            }
        }

        /// <summary>
        /// After <see cref="PandaDocHoldReserve.Full"/>: how long until room returns for a reservation, never less than <paramref name="floor"/> and never more than the hold duration.
        /// When the hold capacity (reservations and held failures) is full, room returns as soon as a live reservation finishes, so <paramref name="floor"/>; with none, when the soonest hold expires.
        /// When the remember capacity (reservations and remembered creates) is full, room returns when the soonest remembered create expires.
        /// When both are full, the later of the two. Successes found by lookup take no room and are ignored. A map with room now answers <paramref name="floor"/>.
        /// </summary>
        public TimeSpan RoomIn(TimeSpan floor)
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                Purge(now);
                var reserved = 0;
                var held = 0;
                var successes = 0;
                long? soonestHeld = null;
                long? soonestSuccess = null;
                foreach (var entry in _entries.Values)
                {
                    if (entry.Reserved)
                    {
                        reserved++;
                    }
                    else if (entry.ResultJson != null)
                    {
                        if (entry.Found)
                        {
                            continue;
                        }

                        successes++;
                        soonestSuccess = soonestSuccess == null ? entry.ExpiresAt : Math.Min(soonestSuccess.Value, entry.ExpiresAt);
                    }
                    else
                    {
                        held++;
                        soonestHeld = soonestHeld == null ? entry.ExpiresAt : Math.Min(soonestHeld.Value, entry.ExpiresAt);
                    }
                }

                long leftMs = 0;
                if (reserved + held >= _capacity && reserved == 0 && soonestHeld != null)
                {
                    leftMs = Math.Max(leftMs, soonestHeld.Value - now);
                }

                if (reserved + successes >= _rememberCapacity && soonestSuccess != null)
                {
                    leftMs = Math.Max(leftMs, soonestSuccess.Value - now);
                }

                var left = TimeSpan.FromMilliseconds(Math.Max(0, Math.Min(leftMs, _durationMs)));
                return left > floor ? left : floor;
            }
        }

        public void Hold(string token, Exception exception)
        {
            lock (_gate)
            {
                ThrowIfUnusable();
                var now = Environment.TickCount64;
                _lastUsed = now;
                Purge(now);
                // HttpClient wraps the handler's cancellation in a TaskCanceledException. Hold the inner one so a replay keeps Sent.
                var held = (Exception?)PandaDocCanceledException.Find(exception) ?? exception;
                _entries[token] = new Entry
                {
                    Reserved = false,
                    Type = held.GetType(),
                    Message = held.Message ?? "",
                    // A 2xx the client could not read replays as a sent timeout, not as an API answer that would read as a success.
                    StatusCode = held is PandaDocApiException api && !IsSuccessStatus(api.StatusCode) ? api.StatusCode : null,
                    TransportError = (held as HttpRequestException)?.HttpRequestError,
                    ExpiresAt = now + _durationMs
                };
            }
        }

        /// <summary>
        /// Remembers a successful result of this call's own create for this token for the hold duration, so a quick repeat returns it without another write or lookup.
        /// Takes the place of the token's reservation or hold. A token with no entry is remembered only if there is room; no live success is dropped for it.
        /// The result is stored as a JSON copy, so a caller that changes its own object does not change what a repeat gets back,
        /// and each recall is a fresh copy. A recalled result is as of creation: its status is not refreshed.
        /// </summary>
        public void Remember<T>(string token, T result) where T : class
        {
            Store(token, result, false);
        }

        /// <summary>
        /// Remembers a success the lookup found, not one this call created. PandaDoc already lists it, so it is a shortcut, not needed for duplicate safety:
        /// it takes no room from reservations or remembered creates, and once the remember capacity of found successes is reached the oldest is dropped.
        /// A token already remembered from its own create keeps that entry.
        /// </summary>
        public void RememberFound<T>(string token, T result) where T : class
        {
            Store(token, result, true);
        }

        private void Store<T>(string token, T result, bool found) where T : class
        {
            if (result == null)
            {
                throw new ArgumentNullException(nameof(result));
            }

            lock (_gate)
            {
                var now = Environment.TickCount64;
                _lastUsed = now;
                if (_evicted || !_configured)
                {
                    // Nowhere shared to remember it: the eventually consistent lookup still finds it later.
                    _entries.Remove(token);
                    return;
                }

                Purge(now);
                var exists = _entries.TryGetValue(token, out var existing);
                if (found)
                {
                    // Never replace an own success, and never free another flight's live reservation: its write is still running,
                    // and its own outcome will settle the entry.
                    if (exists && ((existing!.ResultJson != null && !existing.Found) || existing.Reserved))
                    {
                        return;
                    }

                    DropOldestFound();
                }
                else if (!exists && !HasRoom(false))
                {
                    return;
                }

                var entry = new Entry
                {
                    Reserved = false,
                    ResultType = typeof(T),
                    ResultJson = JsonConvert.SerializeObject(result, CopySettings),
                    ExpiresAt = now + _durationMs,
                    Found = found
                };
                _entries[token] = entry;
                if (found)
                {
                    _found.Enqueue(new KeyValuePair<string, Entry>(token, entry));
                }
            }
        }

        /// <summary>Called under the lock. Makes room for one more found success: drops the oldest found entries until fewer than the remember capacity are queued.</summary>
        private void DropOldestFound()
        {
            while (_found.Count > 0 && _found.Count >= Math.Max(1, _rememberCapacity))
            {
                var oldest = _found.Dequeue();
                // Skip a stale pair: the entry expired, or was replaced by a reservation, hold, or own create.
                if (_entries.TryGetValue(oldest.Key, out var live) && ReferenceEquals(live, oldest.Value))
                {
                    _entries.Remove(oldest.Key);
                }
            }
        }

        /// <summary>True when a success for this token is remembered and still live. Each call returns a fresh copy, as of creation.</summary>
        public bool TryRecall<T>(string token, out T result) where T : class
        {
            lock (_gate)
            {
                var now = Environment.TickCount64;
                _lastUsed = now;
                Purge(now);
                if (_entries.TryGetValue(token, out var entry) && Thaw<T>(entry) is T found)
                {
                    result = found;
                    return true;
                }
            }

            result = null!;
            return false;
        }

        /// <summary>
        /// Called under the lock, after Purge. True when one more reservation (<paramref name="reservation"/>) or remembered success fits.
        /// A reservation needs a hold slot and a remember slot, so it can end as either. Nothing live is dropped to make room.
        /// </summary>
        private bool HasRoom(bool reservation)
        {
            var reserved = 0;
            var held = 0;
            var successes = 0;
            foreach (var entry in _entries.Values)
            {
                if (entry.Reserved)
                {
                    reserved++;
                }
                else if (entry.ResultJson != null)
                {
                    // A success found by lookup is a droppable shortcut and takes no room.
                    if (!entry.Found)
                    {
                        successes++;
                    }
                }
                else
                {
                    held++;
                }
            }

            var rememberFits = reserved + successes < _rememberCapacity;
            return reservation ? reserved + held < _capacity && rememberFits : rememberFits;
        }

        public void Release(string token)
        {
            lock (_gate)
            {
                // An evicted map holds nothing: removing from it is harmless, so Release never hides the caller's own exception.
                _lastUsed = Environment.TickCount64;
                _entries.Remove(token);
            }
        }

        /// <summary>Called under the lock. A map that was never configured would hold for zero time; an evicted one is no longer the shared map.</summary>
        private void ThrowIfUnusable()
        {
            if (_evicted)
            {
                throw new InvalidOperationException("PandaDoc hold map was dropped while idle. Hold it with Acquire for the whole once-operation.");
            }

            if (!_configured)
            {
                throw new InvalidOperationException("PandaDoc holds are not configured.");
            }
        }

        private void Purge(long now)
        {
            List<string>? expired = null;
            foreach (var pair in _entries)
            {
                var entry = pair.Value;
                if (!entry.Reserved && entry.ExpiresAt <= now)
                {
                    expired ??= new List<string>();
                    expired.Add(pair.Key);
                }
            }

            if (expired == null)
            {
                return;
            }

            foreach (var token in expired)
            {
                _entries.Remove(token);
            }
        }

        /// <summary>
        /// Settings for the stored copy of a remembered result. Date-looking strings stay strings, so a copy reads back exactly as stored.
        /// </summary>
        private static readonly JsonSerializerSettings CopySettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None
        };

        /// <summary>A fresh copy of a remembered result, or null when the entry holds none of type <typeparamref name="T"/>.</summary>
        private static T? Thaw<T>(Entry entry) where T : class
        {
            if (entry.ResultJson == null || entry.ResultType == null || !typeof(T).IsAssignableFrom(entry.ResultType))
            {
                return null;
            }

            return JsonConvert.DeserializeObject(entry.ResultJson, entry.ResultType, CopySettings) as T;
        }

        private static Exception Recreate(Entry entry)
        {
            var type = entry.Type;
            var message = entry.Message;
            if (entry.StatusCode is int status)
            {
                // The write was answered with a server error and may have happened. Replay it as that answer, marked as a write so it is not retryable.
                var replayed = new PandaDocApiException(
                    "An earlier call with this token was answered with HTTP " + status + " and PandaDoc may have acted on it.",
                    status,
                    null,
                    new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase),
                    null);
                PandaDocOutcome.MarkNonIdempotentWrite(replayed);
                return replayed;
            }

            // A transport failure replays as one, with its HttpRequestError, so a caller can still tell a broken-off response apart.
            if (type != null && typeof(HttpRequestException).IsAssignableFrom(type))
            {
                return new HttpRequestException(entry.TransportError ?? HttpRequestError.Unknown, message);
            }

            // Every other held failure (a sent timeout or a cancellation after the send) replays as a sent timeout, never as a cancellation:
            // this caller's token is live, and hosts swallow OperationCanceledException as their own cancellation.
            return new PandaDocTimeoutException(
                "An earlier call with this token may have reached PandaDoc and its outcome is unknown: " + message,
                true);
        }

        private sealed class Entry
        {

            public bool Reserved { get; set; }

            public Type? Type { get; set; }

            public string Message { get; set; } = "";

            public int? StatusCode { get; set; }

            public HttpRequestError? TransportError { get; set; }

            /// <summary>A remembered success, as JSON so every recall is a fresh copy. Never replayed as a failure.</summary>
            public string? ResultJson { get; set; }

            /// <summary>The type <see cref="ResultJson"/> was remembered as.</summary>
            public Type? ResultType { get; set; }

            public long ExpiresAt { get; set; }

            /// <summary>A success remembered from a lookup, not this process's own create: droppable, oldest first, and takes no room.</summary>
            public bool Found { get; set; }

        }

    }

}
