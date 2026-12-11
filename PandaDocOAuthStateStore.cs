using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>One OAuth <c>state</c> this app issued, the scope it asked for, and when it stops being accepted.</summary>
    public sealed class PandaDocOAuthIssuedState
    {

        /// <summary>The random state value sent in the authorize URL. Treat it as a secret until it is used.</summary>
        public required string State { get; init; }

        /// <summary>The scope the authorize URL asked for. The code exchange sends the same scope.</summary>
        public required string Scope { get; init; }

        /// <summary>Wall-clock time after which the state is rejected. Set from <see cref="PandaDocClientOptions.AuthorizationStateLifetime"/>.</summary>
        public required DateTimeOffset ExpiresAt { get; init; }

        /// <summary>Describes the state without its value.</summary>
        public override string ToString()
        {
            return "PandaDocOAuthIssuedState(scope=" + Scope + ", expires=" + ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

    }

    /// <summary>
    /// Remembers the OAuth states this app issued so a redirect is accepted only for a state the app started, once, before it expires.
    /// Use a shared store (a database or a distributed cache) when the redirect can reach a different instance than the one that called
    /// <see cref="PandaDocWorkspaces.AuthorizeAsync"/>.
    /// </summary>
    public interface IPandaDocOAuthStateStoreAsync
    {

        /// <summary>Saves one issued state.</summary>
        ValueTask SaveAsync(PandaDocOAuthIssuedState issued, CancellationToken cancellationToken = default);

        /// <summary>
        /// Removes and returns the state, or returns null when it is unknown or was already taken.
        /// Two callers taking the same state must not both receive it.
        /// </summary>
        ValueTask<PandaDocOAuthIssuedState?> TakeAsync(string state, CancellationToken cancellationToken = default);

    }

    /// <summary>
    /// A state store whose operations finish without waiting. Every synchronous store is also an <see cref="IPandaDocOAuthStateStoreAsync"/>.
    /// The synchronous <see cref="PandaDocWorkspaces.Authorize"/> needs a store of this kind; with an async-only store, call <see cref="PandaDocWorkspaces.AuthorizeAsync"/>.
    /// </summary>
    public interface IPandaDocOAuthStateStore : IPandaDocOAuthStateStoreAsync
    {

        /// <summary>Saves one issued state.</summary>
        void Save(PandaDocOAuthIssuedState issued);

        /// <summary>Removes and returns the state, or returns null when it is unknown or was already taken.</summary>
        PandaDocOAuthIssuedState? Take(string state);

        /// <inheritdoc />
        ValueTask IPandaDocOAuthStateStoreAsync.SaveAsync(PandaDocOAuthIssuedState issued, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Save(issued);
            return default;
        }

        /// <inheritdoc />
        ValueTask<PandaDocOAuthIssuedState?> IPandaDocOAuthStateStoreAsync.TakeAsync(string state, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<PandaDocOAuthIssuedState?>(Take(state));
        }

    }

    /// <summary>
    /// Holds issued states for this process only. Use it when the redirect always reaches the process that started the approval.
    /// Expired states are dropped whenever a new one is saved.
    /// </summary>
    public sealed class PandaDocMemoryOAuthStateStore : IPandaDocOAuthStateStore
    {

        private readonly ConcurrentDictionary<string, PandaDocOAuthIssuedState> _states = new ConcurrentDictionary<string, PandaDocOAuthIssuedState>(StringComparer.Ordinal);

        /// <inheritdoc />
        public void Save(PandaDocOAuthIssuedState issued)
        {
            if (issued == null)
            {
                throw new ArgumentNullException(nameof(issued));
            }

            if (string.IsNullOrWhiteSpace(issued.State))
            {
                throw new ArgumentException("A state is required.", nameof(issued));
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var pair in _states)
            {
                if (pair.Value.ExpiresAt <= now)
                {
                    _states.TryRemove(pair);
                }
            }

            _states[issued.State] = issued;
        }

        /// <inheritdoc />
        public PandaDocOAuthIssuedState? Take(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
            {
                return null;
            }

            return _states.TryRemove(state, out var issued) ? issued : null;
        }

    }

}
