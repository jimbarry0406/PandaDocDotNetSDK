using System;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        /// <summary>
        /// Polls the status endpoint until the document reaches <paramref name="target"/> or a later main-line status, and returns that response.
        /// Polls are spaced by the status quota (at least one second). <see cref="WaitForDocumentAsync"/> returns the typed view instead.
        /// </summary>
        /// <param name="documentId">The PandaDoc document id.</param>
        /// <param name="target">The status to wait for.</param>
        /// <param name="deadline">How long to poll; positive and at most <see cref="PandaDocClientOptions.MaxStatusWait"/>.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <exception cref="PandaDocWaitExpiredException">The deadline passed first.</exception>
        /// <exception cref="PandaDocDocumentStoppedException">The document stopped at a status that cannot reach the target.</exception>
        public async Task<DocumentStatusResponse> WaitUntilDocumentAsync(string documentId, DocumentStatusEnum target, TimeSpan deadline, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("A document id is required.", nameof(documentId));
            }

            if (deadline <= TimeSpan.Zero || deadline == Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentException("The deadline must be a positive finite duration.", nameof(deadline));
            }

            if (deadline > Options.MaxStatusWait)
            {
                throw new ArgumentException("The deadline exceeds MaxStatusWait.", nameof(deadline));
            }

            var targetWire = PandaDocDocumentProgress.Wire(target);
            var spacing = StatusSpacing(documentId);
            using var pin = PinAuthorization(CaptureAuthorization());
            var started = Environment.TickCount64;
            string? last = null;
            var polled = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = Remaining(deadline, started);
                if (remaining <= TimeSpan.Zero)
                {
                    throw new PandaDocWaitExpiredException(last);
                }

                if (polled && remaining <= spacing)
                {
                    throw new PandaDocWaitExpiredException(last);
                }

                var response = await StatusDocumentAsync(new StatusDocumentInput { DocumentId = documentId }, cancellationToken).ConfigureAwait(false);
                polled = true;
                last = response?.Status;
                if (Reached(last, targetWire))
                {
                    return response!;
                }

                if (PandaDocDocumentProgress.IsStopped(last))
                {
                    throw new PandaDocDocumentStoppedException(last);
                }

                remaining = Remaining(deadline, started);
                if (remaining <= TimeSpan.Zero || remaining <= spacing)
                {
                    throw new PandaDocWaitExpiredException(last);
                }

                await Task.Delay(spacing, cancellationToken).ConfigureAwait(false);
            }
        }

        private TimeSpan StatusSpacing(string documentId)
        {
            // Pace by the quota this client actually uses: the override when set, divided across the processes that share the key.
            var budget = PandaDocRateBudget.Select("GET", "/public/v1/documents/" + Uri.EscapeDataString(documentId), null, null, Options.Environment);
            var perMinute = Options.RequestsPerMinuteOverride ?? budget.RequestsPerMinute;
            var share = Math.Max(1, perMinute / Math.Max(1, Options.QuotaShares));
            return TimeSpan.FromSeconds(PandaDocPublishedLimits.DelaySeconds(share));
        }

        private static TimeSpan Remaining(TimeSpan deadline, long started)
        {
            var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - started));
            var remaining = deadline - elapsed;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        private static bool Reached(string? status, string targetWire)
        {
            return PandaDocDocumentProgress.Reached(status, targetWire);
        }

    }

}
