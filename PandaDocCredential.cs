using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PandaDocDotNetSDK
{

    public enum PandaDocCredentialScheme
    {

        ApiKey = 0,

        Bearer = 1

    }

    /// <summary>
    /// One API key or bearer token. The id stays put when the secret is replaced,
    /// so the rate gate, the circuit, and the holds keep the same window.
    /// </summary>
    public sealed class PandaDocCredential
    {

        internal static readonly HttpRequestOptionsKey<string> IdOption = new HttpRequestOptionsKey<string>("PandaDoc.CredentialId");

        internal static readonly HttpRequestOptionsKey<string> QuotaOwnerOption = new HttpRequestOptionsKey<string>("PandaDoc.QuotaOwnerId");

        internal static readonly HttpRequestOptionsKey<string> WorkspaceOption = new HttpRequestOptionsKey<string>("PandaDoc.WorkspaceId");

        internal static readonly HttpRequestOptionsKey<bool> ReplayOption = new HttpRequestOptionsKey<bool>("PandaDoc.BearerReplay");

        /// <summary>The live credential an outer handler applied. A pinned Authorization applies only when it was pinned for this credential.</summary>
        internal static readonly HttpRequestOptionsKey<PandaDocCredential> LiveOption = new HttpRequestOptionsKey<PandaDocCredential>("PandaDoc.Credential");

        /// <summary>Prefix of a workspace credential id.</summary>
        private const string WorkspacePrefix = "ws:";

        private readonly object _gate = new object();

        private string _secret;

        private PandaDocCredential(string id, string quotaOwnerId, PandaDocCredentialScheme scheme, string secret)
        {
            Id = id;
            QuotaOwnerId = quotaOwnerId;
            Scheme = scheme;
            _secret = secret;
        }

        public string Id { get; }

        public string QuotaOwnerId { get; }

        public PandaDocCredentialScheme Scheme { get; }

        internal string Secret
        {
            get
            {
                lock (_gate)
                {
                    return _secret;
                }
            }
        }

        internal string HeaderValue
        {
            get
            {
                return Prefix() + Secret;
            }
        }

        internal static PandaDocCredential LegacyApiKey(string apiKey)
        {
            var secret = RequireSecret(apiKey, "An API key is required.", nameof(apiKey));
            var id = Hash("API-Key " + secret);
            return new PandaDocCredential(id, id, PandaDocCredentialScheme.ApiKey, secret);
        }

        internal static PandaDocCredential ApiKey(string secret, string id, string? quotaOwnerId)
        {
            var value = RequireSecret(secret, "An API key is required.", nameof(secret));
            var credentialId = RequireId(id);
            var owner = string.IsNullOrWhiteSpace(quotaOwnerId) ? credentialId : quotaOwnerId.Trim();
            return new PandaDocCredential(credentialId, owner, PandaDocCredentialScheme.ApiKey, value);
        }

        internal static PandaDocCredential Bearer(string accessToken, string id, string? quotaOwnerId)
        {
            var value = RequireSecret(accessToken, "An access token is required.", nameof(accessToken));
            var credentialId = RequireId(id);
            var owner = string.IsNullOrWhiteSpace(quotaOwnerId) ? credentialId : quotaOwnerId.Trim();
            return new PandaDocCredential(credentialId, owner, PandaDocCredentialScheme.Bearer, value);
        }

        /// <summary>Replaces the secret. The id and the quota owner stay, so the rate gate and holds keep the same window.</summary>
        public void Replace(string secret)
        {
            var next = RequireSecret(secret, Scheme == PandaDocCredentialScheme.ApiKey ? "An API key is required." : "An access token is required.", nameof(secret));
            lock (_gate)
            {
                _secret = next;
            }
        }

        internal void Stamp(HttpRequestMessage request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            request.Options.Set(IdOption, Id);
            request.Options.Set(QuotaOwnerOption, QuotaOwnerId);
        }

        /// <summary>Stamps the id, the quota owner, and this live credential, then sets the Authorization header from the current secret.</summary>
        public void Apply(HttpRequestMessage request)
        {
            ApplySecret(request);
        }

        /// <summary><see cref="Apply"/>, returning the secret that was put in the header.</summary>
        internal string ApplySecret(HttpRequestMessage request)
        {
            string secret;
            lock (_gate)
            {
                secret = _secret;
            }

            Stamp(request);
            request.Options.Set(LiveOption, this);
            request.Headers.Remove("Authorization");
            request.Headers.TryAddWithoutValidation("Authorization", Prefix() + secret);
            return secret;
        }

        internal static string Hash(string value)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        }

        internal static string CredentialIdFor(string workspaceId)
        {
            return WorkspacePrefix + workspaceId;
        }

        /// <summary>The workspace id inside a workspace credential id, or null for any other id.</summary>
        internal static string? WorkspaceIdOf(string? credentialId)
        {
            if (string.IsNullOrEmpty(credentialId) || !credentialId.StartsWith(WorkspacePrefix, StringComparison.Ordinal) || credentialId.Length == WorkspacePrefix.Length)
            {
                return null;
            }

            return credentialId[WorkspacePrefix.Length..];
        }

        private string Prefix()
        {
            return Scheme == PandaDocCredentialScheme.ApiKey ? "API-Key " : "Bearer ";
        }

        private static string RequireId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("A credential id is required.", nameof(id));
            }

            return id.Trim();
        }

        private static string RequireSecret(string secret, string message, string name)
        {
            if (string.IsNullOrWhiteSpace(secret))
            {
                throw new ArgumentException(message, name);
            }

            var trimmed = secret.Trim();
            if (trimmed.IndexOf('\r') >= 0 || trimmed.IndexOf('\n') >= 0 || trimmed.IndexOf('\0') >= 0)
            {
                throw new ArgumentException(message, name);
            }

            return trimmed;
        }

    }

}
