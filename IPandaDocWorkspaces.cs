using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// The workspace registry a host calls: connect, approve, look up, and disconnect workspaces.
    /// <see cref="PandaDocWorkspaces"/> implements it; an application test fakes it.
    /// </summary>
    public interface IPandaDocWorkspaces
    {

        /// <summary>The organization client: workspaces, users, and API keys.</summary>
        IPandaDocClient Organization { get; }

        /// <summary>Installs an API key for a workspace the host already knows. Does not call PandaDoc.</summary>
        PandaDocConnectedWorkspace ConnectApiKey(string workspaceId, string name, string apiKey, string? quotaOwnerId = null);

        /// <summary>Installs the grant already stored for this workspace. Does not call PandaDoc.</summary>
        Task<PandaDocConnectedWorkspace> ConnectOAuthAsync(string workspaceId, string name, string? quotaOwnerId = null, CancellationToken cancellationToken = default);

        /// <summary>Binds a grant that has no workspace id yet. Reads <c>members/current</c> once.</summary>
        Task<PandaDocConnectedWorkspace> ConnectOAuthGrantAsync(string name, PandaDocOAuthGrant grant, string? quotaOwnerId = null, CancellationToken cancellationToken = default);

        /// <summary>Starts an approval and records its state.</summary>
        Task<PandaDocOAuthStart> AuthorizeAsync(string scope = PandaDocOAuth.DefaultScope, CancellationToken cancellationToken = default);

        /// <summary>Exchanges the redirect for the state <paramref name="start"/> carries and connects the member's workspace.</summary>
        Task<PandaDocConnectedWorkspace> CompleteAuthorizationAsync(string name, string redirect, PandaDocOAuthStart start, string? quotaOwnerId = null, CancellationToken cancellationToken = default);

        /// <summary>Exchanges the redirect for a state this registry issued and connects the member's workspace.</summary>
        Task<PandaDocConnectedWorkspace> CompleteAuthorizationAsync(string name, string redirect, string state, string? quotaOwnerId = null, CancellationToken cancellationToken = default);

        /// <summary>Finishes a stored approval after <c>members/current</c> failed.</summary>
        Task<PandaDocConnectedWorkspace> RetryAuthorizationAsync(string name, string state, string? quotaOwnerId = null, CancellationToken cancellationToken = default);

        /// <summary>Deletes a pending grant. Returns false when there was none.</summary>
        Task<bool> AbandonAuthorizationAsync(string state, CancellationToken cancellationToken = default);

        /// <summary>Workspaces this process has connected, sorted by workspace id.</summary>
        IReadOnlyList<PandaDocConnectedWorkspace> Connected();

        /// <summary>The flow for a connected workspace. Throws <see cref="KeyNotFoundException"/> when it is not connected.</summary>
        IPandaDocWorkspaceFlow For(string workspaceId);

        /// <summary>The flow for a workspace a connect call returned.</summary>
        IPandaDocWorkspaceFlow For(PandaDocConnectedWorkspace workspace);

        /// <summary>The flow for a connected workspace, or false.</summary>
        bool TryGet(string workspaceId, out IPandaDocWorkspaceFlow? flow);

        /// <summary>Drops the workspace from this process and deletes its stored grant.</summary>
        Task<bool> DisconnectAsync(string workspaceId, CancellationToken cancellationToken = default);

        /// <summary>Lists the organization's workspaces. Does not connect them.</summary>
        Task<IReadOnlyList<WorkspaceListItem>> ListAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Walks failed webhook deliveries for every connected workspace. A workspace that fails or stops at its page cap does not stop the others;
        /// after the last workspace this throws <see cref="PandaDocWorkspaceWalkException"/> naming each workspace it did not finish.
        /// </summary>
        IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> EnumerateFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// Walks failed webhook deliveries for every connected workspace. Each workspace that fails (<see cref="PandaDocSkipKind.Failed"/>) or stops at its
        /// page cap (<see cref="PandaDocSkipKind.Truncated"/>, with the <see cref="PandaDocPageLimitException"/> and its resume page) is added to
        /// <paramref name="skipped"/> and the walk goes on without throwing. A null <paramref name="skipped"/> behaves like the overload without it.
        /// </summary>
        IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> EnumerateFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to, ICollection<PandaDocSkippedWorkspace>? skipped, CancellationToken cancellationToken = default);

        /// <summary>Creates a workspace, an admin service user, and an API key, then connects the key.</summary>
        Task<PandaDocProvisionResult> ProvisionApiKeyAsync(PandaDocWorkspaceProvision request, CancellationToken cancellationToken = default);

    }

}
