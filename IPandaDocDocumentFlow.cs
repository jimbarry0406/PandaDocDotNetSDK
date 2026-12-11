using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// The document lifecycle an application uses: create once, wait, send once, read, sign, download, and walk changes.
    /// Inject this (it is registered by <c>AddPandaDocClient</c>) and fake it in application tests.
    /// <see cref="IPandaDocClient"/> extends it with every generated PandaDoc operation.
    /// For a connected workspace, <c>IPandaDocWorkspaceFlow</c> is the same lifecycle keyed by a document reference.
    /// </summary>
    public interface IPandaDocDocumentFlow
    {

        /// <summary>Creates a document from a template or URL once for <paramref name="token"/>. A repeat call returns the first document.</summary>
        Task<DocumentCreateResponse> CreateDocumentOnceAsync(CreateDocumentInput input, string token, CancellationToken cancellationToken = default);

        /// <summary>Creates a document from a file once for <paramref name="token"/>. The stream must be readable and seekable.</summary>
        Task<DocumentCreateResponse> CreateDocumentFromUploadOnceAsync(CreateDocumentFromUploadInput input, string token, CancellationToken cancellationToken = default);

        /// <summary>Creates a document from markdown once for <paramref name="token"/>. The stream must be readable and seekable.</summary>
        Task<DocumentCreateResponse> CreateDocumentFromMarkdownUploadOnceAsync(CreateDocumentFromMarkdownUploadInput input, string token, CancellationToken cancellationToken = default);

        /// <summary>Creates, waits for draft, and sends in one call that is safe to repeat with the same token within this process.</summary>
        Task<PandaDocSentDocument> CreateAndSendDocumentAsync(PandaDocDocumentDraft draft, string token, DocumentSendRequest? send = null, CancellationToken cancellationToken = default);

        /// <summary>Uploads a file, waits for draft, and sends in one call that is safe to repeat with the same token within this process.</summary>
        Task<PandaDocSentDocument> CreateAndSendDocumentFromFileAsync(PandaDocDocumentDraft draft, Stream content, string fileName, string token, DocumentSendRequest? send = null, CancellationToken cancellationToken = default);

        /// <summary>Sends a draft document. A document that was already sent is returned with <see cref="PandaDocSendOnceResult.AlreadySent"/>.</summary>
        Task<PandaDocSendOnceResult> SendDocumentOnceAsync(SendDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Sends one manual reminder. An uncertain earlier reminder blocks another for <see cref="PandaDocClientOptions.SendHoldFor"/>.</summary>
        Task<DocumentSendManualReminderResponse> CreateManualReminderOnceAsync(CreateManualReminderInput input, CancellationToken cancellationToken = default);

        /// <summary>Polls until the document reaches <paramref name="target"/> and returns the raw status response.</summary>
        Task<DocumentStatusResponse> WaitUntilDocumentAsync(string documentId, DocumentStatusEnum target, TimeSpan deadline, CancellationToken cancellationToken = default);

        /// <summary>Polls until the document reaches <paramref name="target"/> and returns the typed view.</summary>
        Task<PandaDocDocumentView> WaitForDocumentAsync(string documentId, DocumentStatusEnum target, TimeSpan? deadline = null, CancellationToken cancellationToken = default);

        /// <summary>Loads details and returns the typed view: recipients, fields, totals, metadata, and UTC dates.</summary>
        Task<PandaDocDocumentView> ReadDocumentViewAsync(string documentId, CancellationToken cancellationToken = default);

        /// <summary>Loads details for ids you already have, on the background lane, in input order.</summary>
        IAsyncEnumerable<PandaDocDocumentView> EnrichDocumentsAsync(IReadOnlyList<string> documentIds, CancellationToken cancellationToken = default);

        /// <summary>Walks every document page by page. Filter by metadata and status.</summary>
        IAsyncEnumerable<DocumentListItem> EnumerateDocumentsAsync(ListDocumentsInput? input, IReadOnlyDictionary<string, string>? metadata = null, DocumentStatusEnum? status = null, CancellationToken cancellationToken = default);

        /// <summary>Walks documents modified since a stored cursor, in modified order. Resume a stopped walk with <see cref="PandaDocPageLimitException.ModifiedSince"/> and <see cref="PandaDocPageLimitException.ResumePage"/>.</summary>
        IAsyncEnumerable<DocumentListItem> EnumerateDocumentChangesAsync(DateTimeOffset modifiedSince, int startPage = 1, IReadOnlyDictionary<string, string>? metadata = null, DocumentStatusEnum? status = null, CancellationToken cancellationToken = default);

        /// <summary>Creates a signing link for the recipient with this email.</summary>
        Task<PandaDocSigningLink> CreateSigningLinkForEmailAsync(string documentId, string recipientEmail, CancellationToken cancellationToken = default);

        /// <summary>Creates a signing link for the recipient with this recipient id.</summary>
        Task<PandaDocSigningLink> CreateSigningLinkForRecipientAsync(string documentId, string recipientId, CancellationToken cancellationToken = default);

        /// <summary>Loads the raw document details.</summary>
        Task<DocumentDetailsResponse> GetDocumentAsync(string documentId, CancellationToken cancellationToken = default);

        /// <summary>Loads the raw document status.</summary>
        Task<DocumentStatusResponse> GetDocumentStatusAsync(string documentId, CancellationToken cancellationToken = default);

        /// <summary>Loads the raw document details.</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        Task<DocumentDetailsResponse> DetailsDocumentAsync(DetailsDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Streams the document PDF. Dispose the result.</summary>
        Task<PandaDocFile> DownloadDocumentStreamAsync(DownloadDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Streams the completed document PDF with its certificate. Dispose the result.</summary>
        Task<PandaDocFile> DownloadProtectedDocumentStreamAsync(DownloadProtectedDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Streams one document attachment. Dispose the result.</summary>
        Task<PandaDocFile> DownloadDocumentAttachmentStreamAsync(DownloadDocumentAttachmentInput input, CancellationToken cancellationToken = default);

    }

}
