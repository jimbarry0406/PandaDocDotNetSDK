using System;
using System.Net.Http;

namespace PandaDocDotNetSDK
{

    /// <summary>The published requests-per-minute budget for one call.</summary>
    public readonly struct PandaDocRateBudget
    {

        /// <summary>Creates a budget for one named bucket.</summary>
        public PandaDocRateBudget(string bucket, int requestsPerMinute)
        {
            Bucket = bucket;
            RequestsPerMinute = requestsPerMinute;
        }

        /// <summary>
        /// The local quota bucket: method and normalized path, plus <c>(from-template)</c> or <c>(from-pdf)</c> where one path has two published quotas.
        /// Sandbox uses one <c>sandbox</c> bucket for every call.
        /// </summary>
        public string Bucket { get; }

        public int RequestsPerMinute { get; }

        public static PandaDocRateBudget Select(HttpRequestMessage request, PandaDocEnvironment environment)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var path = request.RequestUri?.AbsolutePath ?? "";
            var method = request.Method.Method;
            var media = request.Content?.Headers.ContentType?.MediaType;
            return Select(method, path, media, null, environment);
        }

        public static PandaDocRateBudget Select(string method, string path, string? mediaType, byte[]? body, PandaDocEnvironment environment)
        {
            if (environment == PandaDocEnvironment.Sandbox)
            {
                return new PandaDocRateBudget("sandbox", PandaDocPublishedLimits.SandboxRequestsPerMinute);
            }

            if (environment != PandaDocEnvironment.Production)
            {
                throw new ArgumentOutOfRangeException(nameof(environment), environment, "Environment must be Sandbox or Production.");
            }

            path ??= "";
            method ??= "";
            var multipart = mediaType != null && mediaType.Contains("multipart/", StringComparison.OrdinalIgnoreCase);

            if (method.Equals("POST", StringComparison.OrdinalIgnoreCase)
                && path.Contains("/notary/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/notarization-requests", StringComparison.OrdinalIgnoreCase))
            {
                return Named(method, path, PandaDocPublishedLimits.CreateNotarizationRequestPerMinute);
            }

            if (path.EndsWith("/download-protected", StringComparison.OrdinalIgnoreCase))
            {
                return Named(method, path, PandaDocPublishedLimits.DownloadProtectedDocumentPerMinute);
            }

            if (path.Contains("/download", StringComparison.OrdinalIgnoreCase))
            {
                return Named(method, path, PandaDocPublishedLimits.DownloadDocumentPerMinute);
            }

            if (method.Equals("POST", StringComparison.OrdinalIgnoreCase)
                && (path.EndsWith("/send", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/send-reminder", StringComparison.OrdinalIgnoreCase)))
            {
                return Named(method, path, PandaDocPublishedLimits.SendDocumentPerMinute);
            }

            if (path.EndsWith("/details", StringComparison.OrdinalIgnoreCase))
            {
                if (path.Contains("/documents/", StringComparison.OrdinalIgnoreCase))
                {
                    return Named(method, path, PandaDocPublishedLimits.DocumentDetailsPerMinute);
                }

                if (path.Contains("/templates/", StringComparison.OrdinalIgnoreCase) || path.Contains("/content-library-items/", StringComparison.OrdinalIgnoreCase))
                {
                    return Named(method, path, PandaDocPublishedLimits.TemplateDetailsPerMinute);
                }
            }

            if (method.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
                || (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("/details", StringComparison.OrdinalIgnoreCase)))
            {
                return Named(method, path, PandaDocPublishedLimits.ListStatusDeletePerMinute);
            }

            if (path.Contains("/sections/uploads", StringComparison.OrdinalIgnoreCase))
            {
                return multipart
                    ? Named(method, path, PandaDocPublishedLimits.CreateSectionFromPdfPerMinute, FromPdfCategory)
                    : Named(method, path, PandaDocPublishedLimits.CreateSectionFromTemplatePerMinute, FromTemplateCategory);
            }

            if (IsDocumentCreate(method, path))
            {
                if (!multipart && ContainsJsonKey(body, TemplateKey))
                {
                    return Named(method, path, PandaDocPublishedLimits.CreateDocumentFromTemplatePerMinute, FromTemplateCategory);
                }

                return Named(method, path, PandaDocPublishedLimits.CreateDocumentFromPdfPerMinute, FromPdfCategory);
            }

            return Named(method, path, PandaDocPublishedLimits.UnlistedPerMinute);
        }

        public static TimeSpan Delay(PandaDocRateBudget budget, TimeSpan? configuredDelay)
        {
            if (configuredDelay != null)
            {
                return configuredDelay.Value;
            }

            return TimeSpan.FromSeconds(PandaDocPublishedLimits.DelaySeconds(budget.RequestsPerMinute));
        }

        public static string Normalize(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return "";
            }

            var parts = path.Split('/');
            for (var index = 0; index < parts.Length; index++)
            {
                if (IsResourceId(parts[index]))
                {
                    parts[index] = "{id}";
                }
            }

            return string.Join("/", parts);
        }

        /// <summary>
        /// True when <see cref="Select(string, string, string, byte[], PandaDocEnvironment)"/> needs the request body to pick the quota:
        /// a production JSON document create, where a <c>template_uuid</c> key selects the template quota instead of the PDF quota.
        /// </summary>
        internal static bool NeedsBody(string method, string path, string? mediaType, PandaDocEnvironment environment)
        {
            if (environment != PandaDocEnvironment.Production)
            {
                return false;
            }

            var multipart = mediaType != null && mediaType.Contains("multipart/", StringComparison.OrdinalIgnoreCase);
            return !multipart && IsDocumentCreate(method ?? "", path ?? "");
        }

        private static bool IsDocumentCreate(string method, string path)
        {
            return method.Equals("POST", StringComparison.OrdinalIgnoreCase)
                && path.Equals("/public/v1/documents", StringComparison.OrdinalIgnoreCase);
        }

        // The JSON key that marks a document or section create as a template create.
        private const string TemplateKey = "template_uuid";

        // Bucket suffixes for endpoints whose published quota depends on the source: one path, two separate quotas.
        internal const string FromTemplateCategory = "from-template";

        internal const string FromPdfCategory = "from-pdf";

        private static PandaDocRateBudget Named(string method, string path, int requestsPerMinute)
        {
            return Named(method, path, requestsPerMinute, null);
        }

        private static PandaDocRateBudget Named(string method, string path, int requestsPerMinute, string? category)
        {
            var normalizedMethod = string.IsNullOrEmpty(method) ? "GET" : method.ToUpperInvariant();
            var bucket = normalizedMethod + " " + Normalize(path);
            return new PandaDocRateBudget(string.IsNullOrEmpty(category) ? bucket : bucket + " (" + category + ")", requestsPerMinute);
        }

        private static bool IsResourceId(string segment)
        {
            if (segment.Length == 0)
            {
                return false;
            }

            if (Guid.TryParse(segment, out _))
            {
                return true;
            }

            var digits = true;
            for (var index = 0; index < segment.Length; index++)
            {
                var character = segment[index];
                if (character is >= '0' and <= '9')
                {
                    continue;
                }

                digits = false;
                if (character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_')
                {
                    continue;
                }

                return false;
            }

            if (digits)
            {
                return segment.Length >= 8;
            }

            return segment.Length >= 16 && segment.IndexOf('-') < 0;
        }

        private static bool ContainsJsonKey(byte[]? body, string name)
        {
            if (body == null || body.Length == 0 || string.IsNullOrEmpty(name))
            {
                return false;
            }

            var needle = System.Text.Encoding.UTF8.GetBytes("\"" + name + "\"");
            for (var start = 0; start <= body.Length - needle.Length; start++)
            {
                var found = true;
                for (var index = 0; index < needle.Length; index++)
                {
                    if (body[start + index] != needle[index])
                    {
                        found = false;
                        break;
                    }
                }

                if (!found)
                {
                    continue;
                }

                var cursor = start + needle.Length;
                while (cursor < body.Length && (body[cursor] == (byte)' ' || body[cursor] == (byte)'\t' || body[cursor] == (byte)'\r' || body[cursor] == (byte)'\n'))
                {
                    cursor++;
                }

                if (cursor < body.Length && body[cursor] == (byte)':')
                {
                    return true;
                }
            }

            return false;
        }

    }

}
