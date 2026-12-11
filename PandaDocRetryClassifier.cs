using System;
using System.Collections.Generic;
using System.Net.Http;

namespace PandaDocDotNetSDK
{

    public static class PandaDocRetryClassifier
    {

        /// <summary>
        /// The retry class the client uses for this request: the first matching rule in <see cref="PandaDocClientOptions.Rules"/> that names a class,
        /// otherwise <see cref="ClassifyBuiltIn"/>. A rule whose class is empty or whitespace is skipped. The retry handler uses this same method.
        /// </summary>
        public static string Classify(HttpRequestMessage request, PandaDocClientOptions options)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            return Classify(request, options.Rules);
        }

        internal static string Classify(HttpRequestMessage request, IEnumerable<PandaDocRetryRule> rules)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var method = request.Method.Method;
            foreach (var rule in rules)
            {
                if (rule != null && !string.IsNullOrWhiteSpace(rule.RetryClass) && Matches(rule, method, path))
                {
                    return rule.RetryClass;
                }
            }

            return ClassifyBuiltIn(request);
        }

        public static string ClassifyBuiltIn(HttpRequestMessage request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var path = request.RequestUri?.AbsolutePath ?? "";
            var method = request.Method.Method;
            if (IsOnce(path))
            {
                return PandaDocRetryClass.Once;
            }

            if (IsMultipart(request))
            {
                return PandaDocRetryClass.Upload;
            }

            if (path.Contains("/download", StringComparison.OrdinalIgnoreCase))
            {
                return PandaDocRetryClass.Download;
            }

            if (IsGetOrHead(method))
            {
                return IsProcessing(path) ? PandaDocRetryClass.Processing : PandaDocRetryClass.Read;
            }

            if (string.Equals(method, HttpMethod.Delete.Method, StringComparison.OrdinalIgnoreCase))
            {
                return PandaDocRetryClass.Delete;
            }

            return PandaDocRetryClass.Write;
        }

        public static bool Matches(PandaDocRetryRule rule, string method, string path)
        {
            if (!string.IsNullOrEmpty(rule.Method) && !string.Equals(rule.Method, method, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var pattern = rule.Path ?? "";
            if (pattern.EndsWith("*", StringComparison.Ordinal))
            {
                var prefix = pattern[..^1];
                return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(path, pattern, StringComparison.OrdinalIgnoreCase);
        }

        internal static TimeSpan? RetryAfter(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            if (header == null)
            {
                return null;
            }

            if (header.Delta != null)
            {
                return header.Delta.Value < TimeSpan.Zero ? TimeSpan.Zero : header.Delta.Value;
            }

            if (header.Date == null)
            {
                return null;
            }

            var wait = header.Date.Value - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        /// <summary>
        /// Delay before the next attempt. A null result means Retry-After is longer than the policy allows, so the response should be returned as-is.
        /// </summary>
        public static TimeSpan? NextDelay(int failedAttempt, PandaDocRetryPolicy policy, TimeSpan? retryAfter, double randomUnit)
        {
            if (policy == null)
            {
                throw new ArgumentNullException(nameof(policy));
            }

            if (failedAttempt < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(failedAttempt));
            }

            if (randomUnit < 0 || randomUnit > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(randomUnit));
            }

            if (retryAfter != null)
            {
                if (retryAfter.Value > policy.MaxRetryAfter)
                {
                    return null;
                }

                return retryAfter.Value;
            }

            var scaled = policy.BaseDelay.Ticks * Math.Pow(2, Math.Min(failedAttempt - 1, 20));
            long ticks;
            if (double.IsNaN(scaled) || double.IsInfinity(scaled) || scaled <= 0)
            {
                ticks = 0;
            }
            else
            {
                ticks = scaled >= policy.MaxDelay.Ticks ? policy.MaxDelay.Ticks : (long)scaled;
            }

            if (policy.JitterFactor == 0 || ticks == 0)
            {
                return TimeSpan.FromTicks(ticks);
            }

            var spread = policy.JitterFactor * ticks;
            var jittered = ticks - (spread / 2) + (spread * randomUnit);
            if (double.IsNaN(jittered) || jittered <= 0)
            {
                return TimeSpan.Zero;
            }

            if (jittered >= policy.MaxDelay.Ticks)
            {
                return policy.MaxDelay;
            }

            return TimeSpan.FromTicks((long)jittered);
        }

        private static bool IsGetOrHead(string method)
        {
            return string.Equals(method, HttpMethod.Get.Method, StringComparison.OrdinalIgnoreCase)
                || string.Equals(method, HttpMethod.Head.Method, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMultipart(HttpRequestMessage request)
        {
            var media = request.Content?.Headers.ContentType?.MediaType;
            return media != null && media.Contains("multipart/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOnce(string path)
        {
            return path.EndsWith("/send", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/send-reminder", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/editing-sessions", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/session", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/deactivate", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/oauth2/access_token", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProcessing(string path)
        {
            if (path.EndsWith("/details", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (path.Contains("/sections/uploads/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/docx-export-tasks/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            const string documents = "/public/v1/documents/";
            if (!path.StartsWith(documents, StringComparison.OrdinalIgnoreCase) || path.Length == documents.Length)
            {
                return false;
            }

            return path.IndexOf('/', documents.Length) < 0;
        }

    }

}
