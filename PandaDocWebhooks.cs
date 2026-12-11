using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PandaDocDotNetSDK
{

    /// <summary>Webhook signature checks and payload readers.</summary>
    public static class PandaDocWebhooks
    {

        /// <summary>Hex characters in a PandaDoc webhook signature: one HMAC-SHA256.</summary>
        private const int SignatureHexLength = HMACSHA256.HashSizeInBytes * 2;

        /// <summary>Bytes of the body hash kept in a fallback <see cref="PandaDocWebhookUpdate.DedupKey"/>.</summary>
        private const int FallbackHashBytes = 16;

        private static readonly Dictionary<string, WebhookSubscriptionTriggerEnum> TriggerNames = BuildTriggers();

        /// <summary>Document and recipient events a tracker keeps subscribed.</summary>
        public static IReadOnlyList<WebhookSubscriptionTriggerEnum> TrackingTriggers { get; } = Array.AsReadOnly(new[]
        {
            WebhookSubscriptionTriggerEnum.DocumentStateChanged,
            WebhookSubscriptionTriggerEnum.DocumentUpdated,
            WebhookSubscriptionTriggerEnum.DocumentDeleted,
            WebhookSubscriptionTriggerEnum.DocumentCreationFailed,
            WebhookSubscriptionTriggerEnum.DocumentCompletedPdfReady,
            WebhookSubscriptionTriggerEnum.RecipientCompleted,
            WebhookSubscriptionTriggerEnum.RecipientViewed
        });

        /// <summary>Payload sections a reportable webhook needs. Pricing-table rows are not one of these.</summary>
        public static IReadOnlyList<WebhookSubscriptionPayloadEnum> TrackingPayload { get; } = Array.AsReadOnly(new[]
        {
            WebhookSubscriptionPayloadEnum.Metadata,
            WebhookSubscriptionPayloadEnum.Fields,
            WebhookSubscriptionPayloadEnum.Pricing
        });

        /// <summary>
        /// The trigger named by a webhook event, or null when the name is empty or not a known trigger.
        /// </summary>
        public static WebhookSubscriptionTriggerEnum? Classify(string? eventName)
        {
            if (string.IsNullOrWhiteSpace(eventName))
            {
                return null;
            }

            return TriggerNames.TryGetValue(eventName.Trim(), out var trigger) ? trigger : null;
        }

        /// <summary>
        /// Identity of one webhook fact: event, document id, status, and <c>date_modified</c> in UTC to the second.
        /// Two changes in the same second share a key. A pipe, carriage return, or line feed in a segment becomes an underscore.
        /// When recipients were present, the key also ends with how many have completed and the latest signature time, so two signers in that second stay distinct.
        /// No email is included.
        /// </summary>
        public static string DedupKey(string? eventName, PandaDocDocumentView document)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            var parts = new List<string>(6)
            {
                Segment(eventName),
                Segment(document.Id),
                Segment(document.Status),
                Segment(document.ModifiedKey)
            };
            if (document.Recipients.Count > 0)
            {
                var count = 0;
                DateTimeOffset? latest = null;
                foreach (var recipient in document.Recipients)
                {
                    if (!recipient.HasCompleted)
                    {
                        continue;
                    }

                    count++;
                    if (recipient.SignedAt != null && (latest == null || recipient.SignedAt.Value > latest.Value))
                    {
                        latest = recipient.SignedAt;
                    }
                }

                parts.Add(count.ToString(CultureInfo.InvariantCulture));
                parts.Add(latest == null ? "" : PandaDocTime.ToSecond(latest.Value));
            }

            return string.Join('|', parts);
        }

        /// <summary>
        /// True when <paramref name="signature"/> is the hex HMAC-SHA256 of the raw POST <paramref name="body"/>.
        /// A bad key, a bad signature, or a mismatch returns false.
        /// The signature covers only the body: it carries no timestamp or nonce, so a captured delivery stays valid if replayed.
        /// Replay protection is the receiver's job: record <see cref="PandaDocWebhookUpdate.DedupKey"/> and ignore a key already processed.
        /// A key whose subscription was deleted (for example a duplicate another replica removed) never matches again;
        /// <see cref="PandaDocWebhookKeyRing"/> re-reads the surviving subscription's key when that happens.
        /// </summary>
        public static bool SignatureMatches(string sharedKey, ReadOnlySpan<byte> body, string? signature)
        {
            if (string.IsNullOrWhiteSpace(sharedKey) || string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            var hex = signature.AsSpan().Trim();
            if (hex.Length != SignatureHexLength)
            {
                return false;
            }

            byte[] hash;
            byte[] decoded;
            try
            {
                hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(sharedKey), body);
                decoded = Convert.FromHexString(hex);
            }
            catch (FormatException)
            {
                return false;
            }
            catch (Exception)
            {
                return false;
            }

            if (decoded.Length != hash.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(hash, decoded);
        }

        /// <summary>True when <paramref name="signature"/> has the shape of a PandaDoc signature: one hex HMAC-SHA256, surrounding space ignored.</summary>
        internal static bool IsWellFormedSignature(string? signature)
        {
            if (string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            var hex = signature.AsSpan().Trim();
            if (hex.Length != SignatureHexLength)
            {
                return false;
            }

            foreach (var c in hex)
            {
                if (!char.IsAsciiHexDigit(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Reads event name, document id, and status from a webhook JSON array.
        /// Check <see cref="SignatureMatches"/> on the same bytes first. A body that is not a JSON array throws <see cref="FormatException"/>
        /// and the message does not include the body. An array element that is not an object is skipped and counted in
        /// <see cref="PandaDocWebhookBatch{T}.Skipped"/>, so one bad element does not make PandaDoc resend the whole delivery.
        /// </summary>
        public static PandaDocWebhookBatch<PandaDocWebhookEvent> ReadDocumentEvents(ReadOnlySpan<byte> body)
        {
            var array = ParseArray(body);
            var events = new List<PandaDocWebhookEvent>(array.Count);
            var skipped = 0;
            foreach (var item in array)
            {
                if (item is not JObject obj)
                {
                    skipped++;
                    continue;
                }

                string? name = obj["event"]?.Type == JTokenType.String ? obj.Value<string>("event") : null;
                string? documentId = null;
                string? status = null;
                if (obj["data"] is JObject data)
                {
                    documentId = data["id"]?.Type == JTokenType.String ? data.Value<string>("id") : null;
                    status = data["status"]?.Type == JTokenType.String ? data.Value<string>("status") : null;
                }

                events.Add(new PandaDocWebhookEvent(name, documentId, status));
            }

            return new PandaDocWebhookBatch<PandaDocWebhookEvent>(events, skipped);
        }

        /// <summary>
        /// Reads each webhook event into a <see cref="PandaDocDocumentView"/>.
        /// Check <see cref="SignatureMatches"/> on the same bytes first.
        /// Fields the payload omits stay empty. A body that is not a JSON array throws <see cref="FormatException"/> and the message does not include the body.
        /// An element that is not an object is skipped and counted in <see cref="PandaDocWebhookBatch{T}.Skipped"/>.
        /// An event without a document id gets a <see cref="PandaDocWebhookUpdate.DedupKey"/> built from its position and a hash of the body,
        /// so two such events never share a key and a resend of the same body repeats it.
        /// </summary>
        public static PandaDocWebhookBatch<PandaDocWebhookUpdate> ReadDocumentUpdates(ReadOnlySpan<byte> body)
        {
            var array = ParseArray(body);
            var updates = new List<PandaDocWebhookUpdate>(array.Count);
            var skipped = 0;
            string? bodyHash = null;
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is not JObject obj)
                {
                    skipped++;
                    continue;
                }

                var name = obj["event"]?.Type == JTokenType.String ? obj.Value<string>("event") : null;
                var data = obj["data"] as JObject;
                var document = PandaDocDocumentView.FromData(data);
                string? fallback = null;
                if (string.IsNullOrWhiteSpace(document.Id))
                {
                    bodyHash ??= Convert.ToHexString(SHA256.HashData(body)[..FallbackHashBytes]).ToLowerInvariant();
                    fallback = "#" + index.ToString(CultureInfo.InvariantCulture) + ":" + bodyHash;
                }

                updates.Add(new PandaDocWebhookUpdate(name, document, fallback));
            }

            return new PandaDocWebhookBatch<PandaDocWebhookUpdate>(updates, skipped);
        }

        private static JArray ParseArray(ReadOnlySpan<byte> body)
        {
            JToken token;
            try
            {
                using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(body)))
                {
                    DateParseHandling = DateParseHandling.None
                };
                token = JToken.Load(reader);
            }
            catch (JsonException)
            {
                throw new FormatException("PandaDoc webhook body must be a JSON array.");
            }

            if (token is not JArray array)
            {
                throw new FormatException("PandaDoc webhook body must be a JSON array.");
            }

            return array;
        }

        private static string Segment(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }

            return value.Trim().Replace('|', '_').Replace('\r', '_').Replace('\n', '_');
        }

        private static Dictionary<string, WebhookSubscriptionTriggerEnum> BuildTriggers()
        {
            var names = new Dictionary<string, WebhookSubscriptionTriggerEnum>(StringComparer.Ordinal);
            foreach (var trigger in Enum.GetValues<WebhookSubscriptionTriggerEnum>())
            {
                var field = typeof(WebhookSubscriptionTriggerEnum).GetField(trigger.ToString());
                var member = field?.GetCustomAttribute<EnumMemberAttribute>();
                var wire = string.IsNullOrEmpty(member?.Value) ? trigger.ToString() : member.Value;
                names[wire] = trigger;
            }

            return names;
        }

    }

    /// <summary>
    /// Verifies webhook deliveries for one named subscription and recovers when its shared key stops verifying.
    /// <para>
    /// <see cref="PandaDocClient.EnsureWebhookSubscriptionAsync"/> on another replica can delete a same-name duplicate this process
    /// is verifying with; that key then never matches again, because PandaDoc signs with the survivor's key. On a mismatch,
    /// <see cref="VerifyAsync"/> calls <see cref="IPandaDocClient.FindWebhookSubscriptionAsync"/> for the survivor: among active subscriptions
    /// with this name and this <see cref="Url"/>, the lowest <c>uuid</c>. It takes that key and checks the same bytes again. A same-name
    /// subscription that is inactive or points elsewhere is never adopted; when none matches, the current key stays.
    /// At most one list runs at a time, and after a list the next waits <see cref="PandaDocClientOptions.WebhookKeyRefreshInterval"/>,
    /// so forged deliveries cannot turn into a stream of PandaDoc calls; a malformed or missing signature never lists.
    /// A list that failed before reaching PandaDoc, or that carries a retry-after, waits only that retry-after
    /// (<see cref="PandaDocClientOptions.BusyRetryAfter"/> when it has none), never longer than the interval.
    /// </para>
    /// Build one per subscription and keep it for the life of the process. It is safe to use from concurrent requests.
    /// </summary>
    public sealed class PandaDocWebhookKeyRing
    {

        private readonly IPandaDocClient _client;

        // Read once when the ring is built: the client's options are frozen, and the shared list must never fault on reading them.
        private readonly TimeSpan _refreshInterval;

        private readonly TimeSpan _busyRetryAfter;
        private readonly object _refreshGate = new object();
        // These four are read and written only under _refreshGate.
        private Task<Outcome>? _refresh;
        private long? _lastRefresh;
        private TimeSpan _hold;
        private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _lastFailure;
        private volatile Holder _current;

        /// <summary>Starts from the subscription and key <see cref="IPandaDocClient.EnsureWebhookSubscriptionAsync"/> returned.</summary>
        public PandaDocWebhookKeyRing(IPandaDocClient client, PandaDocWebhookSubscription subscription)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            var options = client.Options ?? throw new ArgumentException("The client has no options.", nameof(client));
            _refreshInterval = options.WebhookKeyRefreshInterval;
            _busyRetryAfter = options.BusyRetryAfter;
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            if (string.IsNullOrWhiteSpace(subscription.Name))
            {
                throw new ArgumentException("The subscription has no name to look up.", nameof(subscription));
            }

            Name = subscription.Name;
            Url = subscription.Url ?? throw new ArgumentException("The subscription has no URL to match.", nameof(subscription));
            _current = new Holder(subscription.Id, subscription.SharedKey);
        }

        /// <summary>The subscription name looked up on a mismatch.</summary>
        public string Name { get; }

        /// <summary>The delivery URL a survivor must have to be adopted.</summary>
        public Uri Url { get; }

        /// <summary>The subscription whose key is in use: the one passed in, or the survivor read after a mismatch.</summary>
        public Guid SubscriptionId => _current.Id;

        /// <summary>True once a key is known. A subscription returned without a key gets one on the first mismatch.</summary>
        public bool HasKey => _current.Key != null;

        /// <summary>
        /// True when <paramref name="signature"/> matches <paramref name="body"/> under the current key (see <see cref="PandaDocWebhooks.SignatureMatches"/>).
        /// On a mismatch with a well-formed signature, re-reads the survivor's key (rate-limited) and checks again with it.
        /// <para>
        /// The re-read is one shared list per ring, run with no caller's token, lane, correlation id, or activity, and bounded by the
        /// client's own timeouts. It runs in the interactive lane even when the caller is in <see cref="PandaDocLane.Background"/>.
        /// <paramref name="cancellationToken"/> stops only this caller's wait; it never cancels the list, so an aborted request
        /// cannot use up the <see cref="PandaDocClientOptions.WebhookKeyRefreshInterval"/>. Concurrent mismatches wait on the same list.
        /// </para>
        /// <para>
        /// A failed re-read throws, so a PandaDoc outage is not reported as a bad signature. Until the wait after it has passed, every
        /// later mismatch throws that same failure again instead of returning false.
        /// </para>
        /// </summary>
        public async Task<bool> VerifyAsync(ReadOnlyMemory<byte> body, string? signature, CancellationToken cancellationToken = default)
        {
            var seen = _current;
            if (seen.Key != null && PandaDocWebhooks.SignatureMatches(seen.Key, body.Span, signature))
            {
                return true;
            }

            if (!PandaDocWebhooks.IsWellFormedSignature(signature))
            {
                return false;
            }

            var fresh = await RefreshAsync(seen, cancellationToken).ConfigureAwait(false);
            return !ReferenceEquals(fresh, seen) && fresh.Key != null && !string.Equals(fresh.Key, seen.Key, StringComparison.Ordinal)
                && PandaDocWebhooks.SignatureMatches(fresh.Key, body.Span, signature);
        }

        private async Task<Holder> RefreshAsync(Holder seen, CancellationToken cancellationToken)
        {
            Task<Outcome> refresh;
            lock (_refreshGate)
            {
                if (!ReferenceEquals(_current, seen))
                {
                    // Another request refreshed after this one read the key.
                    return _current;
                }

                if (_refresh != null)
                {
                    refresh = _refresh;
                }
                else if (_lastRefresh != null && System.Diagnostics.Stopwatch.GetElapsedTime(_lastRefresh.Value) < _hold)
                {
                    _lastFailure?.Throw();
                    return seen;
                }
                else
                {
                    refresh = _refresh = StartList(seen);
                }
            }

            var outcome = await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            outcome.Failure?.Throw();
            return outcome.Fresh!;
        }

        /// <summary>
        /// Starts the shared list with the caller's execution context suppressed: the list belongs to every waiter, so it must not
        /// inherit one caller's background lane (which can fail it Busy for everyone), correlation id, or activity.
        /// Task.Run: the list starts outside the lock, and its completion (which takes the lock) cannot run before _refresh is set.
        /// </summary>
        private Task<Outcome> StartList(Holder seen)
        {
            if (ExecutionContext.IsFlowSuppressed())
            {
                return Task.Run(() => ListSurvivorAsync(seen));
            }

            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(() => ListSurvivorAsync(seen));
            }
        }

        /// <summary>The shared list. Never faults: a failure is returned, so a list every caller stopped waiting on is not left unobserved.</summary>
        private async Task<Outcome> ListSurvivorAsync(Holder seen)
        {
            Outcome outcome;
            var hold = _refreshInterval;
            try
            {
                // No caller's token: the client's attempt timeout and overall budget bound this call.
                var survivor = await _client.FindWebhookSubscriptionAsync(Name, Url, CancellationToken.None).ConfigureAwait(false);
                var next = seen;
                if (survivor != null && survivor.SharedKey != null
                    && (survivor.Id != seen.Id || !string.Equals(survivor.SharedKey, seen.Key, StringComparison.Ordinal)))
                {
                    next = new Holder(survivor.Id, survivor.SharedKey);
                }

                outcome = new Outcome(next, null);
            }
            catch (Exception ex)
            {
                outcome = new Outcome(null, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex));
                hold = FailureHold(ex, hold);
            }

            lock (_refreshGate)
            {
                if (outcome.Fresh != null)
                {
                    _current = outcome.Fresh;
                }

                _lastFailure = outcome.Failure;
                _hold = hold;
                _lastRefresh = System.Diagnostics.Stopwatch.GetTimestamp();
                _refresh = null;
            }

            return outcome;
        }

        /// <summary>
        /// How long a failed list is held before the next mismatch lists again. A failure PandaDoc answered (or may have) keeps the full
        /// interval. One that never reached PandaDoc, or that names a retry-after, is held for that retry-after
        /// (<see cref="PandaDocClientOptions.BusyRetryAfter"/> when it names none), capped at the interval.
        /// </summary>
        private TimeSpan FailureHold(Exception failure, TimeSpan interval)
        {
            var described = PandaDocOutcome.Describe(failure);
            if (described.Sent != false && described.RetryAfter == null)
            {
                return interval;
            }

            var wait = described.RetryAfter ?? _busyRetryAfter;
            return wait < interval ? wait : interval;
        }

        private sealed class Outcome
        {

            public Outcome(Holder? fresh, System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure)
            {
                Fresh = fresh;
                Failure = failure;
            }

            public Holder? Fresh { get; }

            public System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure { get; }

        }

        private sealed class Holder
        {

            public Holder(Guid id, string? key)
            {
                Id = id;
                Key = string.IsNullOrWhiteSpace(key) ? null : key;
            }

            public Guid Id { get; }

            public string? Key { get; }

        }

    }

    /// <summary>
    /// The events read from one webhook delivery, plus how many array elements were skipped because they were not objects.
    /// </summary>
    public sealed class PandaDocWebhookBatch<T> : IReadOnlyList<T>
    {

        private readonly List<T> _items;

        internal PandaDocWebhookBatch(List<T> items, int skipped)
        {
            _items = items;
            Skipped = skipped;
        }

        /// <summary>Array elements that were not JSON objects and were left out. Log this count; the elements themselves are not kept.</summary>
        public int Skipped { get; }

        /// <summary>The events that were read.</summary>
        public int Count => _items.Count;

        /// <summary>One event.</summary>
        public T this[int index] => _items[index];

        /// <inheritdoc />
        public IEnumerator<T> GetEnumerator()
        {
            return _items.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

    }

    /// <summary>One webhook event read into a document view.</summary>
    public readonly struct PandaDocWebhookUpdate
    {

        /// <summary>Wraps one event. <see cref="DedupKey"/> is <see cref="PandaDocWebhooks.DedupKey"/>.</summary>
        public PandaDocWebhookUpdate(string? name, PandaDocDocumentView document)
            : this(name, document, null)
        {
        }

        internal PandaDocWebhookUpdate(string? name, PandaDocDocumentView document, string? fallbackKey)
        {
            Event = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            Document = document ?? throw new ArgumentNullException(nameof(document));
            Trigger = PandaDocWebhooks.Classify(Event);
            Deleted = Trigger == WebhookSubscriptionTriggerEnum.DocumentDeleted;
            PdfReady = Trigger == WebhookSubscriptionTriggerEnum.DocumentCompletedPdfReady;
            DedupKey = PandaDocWebhooks.DedupKey(Event, Document);
            if (!string.IsNullOrEmpty(fallbackKey))
            {
                DedupKey += "|" + fallbackKey;
            }
        }

        /// <summary>The event name, trimmed, or null.</summary>
        public string? Event { get; }

        /// <summary>Null when <see cref="Event"/> is empty or not a known trigger. An unknown event does not throw.</summary>
        public WebhookSubscriptionTriggerEnum? Trigger { get; }

        /// <summary>True when the event is <c>document_deleted</c>.</summary>
        public bool Deleted { get; }

        /// <summary>True when the event is <c>document_completed_pdf_ready</c>. <c>document.completed</c> alone does not mean the PDF exists.</summary>
        public bool PdfReady { get; }

        /// <summary>
        /// See <see cref="PandaDocWebhooks.DedupKey"/>. For an event without a document id read by <see cref="PandaDocWebhooks.ReadDocumentUpdates"/>,
        /// the key also ends with the event's position and a hash of the delivery body.
        /// </summary>
        public string DedupKey { get; }

        /// <summary>The document fields the payload carried.</summary>
        public PandaDocDocumentView Document { get; }

    }

    public readonly struct PandaDocWebhookEvent
    {

        public PandaDocWebhookEvent(string? name, string? documentId, string? status)
        {
            Event = name;
            DocumentId = documentId;
            Status = status;
        }

        public string? Event { get; }

        public string? DocumentId { get; }

        public string? Status { get; }

    }

}
