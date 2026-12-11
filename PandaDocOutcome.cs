using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;

namespace PandaDocDotNetSDK
{

    public enum PandaDocOutcomeKind
    {

        Busy,
        Unavailable,
        TimedOut,
        Cancelled,
        Rejected,
        RateLimited,
        Validation,
        Unauthorized,
        Forbidden,
        NotFound,
        Conflict,
        Server,
        Transport,
        Succeeded,
        Other,

        /// <summary>A walk stopped because it filled the configured page cap. Resume it. The document was not rejected.</summary>
        Incomplete

    }

    public sealed class PandaDocOutcome
    {

        private PandaDocOutcome(PandaDocOutcomeKind kind, TimeSpan? retryAfter, int? statusCode, bool? sent, string detail, Exception exception)
        {
            Kind = kind;
            RetryAfter = retryAfter;
            StatusCode = statusCode;
            Sent = sent;
            Detail = detail ?? "";
            Exception = exception;
        }

        public PandaDocOutcomeKind Kind { get; }

        public TimeSpan? RetryAfter { get; }

        public int? StatusCode { get; }

        public bool? Sent { get; }

        public string Detail { get; }

        public Exception Exception { get; }

        /// <summary>
        /// True when the same call can be made again without changing it: <see cref="PandaDocOutcomeKind.Busy"/>,
        /// <see cref="PandaDocOutcomeKind.Unavailable"/>, <see cref="PandaDocOutcomeKind.RateLimited"/>, and a <see cref="PandaDocOutcomeKind.Server"/>,
        /// <see cref="PandaDocOutcomeKind.Transport"/>, or <see cref="PandaDocOutcomeKind.TimedOut"/> failure that either never reached PandaDoc or was an idempotent call.
        /// A server error (HTTP 408, 500, 502, 503, or 504) is retryable only for a call known to be idempotent (GET, HEAD, PUT, DELETE, OPTIONS).
        /// A POST or PATCH, or a call whose method is unknown, that drew one or timed out after it was sent is not retryable here:
        /// PandaDoc may have acted on it. Repeat a create, send, or reminder through the once-methods, which find the first result.
        /// </summary>
        public bool IsRetryable => Kind switch
        {
            PandaDocOutcomeKind.Busy => true,
            PandaDocOutcomeKind.Unavailable => true,
            PandaDocOutcomeKind.RateLimited => true,
            PandaDocOutcomeKind.Server => !IsNonIdempotentWrite(Exception) && IsIdempotentMethod(Exception),
            PandaDocOutcomeKind.Transport => Sent == false || (IsIdempotentMethod(Exception) && !IsNonIdempotentWrite(Exception)),
            PandaDocOutcomeKind.TimedOut => Sent == false || (IsIdempotentMethod(Exception) && !IsNonIdempotentWrite(Exception)),
            _ => false
        };

        public static PandaDocOutcome Describe(Exception exception)
        {
            if (exception == null)
            {
                throw new ArgumentNullException(nameof(exception));
            }

            var detail = exception.Message ?? "";
            switch (exception)
            {
                case PandaDocBusyException busy:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Busy, busy.RetryAfter, null, false, detail, exception);
                case PandaDocUnavailableException unavailable:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Unavailable, unavailable.RetryAfter, null, false, detail, exception);
                case PandaDocTimeoutException timeout:
                    return new PandaDocOutcome(PandaDocOutcomeKind.TimedOut, null, null, timeout.Sent, detail, exception);
                case TimeoutException:
                    return new PandaDocOutcome(PandaDocOutcomeKind.TimedOut, null, null, null, detail, exception);
                case PandaDocWaitExpiredException:
                    return new PandaDocOutcome(PandaDocOutcomeKind.TimedOut, null, null, false, detail, exception);
                case PandaDocDocumentStoppedException:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Rejected, null, null, false, detail, exception);
                case PandaDocCanceledException canceled:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Cancelled, null, null, canceled.Sent, detail, exception);
                case OperationCanceledException:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Cancelled, null, null, PandaDocCanceledException.Find(exception)?.Sent, detail, exception);
                case HttpRequestException transport:
                    // Before the connection (DNS, connect, TLS) nothing was sent. A response that ended early was sent and answered.
                    bool? sent = PandaDocHoldMap.NeverSent(transport) ? false : transport.HttpRequestError == HttpRequestError.ResponseEnded ? true : null;
                    return new PandaDocOutcome(PandaDocOutcomeKind.Transport, null, null, sent, detail, exception);
                case PandaDocApiException api:
                    return DescribeApi(api, detail);
                case PandaDocPageLimitException:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Incomplete, null, null, false, detail, exception);
                case PandaDocRejectedException rejected:
                    // Refused locally, unless PandaDoc already answered and only the answer was refused (too large to keep).
                    var answered = AnsweredStatus(rejected);
                    return new PandaDocOutcome(PandaDocOutcomeKind.Rejected, null, answered, answered != null, detail, exception);
                default:
                    return new PandaDocOutcome(PandaDocOutcomeKind.Other, null, null, null, detail, exception);
            }
        }

        internal static PandaDocOutcomeKind KindForStatus(int status)
        {
            if (status >= 200 && status <= 299)
            {
                return PandaDocOutcomeKind.Succeeded;
            }

            if (status == 429)
            {
                return PandaDocOutcomeKind.RateLimited;
            }

            if (status == 400 || status == 422)
            {
                return PandaDocOutcomeKind.Validation;
            }

            if (status == 401)
            {
                return PandaDocOutcomeKind.Unauthorized;
            }

            if (status == 403)
            {
                return PandaDocOutcomeKind.Forbidden;
            }

            if (status == 404)
            {
                return PandaDocOutcomeKind.NotFound;
            }

            if (status == 409)
            {
                return PandaDocOutcomeKind.Conflict;
            }

            if (IsServerStatus(status))
            {
                return PandaDocOutcomeKind.Server;
            }

            return PandaDocOutcomeKind.Other;
        }

        // HTTP statuses after which the server may or may not have acted: 408 Request Timeout, 500 Internal Server Error,
        // 502 Bad Gateway, 503 Service Unavailable, 504 Gateway Timeout.
        private const int RequestTimeoutStatus = 408;

        private const int InternalServerErrorStatus = 500;

        private const int BadGatewayStatus = 502;

        private const int ServiceUnavailableStatus = 503;

        private const int GatewayTimeoutStatus = 504;

        /// <summary>True for 408, 500, 502, 503, and 504: an outage answer. A write that drew one may still have happened.</summary>
        internal static bool IsServerStatus(int status)
        {
            return status is RequestTimeoutStatus or InternalServerErrorStatus or BadGatewayStatus or ServiceUnavailableStatus or GatewayTimeoutStatus;
        }

        /// <summary><see cref="System.Exception.Data"/> key set on an API failure of a create, send, or reminder: a server error on it is not retryable.</summary>
        internal const string NonIdempotentWriteKey = "PandaDoc.NonIdempotentWrite";

        /// <summary>Marks <paramref name="exception"/> as the failure of a create, send, or reminder, so a server error on it is not reported as retryable.</summary>
        internal static void MarkNonIdempotentWrite(Exception? exception)
        {
            try
            {
                if (exception != null && !exception.Data.IsReadOnly)
                {
                    exception.Data[NonIdempotentWriteKey] = true;
                }
            }
            catch (Exception)
            {
                // Data is best effort; the hold already protects the once-method.
            }
        }

        /// <summary><see cref="System.Exception.Data"/> key holding the HTTP status of an answer that was refused after the request was sent.</summary>
        internal const string AnsweredStatusKey = "PandaDoc.AnsweredStatus";

        /// <summary>Marks a local refusal as one of PandaDoc's answer, not of the request: the request was sent and answered with <paramref name="status"/>.</summary>
        internal static void MarkAnswered(Exception? exception, int status)
        {
            try
            {
                if (exception != null && !exception.Data.IsReadOnly)
                {
                    exception.Data[AnsweredStatusKey] = status;
                }
            }
            catch (Exception)
            {
                // Best effort: without it the refusal reads as never sent.
            }
        }

        /// <summary>The HTTP status PandaDoc answered with before the answer was refused, or null when the request was refused before it was sent.</summary>
        internal static int? AnsweredStatus(Exception? exception)
        {
            try
            {
                return exception?.Data[AnsweredStatusKey] is int status ? status : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary><see cref="System.Exception.Data"/> key holding the HTTP method of the call that failed.</summary>
        internal const string MethodKey = "PandaDoc.HttpMethod";

        /// <summary>Records the HTTP method on an API failure. Returns false so it can run inside an exception filter without catching.</summary>
        internal static bool NoteMethod(Exception? exception, string method)
        {
            try
            {
                if (exception != null && !exception.Data.IsReadOnly && !exception.Data.Contains(MethodKey))
                {
                    exception.Data[MethodKey] = method;
                }
            }
            catch (Exception)
            {
                // Best effort: an unknown method is treated as not idempotent.
            }

            return false;
        }

        private static bool IsIdempotentMethod(Exception? exception)
        {
            try
            {
                return exception?.Data[MethodKey] is string method
                    && (method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                        || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
                        || method.Equals("PUT", StringComparison.OrdinalIgnoreCase)
                        || method.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
                        || method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsNonIdempotentWrite(Exception? exception)
        {
            try
            {
                return exception != null && exception.Data[NonIdempotentWriteKey] is true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static TimeSpan? ReadRetryAfter(IReadOnlyDictionary<string, IEnumerable<string>>? headers)
        {
            if (headers == null)
            {
                return null;
            }

            string? raw = null;
            foreach (var header in headers)
            {
                if (!string.Equals(header.Key, "Retry-After", StringComparison.OrdinalIgnoreCase) || header.Value == null)
                {
                    continue;
                }

                foreach (var value in header.Value)
                {
                    raw = value;
                    break;
                }

                break;
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            try
            {
                var text = raw.Trim();
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                {
                    if (double.IsNaN(seconds) || double.IsInfinity(seconds))
                    {
                        return null;
                    }

                    if (seconds <= 0)
                    {
                        return TimeSpan.Zero;
                    }

                    if (seconds >= TimeSpan.MaxValue.TotalSeconds)
                    {
                        return TimeSpan.MaxValue;
                    }

                    return TimeSpan.FromSeconds(seconds);
                }

                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when))
                {
                    var remaining = when - DateTimeOffset.UtcNow;
                    return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
                }
            }
            catch (Exception)
            {
                return null;
            }

            return null;
        }

        private static PandaDocOutcome DescribeApi(PandaDocApiException api, string detail)
        {
            TimeSpan? retryAfter = null;
            if (api.StatusCode == 429)
            {
                try
                {
                    retryAfter = ReadRetryAfter(api.Headers);
                }
                catch (Exception)
                {
                    retryAfter = null;
                }
            }

            // A 2xx that still threw means PandaDoc acted but the SDK could not read the answer (an unknown enum value,
            // an empty body). It is not a success the caller can use, and it must not be repeated as if nothing happened.
            var kind = KindForStatus(api.StatusCode);
            if (kind == PandaDocOutcomeKind.Succeeded)
            {
                kind = PandaDocOutcomeKind.Other;
            }

            return new PandaDocOutcome(kind, retryAfter, api.StatusCode, true, detail, api);
        }

    }

    public sealed class PandaDocCallNotice
    {

        public required string Method { get; init; }

        public required string Path { get; init; }

        public required PandaDocOutcomeKind Kind { get; init; }

        public int? StatusCode { get; init; }

        public required TimeSpan Elapsed { get; init; }

        /// <summary>Time spent waiting on the local gate, queue, and retry delay.</summary>
        public required TimeSpan LocalWait { get; init; }

        /// <summary>Time spent inside the HTTP send, summed across attempts.</summary>
        public required TimeSpan Upstream { get; init; }

        /// <summary>Method and path template, such as <c>GET /public/v1/documents/{document_id}</c>.</summary>
        public required string Operation { get; init; }

        public bool? Sent { get; init; }

        public TimeSpan? RetryAfter { get; init; }

        public required int Attempts { get; init; }

        public required string Bucket { get; init; }

        /// <summary>Workspace the call was sent for. Null on the one-key client.</summary>
        public string? WorkspaceId { get; init; }

        /// <summary>Host request id from <see cref="PandaDocCorrelation.Begin"/>. Null when the call had none.</summary>
        public string? CorrelationId { get; init; }

    }

}
