using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        private static readonly object SendFlightLock = new object();

        private static readonly Dictionary<string, PandaDocSingleFlight<PandaDocSendOnceResult>> SendFlights = new Dictionary<string, PandaDocSingleFlight<PandaDocSendOnceResult>>(StringComparer.Ordinal);

        private static readonly Dictionary<string, PandaDocSingleFlight<DocumentSendManualReminderResponse>> ReminderFlights = new Dictionary<string, PandaDocSingleFlight<DocumentSendManualReminderResponse>>(StringComparer.Ordinal);

        /// <summary>
        /// Sends a draft document once in this process. A later call returns when the document is already emailed.
        /// <c>document.approved</c> stays on <see cref="SendDocumentAsync"/>. Another process can still send twice.
        /// </summary>
        public Task<PandaDocSendOnceResult> SendDocumentOnceAsync(SendDocumentInput input, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            // Copied before the first await: a caller that reuses one input for its next send must not change what this flight sends.
            var documentId = input.DocumentId;
            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("A document id is required.", nameof(input));
            }

            var body = input.Body;
            if (body == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            var request = new SendDocumentInput { DocumentId = documentId, Body = CopyJson(body, _sendSignDocuments.JsonSerializerSettings) };
            var authorization = CaptureAuthorization();
            if (!TryOnceCredential(authorization, out var credential, out var refused))
            {
                return Task.FromException<PandaDocSendOnceResult>(refused);
            }

            return ShareAsync(SendFlights, credential + "\nsend\n" + documentId, cancellationToken, flight => SendDocumentOnceCoreAsync(request, authorization, flight));
        }

        /// <summary>
        /// Sends one manual reminder in this process. An uncertain send blocks another reminder for <see cref="PandaDocClientOptions.SendHoldFor"/>.
        /// A successful reminder does not block the next one.
        /// </summary>
        public Task<DocumentSendManualReminderResponse> CreateManualReminderOnceAsync(CreateManualReminderInput input, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            // Copied before the first await, as in SendDocumentOnceAsync.
            var documentId = input.DocumentId;
            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("A document id is required.", nameof(input));
            }

            var body = input.Body;
            if (body == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            var request = new CreateManualReminderInput { DocumentId = documentId, Body = CopyJson(body, _documentReminders.JsonSerializerSettings) };
            var authorization = CaptureAuthorization();
            if (!TryOnceCredential(authorization, out var credential, out var refused))
            {
                return Task.FromException<DocumentSendManualReminderResponse>(refused);
            }

            return ShareAsync(ReminderFlights, credential + "\nremind\n" + documentId, cancellationToken, flight => RemindOnceCoreAsync(request, authorization, flight));
        }

        // input: the caller's input as copied at entry. Never the caller's object.
        private async Task<PandaDocSendOnceResult> SendDocumentOnceCoreAsync(SendDocumentInput input, string? authorization, PandaDocFlightWork flight)
        {
            using var pin = PinAuthorization(authorization);
            var cancellationToken = flight.Token;
            // One leased map for the whole operation: the status lookup can outlast the idle eviction, and the hold must land on the shared map.
            using var lease = SendHolds(authorization);
            var holds = lease.Map;
            var token = "send:" + input.DocumentId;
            var status = await StatusDocumentAsync(new StatusDocumentInput { DocumentId = input.DocumentId }, cancellationToken).ConfigureAwait(false);
            var wire = status?.Status;
            if (PandaDocStatuses.IsStopped(wire))
            {
                holds.Release(token);
                throw new PandaDocDocumentStoppedException(wire);
            }

            if (AlreadyEmailed(wire))
            {
                holds.Release(token);
                return new PandaDocSendOnceResult { Status = wire, AlreadySent = true };
            }

            if (!string.Equals(wire, "document.draft", StringComparison.Ordinal))
            {
                throw new PandaDocRejectedException("PandaDoc document is not ready to send. Status is " + (string.IsNullOrEmpty(wire) ? "empty" : wire) + ".");
            }

            if (holds.TryReplay(token, out var replay))
            {
                throw replay;
            }

            var reserved = holds.TryReserve(token, out var held);
            if (reserved == PandaDocHoldReserve.Replay)
            {
                throw held!;
            }

            ThrowUnlessReserved(reserved, holds);

            try
            {
                if (!flight.MarkSent())
                {
                    throw NotSent(flight);
                }

                var response = await SendDocumentAsync(input, cancellationToken).ConfigureAwait(false);
                holds.Release(token);
                return new PandaDocSendOnceResult { Response = response, Status = response?.Status, AlreadySent = false };
            }
            catch (Exception ex) when (IsUncertainSend(ex))
            {
                holds.Hold(token, ex);
                throw;
            }
            catch
            {
                holds.Release(token);
                throw;
            }
        }

        // input: the caller's input as copied at entry. Never the caller's object.
        private async Task<DocumentSendManualReminderResponse> RemindOnceCoreAsync(CreateManualReminderInput input, string? authorization, PandaDocFlightWork flight)
        {
            using var pin = PinAuthorization(authorization);
            var cancellationToken = flight.Token;
            using var lease = SendHolds(authorization);
            var holds = lease.Map;
            var token = "remind:" + input.DocumentId;
            var reserved = holds.TryReserve(token, out var held);
            if (reserved == PandaDocHoldReserve.Replay)
            {
                throw held!;
            }

            ThrowUnlessReserved(reserved, holds);

            try
            {
                if (!flight.MarkSent())
                {
                    throw NotSent(flight);
                }

                var response = await CreateManualReminderAsync(input, cancellationToken).ConfigureAwait(false);
                holds.Release(token);
                return response;
            }
            catch (Exception ex) when (IsUncertainSend(ex))
            {
                holds.Hold(token, ex);
                throw;
            }
            catch
            {
                holds.Release(token);
                throw;
            }
        }

        /// <summary>Full is only a real capacity limit. A reservation still owned by an earlier call (or any other state) is a sent timeout, so the caller does not retry under a new key.</summary>
        private void ThrowUnlessReserved(PandaDocHoldReserve reserved, PandaDocHoldMap holds)
        {
            if (reserved == PandaDocHoldReserve.Reserved)
            {
                return;
            }

            if (reserved == PandaDocHoldReserve.Full)
            {
                // Temporary: room returns as reservations finish and holds expire. Nothing was sent, so it is busy, not refused.
                // RetryAfter is when the soonest hold expires, so a retry does not spend another status read before there is room.
                throw new PandaDocBusyException(holds.RoomIn(Options.BusyRetryAfter), "PandaDoc send hold capacity is full. Nothing was sent; retry later with the same token.");
            }

            throw PandaDocHoldMap.InProgress();
        }

        private PandaDocHoldLease SendHolds(string? authorization)
        {
            var lease = PandaDocHoldMap.Acquire(PandaDocSharedLease.SendScope, OnceKey(authorization));
            try
            {
                lease.Map.UseLimits(Options.SendHoldCapacity, Options.SendHoldFor);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        private static bool AlreadyEmailed(string? status)
        {
            return string.Equals(status, "document.sent", StringComparison.Ordinal)
                || string.Equals(status, "document.viewed", StringComparison.Ordinal)
                || string.Equals(status, "document.waiting_pay", StringComparison.Ordinal)
                || string.Equals(status, "document.paid", StringComparison.Ordinal)
                || string.Equals(status, "document.completed", StringComparison.Ordinal);
        }

        /// <summary>
        /// True when a failed send or reminder may have happened and must be held. Marks an HTTP failure as a write either way,
        /// so <see cref="PandaDocOutcome.IsRetryable"/> is false for a server error on it.
        /// </summary>
        private static bool IsUncertainSend(Exception exception)
        {
            if (exception is PandaDocApiException)
            {
                PandaDocOutcome.MarkNonIdempotentWrite(exception);
            }

            return PandaDocHoldMap.IsUncertain(exception);
        }

        /// <summary>A deep copy through the wire serializer, so later changes to the caller's object do not reach the request.</summary>
        private static T CopyJson<T>(T value, Newtonsoft.Json.JsonSerializerSettings settings) where T : class
        {
            var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<T>(Newtonsoft.Json.JsonConvert.SerializeObject(value, settings), settings);
            if (copy == null)
            {
                throw new PandaDocRejectedException("PandaDoc could not copy the request.");
            }

            return copy;
        }

        private static Task<T> ShareAsync<T>(Dictionary<string, PandaDocSingleFlight<T>> flights, string key, CancellationToken cancellationToken, Func<PandaDocFlightWork, Task<T>> work)
        {
            return PandaDocSingleFlight.ShareWorkAsync(SendFlightLock, flights, key, cancellationToken, work);
        }

    }

}
