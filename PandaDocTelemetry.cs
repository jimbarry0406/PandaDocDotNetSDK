using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Names to subscribe to with OpenTelemetry: <c>AddMeter(PandaDocTelemetry.MeterName)</c> and <c>AddSource(PandaDocTelemetry.ActivitySourceName)</c>.
    /// One <see cref="Activity"/> of kind <see cref="ActivityKind.Client"/> covers one logical call, including its local waits and retries.
    /// Tags never carry the query string, headers, or keys.
    /// </summary>
    public static class PandaDocTelemetry
    {

        /// <summary>The <see cref="System.Diagnostics.Metrics.Meter"/> name for call counts and durations.</summary>
        public const string MeterName = "PandaDoc.Client";

        /// <summary>The <see cref="ActivitySource"/> name for one span per logical call.</summary>
        public const string ActivitySourceName = "PandaDoc.Client";

        // OpenTelemetry semantic-convention attribute names.
        internal const string MethodTag = "http.request.method";

        internal const string UrlTemplateTag = "url.template";

        internal const string StatusCodeTag = "http.response.status_code";

        internal const string ErrorTypeTag = "error.type";

        internal const string ServerAddressTag = "server.address";

        internal const string OperationTag = "pandadoc.operation";

        internal const string AttemptsTag = "pandadoc.attempts";

        internal const string BucketTag = "pandadoc.bucket";

        internal const string RetryClassTag = "pandadoc.retry_class";

        internal const string SentTag = "pandadoc.sent";

        // HTTP 400 and above is an error on a client span.
        private const int FirstErrorStatus = 400;

        internal static readonly ActivitySource Source = new ActivitySource(ActivitySourceName);

        internal static Activity? StartCall(HttpRequestMessage request, string? operation)
        {
            if (!Source.HasListeners())
            {
                return null;
            }

            var method = request.Method.Method;
            var template = Template(request, operation);
            var activity = Source.StartActivity(method + " " + template, ActivityKind.Client);
            if (activity == null)
            {
                return null;
            }

            activity.SetTag(MethodTag, method);
            activity.SetTag(UrlTemplateTag, template);
            if (!string.IsNullOrEmpty(operation))
            {
                activity.SetTag(OperationTag, operation);
            }

            if (request.RequestUri != null && request.RequestUri.IsAbsoluteUri)
            {
                activity.SetTag(ServerAddressTag, request.RequestUri.Host);
            }

            return activity;
        }

        internal static void StopCall(Activity? activity, string retryClass, int attempts, string bucket, HttpResponseMessage? response, Exception? error, bool? sent)
        {
            if (activity == null)
            {
                return;
            }

            try
            {
                activity.SetTag(AttemptsTag, attempts);
                if (!string.IsNullOrEmpty(bucket))
                {
                    activity.SetTag(BucketTag, bucket);
                }

                if (!string.IsNullOrEmpty(retryClass))
                {
                    activity.SetTag(RetryClassTag, retryClass);
                }

                int? status = response == null ? null : (int)response.StatusCode;
                if (status == null && error is PandaDocApiException api)
                {
                    status = api.StatusCode;
                }

                if (status != null)
                {
                    activity.SetTag(StatusCodeTag, status.Value);
                }

                if (sent != null)
                {
                    activity.SetTag(SentTag, sent.Value);
                }

                if (error != null)
                {
                    activity.SetTag(ErrorTypeTag, error.GetType().FullName);
                    activity.SetStatus(ActivityStatusCode.Error, error.GetType().Name);
                }
                else if (status != null && status.Value >= FirstErrorStatus)
                {
                    activity.SetTag(ErrorTypeTag, status.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    activity.SetStatus(ActivityStatusCode.Error);
                }
            }
            catch (Exception)
            {
                // Telemetry must not change the outcome of a call.
            }
            finally
            {
                activity.Dispose();
            }
        }

        private static string Template(HttpRequestMessage request, string? operation)
        {
            if (!string.IsNullOrEmpty(operation))
            {
                var space = operation.IndexOf(' ', StringComparison.Ordinal);
                if (space >= 0 && space + 1 < operation.Length)
                {
                    return operation[(space + 1)..];
                }
            }

            var path = request.RequestUri == null
                ? ""
                : request.RequestUri.IsAbsoluteUri ? request.RequestUri.AbsolutePath : request.RequestUri.OriginalString;
            var cut = path.IndexOfAny(QueryOrFragment);
            if (cut >= 0)
            {
                path = path[..cut];
            }

            return PandaDocRateBudget.Normalize(path);
        }

        private static readonly char[] QueryOrFragment = { '?', '#' };

    }

}
