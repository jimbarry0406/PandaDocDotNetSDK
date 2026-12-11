using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Where OAuth grants live. Implement this when the grants are in a database, a distributed cache, or a key vault.
    /// The SDK never calls the store while it holds the registry's in-memory lock. Store calls for one credential id are serialized by a
    /// per-credential lock, so a slow store call delays only calls for that credential. An implementation must not call back into
    /// <see cref="PandaDocWorkspaces"/> for the credential it is serving: that call would wait on the lock the store call holds.
    /// Encrypt grants at rest: an access token and a refresh token are bearer secrets.
    /// Reads must be strongly consistent per credential id: a read returns the latest completed write or delete for that id
    /// (read-your-writes). The SDK compares what it reads with what it wrote to protect rotated refresh tokens, so an eventually
    /// consistent replica or a cache that serves stale reads is not supported: it can skip storing a rotated grant or refuse a fresh approval.
    /// </summary>
    public interface IPandaDocTokenStoreAsync
    {

        /// <summary>Loads one grant, or null when none is stored for <paramref name="credentialId"/>.</summary>
        ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default);

        /// <summary>Saves one grant, replacing any grant stored for <paramref name="credentialId"/>.</summary>
        ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default);

        /// <summary>Removes one grant. Does nothing when the id is absent.</summary>
        ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default);

    }

    /// <summary>
    /// A token store whose operations finish without waiting, such as an in-memory or local-file store.
    /// Every synchronous store is also an <see cref="IPandaDocTokenStoreAsync"/>: the async members call these methods.
    /// The synchronous registry calls (<see cref="PandaDocWorkspaces.ConnectOAuth"/>, <see cref="PandaDocWorkspaces.Disconnect(string)"/>,
    /// <see cref="PandaDocWorkspaces.Authorize"/>, <see cref="PandaDocWorkspaces.AbandonAuthorization"/>) need a store of this kind; with an async-only store, use their async forms.
    /// </summary>
    public interface IPandaDocTokenStore : IPandaDocTokenStoreAsync
    {

        /// <summary>Loads one grant, or null when none is stored for <paramref name="credentialId"/>.</summary>
        PandaDocOAuthGrant? Read(string credentialId);

        /// <summary>Saves one grant, replacing any grant stored for <paramref name="credentialId"/>.</summary>
        void Write(string credentialId, PandaDocOAuthGrant grant);

        /// <summary>Removes one grant. Does nothing when the id is absent.</summary>
        void Delete(string credentialId);

        /// <inheritdoc />
        ValueTask<PandaDocOAuthGrant?> IPandaDocTokenStoreAsync.ReadAsync(string credentialId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<PandaDocOAuthGrant?>(Read(credentialId));
        }

        /// <inheritdoc />
        ValueTask IPandaDocTokenStoreAsync.WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(credentialId, grant);
            return default;
        }

        /// <inheritdoc />
        ValueTask IPandaDocTokenStoreAsync.DeleteAsync(string credentialId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Delete(credentialId);
            return default;
        }

    }

    /// <summary>
    /// Holds grants for this process only. A restart drops them. Supply an <see cref="IPandaDocTokenStoreAsync"/> to survive a restart.
    /// </summary>
    public sealed class PandaDocMemoryTokenStore : IPandaDocTokenStore
    {

        private readonly ConcurrentDictionary<string, PandaDocOAuthGrant> _grants = new ConcurrentDictionary<string, PandaDocOAuthGrant>(StringComparer.Ordinal);

        /// <inheritdoc />
        public PandaDocOAuthGrant? Read(string credentialId)
        {
            if (string.IsNullOrWhiteSpace(credentialId))
            {
                return null;
            }

            return _grants.TryGetValue(credentialId, out var grant) ? grant : null;
        }

        /// <inheritdoc />
        public void Write(string credentialId, PandaDocOAuthGrant grant)
        {
            if (string.IsNullOrWhiteSpace(credentialId))
            {
                throw new ArgumentException("A credential id is required.", nameof(credentialId));
            }

            if (grant == null)
            {
                throw new ArgumentNullException(nameof(grant));
            }

            _grants[credentialId] = grant;
        }

        /// <inheritdoc />
        public void Delete(string credentialId)
        {
            if (string.IsNullOrWhiteSpace(credentialId))
            {
                return;
            }

            _grants.TryRemove(credentialId, out _);
        }

    }

}
