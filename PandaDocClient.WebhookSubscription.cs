using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        private readonly SemaphoreSlim _webhookSubscriptionGate = new(1, 1);

        /// <summary>
        /// Finds one webhook subscription by name. Creates it when it is missing, and patches the URL, active flag, triggers, and payload when they differ.
        /// A null trigger list uses <see cref="PandaDocWebhooks.TrackingTriggers"/>. A null payload uses <see cref="PandaDocWebhooks.TrackingPayload"/>.
        /// The desired active flag is true. This method does not call the shared-key rotate endpoint.
        /// The list endpoint returns one response. A name that is not in that response is created.
        /// A 2xx list with no item list throws <see cref="PandaDocApiException"/> (sent, GET) and creates nothing.
        /// Calls on this client run one at a time. The returned key is one PandaDoc already issued.
        /// <para>
        /// Across clients (replicas starting together) PandaDoc has no create-if-absent, so two callers can each see no match and each create.
        /// After a create this method waits <see cref="PandaDocClientOptions.WebhookSubscriptionSettleDelay"/>, lists again, and when more than
        /// one subscription has the name keeps the one with the lowest <c>uuid</c> (ordinal, lower-case <c>D</c> form; the list carries no
        /// creation time). It deletes the subscription it created when that one is not the survivor, and returns the survivor with its shared key.
        /// When the second list does not show its own create, it reads that create by id: a create another caller already deleted is never
        /// returned, and one the list has not caught up with still takes part. So every replica that sees all the creates converges on one
        /// subscription and one key.
        /// </para>
        /// <para>
        /// A replica whose second list ran before another's create was visible can still return its own subscription, and a later call on
        /// any replica deletes it as a duplicate. Its key then stops verifying deliveries. Verify through <see cref="PandaDocWebhookKeyRing"/>,
        /// which re-reads the survivor's key on a mismatch, and re-run this at each start-up rather than caching a key across deployments.
        /// </para>
        /// <para>
        /// Two or more existing subscriptions with the name are reduced to the survivor (the others deleted, a 404 read as already deleted)
        /// only when they agree on URL, active state, triggers, and payload. Matching configuration says nothing about which replica verifies
        /// with which key, so a replica holding a deleted duplicate's key recovers through <see cref="PandaDocWebhookKeyRing"/>. When any of them differs, this throws
        /// <see cref="PandaDocRejectedException"/> and changes nothing: which one is wanted is the caller's call.
        /// </para>
        /// <paramref name="url"/> must be absolute https (plain http only for localhost or a loopback address), with no user info and no fragment.
        /// </summary>
        public async Task<PandaDocWebhookSubscription> EnsureWebhookSubscriptionAsync(string name, Uri url, IReadOnlyCollection<WebhookSubscriptionTriggerEnum>? triggers = null, IReadOnlyCollection<WebhookSubscriptionPayloadEnum>? payload = null, CancellationToken cancellationToken = default)
        {
            await _webhookSubscriptionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await EnsureWebhookSubscriptionCoreAsync(name, url, triggers, payload, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    _webhookSubscriptionGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        internal void DisposeWebhookSubscriptionGate()
        {
            // Deliberately not disposed: disposing a SemaphoreSlim strands callers already waiting on it.
            // It never creates a wait handle here (only WaitAsync is used), so there is nothing to release.
        }

        private async Task<PandaDocWebhookSubscription> EnsureWebhookSubscriptionCoreAsync(string name, Uri url, IReadOnlyCollection<WebhookSubscriptionTriggerEnum>? triggers, IReadOnlyCollection<WebhookSubscriptionPayloadEnum>? payload, CancellationToken cancellationToken)
        {
            var subscriptionName = RequireSubscriptionName(name);
            var destination = RequireSubscriptionUrl(url);
            var desiredTriggers = CopyEnums(triggers, PandaDocWebhooks.TrackingTriggers, nameof(triggers));
            var desiredPayload = CopyEnums(payload, PandaDocWebhooks.TrackingPayload, nameof(payload), allowEmpty: true);
            var matches = await ListMatchesAsync(subscriptionName, cancellationToken).ConfigureAwait(false);
            if (matches.Count > 1)
            {
                var survivor = await ReduceDuplicatesAsync(subscriptionName, matches, null, cancellationToken).ConfigureAwait(false);
                matches = new List<WebhookSubscriptionItemResponse> { survivor };
            }

            if (matches.Count == 0)
            {
                var created = await CreateWebhookSubscriptionAsync(new CreateWebhookSubscriptionInput
                {
                    Body = new WebhookSubscriptionCreateRequest
                    {
                        Name = subscriptionName,
                        Url = destination.AbsoluteUri,
                        Active = true,
                        Triggers = desiredTriggers,
                        Payload = desiredPayload
                    }
                }, cancellationToken).ConfigureAwait(false);
                if (created?.Uuid == null || created.Uuid.Value == Guid.Empty)
                {
                    throw new PandaDocRejectedException("PandaDoc webhook subscription did not return an id.");
                }

                // Another client can have created the same name between our list and our create. Let their creates become visible,
                // then list again and keep one.
                var settle = Options.WebhookSubscriptionSettleDelay;
                if (settle > TimeSpan.Zero)
                {
                    await Task.Delay(settle, cancellationToken).ConfigureAwait(false);
                }

                var ownId = created.Uuid.Value;
                var after = await ListMatchesAsync(subscriptionName, cancellationToken).ConfigureAwait(false);
                if (after.FindIndex(item => item.Uuid == ownId) < 0)
                {
                    // The list does not show our create. Either it lags, or another caller already deleted ours for a lower survivor.
                    // Only a create that still exists takes part; a deleted one must never be returned, its key no longer verifies.
                    if (await StillExistsAsync(ownId, cancellationToken).ConfigureAwait(false))
                    {
                        after.Add(created);
                    }
                }

                if (after.Count == 0)
                {
                    throw new PandaDocRejectedException("PandaDoc webhook subscription '" + subscriptionName + "' was removed by another caller before its survivor was visible. Call again.");
                }

                var kept = after.Count == 1 ? after[0] : await ReduceDuplicatesAsync(subscriptionName, after, ownId, cancellationToken).ConfigureAwait(false);
                if (kept.Uuid == ownId)
                {
                    return ToSubscription(created, destination, created: true, updated: false, fallbackKey: kept.SharedKey);
                }

                matches = new List<WebhookSubscriptionItemResponse> { kept };
            }

            var current = matches[0];
            if (SameSubscription(current, destination, desiredTriggers, desiredPayload))
            {
                return ToSubscription(current, destination, created: false, updated: false, fallbackKey: current.SharedKey);
            }

            if (current.Uuid == null || current.Uuid.Value == Guid.Empty)
            {
                throw new PandaDocRejectedException("PandaDoc webhook subscription did not return an id.");
            }

            var updated = await UpdateWebhookSubscriptionAsync(new UpdateWebhookSubscriptionInput
            {
                WebhookSubscriptionId = current.Uuid.Value,
                Body = new WebhookSubscriptionUpdateRequest
                {
                    Name = subscriptionName,
                    Url = destination.AbsoluteUri,
                    Active = true,
                    Triggers = desiredTriggers,
                    Payload = desiredPayload
                }
            }, cancellationToken).ConfigureAwait(false);
            return ToSubscription(updated, destination, created: false, updated: true, fallbackKey: current.SharedKey);
        }

        private async Task<List<WebhookSubscriptionItemResponse>> ListMatchesAsync(string subscriptionName, CancellationToken cancellationToken)
        {
            var list = await ListWebhookSubscriptionsAsync(new ListWebhookSubscriptionsInput(), cancellationToken).ConfigureAwait(false);
            if (list?.Items == null)
            {
                // A 2xx with no item list says nothing about which names exist: creating here could add a second subscription.
                // The generated client returns a body only for 200. The body is left out: it can carry shared keys.
                var failure = new PandaDocApiException("PandaDoc answered the webhook subscription list without items.", (int)System.Net.HttpStatusCode.OK, null, new Dictionary<string, IEnumerable<string>>(), null);
                PandaDocOutcome.NoteMethod(failure, "GET");
                throw failure;
            }

            return Matches(list.Items, subscriptionName);
        }

        /// <summary>
        /// Picks the survivor among same-name subscriptions (lowest uuid) and deletes others.
        /// With <paramref name="ownCreate"/> set, only that one is deleted, and only when it is not the survivor; the others belong to other callers.
        /// With it null, every non-survivor is deleted, and only when all of them agree on configuration; otherwise this throws.
        /// </summary>
        private async Task<WebhookSubscriptionItemResponse> ReduceDuplicatesAsync(string subscriptionName, List<WebhookSubscriptionItemResponse> matches, Guid? ownCreate, CancellationToken cancellationToken)
        {
            WebhookSubscriptionItemResponse? survivor = null;
            foreach (var match in matches)
            {
                if (match.Uuid == null || match.Uuid.Value == Guid.Empty)
                {
                    throw new PandaDocRejectedException("PandaDoc has more than one webhook subscription named '" + subscriptionName + "', and one has no id.");
                }

                if (survivor == null || Lower(match.Uuid.Value, survivor.Uuid!.Value))
                {
                    survivor = match;
                }
            }

            if (ownCreate != null)
            {
                if (survivor!.Uuid!.Value != ownCreate.Value)
                {
                    await DeleteSubscriptionAsync(ownCreate.Value, cancellationToken).ConfigureAwait(false);
                }

                return survivor;
            }

            foreach (var match in matches)
            {
                if (!SameConfiguration(match, survivor!))
                {
                    throw new PandaDocRejectedException("PandaDoc has more than one webhook subscription named '" + subscriptionName + "', and they differ. Delete the ones you do not want.");
                }
            }

            foreach (var match in matches)
            {
                if (!ReferenceEquals(match, survivor))
                {
                    await DeleteSubscriptionAsync(match.Uuid!.Value, cancellationToken).ConfigureAwait(false);
                }
            }

            return survivor!;
        }

        private async Task<bool> StillExistsAsync(Guid id, CancellationToken cancellationToken)
        {
            try
            {
                var item = await GetWebhookSubscriptionAsync(new DetailsWebhookSubscriptionInput { WebhookSubscriptionId = id }, cancellationToken).ConfigureAwait(false);
                return item != null;
            }
            catch (PandaDocApiException ex) when (ex.StatusCode == (int)System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }
        }

        /// <summary>
        /// The survivor among active subscriptions named <paramref name="name"/> whose URL is <paramref name="url"/> (lowest <c>uuid</c>,
        /// the one <see cref="EnsureWebhookSubscriptionAsync"/> keeps), with its shared key read from the list or, when the list leaves
        /// it out, from the subscription itself. A same-name subscription that is inactive or points at another URL is ignored.
        /// Null when none matches. Deletes and changes nothing. <see cref="PandaDocWebhookKeyRing"/> calls this on a signature mismatch.
        /// </summary>
        public async Task<PandaDocWebhookSubscription?> FindWebhookSubscriptionAsync(string name, Uri url, CancellationToken cancellationToken = default)
        {
            var subscriptionName = RequireSubscriptionName(name);
            var destination = RequireSubscriptionUrl(url);
            var matches = await ListMatchesAsync(subscriptionName, cancellationToken).ConfigureAwait(false);
            WebhookSubscriptionItemResponse? survivor = null;
            foreach (var match in matches)
            {
                if (match.Uuid != null && match.Uuid.Value != Guid.Empty && IsActive(match) && SameUrl(match.Url, destination)
                    && (survivor == null || Lower(match.Uuid.Value, survivor.Uuid!.Value)))
                {
                    survivor = match;
                }
            }

            if (survivor == null)
            {
                return null;
            }

            var key = survivor.SharedKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                var details = await GetWebhookSubscriptionAsync(new DetailsWebhookSubscriptionInput { WebhookSubscriptionId = survivor.Uuid!.Value }, cancellationToken).ConfigureAwait(false);
                key = details?.SharedKey;
            }

            return ToSubscription(survivor, destination, created: false, updated: false, fallbackKey: key);
        }

        /// <summary>The survivor order: ordinal on the lower-case <c>D</c> form of the uuid.</summary>
        private static bool Lower(Guid a, Guid b)
        {
            return string.CompareOrdinal(a.ToString("D"), b.ToString("D")) < 0;
        }

        private async Task DeleteSubscriptionAsync(Guid id, CancellationToken cancellationToken)
        {
            try
            {
                await DeleteWebhookSubscriptionAsync(new DeleteWebhookSubscriptionInput { WebhookSubscriptionId = id }, cancellationToken).ConfigureAwait(false);
            }
            catch (PandaDocApiException ex) when (ex.StatusCode == (int)System.Net.HttpStatusCode.NotFound)
            {
                // Another client removed it first: the goal (one survivor) holds.
            }
        }

        private static bool SameConfiguration(WebhookSubscriptionItemResponse a, WebhookSubscriptionItemResponse b)
        {
            if (IsActive(a) != IsActive(b))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(a.Url) || !Uri.TryCreate(a.Url.Trim(), UriKind.Absolute, out var url) || !SameUrl(b.Url, url))
            {
                return false;
            }

            return SameSet(b.Triggers, Distinct(a.Triggers)) && SameSet(b.Payload, Distinct(a.Payload));
        }

        private static List<T> Distinct<T>(ICollection<T>? items) where T : struct, Enum
        {
            return items == null ? new List<T>() : new List<T>(new HashSet<T>(items));
        }

        private static string RequireSubscriptionName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("A webhook subscription name is required.", nameof(name));
            }

            var trimmed = name.Trim();
            if (trimmed.IndexOfAny(['\r', '\n']) >= 0)
            {
                throw new ArgumentException("A webhook subscription name cannot contain a line break.", nameof(name));
            }

            return trimmed;
        }

        private static Uri RequireSubscriptionUrl(Uri url)
        {
            if (url == null)
            {
                throw new ArgumentNullException(nameof(url));
            }

            PandaDocUrls.RequireSecure(url, nameof(url), "A webhook subscription URL");

            if (!string.IsNullOrEmpty(url.UserInfo))
            {
                throw new ArgumentException("A webhook subscription URL cannot include user info.", nameof(url));
            }

            if (!string.IsNullOrEmpty(url.Fragment))
            {
                throw new ArgumentException("A webhook subscription URL cannot include a fragment.", nameof(url));
            }

            return url;
        }

        private static List<T> CopyEnums<T>(IReadOnlyCollection<T>? requested, IReadOnlyList<T> fallback, string paramName, bool allowEmpty = false) where T : struct, Enum
        {
            var source = requested ?? (IReadOnlyCollection<T>)fallback;
            if (!allowEmpty && source.Count == 0)
            {
                throw new ArgumentException("At least one webhook trigger is required.", paramName);
            }

            var copy = new List<T>(source.Count);
            var seen = new HashSet<T>();
            foreach (var item in source)
            {
                if (!Enum.IsDefined(item))
                {
                    throw new ArgumentException("A webhook value is not a known PandaDoc value.", paramName);
                }

                if (seen.Add(item))
                {
                    copy.Add(item);
                }
            }

            if (!allowEmpty && copy.Count == 0)
            {
                throw new ArgumentException("At least one webhook trigger is required.", paramName);
            }

            return copy;
        }

        private static List<WebhookSubscriptionItemResponse> Matches(IEnumerable<WebhookSubscriptionItemResponse> items, string name)
        {
            var matches = new List<WebhookSubscriptionItemResponse>();
            foreach (var item in items)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Name))
                {
                    continue;
                }

                if (string.Equals(item.Name.Trim(), name, StringComparison.Ordinal))
                {
                    matches.Add(item);
                }
            }

            return matches;
        }

        private static bool SameSubscription(WebhookSubscriptionItemResponse current, Uri destination, List<WebhookSubscriptionTriggerEnum> triggers, List<WebhookSubscriptionPayloadEnum> payload)
        {
            return IsActive(current)
                && SameUrl(current.Url, destination)
                && SameSet(current.Triggers, triggers)
                && SameSet(current.Payload, payload);
        }

        private static bool IsActive(WebhookSubscriptionItemResponse current)
        {
            if (current.Active == false)
            {
                return false;
            }

            return current.Active == true || current.Status == WebhookSubscriptionStatusEnum.ACTIVE;
        }

        private static bool SameUrl(string? stored, Uri destination)
        {
            if (string.IsNullOrWhiteSpace(stored) || !Uri.TryCreate(stored.Trim(), UriKind.Absolute, out var parsed))
            {
                return false;
            }

            return string.Equals(Canonical(parsed), Canonical(destination), StringComparison.Ordinal);
        }

        private static string Canonical(Uri uri)
        {
            var builder = new UriBuilder(uri)
            {
                Scheme = uri.Scheme.ToLowerInvariant(),
                Host = uri.Host.ToLowerInvariant(),
                Port = uri.IsDefaultPort ? -1 : uri.Port,
                Fragment = ""
            };
            var path = builder.Path;
            if (path.Length > 1)
            {
                builder.Path = path.TrimEnd('/');
            }

            return builder.Uri.AbsoluteUri;
        }

        private static bool SameSet<T>(ICollection<T>? current, List<T> desired) where T : struct, Enum
        {
            var actual = current == null ? new HashSet<T>() : new HashSet<T>(current);
            if (actual.Count != desired.Count)
            {
                return false;
            }

            foreach (var item in desired)
            {
                if (!actual.Contains(item))
                {
                    return false;
                }
            }

            return true;
        }

        private static PandaDocWebhookSubscription ToSubscription(WebhookSubscriptionItemResponse? item, Uri destination, bool created, bool updated, string? fallbackKey)
        {
            if (item == null || item.Uuid == null || item.Uuid.Value == Guid.Empty)
            {
                throw new PandaDocRejectedException("PandaDoc webhook subscription did not return an id.");
            }

            var key = string.IsNullOrWhiteSpace(item.SharedKey) ? fallbackKey : item.SharedKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                key = null;
            }

            return new PandaDocWebhookSubscription(item.Uuid.Value, item.Name?.Trim() ?? "", destination, created, updated, key);
        }

    }

    /// <summary>
    /// One webhook subscription kept by <see cref="PandaDocClient.EnsureWebhookSubscriptionAsync"/>.
    /// <see cref="SharedKey"/> is a secret. <see cref="ToString"/> does not include it.
    /// </summary>
    public sealed class PandaDocWebhookSubscription
    {

        internal PandaDocWebhookSubscription(Guid id, string name, Uri url, bool created, bool updated, string? sharedKey)
        {
            Id = id;
            Name = name;
            Url = url;
            Created = created;
            Updated = updated;
            SharedKey = sharedKey;
        }

        public Guid Id { get; }

        public string Name { get; }

        public Uri Url { get; }

        public bool Created { get; }

        public bool Updated { get; }

        public string? SharedKey { get; }

        public override string ToString()
        {
            return "PandaDoc webhook subscription " + Id.ToString("D");
        }

    }

}
