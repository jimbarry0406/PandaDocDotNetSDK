using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PandaDocDotNetSDK;

static class AuthorizationHardening
{

    private const string Documents = "https://api.pandadoc.com/public/v1/documents";

    public static async Task Run(System.Action<bool, string> check)
    {
        await EvictedClientKeepsWorking(check);
        await FailedProactiveRefreshKeepsToken(check);
        await RefreshRaceSkipsRotatedToken(check);
        await AsyncStoreRunsOutsideLock(check);
        await DownloadAndUnreplayableRefresh(check);
        await ReplayRewindsBody(check);
        await OAuthStateIsIssuedOnce(check);
        await ReauthorizationIsTyped(check);
        await PinnedCredentialFollowsRefresh(check);
        await GrantForAnotherWorkspaceIsKept(check);
        await PendingGrantsExpire(check);
        await FileReadsHonourCancellation(check);
        await FileNameAndLength(check);
        WebhookSkipsMalformedItems(check);
        await PlainHttpRejected(check);
        await NamedAuthorizationSettings(check);
        await WorkspaceFlowShape(check);
        await RefreshSurvivesCallerCancel(check);
        await ExchangeDoesNotJoinRefresh(check);
        await InvalidGrantRereadsSharedStore(check);
        await StaleMemorySecretAdoptsStoredGrant(check);
        await CancelledRefreshDoesNotResurrect(check);
        await OAuthOptionsAreSealed(check);
        await HostOAuthSurvivesRegistryDispose(check);
        await DisconnectClosesAfterHeldResponse(check);
        await SweepKeepsFailedDeletes(check);
        await WalkSkipsDisconnectedWorkspace(check);
        await ProvisionFailureIsTyped(check);
        await RotatedGrantSurvivesRegistryChanges(check);
        await OwnedOAuthDisposeWaitsForRefresh(check);
        await WalkSkipsFailingWorkspace(check);
        await ProvisionCancelIsTyped(check);
        await StoreLocksArePerCredential(check);
        await CancelledCompletionIsSwept(check);
        await SupersededClientCloses(check);
        await RefusedGrantKeepsFlag(check);
        await TokenGatesAreForgotten(check);
        await FailuresNoteMethod(check);
        await InfiniteTokenTimeoutsAreBounded(check);
        await DrainCountsRateLimitWaits(check);
        await RetiredSlotsReleaseClientCount(check);
        await PendingGrantHidesState(check);
        await WalkEndsOnDispose(check);
        await DisposeRefusesNewTokenPosts(check);
        await RotationDuringRefusalIsAdopted(check);
        await StoreWriteFailureKeepsRotatedGrant(check);
        await UnsavedGrantWritesAreSerialized(check);
        await RefusedUnsavedGrantSurfacesReauthorization(check);
        await ExchangedGrantBindsWithoutPendingRow(check);
        await WorkspaceListNeedsResults(check);
        await RefusedUnsavedGrantIsNotARotation(check);
        await StoreOutageKeepsWorkingToken(check);
        await AbandonDuringExchangeIsFinal(check);
        await WorkspaceListExactlyFull(check);
        await WalkReportsTruncatedWorkspaces(check);
        await HostJsonDefaultsDoNotLeak(check);
        await AbandonTakesIssuedState(check);
        await WalkDisposeAndDisconnectAreNotFailures(check);
        await ReconnectKeepsSpentGrantFlagged(check);
        await AbandonOfUnknownStateLeavesNoTombstone(check);
        await UnstoredExchangedGrantSurvivesCallerCancel(check);
        await CrossNodeAbandonStopsStoredBind(check);
        await AbandonDuringTrackPendingDropsGrant(check);
        await ExchangedGrantsSweptAndDisposed(check);
        await ExchangeMarkHeldBeforeCommit(check);
        await FlaggedEntryAdoptsLateStoredGrant(check);
        PartialOAuthConfigurationThrows(check);
        await SyncAuthorizeNeedsSyncTokenStore(check);
        await ConnectGrantRefusesStaleOrAbandonedSource(check);
        await AbandonReportsInMemoryGrant(check);
    }

    private static async Task FlaggedEntryAdoptsLateStoredGrant(Action<bool, string> check)
    {
        // This node loses a refresh race; the winner's store write lands after this node's re-reads, while its token still works.
        var store = new PandaDocMemoryTokenStore();
        var tokens = new GateTokens { Respond = _ => Json(HttpStatusCode.BadRequest, InvalidGrant) };
        var router = new HardeningRouter { Respond = (request, auth, body) => Json(HttpStatusCode.OK, "{\"results\":[]}") };
        var options = Quiet();
        options.AccessTokenRefreshRetryDelay = TimeSpan.FromMilliseconds(50);
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        store.Write("ws:late", Grant("ws:late", "access-g1", "refresh-g1", DateTimeOffset.UtcNow.AddHours(2)));
        registry.ConnectOAuth("late", "Late");
        using (await registry.For("late").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)))
        {
        }

        var flagged = registry.Connected()[0].NeedsReauthorization;
        store.Write("ws:late", Grant("ws:late", "access-g2", "refresh-g2", DateTimeOffset.UtcNow.AddDays(300)));
        await Task.Delay(150);
        using (await registry.For("late").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)))
        {
        }

        check(flagged && !registry.Connected()[0].NeedsReauthorization && tokens.Calls == 1 && router.Authorizations[^1] == "Bearer access-g2",
            "a flagged workspace whose token still works re-reads the store after AccessTokenRefreshRetryDelay and adopts the winner's grant without a token POST");
    }

    private static void PartialOAuthConfigurationThrows(Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiKey"] = "partial-oauth-key",
            ["Environment"] = "Sandbox",
            ["OAuth:ClientId"] = "partial-client-id"
        }).Build();
        var error = Record(() => new ServiceCollection().AddPandaDocWorkspaces(config, new PandaDocMemoryTokenStore()));
        check(error is InvalidOperationException
            && error.Message.Contains("OAuth:ClientSecret", StringComparison.Ordinal)
            && error.Message.Contains("OAuth:RedirectUri", StringComparison.Ordinal)
            && !error.Message.Contains("partial-client-id", StringComparison.Ordinal),
            "a partial OAuth configuration throws at registration naming the missing keys, not an API-key-only registry");
    }

    private static async Task SyncAuthorizeNeedsSyncTokenStore(Action<bool, string> check)
    {
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, new TokenScript());
        var store = new ScriptedWriteStore();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, new HardeningRouter(), oauth, App(), store);
        var error = Record(() => registry.Authorize());
        var start = await registry.AuthorizeAsync();
        check(error is InvalidOperationException && error.Message.Contains("AuthorizeAsync", StringComparison.Ordinal) && start.State.Length > 0,
            "sync Authorize with an async-only token store throws instead of skipping the expired pending sweep");
    }

    private static async Task ConnectGrantRefusesStaleOrAbandonedSource(Action<bool, string> check)
    {
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, new TokenScript());
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-c\",\"workspace\":\"ws-c\"}" };
        var store = new PandaDocMemoryTokenStore();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        var credentialId = PandaDocCredential.CredentialIdFor("ws-c");
        var stale = Grant(credentialId, "access-old", "refresh-old", DateTimeOffset.UtcNow.AddDays(300));
        store.Write(credentialId, Grant(credentialId, "access-new", "refresh-new", DateTimeOffset.UtcNow.AddDays(300)));
        var overwrite = await Catch(() => registry.ConnectOAuthGrantAsync("C", stale));
        check(overwrite is PandaDocRejectedException && store.Read(credentialId)?.RefreshToken == "refresh-new" && registry.Connected().Count == 0,
            "connecting a grant for its own workspace refuses when the store now holds a different grant, and does not overwrite it");

        var same = await Catch(() => registry.ConnectOAuthGrantAsync("C", store.Read(credentialId)!));
        check(same == null && registry.Connected().Count == 1, "connecting the grant the store holds for that workspace still works");

        var other = new PandaDocMemoryTokenStore();
        using var second = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), other);
        var start = await second.AuthorizeAsync();
        var pendingId = "pending:" + start.State;
        var pending = Grant(pendingId, "access-p", "refresh-p", DateTimeOffset.UtcNow.AddDays(300));
        other.Write(pendingId, pending);
        await second.AbandonAuthorizationAsync(start.State);
        var abandoned = await Catch(() => second.ConnectOAuthGrantAsync("C", pending));
        check(abandoned is PandaDocRejectedException && other.Read(credentialId) == null && second.Connected().Count == 0,
            "a pending grant whose approval was abandoned is not connected by ConnectOAuthGrantAsync");
    }

    private static async Task AbandonReportsInMemoryGrant(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var tokens = new TokenScript
        {
            Body = "{\"access_token\":\"access-m\",\"refresh_token\":\"refresh-m\",\"token_type\":\"Bearer\",\"expires_in\":864000}",
            Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new ScriptedWriteStore { FailWhen = id => id.StartsWith("pending:", StringComparison.Ordinal) };
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-m\",\"workspace\":\"ws-m\"}" };
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        using (var cancel = new CancellationTokenSource())
        {
            var completing = registry.CompleteAuthorizationAsync("M", Redirect("code-m", start.State), start, null, cancel.Token);
            await WaitFor(() => tokens.Calls > 0);
            cancel.Cancel();
            await Catch(() => completing);
        }

        tokens.Hold.TrySetResult();
        await WaitFor(() => registry.ExchangedCount > 0);
        var abandoned = await registry.AbandonAuthorizationAsync(start.State);
        check(abandoned && registry.ExchangedCount == 0, "abandoning an approval whose grant is held only in memory returns true");
    }

    private static async Task AbandonTakesIssuedState(Action<bool, string> check)
    {
        // Same node, default options: the redirect after an abandon is refused before any token POST.
        var options = Quiet();
        var tokens = new TokenScript { Body = "{\"access_token\":\"access-t\",\"refresh_token\":\"refresh-t\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        using var oauth = new PandaDocOAuth(options, tokens);
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-t\",\"workspace\":\"ws-t\"}" };
        var store = new PandaDocMemoryTokenStore();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        await registry.AbandonAuthorizationAsync(start.State);
        var late = await Catch(() => registry.CompleteAuthorizationAsync("T", Redirect("code-t", start.State), start));
        check(late is PandaDocOAuthRedirectException && tokens.Calls == 0 && store.Read(PandaDocCredential.CredentialIdFor("ws-t")) == null,
            "a redirect that arrives after its approval was abandoned is refused before the code is spent");

        // Two nodes sharing a state store: an abandon on one refuses the redirect on the other.
        var shared = new PandaDocMemoryOAuthStateStore();
        var nodeTokens = new TokenScript { Body = tokens.Body };
        using var nodeOAuth = new PandaDocOAuth(options, nodeTokens);
        var sharedStore = new PandaDocMemoryTokenStore();
        using var nodeA = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, nodeOAuth, App(), sharedStore, false, shared);
        using var nodeB = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, nodeOAuth, App(), sharedStore, false, shared);
        var issued = nodeA.Authorize();
        nodeB.AbandonAuthorization(issued.State);
        var other = await Catch(() => nodeA.CompleteAuthorizationAsync("T", Redirect("code-u", issued.State), issued));
        check(other is PandaDocOAuthRedirectException && nodeTokens.Calls == 0 && sharedStore.Read(PandaDocCredential.CredentialIdFor("ws-t")) == null,
            "an abandon on one node takes the shared issued state, so another node refuses the redirect before any token POST");

        // The tombstone outlives PendingAuthorizationLifetime when the state lives longer, then lapses and is swept.
        var lapse = Quiet();
        lapse.PendingAuthorizationLifetime = TimeSpan.FromMilliseconds(50);
        lapse.AuthorizationStateLifetime = TimeSpan.FromMilliseconds(400);
        lapse.AuthorizationDrainTimeout = TimeSpan.FromMilliseconds(50);
        using var lapseRegistry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), lapse, new HardeningRouter(), oauth, App(), new PandaDocMemoryTokenStore());
        var lapseStart = await lapseRegistry.AuthorizeAsync();
        await lapseRegistry.AbandonAuthorizationAsync(lapseStart.State);
        await Task.Delay(150);
        await lapseRegistry.AuthorizeAsync();
        var stillHeld = lapseRegistry.AbandonedCount;
        await Task.Delay(500);
        await lapseRegistry.AuthorizeAsync();
        check(stillHeld == 1 && lapseRegistry.AbandonedCount == 0,
            "an abandon tombstone lasts the longer of PendingAuthorizationLifetime and AuthorizationStateLifetime plus the drain wait, then is swept");
    }

    private static async Task WalkDisposeAndDisconnectAreNotFailures(Action<bool, string> check)
    {
        PandaDocWorkspaces? target = null;
        var router = new HardeningRouter
        {
            Respond = (req, auth, body) =>
            {
                target!.Dispose();
                throw new HttpRequestException("transport closed");
            }
        };
        var registry = Registry(Quiet(), router);
        target = registry;
        registry.ConnectApiKey("a", "A", "key-a");
        var skipped = new List<PandaDocSkippedWorkspace>();
        var error = await Catch(async () =>
        {
            await foreach (var _ in registry.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1), null, skipped))
            {
            }
        });
        check(error is ObjectDisposedException && skipped.Count == 0,
            "a registry disposed while a workspace's page is loading ends the failed-delivery walk with ObjectDisposedException, not a skipped workspace");

        PandaDocWorkspaces? gone = null;
        var disconnecting = new HardeningRouter
        {
            Respond = (req, auth, body) =>
            {
                gone!.Disconnect("a");
                return Json(HttpStatusCode.BadRequest, "{}");
            }
        };
        using var second = Registry(Quiet(), disconnecting);
        gone = second;
        second.ConnectApiKey("a", "A", "key-a");
        var dropped = new List<PandaDocSkippedWorkspace>();
        var plain = await Catch(async () =>
        {
            await foreach (var _ in second.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1), null, dropped))
            {
            }
        });
        check(plain == null && dropped.Count == 0, "a workspace disconnected while its failed deliveries load is left out, not reported as skipped");
    }

    private static async Task ReconnectKeepsSpentGrantFlagged(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMinutes(1);
        var tokens = new GateTokens
        {
            Respond = body => body.Contains("refresh_token=refresh-1", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, Rotated)
                : Json(HttpStatusCode.BadRequest, InvalidGrant)
        };
        var router = new HardeningRouter { Respond = (request, auth, body) => Json(HttpStatusCode.Unauthorized, "{}") };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new ScriptedWriteStore();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        store.Inner.Write("ws:spent", Grant("ws:spent", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddDays(300)));
        await registry.ConnectOAuthAsync("spent", "Spent");
        store.FailWrites = int.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            await Catch(async () =>
            {
                using var response = await registry.For("spent").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
            });
        }

        var flagged = registry.Connected()[0].NeedsReauthorization;
        var again = await registry.ConnectOAuthAsync("spent", "Spent");
        check(flagged && again.NeedsReauthorization && store.Inner.Read("ws:spent")?.RefreshToken == "refresh-1",
            "reconnecting the stored grant whose refresh token is known spent keeps NeedsReauthorization instead of hiding it");
    }

    private static async Task AbandonOfUnknownStateLeavesNoTombstone(Action<bool, string> check)
    {
        using var oauth = new PandaDocOAuth(Quiet(), new TokenScript());
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), Quiet(), new HardeningRouter(), oauth, App(), new PandaDocMemoryTokenStore());
        for (var i = 0; i < 20; i++)
        {
            await registry.AbandonAuthorizationAsync("unknown-" + i);
            registry.AbandonAuthorization("unknown-sync-" + i);
        }

        var unknown = registry.AbandonedCount;
        var start = await registry.AuthorizeAsync();
        await registry.AbandonAuthorizationAsync(start.State);
        check(unknown == 0 && registry.AbandonedCount == 1, "abandoning a state this registry never issued or tracked leaves no tombstone; an issued one does");
    }

    private static async Task UnstoredExchangedGrantSurvivesCallerCancel(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var body = "{\"access_token\":\"access-m\",\"refresh_token\":\"refresh-m\",\"token_type\":\"Bearer\",\"expires_in\":864000}";
        var tokens = new TokenScript { Body = body, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new ScriptedWriteStore { FailWhen = id => id.StartsWith("pending:", StringComparison.Ordinal) };
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-m\",\"workspace\":\"ws-m\"}" };
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        using (var cancel = new CancellationTokenSource())
        {
            var completing = registry.CompleteAuthorizationAsync("M", Redirect("code-m", start.State), start, null, cancel.Token);
            await WaitFor(() => tokens.Calls > 0);
            cancel.Cancel();
            await Catch(() => completing);
        }

        tokens.Hold.TrySetResult();
        await WaitFor(() => registry.ExchangedCount > 0);
        PandaDocConnectedWorkspace? retried = null;
        var error = await Catch(async () => retried = await registry.RetryAuthorizationAsync("M", start.State));
        check(error == null && retried?.WorkspaceId == "ws-m" && store.Inner.Read(PandaDocCredential.CredentialIdFor("ws-m"))?.RefreshToken == "refresh-m" && registry.ExchangedCount == 0,
            "an exchanged grant whose pending row could not be stored, after the caller cancelled, is kept in memory and bound by RetryAuthorizationAsync");

        var abandonTokens = new TokenScript { Body = body, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var abandonOAuth = new PandaDocOAuth(options, abandonTokens);
        var abandonStore = new ScriptedWriteStore { FailWhen = id => id.StartsWith("pending:", StringComparison.Ordinal) };
        using var abandonRegistry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, abandonOAuth, App(), abandonStore);
        var abandoned = await abandonRegistry.AuthorizeAsync();
        using (var cancel = new CancellationTokenSource())
        {
            var completing = abandonRegistry.CompleteAuthorizationAsync("M", Redirect("code-n", abandoned.State), abandoned, null, cancel.Token);
            await WaitFor(() => abandonTokens.Calls > 0);
            cancel.Cancel();
            await Catch(() => completing);
        }

        abandonTokens.Hold.TrySetResult();
        await WaitFor(() => abandonRegistry.ExchangedCount > 0);
        var held = abandonRegistry.ExchangedCount;
        await abandonRegistry.AbandonAuthorizationAsync(abandoned.State);
        var refused = await Catch(() => abandonRegistry.RetryAuthorizationAsync("M", abandoned.State));
        check(held == 1 && abandonRegistry.ExchangedCount == 0 && refused is PandaDocRejectedException && abandonStore.Inner.Read(PandaDocCredential.CredentialIdFor("ws-m")) == null,
            "abandoning drops the in-memory exchanged grant, so a retry after the abandon binds nothing");
    }

    private static async Task CrossNodeAbandonStopsStoredBind(Action<bool, string> check)
    {
        // Node A stored the pending row and waits on members/current; node B abandons and deletes that row. A must not bind.
        var options = Quiet();
        var tokens = new TokenScript { Body = "{\"access_token\":\"access-x\",\"refresh_token\":\"refresh-x\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        using var oauth = new PandaDocOAuth(options, tokens);
        var memberGate = new ManualResetEventSlim(false);
        var memberEntered = new ManualResetEventSlim(false);
        var router = new HardeningRouter { Respond = (r, a, b) => { memberEntered.Set(); memberGate.Wait(); return Json(HttpStatusCode.OK, "{\"workspace\":\"ws-x\",\"user_id\":\"user-x\"}"); } };
        var shared = new PandaDocMemoryOAuthStateStore();
        var store = new PandaDocMemoryTokenStore();
        using var nodeA = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store, false, shared);
        using var nodeB = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, new HardeningRouter(), oauth, App(), store, false, shared);
        var start = await nodeA.AuthorizeAsync();
        var completing = Task.Run(() => nodeA.CompleteAuthorizationAsync("X", Redirect("code-x", start.State), start));
        await Task.Run(() => memberEntered.Wait());
        var abandoned = await nodeB.AbandonAuthorizationAsync(start.State);
        memberGate.Set();
        var result = await Catch(() => completing);
        check(abandoned && result is PandaDocRejectedException { Message: PandaDocWorkspaces.PendingNotVisibleMessage } && store.Read(PandaDocCredential.CredentialIdFor("ws-x")) == null && nodeA.ExchangedCount == 0,
            "an abandon on another node that deletes the stored pending row stops this node's bind of the exchanged grant");
    }

    private static async Task AbandonDuringTrackPendingDropsGrant(Action<bool, string> check)
    {
        // An abandon that lands between TrackPending's abandon check and its adds must not leave the live grant held in memory.
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, new TokenScript());
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, new HardeningRouter(), oauth, App(), new PandaDocMemoryTokenStore());
        var start = await registry.AuthorizeAsync();
        var pendingId = PandaDocOAuthGrant.PendingCredentialPrefix + start.State;
        registry.TrackPending(pendingId, Grant(pendingId, "access-r", "refresh-r", DateTimeOffset.UtcNow.AddHours(1)), () => registry.AbandonAuthorization(start.State));
        var retried = await Catch(() => registry.RetryAuthorizationAsync("R", start.State));
        check(registry.ExchangedCount == 0 && retried is PandaDocRejectedException,
            "an abandon racing the exchange's in-memory tracking leaves no live grant held and nothing to retry");
    }

    private static async Task ExchangedGrantsSweptAndDisposed(Action<bool, string> check)
    {
        var body = "{\"access_token\":\"access-s\",\"refresh_token\":\"refresh-s\",\"token_type\":\"Bearer\",\"expires_in\":864000}";
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-s\",\"workspace\":\"ws-s\"}" };

        async Task<(PandaDocWorkspaces Registry, PandaDocOAuth OAuth)> HoldOne(PandaDocClientOptions options, string code)
        {
            var tokens = new TokenScript { Body = body, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
            var oauth = new PandaDocOAuth(options, tokens);
            var store = new ScriptedWriteStore { FailWhen = id => id.StartsWith("pending:", StringComparison.Ordinal) };
            var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
            var start = await registry.AuthorizeAsync();
            using (var cancel = new CancellationTokenSource())
            {
                var completing = registry.CompleteAuthorizationAsync("S", Redirect(code, start.State), start, null, cancel.Token);
                await WaitFor(() => tokens.Calls > 0);
                cancel.Cancel();
                await Catch(() => completing);
            }

            tokens.Hold.TrySetResult();
            await WaitFor(() => registry.ExchangedCount > 0);
            return (registry, oauth);
        }

        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var (disposed, disposedOAuth) = await HoldOne(options, "code-s");
        var heldBefore = disposed.ExchangedCount;
        disposed.Dispose();
        disposedOAuth.Dispose();
        check(heldBefore == 1 && disposed.ExchangedCount == 0, "disposing the registry drops exchanged grants it held in memory");

        var brief = Quiet();
        brief.TokenStoreWriteAttempts = 1;
        brief.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        brief.PendingAuthorizationLifetime = TimeSpan.FromMilliseconds(300);
        var (swept, sweptOAuth) = await HoldOne(brief, "code-t");
        using (swept)
        using (sweptOAuth)
        {
            var heldSwept = swept.ExchangedCount;
            await Task.Delay(500);
            await Catch(() => swept.RetryAuthorizationAsync("S", "other-state"));
            check(heldSwept == 1 && swept.ExchangedCount == 0, "RetryAuthorizationAsync sweeps exchanged grants older than PendingAuthorizationLifetime, not only AuthorizeAsync");
        }
    }

    private static async Task ExchangeMarkHeldBeforeCommit(Action<bool, string> check)
    {
        // The exchange's running mark is taken before the flight commits: a caller cancel at that point stops the POST instead of
        // falling between the commit and the mark.
        var tokens = new TokenScript { Body = "{\"access_token\":\"access-c\",\"refresh_token\":\"refresh-c\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        var store = new PandaDocMemoryTokenStore();
        var state = "state-commit";
        var code = PandaDocOAuthCode.FromRedirect(new Uri(Redirect("code-c", state)), state);
        var released = new MarkProbe();
        using var cancel = new CancellationTokenSource();
        var error = await Catch(() => oauth.ExchangeAsync(App(), code, PandaDocOAuthGrant.PendingCredentialPrefix + state, store, "read+write", null, cancel.Token, () =>
        {
            cancel.Cancel();
            return released;
        }));
        check(error is OperationCanceledException && tokens.Calls == 0 && released.Disposed && store.Read(PandaDocOAuthGrant.PendingCredentialPrefix + state) == null,
            "the exchange's running mark is taken before its commit, so a cancel there sends nothing and releases the mark");
    }

    private sealed class MarkProbe : IDisposable
    {

        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
        }

    }

    private static async Task HostJsonDefaultsDoNotLeak(Action<bool, string> check)
    {
        var previous = Newtonsoft.Json.JsonConvert.DefaultSettings;
        Newtonsoft.Json.JsonConvert.DefaultSettings = () => new Newtonsoft.Json.JsonSerializerSettings { MissingMemberHandling = Newtonsoft.Json.MissingMemberHandling.Error };
        try
        {
            var options = Quiet();
            var tokens = new TokenScript { Body = "{\"access_token\":\"access-j\",\"refresh_token\":\"refresh-j\",\"token_type\":\"Bearer\",\"expires_in\":864000,\"unknown_extra\":1}" };
            using var oauth = new PandaDocOAuth(options, tokens);
            var store = new PandaDocMemoryTokenStore();
            store.Write("ws:json", Grant("ws:json", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
            PandaDocOAuthGrant? refreshed = null;
            var refreshError = await Catch(async () => refreshed = await oauth.RefreshAsync(App(), "ws:json", store));
            var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-j\",\"workspace\":\"ws-j\",\"unknown_extra\":true}" };
            using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), new PandaDocMemoryTokenStore());
            var start = registry.Authorize();
            PandaDocConnectedWorkspace? connected = null;
            var bindError = await Catch(async () => connected = await registry.CompleteAuthorizationAsync("J", Redirect("code-j", start.State), start));
            check(refreshError == null && refreshed?.AccessToken == "access-j" && bindError == null && connected?.WorkspaceId == "ws-j",
                "a host's global JsonConvert.DefaultSettings do not change how token and members/current responses are parsed");
        }
        finally
        {
            Newtonsoft.Json.JsonConvert.DefaultSettings = previous;
        }
    }

    private static async Task RefusedUnsavedGrantIsNotARotation(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var tokens = new GateTokens
        {
            Respond = body => body.Contains("refresh_token=refresh-1", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, Rotated)
                : Json(HttpStatusCode.BadRequest, InvalidGrant)
        };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new FailingWriteStore { FailWrites = int.MaxValue };
        store.Inner.Write("ws:spent", Grant("ws:spent", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddSeconds(-5)));
        var unsaved = await oauth.RefreshAsync(App(), "ws:spent", store);
        PandaDocOAuthGrant? second = null;
        var error = await Catch(async () => second = await oauth.RefreshCoreAsync(App(), "ws:spent", store, "access-2", false, CancellationToken.None));
        check(unsaved.AccessToken == "access-2" && second == null && error is PandaDocReauthorizationRequiredException refused && refused.RefusedGrant?.AccessToken == "access-2" && tokens.Calls == 2,
            "when PandaDoc refuses an unsaved grant, the stored grant it replaced is not returned as another process's rotation: reauthorization surfaces with the refused grant");
    }

    private static async Task StoreOutageKeepsWorkingToken(Action<bool, string> check)
    {
        // Standalone: the store is down, but this process holds the grant it could not save.
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var tokens = new TokenScript { Body = Rotated };
        using (var oauth = new PandaDocOAuth(options, tokens))
        {
            var store = new ToggleStore { FailWrites = true };
            store.Inner.Write("ws:out", Grant("ws:out", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
            await oauth.RefreshAsync(App(), "ws:out", store);
            store.FailReads = true;
            PandaDocOAuthGrant? held = null;
            var error = await Catch(async () => held = await oauth.ReadGrantAsync(store, "ws:out", CancellationToken.None));
            check(error == null && held?.AccessToken == "access-2" && tokens.Calls == 1, "a token store read failure returns the grant this process could not save instead of throwing");
        }

        // Registry: a still-valid token keeps working through a store outage; with no valid token the store error surfaces.
        var routerOptions = Quiet();
        routerOptions.TokenStoreWriteAttempts = 1;
        routerOptions.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var refreshTokens = new TokenScript { Body = Rotated };
        using var registryOAuth = new PandaDocOAuth(routerOptions, refreshTokens);
        var toggle = new ToggleStore();
        var router = new HardeningRouter();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), routerOptions, router, registryOAuth, App(), toggle);
        toggle.Inner.Write("ws:valid", Grant("ws:valid", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(5)));
        await registry.ConnectOAuthAsync("valid", "Valid");
        toggle.FailReads = true;
        toggle.FailWrites = true;
        HttpStatusCode? status = null;
        var down = await Catch(async () =>
        {
            using var response = await registry.For("valid").Client.HttpClient.GetAsync(Documents);
            status = response.StatusCode;
        });
        check(down == null && status == HttpStatusCode.OK && router.Authorizations[^1] == "Bearer access-1" && refreshTokens.Calls == 0,
            "a store read failure during a proactive refresh does not fail the call while the access token in use is still valid");

        // Reads come back, writes still fail: the refresh rotates into an unsaved grant. Then reads fail again.
        registryOAuth.Forget("ws:valid");
        toggle.FailReads = false;
        using (var response = await registry.For("valid").Client.HttpClient.GetAsync(Documents))
        {
        }

        var unsavedHeld = registryOAuth.HasUnsavedGrant("ws:valid");
        toggle.FailReads = true;
        status = null;
        var unsavedDown = await Catch(async () =>
        {
            using var response = await registry.For("valid").Client.HttpClient.GetAsync(Documents);
            status = response.StatusCode;
        });
        check(unsavedHeld && unsavedDown == null && status == HttpStatusCode.OK && router.Authorizations[^1] == "Bearer access-2" && refreshTokens.Calls == 1,
            "with an unsaved refreshed grant in memory, a token store outage does not fail calls: the unsaved grant keeps being sent");

        using var expiredOAuth = new PandaDocOAuth(routerOptions, new TokenScript { Body = Rotated });
        var expiredStore = new ToggleStore();
        using var expiredRegistry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), routerOptions, new HardeningRouter(), expiredOAuth, App(), expiredStore);
        expiredStore.Inner.Write("ws:gone", Grant("ws:gone", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddSeconds(-5)));
        await expiredRegistry.ConnectOAuthAsync("gone", "Gone");
        expiredStore.FailReads = true;
        var surfaced = await Catch(async () =>
        {
            using var response = await expiredRegistry.For("gone").Client.HttpClient.GetAsync(Documents);
        });
        check(surfaced != null, "with no valid access token, a token store outage still surfaces as an error");
    }

    private static async Task AbandonDuringExchangeIsFinal(Action<bool, string> check)
    {
        var options = Quiet();
        var tokens = new TokenScript
        {
            Body = "{\"access_token\":\"access-ab\",\"refresh_token\":\"refresh-ab\",\"token_type\":\"Bearer\",\"expires_in\":864000}",
            Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new PandaDocMemoryTokenStore();
        var router = new HardeningRouter { Respond = (request, auth, body) => Json(HttpStatusCode.OK, "{\"workspace\":\"ws-ab\",\"user_id\":\"user-ab\"}") };
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        using var cancel = new CancellationTokenSource();
        var completing = registry.CompleteAuthorizationAsync("AB", Redirect("code-ab", start.State), start, null, cancel.Token);
        await WaitFor(() => tokens.Calls > 0);
        cancel.Cancel();
        await Catch(() => completing);
        await registry.AbandonAuthorizationAsync(start.State);
        tokens.Hold.TrySetResult();
        await Task.Delay(200);
        var revived = store.Read("pending:" + start.State) != null;
        var retried = await Catch(() => registry.RetryAuthorizationAsync("AB", start.State));
        check(!revived && retried is PandaDocRejectedException && store.Read(PandaDocCredential.CredentialIdFor("ws-ab")) == null,
            "an approval abandoned while its code exchange was in flight stays abandoned: the pending row is not written and cannot be bound");

        var shortOptions = Quiet();
        shortOptions.PendingAuthorizationLifetime = TimeSpan.FromMilliseconds(50);
        shortOptions.AuthorizationStateLifetime = TimeSpan.FromMilliseconds(50);
        shortOptions.AuthorizationDrainTimeout = TimeSpan.FromMilliseconds(10);
        using var shortRegistry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), shortOptions, new HardeningRouter(), oauth, App(), new PandaDocMemoryTokenStore());
        for (var i = 0; i < 5; i++)
        {
            var issued = await shortRegistry.AuthorizeAsync();
            await shortRegistry.AbandonAuthorizationAsync(issued.State);
        }

        var held = shortRegistry.AbandonedCount;
        await Task.Delay(100);
        await shortRegistry.AuthorizeAsync();
        check(held == 5 && shortRegistry.AbandonedCount == 0, "abandon tombstones lapse after PendingAuthorizationLifetime, AuthorizationStateLifetime, and the drain wait, and are swept");
    }

    private static async Task WorkspaceListExactlyFull(Action<bool, string> check)
    {
        var options = Quiet();
        options.WorkspaceListPageSize = 2;
        options.WorkspaceListMaxPages = 2;
        var full = 2;
        var pages = new HardeningRouter
        {
            Respond = (request, auth, body) =>
            {
                var query = request.RequestUri?.Query ?? "";
                var page = int.Parse(HttpUtility.ParseQueryString(query)["page"] ?? "1");
                return page <= full
                    ? Json(HttpStatusCode.OK, "{\"results\":[{\"id\":\"w" + page + "a\",\"name\":\"A\"},{\"id\":\"w" + page + "b\",\"name\":\"B\"}]}")
                    : Json(HttpStatusCode.OK, "{\"results\":[]}");
            }
        };
        using var org = OrgClient(options, pages);
        using var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), null, null, null);
        IReadOnlyList<WorkspaceListItem>? listed = null;
        var error = await Catch(async () => listed = await registry.ListAsync());
        check(error == null && listed?.Count == 4 && pages.Calls == 3, "an organization with exactly WorkspaceListMaxPages full pages of workspaces lists completely");
        full = 3;
        var over = await Catch(() => registry.ListAsync());
        check(over is PandaDocRejectedException, "an organization with more than WorkspaceListMaxPages full pages still throws");
    }

    private static async Task WalkReportsTruncatedWorkspaces(Action<bool, string> check)
    {
        var options = Quiet();
        options.WebhookEventPageSize = 1;
        options.WebhookEventMaxPages = 1;
        var router = new HardeningRouter
        {
            Respond = (req, auth, body) => auth.Contains("key-many", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, "{\"items\":[{\"uuid\":\"6680b700-cbb8-4ab9-bf99-15d1cb4ab9f2\",\"type\":\"document_state_changed\",\"error\":\"TIMEOUT_ERROR\"}]}")
                : Json(HttpStatusCode.OK, "{\"items\":[]}")
        };
        using var registry = Registry(options, router);
        registry.ConnectApiKey("many", "Many", "key-many");
        registry.ConnectApiKey("none", "None", "key-none");
        IPandaDocWorkspaces injected = registry;
        var skipped = new List<PandaDocSkippedWorkspace>();
        var seen = 0;
        var error = await Catch(async () =>
        {
            await foreach (var _ in injected.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1), null, skipped))
            {
                seen++;
            }
        });
        check(error == null && seen == 1 && skipped.Count == 1 && skipped[0].WorkspaceId == "many" && skipped[0].Kind == PandaDocSkipKind.Truncated && skipped[0].Error is PandaDocPageLimitException limit && limit.ResumePage == 2,
            "a workspace whose failed-delivery walk fills its page cap is reported as truncated, with its resume page, through the interface");
        var plain = await Catch(async () =>
        {
            await foreach (var _ in injected.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1)))
            {
            }
        });
        check(plain is PandaDocWorkspaceWalkException walk && walk.Skipped.Count == 1 && walk.Skipped[0].Kind == PandaDocSkipKind.Truncated && walk.InnerExceptions[0] is PandaDocPageLimitException,
            "a failed-delivery walk without a skipped list throws after the last workspace instead of looking complete when a workspace was truncated");
    }

    private const string RotatedAgain = "{\"access_token\":\"access-3\",\"refresh_token\":\"refresh-3\",\"token_type\":\"Bearer\",\"expires_in\":864000}";

    private static IPandaDocTokenStoreAsync GuardedOf(PandaDocWorkspaces registry)
    {
        return (IPandaDocTokenStoreAsync)typeof(PandaDocWorkspaces).GetField("_guarded", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(registry)!;
    }

    private static async Task UnsavedGrantWritesAreSerialized(Action<bool, string> check)
    {
        // Guarded store: a retry of the unsaved grant from outside the refresh must not land between the refresh's own write tries.
        var options = Quiet();
        options.TokenStoreWriteAttempts = 2;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(300);
        var tokens = new TokenScript();
        tokens.BodiesInOrder.Add(Rotated);
        tokens.BodiesInOrder.Add(RotatedAgain);
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new ScriptedWriteStore();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, new HardeningRouter(), oauth, App(), store);
        var guarded = GuardedOf(registry);
        store.Inner.Write("ws:serial", Grant("ws:serial", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        store.FailWrites = 2;
        var first = await oauth.RefreshAsync(App(), "ws:serial", guarded);
        tokens.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = oauth.RefreshCoreAsync(App(), "ws:serial", guarded, "access-2", false, CancellationToken.None);
        await WaitFor(() => tokens.Calls == 2);
        await Task.Delay(350);
        var writes = store.WriteCalls;
        store.FailWrites = 1;
        tokens.Hold.SetResult();
        await WaitFor(() => store.WriteCalls > writes);
        var outside = await oauth.ReadGrantAsync(guarded, "ws:serial", CancellationToken.None);
        var rotated = await second;
        check(first.RefreshToken == "refresh-2" && rotated.RefreshToken == "refresh-3" && store.Inner.Read("ws:serial")?.RefreshToken == "refresh-3" && !oauth.HasUnsavedGrant("ws:serial") && tokens.Calls == 2,
            "a guarded write skipped because a retry of the unsaved grant stored it first is not taken as success: the next refresh's grant still lands");

        // Plain store: a retry of the unsaved grant that is mid-write must not overwrite the grant a refresh stores after it.
        var plainOptions = Quiet();
        plainOptions.TokenStoreWriteAttempts = 1;
        plainOptions.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var plainTokens = new TokenScript();
        plainTokens.BodiesInOrder.Add(Rotated);
        plainTokens.BodiesInOrder.Add(RotatedAgain);
        using var plainOAuth = new PandaDocOAuth(plainOptions, plainTokens);
        var plain = new ScriptedWriteStore { FailWrites = 1 };
        plain.Inner.Write("ws:plain", Grant("ws:plain", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        await plainOAuth.RefreshAsync(App(), "ws:plain", plain);
        await Task.Delay(30);
        plain.PauseNextWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = plainOAuth.ReadGrantAsync(plain, "ws:plain", CancellationToken.None).AsTask();
        await WaitFor(() => plain.WriteEntered.Task.IsCompleted);
        var refresh = plainOAuth.RefreshCoreAsync(App(), "ws:plain", plain, "access-2", false, CancellationToken.None);
        await Task.Delay(100);
        plain.PauseNextWrite.SetResult();
        await retry;
        var latest = await refresh;
        check(latest.RefreshToken == "refresh-3" && plain.Inner.Read("ws:plain")?.RefreshToken == "refresh-3" && plainTokens.Calls == 2 && !plainOAuth.HasUnsavedGrant("ws:plain"),
            "a retry of an unsaved grant on a plain store never overwrites the grant a later refresh stored");
    }

    private static async Task RefusedUnsavedGrantSurfacesReauthorization(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMinutes(1);
        var tokens = new GateTokens
        {
            Respond = body => body.Contains("refresh_token=refresh-1", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, Rotated)
                : Json(HttpStatusCode.BadRequest, InvalidGrant)
        };
        var router = new HardeningRouter { Respond = (request, auth, body) => Json(HttpStatusCode.Unauthorized, "{}") };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new ScriptedWriteStore();
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        store.Inner.Write("ws:loop", Grant("ws:loop", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddDays(300)));
        await registry.ConnectOAuthAsync("loop", "Loop");
        store.FailWrites = int.MaxValue;
        Exception? last = null;
        for (var i = 0; i < 6; i++)
        {
            last = await Catch(async () =>
            {
                using var response = await registry.For("loop").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
            });
        }

        check(last is PandaDocReauthorizationRequiredException && registry.Connected()[0].NeedsReauthorization && tokens.Calls == 2,
            "when PandaDoc refuses a grant the store never saved, the stale grant it replaced is not adopted: reauthorization surfaces and the token endpoint is not called again");
    }

    private static async Task ExchangedGrantBindsWithoutPendingRow(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 1;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var tokens = new TokenScript { Body = "{\"access_token\":\"access-x\",\"refresh_token\":\"refresh-x\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new ScriptedWriteStore { FailWhen = id => id.StartsWith("pending:", StringComparison.Ordinal) };
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-x\",\"workspace\":\"ws-x\"}" };
        using var registry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, router, oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        var error = await Catch(async () =>
        {
            var connected = await registry.CompleteAuthorizationAsync("X", Redirect("code-x", start.State), start);
            if (connected.WorkspaceId != "ws-x")
            {
                throw new InvalidOperationException("wrong workspace");
            }
        });
        check(error == null && store.Inner.Read(PandaDocCredential.CredentialIdFor("ws-x"))?.RefreshToken == "refresh-x" && tokens.Calls == 1,
            "an exchanged grant whose pending row could not be stored is bound from the grant in hand and stored under the workspace credential");

        var abandonTokens = new TokenScript { Body = tokens.Body };
        using var abandonOAuth = new PandaDocOAuth(options, abandonTokens);
        var abandonStore = new ScriptedWriteStore { FailWhen = id => id.StartsWith("pending:", StringComparison.Ordinal) };
        var held = new DocumentTail { MemberBody = router.MemberBody, HoldMembers = true };
        using var abandonRegistry = new PandaDocWorkspaces(PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N")), options, held, abandonOAuth, App(), abandonStore);
        var abandoned = await abandonRegistry.AuthorizeAsync();
        var completing = abandonRegistry.CompleteAuthorizationAsync("X", Redirect("code-y", abandoned.State), abandoned);
        await WaitFor(() => held.MembersEntered.Task.IsCompleted);
        await abandonRegistry.AbandonAuthorizationAsync(abandoned.State);
        held.Release.TrySetResult();
        var refused = await Catch(() => completing);
        check(refused is PandaDocRejectedException && abandonStore.Inner.Read(PandaDocCredential.CredentialIdFor("ws-x")) == null,
            "an approval abandoned while its unsaved exchanged grant was binding is not revived");
    }

    private static async Task WorkspaceListNeedsResults(Action<bool, string> check)
    {
        var options = Quiet();
        var empty = new HardeningRouter { Respond = (request, auth, body) => Json(HttpStatusCode.OK, "{}") };
        using var org = OrgClient(options, empty);
        using var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), null, null, null);
        var error = await Catch(() => registry.ListAsync());
        check(error is PandaDocApiException api && api.StatusCode == 200 && error.Data[PandaDocOutcome.MethodKey] as string == "GET",
            "a 2xx workspace list without results throws a GET PandaDocApiException instead of ending the list as complete");

        var paged = Quiet();
        paged.WorkspaceListPageSize = 2;
        var pages = new HardeningRouter
        {
            Respond = (request, auth, body) => (request.RequestUri?.Query ?? "").Contains("page=1", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, "{\"results\":[{\"id\":\"w1\",\"name\":\"One\"},null]}")
                : Json(HttpStatusCode.OK, "{\"results\":[{\"id\":\"w2\",\"name\":\"Two\"}]}")
        };
        using var pagedOrg = OrgClient(paged, pages);
        using var pagedRegistry = new PandaDocWorkspaces(pagedOrg, paged, new HardeningRouter(), null, null, null);
        var listed = await pagedRegistry.ListAsync();
        check(listed.Count == 2 && listed[1].Id == "w2" && pages.Calls == 2, "a full workspace page with a null row is still a full page, so the list goes on to the next page");
    }

    private static PandaDocClient OrgClient(PandaDocClientOptions options, HttpMessageHandler transport)
    {
        var http = new HttpClient(new PandaDocResilienceHandler(options, transport)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key org-admin");
        return new PandaDocClient(http, options);
    }

    private static async Task DisposeRefusesNewTokenPosts(Action<bool, string> check)
    {
        var options = Quiet();
        options.Policies[PandaDocRetryClass.Once].AttemptTimeout = TimeSpan.FromSeconds(30);
        options.AuthorizationDrainTimeout = TimeSpan.FromMilliseconds(500);
        var tokens = new GateTokens
        {
            Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            HoldWhen = body => body.Contains("refresh_token=refresh-held", StringComparison.Ordinal)
        };
        var oauth = new PandaDocOAuth(options, tokens);
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:held", Grant("ws:held", "access-held", "refresh-held", DateTimeOffset.UtcNow.AddMinutes(1)));
        store.Write("ws:late", Grant("ws:late", "access-late", "refresh-late", DateTimeOffset.UtcNow.AddMinutes(1)));
        var held = oauth.RefreshAsync(App(), "ws:held", store);
        await WaitFor(() => tokens.Entered.Task.IsCompleted);
        var disposing = Task.Run(oauth.Dispose);
        await Task.Delay(100);
        var late = await Catch(() => oauth.RefreshAsync(App(), "ws:late", store));
        var lateDuringDrain = !disposing.IsCompleted;
        await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        var aborted = await Catch(() => held.WaitAsync(TimeSpan.FromSeconds(5)));
        tokens.Hold.TrySetResult();
        check(lateDuringDrain && late is ObjectDisposedException && tokens.Calls == 1 && store.Read("ws:late")?.RefreshToken == "refresh-late", "a refresh that reaches its send point after Dispose began throws ObjectDisposedException and sends nothing");
        check(aborted is ObjectDisposedException && aborted is not PandaDocTimeoutException, "a token POST aborted by Dispose after the drain wait reports ObjectDisposedException, not an attempt timeout");
    }

    private static async Task RotationDuringRefusalIsAdopted(Action<bool, string> check)
    {
        var store = new RotateOnReadStore();
        var tokens = new GateTokens
        {
            Respond = _ =>
            {
                store.Armed = true;
                return Json(HttpStatusCode.BadRequest, InvalidGrant);
            }
        };
        var router = new HardeningRouter { Respond = (request, auth, body) => auth == "Bearer access-g2" ? Json(HttpStatusCode.OK, "{\"results\":[]}") : Json(HttpStatusCode.Unauthorized, "{}") };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var registry = new PandaDocWorkspaces(org, options, router, oauth, App(), store);
        store.Inner.Write("ws:race", Grant("ws:race", "access-g1", "refresh-g1", DateTimeOffset.UtcNow.AddDays(300)));
        registry.ConnectOAuth("race", "Race");
        HttpStatusCode? status = null;
        var error = await Catch(async () =>
        {
            using var response = await registry.For("race").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
            status = response.StatusCode;
        });
        check(error == null && status == HttpStatusCode.OK && !registry.Connected()[0].NeedsReauthorization && tokens.Calls == 1 && router.Authorizations[^1] == "Bearer access-g2", "a grant another instance stores after invalid_grant is adopted, not recorded as the refused grant");
    }

    private static async Task StoreWriteFailureKeepsRotatedGrant(Action<bool, string> check)
    {
        var options = Quiet();
        options.TokenStoreWriteAttempts = 3;
        options.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        var tokens = new TokenScript { Body = Rotated };
        using (var oauth = new PandaDocOAuth(options, tokens))
        {
            var store = new FailingWriteStore { FailWrites = 2 };
            store.Inner.Write("ws:flaky", Grant("ws:flaky", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
            var grant = await oauth.RefreshAsync(App(), "ws:flaky", store);
            check(grant.AccessToken == "access-2" && store.Inner.Read("ws:flaky")?.RefreshToken == "refresh-2" && store.WriteCalls == 3 && !oauth.HasUnsavedGrant("ws:flaky"), "a failed token store write after a refresh is retried TokenStoreWriteAttempts times");
        }

        var notices = new List<PandaDocCallNotice>();
        var reporting = Quiet();
        reporting.TokenStoreWriteAttempts = 2;
        reporting.TokenStoreWriteRetryDelay = TimeSpan.FromMilliseconds(10);
        reporting.AccessTokenRefreshLead = TimeSpan.FromSeconds(30);
        reporting.OnCall = notice =>
        {
            lock (notices)
            {
                notices.Add(notice);
            }
        };
        var down = new TokenScript { Body = Rotated };
        using var keeping = new PandaDocOAuth(reporting, down);
        var broken = new FailingWriteStore { FailWrites = int.MaxValue };
        broken.Inner.Write("ws:down", Grant("ws:down", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        var kept = await Catch(async () =>
        {
            var grant = await keeping.RefreshAsync(App(), "ws:down", broken);
            if (grant.RefreshToken != "refresh-2")
            {
                throw new InvalidOperationException("rotated grant not returned");
            }
        });
        var again = await keeping.RefreshCoreAsync(App(), "ws:down", broken, "access-1", false, CancellationToken.None);
        int reported;
        lock (notices)
        {
            reported = notices.Count(notice => notice.Operation.EndsWith("/oauth2/access_token", StringComparison.Ordinal));
        }

        check(kept == null && again.RefreshToken == "refresh-2" && down.Calls == 1 && broken.WriteCalls == 2 && keeping.HasUnsavedGrant("ws:down") && reported == 1, "when every store write fails the rotated grant is still returned and used in memory, the spent token is not resent, and the failure is reported once through OnCall");
        broken.FailWrites = 0;
        await Task.Delay(30);
        await keeping.EnsureFreshAsync(App(), "ws:down", broken);
        check(broken.Inner.Read("ws:down")?.RefreshToken == "refresh-2" && !keeping.HasUnsavedGrant("ws:down") && down.Calls == 1, "a grant the store could not save is written on a later call for that credential");

        var zero = Quiet();
        zero.TokenStoreWriteAttempts = 0;
        var many = Quiet();
        many.TokenStoreWriteAttempts = 11;
        var noDelay = Quiet();
        noDelay.TokenStoreWriteRetryDelay = TimeSpan.Zero;
        var longDelay = Quiet();
        longDelay.TokenStoreWriteRetryDelay = TimeSpan.FromMinutes(2);
        check(Throws<ArgumentOutOfRangeException>(zero.Validate) && Throws<ArgumentOutOfRangeException>(many.Validate) && Throws<ArgumentOutOfRangeException>(noDelay.Validate) && Throws<ArgumentOutOfRangeException>(longDelay.Validate) && Quiet().TokenStoreWriteAttempts == 3 && Quiet().TokenStoreWriteRetryDelay == TimeSpan.FromMilliseconds(200), "TokenStoreWriteAttempts is 1 through 10 (default 3) and TokenStoreWriteRetryDelay is positive through 1 minute (default 200 ms)");
    }

    private static async Task InfiniteTokenTimeoutsAreBounded(Action<bool, string> check)
    {
        var direct = Quiet();
        direct.Policies[PandaDocRetryClass.Once].OverallTimeout = Timeout.InfiniteTimeSpan;
        direct.Policies[PandaDocRetryClass.Once].AttemptTimeout = Timeout.InfiniteTimeSpan;
        direct.AuthorizationDrainTimeout = TimeSpan.FromMilliseconds(200);
        var hung = new TokenScript { Body = Rotated, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var oauth = new PandaDocOAuth(direct, hung))
        {
            var store = new PandaDocMemoryTokenStore();
            store.Write("ws:hung", Grant("ws:hung", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddSeconds(-1)));
            var error = await Catch(() => oauth.RefreshAsync(App(), "ws:hung", store).WaitAsync(TimeSpan.FromSeconds(3)));
            check(error is PandaDocTimeoutException timedOut && timedOut.Sent, "a token POST ends at AuthorizationDrainTimeout when the Once attempt and overall timeouts are both infinite");
        }

        hung.Hold.TrySetResult();
        var options = Quiet();
        options.Policies[PandaDocRetryClass.Once].OverallTimeout = Timeout.InfiniteTimeSpan;
        options.Policies[PandaDocRetryClass.Once].AttemptTimeout = Timeout.InfiniteTimeSpan;
        options.AuthorizationDrainTimeout = TimeSpan.FromMilliseconds(300);
        var tokens = new TokenScript { Body = Rotated, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var owned = new PandaDocOAuth(options, tokens);
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), owned, App(), new PandaDocMemoryTokenStore(), ownsOrganization: true);
        registry.TokenStore.Write("ws:inf", Grant("ws:inf", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddSeconds(30)));
        registry.ConnectOAuth("inf", "Inf");
        var call = registry.For("inf").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        await WaitFor(() => tokens.Calls > 0);
        var disposing = Task.Run(registry.Dispose);
        var finished = await Task.WhenAny(disposing, Task.Delay(3000)) == disposing;
        tokens.Hold.TrySetResult();
        await Catch(async () => { using var response = await call; });
        check(finished, "disposing a registry with a hung token POST and infinite Once timeouts returns within AuthorizationDrainTimeout");
    }

    private static Task DrainCountsRateLimitWaits(Action<bool, string> check)
    {
        var options = Quiet();
        options.Policies[PandaDocRetryClass.Once].AttemptTimeout = TimeSpan.FromSeconds(1);
        options.AuthorizationRateLimitRetries = 2;
        options.RateLimitMaxDelay = TimeSpan.FromSeconds(10);
        options.AuthorizationDrainTimeout = TimeSpan.FromHours(1);
        var full = options.AuthorizationDrainWait();
        options.AuthorizationDrainTimeout = TimeSpan.FromSeconds(5);
        var capped = options.AuthorizationDrainWait();
        options.Policies[PandaDocRetryClass.Once].AttemptTimeout = Timeout.InfiniteTimeSpan;
        options.Policies[PandaDocRetryClass.Once].OverallTimeout = TimeSpan.FromSeconds(7);
        var overall = options.AuthorizationAttemptTimeout();
        var stored = Quiet();
        stored.Policies[PandaDocRetryClass.Once].AttemptTimeout = TimeSpan.FromSeconds(1);
        stored.AuthorizationRateLimitRetries = 2;
        stored.RateLimitMaxDelay = TimeSpan.FromSeconds(10);
        stored.TokenStoreWriteAttempts = 4;
        stored.TokenStoreWriteRetryDelay = TimeSpan.FromSeconds(2);
        stored.AuthorizationDrainTimeout = TimeSpan.FromHours(1);
        var withStore = stored.AuthorizationDrainWait();
        stored.AuthorizationDrainTimeout = TimeSpan.FromSeconds(25);
        var storeCapped = stored.AuthorizationDrainWait();
        check(withStore == TimeSpan.FromSeconds(29) && storeCapped == TimeSpan.FromSeconds(25), "the dispose drain also counts the waits between token store write tries, still capped by AuthorizationDrainTimeout");
        check(full == TimeSpan.FromSeconds(23) + TimeSpan.FromMilliseconds(400) && capped == TimeSpan.FromSeconds(5) && overall == TimeSpan.FromSeconds(7), "the dispose drain counts every try and every 429 wait, capped by AuthorizationDrainTimeout; an infinite attempt timeout falls back to the overall timeout");
        var zero = Quiet();
        zero.AuthorizationDrainTimeout = TimeSpan.Zero;
        var infinite = Quiet();
        infinite.AuthorizationDrainTimeout = Timeout.InfiniteTimeSpan;
        var tooLong = Quiet();
        tooLong.AuthorizationDrainTimeout = TimeSpan.FromDays(2);
        check(Throws<ArgumentOutOfRangeException>(zero.Validate) && Throws<ArgumentOutOfRangeException>(infinite.Validate) && Throws<ArgumentOutOfRangeException>(tooLong.Validate), "AuthorizationDrainTimeout must be positive and finite");
        return Task.CompletedTask;
    }

    private static async Task RetiredSlotsReleaseClientCount(Action<bool, string> check)
    {
        var requests = new PandaDocWorkspaceSlots(0);
        var binding = new RetiredBinding();
        binding.Slots.Retire();
        using var invoker = new HttpMessageInvoker(new PandaDocWorkspaceHandler(new HardeningRouter(), binding, Quiet(), requests));
        var error = await Catch(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents), CancellationToken.None));
        var closed = false;
        requests.Retire(() => closed = true);
        check(error is ObjectDisposedException && requests.InFlight == 0 && closed, "a send refused by retired workspace slots gives back the client's request count so a superseded client closes");
    }

    private static Task PendingGrantHidesState(Action<bool, string> check)
    {
        var pending = Grant("pending:secret-state-value", "a", "r", DateTimeOffset.UtcNow).ToString();
        var bound = Grant("ws:shown", "a", "r", DateTimeOffset.UtcNow).ToString();
        check(!pending.Contains("secret-state-value", StringComparison.Ordinal) && pending.Contains("pending:", StringComparison.Ordinal) && bound.Contains("ws:shown", StringComparison.Ordinal), "a pending grant's ToString hides its OAuth state");
        return Task.CompletedTask;
    }

    private static async Task WalkEndsOnDispose(Action<bool, string> check)
    {
        var router = new HardeningRouter
        {
            Respond = (req, auth, body) => auth.Contains("key-a", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, "{\"items\":[{\"uuid\":\"6680b700-cbb8-4ab9-bf99-15d1cb4ab9f2\",\"type\":\"document_state_changed\",\"error\":\"TIMEOUT_ERROR\"}]}")
                : Json(HttpStatusCode.OK, "{\"items\":[]}")
        };
        var registry = Registry(Quiet(), router);
        registry.ConnectApiKey("a", "A", "key-a");
        registry.ConnectApiKey("b", "B", "key-b");
        var seen = 0;
        var error = await Catch(async () =>
        {
            await foreach (var _ in registry.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1)))
            {
                seen++;
                registry.Dispose();
            }
        });
        var bSent = router.Authorizations.Exists(a => a.Contains("key-b", StringComparison.Ordinal));
        check(seen == 1 && error is ObjectDisposedException && !bSent, "disposing the registry mid-walk ends the failed-delivery walk with ObjectDisposedException instead of dropping the rest");
    }

    private sealed class RetiredBinding : IPandaDocWorkspaceBinding
    {

        public string WorkspaceId => "retired";

        public PandaDocWorkspaceSlots Slots { get; } = new PandaDocWorkspaceSlots(0);

        public bool CanRefresh => false;

        public (PandaDocCredential Credential, int Generation) Pin()
        {
            return (null!, 0);
        }

        public bool Still(PandaDocCredential credential, int generation)
        {
            return false;
        }

        public Task EnsureFreshAsync(PandaDocCredential credential, int generation, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<bool> RefreshAfterUnauthorizedAsync(PandaDocCredential credential, int generation, string sentSecret, CancellationToken cancellationToken)
        {
            return Task.FromResult(false);
        }

    }

    private static async Task<(string? Refresh, string? Access)> RefreshDuring(System.Action<PandaDocWorkspaces, PandaDocMemoryTokenStore> during)
    {
        var options = Quiet();
        var tokens = new TokenScript { Body = Rotated, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new PandaDocMemoryTokenStore();
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), oauth, App(), store);
        store.Write("ws:a", Grant("ws:a", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddSeconds(30)));
        registry.ConnectOAuth("a", "A");
        var call = registry.For("a").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        await WaitFor(() => tokens.Calls > 0);
        during(registry, store);
        tokens.Hold.TrySetResult();
        await Catch(async () => { using var response = await call; });
        await WaitFor(() => store.Read("ws:a")?.RefreshToken != "refresh-1");
        var stored = store.Read("ws:a");
        registry.Dispose();
        return (stored?.RefreshToken, stored?.AccessToken);
    }

    private static async Task RotatedGrantSurvivesRegistryChanges(Action<bool, string> check)
    {
        var disposed = await RefreshDuring((registry, _) => registry.Dispose());
        check(disposed.Refresh == "refresh-2", "a refresh POST in flight when the registry is disposed still stores the rotated refresh token");
        var switched = await RefreshDuring((registry, _) => registry.ConnectApiKey("a", "A", "key-a"));
        check(switched.Refresh == "refresh-2", "a refresh POST in flight across a switch to an API key still stores the rotated refresh token");
        var owner = await RefreshDuring((registry, _) => registry.ConnectOAuth("a", "A", "other-owner"));
        check(owner.Refresh == "refresh-2", "a refresh POST in flight across a quota-owner change still stores the rotated refresh token");
        var disconnected = await RefreshDuring((registry, _) => registry.Disconnect("a"));
        check(disconnected.Refresh == null, "a refresh POST in flight across a disconnect does not bring the grant back");
        var newer = await RefreshDuring((registry, store) =>
        {
            store.Write("ws:a", Grant("ws:a", "access-9", "refresh-9", DateTimeOffset.UtcNow.AddDays(1)));
            registry.ConnectOAuth("a", "A");
        });
        check(newer.Refresh == "refresh-9" && newer.Access == "access-9", "a refresh POST in flight does not overwrite a newer approval");
    }

    private static async Task OwnedOAuthDisposeWaitsForRefresh(Action<bool, string> check)
    {
        var options = Quiet();
        var tokens = new TokenScript { Body = Rotated, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var oauth = new PandaDocOAuth(options, tokens);
        var store = new PandaDocMemoryTokenStore();
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), oauth, App(), store, ownsOrganization: true);
        store.Write("ws:own", Grant("ws:own", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddSeconds(30)));
        registry.ConnectOAuth("own", "Own");
        var call = registry.For("own").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        await WaitFor(() => tokens.Calls > 0);
        var disposing = Task.Run(registry.Dispose);
        await Task.Delay(50);
        var waited = !disposing.IsCompleted;
        tokens.Hold.TrySetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        await Catch(async () => { using var response = await call; });
        check(waited && store.Read("ws:own")?.RefreshToken == "refresh-2", "disposing a registry that owns its PandaDocOAuth waits for a sent refresh to store its rotated grant");
    }

    private static async Task WalkSkipsFailingWorkspace(Action<bool, string> check)
    {
        var router = new HardeningRouter
        {
            Respond = (req, auth, body) => auth.Contains("access-a", StringComparison.Ordinal)
                ? Json(HttpStatusCode.Unauthorized, "{}")
                : Json(HttpStatusCode.OK, "{\"items\":[]}")
        };
        var tokens = new TokenScript { Body = Rotated };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        using var registry = Registry(Quiet(), router, oauth, App());
        registry.TokenStore.Write("ws:a", Grant("ws:a", "access-a", "", DateTimeOffset.UtcNow.AddDays(1)));
        registry.ConnectOAuth("a", "A");
        registry.ConnectApiKey("b", "B", "key-b");
        var skipped = new List<PandaDocSkippedWorkspace>();
        var error = await Catch(async () =>
        {
            await foreach (var _ in registry.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1), null, skipped))
            {
            }
        });
        var bSeen = router.Authorizations.Exists(a => a.Contains("key-b", StringComparison.Ordinal));
        var plain = await Catch(async () =>
        {
            await foreach (var _ in registry.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1)))
            {
            }
        });
        check(error == null && bSeen && skipped.Count == 1 && skipped[0].WorkspaceId == "a" && skipped[0].Kind == PandaDocSkipKind.Failed && skipped[0].Error is PandaDocReauthorizationRequiredException, "the failed-delivery walk skips a workspace that fails, reports it, and goes on to the next");
        check(plain is PandaDocWorkspaceWalkException walk && walk.Skipped.Count == 1 && walk.Skipped[0].WorkspaceId == "a" && walk.InnerExceptions[0] is PandaDocReauthorizationRequiredException,
            "the failed-delivery walk without a skipped list still visits every workspace, then throws naming the one that failed");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var cancelled = await Catch(async () =>
        {
            await foreach (var _ in registry.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1), null, skipped, cancel.Token))
            {
            }
        });
        check(cancelled is OperationCanceledException, "cancellation still ends the failed-delivery walk");
    }

    private static async Task ProvisionCancelIsTyped(Action<bool, string> check)
    {
        var script = new ProvisionHold();
        var options = Quiet();
        var http = new HttpClient(new PandaDocResilienceHandler(options, script)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key org-admin");
        using var org = new PandaDocClient(http, options);
        using var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), null, null, null);
        using var cancel = new CancellationTokenSource();
        var provisioning = registry.ProvisionApiKeyAsync(new PandaDocWorkspaceProvision { Name = "Cancel", ServiceUserEmail = "svc@example.test" }, cancel.Token);
        await WaitFor(() => script.UserEntered.Task.IsCompleted);
        cancel.Cancel();
        var error = await Catch(() => provisioning);
        check(error is PandaDocProvisioningException typed && typed.WorkspaceId == "ws-cancel" && !typed.ApiKeyCreated && typed.InnerException is OperationCanceledException, "a provisioning cancel after the workspace exists is typed with the workspace id and keeps the cancellation inside");
    }

    private static async Task StoreLocksArePerCredential(Action<bool, string> check)
    {
        var store = new KeyBlockStore { BlockId = "ws:slow" };
        await store.WriteAsync("ws:slow", Grant("ws:slow", "t-slow", "r-slow", DateTimeOffset.UtcNow.AddDays(1)));
        await store.WriteAsync("ws:fast", Grant("ws:fast", "t-fast", "r-fast", DateTimeOffset.UtcNow.AddDays(1)));
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var registry = new PandaDocWorkspaces(org, Quiet(), new HardeningRouter(), null, null, store);
        var slow = registry.ConnectOAuthAsync("slow", "Slow");
        await WaitFor(() => store.Entered.Task.IsCompleted);
        var fast = await Catch(() => registry.ConnectOAuthAsync("fast", "Fast").WaitAsync(TimeSpan.FromSeconds(2)));
        var gone = await Catch(() => registry.DisconnectAsync("fast").WaitAsync(TimeSpan.FromSeconds(2)));
        check(fast == null && gone == null && !slow.IsCompleted, "a slow store call for one credential does not hold up store calls for another");
        store.OnRead = id => id == "ws:other" ? null : registry.DisconnectAsync("other");
        store.Block.TrySetResult();
        await slow.WaitAsync(TimeSpan.FromSeconds(2));
        await store.WriteAsync("ws:again", Grant("ws:again", "t", "r", DateTimeOffset.UtcNow.AddDays(1)));
        var reentered = await Catch(() => registry.ConnectOAuthAsync("again", "Again").WaitAsync(TimeSpan.FromSeconds(2)));
        check(reentered == null, "a store that calls the registry for another credential does not deadlock");
        check(registry.StoreLockCount == 0, "store locks are removed once no call holds or waits on them");
    }

    private static async Task CancelledCompletionIsSwept(Action<bool, string> check)
    {
        var options = Quiet();
        options.PendingAuthorizationLifetime = TimeSpan.FromMilliseconds(1);
        var tokens = new TokenScript { Body = Rotated, Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new PandaDocMemoryTokenStore();
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        using var cancel = new CancellationTokenSource();
        var completing = registry.CompleteAuthorizationAsync("Sweep", Redirect("cancel-code", start.State), start, null, cancel.Token);
        await WaitFor(() => tokens.Calls > 0);
        cancel.Cancel();
        var error = await Catch(() => completing);
        tokens.Hold.TrySetResult();
        var pendingId = "pending:" + start.State;
        await WaitFor(() => store.Read(pendingId) != null);
        var stored = store.Read(pendingId) != null;
        await Task.Delay(20);
        await registry.AuthorizeAsync();
        check(error is OperationCanceledException && stored && store.Read(pendingId) == null, "a completion cancelled after the code exchange is indexed and its pending grant is swept");
    }

    private static async Task SupersededClientCloses(Action<bool, string> check)
    {
        var router = new HardeningRouter { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var registry = Registry(Quiet(), router);
        registry.TokenStore.Write("ws:sup", Grant("ws:sup", "t-sup", "r-sup", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("sup", "Sup");
        var old = registry.For("sup");
        var holding = old.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents + "?hold=1"));
        await WaitFor(() => router.Entered.Task.IsCompleted);
        registry.ConnectApiKey("sup", "Sup", "key-sup");
        var next = registry.For("sup");
        var openWhileRunning = !old.IsClosed;
        router.Hold.TrySetResult();
        var response = await holding;
        var openWhileHeld = !old.IsClosed;
        response.Dispose();
        var fresh = await next.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        var freshStatus = fresh.StatusCode;
        fresh.Dispose();
        check(!ReferenceEquals(old, next) && openWhileRunning && openWhileHeld && old.IsClosed && !next.IsClosed && freshStatus == HttpStatusCode.OK, "a client built for a superseded identity closes once its own requests finish");
        var idle = registry.For("sup");
        registry.ConnectApiKey("sup", "Sup", "key-sup", "owner-2");
        check(idle.IsClosed, "an idle client built for a superseded identity closes at once");
    }

    private static async Task RefusedGrantKeepsFlag(Action<bool, string> check)
    {
        var router = new HardeningRouter();
        var tokens = new TokenScript { Status = HttpStatusCode.BadRequest, Body = InvalidGrant };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        using var registry = Registry(Quiet(), router, oauth, App());
        registry.TokenStore.Write("ws:ref", Grant("ws:ref", "access-r", "refresh-r", DateTimeOffset.UtcNow.AddSeconds(-1)));
        registry.ConnectOAuth("ref", "Ref");
        var error = await Catch(async () => { using var response = await registry.For("ref").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)); });
        var flagged = registry.Connected()[0].NeedsReauthorization;
        var again = registry.ConnectOAuth("ref", "Ref");
        registry.TokenStore.Write("ws:ref", Grant("ws:ref", "access-n", "refresh-n", DateTimeOffset.UtcNow.AddDays(1)));
        var renewed = registry.ConnectOAuth("ref", "Ref");
        check(error is PandaDocReauthorizationRequiredException && flagged && again.NeedsReauthorization && !renewed.NeedsReauthorization, "connecting the refused grant again keeps NeedsReauthorization; a different grant clears it");
    }

    private static async Task TokenGatesAreForgotten(Action<bool, string> check)
    {
        var tokens = new TokenScript { Body = Rotated };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        var store = new PandaDocMemoryTokenStore();
        for (var index = 0; index < 20; index++)
        {
            store.Write("ws:churn-" + index, Grant("ws:churn-" + index, "a", "r", DateTimeOffset.UtcNow.AddMinutes(1)));
            await oauth.RefreshAsync(App(), "ws:churn-" + index, store);
        }

        var afterRefresh = oauth.RememberedCredentials;
        var failing = new TokenScript { Status = HttpStatusCode.InternalServerError, Body = "{}" };
        using var failingOauth = new PandaDocOAuth(Quiet(), failing);
        using var registry = Registry(Quiet(), new HardeningRouter(), failingOauth, App());
        registry.TokenStore.Write("ws:gate", Grant("ws:gate", "a", "r", DateTimeOffset.UtcNow.AddSeconds(30)));
        registry.ConnectOAuth("gate", "Gate");
        using (await registry.For("gate").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)))
        {
        }

        var waiting = failingOauth.RememberedCredentials;
        registry.Disconnect("gate");
        check(afterRefresh == 0 && waiting == 1 && failingOauth.RememberedCredentials == 0, "token POST gates leave when unused and a disconnect forgets the refresh wait");
    }

    private static async Task FailuresNoteMethod(Action<bool, string> check)
    {
        var router = new DocumentTail { MemberStatus = HttpStatusCode.InternalServerError, MemberBody = "{}" };
        using var registry = Registry(Quiet(), router);
        var member = await Catch(() => registry.ConnectOAuthGrantAsync("M", Grant("pending:m", "t", "r", DateTimeOffset.UtcNow.AddDays(1))));
        var tokens = new TokenScript { Status = HttpStatusCode.InternalServerError, Body = "{}" };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:m", Grant("ws:m", "a", "r", DateTimeOffset.UtcNow.AddDays(1)));
        var token = await Catch(() => oauth.RefreshAsync(App(), "ws:m", store));
        check(member is PandaDocApiException && member.Data[PandaDocOutcome.MethodKey] as string == "GET" && token is PandaDocApiException && token.Data[PandaDocOutcome.MethodKey] as string == "POST", "members/current and token failures record their HTTP method");
    }

    private const string Rotated = "{\"access_token\":\"access-2\",\"refresh_token\":\"refresh-2\",\"token_type\":\"Bearer\",\"expires_in\":864000}";

    private const string InvalidGrant = "{\"error\":\"invalid_grant\"}";

    private static async Task RefreshSurvivesCallerCancel(Action<bool, string> check)
    {
        var tokens = new GateTokens { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:cancel-ws", Grant("ws:cancel-ws", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        using var cancel = new CancellationTokenSource();
        var first = oauth.RefreshAsync(App(), "ws:cancel-ws", store, cancel.Token);
        await WaitFor(() => tokens.Entered.Task.IsCompleted);
        cancel.Cancel();
        var cancelled = await Catch(() => first);
        var late = oauth.RefreshCoreAsync(App(), "ws:cancel-ws", store, "access-1", false, CancellationToken.None);
        tokens.Hold.TrySetResult();
        var after = await late;
        check(cancelled is OperationCanceledException && store.Read("ws:cancel-ws")?.RefreshToken == "refresh-2" && after.AccessToken == "access-2" && tokens.Calls == 1, "a refresh POST already sent finishes and stores the rotated grant after its caller cancels, and the next caller does not resend the spent token");
    }

    private static async Task ExchangeDoesNotJoinRefresh(Action<bool, string> check)
    {
        var tokens = new GateTokens
        {
            Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Respond = body => body.Contains("grant_type=authorization_code", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, "{\"access_token\":\"access-x\",\"refresh_token\":\"refresh-x\",\"token_type\":\"Bearer\",\"expires_in\":864000}")
                : Json(HttpStatusCode.OK, Rotated)
        };
        tokens.HoldWhen = body => body.Contains("grant_type=refresh_token", StringComparison.Ordinal);
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:join-ws", Grant("ws:join-ws", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        var refreshing = oauth.RefreshAsync(App(), "ws:join-ws", store);
        await WaitFor(() => tokens.Entered.Task.IsCompleted);
        var state = PandaDocOAuth.CreateState();
        var code = PandaDocOAuthCode.FromRedirect(new Uri(Redirect("join-code", state)), state);
        var exchanged = await oauth.ExchangeAsync(App(), code, "ws:join-ws", store, "read", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        tokens.Hold.TrySetResult();
        await refreshing;
        check(exchanged.AccessToken == "access-x" && tokens.Calls == 2 && tokens.Bodies.Exists(body => body.Contains("code=join-code", StringComparison.Ordinal)), "a code exchange never joins a refresh in flight for the same credential");
    }

    private static async Task InvalidGrantRereadsSharedStore(Action<bool, string> check)
    {
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:share-ws", Grant("ws:share-ws", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        var race = new GateTokens
        {
            Respond = _ =>
            {
                store.Write("ws:share-ws", Grant("ws:share-ws", "access-w", "refresh-w", DateTimeOffset.UtcNow.AddDays(10)));
                return Json(HttpStatusCode.BadRequest, InvalidGrant);
            }
        };
        using var oauth = new PandaDocOAuth(Quiet(), race);
        var won = await Catch(async () =>
        {
            var grant = await oauth.RefreshAsync(App(), "ws:share-ws", store);
            if (grant.AccessToken != "access-w")
            {
                throw new InvalidOperationException("wrong grant");
            }
        });
        check(won == null && race.Calls == 1, "invalid_grant after another instance rotated the grant returns the stored grant");

        var router = new HardeningRouter { Respond = (request, auth, body) => auth == "Bearer token-new" ? Json(HttpStatusCode.OK, "{\"results\":[]}") : Json(HttpStatusCode.Unauthorized, "{}") };
        var refused = new TokenScript { Status = HttpStatusCode.BadRequest, Body = InvalidGrant };
        var options = Quiet();
        using var refusedOauth = new PandaDocOAuth(options, refused);
        using var registry = Registry(options, router, refusedOauth, App());
        registry.TokenStore.Write("ws:stuck-ws", Grant("ws:stuck-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("stuck-ws", "Stuck");
        var flow = registry.For("stuck-ws");
        var first = await Catch(() => flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)));
        var flagged = registry.Connected()[0].NeedsReauthorization;
        registry.TokenStore.Write("ws:stuck-ws", Grant("ws:stuck-ws", "token-new", "refresh-new", DateTimeOffset.UtcNow.AddDays(10)));
        using var second = await flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        check(first is PandaDocReauthorizationRequiredException && flagged && second.StatusCode == HttpStatusCode.OK && !registry.Connected()[0].NeedsReauthorization && refused.Calls == 1 && router.Authorizations[^1] == "Bearer token-new", "a workspace flagged for approval adopts a newer grant another instance stored and clears the flag");
    }

    private static async Task StaleMemorySecretAdoptsStoredGrant(Action<bool, string> check)
    {
        var router = new HardeningRouter();
        var tokens = new TokenScript { Body = Rotated };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:stale-ws", Grant("ws:stale-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddMinutes(1)));
        registry.ConnectOAuth("stale-ws", "Stale");
        registry.TokenStore.Write("ws:stale-ws", Grant("ws:stale-ws", "token-b", "refresh-b", DateTimeOffset.UtcNow.AddDays(10)));
        using var response = await registry.For("stale-ws").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        check(response.StatusCode == HttpStatusCode.OK && tokens.Calls == 0 && router.Authorizations.Count == 1 && router.Authorizations[0] == "Bearer token-b", "a fresh grant another instance stored replaces the stale token in memory before the call");
    }

    private static async Task CancelledRefreshDoesNotResurrect(Action<bool, string> check)
    {
        var router = new HardeningRouter();
        var tokens = new GateTokens { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:gone-ws", Grant("ws:gone-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddMinutes(1)));
        registry.ConnectOAuth("gone-ws", "Gone");
        using var cancel = new CancellationTokenSource();
        var sending = registry.For("gone-ws").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents), cancel.Token);
        await WaitFor(() => tokens.Entered.Task.IsCompleted);
        cancel.Cancel();
        var cancelled = await Catch(() => sending);
        await registry.DisconnectAsync("gone-ws");
        tokens.Hold.TrySetResult();
        await Catch(() => oauth.RefreshCoreAsync(App(), "ws:gone-ws", registry.AsyncTokenStore, "settle", false, CancellationToken.None));
        check(cancelled is OperationCanceledException && tokens.Calls == 1 && registry.TokenStore.Read("ws:gone-ws") == null, "a refresh that finishes after its caller cancelled and the workspace was disconnected does not store the grant again");

        var again = new GateTokens { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var againOauth = new PandaDocOAuth(options, again);
        using var second = Registry(options, new HardeningRouter(), againOauth, App());
        second.TokenStore.Write("ws:back-ws", Grant("ws:back-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddMinutes(1)));
        second.ConnectOAuth("back-ws", "Back");
        using var stop = new CancellationTokenSource();
        var pending = second.For("back-ws").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents), stop.Token);
        await WaitFor(() => again.Entered.Task.IsCompleted);
        stop.Cancel();
        await Catch(() => pending);
        second.TokenStore.Write("ws:back-ws", Grant("ws:back-ws", "token-c", "refresh-c", DateTimeOffset.UtcNow.AddDays(10)));
        second.ConnectOAuth("back-ws", "Back");
        again.Hold.TrySetResult();
        await Catch(() => againOauth.RefreshCoreAsync(App(), "ws:back-ws", second.AsyncTokenStore, "settle", false, CancellationToken.None));
        check(second.TokenStore.Read("ws:back-ws")?.AccessToken == "token-c", "a refresh that finishes after a reconnect does not overwrite the newer grant");
    }

    private static async Task OAuthOptionsAreSealed(Action<bool, string> check)
    {
        var options = Quiet();
        options.AuthorizationRateLimitRetries = 1;
        options.AuthorizationRateLimitDelay = TimeSpan.FromMilliseconds(5);
        var limited = new TokenScript { Status = HttpStatusCode.TooManyRequests, Body = "{}" };
        using var oauth = new PandaDocOAuth(options, limited);
        options.AuthorizationRateLimitRetries = 0;
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:seal-ws", Grant("ws:seal-ws", "a", "r", DateTimeOffset.UtcNow.AddDays(1)));
        await Catch(() => oauth.RefreshAsync(App(), "ws:seal-ws", store));
        check(limited.Calls == 2, "the token client keeps a sealed copy of its options; later changes to the caller's object do not apply");
    }

    private static async Task HostOAuthSurvivesRegistryDispose(Action<bool, string> check)
    {
        var tokens = new TokenScript { Body = Rotated };
        using var oauth = new PandaDocOAuth(Quiet(), tokens);
        var registry = Registry(Quiet(), new HardeningRouter(), oauth, App());
        registry.Dispose();
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:host-ws", Grant("ws:host-ws", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        var error = await Catch(() => oauth.RefreshAsync(App(), "ws:host-ws", store));
        check(error == null && store.Read("ws:host-ws")?.AccessToken == "access-2", "disposing a registry leaves a host-supplied PandaDocOAuth usable");
    }

    private static async Task DisconnectClosesAfterHeldResponse(Action<bool, string> check)
    {
        var router = new HardeningRouter { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var registry = Registry(Quiet(), router);
        registry.ConnectApiKey("close-ws", "Close", "key-close");
        var flow = registry.For("close-ws");
        var holding = flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents + "?hold=1"));
        await WaitFor(() => router.Entered.Task.IsCompleted);
        registry.Disconnect("close-ws");
        var openDuringCall = !flow.IsClosed;
        router.Hold.TrySetResult();
        var response = await holding;
        var openWhileHeld = !flow.IsClosed;
        var status = response.StatusCode;
        response.Dispose();
        check(openDuringCall && openWhileHeld && status == HttpStatusCode.OK && flow.IsClosed, "disconnect closes a client in use once its last held response is released, not before");
    }

    private static async Task SweepKeepsFailedDeletes(Action<bool, string> check)
    {
        var router = new DocumentTail { MemberStatus = HttpStatusCode.InternalServerError, MemberBody = "{}" };
        var tokens = new TokenScript { Body = Rotated };
        var options = Quiet();
        options.PendingAuthorizationLifetime = TimeSpan.FromMilliseconds(1);
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new FlakyDeleteStore();
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var registry = new PandaDocWorkspaces(org, options, router, oauth, App(), store);
        var start = await registry.AuthorizeAsync();
        await Catch(() => registry.CompleteAuthorizationAsync("Sweep", Redirect("sweep-code", start.State), start));
        var pendingId = "pending:" + start.State;
        var stored = await store.ReadAsync(pendingId) != null;
        await Task.Delay(20);
        store.FailDeletes = true;
        var failed = await Catch(() => registry.AuthorizeAsync());
        var kept = await store.ReadAsync(pendingId) != null;
        store.FailDeletes = false;
        await registry.AuthorizeAsync();
        check(stored && failed == null && kept && await store.ReadAsync(pendingId) == null, "a pending grant whose delete failed stays indexed and is deleted by the next sweep");
    }

    private static async Task WalkSkipsDisconnectedWorkspace(Action<bool, string> check)
    {
        var router = new DeliveryScript();
        using var registry = Registry(Quiet(), router);
        registry.ConnectApiKey("walk-a", "A", "key-a");
        registry.ConnectApiKey("walk-b", "B", "key-b");
        router.Release.TrySetResult();
        var seen = new List<string>();
        var error = await Catch(async () =>
        {
            await foreach (var item in registry.EnumerateFailedDeliveriesAsync(DateTimeOffset.UtcNow.AddDays(-1)))
            {
                seen.Add(item.WorkspaceId);
                registry.Disconnect("walk-b");
            }
        });
        check(error == null && seen.Count > 0 && seen.TrueForAll(id => id == "walk-a"), "a workspace disconnected during the failed-delivery walk is skipped");
    }

    private static async Task ProvisionFailureIsTyped(Action<bool, string> check)
    {
        var script = new BadKeyScript();
        var options = Quiet();
        var http = new HttpClient(new PandaDocResilienceHandler(options, script)) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key org-admin");
        using var org = new PandaDocClient(http, options);
        using var registry = new PandaDocWorkspaces(org, options, new HardeningRouter(), null, null, null);
        var error = await Catch(() => registry.ProvisionApiKeyAsync(new PandaDocWorkspaceProvision { Name = "Typed", ServiceUserEmail = "svc@example.test" }));
        var text = error?.ToString() ?? "";
        check(error is PandaDocProvisioningException typed && typed.WorkspaceId == "ws-typed" && typed.UserId == "user-typed" && typed.ApiKeyCreated && error is PandaDocRejectedException && !text.Contains("secret-key-value", StringComparison.Ordinal) && registry.Connected().Count == 0, "a provisioning failure after the key was created is typed with the workspace and user ids and never the key");
    }

    private static async Task EvictedClientKeepsWorking(Action<bool, string> check)
    {
        var router = new HardeningRouter();
        var options = Quiet();
        options.WorkspaceCacheCapacity = 1;
        options.WorkspaceMaxInFlight = 1;
        using var registry = Registry(options, router);
        registry.ConnectApiKey("evict-a", "A", "key-evict-a");
        registry.ConnectApiKey("evict-b", "B", "key-evict-b");
        var held = registry.For("evict-a");
        registry.For("evict-b");
        var fresh = registry.For("evict-a");
        using (var first = await held.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)))
        {
            check(first.StatusCode == HttpStatusCode.OK && router.Authorizations[^1] == "API-Key key-evict-a" && ReferenceEquals(held, fresh), "an evicted workspace client keeps working and For returns it again instead of building another");
        }

        router.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = held.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents + "?hold=1"));
        await WaitFor(() => router.Entered.Task.IsCompleted);
        Exception? busy = null;
        try
        {
            using var blocked = await fresh.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        }
        catch (Exception ex)
        {
            busy = ex;
        }

        router.Hold.TrySetResult();
        using (await holding)
        {
        }

        check(busy is PandaDocBusyException, "an evicted client and its replacement share the workspace cap");
        registry.ConnectApiKey("evict-a", "A", "key-evict-a2");
        using (var rotated = await held.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)))
        {
            check(rotated.StatusCode == HttpStatusCode.OK && router.Authorizations[^1] == "API-Key key-evict-a2", "an evicted client sends the live credential");
        }

        registry.Disconnect("evict-a");
        Exception? closed = null;
        try
        {
            using var after = await held.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        }
        catch (Exception ex)
        {
            closed = ex;
        }

        check(closed is ObjectDisposedException && held.IsClosed, "disconnect closes an evicted client too");
    }

    private static async Task FailedProactiveRefreshKeepsToken(Action<bool, string> check)
    {
        var router = new HardeningRouter();
        var tokens = new TokenScript { Status = HttpStatusCode.InternalServerError, Body = "{\"detail\":\"down\"}" };
        var notices = new List<PandaDocCallNotice>();
        var options = Quiet();
        options.AccessTokenRefreshRetryDelay = TimeSpan.FromMinutes(5);
        options.OnCall = notice =>
        {
            lock (notices)
            {
                notices.Add(notice);
            }
        };
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:soft-ws", Grant("ws:soft-ws", "token-soft", "refresh-soft", DateTimeOffset.UtcNow.AddHours(1)));
        registry.ConnectOAuth("soft-ws", "Soft");
        var flow = registry.For("soft-ws");
        using var first = await flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        using var second = await flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        PandaDocCallNotice? tokenNotice;
        lock (notices)
        {
            tokenNotice = notices.Find(notice => notice.Path == "/oauth2/access_token");
        }

        check(first.StatusCode == HttpStatusCode.OK && second.StatusCode == HttpStatusCode.OK && router.Authorizations.TrueForAll(value => value == "Bearer token-soft"), "a failed refresh sends the still-valid token");
        check(tokens.Calls == 1 && tokenNotice != null && tokenNotice.WorkspaceId == "soft-ws" && tokenNotice.StatusCode == 500, "a failed refresh is reported once and then waits AccessTokenRefreshRetryDelay");
        var bad = Quiet();
        bad.AccessTokenRefreshRetryDelay = TimeSpan.Zero;
        check(Throws<ArgumentOutOfRangeException>(bad.Validate), "AccessTokenRefreshRetryDelay must be positive");
    }

    private static async Task RefreshRaceSkipsRotatedToken(Action<bool, string> check)
    {
        var tokens = new TokenScript { Body = "{\"access_token\":\"access-2\",\"refresh_token\":\"refresh-2\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:race-ws", Grant("ws:race-ws", "access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        await oauth.RefreshAsync(App(), "ws:race-ws", store);
        var late = await oauth.RefreshCoreAsync(App(), "ws:race-ws", store, "access-1", false, CancellationToken.None);
        var form = HttpUtility.ParseQueryString(tokens.Bodies.Count == 0 ? "" : tokens.Bodies[0]);
        check(tokens.Calls == 1 && late.AccessToken == "access-2" && form["refresh_token"] == "refresh-1", "a late refresh returns the rotated grant and does not resend the spent refresh token");

        var router = new HardeningRouter { Respond = (request, auth, body) => auth == "Bearer token-old" ? Json(HttpStatusCode.Unauthorized, "{}") : Json(HttpStatusCode.OK, "{\"results\":[]}") };
        var idle = new TokenScript { Body = "{\"access_token\":\"never\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        using var idleOauth = new PandaDocOAuth(options, idle);
        using var registry = Registry(options, router, idleOauth, App());
        registry.TokenStore.Write("ws:rot-ws", Grant("ws:rot-ws", "token-old", "refresh-old", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("rot-ws", "Rot");
        registry.TokenStore.Write("ws:rot-ws", Grant("ws:rot-ws", "token-new", "refresh-new", DateTimeOffset.UtcNow.AddDays(10)));
        using var response = await registry.For("rot-ws").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        check(response.StatusCode == HttpStatusCode.OK && idle.Calls == 0 && router.Authorizations.Count == 2 && router.Authorizations[1] == "Bearer token-new", "a 401 after another refresh replays with the stored token without a POST");
    }

    private static async Task AsyncStoreRunsOutsideLock(Action<bool, string> check)
    {
        var router = new HardeningRouter();
        var store = new SlowAsyncStore();
        await store.WriteAsync("ws:async-ws", Grant("ws:async-ws", "token-async", "refresh-async", DateTimeOffset.UtcNow.AddDays(10)));
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        using var registry = new PandaDocWorkspaces(org, Quiet(), router, null, null, store);
        store.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = registry.ConnectOAuthAsync("async-ws", "Async");
        await WaitFor(() => store.Entered.Task.IsCompleted);
        registry.ConnectApiKey("async-other", "Other", "key-async-other");
        var listed = registry.Connected();
        using var other = await registry.For("async-other").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        check(!connecting.IsCompleted && listed.Count == 1 && other.StatusCode == HttpStatusCode.OK, "a slow token store does not block other workspaces");
        store.Block.TrySetResult();
        var connected = await connecting;
        check(connected.Scheme == PandaDocCredentialScheme.Bearer && registry.AsyncTokenStore == store, "an async-only token store connects OAuth");
        check(Throws<InvalidOperationException>(() => _ = registry.TokenStore) && Throws<InvalidOperationException>(() => registry.ConnectOAuth("async-ws", "Async")) && Throws<InvalidOperationException>(() => registry.Disconnect("async-ws")), "sync store calls on an async-only store name the async form");
        check(await registry.DisconnectAsync("async-ws") && await store.ReadAsync("ws:async-ws") == null, "DisconnectAsync deletes the grant");
        IPandaDocTokenStoreAsync memory = new PandaDocMemoryTokenStore();
        await memory.WriteAsync("ws:m", Grant("ws:m", "t", "r", DateTimeOffset.UtcNow.AddDays(1)));
        check((await memory.ReadAsync("ws:m"))?.AccessToken == "t", "a synchronous store is also an async store");
    }

    private static async Task DownloadAndUnreplayableRefresh(Action<bool, string> check)
    {
        var router = new HardeningRouter
        {
            Respond = (request, auth, body) =>
            {
                if (auth == "Bearer token-a")
                {
                    return Json(HttpStatusCode.Unauthorized, "{\"detail\":\"expired\"}");
                }

                if ((request.RequestUri?.AbsolutePath ?? "").EndsWith("/download", StringComparison.Ordinal))
                {
                    var file = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 }) };
                    file.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                    file.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "\"contract.pdf\"" };
                    return file;
                }

                return Json(HttpStatusCode.Created, "{\"id\":\"doc-1\"}");
            }
        };
        var tokens = new TokenScript { Body = "{\"access_token\":\"token-b\",\"refresh_token\":\"refresh-b\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:dl-ws", Grant("ws:dl-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("dl-ws", "Download");
        var flow = registry.For("dl-ws");
        using (var file = await flow.DownloadDocumentStreamAsync(new PandaDocDocumentRef("dl-ws", "doc-1"), new DownloadDocumentInput()))
        {
            check(file.StatusCode == 200 && tokens.Calls == 1 && router.Authorizations.Count == 2 && router.Authorizations[1] == "Bearer token-b" && file.FileName == "contract.pdf" && file.ContentLength == 4, "a download 401 refreshes and replays");
        }

        var unreplayable = new HardeningRouter { Respond = router.Respond };
        var refreshTokens = new TokenScript { Body = tokens.Body };
        using var refreshOauth = new PandaDocOAuth(options, refreshTokens);
        using var second = Registry(options, unreplayable, refreshOauth, App());
        second.TokenStore.Write("ws:once-ws", Grant("ws:once-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        second.ConnectOAuth("once-ws", "Once");
        var once = second.For("once-ws");
        var post = new HttpRequestMessage(HttpMethod.Post, Documents)
        {
            Content = new StreamContent(new ForwardOnlyStream(Encoding.UTF8.GetBytes("{\"name\":\"once\"}")))
        };
        post.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var denied = await once.Client.HttpClient.SendAsync(post);
        using var next = await once.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        check(denied.StatusCode == HttpStatusCode.Unauthorized && refreshTokens.Calls == 1 && unreplayable.Authorizations.Count == 2 && unreplayable.Authorizations[1] == "Bearer token-b" && second.TokenStore.Read("ws:once-ws")?.AccessToken == "token-b", "a 401 on a body that cannot be resent still refreshes");
    }

    private static async Task ReplayRewindsBody(Action<bool, string> check)
    {
        var router = new HardeningRouter { Respond = (request, auth, body) => auth == "Bearer token-a" ? Json(HttpStatusCode.Unauthorized, "{}") : Json(HttpStatusCode.Created, "{\"id\":\"doc-1\"}") };
        var tokens = new TokenScript { Body = "{\"access_token\":\"token-b\",\"refresh_token\":\"refresh-b\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        var options = Quiet();
        options.MaxRetryBufferBytes = 16;
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:body-ws", Grant("ws:body-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("body-ws", "Body");
        var flow = registry.For("body-ws");
        var payload = "{\"name\":\"" + new string('x', 64) + "\"}";
        var large = new HttpRequestMessage(HttpMethod.Post, Documents) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(payload))) };
        large.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var created = await flow.Client.HttpClient.SendAsync(large);
        check(created.StatusCode == HttpStatusCode.Created && router.Bodies.Count == 2 && router.Bodies[0] == payload && router.Bodies[1] == payload, "a seekable body over the buffer cap is rewound and replayed");

        var small = new HardeningRouter { Respond = router.Respond };
        var smallTokens = new TokenScript { Body = tokens.Body };
        var smallOptions = Quiet();
        using var smallOauth = new PandaDocOAuth(smallOptions, smallTokens);
        using var smallRegistry = Registry(smallOptions, small, smallOauth, App());
        smallRegistry.TokenStore.Write("ws:json-ws", Grant("ws:json-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        smallRegistry.ConnectOAuth("json-ws", "Json");
        var json = "{\"name\":\"small\"}";
        using var replayed = await smallRegistry.For("json-ws").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, Documents) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        check(replayed.StatusCode == HttpStatusCode.Created && small.Bodies.Count == 2 && small.Bodies[1] == json, "a JSON body is rewound for the replay");
    }

    private static async Task OAuthStateIsIssuedOnce(Action<bool, string> check)
    {
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-s\",\"workspace\":\"ws-state\"}" };
        var tokens = new TokenScript { Body = "{\"access_token\":\"access-s\",\"refresh_token\":\"refresh-s\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        var forged = PandaDocOAuth.CreateState();
        var forgedError = await Catch(() => registry.CompleteAuthorizationAsync("State", Redirect("the-code", forged), forged));
        check(forgedError is PandaDocOAuthRedirectException && tokens.Calls == 0 && !forgedError.Message.Contains(forged, StringComparison.Ordinal), "a state this app did not issue is rejected before the exchange");

        var start = registry.Authorize("read");
        var connected = await registry.CompleteAuthorizationAsync("State", Redirect("the-code", start.State), start);
        var form = HttpUtility.ParseQueryString(tokens.Bodies.Count == 0 ? "" : tokens.Bodies[0]);
        check(connected.WorkspaceId == "ws-state" && form["scope"] == "read" && !start.ToString().Contains(start.State, StringComparison.Ordinal), "an issued state completes with its own scope");
        var reused = await Catch(() => registry.CompleteAuthorizationAsync("State", Redirect("the-code", start.State), start));
        check(reused is PandaDocOAuthRedirectException && tokens.Calls == 1, "a state is accepted once");

        var denied = registry.Authorize();
        var deniedError = await Catch(() => registry.CompleteAuthorizationAsync("State", "https://app.example/callback?error=access_denied&error_description=nope-secret&state=" + denied.State, denied));
        check(deniedError is PandaDocOAuthRedirectException redirect && redirect.Error == "access_denied" && !deniedError.Message.Contains("nope-secret", StringComparison.Ordinal) && tokens.Calls == 1, "a provider error is a typed redirect failure");

        var shortOptions = Quiet();
        shortOptions.AuthorizationStateLifetime = TimeSpan.FromMilliseconds(1);
        var shortTokens = new TokenScript { Body = tokens.Body };
        using var shortOauth = new PandaDocOAuth(shortOptions, shortTokens);
        using var shortRegistry = Registry(shortOptions, new DocumentTail { MemberBody = router.MemberBody }, shortOauth, App());
        var expiring = await shortRegistry.AuthorizeAsync();
        await Task.Delay(30);
        var expired = await Catch(() => shortRegistry.CompleteAuthorizationAsync("State", Redirect("the-code", expiring.State), expiring.State));
        check(expired is PandaDocOAuthRedirectException && shortTokens.Calls == 0 && expiring.ExpiresAt > DateTimeOffset.MinValue, "an expired state is rejected before the exchange");
    }

    private static async Task ReauthorizationIsTyped(Action<bool, string> check)
    {
        var router = new StatusScript401 { AlwaysUnauthorized = true };
        var tokens = new TokenScript { Status = HttpStatusCode.BadRequest, Body = "{\"error\":\"invalid_grant\",\"error_description\":\"leak-me\"}" };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:re-ws", Grant("ws:re-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("re-ws", "Re");
        var flow = registry.For("re-ws");
        var first = await Catch(() => flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)));
        var flagged = registry.Connected()[0].NeedsReauthorization;
        var second = await Catch(() => flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents)));
        check(first is PandaDocReauthorizationRequiredException reauth && reauth.WorkspaceId == "re-ws" && first is PandaDocRejectedException && !first.ToString().Contains("leak-me", StringComparison.Ordinal), "invalid_grant throws a typed reauthorization failure with the workspace id");
        check(flagged && second is PandaDocReauthorizationRequiredException && tokens.Calls == 1, "a workspace that needs approval stops calling the token endpoint");
        registry.TokenStore.Write("ws:re-ws", Grant("ws:re-ws", "token-c", "refresh-c", DateTimeOffset.UtcNow.AddDays(10)));
        check(!registry.ConnectOAuth("re-ws", "Re").NeedsReauthorization, "connecting again clears NeedsReauthorization");

        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:bare-ws", Grant("ws:bare-ws", "token-a", "", DateTimeOffset.UtcNow.AddDays(1)));
        var missing = await Catch(() => oauth.RefreshAsync(App(), "ws:bare-ws", store));
        check(missing is PandaDocReauthorizationRequiredException noRefresh && noRefresh.WorkspaceId == "bare-ws", "a missing refresh token needs reauthorization");
    }

    private static async Task PinnedCredentialFollowsRefresh(Action<bool, string> check)
    {
        var router = new HardeningRouter { Respond = (request, auth, body) => auth == "Bearer token-a" ? Json(HttpStatusCode.Unauthorized, "{}") : Json(HttpStatusCode.OK, "{\"results\":[]}") };
        var tokens = new TokenScript { Body = "{\"access_token\":\"token-b\",\"refresh_token\":\"refresh-b\",\"token_type\":\"Bearer\",\"expires_in\":864000}" };
        var options = Quiet();
        using var oauth = new PandaDocOAuth(options, tokens);
        using var registry = Registry(options, router, oauth, App());
        registry.TokenStore.Write("ws:pin-ws", Grant("ws:pin-ws", "token-a", "refresh-a", DateTimeOffset.UtcNow.AddDays(10)));
        registry.ConnectOAuth("pin-ws", "Pin");
        var flow = registry.For("pin-ws");
        using (PandaDocAuthorization.Enter("Bearer token-a"))
        {
            using var one = await flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
            using var two = await flow.Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
            check(one.StatusCode == HttpStatusCode.OK && two.StatusCode == HttpStatusCode.OK && tokens.Calls == 1 && router.Authorizations.Count == 3 && router.Authorizations[2] == "Bearer token-b", "an operation pinned before a refresh sends the fresh bearer next");
        }

        var keys = new HardeningRouter();
        using var keyRegistry = Registry(Quiet(), keys);
        keyRegistry.ConnectApiKey("pin-key-ws", "Key", "key-workspace");
        using (PandaDocAuthorization.Enter("API-Key org-secret"))
        {
            using var sent = await keyRegistry.For("pin-key-ws").Client.HttpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, Documents));
        }

        check(keys.Authorizations.Count == 1 && keys.Authorizations[0] == "API-Key key-workspace", "a pin for another credential does not replace the workspace credential");
        var credential = PandaDocCredential.Bearer("live-1", "ws:live", null);
        using (PandaDocAuthorization.Enter(credential))
        {
            credential.Replace("live-2");
            using var probe = new HttpRequestMessage(HttpMethod.Get, Documents);
            var applied = PandaDocAuthorization.TryApply(probe);
            check(applied && probe.Headers.Authorization?.ToString() == "Bearer live-2", "a credential pin builds the header at send time");
        }
    }

    private static async Task GrantForAnotherWorkspaceIsKept(Action<bool, string> check)
    {
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-g\",\"workspace\":\"ws-bill\"}" };
        using var registry = Registry(Quiet(), router);
        var other = Grant("ws:ws-other", "token-other", "refresh-other", DateTimeOffset.UtcNow.AddDays(5));
        registry.TokenStore.Write(other.CredentialId, other);
        var error = await Catch(() => registry.ConnectOAuthGrantAsync("Bill", other));
        check(error is PandaDocRejectedException && registry.TokenStore.Read("ws:ws-other") != null && registry.TokenStore.Read("ws:ws-bill") == null && registry.Connected().Count == 0, "a grant stored for another workspace is not deleted or moved");
        var pending = Grant("pending:grant-state", "token-pending", "refresh-pending", DateTimeOffset.UtcNow.AddDays(5));
        registry.TokenStore.Write(pending.CredentialId, pending);
        var bound = await registry.ConnectOAuthGrantAsync("Bill", pending);
        check(bound.WorkspaceId == "ws-bill" && registry.TokenStore.Read("pending:grant-state") == null && registry.TokenStore.Read("ws:ws-bill")?.AccessToken == "token-pending", "a pending grant is moved to its workspace");
    }

    private static async Task PendingGrantsExpire(Action<bool, string> check)
    {
        var router = new DocumentTail { MemberBody = "{\"user_id\":\"user-p\",\"workspace\":\"ws-pending\"}" };
        using var registry = Registry(Quiet(), router);
        registry.TokenStore.Write("pending:old-state", new PandaDocOAuthGrant
        {
            CredentialId = "pending:old-state",
            AccessToken = "token-old",
            RefreshToken = "refresh-old",
            AccessExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            Scope = "read write",
            IssuedAt = DateTimeOffset.UtcNow - TimeSpan.FromHours(2)
        });
        var error = await Catch(() => registry.RetryAuthorizationAsync("Old", "old-state"));
        check(error is PandaDocRejectedException && registry.TokenStore.Read("pending:old-state") == null && router.Calls == 0, "an expired pending grant is deleted and not bound");
        var bad = Quiet();
        bad.PendingAuthorizationLifetime = TimeSpan.Zero;
        check(Throws<ArgumentOutOfRangeException>(bad.Validate), "PendingAuthorizationLifetime must be positive");
    }

    private static async Task FileReadsHonourCancellation(Action<bool, string> check)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) };
        using var file = await PandaDocFile.CreateAsync(response, TimeSpan.FromMinutes(1), CancellationToken.None);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Catch(() => file.Content.ReadAsync(new byte[16], 0, 16, cancel.Token));
        check(error is OperationCanceledException && watch.Elapsed < TimeSpan.FromSeconds(1), "the byte-array ReadAsync honours cancellation");
        using var copyCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        watch.Restart();
        var copyError = await Catch(() => file.Content.CopyToAsync(Stream.Null, 81920, copyCancel.Token));
        check(copyError is OperationCanceledException && watch.Elapsed < TimeSpan.FromSeconds(1), "CopyToAsync honours cancellation");
    }

    private static async Task FileNameAndLength(Action<bool, string> check)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 9, 9 }) };
        response.Content.Headers.ContentDisposition = ContentDispositionHeaderValue.Parse("attachment; filename=\"fallback.pdf\"; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf");
        using var file = await PandaDocFile.CreateAsync(response, TimeSpan.FromMinutes(1), CancellationToken.None);
        check(file.FileName == "résumé.pdf" && file.ContentLength == 2, "a download exposes filename* and the length");
        check(PandaDocFile.SafeFileName(ContentDispositionHeaderValue.Parse("attachment; filename=\"../../etc/passwd\"")) == "passwd"
            && PandaDocFile.SafeFileName(ContentDispositionHeaderValue.Parse("attachment; filename=\"..\\\\evil\\\\name.pdf\"")) == "name.pdf"
            && PandaDocFile.SafeFileName(new ContentDispositionHeaderValue("attachment") { FileNameStar = "a\u0001b\".pdf" }) == "ab.pdf"
            && PandaDocFile.SafeFileName(ContentDispositionHeaderValue.Parse("attachment")) == null, "a download file name is reduced to a bare safe name");
    }

    private static void WebhookSkipsMalformedItems(Action<bool, string> check)
    {
        var body = Encoding.UTF8.GetBytes("[1,{\"event\":\"document_state_changed\",\"data\":{\"id\":\"doc-1\",\"status\":\"document.sent\"}},\"x\",{\"event\":\"document_updated\"},{\"event\":\"document_updated\"}]");
        var updates = PandaDocWebhooks.ReadDocumentUpdates(body);
        var again = PandaDocWebhooks.ReadDocumentUpdates(body);
        var events = PandaDocWebhooks.ReadDocumentEvents(body);
        check(updates.Count == 3 && updates.Skipped == 2 && events.Count == 3 && events.Skipped == 2 && updates[0].Document.Id == "doc-1", "a delivery with non-object elements keeps the good events and counts the rest");
        check(updates[1].DedupKey != updates[2].DedupKey && updates[1].DedupKey == again[1].DedupKey && updates[0].DedupKey == again[0].DedupKey && !updates[0].DedupKey.Contains('#'), "events without ids get distinct, repeatable dedup keys");
    }

    private static async Task PlainHttpRejected(Action<bool, string> check)
    {
        check(Throws<ArgumentException>(() => new PandaDocOAuthApp("client-id", "super-secret-value", "http://app.example/callback")), "a plain http redirect URI is rejected");
        var local = new PandaDocOAuthApp("client-id", "super-secret-value", "http://localhost:5000/callback");
        var loop = new PandaDocOAuthApp("client-id", "super-secret-value", "http://127.0.0.1:5000/callback");
        check(local.RedirectUri.Host == "localhost" && loop.RedirectUri.IsLoopback && PandaDocUrls.IsSecure(new Uri("http://[::1]:8080/cb")) && !local.ToString().Contains("super-secret-value", StringComparison.Ordinal), "a loopback http redirect URI is allowed");
        var router = new HardeningRouter();
        using var client = new PandaDocClient(new HttpClient(new PandaDocResilienceHandler(Quiet(), router)) { Timeout = Timeout.InfiniteTimeSpan }, Quiet());
        var error = await Catch(() => client.EnsureWebhookSubscriptionAsync("Tracker", new Uri("http://hooks.example.com/pandadoc")));
        check(error is ArgumentException && router.Calls == 0, "a plain http webhook URL is rejected before HTTP");
    }

    private static async Task NamedAuthorizationSettings(Action<bool, string> check)
    {
        var options = Quiet();
        options.AuthorizationRateLimitRetries = 1;
        options.AuthorizationRateLimitDelay = TimeSpan.FromMilliseconds(5);
        var limited = new TokenScript { Status = HttpStatusCode.TooManyRequests, Body = "{}" };
        using var oauth = new PandaDocOAuth(options, limited);
        var store = new PandaDocMemoryTokenStore();
        store.Write("ws:limit-ws", Grant("ws:limit-ws", "a", "r", DateTimeOffset.UtcNow.AddDays(1)));
        var error = await Catch(() => oauth.RefreshAsync(App(), "ws:limit-ws", store));
        check(error is PandaDocApiException api && api.StatusCode == 429 && limited.Calls == 2, "a token 429 is resent AuthorizationRateLimitRetries times");
        var none = Quiet();
        none.AuthorizationRateLimitRetries = 0;
        var once = new TokenScript { Status = HttpStatusCode.TooManyRequests, Body = "{}" };
        using var noneOauth = new PandaDocOAuth(none, once);
        await Catch(() => noneOauth.RefreshAsync(App(), "ws:limit-ws", store));
        check(once.Calls == 1, "AuthorizationRateLimitRetries of zero sends once");
        var tooMany = Quiet();
        tooMany.AuthorizationRateLimitRetries = 6;
        var negative = Quiet();
        negative.AuthorizationRateLimitDelay = TimeSpan.FromSeconds(-1);
        var noState = Quiet();
        noState.AuthorizationStateLifetime = TimeSpan.Zero;
        check(Throws<ArgumentOutOfRangeException>(tooMany.Validate) && Throws<ArgumentOutOfRangeException>(negative.Validate) && Throws<ArgumentOutOfRangeException>(noState.Validate) && PandaDocUrls.ApiRoot(null) == PandaDocUrls.DefaultApiBaseUrl, "authorization settings are validated");
    }

    private static async Task WorkspaceFlowShape(Action<bool, string> check)
    {
        var router = new DocumentTail();
        using var concrete = Registry(Quiet(), router);
        IPandaDocWorkspaces registry = concrete;
        registry.ConnectApiKey("shape-ws", "Shape", "key-shape");
        IPandaDocWorkspaceFlow flow = registry.For("shape-ws");
        check(!typeof(PandaDocClient).IsAssignableFrom(typeof(PandaDocWorkspaceClient)) && flow.Client is PandaDocClient && registry.TryGet("shape-ws", out var found) && ReferenceEquals(found, flow), "the workspace flow wraps a client instead of inheriting it");
        var document = new PandaDocDocumentRef("shape-ws", "doc-1");
        var send = new SendDocumentInput { Body = new DocumentSendRequest() };
        await flow.SendDocumentOnceAsync(document, send);
        var download = new DownloadDocumentInput { WatermarkText = "draft" };
        using (await flow.DownloadDocumentStreamAsync(document, download))
        {
        }

        check(send.DocumentId == null && download.DocumentId == null && download.WatermarkText == "draft", "workspace calls do not change the caller's input");
        var calls = router.Calls;
        var mismatch = await Catch(() => flow.DownloadDocumentStreamAsync(document, new DownloadDocumentInput { DocumentId = "doc-2" }));
        check(mismatch is ArgumentException && router.Calls == calls, "an input naming another document is rejected before HTTP");
    }

    private static PandaDocWorkspaces Registry(PandaDocClientOptions options, HttpMessageHandler transport, PandaDocOAuth? oauth = null, PandaDocOAuthApp? app = null)
    {
        var org = PandaDocClient.ForSandbox("org-" + Guid.NewGuid().ToString("N"));
        return new PandaDocWorkspaces(org, options, transport, oauth, app, new PandaDocMemoryTokenStore());
    }

    private static PandaDocOAuthApp App()
    {
        return new PandaDocOAuthApp("client-id", "super-secret-value", "https://app.example/callback");
    }

    private static string Redirect(string code, string state)
    {
        return "https://app.example/callback?code=" + code + "&state=" + state;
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

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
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

    private static Exception? Record(System.Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(10);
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

}

sealed class HardeningRouter : HttpMessageHandler
{

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public List<string> Authorizations { get; } = new List<string>();

    public List<string> Bodies { get; } = new List<string>();

    public Func<HttpRequestMessage, string, string, HttpResponseMessage>? Respond { get; set; }

    public TaskCompletionSource? Hold { get; set; }

    public TaskCompletionSource Entered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var auth = request.Headers.TryGetValues("Authorization", out var values) ? string.Join(" ", values) : "";
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Authorizations)
        {
            Authorizations.Add(auth);
            Bodies.Add(body);
        }

        if (Hold != null && (request.RequestUri?.Query ?? "").Contains("hold", StringComparison.Ordinal))
        {
            Entered.TrySetResult();
            await Hold.Task.WaitAsync(cancellationToken);
        }

        return Respond != null
            ? Respond(request, auth, body)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"results\":[]}", Encoding.UTF8, "application/json") };
    }

}

sealed class SlowAsyncStore : IPandaDocTokenStoreAsync
{

    private readonly PandaDocMemoryTokenStore _inner = new PandaDocMemoryTokenStore();

    public TaskCompletionSource? Block { get; set; }

    public TaskCompletionSource Entered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        var block = Block;
        if (block != null)
        {
            Entered.TrySetResult();
            await block.Task.WaitAsync(cancellationToken);
        }

        return _inner.Read(credentialId);
    }

    public ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        _inner.Write(credentialId, grant);
        return default;
    }

    public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        _inner.Delete(credentialId);
        return default;
    }

}

sealed class ForwardOnlyStream : Stream
{

    private readonly MemoryStream _inner;

    public ForwardOnlyStream(byte[] data)
    {
        _inner = new MemoryStream(data);
    }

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

    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

}

sealed class StallingStream : Stream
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

    public override int Read(byte[] buffer, int offset, int count)
    {
        Thread.Sleep(TimeSpan.FromSeconds(2));
        return 0;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

}

sealed class GateTokens : HttpMessageHandler
{

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public List<string> Bodies { get; } = new List<string>();

    public TaskCompletionSource? Hold { get; set; }

    public Func<string, bool>? HoldWhen { get; set; }

    public Func<string, HttpResponseMessage>? Respond { get; set; }

    public TaskCompletionSource Entered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Bodies)
        {
            Bodies.Add(body);
        }

        if (Hold != null && (HoldWhen == null || HoldWhen(body)))
        {
            Entered.TrySetResult();
            await Hold.Task.WaitAsync(cancellationToken);
        }

        if (Respond != null)
        {
            return Respond(body);
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"access_token\":\"access-2\",\"refresh_token\":\"refresh-2\",\"token_type\":\"Bearer\",\"expires_in\":864000}", Encoding.UTF8, "application/json")
        };
    }

}

sealed class FlakyDeleteStore : IPandaDocTokenStoreAsync
{

    private readonly PandaDocMemoryTokenStore _inner = new PandaDocMemoryTokenStore();

    public bool FailDeletes { get; set; }

    public ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        return new ValueTask<PandaDocOAuthGrant?>(_inner.Read(credentialId));
    }

    public ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        _inner.Write(credentialId, grant);
        return default;
    }

    public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        if (FailDeletes)
        {
            throw new IOException("store unavailable");
        }

        _inner.Delete(credentialId);
        return default;
    }

}

sealed class BadKeyScript : HttpMessageHandler
{

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        string body;
        HttpStatusCode status;
        if (path.EndsWith("/api-keys", StringComparison.Ordinal))
        {
            status = HttpStatusCode.OK;
            body = "{\"key\":\"bad\\nsecret-key-value\",\"user_id\":\"user-typed\",\"workspace_id\":\"ws-typed\"}";
        }
        else if (path.EndsWith("/public/v1/users", StringComparison.Ordinal))
        {
            status = HttpStatusCode.Created;
            body = "{\"user_id\":\"user-typed\",\"workspaces\":[]}";
        }
        else
        {
            status = HttpStatusCode.Created;
            body = "{\"id\":\"ws-typed\",\"name\":\"Typed\"}";
        }

        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

}

sealed class ProvisionHold : HttpMessageHandler
{

    public TaskCompletionSource UserEntered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/public/v1/users", StringComparison.Ordinal))
        {
            UserEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"id\":\"ws-cancel\",\"name\":\"Cancel\"}", Encoding.UTF8, "application/json") };
    }

}

sealed class KeyBlockStore : IPandaDocTokenStoreAsync
{

    private readonly PandaDocMemoryTokenStore _inner = new PandaDocMemoryTokenStore();

    public string? BlockId { get; set; }

    public TaskCompletionSource Block { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Entered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<string, Task?>? OnRead { get; set; }

    public async ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        if (credentialId == BlockId && !Block.Task.IsCompleted)
        {
            Entered.TrySetResult();
            await Block.Task.WaitAsync(cancellationToken);
        }

        var reenter = OnRead?.Invoke(credentialId);
        if (reenter != null)
        {
            await reenter.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }

        return _inner.Read(credentialId);
    }

    public ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        _inner.Write(credentialId, grant);
        return default;
    }

    public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        _inner.Delete(credentialId);
        return default;
    }

}

sealed class RotateOnReadStore : IPandaDocTokenStore
{

    private int _reads;

    public PandaDocMemoryTokenStore Inner { get; } = new PandaDocMemoryTokenStore();

    public volatile bool Armed;

    public PandaDocOAuthGrant? Read(string credentialId)
    {
        // Another instance stores a rotated grant between the refresh's own re-read after invalid_grant and any later read.
        if (Armed && Interlocked.Increment(ref _reads) == 2)
        {
            Inner.Write(credentialId, new PandaDocOAuthGrant { CredentialId = credentialId, AccessToken = "access-g2", RefreshToken = "refresh-g2", AccessExpiresAt = DateTimeOffset.UtcNow.AddDays(300), Scope = "read write" });
        }

        return Inner.Read(credentialId);
    }

    public void Write(string credentialId, PandaDocOAuthGrant grant) => Inner.Write(credentialId, grant);

    public void Delete(string credentialId) => Inner.Delete(credentialId);

}

sealed class FailingWriteStore : IPandaDocTokenStoreAsync
{

    private int _writeCalls;

    public PandaDocMemoryTokenStore Inner { get; } = new PandaDocMemoryTokenStore();

    public int FailWrites { get; set; }

    public int WriteCalls => Volatile.Read(ref _writeCalls);

    public ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default) => new ValueTask<PandaDocOAuthGrant?>(Inner.Read(credentialId));

    public ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _writeCalls);
        if (FailWrites > 0)
        {
            FailWrites--;
            throw new IOException("token store unavailable");
        }

        Inner.Write(credentialId, grant);
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        Inner.Delete(credentialId);
        return ValueTask.CompletedTask;
    }

}

sealed class ScriptedWriteStore : IPandaDocTokenStoreAsync
{

    private int _writeCalls;

    private int _failWrites;

    public PandaDocMemoryTokenStore Inner { get; } = new PandaDocMemoryTokenStore();

    public int FailWrites { get => Volatile.Read(ref _failWrites); set => Volatile.Write(ref _failWrites, value); }

    public Func<string, bool>? FailWhen { get; set; }

    public int WriteCalls => Volatile.Read(ref _writeCalls);

    /// <summary>When set, the next write waits for it after <see cref="WriteEntered"/> completes, then writes.</summary>
    public TaskCompletionSource? PauseNextWrite { get; set; }

    public TaskCompletionSource WriteEntered { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default) => new ValueTask<PandaDocOAuthGrant?>(Inner.Read(credentialId));

    public async ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _writeCalls);
        if (FailWhen != null && FailWhen(credentialId))
        {
            throw new IOException("token store unavailable");
        }

        var failing = Volatile.Read(ref _failWrites);
        while (failing > 0)
        {
            if (Interlocked.CompareExchange(ref _failWrites, failing - 1, failing) == failing)
            {
                throw new IOException("token store unavailable");
            }

            failing = Volatile.Read(ref _failWrites);
        }

        var pause = PauseNextWrite;
        if (pause != null && WriteEntered.TrySetResult())
        {
            await pause.Task;
        }

        Inner.Write(credentialId, grant);
    }

    public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        Inner.Delete(credentialId);
        return ValueTask.CompletedTask;
    }

}

sealed class ToggleStore : IPandaDocTokenStoreAsync
{

    public PandaDocMemoryTokenStore Inner { get; } = new PandaDocMemoryTokenStore();

    public volatile bool FailReads;

    public volatile bool FailWrites;

    public ValueTask<PandaDocOAuthGrant?> ReadAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        return FailReads ? throw new IOException("token store unavailable") : new ValueTask<PandaDocOAuthGrant?>(Inner.Read(credentialId));
    }

    public ValueTask WriteAsync(string credentialId, PandaDocOAuthGrant grant, CancellationToken cancellationToken = default)
    {
        if (FailWrites)
        {
            throw new IOException("token store unavailable");
        }

        Inner.Write(credentialId, grant);
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string credentialId, CancellationToken cancellationToken = default)
    {
        Inner.Delete(credentialId);
        return ValueTask.CompletedTask;
    }

}
