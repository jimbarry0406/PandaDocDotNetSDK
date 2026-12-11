using System;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>Limits for a recipient signing link. Editing sessions are not these values.</summary>
    public static class PandaDocSigningLinkLimits
    {

        /// <summary>Public link prefix. The session id is one more path segment.</summary>
        public const string DefaultBaseUrl = "https://app.pandadoc.com/s/";

        /// <summary>PandaDoc accepts a lifetime under one year. 31,535,999 seconds is the ceiling.</summary>
        public static readonly TimeSpan MaxLifetime = TimeSpan.FromSeconds(31_535_999);

        internal static void CheckBase(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("A signing link base URL is required.", paramName);
            }

            if (value.IndexOfAny(['\r', '\n']) >= 0)
            {
                throw new ArgumentException("A signing link base URL cannot contain a line break.", paramName);
            }

            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
            {
                throw new ArgumentException("A signing link base URL must be an absolute https URL.", paramName);
            }

            PandaDocUrls.RequireSecure(uri, paramName, "A signing link base URL");

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new ArgumentException("A signing link base URL cannot include user info.", paramName);
            }

            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new ArgumentException("A signing link base URL cannot include a query or a fragment.", paramName);
            }
        }

        internal static bool IsHttp(Uri uri)
        {
            return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        }

    }

    public partial class PandaDocClient
    {

        /// <summary>
        /// Creates a recipient signing link. Pass an email or a recipient id, and only one of them.
        /// The lifetime is <see cref="PandaDocClientOptions.SigningLinkLifetime"/>, sent as whole seconds.
        /// This is not an embedded-editor session. The call is not retried.
        /// Prefer <see cref="CreateSigningLinkForEmailAsync"/> or <see cref="CreateSigningLinkForRecipientAsync"/>, which cannot be called with the arguments swapped.
        /// </summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public async Task<PandaDocSigningLink> CreateSigningLinkAsync(string documentId, string? recipientEmail, string? recipientId, CancellationToken cancellationToken = default)
        {
            var id = RequireDocumentId(documentId, nameof(documentId));
            var email = string.IsNullOrWhiteSpace(recipientEmail) ? null : recipientEmail.Trim();
            var recipient = string.IsNullOrWhiteSpace(recipientId) ? null : recipientId.Trim();
            if (email != null && email.IndexOfAny(['\r', '\n']) >= 0)
            {
                throw new ArgumentException("A recipient email cannot contain a line break.", nameof(recipientEmail));
            }

            if (recipient != null && recipient.IndexOfAny(['\r', '\n']) >= 0)
            {
                throw new ArgumentException("A recipient id cannot contain a line break.", nameof(recipientId));
            }

            if ((email == null) == (recipient == null))
            {
                throw new ArgumentException("Set a recipient email or a recipient id, and only one of them.");
            }

            var seconds = WholeSeconds(Options.SigningLinkLifetime);
            var linkBase = string.IsNullOrWhiteSpace(Options.SigningLinkBaseUrl) ? PandaDocSigningLinkLimits.DefaultBaseUrl : Options.SigningLinkBaseUrl.Trim();
            PandaDocSigningLinkLimits.CheckBase(linkBase, nameof(Options.SigningLinkBaseUrl));
            var response = await CreateDocumentSigningSessionAsync(new CreateDocumentSigningSessionInput
            {
                DocumentId = id,
                Body = new DocumentCreateLinkRequest
                {
                    Recipient = email,
                    RecipientId = recipient,
                    Lifetime = seconds
                }
            }, cancellationToken).ConfigureAwait(false);
            if (response == null || string.IsNullOrWhiteSpace(response.Id))
            {
                throw new PandaDocRejectedException("PandaDoc signing session did not return an id.");
            }

            var sessionId = response.Id.Trim();
            DateTimeOffset? expires = null;
            if (!string.IsNullOrWhiteSpace(response.ExpiresAt) && PandaDocTime.TryParse(response.ExpiresAt, out var parsed))
            {
                expires = parsed;
            }

            return new PandaDocSigningLink(sessionId, expires, LinkFor(linkBase, sessionId));
        }

        private static long WholeSeconds(TimeSpan lifetime)
        {
            if (lifetime < TimeSpan.FromSeconds(1) || lifetime > PandaDocSigningLinkLimits.MaxLifetime)
            {
                throw new ArgumentOutOfRangeException(nameof(Options.SigningLinkLifetime), lifetime, "SigningLinkLifetime must be from 1 second through " + PandaDocSigningLinkLimits.MaxLifetime + ".");
            }

            var seconds = (long)lifetime.TotalSeconds;
            if (seconds < 1 || seconds > (long)PandaDocSigningLinkLimits.MaxLifetime.TotalSeconds)
            {
                throw new ArgumentOutOfRangeException(nameof(Options.SigningLinkLifetime), lifetime, "SigningLinkLifetime must be from 1 second through " + PandaDocSigningLinkLimits.MaxLifetime + ".");
            }

            return seconds;
        }

        private static Uri LinkFor(string linkBase, string sessionId)
        {
            if (sessionId.IndexOfAny(['\r', '\n']) >= 0)
            {
                throw new PandaDocRejectedException("PandaDoc signing session id cannot be placed on the link.");
            }

            var prefix = linkBase.EndsWith('/') ? linkBase : linkBase + "/";
            Uri uri;
            try
            {
                uri = new Uri(prefix + Uri.EscapeDataString(sessionId), UriKind.Absolute);
            }
            catch (UriFormatException)
            {
                throw new PandaDocRejectedException("PandaDoc signing session id cannot be placed on the link.");
            }

            string last;
            try
            {
                var segments = uri.Segments;
                last = segments.Length == 0 ? "" : Uri.UnescapeDataString(segments[^1].TrimEnd('/'));
            }
            catch (UriFormatException)
            {
                throw new PandaDocRejectedException("PandaDoc signing session id cannot be placed on the link.");
            }

            if (!string.Equals(last, sessionId, StringComparison.Ordinal))
            {
                throw new PandaDocRejectedException("PandaDoc signing session id cannot be placed on the link.");
            }

            return uri;
        }

    }

    /// <summary>A recipient signing link. The URL is the credential. <see cref="ToString"/> does not include it.</summary>
    public sealed class PandaDocSigningLink
    {

        internal PandaDocSigningLink(string sessionId, DateTimeOffset? expiresAt, Uri url)
        {
            SessionId = sessionId;
            ExpiresAt = expiresAt;
            Url = url;
        }

        public string SessionId { get; }

        public DateTimeOffset? ExpiresAt { get; }

        public Uri Url { get; }

        public override string ToString()
        {
            return "PandaDoc signing link";
        }

    }

}
