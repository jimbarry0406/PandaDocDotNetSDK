using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PandaDocDotNetSDK;

static class SurfaceHardening
{

    public static async Task Run(Action<bool, string> check)
    {
        Construction(check);
        Registration(check);
        await Lifecycle(check);
        await Logging(check);
        Generated(check);
        FrozenCollections(check);
        await KeysetWalk(check);
        PassTwo(check);
        await GeneratedMethodMarks(check);
        await PassThree(check);
        await ReviewFour(check);
        await ReviewFive(check);
        await ReviewSix(check);
        await ReviewSeven(check);
        await ReviewEight(check);
        await ReviewNine(check);
    }

    private static bool SentGetFailure(Exception? ex)
    {
        return ex is PandaDocApiException { StatusCode: 200, Response: null, Outcome.Sent: true, Outcome.Kind: PandaDocOutcomeKind.Other }
            && ex.Data[PandaDocOutcome.MethodKey] as string == "GET";
    }

    private static readonly Guid LowId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid HighId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000000");

    private static async Task<(PandaDocWebhookSubscription? Result, Exception? Failure)> EnsureOn(SharedSubscriptionServer server, string apiKey, PandaDocClientOptions options)
    {
        using var client = Owned(apiKey, options, server);
        try
        {
            return (await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl)), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    private static string Sign(string key, byte[] body)
    {
        return Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), body)).ToLowerInvariant();
    }

    private sealed class SlowList : DelegatingHandler
    {
        public SlowList(HttpMessageHandler inner) : base(inner) { }
        public int Delayed;
        public bool Fail;
        public int Gets;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref Gets);
                if (Fail) throw new HttpRequestException("list down");
                if (Interlocked.Exchange(ref Delayed, 1) == 0) await Task.Delay(500, ct);
            }

            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>Records the ambient lane, correlation id, and activity each subscription list runs under, and can fail lists locally.</summary>
    private sealed class ListWitness : DelegatingHandler
    {
        public ListWitness(HttpMessageHandler inner) : base(inner) { }
        public bool? SawBackground;
        public string? SawCorrelation;
        public System.Diagnostics.Activity? SawActivity;
        public TaskCompletionSource? Block;
        public TaskCompletionSource Blocked { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Query.Contains("block", StringComparison.Ordinal))
            {
                Blocked.TrySetResult();
                await Block!.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }

            if (request.Method == HttpMethod.Get)
            {
                SawBackground = PandaDocLane.IsBackground;
                SawCorrelation = PandaDocCorrelation.Current;
                SawActivity = System.Diagnostics.Activity.Current;
            }

            return await base.SendAsync(request, ct);
        }
    }

    private static async Task ReviewNine(Action<bool, string> check)
    {
        var body = Encoding.UTF8.GetBytes("[{\"event\":\"document_state_changed\"}]");

        // Finding 1: a background-lane caller's mismatch must not run the shared list in its lane, correlation, or activity.
        var lane = new SharedSubscriptionServer(racers: 0);
        lane.Seed(HighId.ToString(), SharedSubscriptionServer.HookUrl, "key-high");
        var laneWitness = new ListWitness(lane);
        var laneOptions = Fast();
        laneOptions.MaxInFlight = 2;
        laneOptions.InteractiveReserve = 2;
        using (var client = Owned("surface-nine-lane-key", laneOptions, laneWitness))
        {
            var mine = await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            var keys = new PandaDocWebhookKeyRing(client, mine);
            lane.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
            lane.Remove(HighId);
            bool healed = false;
            Exception? failure = null;
            using (var source = new System.Diagnostics.ActivitySource("surface-nine"))
            using (var listener = new System.Diagnostics.ActivityListener { ShouldListenTo = s => s.Name == "surface-nine", Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData })
            {
                System.Diagnostics.ActivitySource.AddActivityListener(listener);
                using var activity = source.StartActivity("caller");
                using (PandaDocLane.Background())
                using (PandaDocCorrelation.Begin("attacker-req"))
                {
                    try { healed = await keys.VerifyAsync(body, Sign("key-low", body)); } catch (Exception ex) { failure = ex; }
                }
            }

            check(failure == null && healed && keys.SubscriptionId == LowId && laneWitness.SawBackground == false
                && laneWitness.SawCorrelation == null && laneWitness.SawActivity == null,
                "a key ring's shared list runs in the interactive lane with no caller correlation or activity, even for a background caller");
        }

        // Finding 2: a local Busy (the single slot is taken, the list never sent, RetryAfter = MaxQueueWait) is held only for its RetryAfter.
        var busy = new SharedSubscriptionServer(racers: 0);
        busy.Seed(HighId.ToString(), SharedSubscriptionServer.HookUrl, "key-high");
        var busyWitness = new ListWitness(busy);
        var busyOptions = Fast();
        busyOptions.MaxInFlight = 1;
        busyOptions.InteractiveReserve = 0;
        busyOptions.MaxQueueWait = TimeSpan.FromMilliseconds(200);
        using (var client = Owned("surface-nine-busy-key", busyOptions, busyWitness))
        {
            var mine = await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            var keys = new PandaDocWebhookKeyRing(client, mine);
            busy.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
            busy.Remove(HighId);
            busyWitness.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = client.HttpClient.GetAsync("https://api.pandadoc.com/public/v1/documents?block=1");
            await busyWitness.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Exception? first = null;
            Exception? held = null;
            try { await keys.VerifyAsync(body, Sign("key-low", body)); } catch (Exception ex) { first = ex; }
            var listsAfterFirst = busy.Lists;
            try { await keys.VerifyAsync(body, Sign("key-low", body)); } catch (Exception ex) { held = ex; }
            var listsWhileHeld = busy.Lists;
            busyWitness.Block.TrySetResult();
            (await blocker).Dispose();
            await Task.Delay(300);
            Exception? after = null;
            var recovered = false;
            try { recovered = await keys.VerifyAsync(body, Sign("key-low", body)); } catch (Exception ex) { after = ex; }
            check(first is PandaDocBusyException { Outcome.Sent: false } && ReferenceEquals(first, held) && listsWhileHeld == listsAfterFirst,
                "a key ring still rethrows a local Busy list failure without listing again while its RetryAfter has not passed");
            check(after == null && recovered && keys.SubscriptionId == LowId,
                "a key ring lists again once a local Busy failure's RetryAfter passes, instead of holding it for the whole refresh interval");
        }

        // Finding 3: an inactive or differently addressed same-name subscription with a lower uuid is never adopted.
        var decoyId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var otherId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var decoy = new SharedSubscriptionServer(racers: 0);
        decoy.Seed(HighId.ToString(), SharedSubscriptionServer.HookUrl, "key-high");
        using (var client = Owned("surface-nine-decoy-key", Fast(), decoy))
        {
            var mine = await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            var keys = new PandaDocWebhookKeyRing(client, mine);
            decoy.Seed(decoyId.ToString(), SharedSubscriptionServer.HookUrl, "key-inactive");
            decoy.Deactivate(decoyId);
            decoy.Seed(otherId.ToString(), "https://debug.example.test/pandadoc", "key-debug");
            var forged = await keys.VerifyAsync(body, Sign("key-inactive", body));
            var kept = await keys.VerifyAsync(body, Sign("key-high", body));
            var found = await client.FindWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            check(!forged && kept && keys.SubscriptionId == HighId && found?.Id == HighId && found.SharedKey == "key-high" && decoy.Deletes == 0,
                "a key ring adopts only an active same-name subscription at its own URL, and keeps its key when a lower-uuid decoy is inactive or elsewhere");
        }

        // Finding 4: the key ring accepts the IPandaDocClient that DI hands out.
        var contract = typeof(PandaDocWebhookKeyRing).GetConstructors();
        check(contract.Length == 1 && contract[0].GetParameters()[0].ParameterType == typeof(IPandaDocClient)
            && typeof(IPandaDocClient).GetMethod(nameof(IPandaDocClient.FindWebhookSubscriptionAsync)) != null,
            "PandaDocWebhookKeyRing takes IPandaDocClient, which exposes FindWebhookSubscriptionAsync");
    }

    private static async Task ReviewEight(Action<bool, string> check)
    {
        var body = Encoding.UTF8.GetBytes("[{\"event\":\"document_state_changed\"}]");

        // Finding 1: a forged, well-formed signature on an aborted request must not cancel the shared list or use up the refresh interval.
        var ring = new SharedSubscriptionServer(racers: 0);
        ring.Seed(HighId.ToString(), SharedSubscriptionServer.HookUrl, "key-high");
        var slow = new SlowList(ring);
        using (var client = Owned("surface-eight-ring-key", Fast(), slow))
        {
            var mine = await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            slow.Delayed = 0;
            var keys = new PandaDocWebhookKeyRing(client, mine);
            ring.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
            ring.Remove(HighId);
            var listsBefore = ring.Lists;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            Exception? attack = null;
            try { await keys.VerifyAsync(body, Sign("key-forged", body), cts.Token); } catch (Exception ex) { attack = ex; }
            var legit = await keys.VerifyAsync(body, Sign("key-low", body));
            check(attack is OperationCanceledException && legit && keys.SubscriptionId == LowId && ring.Lists == listsBefore + 1,
                "a key ring's list survives an aborted forged request: the caller's cancel stops only its wait, and the real key is still read");
        }

        // Finding 1: a failed re-read is rethrown to every mismatch inside the interval, without listing again, instead of returning false.
        var down = new SharedSubscriptionServer(racers: 0);
        down.Seed(HighId.ToString(), SharedSubscriptionServer.HookUrl, "key-high");
        var failing = new SlowList(down) { Delayed = 1 };
        using (var client = Owned("surface-eight-down-key", Fast(), failing))
        {
            var mine = await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            var keys = new PandaDocWebhookKeyRing(client, mine);
            failing.Fail = true;
            Exception? first = null;
            Exception? second = null;
            try { await keys.VerifyAsync(body, Sign("key-other", body)); } catch (Exception ex) { first = ex; }
            var getsAfterFirst = failing.Gets;
            try { await keys.VerifyAsync(body, Sign("key-other", body)); } catch (Exception ex) { second = ex; }
            check(first is HttpRequestException && ReferenceEquals(first, second) && failing.Gets == getsAfterFirst,
                "a key ring rethrows its last failed re-read inside WebhookKeyRefreshInterval rather than reporting a bad signature, and does not list again");
        }
    }

    private static async Task ReviewSeven(Action<bool, string> check)
    {
        // Finding 1: replica C deleted our create (keeping a lower one) before our second list: return the survivor, never our deleted key.
        var deleted = new SharedSubscriptionServer(racers: 0);
        deleted.NextIds.Enqueue(HighId);
        deleted.AfterCreate = id =>
        {
            deleted.Remove(id);
            deleted.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
        };
        var gone = await EnsureOn(deleted, "surface-seven-deleted-key", Fast());
        check(gone.Failure == null && gone.Result?.Id == LowId && gone.Result.SharedKey == "key-low" && !gone.Result.Created,
            "ensure never returns its own create after another replica deleted it; it returns the survivor and its key");

        // Finding 1: the second list lags and shows only another replica's lower create: ours is read by id, reduced, and the survivor returned.
        var lagging = new SharedSubscriptionServer(racers: 0);
        lagging.NextIds.Enqueue(HighId);
        lagging.AfterCreate = id =>
        {
            lagging.Hide(id);
            lagging.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
        };
        var lag = await EnsureOn(lagging, "surface-seven-lag-key", Fast());
        var lagLeft = lagging.Snapshot();
        check(lag.Failure == null && lag.Result?.Id == LowId && lag.Result.SharedKey == "key-low" && lagLeft.Count == 1 && lagLeft[0].Id == LowId && lagging.Deletes == 1,
            "a second list that lags behind our own create still reduces to one subscription and returns the survivor's key");

        // Finding 1: our create was deleted and no survivor is visible yet: throw rather than return a dead key.
        var vanished = new SharedSubscriptionServer(racers: 0);
        vanished.AfterCreate = id => vanished.Remove(id);
        var none = await EnsureOn(vanished, "surface-seven-vanished-key", Fast());
        check(none.Result == null && none.Failure is PandaDocRejectedException,
            "ensure throws when its create was deleted and no survivor is visible, instead of returning a deleted key");

        // Finding 2a: after a create, ensure waits WebhookSubscriptionSettleDelay before listing again, so a concurrent create becomes visible.
        var settleOptions = Fast();
        settleOptions.WebhookSubscriptionSettleDelay = TimeSpan.FromMilliseconds(800);
        var settling = new SharedSubscriptionServer(racers: 0);
        settling.NextIds.Enqueue(HighId);
        settling.AfterCreate = _ =>
        {
            settling.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
            settling.Hide(LowId, TimeSpan.FromMilliseconds(200));
        };
        var settled = await EnsureOn(settling, "surface-seven-settle-key", settleOptions);
        var post = settling.Timeline.FindIndex(entry => entry.Method == HttpMethod.Post);
        var gap = post >= 0 && post + 1 < settling.Timeline.Count
            ? System.Diagnostics.Stopwatch.GetElapsedTime(settling.Timeline[post].At, settling.Timeline[post + 1].At)
            : TimeSpan.Zero;
        check(settled.Failure == null && settled.Result?.Id == LowId && settled.Result.SharedKey == "key-low" && settling.Snapshot().Count == 1
            && gap >= TimeSpan.FromMilliseconds(750),
            "ensure waits the settle delay after a create, then sees a concurrent create and converges on the survivor");
        check(PandaDocClientOptions.CreateDefault().WebhookSubscriptionSettleDelay == TimeSpan.FromSeconds(2)
            && PandaDocClientOptions.CreateDefault().WebhookKeyRefreshInterval == TimeSpan.FromMinutes(1),
            "the settle delay defaults to 2 seconds and the key refresh interval to 1 minute");
        check(ThrowsArgument(() => new PandaDocClientOptions { WebhookSubscriptionSettleDelay = TimeSpan.FromSeconds(-1) }.Validate())
            && ThrowsArgument(() => new PandaDocClientOptions { WebhookSubscriptionSettleDelay = PandaDocClientOptions.WebhookSubscriptionSettleDelayCeiling + TimeSpan.FromSeconds(1) }.Validate())
            && ThrowsArgument(() => new PandaDocClientOptions { WebhookKeyRefreshInterval = TimeSpan.Zero }.Validate())
            && ThrowsArgument(() => new PandaDocClientOptions { WebhookKeyRefreshInterval = PandaDocClientOptions.WebhookKeyRefreshIntervalCeiling + TimeSpan.FromSeconds(1) }.Validate()),
            "the settle delay and key refresh interval are range-checked by Validate()");

        // Finding 2b: a replica verifying with a duplicate's key that another replica deleted recovers the survivor's key on a mismatch.
        var ring = new SharedSubscriptionServer(racers: 0);
        ring.Seed(HighId.ToString(), SharedSubscriptionServer.HookUrl, "key-high");
        using (var client = Owned("surface-seven-ring-key", Fast(), ring))
        {
            var mine = await client.EnsureWebhookSubscriptionAsync("tracking", new Uri(SharedSubscriptionServer.HookUrl));
            var keys = new PandaDocWebhookKeyRing(client, mine);
            ring.Seed(LowId.ToString(), SharedSubscriptionServer.HookUrl, "key-low");
            ring.Remove(HighId);
            var body = Encoding.UTF8.GetBytes("[{\"event\":\"document_state_changed\"}]");
            var listsBefore = ring.Lists;
            var healed = await keys.VerifyAsync(body, Sign("key-low", body));
            var listsAfterHeal = ring.Lists;
            var forged = await keys.VerifyAsync(body, Sign("key-forged", body));
            var malformed = await keys.VerifyAsync(body, "not-a-signature");
            check(mine.SharedKey == "key-high" && !PandaDocWebhooks.SignatureMatches(mine.SharedKey!, body, Sign("key-low", body))
                && healed && keys.SubscriptionId == LowId && listsAfterHeal == listsBefore + 1,
                "a key ring re-reads the survivor's key when the deleted duplicate's key stops verifying");
            check(!forged && !malformed && ring.Lists == listsAfterHeal,
                "a key ring lists at most once per WebhookKeyRefreshInterval and never for a malformed signature");
        }

        // Finding 4: a capped webhook event walk carries the pinned bound as ResumeTo and keeps the original as the inner exception.
        var events = new RepeatingEventRouter();
        var eventOptions = Fast();
        eventOptions.WebhookEventPageSize = 2;
        eventOptions.WebhookEventMaxPages = 2;
        using (var client = Owned("surface-seven-resume-key", eventOptions, events))
        {
            var to = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            PandaDocPageLimitException? limit = null;
            try
            {
                await foreach (var _ in client.EnumerateWebhookEventsAsync(to.AddDays(-1), to))
                {
                }
            }
            catch (PandaDocPageLimitException ex)
            {
                limit = ex;
            }

            check(limit?.ResumeTo == to && limit.ResumePage == 3 && limit.InnerException is PandaDocPageLimitException,
                "a capped webhook event walk exposes ResumeTo and keeps the page-cap failure as the inner exception");
        }

        // Finding 5: a metadata key that would split the query throws when a walk is created, before enumeration.
        using (var client = Owned("surface-seven-metadata-key", Fast(), new FixedBody("{\"results\":[]}")))
        {
            var all = true;
            foreach (var bad in new[] { "a&b", "a=b", "a?b", "a#b", "a b", "a\rb", "a\nb" })
            {
                var metadata = new Dictionary<string, string> { [bad] = "x" };
                all &= ThrowsArgument(() => client.EnumerateDocumentChangesAsync(DateTimeOffset.UtcNow, metadata: metadata));
                all &= ThrowsArgument(() => client.EnumerateDocumentsAsync(new ListDocumentsInput(), metadata));
            }

            check(all, "change and list walks reject a metadata key with & = ? # space CR or LF when called");
        }

        // Finding 6: ParseDocumentList carries its own summary; DocumentListSettings does not carry it too.
        var xmlPath = Path.ChangeExtension(typeof(PandaDocClient).Assembly.Location, ".xml");
        var xml = File.Exists(xmlPath) ? System.Xml.Linq.XDocument.Load(xmlPath) : null;
        string Summary(string prefix) => xml?.Descendants("member").FirstOrDefault(member => ((string?)member.Attribute("name") ?? "").StartsWith(prefix, StringComparison.Ordinal))?.Value ?? "";
        check(Summary("M:PandaDocDotNetSDK.PandaDocClient.ParseDocumentList").Contains("Reads a 2xx document list body", StringComparison.Ordinal)
            && !Summary("F:PandaDocDotNetSDK.PandaDocClient.DocumentListSettings").Contains("Reads a 2xx document list body", StringComparison.Ordinal),
            "ParseDocumentList's summary is attached to ParseDocumentList, not to DocumentListSettings");
    }

    private static async Task ReviewSix(Action<bool, string> check)
    {
        // Finding 1: three replicas that each list no match and each create end with one subscription and one key.
        var server = new SharedSubscriptionServer(racers: 3);
        var hook = new Uri("https://hooks.example.test/pandadoc");
        var replicas = new List<PandaDocClient>();
        for (var i = 0; i < 3; i++)
        {
            replicas.Add(Owned("surface-replica-key-" + i, Fast(), server));
        }

        try
        {
            var results = await Task.WhenAll(replicas.ConvertAll(client => client.EnsureWebhookSubscriptionAsync("tracking", hook)));
            var survivor = server.Snapshot();
            check(survivor.Count == 1 && server.Creates == 3 && server.Deletes == 2
                && Array.TrueForAll(results, result => result.Id == survivor[0].Id && result.SharedKey == survivor[0].Key),
                "three replicas ensuring one name together keep one subscription (lowest uuid) and all return its key");
        }
        finally
        {
            foreach (var client in replicas)
            {
                client.Dispose();
            }
        }

        // Finding 1: identical same-name duplicates are reduced to the lowest uuid; differing ones still throw and delete nothing.
        var identical = new SharedSubscriptionServer(racers: 0);
        identical.Seed("bbbbbbbb-0000-0000-0000-000000000000", hook.AbsoluteUri, "key-b");
        identical.Seed("aaaaaaaa-0000-0000-0000-000000000000", hook.AbsoluteUri, "key-a");
        using (var client = Owned("surface-heal-key", Fast(), identical))
        {
            Exception? failure = null;
            PandaDocWebhookSubscription? healed = null;
            try
            {
                healed = await client.EnsureWebhookSubscriptionAsync("tracking", hook);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            var left = identical.Snapshot();
            check(failure == null && healed != null && healed.Id == Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000") && healed.SharedKey == "key-a"
                && left.Count == 1 && left[0].Id == healed.Id && identical.Creates == 0,
                "identical same-name subscriptions are reduced to the lowest uuid instead of throwing forever");
        }

        var differing = new SharedSubscriptionServer(racers: 0);
        differing.Seed("bbbbbbbb-0000-0000-0000-000000000000", hook.AbsoluteUri, "key-b");
        differing.Seed("aaaaaaaa-0000-0000-0000-000000000000", "https://hooks.example.test/other", "key-a");
        using (var client = Owned("surface-differ-key", Fast(), differing))
        {
            Exception? failure = null;
            try
            {
                await client.EnsureWebhookSubscriptionAsync("tracking", hook);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            check(failure is PandaDocRejectedException && differing.Snapshot().Count == 2 && differing.Deletes == 0 && differing.Creates == 0,
                "same-name subscriptions that differ still throw and nothing is deleted");
        }

        // Finding 3: a null 'to' is pinned for the whole walk, events are unique by uuid, and the cap message gives the bound.
        var events = new RepeatingEventRouter();
        var eventOptions = Fast();
        eventOptions.WebhookEventPageSize = 2;
        eventOptions.WebhookEventMaxPages = 2;
        using (var client = Owned("surface-event-pin-key", eventOptions, events))
        {
            var ids = new List<Guid>();
            PandaDocPageLimitException? limit = null;
            try
            {
                await foreach (var item in client.EnumerateWebhookEventsAsync(DateTimeOffset.UtcNow.AddDays(-1)))
                {
                    ids.Add(item.Uuid ?? Guid.Empty);
                }
            }
            catch (PandaDocPageLimitException ex)
            {
                limit = ex;
            }

            var bounds = events.ToValues;
            check(bounds.Count == 2 && !string.IsNullOrEmpty(bounds[0]) && bounds[0] == bounds[1],
                "a webhook event walk with no 'to' sends one pinned upper bound on every page");
            check(ids.Count == 3 && new HashSet<Guid>(ids).Count == 3,
                "a webhook event walk yields an event repeated across pages once");
            check(limit != null && limit.ResumePage == 3 && limit.Message.Contains(" to=", StringComparison.Ordinal),
                "a capped webhook event walk names the pinned 'to' to resume with");
        }

        // Finding 4: the document list read ignores a host's global JsonConvert.DefaultSettings.
        var previous = Newtonsoft.Json.JsonConvert.DefaultSettings;
        Newtonsoft.Json.JsonConvert.DefaultSettings = () => new Newtonsoft.Json.JsonSerializerSettings { MissingMemberHandling = Newtonsoft.Json.MissingMemberHandling.Error };
        try
        {
            using var client = Owned("surface-global-json-key", Fast(), new FixedBody("{\"results\":[{\"id\":\"a\",\"unknown_field\":1}],\"extra\":true}"));
            Exception? failure = null;
            DocumentListResponse? page = null;
            try
            {
                page = await client.ListDocumentsByMetadataAsync(new ListDocumentsInput(), new Dictionary<string, string> { ["customer"] = "acme" });
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            check(failure == null && page?.Results?.Count == 1,
                "a document list read ignores a strict global JsonConvert.DefaultSettings");
        }
        finally
        {
            Newtonsoft.Json.JsonConvert.DefaultSettings = previous;
        }

        // Finding 5: change-walk arguments throw at the call, and the token comes last on the new paged walks.
        using (var client = Owned("surface-eager-key", Fast(), new FixedBody("{\"results\":[]}")))
        {
            check(ThrowsArgument(() => client.EnumerateDocumentChangesAsync(DateTimeOffset.UtcNow, startPage: 0)),
                "a change walk rejects a startPage below 1 when called, before enumeration");
        }

        static bool TokenLast(System.Reflection.MethodInfo method)
        {
            var parameters = method.GetParameters();
            return parameters[^1].ParameterType == typeof(CancellationToken);
        }

        check(TokenLast(typeof(PandaDocClient).GetMethod(nameof(PandaDocClient.EnumerateWebhookEventsAsync))!)
            && TokenLast(typeof(IPandaDocClient).GetMethod(nameof(IPandaDocClient.EnumerateWebhookEventsAsync))!)
            && TokenLast(typeof(PandaDocPages).GetMethod(nameof(PandaDocPages.Enumerate))!),
            "the webhook event walk and PandaDocPages.Enumerate take the CancellationToken last");
    }

    private static async Task ReviewFive(Action<bool, string> check)
    {
        // Finding 1: a 2xx subscription list without items throws a sent GET failure and never creates a duplicate.
        foreach (var body in new[] { "{}", "{\"items\":null}" })
        {
            var router = new SubscriptionRouter(body);
            using var client = Owned("surface-subscription-key", Fast(), router);
            Exception? ensure = null;
            try
            {
                await client.EnsureWebhookSubscriptionAsync("tracking", new Uri("https://hooks.example.test/pandadoc"));
            }
            catch (Exception ex)
            {
                ensure = ex;
            }

            check(SentGetFailure(ensure) && router.Posts == 0 && router.Lists == 1,
                "ensure over a 2xx subscription list '" + body + "' throws a sent GET failure and creates nothing");
        }

        // Finding 2: a 2xx webhook event page without items throws instead of ending the walk as complete.
        using (var client = Owned("surface-events-key", Fast(), new FixedBody("{}")))
        {
            Exception? walk = null;
            var rows = 0;
            try
            {
                await foreach (var item in client.EnumerateWebhookEventsAsync(DateTimeOffset.UtcNow.AddDays(-1)))
                {
                    rows++;
                }
            }
            catch (Exception ex)
            {
                walk = ex;
            }

            check(rows == 0 && SentGetFailure(walk), "a webhook event walk over a 2xx page without items throws a sent GET failure");
        }

        // Finding 3: a non-JSON 2xx document list is a sent GET API failure with the parse error inside and no body.
        var marker = "list-json-secret";
        using (var client = Owned("surface-badjson-key", Fast(), new FixedBody("{not json " + marker)))
        {
            Exception? list = null;
            try
            {
                await client.ListDocumentsByMetadataAsync(new ListDocumentsInput(), new Dictionary<string, string> { ["customer"] = "acme" });
            }
            catch (Exception ex)
            {
                list = ex;
            }

            check(SentGetFailure(list) && list!.InnerException is Newtonsoft.Json.JsonException && !list.Message.Contains(marker, StringComparison.Ordinal),
                "a non-JSON 2xx document list throws a sent GET PandaDocApiException with the JSON error inside and no body");
        }

        // Finding 5: a capped webhook event walk resumes at startPage = ResumePage.
        var events = new WebhookEventRouter(5);
        var eventOptions = Fast();
        eventOptions.WebhookEventPageSize = 2;
        eventOptions.WebhookEventMaxPages = 2;
        using (var client = Owned("surface-event-resume-key", eventOptions, events))
        {
            var first = new List<Guid>();
            PandaDocPageLimitException? limit = null;
            try
            {
                await foreach (var item in client.EnumerateWebhookEventsAsync(DateTimeOffset.UtcNow.AddDays(-1)))
                {
                    first.Add(item.Uuid ?? Guid.Empty);
                }
            }
            catch (PandaDocPageLimitException ex)
            {
                limit = ex;
            }

            var rest = new List<Guid>();
            if (limit != null)
            {
                await foreach (var item in client.EnumerateWebhookEventsAsync(DateTimeOffset.UtcNow.AddDays(-1), startPage: limit.ResumePage))
                {
                    rest.Add(item.Uuid ?? Guid.Empty);
                }
            }

            check(limit?.ResumePage == 3 && first.Count == 4 && rest.Count == 1 && rest[0] == events.Ids[4] && !first.Contains(rest[0]),
                "a capped webhook event walk resumes at startPage = ResumePage");
            check(ThrowsArgument(() => client.EnumerateWebhookEventsAsync(DateTimeOffset.UtcNow, startPage: 0)),
                "a webhook event walk rejects a startPage below 1");
        }

        // Finding 6: one metadata page checks Count and Page before any HTTP.
        var counting = new QueryRouter();
        using (var client = Owned("surface-metadata-key", Fast(), counting))
        {
            var metadata = new Dictionary<string, string> { ["customer"] = "acme" };
            check(ThrowsArgument(() => client.ListDocumentsByMetadataAsync(new ListDocumentsInput { Count = 0 }, metadata))
                && ThrowsArgument(() => client.ListDocumentsByMetadataAsync(new ListDocumentsInput { Count = PandaDocClientOptions.DocumentListPageSizeLimit + 1 }, metadata))
                && ThrowsArgument(() => client.ListDocumentsByMetadataAsync(new ListDocumentsInput { Page = 0 }, metadata))
                && counting.Calls == 0,
                "a metadata list page rejects a Count outside the published limit and a Page below 1 before HTTP");
        }
    }

    private static async Task ReviewFour(Action<bool, string> check)
    {
        // Finding 1: a burst of 1000 rows inside two seconds walks in about the ideal number of pages.
        var burst = new BurstRouter(1000);
        var burstOptions = Fast();
        burstOptions.DocumentListPageSize = 100;
        burstOptions.DocumentListMaxPages = 50;
        burstOptions.SyncOverlap = TimeSpan.Zero;
        using (var client = Owned("surface-burst-key", burstOptions, burst))
        {
            var ids = new List<string>();
            try
            {
                await foreach (var item in client.EnumerateDocumentChangesAsync(BurstRouter.Start.AddMinutes(-1)))
                {
                    ids.Add(item.Id ?? "");
                }
            }
            catch (PandaDocPageLimitException)
            {
                ids.Clear();
            }

            var ideal = 1000 / 100 + 1;
            check(ids.Count == 1000 && new HashSet<string>(ids).Count == 1000 && burst.Calls <= ideal + 3,
                "a change walk through a dense burst fetches about the ideal page count and returns every row once");
        }

        // Finding 2: a plain walk orders by date_created, honors Count and Page, dedupes, and resumes from ResumePage.
        var shifting = new ShiftingRouter(250);
        using (var client = Owned("surface-stable-key", Fast(), shifting))
        {
            var seen = new HashSet<string>();
            await foreach (var item in client.EnumerateDocumentsAsync(new ListDocumentsInput { Count = 50 }))
            {
                seen.Add(item.Id ?? "");
            }

            check(seen.Count == 250 && shifting.Queries.TrueForAll(query => query.Contains("order_by=date_created", StringComparison.Ordinal) && query.Contains("count=50", StringComparison.Ordinal)),
                "a document walk with no order sends order_by=date_created and Count, so a status change mid-walk skips no row");
        }

        var capped = new ShiftingRouter(5);
        var cappedOptions = Fast();
        cappedOptions.DocumentListMaxPages = 2;
        using (var client = Owned("surface-resume-key", cappedOptions, capped))
        {
            var first = new List<string>();
            PandaDocPageLimitException? limit = null;
            try
            {
                await foreach (var item in client.EnumerateDocumentsAsync(new ListDocumentsInput { Count = 2 }))
                {
                    first.Add(item.Id ?? "");
                }
            }
            catch (PandaDocPageLimitException ex)
            {
                limit = ex;
            }

            var rest = new List<string>();
            if (limit != null)
            {
                await foreach (var item in client.EnumerateDocumentsAsync(new ListDocumentsInput { Count = 2, Page = limit.ResumePage }))
                {
                    rest.Add(item.Id ?? "");
                }
            }

            check(limit?.ResumePage == 3 && string.Join(",", first) == "d0,d1,d2,d3" && string.Join(",", rest) == "d4",
                "a capped document walk resumes at ListDocumentsInput.Page = ResumePage");
            check(ThrowsArgument(() => client.EnumerateDocumentsAsync(new ListDocumentsInput { Count = PandaDocClientOptions.DocumentListPageSizeLimit + 1 }))
                && ThrowsArgument(() => client.EnumerateDocumentsAsync(new ListDocumentsInput { Page = 0 })),
                "a document walk rejects a Count above the published limit and a Page below 1");
        }

        var repeat = new ShiftingRouter(4) { RepeatFirstOnPageTwo = true };
        using (var client = Owned("surface-dedupe-key", Fast(), repeat))
        {
            var ids = new List<string>();
            await foreach (var item in client.EnumerateDocumentsAsync(new ListDocumentsInput { Count = 2, OrderBy = DocumentOrderingFieldsEnum.Name }))
            {
                ids.Add(item.Id ?? "");
            }

            check(string.Join(",", ids) == "d0,d1,d3" && repeat.Queries.TrueForAll(query => query.Contains("order_by=name", StringComparison.Ordinal)),
                "a document walk keeps the caller's order and returns a repeated id once");
        }

        // Finding 3: a 2xx list body that is blank or has no results is an unreadable answer, not an empty page.
        foreach (var body in new[] { "", "{}", "null" })
        {
            using var client = Owned("surface-blank-key", Fast(), new FixedBody(body));
            Exception? walk = null;
            var rows = 0;
            try
            {
                await foreach (var item in client.EnumerateDocumentChangesAsync(DateTimeOffset.UtcNow.AddDays(-1)))
                {
                    rows++;
                }
            }
            catch (Exception ex)
            {
                walk = ex;
            }

            check(rows == 0 && walk is PandaDocApiException { StatusCode: 200, Outcome.Sent: true, Outcome.Kind: PandaDocOutcomeKind.Other }
                    && walk.Data[PandaDocOutcome.MethodKey] as string == "GET",
                "a change walk over a 2xx list body '" + body + "' throws a sent GET failure instead of finishing");
        }

        // Finding 4: a GET download whose body times out is retryable.
        var stalled = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NeverStream()),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents/doc-1/download")
        };
        using (var file = await PandaDocFile.CreateAsync(stalled, TimeSpan.FromMilliseconds(50), CancellationToken.None))
        {
            Exception? read = null;
            try
            {
                await file.Content.ReadExactlyAsync(new byte[16], CancellationToken.None);
            }
            catch (Exception ex)
            {
                read = ex;
            }

            check(read is PandaDocTimeoutException { Sent: true, IsRetryable: true }, "a GET download body timeout is retryable");
        }
    }

    private static async Task GeneratedMethodMarks(Action<bool, string> check)
    {
        var options = Fast();
        using var client = Owned("surface-method-key", options, new FixedStatus(HttpStatusCode.BadGateway));
        Exception? read = null;
        Exception? write = null;
        try
        {
            await client.GetDocumentStatusAsync("doc-x");
        }
        catch (Exception ex)
        {
            read = ex;
        }

        try
        {
            await client.CreateDocumentAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "x", TemplateUuid = "t" } });
        }
        catch (Exception ex)
        {
            write = ex;
        }

        check(read is PandaDocApiException { IsRetryable: true } && write is PandaDocApiException { IsRetryable: false },
            "a 502 on a generated read is retryable and on a generated create is not");
    }

    private static async Task PassThree(Action<bool, string> check)
    {
        using (var client = PandaDocClient.ForSandbox("surface-baseurl-key"))
        {
            check(ThrowsArgument(() => client.UseBaseUrl("http://plain.example.test/")),
                "UseBaseUrl rejects a plain-http root");
        }

        var unreadable = new PandaDocApiException("Could not deserialize the response body.", 201, "{}", new Dictionary<string, IEnumerable<string>>(), null);
        check(unreadable.Outcome.Kind == PandaDocOutcomeKind.Other && unreadable.Outcome.Sent == true && !unreadable.IsRetryable,
            "an unreadable 2xx is sent, not a success, and not retryable");

        var options = Fast();
        options.Policies[PandaDocRetryClass.Read].MaxAttempts = 1;
        options.Policies[PandaDocRetryClass.Read].AttemptTimeout = TimeSpan.FromMilliseconds(50);
        options.Policies[PandaDocRetryClass.Read].OverallTimeout = TimeSpan.FromMilliseconds(50);
        using var slow = Owned("surface-slow-get-key", options, new Stall());
        Exception? timedOut = null;
        try
        {
            await slow.GetDocumentStatusAsync("doc-slow");
        }
        catch (Exception ex)
        {
            timedOut = ex;
        }

        check(timedOut is PandaDocTimeoutException { Sent: true, IsRetryable: true }, "a sent GET that timed out is retryable because GET is idempotent");
    }

    private static bool ThrowsArgument(System.Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static void PassTwo(Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Policies:Read:RetryStatusCodes:0"] = "418",
            ["Policies:Read:JitterFactor"] = "NaN"
        }).Build();
        var bound = PandaDocClientOptions.CreateDefault();
        config.Bind(bound);
        check(bound.Policies[PandaDocRetryClass.Read].RetryStatusCodes.Contains(418) && bound.Policies[PandaDocRetryClass.Read].RetryStatusCodes.Contains(503),
            "configuration adds retry statuses to the defaults");
        try
        {
            bound.Validate();
            check(false, "a NaN jitter is rejected");
        }
        catch (ArgumentOutOfRangeException)
        {
            check(true, "a NaN jitter is rejected");
        }

        var registration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiKey"] = "surface-unresolved-registry",
            ["Environment"] = "Sandbox"
        }).Build();
        new ServiceCollection().AddPandaDocWorkspaces(registration);
        try
        {
            using var later = PandaDocClient.ForSandbox("surface-unresolved-registry", options => options.MaxInFlight = 2);
            check(later.Options.MaxInFlight == 2, "an unresolved registration leaves no per-key state behind");
        }
        catch (InvalidOperationException)
        {
            check(false, "an unresolved registration leaves no per-key state behind");
        }

        var insecure = PandaDocClientOptions.CreateDefault();
        insecure.BaseUrl = "http://api.example.test/";
        try
        {
            insecure.Validate();
            check(false, "a plain-http BaseUrl is rejected");
        }
        catch (ArgumentException)
        {
            check(true, "a plain-http BaseUrl is rejected");
        }

        var unknownMethod = new PandaDocApiException("m", 502, null, new Dictionary<string, IEnumerable<string>>(), null);
        var post = new PandaDocApiException("m", 502, null, new Dictionary<string, IEnumerable<string>>(), null);
        PandaDocOutcome.NoteMethod(post, "POST");
        check(!unknownMethod.IsRetryable && !post.IsRetryable, "a server error on a write or an unknown method is not retryable");
    }

    private static void FrozenCollections(Action<bool, string> check)
    {
        using var client = PandaDocClient.ForSandbox("surface-frozen-key");
        var policies = client.Options.Policies;
        check(Throws(() => policies[PandaDocRetryClass.Read].MaxAttempts = 0), "a frozen retry policy rejects changes");
        check(Throws(() => policies.Remove(PandaDocRetryClass.Download)), "frozen policies cannot be removed");
        check(Throws(() => policies[PandaDocRetryClass.Read].RetryStatusCodes.Add(418)), "frozen retry statuses are read-only");
        check(Throws(() => client.Options.Rules.Add(new PandaDocRetryRule { Path = "/x" })), "frozen rules cannot be added");

        var clone = client.Options.Clone();
        clone.Policies[PandaDocRetryClass.Read].MaxAttempts = 2;
        clone.Policies[PandaDocRetryClass.Read].RetryStatusCodes.Add(418);
        check(!clone.IsFrozen && client.Options.Policies[PandaDocRetryClass.Read].MaxAttempts != 2, "a clone of frozen options is editable and independent");

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Policies:Read:MaxAttempts"] = "9"
        }).Build();
        var bound = PandaDocClientOptions.CreateDefault();
        config.Bind(bound);
        check(bound.Policies.Count == PandaDocClientOptions.CreateDefault().Policies.Count && bound.Policies[PandaDocRetryClass.Read].MaxAttempts == 9,
            "configuration binds a policy whatever the key's case");

        var options = PandaDocClientOptions.CreateDefault();
        options.LoggerFactory = LoggerFactory.Create(_ => { });
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using var byo = new PandaDocClient(http, options);
            check(false, "a caller-built HttpClient rejects LoggerFactory");
        }
        catch (ArgumentException)
        {
            check(true, "a caller-built HttpClient rejects LoggerFactory");
        }
    }

    private static async Task KeysetWalk(Action<bool, string> check)
    {
        var router = new KeysetRouter();
        var options = Fast();
        options.DocumentListPageSize = 2;
        options.DocumentListMaxPages = 10;
        using var client = Owned("surface-keyset-key", options, router);
        var since = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var seen = new List<string>();
        await foreach (var item in client.EnumerateDocumentChangesAsync(since))
        {
            seen.Add(item.Id ?? "");
        }

        check(string.Join(",", seen) == "d1,d2,d3,d4,d5", "a change walk advances its lower bound and returns every row once");
        check(router.Queries.TrueForAll(query => query.Contains("order_by=date_modified", StringComparison.Ordinal))
            && router.Queries.TrueForAll(query => query.Contains("page=1", StringComparison.Ordinal)), "a change walk orders by date_modified and pages by keyset");
    }

    private static bool Throws(System.Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return true;
        }
    }

    private static void Construction(Action<bool, string> check)
    {
        using (var production = new PandaDocClient("surface-prod-key", PandaDocEnvironment.Production, options => options.QuotaShares = 1))
        {
            check(production.Options.Environment == PandaDocEnvironment.Production
                && production.Options.MaxInFlight == PandaDocClient.ProductionMaxInFlight
                && production.Options.InteractiveReserve == PandaDocClient.ProductionInteractiveReserve
                && production.Options.IsFrozen, "the environment constructor applies production limits and freezes them");
        }

        try
        {
            using var bad = new PandaDocClient("surface-bad-env", (PandaDocEnvironment)7);
            check(false, "an undefined environment is rejected");
        }
        catch (ArgumentOutOfRangeException)
        {
            check(true, "an undefined environment is rejected");
        }

        try
        {
            using var blank = new PandaDocClient(" ", PandaDocEnvironment.Sandbox);
            check(false, "a blank key is rejected by the environment constructor");
        }
        catch (ArgumentException)
        {
            check(true, "a blank key is rejected by the environment constructor");
        }

        var options = PandaDocClientOptions.CreateDefault();
        options.MaxStatusWait = TimeSpan.FromMinutes(1);
        try
        {
            options.Validate();
            check(false, "DraftReadyWait cannot exceed MaxStatusWait");
        }
        catch (ArgumentOutOfRangeException ex)
        {
            check(ex.ParamName == nameof(PandaDocClientOptions.DraftReadyWait), "DraftReadyWait cannot exceed MaxStatusWait");
        }
    }

    private static void Registration(Action<bool, string> check)
    {
        foreach (var environment in new[] { null, "", "Prod", "2", "Unspecified" })
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiKey"] = "surface-config-key",
                ["Environment"] = environment
            }).Build();
            var services = new ServiceCollection();
            try
            {
                services.AddPandaDocClient(config);
                check(false, "configuration without a valid environment is rejected (" + (environment ?? "missing") + ")");
            }
            catch (InvalidOperationException ex)
            {
                check(ex.Message.Contains("Sandbox or Production", StringComparison.Ordinal) && services.Count == 0, "configuration without a valid environment is rejected (" + (environment ?? "missing") + ")");
            }
        }

        var badOptions = new ServiceCollection();
        try
        {
            badOptions.AddPandaDocClient("surface-key", PandaDocEnvironment.Sandbox, options => options.MaxInFlight = 0);
            check(false, "invalid options fail at registration");
        }
        catch (ArgumentOutOfRangeException)
        {
            check(badOptions.Count == 0, "invalid options fail at registration");
        }

        var services2 = new ServiceCollection();
        var seen = 0;
        services2.AddSingleton(new Marker());
        services2.AddPandaDocClient("surface-di-key", PandaDocEnvironment.Production, (provider, options) =>
        {
            seen += provider.GetRequiredService<Marker>() != null ? 1 : 0;
            options.QuotaShares = 2;
        });
        using (var provider = services2.BuildServiceProvider())
        {
            var concrete = provider.GetRequiredService<PandaDocClient>();
            var contract = provider.GetRequiredService<IPandaDocClient>();
            var flow = provider.GetRequiredService<IPandaDocDocumentFlow>();
            check(ReferenceEquals(concrete, contract) && ReferenceEquals(concrete, flow) && seen == 1 && concrete.Options.QuotaShares == 2, "one client serves PandaDocClient, IPandaDocClient, and IPandaDocDocumentFlow, configured with services");
        }

        var twice = new ServiceCollection();
        twice.AddPandaDocClient("surface-twice", PandaDocEnvironment.Sandbox);
        try
        {
            twice.AddPandaDocClient("surface-twice", PandaDocEnvironment.Sandbox);
            check(false, "a second registration throws");
        }
        catch (InvalidOperationException)
        {
            check(twice.Count == 3, "a second registration throws and adds nothing");
        }
    }

    private static async Task Lifecycle(Action<bool, string> check)
    {
        var router = new LifecycleRouter();
        using var client = Owned("surface-life-key", Fast(), router);
        var draft = new PandaDocDocumentDraft { Name = "Order 1001", TemplateId = "tmpl-1" };
        draft.Recipients.Add(new PandaDocRecipientDraft { Email = "signer@example.test", Role = "Client" });
        var first = await client.CreateAndSendDocumentAsync(draft, "order-1001", new DocumentSendRequest { Subject = "Please sign" });
        check(first.DocumentId == "doc-life" && !first.AlreadySent && router.Posts == 1 && router.Sends == 1 && router.StatusPolls >= 2,
            "create and send waits for draft, then sends once");
        check(router.LastSendBody.Contains("Please sign", StringComparison.Ordinal), "the send request reaches PandaDoc");

        var again = await client.CreateAndSendDocumentAsync(draft, "order-1001");
        check(again.DocumentId == "doc-life" && again.AlreadySent && router.Posts == 1 && router.Sends == 1,
            "repeating create and send with the same token neither creates nor emails again");

        var view = await client.WaitForDocumentAsync("doc-life", DocumentStatusEnum.DocumentSent, TimeSpan.FromSeconds(30));
        check(view.Id == "doc-life" && view.StatusValue == DocumentStatusEnum.DocumentSent, "WaitForDocumentAsync returns the typed view");

        try
        {
            await client.CreateAndSendDocumentAsync(draft, "short");
            check(false, "a short token is rejected before HTTP");
        }
        catch (ArgumentException)
        {
            check(router.Posts == 1, "a short token is rejected before HTTP");
        }

        try
        {
            await client.CreateSigningLinkForEmailAsync("doc-life", " ");
            check(false, "a blank email is rejected");
        }
        catch (ArgumentException)
        {
            check(true, "a blank email is rejected");
        }

        try
        {
            await client.CreateSigningLinkForRecipientAsync("doc-life", "");
            check(false, "a blank recipient id is rejected");
        }
        catch (ArgumentException)
        {
            check(true, "a blank recipient id is rejected");
        }
    }

    private static async Task Logging(Action<bool, string> check)
    {
        var provider = new ListLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(provider));
        var options = Fast();
        var forwarded = 0;
        options.OnCall = _ => forwarded++;
        options.LoggerFactory = factory;
        var router = new LifecycleRouter();
        using var client = Owned("surface-log-key", options, router);
        await client.GetDocumentStatusAsync("doc-life");
        check(provider.Lines.Exists(line => line.Contains("GET /public/v1/documents/{document_id}", StringComparison.Ordinal) && line.Contains("Succeeded", StringComparison.Ordinal))
            && forwarded == 1, "a logger factory logs each call and still runs OnCall");
        check(!provider.Lines.Exists(line => line.Contains("surface-log-key", StringComparison.Ordinal)), "logs never contain the key");
        check(client.Options.LoggerFactory == null && client.Options.OnCall != null, "the frozen copy holds logging in its callbacks");
    }

    private static void Generated(Action<bool, string> check)
    {
        var type = typeof(PandaDocClient);
        check(type.GetMethod("GetDocumentAsync", new[] { typeof(string), typeof(CancellationToken) }) != null
            && type.GetMethod("GetDocumentStatusAsync", new[] { typeof(string), typeof(CancellationToken) }) != null
            && type.GetMethod("GetTemplateAsync", new[] { typeof(DetailsTemplateInput), typeof(CancellationToken) }) != null
            && type.GetMethod("DeleteDocumentAsync", new[] { typeof(string), typeof(CancellationToken) }) != null,
            "Get aliases and string-id overloads are generated");
        check(typeof(DocumentCreateRequest).GetProperty("TemplateUuid") != null && typeof(DocumentCreateRequest).GetProperty("Template_uuid") == null
            && Enum.IsDefined(typeof(DocumentStatusEnum), "DocumentCompleted"), "generated members are PascalCase");
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(new DocumentCreateRequest { TemplateUuid = "t" });
        check(json.Contains("\"template_uuid\":\"t\"", StringComparison.Ordinal), "PascalCase members keep their wire names");
        check(Newtonsoft.Json.JsonConvert.DeserializeObject<DocumentStatusResponse>("{\"status\":\"document.completed\"}") != null, "a status payload still parses");
    }

    private static PandaDocClientOptions Fast()
    {
        var options = PandaDocClientOptions.CreateDefault();
        options.Environment = PandaDocEnvironment.Production;
        options.RequestsPerMinuteOverride = 100000;
        options.CircuitFailureThreshold = 0;
        options.WebhookSubscriptionSettleDelay = TimeSpan.Zero;
        foreach (var policy in options.Policies.Values)
        {
            policy.BaseDelay = TimeSpan.Zero;
            policy.MaxDelay = TimeSpan.Zero;
            policy.JitterFactor = 0;
        }

        return options;
    }

    private static PandaDocClient Owned(string apiKey, PandaDocClientOptions options, HttpMessageHandler inner)
    {
        var sealedOptions = PandaDocClientOptions.Seal(options);
        var handler = new PandaDocResilienceHandler(sealedOptions, inner);
        var key = new PandaDocApiKey(apiKey);
        handler.ApiKey = key;
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        PandaDocApiKeys.Attach(http, key);
        return new PandaDocClient(http, sealedOptions);
    }

    private sealed class Marker
    {
    }

}

sealed class ListLoggerProvider : ILoggerProvider
{

    public List<string> Lines { get; } = new List<string>();

    public ILogger CreateLogger(string categoryName) => new ListLogger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class ListLogger : ILogger
    {

        private readonly ListLoggerProvider _owner;

        private readonly string _category;

        public ListLogger(ListLoggerProvider owner, string category)
        {
            _owner = owner;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_owner.Lines)
            {
                _owner.Lines.Add(_category + " " + logLevel + " " + formatter(state, exception));
            }
        }

    }

}

/// <summary>One document that moves uploaded, then draft, then sent when the send call arrives.</summary>
sealed class LifecycleRouter : HttpMessageHandler
{

    private string _status = "";

    private int _pollsSinceCreate;

    public int Posts { get; private set; }

    public int Sends { get; private set; }

    public int StatusPolls { get; private set; }

    public string LastSendBody { get; private set; } = "";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (request.Method == HttpMethod.Get && path == "/public/v1/documents")
        {
            var found = _status.Length > 0 && (request.RequestUri?.Query ?? "").Contains("metadata_sdk_request_id=order-1001", StringComparison.Ordinal);
            return Json(HttpStatusCode.OK, found ? "{\"results\":[{\"id\":\"doc-life\",\"name\":\"Order 1001\",\"status\":\"" + _status + "\"}]}" : "{\"results\":[]}");
        }

        if (request.Method == HttpMethod.Post && path == "/public/v1/documents")
        {
            Posts++;
            _status = "document.uploaded";
            _pollsSinceCreate = 0;
            return Json(HttpStatusCode.Created, "{\"id\":\"doc-life\",\"name\":\"Order 1001\",\"status\":\"document.uploaded\"}");
        }

        if (request.Method == HttpMethod.Post && path == "/public/v1/documents/doc-life/send")
        {
            Sends++;
            LastSendBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            _status = "document.sent";
            return Json(HttpStatusCode.OK, "{\"id\":\"doc-life\",\"status\":\"document.sent\"}");
        }

        if (request.Method == HttpMethod.Get && path == "/public/v1/documents/doc-life")
        {
            StatusPolls++;
            _pollsSinceCreate++;
            if (_status == "document.uploaded" && _pollsSinceCreate >= 2)
            {
                _status = "document.draft";
            }

            return Json(HttpStatusCode.OK, "{\"id\":\"doc-life\",\"name\":\"Order 1001\",\"status\":\"" + (_status.Length == 0 ? "document.draft" : _status) + "\"}");
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

}

/// <summary>Five documents modified one minute apart, served by modified_from in date order.</summary>
sealed class KeysetRouter : HttpMessageHandler
{

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    public List<string> Queries { get; } = new List<string>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = Uri.UnescapeDataString(request.RequestUri?.Query ?? "");
        Queries.Add(query);
        var from = DateTimeOffset.MinValue;
        var marker = "modified_from=";
        var at = query.IndexOf(marker, StringComparison.Ordinal);
        if (at >= 0)
        {
            var end = query.IndexOf('&', at);
            var text = end < 0 ? query[(at + marker.Length)..] : query[(at + marker.Length)..end];
            DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out from);
        }

        var rows = new List<string>();
        for (var index = 1; index <= 5; index++)
        {
            var modified = Start.AddMinutes(index);
            if (modified >= from && rows.Count < 2)
            {
                rows.Add("{\"id\":\"d" + index + "\",\"date_modified\":\"" + modified.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ") + "\"}");
            }
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"results\":[" + string.Join(",", rows) + "]}", Encoding.UTF8, "application/json")
        });
    }

}

sealed class FixedStatus : HttpMessageHandler
{

    private readonly HttpStatusCode _status;

    public FixedStatus(HttpStatusCode status)
    {
        _status = status;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }

}

sealed class Stall : HttpMessageHandler
{

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

}

/// <summary>Rows modified 1.5 ms apart from <see cref="Start"/>, served by modified_from to the second, date_modified order, and offset.</summary>
sealed class BurstRouter : HttpMessageHandler
{

    public static readonly DateTimeOffset Start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly int _rows;

    public BurstRouter(int rows)
    {
        _rows = rows;
    }

    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri?.Query ?? "");
        var from = DateTimeOffset.Parse(query["modified_from"]!, System.Globalization.CultureInfo.InvariantCulture);
        var count = int.Parse(query["count"]!, System.Globalization.CultureInfo.InvariantCulture);
        var page = int.Parse(query["page"]!, System.Globalization.CultureInfo.InvariantCulture);
        var rows = Enumerable.Range(0, _rows)
            .Select(index => (Id: "b" + index, Modified: Start.AddTicks(index * 15000L)))
            .Where(row => row.Modified >= from)
            .Skip((page - 1) * count)
            .Take(count)
            .Select(row => "{\"id\":\"" + row.Id + "\",\"date_modified\":\"" + row.Modified.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", System.Globalization.CultureInfo.InvariantCulture) + "\"}");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"results\":[" + string.Join(",", rows) + "]}", Encoding.UTF8, "application/json")
        });
    }

}

/// <summary>
/// Rows d0..dN with offset paging. Ordered by status change unless order_by=date_created or name; the second call moves d10's status change to the end,
/// as PandaDoc's default order does when a document changes status mid-walk.
/// </summary>
sealed class ShiftingRouter : HttpMessageHandler
{

    private readonly List<(string Id, int Created, int Changed)> _rows;

    public ShiftingRouter(int rows)
    {
        _rows = Enumerable.Range(0, rows).Select(index => ("d" + index, index, index)).ToList();
    }

    public bool RepeatFirstOnPageTwo { get; init; }

    public List<string> Queries { get; } = new List<string>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var raw = request.RequestUri?.Query ?? "";
        Queries.Add(Uri.UnescapeDataString(raw));
        if (Queries.Count == 2 && _rows.Count > 10)
        {
            _rows[10] = (_rows[10].Id, _rows[10].Created, int.MaxValue);
        }

        var query = System.Web.HttpUtility.ParseQueryString(raw);
        var count = int.Parse(query["count"]!, System.Globalization.CultureInfo.InvariantCulture);
        var page = int.Parse(query["page"]!, System.Globalization.CultureInfo.InvariantCulture);
        var order = query["order_by"];
        var sorted = order == "date_created" || order == "name" ? _rows.OrderBy(row => row.Created) : _rows.OrderBy(row => row.Changed);
        var ids = sorted.Skip((page - 1) * count).Take(count).Select(row => row.Id).ToList();
        if (RepeatFirstOnPageTwo && page == 2 && ids.Count > 0)
        {
            ids[0] = "d0";
        }

        var body = "{\"results\":[" + string.Join(",", ids.Select(id => "{\"id\":\"" + id + "\"}")) + "]}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
    }

}

sealed class SubscriptionRouter : HttpMessageHandler
{

    private readonly string _listBody;

    public SubscriptionRouter(string listBody)
    {
        _listBody = listBody;
    }

    public int Lists { get; private set; }

    public int Posts { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body;
        var status = HttpStatusCode.OK;
        if (request.Method == HttpMethod.Get)
        {
            Lists++;
            body = _listBody;
        }
        else
        {
            Posts++;
            status = HttpStatusCode.Created;
            body = "{\"uuid\":\"" + Guid.NewGuid() + "\",\"name\":\"tracking\",\"url\":\"https://hooks.example.test/pandadoc\",\"active\":true}";
        }

        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

}

sealed class WebhookEventRouter : HttpMessageHandler
{

    public WebhookEventRouter(int events)
    {
        for (var i = 0; i < events; i++)
        {
            Ids.Add(Guid.NewGuid());
        }
    }

    public List<Guid> Ids { get; } = new List<Guid>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri?.Query ?? "");
        var count = int.Parse(query["count"] ?? "10", System.Globalization.CultureInfo.InvariantCulture);
        var page = int.Parse(query["page"] ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        var items = new List<string>();
        for (var i = (page - 1) * count; i < Math.Min(Ids.Count, page * count); i++)
        {
            items.Add("{\"uuid\":\"" + Ids[i] + "\",\"type\":\"document_state_changed\",\"error\":\"TIMEOUT_ERROR\"}");
        }

        var body = "{\"items\":[" + string.Join(",", items) + "]}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

}

sealed class FixedBody : HttpMessageHandler
{

    private readonly string _body;

    public FixedBody(string body)
    {
        _body = body;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body, Encoding.UTF8, "application/json") });
    }

}

/// <summary>A body whose reads wait until cancelled.</summary>
sealed class NeverStream : Stream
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

/// <summary>
/// One PandaDoc account's webhook subscriptions shared by several clients. The first lists wait for each other, as do the creates.
/// A test interleaves another replica deterministically: <see cref="NextIds"/> fixes create ids, <see cref="AfterCreate"/> runs
/// before a create answers, <see cref="Hide"/> keeps an item out of lists (a lagging index) while a read by id still finds it,
/// and <see cref="Remove"/> deletes as another replica would.
/// </summary>
sealed class SharedSubscriptionServer : HttpMessageHandler
{

    public const string HookUrl = "https://hooks.example.test/pandadoc";

    private readonly object _gate = new object();
    private readonly List<(Guid Id, string Url, string Key)> _items = new List<(Guid Id, string Url, string Key)>();
    private readonly Dictionary<Guid, long?> _hidden = new Dictionary<Guid, long?>();
    private readonly int _racers;
    private readonly TaskCompletionSource _listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _lists;

    public SharedSubscriptionServer(int racers)
    {
        _racers = racers;
        if (racers == 0)
        {
            _listed.SetResult();
            _created.SetResult();
        }
    }

    public int Creates { get; private set; }

    public int Deletes { get; private set; }

    public int Lists => Volatile.Read(ref _lists);

    public int Reads { get; private set; }

    /// <summary>Ids the next creates get, in order; a new random id once empty.</summary>
    public Queue<Guid> NextIds { get; } = new Queue<Guid>();

    /// <summary>Runs with the new id after a create is stored and before it answers.</summary>
    public Action<Guid>? AfterCreate { get; set; }

    /// <summary>Stopwatch time of each create and each list, in order.</summary>
    public List<(HttpMethod Method, long At)> Timeline { get; } = new List<(HttpMethod Method, long At)>();

    private readonly HashSet<Guid> _inactive = new HashSet<Guid>();

    /// <summary>Marks an item inactive in lists and reads.</summary>
    public void Deactivate(Guid id)
    {
        lock (_gate)
        {
            _inactive.Add(id);
        }
    }

    public void Seed(string id, string url, string key)
    {
        lock (_gate)
        {
            _items.Add((Guid.Parse(id), url, key));
        }
    }

    /// <summary>Keeps an item out of lists: for good with no duration, otherwise until it has passed.</summary>
    public void Hide(Guid id, TimeSpan? duration = null)
    {
        lock (_gate)
        {
            _hidden[id] = duration == null ? null : System.Diagnostics.Stopwatch.GetTimestamp() + (long)(duration.Value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        }
    }

    /// <summary>Deletes an item as another replica would. Not counted in <see cref="Deletes"/>.</summary>
    public void Remove(Guid id)
    {
        lock (_gate)
        {
            _items.RemoveAll(item => item.Id == id);
        }
    }

    public List<(Guid Id, string Url, string Key)> Snapshot()
    {
        lock (_gate)
        {
            return new List<(Guid Id, string Url, string Key)>(_items);
        }
    }

    private string ListBody()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var visible = _items.FindAll(item => !_hidden.TryGetValue(item.Id, out var until) || (until != null && now >= until.Value));
        return "{\"items\":[" + string.Join(",", visible.ConvertAll(item => Item(item.Id, item.Url, item.Key, !_inactive.Contains(item.Id)))) + "]}";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var last = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
        if (request.Method == HttpMethod.Get && last != "webhook-subscriptions")
        {
            var wanted = Guid.Parse(last);
            lock (_gate)
            {
                Reads++;
                var found = _items.FindIndex(item => item.Id == wanted);
                return found < 0
                    ? Json(HttpStatusCode.NotFound, "{\"type\":\"not_found\"}")
                    : Json(HttpStatusCode.OK, Item(_items[found].Id, _items[found].Url, _items[found].Key, !_inactive.Contains(_items[found].Id)));
            }
        }

        if (request.Method == HttpMethod.Get)
        {
            int number;
            string body;
            lock (_gate)
            {
                number = ++_lists;
                Timeline.Add((HttpMethod.Get, System.Diagnostics.Stopwatch.GetTimestamp()));
                body = ListBody();
                if (number == _racers)
                {
                    _listed.TrySetResult();
                }
            }

            if (number > _racers)
            {
                // A second list sees every racer's create.
                await _created.Task.WaitAsync(cancellationToken);
                lock (_gate)
                {
                    body = ListBody();
                }
            }

            return Json(HttpStatusCode.OK, body);
        }

        if (request.Method == HttpMethod.Post)
        {
            await _listed.Task.WaitAsync(cancellationToken);
            Guid id;
            lock (_gate)
            {
                id = NextIds.Count > 0 ? NextIds.Dequeue() : Guid.NewGuid();
            }

            var key = "key-" + id.ToString("N");
            lock (_gate)
            {
                _items.Add((id, HookUrl, key));
                Timeline.Add((HttpMethod.Post, System.Diagnostics.Stopwatch.GetTimestamp()));
                Creates++;
                if (Creates == _racers)
                {
                    _created.TrySetResult();
                }
            }

            AfterCreate?.Invoke(id);
            return Json(HttpStatusCode.Created, Item(id, HookUrl, key));
        }

        if (request.Method == HttpMethod.Delete)
        {
            var id = Guid.Parse(last);
            lock (_gate)
            {
                var removed = _items.RemoveAll(item => item.Id == id);
                if (removed == 0)
                {
                    return Json(HttpStatusCode.NotFound, "{\"type\":\"not_found\"}");
                }

                Deletes++;
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return Json(HttpStatusCode.OK, "{}");
    }

    private static string Item(Guid id, string url, string key, bool active = true)
    {
        var triggers = string.Join(",", PandaDocWebhooks.TrackingTriggers.Select(Wire));
        var payload = string.Join(",", PandaDocWebhooks.TrackingPayload.Select(Wire));
        return "{\"uuid\":\"" + id + "\",\"name\":\"tracking\",\"url\":\"" + url + "\",\"active\":" + (active ? "true" : "false") + ",\"shared_key\":\"" + key + "\",\"triggers\":[" + triggers + "],\"payload\":[" + payload + "]}";
    }

    private static string Wire<T>(T value) where T : struct, Enum
    {
        return Newtonsoft.Json.JsonConvert.SerializeObject(value, new Newtonsoft.Json.Converters.StringEnumConverter());
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

}

/// <summary>Full pages of webhook events where page 2 repeats the last event of page 1, as a new delivery would shift it.</summary>
sealed class RepeatingEventRouter : HttpMessageHandler
{

    private readonly Guid[] _ids = { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

    public List<string?> ToValues { get; } = new List<string?>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri?.Query ?? "");
        lock (ToValues)
        {
            ToValues.Add(query["to"]);
        }

        var page = int.Parse(query["page"] ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        var pick = page == 1 ? new[] { _ids[0], _ids[1] } : new[] { _ids[1], _ids[2] };
        var items = Array.ConvertAll(pick, id => "{\"uuid\":\"" + id + "\",\"type\":\"document_state_changed\",\"error\":\"TIMEOUT_ERROR\"}");
        var body = "{\"items\":[" + string.Join(",", items) + "]}";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

}
