namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Names of the retry policies applied to every call.
    /// A call uses one class. Change that class's <see cref="PandaDocRetryPolicy.MaxAttempts"/>
    /// to change every endpoint in the class, or add a <see cref="PandaDocRetryRule"/> for one path.
    /// </summary>
    public static class PandaDocRetryClass
    {

        /// <summary>GET and HEAD calls. Safe to repeat.</summary>
        public const string Read = "read";

        /// <summary>POST, PUT, and PATCH calls that create or change data. Transient failures are not retried. A 429 still is.</summary>
        public const string Write = "write";

        /// <summary>DELETE calls. Repeating a delete is safe.</summary>
        public const string Delete = "delete";

        /// <summary>Multipart uploads. Large bodies are sent once unless they fit in the retry buffer.</summary>
        public const string Upload = "upload";

        /// <summary>File downloads. The attempt timeout also covers reading the body.</summary>
        public const string Download = "download";

        /// <summary>Reads that can return 409 while PandaDoc is still preparing a document.</summary>
        public const string Processing = "processing";

        /// <summary>Send, reminder, editing session, OAuth code exchange, and deactivate. Transient failures are not retried. A 429 still is.</summary>
        public const string Once = "once";

    }

}
