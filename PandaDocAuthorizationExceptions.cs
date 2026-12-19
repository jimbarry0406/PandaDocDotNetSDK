using System;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// The stored OAuth grant can no longer be refreshed: PandaDoc answered <c>invalid_grant</c>, or no refresh token is stored.
    /// A person must approve the app again (<see cref="PandaDocWorkspaces.Authorize"/>). Retrying the same call does not help.
    /// After this is thrown for a connected workspace, <see cref="PandaDocConnectedWorkspace.NeedsReauthorization"/> is true
    /// and the SDK stops calling the token endpoint for it until the workspace is connected again. Calls keep using the current
    /// access token until it expires, then throw this exception without calling the token endpoint.
    /// </summary>
    public class PandaDocReauthorizationRequiredException : PandaDocRejectedException
    {

        /// <summary>Creates the exception. The message must not contain a token, a code, or a response body.</summary>
        public PandaDocReauthorizationRequiredException(string message, string? workspaceId, Exception? innerException = null)
            : base(message, innerException)
        {
            WorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
        }

        /// <summary>The workspace whose grant failed. Null for a code exchange that had no workspace yet.</summary>
        public string? WorkspaceId { get; }

        /// <summary>
        /// The grant whose refresh token PandaDoc refused, or that had no refresh token: the one actually sent, not a later store read.
        /// Null when no grant was read. Never logged.
        /// </summary>
        internal PandaDocOAuthGrant? RefusedGrant { get; set; }

    }

    /// <summary>
    /// The OAuth redirect cannot be completed: its <c>state</c> does not match, was not issued by this app, expired, or was already used;
    /// or PandaDoc returned an <c>error</c> such as <c>access_denied</c>. No code was exchanged.
    /// <see cref="Error"/> is the provider's error code when it is a plain token, otherwise null. The redirect query is never copied.
    /// </summary>
    public class PandaDocOAuthRedirectException : PandaDocRejectedException
    {

        /// <summary>Creates the exception. The message must not contain the code, the state, or the redirect query.</summary>
        public PandaDocOAuthRedirectException(string message, string? error = null, Exception? innerException = null)
            : base(message, innerException)
        {
            Error = error;
        }

        /// <summary>The provider's <c>error</c> value, such as <c>access_denied</c>, when it was a plain token. Null for a state failure.</summary>
        public string? Error { get; }

    }

    /// <summary>
    /// <see cref="PandaDocWorkspaces.ProvisionApiKeyAsync"/> created a workspace, and maybe a user and an API key, but did not finish.
    /// Nothing is deactivated or revoked. The ids say what exists. The API key itself is never copied here, into <see cref="Exception.Message"/>,
    /// or into <see cref="Exception.ToString"/>; when <see cref="ApiKeyCreated"/> is true, revoke or rotate that user's key in PandaDoc.
    /// </summary>
    public class PandaDocProvisioningException : PandaDocRejectedException
    {

        /// <summary>Creates the exception. The message must not contain an API key.</summary>
        public PandaDocProvisioningException(string message, string workspaceId, string? userId, bool apiKeyCreated, Exception? innerException = null)
            : base(message, innerException)
        {
            WorkspaceId = workspaceId;
            UserId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
            ApiKeyCreated = apiKeyCreated;
        }

        /// <summary>The workspace PandaDoc created.</summary>
        public string WorkspaceId { get; }

        /// <summary>The service user PandaDoc created, or null when that step did not finish.</summary>
        public string? UserId { get; }

        /// <summary>True when PandaDoc issued an API key for <see cref="UserId"/> before provisioning failed.</summary>
        public bool ApiKeyCreated { get; }

    }

}
