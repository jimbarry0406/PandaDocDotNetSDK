using System;
using System.Threading;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// The caller's token cancelled a PandaDoc call. <see cref="Sent"/> says whether a request may already have reached PandaDoc,
    /// mirroring <see cref="PandaDocTimeoutException.Sent"/>: when it is true a create or send may have happened, so repeat it only through the
    /// once-methods, which look for the first result.
    /// <see cref="HttpClient"/> may wrap this in a <see cref="TaskCanceledException"/>; use <see cref="Find"/> to read it from any cancellation.
    /// </summary>
    public class PandaDocCanceledException : OperationCanceledException
    {

        /// <summary>Creates the exception.</summary>
        /// <param name="message">What was cancelled.</param>
        /// <param name="sent">True when a request had already been handed to the network and was not refused with HTTP 429.</param>
        /// <param name="innerException">The cancellation that was observed, if any.</param>
        /// <param name="token">The token that was cancelled.</param>
        public PandaDocCanceledException(string? message, bool sent, Exception? innerException = null, CancellationToken token = default)
            : base(message ?? "", innerException, token)
        {
            Sent = sent;
        }

        /// <summary>
        /// True when a request had already been handed to the network and PandaDoc may have acted on it.
        /// False when nothing was sent, or every send was refused with HTTP 429.
        /// </summary>
        public bool Sent { get; }

        /// <summary>
        /// Returns <paramref name="exception"/> or the first exception in its inner chain that is a <see cref="PandaDocCanceledException"/>, or null.
        /// </summary>
        public static PandaDocCanceledException? Find(Exception? exception)
        {
            for (var depth = 0; exception != null && depth < MaxInnerDepth; depth++)
            {
                if (exception is PandaDocCanceledException canceled)
                {
                    return canceled;
                }

                exception = exception.InnerException;
            }

            return null;
        }

        // A language clamp: stops a cyclic or pathological inner-exception chain.
        private const int MaxInnerDepth = 16;

    }

}
