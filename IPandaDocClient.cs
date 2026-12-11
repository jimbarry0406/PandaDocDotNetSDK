using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Every PandaDoc operation (generated, one input object per call) plus the document lifecycle in <see cref="IPandaDocDocumentFlow"/>.
    /// Register it with <c>AddPandaDocClient</c> and share one instance across the app.
    /// </summary>
    public partial interface IPandaDocClient : IPandaDocDocumentFlow, IDisposable
    {

        /// <summary>The validated, frozen options this client uses.</summary>
        PandaDocClientOptions Options { get; }

        /// <summary>Lists one page of documents filtered by <c>metadata_{key}</c> values.</summary>
        Task<DocumentListResponse> ListDocumentsByMetadataAsync(ListDocumentsInput input, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default);

        /// <summary>Walks webhook deliveries since a time up to <paramref name="to"/> (pinned to now when null), from <paramref name="startPage"/> (default 1). By default only failed deliveries. Resume with the same <paramref name="to"/>.</summary>
        IAsyncEnumerable<WebhookEventItemResponse> EnumerateWebhookEventsAsync(DateTimeOffset since, DateTimeOffset? to = null, bool failuresOnly = true, int startPage = 1, CancellationToken cancellationToken = default);

        /// <summary>Creates or updates one webhook subscription by name. The shared key is not rotated.</summary>
        Task<PandaDocWebhookSubscription> EnsureWebhookSubscriptionAsync(string name, Uri url, IReadOnlyCollection<WebhookSubscriptionTriggerEnum>? triggers = null, IReadOnlyCollection<WebhookSubscriptionPayloadEnum>? payload = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// The active subscription named <paramref name="name"/> at <paramref name="url"/> that ensure keeps (lowest <c>uuid</c>), with its shared key, or null.
        /// Deletes and changes nothing. Used by <see cref="PandaDocWebhookKeyRing"/>.
        /// </summary>
        Task<PandaDocWebhookSubscription?> FindWebhookSubscriptionAsync(string name, Uri url, CancellationToken cancellationToken = default);

        /// <summary>Creates a signing link. Pass exactly one of the email or the recipient id.</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        Task<PandaDocSigningLink> CreateSigningLinkAsync(string documentId, string? recipientEmail, string? recipientId, CancellationToken cancellationToken = default);

    }

}
