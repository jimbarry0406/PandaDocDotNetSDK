using System;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Base type for every failure the SDK raises about a PandaDoc call: HTTP errors (<see cref="PandaDocApiException"/>),
    /// local refusals, timeouts, waits, and rejected preconditions. Catch this to handle any PandaDoc failure in one place.
    /// <see cref="Outcome"/> classifies it the same way <see cref="PandaDocOutcome.Describe"/> does.
    /// Argument mistakes still throw <see cref="ArgumentException"/>, and calling an API in the wrong state still throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public abstract class PandaDocException : Exception
    {

        protected PandaDocException(string? message, Exception? innerException = null)
            : base(message ?? "", innerException)
        {
        }

        /// <summary>Kind, HTTP status, retry delay, and whether the request reached PandaDoc.</summary>
        public PandaDocOutcome Outcome => PandaDocOutcome.Describe(this);

        /// <summary>
        /// True when the same call can be made again later without changing it: busy, paused, or rate limited; or a server error,
        /// timeout, or connection failure on a call that never reached PandaDoc or is idempotent (GET, HEAD, PUT, DELETE, OPTIONS).
        /// A POST or PATCH that may have reached PandaDoc is never retryable here. See <see cref="PandaDocOutcome.IsRetryable"/>.
        /// Wait <see cref="PandaDocOutcome.RetryAfter"/> first when it is set.
        /// </summary>
        public bool IsRetryable => Outcome.IsRetryable;

    }

    /// <summary>
    /// PandaDoc returned something the SDK cannot act on, or a precondition for a safe call was not met:
    /// a document that is not ready to send, an OAuth redirect whose state does not match, a full hold map, or a response with no id.
    /// The work described in <see cref="Exception.Message"/> was not completed.
    /// </summary>
    public class PandaDocRejectedException : PandaDocException
    {

        public PandaDocRejectedException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }

    }

    /// <summary>
    /// The local queue for this process is full, or the call would miss the published quota
    /// before its deadline. The work was not sent. Wait <see cref="RetryAfter"/> and try again.
    /// </summary>
    public class PandaDocBusyException : PandaDocException
    {

        public PandaDocBusyException(TimeSpan retryAfter)
            : this(retryAfter, "PandaDoc is already at the local limit for this endpoint. Retry after " + retryAfter + ".")
        {
        }

        public PandaDocBusyException(TimeSpan retryAfter, string message)
            : base(message ?? "")
        {
            RetryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
        }

        public TimeSpan RetryAfter { get; }

    }

    /// <summary>
    /// Recent calls failed because PandaDoc was unreachable or returning server errors.
    /// New calls are paused so they do not pile on. Wait <see cref="RetryAfter"/> and try again.
    /// One probe call is allowed through when the pause ends.
    /// </summary>
    public class PandaDocUnavailableException : PandaDocException
    {

        public PandaDocUnavailableException(TimeSpan retryAfter)
            : base("PandaDoc is failing. New calls are paused. Retry after " + retryAfter + ".")
        {
            RetryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
        }

        public TimeSpan RetryAfter { get; }

    }

    /// <summary>
    /// The attempt or the overall budget elapsed.
    /// <see cref="Sent"/> is false when this attempt had not reached the network yet.
    /// </summary>
    public class PandaDocTimeoutException : PandaDocException
    {

        public PandaDocTimeoutException(string message, bool sent, Exception? inner = null)
            : base(message ?? "", inner)
        {
            Sent = sent;
        }

        public bool Sent { get; }

    }

    /// <summary>
    /// The document reached a status that will not continue toward the one the caller asked for.
    /// </summary>
    public class PandaDocDocumentStoppedException : PandaDocException
    {

        public PandaDocDocumentStoppedException(string? status)
            : base("PandaDoc document stopped at " + (string.IsNullOrEmpty(status) ? "an empty status" : status) + ".")
        {
            Status = status;
        }

        public string? Status { get; }

    }

    /// <summary>
    /// The document did not reach the requested status before the deadline.
    /// </summary>
    public class PandaDocWaitExpiredException : PandaDocException
    {

        public PandaDocWaitExpiredException(string? status)
            : base("PandaDoc document did not reach the requested status before the deadline.")
        {
            Status = status;
        }

        public string? Status { get; }

    }

    /// <summary>
    /// A document change walk filled every configured page and stopped.
    /// Rows already returned are final. Resume by passing <see cref="ModifiedSince"/> and <see cref="ResumePage"/> to the same walk.
    /// <see cref="ModifiedSince"/> is where the walk had reached, ready to pass back (the overlap is subtracted again by the walk).
    /// Keep your own stored cursor unchanged until a walk finishes.
    /// <see cref="PandaDocOutcome.Describe"/> reports this as <see cref="PandaDocOutcomeKind.Incomplete"/>.
    /// </summary>
    public class PandaDocPageLimitException : PandaDocException
    {

        public PandaDocPageLimitException(DateTimeOffset modifiedSince, int resumePage)
            : base("PandaDoc stopped after a full page run. Resume at page " + resumePage + ". Rows already returned are final.")
        {
            ModifiedSince = modifiedSince;
            ResumePage = resumePage;
        }

        /// <summary>A paged list (not a change walk) filled its page cap. <see cref="ModifiedSince"/> is null; <see cref="ResumePage"/> is the next page.</summary>
        public PandaDocPageLimitException(string message, int resumePage)
            : base(message)
        {
            ResumePage = resumePage;
        }

        /// <summary>
        /// A webhook event walk filled its page cap. <see cref="ResumeTo"/> is the upper bound the walk pinned; pass it back as <c>to</c>
        /// with <see cref="ResumePage"/> as <c>startPage</c>. <paramref name="innerException"/> is the page-cap failure this wraps.
        /// </summary>
        public PandaDocPageLimitException(string message, int resumePage, DateTimeOffset resumeTo, Exception? innerException)
            : base(message, innerException)
        {
            ResumePage = resumePage;
            ResumeTo = resumeTo;
        }

        /// <summary>For a change walk, the bound to pass back with <see cref="ResumePage"/>. Null for other paged lists.</summary>
        public DateTimeOffset? ModifiedSince { get; }

        /// <summary>
        /// For <see cref="PandaDocClient.EnumerateWebhookEventsAsync"/>, the pinned upper bound to pass back as <c>to</c> with <see cref="ResumePage"/>,
        /// so the resumed pages cover the same set. Null for other paged lists.
        /// </summary>
        public DateTimeOffset? ResumeTo { get; }

        public int ResumePage { get; }

    }

}
