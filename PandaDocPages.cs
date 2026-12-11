using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Walks a paged list and stops on a short page. A run of full pages past the page cap throws,
    /// so a caller cannot treat a truncated export as the full set.
    /// </summary>
    public static class PandaDocPages
    {

        /// <summary>
        /// Walks pages from <paramref name="startPage"/> (default 1). A short page ends the walk.
        /// <paramref name="readItems"/> returns an empty sequence for an empty page. A null return means the 2xx answer had no item list,
        /// so the walk throws <see cref="PandaDocApiException"/> (sent, GET) instead of ending as complete.
        /// A run of <paramref name="maxPages"/> full pages throws <see cref="PandaDocPageLimitException"/>; call again with
        /// <paramref name="startPage"/> set to its <see cref="PandaDocPageLimitException.ResumePage"/>.
        /// </summary>
        public static IAsyncEnumerable<TItem> Enumerate<TOutput, TItem>(
            Func<int, CancellationToken, Task<TOutput>> fetchPage,
            Func<TOutput, IEnumerable<TItem>?> readItems,
            int pageSize,
            int maxPages = PandaDocClientOptions.DefaultMaxPages,
            int startPage = 1,
            CancellationToken cancellationToken = default)
        {
            if (fetchPage == null)
            {
                throw new ArgumentNullException(nameof(fetchPage));
            }

            if (readItems == null)
            {
                throw new ArgumentNullException(nameof(readItems));
            }

            if (pageSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "pageSize must be at least 1. Pass the same count the request asks the API to return.");
            }

            if (maxPages < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPages), maxPages, "maxPages must be at least 1.");
            }

            if (startPage < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(startPage), startPage, "startPage must be at least 1.");
            }

            if ((long)startPage > (long)int.MaxValue - maxPages)
            {
                throw new ArgumentOutOfRangeException(nameof(startPage), startPage, "startPage leaves no room to finish this walk.");
            }

            return EnumerateCore(fetchPage, readItems, pageSize, maxPages, startPage, cancellationToken);
        }

        private static async IAsyncEnumerable<TItem> EnumerateCore<TOutput, TItem>(
            Func<int, CancellationToken, Task<TOutput>> fetchPage,
            Func<TOutput, IEnumerable<TItem>?> readItems,
            int pageSize,
            int maxPages,
            int startPage,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var page = startPage;
            for (var fetched = 0; fetched < maxPages; fetched++, page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var output = await fetchPage(page, cancellationToken).ConfigureAwait(false);
                var items = readItems(output);
                if (items == null)
                {
                    // A 2xx with no item list is unreadable, not an empty page: ending here would report a partial walk as complete.
                    // The generated client returns a body only for 200. The body is left out: it can carry account data.
                    var failure = new PandaDocApiException(
                        "PandaDoc answered page " + page + " without an item list.",
                        (int)HttpStatusCode.OK, null, new Dictionary<string, IEnumerable<string>>(), null);
                    PandaDocOutcome.NoteMethod(failure, "GET");
                    throw failure;
                }

                var count = 0;
                foreach (var item in items)
                {
                    count++;
                    if (item == null)
                    {
                        continue;
                    }

                    yield return item;
                }

                if (count < pageSize)
                {
                    yield break;
                }
            }

            throw new PandaDocPageLimitException(
                "PandaDoc stopped after " + maxPages + " full pages of " + pageSize + ". Call again with startPage = ResumePage, or narrow the query, so the list cannot run without a bound.", page);
        }

    }

}
