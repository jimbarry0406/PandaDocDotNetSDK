using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>The result of <see cref="PandaDocClient.CreateAndSendDocumentAsync"/> and its file-upload sibling.</summary>
    public sealed class PandaDocSentDocument
    {

        internal PandaDocSentDocument(string documentId, DocumentCreateResponse created, PandaDocSendOnceResult send)
        {
            DocumentId = documentId;
            Created = created;
            Send = send;
        }

        /// <summary>The PandaDoc document id.</summary>
        public string DocumentId { get; }

        /// <summary>The create response. A repeated call with the same token returns the document the first call created.</summary>
        public DocumentCreateResponse Created { get; }

        /// <summary>The send result. <see cref="PandaDocSendOnceResult.AlreadySent"/> is true when an earlier call already sent it.</summary>
        public PandaDocSendOnceResult Send { get; }

        /// <summary>True when this call did not email anyone because the document had already been sent.</summary>
        public bool AlreadySent => Send.AlreadySent;

    }

    public partial class PandaDocClient
    {

        /// <summary>
        /// Creates a document from a template (or public file URL) once for <paramref name="token"/>, waits until PandaDoc finishes
        /// processing it, and sends it once. Safe to call again with the same token after any failure: an existing document is reused
        /// and a document that was already sent is not emailed again. The guarantee is per process; two processes racing with the same
        /// token at the same instant can still both create or both send (see "What Once means" in the README).
        /// </summary>
        /// <param name="draft">The template id or URL, recipients, tokens, metadata and tags.</param>
        /// <param name="token">8 to 128 letters, digits, underscores, or hyphens that identify this business action, such as an order id.</param>
        /// <param name="send">Subject, message, and other send settings. Null sends with PandaDoc's defaults.</param>
        /// <param name="cancellationToken">Cancels the flow. A create or send that already reached PandaDoc is held, so the next call finds it.</param>
        /// <exception cref="PandaDocWaitExpiredException">The document did not reach draft within <see cref="PandaDocClientOptions.DraftReadyWait"/>. Call again with the same token.</exception>
        /// <exception cref="PandaDocDocumentStoppedException">The document is at a status that can never be sent: a processing error, or, on a repeat call,
        /// a document that was already declined, voided, rejected, or deleted. <see cref="PandaDocDocumentStoppedException.Status"/> names it.</exception>
        public Task<PandaDocSentDocument> CreateAndSendDocumentAsync(PandaDocDocumentDraft draft, string token, DocumentSendRequest? send = null, CancellationToken cancellationToken = default)
        {
            if (draft == null)
            {
                throw new ArgumentNullException(nameof(draft));
            }

            var input = draft.BuildTemplate();
            return SendCreatedAsync(token, send, ct => CreateDocumentOnceAsync(input, token, ct), cancellationToken);
        }

        /// <summary>
        /// Uploads a file as a new document once for <paramref name="token"/>, waits until PandaDoc finishes processing it, and sends it once.
        /// The stream must be readable and seekable; it stays open. Safe to repeat with the same token.
        /// </summary>
        /// <param name="draft">Recipients, tokens, metadata and tags. A template id or URL is not allowed here.</param>
        /// <param name="content">The file content. Rewound before each attempt.</param>
        /// <param name="fileName">The file name sent to PandaDoc, such as <c>contract.pdf</c>. Only the last path segment is used.</param>
        /// <param name="token">8 to 128 letters, digits, underscores, or hyphens that identify this business action.</param>
        /// <param name="send">Subject, message, and other send settings. Null sends with PandaDoc's defaults.</param>
        /// <param name="cancellationToken">Cancels the flow.</param>
        public Task<PandaDocSentDocument> CreateAndSendDocumentFromFileAsync(PandaDocDocumentDraft draft, Stream content, string fileName, string token, DocumentSendRequest? send = null, CancellationToken cancellationToken = default)
        {
            if (draft == null)
            {
                throw new ArgumentNullException(nameof(draft));
            }

            var input = draft.BuildUpload(content, fileName, PandaDocContentTypes.GetMimeType(fileName));
            return SendCreatedAsync(token, send, ct => CreateDocumentFromUploadOnceAsync(input, token, ct), cancellationToken);
        }

        private async Task<PandaDocSentDocument> SendCreatedAsync(string token, DocumentSendRequest? send, Func<CancellationToken, Task<DocumentCreateResponse>> create, CancellationToken cancellationToken)
        {
            if (!IsRequestToken(token))
            {
                throw new ArgumentException("token must be 8 to 128 letters, digits, underscores, or hyphens.", nameof(token));
            }

            var created = await create(cancellationToken).ConfigureAwait(false);
            var documentId = created?.Id?.Trim();
            if (string.IsNullOrEmpty(documentId))
            {
                throw new PandaDocRejectedException("PandaDoc create returned a document without an id.");
            }

            await WaitUntilDocumentAsync(documentId, DocumentStatusEnum.DocumentDraft, Options.DraftReadyWait, cancellationToken).ConfigureAwait(false);
            var body = send ?? new DocumentSendRequest();
            var sent = await SendDocumentOnceAsync(new SendDocumentInput { DocumentId = documentId, Body = body }, cancellationToken).ConfigureAwait(false);
            return new PandaDocSentDocument(documentId, created!, sent);
        }

        /// <summary>
        /// Polls until the document reaches <paramref name="target"/> (or a later main-line status) and returns the typed view:
        /// a parsed status, UTC dates, and the document id. Polling is paced by the status endpoint's quota.
        /// For a document that stays out for days, subscribe to webhooks instead.
        /// </summary>
        /// <param name="documentId">The PandaDoc document id.</param>
        /// <param name="target">The status to wait for, such as <see cref="DocumentStatusEnum.DocumentDraft"/> after a create.</param>
        /// <param name="deadline">How long to poll. Null uses <see cref="PandaDocClientOptions.MaxStatusWait"/>. It cannot exceed that value.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <exception cref="PandaDocWaitExpiredException">The deadline passed first. <see cref="PandaDocWaitExpiredException.Status"/> is the last status seen.</exception>
        /// <exception cref="PandaDocDocumentStoppedException">The document reached a status that cannot continue toward the target.</exception>
        public async Task<PandaDocDocumentView> WaitForDocumentAsync(string documentId, DocumentStatusEnum target, TimeSpan? deadline = null, CancellationToken cancellationToken = default)
        {
            var status = await WaitUntilDocumentAsync(documentId, target, deadline ?? Options.MaxStatusWait, cancellationToken).ConfigureAwait(false);
            return PandaDocDocumentView.From(status);
        }

        /// <summary>Creates a signing link for the recipient with this email. The link lasts <see cref="PandaDocClientOptions.SigningLinkLifetime"/>.</summary>
        /// <param name="documentId">A sent document's id.</param>
        /// <param name="recipientEmail">The recipient's email address on the document.</param>
        /// <param name="cancellationToken">Cancels the call.</param>
        public Task<PandaDocSigningLink> CreateSigningLinkForEmailAsync(string documentId, string recipientEmail, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(recipientEmail))
            {
                throw new ArgumentException("A recipient email is required.", nameof(recipientEmail));
            }

            return CreateSigningLinkAsync(documentId, recipientEmail, null, cancellationToken);
        }

        /// <summary>Creates a signing link for the recipient with this PandaDoc recipient id. The link lasts <see cref="PandaDocClientOptions.SigningLinkLifetime"/>.</summary>
        /// <param name="documentId">A sent document's id.</param>
        /// <param name="recipientId">The recipient id from the document details.</param>
        /// <param name="cancellationToken">Cancels the call.</param>
        public Task<PandaDocSigningLink> CreateSigningLinkForRecipientAsync(string documentId, string recipientId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(recipientId))
            {
                throw new ArgumentException("A recipient id is required.", nameof(recipientId));
            }

            return CreateSigningLinkAsync(documentId, null, recipientId, cancellationToken);
        }

    }

}
