using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Retries one HTTP call according to its retry class.
    /// HttpClient.Timeout must be InfiniteTimeSpan. This handler applies the attempt and overall timeouts.
    /// </summary>
    public sealed class PandaDocResilienceHandler : DelegatingHandler
    {

        private readonly PandaDocClientOptions _options;

        private readonly int _queueLimit;

        private readonly PandaDocRateGate? _processLimits;

        internal PandaDocApiKey? ApiKey { get; set; }

        public PandaDocResilienceHandler(PandaDocClientOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            options.Validate();
            _queueLimit = options.MaxQueuedRequests;
            _processLimits = null;
            PandaDocRateGate.UseIdleEviction(options.SharedStateIdleEviction);
        }

        public PandaDocResilienceHandler(PandaDocClientOptions options, HttpMessageHandler innerHandler)
            : this(options, innerHandler, false)
        {
        }

        internal PandaDocResilienceHandler(PandaDocClientOptions options, HttpMessageHandler innerHandler, bool processWideLimits)
            : base(innerHandler)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            options.Validate();
            _queueLimit = options.MaxQueuedRequests;
            PandaDocRateGate.UseIdleEviction(options.SharedStateIdleEviction);
            if (processWideLimits)
            {
                _processLimits = new PandaDocRateGate();
                _processLimits.UseLimits(options.MaxInFlight, options.MaxQueuedRequests);
            }
            else
            {
                _processLimits = null;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            PrepareAuthorization(request);
            var started = Environment.TickCount64;
            var operation = PandaDocCall.Operation;
            var correlation = PandaDocCorrelation.Current;
            var background = PandaDocLane.IsBackground;
            var activity = PandaDocTelemetry.StartCall(request, operation);
            var attempts = 0;
            long upstreamMs = 0;
            HttpResponseMessage? completed = null;
            Exception? failure = null;
            var bucketName = "";
            var retryClass = "";

            // True once a send was handed to the network and not refused with HTTP 429: PandaDoc may have acted on it.
            var uncertainSent = false;
            try
            {
            EnforceBodyLimit(request);
            PandaDocPagingGuard.Check(request.RequestUri);
            var rules = CopyRules();
            retryClass = PandaDocRetryClassifier.Classify(request, rules);
            var policy = Snapshot(_options.PolicyFor(retryClass));
            var path = request.RequestUri?.AbsolutePath ?? "";
            var method = request.Method.Method;
            var environment = _options.Environment;
            var rateRetries = _options.RateLimitRetries;
            var configuredDelay = _options.RateLimitDelay;
            var rateMaxDelay = ClampDelay(_options.RateLimitMaxDelay);
            var rateJitter = _options.RateLimitJitterFactor;
            var overrideRate = _options.RequestsPerMinuteOverride;
            var circuitThreshold = _options.CircuitFailureThreshold;
            var circuitBreak = _options.CircuitBreakDuration;
            var probeLease = _options.CircuitProbeLease;
            var busyRetryAfter = _options.BusyRetryAfter;
            var hangEvidenceAfter = _options.CircuitHangEvidenceAfter;

            // Uploads and downloads legitimately take minutes; a caller that gives up on one says nothing about PandaDoc. Their attempt timers still record a real hang.
            // The body is wrapped to time the hang only when the evidence could count: the circuit is on, and the attempt timer would not fire first.
            var callerCancelCanBeHang = !IsLongTransferClass(retryClass) && circuitThreshold > 0 && circuitBreak > TimeSpan.Zero && (policy.AttemptTimeout == System.Threading.Timeout.InfiniteTimeSpan || hangEvidenceAfter < policy.AttemptTimeout);
            var queueWait = _options.MaxQueueWait < TimeSpan.Zero ? TimeSpan.Zero : _options.MaxQueueWait;
            var mediaType = request.Content?.Headers.ContentType?.MediaType;

            // The body is read before admission: the quota bucket of a production document create depends on it.
            PreparedBody body;
            using (var bodyLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                Arm(bodyLimit, policy.AttemptTimeout);
                try
                {
                    var buffer = rateRetries > 0 || policy.MaxAttempts > 1 || PandaDocRateBudget.NeedsBody(method, path, mediaType, environment);
                    body = await PrepareBodyAsync(request, buffer, bodyLimit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw Timeout(policy, retryClass, 1, false, false, ex, policy.AttemptTimeout);
                }
            }

            var budget = PandaDocRateBudget.Select(method, path, mediaType, body.Bytes, environment);
            if (overrideRate != null)
            {
                budget = new PandaDocRateBudget(budget.Bucket, overrideRate.Value);
            }

            bucketName = budget.Bucket;
            var rateDelay = ClampDelay(PandaDocRateBudget.Delay(budget, configuredDelay));
            var overallLimit = OverallLimit(policy, _options.RateLimitReserve, rateRetries, rateDelay, rateMaxDelay);

            using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (overallLimit != System.Threading.Timeout.InfiniteTimeSpan)
            {
                var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - started));
                var remaining = overallLimit - elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw Timeout(policy, retryClass, 1, true, false, null, overallLimit);
                }

                Arm(overall, remaining);
            }

            var gate = PandaDocRateGate.Shared(request);
            var pipeline = _processLimits ?? gate;
            gate.UseLimits(_options.MaxInFlight, _queueLimit);
            gate.UseQuotaShares(_options.QuotaShares);

            // Fail fast while the circuit is open. The half-open probe is claimed right before the network send, so queue and 429 waits do not hold it.
            if (gate.IsPaused(circuitThreshold, circuitBreak, out var pausedFor))
            {
                throw new PandaDocUnavailableException(pausedFor);
            }

            var recorded = false;
            var acquired = false;
            var admitted = false;
            long probeTicket = 0;

            // Outage evidence from the last upstream attempt only: null until something was sent; never set by a local wait or a 429.
            bool? lastOutage = null;

            // True while an attempt is on the network with no answer yet. A caller that cancels then leaves no outage evidence,
            // unless PandaDoc had held the whole request for CircuitHangEvidenceAfter without answering (attemptClock says since when).
            var inFlight = false;
            BodySentClock? attemptClock = null;
            try
            {
            pipeline.AcquirePipeline(busyRetryAfter);
            acquired = true;
            var window = TimeSpan.FromSeconds(PandaDocPublishedLimits.WindowSeconds);
            var sendCount = 0;
            var transientAttempt = 1;
            var rateLimitRetriesUsed = 0;
            while (true)
            {
                    // After an earlier attempt was sent, every later local failure still reports Sent: PandaDoc may have acted on that attempt.
                    ThrowIfOverallElapsed(overall, cancellationToken, policy, retryClass, sendCount + 1, overallLimit, uncertainSent);
                    var budgetLeft = overallLimit == System.Threading.Timeout.InfiniteTimeSpan ? (TimeSpan?)null : Remaining(started, overallLimit);
                    if (budgetLeft != null && budgetLeft.Value <= TimeSpan.Zero)
                    {
                        throw Timeout(policy, retryClass, sendCount + 1, true, uncertainSent, null, overallLimit);
                    }

                    var laneHeld = false;
                    var tookSocket = false;
                    SemaphoreSlim? socketSlot = null;
                    var holdSocket = true;
                    var socketReleased = 0;
                    void ReleaseSocketOnce()
                    {
                        if (tookSocket && Interlocked.Exchange(ref socketReleased, 1) == 0)
                        {
                            // Release the exact semaphore the slot came from: UseLimits may have replaced the gate's since.
                            pipeline.ReleaseSocket(socketSlot!, laneHeld);
                            tookSocket = false;
                        }
                    }

                    try
                    {
                    if (background && _options.InteractiveReserve > 0)
                    {
                        socketSlot = await pipeline.AcquireSocketSlotAsync(queueWait, overall.Token, true, _options.InteractiveReserve, busyRetryAfter).ConfigureAwait(false);
                        laneHeld = true;
                        tookSocket = true;
                    }

                    try
                    {
                        var paced = gate.Pace(budget.RequestsPerMinute);
                        await gate.EnterAsync(budget.Bucket, budget.RequestsPerMinute, window, budgetLeft, QueueLimit(queueWait, paced), overall.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw Timeout(policy, retryClass, sendCount + 1, true, uncertainSent, ex, overallLimit);
                    }

                    sendCount++;
                    if (!laneHeld)
                    {
                        try
                        {
                            socketSlot = await pipeline.AcquireSocketSlotAsync(queueWait, overall.Token, false, 0, busyRetryAfter).ConfigureAwait(false);
                            tookSocket = true;
                        }
                        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            throw Timeout(policy, retryClass, sendCount, true, uncertainSent, ex, overallLimit);
                        }
                    }

                    try
                    {
                    if (!admitted)
                    {
                        if (!gate.TryAdmitProbe(circuitThreshold, circuitBreak, probeLease, out probeTicket, out var refusedFor))
                        {
                            throw new PandaDocUnavailableException(refusedFor);
                        }

                        admitted = true;
                    }

                    var outbound = CreateAttempt(request, body, sendCount);
                    var ownsOutbound = !ReferenceEquals(outbound, request);
                    var clock = new BodySentClock();
                    attemptClock = clock;
                    var sentContent = outbound.Content;
                    using var attemptSource = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                    Arm(attemptSource, policy.AttemptTimeout);
                    HttpResponseMessage response;
                    var uncertainBefore = uncertainSent;
                    try
                    {
                        attempts++;
                        uncertainSent = true;
                        lastOutage = true;
                        var sendStarted = Environment.TickCount64;
                        if (callerCancelCanBeHang)
                        {
                            TrackBodySent(outbound, clock);
                        }
                        inFlight = true;
                        response = await base.SendAsync(outbound, attemptSource.Token).ConfigureAwait(false);
                        inFlight = false;
                        upstreamMs += Math.Max(0, Environment.TickCount64 - sendStarted);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !attemptSource.IsCancellationRequested && ex.InnerException is TimeoutException)
                    {
                        // Neither the caller nor this handler's timers fired: the transport's ConnectTimeout did. The request never left,
                        // so it is a connection failure, not a sent timeout. Retry it like one.
                        inFlight = false;
                        uncertainSent = uncertainBefore;
                        if (!policy.RetryOnTransportError || !body.CanResend || transientAttempt >= policy.MaxAttempts)
                        {
                            throw new PandaDocTimeoutException(
                                "PandaDoc " + retryClass + " call could not connect within the transport's connect timeout on attempt " + sendCount + " of " + policy.MaxAttempts
                                + (uncertainSent ? ". An earlier attempt was sent, and PandaDoc may have acted on it." : ". The request was not sent."),
                                uncertainSent,
                                ex);
                        }

                        transientAttempt++;
                        var connectDelay = PandaDocRetryClassifier.NextDelay(transientAttempt - 1, policy, null, Random.Shared.NextDouble()) ?? TimeSpan.Zero;
                        Notify(retryClass, transientAttempt, policy.MaxAttempts, connectDelay, null, method, path);
                        holdSocket = false;
                        ReleaseSocketOnce();
                        await DelayAsync(connectDelay, overall, cancellationToken, policy, retryClass, transientAttempt, overallLimit, uncertainSent).ConfigureAwait(false);
                        continue;
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        inFlight = false;
                        if (overall.IsCancellationRequested || !policy.RetryOnTimeout || transientAttempt >= policy.MaxAttempts || !body.CanResend)
                        {
                            throw Timeout(policy, retryClass, sendCount, overall.IsCancellationRequested, true, ex, overall.IsCancellationRequested ? overallLimit : policy.AttemptTimeout);
                        }

                        transientAttempt++;
                        var timeoutDelay = PandaDocRetryClassifier.NextDelay(transientAttempt - 1, policy, null, Random.Shared.NextDouble()) ?? TimeSpan.Zero;
                        Notify(retryClass, transientAttempt, policy.MaxAttempts, timeoutDelay, null, method, path);
                        holdSocket = false;
                        ReleaseSocketOnce();
                        await DelayAsync(timeoutDelay, overall, cancellationToken, policy, retryClass, transientAttempt, overallLimit, uncertainSent).ConfigureAwait(false);
                        continue;
                    }
                    catch (HttpRequestException) when (policy.RetryOnTransportError && body.CanResend && transientAttempt < policy.MaxAttempts)
                    {
                        inFlight = false;
                        transientAttempt++;
                        var transportDelay = PandaDocRetryClassifier.NextDelay(transientAttempt - 1, policy, null, Random.Shared.NextDouble()) ?? TimeSpan.Zero;
                        Notify(retryClass, transientAttempt, policy.MaxAttempts, transportDelay, null, method, path);
                        holdSocket = false;
                        ReleaseSocketOnce();
                        await DelayAsync(transportDelay, overall, cancellationToken, policy, retryClass, transientAttempt, overallLimit, uncertainSent).ConfigureAwait(false);
                        continue;
                    }
                    finally
                    {
                        // Hand the caller's (or the clone's) own content back, so disposal and RequestMessage are unchanged by the tracking wrapper.
                        if (!ReferenceEquals(outbound.Content, sentContent))
                        {
                            outbound.Content = sentContent;
                        }

                        if (ownsOutbound)
                        {
                            outbound.Dispose();
                        }
                    }

                    var status = (int)response.StatusCode;
                    lastOutage = IsOutage(status);
                    if (status == TooManyRequests)
                    {
                        // PandaDoc refused this attempt, so it did not act on it.
                        uncertainSent = uncertainBefore;
                        var retryAfter = PandaDocRetryClassifier.RetryAfter(response);
                        var pause = retryAfter ?? rateDelay;
                        gate.PauseBucket(budget.Bucket, pause > rateMaxDelay ? rateMaxDelay : pause);
                        if (retryAfter != null && retryAfter.Value > rateMaxDelay)
                        {
                            // Waiting less than PandaDoc asked would only earn another 429. The caller gets the 429 and its Retry-After.
                            return await HandBack(response, status).ConfigureAwait(false);
                        }
                    }

                    if (status == TooManyRequests && body.CanResend && rateLimitRetriesUsed < rateRetries)
                    {
                        rateLimitRetriesUsed++;
                        var wait = rateDelay;
                        var retryAfter = PandaDocRetryClassifier.RetryAfter(response);
                        if (retryAfter != null && retryAfter.Value > wait)
                        {
                            wait = retryAfter.Value;
                        }

                        if (wait > rateMaxDelay)
                        {
                            wait = rateMaxDelay;
                        }
                        else if (wait > TimeSpan.Zero)
                        {
                            var room = (rateMaxDelay - wait).TotalMilliseconds;
                            var spread = Math.Min(room, wait.TotalMilliseconds * rateJitter * Random.Shared.NextDouble());
                            if (spread >= 1)
                            {
                                wait += TimeSpan.FromMilliseconds(spread);
                            }
                        }

                        wait = ClampDelay(wait);
                        Notify(retryClass, rateLimitRetriesUsed, rateRetries, wait, status, method, path);
                        holdSocket = false;
                        ReleaseSocketOnce();
                        await DiscardWithin(response, overall, cancellationToken, policy, retryClass, sendCount, overallLimit, uncertainSent).ConfigureAwait(false);
                        await DelayAsync(wait, overall, cancellationToken, policy, retryClass, sendCount, overallLimit, uncertainSent).ConfigureAwait(false);
                        continue;
                    }

                    if (body.CanResend && transientAttempt < policy.MaxAttempts && policy.RetryStatusCodes.Contains(status))
                    {
                        transientAttempt++;
                        var retryAfter = status == TooManyRequests ? PandaDocRetryClassifier.RetryAfter(response) : null;
                        var delay = PandaDocRetryClassifier.NextDelay(transientAttempt - 1, policy, retryAfter, Random.Shared.NextDouble());
                        if (delay == null)
                        {
                            return await HandBack(response, status).ConfigureAwait(false);
                        }

                        Notify(retryClass, transientAttempt, policy.MaxAttempts, delay.Value, status, method, path);
                        holdSocket = false;
                        ReleaseSocketOnce();
                        await DiscardWithin(response, overall, cancellationToken, policy, retryClass, sendCount, overallLimit, uncertainSent).ConfigureAwait(false);
                        await DelayAsync(delay.Value, overall, cancellationToken, policy, retryClass, sendCount, overallLimit, uncertainSent).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        return await HandBack(response, status).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (IsBodyFailure(ex) && policy.RetryOnTransportError && body.CanResend && transientAttempt < policy.MaxAttempts)
                    {
                        // The headers arrived and the body broke off: a transport failure after the send. Retry it like one.
                        transientAttempt++;
                        var bodyDelay = PandaDocRetryClassifier.NextDelay(transientAttempt - 1, policy, null, Random.Shared.NextDouble()) ?? TimeSpan.Zero;
                        Notify(retryClass, transientAttempt, policy.MaxAttempts, bodyDelay, null, method, path);
                        holdSocket = false;
                        ReleaseSocketOnce();
                        await DelayAsync(bodyDelay, overall, cancellationToken, policy, retryClass, transientAttempt, overallLimit, uncertainSent).ConfigureAwait(false);
                        continue;
                    }

                    async Task<HttpResponseMessage> HandBack(HttpResponseMessage message, int code)
                    {
                        if (StreamsFile(request))
                        {
                            // 200 and 206 are the file. 202 means the file is not ready and must not be saved as one.
                            if (code == 200 || code == 206)
                            {
                                try
                                {
                                    message.Content = new SocketReleaseContent(message.Content, ReleaseSocketOnce);
                                    holdSocket = false;
                                    Record(false);
                                    completed = message;
                                    return message;
                                }
                                catch
                                {
                                    try
                                    {
                                        message.Dispose();
                                    }
                                    catch (Exception)
                                    {
                                    }

                                    throw;
                                }
                            }

                            Record(IsOutage(code));
                            var errorBody = "";
                            var errorHeaders = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
                            try
                            {
                                try
                                {
                                    errorBody = await ReadAtMostAsync(message.Content, _options.MaxErrorBodyBytes, attemptSource.Token).ConfigureAwait(false);
                                    errorHeaders = CopyResponseHeaders(message);
                                }
                                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                                {
                                    var overallFired = overall.IsCancellationRequested;
                                    throw Timeout(policy, retryClass, sendCount, overallFired, true, ex, overallFired ? overallLimit : policy.AttemptTimeout);
                                }
                                catch (Exception ex) when (ex is IOException or HttpRequestException)
                                {
                                    // The status is known and recorded; only the error text was lost.
                                    errorBody = "";
                                }
                            }
                            finally
                            {
                                try
                                {
                                    message.Dispose();
                                }
                                catch (Exception)
                                {
                                }
                            }

                            var failure = new PandaDocApiException("The HTTP status code of the response was not expected (" + code + ").", code, errorBody, errorHeaders, null);
                            PandaDocOutcome.NoteMethod(failure, request.Method.Method);
                            throw failure;
                        }

                        var ready = await Complete(message, code, attemptSource, sendCount).ConfigureAwait(false);
                        completed = ready;
                        return ready;
                    }
                    }
                    finally
                    {
                        if (holdSocket)
                        {
                            ReleaseSocketOnce();
                        }
                    }
                    }
                    finally
                    {
                        if (holdSocket)
                        {
                            ReleaseSocketOnce();
                        }
                    }
            }
            }
            catch (Exception ex)
            {
                // Only what PandaDoc did on the last attempt counts. A local wait that ran out after a 429 is not an outage.
                // When that attempt was an outage, any failure that follows (a timeout, or Busy on the retry) still records it, so a half-open probe reopens the circuit.
                // A caller that cancelled an attempt still on the network says nothing about PandaDoc: record nothing, and the finally below hands back a probe.
                // An attempt PandaDoc had held unanswered for CircuitHangEvidenceAfter is outage evidence even so, or callers with short deadlines never open the circuit.
                // The clock starts once the whole request was handed over: pool waits and a slow body upload are the caller's link, not PandaDoc hanging.
                var callerLeftMidSend = inFlight && cancellationToken.IsCancellationRequested;
                var hungBeforeCallerLeft = callerLeftMidSend && callerCancelCanBeHang && attemptClock != null && attemptClock.HeldAtLeast(hangEvidenceAfter);
                if (hungBeforeCallerLeft)
                {
                    Record(true);
                }
                else if (!recorded && lastOutage != null && !callerLeftMidSend && (lastOutage.Value || ex is PandaDocTimeoutException or TimeoutException or HttpRequestException))
                {
                    Record(lastOutage.Value);
                }

                if (uncertainSent && ex is PandaDocBusyException or PandaDocUnavailableException)
                {
                    // A refusal on the retry does not undo the attempt that already reached PandaDoc.
                    throw new PandaDocTimeoutException(
                        "PandaDoc " + retryClass + " call could not be retried after an attempt was sent, and PandaDoc may have acted on it: " + ex.Message,
                        true,
                        ex);
                }

                throw;
            }
            finally
            {
                if (acquired)
                {
                    pipeline.ReleasePipeline();
                }

                if (!recorded && probeTicket != 0)
                {
                    gate.AbandonProbe(probeTicket);
                }
            }

            async Task<HttpResponseMessage> Complete(HttpResponseMessage response, int status, CancellationTokenSource attemptSource, int sendCount)
            {
                try
                {
                    var ready = await ReturnReady(response, attemptSource, overall, cancellationToken, policy, retryClass, sendCount, overallLimit).ConfigureAwait(false);
                    Record(IsOutage(status));
                    return ready;
                }
                catch (PandaDocTimeoutException)
                {
                    // ReturnReady turns a stalled body (attempt or overall timer) into this. A 2xx or 4xx whose body never came is still a hang:
                    // record it as an outage here, so the outer catch (which skips once recorded) cannot count it as a success.
                    Record(true);
                    throw;
                }
                catch (PandaDocRejectedException ex)
                {
                    // PandaDoc answered; the answer was too large to keep. The request was sent and may have acted.
                    // A 5xx answer (often a large proxy error page) is still outage evidence; anything else is not.
                    Record(IsOutage(status));
                    PandaDocOutcome.MarkAnswered(ex, status);
                    PandaDocOutcome.NoteMethod(ex, request.Method.Method);
                    throw;
                }
                catch (HttpRequestException ex) when (IsBodyFailure(ex))
                {
                    // Not recorded here: the loop may retry. The outer catch records the last attempt as an outage if it ends the call.
                    lastOutage = true;
                    throw;
                }
            }

            void Record(bool outage)
            {
                if (recorded)
                {
                    return;
                }

                recorded = true;
                if (outage)
                {
                    gate.RecordFailure(circuitThreshold, circuitBreak);
                }
                else
                {
                    gate.RecordSuccess(circuitThreshold, circuitBreak);
                }
            }
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex is not PandaDocCanceledException)
            {
                var canceled = new PandaDocCanceledException(
                    uncertainSent
                        ? "The PandaDoc call was cancelled after the request was sent. PandaDoc may have acted on it."
                        : "The PandaDoc call was cancelled before PandaDoc could act on it.",
                    uncertainSent,
                    ex,
                    cancellationToken);
                PandaDocOutcome.NoteMethod(canceled, request.Method.Method);
                failure = canceled;
                throw canceled;
            }
            catch (Exception ex)
            {
                if (ex is PandaDocTimeoutException or HttpRequestException or OperationCanceledException)
                {
                    // Record the method so a sent GET that timed out or broke off can still be judged idempotent and retryable.
                    PandaDocOutcome.NoteMethod(ex, request.Method.Method);
                }

                failure = ex;
                throw;
            }
            finally
            {
                PublishCall(request, started, upstreamMs, operation, attempts, bucketName, completed, failure, correlation);
                bool? sentForSpan = failure switch
                {
                    null => completed == null ? null : true,
                    PandaDocCanceledException canceled => canceled.Sent,
                    _ => PandaDocOutcome.Describe(failure).Sent
                };
                PandaDocTelemetry.StopCall(activity, retryClass, attempts, bucketName, completed, failure, sentForSpan);
            }
        }

        // HTTP 429 Too Many Requests.
        private const int TooManyRequests = 429;

        /// <summary>
        /// The call's overall budget. The configured <see cref="PandaDocRetryPolicy.OverallTimeout"/> is the ceiling unless
        /// <see cref="PandaDocClientOptions.RateLimitReserve"/> adds room for 429 waits.
        /// </summary>
        private static TimeSpan OverallLimit(PandaDocRetryPolicy policy, TimeSpan? reserve, int rateRetries, TimeSpan rateDelay, TimeSpan rateMaxDelay)
        {
            var limit = policy.OverallTimeout;
            if (limit == System.Threading.Timeout.InfiniteTimeSpan)
            {
                return limit;
            }

            var extra = reserve ?? Multiply(rateDelay > rateMaxDelay ? rateMaxDelay : rateDelay, rateRetries);
            return extra > TimeSpan.Zero ? Add(limit, extra) : limit;
        }

        private static TimeSpan Remaining(long started, TimeSpan overallLimit)
        {
            var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - started));
            var remaining = overallLimit - elapsed;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        private static bool IsOutage(int status)
        {
            return PandaDocOutcome.IsServerStatus(status);
        }

        private static async Task DiscardAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            try
            {
                if (response.Content != null)
                {
                    await response.Content.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                // The body is being thrown away before a retry. A broken one only means the connection is not reused.
            }
            finally
            {
                response.Dispose();
            }
        }

        private void Notify(string retryClass, int attempt, int maxAttempts, TimeSpan delay, int? statusCode, string method, string path)
        {
            var callback = _options.OnRetry;
            if (callback == null)
            {
                return;
            }

            try
            {
                callback(new PandaDocRetryNotice
                {
                    RetryClass = retryClass,
                    Attempt = attempt,
                    MaxAttempts = maxAttempts,
                    Delay = delay,
                    StatusCode = statusCode,
                    Method = method,
                    Path = path
                });
            }
            catch (Exception)
            {
                // A logging callback must not turn a retry into a failed call.
            }
        }

        private PandaDocRetryRule[] CopyRules()
        {
            try
            {
                return _options.Rules.ToArray();
            }
            catch (InvalidOperationException)
            {
                try
                {
                    return _options.Rules.ToArray();
                }
                catch (InvalidOperationException)
                {
                    return Array.Empty<PandaDocRetryRule>();
                }
            }
        }

        private static void EnforceBodyLimit(HttpRequestMessage request)
        {
            var length = request.Content?.Headers.ContentLength;
            if (length == null)
            {
                return;
            }

            var media = request.Content?.Headers.ContentType?.MediaType ?? "";
            if (media.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
            {
                if (length.Value > PandaDocPublishedLimits.PdfUploadBytes)
                {
                    throw new PandaDocRejectedException("PandaDoc rejects uploads larger than " + (PandaDocPublishedLimits.PdfUploadBytes / (1024 * 1024)) + " MB with HTTP 413.");
                }

                return;
            }

            if (length.Value > PandaDocPublishedLimits.RequestBodyBytes)
            {
                throw new PandaDocRejectedException("PandaDoc rejects request bodies larger than " + (PandaDocPublishedLimits.RequestBodyBytes / (1024 * 1024)) + " MB.");
            }
        }

        private static async Task DelayAsync(TimeSpan delay, CancellationTokenSource overall, CancellationToken caller, PandaDocRetryPolicy policy, string retryClass, int attempt, TimeSpan overallLimit, bool sent)
        {
            try
            {
                delay = ClampDelay(delay);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, overall.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
            {
                throw Timeout(policy, retryClass, attempt, true, sent, ex, overallLimit);
            }
        }

        private static void ThrowIfOverallElapsed(CancellationTokenSource overall, CancellationToken caller, PandaDocRetryPolicy policy, string retryClass, int attempt, TimeSpan overallLimit, bool sent)
        {
            if (!overall.IsCancellationRequested || caller.IsCancellationRequested)
            {
                return;
            }

            throw Timeout(policy, retryClass, attempt, true, sent, null, overallLimit);
        }

        private static PandaDocTimeoutException Timeout(PandaDocRetryPolicy policy, string retryClass, int attempt, bool overall, bool sent, Exception? inner, TimeSpan budget)
        {
            var limit = budget > TimeSpan.Zero ? budget : overall ? policy.OverallTimeout : policy.AttemptTimeout;
            var which = overall ? "overall" : "attempt";
            return new PandaDocTimeoutException(
                "PandaDoc " + retryClass + " call exceeded its " + which + " timeout of " + limit + " on attempt " + attempt + " of " + policy.MaxAttempts + ".",
                sent,
                inner);
        }

        /// <summary>Drains a response that will be retried. <paramref name="sent"/> is whether an earlier or this attempt may have acted: false after a 429 on a first write, which PandaDoc refused.</summary>
        private async Task DiscardWithin(HttpResponseMessage response, CancellationTokenSource overall, CancellationToken caller, PandaDocRetryPolicy policy, string retryClass, int attempt, TimeSpan overallLimit, bool sent)
        {
            try
            {
                await DiscardAsync(response, overall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
            {
                throw Timeout(policy, retryClass, attempt, true, sent, ex, overallLimit);
            }
        }

        private async Task<HttpResponseMessage> ReturnReady(HttpResponseMessage response, CancellationTokenSource attemptSource, CancellationTokenSource overall, CancellationToken caller, PandaDocRetryPolicy policy, string retryClass, int attempt, TimeSpan overallLimit)
        {
            try
            {
                await BufferForReplayAsync(response, attemptSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
            {
                response.Dispose();
                var overallFired = overall.IsCancellationRequested;
                throw Timeout(policy, retryClass, attempt, overallFired, true, ex, overallFired ? overallLimit : policy.AttemptTimeout);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException)
            {
                // The request was sent and answered, and the body broke off or did not match its Content-Length.
                // PandaDoc may have acted on it, so this is a transport failure after the send, never a certain one.
                response.Dispose();
                throw BodyFailure(ex);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            return response;
        }

        private static void Arm(CancellationTokenSource source, TimeSpan timeout)
        {
            if (timeout == System.Threading.Timeout.InfiniteTimeSpan || timeout <= TimeSpan.Zero)
            {
                return;
            }

            var max = TimeSpan.FromMilliseconds(int.MaxValue - 1);
            if (timeout > max)
            {
                timeout = max;
            }

            source.CancelAfter(timeout);
        }

        private static PandaDocRetryPolicy Snapshot(PandaDocRetryPolicy policy)
        {
            return new PandaDocRetryPolicy
            {
                MaxAttempts = policy.MaxAttempts,
                BaseDelay = policy.BaseDelay,
                MaxDelay = policy.MaxDelay,
                JitterFactor = policy.JitterFactor,
                AttemptTimeout = policy.AttemptTimeout,
                OverallTimeout = policy.OverallTimeout,
                MaxRetryAfter = policy.MaxRetryAfter,
                RetryOnTimeout = policy.RetryOnTimeout,
                RetryOnTransportError = policy.RetryOnTransportError,
                RetryStatusCodes = policy.RetryStatusCodes == null
                    ? new HashSet<int>()
                    : new HashSet<int>(policy.RetryStatusCodes)
            };
        }

        private static TimeSpan Add(TimeSpan left, TimeSpan right)
        {
            try
            {
                return left + right;
            }
            catch (OverflowException)
            {
                return TimeSpan.MaxValue;
            }
        }

        private static TimeSpan Multiply(TimeSpan value, int count)
        {
            if (count <= 0 || value <= TimeSpan.Zero || value == System.Threading.Timeout.InfiniteTimeSpan)
            {
                return TimeSpan.Zero;
            }

            try
            {
                return TimeSpan.FromTicks(checked(value.Ticks * count));
            }
            catch (OverflowException)
            {
                return TimeSpan.MaxValue;
            }
        }

        private static TimeSpan ClampDelay(TimeSpan delay)
        {
            var max = TimeSpan.FromMilliseconds(int.MaxValue - 1);
            if (delay == System.Threading.Timeout.InfiniteTimeSpan || delay > max)
            {
                return max;
            }

            if (delay < TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return delay;
        }

        /// <summary>
        /// Copies the request body once into an array of exactly its Content-Length, so it can be sent again after a 429 or a retryable failure,
        /// or read to pick the quota bucket. When <paramref name="buffer"/> is false no attempt can be repeated and the body is left to stream.
        /// A body with no length, or longer than <see cref="PandaDocClientOptions.MaxRetryBufferBytes"/>, is sent once.
        /// </summary>
        private async Task<PreparedBody> PrepareBodyAsync(HttpRequestMessage request, bool buffer, CancellationToken cancellationToken)
        {
            if (request.Content == null)
            {
                return PreparedBody.Empty;
            }

            var length = request.Content.Headers.ContentLength;
            if (!buffer || length == null || length.Value > _options.MaxRetryBufferBytes)
            {
                return new PreparedBody(false, null, null);
            }

            var headers = CopyContentHeaders(request.Content.Headers);
            var bytes = await ReadExactAsync(request.Content, (int)length.Value, cancellationToken).ConfigureAwait(false);
            return new PreparedBody(true, bytes, headers);
        }

        /// <summary>Reads a body whose length is known into one array of that size. A body that is longer or shorter than declared throws.</summary>
        private static async Task<byte[]> ReadExactAsync(HttpContent content, int length, CancellationToken cancellationToken)
        {
            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var bytes = length == 0 ? Array.Empty<byte>() : new byte[length];
            var filled = 0;
            while (filled < length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(filled, length - filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new InvalidOperationException("The body is shorter than its Content-Length.");
                }

                filled += read;
            }

            var probe = new byte[1];
            if (await stream.ReadAsync(probe.AsMemory(), cancellationToken).ConfigureAwait(false) != 0)
            {
                throw new InvalidOperationException("The body is larger than the size the client agreed to buffer.");
            }

            return bytes;
        }

        private static HttpRequestMessage CreateAttempt(HttpRequestMessage original, PreparedBody body, int attempt)
        {
            if (attempt == 1 && !body.Consumed)
            {
                return original;
            }

            var clone = new HttpRequestMessage(original.Method, original.RequestUri)
            {
                Version = original.Version,
                VersionPolicy = original.VersionPolicy
            };
            foreach (var header in original.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var option in original.Options)
            {
                clone.Options.TryAdd(option.Key, option.Value);
            }

            if (body.Bytes != null)
            {
                var content = new ByteArrayContent(body.Bytes);
                if (body.ContentHeaders != null)
                {
                    foreach (var header in body.ContentHeaders)
                    {
                        if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }
                }

                clone.Content = content;
            }

            return clone;
        }

        private static List<KeyValuePair<string, string[]>> CopyContentHeaders(HttpContentHeaders headers)
        {
            var copy = new List<KeyValuePair<string, string[]>>();
            foreach (var header in headers)
            {
                copy.Add(new KeyValuePair<string, string[]>(header.Key, CopyValues(header.Value)));
            }

            return copy;
        }

        private static string[] CopyValues(IEnumerable<string> values)
        {
            var list = new List<string>();
            foreach (var value in values)
            {
                list.Add(value);
            }

            return list.ToArray();
        }

        /// <summary>
        /// Reads at most <paramref name="maxBytes"/> of a body of unknown length. Returns null when the body is longer, after reading one byte past the cap.
        /// </summary>
        private static async Task<byte[]?> ReadUpToAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
        {
            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[CopyChunkBytes];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }

                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }

        // Below the large-object-heap threshold, the same chunk size Stream.CopyToAsync uses.
        private const int CopyChunkBytes = 81920;

        // Read size for a capped error body, which is small: the default MaxErrorBodyBytes is 64 KiB.
        private const int ErrorBodyChunkBytes = 8192;

        // Marks an HttpRequestException this handler raised because a response body failed after its headers arrived.
        private const string BodyFailureKey = "PandaDoc.ResponseBodyFailed";

        private static HttpRequestException BodyFailure(Exception inner)
        {
            var failure = new HttpRequestException(HttpRequestError.ResponseEnded, "PandaDoc answered, but the response body could not be read. PandaDoc may have acted on the request.", inner);
            failure.Data[BodyFailureKey] = true;
            return failure;
        }

        private static bool IsBodyFailure(HttpRequestException exception)
        {
            return exception.Data[BodyFailureKey] is true;
        }

        private async Task BufferForReplayAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.Content == null)
            {
                return;
            }

            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            var isText = media.Contains("json", StringComparison.OrdinalIgnoreCase)
                || media.Contains("text", StringComparison.OrdinalIgnoreCase)
                || media.Contains("xml", StringComparison.OrdinalIgnoreCase);
            var isFile = media.Contains("pdf", StringComparison.OrdinalIgnoreCase)
                || media.Contains("octet-stream", StringComparison.OrdinalIgnoreCase)
                || media.Contains("zip", StringComparison.OrdinalIgnoreCase);
            if (!isText && !isFile)
            {
                return;
            }

            var length = response.Content.Headers.ContentLength;
            var cap = _options.MaxResponseBufferBytes;
            if (isText && length != null && length.Value > cap)
            {
                throw new PandaDocRejectedException("PandaDoc response is " + length.Value + " bytes. Text responses are buffered up to " + cap + " bytes so a stalled body cannot hang the call.");
            }

            if (!isText && length != null && length.Value > cap)
            {
                return;
            }

            var existing = response.Content;
            var headers = CopyContentHeaders(existing.Headers);
            byte[]? bytes;
            if (length == null)
            {
                bytes = await ReadUpToAsync(existing, cap, cancellationToken).ConfigureAwait(false);
                if (bytes == null)
                {
                    // Not a transport failure: PandaDoc answered, and the answer is larger than this client keeps in memory.
                    throw new PandaDocRejectedException("PandaDoc response is larger than " + cap + " bytes. Responses of unknown length are buffered up to MaxResponseBufferBytes so a stalled body cannot hang the call.");
                }
            }
            else
            {
                bytes = await ReadExactAsync(existing, (int)length.Value, cancellationToken).ConfigureAwait(false);
            }

            response.Content = new ByteArrayContent(bytes);
            foreach (var header in headers)
            {
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            existing.Dispose();
        }

        private int QueueLimit(TimeSpan maxQueueWait, int requestsPerMinute)
        {
            var spacingSeconds = PandaDocPublishedLimits.DelaySeconds(requestsPerMinute);
            int useful;
            if (maxQueueWait <= TimeSpan.Zero || spacingSeconds < 1)
            {
                useful = 0;
            }
            else
            {
                var raw = maxQueueWait.TotalSeconds / spacingSeconds;
                if (double.IsNaN(raw) || raw < 0)
                {
                    useful = 0;
                }
                else if (raw >= int.MaxValue)
                {
                    useful = int.MaxValue;
                }
                else
                {
                    useful = (int)Math.Floor(raw);
                }
            }

            var configured = _options.MaxQueuedRequests;
            if (configured < 0)
            {
                configured = 0;
            }

            return Math.Min(configured, useful);
        }

        private static bool StreamsFile(HttpRequestMessage request)
        {
            return request.Options.TryGetValue(PandaDocFile.StreamFile, out var stream) && stream;
        }

        private static async Task<string> ReadAtMostAsync(HttpContent? content, int maxBytes, CancellationToken cancellationToken)
        {
            if (content == null || maxBytes < 1)
            {
                return "";
            }

            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[ErrorBodyChunkBytes];
            using var output = new MemoryStream();
            while (output.Length < maxBytes)
            {
                var want = (int)Math.Min(buffer.Length, maxBytes - output.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                output.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(output.ToArray());
        }

        private static Dictionary<string, IEnumerable<string>> CopyResponseHeaders(HttpResponseMessage response)
        {
            var headers = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
            {
                headers[header.Key] = CopyValues(header.Value);
            }

            if (response.Content != null)
            {
                foreach (var header in response.Content.Headers)
                {
                    headers[header.Key] = CopyValues(header.Value);
                }
            }

            return headers;
        }

        private void PrepareAuthorization(HttpRequestMessage request)
        {
            if (IsTokenRequest(request))
            {
                request.Headers.Remove("Authorization");
                return;
            }

            if (request.Options.TryGetValue(PandaDocCredential.ReplayOption, out var replay) && replay)
            {
                return;
            }

            // Stamp first so a pin can see which tenant the request belongs to and is honored only by its owner.
            ApiKey?.Stamp(request);
            if (PandaDocAuthorization.TryApply(request))
            {
                return;
            }

            ApiKey?.Apply(request);
        }

        private static bool IsTokenRequest(HttpRequestMessage request)
        {
            var path = request.RequestUri == null
                ? ""
                : request.RequestUri.IsAbsoluteUri
                    ? request.RequestUri.AbsolutePath
                    : request.RequestUri.OriginalString;
            var query = path.IndexOf('?', StringComparison.Ordinal);
            if (query >= 0)
            {
                path = path[..query];
            }

            return path.TrimEnd('/').EndsWith("/oauth2/access_token", StringComparison.OrdinalIgnoreCase);
        }

        private static string? WorkspaceOf(HttpRequestMessage request)
        {
            if (request.Options.TryGetValue(PandaDocCredential.WorkspaceOption, out var workspace) && !string.IsNullOrWhiteSpace(workspace))
            {
                return workspace;
            }

            return null;
        }

        private void PublishCall(HttpRequestMessage request, long started, long upstreamMs, string? operation, int attempts, string bucket, HttpResponseMessage? response, Exception? error, string? correlation)
        {
            Publish(_options, request, started, upstreamMs, operation, attempts, bucket, response, error, correlation);
        }

        internal static void Publish(PandaDocClientOptions options, HttpRequestMessage request, long started, long upstreamMs, string? operation, int attempts, string bucket, HttpResponseMessage? response, Exception? error, string? correlation)
        {
            var callback = options.OnCall;
            try
            {
                var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - started));
                var upstream = TimeSpan.FromMilliseconds(Math.Max(0, upstreamMs));
                var localWait = elapsed > upstream ? elapsed - upstream : TimeSpan.Zero;
                var path = "";
                if (request.RequestUri != null)
                {
                    path = request.RequestUri.IsAbsoluteUri ? request.RequestUri.AbsolutePath : request.RequestUri.OriginalString;
                    var query = path.IndexOf('?', StringComparison.Ordinal);
                    if (query >= 0)
                    {
                        path = path[..query];
                    }

                    var fragment = path.IndexOf('#', StringComparison.Ordinal);
                    if (fragment >= 0)
                    {
                        path = path[..fragment];
                    }
                }

                PandaDocOutcomeKind kind;
                int? statusCode = null;
                bool? sent = null;
                TimeSpan? retryAfter = null;
                if (error != null)
                {
                    var outcome = PandaDocOutcome.Describe(error);
                    kind = outcome.Kind;
                    statusCode = outcome.StatusCode;
                    sent = outcome.Sent;
                    retryAfter = outcome.RetryAfter;
                }
                else if (response != null)
                {
                    statusCode = (int)response.StatusCode;
                    kind = PandaDocOutcome.KindForStatus(statusCode.Value);
                    sent = true;
                    retryAfter = PandaDocOutcome.ReadRetryAfter(CopyResponseHeaders(response));
                }
                else
                {
                    kind = PandaDocOutcomeKind.Other;
                }

                if (string.IsNullOrEmpty(operation))
                {
                    // Ids in the raw path would give the metric one series per document.
                    operation = request.Method.Method + " " + PandaDocRateBudget.Normalize(path);
                }

                var notice = new PandaDocCallNotice
                {
                    Method = request.Method.Method,
                    Path = path,
                    Kind = kind,
                    StatusCode = statusCode,
                    Elapsed = elapsed,
                    LocalWait = localWait,
                    Upstream = upstream,
                    Operation = operation,
                    Sent = sent,
                    RetryAfter = retryAfter,
                    Attempts = attempts,
                    Bucket = bucket ?? "",
                    WorkspaceId = WorkspaceOf(request),
                    CorrelationId = correlation
                };
                var tags = new TagList
                {
                    { "operation", notice.Operation },
                    { "kind", notice.Kind.ToString() },
                    { "bucket", notice.Bucket }
                };
                if (notice.StatusCode != null)
                {
                    tags.Add("status", notice.StatusCode.Value);
                }

                if (options.MeterWorkspaceTag && !string.IsNullOrEmpty(notice.WorkspaceId))
                {
                    tags.Add("workspace", notice.WorkspaceId);
                }

                if (options.MeterCorrelationTag && !string.IsNullOrEmpty(notice.CorrelationId))
                {
                    tags.Add("correlation", notice.CorrelationId);
                }

                PandaDocMetrics.Calls.Add(1, tags);
                PandaDocMetrics.Upstream.Record(notice.Upstream.TotalMilliseconds, tags);
                PandaDocMetrics.LocalWait.Record(notice.LocalWait.TotalMilliseconds, tags);
                PandaDocMetrics.CallDuration.Record(notice.Elapsed.TotalSeconds, tags);
                PandaDocMetrics.UpstreamDuration.Record(notice.Upstream.TotalSeconds, tags);
                PandaDocMetrics.LocalWaitDuration.Record(notice.LocalWait.TotalSeconds, tags);
                callback?.Invoke(notice);
            }
            catch (Exception)
            {
            }
        }

        private static bool IsLongTransferClass(string retryClass)
        {
            return string.Equals(retryClass, PandaDocRetryClass.Upload, StringComparison.Ordinal)
                || string.Equals(retryClass, PandaDocRetryClass.Download, StringComparison.Ordinal);
        }

        /// <summary>
        /// Starts <paramref name="clock"/> when the request has been handed over whole. A request with no body, or an empty one, is stamped now:
        /// the transport does not report when headers leave. Otherwise the content is wrapped so the clock starts when the transport finishes reading it.
        /// The caller restores the original content after the send.
        /// </summary>
        private static void TrackBodySent(HttpRequestMessage outbound, BodySentClock clock)
        {
            var content = outbound.Content;
            if (content == null || content.Headers.ContentLength == 0)
            {
                clock.Stamp();
                return;
            }

            outbound.Content = new BodySentContent(content, clock);
        }

        /// <summary>When an attempt's request finished going out, as <see cref="Environment.TickCount64"/>; zero until then.</summary>
        private sealed class BodySentClock
        {

            private long _sentAt;

            public void Stamp()
            {
                Interlocked.CompareExchange(ref _sentAt, Math.Max(1, Environment.TickCount64), 0);
            }

            public bool HeldAtLeast(TimeSpan threshold)
            {
                var sentAt = Interlocked.Read(ref _sentAt);
                return sentAt != 0 && Environment.TickCount64 - sentAt >= (long)threshold.TotalMilliseconds;
            }

        }

        /// <summary>
        /// Forwards a request body unchanged (headers, length, bytes) and stamps a <see cref="BodySentClock"/> when the last byte was read.
        /// It does not own the inner content: the handler puts the original back on the request after the send, so the caller's disposal is unchanged.
        /// It derives from <see cref="ByteArrayContent"/> (over an empty array it never sends) only to stay non-duplex: the transport treats a direct
        /// <see cref="HttpContent"/> subclass as duplex under HTTP/2, and could return an early response while the body is still being copied,
        /// after which the attempt's clone is disposed mid-copy. A non-duplex body is sent whole before the response is returned, under any HTTP version or
        /// <see cref="HttpVersionPolicy"/>, so wrapping it changes nothing about when the send completes. Every read and serialize path is overridden to forward to the inner body.
        /// </summary>
        private sealed class BodySentContent : ByteArrayContent
        {

            private readonly HttpContent _inner;

            private readonly BodySentClock _clock;

            public BodySentContent(HttpContent inner, BodySentClock clock)
                : base(Array.Empty<byte>())
            {
                _inner = inner;
                _clock = clock;
                foreach (var header in _inner.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                await _inner.CopyToAsync(stream).ConfigureAwait(false);
                _clock.Stamp();
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                await _inner.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                _clock.Stamp();
            }

            protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                _inner.CopyTo(stream, context, cancellationToken);
                _clock.Stamp();
            }

            protected override async Task<Stream> CreateContentReadStreamAsync()
            {
                return new EndStampStream(await _inner.ReadAsStreamAsync().ConfigureAwait(false), _inner.Headers.ContentLength, _clock);
            }

            protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            {
                return new EndStampStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), _inner.Headers.ContentLength, _clock);
            }

            protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            {
                return new EndStampStream(_inner.ReadAsStream(cancellationToken), _inner.Headers.ContentLength, _clock);
            }

            protected override bool TryComputeLength(out long length)
            {
                if (_inner.Headers.ContentLength is long value)
                {
                    length = value;
                    return true;
                }

                length = 0;
                return false;
            }

        }

        /// <summary>A read-only view of a request body that stamps the clock at end of stream, or once the declared length has been read.</summary>
        private sealed class EndStampStream : Stream
        {

            private readonly Stream _inner;

            private readonly long? _length;

            private readonly BodySentClock _clock;

            private long _read;

            public EndStampStream(Stream inner, long? length, BodySentClock clock)
            {
                _inner = inner;
                _length = length;
                _clock = clock;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return Note(_inner.Read(buffer, offset, count), count);
            }

            public override int Read(Span<byte> buffer)
            {
                return Note(_inner.Read(buffer), buffer.Length);
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return Note(await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false), count);
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                return Note(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false), buffer.Length);
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }

            private int Note(int read, int asked)
            {
                _read += read;
                if ((read == 0 && asked > 0) || (_length != null && _read >= _length.Value))
                {
                    _clock.Stamp();
                }

                return read;
            }

        }

        private readonly struct PreparedBody
        {

            public static PreparedBody Empty { get; } = new PreparedBody(true, null, null);

            public PreparedBody(bool canResend, byte[]? bytes, List<KeyValuePair<string, string[]>>? contentHeaders)
            {
                CanResend = canResend;
                Bytes = bytes;
                ContentHeaders = contentHeaders;
                Consumed = bytes != null;
            }

            public bool CanResend { get; }

            public byte[]? Bytes { get; }

            public List<KeyValuePair<string, string[]>>? ContentHeaders { get; }

            public bool Consumed { get; }

        }

        private sealed class SocketReleaseContent : HttpContent
        {

            private readonly HttpContent _inner;

            private readonly System.Action _release;

            private int _released;

            public SocketReleaseContent(HttpContent? inner, System.Action release)
            {
                _inner = inner ?? new ByteArrayContent(Array.Empty<byte>());
                _release = release;
                foreach (var header in _inner.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                return _inner.CopyToAsync(stream);
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                return _inner.CopyToAsync(stream, cancellationToken);
            }

            protected override Task<Stream> CreateContentReadStreamAsync()
            {
                return _inner.ReadAsStreamAsync();
            }

            protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            {
                return _inner.ReadAsStreamAsync(cancellationToken);
            }

            protected override bool TryComputeLength(out long length)
            {
                if (_inner.Headers.ContentLength is long value)
                {
                    length = value;
                    return true;
                }

                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (Interlocked.Exchange(ref _released, 1) == 0)
                    {
                        try
                        {
                            _release();
                        }
                        catch (Exception)
                        {
                        }
                    }

                    try
                    {
                        _inner.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                }

                base.Dispose(disposing);
            }

        }

    }

}
