using System.Net;
using System.Text;
using Newtonsoft.Json;

namespace PandaDocDotNetSDK;

static class ReportingGaps
{

    public static async Task Run(Action<bool, string> check)
    {
        View(check);
        await ReadAndEnrich(check);
        await Signing(check);
        await Subscription(check);
        Options(check);
    }

    private static void View(Action<bool, string> check)
    {
        var json = "{\"id\":\"doc-1\",\"status\":\"document.sent\",\"date_modified\":\"2026-12-09T05:00:00.900000Z\",\"grand_total\":{\"amount\":\"1,250.50\",\"currency\":\"USD\"},\"fields\":["
            + "{\"name\":\"Agree\",\"type\":\"checkbox\",\"value\":true},"
            + "{\"name\":\"Company\",\"type\":\"text\",\"value\":\"Acme\"},"
            + "{\"name\":\"Qty\",\"type\":\"text\",\"value\":3},"
            + "{\"name\":\"Sign\",\"type\":\"signature\",\"value\":{\"uuid\":\"sig-1\"}}"
            + "],\"recipients\":["
            + "{\"type\":\"recipient\",\"email\":\"b@example.test\",\"has_completed\":false,\"signing_order\":2},"
            + "{\"type\":\"recipient\",\"email\":\"a@example.test\",\"has_completed\":false,\"signing_order\":1},"
            + "{\"type\":\"recipient\",\"email\":\"c@example.test\",\"has_completed\":false},"
            + "{\"type\":\"recipient\",\"email\":\"done@example.test\",\"has_completed\":true,\"signing_order\":1}"
            + "]}";
        var details = JsonConvert.DeserializeObject<DocumentDetailsResponse>(json);
        var view = PandaDocDocumentView.From(details!);
        check(view.Amount == 1250.50m && view.Currency == "USD" && view.GrandTotal == "1,250.50", "a grouped total parses as invariant decimal");
        var signature = view.Fields.Count == 4 ? view.Fields[3].Value : null;
        check(view.Fields.Count == 4 && view.Fields[0].Value == "true" && view.Fields[0].Type == "checkbox" && view.Fields[1].Value == "Acme" && view.Fields[1].Type == "text" && view.Fields[2].Value == "3" && signature != null && signature.Contains("sig-1", StringComparison.Ordinal), "checkbox and text field values both deserialize");
        var outstanding = view.OutstandingRecipients;
        check(outstanding.Count == 3 && outstanding[0].Email == "a@example.test" && outstanding[1].Email == "b@example.test" && outstanding[2].Email == "c@example.test", "outstanding recipients follow signing order");

        var badMoney = PandaDocDocumentView.From(new DocumentDetailsResponse { Id = "doc-x", GrandTotal = new GrandTotal { Amount = "not-money", Currency = "USD" } });
        check(badMoney.Amount == null && badMoney.GrandTotal == "not-money", "an unparseable total stays null");

        var early = Webhook("document_state_changed", "2026-12-09T05:00:00.100000Z", "document.viewed");
        var later = Webhook("document_state_changed", "2026-12-09T05:00:00.900000Z", "document.viewed");
        check(early.DedupKey == later.DedupKey && early.DedupKey.Contains("2026-12-09T05:00:00Z", StringComparison.Ordinal), "two facts in the same second share a dedup key");
        var offsetEarly = Webhook("document_state_changed", "2026-12-09T01:00:00.100000-04:00", "document.viewed");
        var offsetLater = Webhook("document_state_changed", "2026-12-09T01:00:00.900000-04:00", "document.viewed");
        check(offsetEarly.DedupKey == offsetLater.DedupKey && offsetEarly.DedupKey.Contains("2026-12-09T05:00:00Z", StringComparison.Ordinal), "an offset with a fraction shares the UTC second");
        var deleted = Webhook("document_deleted", "2026-12-09T05:00:00Z", "");
        var ready = Webhook("document_completed_pdf_ready", "2026-12-09T05:00:01Z", "document.completed");
        var unknown = Webhook("not_a_real_event", "2026-12-09T05:00:02Z", "document.draft");
        check(deleted.Deleted && deleted.Trigger == WebhookSubscriptionTriggerEnum.DocumentDeleted && !deleted.PdfReady, "a delete is classified");
        check(ready.PdfReady && !ready.Deleted && ready.Trigger == WebhookSubscriptionTriggerEnum.DocumentCompletedPdfReady, "pdf ready is not the completed status");
        check(unknown.Trigger == null && !unknown.Deleted && !unknown.PdfReady, "an unknown webhook event does not throw");
        check(!early.DedupKey.Contains("@", StringComparison.Ordinal), "a dedup key does not include an email");
        var piped = PandaDocWebhooks.ReadDocumentUpdates(Encoding.UTF8.GetBytes("[{\"event\":\"document_state_changed\",\"data\":{\"id\":\"a|b\",\"status\":\"document.draft\",\"date_modified\":\"2026-12-09T05:00:00Z\"}}]"))[0];
        check(piped.DedupKey.Contains("a_b", StringComparison.Ordinal) && !piped.DedupKey.Contains("a|b", StringComparison.Ordinal), "a pipe in a document id cannot add a key segment");
    }

    private static PandaDocWebhookUpdate Webhook(string name, string modified, string status)
    {
        var body = "[{\"event\":\"" + name + "\",\"data\":{\"id\":\"doc-1\",\"status\":\"" + status + "\",\"date_modified\":\"" + modified + "\",\"recipients\":[{\"email\":\"a@example.test\",\"has_completed\":false}]}}]";
        return PandaDocWebhooks.ReadDocumentUpdates(Encoding.UTF8.GetBytes(body))[0];
    }

    private static async Task ReadAndEnrich(Action<bool, string> check)
    {
        var router = new ReportRouter();
        var options = Quiet();
        using var client = Client(options, router, "API-Key report");
        var one = await client.ReadDocumentViewAsync("doc-a");
        check(one.Id == "doc-a" && one.Fields.Count == 1 && one.Fields[0].Value == "Acme" && router.Paths[0].EndsWith("/doc-a/details", StringComparison.Ordinal), "read document view loads details");

        var seen = new List<string>();
        await foreach (var view in client.EnrichDocumentsAsync(new[] { "doc-b", "doc-a" }))
        {
            seen.Add(view.Id ?? "");
        }

        check(seen.Count == 2 && seen[0] == "doc-b" && seen[1] == "doc-a", "enrich keeps the caller order");
        var before = router.Paths.Count;
        try
        {
            await foreach (var unused in client.EnrichDocumentsAsync(new[] { "doc-a", " " }))
            {
                _ = unused;
            }

            check(false, "a blank enrich id is rejected");
        }
        catch (ArgumentException)
        {
            check(router.Paths.Count == before, "a blank enrich id is rejected before HTTP");
        }

        options.MaxInFlight = 4;
        options.InteractiveReserve = 4;
        options.DocumentEnrichMaxInFlight = 4;
        var blocked = new ReportRouter();
        using var full = Client(options, blocked, "API-Key report-full");
        try
        {
            await foreach (var unused in full.EnrichDocumentsAsync(new[] { "doc-a" }))
            {
                _ = unused;
            }

            check(false, "enrich without a background slot is rejected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(blocked.Paths.Count == 0 && ex.Message.Contains("InteractiveReserve", StringComparison.Ordinal), "enrich without a background slot is rejected before HTTP");
        }

        var list = new ReportRouter();
        using var listing = Client(Quiet(), list, "API-Key report-list");
        await foreach (var item in listing.EnumerateDocumentsAsync(new ListDocumentsInput()))
        {
            _ = item.Id;
        }

        check(list.Paths.TrueForAll(path => !path.Contains("/details", StringComparison.Ordinal)), "a document walk does not load details");

        options.MaxInFlight = 4;
        options.InteractiveReserve = 0;
        options.DocumentEnrichMaxInFlight = 4;
        router.FailId = "doc-fail";
        try
        {
            await foreach (var unused in client.EnrichDocumentsAsync(new[] { "doc-fail", "doc-fail" }))
            {
                _ = unused;
            }

            check(false, "a failed enrich surfaces the document error");
        }
        catch (PandaDocApiException)
        {
            check(true, "a failed enrich surfaces the document error");
        }
        catch (Exception ex)
        {
            var detail = ex.GetType().Name + ": " + ex.Message.Replace('\r', ' ').Replace('\n', ' ');
            check(false, "a failed enrich surfaces the document error (" + (detail.Length > 160 ? detail.Substring(0, 160) : detail) + ")");
        }
    }

    private static async Task Signing(Action<bool, string> check)
    {
        var router = new ReportRouter();
        var options = Quiet();
        options.SigningLinkLifetime = TimeSpan.FromHours(2);
        using var client = Client(options, router, "API-Key sign");
        var link = await client.CreateSigningLinkAsync("doc-sign", "signer@example.test", null);
        check(link.Url.AbsoluteUri == "https://app.pandadoc.com/s/sess-1" && link.ExpiresAt == new DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero) && link.ToString() == "PandaDoc signing link" && !link.ToString().Contains("sess-1", StringComparison.Ordinal), "a signing link uses the option lifetime and hides the url");
        check(router.Bodies[0].Contains("7200", StringComparison.Ordinal) && router.Bodies[0].Contains("signer@example.test", StringComparison.Ordinal) && !router.Bodies[0].Contains("recipient_id", StringComparison.Ordinal), "a signing link sends one recipient and whole seconds");
        router.SessionId = "..";
        try
        {
            await client.CreateSigningLinkAsync("doc-sign", "signer@example.test", null);
            check(false, "a dot-segment session id is rejected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(!ex.Message.Contains("pandadoc.com", StringComparison.Ordinal), "a dot-segment session id is rejected");
        }

        router.SessionId = "sess-1";
        var calls = router.Paths.Count;
        try
        {
            await client.CreateSigningLinkAsync("doc-sign", "signer@example.test", "rec-1");
            check(false, "two recipient identities are rejected");
        }
        catch (ArgumentException)
        {
            check(router.Paths.Count == calls, "two recipient identities are rejected before HTTP");
        }

        try
        {
            await client.CreateSigningLinkAsync("doc-sign", " ", null);
            check(false, "a missing recipient is rejected");
        }
        catch (ArgumentException)
        {
            check(router.Paths.Count == calls, "a missing recipient is rejected before HTTP");
        }

        var workspaceRouter = new ReportRouter();
        var workspaceOptions = Quiet();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), workspaceOptions, workspaceRouter, null, null, new PandaDocMemoryTokenStore());
        registry.ConnectApiKey("ws-sign", "Sign", "key-sign");
        var workspace = registry.For("ws-sign");
        try
        {
            await workspace.CreateSigningLinkAsync(new PandaDocDocumentRef("ws-other", "doc-sign"), "signer@example.test", null);
            check(false, "a signing link checks the workspace");
        }
        catch (ArgumentException)
        {
            check(workspaceRouter.Paths.Count == 0, "a signing link for another workspace is rejected before HTTP");
        }
    }

    private static async Task Subscription(Action<bool, string> check)
    {
        var router = new ReportRouter();
        var secret = "super-secret-key";
        router.SubscriptionKey = secret;
        using var client = Client(Quiet(), router, "API-Key hook");
        var url = new Uri("https://hooks.example.com/pandadoc");
        var created = await client.EnsureWebhookSubscriptionAsync("Tracker", url);
        check(created.Created && !created.Updated && created.SharedKey == secret && !created.ToString().Contains(secret, StringComparison.Ordinal), "ensure creates a missing subscription and does not describe the key");
        check(router.Methods[0] == HttpMethod.Get && router.Methods[1] == HttpMethod.Post && router.Bodies[1].Contains("document_completed_pdf_ready", StringComparison.Ordinal) && router.Bodies[1].Contains("metadata", StringComparison.Ordinal) && router.Paths.TrueForAll(path => !path.Contains("shared-key", StringComparison.Ordinal)), "ensure uses the tracking triggers and does not rotate the key");

        router.HasSubscription = true;
        router.StoredUrl = url.AbsoluteUri;
        var same = await client.EnsureWebhookSubscriptionAsync("Tracker", url);
        check(!same.Created && !same.Updated && router.Methods[^1] == HttpMethod.Get, "an unchanged subscription is not patched");

        router.StoredUrl = url.AbsoluteUri + "/";
        var slash = await client.EnsureWebhookSubscriptionAsync("Tracker", url);
        check(!slash.Created && !slash.Updated && router.Methods[^1] == HttpMethod.Get, "a trailing slash is the same webhook url");

        router.StoredUrl = "https://HOOKS.example.com/pandadoc/?token=abc";
        var queried = await client.EnsureWebhookSubscriptionAsync("Tracker", new Uri("https://hooks.example.com/pandadoc?token=abc"));
        check(!queried.Updated && router.Methods[^1] == HttpMethod.Get, "webhook host case and a query do not force a patch");

        router.StoredUrl = url.AbsoluteUri;
        router.StatusOnly = true;
        var status = await client.EnsureWebhookSubscriptionAsync("Tracker", url);
        check(!status.Updated && router.Methods[^1] == HttpMethod.Get, "an active status without the flag is not patched");
        router.StatusOnly = false;

        var moved = await client.EnsureWebhookSubscriptionAsync("Tracker", new Uri("https://hooks.example.com/next"));
        check(!moved.Created && moved.Updated && router.Methods[^1] == HttpMethod.Patch && router.Paths[^1].Contains("/webhook-subscriptions/", StringComparison.Ordinal), "a new url patches the subscription");

        router.Duplicate = true;
        try
        {
            await client.EnsureWebhookSubscriptionAsync("Tracker", url);
            check(false, "two subscriptions with one name are rejected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(!ex.Message.Contains(secret, StringComparison.Ordinal) && router.Methods[^1] == HttpMethod.Get, "two subscriptions with one name are rejected without the key");
        }
    }

    private static void Options(Action<bool, string> check)
    {
        var options = new PandaDocClientOptions { SigningLinkLifetime = TimeSpan.FromDays(400) };
        try
        {
            options.Validate();
            check(false, "a signing lifetime past the ceiling is rejected");
        }
        catch (ArgumentOutOfRangeException)
        {
            check(true, "a signing lifetime past the ceiling is rejected");
        }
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

}

sealed class ReportRouter : HttpMessageHandler
{

    public List<string> Paths { get; } = new List<string>();

    public List<string> Bodies { get; } = new List<string>();

    public List<HttpMethod> Methods { get; } = new List<HttpMethod>();

    public bool HasSubscription { get; set; }

    public bool Duplicate { get; set; }

    public string StoredUrl { get; set; } = "https://hooks.example.com/pandadoc";

    public string SubscriptionKey { get; set; } = "super-secret-key";

    public string? FailId { get; set; }

    public string SessionId { get; set; } = "sess-1";

    public bool StatusOnly { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        Paths.Add(path);
        Methods.Add(request.Method);
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        if (path.EndsWith("/details", StringComparison.Ordinal))
        {
            var id = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
            if (FailId != null && string.Equals(id, FailId, StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.InternalServerError, "{}");
            }

            return Json(HttpStatusCode.OK, "{\"id\":\"" + id + "\",\"status\":\"document.draft\",\"fields\":[{\"name\":\"Company\",\"type\":\"text\",\"value\":\"Acme\"}]}");
        }

        if (path.EndsWith("/session", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.Created, "{\"id\":\"" + SessionId + "\",\"expires_at\":\"2026-12-09T18:00:00Z\"}");
        }

        if (path.EndsWith("/webhook-subscriptions", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
        {
            if (!HasSubscription)
            {
                return Json(HttpStatusCode.OK, "{\"items\":[]}");
            }

            var second = Duplicate ? ",{\"uuid\":\"22222222-2222-2222-2222-222222222222\",\"name\":\"Tracker\",\"url\":\"" + StoredUrl + "\",\"active\":true,\"shared_key\":\"" + SubscriptionKey + "\"}" : "";
            return Json(HttpStatusCode.OK, "{\"items\":[" + Item("11111111-1111-1111-1111-111111111111", StoredUrl) + second + "]}");
        }

        if (path.EndsWith("/webhook-subscriptions", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
        {
            HasSubscription = true;
            return Json(HttpStatusCode.Created, Item("11111111-1111-1111-1111-111111111111", StoredUrl));
        }

        if (request.Method == HttpMethod.Patch && path.Contains("/webhook-subscriptions/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, Item("11111111-1111-1111-1111-111111111111", "https://hooks.example.com/next"));
        }

        if (path.EndsWith("/documents", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, "{\"results\":[{\"id\":\"listed\"}]}");
        }

        return Json(HttpStatusCode.OK, "{}");
    }

    private string Item(string id, string url)
    {
        var active = StatusOnly ? "\"status\":\"ACTIVE\"" : "\"active\":true";
        return "{\"uuid\":\"" + id + "\",\"name\":\"Tracker\",\"url\":\"" + url + "\"," + active + ",\"shared_key\":\"" + SubscriptionKey + "\",\"triggers\":[\"document_state_changed\",\"document_updated\",\"document_deleted\",\"document_creation_failed\",\"document_completed_pdf_ready\",\"recipient_completed\",\"recipient_viewed\"],\"payload\":[\"metadata\",\"fields\",\"pricing\"]}";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

}
