# Using workspaces

Connect a workspace, then call `For`. The document calls are the same whether the credential is an API key or an OAuth grant.

An API key is issued for one workspace. The create-key response includes that workspace id. An OAuth token response does not, so the first approval reads `members/current` once. Later starts do not.

```csharp
string workspaceId = /* the id from key creation or ProvisionApiKeyAsync */;
string name = "Primary"; // your log label; it is not sent
string apiKey = /* the key you saved */;
string? userId = /* the user that owns the key, when you have one; it is the quota owner */;

var workspace = workspaces.ConnectApiKey(workspaceId, name, apiKey, quotaOwnerId: userId);
var documents = workspaces.For(workspace);
```

```csharp
// Sign-in request: keep start in the signed-in user's server-side session, then send the browser to start.Url.
var start = await workspaces.AuthorizeAsync();
session.Set("pandadoc-oauth-start", start); // your session store
return Redirect(start.Url.AbsoluteUri);

// Callback request, before start.ExpiresAt: take start from that same user's session, never from the redirect.
var start = session.Take<PandaDocOAuthStart>("pandadoc-oauth-start");
var workspace = await workspaces.CompleteAuthorizationAsync(name, redirect, start);
```

CSRF: the `state` in the redirect proves nothing by itself, because an attacker can send a victim a redirect carrying the attacker's own code and a state the attacker started. Store `start` (the `PandaDocOAuthStart`) in the user's session when you call `AuthorizeAsync`, and pass that stored object to `CompleteAuthorizationAsync`. Never read the state from the redirect query and pass it back in. The registry then requires the redirect's state to equal the one in that user's session, issued here, unused, and unexpired.

The next process, with the same store, passes the owner recorded on the first result:

```csharp
string quotaOwnerId = /* workspace.QuotaOwnerId from the first connect */;

var workspace = await workspaces.ConnectOAuthAsync(workspaceId, name, quotaOwnerId);
var documents = workspaces.For(workspace);
```

Either way, the document calls are the same:

```csharp
var created = await documents.CreateDocumentOnceAsync(input, token);
await documents.SendDocumentOnceAsync(created.Document, new SendDocumentInput { Body = new DocumentSendRequest() });
var status = await documents.WaitUntilDocumentAsync(created.Document, DocumentStatusEnum.DocumentCompleted, TimeSpan.FromMinutes(2));
using var file = await documents.DownloadDocumentStreamAsync(created.Document, new DownloadDocumentInput());
```

Upload and markdown create use the same token and return `PandaDocCreatedDocument`:

```csharp
var uploaded = await documents.CreateDocumentFromUploadOnceAsync(upload, token);
var markdown = await documents.CreateDocumentFromMarkdownUploadOnceAsync(markdownUpload, token);
```

`For` returns a `PandaDocWorkspaceClient`, which implements `IPandaDocWorkspaceFlow`. It wraps a `PandaDocClient` instead of inheriting from it, so there is one method per call and no hidden overload. Its create returns a `PandaDocCreatedDocument`. Store `created.Document`. A ref for another workspace fails before HTTP.

Workspace calls do not change the input you pass. When the input has no document id, the call sends a copy with the ref's id. When the input names a different document, the call throws `ArgumentException` before HTTP.

For any other generated method, call `Ensure(document)` and then `documents.Client` with `document.DocumentId`. `Client` is the same workspace client, with the same credential, refresh, and caps.

Code that needs a fake registry can depend on `IPandaDocWorkspaces`. Its `For` returns `IPandaDocWorkspaceFlow`.

API-key calls send `Authorization: API-Key {key}`. OAuth calls send `Authorization: Bearer {access_token}`. The name you pass to connect is a log label. It is not sent. This SDK does not send a workspace header.

## API key

`ProvisionApiKeyAsync` creates a workspace, a service user, and a key, then connects the key. When a step fails after the workspace exists, cancellation included, it throws `PandaDocProvisioningException` with `WorkspaceId`, `UserId`, and `ApiKeyCreated`; the original exception (for a cancel, an `OperationCanceledException`) is its `InnerException`. A cancel during the key call can leave `ApiKeyCreated` false although PandaDoc issued a key: when the inner exception is a `PandaDocCanceledException` with `Sent` true, check that user's keys. Nothing is deactivated or revoked, and the key itself is never in the exception: when `ApiKeyCreated` is true, revoke or rotate that user's key.

Save the API key yourself. The token store does not hold API keys. The workspace id is the one from key creation or from `ProvisionApiKeyAsync`. After provision, the workspace is already connected. The next process calls `ConnectApiKey` with that id, that name, the saved key, and that user id.

`ConnectApiKey` does not call PandaDoc. Connecting the same key again leaves the open client and an in-flight call alone. A different label updates that client.

`UserId` on the connect result is set only when `members/current` returned one. An API key leaves it null. `QuotaOwnerId` is the local rate-limit window. Save that value and pass it on the next start. `For` and `Disconnect` take the connect result, or the workspace id.

## OAuth

Pass a token store whenever an OAuth app is passed. `AddPandaDocWorkspaces` throws `InvalidOperationException` starting with `PandaDoc` when `OAuth:ClientId`, `OAuth:ClientSecret`, and `OAuth:RedirectUri` are all present and no store was passed, and when some but not all of the three are set (the message names the missing keys, never the values). The constructor that takes an OAuth app throws the same way when the store is null. `new PandaDocMemoryTokenStore()` is for a test or a single process. An API-key-only registry does not need a store. The SDK does not write a token file.

A store implements `IPandaDocTokenStoreAsync`. A store whose calls are in memory can implement `IPandaDocTokenStore`, the synchronous form, which is also an async store. The registry never holds its in-memory lock while it calls the store. Store calls for one credential id are serialized by a per-credential lock, so a read-modify-write cannot interleave, and a slow database read for one workspace does not stall the others. A store must not call back into the registry for the credential it is serving; that call would wait on the lock the store call holds. With an async-only store, use `ConnectOAuthAsync`, `AuthorizeAsync`, `AbandonAuthorizationAsync`, and `DisconnectAsync`; the synchronous forms throw `InvalidOperationException` (`Authorize` too, because it deletes expired pending grants). `Authorize` and `AbandonAuthorization` also need a synchronous `IPandaDocOAuthStateStore`.

A grant holds a refresh token, which is a long-lived credential. Encrypt it at rest. In ASP.NET Core, use an `IDataProtector`:

```csharp
sealed class ProtectedTokenStore : IPandaDocTokenStoreAsync
{
    private readonly IDataProtector _protector;
    private readonly IGrantTable _table; // your database table: one row per credential id

    public ProtectedTokenStore(IDataProtectionProvider provider, IGrantTable table)
    {
        _protector = provider.CreateProtector("PandaDoc.OAuthGrant.v1");
        _table = table;
    }

    public async ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        var sealedText = await _table.ReadAsync(credentialId, cancellationToken);
        return sealedText == null ? null : JsonSerializer.Deserialize<PandaDocOAuthGrant>(_protector.Unprotect(sealedText));
    }

    public async ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        await _table.UpsertAsync(credentialId, _protector.Protect(JsonSerializer.Serialize(grant)), cancellationToken);
    }

    public async ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        await _table.DeleteAsync(credentialId, cancellationToken);
    }
}
```

Write the whole grant in one statement so a crash cannot leave a new access token beside an old refresh token. Persist the data-protection key ring; a lost key ring means every workspace needs a new approval. Do not log the token, and do not log the grant: its `ToString` leaves the tokens out for that reason.

The first approval is `AuthorizeAsync`, then the browser, then `CompleteAuthorizationAsync` before `start.ExpiresAt` (`AuthorizationStateLifetime`, 15 minutes by default). The registry records each state it issues, with its scope and expiry, in an `IPandaDocOAuthStateStoreAsync`. The default is in memory; a web farm whose callback can land on another server passes a shared one. `CompleteAuthorizationAsync` takes the state out of that store before the code is exchanged. A state the registry did not issue, an expired state, and a state already used throw `PandaDocOAuthRedirectException` and the code is not sent. So does a redirect with a different state, or one that carries `error=`; `Error` holds the provider's error code. Save `start.State` before the browser returns: `RetryAuthorizationAsync` needs that state after a restart.

The redirect URI must be https. Plain http is allowed only for `localhost` or a loopback address. The same rule applies to a webhook subscription URL. The next process is `ConnectOAuth`. It does not call `members/current`, so `UserId` on its result is null; only a reconnect in the process that approved keeps the user id from the approval. Switching a workspace to the other credential is one connect call, then the same `For`, create, send, wait, and download.

Save `QuotaOwnerId` from the connect result and pass it on the next start. That is the window this process will use. The hold key stays `ws:{workspaceId}`.

If the members call fails after the code was stored, `RetryAuthorizationAsync(name, state)` finishes it within `PendingAuthorizationLifetime` (1 hour by default). After that the pending grant is deleted and the user approves again. `AbandonAuthorizationAsync(state)` takes the issued state out of the state store and drops the pending grant; it returns true when there was one, stored or held in this process's memory. With a shared state store, a redirect that arrives afterwards on any server throws `PandaDocOAuthRedirectException` before the code is sent. A cancel before the token POST does not spend the code. A cancel after the POST was sent stops the wait only: the exchange finishes and stores the pending grant. An abandon in the same process is final even while that exchange is still running: the registry remembers the abandoned state for the longer of `PendingAuthorizationLifetime` and `AuthorizationStateLifetime`, plus the longest a sent token POST can still run (see `AuthorizationDrainTimeout`); the exchange deletes its `pending:{state}` row instead of writing it, and `RetryAuthorizationAsync` and the binding refuse that state. That memory is per process. An abandon on another server takes the state and deletes a stored `pending:{state}` row; the server running the exchange re-reads that row under its own lock before it binds, and refuses when the row is gone. It cannot see an abandon whose delete lands after that re-read and before its workspace write, nor stop the exchange from writing a row the abandon has not yet seen; closing those windows would need a compare-and-swap in the store, which the registry does not assume. A grant that could not be stored as a row lives only in the exchanging server's memory, so an abandon elsewhere does not reach it. To make an abandon final, run it on the server that took the redirect; otherwise abandon again after that exchange ends, and check `Connected()` there and `DisconnectAsync` the workspace if it was bound anyway. Abandoning a state the registry never issued or tracked changes nothing and is not remembered.

Expired pending grants are deleted by the process that recorded them, on its next `AuthorizeAsync`; a delete that fails is tried again on the next one. Grants left by a process that stopped are in no process's list. Delete them in the store: every row whose credential id starts with `pending:` and whose `IssuedAt` is older than `PendingAuthorizationLifetime`.

`ConnectOAuthGrantAsync` is the rare path: a grant in hand and no workspace id. It reads `members/current` and binds that workspace. It deletes the source only when the grant is a pending one. A grant already stored for a different workspace throws `PandaDocRejectedException` and stays where it is. So does a pending grant whose approval this process abandoned, and a grant stored for this workspace when the store now holds a different grant there (another process refreshed or reconnected it): nothing is overwritten; read the stored grant again.

When PandaDoc answers a refresh with `invalid_grant`, the SDK reads the store again first: when another process sharing the store already rotated the grant, that stored grant is used and nothing fails. The refused grant is the one the refresh actually sent, so a grant another process stores a moment later is adopted, not mistaken for the refused one. Otherwise, or when the grant has no refresh token, the call throws `PandaDocReauthorizationRequiredException`, a `PandaDocRejectedException` with the `WorkspaceId`. The workspace is marked `NeedsReauthorization` in `Connected()` and the SDK stops calling the token endpoint for it. Later calls keep using the current access token until it expires; after that they throw the same exception without calling the token endpoint. While the token still works, a call reads the store (no token call) at most once per `AccessTokenRefreshRetryDelay`, so a grant another process stores after losing a refresh race, or after a new approval, clears the flag within that delay; a store read that fails is ignored until the next window. Before each throw the registry reads the store once; a grant there other than the refused one, from another process's refresh or approval, is installed and clears the flag. Send the user through `AuthorizeAsync` again; a connect with a different grant, or an API key, clears the flag too. Connecting the grant PandaDoc refused does not.

Once a refresh POST has been sent it runs to completion, and its grant is stored, even when every caller cancelled or the registry was disposed: PandaDoc has already rotated the refresh token, and the response is the only copy of the new one. The write is a compare-and-swap on the store: it happens only while the stored grant is still the one the POST spent. A disconnect (nothing stored) is not undone and a newer approval (another grant stored) is not overwritten, while a switch to an API key or a new quota owner still keeps the rotated refresh token. Once `Dispose` starts on a `PandaDocOAuth`, no new token POST is sent: a refresh or exchange that has not sent yet throws `ObjectDisposedException` and PandaDoc is not called. `Dispose` waits for POSTs already sent before it closes its connections: up to the attempt timeout of each try plus each 429 wait that `AuthorizationRateLimitRetries` allows, plus the waits between token store write tries (`TokenStoreWriteAttempts` - 1 times `TokenStoreWriteRetryDelay`), never longer than `AuthorizationDrainTimeout` (default 2 minutes). That cap can cut off a slow store write, leaving the rotated grant unstored. A POST still running at that deadline is aborted, and its caller gets `ObjectDisposedException`, not a timeout; its rotated grant, if PandaDoc issued one, is lost and the workspace needs a new approval.

When the store write after a successful refresh or exchange throws, it is tried `TokenStoreWriteAttempts` times (default 3), `TokenStoreWriteRetryDelay` apart (default 200 ms). When every try fails, the failure is reported once through `OnCall` for the token path, and the new grant is still returned. A refreshed grant is kept in memory by that `PandaDocOAuth` and used for the credential, and the write is tried again on later calls for it, at most once per `TokenStoreWriteRetryDelay`, until it succeeds. Those later tries run only when no refresh for the credential is in flight, so they never race the refresh's own write; a refresh of the unsaved grant writes over whichever earlier grant the store still holds. If the store meanwhile holds a different grant (another process, a disconnect, a new approval), the store wins and the unsaved grant is dropped. Other processes sharing the store still see the spent refresh token until the write succeeds, and a process restart before then loses the rotated grant, so fix a failing store promptly. If PandaDoc refuses an unsaved grant with `invalid_grant`, it is dropped and the grants it replaced are remembered as spent: they are never adopted or refreshed again, and the workspace reports that it needs a new approval. An exchanged grant that cannot be stored under `pending:{state}` is only returned; `CompleteAuthorizationAsync` binds the workspace from that grant in hand and writes it under the workspace's credential id, as long as the approval was not abandoned or swept meanwhile. If `members/current` fails in that case, or the caller cancelled first, the process keeps that grant in memory until `PendingAuthorizationLifetime` passes (swept on the next authorize, complete, retry, or abandon), the state is bound, it is abandoned, or the registry is disposed, and `RetryAuthorizationAsync` binds it from there. Only a grant whose row write failed binds without a row: when the row was stored and is gone, the bind is refused. If this process stored the row and nothing here abandoned it, the refusal says the row is not visible: if another server abandoned the approval it stays refused; otherwise check that the store is read-your-writes consistent and call `RetryAuthorizationAsync` with the same state. Only that process holds it: after a restart, or on another server, there is nothing to retry and the member must approve again. The token store must give read-your-writes consistency per credential id: an eventually consistent replica or a stale cache is not supported, because the SDK compares what it reads with what it wrote to protect rotated refresh tokens. Token and `members/current` calls are always bounded: when the `Once` policy's attempt and overall timeouts are both infinite, `AuthorizationDrainTimeout` is the attempt timeout.

When a proactive refresh fails for another reason, including a token store read that throws, and the current token has not expired, the call goes out with the current token. A grant this process could not store is used the same way while the store is down. With no unexpired token, the store error surfaces. The failure is reported once through `OnCall`, for the token path, with the workspace id. The next attempt waits `AccessTokenRefreshRetryDelay` (1 minute by default).

## What is connected

`EnumerateFailedDeliveriesAsync` walks every connected workspace in id order. A workspace whose walk fails, for example with `PandaDocReauthorizationRequiredException`, or stops at `WebhookEventMaxPages` (`PandaDocPageLimitException`), does not stop the others. Without a skipped list, the walk throws `PandaDocWorkspaceWalkException` after the last workspace; its `Skipped` names each workspace not finished, so a partial walk never looks complete. Pass an `ICollection<PandaDocSkippedWorkspace>` (both overloads are on `IPandaDocWorkspaces`) to collect them instead and finish without throwing. Each entry has `WorkspaceId`, `Error`, and `Kind`: `Failed`, or `Truncated` when `Error` is the `PandaDocPageLimitException` whose `ResumePage` continues that workspace with `EnumerateWebhookEventsAsync`. Cancellation, or disposing the registry (`ObjectDisposedException`, also when it happens while a workspace's page is loading), ends the walk at once and is never reported as a skipped workspace. A workspace disconnected during the walk is left out and not reported.

`Connected()` is this process. A key in config and a grant in the store are not connected until those calls run. `ListAsync` lists the organization's workspaces and does not connect them.

`DisconnectAsync` (or `Disconnect` with a synchronous store) forgets the workspace here, deletes a stored grant, and closes every client `For` returned for it: at once when it has no request running, otherwise when the last response you hold is disposed. It does not call PandaDoc. The API key can be connected again. OAuth needs a new approval.

`AddPandaDocWorkspaces` registers `PandaDocWorkspaces` and the token store. It does not register `PandaDocClient` or `IPandaDocClient`. Organization calls use `PandaDocWorkspaces.Organization`. Document calls use `For`. `AddPandaDocClient` is unchanged. Calling both throws. The registry built by dependency injection owns the organization client and its `PandaDocOAuth`, and disposes both. A registry built around a client and a `PandaDocOAuth` the host passed in disposes neither.

## Limits

Two processes can still both create and both send.

Open clients share one `MaxInFlight` and one `MaxQueuedRequests`. `WorkspaceMaxInFlight` is per workspace: every client `For` returned for that workspace draws on the same cap. The registry caches `WorkspaceCacheCapacity` clients. Eviction and a reconnect with the same scheme and quota owner only drop a client from that cache. A client you still hold keeps working, sends the workspace's live credential, and counts against the cap; after eviction, `For` returns that same client again rather than building another. A connect that changes the scheme or the quota owner closes the clients built for the old one, each once its own requests finish; call `For` again. `Disconnect` and `Dispose` close every client, each once its requests finish. The process cap still applies. Each quota owner keeps its own published window. A scheme switch does not clear a pause already open for that workspace.

A multi-request call such as `WaitUntilDocumentAsync` keeps the credential it started with, and each request reads that credential's current secret, so a refresh in the middle of the call is picked up. A 401 on a Bearer call refreshes and resends once; a body that cannot be resent is not resent, but the refresh still runs for the next call. A download that gets 401 is refreshed and fetched again. `UseBearer` sticks until a refresh runs. A stored grant already inside `AccessTokenRefreshLead` refreshes on the next call and replaces that manual token.
