using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Document calls on one connected workspace, by <see cref="PandaDocDocumentRef"/>. An application test fakes this.
    /// Other generated methods stay on string ids on <see cref="Client"/>: call <see cref="Ensure"/> and pass <see cref="PandaDocDocumentRef.DocumentId"/>.
    /// Implementations do not change the inputs they are given.
    /// </summary>
    public interface IPandaDocWorkspaceFlow
    {

        /// <summary>The PandaDoc workspace id.</summary>
        string WorkspaceId { get; }

        /// <summary>The host's log label. It is not sent.</summary>
        string Name { get; }

        /// <summary>The string-id client for generated calls, bound to this workspace's credential.</summary>
        IPandaDocClient Client { get; }

        /// <summary>Throws <see cref="ArgumentException"/> before any HTTP when the ref belongs to another workspace.</summary>
        void Ensure(PandaDocDocumentRef document);

        /// <summary>Creates a document once per token and returns a ref in this workspace.</summary>
        Task<PandaDocCreatedDocument> CreateDocumentOnceAsync(CreateDocumentInput input, string token, CancellationToken cancellationToken = default);

        /// <summary>Creates a document from an upload once per token and returns a ref in this workspace.</summary>
        Task<PandaDocCreatedDocument> CreateDocumentFromUploadOnceAsync(CreateDocumentFromUploadInput input, string token, CancellationToken cancellationToken = default);

        /// <summary>Creates a document from a markdown upload once per token and returns a ref in this workspace.</summary>
        Task<PandaDocCreatedDocument> CreateDocumentFromMarkdownUploadOnceAsync(CreateDocumentFromMarkdownUploadInput input, string token, CancellationToken cancellationToken = default);

        /// <summary>Sends the document once.</summary>
        Task<PandaDocSendOnceResult> SendDocumentOnceAsync(PandaDocDocumentRef document, SendDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Sends one manual reminder.</summary>
        Task<DocumentSendManualReminderResponse> CreateManualReminderOnceAsync(PandaDocDocumentRef document, CreateManualReminderInput input, CancellationToken cancellationToken = default);

        /// <summary>Polls until the document reaches the target status or the deadline passes.</summary>
        Task<DocumentStatusResponse> WaitUntilDocumentAsync(PandaDocDocumentRef document, DocumentStatusEnum target, TimeSpan deadline, CancellationToken cancellationToken = default);

        /// <summary>Reads the document report view.</summary>
        Task<PandaDocDocumentView> ReadDocumentViewAsync(PandaDocDocumentRef document, CancellationToken cancellationToken = default);

        /// <summary>Reads report views for documents in this workspace.</summary>
        IAsyncEnumerable<PandaDocDocumentView> EnrichDocumentsAsync(IReadOnlyList<PandaDocDocumentRef> documents, CancellationToken cancellationToken = default);

        /// <summary>Creates a recipient signing link.</summary>
        Task<PandaDocSigningLink> CreateSigningLinkAsync(PandaDocDocumentRef document, string? recipientEmail, string? recipientId, CancellationToken cancellationToken = default);

        /// <summary>Reads document details.</summary>
        Task<DocumentDetailsResponse> DetailsDocumentAsync(PandaDocDocumentRef document, CancellationToken cancellationToken = default);

        /// <summary>Streams the document PDF.</summary>
        Task<PandaDocFile> DownloadDocumentStreamAsync(PandaDocDocumentRef document, DownloadDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Streams the protected document PDF.</summary>
        Task<PandaDocFile> DownloadProtectedDocumentStreamAsync(PandaDocDocumentRef document, DownloadProtectedDocumentInput input, CancellationToken cancellationToken = default);

        /// <summary>Streams one document attachment.</summary>
        Task<PandaDocFile> DownloadDocumentAttachmentStreamAsync(PandaDocDocumentRef document, DownloadDocumentAttachmentInput input, CancellationToken cancellationToken = default);

    }

}
