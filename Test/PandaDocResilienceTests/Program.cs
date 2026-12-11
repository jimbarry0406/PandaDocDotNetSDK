using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using PandaDocDotNetSDK;

var failures = 0;

void Check(bool condition, string message)
{
    if (condition)
    {
        Console.WriteLine("ok  " + message);
        return;
    }

    failures++;
    Console.WriteLine("FAIL " + message);
}

Check(PandaDocPublishedLimits.DelaySeconds(10) == 6, "sandbox spacing is 6 seconds");
Check(PandaDocPublishedLimits.DelaySeconds(50) == 2, "50 rpm spacing is 2 seconds");
Check(PandaDocPublishedLimits.DelaySeconds(2000) == 1, "2000 rpm spacing floors at 1 second");
Check(PandaDocPublishedLimits.SandboxRequestsPerMinute == 10, "sandbox quota is 10 rpm");
Check(PandaDocPublishedLimits.WindowSeconds == 60, "window is 60 seconds");

Check(ClassOf(HttpMethod.Post, "/public/v1/documents/doc/send") == PandaDocRetryClass.Once, "send is not retried");
Check(ClassOf(HttpMethod.Post, "/public/v1/documents/doc/send-reminder") == PandaDocRetryClass.Once, "reminder is not retried");
Check(ClassOf(HttpMethod.Post, "/oauth2/access_token") == PandaDocRetryClass.Once, "oauth code exchange is not retried");
Check(ClassOf(HttpMethod.Get, "/public/v1/documents") == PandaDocRetryClass.Read, "list is retried");
Check(ClassOf(HttpMethod.Get, "/public/v1/documents/doc/details") == PandaDocRetryClass.Processing, "details waits through 409");
Check(ClassOf(HttpMethod.Delete, "/public/v1/documents/doc") == PandaDocRetryClass.Delete, "delete is retried");

var sandbox = PandaDocRateBudget.Select("GET", "/public/v1/documents", null, null, PandaDocEnvironment.Sandbox);
var productionDownload = PandaDocRateBudget.Select("GET", "/public/v1/documents/doc/download", null, null, PandaDocEnvironment.Production);
var productionTemplate = PandaDocRateBudget.Select("POST", "/public/v1/documents", "application/json", Encoding.UTF8.GetBytes("{\"template_uuid\":\"abc\"}"), PandaDocEnvironment.Production);
var productionPdf = PandaDocRateBudget.Select("POST", "/public/v1/documents", "multipart/form-data", null, PandaDocEnvironment.Production);
Check(sandbox.RequestsPerMinute == 10, "sandbox shares one bucket");
Check(productionDownload.RequestsPerMinute == PandaDocPublishedLimits.DownloadDocumentPerMinute, "download uses its own quota");
Check(productionTemplate.RequestsPerMinute == PandaDocPublishedLimits.CreateDocumentFromTemplatePerMinute, "template create uses the template quota");
Check(productionPdf.RequestsPerMinute == PandaDocPublishedLimits.CreateDocumentFromPdfPerMinute, "pdf create uses the pdf quota");

var fast = PandaDocClientOptions.CreateDefault();
fast.RequestsPerMinuteOverride = 100000;
fast.RateLimitDelay = TimeSpan.FromMilliseconds(1);
fast.RateLimitRetries = 2;
foreach (var policy in fast.Policies.Values)
{
    policy.BaseDelay = TimeSpan.Zero;
    policy.MaxDelay = TimeSpan.Zero;
    policy.JitterFactor = 0;
}

var send500 = await Send(fast, HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send", new int[] { 500, 500 });
Check(send500.Calls == 1 && send500.Status == 500, "send does not retry HTTP 500");

var send429 = await Send(fast, HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send", new int[] { 429, 200 });
Check(send429.Calls == 2 && send429.Status == 200, "send does retry HTTP 429");

var read503 = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents", new int[] { 503, 200 });
Check(read503.Calls == 2 && read503.Status == 200, "list retries HTTP 503");

var tooMany = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents?count=101", new int[] { 200 });
Check(tooMany.Calls == 0 && tooMany.Error is ArgumentOutOfRangeException, "count above 100 is rejected locally");

var oversized = new StringContent(new string('x', PandaDocPublishedLimits.RequestBodyBytes + 1), Encoding.UTF8, "application/json");
var tooLarge = await Send(fast, HttpMethod.Post, "https://api.pandadoc.com/public/v1/documents/doc/send", new int[] { 200 }, oversized);
Check(tooLarge.Calls == 0 && tooLarge.Error is PandaDocRejectedException, "bodies over 2 MB are rejected locally");

var sameDocument = PandaDocRateBudget.Select("GET", "/public/v1/documents/oXvyvGgFYScMTQwnuv9yg3/details", null, null, PandaDocEnvironment.Production);
var otherDocument = PandaDocRateBudget.Select("GET", "/public/v1/documents/Zaumf6TCJXPzCSFgbRRoif/details", null, null, PandaDocEnvironment.Production);
var listDocuments = PandaDocRateBudget.Select("GET", "/public/v1/documents", null, null, PandaDocEnvironment.Production);
var listTemplates = PandaDocRateBudget.Select("GET", "/public/v1/templates", null, null, PandaDocEnvironment.Production);
Check(sameDocument.Bucket == otherDocument.Bucket, "one details endpoint shares a quota across document ids");
Check(listDocuments.Bucket != listTemplates.Bucket, "list documents and list templates have separate quotas");
Check(sameDocument.RequestsPerMinute == PandaDocPublishedLimits.DocumentDetailsPerMinute, "details uses the details quota");
Check(listDocuments.RequestsPerMinute == PandaDocPublishedLimits.ListStatusDeletePerMinute, "list uses the list quota");

var badCount = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents?count=abc", new int[] { 200 });
Check(badCount.Calls == 0 && badCount.Error is ArgumentOutOfRangeException, "a non-integer count is rejected locally");

fast.OnRetry = _ => throw new InvalidOperationException("log failed");
var callback = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents", new int[] { 503, 200 });
fast.OnRetry = null;
Check(callback.Calls == 2 && callback.Status == 200 && callback.Body == "{}", "a throwing retry callback still returns the response body");

try
{
    _ = PandaDocPages.Enumerate<int, int>(null!, _ => null, 1);
    Check(false, "null page delegate is rejected before enumeration");
}
catch (ArgumentNullException)
{
    Check(true, "null page delegate is rejected before enumeration");
}

var mentioned = PandaDocRateBudget.Select("POST", "/public/v1/documents", "application/json", Encoding.UTF8.GetBytes("{\"name\":\"template_uuid\"}"), PandaDocEnvironment.Production);
Check(mentioned.RequestsPerMinute == PandaDocPublishedLimits.CreateDocumentFromPdfPerMinute, "a template_uuid value is not treated as a template create");
Check(PandaDocRateBudget.Normalize("/public/v1/documents/12/details").Contains("/12/", StringComparison.Ordinal), "a short number stays in the quota path");

var duplicateCount = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents?count=1&count=101", new int[] { 200 });
Check(duplicateCount.Calls == 0 && duplicateCount.Error is ArgumentException, "repeated count values are rejected locally");

var firstKey = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
firstKey.Headers.TryAddWithoutValidation("Authorization", "API-Key example");
var secondKey = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
secondKey.Headers.TryAddWithoutValidation("Authorization", "API-Key example");
var otherKey = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
otherKey.Headers.TryAddWithoutValidation("Authorization", "API-Key other");
Check(ReferenceEquals(PandaDocRateGate.Shared(firstKey), PandaDocRateGate.Shared(secondKey)), "one credential shares one local window");
Check(!ReferenceEquals(PandaDocRateGate.Shared(firstKey), PandaDocRateGate.Shared(otherKey)), "different credentials keep separate windows");

var infinite = PandaDocClientOptions.CreateDefault();
infinite.RequestsPerMinuteOverride = 100000;
infinite.RateLimitRetries = 0;
infinite.Policies[PandaDocRetryClass.Read].AttemptTimeout = Timeout.InfiniteTimeSpan;
infinite.Policies[PandaDocRetryClass.Read].OverallTimeout = Timeout.InfiniteTimeSpan;
var infiniteCall = await Send(infinite, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents", new int[] { 200 });
Check(infiniteCall.Status == 200 && infiniteCall.Error == null, "infinite timeouts still complete");

var sharedOptions = PandaDocClientOptions.CreateDefault();
using (var client = new PandaDocClient("test-key", sharedOptions))
{
    var handlerOptions = HandlerOptions(client.HttpClient);
    Check(ReferenceEquals(client.Options, handlerOptions) && !ReferenceEquals(client.Options, sharedOptions) && client.Options.IsFrozen && !sharedOptions.IsFrozen, "the client and the retry handler share one frozen copy, not the caller's object");
    sharedOptions.MaxStatusWait = TimeSpan.FromMinutes(1);
    Check(client.Options.MaxStatusWait == TimeSpan.FromMinutes(5), "changing the caller's options after construction does not reach the client");
    try
    {
        client.Options.MaxStatusWait = TimeSpan.FromMinutes(1);
        Check(false, "a client's options cannot be changed");
    }
    catch (InvalidOperationException)
    {
        Check(client.Options.MaxStatusWait == TimeSpan.FromMinutes(5), "a client's options cannot be changed");
    }

    var cloned = client.Options.Clone();
    cloned.MaxStatusWait = TimeSpan.FromMinutes(2);
    cloned.Policies[PandaDocRetryClass.Read].MaxAttempts = 9;
    Check(!cloned.IsFrozen && client.Options.Policies[PandaDocRetryClass.Read].MaxAttempts != 9 && !ReferenceEquals(cloned.Policies[PandaDocRetryClass.Read].RetryStatusCodes, client.Options.Policies[PandaDocRetryClass.Read].RetryStatusCodes), "Clone is deep and unfrozen");
    Check(!client.HttpClient.DefaultRequestHeaders.Contains("Authorization"), "the key is applied per request, not stored in the shared default headers");
}

var sawKey = false;
var probeOptions = PandaDocClientOptions.CreateDefault();
probeOptions.RequestsPerMinuteOverride = 100000;
probeOptions.RateLimitRetries = 0;
var probe = new HeaderProbe();
var probeHandler = new PandaDocResilienceHandler(probeOptions, probe);
using (var http = new HttpClient(probeHandler) { Timeout = Timeout.InfiniteTimeSpan })
{
    http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key example");
    using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
    sawKey = probe.SawApiKey;
}
Check(sawKey, "the retry handler sees the API-Key header");

var pagesCancelled = new CancellationTokenSource();
pagesCancelled.Cancel();
var pageCalled = false;
try
{
    await foreach (var _ in PandaDocPages.Enumerate<int, int>(
        (page, token) =>
        {
            pageCalled = true;
            token.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        },
        _ => Array.Empty<int>(),
        1,
        cancellationToken: pagesCancelled.Token))
    {
    }

    Check(false, "enumerate stops when its token is already cancelled");
}
catch (OperationCanceledException)
{
    Check(!pageCalled, "enumerate stops when its token is already cancelled");
}

var tight = PandaDocClientOptions.CreateDefault();
tight.RequestsPerMinuteOverride = 100000;
tight.RateLimitRetries = 0;
tight.MaxInFlight = 1;
tight.MaxQueuedRequests = 0;
tight.CircuitFailureThreshold = 0;
var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var script = new HoldingHandler(held, release);
var sharedHandler = new PandaDocResilienceHandler(tight, script);
using var sharedHttp = new HttpClient(sharedHandler) { Timeout = Timeout.InfiniteTimeSpan };
var firstRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
firstRequest.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-test");
var firstCall = sharedHttp.SendAsync(firstRequest);
var startedHold = Stopwatch.StartNew();
while (held.Task.IsCompleted == false && startedHold.Elapsed < TimeSpan.FromSeconds(2))
{
    await Task.Delay(10);
}
Exception? secondError = null;
if (held.Task.IsCompleted)
{
    try
    {
        var secondRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        secondRequest.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-test");
        using var secondResponse = await sharedHttp.SendAsync(secondRequest);
    }
    catch (Exception ex)
    {
        secondError = ex;
    }
}
release.TrySetResult();
using var firstResponse = await firstCall;
Check(held.Task.IsCompleted && firstResponse.IsSuccessStatusCode && secondError is PandaDocBusyException && script.Calls == 1, "callers past the local queue fail immediately");

var quota = new PandaDocRateGate();
await quota.EnterAsync("documents", 1, TimeSpan.FromSeconds(2), CancellationToken.None);
var rejectedAt = Stopwatch.StartNew();
try
{
    await quota.EnterAsync("documents", 1, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(20), 0, CancellationToken.None);
    Check(false, "a call that would miss the quota fails immediately");
}
catch (PandaDocBusyException busy)
{
    Check(rejectedAt.Elapsed < TimeSpan.FromMilliseconds(150) && busy.RetryAfter > TimeSpan.Zero, "a call that would miss the quota fails immediately");
}

var circuit = new PandaDocRateGate();
var pause = TimeSpan.FromMilliseconds(200);
circuit.RecordFailure(2, pause);
circuit.RecordFailure(2, pause);
var paused = circuit.TryAdmit(2, pause, out _, out var retryAfter);
Check(!paused && retryAfter > TimeSpan.Zero, "an outage pauses new calls");
await Task.Delay(pause + TimeSpan.FromMilliseconds(50));
var duringPause = new PandaDocRateGate();
duringPause.RecordFailure(1, TimeSpan.FromSeconds(30));
duringPause.RecordSuccess(1, TimeSpan.FromSeconds(30));
Check(!duringPause.TryAdmit(1, TimeSpan.FromSeconds(30), out _, out _), "an older success does not lift the pause");

var probing = circuit.TryAdmit(2, pause, out var isProbe, out _);
circuit.RecordFailure(2, pause);
var closedAgain = circuit.TryAdmit(2, pause, out _, out var pausedAgain);
circuit.RecordSuccess(2, pause);
Check(probing && isProbe && !closedAgain && pausedAgain > TimeSpan.Zero, "a failed probe keeps the pause in place");

var gate = new PandaDocRateGate();
var window = TimeSpan.FromMilliseconds(200);
var started = Stopwatch.StartNew();
await gate.EnterAsync("test", 1, window, CancellationToken.None);
await gate.EnterAsync("test", 1, window, CancellationToken.None);
Check(started.Elapsed >= TimeSpan.FromMilliseconds(150), "the local window holds the next call");

var busyOutcome = PandaDocOutcome.Describe(new PandaDocBusyException(TimeSpan.FromSeconds(3)));
var unavailableOutcome = PandaDocOutcome.Describe(new PandaDocUnavailableException(TimeSpan.FromSeconds(4)));
var sentTimeout = PandaDocOutcome.Describe(new PandaDocTimeoutException("sent", true));
var unsentTimeout = PandaDocOutcome.Describe(new PandaDocTimeoutException("unsent", false));
var limitedHeaders = new Dictionary<string, IEnumerable<string>> { ["Retry-After"] = new[] { "2" } };
var limited = PandaDocOutcome.Describe(new PandaDocApiException("limited", 429, "", limitedHeaders, null));
var garbageHeaders = new Dictionary<string, IEnumerable<string>> { ["Retry-After"] = new[] { "nope" } };
var garbage = PandaDocOutcome.Describe(new PandaDocApiException("limited", 429, "", garbageHeaders, null));
var rejectedOutcome = PandaDocOutcome.Describe(new PandaDocRejectedException("PandaDoc found more than one document."));
var misuseOutcome = PandaDocOutcome.Describe(new InvalidOperationException("PandaDoc can replace a bearer token only on a bearer client."));
Check(busyOutcome.Kind == PandaDocOutcomeKind.Busy && busyOutcome.Sent == false && busyOutcome.RetryAfter == TimeSpan.FromSeconds(3), "describe busy");
Check(unavailableOutcome.Kind == PandaDocOutcomeKind.Unavailable && unavailableOutcome.Sent == false && unavailableOutcome.RetryAfter == TimeSpan.FromSeconds(4), "describe unavailable");
Check(sentTimeout.Kind == PandaDocOutcomeKind.TimedOut && sentTimeout.Sent == true && sentTimeout.RetryAfter == null, "describe timeout sent");
Check(unsentTimeout.Kind == PandaDocOutcomeKind.TimedOut && unsentTimeout.Sent == false && unsentTimeout.RetryAfter == null, "describe timeout not sent");
Check(limited.Kind == PandaDocOutcomeKind.RateLimited && limited.Sent == true && limited.RetryAfter == TimeSpan.FromSeconds(2), "describe 429 retry-after");
Check(garbage.Kind == PandaDocOutcomeKind.RateLimited && garbage.RetryAfter == null, "describe garbage retry-after");
Check(rejectedOutcome.Kind == PandaDocOutcomeKind.Rejected && rejectedOutcome.Sent == false, "describe PandaDoc rejection");
Check(misuseOutcome.Kind == PandaDocOutcomeKind.Other, "a misuse InvalidOperationException is not classified by its message");
Check(new PandaDocRejectedException("x") is PandaDocException && new PandaDocBusyException(TimeSpan.Zero) is PandaDocException && new PandaDocTimeoutException("t", false) is PandaDocException && new PandaDocApiException("m", 500, null, new Dictionary<string, IEnumerable<string>>(), null) is PandaDocException, "every SDK failure derives from PandaDocException");
Check(new PandaDocBusyException(TimeSpan.FromSeconds(1)).IsRetryable && !new PandaDocTimeoutException("t", true).IsRetryable && new PandaDocTimeoutException("t", false).IsRetryable && !new PandaDocApiException("m", 400, null, new Dictionary<string, IEnumerable<string>>(), null).IsRetryable && ReadFailure(503).IsRetryable && !new PandaDocApiException("m", 503, null, new Dictionary<string, IEnumerable<string>>(), null).IsRetryable, "IsRetryable follows the outcome kind and whether the call was sent");
static PandaDocApiException ReadFailure(int status)
{
    var failure = new PandaDocApiException("m", status, null, new Dictionary<string, IEnumerable<string>>(), null);
    PandaDocOutcome.NoteMethod(failure, "GET");
    return failure;
}
try
{
    PandaDocOutcome.Describe(null!);
    Check(false, "null exception is rejected");
}
catch (ArgumentNullException)
{
    Check(true, "null exception is rejected");
}

var notices = new List<PandaDocCallNotice>();
fast.OnCall = notice => notices.Add(notice);
var noticed = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents?count=1", new int[] { 200 });
fast.OnCall = _ => throw new InvalidOperationException("call log failed");
var noticedThrow = await Send(fast, HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents?count=1", new int[] { 200 });
fast.OnCall = null;
Check(notices.Count == 1 && notices[0].Kind == PandaDocOutcomeKind.Succeeded && notices[0].Path == "/public/v1/documents" && notices[0].Path.IndexOf('?') < 0, "one success fires once without a query");
Check(noticed.Status == 200 && noticedThrow.Status == 200 && noticedThrow.Error == null, "a throwing call callback still returns the response");

var busyNotices = new List<PandaDocCallNotice>();
var busyOptions = PandaDocClientOptions.CreateDefault();
busyOptions.RequestsPerMinuteOverride = 100000;
busyOptions.RateLimitRetries = 0;
busyOptions.MaxInFlight = 1;
busyOptions.MaxQueuedRequests = 0;
busyOptions.MaxQueueWait = TimeSpan.Zero;
busyOptions.CircuitFailureThreshold = 0;
busyOptions.OnCall = notice => busyNotices.Add(notice);
var busyHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var busyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var busyScript = new HoldingHandler(busyHeld, busyRelease);
var busyHandler = new PandaDocResilienceHandler(busyOptions, busyScript);
using (var busyHttp = new HttpClient(busyHandler) { Timeout = Timeout.InfiniteTimeSpan })
{
    var busyFirst = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
    busyFirst.Headers.TryAddWithoutValidation("Authorization", "API-Key call-busy");
    var busyCall = busyHttp.SendAsync(busyFirst);
    var busyWatch = Stopwatch.StartNew();
    while (!busyHeld.Task.IsCompleted && busyWatch.Elapsed < TimeSpan.FromSeconds(2))
    {
        await Task.Delay(10);
    }

    Exception? busyError = null;
    if (busyHeld.Task.IsCompleted)
    {
        try
        {
            var busySecond = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
            busySecond.Headers.TryAddWithoutValidation("Authorization", "API-Key call-busy");
            using var busyResponse = await busyHttp.SendAsync(busySecond);
        }
        catch (Exception ex)
        {
            busyError = ex;
        }
    }

    busyRelease.TrySetResult();
    using var busyDone = await busyCall;
    var busyNotice = busyNotices.Find(notice => notice.Kind == PandaDocOutcomeKind.Busy);
    Check(busyError is PandaDocBusyException && busyNotice != null && busyNotice.Sent == false && busyNotice.Attempts == 0, "a busy refusal fires once with Sent false and Attempts 0");
}

using (var production = PandaDocClient.ForProduction("factory-production-key"))
{
    Check(production.Options.Environment == PandaDocEnvironment.Production && production.Options.MaxInFlight == 64 && production.Options.MaxQueuedRequests == 32 && production.Options.InteractiveReserve == 8, "ForProduction sets production and 64/32 with 8 interactive slots");
}

using (var sandboxClient = PandaDocClient.ForSandbox("factory-sandbox-key"))
{
    Check(sandboxClient.Options.Environment == PandaDocEnvironment.Sandbox && sandboxClient.Options.MaxInFlight == 4 && sandboxClient.Options.MaxQueuedRequests == 5 && sandboxClient.Options.InteractiveReserve == 1, "ForSandbox sets 4/5 with 1 interactive slot");
}

using (var clashFirst = PandaDocClient.ForProduction("factory-clash-key"))
{
    Exception? clash = null;
    try
    {
        using var clashSecond = PandaDocClient.ForSandbox("factory-clash-key");
    }
    catch (Exception ex)
    {
        clash = ex;
    }

    Check(clash is InvalidOperationException
        && clash.Message.Contains("64", StringComparison.Ordinal)
        && clash.Message.Contains("32", StringComparison.Ordinal)
        && clash.Message.Contains("4", StringComparison.Ordinal)
        && clash.Message.Contains("5", StringComparison.Ordinal)
        && clash.Message.IndexOf("factory-clash-key", StringComparison.Ordinal) < 0, "a second client with a different cap throws without the key");
}

var queueOptions = PandaDocClientOptions.CreateDefault();
queueOptions.Environment = PandaDocEnvironment.Sandbox;
queueOptions.MaxInFlight = 20;
queueOptions.MaxQueuedRequests = 5;
queueOptions.MaxQueueWait = TimeSpan.FromSeconds(30);
queueOptions.RateLimitRetries = 0;
queueOptions.CircuitFailureThreshold = 0;
foreach (var policy in queueOptions.Policies.Values)
{
    policy.BaseDelay = TimeSpan.Zero;
    policy.MaxDelay = TimeSpan.Zero;
    policy.JitterFactor = 0;
}

var queueScript = new ScriptedHandler(new int[] { 200 });
var queueHandler = new PandaDocResilienceHandler(queueOptions, queueScript);
using (var queueHttp = new HttpClient(queueHandler) { Timeout = Timeout.InfiniteTimeSpan })
{
    for (var hit = 0; hit < 10; hit++)
    {
        var fill = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        fill.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-formula");
        using var fillResponse = await queueHttp.SendAsync(fill);
    }

    using var queueStop = new CancellationTokenSource();
    var waiters = new List<Task>();
    for (var waiter = 0; waiter < 5; waiter++)
    {
        var waiting = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        waiting.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-formula");
        waiters.Add(queueHttp.SendAsync(waiting, queueStop.Token));
        await Task.Delay(30);
    }

    Exception? sixth = null;
    var sixthWatch = Stopwatch.StartNew();
    try
    {
        var extra = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        extra.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-formula");
        using var extraResponse = await queueHttp.SendAsync(extra);
    }
    catch (Exception ex)
    {
        sixth = ex;
    }

    queueStop.Cancel();
    try
    {
        await Task.WhenAll(waiters);
    }
    catch (Exception)
    {
    }

    Check(sixth is PandaDocBusyException && sixthWatch.Elapsed < TimeSpan.FromSeconds(2), "a sixth sandbox waiter is rejected at 6 second spacing and a 30 second wait");
}

var hugeOptions = PandaDocClientOptions.CreateDefault();
hugeOptions.Environment = PandaDocEnvironment.Sandbox;
hugeOptions.MaxInFlight = 4;
hugeOptions.MaxQueuedRequests = 1;
hugeOptions.MaxQueueWait = TimeSpan.MaxValue;
hugeOptions.RateLimitRetries = 0;
hugeOptions.CircuitFailureThreshold = 0;
var hugeHandler = new PandaDocResilienceHandler(hugeOptions, new ScriptedHandler(new int[] { 200 }));
using (var hugeHttp = new HttpClient(hugeHandler) { Timeout = Timeout.InfiniteTimeSpan })
{
    for (var hit = 0; hit < 10; hit++)
    {
        var fill = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        fill.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-huge");
        using var fillResponse = await hugeHttp.SendAsync(fill);
    }

    using var hugeStop = new CancellationTokenSource();
    var hugeWaiting = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
    hugeWaiting.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-huge");
    var hugeWaiter = hugeHttp.SendAsync(hugeWaiting, hugeStop.Token);
    await Task.Delay(50);
    var hugeStillWaiting = !hugeWaiter.IsCompleted;
    Exception? hugeSecond = null;
    var hugeWatch = Stopwatch.StartNew();
    try
    {
        var extra = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
        extra.Headers.TryAddWithoutValidation("Authorization", "API-Key queue-huge");
        using var extraResponse = await hugeHttp.SendAsync(extra);
    }
    catch (Exception ex)
    {
        hugeSecond = ex;
    }

    hugeStop.Cancel();
    try
    {
        await hugeWaiter;
    }
    catch (Exception)
    {
    }

    Check(hugeStillWaiting && hugeSecond is PandaDocBusyException && hugeWatch.Elapsed < TimeSpan.FromSeconds(2), "a huge queue wait still keeps the configured waiter");
}

var peekOptions = PandaDocClientOptions.CreateDefault();
peekOptions.RequestsPerMinuteOverride = 1;
peekOptions.RateLimitRetries = 0;
peekOptions.CircuitFailureThreshold = 0;
var peekHandler = new PandaDocResilienceHandler(peekOptions, new ScriptedHandler(new int[] { 200 }));
using (var peekHttp = new HttpClient(peekHandler) { Timeout = Timeout.InfiniteTimeSpan })
using (var peekClient = new PandaDocClient(peekHttp, peekOptions))
{
    peekHttp.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key peek-delay");
    using var peekHit = await peekHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
    var firstPeek = peekClient.PeekAdmission(HttpMethod.Get, "/public/v1/documents");
    var secondPeek = peekClient.PeekAdmission(HttpMethod.Get, "/public/v1/documents");
    var peekDrift = (firstPeek.Delay - secondPeek.Delay).Duration();
    Check(firstPeek.Delay > TimeSpan.Zero && !firstPeek.Paused && !secondPeek.Paused && peekDrift < TimeSpan.FromMilliseconds(20), "peek reports a delay and does not take a slot");
    try
    {
        peekClient.PeekAdmission(HttpMethod.Get, "/public/v1/documents?count=1");
        Check(false, "peek rejects a path with a query");
    }
    catch (ArgumentException)
    {
        Check(true, "peek rejects a path with a query");
    }
}

var pauseOptions = PandaDocClientOptions.CreateDefault();
pauseOptions.RequestsPerMinuteOverride = 100;
pauseOptions.RateLimitRetries = 0;
pauseOptions.CircuitFailureThreshold = 1;
pauseOptions.CircuitBreakDuration = TimeSpan.FromSeconds(30);
var pauseHandler = new PandaDocResilienceHandler(pauseOptions, new ScriptedHandler(new int[] { 500 }));
using (var pauseHttp = new HttpClient(pauseHandler) { Timeout = Timeout.InfiniteTimeSpan })
using (var pauseClient = new PandaDocClient(pauseHttp, pauseOptions))
{
    pauseHttp.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key peek-paused");
    using var pauseHit = await pauseHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
    var pausedPeek = pauseClient.PeekAdmission(HttpMethod.Get, "/public/v1/documents");
    Check(pausedPeek.Paused && pausedPeek.Delay > TimeSpan.Zero, "an open circuit peek is paused");
}

var waitPaths = new List<string>();
var advanced = await WaitFor(waitPaths, PandaDocEnvironment.Production, TimeSpan.FromSeconds(8), DocumentStatusEnum.DocumentDraft, new string[] { "document.uploaded", "document.sent" }, "API-Key wait-advance");
Check(advanced.Status == "document.sent" && advanced.Calls == 2 && advanced.Error == null, "waiting for draft returns a later sent status and stops");
var stopped = await WaitFor(waitPaths, PandaDocEnvironment.Production, TimeSpan.FromSeconds(5), DocumentStatusEnum.DocumentDraft, new string[] { "document.error", "document.sent" }, "API-Key wait-error");
Check(stopped.Error is PandaDocDocumentStoppedException stoppedError && stoppedError.Status == "document.error" && stopped.Calls == 1, "document.error stops the wait");
var expired = await WaitFor(waitPaths, PandaDocEnvironment.Production, TimeSpan.FromMilliseconds(200), DocumentStatusEnum.DocumentDraft, new string[] { "document.uploaded", "document.sent" }, "API-Key wait-expired");
Check(expired.Error is PandaDocWaitExpiredException && expired.Calls == 1, "a deadline shorter than the second spacing expires after one poll");
Check(waitPaths.TrueForAll(path => !path.EndsWith("/send", StringComparison.OrdinalIgnoreCase)), "wait does not call send");

var webhookBody = Encoding.UTF8.GetBytes("{\"event\":\"recipient_completed\"}");
var webhookHash = HMACSHA256.HashData(Encoding.UTF8.GetBytes("webhook-secret"), webhookBody);
var webhookHex = Convert.ToHexString(webhookHash).ToLowerInvariant();
var flippedHex = webhookHex[..^1] + (webhookHex[^1] == '0' ? '1' : '0');
Check(PandaDocWebhooks.SignatureMatches("webhook-secret", webhookBody, webhookHex), "webhook hmac matches");
Check(!PandaDocWebhooks.SignatureMatches("webhook-secret", webhookBody, flippedHex), "a flipped webhook character does not match");
Check(!PandaDocWebhooks.SignatureMatches("webhook-secret", webhookBody, webhookHex + "a"), "odd-length webhook hex returns false");
Check(!PandaDocWebhooks.SignatureMatches("", webhookBody, webhookHex), "an empty webhook key returns false");
Check(!PandaDocWebhooks.SignatureMatches("webhook-secret", webhookBody, new string('a', 80)), "a long webhook signature returns false");

var createRouter = new CreateRouter();
var createOptions = PandaDocClientOptions.CreateDefault();
createOptions.RequestsPerMinuteOverride = 100000;
createOptions.RateLimitRetries = 0;
createOptions.CircuitFailureThreshold = 0;
foreach (var policy in createOptions.Policies.Values)
{
    policy.BaseDelay = TimeSpan.Zero;
    policy.MaxDelay = TimeSpan.Zero;
    policy.JitterFactor = 0;
}

var createHandler = new PandaDocResilienceHandler(createOptions, createRouter);
using (var createHttp = new HttpClient(createHandler) { Timeout = Timeout.InfiniteTimeSpan })
using (var createClient = new PandaDocClient(createHttp, createOptions))
{
    createHttp.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key create-once");
    var metadata = new Dictionary<string, object> { ["order"] = "1" };
    var body = new DocumentCreateRequest { Name = "Once", Metadata = metadata };
    try
    {
        await createClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = body }, "abc");
        Check(false, "a short token is rejected before HTTP");
    }
    catch (ArgumentException)
    {
        Check(createRouter.Calls == 0, "a short token is rejected before HTTP");
    }

    createRouter.ListJson = "{\"results\":[{\"id\":\"a\"},{\"id\":\"b\"}]}";
    var postsBeforePair = createRouter.Posts;
    try
    {
        await createClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-two");
        Check(false, "two listed documents throw");
    }
    catch (PandaDocRejectedException)
    {
        Check(createRouter.Posts == postsBeforePair, "two listed documents do not POST");
    }

    createRouter.ListJson = "{\"results\":[]}";
    createRouter.BlockPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var listsBeforeOverlap = createRouter.Lists;
    var overlapMeta = new Dictionary<string, object> { ["order"] = "1" };
    var overlapBody = new DocumentCreateRequest { Name = "Once", Metadata = overlapMeta };
    var overlapInput = new CreateDocumentInput { Body = overlapBody };
    var firstCreate = createClient.CreateDocumentOnceAsync(overlapInput, "token-overlap");
    var overlapWatch = Stopwatch.StartNew();
    while (createRouter.Posts == 0 && overlapWatch.Elapsed < TimeSpan.FromSeconds(2))
    {
        await Task.Delay(10);
    }

    var secondCreate = createClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Once" } }, "token-overlap");
    await Task.Delay(100);
    var postsWhileJoined = createRouter.Posts;
    var listsWhileJoined = createRouter.Lists;
    createRouter.BlockPost.TrySetResult();
    var firstResult = await firstCreate;
    var secondResult = await secondCreate;
    var lookup = createRouter.Queries.Find(query => query.Contains("metadata_sdk_request_id=", StringComparison.Ordinal));
    var lookupNames = lookup == null ? Array.Empty<string>() : lookup.TrimStart('?').Split('&').Select(part => part.Split('=')[0]).ToArray();
    Check(postsWhileJoined == 1 && listsWhileJoined == listsBeforeOverlap + 1 && firstResult.Id == "doc-1" && secondResult.Id == "doc-1", "two overlapping creates share one POST");
    Check(lookupNames.Contains("metadata_sdk_request_id") && !lookupNames.Contains("metadata"), "lookup uses metadata_sdk_request_id");
    Check(overlapMeta.Count == 1 && overlapMeta.ContainsKey("order") && !overlapMeta.ContainsKey("sdk_request_id") && ReferenceEquals(overlapBody.Metadata, overlapMeta), "caller metadata is unchanged");
}

var holdRouter = new CreateRouter();
var holdOptions = PandaDocClientOptions.CreateDefault();
holdOptions.RequestsPerMinuteOverride = 100000;
holdOptions.RateLimitRetries = 0;
holdOptions.CircuitFailureThreshold = 0;
holdOptions.Policies[PandaDocRetryClass.Write].AttemptTimeout = TimeSpan.FromMilliseconds(300);
holdOptions.Policies[PandaDocRetryClass.Write].OverallTimeout = TimeSpan.FromSeconds(2);
holdOptions.Policies[PandaDocRetryClass.Write].MaxAttempts = 1;
var holdHandler = new PandaDocResilienceHandler(holdOptions, holdRouter);
using (var holdHttp = new HttpClient(holdHandler) { Timeout = Timeout.InfiniteTimeSpan })
using (var holdClient = new PandaDocClient(holdHttp, holdOptions))
{
    holdHttp.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key create-hold");
    holdRouter.ListJson = "{\"results\":[]}";
    holdRouter.BlockPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Exception? holdError = null;
    try
    {
        await holdClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Hold" } }, "token-hold1");
    }
    catch (Exception ex)
    {
        holdError = ex;
    }

    var postsAfterTimeout = holdRouter.Posts;
    var listsAfterTimeout = holdRouter.Lists;
    Exception? replayError = null;
    try
    {
        await holdClient.CreateDocumentOnceAsync(new CreateDocumentInput { Body = new DocumentCreateRequest { Name = "Hold" } }, "token-hold1");
    }
    catch (Exception ex)
    {
        replayError = ex;
    }

    Check(holdError is PandaDocTimeoutException { Sent: true } && replayError is PandaDocTimeoutException && holdRouter.Posts == postsAfterTimeout && holdRouter.Lists == listsAfterTimeout + 1, "a sent timeout makes the next call list and not POST");
}

var streamRouter = new StreamRouter();
var streamOptions = PandaDocClientOptions.CreateDefault();
streamOptions.RequestsPerMinuteOverride = 100000;
streamOptions.RateLimitRetries = 0;
streamOptions.CircuitFailureThreshold = 0;
streamOptions.MaxInFlight = 1;
streamOptions.MaxQueuedRequests = 0;
streamOptions.MaxQueueWait = TimeSpan.Zero;
var streamHandler = new PandaDocResilienceHandler(streamOptions, streamRouter);
using (var streamHttp = new HttpClient(streamHandler) { Timeout = Timeout.InfiniteTimeSpan })
using (var streamClient = new PandaDocClient(streamHttp, streamOptions))
{
    streamHttp.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "API-Key stream-file");
    try
    {
        await streamClient.DownloadDocumentStreamAsync(new DownloadDocumentInput { DocumentId = " " });
        Check(false, "an empty document id is rejected before HTTP");
    }
    catch (ArgumentException)
    {
        Check(streamRouter.LastStream == null, "an empty document id is rejected before HTTP");
    }

    Exception? pending = null;
    try
    {
        using var pendingFile = await streamClient.DownloadDocumentStreamAsync(new DownloadDocumentInput { DocumentId = "doc-pending" });
    }
    catch (Exception ex)
    {
        pending = ex;
    }

    Exception? afterPending = null;
    try
    {
        using var afterPendingResponse = await streamHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
    }
    catch (Exception ex)
    {
        afterPending = ex;
    }

    Check(pending is PandaDocApiException { StatusCode: 202 } && afterPending == null, "a download that is not ready throws and releases the socket");
    var file = await streamClient.DownloadDocumentStreamAsync(new DownloadDocumentInput { DocumentId = "doc-stream" });
    var readBefore = streamRouter.LastStream?.ReadBytes ?? -1;
    var one = file.Content.Read(new byte[1]);
    var readAfter = streamRouter.LastStream?.ReadBytes ?? -1;
    Exception? blocked = null;
    try
    {
        using var blockedResponse = await streamHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents"));
    }
    catch (Exception ex)
    {
        blocked = ex;
    }

    file.Dispose();
    file.Dispose();
    var downloaded = await streamClient.DownloadDocumentAsync(new DownloadDocumentInput { DocumentId = "doc-bytes" });
    Check(readBefore == 0 && one == 1 && readAfter == 1 && file.Content is not MemoryStream && blocked is PandaDocBusyException, "a stream download does not copy the file and holds the socket until dispose");
    Check(downloaded.Content != null && downloaded.Content.Length == StreamRouter.Size, "the byte download still returns bytes");
}

var services = new ServiceCollection();
services.AddPandaDocClient("di-sandbox-key", PandaDocEnvironment.Sandbox);
using var provider = services.BuildServiceProvider();
var resolved = provider.GetRequiredService<IPandaDocClient>();
Check(resolved is PandaDocClient diClient && diClient.Options.Environment == PandaDocEnvironment.Sandbox, "the host registers one client");

await EnterpriseGaps.Run(Check);
await ReportingGaps.Run(Check);
await WorkspaceCredentials.Run(Check);
await PowerUserFlows.Run(Check);
await ResilienceHardening.Run(Check);
await AuthorizationHardening.Run(Check);
await SurfaceHardening.Run(Check);

if (failures > 0)
{
    Console.WriteLine(failures + " failed");
    return 1;
}

Console.WriteLine("all checks passed");
return 0;

static PandaDocClientOptions? HandlerOptions(HttpClient http)
{
    var handler = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(http) as PandaDocResilienceHandler;
    return handler == null
        ? null
        : typeof(PandaDocResilienceHandler).GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(handler) as PandaDocClientOptions;
}

static string ClassOf(HttpMethod method, string path)
{
    var request = new HttpRequestMessage(method, "https://api.pandadoc.com" + path);
    return PandaDocRetryClassifier.Classify(request, PandaDocClientOptions.CreateDefault());
}

static async Task<WaitOutcome> WaitFor(List<string> paths, PandaDocEnvironment environment, TimeSpan deadline, DocumentStatusEnum target, string[] statuses, string authorization)
{
    var script = new StatusScript(statuses, paths);
    var options = PandaDocClientOptions.CreateDefault();
    options.Environment = environment;
    options.RequestsPerMinuteOverride = 100000;
    options.RateLimitRetries = 0;
    options.CircuitFailureThreshold = 0;
    var handler = new PandaDocResilienceHandler(options, script);
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
    using var client = new PandaDocClient(http, options);
    try
    {
        var response = await client.WaitUntilDocumentAsync("doc-wait", target, deadline);
        return new WaitOutcome(script.Calls, response.Status, null);
    }
    catch (Exception ex)
    {
        return new WaitOutcome(script.Calls, null, ex);
    }
}

static async Task<Outcome> Send(PandaDocClientOptions options, HttpMethod method, string url, int[] statuses, HttpContent? content = null)
{
    var script = new ScriptedHandler(statuses);
    var handler = new PandaDocResilienceHandler(options, script);
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    var request = new HttpRequestMessage(method, url) { Content = content };
    try
    {
        using var response = await http.SendAsync(request);
        var body = response.Content == null ? "" : await response.Content.ReadAsStringAsync();
        return new Outcome(script.Calls, (int)response.StatusCode, null, body);
    }
    catch (Exception ex)
    {
        return new Outcome(script.Calls, 0, ex, "");
    }
}

sealed class HoldingHandler : HttpMessageHandler
{
    private readonly TaskCompletionSource _held;
    private readonly TaskCompletionSource _release;
    public int Calls { get; private set; }

    public HoldingHandler(TaskCompletionSource held, TaskCompletionSource release)
    {
        _held = held;
        _release = release;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        _held.TrySetResult();
        await _release.Task.WaitAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
    }
}

sealed class HeaderProbe : HttpMessageHandler
{
    public bool SawApiKey { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.TryGetValues("Authorization", out var values))
        {
            foreach (var value in values)
            {
                if (value.StartsWith("API-Key ", StringComparison.Ordinal))
                {
                    SawApiKey = true;
                    break;
                }
            }
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        });
    }
}

sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly int[] _statuses;
    public int Calls { get; private set; }

    public ScriptedHandler(int[] statuses)
    {
        _statuses = statuses;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var status = _statuses[Math.Min(Calls, _statuses.Length - 1)];
        Calls++;
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        return Task.FromResult(response);
    }
}

readonly record struct Outcome(int Calls, int Status, Exception? Error, string Body);

readonly record struct WaitOutcome(int Calls, string? Status, Exception? Error);

sealed class StatusScript : HttpMessageHandler
{
    private readonly string[] _statuses;
    private readonly List<string> _paths;
    private int _index;
    public int Calls { get; private set; }

    public StatusScript(string[] statuses, List<string> paths)
    {
        _statuses = statuses;
        _paths = paths;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        lock (_paths)
        {
            _paths.Add(path);
        }

        Calls++;
        var status = _statuses[Math.Min(_index, _statuses.Length - 1)];
        _index++;
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"doc-wait\",\"status\":\"" + status + "\"}", Encoding.UTF8, "application/json")
        };
        return Task.FromResult(response);
    }
}

sealed class CreateRouter : HttpMessageHandler
{
    public int Calls { get; private set; }
    public int Posts { get; private set; }
    public int Lists { get; private set; }
    public string ListJson { get; set; } = "{\"results\":[]}";
    public TaskCompletionSource? BlockPost { get; set; }

    public bool FailPost { get; set; }

    public string LastPost { get; private set; } = "";
    public List<string> Queries { get; } = new List<string>();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (request.Method == HttpMethod.Get && string.Equals(path, "/public/v1/documents", StringComparison.Ordinal))
        {
            Lists++;
            Queries.Add(request.RequestUri?.Query ?? "");
            return Json(HttpStatusCode.OK, ListJson);
        }

        if (request.Method == HttpMethod.Post && string.Equals(path, "/public/v1/documents", StringComparison.Ordinal))
        {
            Posts++;
            if (request.Content != null)
            {
                LastPost = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            if (FailPost)
            {
                throw new HttpRequestException("transport");
            }

            if (BlockPost != null)
            {
                await BlockPost.Task.WaitAsync(cancellationToken);
            }

            return Json(HttpStatusCode.Created, "{\"id\":\"doc-1\",\"name\":\"Once\",\"status\":\"document.draft\"}");
        }

        return Json(HttpStatusCode.OK, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}

sealed class StreamRouter : HttpMessageHandler
{
    public const int Size = 80_000;
    public CountingStream? LastStream { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.Contains("/doc-pending/download", StringComparison.Ordinal))
        {
            var pending = new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("not-ready", Encoding.UTF8, "application/json")
            };
            return Task.FromResult(pending);
        }

        if (path.Contains("/download", StringComparison.Ordinal))
        {
            var stream = new CountingStream(Size);
            LastStream = stream;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            response.Content.Headers.ContentLength = Size;
            return Task.FromResult(response);
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        });
    }
}

sealed class CountingStream : Stream
{
    private readonly byte[] _data;
    private int _position;
    public int ReadBytes { get; private set; }

    public CountingStream(int size)
    {
        _data = new byte[size];
        for (var index = 0; index < _data.Length; index++)
        {
            _data[index] = (byte)(index % 251);
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _data.Length;
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _data.Length - _position);
        if (count <= 0)
        {
            return 0;
        }

        _data.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        ReadBytes += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(Read(buffer.Span));
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
