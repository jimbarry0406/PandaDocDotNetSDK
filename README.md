# PandaDocDotNetCoreSDK

An unofficial .NET client for the [PandaDoc API](https://developers.pandadoc.com/reference/about). It is not affiliated with PandaDoc.

- Every PandaDoc operation is available as a typed call with .NET names. The models are generated from the pinned OpenAPI document.
- One-call workflows are safe to repeat: create, wait until ready, send, sign, download, and sync changes.
- Calls are paced to PandaDoc's published per-endpoint quotas. Retries are safe because writes are never repeated blindly. A circuit breaker pauses calls during an outage. Every outcome is reported through one typed exception family.
- Webhook signatures are verified. Updates are parsed, deduplicated, and ordered.
- Multiple workspaces are supported through OAuth, or through a provisioned key per workspace.

**Targets:** .NET 10. **Dependencies:** Newtonsoft.Json and the `Microsoft.Extensions.*` abstractions. ASP.NET Core is not required.
**License:** MIT. **Wiki:** https://github.com/jimbarry0406/PandaDocDotNetSDK/wiki

```bash
dotnet add package PandaDocDotNetCoreSDK
```

## Quick start

Create one client per key and share it for the life of the app. It is thread-safe.

```csharp
using PandaDocDotNetSDK;

using var client = PandaDocClient.ForProduction(apiKey);   // or ForSandbox(apiKey)

var draft = new PandaDocDocumentDraft { Name = "Order 1001", TemplateId = "tmpl_123" };
draft.Recipients.Add(new PandaDocRecipientDraft { Email = "buyer@example.com", FirstName = "Ada", Role = "Client" });
draft.Tokens.Add(new PandaDocTokenDraft("Order.Total", "$1,250.00"));
draft.Metadata["order_id"] = "1001";

// Creates the document, waits for PandaDoc to finish processing it, and sends it.
// Call it again with the same token after any failure: it reuses the document and does not email twice
// (per process; see "What Once means" for two processes racing).
var result = await client.CreateAndSendDocumentAsync(draft, token: "order-1001",
    new DocumentSendRequest { Subject = "Please sign", Message = "Thanks for your order." });

Console.WriteLine($"{result.DocumentId} sent (already sent before: {result.AlreadySent})");
```

The environment matters. A sandbox key shares 10 requests per minute across all endpoints, while a production key gets each endpoint's own published quota. Choose it with `ForProduction`, `ForSandbox`, or `new PandaDocClient(apiKey, PandaDocEnvironment.Production)`.

## The document lifecycle

| Step | Call | Notes |
| --- | --- | --- |
| Create | `CreateDocumentOnceAsync(input, token)` | It also has `…FromUploadOnceAsync` and `…FromMarkdownUploadOnceAsync` forms. `PandaDocDocumentDraft.BuildTemplate / BuildUpload / BuildMarkdown` builds the input. |
| Wait until ready | `WaitForDocumentAsync(id, DocumentStatusEnum.DocumentDraft)` | Returns a typed `PandaDocDocumentView`. Polls are paced by the status quota. |
| Send | `SendDocumentOnceAsync(input)` | Sends only a draft. A document that has already been sent comes back with `AlreadySent = true`. |
| All three at once | `CreateAndSendDocumentAsync(draft, token)` / `CreateAndSendDocumentFromFileAsync(...)` | Safe to repeat with the same token. |
| Sign in your app | `CreateSigningLinkForEmailAsync(id, email)` / `CreateSigningLinkForRecipientAsync(id, recipientId)` | The link lifetime is `SigningLinkLifetime`. |
| Remind | `CreateManualReminderOnceAsync(input)` | |
| Read | `GetDocumentAsync(id)`, `GetDocumentStatusAsync(id)`, `ReadDocumentViewAsync(id)` | The view gives you typed dates, status, recipients, fields, and totals. |
| Download | `DownloadDocumentStreamAsync(input)` | Streams the file. Dispose the `PandaDocFile`. |
| Sync | `EnumerateDocumentChangesAsync(cursor)` | Walks documents changed since a stored cursor, with overlap and resume. Deleted documents never appear (PandaDoc leaves them out of the list), so track deletions with the `document_deleted` webhook (in `TrackingTriggers`) or a separate `EnumerateDocumentsAsync(new ListDocumentsInput { Deleted = true })` walk. |
| Report | `EnumerateDocumentsAsync(...)`, `EnrichDocumentsAsync(ids)` | `EnrichDocumentsAsync` runs on the background lane. Wrap a report walk in `using (PandaDocLane.Background())` so it never starves interactive calls. The walk honors `Count` (at most 100) and starts at `Page`. With no `OrderBy` it reads in `date_created` order, so a status change mid-walk cannot move rows between pages. Rows are unique by id within a walk, but a document deleted mid-walk still shifts later rows up one place, so one can be missed; use the change walk when every row matters. |

### What "Once" means

For each method, "Once" guarantees there is **at most one** attempt in flight or of uncertain outcome per key in this process. It also never blindly repeats a write that may have reached PandaDoc.

- **Create:** the key is your `token`. It is stored as `sdk_request_id` metadata, so a retry from any process finds the first document instead of creating another. If PandaDoc's list index has not caught up yet, two processes racing at the same instant can still both create.
- **Send:** the key is the document id. A send whose outcome is uncertain (a timeout after it was sent, a dropped connection, or a cancellation after it was sent) is held for `SendHoldFor`. A send that is not uncertain re-reads the status first. Two processes sending the same document at the same instant can still both send.
- **Reminder:** the key is the document id. Only an uncertain reminder blocks the next one. A successful reminder does not.

Every other operation is generated. Each one takes a single input object and also has a plain-id overload where that makes sense: `GetTemplateAsync(templateId)`, `DeleteDocumentAsync(documentId)`, `ListTemplatesAsync(new ListTemplatesInput { Count = 50 })`. Raw wire calls such as `CreateDocumentAsync` and `SendDocumentAsync` are still available when you need exact control.

## Webhooks

```csharp
// At each start-up: idempotent by name, and it never rotates the shared key.
var sub = await client.EnsureWebhookSubscriptionAsync("orders", new Uri("https://app.example.com/pandadoc/webhook"),
    PandaDocWebhooks.TrackingTriggers, PandaDocWebhooks.TrackingPayload);
// Keep one ring for the process. client can be the IPandaDocClient from DI.
// sub.SharedKey can be null when PandaDoc did not return it; the ring reads it on the first delivery.
var webhookKeys = new PandaDocWebhookKeyRing(client, sub);

// In the endpoint: verify the raw bytes, then parse those same bytes.
// On a mismatch the ring re-reads the surviving subscription's key (at most once per WebhookKeyRefreshInterval) and checks again.
// If that re-read failed it throws (a 5xx, so PandaDoc retries) instead of returning false.
if (!await webhookKeys.VerifyAsync(body, request.Query["signature"], request.HttpContext.RequestAborted))
    return Results.Unauthorized();

foreach (var update in PandaDocWebhooks.ReadDocumentUpdates(body))
{
    if (await seen.ContainsAsync(update.DedupKey)) continue;         // deliveries can repeat
    var decision = PandaDocDocumentProgress.Decide(stored.Status, stored.Modified,
                                                   update.Document.Status, update.Document.ModifiedAt);
    if (decision.Apply) await SaveAsync(update.Document);             // out-of-order safe
    await seen.AddAsync(update.DedupKey);                             // only after the save
}
```

Record the dedupe key only after the save succeeds (or in the same transaction). Recorded first, a failed save returns 500, PandaDoc retries, and the retry is skipped as a repeat, so the update is lost.

`EnsureWebhookSubscriptionAsync` is idempotent by name. Calls on one client run one at a time. Across replicas starting together, each call that creates waits `WebhookSubscriptionSettleDelay` (default 2 seconds), lists again, keeps the subscription with the lowest `uuid`, deletes its own create if that is not the one, and returns the survivor's shared key; it never returns a create another replica already deleted. Existing same-name duplicates that agree on URL, active state, triggers, and payload are reduced to that survivor; duplicates that differ throw `PandaDocRejectedException` and are left for you to resolve.

A replica whose second list ran before another replica's create was visible can still return its own subscription, and a later call on any replica deletes it as a duplicate. **A deleted subscription's key stops verifying**: deliveries now come only from the survivor, signed with its own key. `PandaDocWebhookKeyRing.VerifyAsync` recovers: on a mismatch it calls `FindWebhookSubscriptionAsync(name, url)`, which returns the survivor among *active* subscriptions with that name and the ring's URL (an inactive or differently addressed same-name subscription is never adopted; with no match the current key stays), takes its key, and checks again. One list runs at a time, at most once per `WebhookKeyRefreshInterval` (default 1 minute), so forged deliveries cannot flood PandaDoc. The re-read is shared and is not tied to any request: it runs in the interactive lane with no caller's correlation id or activity, even when the caller is in `PandaDocLane.Background()`, and an aborted request stops only its own wait. A failed re-read is rethrown to every mismatch until its hold passes: the full interval when PandaDoc answered, but only the failure's `RetryAfter` (or `BusyRetryAfter`), capped at the interval, when it never reached PandaDoc or names a retry-after. `PandaDocWebhooks.SignatureMatches` with a fixed key does not recover. Run ensure at each start-up instead of caching the key across deployments.

`EnumerateWebhookEventsAsync(since)` walks failed deliveries, so you can replay what you missed. A null `to` is pinned to the time of the call, and events are unique by `uuid` within a walk.

## Errors

Every PandaDoc failure derives from `PandaDocException`, so you can catch it in one place. `ex.Outcome` classifies it: `Kind`, `StatusCode`, `RetryAfter`, and `Sent` (whether the request reached PandaDoc). `ex.IsRetryable` tells you whether the same call can simply be made again later.

| Exception | Meaning |
| --- | --- |
| `PandaDocApiException` | PandaDoc returned an error status. `StatusCode` and `Response` are set. A 2xx answer the SDK cannot use (such as a document list with a blank body, a body that is not JSON, or no `results`, or a webhook subscription or event list with no `items`) also throws it, with `Outcome.Sent = true` and `Kind = Other`, so a walk never ends early as if complete. |
| `PandaDocBusyException` | The local queue is full, or the call would miss the quota. Nothing was sent. Wait `RetryAfter`. |
| `PandaDocUnavailableException` | PandaDoc is failing, so new calls are paused. One probe call lifts the pause automatically. |
| `PandaDocTimeoutException` | An attempt or the overall budget elapsed. `Sent` says whether it reached PandaDoc. |
| `PandaDocWaitExpiredException` / `PandaDocDocumentStoppedException` | A wait ended before the target status was reached, or the document stopped at a status that cannot reach it. |
| `PandaDocPageLimitException` | A walk hit its page cap. For a change walk, call it again with `ex.ModifiedSince` and `ex.ResumePage`; keep your stored cursor until a walk finishes. For `EnumerateDocumentsAsync`, call it again with the same input and `Page = ex.ResumePage`. For `EnumerateWebhookEventsAsync`, call it again with the same `since`, `to: ex.ResumeTo` (the pinned bound), and `startPage: ex.ResumePage`; for `PandaDocPages.Enumerate`, the same arguments and `startPage: ex.ResumePage`. |
| `PandaDocRejectedException` | A precondition for a safe call was not met, or PandaDoc returned something the SDK cannot act on. |

Argument mistakes throw `ArgumentException`. Calling an API in the wrong state throws `InvalidOperationException`.

## Dependency injection, configuration, logging

```csharp
builder.Services.AddPandaDocClient(builder.Configuration.GetSection("PandaDoc"));
// Inject IPandaDocDocumentFlow (the lifecycle above) or IPandaDocClient (every operation).
```

```json
"PandaDoc": { "ApiKey": "…", "Environment": "Production", "QuotaShares": 2, "MaxStatusWait": "00:10:00" }
```

- `Environment` is required. A missing or unknown value fails at startup instead of silently throttling a production key.
- The key and the options are validated at registration. The container builds the client on first use and disposes it.
- The client logs to category `PandaDoc.Client` through the container's `ILoggerFactory`: calls at Debug, failures at Warning, retries at Information. Keys, tokens, query strings, and bodies are never logged.
- Metrics come from meter `PandaDoc.Client`. `PandaDocClientOptions.OnCall` and `OnRetry` give you each call notice directly.
- Use the `(IServiceProvider, PandaDocClientOptions)` overload when a callback needs other services.

The client owns its `SocketsHttpHandler`. Pooled connections are recycled every `ConnectionLifetime`, which keeps DNS fresh (the problem `IHttpClientFactory` solves). Pacing, the circuit breaker, and the once-holds are shared per key across clients in the process. So register the client as a singleton rather than as a typed `HttpClient`.

## Tuning

Every retry, timeout, page size, hold, and quota share is a named, documented, validated property on `PandaDocClientOptions`. Set them in the configure callback or in configuration:

```csharp
using var client = PandaDocClient.ForProduction(apiKey, options =>
{
    options.QuotaShares = 3;                       // three processes share this key
    options.RateLimitRetries = 5;
    options.Policies[PandaDocRetryClass.Read].AttemptTimeout = TimeSpan.FromSeconds(20);
});
```

A client keeps a validated, frozen copy of its options. Assigning to `client.Options` throws. Call `client.Options.Clone()` to build another client with a small change. Clients that share a key share one rate gate and one set of once-holds, so `MaxInFlight`, `MaxQueuedRequests`, `QuotaShares`, and the create and send hold settings must match on every client for that key. A mismatch throws when the second client is built.

- Reads, deletes, and downloads retry transient failures. Send, reminders, editing sessions, OAuth code exchange, and other creates do not, because repeating them is unsafe.
- A 429 is retried on every endpoint, because PandaDoc refused the call.
- A burst that would exceed the published quota waits in a short local queue. Past that queue it fails with `PandaDocBusyException`.
- Wrap reports and back-fills in `using (PandaDocLane.Background()) { … }` so they fail fast instead of queuing ahead of user traffic.

## Workspaces

Connect each workspace with OAuth or a provisioned key, then call `workspaces.For(workspaceId)` to get its document flow. See [Using workspaces](docs/using-workspaces.md).

## Regenerating the models

```bash
./generate.sh
```

This script normalizes the pinned OpenAPI document and runs NSwag. It then gives every type and member a .NET PascalCase name (wire names stay in `[JsonProperty]` / `[EnumMember]`), emits one input class, output type, and documented method per operation, and refreshes the published rate limits.

## Running the samples

`Test/ConsoleTemplateApiTest` and `Test/ConsoleFileApiTest` are small programs that call the PandaDoc sandbox. Each one creates a draft document; neither sends one.

1. **Get a sandbox API key** from the Developer Dashboard in your PandaDoc account settings.
2. **Save the key.** From the repository folder, copy the template:

   ```bash
   cp client_setup.local.example.json client_setup.local.json
   ```

   Open `client_setup.local.json` and replace `paste-your-sandbox-api-key-here` with your key. Git ignores this file, so your key is never committed.

   Instead of the file, you can set the `PANDADOC_API_KEY` environment variable. It takes priority over the file.
3. **Run a sample** from the repository folder:

   ```bash
   dotnet run --project Test/ConsoleTemplateApiTest
   ```

If the key is missing or still the placeholder, the sample prints what to fix and exits.

The automated tests in `Test/PandaDocResilienceTests` need no key; they never call PandaDoc:

```bash
dotnet run --project Test/PandaDocResilienceTests
```

## Credits

Derived from Richard Downer's original [PandaDoc.NET](https://github.com/richarddowner/PandaDoc) (2015). It uses [Newtonsoft.Json](https://www.newtonsoft.com/json) (MIT) and [NSwag](https://github.com/RicoSuter/NSwag) (MIT) at build time.
