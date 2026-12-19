using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>Runs one piece of work per key and lets later callers with the same key share its result.</summary>
    internal static class PandaDocSingleFlight
    {

        /// <summary>
        /// Joins the live flight for <paramref name="key"/>, or starts one. A flight whose callers have all left has had its work cancelled;
        /// a new caller does not join it and starts a fresh flight instead.
        /// Every access to <paramref name="flights"/> is under <paramref name="flightLock"/>.
        /// A caller whose own token fires gets <see cref="PandaDocCanceledException"/>; its Sent is false because this overload cannot know.
        /// Use <see cref="ShareWorkAsync{T}"/> when the work sends a write or must not be cancelled once started.
        /// </summary>
        public static Task<T> ShareAsync<T>(object flightLock, Dictionary<string, PandaDocSingleFlight<T>> flights, string key, CancellationToken cancellationToken, Func<CancellationToken, Task<T>> work)
        {
            if (work == null)
            {
                throw new ArgumentNullException(nameof(work));
            }

            return ShareWorkAsync(flightLock, flights, key, cancellationToken, flight => work(flight.Token));
        }

        /// <summary>
        /// As <see cref="ShareAsync{T}"/>, but the work gets a <see cref="PandaDocFlightWork"/>. The work calls <see cref="PandaDocFlightWork.MarkSent"/> right before
        /// it hands a write to the network, and does not write when it returns false. A caller that leaves gets <see cref="PandaDocCanceledException.Sent"/> true
        /// when the write was marked or the flight goes on without it (other callers remain, or it is committed) and so may still send.
        /// Work that must not be cancelled once started, such as an OAuth refresh after its POST, calls <see cref="PandaDocFlightWork.Commit"/>:
        /// from then on callers that leave do not cancel it, and new callers keep joining it until it finishes. Nothing here faults or abandons work
        /// that ignores its token; the flight always waits for the work to return.
        /// </summary>
        public static async Task<T> ShareWorkAsync<T>(object flightLock, Dictionary<string, PandaDocSingleFlight<T>> flights, string key, CancellationToken cancellationToken, Func<PandaDocFlightWork, Task<T>> work)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PandaDocSingleFlight<T>? existing;
                lock (flightLock)
                {
                    flights.TryGetValue(key, out existing);
                }

                if (existing != null)
                {
                    if (existing.TryJoin(cancellationToken, out var joined))
                    {
                        return await existing.WaitAsync(joined, cancellationToken).ConfigureAwait(false);
                    }

                    lock (flightLock)
                    {
                        if (flights.TryGetValue(key, out var current) && ReferenceEquals(current, existing))
                        {
                            flights.Remove(key);
                        }
                    }

                    continue;
                }

                var flight = new PandaDocSingleFlight<T>();
                flight.TryJoin(cancellationToken, out var caller);
                var added = false;
                lock (flightLock)
                {
                    if (!flights.ContainsKey(key))
                    {
                        flights[key] = flight;
                        added = true;
                    }
                }

                if (!added)
                {
                    flight.Abandon();
                    continue;
                }

                var run = RunAsync(flightLock, flights, flight, key, work);
                try
                {
                    return await flight.WaitAsync(caller, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _ = run.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
            }
        }

        private static async Task RunAsync<T>(object flightLock, Dictionary<string, PandaDocSingleFlight<T>> flights, PandaDocSingleFlight<T> flight, string key, Func<PandaDocFlightWork, Task<T>> work)
        {
            try
            {
                try
                {
                    flight.Succeed(await work(flight.Work).ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    flight.Fail(ex);
                }
            }
            finally
            {
                try
                {
                    flight.Finish();
                }
                finally
                {
                    lock (flightLock)
                    {
                        if (flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                        {
                            flights.Remove(key);
                        }
                    }
                }
            }
        }

    }

    /// <summary>What a flight's work sees: its token, and the calls that mark its send point.</summary>
    internal abstract class PandaDocFlightWork
    {

        /// <summary>Cancelled when every caller has left before <see cref="Commit"/>.</summary>
        public abstract CancellationToken Token { get; }

        /// <summary>
        /// The work is about to hand a write to the network. A caller that leaves from now on is told the write may have been sent.
        /// False when every caller had already left and <see cref="Token"/> is cancelled: do not start the write.
        /// </summary>
        public abstract bool MarkSent();

        /// <summary>
        /// Marks the send point and stops callers that leave from cancelling the work; new callers keep joining it.
        /// False when every caller had already left and <see cref="Token"/> is cancelled: do not start the write.
        /// </summary>
        public abstract bool Commit();

    }

    internal sealed class PandaDocSingleFlight<T>
    {

        private readonly object _gate = new object();

        private readonly CancellationTokenSource _work = new CancellationTokenSource();

        private readonly TaskCompletionSource<T> _done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly List<CancellationTokenRegistration> _registrations = new List<CancellationTokenRegistration>();

        private int _callers;

        private bool _closed;

        private bool _cancelled;

        private bool _sent;

        private bool _committed;

        private Control? _control;

        public CancellationToken WorkToken => _work.Token;

        /// <summary>True once the work marked its send point.</summary>
        public bool Sent
        {
            get
            {
                lock (_gate)
                {
                    return _sent;
                }
            }
        }

        internal PandaDocFlightWork Work => _control ??= new Control(this);

        /// <summary>
        /// Waits for the result. When the caller's own token fires first, this caller's leave is processed, then it throws
        /// <see cref="PandaDocCanceledException"/> whose Sent is true when the shared work passed its send point or still runs without this caller and may send.
        /// </summary>
        public async Task<T> WaitAsync(Caller caller, CancellationToken cancellationToken)
        {
            try
            {
                return await _done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex is not PandaDocCanceledException)
            {
                // The caller's cancel raced the work's completion. A finished result or failure wins, so a cancel never escapes as a raw TaskCanceledException.
                if (_done.Task.IsCompletedSuccessfully)
                {
                    return _done.Task.Result;
                }

                if (_done.Task.IsFaulted && _done.Task.Exception?.InnerException is Exception failure)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }

                // The token's callbacks run in reverse order, so this may run before the registered leave. Process it here (once) before reading Sent.
                Leave(caller);
                bool sent;
                lock (_gate)
                {
                    sent = _sent || (!_cancelled && !_closed);
                }

                throw new PandaDocCanceledException(
                    sent
                        ? "The PandaDoc call was cancelled after the shared request was sent. PandaDoc may have acted on it."
                        : "The PandaDoc call was cancelled before the shared request was sent.",
                    sent,
                    ex,
                    cancellationToken);
            }
        }

        public Task<T> Task => _done.Task;

        /// <summary>
        /// Counts this caller until its token fires. False when the work was already cancelled because every caller left;
        /// the caller should start a new flight instead of waiting on this one. A finished flight returns true and its result is on <see cref="Task"/>.
        /// </summary>
        public bool TryJoin(CancellationToken cancellationToken, out Caller caller)
        {
            caller = new Caller();
            var left = false;
            var cancel = false;
            lock (_gate)
            {
                if (_cancelled)
                {
                    return false;
                }

                if (_closed)
                {
                    // Finished: the result is already on Task. Nothing to leave.
                    caller.Left = true;
                    return true;
                }

                _callers++;
                if (cancellationToken.IsCancellationRequested)
                {
                    left = true;
                    caller.Left = true;
                    cancel = NoteLeft();
                }
            }

            if (cancel)
            {
                CancelWork();
            }

            if (left || !cancellationToken.CanBeCanceled)
            {
                return true;
            }

            // Registered outside the lock: a token that fires during Register runs Leave on this thread.
            var registration = cancellationToken.Register(static state =>
            {
                var (flight, leaving) = ((PandaDocSingleFlight<T>, Caller))state!;
                flight.Leave(leaving);
            }, (this, caller));
            lock (_gate)
            {
                if (!_closed)
                {
                    _registrations.Add(registration);
                    return true;
                }
            }

            registration.Dispose();
            return true;
        }

        /// <summary>Processes this caller's leave once; a second call, from the token callback or from <see cref="WaitAsync"/>, does nothing.</summary>
        public void Leave(Caller caller)
        {
            bool cancel;
            lock (_gate)
            {
                if (caller.Left)
                {
                    return;
                }

                caller.Left = true;
                cancel = NoteLeft();
            }

            if (cancel)
            {
                CancelWork();
            }
        }

        public void Abandon()
        {
            _done.TrySetCanceled();
            Finish();
        }

        public void Succeed(T result)
        {
            _done.TrySetResult(result);
        }

        public void Fail(Exception exception)
        {
            _done.TrySetException(exception);
            _ = _done.Task.Exception;
        }

        public void Finish()
        {
            CancellationTokenRegistration[] registrations;
            lock (_gate)
            {
                _closed = true;
                registrations = _registrations.ToArray();
                _registrations.Clear();
            }

            foreach (var registration in registrations)
            {
                try
                {
                    registration.Dispose();
                }
                catch (Exception)
                {
                }
            }

            try
            {
                _work.Dispose();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Called under the lock. True when the last caller just left and the work must be cancelled, outside the lock.</summary>
        private bool NoteLeft()
        {
            if (_closed || _cancelled)
            {
                return false;
            }

            _callers--;
            if (_callers > 0 || _committed)
            {
                // A committed flight runs to the end even with no caller left, and stays joinable.
                return false;
            }

            _cancelled = true;
            return true;
        }

        private bool MarkSent()
        {
            lock (_gate)
            {
                if (_cancelled)
                {
                    return false;
                }

                _sent = true;
                return true;
            }
        }

        private bool Commit()
        {
            lock (_gate)
            {
                if (_cancelled)
                {
                    return false;
                }

                _sent = true;
                _committed = true;
                return true;
            }
        }

        private sealed class Control : PandaDocFlightWork
        {

            private readonly PandaDocSingleFlight<T> _flight;

            private readonly CancellationToken _token;

            public Control(PandaDocSingleFlight<T> flight)
            {
                _flight = flight;
                // Read once, before Finish disposes the source.
                _token = flight._work.Token;
            }

            public override CancellationToken Token => _token;

            public override bool MarkSent()
            {
                return _flight.MarkSent();
            }

            public override bool Commit()
            {
                return _flight.Commit();
            }

        }

        /// <summary>One caller's membership in a flight. <see cref="Left"/> is read and written under the flight's lock.</summary>
        internal sealed class Caller
        {

            public bool Left { get; set; }

        }

        private void CancelWork()
        {
            try
            {
                _work.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
                // A registration on the work token threw. The work still sees the cancellation.
            }
        }

    }

}
