# Caller gaps specification

Implement this document. It replaces the draft plan. The draft's intent is unchanged. The rules below close the holes that would have shipped bugs, quota burns, or a second document.

Do not commit. Do not call the document send endpoint. Do not print or log an API key. Do not read `client_setup.local.json`.

## What already exists

- Target `net10.0`. Hand-written resilience lives next to generated operations.
- `./generate.sh` refetches limits, normalizes the spec, runs NSwag, emits `Generated/PandaDocOperations.g.cs`, audits attributes, and builds. Hand edits inside `Generated/` are destroyed by that script. New helpers go on partial types outside `Generated/`, or the emitter (`openapi/emit_operations.py`) must write them.
- One `PandaDocClient` per API key is the supported lifetime. `HttpClient.Timeout` stays `InfiniteTimeSpan`. The resilience handler applies attempt and overall timeouts.
- `PandaDocRateGate.Shared` keys a gate by the `Authorization` header. The same key shares the quota window, the circuit, and the in-flight cap. `UseLimits` today keeps the first caller's `MaxInFlight` and `MaxQueuedRequests` and silently ignores later callers. This spec changes the silent ignore into a throw.
- `EnterAsync(bucket, rpm, window, maxWait, maxQueued, ct)` records a hit only when a slot is free. `rpm > 100_000` skips tracking. That path stays.
- The handler buffers a PDF, zip, or octet-stream response up to 50 MB (`PandaDocPublishedLimits.PdfUploadBytes`) before the caller sees it. A stream method that forgets this still holds the whole file in memory.
- Document status is `GET /public/v1/documents/{document_id}` (`StatusDocumentAsync`). The body field `status` is a string. The wire values are the `EnumMember` values on `DocumentStatusEnum` (`document.draft`, and the rest of that enum). There is no `document.expired` status.
- In production that GET is the list/status/delete bucket (2000 rpm, spacing 1 second). In sandbox every endpoint shares 10 rpm, spacing 6 seconds.
- `ListDocumentsInput.Metadata` is a query array named `metadata`. PandaDoc's filter is a different query name, `metadata_{key}`. Do not use the generated `Metadata` property to look a token up.
- Creates are not retried on transport or 5xx. A 429 is retried. Send, reminder, session, and OAuth stay in the `once` class. Do not add a retry there.
- Tests are `dotnet run --project Test/PandaDocResilienceTests`. They share one anonymous gate when the request has no `Authorization` header. A test that needs its own cap or circuit sets a unique `Authorization` value. Do not record eight failures on the anonymous gate.

## Out of scope

- Multipart and markdown creates. The create helper covers `CreateDocumentAsync` only.
- Send, and any helper that sends.
- A durable idempotency store. Two processes can still both see an empty list and both create.
- Keyed DI for a second API key. The host registers one client.
- Replacing thrown exception types other than the timeout subclass named below.

## 1. Wait until a document is at least a status

Add `PandaDocClient.WaitUntilDocumentAsync`.

```csharp
public Task<DocumentStatusResponse> WaitUntilDocumentAsync(
    string documentId,
    DocumentStatusEnum target,
    TimeSpan deadline,
    CancellationToken cancellationToken = default)
```

Call `StatusDocumentAsync`. Do not call create, send, status change, or revert.

Compare `DocumentStatusResponse.Status` to the target's `EnumMember` value, ordinal and case-sensitive.

Main line, in order: `document.uploaded`, `document.draft`, `document.sent`, `document.viewed`, `document.waiting_approval`, `document.approved`, `document.waiting_pay`, `document.paid`, `document.completed`.

- The current status equals the target, or is later on that line: return the response unchanged. A caller waiting for draft receives a sent document instead of polling until the deadline. The returned `Status` stays the real status.
- `document.external_review` and `document.scheduled`: keep waiting. They can rejoin the main line.
- `document.error`, `document.voided`, `document.declined`, `document.rejected`: throw `PandaDocDocumentStoppedException` with that status, unless that status is the target.
- Any other non-empty status: keep waiting.
- Null or empty status: keep waiting. One empty body is not a stop.

`deadline` must be positive and finite. `documentId` must be non-empty. Otherwise throw `ArgumentException` before any HTTP call.

The loop:

1. If the caller token is cancelled, throw `OperationCanceledException`.
2. If no time remains, throw `PandaDocWaitExpiredException` with the last status (null when no poll has completed).
3. If a poll has already completed and the remaining time is less than or equal to this call's spacing, throw `PandaDocWaitExpiredException`. Do not start a poll the quota cannot finish inside the deadline. The first poll always runs.
4. Call `StatusDocumentAsync` with the caller token.
5. Apply the status rules.
6. Delay for the spacing, then repeat.

Spacing is `PandaDocPublishedLimits.DelaySeconds` of the budget `PandaDocRateBudget.Select` returns for `GET` and the status path in `Options.Environment`. Sandbox is 6 seconds. Production status is 1 second. The delay uses the caller token and happens after `StatusDocumentAsync` has returned, so the pipeline slot and the socket are not held during the wait.

`PandaDocDocumentStoppedException` and `PandaDocWaitExpiredException` extend `Exception`. Each exposes `string? Status`. `Describe` maps the stopped exception to `PandaDocOutcomeKind.Rejected` and the expired wait to `PandaDocOutcomeKind.TimedOut` with `Sent = false`. These are not `TimeoutException`. An HTTP timeout inside one poll stays a timeout from that poll.

## 2. One description of any failure

Add `PandaDocTimeoutException : TimeoutException` with `bool Sent { get; }`.

Replace every `throw new TimeoutException` in the hand-written SDK (handler, client download read, gate-to-timeout conversion) with this type. `catch (TimeoutException)` keeps working.

`Sent` is false when the timeout happens before `base.SendAsync` is entered for that attempt (queue, gate, body prepare, overall budget already elapsed). `Sent` is true when the attempt was sent, including a download-body timeout after the response headers arrived. Do not leave a bare `TimeoutException` on these paths.

Add a static `PandaDocOutcome.Describe(Exception exception)`.

```csharp
public enum PandaDocOutcomeKind
{
    Busy,
    Unavailable,
    TimedOut,
    Cancelled,
    Rejected,
    RateLimited,
    Validation,
    Unauthorized,
    Forbidden,
    NotFound,
    Conflict,
    Server,
    Transport,
    Other
}

public sealed class PandaDocOutcome
{
    public PandaDocOutcomeKind Kind { get; }
    public TimeSpan? RetryAfter { get; }
    public int? StatusCode { get; }
    public bool? Sent { get; }
    public string Detail { get; }
    public Exception Exception { get; }
}
```

`Describe(null)` throws `ArgumentNullException`. Do not unwrap `AggregateException` or `InnerException`.

| Exception | Kind | Sent | RetryAfter |
|---|---|---|---|
| `PandaDocBusyException` | Busy | false | its `RetryAfter` |
| `PandaDocUnavailableException` | Unavailable | false | its `RetryAfter` |
| `PandaDocTimeoutException` | TimedOut | its `Sent` | null |
| any other `TimeoutException` | TimedOut | null | null |
| `OperationCanceledException` | Cancelled | null | null |
| `PandaDocWaitExpiredException` | TimedOut | false | null |
| `PandaDocDocumentStoppedException` | Rejected | false | null |
| `HttpRequestException` | Transport | null | null |
| `PandaDocApiException` status 429 | RateLimited | true | parsed header, else null |
| 400 or 422 | Validation | true | null |
| 401 | Unauthorized | true | null |
| 403 | Forbidden | true | null |
| 404 | NotFound | true | null |
| 409 | Conflict | true | null |
| 408, 500, 502, 503, 504 | Server | true | null |
| any other `PandaDocApiException` | Other | true | null |
| `InvalidOperationException` whose message starts with `PandaDoc` | Rejected | false | null |
| anything else | Other | null | null |

`Detail` is `exception.Message`. Do not copy `PandaDocApiException.Response` into a new field. The original exception remains `Outcome.Exception`, so the typed `PandaDocApiException<T>` is still available to a caller who catches it.

`Retry-After` is read from `PandaDocApiException.Headers`. Accept a delta-seconds value. Accept an HTTP-date and convert it to the remaining time. A missing, empty, or unparseable value yields null. Parsing failure does not throw. A negative remaining time yields `TimeSpan.Zero`.

`Describe` does not throw for a malformed header, a null `Headers` dictionary, or a null message. A null message becomes an empty `Detail`.

## 3. One event when a call finishes

Add `PandaDocClientOptions.OnCall` as `Action<PandaDocCallNotice>?`, beside `OnRetry`.

```csharp
public sealed class PandaDocCallNotice
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required PandaDocOutcomeKind Kind { get; init; }
    public int? StatusCode { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public bool? Sent { get; init; }
    public TimeSpan? RetryAfter { get; init; }
    public required int Attempts { get; init; }
    public required string Bucket { get; init; }
}
```

Fire it once per `SendAsync`, from the outer `finally`, including busy, pause, cancel, and success. Do not fire it before that `finally`. Do not fire it for `WaitUntilDocumentAsync` as a whole. Each status poll fires its own event because each poll is a `SendAsync`.

`Path` is the absolute path with no query and no fragment. `Method` is the HTTP method. `Bucket` is the rate-budget name. `Attempts` is how many times `base.SendAsync` was entered (zero when the call never sent). `Elapsed` starts at the beginning of `SendAsync` and includes queue wait. `Kind` for a success response is `Other` only when no named kind fits; a 2xx uses a new kind `Succeeded` added to the enum. Add `Succeeded`. Do not report a 2xx as `Other`.

The notice has no body, no query, no header, and no API key.

Copy the delegate to a local before invoking it. Invoke it synchronously. Swallow every exception from the callback. A throwing callback must not replace the call's exception or its response. The existing `OnRetry` swallow behavior stays as it is.

`OnRetry` still means a retry is about to wait. `OnCall` is the completion. A retried call emits both, retries first.

## 4. One JSON create per caller token

Add:

```csharp
public Task<DocumentCreateResponse> CreateDocumentOnceAsync(
    CreateDocumentInput input,
    string token,
    CancellationToken cancellationToken = default)
```

`token` must match `^[A-Za-z0-9_-]{8,128}$`. Anything else throws `ArgumentException` before HTTP. `input` and `input.Body` null throw `ArgumentNullException`.

This method calls `CreateDocumentAsync` only. It does not send, upload, or wait for draft.

Metadata key is `sdk_request_id`.

- Build a new metadata dictionary. Copy the caller's entries. Set `sdk_request_id` to `token`.
- Assign that dictionary to a copy of the body used for the request. Do not mutate the caller's dictionary instance and do not mutate the caller's body.
- If the caller already has `sdk_request_id` and the value is not this token, throw `ArgumentException` before HTTP.

In-process join, keyed by the API key plus the token. Calls with no `Authorization` header share one anonymous group.

- A second call that arrives while the first is running waits on that same create. It does not start a second POST.
- Each caller's token can cancel that caller's wait.
- The POST is cancelled only when every joined caller has cancelled. One caller's cancel does not cancel the others.
- The owner removes the in-flight entry in `finally`, and only if the map still points at that same work. A joiner does not remove it.
- When the shared work ends, every remaining joiner observes the same result or the same exception.

Before POST, and on every later call after the in-flight entry is gone:

1. Look up `GET /public/v1/documents?metadata_sdk_request_id={escaped token}&count=2` through the client's `HttpClient`, so the resilience handler, quota, and circuit apply. The query name is `metadata_sdk_request_id`. Do not send `ListDocumentsInput.Metadata`.
2. Parse the JSON as `DocumentListResponse`.
3. Zero items with an id: go on to create, subject to the hold below.
4. One item: return a `DocumentCreateResponse` with `Id`, `Name`, `Date_created`, `Date_modified`, `Expiration_date`, and `Version` copied from the item. Parse `Status` with `EnumMember` values into `DocumentStatusEnum`. An unknown status string leaves `Status` null. Do not create.
5. Two or more items: throw `InvalidOperationException`. Do not create and do not pick one.

Hold after an uncertain POST. If the POST throws `PandaDocTimeoutException` with `Sent == true`, or an `HttpRequestException`, remember that token for 2 minutes. During the hold, a later call lists and, when the list is empty, throws the original exception again. It does not POST again. When the hold expires, one new POST is allowed. A 4xx, a busy refusal, a pause, and a timeout with `Sent == false` do not start a hold. A successful POST does not start a hold. The memory is process-local, capped at 256 tokens, and stores the token plus the exception type and message. It does not store the request body.

The list can lag a successful create. A retry inside the same process after a success takes the in-flight result when it is still joined, and otherwise lists. A list that is briefly empty after a success that this process already returned can still create a second document from another process. Do not add a permanent cache to hide that.

## 5. Stream a download

Keep `DownloadDocumentAsync`, `DownloadProtectedDocumentAsync`, and `DownloadDocumentAttachmentAsync` returning `byte[]`. Do not change their buffering.

Add stream methods that take the same input types and return `PandaDocFile`:

```csharp
public sealed class PandaDocFile : IDisposable
{
    public int StatusCode { get; }
    public string? ContentType { get; }
    public Stream Content { get; }
    public void Dispose();
}
```

`Dispose` disposes the content and the HTTP response, and releases the in-flight socket once. A second dispose is a no-op. Dispose is safe to call from two threads.

The download attempt timeout (`PandaDocRetryClass.Download`, default 2 minutes) bounds reads on `Content`. The timeout source lives on `PandaDocFile` and is disposed with it. When the timeout fires, the read throws `PandaDocTimeoutException` with `Sent = true`, and the file disposes the response so the connection returns even if the caller has not reached `Dispose` yet. The caller still disposes on the success path.

Build the request on the hand-written partial. Use the download sub-client's base URL so `UseBaseUrl` is honored. Copy the path and query names the generated method already sends (document id, watermark fields, `separate_files`, attachment id). Set `HttpRequestMessage.Options` key `PandaDocStreamFile` to true. Send it with the client's `HttpClient`.

Handler rules when that option is set:

- A retry still discards the body and releases the socket before the delay, as it does today.
- The final 2xx file response is not passed through `BufferForReplayAsync`. The caller receives the network stream.
- Ownership of the socket moves to the response content. The handler's `finally` must not also release it. Exactly one release happens, on content dispose, on a thrown exception before the file is returned, or on a retry discard.
- A non-2xx final response is not streamed. Read at most 64 KB of the body and throw the non-generic `PandaDocApiException`. These methods do not throw `PandaDocApiException<T>`.

A forgotten `Dispose` holds a connection until the attempt timeout. That is the bound. Do not buffer the file first and then wrap the bytes in a `MemoryStream`.

## 6. Environment factories and queue size

Add:

```csharp
public static PandaDocClient ForSandbox(string apiKey, Action<PandaDocClientOptions>? configure = null)
public static PandaDocClient ForProduction(string apiKey, Action<PandaDocClientOptions>? configure = null)
```

Both trim the key, reject a blank key, build options, run `configure`, then `Validate`, then the existing owning constructor.

`ForSandbox` sets `Environment = Sandbox`, `MaxInFlight = 4`, `MaxQueuedRequests = 5`.

`ForProduction` sets `Environment = Production`, `MaxInFlight = 64`, `MaxQueuedRequests = 32`.

`configure` runs after those assignments, so an explicit override wins. Setting `Environment` alone, on the existing constructor, does not change the queue sizes.

Change the property initializers on `PandaDocClientOptions` to the sandbox numbers: `MaxInFlight = 4`, `MaxQueuedRequests = 5`. The existing `PandaDocClient(string)` and `PandaDocClient(string, options)` constructors stay available and stay on sandbox unless the caller sets `Environment`. Update the README sample to lead with `ForProduction`.

`UseLimits` still installs the cap on the first caller for that key. A later caller with the same in-flight and queue values is a no-op. A later caller with different values throws `InvalidOperationException` that names both pairs and does not mention the API key. Call `UseLimits` from the owning client constructor so the clash happens at startup. Handlers that send before a client constructor still install on first send, which is what the tests do.

Per call, the rate-gate `maxQueued` argument becomes:

```text
spacingSeconds = PandaDocPublishedLimits.DelaySeconds(rpm)
useful = MaxQueueWait == 0 ? 0 : floor(MaxQueueWait.TotalSeconds / spacingSeconds)
maxQueued = min(options.MaxQueuedRequests, useful)
```

Pass that `maxQueued` into `EnterAsync`. Do not change the process pipeline cap (`MaxInFlight + MaxQueuedRequests`) to this per-endpoint number. A waiter the formula cannot fit still gets `PandaDocBusyException` from `EnterAsync` and does not take a slot.

Sandbox at a 30 second wait and a 6 second spacing accepts 5 waiters. Production at 2000 rpm accepts 30. Production at 50 rpm (spacing 2 seconds) accepts 15. A wait of 0 accepts no waiters.

## 7. Interface a test can implement

`IPandaDocClient` is a partial interface.

- `openapi/emit_operations.py` writes the operation methods onto `public partial interface IPandaDocClient` in `Generated/PandaDocOperations.g.cs`, with the same signatures as the client methods. Regenerating must not drop them and must not require a hand edit in `Generated/`.
- A hand-written partial of the same interface declares `WaitUntilDocumentAsync`, `CreateDocumentOnceAsync`, the three stream methods, and `PeekAdmission`.
- The hand-written `PandaDocClient` partial adds `: IPandaDocClient`. One partial declares the interface list.
- `ForSandbox`, `ForProduction`, `Dispose`, `Options`, `HttpClient`, and `UseBaseUrl` stay off the interface.
- The attribute audit keeps checking the class methods. It does not require attributes on the interface.

## 8. Host registration

Add `PandaDocServiceCollectionExtensions.AddPandaDocClient` in this assembly. The project already references `Microsoft.AspNetCore.App`. Do not add a package.

```csharp
public static IServiceCollection AddPandaDocClient(
    this IServiceCollection services,
    string apiKey,
    PandaDocEnvironment environment,
    Action<PandaDocClientOptions>? configure = null)
```

`environment` must be `Sandbox` or `Production`. Build the client with `ForSandbox` or `ForProduction`, passing `configure` through. Register `PandaDocClient` and `IPandaDocClient` as the same singleton. The host disposes it.

If either service type is already registered, throw `InvalidOperationException` before creating the client. Do not replace a registration and do not add a second key. A blank key throws from the factory. The exception text does not contain the key.

## 9. Peek

Add:

```csharp
public readonly struct PandaDocAdmission
{
    public TimeSpan Delay { get; }
    public bool Paused { get; }
}

public PandaDocAdmission PeekAdmission(HttpMethod method, string path, string? mediaType = null)
```

`path` is an absolute path. A null method or a blank path throws. The method builds an `HttpRequestMessage`, copies the client's `Authorization` default header onto it, and calls `PandaDocRateGate.Shared`. It does not send.

Under the gate lock, do not enqueue a hit, do not change `Waiting`, and do not take a socket.

- Circuit open: `Paused = true`, `Delay` is the remaining pause. Ignore the quota number. A closed circuit leaves `Paused = false`.
- Otherwise `Delay` is the wait a new caller would see from `Estimate` at position `Waiting`. A caller who could enter immediately (`hits < rpm` and `Waiting == 0`) gets `TimeSpan.Zero`.
- `rpm > 100_000` returns delay zero and paused false, matching `EnterAsync`.

The budget uses `PandaDocRateBudget.Select` with a null body, the same preliminary budget the handler uses before the body is buffered. A template create therefore peeks at the PDF quota. Document that on the method. Peek does not record a circuit success or failure.

The number is stale as soon as another caller takes the slot. The real call still goes through the gate.

## 10. Webhook signature

Add `PandaDocWebhooks.SignatureMatches`.

```csharp
public static bool SignatureMatches(string sharedKey, ReadOnlySpan<byte> body, string? signature)
```

HMAC-SHA256 of `body` with the UTF-8 bytes of `sharedKey`. Compare the raw hash bytes to the hex-decoded signature with `CryptographicOperations.FixedTimeEquals`.

Return false, and do not throw, when the key is null or blank, the signature is null or blank, the hex is odd-length, the hex has a non-hex character, or the decoded length differs from the hash length. Accept upper and lower hex. Do not parse JSON. Do not log the key or the body.

The primary input is the raw POST bytes. Do not add a `string` body overload. A string would be re-encoded and would not match the signed bytes.

The app reads the `signature` query parameter (already URL-decoded by the host) and returns 403 when this method returns false. This library does not host the endpoint.

## Tests

Extend `Test/PandaDocResilienceTests` with local fakes. No live PandaDoc calls.

- Wait: a fake status sequence `document.uploaded`, then `document.sent`, with target draft, returns the sent status and stops. `document.error` throws the stopped exception and does not poll again. A deadline shorter than the second spacing throws the expired exception after one poll. No request path ends with `/send`.
- Describe: busy, unavailable, timeout sent and not sent, 429 with `Retry-After: 2`, a garbage `Retry-After`, and a `PandaDoc` `InvalidOperationException` map as the table says. A null exception throws.
- OnCall: one success fires once. A callback that throws still returns the response. The notice path has no query. A busy refusal fires once with `Sent` false and `Attempts` 0.
- Create once: two overlapping calls with the same token produce one POST. The lookup request's query name is `metadata_sdk_request_id`. A list of two items throws and does not POST. A timeout with `Sent` true causes the next call to list and not POST. The caller's metadata dictionary is unchanged after the call. A token `abc` throws before HTTP.
- Stream: a response larger than a few bytes is not copied into a `byte[]` by the stream method. Disposing the file releases the socket so the next call can enter a gate whose in-flight limit is 1. The byte[] download method still returns bytes.
- Factories: `ForProduction` sets production and 64/32. `ForSandbox` sets 4/5. A second client for the same key with a different cap throws. The per-call queue formula rejects a sixth sandbox waiter when the spacing is 6 seconds and the wait is 30 seconds.
- Peek: after one hit on a 1 rpm window, peek returns a positive delay and a second peek returns the same delay (the first peek did not take a slot). An open circuit returns `Paused` true.
- Webhook: a known HMAC matches. A flipped last character returns false. An odd-length hex returns false and does not throw. An empty key returns false.

Run `./generate.sh`, then the resilience project. Both must pass with zero warnings. Existing checks stay green, including the anonymous-gate tests. New tests that change a cap or open a circuit use their own `Authorization` value.

## README

Update the call-shape section only.

- Lead the sample with `ForProduction`. Mention `ForSandbox`.
- Say a document becomes ready through `WaitUntilDocumentAsync`, and the result may already be further along than the status that was requested.
- Say `PandaDocOutcome.Describe` is the single read of a failure.
- Say `CreateDocumentOnceAsync` needs a token of 8 to 128 letters, digits, underscores, or hyphens, and that two servers can still both create.
- Say stream downloads must be disposed.
- Say `PeekAdmission` is advisory.
- Say webhook checks use `PandaDocWebhooks.SignatureMatches` on the raw body.

Do not document send.
