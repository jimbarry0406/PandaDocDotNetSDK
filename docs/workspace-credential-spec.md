# Workspace and credential implementation spec

The consumer API is [Using workspaces](using-workspaces.md). This file is the original implementation spec, updated to the shipped names: connect with `ConnectApiKey`, `ConnectOAuth`/`ConnectOAuthAsync`, or `AuthorizeAsync` and `CompleteAuthorizationAsync`, then call `For`. Create with `CreateDocumentOnceAsync`.

Implement this document. It extends the shipped one-key client. It does not replace that client.

Do not commit. Do not call the live PandaDoc API. Do not print, log, or put into an exception message an API key, access token, refresh token, authorization code, or client secret. Do not read `client_setup.local.json`. Do not hand-edit anything under `Generated/`. `./generate.sh` destroys those edits. New helpers go in new files or in partials outside `Generated/`.

Follow the tunable-settings rules in `AGENTS.md`. Every new retry, timeout, page size, cache size, and lead time is a property on `PandaDocClientOptions`, documented with its unit and default, initialized there, and checked in `Validate()`. Protocol facts stay named constants beside the code that uses them. Do not add a defaults file, a gitignored override file, or a runtime JSON read. The API key, client id, client secret, and redirect URI are secrets, not tuning properties.

Tests are local fakes only:

```bash
export PATH="$PWD/.dotnet:$PATH"
export DOTNET_ROOT="$PWD/.dotnet"
export DOTNET_CLI_HOME="$PWD/.dotnet-home"
export NUGET_PACKAGES="$PWD/.nuget/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet run --project Test/PandaDocResilienceTests --nologo
```

`dotnet` is not on `PATH`. The existing suite must still print `all checks passed`. Add the new checks to that project. A test that needs its own gate uses a unique credential. Do not record failures on the anonymous gate (a request with no `Authorization` header).

## What already exists

- Target `net10.0`. Hand-written resilience sits beside NSwag output in `Generated/PandaDocApi.g.cs` and `Generated/PandaDocOperations.g.cs`.
- `PandaDocClient.ForSandbox` / `ForProduction(string apiKey)` build one client. Production defaults are 64 in flight and 32 queued. Sandbox defaults are 4 and 5. Past that, the call throws `PandaDocBusyException`. `HttpClient.Timeout` stays `InfiniteTimeSpan`.
- `PandaDocResilienceHandler.SendAsync` starts with `ApiKey?.Apply(request)`, which always writes `Authorization: API-Key {secret}`.
- `PandaDocRateGate.Shared` keys the gate by the SHA-256 of the `Authorization` header. Holds in `PandaDocHoldMap.For(scope, credential)` use that same hash. `UseLimits` and `UseQuotaShares` keep the first caller's values and throw on a mismatch. The throw message must not contain the secret.
- `QuotaShares` divides the published rpm after the unlimited check. The handler passes raw rpm into `EnterAsync`. `gate.Pace` is only for queue spacing. Do not pace twice.
- Create-once, send-once, and reminder-once are in-process. An uncertain timeout holds for `CreateHoldFor` / `SendHoldFor` (default 2 minutes) up to 256 entries. A full map throws. A live reservation is never evicted. Two processes can still both create and both send. Leave that as it is.
- `UseApiKey` replaces the secret on the next request. Calls already inside `SendAsync` keep the secret they started with. A blank key throws and the current key stays. This method exists only on a client created with a key.
- `AddPandaDocClient` registers one singleton and throws on a second registration. Configuration section name is `PandaDoc`.
- `POST /oauth2/access_token` is already in the `once` retry class. The generated `CreateAccessTokenAsync` sends `application/x-www-form-urlencoded`. Its body type is `OAuth2CreateAccessTokenRequest`, which has `Grant_type`, `Client_id`, `Client_secret`, `Code`, and `Scope`. It has no `refresh_token` property. `OAuth2RefreshAccessTokenRequest` is a separate generated type and is not the `Body` of `CreateAccessTokenInput`. Use a hand-written form POST for both grants.
- Generated property names use the spec's snake-style identifiers: `Access_token`, `Refresh_token`, `Expires_in`, `User_id`, `Workspace_id`.
- `PandaDocCallNotice` is built in `PublishCall`. Meter `PandaDoc.Client` records `pandadoc.calls`, `pandadoc.upstream`, and `pandadoc.local_wait` with tags `operation`, `kind`, `bucket`, and `status` when a status exists. No body, document id, or secret is a tag.
- Documents cannot be moved between workspaces. Do not add a move method.
- The public spec implies a workspace from the API key or the OAuth token. It publishes no header that aims one token at another workspace. Do not invent one.
- PandaDoc counts rate limits per user. Keys owned by one user share one window. An API key is issued for one workspace. Creating a key accepts `user_id` so another Admin in that workspace owns it. The owner must be an Admin. `ApiKeyTypeEnum` is `production` or `sandbox`.
- OAuth is authorization-code only. Authorize URL: `https://app.pandadoc.com/oauth2/authorize` with `client_id`, `redirect_uri`, `scope`, `response_type=code`, and `state`. The code lasts 60 seconds and works once. `expires_in` on a successful token response is currently 31535999 seconds. Read the value from the response. Do not hard-code a year. Header for later calls: `Authorization: Bearer {access_token}`.
- `CreateWorkspace` returns `Id` and `Name`. `CreateUser` takes `User` (`Email`, `First_name`, `Last_name`), `Workspaces` (`Workspace_id`, `Role`), and `License`. Role `Admin` is `WorkspaceMemberRoleEnum.Admin`. License `Full` is `UserLicenseEnum.Full`. The response has `User_id` and membership ids. `CreateApiKey` returns `Key` once.

## Out of scope

- A durable idempotency store. Two processes can still both create and both send.
- A database, Redis, or any token file written by the SDK. The host persists grants through `IPandaDocTokenStoreAsync` (or the synchronous `IPandaDocTokenStore`), encrypted at rest.
- A webhook endpoint. The host still receives webhooks. Catch-up stays per workspace client.
- Redacting response bodies in exception `Message` or `ToString`. Leave gap 6 skipped.
- Per-end-user login, a browser, or an HTTP listener. The host opens the authorize URL and hands the redirect back.
- A client-credentials grant.
- PDF or markdown create-once. Create-once remains `CreateDocumentAsync` only.
- Per-workspace option overrides. Every workspace client built by the registry shares the registry's `PandaDocClientOptions`.
- Keyed DI of one client per workspace.

## Outcome

A host keeps one organization client for setup, then asks the registry for a workspace by id. Document calls go through that workspace client. The credential behind the workspace is either an API key or a bearer grant. The rate gate, the circuit, and the holds follow a stable credential id, so replacing the secret does not open a second window and does not forget an uncertain create. A document comes back as a workspace id plus a document id. A later call whose ref names another workspace fails before HTTP.

## 1. Stable credential

Add `PandaDocCredential` in a new file. The one-key client may keep `PandaDocApiKey` and adapt it, or `PandaDocApiKey` may become a thin API-key credential. Existing `ForSandbox`, `ForProduction`, `UseApiKey`, and `AddPandaDocClient` stay source-compatible.

Fields:

- `Id`: stable, non-secret. For a legacy one-key client that does not pass an id, `Id` is the SHA-256 hex of `API-Key {secret}` so today's gates stay put.
- `QuotaOwnerId`: when null or blank, the owner is `Id`.
- `Scheme`: `ApiKey` or `Bearer`.
- The current secret, replaced under a lock. `Apply(HttpRequestMessage)` removes `Authorization` and writes `API-Key {secret}` or `Bearer {secret}`.

`UseApiKey` replaces the secret and keeps `Id` and `QuotaOwnerId`. A blank or whitespace secret throws `ArgumentException` before the swap. The next request carries the new secret. Calls already inside `SendAsync` keep the secret they read at the start of `Apply`.

Add `UseBearer(string accessToken)` with the same blank check, on a client whose scheme is `Bearer`. Calling `UseApiKey` on a bearer client, or `UseBearer` on an API-key client, throws `InvalidOperationException` whose message starts with `PandaDoc`.

Put the stable id on the request with `HttpRequestMessage.Options`, not with an HTTP header:

- `HttpRequestOptionsKey<string>` named for the credential id
- `HttpRequestOptionsKey<string>` named for the quota owner id

`PandaDocRateGate.Credential` and the hold-map key use, in order:

1. The quota-owner option, when present.
2. The credential-id option, when present.
3. The SHA-256 hex of the `Authorization` header, which is today's behavior.
4. `anonymous` when the header is missing.

Hash the owner and the credential id before they become dictionary keys. Do not retain the raw owner string in the gate dictionary. A mismatch thrown by `UseLimits` or `UseQuotaShares` must not contain the secret, the owner id, or the credential id.

`InstallLimits` probes with the same options the handler will see, so the one-key client and the workspace client configure the gate they will actually use.

Token path: if the request path ends with `/oauth2/access_token`, `Apply` does not run and the handler does not add `Authorization`. A caller-supplied `Authorization` on that path is removed before send.

## 2. OAuth

Add `PandaDocOAuth`, `PandaDocOAuthApp`, `PandaDocOAuthGrant`, `PandaDocOAuthCode`, `IPandaDocTokenStore`, and `PandaDocMemoryTokenStore`.

`PandaDocOAuthApp` holds `ClientId`, `ClientSecret`, and an absolute `http` or `https` `RedirectUri`. Empty values throw `ArgumentException` before any HTTP call.

Named constant beside the authorize code: authorization-code lifetime is 60 seconds. Do not put 60 on `PandaDocClientOptions`.

`PandaDocClientOptions.AccessTokenRefreshLead` defaults to 1 day. `Validate` requires a positive finite duration through 30 days.

`CreateState()` returns 32 bytes from `RandomNumberGenerator`, hex-encoded, lowercase.

`AuthorizeUrl(PandaDocOAuthApp app, string state, string scope = "read write")` returns:

`https://app.pandadoc.com/oauth2/authorize?client_id={escaped}&redirect_uri={escaped}&scope={escaped}&response_type=code&state={escaped}`

Reject a blank state or a blank scope before building the URL. The URL must not contain the client secret.

`PandaDocOAuthCode.FromRedirect(Uri redirect, string expectedState)`:

- Read the query. Compare `state` to `expectedState` with `CryptographicOperations.FixedTimeEquals` on the UTF-8 bytes. On a mismatch, throw `PandaDocOAuthRedirectException` starting with `PandaDoc`. Do not include the state or the code.
- When `error` is present, throw the same way and include only the error code, such as `access_denied`. Do not include `error_description` or the raw query.
- `code` is required. A missing code throws before HTTP.

`PandaDocOAuthGrant` stores `CredentialId`, `AccessToken`, `RefreshToken`, `AccessExpiresAt` (UTC), and `Scope`. The memory store is a concurrent dictionary for one process. Say in the XML doc that a restart drops it and the host supplies a store to survive a restart.

Token HTTP: a private `HttpClient` owned by `PandaDocOAuth`, `Timeout = InfiniteTimeSpan`, no `PandaDocResilienceHandler`, no `Authorization` header. Dispose it with the owner. One attempt timeout taken from `Options.PolicyFor(PandaDocRetryClass.Once).AttemptTimeout`; when that is infinite, its `OverallTimeout`; when both are infinite, `Options.AuthorizationDrainTimeout`. A token or `members/current` call is always bounded. `Dispose` sets a closing flag under the flight lock; a token call checks it under the same lock before its send point and throws `ObjectDisposedException` without sending once it is set. `Dispose` then waits for sent POSTs up to every try's attempt timeout plus every 429 wait (`RateLimitMaxDelay`) that `AuthorizationRateLimitRetries` allows plus `(TokenStoreWriteAttempts - 1) * TokenStoreWriteRetryDelay` for store write retries, never longer than `AuthorizationDrainTimeout` (which can cut off a slow store write), re-checking until none are left or the deadline passes, and then disposes the `HttpClient`. On the attempt timeout throw `PandaDocTimeoutException` with `Sent` true when the POST was started, false when it was not. A POST aborted by `Dispose` throws `ObjectDisposedException`, not `PandaDocTimeoutException`.

POST `{baseUrl}/oauth2/access_token` as `application/x-www-form-urlencoded`. Base URL comes from `Options.BaseUrl` when set, otherwise `https://api.pandadoc.com`. Fields:

- Code exchange: `grant_type=authorization_code`, `client_id`, `client_secret`, `code`, `scope`. Scope wire value is `read write` unless the host passed another scope. Do not send the C# enum name `Read_write`.
- Refresh: `grant_type=refresh_token`, `client_id`, `client_secret`, `refresh_token`, `scope`.

Deserialize the JSON body into `OAuth2AccessTokenResponse`. A 400 with `error` of `invalid_grant` throws `PandaDocReauthorizationRequiredException` starting with `PandaDoc` and does not include the body. Other non-200 responses throw `PandaDocApiException` the same way the generated client does. Retry a 429 once, waiting for `Retry-After` when it parses, otherwise `Options.RateLimitDelay` when set, otherwise one second, and never longer than `Options.RateLimitMaxDelay`. Do not retry 400, 401, or 5xx.

On 200:

- `Access_token` is required.
- When `Token_type` is present and is not `Bearer` under an ordinal ignore-case compare, throw `PandaDocRejectedException` starting with `PandaDoc`.
- `AccessExpiresAt` is `UtcNow + Expires_in` seconds when `Expires_in` is a positive finite number. When it is missing, leave `AccessExpiresAt` at `DateTimeOffset.MinValue` so only a 401 refreshes.
- When `Refresh_token` is present and non-blank, store it. When it is absent, keep the refresh token already in the grant.
- Write the grant through `IPandaDocTokenStore` before returning. A write that throws is tried `TokenStoreWriteAttempts` times (default 3, range 1 through 10), `TokenStoreWriteRetryDelay` apart (default 200 ms, ceiling 1 minute). When every try fails, report the failure through `OnCall` for the token path and still return the grant. For a refresh, keep the grant in memory per credential with the grants it replaces (the sent grant and, when that one was never stored either, its own predecessors): reads inside `PandaDocOAuth` return it while the store still holds one of those, and try the write again at most once per `TokenStoreWriteRetryDelay`, only after taking the credential's POST gate without waiting (skip when a refresh holds it), so every write for a credential is serialized; a store that holds anything else wins and the kept grant is dropped, as does `Forget`. The guarded write (`IPandaDocGuardedTokenStore.WriteIfCurrentAsync`) returns whether it wrote; each try re-reads the predecessors and tries each of them, and the kept grant is cleared only when a write landed or the store already holds the new grant. When PandaDoc answers `invalid_grant` for a kept grant, drop it and remember its predecessors as spent: the registry never adopts a spent or predecessor grant (it reads through `ReadGrantAsync`, not the raw store), and a refresh of a spent stored grant throws `PandaDocReauthorizationRequiredException` without a POST. A code exchange whose `pending:` write failed returns the grant; the registry binds that grant in hand only while it holds that same grant in memory for the state. A missing row for a grant that was stored means another node abandoned or bound it, and the bind is refused. The exchange's in-process running mark is taken before the flight commits and released at once when the commit fails, so no caller cancel falls between the commit and the mark.

`ExchangeAsync(app, code, credentialId, store, ct)` and `RefreshAsync(app, credentialId, store, ct)` each run single-flight per `credentialId`, in separate flights: an exchange never joins a refresh and a refresh never joins an exchange. A second caller of the same kind awaits the same task. A failure is not cached: the next call may try again. Refresh POSTs for one credential also take a per-credential gate, so a refresh whose callers all left still finishes before the next one reads the store. The caller's token cancels only the wait before the POST is sent. Once sent, the POST and its store write ignore every caller's cancellation and end only by the attempt timeout, because the response is the only copy of the rotated grant; a cancelled caller stops waiting and the flight runs on. A flight whose callers all left before the send does not send. Copy the join behavior in `PandaDocSingleFlight`.

`EnsureFreshAsync` refreshes when `AccessExpiresAt - UtcNow <= AccessTokenRefreshLead` and a refresh token is present. It does nothing when the store has no grant.

## 3. Bearer refresh on 401

The workspace handler (section 4) sets the credential options and the `Authorization` header, then calls the shared `PandaDocResilienceHandler`.

When a completed response has status 401, the request scheme is `Bearer`, the path does not end with `/oauth2/access_token`, and an internal refresh delegate is registered for that credential id:

1. Single-flight `RefreshAsync` for that credential id.
2. On success, `Apply` the new bearer onto a replay of the same request and send it once more through the normal pipeline, including the rate gate. This replay is a second quota hit. Do not skip the gate.
3. On failure, fail every waiter with that failure. Do not resend the old bearer.
4. A 401 on the replay is returned to the caller. Do not refresh again.

This replay is outside the once-class retry loop. A send that returns 401 may be replayed once after a refresh. It is not retried on 500. The token endpoint itself never enters this branch.

The one-key API-key client registers no refresh delegate. Its 401 behavior stays as it is today.

## 4. Shared handler and workspace registry

Add `PandaDocWorkspaces`. It owns:

- the organization `PandaDocClient` the host already built with `ForSandbox` or `ForProduction`
- one `SocketsHttpHandler` and one `PandaDocResilienceHandler` for every workspace client
- a dictionary of workspace id to remembered credential
- an LRU of at most `WorkspaceCacheCapacity` open workspace `HttpClient`s

`PandaDocClientOptions.WorkspaceCacheCapacity` defaults to 64. `Validate` requires 1 through 10_000.

`PandaDocClientOptions.WorkspaceListPageSize` defaults to 50. Ceiling is `DocumentListPageSizeLimit` (100). `WorkspaceListMaxPages` defaults to `DefaultMaxPages` (200) and uses the same 1 through 100_000 check as `DocumentListMaxPages`.

The shared sockets handler uses the registry options for connect timeout, pooled lifetime, idle timeout, and `MaxConnectionsPerServer = MaxInFlight`. The shared resilience handler uses those same options, so `MaxInFlight` and `MaxQueuedRequests` are process-wide across workspaces. Do not give each workspace its own resilience handler. A second workspace call past the shared cap throws `PandaDocBusyException` even when that workspace's own gate would have had room.

Each cached workspace client is an `HttpClient` whose outer handler is a private delegating handler. That outer handler:

- writes the credential id, the quota owner, and the workspace id into `HttpRequestMessage.Options`
- calls `credential.Apply`
- forwards to the shared resilience handler

Disposing a workspace `HttpClient` must not dispose the shared handler or the sockets handler. Override dispose on the outer handler so the inner handler stays alive. The registry disposes the shared handler when the registry is disposed. Disposing the registry disposes cached workspace clients and does not dispose the organization client when the host passed that client in.

`ConnectApiKey(workspaceId, name, apiKey, quotaOwnerId = null)`:

- Reject a blank workspace id, name, or key before storing.
- Credential id is `ws:` plus the workspace id.
- Quota owner is the trimmed `quotaOwnerId` when the host passed one, otherwise the credential id.
- Replace any previous credential for that workspace id and leave the hold map in place. The same scheme and quota owner keep the open client; another scheme or quota owner drops it from the cache and closes it once its own requests finish, and the next `For` builds a new one. Holds still match because the credential id did not change.

`ConnectOAuth(workspaceId, name, quotaOwnerId = null)` (sync store) and `ConnectOAuthAsync` read the grant stored under `ws:` plus the workspace id and install a bearer credential whose secret is its `AccessToken`. Both read through `PandaDocOAuth.ReadGrantAsync`, not the raw store, so a grant an unsaved refresh replaced is never installed; reconnecting a grant whose refresh token is known spent keeps `NeedsReauthorization`. A missing grant, or one whose `CredentialId` is not that id, throws `PandaDocRejectedException` before the dictionary changes. Quota owner defaults to that credential id unless the host passes one. `ConnectOAuthGrantAsync(name, grant)` binds a grant whose workspace is not known yet by reading `members/current`.

`For(workspaceId)` returns the cached client or builds one. An unknown id throws `KeyNotFoundException` before HTTP. The returned object implements `IPandaDocClient` plus the ref methods in section 5. It sets `PandaDocCall` the same way generated methods do, and it sets a call-scope value the handler copies onto `PandaDocCallNotice.WorkspaceId`.

`TryGet` is the non-throwing form.

Cache eviction drops the client from the cache only. It never disposes it: a caller may still hold it. An evicted client keeps resolving the workspace's live credential and shares the workspace in-flight cap with every other client for that workspace. `Disconnect` and `Dispose` close clients, and so does a connect that changes the scheme or quota owner, for the clients built for the old one. Evict the least recently used entry when the cache is past `WorkspaceCacheCapacity`.

## 5. Document ref

Add `PandaDocDocumentRef` with `WorkspaceId` and `DocumentId`. Both are required and non-blank. The type is immutable.

There is no move method.

On the workspace client:

```csharp
void Ensure(PandaDocDocumentRef document);
```

When `document.WorkspaceId` differs from the client's workspace id, throw `ArgumentException` before HTTP. The message starts with `PandaDoc` and names both workspace ids. It does not contain a secret.

Add these methods on the workspace client. Leave the existing string methods on `IPandaDocClient` unchanged so the one-key client keeps compiling.

```csharp
Task<PandaDocCreatedDocument> CreateDocumentOnceAsync(CreateDocumentInput input, string token, CancellationToken cancellationToken = default);

Task<PandaDocSendOnceResult> SendDocumentOnceAsync(PandaDocDocumentRef document, SendDocumentInput input, CancellationToken cancellationToken = default);

Task<DocumentSendManualReminderResponse> CreateManualReminderOnceAsync(PandaDocDocumentRef document, CreateManualReminderInput input, CancellationToken cancellationToken = default);

Task<DocumentStatusResponse> WaitUntilDocumentAsync(PandaDocDocumentRef document, DocumentStatusEnum target, TimeSpan deadline, CancellationToken cancellationToken = default);

Task<PandaDocFile> DownloadDocumentStreamAsync(PandaDocDocumentRef document, DownloadDocumentInput input, CancellationToken cancellationToken = default);

Task<PandaDocFile> DownloadProtectedDocumentStreamAsync(PandaDocDocumentRef document, DownloadProtectedDocumentInput input, CancellationToken cancellationToken = default);

Task<PandaDocFile> DownloadDocumentAttachmentStreamAsync(PandaDocDocumentRef document, DownloadDocumentAttachmentInput input, CancellationToken cancellationToken = default);
```

`PandaDocCreatedDocument` carries the `PandaDocDocumentRef` and the `DocumentCreateResponse`. The ref's document id is `Response.Id`. A blank id throws `PandaDocRejectedException` starting with `PandaDoc` after the create returns. The create still uses the existing create-once lookup, join, and hold. The hold key is the credential id from section 1, which is `ws:{workspaceId}` for registry clients, plus the caller token. A timeout hold is found by a later create on that same workspace after the bearer or the API key was replaced.

Each ref method calls `Ensure` first. On success it sends a copy of the input carrying `document.DocumentId` (the caller's input is not changed; an input naming another document throws `ArgumentException` before HTTP) and calls the string method. Do not send when `Ensure` fails.

Generated methods still take a bare document id. `Ensure` is the check the host calls before those. Do not wrap all 136 generated methods.

String overloads on a workspace client mean "this workspace". They stay available because `IPandaDocClient` requires them.

## 6. Provision an API-key workspace

`ProvisionApiKeyAsync` runs on the organization client, which must be an org-admin credential. It does not send document calls.

```csharp
Task<PandaDocProvisionResult> ProvisionApiKeyAsync(PandaDocWorkspaceProvision request, CancellationToken cancellationToken = default);
```

`PandaDocWorkspaceProvision` requires `Name` and `ServiceUserEmail`. Optional `FirstName` and `LastName` default to `Service` and `Account`. Optional `License` defaults to `UserLicenseEnum.Full`. `NotifyUser` and `NotifyWorkspaceAdmins` default to false.

Steps, in order, each with the caller's cancellation token:

1. `CreateWorkspaceAsync` with that name. A blank `Id` throws `PandaDocRejectedException` starting with `PandaDoc`.
2. `CreateUserAsync` for that email, names, license, and one workspace entry: the new id and role `Admin`.
3. `CreateApiKeyAsync` with the new workspace id, `User_id` from step 2, and `Type` of `ApiKeyTypeEnum.Sandbox` or `Production` matching `Options.Environment`.

A failure after step 1, cancellation included, throws `PandaDocProvisioningException` (a `PandaDocRejectedException`) with `WorkspaceId`, `UserId` when step 2 succeeded, and `ApiKeyCreated`; the original exception is its `InnerException`. Do not include the key. Do not call deactivate. Do not delete the user. The host may retry `CreateApiKey` and then `ConnectApiKey`.

On success, `ConnectApiKey` with quota owner equal to the new `User_id`, and return `PandaDocProvisionResult` with the workspace id, name, user id, and the `Key` from the create-key response. The key is on that result so the host can persist it. Do not log it. The in-memory registry also keeps it so `For` works until the process exits.

OAuth provisioning is not this method. The host creates or reuses the service user, sends that user through `AuthorizeAsync` (the browser opens `start.Url`), then calls `CompleteAuthorizationAsync` with the redirect and that `start`, which exchanges the code and connects the member's workspace. Document that one bearer is bound to the workspace the host names. The SDK cannot point that bearer at a different workspace.

## 7. List workspaces and catch-up

`ListAsync` on the registry calls `ListWorkspacesAsync` on the organization client, one page at a time, `count = WorkspaceListPageSize`. A short page ends the walk; every row counts toward the page, null rows included (they are skipped, not returned). A 2xx without `results` throws `PandaDocApiException` (GET, sent, no body in the message) instead of ending the walk as complete. After `WorkspaceListMaxPages` full pages, one more page is read: an empty page ends the walk as complete, a non-empty one throws `PandaDocRejectedException` starting with `PandaDoc`. This walk does not connect anything. Listing does not invent credentials.

```csharp
IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> EnumerateFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to = null, CancellationToken cancellationToken = default);
```

```csharp
IAsyncEnumerable<(string WorkspaceId, WebhookEventItemResponse Event)> EnumerateFailedDeliveriesAsync(DateTimeOffset since, DateTimeOffset? to, ICollection<PandaDocSkippedWorkspace>? skipped, CancellationToken cancellationToken = default);
```

Walk connected workspaces one at a time, in workspace-id order, using each workspace client. `failuresOnly` stays true. Do not start the next workspace until the current enumeration finishes. A workspace whose walk throws (reauthorization required, HTTP error) or hits its page cap is skipped and the walk goes on. Each is recorded as `PandaDocSkippedWorkspace` with `Kind` `Failed`, or `Truncated` for `PandaDocPageLimitException` (keeps `ResumePage`). With `skipped` passed, entries go there and the walk completes. Without it, the walk throws `PandaDocWorkspaceWalkException` (an `AggregateException` with `Skipped`) after the last workspace. Both overloads are on `IPandaDocWorkspaces`. A workspace disconnected before its turn, or while its pages load, is left out. A registry dispose throws `ObjectDisposedException` and is never recorded as a skipped workspace. Cancellation between pages and between workspaces throws `OperationCanceledException`. An empty registry completes without HTTP.

## 8. Call notice and meter

Add `string? WorkspaceId` to `PandaDocCallNotice`. Leave it null on the one-key client. Set it from the request option on a workspace call.

`PandaDocClientOptions.MeterWorkspaceTag` defaults to false. When false, the meter tags stay `operation`, `kind`, `bucket`, and `status`. When true, also add tag `workspace` with the workspace id. The call notice carries the id either way.

## 9. Dependency injection and configuration

Add `AddPandaDocWorkspaces(IConfiguration pandaDoc)`:

- Read `ApiKey` and `Environment` the same way `AddPandaDocClient` does.
- Bind the section onto `PandaDocClientOptions`, then `Validate`.
- Build the organization client with `ForSandbox` or `ForProduction`.
- Register `PandaDocWorkspaces` as a singleton. Also register that organization client as the single `IPandaDocClient`, using the existing duplicate check. A host that wants many workspaces calls this method and does not also call `AddPandaDocClient`.
- When `OAuth:ClientId`, `OAuth:ClientSecret`, and `OAuth:RedirectUri` are all present, build a `PandaDocOAuthApp` and a `PandaDocOAuth` owned by the registry. When none of the three is set, skip OAuth; do not throw for a host that only uses API keys. When some but not all are set, throw `InvalidOperationException` at registration naming the missing keys (no values).
- Register `PandaDocMemoryTokenStore` unless the host passed a store. Add an overload that accepts `IPandaDocTokenStore`.

Workspace clients are not registered in DI. The host calls `For`.

## 10. README

Add a short section to `README.md`:

- `ProvisionApiKeyAsync` creates a workspace, an Admin service user, and a key owned by that user.
- `For(workspaceId)` is the client for documents in that workspace.
- Store the `PandaDocDocumentRef` from create. Later send, wait, download, and reminder calls take that ref.
- OAuth: `AuthorizeAsync`, then `CompleteAuthorizationAsync` with the redirect and the stored start; later processes call `ConnectOAuthAsync`. The host opens `start.Url` and persists the store.
- `AccessTokenRefreshLead` and `WorkspaceCacheCapacity`, and that the registry shares one `MaxInFlight` / `MaxQueuedRequests` across workspaces.
- Two processes can still both create and both send.

Do not document a workspace header. Do not show a real key or token. Use the placeholder `API-Key {key}` and `Bearer {access_token}`.

## 11. Tests

Add checks to `Test/PandaDocResilienceTests`. Each new gate uses its own credential. Assert before HTTP wherever the spec says the call must not be sent.

1. `UseApiKey` on a one-key client changes the next `Authorization` and keeps the gate identity. A second client built with the original key and a different `MaxInFlight` still throws the existing mismatch, and the message does not contain the key.
2. Two API keys with the same quota owner share a gate. Different owners do not.
3. A bearer refresh changes `Authorization` from `Bearer a` to `Bearer b` and the gate identity stays. The hold map still replays an uncertain create for that workspace.
4. `AuthorizeUrl` contains `response_type=code`, the escaped redirect, and `state`, and does not contain the client secret.
5. `FromRedirect` rejects a mismatched state and an `error=access_denied` redirect without copying the query into the exception message.
6. Code exchange POSTs form fields `grant_type=authorization_code` and `scope=read write`, with no `Authorization` header. A scripted 200 stores `access_token`, `refresh_token`, and an expiry `Expires_in` seconds ahead.
7. Two overlapping refreshes send one POST. A later refresh whose body omits `refresh_token` keeps the previous refresh token.
8. A scripted 401 on a bearer workspace call refreshes once and replays the original request once with the new bearer. A second 401 is returned and does not refresh again. The replay counts as a second gate hit.
9. `invalid_grant` fails the waiters and does not replay.
10. `Ensure` with another workspace id throws before HTTP.
11. `CreateDocumentOnceInWorkspaceAsync` against a fake that returns an id returns a ref with that workspace id and that document id.
12. Two workspace clients on one registry with `MaxInFlight` 1 and `MaxQueuedRequests` 0: the overlapping second call throws `PandaDocBusyException` and does not send.
13. `ProvisionApiKeyAsync` against a scripted organization client calls create-workspace, create-user, then create-key, in that order, with `notify_user` false, role Admin, and `user_id` on the key request. The key appears on the result and in no exception. A failure on create-key throws with the workspace id and does not call deactivate.
14. `ConnectApiKey` after a key replacement serves the new key on the next request and keeps the credential id.
15. `EnumerateFailedDeliveriesAsync` over two remembered workspaces issues the second workspace's request only after the first page completes.
16. With `MeterWorkspaceTag` false, a workspace call's meter tags have no `workspace` tag, and `PandaDocCallNotice.WorkspaceId` equals the workspace id.
17. The existing suite still passes, including metadata, UTC dates, send-once, holds, `UseApiKey`, and configuration binding.

## Acceptance

`dotnet run --project Test/PandaDocResilienceTests --nologo` prints `all checks passed`. `dotnet build PandaDocDotNetSDK.sln --nologo` reports 0 warnings and 0 errors. No file under `Generated/` is hand-edited. No test talks to `api.pandadoc.com` or `app.pandadoc.com`.

## Hardening addendum

These rules replace anything above that conflicts with them.

- Token store I/O is async (`IPandaDocTokenStoreAsync`) and runs outside the registry's in-memory lock. Store transactions are serialized by a separate async lock so a read-modify-write cannot interleave.
- A refresh runs single-flight per credential id. Inside the flight it re-reads the store and returns the stored grant when the access token differs from the one the caller saw, or when the stored token is no longer stale. A spent refresh token is never sent twice.
- A proactive refresh that fails while the current token is still valid does not fail the call. It is reported through `OnCall` and retried after `AccessTokenRefreshRetryDelay`.
- `invalid_grant` on refresh throws `PandaDocReauthorizationRequiredException` and sets `NeedsReauthorization`; no further token POSTs run for that workspace until it is connected again. Calls keep the current access token until it expires, then throw without calling the token endpoint. While that token works, a call re-reads the store (no POST) at most once per `AccessTokenRefreshRetryDelay` and adopts a stored grant other than the refused one, clearing the flag. The exception carries the grant actually sent; when the store already holds a different grant, the registry adopts it instead of setting the flag.
- OAuth state is issued, stored with scope and expiry (`AuthorizationStateLifetime`), and taken once by `CompleteAuthorizationAsync` before the code exchange. Mismatch, provider error, unknown, expired, or reused state throws `PandaDocOAuthRedirectException`.
- A pending grant expires after `PendingAuthorizationLifetime`. `ConnectOAuthGrantAsync` only deletes `pending:` sources. It refuses a `pending:` source this process tombstoned, and, for a source equal to the target credential id, re-reads the store under the lock and refuses when it holds a different grant.
- `AbandonAuthorization`/`AbandonAuthorizationAsync` take the issued state from the state store under the pending id's store lock, so every node sharing that store refuses a later redirect before any token POST. A tombstone is kept in process, for the longer of `PendingAuthorizationLifetime` and `AuthorizationStateLifetime` plus `AuthorizationDrainWait()`, only when the state was taken, a pending row existed, or this process indexes, holds, or is exchanging a grant for it; it stops this process's running exchange from storing or binding. `CompleteAuthorizationAsync` checks it after taking the state and before the exchange. An exchanged grant whose `pending:` write failed is kept in memory by pending id until `PendingAuthorizationLifetime` (swept by authorize, complete, retry, and abandon), cleared on bind, abandon, or `Dispose`, and `RetryAuthorizationAsync` falls back to it; it is lost on restart. Indexing it runs outside the store lock, so it re-checks the tombstone after adding and drops it when an abandon landed meanwhile. A bind re-reads the `pending:` row under the local store lock; a delete by another node after that read is not seen without a store-side compare-and-swap.
- A multi-request operation pins the credential object, not a header string, and the pin applies only to requests for that credential id.
- The 401 replay buffers a body only for Bearer requests, rewinds seekable content instead of copying it, and still refreshes when the body cannot be resent. A streamed download refreshes and replays its GET.
- OAuth redirect URIs and webhook subscription URLs must be https, except plain http to a loopback host (`PandaDocUrls.RequireSecure`).
- Token 429 retries and their fallback delay are `AuthorizationRateLimitRetries` and `AuthorizationRateLimitDelay`.
- `For` returns `PandaDocWorkspaceClient`, which wraps a `PandaDocClient` (`Client`) and implements `IPandaDocWorkspaceFlow`. `IPandaDocWorkspaces` is the registry interface. Workspace calls never mutate caller inputs.
