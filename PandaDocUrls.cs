using System;
using System.Net;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// URL facts shared by the OAuth app, webhook subscriptions, and signing links.
    /// </summary>
    internal static class PandaDocUrls
    {

        /// <summary>API host used when <see cref="PandaDocClientOptions.BaseUrl"/> is not set.</summary>
        public const string DefaultApiBaseUrl = "https://api.pandadoc.com";

        /// <summary>Host name that always resolves to this machine.</summary>
        private const string LoopbackHostName = "localhost";

        /// <summary>The API root without a trailing slash: <paramref name="baseUrl"/> when set, otherwise <see cref="DefaultApiBaseUrl"/>.</summary>
        public static string ApiRoot(string? baseUrl)
        {
            return string.IsNullOrWhiteSpace(baseUrl) ? DefaultApiBaseUrl : baseUrl.Trim().TrimEnd('/');
        }

        /// <summary>
        /// True when <paramref name="uri"/> is absolute https, or absolute http whose host is a loopback address or <c>localhost</c>.
        /// A redirect or callback over plain http to any other host can be read or changed on the network.
        /// </summary>
        public static bool IsSecure(Uri? uri)
        {
            if (uri == null || !uri.IsAbsoluteUri)
            {
                return false;
            }

            if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return IsLoopback(uri);
        }

        /// <summary>
        /// Throws <see cref="ArgumentException"/> unless <paramref name="uri"/> passes <see cref="IsSecure"/>.
        /// <paramref name="what"/> names the value in the message, such as "A webhook subscription URL". The URL itself is not copied into the message.
        /// </summary>
        public static Uri RequireSecure(Uri? uri, string paramName, string what)
        {
            if (uri == null)
            {
                throw new ArgumentNullException(paramName);
            }

            if (!IsSecure(uri))
            {
                throw new ArgumentException(what + " must be an absolute https URL. Plain http is allowed only for localhost or a loopback address.", paramName);
            }

            return uri;
        }

        private static bool IsLoopback(Uri uri)
        {
            if (uri.IsLoopback)
            {
                return true;
            }

            var host = uri.IdnHost;
            if (string.Equals(host, LoopbackHostName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
        }

    }

}
