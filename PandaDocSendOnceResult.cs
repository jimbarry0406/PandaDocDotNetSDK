namespace PandaDocDotNetSDK
{

    /// <summary>
    /// The outcome of <c>SendDocumentOnceAsync</c>.
    /// <see cref="AlreadySent"/> means the document was already emailed, so this call did not send again.
    /// </summary>
    public sealed class PandaDocSendOnceResult
    {

        public DocumentSendResponse? Response { get; init; }

        public string? Status { get; init; }

        public bool AlreadySent { get; init; }

    }

}
