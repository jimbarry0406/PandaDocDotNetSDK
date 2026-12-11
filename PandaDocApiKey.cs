using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;

namespace PandaDocDotNetSDK
{

    internal sealed class PandaDocApiKey
    {

        private readonly PandaDocCredentialSource _source;

        public PandaDocApiKey(string apiKey)
            : this(new PandaDocCredentialSource(PandaDocCredential.LegacyApiKey(apiKey)))
        {
        }

        internal PandaDocApiKey(PandaDocCredentialSource source)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public string Current => _source.Current.Secret;

        public void Replace(string apiKey)
        {
            var credential = _source.Current;
            if (credential.Scheme != PandaDocCredentialScheme.ApiKey)
            {
                throw new InvalidOperationException("PandaDoc can replace the API key on a client created with an API key.");
            }

            credential.Replace(apiKey);
        }

        internal PandaDocCredential Credential => _source.Current;

        public void Apply(HttpRequestMessage request)
        {
            _source.Current.Apply(request);
        }

        internal void Stamp(HttpRequestMessage request)
        {
            _source.Current.Stamp(request);
        }

    }

    internal sealed class PandaDocCredentialSource
    {

        public PandaDocCredentialSource(PandaDocCredential credential)
        {
            Current = credential ?? throw new ArgumentNullException(nameof(credential));
        }

        public PandaDocCredential Current { get; set; }

    }

    internal static class PandaDocApiKeys
    {

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, PandaDocApiKey> Keys = new System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, PandaDocApiKey>();

        public static void Attach(HttpClient http, PandaDocApiKey key)
        {
            Keys.Add(http, key);
        }

        public static bool TryGet(HttpClient http, out PandaDocApiKey? key)
        {
            return Keys.TryGetValue(http, out key);
        }

    }

    /// <summary>
    /// Keeps one logical operation on the credential it started with.
    /// A pin is either a header captured as text (an API key that a later <c>UseApiKey</c> must not change mid-operation),
    /// or a live credential whose header is built at send time, so a bearer refreshed during the operation is sent fresh.
    /// A pin applies only to a request for the same credential: when an outer handler already applied a credential
    /// (<see cref="PandaDocCredential.LiveOption"/>), a text pin or a pin for another credential id is ignored.
    /// A client pins with its own tenant key (<see cref="PandaDocRateGate.Tenant"/>) as the owner. Another client never adopts that pin:
    /// <see cref="CurrentFor"/> returns only this client's pin, and <see cref="TryApply"/> skips a pin whose owner differs from the request's tenant,
    /// so a write cannot go to one client's workspace while its flight and holds are keyed on another's.
    /// </summary>
    internal static class PandaDocAuthorization
    {

        private static readonly AsyncLocal<Pin?> Pinned = new AsyncLocal<Pin?>();

        private static readonly IDisposable None = new Noop();

        /// <summary>The pinned Authorization value as it would be sent now, or null when nothing is pinned.</summary>
        public static string? Current => Pinned.Value?.Header;

        /// <summary>
        /// The pinned Authorization value when the pin belongs to the client whose tenant key is <paramref name="owner"/>, else null.
        /// A text pin belongs to the owner it was entered with; a pin with no owner belongs to no client. A credential pin belongs to its credential's tenant key.
        /// </summary>
        public static string? CurrentFor(string owner)
        {
            var pin = Pinned.Value;
            return pin != null && pin.BelongsTo(owner) ? pin.Header : null;
        }

        /// <summary>Pins a captured Authorization value for the rest of this async flow. Null or empty pins nothing.</summary>
        public static IDisposable Enter(string? authorization)
        {
            return Enter(authorization, null);
        }

        /// <summary>
        /// Pins a captured Authorization value for the client whose tenant key is <paramref name="owner"/>. Null or empty pins nothing.
        /// Only that client captures it, and a request for another identified tenant does not send it.
        /// </summary>
        public static IDisposable Enter(string? authorization, string? owner)
        {
            if (string.IsNullOrEmpty(authorization))
            {
                return None;
            }

            return Push(new Pin(authorization, null, string.IsNullOrEmpty(owner) ? null : owner));
        }

        /// <summary>Pins a live credential. Its header is read at each send, so a refreshed secret is used.</summary>
        public static IDisposable Enter(PandaDocCredential? credential)
        {
            if (credential == null)
            {
                return None;
            }

            return Push(new Pin(null, credential, null));
        }

        /// <summary>
        /// Applies the pin to <paramref name="request"/> and returns true, or returns false and leaves the request alone
        /// when nothing is pinned or the pin is for a different credential than the one already applied.
        /// </summary>
        public static bool TryApply(HttpRequestMessage request)
        {
            var pin = Pinned.Value;
            if (pin == null)
            {
                return false;
            }

            request.Options.TryGetValue(PandaDocCredential.LiveOption, out var applied);
            string? header;
            if (pin.Credential != null)
            {
                if (applied != null && !string.Equals(applied.Id, pin.Credential.Id, StringComparison.Ordinal))
                {
                    return false;
                }

                header = pin.Credential.HeaderValue;
            }
            else
            {
                if (applied != null)
                {
                    return false;
                }

                // A pin owned by one client is not sent on a request that already names another tenant (another client's credential id or header).
                if (pin.Owner != null)
                {
                    var tenant = PandaDocRateGate.Tenant(request);
                    if (!string.Equals(tenant, PandaDocRateGate.AnonymousCredential, StringComparison.Ordinal) && !string.Equals(tenant, pin.Owner, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                header = pin.Header;
            }

            if (string.IsNullOrEmpty(header))
            {
                return false;
            }

            request.Headers.Remove("Authorization");
            request.Headers.TryAddWithoutValidation("Authorization", header);
            return true;
        }

        private static IDisposable Push(Pin pin)
        {
            var prior = Pinned.Value;
            Pinned.Value = pin;
            return new Pop(prior);
        }

        private sealed class Pin
        {

            private readonly string? _header;

            public Pin(string? header, PandaDocCredential? credential, string? owner)
            {
                _header = header;
                Credential = credential;
                Owner = owner;
            }

            public PandaDocCredential? Credential { get; }

            /// <summary>The tenant key of the client that entered this text pin, or null when unknown.</summary>
            public string? Owner { get; }

            public bool BelongsTo(string owner)
            {
                if (Credential != null)
                {
                    return string.Equals(PandaDocCredential.Hash(Credential.Id), owner, StringComparison.Ordinal);
                }

                return Owner != null && string.Equals(Owner, owner, StringComparison.Ordinal);
            }

            public string? Header => Credential != null ? Credential.HeaderValue : _header;

        }

        private sealed class Pop : IDisposable
        {

            private readonly Pin? _prior;

            private int _disposed;

            public Pop(Pin? prior)
            {
                _prior = prior;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Pinned.Value = _prior;
                }
            }

        }

        private sealed class Noop : IDisposable
        {

            public void Dispose()
            {
            }

        }

    }

}
