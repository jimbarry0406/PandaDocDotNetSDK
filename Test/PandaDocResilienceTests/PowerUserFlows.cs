using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;

namespace PandaDocDotNetSDK;

static class PowerUserFlows
{

    public static async Task Run(Action<bool, string> check)
    {
        Decisions(check);
        Views(check);
        Drafts(check);
        await Changes(check);
        await Correlation(check);
        await Lanes(check);
        await WorkspaceCap(check);
        await UploadOnce(check);
    }

    private static void Decisions(Action<bool, string> check)
    {
        var now = DateTimeOffset.Parse("2026-06-01T00:00:00Z");
        var revert = PandaDocDocumentProgress.Decide("document.sent", now, "document.draft", now.AddMinutes(5));
        check(revert.Apply && revert.Move == PandaDocStatusMove.Regressed, "a newer draft replaces sent");

        var stale = PandaDocDocumentProgress.Decide("document.completed", now, "document.viewed", now.AddMinutes(-5));
        check(!stale.Apply && stale.Move == PandaDocStatusMove.Regressed, "an older viewed does not replace completed");

        var tied = PandaDocDocumentProgress.Decide("document.completed", now, "document.viewed", now);
        check(!tied.Apply, "an equal modified time keeps the later status");

        var stop = PandaDocDocumentProgress.Decide("document.sent", null, "document.voided", null);
        check(stop.Apply && stop.Move == PandaDocStatusMove.Stopped, "a void replaces sent when no time is present");

        var side = PandaDocDocumentProgress.Decide("document.sent", null, "document.external_review", null);
        check(!side.Apply && side.Move == PandaDocStatusMove.Side, "external review does not replace sent without a newer time");

        var sideNow = PandaDocDocumentProgress.Decide("document.sent", now, "document.scheduled", now.AddMinutes(1));
        check(sideNow.Apply && sideNow.Move == PandaDocStatusMove.Side, "a newer side status is stored");

        var same = PandaDocDocumentProgress.Decide("document.sent", now, "document.sent", now.AddMinutes(1));
        check(same.Apply && same.Move == PandaDocStatusMove.Unchanged, "the same status with a newer time refreshes the row");

        var empty = PandaDocDocumentProgress.Decide("document.sent", now, " ", null);
        check(!empty.Apply && empty.Status == null, "an empty status does not replace a stored one");

        var blankStored = PandaDocDocumentProgress.Decide("  ", null, " document.sent ", null);
        check(blankStored.Apply && blankStored.Status == "document.sent" && blankStored.Move == PandaDocStatusMove.Advanced, "a blank stored status is empty and a padded status is trimmed");

        var sideBlank = PandaDocDocumentProgress.Decide(" ", null, "document.scheduled", null);
        check(sideBlank.Apply && sideBlank.Move == PandaDocStatusMove.Side, "a side status fills a blank stored status");

        var unknown = PandaDocDocumentProgress.Decide("document.sent", null, "document.future", null);
        check(!unknown.Apply && unknown.Move == PandaDocStatusMove.Unknown, "an unrecognized status does not replace a known one");

        var unknownNow = PandaDocDocumentProgress.Decide("document.sent", now, "document.future", now.AddMinutes(1));
        check(unknownNow.Apply, "a newer unrecognized status is stored");

        var forward = PandaDocDocumentProgress.Decide(null, null, "document.completed", null);
        check(forward.Apply && forward.Move == PandaDocStatusMove.Advanced && PandaDocDocumentProgress.Reached("document.completed", DocumentStatusEnum.DocumentDraft), "the first status is stored and completed has reached draft");
    }

    private static void Views(Action<bool, string> check)
    {
        var details = new DocumentDetailsResponse
        {
            Id = "doc-1",
            Name = "Order",
            Status = DocumentStatusEnum.DocumentCompleted,
            DateCreated = "2026-06-01T00:00:00Z",
            DateModified = "not-a-date",
            DateCompleted = "2026-06-02",
            Template = new Template { Id = "tmpl-1", Name = "Order template" },
            GrandTotal = new GrandTotal { Amount = "42.00", Currency = "USD" },
            Metadata = new Dictionary<string, object>
            {
                ["customer"] = "acme",
                ["count"] = 2,
                ["nested"] = new Dictionary<string, object> { ["secret"] = "nope" }
            },
            Tags = new List<string> { "priority", "" },
            Recipients = new List<DocumentDetailsActor>
            {
                new DocumentDetailsActor
                {
                    Email = "a@example.test",
                    HasCompleted = true,
                    Roles = new List<string> { "Signer" },
                    DateCurrentRevisionSigned = "2026-06-02T03:04:05Z"
                },
                new DocumentDetailsActor
                {
                    SigningOrder = 2,
                    Roles = new List<string> { "Group" },
                    Members = new List<DocumentDetailsRecipientGroupMember>
                    {
                        new DocumentDetailsRecipientGroupMember { Email = "b@example.test", DateCurrentRevisionSigned = "2026-06-02T04:00:00Z" },
                        new DocumentDetailsRecipientGroupMember { Email = "c@example.test" }
                    }
                }
            }
        };
        var view = PandaDocDocumentView.From(details);
        check(view.Status == "document.completed" && view.StatusValue == DocumentStatusEnum.DocumentCompleted, "details status is the wire value and the enum");
        check(view.ModifiedAt == null && view.CompletedAt == new DateTimeOffset(2026, 6, 2, 0, 0, 0, TimeSpan.Zero), "a bad timestamp is empty and a date is UTC midnight");
        check(view.TemplateId == "tmpl-1" && view.GrandTotal == "42.00" && view.Currency == "USD", "details expose the template and the total");
        check(view.Metadata.Count == 2 && view.Metadata["customer"] == "acme" && view.Metadata["count"] == "2" && !view.Metadata.ContainsKey("nested"), "metadata keeps scalars only");
        check(view.Tags.Count == 1 && view.Recipients.Count == 3 && view.Recipients[0].HasCompleted && view.Recipients[1].HasCompleted && !view.Recipients[2].HasCompleted && view.Recipients[1].SigningOrder == 2, "a group member is a recipient and an unsigned member stays open");

        var list = PandaDocDocumentView.From(new DocumentListItem { Id = "doc-1", Status = "document.sent", DateCreated = "2026-06-01T00:00:00.000000Z" });
        check(list.Recipients.Count == 0 && list.Metadata.Count == 0 && list.CreatedAt != null, "a list row does not invent recipients or metadata");

        var zoned = PandaDocDocumentView.From(new DocumentListItem { Id = "doc-z", DateCreated = "2026-06-01T03:04:05" });
        var offset = PandaDocDocumentView.From(new DocumentListItem { Id = "doc-o", DateCreated = "2026-06-01T03:04:05-04:00" });
        var micros = PandaDocDocumentView.From(new DocumentListItem { Id = "doc-m", DateCreated = "2026-06-01T03:04:05.123456" });
        check(zoned.CreatedAt == new DateTimeOffset(2026, 6, 1, 3, 4, 5, TimeSpan.Zero), "a timestamp without a zone is UTC");
        check(offset.CreatedAt == new DateTimeOffset(2026, 6, 1, 3, 4, 5, TimeSpan.FromHours(-4)), "a timestamp with an offset keeps that instant");
        check(micros.CreatedAt == new DateTimeOffset(2026, 6, 1, 3, 4, 5, TimeSpan.Zero).AddTicks(1234560), "microseconds without a zone stay on the UTC instant");

        var marker = "webhook-secret@example.test";
        var body = Encoding.UTF8.GetBytes("[{" +
            "\"event\":\"document_state_changed\"," +
            "\"data\":{" +
            "\"id\":\"doc-9\"," +
            "\"status\":\"document.viewed\"," +
            "\"metadata\":{\"customer\":\"acme\",\"nested\":{\"x\":1}}," +
            "\"grand_total\":{\"amount\":\"10\",\"currency\":\"USD\"}," +
            "\"recipients\":[{\"email\":\"" + marker + "\",\"has_completed\":false,\"roles\":[\"Signer\"]}]" +
            "}}]");
        var updates = PandaDocWebhooks.ReadDocumentUpdates(body);
        check(updates.Count == 1 && updates[0].Event == "document_state_changed" && updates[0].Document.Id == "doc-9" && updates[0].Document.GrandTotal == "10" && updates[0].Document.Metadata.Count == 1 && updates[0].Document.Recipients.Count == 1 && updates[0].Document.Recipients[0].Email == marker, "a webhook update carries the tracking fields");
        try
        {
            PandaDocWebhooks.ReadDocumentUpdates(Encoding.UTF8.GetBytes("{\"event\":\"" + marker + "\"}"));
            check(false, "a webhook object is rejected");
        }
        catch (FormatException ex)
        {
            check(!ex.Message.Contains(marker, StringComparison.Ordinal), "a rejected webhook update omits the body");
        }
    }

    private static void Drafts(Action<bool, string> check)
    {
        var draft = new PandaDocDocumentDraft
        {
            Name = "Order",
            TemplateId = "tmpl-1"
        };
        draft.Recipients.Add(new PandaDocRecipientDraft { Email = "a@example.test", Role = "Signer" });
        draft.Tokens.Add(new PandaDocTokenDraft("Company", "Acme"));
        draft.Metadata["customer"] = "acme";
        var built = draft.BuildTemplate();
        var recipient = built.Body.Recipients?.FirstOrDefault();
        var token = built.Body.Tokens?.FirstOrDefault();
        check(built.Body.TemplateUuid == "tmpl-1" && built.Body.Url == null && recipient?.Email == "a@example.test" && token?.Name == "Company" && token.Value == "Acme" && built.Body.Metadata != null && built.Body.Metadata["customer"] as string == "acme", "a template draft sets the template, recipient, token, and metadata");

        draft.Url = "https://files.example.test/order.pdf";
        try
        {
            draft.BuildTemplate();
            check(false, "a template and a URL together are rejected");
        }
        catch (ArgumentException)
        {
            check(true, "a template and a URL together are rejected");
        }

        draft.Url = null;
        draft.Editable = true;
        try
        {
            draft.BuildMarkdown(new MemoryStream(Encoding.UTF8.GetBytes("# Order")), "order.md");
            check(false, "markdown rejects editable");
        }
        catch (ArgumentException)
        {
            check(true, "markdown rejects editable");
        }
    }

    private static async Task Changes(Action<bool, string> check)
    {
        var router = new QueryRouter();
        router.Pages.Enqueue("{\"results\":[{\"id\":\"a\"},{\"id\":\"a\"},{\"id\":\"b\"}]}");
        router.Pages.Enqueue("{\"results\":[{\"id\":\"c\"}]}");
        var options = Quiet();
        options.DocumentListPageSize = 3;
        options.DocumentListMaxPages = 5;
        options.SyncOverlap = TimeSpan.FromMinutes(2);
        using var client = Client(options, router, "API-Key changes-a");
        var since = new DateTimeOffset(2026, 6, 1, 0, 2, 0, TimeSpan.Zero);
        var seen = new List<string>();
        await foreach (var item in client.EnumerateDocumentChangesAsync(since))
        {
            seen.Add(item.Id ?? "");
        }

        var query = router.Queries.Count == 0 ? "" : router.Queries[0];
        check(seen.Count == 3 && seen[0] == "a" && seen[1] == "b" && seen[2] == "c", "a change walk returns each document once");
        check(query.Contains("modified_from=2026-06-01T00%3A00%3A00Z", StringComparison.Ordinal) || query.Contains("modified_from=2026-06-01T00:00:00Z", StringComparison.Ordinal), "the overlap is applied to the query");

        var limited = new QueryRouter();
        limited.Pages.Enqueue("{\"results\":[{\"id\":\"p1\"}]}");
        var limitOptions = Quiet();
        limitOptions.DocumentListPageSize = 1;
        limitOptions.DocumentListMaxPages = 1;
        using var limitedClient = Client(limitOptions, limited, "API-Key changes-b");
        Exception? error = null;
        try
        {
            await foreach (var item in limitedClient.EnumerateDocumentChangesAsync(since, 4))
            {
                _ = item.Id;
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var pageLimit = error as PandaDocPageLimitException;
        check(pageLimit != null && pageLimit.ResumePage == 5 && pageLimit.ModifiedSince == since && pageLimit.Message.StartsWith("PandaDoc", StringComparison.Ordinal), "a full page run resumes at the next page with the caller's cursor");
        check(pageLimit != null && PandaDocOutcome.Describe(pageLimit).Kind == PandaDocOutcomeKind.Incomplete && PandaDocOutcome.Describe(pageLimit).Sent == false, "a page limit is incomplete, not a rejected document");

        var overflow = new QueryRouter();
        using var overflowClient = Client(Quiet(), overflow, "API-Key changes-overflow");
        Exception? overflowError = null;
        try
        {
            await foreach (var item in overflowClient.EnumerateDocumentChangesAsync(since, int.MaxValue))
            {
                _ = item.Id;
            }
        }
        catch (Exception ex)
        {
            overflowError = ex;
        }

        check(overflowError is ArgumentOutOfRangeException && overflow.Calls == 0, "a start page that cannot finish is rejected before HTTP");
    }

    private static async Task Correlation(Action<bool, string> check)
    {
        var sawCorrelation = false;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PandaDocMetrics.MeterName && instrument.Name == "pandadoc.calls")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "correlation")
                {
                    sawCorrelation = true;
                }
            }
        });
        listener.Start();
        PandaDocCallNotice? notice = null;
        var options = Quiet();
        options.OnCall = seen => notice = seen;
        using var client = Client(options, new QueryRouter(), "API-Key correlation");
        var longId = new string('a', 200);
        using (PandaDocCorrelation.Begin("req-\r\n1"))
        {
            await client.ListDocumentsByMetadataAsync(new ListDocumentsInput(), new Dictionary<string, string> { ["customer"] = "acme" });
        }

        check(notice != null && notice.CorrelationId == "req-1", "a correlation id is trimmed onto the call notice");
        using (PandaDocCorrelation.Begin(longId))
        {
            await client.ListDocumentsByMetadataAsync(new ListDocumentsInput(), new Dictionary<string, string> { ["customer"] = "acme" });
        }

        check(notice != null && notice.CorrelationId != null && notice.CorrelationId.Length == PandaDocCorrelation.MaxLength && notice.CorrelationId == longId[..PandaDocCorrelation.MaxLength], "a correlation id stops at 128 characters");
        await client.ListDocumentsByMetadataAsync(new ListDocumentsInput(), new Dictionary<string, string> { ["customer"] = "acme" });
        listener.RecordObservableInstruments();
        check(notice != null && notice.CorrelationId == null && !sawCorrelation, "the correlation scope restores and stays off the meter");
    }

    private static async Task Lanes(Action<bool, string> check)
    {
        var router = new GateHold();
        var options = Quiet();
        options.MaxInFlight = 2;
        options.MaxQueuedRequests = 0;
        options.InteractiveReserve = 1;
        options.MaxQueueWait = TimeSpan.FromSeconds(1);
        using var client = Client(options, router, "API-Key lane-room");
        Task<HttpResponseMessage> background;
        using (PandaDocLane.Background())
        {
            background = client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        }

        if (!await WaitForAsync(() => router.Calls >= 1))
        {
            check(false, "background work enters while a slot is free");
            router.Release.TrySetResult();
            return;
        }

        var interactive = client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        if (!await WaitForAsync(() => router.Calls >= 2))
        {
            check(false, "interactive work still enters while background holds its room");
            router.Release.TrySetResult();
            return;
        }

        var seen = router.Calls;
        var watch = Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            using (PandaDocLane.Background())
            {
                using var blocked = await client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        router.Release.TrySetResult();
        using var doneBackground = await background;
        using var doneInteractive = await interactive;
        check(error is PandaDocBusyException && router.Calls == seen && watch.Elapsed < TimeSpan.FromMilliseconds(500), "background work fails immediately once its room is full");
    }

    private static async Task WorkspaceCap(Action<bool, string> check)
    {
        var router = new GateHold();
        var options = Quiet();
        options.MaxInFlight = 4;
        options.MaxQueuedRequests = 0;
        options.WorkspaceMaxInFlight = 1;
        options.MaxQueueWait = TimeSpan.FromSeconds(1);
        PandaDocCallNotice? busyNotice = null;
        options.OnCall = seen =>
        {
            if (seen.Kind == PandaDocOutcomeKind.Busy)
            {
                busyNotice = seen;
            }
        };
        using var org = PandaDocClient.ForSandbox("org-cap-" + Guid.NewGuid().ToString("N"));
        using var registry = new PandaDocWorkspaces(org, options, router, null, null, new PandaDocMemoryTokenStore());
        registry.ConnectApiKey("cap-a", "A", "key-cap-a-" + Guid.NewGuid().ToString("N"));
        registry.ConnectApiKey("cap-b", "B", "key-cap-b-" + Guid.NewGuid().ToString("N"));
        var first = registry.For("cap-a").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        if (!await WaitForAsync(() => router.Calls >= 1))
        {
            check(false, "the first workspace call enters");
            router.Release.TrySetResult();
            return;
        }

        var seen = router.Calls;
        var watch = Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            using (PandaDocCorrelation.Begin("cap-req"))
            {
                using var blocked = await registry.For("cap-a").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var other = registry.For("cap-b").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var otherEntered = await WaitForAsync(() => router.Calls >= seen + 1);
        router.Release.TrySetResult();
        using var done = await first;
        using var doneOther = await other;
        check(error is PandaDocBusyException && watch.Elapsed < TimeSpan.FromMilliseconds(500) && otherEntered, "one workspace stops at its cap and another workspace still sends");
        check(busyNotice != null && busyNotice.WorkspaceId == "cap-a" && busyNotice.Sent == false && busyNotice.Attempts == 0 && busyNotice.Kind == PandaDocOutcomeKind.Busy && busyNotice.Bucket == "sandbox" && busyNotice.CorrelationId == "cap-req", "a workspace cap refusal is a call notice");
    }

    private static async Task UploadOnce(Action<bool, string> check)
    {
        IPandaDocDocumentFlow flow;
        var router = new UploadRouter { BlockPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var client = Client(Quiet(), router, "API-Key upload-once"))
        {
            flow = client;
            var metadata = new Dictionary<string, object> { ["customer"] = "acme" };
            var stream = new MemoryStream(Encoding.UTF8.GetBytes("FILEMARKER"));
            stream.Position = stream.Length;
            var input = new CreateDocumentFromUploadInput
            {
                File = new FileParameter(stream, "order.pdf", "application/pdf"),
                Data = new DocumentCreateByPdfRequest { Name = "Order", Metadata = metadata }
            };
            var first = flow.CreateDocumentFromUploadOnceAsync(input, "token-upload-1");
            if (!await WaitForAsync(() => router.Posts >= 1))
            {
                check(false, "the upload is sent");
                router.BlockPost.TrySetResult();
                return;
            }

            var second = client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Other" } }, "token-upload-1");
            router.BlockPost.TrySetResult();
            var uploaded = await first;
            var joined = await second;
            check(uploaded.Id == "doc-up" && joined.Id == "doc-up" && router.Posts == 1 && router.Queries.Count > 0 && router.Queries[0].Contains("metadata_sdk_request_id=token-upload-1", StringComparison.Ordinal), "a template create joins an upload that used the same token");
            check(metadata.Count == 1 && metadata["customer"] as string == "acme" && !metadata.ContainsKey("sdk_request_id"), "the caller's metadata dictionary is unchanged");
            check(router.Body.Contains("FILEMARKER", StringComparison.Ordinal), "a seekable stream is rewound before the upload");
            var retried = await flow.CreateDocumentFromUploadOnceAsync(input, "token-upload-3");
            stream.Position = 0;
            var marker = new byte["FILEMARKER".Length];
            var read = stream.Read(marker, 0, marker.Length);
            check(retried.Id == "doc-up" && router.Posts == 2 && router.Body.Contains("FILEMARKER", StringComparison.Ordinal) && read == marker.Length && Encoding.UTF8.GetString(marker) == "FILEMARKER", "the same stream stays open and can be uploaded again");
        }

        var shared = new MemoryStream(Encoding.UTF8.GetBytes("FILEMARKER"));
        var overlap = new OverlapStream(shared);
        var overlapRouter = new UploadRouter();
        using (var overlapClient = Client(Quiet(), overlapRouter, "API-Key upload-overlap"))
        {
            var left = overlapClient.CreateDocumentFromUploadOnceAsync(new CreateDocumentFromUploadInput
            {
                File = new FileParameter(overlap, "reports/order.pdf", "application/pdf"),
                Data = new DocumentCreateByPdfRequest { Name = "Order" }
            }, "token-overlap-a");
            var right = overlapClient.CreateDocumentFromUploadOnceAsync(new CreateDocumentFromUploadInput
            {
                File = new FileParameter(overlap, "order.pdf", "application/pdf"),
                Data = new DocumentCreateByPdfRequest { Name = "Order" }
            }, "token-overlap-b");
            var both = await Task.WhenAll(left, right);
            var disposition = string.Join("\n", overlapRouter.Bodies);
            check(both[0].Id == "doc-up" && both[1].Id == "doc-up" && overlap.MaxOverlap == 1 && overlapRouter.Posts == 2, "one stream is read by one upload at a time");
            check(disposition.Contains("filename=\"order.pdf\"", StringComparison.Ordinal) || disposition.Contains("filename=order.pdf", StringComparison.Ordinal), "the upload sends the file name, not the directory");
            check(!disposition.Contains("reports/", StringComparison.Ordinal), "a directory is not part of the uploaded file name");
        }

        var rejectedName = new UploadRouter();
        using var namedClient = Client(Quiet(), rejectedName, "API-Key upload-name");
        try
        {
            await namedClient.CreateDocumentFromUploadOnceAsync(new CreateDocumentFromUploadInput
            {
                File = new FileParameter(new MemoryStream(Encoding.UTF8.GetBytes("FILEMARKER")), "order.pdf\r\nX-Evil: 1", "application/pdf"),
                Data = new DocumentCreateByPdfRequest { Name = "Order" }
            }, "token-upload-4");
            check(false, "a file name with a line break is rejected");
        }
        catch (ArgumentException)
        {
            check(rejectedName.Posts == 0 && rejectedName.Lists == 0, "a file name with a line break is rejected before HTTP");
        }

        var closed = new UploadRouter();
        using var closedClient = Client(Quiet(), closed, "API-Key upload-seek");
        try
        {
            await closedClient.CreateDocumentFromUploadOnceAsync(new CreateDocumentFromUploadInput
            {
                File = new FileParameter(new ClosedStream(), "order.pdf"),
                Data = new DocumentCreateByPdfRequest { Name = "Order" }
            }, "token-upload-2");
            check(false, "a non-seekable stream is rejected");
        }
        catch (ArgumentException)
        {
            check(closed.Posts == 0 && closed.Lists == 0, "a non-seekable stream is rejected before HTTP");
        }
    }

    private static async Task<bool> WaitForAsync(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        return ready();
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

sealed class GateHold : HttpMessageHandler
{

    public int Calls;

    public TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        await Release.Task.WaitAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"results\":[]}", Encoding.UTF8, "application/json")
        };
    }

}

sealed class UploadRouter : HttpMessageHandler
{

    public int Posts;

    public int Lists;

    public string Body { get; private set; } = "";

    public List<string> Bodies { get; } = new List<string>();

    public List<string> Queries { get; } = new List<string>();

    public TaskCompletionSource? BlockPost { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (request.Method == HttpMethod.Get)
        {
            Interlocked.Increment(ref Lists);
            Queries.Add(request.RequestUri?.Query ?? "");
            return Json("{\"results\":[]}");
        }

        Interlocked.Increment(ref Posts);
        if (request.Content != null)
        {
            Body = await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(Body);
        }

        if (BlockPost != null)
        {
            await BlockPost.Task.WaitAsync(cancellationToken);
        }

        return Json("{\"id\":\"doc-up\",\"name\":\"Order\",\"status\":\"document.uploaded\"}");
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

}

sealed class ClosedStream : Stream
{

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => 0;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

}

sealed class OverlapStream : Stream
{

    private readonly Stream _inner;

    private int _active;

    public int MaxOverlap;

    public OverlapStream(Stream inner)
    {
        _inner = inner;
    }

    public override bool CanRead => _inner.CanRead;

    public override bool CanSeek => _inner.CanSeek;

    public override bool CanWrite => _inner.CanWrite;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override void Flush()
    {
        _inner.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        Enter();
        try
        {
            Thread.Sleep(50);
            return _inner.Read(buffer, offset, count);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public override int Read(Span<byte> buffer)
    {
        Enter();
        try
        {
            Thread.Sleep(50);
            return _inner.Read(buffer);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            await Task.Delay(50, cancellationToken);
            return await _inner.ReadAsync(buffer, offset, count, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            await Task.Delay(50, cancellationToken);
            return await _inner.ReadAsync(buffer, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        return _inner.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        _inner.SetLength(value);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
    }

    private void Enter()
    {
        Note(Interlocked.Increment(ref _active));
    }

    private void Note(int now)
    {
        int seen;
        do
        {
            seen = MaxOverlap;
            if (now <= seen)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref MaxOverlap, now, seen) != seen);
    }

}
