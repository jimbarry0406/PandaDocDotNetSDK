using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        /// <summary>
        /// Walks webhook delivery summaries one page at a time.
        /// <paramref name="failuresOnly"/> asks for every published error code.
        /// The caller loads one event when it needs the body.
        /// A null <paramref name="to"/> is pinned to the current UTC time when this method is called, so deliveries that land
        /// during the walk cannot push rows onto later pages. Events are unique by <c>uuid</c> inside one walk.
        /// The walk starts at <paramref name="startPage"/> (default 1, at least 1). A run of full pages past
        /// <see cref="PandaDocClientOptions.WebhookEventMaxPages"/> throws <see cref="PandaDocPageLimitException"/>:
        /// call again with the same <paramref name="since"/> and <paramref name="failuresOnly"/>, <paramref name="to"/> set to the pinned bound
        /// (<see cref="PandaDocPageLimitException.ResumeTo"/>; the message also gives it as <c>to=</c> in round-trip form), and <paramref name="startPage"/> set to its <see cref="PandaDocPageLimitException.ResumePage"/>.
        /// A 2xx page with no item list throws <see cref="PandaDocApiException"/> instead of ending the walk as complete.
        /// </summary>
        public IAsyncEnumerable<WebhookEventItemResponse> EnumerateWebhookEventsAsync(DateTimeOffset since, DateTimeOffset? to = null, bool failuresOnly = true, int startPage = 1, CancellationToken cancellationToken = default)
        {
            var count = Options.WebhookEventPageSize;
            var maxPages = Options.WebhookEventMaxPages;
            var until = to ?? DateTimeOffset.UtcNow;
            WebhookEventErrorEnum?[]? errors = null;
            if (failuresOnly)
            {
                errors = new WebhookEventErrorEnum?[]
                {
                    WebhookEventErrorEnum.INTERNALERROR,
                    WebhookEventErrorEnum.NOTVALIDURL,
                    WebhookEventErrorEnum.CONNECTERROR,
                    WebhookEventErrorEnum.TIMEOUTERROR
                };
            }

            var authorization = CaptureAuthorization();
            var pages = PandaDocPages.Enumerate<WebhookEventPageResponse, WebhookEventItemResponse>(
                async (page, token) =>
                {
                    using var pin = PinAuthorization(authorization);
                    return await ListWebhookEventsAsync(new ListWebhookEventsInput
                    {
                        Count = count,
                        Page = page,
                        Since = since,
                        To = until,
                        Error = errors
                    }, token).ConfigureAwait(false);
                },
                page => page?.Items,
                count,
                maxPages,
                startPage);
            return WalkWebhookEventsAsync(pages, until, cancellationToken);
        }

        private static async IAsyncEnumerable<WebhookEventItemResponse> WalkWebhookEventsAsync(IAsyncEnumerable<WebhookEventItemResponse> pages, DateTimeOffset until, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var seen = new HashSet<Guid>();
            await using var walk = pages.GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                try
                {
                    if (!await walk.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (PandaDocPageLimitException ex)
                {
                    // The resume call needs the pinned upper bound, or its pages cover a different set.
                    throw new PandaDocPageLimitException(
                        ex.Message + " Resume with to=" + until.ToString("O", CultureInfo.InvariantCulture) + " and startPage=" + ex.ResumePage.ToString(CultureInfo.InvariantCulture) + ".",
                        ex.ResumePage,
                        until,
                        ex);
                }

                var item = walk.Current;
                if (item.Uuid != null && !seen.Add(item.Uuid.Value))
                {
                    continue;
                }

                yield return item;
            }
        }

    }

}
