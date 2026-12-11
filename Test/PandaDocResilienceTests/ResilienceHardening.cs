using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace PandaDocDotNetSDK;

static class ResilienceHardening
{

    public static async Task Run(Action<bool, string> check)
    {
        await CancelAfterSend(check);
        await OverallCeiling(check);
        ProbeLease(check);
        await LocalTimeoutIsNotOutage(check);
        await LongRetryAfter(check);
        await BucketPause(check);
        await DyingFlight(check);
        await CreateBuckets(check);
        await BodyBuffering(check);
        await OversizedResponse(check);
        await ConnectFailures(check);
        await NamedSettings(check);
        WhitespaceRule(check);
        await Telemetry(check);
        await Eviction(check);
        await ServerErrorOnWrite(check);
        await BrokenBody(check);
        await SentThenLocalFailure(check);
        await CommittedFlight(check);
        await AnonymousOnce(check);
        LeftOpenEviction(check);
        HoldLease(check);
        PeekProbe(check);
        MetricOperation(check);
        IdleEvictionSetting(check);
        await TenantKeys(check);
        await LeaveBeforeSend(check);
        await RememberedCreate(check);
        HeldReplayTypes(check);
        await UnreadableSuccess(check);
        await ReservedByEarlierCall(check);
        LegacyKeyMatchesHeader(check);
        await RememberedCopies(check);
        await CancelRacesCompletion(check);
        SweepOnAcquire(check);
        await RefusedThenDiscardTimeout(check);
        await LookupFailureNotesGet(check);
        LimitsResetAfterDispose(check);
        await TransportNotesMethod(check);
        await CallerCancelIsNotOutage(check);
        await PassFive(check);
        FoundKeepsReservation(check);
        await ConnectTimeoutIsUnsent(check);
        await SocketSlotSurvivesSwap(check);
        await BlankLookupIsNotEmpty(check);
        await HungCallerCancelIsOutage(check);
        await StalledBodyReopensProbe(check);
        await FullHoldRetryAfter(check);
        await HangClockStartsAfterBody(check);
        await LongTransferCancelIsNotHang(check);
        await RememberedSuccessOutlivesNewCreates(check);
        ReservationMeansRoomSoon(check);
        await FoundSuccessTakesNoRoom(check);
        RememberRateSumsBuckets(check);
        await RoomInNamesFullLimit(check);
        await RememberCapacityDoesNotFlip(check);
        BodySentContentIsNotDuplex(check);
        await ReusedInputSendsItsOwnBody(check);
        await ChangedUploadNeverStrandsToken(check);
        await ForeignPinIsIgnored(check);
    }

    // Review 12 finding 1: a once-call copies its input at entry, so a caller reusing one input object does not change what an earlier flight sends.
    private static async Task ReusedInputSendsItsOwnBody(Action<bool, string> check)
    {
        var options = Quiet();
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bodies = new List<string>();
        var router = new Router();
        router.Route = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
                lock (bodies)
                {
                    bodies.Add(text);
                }

                return request.RequestUri!.AbsolutePath.EndsWith("/send", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, "{\"id\":\"doc-reuse\",\"status\":\"document.sent\"}")
                    : Json(HttpStatusCode.Created, "{\"id\":\"doc-reuse\"}");
            }

            await lookup.Task.WaitAsync(token);
            return request.RequestUri!.AbsolutePath.EndsWith("/documents", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, "{\"results\":[]}")
                : Json(HttpStatusCode.OK, "{\"id\":\"doc-reuse\",\"status\":\"document.draft\"}");
        };
        using var http = Http(options, router, "API-Key reuse-input");
        using var client = new PandaDocClient(http, options);
        var input = new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "first-body" } };
        var create = client.CreateDocumentOnceAsync(input, "token-reuse-input-1");
        input.Body = new DocumentCreateRequest { Name = "second-body" };
        var send = new SendDocumentInput { DocumentId = "doc-reuse", Body = new DocumentSendRequest { Subject = "first-subject" } };
        var sent = client.SendDocumentOnceAsync(send);
        send.Body.Subject = "second-subject";
        lookup.TrySetResult();
        await create.WaitAsync(TimeSpan.FromSeconds(5));
        await sent.WaitAsync(TimeSpan.FromSeconds(5));
        check(bodies.Count == 2
            && bodies.Exists(b => b.Contains("first-body", StringComparison.Ordinal)) && !bodies.Exists(b => b.Contains("second-body", StringComparison.Ordinal))
            && bodies.Exists(b => b.Contains("first-subject", StringComparison.Ordinal)) && !bodies.Exists(b => b.Contains("second-subject", StringComparison.Ordinal)),
            "a once-create and once-send send the input as it was at the call, not as the caller changed it during the lookup");
    }

    // Review 12 finding 2: nothing between the reservation and the send can throw past the release, so an upload never leaves its token reserved.
    private static async Task ChangedUploadNeverStrandsToken(Action<bool, string> check)
    {
        var options = Quiet();
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new Router();
        router.Route = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                lock (router)
                {
                    router.Posts++;
                }

                return Json(HttpStatusCode.Created, "{\"id\":\"doc-upload-strand\"}");
            }

            await lookup.Task.WaitAsync(token);
            return Json(HttpStatusCode.OK, "{\"results\":[]}");
        };
        using var http = Http(options, router, "API-Key upload-strand");
        using var client = new PandaDocClient(http, options);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("%PDF-1.4"));
        var input = new CreateDocumentFromUploadInput
        {
            File = new FileParameter(stream, "strand.pdf", "application/pdf"),
            Data = new DocumentCreateByPdfRequest { Name = "Strand" }
        };
        var first = client.CreateDocumentFromUploadOnceAsync(input, "token-upload-strand");
        input.File = null!;
        lookup.TrySetResult();
        Exception? firstError = null;
        try
        {
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            firstError = ex;
        }

        input.File = new FileParameter(stream, "strand.pdf", "application/pdf");
        Exception? againError = null;
        DocumentCreateResponse? again = null;
        try
        {
            again = await client.CreateDocumentFromUploadOnceAsync(input, "token-upload-strand").WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            againError = ex;
        }

        check(firstError == null && againError == null && again?.Id == "doc-upload-strand" && router.Posts == 1,
            "an upload whose input changes during the lookup is not stranded in progress; a repeat with its token gets the document");
    }

    // Review 12 finding 3: a client never adopts another client's pinned Authorization, so its once-write goes to its own workspace under its own key.
    private static async Task ForeignPinIsIgnored(Action<bool, string> check)
    {
        var options = Quiet();
        var posted = new List<string>();
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                lock (posted)
                {
                    posted.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
                }

                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-foreign-pin\"}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };
        using var own = OwnedClient("pin-b-secret", "ws:pin-b", "pin-owner-b", options, router);
        using (PandaDocAuthorization.Enter("API-Key pin-a-secret"))
        {
            await own.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Pin" } }, "token-foreign-pin");
        }

        check(posted.Count == 1 && posted[0] == "API-Key pin-b-secret", "a once-create inside another client's pinned flow sends this client's own credential");
    }

    // Review 8 finding 1: a success found by lookup is a droppable shortcut; reprocessing old tokens never makes a new create busy.
    private static async Task FoundSuccessTakesNoRoom(Action<bool, string> check)
    {
        var map = PandaDocHoldMap.For("test-found-no-room", "credential-found-no-room");
        map.UseLimits(2, TimeSpan.FromMinutes(1));
        // The lookup path's call: RememberFound, or on the old code the plain Remember it used.
        var store = (typeof(PandaDocHoldMap).GetMethod("RememberFound") ?? typeof(PandaDocHoldMap).GetMethod("Remember"))!.MakeGenericMethod(typeof(DocumentCreateResponse));
        for (var i = 0; i < 10; i++)
        {
            store.Invoke(map, new object[] { "token-old-" + i, new DocumentCreateResponse { Id = "doc-old-" + i } });
        }

        var reserved = map.TryReserve("token-new-a", out _);
        map.Remember("token-new-a", new DocumentCreateResponse { Id = "doc-new-a" });
        // The oldest found success was dropped, so its token reserves afresh (and its lookup would find it again).
        var oldest = map.TryReserve("token-old-0", out _);
        map.Release("token-old-0");
        var second = map.TryReserve("token-new-b", out _);
        map.Remember("token-new-b", new DocumentCreateResponse { Id = "doc-new-b" });
        var newest = map.TryReserve<DocumentCreateResponse>("token-old-9", out _, out var recalledNewest);
        var ownKept = map.TryReserve<DocumentCreateResponse>("token-new-a", out _, out var recalledOwn);
        check(reserved == PandaDocHoldReserve.Reserved && second == PandaDocHoldReserve.Reserved
            && newest == PandaDocHoldReserve.Remembered && recalledNewest?.Id == "doc-old-9"
            && oldest == PandaDocHoldReserve.Reserved
            && ownKept == PandaDocHoldReserve.Remembered && recalledOwn?.Id == "doc-new-a",
            "successes found by lookup take no create room and the oldest is dropped first; own remembered creates are kept");

        var options = Quiet();
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-found-new\"}"));
            }

            router.Lists++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[{\"id\":\"doc-found-old\",\"name\":\"Old\"}]}"));
        };
        const string auth = "API-Key found-no-room";
        using var http = Http(options, router, auth);
        using var client = new PandaDocClient(http, options);
        var found = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Old" } }, "token-found-old");
        var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
        var entries = (System.Collections.IDictionary)typeof(PandaDocHoldMap).GetField("_entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(holds)!;
        var entry = entries["token-found-old"];
        var droppable = entry?.GetType().GetProperty("Found")?.GetValue(entry) as bool?;
        check(found.Id == "doc-found-old" && router.Posts == 0 && droppable == true,
            "a create the lookup finds is remembered as a droppable found success, not as this process's own create");
    }

    // Review 8 finding 2: template and PDF creates pace in separate buckets, so the remember capacity covers their sum.
    private static void RememberRateSumsBuckets(Action<bool, string> check)
    {
        var defaults = PandaDocClientOptions.CreateDefault();
        defaults.Environment = PandaDocEnvironment.Production;
        var perWindow = defaults.CreateHoldFor.TotalSeconds / PandaDocPublishedLimits.WindowSeconds;
        var both = PandaDocPublishedLimits.CreateDocumentFromTemplatePerMinute + PandaDocPublishedLimits.CreateDocumentFromPdfPerMinute;
        var overridden = PandaDocClientOptions.CreateDefault();
        overridden.Environment = PandaDocEnvironment.Production;
        overridden.RequestsPerMinuteOverride = 1000;
        var sandbox = PandaDocClientOptions.CreateDefault();
        sandbox.Environment = PandaDocEnvironment.Sandbox;
        sandbox.RequestsPerMinuteOverride = 1000;
        check(defaults.CreateRememberCapacity >= Math.Ceiling(both * perWindow)
            && overridden.CreateRememberCapacity >= Math.Ceiling(2 * 1000 * perWindow)
            && sandbox.CreateRememberCapacity == Math.Max(sandbox.CreateHoldCapacity, (int)Math.Ceiling(1000 * perWindow)),
            "the remember capacity covers the template and PDF create buckets together in production, and the one bucket in sandbox");
    }

    // Review 8 finding 3: RoomIn reports the limit that is full, and a full map refuses before spending a lookup.
    private static async Task RoomInNamesFullLimit(Action<bool, string> check)
    {
        var map = PandaDocHoldMap.For("test-room-remember-full", "credential-room-remember-full");
        map.UseLimits(4, TimeSpan.FromMinutes(1));
        for (var i = 0; i < 3; i++)
        {
            map.TryReserve("token-own-" + i, out _);
            map.Remember("token-own-" + i, new DocumentCreateResponse { Id = "doc-own-" + i });
        }

        map.TryReserve("token-live", out _);
        var full = map.TryReserve("token-next", out _);
        var floor = TimeSpan.FromMilliseconds(250);
        check(full == PandaDocHoldReserve.Full && map.RoomIn(floor) > TimeSpan.FromSeconds(30),
            "a map whose remember capacity is full reports room when the soonest remembered create expires, even with a live reservation");
        map.Release("token-live");

        var options = Quiet();
        options.CreateHoldCapacity = 1;
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-room-peek\"}"));
            }

            router.Lists++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };
        const string auth = "API-Key room-peek-key";
        using var http = Http(options, router, auth);
        using var client = new PandaDocClient(http, options);
        var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
        async Task<Exception?> Create(string token)
        {
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "p" } }, token);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        holds.TryReserve("token-peek-owner", out _);
        var busy = await Create("token-peek-new");
        var listsWhenBusy = router.Lists;
        holds.Hold("token-peek-held", new PandaDocTimeoutException("held", true));
        var replay = await Create("token-peek-held");
        holds.Release("token-peek-owner");
        holds.Release("token-peek-held");
        check(busy is PandaDocBusyException && listsWhenBusy == 0 && replay is PandaDocTimeoutException { Sent: true } && router.Posts == 0,
            "a full create map refuses a new token before the lookup, and still answers a held token from the map");
    }

    // Review 8 finding 4: two clients on one key with different remember capacities keep the larger, whatever order they create in.
    private static async Task RememberCapacityDoesNotFlip(Action<bool, string> check)
    {
        PandaDocClientOptions Make(int perMinute)
        {
            var options = Quiet();
            options.RequestsPerMinuteOverride = perMinute;
            options.CreateHoldCapacity = 1;
            options.CreateHoldFor = TimeSpan.FromSeconds(1);
            return options;
        }

        var small = Make(100_001);
        var large = Make(200_001);
        var router = new Router();
        var created = 0;
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                created++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-flip-" + created + "\"}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };
        const string auth = "API-Key remember-flip-key";
        using var smallHttp = Http(small, router, auth);
        using var largeHttp = Http(large, router, auth);
        using var smallClient = new PandaDocClient(smallHttp, small);
        using var largeClient = new PandaDocClient(largeHttp, large);
        await smallClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "f" } }, "token-flip-1");
        await largeClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "f" } }, "token-flip-2");
        await smallClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "f" } }, "token-flip-3");
        var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
        var remember = (int)typeof(PandaDocHoldMap).GetField("_rememberCapacity", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(holds)!;
        check(small.CreateRememberCapacity < large.CreateRememberCapacity && remember == large.CreateRememberCapacity,
            "the remember capacity on a shared key is the largest a live client derived, not the last client's");
    }

    // Review 8 finding 5: the body-sent wrapper is non-duplex, so HTTP/2 does not return a response while the body is still being copied.
    private static void BodySentContentIsNotDuplex(Action<bool, string> check)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var handler = typeof(PandaDocResilienceHandler);
        var clock = Activator.CreateInstance(handler.GetNestedType("BodySentClock", System.Reflection.BindingFlags.NonPublic)!, true)!;
        using var inner = JsonBody("{\"name\":\"duplex\"}");
        using var wrapper = (HttpContent)Activator.CreateInstance(handler.GetNestedType("BodySentContent", System.Reflection.BindingFlags.NonPublic)!, flags, null, new object[] { inner, clock }, null)!;
        var allowDuplex = typeof(HttpContent).GetProperty("AllowDuplex", flags);
        var duplex = allowDuplex?.GetValue(wrapper) as bool?;
        var bytes = wrapper.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        check(duplex == false && Encoding.UTF8.GetString(bytes) == "{\"name\":\"duplex\"}" && wrapper.Headers.ContentLength == inner.Headers.ContentLength
            && wrapper.Headers.ContentType?.MediaType == "application/json",
            "the body-sent wrapper is non-duplex under HTTP/2 and still forwards the body and its headers unchanged");
    }

    // Review 7 finding 1: the hang clock starts once the transport has read the whole body, so a caller cancelling a slow upload leaves no outage evidence.
    private static async Task HangClockStartsAfterBody(Action<bool, string> check)
    {
        var options = Quiet();
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        options.CircuitHangEvidenceAfter = TimeSpan.FromMilliseconds(100);
        var bodyBytes = new byte[8192 * 20];
        string? seenType = null;
        long? seenLength = null;
        var seenBytes = new List<int>();
        var mode = "slow";
        var router = new Router
        {
            Route = async (request, token) =>
            {
                seenType = request.Content?.Headers.ContentType?.MediaType;
                seenLength = request.Content?.Headers.ContentLength;
                if (mode == "copy")
                {
                    using var sink = new MemoryStream();
                    await request.Content!.CopyToAsync(sink, token);
                    lock (seenBytes)
                    {
                        seenBytes.Add((int)sink.Length);
                    }

                    if (seenBytes.Count == 1)
                    {
                        return Limited(0);
                    }

                    await Task.Delay(Timeout.Infinite, token);
                }

                var stream = await request.Content!.ReadAsStreamAsync(token);
                var buffer = new byte[8192];
                while (await stream.ReadAsync(buffer, token) > 0)
                {
                    if (mode == "slow")
                    {
                        await Task.Delay(30, token);
                    }
                }

                if (mode == "slow")
                {
                    return Json(HttpStatusCode.Created, "{}");
                }

                await Task.Delay(Timeout.Infinite, token);
                return Json(HttpStatusCode.OK, "{}");
            }
        };

        const string auth = "API-Key hang-clock-body";
        using var http = Http(options, router, auth);
        var gate = PandaDocRateGate.Shared(Probe(auth));
        async Task<HttpRequestMessage> PostThenCancel(int cancelMs)
        {
            var content = new ByteArrayContent(bodyBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents") { Content = content };
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(cancelMs));
            try
            {
                using var _ = await http.SendAsync(request, cancel.Token);
            }
            catch (Exception)
            {
            }

            return request;
        }

        var slow = await PostThenCancel(400);
        check(!gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _) && slow.Content is ByteArrayContent
            && seenType == "application/json" && seenLength == bodyBytes.Length,
            "a caller cancelling a write while its body is still uploading leaves no hang evidence, and the body keeps its headers, length, and own content");

        mode = "fast";
        await PostThenCancel(400);
        check(gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _),
            "a caller cancelling a write that PandaDoc held unanswered after the whole body was read is hang evidence");
        gate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));

        mode = "copy";
        options = Quiet();
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        options.CircuitHangEvidenceAfter = TimeSpan.FromMilliseconds(100);
        options.RateLimitRetries = 1;
        const string resendAuth = "API-Key hang-clock-resend";
        using var resendHttp = Http(options, router, resendAuth);
        var resendGate = PandaDocRateGate.Shared(Probe(resendAuth));
        var content = new ByteArrayContent(bodyBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(600)))
        {
            try
            {
                using var _ = await resendHttp.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents") { Content = content }, cancel.Token);
            }
            catch (Exception)
            {
            }
        }

        check(seenBytes.Count == 2 && seenBytes[0] == bodyBytes.Length && seenBytes[1] == bodyBytes.Length
            && resendGate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _),
            "a body re-sent after a 429 goes out whole each time, and a hang after the serialized resend is evidence");
        resendGate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
    }

    // Review 7 finding 1: uploads and downloads legitimately run long, so a caller cancelling one is never hang evidence; their attempt timers still are.
    private static async Task LongTransferCancelIsNotHang(Action<bool, string> check)
    {
        var options = Quiet();
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        options.CircuitHangEvidenceAfter = TimeSpan.FromMilliseconds(50);
        var router = new Router
        {
            Route = async (request, token) =>
            {
                if (request.Content != null)
                {
                    await request.Content.CopyToAsync(Stream.Null, token);
                }

                await Task.Delay(Timeout.Infinite, token);
                return Json(HttpStatusCode.OK, "{}");
            }
        };

        const string auth = "API-Key long-transfer-cancel";
        using var http = Http(options, router, auth);
        var gate = PandaDocRateGate.Shared(Probe(auth));
        async Task SendThenCancel(HttpRequestMessage request)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try
            {
                using var _ = await http.SendAsync(request, cancel.Token);
            }
            catch (Exception)
            {
            }
        }

        var multipart = new MultipartFormDataContent();
        multipart.Add(new ByteArrayContent(new byte[1024]), "file", "a.pdf");
        await SendThenCancel(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents?upload") { Content = multipart });
        var afterUpload = gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _);
        await SendThenCancel(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents/doc/download"));
        var afterDownload = gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _);
        check(!afterUpload && !afterDownload, "a caller cancelling an upload or a download that runs past CircuitHangEvidenceAfter leaves no outage evidence");
        gate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
    }

    // Review 7 finding 2: a remembered create is never dropped before CreateHoldFor ends; a map that cannot remember another create is busy instead.
    private static async Task RememberedSuccessOutlivesNewCreates(Action<bool, string> check)
    {
        var map = PandaDocHoldMap.For("test-remember-outlives", "credential-remember-outlives");
        map.UseLimits(2, TimeSpan.FromMinutes(1));
        map.TryReserve("token-a", out _);
        map.Remember("token-a", new DocumentCreateResponse { Id = "doc-a" });
        map.TryReserve("token-b", out _);
        map.Remember("token-b", new DocumentCreateResponse { Id = "doc-b" });
        var full = map.TryReserve("token-c", out _);
        var stillA = map.TryReserve<DocumentCreateResponse>("token-a", out _, out var recalled);
        check(full == PandaDocHoldReserve.Full && stillA == PandaDocHoldReserve.Remembered && recalled?.Id == "doc-a",
            "a hold map full of remembered creates refuses a new create instead of dropping a live success");

        var defaults = PandaDocClientOptions.CreateDefault();
        defaults.Environment = PandaDocEnvironment.Production;
        var published = Math.Max(PandaDocPublishedLimits.CreateDocumentFromTemplatePerMinute, PandaDocPublishedLimits.CreateDocumentFromPdfPerMinute);
        var perWindow = defaults.CreateHoldFor.TotalSeconds / PandaDocPublishedLimits.WindowSeconds;
        var shared = PandaDocClientOptions.CreateDefault();
        shared.Environment = PandaDocEnvironment.Production;
        shared.QuotaShares = 4;
        var huge = PandaDocClientOptions.CreateDefault();
        huge.Environment = PandaDocEnvironment.Production;
        huge.CreateHoldFor = PandaDocClientOptions.MaxHoldCeiling;
        check(defaults.CreateRememberCapacity >= published * perWindow
            && shared.CreateRememberCapacity >= Math.Ceiling(published * perWindow / 4) && shared.CreateRememberCapacity < defaults.CreateRememberCapacity
            && huge.CreateRememberCapacity == PandaDocClientOptions.MaxCountCeiling,
            "the remember capacity covers the published create rate times CreateHoldFor over QuotaShares, capped at MaxCountCeiling");

        var options = Quiet();
        options.CreateHoldCapacity = 1;
        var router = new Router();
        var created = 0;
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                created++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-outlives-" + created + "\"}"));
            }

            router.Lists++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        using var http = Http(options, router, "API-Key remember-outlives");
        using var client = new PandaDocClient(http, options);
        var first = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Outlive" } }, "token-outlives-1");
        await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Outlive" } }, "token-outlives-2");
        await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Outlive" } }, "token-outlives-3");
        var lists = router.Lists;
        var again = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Outlive" } }, "token-outlives-1");
        check(again.Id == first.Id && router.Posts == 3 && router.Lists == lists,
            "a same-token retry after later creates still finds the remembered create, with no lookup and no duplicate POST");
    }

    // Review 7 finding 3: while a reservation is live, room may return as soon as it finishes, so RetryAfter is the floor even if holds also fill the map.
    private static void ReservationMeansRoomSoon(Action<bool, string> check)
    {
        var map = PandaDocHoldMap.For("test-room-reservation", "credential-room-reservation");
        map.UseLimits(2, TimeSpan.FromMinutes(1));
        map.Hold("token-held", new PandaDocTimeoutException("held", true));
        map.TryReserve("token-reserved", out _);
        var full = map.TryReserve("token-next", out _);
        var floor = TimeSpan.FromMilliseconds(250);
        check(full == PandaDocHoldReserve.Full && map.RoomIn(floor) == floor,
            "a map full of a hold and a live reservation reports room at the floor, not at the hold's expiry");
        map.Release("token-reserved");
        map.Hold("token-held-2", new PandaDocTimeoutException("held", true));
        check(map.RoomIn(floor) > TimeSpan.FromSeconds(30), "a map of live holds only reports room when the soonest hold expires");
        map.Release("token-held");
        map.Release("token-held-2");
    }

    // Review 5 finding 1: a caller that cancels after the attempt hung for CircuitHangEvidenceAfter leaves outage evidence, probe included.
    private static async Task HungCallerCancelIsOutage(Action<bool, string> check)
    {
        var options = Quiet();
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        options.CircuitHangEvidenceAfter = TimeSpan.FromMilliseconds(50);
        const string auth = "API-Key hung-caller-cancel";
        var router = new Router
        {
            Route = async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return Json(HttpStatusCode.OK, "{}");
            }
        };
        using var http = Http(options, router, auth);
        async Task HangThenCancel()
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try
            {
                using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"), cancel.Token);
            }
            catch (Exception)
            {
            }
        }

        var gate = PandaDocRateGate.Shared(Probe(auth));
        await HangThenCancel();
        check(gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _),
            "a caller cancel after the attempt hung for CircuitHangEvidenceAfter opens the circuit");

        gate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
        gate.RecordFailure(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        await HangThenCancel();
        check(gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _),
            "a half-open probe the caller cancels after it hung for CircuitHangEvidenceAfter reopens the circuit");
        gate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
        check(Throws<ArgumentOutOfRangeException>(() => { var bad = Quiet(); bad.CircuitHangEvidenceAfter = TimeSpan.Zero; bad.Validate(); }),
            "CircuitHangEvidenceAfter must be positive");
    }

    // Review 5 finding 2: a half-open probe whose 200 body stalls past the attempt timeout reopens the circuit instead of closing it.
    private static async Task StalledBodyReopensProbe(Action<bool, string> check)
    {
        var options = Quiet();
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        var read = options.Policies[PandaDocRetryClass.Read];
        read.MaxAttempts = 1;
        read.AttemptTimeout = TimeSpan.FromMilliseconds(100);
        const string auth = "API-Key stalled-body-probe";
        var router = new Router
        {
            Route = (_, _) =>
            {
                var content = new StreamContent(new StallingStream());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        };
        using var http = Http(options, router, auth);
        var gate = PandaDocRateGate.Shared(Probe(auth));
        gate.RecordFailure(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        Exception? error = null;
        try
        {
            using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        }
        catch (Exception ex)
        {
            error = ex;
        }

        check(error is PandaDocTimeoutException && gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _),
            "a half-open probe whose 200 body stalls times out and reopens the circuit");
        gate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
    }

    // Review 5 finding 3: a create hold map full of holds reports Busy until the soonest hold expires, not BusyRetryAfter.
    private static async Task FullHoldRetryAfter(Action<bool, string> check)
    {
        var options = Quiet();
        options.CreateHoldCapacity = 1;
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-full-held\"}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        const string auth = "API-Key hold-full-held-key";
        using var http = Http(options, router, auth);
        using var client = new PandaDocClient(http, options);
        var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
        async Task<Exception?> Create(string token)
        {
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "f" } }, token);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        holds.TryReserve("token-reserved-only", out _);
        var reservedOnly = await Create("token-full-reserved");
        holds.Release("token-reserved-only");
        holds.Hold("token-held-only", new PandaDocTimeoutException("held", true));
        var heldOnly = await Create("token-full-held");
        holds.Release("token-held-only");
        check(reservedOnly is PandaDocBusyException { RetryAfter: var soon } && soon == options.BusyRetryAfter
            && heldOnly is PandaDocBusyException { RetryAfter: var later } && later > options.BusyRetryAfter && later <= options.CreateHoldFor
            && later > options.CreateHoldFor - TimeSpan.FromSeconds(10) && router.Posts == 0,
            "a hold map full of holds is busy until the soonest hold expires; full of reservations it keeps BusyRetryAfter");
    }

    // Review 4 finding 1: GETs the caller cancels mid-send are not outage evidence and do not open the shared circuit.
    private static async Task CallerCancelIsNotOutage(Action<bool, string> check)
    {
        var options = Quiet();
        options.CircuitFailureThreshold = 2;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        const string auth = "API-Key caller-cancel-circuit";
        var entered = 0;
        var router = new Router
        {
            Route = async (_, token) =>
            {
                Interlocked.Increment(ref entered);
                await Task.Delay(Timeout.Infinite, token);
                return Json(HttpStatusCode.OK, "{}");
            }
        };
        using var http = Http(options, router, auth);
        var cancelled = 0;
        for (var i = 0; i < 4; i++)
        {
            using var cancel = new CancellationTokenSource();
            var before = Volatile.Read(ref entered);
            var call = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"), cancel.Token);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref entered) == before && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
            }

            cancel.Cancel();
            try
            {
                using var _ = await call;
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }
            catch (PandaDocUnavailableException)
            {
                // The circuit opened: what the check below reports.
            }
        }

        var gate = PandaDocRateGate.Shared(Probe(auth));
        check(cancelled == 4 && !gate.IsPaused(options.CircuitFailureThreshold, options.CircuitBreakDuration, out _),
            "GETs the caller cancels while in flight do not open the shared circuit");

        // A half-open probe whose caller cancels hands the probe back instead of reopening the circuit.
        gate.RecordFailure(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
        gate.RecordFailure(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        using (var cancel = new CancellationTokenSource())
        {
            var before = Volatile.Read(ref entered);
            var call = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"), cancel.Token);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref entered) == before && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
            }

            cancel.Cancel();
            try
            {
                using var _ = await call;
            }
            catch (Exception)
            {
            }
        }

        check(!gate.IsPaused(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1), out _)
            && gate.TryAdmitProbe(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1), options.CircuitProbeLease, out _, out _),
            "a cancelled half-open probe is handed back, not recorded as a failure");
        gate.RecordSuccess(options.CircuitFailureThreshold, TimeSpan.FromMilliseconds(1));
    }

    // Review 4 finding 2: the transport's ConnectTimeout means the request never left; it is not a sent attempt timeout.
    private static async Task ConnectTimeoutIsUnsent(Action<bool, string> check)
    {
        var options = Quiet();
        foreach (var policy in options.Policies.Values)
        {
            policy.RetryOnTransportError = false;
        }

        using var sockets = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            ConnectCallback = async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            }
        };
        using var http = new HttpClient(new PandaDocResilienceHandler(options, sockets), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key connect-timeout-key");
        Exception? error = null;
        try
        {
            using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/abc/send") { Content = JsonBody("{}") });
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var outcome = error == null ? null : PandaDocOutcome.Describe(error);
        check(error is PandaDocTimeoutException { Sent: false } && error.Message.Contains("connect timeout", StringComparison.Ordinal) && !error.Message.Contains("attempt timeout", StringComparison.Ordinal)
            && !PandaDocHoldMap.IsUncertain(error) && outcome!.IsRetryable,
            "a transport connect timeout on a send is unsent, retryable, and says connect timeout");

        var retrying = Quiet();
        foreach (var policy in retrying.Policies.Values)
        {
            policy.RetryOnTransportError = true;
            policy.MaxAttempts = 2;
        }

        var router = new Router();
        router.Route = (_, _) => router.Calls == 1
            ? throw new TaskCanceledException("connect", new TimeoutException("connect timed out"))
            : Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        using var retryHttp = Http(retrying, router, "API-Key connect-timeout-retry");
        using var response = await retryHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check(response.StatusCode == HttpStatusCode.OK && router.Calls == 2, "a connect timeout is retried like a connection failure");
    }

    // Review 4 finding 5: a call releases the semaphore it took its slot from, even if UseLimits replaced the gate's since.
    private static async Task SocketSlotSurvivesSwap(Action<bool, string> check)
    {
        var options = Quiet();
        options.MaxInFlight = 2;
        const string auth = "API-Key socket-swap";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new Router
        {
            Route = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Json(HttpStatusCode.OK, "{}");
            }
        };
        using var http = Http(options, router, auth);
        var call = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gate = PandaDocRateGate.Shared(Probe(auth));
        var field = typeof(PandaDocRateGate).GetField("_sockets", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var old = (SemaphoreSlim)field.GetValue(gate)!;
        // What UseLimits does while it believes the gate is quiet: a fresh, full semaphore.
        var replacement = new SemaphoreSlim(2, 2);
        field.SetValue(gate, replacement);
        release.TrySetResult();
        Exception? error = null;
        try
        {
            using var _ = await call;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        check(error == null && old.CurrentCount == 2 && replacement.CurrentCount == 2,
            "a socket slot is released to the semaphore it was taken from, not to one UseLimits swapped in");
    }

    // API review: a 2xx lookup with no result list is not "no document"; creating then could duplicate.
    private static async Task BlankLookupIsNotEmpty(Action<bool, string> check)
    {
        foreach (var answer in new[] { "", "{}", "null", "{\"results\":null}" })
        {
            var options = Quiet();
            var router = new Router();
            router.Route = (request, _) =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    router.Posts++;
                    return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-dup\"}"));
                }

                return Task.FromResult(Json(HttpStatusCode.OK, answer));
            };
            using var http = Http(options, router, "API-Key blank-lookup-" + answer.Length);
            using var client = new PandaDocClient(http, options);
            Exception? error = null;
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-blank-lookup-" + answer.Length);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            var outcome = error == null ? null : PandaDocOutcome.Describe(error);
            check(router.Posts == 0 && error is PandaDocApiException { StatusCode: 200 } && outcome!.Sent == true && error.Data[PandaDocOutcome.MethodKey] as string == "GET",
                "a lookup answered 2xx without a result list (" + (answer.Length == 0 ? "blank" : answer) + ") fails as a sent GET and does not create");
        }
    }

    // Review finding 1: a 2xx the generated client cannot read is uncertain, and a create that names its id is remembered.
    private static async Task UnreadableSuccess(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new Router();
        var posts = 0;
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref posts);
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-unread\",\"name\":\"n\",\"date_created\":\"2026-01-02T03:04:05.000000Z\",\"status\":\"document.brand_new_status\"}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };
        using var http = Http(options, router, "API-Key unreadable-2xx-key");
        using var client = new PandaDocClient(http, options);
        Exception? first = null;
        DocumentCreateResponse? recovered = null;
        try
        {
            recovered = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-unread-0001");
        }
        catch (Exception ex)
        {
            first = ex;
        }

        var again = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-unread-0001");
        check(first == null && posts == 1 && again.Id == "doc-unread" && again.DateCreated == "2026-01-02T03:04:05.000000Z" && again.Status == null,
            "a 201 whose body the client cannot read is not created twice; a repeat returns the document it named");
        // Review 4 finding 3: the first call itself returns the document the 2xx named, instead of a terminal-looking failure.
        check(recovered is { Id: "doc-unread", Name: "n" }, "a once-create whose 2xx body names the new id returns that document to the first caller");

        var noId = new PandaDocApiException("m", 201, "{\"status\":\"x\"}", new Dictionary<string, IEnumerable<string>>(), null);
        var nullBody = new PandaDocApiException("m", 200, null, new Dictionary<string, IEnumerable<string>>(), null);
        check(PandaDocHoldMap.IsUncertain(noId) && PandaDocHoldMap.IsUncertain(nullBody)
            && PandaDocClient.RecoverCreated(noId) == null && PandaDocClient.RecoverCreated(nullBody) == null
            && !PandaDocHoldMap.IsUncertain(new PandaDocApiException("m", 404, null, new Dictionary<string, IEnumerable<string>>(), null)),
            "a 2xx ApiException on a create or send is uncertain and held even when it names no id");

        var sendRouter = new Router();
        var sends = 0;
        sendRouter.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref sends);
                // A null body: the generated client throws PandaDocApiException with status 200.
                return Task.FromResult(Json(HttpStatusCode.OK, "null"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"id\":\"doc-s\",\"status\":\"document.draft\"}"));
        };
        using var sendHttp = Http(Quiet(), sendRouter, "API-Key unreadable-send-key");
        using var sendClient = new PandaDocClient(sendHttp, Quiet());
        Exception? sendFirst = null;
        Exception? sendSecond = null;
        try
        {
            await sendClient.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-s", Body = new DocumentSendRequest() });
        }
        catch (Exception ex)
        {
            sendFirst = ex;
        }

        try
        {
            await sendClient.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-s", Body = new DocumentSendRequest() });
        }
        catch (Exception ex)
        {
            sendSecond = ex;
        }

        check(sendFirst is PandaDocApiException && sends == 1 && sendSecond is PandaDocTimeoutException { Sent: true },
            "a send answered 2xx with an unreadable body is held, and a repeat does not send again");
    }

    // Review finding 2: a reservation still owned by a cancelled flight is a sent timeout, not "capacity is full".
    private static async Task ReservedByEarlierCall(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new Router();
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.Route = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted.TrySetResult();
                await slow.Task;
                token.ThrowIfCancellationRequested();
                return Json(HttpStatusCode.Created, "{\"id\":\"doc-c\"}");
            }

            return Json(HttpStatusCode.OK, "{\"results\":[]}");
        };
        using var http = Http(options, router, "API-Key reserved-cancel-key");
        using var client = new PandaDocClient(http, options);
        using var cts = new CancellationTokenSource();
        var firstCall = client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-reserved-01", cts.Token);
        await posted.Task;
        cts.Cancel();
        try
        {
            await firstCall;
        }
        catch (Exception)
        {
        }

        Exception? retry = null;
        try
        {
            await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-reserved-01");
        }
        catch (Exception ex)
        {
            retry = ex;
        }

        slow.TrySetResult();
        check(retry is PandaDocTimeoutException { Sent: true } && retry.Message.Contains("still in flight", StringComparison.Ordinal),
            "a retry while a cancelled flight still owns the token is a sent timeout, not a capacity rejection");

        var map = PandaDocHoldMap.For("test-reserve-remembered", "credential-reserve-remembered");
        map.UseLimits(1, TimeSpan.FromMinutes(1));
        map.TryReserve("token-owned", out _);
        var inProgress = map.TryReserve("token-owned", out _);
        map.Remember("token-owned", new DocumentCreateResponse { Id = "doc-remembered" });
        var remembered = map.TryReserve<DocumentCreateResponse>("token-owned", out _, out var recalled);
        var full = map.TryReserve("token-other", out _);
        check(inProgress == PandaDocHoldReserve.InProgress && remembered == PandaDocHoldReserve.Remembered && recalled?.Id == "doc-remembered" && full == PandaDocHoldReserve.Full,
            "TryReserve reports a live reservation as InProgress and returns a remembered success; a live success is not dropped, so Full when there is no room");
    }

    // Review finding 3: a legacy API key stamped by the SDK and the same key in a caller-built header share one quota gate and tenant key.
    private static void LegacyKeyMatchesHeader(Action<bool, string> check)
    {
        using var stamped = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        PandaDocCredential.LegacyApiKey("legacy-same-key-123").Apply(stamped);
        using var plain = Probe(stamped.Headers.GetValues("Authorization").First());
        check(PandaDocRateGate.Credential(stamped) == PandaDocRateGate.Credential(plain) && PandaDocRateGate.Tenant(stamped) == PandaDocRateGate.Tenant(plain)
            && !PandaDocRateGate.Tenant(plain).Contains("legacy-same-key-123", StringComparison.Ordinal),
            "the same API key stamped or set as a header-only Authorization shares one quota gate and one tenant key");
    }

    // Review finding 4: a remembered create is a copy, and each recall is a fresh copy.
    private static async Task RememberedCopies(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new Router();
        router.Route = (request, _) => request.Method == HttpMethod.Post
            ? Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-copy\",\"name\":\"orig\"}"))
            : Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        using var http = Http(options, router, "API-Key remembered-copy-key");
        using var client = new PandaDocClient(http, options);
        var first = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-copy-0001");
        first.Name = "changed by caller one";
        var second = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-copy-0001");
        second.Name = "changed by caller two";
        var third = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-copy-0001");
        check(!ReferenceEquals(first, second) && !ReferenceEquals(second, third) && third.Name == "orig" && third.Id == "doc-copy",
            "a remembered create is stored as a copy and each repeat gets a fresh, unchanged copy");
    }

    // Review finding 5: a caller cancel that races the flight's completion returns the result, not a raw TaskCanceledException.
    private static async Task CancelRacesCompletion(Action<bool, string> check)
    {
        var flight = new PandaDocSingleFlight<int>();
        using var cts = new CancellationTokenSource();
        flight.TryJoin(cts.Token, out var caller);
        var wait = flight.WaitAsync(caller, cts.Token);
        // Registered after WaitAsync's own callback, so it runs first: the result lands just before the wait sees the cancel.
        cts.Token.Register(() => flight.Succeed(7));
        cts.Cancel();
        object? outcome;
        try
        {
            outcome = await wait;
        }
        catch (Exception ex)
        {
            outcome = ex;
        }

        var failing = new PandaDocSingleFlight<int>();
        using var failCts = new CancellationTokenSource();
        failing.TryJoin(failCts.Token, out var failCaller);
        var failWait = failing.WaitAsync(failCaller, failCts.Token);
        failCts.Token.Register(() => failing.Fail(new PandaDocRejectedException("work failed")));
        failCts.Cancel();
        Exception? failure = null;
        try
        {
            await failWait;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        check(outcome is 7 && failure is PandaDocRejectedException,
            "a caller cancel racing completion returns the finished result or rethrows the work's own failure");
    }

    // Review finding 6: leasing a hold map sweeps idle maps, so rotating tenant keys do not pile up.
    private static void SweepOnAcquire(Action<bool, string> check)
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
        var idle = PandaDocHoldMap.For("test-sweep-acquire", "credential-idle");
        typeof(PandaDocHoldMap).GetField("_lastUsed", flags)!.SetValue(idle, Environment.TickCount64 - PandaDocRateGate.SharedIdleEvictAfterMs - 1000);
        typeof(PandaDocHoldMap).GetField("_nextSweep", flags)!.SetValue(null, 0L);
        using (PandaDocHoldMap.Acquire("test-sweep-acquire", "credential-active"))
        {
        }

        check(!PandaDocHoldMap.Contains("test-sweep-acquire", "credential-idle"), "Acquire sweeps idle hold maps");
    }

    // Review finding 7: a 429 refusal whose body drain then runs out of time is not reported as sent.
    private static async Task RefusedThenDiscardTimeout(Action<bool, string> check)
    {
        var options = Quiet();
        options.RateLimitRetries = 1;
        foreach (var policy in options.Policies.Values)
        {
            policy.AttemptTimeout = TimeSpan.FromMilliseconds(300);
            policy.OverallTimeout = TimeSpan.FromMilliseconds(300);
        }

        var router = new Router();
        router.Route = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)429) { Content = new StreamContent(new StallingStream()) });
        using var http = Http(options, router, "API-Key refused-discard-key");
        Exception? error = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = JsonBody("{}") };
            using var response = await http.SendAsync(request);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        check(error is PandaDocTimeoutException { Sent: false }, "a timeout while draining a 429 refusal on a first write reports Sent false");
    }

    // Coordinator finding A: a failed metadata lookup before any create records GET, so a 503 there stays retryable.
    private static async Task LookupFailureNotesGet(Action<bool, string> check)
    {
        var options = Quiet();
        foreach (var policy in options.Policies.Values)
        {
            policy.MaxAttempts = 1;
        }

        var router = new Router();
        var posts = 0;
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref posts);
            }

            return Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}"));
        };
        using var http = Http(options, router, "API-Key lookup-503-key");
        using var client = new PandaDocClient(http, options);
        Exception? error = null;
        try
        {
            await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "a" } }, "token-lookup-503");
        }
        catch (Exception ex)
        {
            error = ex;
        }

        check(error is PandaDocApiException { StatusCode: 503 } && posts == 0 && PandaDocOutcome.Describe(error).IsRetryable,
            "a 503 on the create lookup, before any create, records GET and is retryable");
    }

    // Coordinator finding B: first-wins limits end with the last client, and still bind two live clients.
    private static void LimitsResetAfterDispose(Action<bool, string> check)
    {
        const string key = "limits-reset-after-dispose-key";
        using (PandaDocClient.ForProduction(key, o =>
        {
            o.QuotaShares = 2;
            o.CreateHoldCapacity = 7;
        }))
        {
        }

        Exception? reuse = null;
        Exception? clash = null;
        try
        {
            using var next = PandaDocClient.ForProduction(key, o =>
            {
                o.QuotaShares = 3;
                o.CreateHoldCapacity = 9;
            });
            try
            {
                using var live = PandaDocClient.ForProduction(key, o => o.QuotaShares = 4);
            }
            catch (Exception ex)
            {
                clash = ex;
            }
        }
        catch (Exception ex)
        {
            reuse = ex;
        }

        check(reuse == null && clash is InvalidOperationException, "a disposed client's limits do not bind the next client, and two live clients with different limits still throw");
    }

    // Coordinator finding C: the handler records the method on a timeout or transport failure.
    private static async Task TransportNotesMethod(Action<bool, string> check)
    {
        var options = Quiet();
        foreach (var policy in options.Policies.Values)
        {
            policy.MaxAttempts = 1;
            policy.AttemptTimeout = TimeSpan.FromMilliseconds(50);
        }

        var router = new Router();
        router.Route = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/broken", StringComparison.Ordinal))
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
            }

            await Task.Delay(Timeout.Infinite, token);
            return Json(HttpStatusCode.OK, "{}");
        };
        using var http = Http(options, router, "API-Key notes-method-key");
        async Task<Exception?> Fail(string path)
        {
            try
            {
                using var response = await http.GetAsync("https://api.pandadoc.com/public/v1/documents" + path);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        var timedOut = await Fail("/slow");
        var broken = await Fail("/broken");
        check(timedOut is PandaDocTimeoutException { Sent: true } && Equals(timedOut.Data[PandaDocOutcome.MethodKey], "GET")
            && broken is HttpRequestException && Equals(broken.Data[PandaDocOutcome.MethodKey], "GET"),
            "a sent GET that timed out or broke off records its method");
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Finding 1: two workspaces with one quota owner share the rate gate, never once-flights or hold maps.
    private static async Task TenantKeys(Action<bool, string> check)
    {
        static long Later() => Environment.TickCount64 + PandaDocRateGate.SharedIdleEvictAfterMs + 1000;
        var left = OwnedProbe("tenant-owner-shared", "ws:tenant-left", "API-Key tenant-left-secret");
        var right = OwnedProbe("tenant-owner-shared", "ws:tenant-right", "API-Key tenant-right-secret");
        var anonymous = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        check(PandaDocRateGate.Credential(left) == PandaDocRateGate.Credential(right)
            && PandaDocRateGate.Tenant(left) != PandaDocRateGate.Tenant(right)
            && !PandaDocRateGate.Tenant(left).Contains("tenant-left-secret", StringComparison.Ordinal)
            && PandaDocRateGate.Tenant(Probe("API-Key tenant-header-only")) == PandaDocRateGate.Credential(Probe("API-Key tenant-header-only"))
            && PandaDocRateGate.Tenant(anonymous) == PandaDocRateGate.AnonymousCredential, "the quota key is shared by one owner's workspaces and the tenant key is per credential");

        var lease = PandaDocSharedLease.Acquire(left);
        var tenant = PandaDocRateGate.Tenant(left);
        var keptHolds = !PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.CreateScope, tenant, Later()) && !PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.SendScope, tenant, Later());
        var keptGate = !PandaDocRateGate.EvictIfIdle(left, Later());
        lease.Dispose();
        check(keptHolds && keptGate && PandaDocRateGate.EvictIfIdle(left, Later())
            && PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.CreateScope, tenant, Later()) && PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.SendScope, tenant, Later()),
            "a client lease keeps the quota-owner gate and the per-credential hold maps, and releases both");

        var options = Quiet();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new Router();
        router.Route = async (request, token) =>
        {
            var auth = request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "";
            if (request.Method == HttpMethod.Post)
            {
                lock (router)
                {
                    router.Posts++;
                }

                posted.TrySetResult();
                await release.Task.WaitAsync(token);
                return Json(HttpStatusCode.Created, "{\"id\":\"" + (auth.Contains("tenant-a-secret", StringComparison.Ordinal) ? "doc-tenant-a" : "doc-tenant-b") + "\"}");
            }

            return Json(HttpStatusCode.OK, "{\"results\":[]}");
        };

        using var a = OwnedClient("tenant-a-secret", "ws:tenant-a", "tenant-owner-flight", options, router);
        using var b = OwnedClient("tenant-b-secret", "ws:tenant-b", "tenant-owner-flight", options, router);
        var first = a.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Tenant" } }, "token-tenant-shared");
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = b.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Tenant" } }, "token-tenant-shared");
        var watch = Stopwatch.StartNew();
        while (router.Posts < 2 && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(5);
        }

        release.TrySetResult();
        var made = await first.WaitAsync(TimeSpan.FromSeconds(5));
        var other = await second.WaitAsync(TimeSpan.FromSeconds(5));
        check(made.Id == "doc-tenant-a" && other.Id == "doc-tenant-b" && router.Posts == 2, "a workspace does not join another workspace's create because they share a quota owner");
    }

    // Finding 3: a caller that leaves while the shared work goes on is told it may still send; once every caller left, the work does not write.
    private static async Task LeaveBeforeSend(Action<bool, string> check)
    {
        var gate = new object();
        var flights = new Dictionary<string, PandaDocSingleFlight<string>>(StringComparer.Ordinal);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ownerLeaves = new CancellationTokenSource();
        using var joinerLeaves = new CancellationTokenSource();
        var owner = PandaDocSingleFlight.ShareWorkAsync(gate, flights, "leave-before-send", ownerLeaves.Token, async flight =>
        {
            started.TrySetResult();
            await proceed.Task;
            marked.TrySetResult(flight.MarkSent());
            return "written";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var joiner = PandaDocSingleFlight.ShareWorkAsync(gate, flights, "leave-before-send", joinerLeaves.Token, _ => Task.FromResult("never"));
        joinerLeaves.Cancel();
        Exception? joinerError = null;
        try
        {
            await joiner;
        }
        catch (Exception ex)
        {
            joinerError = ex;
        }

        ownerLeaves.Cancel();
        Exception? ownerError = null;
        try
        {
            await owner;
        }
        catch (Exception ex)
        {
            ownerError = ex;
        }

        proceed.TrySetResult();
        var wrote = await marked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(joinerError is PandaDocCanceledException { Sent: true } && ownerError is PandaDocCanceledException { Sent: false } && !wrote,
            "a caller leaving a flight that goes on is told it may send, and MarkSent refuses once every caller left");
    }

    // Finding 4: a successful create is remembered, so a quick repeat does not depend on the eventually consistent lookup.
    private static async Task RememberedCreate(Action<bool, string> check)
    {
        var options = Quiet();
        options.CreateHoldCapacity = 2;
        var router = new Router();
        var created = 0;
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                created++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-remembered-" + created + "\"}"));
            }

            router.Lists++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        using var http = Http(options, router, "API-Key remembered-create");
        using var client = new PandaDocClient(http, options);
        var first = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Remember" } }, "token-remembered-1");
        var lists = router.Lists;
        var again = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Remember" } }, "token-remembered-1");
        check(again.Id == first.Id && router.Posts == 1 && router.Lists == lists, "a repeat after a successful create returns the remembered document without a lookup or POST");

        Exception? full = null;
        try
        {
            await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Remember" } }, "token-remembered-2");
            await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Remember" } }, "token-remembered-3");
        }
        catch (Exception ex)
        {
            full = ex;
        }

        var third = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Remember" } }, "token-remembered-3");
        check(full == null && router.Posts == 3 && third.Id == "doc-remembered-3", "remembered successes have their own room, so a small CreateHoldCapacity does not refuse a new create");
    }

    // Finding 5: a held cancellation never replays as a cancellation, and a held transport failure keeps its HttpRequestError.
    private static void HeldReplayTypes(Action<bool, string> check)
    {
        var lease = PandaDocHoldMap.Acquire(PandaDocSharedLease.CreateScope, "held-replay-types");
        try
        {
            var map = lease.Map;
            map.UseLimits(4, TimeSpan.FromHours(1));
            map.TryReserve("token-held-cancel", out _);
            map.Hold("token-held-cancel", new TaskCanceledException("outer", new PandaDocCanceledException("cancelled after send", true)));
            map.TryReserve("token-held-reset", out _);
            map.Hold("token-held-reset", new HttpRequestException(HttpRequestError.ResponseEnded, "reset"));
            var cancelReplayed = map.TryReplay("token-held-cancel", out var cancel);
            var resetReplayed = map.TryReplay("token-held-reset", out var reset);
            check(cancelReplayed && cancel is PandaDocTimeoutException { Sent: true } && cancel is not OperationCanceledException && PandaDocOutcome.Describe(cancel).Sent == true
                && resetReplayed && reset is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded },
                "a held cancellation replays as a sent timeout and a held transport failure keeps its HttpRequestError");
        }
        finally
        {
            lease.Dispose();
        }
    }

    private static HttpRequestMessage OwnedProbe(string owner, string credentialId, string authorization)
    {
        var request = Probe(authorization);
        request.Options.Set(PandaDocCredential.QuotaOwnerOption, owner);
        request.Options.Set(PandaDocCredential.IdOption, credentialId);
        return request;
    }

    private static PandaDocClient OwnedClient(string secret, string credentialId, string owner, PandaDocClientOptions options, HttpMessageHandler inner)
    {
        var key = new PandaDocApiKey(new PandaDocCredentialSource(PandaDocCredential.ApiKey(secret, credentialId, owner)));
        var handler = new PandaDocResilienceHandler(options, inner) { ApiKey = key };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        PandaDocApiKeys.Attach(http, key);
        return new PandaDocClient(http, options);
    }

    // R1: a 5xx on a create or send may have happened: hold it, do not report it retryable, and replay instead of writing again.
    private static async Task ServerErrorOnWrite(Action<bool, string> check)
    {
        var readFailure = new PandaDocApiException("m", 503, null, new Dictionary<string, IEnumerable<string>>(), null);
        PandaDocOutcome.NoteMethod(readFailure, "GET");
        check(readFailure.IsRetryable
            && PandaDocHoldMap.IsUncertain(new PandaDocApiException("m", 504, null, new Dictionary<string, IEnumerable<string>>(), null))
            && !PandaDocHoldMap.IsUncertain(new PandaDocApiException("m", 400, null, new Dictionary<string, IEnumerable<string>>(), null)), "a 5xx is uncertain for a once-write and still retryable for a read");

        var options = Quiet();
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                return Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}"));
            }

            router.Lists++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        using (var http = Http(options, router, "API-Key server-create"))
        using (var client = new PandaDocClient(http, options))
        {
            Exception? first = null;
            Exception? second = null;
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Server" } }, "token-server-503");
            }
            catch (Exception ex)
            {
                first = ex;
            }

            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Server" } }, "token-server-503");
            }
            catch (Exception ex)
            {
                second = ex;
            }

            check(first is PandaDocApiException { StatusCode: 503 } firstApi && !firstApi.IsRetryable && firstApi.Outcome.Kind == PandaDocOutcomeKind.Server
                && second is PandaDocApiException { StatusCode: 503 } secondApi && !secondApi.IsRetryable && router.Posts == 1, "a create answered 503 is held, not retryable, and the next call does not POST again");
        }

        var sendRouter = new Router();
        sendRouter.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                sendRouter.Posts++;
                return Task.FromResult(Json(HttpStatusCode.BadGateway, "{}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"id\":\"doc-server\",\"status\":\"document.draft\"}"));
        };

        using (var http = Http(options, sendRouter, "API-Key server-send"))
        using (var client = new PandaDocClient(http, options))
        {
            Exception? first = null;
            Exception? second = null;
            try
            {
                await client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-server", Body = new DocumentSendRequest() });
            }
            catch (Exception ex)
            {
                first = ex;
            }

            try
            {
                await client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-server", Body = new DocumentSendRequest() });
            }
            catch (Exception ex)
            {
                second = ex;
            }

            check(first is PandaDocApiException { StatusCode: 502, IsRetryable: false } && second is PandaDocApiException && sendRouter.Posts == 1, "a send answered 502 is held and the next call does not send the email again");
        }
    }

    // R2: a body that breaks off after 2xx headers is a transport failure after the send.
    private static async Task BrokenBody(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new Router();
        router.Route = (_, _) => Task.FromResult(router.Calls == 1 ? Truncated() : Json(HttpStatusCode.OK, "{}"));
        using (var http = Http(options, router, "API-Key broken-read"))
        {
            Exception? error = null;
            var status = 0;
            try
            {
                using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
                status = (int)response.StatusCode;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            check(error == null && status == 200 && router.Calls == 2, "a read whose body breaks off is retried as a transport failure");
        }

        var circuit = Quiet();
        circuit.CircuitFailureThreshold = 1;
        circuit.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        const string auth = "API-Key broken-create";
        var createRouter = new Router();
        createRouter.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                createRouter.Posts++;
                return Task.FromResult(Truncated());
            }

            createRouter.Lists++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        using (var http = Http(circuit, createRouter, auth))
        using (var client = new PandaDocClient(http, circuit))
        {
            Exception? first = null;
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Broken" } }, "token-broken-body");
            }
            catch (Exception ex)
            {
                first = ex;
            }

            var gate = PandaDocRateGate.Shared(Probe(auth));
            var tripped = gate.IsPaused(1, circuit.CircuitBreakDuration, out _);
            var transport = first as HttpRequestException;
            check(transport != null && transport.HttpRequestError == HttpRequestError.ResponseEnded && PandaDocOutcome.Describe(transport).Sent == true
                && PandaDocHoldMap.IsUncertain(transport) && tripped, "a create whose 2xx body breaks off is a sent transport failure and records the outage");

            var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
            check(holds.TryReplay("token-broken-body", out var replay) && replay is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } && createRouter.Posts == 1, "a create whose 2xx body breaks off is held so it is not posted again");
        }

        check(!PandaDocOutcome.Describe(new HttpRequestException(HttpRequestError.ConnectionError, "refused")).Sent.GetValueOrDefault(true)
            && PandaDocOutcome.Describe(new HttpRequestException(HttpRequestError.ConnectionError, "refused")).IsRetryable
            && !PandaDocOutcome.Describe(new HttpRequestException(HttpRequestError.ResponseEnded, "ended")).IsRetryable, "a refused connection is unsent and retryable; an ended response is sent and not");
    }

    // R3, R12: after an attempt was sent, a later local timeout or refusal still reports Sent, and an outage on that attempt is recorded.
    private static async Task SentThenLocalFailure(Action<bool, string> check)
    {
        var options = Quiet();
        var read = options.Policies[PandaDocRetryClass.Read];
        read.BaseDelay = TimeSpan.FromSeconds(2);
        read.MaxDelay = TimeSpan.FromSeconds(2);
        read.AttemptTimeout = TimeSpan.FromMilliseconds(300);
        read.OverallTimeout = TimeSpan.FromMilliseconds(300);
        var backoff = await Script(options, "API-Key sent-backoff", HttpMethod.Get, 503, 200);
        check(backoff.Error is PandaDocTimeoutException { Sent: true } timeout && timeout.IsRetryable && backoff.Calls == 1, "a timeout in the back-off after a sent attempt reports Sent (and a GET stays retryable)");

        var busyOptions = Quiet();
        busyOptions.CircuitFailureThreshold = 1;
        busyOptions.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        busyOptions.Policies[PandaDocRetryClass.Read].AttemptTimeout = TimeSpan.FromSeconds(2);
        busyOptions.Policies[PandaDocRetryClass.Read].OverallTimeout = TimeSpan.FromSeconds(2);
        const string auth = "API-Key sent-busy";
        var gate = PandaDocRateGate.Shared(Probe(auth));
        var bucket = PandaDocRateBudget.Select("GET", "/public/v1/documents", null, null, busyOptions.Environment).Bucket;
        var router = new Router();
        router.Route = (_, _) =>
        {
            gate.PauseBucket(bucket, TimeSpan.FromSeconds(10));
            return Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, "{}"));
        };

        Exception? error = null;
        using (var http = Http(busyOptions, router, auth))
        {
            try
            {
                using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }

        check(error is PandaDocTimeoutException { Sent: true } wrapped && wrapped.InnerException is PandaDocBusyException && router.Calls == 1, "a Busy refusal on the retry after a sent attempt reports Sent");
        check(gate.IsPaused(1, busyOptions.CircuitBreakDuration, out _), "a 503 followed by a Busy retry still records the outage");
    }

    // R5, R11: a committed flight runs on with no caller and stays joinable; a caller that leaves learns whether the write was sent.
    private static async Task CommittedFlight(Action<bool, string> check)
    {
        var gate = new object();
        var flights = new Dictionary<string, PandaDocSingleFlight<string>>(StringComparer.Ordinal);
        var committed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var sawCancel = false;
        using var leave = new CancellationTokenSource();
        var first = PandaDocSingleFlight.ShareWorkAsync(gate, flights, "commit", leave.Token, async flight =>
        {
            Interlocked.Increment(ref runs);
            committed.TrySetResult(flight.Commit());
            await release.Task;
            sawCancel = flight.Token.IsCancellationRequested;
            return "refreshed";
        });
        var didCommit = await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        leave.Cancel();
        Exception? left = null;
        try
        {
            await first;
        }
        catch (Exception ex)
        {
            left = ex;
        }

        var joined = PandaDocSingleFlight.ShareWorkAsync(gate, flights, "commit", CancellationToken.None, _ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult("second");
        });
        release.TrySetResult();
        var result = await joined.WaitAsync(TimeSpan.FromSeconds(5));
        check(didCommit && left is PandaDocCanceledException { Sent: true } && result == "refreshed" && runs == 1 && !sawCancel, "a committed flight is not cancelled when its callers leave and new callers join it");

        var sentFlights = new Dictionary<string, PandaDocSingleFlight<string>>(StringComparer.Ordinal);
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stay = new CancellationTokenSource();
        using var go = new CancellationTokenSource();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = PandaDocSingleFlight.ShareWorkAsync(gate, sentFlights, "sent", stay.Token, async flight =>
        {
            flight.MarkSent();
            marked.TrySetResult();
            await hold.Task;
            return "done";
        });
        await marked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var joiner = PandaDocSingleFlight.ShareWorkAsync(gate, sentFlights, "sent", go.Token, _ => Task.FromResult("never"));
        go.Cancel();
        Exception? joinerError = null;
        try
        {
            await joiner;
        }
        catch (Exception ex)
        {
            joinerError = ex;
        }

        hold.TrySetResult();
        var ownerResult = await owner.WaitAsync(TimeSpan.FromSeconds(5));

        var quietFlights = new Dictionary<string, PandaDocSingleFlight<string>>(StringComparer.Ordinal);
        using var early = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unsent = PandaDocSingleFlight.ShareWorkAsync(gate, quietFlights, "unsent", early.Token, async flight =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, flight.Token);
            return "never";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        early.Cancel();
        Exception? unsentError = null;
        try
        {
            await unsent;
        }
        catch (Exception ex)
        {
            unsentError = ex;
        }

        check(joinerError is PandaDocCanceledException { Sent: true } && ownerResult == "done" && unsentError is PandaDocCanceledException { Sent: false }, "a caller that leaves a shared flight gets PandaDocCanceledException with Sent from the flight's send point");
    }

    // R8: once-methods refuse a client with no identifiable credential before any HTTP.
    private static async Task AnonymousOnce(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new Router();
        using var http = new HttpClient(new PandaDocResilienceHandler(options, router)) { Timeout = Timeout.InfiniteTimeSpan };
        PandaDocClient client;
        try
        {
            client = new PandaDocClient(http, options);
        }
        catch (InvalidOperationException)
        {
            // PandaDocClient.InstallLimits configures the anonymous gate every credential-less client shares; another client already set other limits.
            check(false, "an anonymous client can be built so once-methods can refuse it (needs the PandaDocClient.InstallLimits anonymous fix)");
            return;
        }

        using (client)
        {
            async Task<Exception?> Run(Func<Task> call)
            {
                try
                {
                    await call();
                    return null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            }

            var create = await Run(() => client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Anon" } }, "token-anonymous"));
            var send = await Run(() => client.SendDocumentOnceAsync(new SendDocumentInput { DocumentId = "doc-anon", Body = new DocumentSendRequest() }));
            var remind = await Run(() => client.CreateManualReminderOnceAsync(new CreateManualReminderInput { DocumentId = "doc-anon", Body = new DocumentSendManualReminderRequest() }));
            check(create is PandaDocRejectedException && send is PandaDocRejectedException && remind is PandaDocRejectedException && router.Calls == 0, "once-methods refuse an anonymous client before any HTTP");
        }
    }

    // R9: a circuit left open or half-open after its break and lease ran out does not pin the gate.
    private static void LeftOpenEviction(Action<bool, string> check)
    {
        static long Later() => Environment.TickCount64 + PandaDocRateGate.SharedIdleEvictAfterMs + 1000;
        var probe = Probe("Bearer evict-left-open");
        var gate = PandaDocRateGate.Shared(probe);
        gate.RecordFailure(1, TimeSpan.FromMilliseconds(20));
        Thread.Sleep(40);
        gate.TryAdmit(1, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), out var probing, out _);
        check(probing && PandaDocRateGate.EvictIfIdle(probe, Later()), "a gate whose break and probe lease have both run out is evicted");
    }

    // R10: a leased hold map is one instance for the whole operation, and an evicted map refuses new holds.
    private static void HoldLease(Action<bool, string> check)
    {
        static long Later() => Environment.TickCount64 + PandaDocRateGate.SharedIdleEvictAfterMs + 1000;
        const string credential = "lease-hold-credential";
        var lease = PandaDocHoldMap.Acquire(PandaDocSharedLease.SendScope, credential);
        var map = lease.Map;
        map.UseLimits(4, TimeSpan.FromHours(1));
        var kept = !PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.SendScope, credential, Later());
        var same = ReferenceEquals(map, PandaDocHoldMap.For(PandaDocSharedLease.SendScope, credential));
        lease.Dispose();
        var dropped = PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.SendScope, credential, Later());
        var refusesReserve = Throws<InvalidOperationException>(() => map.TryReserve("token-lease", out _));
        var refusesHold = Throws<InvalidOperationException>(() => map.Hold("token-lease", new PandaDocTimeoutException("held", true)));
        var fresh = PandaDocHoldMap.For(PandaDocSharedLease.SendScope, "lease-unconfigured-credential");
        var refusesUnconfigured = Throws<InvalidOperationException>(() => fresh.Hold("token-lease", new PandaDocTimeoutException("held", true)));
        check(kept && same && dropped && refusesReserve && refusesHold && refusesUnconfigured, "a leased hold map is not evicted, and an evicted or unconfigured map refuses to hold");
    }

    // R14: Peek refuses the same way admission does while a half-open probe is out.
    private static void PeekProbe(Action<bool, string> check)
    {
        var gate = new PandaDocRateGate();
        var pause = TimeSpan.FromMilliseconds(20);
        gate.RecordFailure(1, pause);
        Thread.Sleep(40);
        var admitted = gate.TryAdmit(1, pause, TimeSpan.FromSeconds(5), out var probing, out _);
        var peek = gate.Peek("peek", 1000, TimeSpan.FromSeconds(60), 1, pause);
        check(admitted && probing && peek.Paused && peek.Delay > TimeSpan.FromSeconds(1), "Peek reports a live half-open probe as paused");
    }

    // R13: the operation tag never carries a raw id.
    private static void MetricOperation(Action<bool, string> check)
    {
        var options = Quiet();
        PandaDocCallNotice? notice = null;
        options.OnCall = seen => notice = seen;
        var id = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents/" + id + "/details");
        using var response = Json(HttpStatusCode.OK, "{}");
        PandaDocResilienceHandler.Publish(options, request, Environment.TickCount64, 0, null, 1, "b", response, null, null);
        check(notice != null && !notice.Operation.Contains(id, StringComparison.Ordinal) && notice.Operation == "GET /public/v1/documents/{id}/details", "the fallback operation tag normalizes ids out of the path");
    }

    // R15: idle eviction and the busy default are named, validated options.
    private static void IdleEvictionSetting(Action<bool, string> check)
    {
        var bad = Quiet();
        bad.SharedStateIdleEviction = TimeSpan.Zero;
        var before = PandaDocRateGate.SharedIdleEvictAfterMs;
        PandaDocRateGate.UseIdleEviction(TimeSpan.FromMilliseconds(1));
        check(Throws<ArgumentOutOfRangeException>(bad.Validate) && PandaDocRateGate.SharedIdleEvictAfterMs == before
            && before >= (long)PandaDocClientOptions.DefaultSharedStateIdleEviction.TotalMilliseconds
            && PandaDocRateGate.DefaultBusyRetryAfter == PandaDocClientOptions.DefaultBusyRetryAfter
            && Quiet().BusyRetryAfter == PandaDocClientOptions.DefaultBusyRetryAfter, "idle eviction is a validated option whose longest value wins, and the busy default has one source");
    }

    private static HttpResponseMessage Truncated()
    {
        var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":")));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentLength = 100;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // 1: a caller cancellation after the POST went out is uncertain, and the once-path holds it.
    private static async Task CancelAfterSend(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new Router();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.Route = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                posted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            return Json(HttpStatusCode.OK, "{\"results\":[]}");
        };

        using (var http = Http(options, router, "API-Key cancel-sent"))
        {
            using var cancel = new CancellationTokenSource();
            var call = http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = JsonBody("{}") }, cancel.Token);
            await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            Exception? error = null;
            try
            {
                using var _ = await call;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            var found = PandaDocCanceledException.Find(error);
            check(error is OperationCanceledException && found != null && found.Sent && PandaDocHoldMap.IsUncertain(error), "a caller cancellation after the send carries Sent and is uncertain");
        }

        using (var http = Http(options, new Router(), "API-Key cancel-unsent"))
        {
            using var cancel = new CancellationTokenSource();
            var gate = PandaDocRateGate.Shared(Probe("API-Key cancel-unsent"));
            gate.PauseBucket(PandaDocRateBudget.Select("POST", "/public/v1/documents/doc/send", null, null, options.Environment).Bucket, TimeSpan.FromSeconds(5));
            var call = http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = JsonBody("{}") }, cancel.Token);
            cancel.CancelAfter(50);
            Exception? error = null;
            try
            {
                using var _ = await call;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            var found = PandaDocCanceledException.Find(error);
            check(found != null && !found.Sent && !PandaDocHoldMap.IsUncertain(error!), "a caller cancellation while queued is not sent and not uncertain");
        }

        var createPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createRouter = new Router();
        createRouter.Route = async (request, token) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                createRouter.Posts++;
                createPosted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            createRouter.Lists++;
            return Json(HttpStatusCode.OK, "{\"results\":[]}");
        };

        const string auth = "API-Key cancel-create";
        using (var http = Http(options, createRouter, auth))
        using (var client = new PandaDocClient(http, options))
        {
            using var cancel = new CancellationTokenSource();
            var first = client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Cancel" } }, "token-cancel-sent", cancel.Token);
            await createPosted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            try
            {
                await first;
            }
            catch (OperationCanceledException)
            {
            }

            var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
            var watch = Stopwatch.StartNew();
            while (!holds.TryReplay("token-cancel-sent", out _) && watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(5);
            }

            var postsBefore = createRouter.Posts;
            Exception? replay = null;
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Cancel" } }, "token-cancel-sent");
            }
            catch (Exception ex)
            {
                replay = ex;
            }

            check(replay is PandaDocTimeoutException { Sent: true } && replay is not OperationCanceledException && createRouter.Posts == postsBefore, "a create cancelled after its POST is held and the next call does not POST again (replayed as a sent timeout)");
        }
    }

    // 2: the configured OverallTimeout is the ceiling unless RateLimitReserve adds room.
    private static async Task OverallCeiling(Action<bool, string> check)
    {
        static PandaDocClientOptions Options(TimeSpan? reserve)
        {
            var options = Quiet();
            options.Environment = PandaDocEnvironment.Production;
            options.RateLimitRetries = 1;
            options.RateLimitDelay = TimeSpan.FromMilliseconds(300);
            options.RateLimitJitterFactor = 0;
            options.RateLimitReserve = reserve;
            var read = options.Policies[PandaDocRetryClass.Read];
            read.AttemptTimeout = TimeSpan.FromMilliseconds(200);
            read.OverallTimeout = TimeSpan.FromMilliseconds(200);
            return options;
        }

        var watch = Stopwatch.StartNew();
        var ceiling = await Script(Options(TimeSpan.Zero), "API-Key overall-ceiling", HttpMethod.Get, 429, 200);
        check(ceiling.Error is PandaDocTimeoutException && ceiling.Calls == 1 && watch.Elapsed < TimeSpan.FromSeconds(2), "a 429 wait past OverallTimeout ends the call at the configured ceiling");

        var fixedReserve = await Script(Options(TimeSpan.FromSeconds(1)), "API-Key overall-fixed", HttpMethod.Get, 429, 200);
        check(fixedReserve.Status == 200 && fixedReserve.Calls == 2, "RateLimitReserve adds room for a 429 wait");

        var automatic = await Script(Options(null), "API-Key overall-auto", HttpMethod.Get, 429, 200);
        check(automatic.Status == 200 && automatic.Calls == 2, "a null RateLimitReserve sizes the room from this bucket's own 429 wait");

        var bad = Quiet();
        bad.RateLimitReserve = TimeSpan.FromSeconds(-1);
        check(Throws<ArgumentOutOfRangeException>(bad.Validate), "a negative RateLimitReserve is rejected by Validate");
    }

    // 3: a half-open probe owns the circuit only for its lease.
    private static void ProbeLease(Action<bool, string> check)
    {
        var gate = new PandaDocRateGate();
        var pause = TimeSpan.FromMilliseconds(60);
        var lease = TimeSpan.FromMilliseconds(80);
        gate.RecordFailure(1, pause);
        var openRefused = !gate.TryAdmit(1, pause, lease, out _, out var openFor) && openFor > TimeSpan.Zero;
        Thread.Sleep(pause + TimeSpan.FromMilliseconds(20));
        var notClaimed = !gate.IsPaused(1, pause, out _);
        var first = gate.TryAdmit(1, pause, lease, out var firstProbe, out _);
        var held = gate.IsPaused(1, pause, out var heldFor);
        var second = gate.TryAdmit(1, pause, lease, out _, out var secondFor);
        Thread.Sleep(lease + TimeSpan.FromMilliseconds(20));
        var third = gate.TryAdmit(1, pause, lease, out var thirdProbe, out _);
        gate.RecordSuccess(1, pause);
        var closed = gate.TryAdmit(1, pause, lease, out var afterProbe, out _);
        check(openRefused && notClaimed && first && firstProbe && held && heldFor <= lease && !second && secondFor > TimeSpan.Zero && secondFor <= lease, "a live probe lease refuses other calls for the lease left");
        check(third && thirdProbe && closed && !afterProbe, "an expired probe lease admits a new probe");
    }

    // 4: a local timeout during a 429 back-off is not an outage; an upstream 503 is.
    private static async Task LocalTimeoutIsNotOutage(Action<bool, string> check)
    {
        var options = Quiet();
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        options.RateLimitRetries = 2;
        options.RateLimitDelay = TimeSpan.FromSeconds(2);
        options.Policies[PandaDocRetryClass.Read].AttemptTimeout = TimeSpan.FromMilliseconds(150);
        options.Policies[PandaDocRetryClass.Read].OverallTimeout = TimeSpan.FromMilliseconds(150);
        const string auth = "API-Key local-timeout";
        var limited = await Script(options, auth, HttpMethod.Get, 429);
        var gate = PandaDocRateGate.Shared(Probe(auth));
        check(limited.Error is PandaDocTimeoutException && !gate.IsPaused(1, options.CircuitBreakDuration, out _), "a timeout while waiting out a 429 does not trip the circuit");

        const string outage = "API-Key upstream-outage";
        var failed = await Script(options, outage, HttpMethod.Post, 503);
        var outageGate = PandaDocRateGate.Shared(Probe(outage));
        check(failed.Status == 503 && outageGate.IsPaused(1, options.CircuitBreakDuration, out _), "an upstream 503 still trips the circuit");
    }

    // 5: a Retry-After longer than RateLimitMaxDelay is handed back, not waited out early.
    private static async Task LongRetryAfter(Action<bool, string> check)
    {
        var options = Quiet();
        options.RateLimitRetries = 3;
        options.RateLimitMaxDelay = TimeSpan.FromSeconds(1);
        var router = new Router { Route = (_, _) => Task.FromResult(Limited(120)) };
        var watch = Stopwatch.StartNew();
        using var http = Http(options, router, "API-Key long-retry-after");
        using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check((int)response.StatusCode == 429 && router.Calls == 1 && response.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(120) && watch.Elapsed < TimeSpan.FromSeconds(1), "a Retry-After past RateLimitMaxDelay returns the 429 at once");
    }

    // 6: a 429 pauses its bucket for every caller on that credential.
    private static async Task BucketPause(Action<bool, string> check)
    {
        var gate = new PandaDocRateGate();
        gate.PauseBucket("paused", TimeSpan.FromMilliseconds(150));
        Exception? busy = null;
        try
        {
            await gate.EnterAsync("paused", 1000, TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(20), null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            busy = ex;
        }

        var peek = gate.Peek("paused", 1000, TimeSpan.FromSeconds(60), 0, TimeSpan.Zero);
        var watch = Stopwatch.StartNew();
        await gate.EnterAsync("paused", 1000, TimeSpan.FromSeconds(60), CancellationToken.None);
        check(busy is PandaDocBusyException { RetryAfter.TotalMilliseconds: > 50 } && peek.Delay > TimeSpan.Zero && watch.Elapsed >= TimeSpan.FromMilliseconds(80), "a paused bucket holds callers and Peek reports the pause");

        var options = Quiet();
        options.RateLimitRetries = 0;
        options.RateLimitMaxDelay = TimeSpan.FromSeconds(5);
        options.Policies[PandaDocRetryClass.Read].AttemptTimeout = TimeSpan.FromMilliseconds(300);
        options.Policies[PandaDocRetryClass.Read].OverallTimeout = TimeSpan.FromMilliseconds(300);
        var router = new Router { Route = (_, _) => Task.FromResult(Limited(2)) };
        using var http = Http(options, router, "API-Key bucket-pause");
        using (var first = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents")))
        {
        }

        Exception? second = null;
        try
        {
            using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        }
        catch (Exception ex)
        {
            second = ex;
        }

        check(router.Calls == 1 && second is PandaDocBusyException, "a caller after a 429 waits out the bucket pause instead of drawing another 429");
    }

    // 7: a caller does not join a flight whose work was cancelled because every caller left.
    private static async Task DyingFlight(Action<bool, string> check)
    {
        var gate = new object();
        var flights = new Dictionary<string, PandaDocSingleFlight<string>>(StringComparer.Ordinal);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        using var leave = new CancellationTokenSource();
        var first = PandaDocSingleFlight.ShareAsync(gate, flights, "key", leave.Token, async token =>
        {
            Interlocked.Increment(ref runs);
            firstStarted.TrySetResult();
            await firstRelease.Task;
            token.ThrowIfCancellationRequested();
            return "first";
        });
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        leave.Cancel();
        try
        {
            await first;
        }
        catch (OperationCanceledException)
        {
        }

        string? result = null;
        Exception? error = null;
        try
        {
            result = await PandaDocSingleFlight.ShareAsync(gate, flights, "key", CancellationToken.None, _ =>
            {
                Interlocked.Increment(ref runs);
                return Task.FromResult("fresh");
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            error = ex;
        }

        firstRelease.TrySetResult();
        check(error == null && result == "fresh" && runs == 2, "a new caller starts a fresh flight instead of joining a cancelled one");
    }

    // 8: template and PDF creates are separate buckets, chosen from the body before admission.
    private static async Task CreateBuckets(Action<bool, string> check)
    {
        var template = PandaDocRateBudget.Select("POST", "/public/v1/documents", "application/json", Encoding.UTF8.GetBytes("{\"template_uuid\":\"t\"}"), PandaDocEnvironment.Production);
        var pdf = PandaDocRateBudget.Select("POST", "/public/v1/documents", "multipart/form-data", null, PandaDocEnvironment.Production);
        check(template.Bucket != pdf.Bucket && template.Bucket.Contains(PandaDocRateBudget.FromTemplateCategory, StringComparison.Ordinal) && pdf.Bucket.Contains(PandaDocRateBudget.FromPdfCategory, StringComparison.Ordinal), "template and PDF creates track separate buckets");

        var notices = new List<PandaDocCallNotice>();
        var options = Quiet();
        options.Environment = PandaDocEnvironment.Production;
        options.RateLimitRetries = 0;
        options.OnCall = notice => notices.Add(notice);
        var router = new Router { Route = (_, _) => Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc\"}")) };
        using var http = Http(options, router, "API-Key create-buckets");
        using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents") { Content = JsonBody("{\"template_uuid\":\"t\"}") }))
        {
        }

        check(notices.Count == 1 && notices[0].Bucket == template.Bucket, "a template create is admitted on the template bucket even when it is never retried");
    }

    // 9: a body is copied only when an attempt can be repeated, and then into one array of its length.
    private static async Task BodyBuffering(Action<bool, string> check)
    {
        HttpContent? seen = null;
        var router = new Router
        {
            Route = (request, _) =>
            {
                seen = request.Content;
                return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
            }
        };

        var once = Quiet();
        once.RateLimitRetries = 0;
        var original = JsonBody("{\"a\":1}");
        using (var http = Http(once, router, "API-Key body-once"))
        using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = original }))
        {
        }

        var streamedOriginal = ReferenceEquals(seen, original);
        var retried = Quiet();
        retried.RateLimitRetries = 1;
        var copied = JsonBody("{\"a\":1}");
        using (var http = Http(retried, router, "API-Key body-retry"))
        using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = copied }))
        {
        }

        check(streamedOriginal && seen is ByteArrayContent && !ReferenceEquals(seen, copied), "a body is buffered only when a retry is possible");
    }

    // 10: an oversized response of unknown length is a refusal, not a transport outage.
    private static async Task OversizedResponse(Action<bool, string> check)
    {
        var options = Quiet();
        options.MaxResponseBufferBytes = 16;
        options.MaxErrorBodyBytes = 16;
        options.CircuitFailureThreshold = 1;
        options.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        var router = new Router
        {
            Route = (_, _) =>
            {
                var content = new StreamContent(new CountingStream(100));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        };

        const string auth = "API-Key oversized";
        using var http = Http(options, router, auth);
        Exception? error = null;
        try
        {
            using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = JsonBody("{}") });
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var gate = PandaDocRateGate.Shared(Probe(auth));
        check(error is PandaDocRejectedException && !gate.IsPaused(1, options.CircuitBreakDuration, out _), "an oversized response of unknown length is rejected and is not an outage");
        // Review 4 finding 4: the request was sent and answered 200, so the refusal is sent and a write is uncertain (its hold is kept).
        var outcome = error == null ? null : PandaDocOutcome.Describe(error);
        check(error != null && PandaDocHoldMap.IsUncertain(error) && outcome!.Sent == true && outcome.StatusCode == 200 && !outcome.IsRetryable
            && PandaDocOutcome.Describe(new PandaDocRejectedException("local")).Sent == false && !PandaDocHoldMap.IsUncertain(new PandaDocRejectedException("local")),
            "an oversized answer after the send is sent, carries its status, and is uncertain; a local refusal is not");
    }

    // Review 9: a lookup hit never frees another flight's live reservation.
    private static void FoundKeepsReservation(Action<bool, string> check)
    {
        var map = PandaDocHoldMap.For("test-found-reserved", "credential-found-reserved");
        map.UseLimits(2, TimeSpan.FromMinutes(1));
        var first = map.TryReserve("token-a", out _);
        map.RememberFound("token-a", new DocumentCreateResponse { Id = "doc-a" });
        var second = map.TryReserve("token-b", out _);
        var third = map.TryReserve("token-c", out _);
        map.Release("token-a");
        map.Release("token-b");
        check(first == PandaDocHoldReserve.Reserved && second == PandaDocHoldReserve.Reserved && third == PandaDocHoldReserve.Full,
            "a lookup hit for a token another flight is still creating keeps that reservation, so hold capacity is not overshot");
    }

    // Review 5: a full hold map is busy (retryable), and an oversized 5xx answer is still outage evidence.
    private static async Task PassFive(Action<bool, string> check)
    {
        var options = Quiet();
        options.CreateHoldCapacity = 1;
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                return Task.FromResult(Json(HttpStatusCode.Created, "{\"id\":\"doc-full\"}"));
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        const string auth = "API-Key hold-full-key";
        using (var http = Http(options, router, auth))
        using (var client = new PandaDocClient(http, options))
        {
            var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, PandaDocRateGate.Tenant(Probe(auth)));
            holds.TryReserve("token-occupying", out _);
            Exception? full = null;
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "f" } }, "token-full-other");
            }
            catch (Exception ex)
            {
                full = ex;
            }

            holds.Release("token-occupying");
            check(full is PandaDocBusyException { IsRetryable: true } busy && busy.Outcome.Sent == false && router.Posts == 0,
                "a full create hold map is busy and retryable, and nothing is sent");
        }

        var outage = Quiet();
        outage.MaxResponseBufferBytes = 16;
        outage.MaxErrorBodyBytes = 16;
        outage.CircuitFailureThreshold = 1;
        outage.CircuitBreakDuration = TimeSpan.FromSeconds(30);
        var big = new Router
        {
            Route = (_, _) =>
            {
                var content = new StreamContent(new CountingStream(100));
                content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = content });
            }
        };

        const string bigAuth = "API-Key oversized-502";
        using var bigHttp = Http(outage, big, bigAuth);
        try
        {
            using var _ = await bigHttp.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send") { Content = JsonBody("{}") });
        }
        catch (Exception)
        {
        }

        check(PandaDocRateGate.Shared(Probe(bigAuth)).IsPaused(1, outage.CircuitBreakDuration, out _), "an oversized 5xx answer still counts as an outage");
    }

    // 11: DNS, connect, and TLS failures mean nothing was sent.
    private static async Task ConnectFailures(Action<bool, string> check)
    {
        check(!PandaDocHoldMap.IsUncertain(new HttpRequestException(HttpRequestError.ConnectionError, "refused"))
            && !PandaDocHoldMap.IsUncertain(new HttpRequestException(HttpRequestError.NameResolutionError, "dns"))
            && !PandaDocHoldMap.IsUncertain(new HttpRequestException(HttpRequestError.SecureConnectionError, "tls"))
            && PandaDocHoldMap.IsUncertain(new HttpRequestException(HttpRequestError.ResponseEnded, "ended"))
            && PandaDocHoldMap.IsUncertain(new HttpRequestException("unknown")), "only a failure before the connection is certain to be unsent");

        var options = Quiet();
        var router = new Router();
        router.Route = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                router.Posts++;
                throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");
            }

            return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
        };

        using var http = Http(options, router, "API-Key connect-refused");
        using var client = new PandaDocClient(http, options);
        for (var round = 0; round < 2; round++)
        {
            try
            {
                await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Refused" } }, "token-refused");
            }
            catch (HttpRequestException)
            {
            }
        }

        check(router.Posts == 2, "a refused connection releases the create token so the next call sends");
    }

    // 12: behaviour numbers are options checked by Validate.
    private static async Task NamedSettings(Action<bool, string> check)
    {
        var jitter = Quiet();
        jitter.RateLimitJitterFactor = 2;
        var errorBody = Quiet();
        errorBody.MaxErrorBodyBytes = 0;
        var busyAfter = Quiet();
        busyAfter.BusyRetryAfter = TimeSpan.Zero;
        var lease = Quiet();
        lease.CircuitProbeLease = TimeSpan.Zero;
        var environment = Quiet();
        environment.Environment = (PandaDocEnvironment)99;
        check(Throws<ArgumentOutOfRangeException>(jitter.Validate) && Throws<ArgumentOutOfRangeException>(errorBody.Validate) && Throws<ArgumentOutOfRangeException>(busyAfter.Validate)
            && Throws<ArgumentOutOfRangeException>(lease.Validate) && Throws<ArgumentOutOfRangeException>(environment.Validate), "resilience settings and Environment are checked in Validate");

        var options = Quiet();
        options.MaxInFlight = 1;
        options.MaxQueuedRequests = 0;
        options.BusyRetryAfter = TimeSpan.FromSeconds(7);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new Router
        {
            Route = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Json(HttpStatusCode.OK, "{}");
            }
        };

        using var http = Http(options, router, "API-Key busy-after");
        var first = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Exception? busy = null;
        try
        {
            using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        }
        catch (Exception ex)
        {
            busy = ex;
        }

        release.TrySetResult();
        using (await first)
        {
        }

        check(busy is PandaDocBusyException { RetryAfter.TotalSeconds: 7 }, "a full pipeline reports BusyRetryAfter");
    }

    // 13: the public classifier and the handler agree on a whitespace class.
    private static void WhitespaceRule(Action<bool, string> check)
    {
        var options = Quiet();
        options.Rules.Add(new PandaDocRetryRule { Path = "/public/v1/documents", RetryClass = " " });
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        check(PandaDocRetryClassifier.Classify(request, options) == PandaDocRetryClass.Read, "a rule with a whitespace class is skipped by the public classifier");
    }

    // 14: one activity per logical call, seconds histograms, and public names.
    private static async Task Telemetry(Action<bool, string> check)
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PandaDocTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (stopped)
                {
                    stopped.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var seconds = new List<double>();
        string? unit = null;
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PandaDocTelemetry.MeterName && instrument.Name == "pandadoc.client.call.duration")
            {
                unit = instrument.Unit;
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>((_, value, _, _) =>
        {
            lock (seconds)
            {
                seconds.Add(value);
            }
        });
        meters.Start();

        var options = Quiet();
        var router = new Router { Route = (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}")) };
        using (var http = Http(options, router, "API-Key telemetry-secret"))
        using (PandaDocCall.Enter("GET", "/public/v1/documents"))
        using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents?count=1&q=private")))
        {
        }

        Activity? span;
        lock (stopped)
        {
            span = stopped.LastOrDefault();
        }

        var leaked = span != null && span.TagObjects.Any(tag => tag.Value is string text && (text.Contains("count=", StringComparison.Ordinal) || text.Contains("private", StringComparison.Ordinal) || text.Contains("telemetry-secret", StringComparison.Ordinal)));
        check(span != null && span.Kind == ActivityKind.Client
            && (string?)span.GetTagItem("http.request.method") == "GET"
            && (string?)span.GetTagItem("url.template") == "/public/v1/documents"
            && span.GetTagItem("http.response.status_code") is 200
            && span.GetTagItem("pandadoc.attempts") is 1
            && span.GetTagItem("pandadoc.bucket") is string
            && !leaked, "one client activity per call carries method, template, status, attempts, and bucket without the query or key");
        check(unit == "s" && seconds.Count > 0 && seconds.All(value => value >= 0 && value < 60) && PandaDocMetrics.MeterName == PandaDocTelemetry.MeterName, "call duration is recorded in seconds on the public meter name");
    }

    // 15: idle shared entries are dropped; leased or busy ones are kept.
    private static async Task Eviction(Action<bool, string> check)
    {
        var probe = Probe("Bearer evict-token-one");
        var gate = PandaDocRateGate.Shared(probe);
        static long Later() => Environment.TickCount64 + PandaDocRateGate.SharedIdleEvictAfterMs + 1000;
        var keptWhileRecent = !PandaDocRateGate.EvictIfIdle(probe, Environment.TickCount64);
        var lease = PandaDocRateGate.RetainShared(probe);
        var keptWhileLeased = !PandaDocRateGate.EvictIfIdle(probe, Later());
        lease.Dispose();
        lease.Dispose();
        var dropped = PandaDocRateGate.EvictIfIdle(probe, Later()) && !PandaDocRateGate.IsShared(probe);
        var fresh = PandaDocRateGate.Shared(probe);
        check(keptWhileRecent && keptWhileLeased && dropped && !ReferenceEquals(gate, fresh), "an idle shared gate is dropped once its lease is released");

        var openProbe = Probe("Bearer evict-token-open");
        var open = PandaDocRateGate.Shared(openProbe);
        open.RecordFailure(1, TimeSpan.FromHours(1));
        var busyProbe = Probe("Bearer evict-token-busy");
        var busy = PandaDocRateGate.Shared(busyProbe);
        busy.UseLimits(2, 2);
        await busy.AcquireSocketAsync(TimeSpan.Zero, CancellationToken.None);
        var openKept = !PandaDocRateGate.EvictIfIdle(openProbe, Later());
        var busyKept = !PandaDocRateGate.EvictIfIdle(busyProbe, Later());
        busy.ReleaseSocket();
        check(openKept && busyKept && PandaDocRateGate.EvictIfIdle(busyProbe, Later()), "a gate with an open circuit or a call in flight is kept");

        const string credential = "evict-hold-credential";
        var holds = PandaDocHoldMap.For(PandaDocSharedLease.CreateScope, credential);
        holds.UseLimits(4, TimeSpan.FromHours(1));
        holds.TryReserve("token-evict", out _);
        holds.Hold("token-evict", new PandaDocTimeoutException("held", true));
        var holdKept = !PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.CreateScope, credential, Later());
        holds.Release("token-evict");
        var holdDropped = PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.CreateScope, credential, Later()) && !PandaDocHoldMap.Contains(PandaDocSharedLease.CreateScope, credential);
        check(holdKept && holdDropped, "a hold map is kept while it holds a call and dropped when empty and idle");

        var sharedProbe = Probe("Bearer evict-token-client");
        var clientLease = PandaDocSharedLease.Acquire(sharedProbe);
        var sharedCredential = PandaDocRateGate.Tenant(sharedProbe);
        var leasedKept = !PandaDocRateGate.EvictIfIdle(sharedProbe, Later()) && !PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.SendScope, sharedCredential, Later());
        clientLease.Dispose();
        check(leasedKept && PandaDocRateGate.EvictIfIdle(sharedProbe, Later()) && PandaDocHoldMap.EvictIfIdle(PandaDocSharedLease.SendScope, sharedCredential, Later()), "a client lease keeps the gate and hold maps until it is disposed");
    }

    private static PandaDocClientOptions Quiet()
    {
        var options = PandaDocClientOptions.CreateDefault();
        options.RequestsPerMinuteOverride = 100000;
        options.RateLimitRetries = 0;
        options.RateLimitDelay = TimeSpan.FromMilliseconds(1);
        options.CircuitFailureThreshold = 0;
        foreach (var policy in options.Policies.Values)
        {
            policy.BaseDelay = TimeSpan.Zero;
            policy.MaxDelay = TimeSpan.Zero;
            policy.JitterFactor = 0;
        }

        return options;
    }

    private static HttpClient Http(PandaDocClientOptions options, HttpMessageHandler inner, string authorization)
    {
        var http = new HttpClient(new PandaDocResilienceHandler(options, inner)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        return http;
    }

    private static async Task<(int Calls, int Status, Exception? Error)> Script(PandaDocClientOptions options, string authorization, HttpMethod method, params int[] statuses)
    {
        var router = new Router();
        router.Route = (_, _) => Task.FromResult(Json((HttpStatusCode)statuses[Math.Min(router.Calls - 1, statuses.Length - 1)], "{}"));
        using var http = Http(options, router, authorization);
        try
        {
            var request = new HttpRequestMessage(method, "https://api.pandadoc.com/public/v1/documents" + (method == HttpMethod.Post ? "/doc/send" : ""));
            if (method == HttpMethod.Post)
            {
                request.Content = JsonBody("{}");
            }

            using var response = await http.SendAsync(request);
            return (router.Calls, (int)response.StatusCode, null);
        }
        catch (Exception ex)
        {
            return (router.Calls, 0, ex);
        }
    }

    private static HttpRequestMessage Probe(string authorization)
    {
        var probe = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        probe.Headers.TryAddWithoutValidation("Authorization", authorization);
        return probe;
    }

    private static StringContent JsonBody(string json)
    {
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static HttpResponseMessage Limited(int retryAfterSeconds)
    {
        var response = Json((HttpStatusCode)429, "{}");
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return response;
    }

    private static bool Throws<T>(System.Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    private sealed class Router : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public int Posts { get; set; }

        public int Lists { get; set; }

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Route { get; set; } = (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Route(request, cancellationToken);
        }
    }

}
