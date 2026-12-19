using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PandaDocDotNetSDK;

static class EnterpriseGaps
{

    public static async Task Run(Action<bool, string> check)
    {
        check(PandaDocListStatus.For(DocumentStatusEnum.DocumentCompleted) == DocumentStatusRequestEnum._2, "completed maps to list status 2");

        var marker = "recipient-secret@example.test";
        var events = PandaDocWebhooks.ReadDocumentEvents(Encoding.UTF8.GetBytes(
            "[{\"event\":\"document_state_changed\",\"data\":{\"id\":\"doc-1\",\"status\":\"document.completed\",\"name\":\"" + marker + "\"}},{\"event\":\"recipient_completed\",\"data\":{\"id\":\"doc-2\"}}]"));
        check(events.Count == 2 && events[0].Event == "document_state_changed" && events[0].DocumentId == "doc-1" && events[0].Status == "document.completed" && events[1].Status == null, "webhook events expose id and status");
        try
        {
            PandaDocWebhooks.ReadDocumentEvents(Encoding.UTF8.GetBytes("{\"event\":\"" + marker + "\"}"));
            check(false, "a webhook object is rejected");
        }
        catch (FormatException ex)
        {
            check(!ex.Message.Contains(marker, StringComparison.Ordinal), "a rejected webhook message omits the body");
        }

        var body = Encoding.UTF8.GetBytes("[]");
        var mac = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), body));
        check(PandaDocWebhooks.SignatureMatches("secret", body, " \t" + mac + "\n"), "a webhook signature with surrounding space still matches");

        await MetadataAndDates(check);
        await PinAndRecover(check);
        await WaitCap(check);
        await SharesAndHolds(check);
        await SendOnce(check);
        await WebhookWalk(check);
        await KeyAndMeter(check);
        await Configuration(check);
    }

    private static async Task MetadataAndDates(Action<bool, string> check)
    {
        var router = new QueryRouter();
        var options = Quiet();
        options.DocumentListPageSize = 2;
        options.DocumentListMaxPages = 3;
        using var client = Client(options, router, "API-Key list-meta");
        try
        {
            await client.ListDocumentsAsync(new ListDocumentsInput { Metadata = new[] { "customer=acme" } });
            check(false, "the metadata query parameter is rejected");
        }
        catch (ArgumentException)
        {
            check(router.Calls == 0, "the metadata query parameter is rejected before HTTP");
        }

        router.Pages.Enqueue("{\"results\":[{\"id\":\"a\"},{\"id\":\"b\"}]}");
        router.Pages.Enqueue("{\"results\":[{\"id\":\"c\"}]}");
        var seen = new List<string>();
        var created = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.FromHours(-5));
        await foreach (var item in client.EnumerateDocumentsAsync(
            new ListDocumentsInput { CreatedFrom = created },
            new Dictionary<string, string> { ["customer"] = "acme" },
            DocumentStatusEnum.DocumentCompleted))
        {
            if (item.Id != null)
            {
                seen.Add(item.Id);
            }
        }

        var query = router.Queries.Count == 0 ? "" : router.Queries[0];
        check(seen.Count == 3 && seen[0] == "a" && seen[2] == "c", "enumerate walks one short page and stops");
        check(query.Contains("metadata_customer=acme", StringComparison.Ordinal) && !query.Contains("metadata=", StringComparison.Ordinal), "enumerate sends metadata_{key}");
        check(query.Contains("created_from=2026-12-09T05%3A00%3A00Z", StringComparison.Ordinal) || query.Contains("created_from=2026-12-09T05:00:00Z", StringComparison.Ordinal), "a zoned filter is sent as UTC");
        check(query.Contains("status=2", StringComparison.Ordinal), "enumerate uses the numeric status filter");
    }

    private static async Task PinAndRecover(Action<bool, string> check)
    {
        var marker = "list-body-secret";
        var bad = new QueryRouter();
        bad.Pages.Enqueue("{not-json " + marker);
        using (var client = Client(Quiet(), bad, "API-Key bad-json"))
        {
            try
            {
                await client.ListDocumentsByMetadataAsync(new ListDocumentsInput(), new Dictionary<string, string> { ["customer"] = "acme" });
                check(false, "a bad list body is rejected");
            }
            catch (PandaDocApiException ex)
            {
                check(!ex.Message.Contains(marker, StringComparison.Ordinal) && ex.Response == null, "a bad list body omits the payload");
            }
        }

        var pages = new QueryRouter();
        pages.Pages.Enqueue("{\"results\":[null,{\"id\":\"kept\"}]}");
        pages.Pages.Enqueue("{\"results\":[]}");
        var pageOptions = Quiet();
        pageOptions.DocumentListPageSize = 2;
        using (var client = Client(pageOptions, pages, "API-Key null-item"))
        {
            var seen = new List<string>();
            await foreach (var item in client.EnumerateDocumentsAsync(new ListDocumentsInput()))
            {
                seen.Add(item.Id ?? "null");
            }

            check(seen.Count == 1 && seen[0] == "kept", "a null list row is not returned");
        }

        var send = new SendRouter();
        send.Status = "document.draft";
        send.BlockStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var owned = Owned("pin-key", Quiet(), send))
        {
            var sending = owned.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-pin", Body = new DocumentSendRequest() });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (send.Authorizations.Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(10);
            }

            owned.UseApiKey("pin-key-next");
            send.BlockStatus.TrySetResult();
            await sending;
            var first = send.Authorizations.Count == 0 ? "" : send.Authorizations[0];
            var last = send.Authorizations.Count == 0 ? "" : send.Authorizations[^1];
            check(first.EndsWith("pin-key", StringComparison.Ordinal) && last.EndsWith("pin-key", StringComparison.Ordinal) && !last.EndsWith("pin-key-next", StringComparison.Ordinal), "a send that already started keeps its key");
        }

        var walk = new QueryRouter();
        walk.BlockFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        walk.Pages.Enqueue("{\"results\":[{\"id\":\"p1\"}]}");
        walk.Pages.Enqueue("{\"results\":[{\"id\":\"p2\"}]}");
        var walkOptions = Quiet();
        walkOptions.DocumentListPageSize = 1;
        using (var owned = Owned("walk-key", walkOptions, walk))
        {
            var seen = new List<string>();
            async Task Walk()
            {
                await foreach (var item in owned.EnumerateDocumentsAsync(new ListDocumentsInput()))
                {
                    seen.Add(item.Id ?? "");
                }
            }

            var walking = Walk();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (walk.Authorizations.Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(10);
            }

            owned.UseApiKey("walk-key-next");
            walk.BlockFirst.TrySetResult();
            await walking;
            var second = walk.Authorizations.Count < 2 ? "" : walk.Authorizations[1];
            check(seen.Count >= 2 && seen[0] == "p1" && seen[1] == "p2" && second.EndsWith("walk-key", StringComparison.Ordinal) && !second.EndsWith("walk-key-next", StringComparison.Ordinal), "a document walk keeps the key it started with");
        }

        var recoverOptions = Quiet();
        recoverOptions.CreateHoldCapacity = 1;
        recoverOptions.Policies[PandaDocRetryClass.Write].RetryOnTransportError = false;
        var recover = new CreateRouter { FailPost = true };
        using var recoverClient = Client(recoverOptions, recover, "API-Key recover-hold");
        try
        {
            await recoverClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Recover" } }, "token-recover-a");
            check(false, "a failed create is uncertain");
        }
        catch (HttpRequestException)
        {
            check(recover.Posts == 1, "a failed create is uncertain");
        }

        recover.FailPost = false;
        recover.ListJson = "{\"results\":[{\"id\":\"doc-found\"}]}";
        var found = await recoverClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Recover" } }, "token-recover-a");
        check(found.Id == "doc-found" && recover.Posts == 1, "a found document clears the uncertain create");
        recover.ListJson = "{\"results\":[]}";
        var next = await recoverClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Next" } }, "token-recover-b");
        check(next.Id == "doc-1" && recover.Posts == 2, "a cleared hold leaves room for the next create");

        var cased = new CreateRouter();
        using (var client = Client(Quiet(), cased, "API-Key case-id"))
        {
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput
                {
                    Body = new DocumentCreateRequest
                    {
                        Name = "Case",
                        Metadata = new Dictionary<string, object> { ["SDK_REQUEST_ID"] = "other-token" }
                    }
                }, "token-case-1");
                check(false, "a mismatched sdk_request_id is rejected");
            }
            catch (ArgumentException)
            {
                check(cased.Posts == 0 && cased.Lists == 0, "a mismatched sdk_request_id is rejected before HTTP");
            }

            await client.CreateDocumentOnceAsync(new CreateDocumentInput
            {
                Body = new DocumentCreateRequest
                {
                    Name = "Case",
                    Metadata = new Dictionary<string, object> { ["SDK_REQUEST_ID"] = "token-case-1" }
                }
            }, "token-case-1");
            check(cased.Posts == 1 && cased.LastPost.Contains("\"sdk_request_id\":\"token-case-1\"", StringComparison.Ordinal) && !cased.LastPost.Contains("SDK_REQUEST_ID", StringComparison.Ordinal), "sdk_request_id is stored under the canonical key");
        }

        var frozenRouter = new QueryRouter();
        frozenRouter.BlockFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        frozenRouter.Pages.Enqueue("{\"results\":[{\"id\":\"a\"}]}");
        frozenRouter.Pages.Enqueue("{\"results\":[]}");
        var frozenOptions = Quiet();
        frozenOptions.DocumentListPageSize = 1;
        var filter = new ListDocumentsInput { Q = "keep-me" };
        var filterMetadata = new Dictionary<string, string> { ["customer"] = "acme" };
        using (var client = Client(frozenOptions, frozenRouter, "API-Key freeze"))
        {
            async Task Walk()
            {
                await foreach (var item in client.EnumerateDocumentsAsync(filter, filterMetadata))
                {
                    _ = item.Id;
                }
            }

            var walking = Walk();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (frozenRouter.Authorizations.Count == 0 && watch.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(10);
            }

            filter.Q = "changed";
            filterMetadata["customer"] = "other";
            frozenRouter.BlockFirst.TrySetResult();
            await walking;
            var second = frozenRouter.Queries.Count < 2 ? "" : frozenRouter.Queries[1];
            check(second.Contains("q=keep-me", StringComparison.Ordinal) && second.Contains("metadata_customer=acme", StringComparison.Ordinal) && !second.Contains("changed", StringComparison.Ordinal) && !second.Contains("metadata_customer=other", StringComparison.Ordinal), "a document walk keeps the filter it started with");
        }
    }

    private static async Task WaitCap(Action<bool, string> check)
    {
        var paths = new List<string>();
        var script = new StatusScript(new[] { "document.draft" }, paths);
        var options = Quiet();
        options.Environment = PandaDocEnvironment.Production;
        options.MaxStatusWait = TimeSpan.FromMinutes(5);
        using var client = Client(options, script, "API-Key wait-cap");
        try
        {
            await client.WaitUntilDocumentAsync("doc-wait", DocumentStatusEnum.DocumentCompleted, TimeSpan.FromHours(1));
            check(false, "a deadline past MaxStatusWait is rejected");
        }
        catch (ArgumentException)
        {
            check(script.Calls == 0, "a deadline past MaxStatusWait makes no HTTP call");
        }
    }

    private static async Task SharesAndHolds(Action<bool, string> check)
    {
        using var first = PandaDocClient.ForSandbox("share-key", options => options.QuotaShares = 2);
        try
        {
            using var second = PandaDocClient.ForSandbox("share-key", options => options.QuotaShares = 3);
            check(false, "a second share count throws");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(!ex.Message.Contains("share-key", StringComparison.Ordinal), "a share mismatch does not name the key");
        }

        var pacedOptions = Quiet();
        pacedOptions.RequestsPerMinuteOverride = 2;
        pacedOptions.QuotaShares = 2;
        var pacedRouter = new QueryRouter();
        using (var paced = Client(pacedOptions, pacedRouter, "API-Key pace"))
        {
            await paced.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
            var admission = paced.PeekAdmission(HttpMethod.Get, "/public/v1/templates");
            check(admission.Delay > TimeSpan.Zero, "two shares turn a 2 rpm quota into 1 rpm");
        }

        var openOptions = Quiet();
        openOptions.RequestsPerMinuteOverride = 2;
        openOptions.QuotaShares = 1;
        using (var open = Client(openOptions, new QueryRouter(), "API-Key pace-open"))
        {
            await open.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
            var admission = open.PeekAdmission(HttpMethod.Get, "/public/v1/templates");
            check(admission.Delay == TimeSpan.Zero, "one share of a 2 rpm quota still has a slot");
        }

        var holdOptions = Quiet();
        holdOptions.CreateHoldCapacity = 1;
        holdOptions.Policies[PandaDocRetryClass.Write].AttemptTimeout = TimeSpan.FromSeconds(30);
        holdOptions.Policies[PandaDocRetryClass.Write].OverallTimeout = TimeSpan.FromSeconds(30);
        var holder = new CreateRouter();
        holder.BlockPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var holdClient = Client(holdOptions, holder, "API-Key hold-full");
        var blocked = holdClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Hold" } }, "token-full-a");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (holder.Posts == 0 && watch.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        var posts = holder.Posts;
        try
        {
            await holdClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Hold" } }, "token-full-b");
            check(false, "a full create hold map refuses the next POST");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.Contains("capacity", StringComparison.Ordinal) && holder.Posts == posts, "a full create hold map refuses the next POST");
        }

        holder.BlockPost.TrySetResult();
        try
        {
            await blocked;
        }
        catch (Exception)
        {
        }
    }

    private static async Task SendOnce(Action<bool, string> check)
    {
        var router = new SendRouter();
        var options = Quiet();
        using var client = Client(options, router, "API-Key send-once");
        router.Status = "document.sent";
        var already = await client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-send", Body = new DocumentSendRequest() });
        check(already.AlreadySent && already.Status == "document.sent" && router.Sends == 0, "an emailed document is not sent again");

        router.Status = "document.approved";
        try
        {
            await client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-send", Body = new DocumentSendRequest() });
            check(false, "an approved document stays on SendDocumentAsync");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(router.Sends == 0, "an approved document is not sent by SendDocumentOnce");
        }

        router.Status = "document.draft";
        router.BlockSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-join", Body = new DocumentSendRequest() });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (router.Sends == 0 && watch.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        var second = client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-join", Body = new DocumentSendRequest() });
        await Task.Delay(50);
        var sendsWhileJoined = router.Sends;
        router.BlockSend.TrySetResult();
        var firstResult = await first;
        var secondResult = await second;
        check(sendsWhileJoined == 1 && firstResult.AlreadySent == false && secondResult.Response?.Id == "doc-join", "two overlapping sends share one POST");
    }

    private static async Task WebhookWalk(Action<bool, string> check)
    {
        var router = new QueryRouter();
        router.Pages.Enqueue("{\"items\":[{\"uuid\":\"6680b700-cbb8-4ab9-bf99-15d1cb4ab9f2\",\"type\":\"document_state_changed\",\"error\":\"TIMEOUT_ERROR\"},{\"uuid\":\"2b97b5ee-01e2-4cd9-9ff8-f28c4376bcb2\",\"type\":\"document_state_changed\",\"error\":\"CONNECT_ERROR\"}]}");
        router.Pages.Enqueue("{\"items\":[]}");
        var options = Quiet();
        options.WebhookEventPageSize = 2;
        using var client = Client(options, router, "API-Key webhook-walk");
        var count = 0;
        await foreach (var item in client.EnumerateWebhookEventsAsync(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), failuresOnly: true))
        {
            count++;
            check(item.Uuid != null, "a delivery summary keeps its id");
        }

        var query = router.Queries.Count == 0 ? "" : router.Queries[0];
        check(count == 2, "webhook walk returns one short page of failures");
        check(query.Contains("since=2026-06-01T00%3A00%3A00Z", StringComparison.Ordinal) || query.Contains("since=2026-06-01T00:00:00Z", StringComparison.Ordinal), "webhook since is UTC");
        check(query.Contains("error=", StringComparison.Ordinal), "failuresOnly sends the error filter");
    }

    private static async Task KeyAndMeter(Action<bool, string> check)
    {
        long calls = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PandaDocMetrics.MeterName && instrument.Name == "pandadoc.calls")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => calls += measurement);
        listener.Start();

        PandaDocCallNotice? notice = null;
        var options = Quiet();
        options.OnCall = seen => notice = seen;
        var keys = new KeyRouter();
        using var client = Owned("API-Key rotate-a", options, keys);
        await client.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
        var first = keys.Authorizations.Count == 0 ? "" : keys.Authorizations[0];
        client.UseApiKey("rotate-b");
        await client.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
        var second = keys.Authorizations.Count < 2 ? "" : keys.Authorizations[1];
        check(first.EndsWith("rotate-a", StringComparison.Ordinal) && second.EndsWith("rotate-b", StringComparison.Ordinal), "UseApiKey changes the next request");
        try
        {
            client.UseApiKey(" ");
            check(false, "a blank key is rejected");
        }
        catch (ArgumentException)
        {
            await client.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
            var third = keys.Authorizations.Count < 3 ? "" : keys.Authorizations[2];
            check(third.EndsWith("rotate-b", StringComparison.Ordinal), "a blank key leaves the current key in place");
        }

        check(notice != null && notice.Operation == "GET /public/v1/templates" && notice.Elapsed >= notice.Upstream && notice.LocalWait == notice.Elapsed - notice.Upstream, "a call splits local wait from upstream and names the template");
        listener.RecordObservableInstruments();
        check(calls >= 2, "the meter counts calls");
    }

    private static async Task Configuration(Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiKey"] = "config-key",
            ["Environment"] = "Production",
            ["QuotaShares"] = "4",
            ["MaxStatusWait"] = "00:10:00"
        }).Build();
        var services = new ServiceCollection();
        services.AddPandaDocClient(config);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<PandaDocClient>();
        check(client.Options.Environment == PandaDocEnvironment.Production && client.Options.QuotaShares == 4 && client.Options.MaxStatusWait == TimeSpan.FromMinutes(10), "a PandaDoc configuration section binds the named settings");
    }

    private static PandaDocClientOptions Quiet()
    {
        var options = PandaDocClientOptions.CreateDefault();
        options.RequestsPerMinuteOverride = 100000;
        options.RateLimitRetries = 0;
        options.CircuitFailureThreshold = 0;
        foreach (var policy in options.Policies.Values)
        {
            policy.BaseDelay = TimeSpan.Zero;
            policy.MaxDelay = TimeSpan.Zero;
            policy.JitterFactor = 0;
        }

        return options;
    }

    private static PandaDocClient Client(PandaDocClientOptions options, HttpMessageHandler inner, string authorization)
    {
        var handler = new PandaDocResilienceHandler(options, inner);
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        return new PandaDocClient(http, options);
    }

    private static PandaDocClient Owned(string apiKey, PandaDocClientOptions options, HttpMessageHandler inner)
    {
        options.Validate();
        var handler = new PandaDocResilienceHandler(options, inner);
        var key = new PandaDocApiKey(apiKey);
        handler.ApiKey = key;
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key " + key.Current);
        PandaDocApiKeys.Attach(http, key);
        return new PandaDocClient(http, options);
    }

}

sealed class QueryRouter : HttpMessageHandler
{

    public int Calls { get; private set; }

    public List<string> Queries { get; } = new List<string>();

    public List<string> Authorizations { get; } = new List<string>();

    public Queue<string> Pages { get; } = new Queue<string>();

    public TaskCompletionSource? BlockFirst { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        if (BlockFirst != null && Calls == 1)
        {
            await BlockFirst.Task.WaitAsync(cancellationToken);
        }

        Queries.Add(request.RequestUri?.Query ?? "");
        var body = Pages.Count == 0 ? "{\"results\":[]}" : Pages.Dequeue();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

}

sealed class SendRouter : HttpMessageHandler
{

    public int Sends { get; private set; }

    public string Status { get; set; } = "document.draft";

    public TaskCompletionSource? BlockSend { get; set; }

    public TaskCompletionSource? BlockStatus { get; set; }

    public List<string> Authorizations { get; } = new List<string>();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (request.Method == HttpMethod.Post && path.EndsWith("/send", StringComparison.OrdinalIgnoreCase))
        {
            Sends++;
            if (BlockSend != null)
            {
                await BlockSend.Task.WaitAsync(cancellationToken);
            }

            return Json("{\"id\":\"" + path.Split('/')[^2] + "\",\"status\":\"document.sent\"}");
        }

        if (BlockStatus != null)
        {
            await BlockStatus.Task.WaitAsync(cancellationToken);
        }

        return Json("{\"id\":\"doc-send\",\"status\":\"" + Status + "\"}");
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

}

sealed class KeyRouter : HttpMessageHandler
{

    public List<string> Authorizations { get; } = new List<string>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"results\":[]}", Encoding.UTF8, "application/json")
        });
    }

}
