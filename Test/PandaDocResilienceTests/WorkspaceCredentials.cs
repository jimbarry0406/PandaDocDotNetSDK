using System.Diagnostics.Metrics;
using System.Reflection;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PandaDocDotNetSDK;

static class WorkspaceCredentials
{

    public static async Task Run(Action<bool, string> check)
    {
        await OneKeyGate(check);
        QuotaOwners(check);
        await BearerHold(check);
        AuthorizeUrl(check);
        Redirect(check);
        await Exchange(check);
        await RefreshFlight(check);
        await Replay401(check);
        await InvalidGrant(check);
        await EnsureBeforeHttp(check);
        await CreateRef(check);
        await SharedInFlight(check);
        await Provision(check);
        await KeyReplacement(check);
        await FailedDeliveries(check);
        await Meter(check);
        WorkspacesConfiguration(check);
        await SameCalls(check);
        await ConnectPaths(check);
        await InFlightSwap(check);
        await BearerSticks(check);
        await RoundTrip(check);
    }

    private static async Task OneKeyGate(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new HeaderLog();
        using var client = Owned("original-key-aaa", options, router);
        await client.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
        client.UseApiKey("replacement-key-bbb");
        await client.ListTemplatesAsync(new ListTemplatesInput { Count = 1, Page = 1 });
        var first = router.Authorizations.Count > 0 ? router.Authorizations[0] : "";
        var second = router.Authorizations.Count > 1 ? router.Authorizations[1] : "";
        check(first.EndsWith("original-key-aaa", StringComparison.Ordinal) && second.EndsWith("replacement-key-bbb", StringComparison.Ordinal), "UseApiKey changes the next Authorization");

        using var firstClient = PandaDocClient.ForSandbox("original-key-aaa");
        firstClient.UseApiKey("replacement-key-bbb");
        try
        {
            using var secondClient = PandaDocClient.ForSandbox("original-key-aaa", item => item.MaxInFlight = 7);
            check(false, "a second client with a different MaxInFlight throws");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(!ex.Message.Contains("original-key-aaa", StringComparison.Ordinal) && !ex.Message.Contains("replacement-key-bbb", StringComparison.Ordinal), "a limit mismatch does not contain the key");
        }
    }

    private static void QuotaOwners(Action<bool, string> check)
    {
        var left = Probe("owner-shared", "ws:left", "API-Key left-secret");
        var right = Probe("owner-shared", "ws:right", "API-Key right-secret");
        var other = Probe("owner-other", "ws:other", "API-Key other-secret");
        var shared = PandaDocRateGate.Shared(left);
        check(ReferenceEquals(shared, PandaDocRateGate.Shared(right)), "two API keys with the same quota owner share a gate");
        check(!ReferenceEquals(shared, PandaDocRateGate.Shared(other)), "different quota owners do not share a gate");
        try
        {
            shared.UseLimits(3, 1);
            shared.UseLimits(9, 1);
            check(false, "a shared owner rejects a second limit");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(!ex.Message.Contains("owner-shared", StringComparison.Ordinal) && !ex.Message.Contains("left-secret", StringComparison.Ordinal), "a limit mismatch does not contain the owner or the key");
        }
    }

    private static async Task BearerHold(Action<bool, string> check)
    {
        var router = new CreateScript();
        var options = Quiet();
        using var registry = Registry(options, router);
        var grant = Grant("ws:hold-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10));
        InstallOAuth(registry, "hold-ws", "Hold", grant);
        var client = registry.For("hold-ws");
        router.FailPost = true;
        try
        {
            await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Hold" } }, "token-hold-1");
            check(false, "an uncertain create is held");
        }
        catch (HttpRequestException)
        {
            check(router.Posts == 1, "an uncertain create is held");
        }

        client.Client.UseBearer("token-b");
        router.FailPost = false;
        try
        {
            await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Hold" } }, "token-hold-1");
            check(false, "a held create replays after the bearer changes");
        }
        catch (HttpRequestException)
        {
            check(router.Posts == 1, "a held create replays after the bearer changes");
        }

        var before = PandaDocRateGate.Shared(Probe("ws:hold-ws", "ws:hold-ws", "Bearer token-a"));
        var after = PandaDocRateGate.Shared(Probe("ws:hold-ws", "ws:hold-ws", "Bearer token-b"));
        check(ReferenceEquals(before, after), "a bearer refresh keeps the gate identity");
    }

    private static void AuthorizeUrl(Action<bool, string> check)
    {
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        var state = PandaDocOAuth.CreateState();
        var url = PandaDocOAuth.AuthorizeUrl(app, state).AbsoluteUri;
        check(url.Contains("response_type=code", StringComparison.Ordinal)
            && url.Contains("redirect_uri=" + Uri.EscapeDataString("https://app.example/callback"), StringComparison.Ordinal)
            && url.Contains("state=" + state, StringComparison.Ordinal)
            && !url.Contains("super-secret-value", StringComparison.Ordinal), "the authorize URL carries the code grant and not the secret");
        check(state.Length == 64, "OAuth state is 32 bytes of hex");
    }

    private static void Redirect(Action<bool, string> check)
    {
        var state = "abc123state";
        try
        {
            PandaDocOAuthCode.FromRedirect(new Uri("https://app.example/callback?code=one&state=other"), state);
            check(false, "a mismatched state is rejected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && !ex.Message.Contains("other", StringComparison.Ordinal) && !ex.Message.Contains("one", StringComparison.Ordinal), "a mismatched state is rejected");
        }

        try
        {
            PandaDocOAuthCode.FromRedirect(new Uri("https://app.example/callback?error=access_denied&error_description=nope-secret&state=" + state), state);
            check(false, "an access_denied redirect is rejected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.Contains("access_denied", StringComparison.Ordinal) && !ex.Message.Contains("nope-secret", StringComparison.Ordinal) && !ex.Message.Contains("error_description", StringComparison.Ordinal), "an access_denied redirect does not copy the query");
        }
    }

    private static async Task Exchange(Action<bool, string> check)
    {
        var script = new TokenScript();
        script.Body = "{\"access_token\":\"access-1\",\"refresh_token\":\"refresh-1\",\"token_type\":\"Bearer\",\"expires_in\":120}";
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, script);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        var store = new PandaDocMemoryTokenStore();
        var code = PandaDocOAuthCode.FromRedirect(new Uri("https://app.example/callback?code=the-code&state=state-1"), "state-1");
        var before = DateTimeOffset.UtcNow;
        var grant = await oauth.ExchangeAsync(app, code, "ws:oauth-ws", store);
        var after = DateTimeOffset.UtcNow;
        var form = HttpUtility.ParseQueryString(script.Bodies.Count == 0 ? "" : script.Bodies[0]);
        check(script.Authorizations.Count == 1 && script.Authorizations[0] == "" && form["grant_type"] == "authorization_code" && form["scope"] == "read write", "code exchange posts the form without Authorization");
        var stored = store.Read("ws:oauth-ws");
        var expiryOk = stored != null && stored.AccessExpiresAt >= before.AddSeconds(120) && stored.AccessExpiresAt <= after.AddSeconds(120);
        check(grant.AccessToken == "access-1" && stored != null && stored.RefreshToken == "refresh-1" && expiryOk, "a token response stores the access token, refresh token, and expiry");

        var scoped = new TokenScript { Body = script.Body };
        using var scopedOauth = new PandaDocOAuth(options, scoped);
        var scopedState = PandaDocOAuth.CreateState();
        PandaDocOAuth.AuthorizeUrl(app, scopedState, "read");
        var scopedCode = PandaDocOAuthCode.FromRedirect(new Uri("https://app.example/callback?code=the-code&state=" + scopedState), scopedState);
        await scopedOauth.ExchangeAsync(app, scopedCode, "ws:scope-ws", store);
        var scopedForm = HttpUtility.ParseQueryString(scoped.Bodies.Count == 0 ? "" : scoped.Bodies[0]);
        check(scopedForm["scope"] == "read", "a custom authorize scope is the scope that is exchanged");
    }

    private static async Task RefreshFlight(Action<bool, string> check)
    {
        var script = new TokenScript();
        script.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        script.BodiesInOrder.Add("{\"access_token\":\"access-2\",\"refresh_token\":\"refresh-2\",\"token_type\":\"Bearer\",\"expires_in\":30}");
        script.BodiesInOrder.Add("{\"access_token\":\"access-3\",\"token_type\":\"Bearer\",\"expires_in\":30}");
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, script);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:refresh-ws", Grant("ws:refresh-ws", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        var first = oauth.RefreshAsync(app, "ws:refresh-ws", store);
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (script.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        var second = oauth.RefreshAsync(app, "ws:refresh-ws", store);
        await Task.Delay(30);
        var callsWhileJoined = script.Calls;
        script.Hold.TrySetResult();
        await first;
        await second;
        script.Hold = null;
        await oauth.RefreshAsync(app, "ws:refresh-ws", store);
        var stored = store.Read("ws:refresh-ws");
        check(callsWhileJoined == 1 && script.Calls == 2 && stored != null && stored.RefreshToken == "refresh-2", "overlapping refreshes send one POST and a missing refresh token is kept");
    }

    private static async Task Replay401(Action<bool, string> check)
    {
        var router = new StatusScript401();
        var tokens = new TokenScript();
        tokens.Body = "{\"access_token\":\"token-b\",\"refresh_token\":\"refresh-b\",\"token_type\":\"Bearer\",\"expires_in\":600}";
        var options = Quiet();
        options.RequestsPerMinuteOverride = 2;
        using var oauth = new PandaDocOAuth(options, tokens);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var registry = Registry(options, router, oauth, app);
        InstallOAuth(registry, "replay-ws", "Replay", Grant("ws:replay-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        var client = registry.For("replay-ws");
        using var response = await client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var admission = client.Client.PeekAdmission(HttpMethod.Get, "/public/v1/documents");
        check(response.StatusCode == HttpStatusCode.OK && router.Calls == 2 && router.Authorizations.Count == 2 && router.Authorizations[0] == "Bearer token-a" && router.Authorizations[1] == "Bearer token-b" && tokens.Calls == 1 && admission.Delay > TimeSpan.Zero, "a 401 refreshes once, replays once, and counts a second gate hit");

        var againRouter = new StatusScript401 { AlwaysUnauthorized = true };
        var againTokens = new TokenScript { Body = "{\"access_token\":\"token-c\",\"refresh_token\":\"refresh-c\",\"token_type\":\"Bearer\",\"expires_in\":600}" };
        var againOptions = Quiet();
        using var againOauth = new PandaDocOAuth(againOptions, againTokens);
        var againApp = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var againRegistry = Registry(againOptions, againRouter, againOauth, againApp);
        InstallOAuth(againRegistry, "again-ws", "Again", Grant("ws:again-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        var againClient = againRegistry.For("again-ws");
        using var again = await againClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check(again.StatusCode == HttpStatusCode.Unauthorized && againRouter.Calls == 2 && againTokens.Calls == 1, "a second 401 is returned and does not refresh again");

        var bareRouter = new StatusScript401 { AlwaysUnauthorized = true };
        using var bareRegistry = Registry(Quiet(), bareRouter);
        InstallOAuth(bareRegistry, "bare-ws", "Bare", Grant("ws:bare-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        var bareClient = bareRegistry.For("bare-ws");
        using var bare = await bareClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check(bare.StatusCode == HttpStatusCode.Unauthorized && bareRouter.Calls == 1, "a bearer without OAuth returns the 401");
    }

    private static async Task InvalidGrant(Action<bool, string> check)
    {
        var router = new StatusScript401 { AlwaysUnauthorized = true };
        var tokens = new TokenScript { Status = HttpStatusCode.BadRequest, Body = "{\"error\":\"invalid_grant\",\"error_description\":\"leak-me\"}", Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var registry = Registry(options, router, oauth, app);
        InstallOAuth(registry, "grant-ws", "Grant", Grant("ws:grant-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        var client = registry.For("grant-ws");
        var first = client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (tokens.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        var second = client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        await Task.Delay(50);
        tokens.Hold?.TrySetResult();
        Exception? error = null;
        try
        {
            await first;
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Exception? other = null;
        try
        {
            await second;
        }
        catch (Exception ex)
        {
            other = ex;
        }

        var text = (error?.ToString() ?? "") + (other?.ToString() ?? "");
        check(error is PandaDocException && other is PandaDocException && text.Contains("invalid_grant", StringComparison.Ordinal) && !text.Contains("leak-me", StringComparison.Ordinal) && router.Calls == 2 && tokens.Calls == 1, "invalid_grant fails the waiters and does not replay");
    }

    private static async Task EnsureBeforeHttp(Action<bool, string> check)
    {
        var router = new HeaderLog();
        var options = Quiet();
        using var registry = Registry(options, router);
        registry.ConnectApiKey("ws-a", "A", "key-a");
        var client = registry.For("ws-a");
        var calls = router.Calls;
        try
        {
            client.Ensure(new PandaDocDocumentRef("ws-b", "doc-1"));
            check(false, "Ensure rejects another workspace");
        }
        catch (ArgumentException ex)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && ex.Message.Contains("ws-a", StringComparison.Ordinal) && ex.Message.Contains("ws-b", StringComparison.Ordinal) && router.Calls == calls, "Ensure rejects another workspace before HTTP");
        }
    }

    private static async Task CreateRef(Action<bool, string> check)
    {
        var router = new CreateScript();
        var options = Quiet();
        using var registry = Registry(options, router);
        registry.ConnectApiKey("ref-ws", "Ref", "key-ref");
        var client = registry.For("ref-ws");
        var created = await client.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-ref-01");
        check(created.Document.WorkspaceId == "ref-ws" && created.Document.DocumentId == "doc-1" && created.Response.Id == "doc-1", "create returns a document ref for that workspace");
    }

    private static async Task SharedInFlight(Action<bool, string> check)
    {
        var router = new HoldScript();
        var options = Quiet();
        options.MaxInFlight = 1;
        options.MaxQueuedRequests = 0;
        using var registry = Registry(options, router);
        registry.ConnectApiKey("busy-a", "A", "key-busy-a");
        registry.ConnectApiKey("busy-b", "B", "key-busy-b");
        var first = registry.For("busy-a");
        var second = registry.For("busy-b");
        var call = first.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (router.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        var seen = router.Calls;
        Exception? error = null;
        try
        {
            using var blocked = await second.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        }
        catch (Exception ex)
        {
            error = ex;
        }

        router.Release.TrySetResult();
        using var done = await call;
        check(error is PandaDocBusyException && router.Calls == seen, "two workspace clients share one in-flight cap");
    }

    private static async Task Provision(Action<bool, string> check)
    {
        var script = new ProvisionScript();
        var options = Quiet();
        options.Environment = PandaDocEnvironment.Sandbox;
        using var org = Org(options, script);
        using var registry = new PandaDocWorkspaces(org, options, new HeaderLog(), null, null, null);
        var result = await registry.ProvisionApiKeyAsync(new PandaDocWorkspaceProvision
        {
            Name = "North",
            ServiceUserEmail = "svc@example.test"
        });
        var joined = string.Join("\n", script.Paths);
        var bodies = string.Join("\n", script.Bodies);
        check(script.Paths.Count >= 3
            && script.Paths[0].EndsWith("/public/v1/workspaces", StringComparison.Ordinal)
            && script.Paths[1].Contains("/public/v1/users", StringComparison.Ordinal)
            && script.Paths[2].Contains("/api-keys", StringComparison.Ordinal)
            && script.Queries[1].Contains("notify_user=false", StringComparison.Ordinal)
            && bodies.Contains("\"role\":\"Admin\"", StringComparison.Ordinal)
            && bodies.Contains("\"user_id\":\"user-1\"", StringComparison.Ordinal)
            && result.Key == "secret-key-value"
            && result.WorkspaceId == "ws-new", "provision creates a workspace, an admin user, and a key");

        script.FailKey = true;
        script.Paths.Clear();
        Exception? error = null;
        try
        {
            await registry.ProvisionApiKeyAsync(new PandaDocWorkspaceProvision { Name = "South", ServiceUserEmail = "svc2@example.test" });
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var text = error?.ToString() ?? "";
        check(error is PandaDocException && text.Contains("ws-new", StringComparison.Ordinal) && !text.Contains("secret-key-value", StringComparison.Ordinal) && !joined.Contains("deactivate", StringComparison.Ordinal) && !string.Join("\n", script.Paths).Contains("deactivate", StringComparison.Ordinal), "a create-key failure names the workspace and does not deactivate");
    }

    private static async Task KeyReplacement(Action<bool, string> check)
    {
        var router = new HeaderLog();
        var options = Quiet();
        using var registry = Registry(options, router);
        registry.ConnectApiKey("swap-ws", "Swap", "key-old");
        var first = registry.For("swap-ws");
        using var one = await first.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        registry.ConnectApiKey("swap-ws", "Swap", "key-new");
        var second = registry.For("swap-ws");
        using var two = await second.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var before = PandaDocRateGate.Shared(Probe("ws:swap-ws", "ws:swap-ws", "API-Key key-old"));
        var after = PandaDocRateGate.Shared(Probe("ws:swap-ws", "ws:swap-ws", "API-Key key-new"));
        check(router.Authorizations.Count >= 2 && router.Authorizations[0] == "API-Key key-old" && router.Authorizations[^1] == "API-Key key-new" && ReferenceEquals(before, after), "a replaced API key is sent next and the credential id stays");
    }

    private static async Task FailedDeliveries(Action<bool, string> check)
    {
        var router = new DeliveryScript();
        var options = Quiet();
        options.WebhookEventPageSize = 2;
        using var registry = Registry(options, router);
        registry.ConnectApiKey("ws-b", "B", "key-b");
        registry.ConnectApiKey("ws-a", "A", "key-a");
        var seen = new List<string>();
        var walk = registry.EnumerateFailedDeliveriesAsync(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        await using var enumerator = walk.GetAsyncEnumerator();
        var move = enumerator.MoveNextAsync();
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!router.Entered.Task.IsCompleted && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        var secondBefore = router.SecondCalls;
        router.Release.TrySetResult();
        check(await move && secondBefore == 0, "the next workspace waits until the first page completes");
        if (enumerator.Current.Event != null)
        {
            seen.Add(enumerator.Current.WorkspaceId);
        }

        while (await enumerator.MoveNextAsync())
        {
            seen.Add(enumerator.Current.WorkspaceId);
        }

        check(seen.Count == 2 && seen[0] == "ws-a" && seen[1] == "ws-b" && router.SecondCalls == 1, "failed deliveries walk remembered workspaces in order");
    }

    private static async Task Meter(Action<bool, string> check)
    {
        var sawWorkspace = false;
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
                if (tag.Key == "workspace")
                {
                    sawWorkspace = true;
                }
            }
        });
        listener.Start();
        PandaDocCallNotice? notice = null;
        var options = Quiet();
        options.MeterWorkspaceTag = false;
        options.OnCall = seen => notice = seen;
        var router = new HeaderLog();
        using var registry = Registry(options, router);
        registry.ConnectApiKey("meter-ws", "Meter", "key-meter");
        var client = registry.For("meter-ws");
        using var response = await client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        listener.RecordObservableInstruments();
        check(notice != null && notice.WorkspaceId == "meter-ws" && !sawWorkspace, "the call notice carries the workspace id without a meter tag");
    }

    private static void WorkspacesConfiguration(Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiKey"] = "config-workspace-key",
            ["Environment"] = "Sandbox",
            ["WorkspaceCacheCapacity"] = "12"
        }).Build();
        var services = new ServiceCollection();
        services.AddPandaDocWorkspaces(config);
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<PandaDocWorkspaces>();
        check(registry.OAuth == null && registry.Organization.Options.WorkspaceCacheCapacity == 12, "API-key configuration skips OAuth");
        check(provider.GetService<IPandaDocClient>() == null && provider.GetService<PandaDocClient>() == null, "workspace configuration does not register a document client");

        var oauth = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiKey"] = "config-workspace-key",
            ["Environment"] = "Sandbox",
            ["OAuth:ClientId"] = "client-id",
            ["OAuth:ClientSecret"] = "super-secret-value",
            ["OAuth:RedirectUri"] = "https://app.example/callback"
        }).Build();
        var missingStore = new ServiceCollection();
        try
        {
            missingStore.AddPandaDocWorkspaces(oauth);
            check(false, "OAuth configuration without a token store is rejected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && !ex.Message.Contains("super-secret-value", StringComparison.Ordinal), "OAuth configuration without a token store is rejected");
        }

        var both = new ServiceCollection();
        both.AddPandaDocWorkspaces(config);
        try
        {
            both.AddPandaDocClient(config);
            check(false, "a client and a workspace registry cannot both be registered");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal), "a client and a workspace registry cannot both be registered");
        }

        using var bothProvider = both.BuildServiceProvider();
    }

    private static async Task SameCalls(Action<bool, string> check)
    {
        var keyRouter = new DocumentTail();
        using var keyRegistry = Registry(Quiet(), keyRouter);
        var key = keyRegistry.ConnectApiKey("ws-same", "SENTINEL-LABEL-XYZ", "key-same");
        check(keyRouter.Calls == 0 && key.Scheme == PandaDocCredentialScheme.ApiKey && key.UserId == null, "an API key connect does not send");
        await Tail(keyRegistry, "ws-same", "API-Key key-same", keyRouter, check, "an API key workspace");

        var bearerRouter = new DocumentTail();
        using var bearerRegistry = Registry(Quiet(), bearerRouter);
        bearerRegistry.TokenStore.Write("ws:ws-same", Grant("ws:ws-same", "token-same", "refresh-same", DateTimeOffset.UtcNow.AddDays(10)));
        var bearer = bearerRegistry.ConnectOAuth("ws-same", "SENTINEL-LABEL-XYZ", key.QuotaOwnerId);
        check(bearerRouter.Calls == 0 && bearer.Scheme == PandaDocCredentialScheme.Bearer, "a stored OAuth connect does not send");
        await Tail(bearerRegistry, "ws-same", "Bearer token-same", bearerRouter, check, "an OAuth workspace");

        var listed = keyRegistry.Connected();
        var dump = Dump(listed);
        check(listed.Count == 1 && listed[0].WorkspaceId == "ws-same" && listed[0].Name == "SENTINEL-LABEL-XYZ" && listed[0].Scheme == PandaDocCredentialScheme.ApiKey && !dump.Contains("key-same", StringComparison.Ordinal), "a connected API key is listed without the key");
        check(!Dump(bearerRegistry.Connected()).Contains("token-same", StringComparison.Ordinal), "a connected bearer is listed without the token");
        check(!keyRouter.HeaderDump.Contains("SENTINEL-LABEL-XYZ", StringComparison.Ordinal) && !bearerRouter.HeaderDump.Contains("SENTINEL-LABEL-XYZ", StringComparison.Ordinal), "a sentinel label is not sent");
    }

    private static async Task Tail(PandaDocWorkspaces registry, string workspaceId, string authorization, DocumentTail router, Action<bool, string> check, string label)
    {
        var documents = registry.For(workspaceId);
        IPandaDocClient asClient = documents.Client;
        IPandaDocDocumentFlow asFlow = documents.Client;
        IPandaDocWorkspaceFlow asWorkspace = documents;
        PandaDocClient asBase = documents.Client;
        var wire = await asFlow.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-tail-" + workspaceId);
        var created = await documents.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-tail-b-" + workspaceId);
        var viaWorkspace = await asWorkspace.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-tail-c-" + workspaceId);
        var viaBase = await asBase.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-tail-d-" + workspaceId);
        check(ReferenceEquals(asClient, documents.Client) && wire.Id == "doc-1" && viaBase.Id == "doc-1" && created.Document.WorkspaceId == workspaceId && created.Document.DocumentId == "doc-1" && viaWorkspace.Document.WorkspaceId == workspaceId, label + " create returns a ref from the workspace client and the wire response from the base");
        await documents.SendDocumentOnceAsync(created.Document, new SendDocumentInput { Body = new DocumentSendRequest() });
        var status = await documents.WaitUntilDocumentAsync(created.Document, DocumentStatusEnum.DocumentCompleted, TimeSpan.FromSeconds(30));
        using var file = await documents.DownloadDocumentStreamAsync(created.Document, new DownloadDocumentInput());
        var auths = string.Join(" ", router.Authorizations);
        check(status.Status == "document.completed" && file.StatusCode == 200 && router.Workspaces.TrueForAll(id => id == workspaceId) && auths.Length > 0 && auths.Replace(authorization, "", StringComparison.Ordinal).Trim().Length == 0, label + " uses the same send, wait, and download calls");
    }

    private static async Task ConnectPaths(Action<bool, string> check)
    {
        var options = Quiet();
        var router = new DocumentTail();
        var tokens = new TokenScript();
        tokens.Body = "{\"access_token\":\"access-bill\",\"refresh_token\":\"refresh-bill\",\"token_type\":\"Bearer\",\"expires_in\":120}";
        using var oauth = new PandaDocOAuth(options, tokens);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var registry = Registry(options, router, oauth, app);
        try
        {
            registry.Authorize(null!);
            check(false, "a null scope does not build a URL");
        }
        catch (ArgumentException)
        {
            check(tokens.Calls == 0 && router.Calls == 0, "a null scope does not build a URL");
        }

        var start = registry.Authorize();
        check(!start.Url.AbsoluteUri.Contains("super-secret-value", StringComparison.Ordinal), "the registry authorize URL omits the secret");
        try
        {
            await registry.CompleteAuthorizationAsync("Billing", "https://app.example/callback?code=abc&state=nope", start.State);
            check(false, "a mismatched state does not exchange");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(tokens.Calls == 0 && router.Calls == 0 && ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && !ex.Message.Contains("abc", StringComparison.Ordinal), "a mismatched state does not exchange");
        }

        router.MemberBody = "{\"user_id\":\"user-9\",\"workspace\":\"\"}";
        try
        {
            await registry.CompleteAuthorizationAsync("Billing", "https://app.example/callback?code=the-code&state=" + start.State, start.State);
            check(false, "a blank workspace removes the pending grant");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && registry.TokenStore.Read("pending:" + start.State) == null && !ex.Message.Contains("the-code", StringComparison.Ordinal), "a blank workspace removes the pending grant");
        }

        var failed = registry.Authorize();
        router.MemberStatus = HttpStatusCode.InternalServerError;
        router.MemberBody = "{\"detail\":\"no\"}";
        try
        {
            await registry.CompleteAuthorizationAsync("Billing", "https://app.example/callback?code=the-code&state=" + failed.State, failed.State);
            check(false, "a failed members call keeps the pending grant");
        }
        catch (PandaDocApiException ex)
        {
            check(registry.TokenStore.Read("pending:" + failed.State) != null && ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && !ex.Message.Contains("access-bill", StringComparison.Ordinal), "a failed members call keeps the pending grant");
        }

        var callsAfterFailure = tokens.Calls;
        router.MemberStatus = HttpStatusCode.OK;
        router.MemberBody = "{\"user_id\":\"user-9\",\"workspace\":\"ws-bill\"}";
        var recovered = await registry.RetryAuthorizationAsync("Billing", failed.State);
        check(recovered.WorkspaceId == "ws-bill" && recovered.UserId == "user-9" && recovered.QuotaOwnerId == "user-9" && recovered.Scheme == PandaDocCredentialScheme.Bearer && tokens.Calls == callsAfterFailure && registry.TokenStore.Read("ws:ws-bill") != null && registry.TokenStore.Read("pending:" + failed.State) == null, "retry finishes the pending grant without another exchange");

        var abandoned = registry.Authorize();
        router.MemberStatus = HttpStatusCode.InternalServerError;
        try
        {
            await registry.CompleteAuthorizationAsync("Billing", "https://app.example/callback?code=the-code&state=" + abandoned.State, abandoned.State);
        }
        catch (PandaDocApiException)
        {
        }

        check(registry.AbandonAuthorization(abandoned.State) && registry.TokenStore.Read("pending:" + abandoned.State) == null && !registry.AbandonAuthorization(abandoned.State), "abandon removes the pending grant");

        var client = registry.For(recovered.WorkspaceId);
        using var sent = await client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check(router.Authorizations.Contains("Bearer access-bill"), "the next document call uses the bearer");

        var store = registry.TokenStore;
        var secondRouter = new DocumentTail();
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var second = new PandaDocWorkspaces(org, options, secondRouter, oauth, app, store);
        var again = second.ConnectOAuth("ws-bill", "Billing", recovered.QuotaOwnerId);
        check(secondRouter.Calls == 0 && again.WorkspaceId == "ws-bill" && again.Scheme == PandaDocCredentialScheme.Bearer && second.Connected().Count == 1, "a new registry reconnects the stored workspace without sending");

        using var empty = Registry(Quiet(), new DocumentTail(), oauth, app);
        var before = empty.Connected().Count;
        try
        {
            empty.ConnectOAuth("missing-ws", "Missing");
            check(false, "a missing grant does not connect");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(before == 0 && empty.Connected().Count == 0 && ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && ex.Message.Contains("missing-ws", StringComparison.Ordinal), "a missing grant does not connect");
        }

        empty.TokenStore.Write("pending:state-1", Grant("pending:state-1", "token-pending", "refresh-pending", DateTimeOffset.UtcNow.AddDays(10)));
        try
        {
            empty.ConnectOAuth("state-1", "Pending");
            check(false, "a pending grant is not connected");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(empty.Connected().Count == 0, "a pending grant is not connected");
        }

        var listed = registry.Connected();
        var dump = Dump(listed);
        check(listed.Count == 1 && listed[0].Scheme == PandaDocCredentialScheme.Bearer && !dump.Contains("access-bill", StringComparison.Ordinal) && !dump.Contains("refresh-bill", StringComparison.Ordinal), "the connected list has no token");
        registry.ConnectApiKey("ws-key", "Keys", "key-listed");
        listed = registry.Connected();
        dump = Dump(listed);
        check(listed.Count == 2 && listed[0].WorkspaceId == "ws-bill" && listed[1].WorkspaceId == "ws-key" && listed[0].Scheme == PandaDocCredentialScheme.Bearer && listed[1].Scheme == PandaDocCredentialScheme.ApiKey && !dump.Contains("key-listed", StringComparison.Ordinal) && !dump.Contains("access-bill", StringComparison.Ordinal), "connected workspaces list both schemes and no secret");
    }

    private static async Task InFlightSwap(Action<bool, string> check)
    {
        var slow = new DocumentTail { HoldFirst = true };
        var options = Quiet();
        using var registry = Registry(options, slow);
        registry.TokenStore.Write("ws:swap-ws", Grant("ws:swap-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("swap-ws", "Swap");
        var client = registry.For("swap-ws");
        var call = client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (slow.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        registry.ConnectApiKey("swap-ws", "Swap", "key-next");
        slow.Release.TrySetResult();
        using var response = await call;
        check(response.StatusCode == HttpStatusCode.OK && slow.Authorizations.Count == 1 && slow.Authorizations[0] == "Bearer token-a", "an in-flight call keeps the authorization it started with");

        var router = new StatusScript401 { AlwaysUnauthorized = true };
        var tokens = new TokenScript { Body = "{\"access_token\":\"token-new\",\"refresh_token\":\"refresh-new\",\"token_type\":\"Bearer\",\"expires_in\":600}", Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oauth = new PandaDocOAuth(options, tokens);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var refreshing = Registry(options, router, oauth, app);
        refreshing.TokenStore.Write("ws:refresh-ws", Grant("ws:refresh-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        refreshing.ConnectOAuth("refresh-ws", "Refresh");
        var refreshingClient = refreshing.For("refresh-ws");
        var unauthorized = refreshingClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        started.Restart();
        while (tokens.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        refreshing.ConnectApiKey("refresh-ws", "Refresh", "key-held");
        tokens.Hold.TrySetResult();
        using var denied = await unauthorized;
        var stored = refreshing.TokenStore.Read("ws:refresh-ws");
        check(denied.StatusCode == HttpStatusCode.Unauthorized && router.Calls == 1 && router.Authorizations.Count == 1 && router.Authorizations[0] == "Bearer token-a" && stored != null && stored.AccessToken == "token-new" && stored.RefreshToken == "refresh-new", "a 401 does not replay as the new scheme and the store keeps the rotated grant");

        var dropRouter = new StatusScript401 { AlwaysUnauthorized = true };
        var dropTokens = new TokenScript { Body = "{\"access_token\":\"token-new\",\"refresh_token\":\"refresh-new\",\"token_type\":\"Bearer\",\"expires_in\":600}", Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var dropOauth = new PandaDocOAuth(options, dropTokens);
        var dropApp = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var droppingRegistry = Registry(options, dropRouter, dropOauth, dropApp);
        droppingRegistry.TokenStore.Write("ws:drop-ws", Grant("ws:drop-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        droppingRegistry.ConnectOAuth("drop-ws", "Drop");
        var droppingClient = droppingRegistry.For("drop-ws");
        var dropping = droppingClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        started.Restart();
        while (dropTokens.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        check(droppingRegistry.Disconnect("drop-ws"), "disconnect removes the workspace");
        dropTokens.Hold.TrySetResult();
        using var dropped = await dropping;
        try
        {
            droppingRegistry.For("drop-ws");
            check(false, "the next For throws after disconnect");
        }
        catch (KeyNotFoundException)
        {
            check(dropped.StatusCode == HttpStatusCode.Unauthorized && dropRouter.Calls == 1 && dropRouter.Authorizations.Count == 1 && dropRouter.Authorizations[0] == "Bearer token-a" && droppingRegistry.TokenStore.Read("ws:drop-ws") == null, "a refresh that finishes after disconnect does not write the grant back");
        }

        var keptRouter = new StatusScript401 { AlwaysUnauthorized = true };
        var keptTokens = new TokenScript { Body = "{\"access_token\":\"token-new\",\"refresh_token\":\"refresh-new\",\"token_type\":\"Bearer\",\"expires_in\":600}", Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var keptOauth = new PandaDocOAuth(options, keptTokens);
        var keptApp = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var keptRegistry = Registry(options, keptRouter, keptOauth, keptApp);
        keptRegistry.TokenStore.Write("ws:kept-ws", Grant("ws:kept-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        keptRegistry.ConnectOAuth("kept-ws", "Kept");
        var keptClient = keptRegistry.For("kept-ws");
        var keptCall = keptClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        started.Restart();
        while (keptTokens.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        keptRegistry.Disconnect("kept-ws");
        keptRegistry.TokenStore.Write("ws:kept-ws", Grant("ws:kept-ws", "token-kept", "refresh-kept", DateTimeOffset.UtcNow.AddDays(3)));
        keptRegistry.ConnectOAuth("kept-ws", "Kept");
        keptTokens.Hold.TrySetResult();
        using var keptDenied = await keptCall;
        var keptGrant = keptRegistry.TokenStore.Read("ws:kept-ws");
        check(keptDenied.StatusCode == HttpStatusCode.Unauthorized && keptGrant != null && keptGrant.AccessToken == "token-kept" && keptGrant.RefreshToken == "refresh-kept", "a refresh that finishes after a new connect keeps that grant");

        var keyRouter = new StatusScript401 { AlwaysUnauthorized = true };
        var keyTokens = new TokenScript { Body = "{\"access_token\":\"token-new\",\"refresh_token\":\"refresh-new\",\"token_type\":\"Bearer\",\"expires_in\":600}", Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var keyOauth = new PandaDocOAuth(options, keyTokens);
        var keyApp = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var keyRegistry = Registry(options, keyRouter, keyOauth, keyApp);
        keyRegistry.TokenStore.Write("ws:key-ws", Grant("ws:key-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        keyRegistry.ConnectOAuth("key-ws", "Key");
        var keyClient = keyRegistry.For("key-ws");
        var keyCall = keyClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        started.Restart();
        while (keyTokens.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        keyRegistry.Disconnect("key-ws");
        keyRegistry.ConnectApiKey("key-ws", "Key", "key-held");
        keyTokens.Hold.TrySetResult();
        using var keyDenied = await keyCall;
        check(keyDenied.StatusCode == HttpStatusCode.Unauthorized && keyRegistry.TokenStore.Read("ws:key-ws") == null, "a refresh that finishes after an API key connect does not restore a bearer");

        var shutRouter = new StatusScript401 { AlwaysUnauthorized = true };
        var shutTokens = new TokenScript { Body = "{\"access_token\":\"token-new\",\"refresh_token\":\"refresh-new\",\"token_type\":\"Bearer\",\"expires_in\":600}" };
        var pause = new PauseStore { PauseAccess = "token-new" };
        using var shutOauth = new PandaDocOAuth(options, shutTokens);
        var shutApp = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        var shutOrg = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var shutting = new PandaDocWorkspaces(shutOrg, options, shutRouter, shutOauth, shutApp, pause);
        shutting.TokenStore.Write("ws:shut-ws", Grant("ws:shut-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        shutting.ConnectOAuth("shut-ws", "Shut");
        var shutClient = shutting.For("shut-ws");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var registryType = typeof(PandaDocWorkspaces);
        var releaseDispose = Task.Run(() =>
        {
            if (!pause.Entered.Task.Wait(TimeSpan.FromSeconds(2)))
            {
                return;
            }

            registryType.GetField("_disposed", flags)!.SetValue(shutting, 1);
            var entries = registryType.GetField("_entries", flags)!.GetValue(shutting);
            entries!.GetType().GetMethod("Clear")!.Invoke(entries, null);
            pause.Release.TrySetResult();
        });
        try
        {
            using var shutDenied = await shutClient.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
            await releaseDispose;
            var shutGrant = shutting.TokenStore.Read("ws:shut-ws");
            check(pause.Entered.Task.IsCompleted && shutDenied.StatusCode == HttpStatusCode.Unauthorized && shutGrant != null && shutGrant.AccessToken == "token-new" && shutGrant.RefreshToken == "refresh-new", "disposing during a refresh keeps the new grant");
        }
        finally
        {
            pause.Release.TrySetResult();
            registryType.GetField("_disposed", flags)!.SetValue(shutting, 0);
        }

        var after = dropRouter.Calls;
        droppingRegistry.ConnectApiKey("drop-ws", "Drop", "key-held");
        var restored = droppingRegistry.For("drop-ws");
        using var followed = await restored.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check(dropRouter.Calls == after + 1 && dropRouter.Authorizations[^1] == "API-Key key-held" && !string.Join(" ", dropRouter.Paths).Contains("api-keys", StringComparison.Ordinal), "connecting the same API key does not ask PandaDoc for a new one");
    }

    private static async Task BearerSticks(Action<bool, string> check)
    {
        var router = new DocumentTail();
        var tokens = new TokenScript();
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var registry = Registry(options, router, oauth, app);
        registry.TokenStore.Write("ws:stick-ws", Grant("ws:stick-ws", "token-stored", "refresh-stored", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("stick-ws", "Stick");
        var client = registry.For("stick-ws");
        client.Client.UseBearer("token-manual");
        using var response = await client.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        check(response.StatusCode == HttpStatusCode.OK && router.Authorizations.Count == 1 && router.Authorizations[0] == "Bearer token-manual" && tokens.Calls == 0, "UseBearer is what the next document request sends");
    }

    private static async Task RoundTrip(Action<bool, string> check)
    {
        var router = new HeaderLog();
        using var registry = Registry(Quiet(), router);
        var connected = registry.ConnectApiKey("ws-round", "Round", "key-round", "user-round");
        var client = registry.For(connected);
        check(ReferenceEquals(client, registry.For(connected.WorkspaceId)) && client.WorkspaceId == "ws-round" && client.Name == "Round", "For accepts the workspace that connect returned");
        try
        {
            registry.ConnectApiKey("ws-round", "Round", "key\r\nsecret-value");
            check(false, "a broken API key is rejected before it is stored");
        }
        catch (ArgumentException ex)
        {
            check(ex.Message.StartsWith("An API key is required.", StringComparison.Ordinal) && !ex.Message.Contains("secret-value", StringComparison.Ordinal) && registry.For(connected).Name == "Round", "a broken API key is rejected before it is stored");
        }
        registry.ConnectApiKey("ws-round", "Renamed", "key-round", "user-round");
        var renamed = registry.For(connected);
        check(renamed.Name == "Renamed" && ReferenceEquals(client, renamed) && registry.Connected()[0].Name == "Renamed", "a new label updates the open client");
        check(registry.Disconnect(connected), "Disconnect accepts the workspace that connect returned");
        try
        {
            registry.For(connected);
            check(false, "For throws after that workspace is disconnected");
        }
        catch (KeyNotFoundException)
        {
            check(true, "For throws after that workspace is disconnected");
        }

        var options = Quiet();
        var refreshing = new StatusScript401();
        var tokens = new TokenScript { Body = "{\"access_token\":\"token-b\",\"refresh_token\":\"refresh-b\",\"token_type\":\"Bearer\",\"expires_in\":600}", Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oauth = new PandaDocOAuth(options, tokens);
        var app = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var bearer = Registry(options, refreshing, oauth, app);
        var grant = Grant("ws:same-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10));
        bearer.TokenStore.Write(grant.CredentialId, grant);
        var workspace = bearer.ConnectOAuth("same-ws", "Same");
        var documents = bearer.For(workspace);
        var call = documents.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (tokens.Calls == 0 && started.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        bearer.ConnectOAuth("same-ws", "Same");
        tokens.Hold.TrySetResult();
        using var response = await call;
        check(response.StatusCode == HttpStatusCode.OK && refreshing.Calls == 2 && refreshing.Authorizations.Count == 2 && refreshing.Authorizations[0] == "Bearer token-a" && refreshing.Authorizations[1] == "Bearer token-b", "connecting the same grant again still lets an in-flight 401 refresh");

        var members = new DocumentTail { MemberBody = "{\"user_id\":\"user-7\",\"workspace\":\"ws-start\"}", MemberStatus = HttpStatusCode.OK };
        var memberTokens = new TokenScript { Body = "{\"access_token\":\"access-start\",\"refresh_token\":\"refresh-start\",\"token_type\":\"Bearer\",\"expires_in\":120}" };
        using var memberOauth = new PandaDocOAuth(options, memberTokens);
        using var approval = Registry(options, members, memberOauth, app);
        var start = approval.Authorize();
        var approved = await approval.CompleteAuthorizationAsync("Start", "https://app.example/callback?code=the-code&state=" + start.State, start);
        check(approved.WorkspaceId == "ws-start" && approved.UserId == "user-7" && approval.For(approved).WorkspaceId == "ws-start", "completion accepts the authorize result");
        var kept = approval.ConnectOAuth(approved.WorkspaceId, "Start", approved.QuotaOwnerId);
        check(kept.UserId == "user-7", "connecting the same bearer again keeps the user id");

        var held = new DocumentTail { HoldMembers = true, MemberBody = "{\"user_id\":\"user-held\",\"workspace\":\"ws-held\"}" };
        using var heldRegistry = Registry(Quiet(), held);
        var pending = Grant("pending:state-held", "token-held", "refresh-held", DateTimeOffset.UtcNow.AddDays(2));
        heldRegistry.TokenStore.Write(pending.CredentialId, pending);
        var retry = heldRegistry.RetryAuthorizationAsync("Held", "state-held");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!held.MembersEntered.Task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
        }

        check(heldRegistry.AbandonAuthorization("state-held") && !heldRegistry.AbandonAuthorization("state-held"), "abandon wins once");
        held.Release.TrySetResult();
        try
        {
            await retry;
            check(false, "abandon stops a members call from connecting");
        }
        catch (Exception ex) when (ex is InvalidOperationException or PandaDocException)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && !ex.Message.Contains("token-held", StringComparison.Ordinal) && heldRegistry.Connected().Count == 0 && heldRegistry.TokenStore.Read("ws:ws-held") == null && heldRegistry.TokenStore.Read("pending:state-held") == null, "abandon stops a members call from connecting");
        }

        var slowOptions = Quiet();
        slowOptions.PolicyFor(PandaDocRetryClass.Once).AttemptTimeout = TimeSpan.FromMilliseconds(200);
        var slow = new DocumentTail { HoldMembers = true, MemberBody = "{\"user_id\":\"user-slow\",\"workspace\":\"ws-slow\"}" };
        var slowTokens = new TokenScript { Body = "{\"access_token\":\"access-slow\",\"refresh_token\":\"refresh-slow\",\"token_type\":\"Bearer\",\"expires_in\":120}" };
        using var slowOauth = new PandaDocOAuth(slowOptions, slowTokens);
        var slowApp = new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
        using var slowRegistry = Registry(slowOptions, slow, slowOauth, slowApp);
        var slowStart = slowRegistry.Authorize();
        try
        {
            await slowRegistry.CompleteAuthorizationAsync("Slow", "https://app.example/callback?code=the-code&state=" + slowStart.State, slowStart);
            check(false, "a slow members call times out and keeps the pending grant");
        }
        catch (PandaDocTimeoutException ex)
        {
            check(ex.Message.StartsWith("PandaDoc", StringComparison.Ordinal) && !ex.Message.Contains("access-slow", StringComparison.Ordinal) && slowRegistry.TokenStore.Read("pending:" + slowStart.State) != null && slowRegistry.Connected().Count == 0, "a slow members call times out and keeps the pending grant");
        }
    }

    private static string Dump(IReadOnlyList<PandaDocConnectedWorkspace> connected)
    {
        var dump = new StringBuilder();
        foreach (var item in connected)
        {
            dump.Append(item.WorkspaceId).Append(' ').Append(item.Name).Append(' ').Append(item.Scheme).Append(' ').Append(item.QuotaOwnerId).Append(' ').Append(item.UserId);
        }

        return dump.ToString();
    }

    private static void InstallOAuth(PandaDocWorkspaces registry, string workspaceId, string name, PandaDocOAuthGrant grant)
    {
        registry.TokenStore.Write(grant.CredentialId, grant);
        registry.ConnectOAuth(workspaceId, name);
    }

    private static PandaDocOAuthGrant Grant(string credentialId, string access, string refresh, DateTimeOffset expires)
    {
        return new PandaDocOAuthGrant
        {
            CredentialId = credentialId,
            AccessToken = access,
            RefreshToken = refresh,
            AccessExpiresAt = expires,
            Scope = "read write"
        };
    }

    private static HttpRequestMessage Probe(string owner, string credentialId, string authorization)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        request.Options.Set(PandaDocCredential.QuotaOwnerOption, owner);
        request.Options.Set(PandaDocCredential.IdOption, credentialId);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return request;
    }

    private static PandaDocWorkspaces Registry(PandaDocClientOptions options, HttpMessageHandler transport, PandaDocOAuth? oauth = null, PandaDocOAuthApp? app = null)
    {
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        return new PandaDocWorkspaces(org, options, transport, oauth, app, new PandaDocMemoryTokenStore());
    }

    private static PandaDocClient Org(PandaDocClientOptions options, HttpMessageHandler transport)
    {
        options.Validate();
        var handler = new PandaDocResilienceHandler(options, transport);
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key org-admin");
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

}

sealed class HeaderLog : HttpMessageHandler
{

    public int Calls { get; private set; }

    public List<string> Authorizations { get; } = new List<string>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        return Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[]}"));
    }

    internal static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

}

sealed class CreateScript : HttpMessageHandler
{

    public int Posts { get; private set; }

    public bool FailPost { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (request.Method == HttpMethod.Post && string.Equals(path, "/public/v1/documents", StringComparison.Ordinal))
        {
            Posts++;
            if (FailPost)
            {
                throw new HttpRequestException("reset");
            }

            return Task.FromResult(HeaderLog.Json(HttpStatusCode.Created, "{\"id\":\"doc-1\",\"name\":\"Once\",\"status\":\"document.draft\"}"));
        }

        return Task.FromResult(HeaderLog.Json(HttpStatusCode.OK, "{\"results\":[]}"));
    }

}

sealed class PauseStore : IPandaDocTokenStore
{

    private readonly PandaDocMemoryTokenStore _inner = new PandaDocMemoryTokenStore();

    public string PauseAccess { get; set; } = "";

    public TaskCompletionSource Entered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public PandaDocOAuthGrant? Read(string credentialId)
    {
        return _inner.Read(credentialId);
    }

    public void Write(string credentialId, PandaDocOAuthGrant grant)
    {
        if (string.Equals(grant.AccessToken, PauseAccess, StringComparison.Ordinal))
        {
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
        }

        _inner.Write(credentialId, grant);
    }

    public void Delete(string credentialId)
    {
        _inner.Delete(credentialId);
    }

}

sealed class TokenScript : HttpMessageHandler
{

    public int Calls { get; set; }

    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    public string Body { get; set; } = "{}";

    public List<string> Bodies { get; } = new List<string>();

    public List<string> BodiesInOrder { get; } = new List<string>();

    public List<string> Authorizations { get; } = new List<string>();

    public TaskCompletionSource? Hold { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        if (Hold != null)
        {
            await Hold.Task.WaitAsync(cancellationToken);
        }

        var body = BodiesInOrder.Count > 0 ? BodiesInOrder[Math.Min(Calls - 1, BodiesInOrder.Count - 1)] : Body;
        return HeaderLog.Json(Status, body);
    }

}

sealed class StatusScript401 : HttpMessageHandler
{

    public int Calls { get; set; }

    public bool AlwaysUnauthorized { get; set; }

    public List<string> Authorizations { get; } = new List<string>();

    public List<string> Paths { get; } = new List<string>();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Paths.Add(request.RequestUri?.AbsolutePath ?? "");
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        if (AlwaysUnauthorized || Calls == 1)
        {
            return Task.FromResult(HeaderLog.Json(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}"));
        }

        return Task.FromResult(HeaderLog.Json(HttpStatusCode.OK, "{\"results\":[]}"));
    }

}

sealed class HoldScript : HttpMessageHandler
{

    public int Calls { get; private set; }

    public TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        await Release.Task.WaitAsync(cancellationToken);
        return HeaderLog.Json(HttpStatusCode.OK, "{\"results\":[]}");
    }

}

sealed class ProvisionScript : HttpMessageHandler
{

    public bool FailKey { get; set; }

    public List<string> Paths { get; } = new List<string>();

    public List<string> Queries { get; } = new List<string>();

    public List<string> Bodies { get; } = new List<string>();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        Paths.Add(path);
        Queries.Add(request.RequestUri?.Query ?? "");
        Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        if (path.EndsWith("/api-keys", StringComparison.Ordinal))
        {
            if (FailKey)
            {
                return HeaderLog.Json(HttpStatusCode.InternalServerError, "{\"detail\":\"no\"}");
            }

            return HeaderLog.Json(HttpStatusCode.OK, "{\"key\":\"secret-key-value\",\"user_id\":\"user-1\",\"workspace_id\":\"ws-new\"}");
        }

        if (path.EndsWith("/public/v1/users", StringComparison.Ordinal))
        {
            return HeaderLog.Json(HttpStatusCode.Created, "{\"user_id\":\"user-1\",\"workspaces\":[]}");
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/public/v1/workspaces", StringComparison.Ordinal))
        {
            return HeaderLog.Json(HttpStatusCode.Created, "{\"id\":\"ws-new\",\"name\":\"North\"}");
        }

        return HeaderLog.Json(HttpStatusCode.OK, "{\"results\":[]}");
    }

}

sealed class DeliveryScript : HttpMessageHandler
{

    public int SecondCalls { get; private set; }

    public TaskCompletionSource Entered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var auth = request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "";
        if (auth.EndsWith("key-a", StringComparison.Ordinal) && !Entered.Task.IsCompleted)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
        else
        {
            SecondCalls++;
        }

        return HeaderLog.Json(HttpStatusCode.OK, "{\"items\":[{\"uuid\":\"6680b700-cbb8-4ab9-bf99-15d1cb4ab9f2\",\"type\":\"document_state_changed\",\"error\":\"TIMEOUT_ERROR\"}]}");
    }

}

sealed class DocumentTail : HttpMessageHandler
{

    public int Calls { get; private set; }

    public bool HoldFirst { get; set; }

    public TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Authorizations { get; } = new List<string>();

    public List<string> Workspaces { get; } = new List<string>();

    public string HeaderDump { get; private set; } = "";

    public string? MemberBody { get; set; }

    public HttpStatusCode MemberStatus { get; set; } = HttpStatusCode.OK;

    public bool HoldMembers { get; set; }

    public TaskCompletionSource MembersEntered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _sent;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        Calls++;
        if (path.EndsWith("/members/current", StringComparison.Ordinal))
        {
            if (HoldMembers)
            {
                MembersEntered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return HeaderLog.Json(MemberStatus, MemberBody ?? "{}");
        }

        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "");
        if (request.Options.TryGetValue(PandaDocCredential.WorkspaceOption, out string? workspace) && !string.IsNullOrEmpty(workspace))
        {
            Workspaces.Add(workspace);
        }

        foreach (var header in request.Headers)
        {
            HeaderDump += header.Key + "=" + string.Join(",", header.Value) + "\n";
        }

        if (HoldFirst && Authorizations.Count == 1)
        {
            await Release.Task.WaitAsync(cancellationToken);
        }

        if (request.Method == HttpMethod.Post && string.Equals(path, "/public/v1/documents", StringComparison.Ordinal))
        {
            return HeaderLog.Json(HttpStatusCode.Created, "{\"id\":\"doc-1\",\"name\":\"Once\",\"status\":\"document.draft\"}");
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/send", StringComparison.Ordinal))
        {
            _sent = true;
            return HeaderLog.Json(HttpStatusCode.OK, "{\"id\":\"doc-1\",\"status\":\"document.sent\"}");
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/download", StringComparison.Ordinal))
        {
            var file = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            };
            file.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            return file;
        }

        if (request.Method == HttpMethod.Get && path.Contains("/documents/", StringComparison.Ordinal))
        {
            var status = _sent ? "document.completed" : "document.draft";
            return HeaderLog.Json(HttpStatusCode.OK, "{\"id\":\"doc-1\",\"status\":\"" + status + "\"}");
        }

        return HeaderLog.Json(HttpStatusCode.OK, "{\"results\":[]}");
    }

}
