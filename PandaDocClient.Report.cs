using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        /// <summary>
        /// Loads document details and returns the reportable view.
        /// A list or sync walk does not call this.
        /// </summary>
        public async Task<PandaDocDocumentView> ReadDocumentViewAsync(string documentId, CancellationToken cancellationToken = default)
        {
            var id = RequireDocumentId(documentId, nameof(documentId));
            var details = await DetailsDocumentAsync(new DetailsDocumentInput { DocumentId = id }, cancellationToken).ConfigureAwait(false);
            if (details == null)
            {
                throw new PandaDocRejectedException("PandaDoc details returned no document.");
            }

            if (!string.IsNullOrWhiteSpace(details.Id) && !string.Equals(details.Id.Trim(), id, StringComparison.Ordinal))
            {
                throw new PandaDocRejectedException("PandaDoc details returned a different document.");
            }

            return PandaDocDocumentView.From(details);
        }

        /// <summary>
        /// Loads details for ids the caller already has.
        /// The calls run on the background lane, at most <see cref="PandaDocClientOptions.DocumentEnrichMaxInFlight"/> at once,
        /// and never more than the slots left after <see cref="PandaDocClientOptions.InteractiveReserve"/>.
        /// Results keep the input order. A failure throws and does not yield that id or any id after it.
        /// Views already yielded stay yielded.
        /// </summary>
        public IAsyncEnumerable<PandaDocDocumentView> EnrichDocumentsAsync(IReadOnlyList<string> documentIds, CancellationToken cancellationToken = default)
        {
            var ids = CopyDocumentIds(documentIds);
            var width = EnrichWidth();
            return EnrichCore(ids, width, cancellationToken);
        }

        private async IAsyncEnumerable<PandaDocDocumentView> EnrichCore(string[] ids, int width, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (ids.Length == 0)
            {
                yield break;
            }

            for (var offset = 0; offset < ids.Length; offset += width)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(width, ids.Length - offset);
                var views = await ReadBatchAsync(ids, offset, count, cancellationToken).ConfigureAwait(false);
                foreach (var view in views)
                {
                    yield return view;
                }
            }
        }

        private async Task<PandaDocDocumentView[]> ReadBatchAsync(string[] ids, int offset, int count, CancellationToken cancellationToken)
        {
            using (PandaDocLane.Background())
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var tasks = new Task<PandaDocDocumentView>[count];
                for (var index = 0; index < count; index++)
                {
                    var id = ids[offset + index];
                    tasks[index] = ReadOneAsync(id, linked);
                }

                return await WaitAllAsync(tasks, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<PandaDocDocumentView> ReadOneAsync(string id, CancellationTokenSource linked)
        {
            try
            {
                return await ReadDocumentViewAsync(id, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                try
                {
                    linked.Cancel();
                }
                catch (Exception)
                {
                    // A callback on the linked token must not replace the document error.
                }

                throw;
            }
        }

        private static async Task<PandaDocDocumentView[]> WaitAllAsync(Task<PandaDocDocumentView>[] tasks, CancellationToken cancellationToken)
        {
            try
            {
                return await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Exception? failure = null;
                Exception? canceled = null;
                foreach (var task in tasks)
                {
                    var error = TaskError(task);
                    if (task.IsCanceled || error is OperationCanceledException)
                    {
                        canceled ??= error ?? new OperationCanceledException(cancellationToken);
                        continue;
                    }

                    if (error is PandaDocApiException)
                    {
                        failure = error;
                        break;
                    }

                    failure ??= error;
                }

                if (cancellationToken.IsCancellationRequested && canceled != null)
                {
                    ExceptionDispatchInfo.Capture(canceled).Throw();
                }

                if (failure != null)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }

                if (canceled != null)
                {
                    ExceptionDispatchInfo.Capture(canceled).Throw();
                }

                throw;
            }
        }

        private static Exception? TaskError(Task task)
        {
            var aggregate = task.Exception;
            if (aggregate == null)
            {
                return null;
            }

            return aggregate.InnerExceptions.Count == 1 ? aggregate.InnerExceptions[0] : aggregate;
        }

        private static string[] CopyDocumentIds(IReadOnlyList<string> documentIds)
        {
            if (documentIds == null)
            {
                throw new ArgumentNullException(nameof(documentIds));
            }

            var ids = new string[documentIds.Count];
            for (var index = 0; index < documentIds.Count; index++)
            {
                ids[index] = RequireDocumentId(documentIds[index], nameof(documentIds));
            }

            return ids;
        }

        private int EnrichWidth()
        {
            var requested = Options.DocumentEnrichMaxInFlight;
            var maxInFlight = Options.MaxInFlight;
            var reserve = Options.InteractiveReserve;
            if (requested < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(Options.DocumentEnrichMaxInFlight), requested, "DocumentEnrichMaxInFlight must be at least 1.");
            }

            var background = maxInFlight - reserve;
            if (maxInFlight < 1 || background < 1)
            {
                throw new InvalidOperationException("PandaDoc document enrich needs a background slot. InteractiveReserve is using every in-flight slot.");
            }

            var width = requested;
            if (width > maxInFlight)
            {
                width = maxInFlight;
            }

            return width < background ? width : background;
        }

        internal static string RequireDocumentId(string? documentId, string paramName)
        {
            if (string.IsNullOrWhiteSpace(documentId))
            {
                throw new ArgumentException("A document id is required.", paramName);
            }

            if (documentId.IndexOfAny(['\r', '\n']) >= 0)
            {
                throw new ArgumentException("A document id cannot contain a line break.", paramName);
            }

            return documentId.Trim();
        }

    }

}
