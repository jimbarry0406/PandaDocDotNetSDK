using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        /// <summary>
        /// Lists one page. Metadata is sent as <c>metadata_{key}</c>.
        /// Setting <see cref="ListDocumentsInput.Metadata"/>, a <see cref="ListDocumentsInput.Count"/> outside 1 through
        /// <see cref="PandaDocClientOptions.DocumentListPageSizeLimit"/>, or a <see cref="ListDocumentsInput.Page"/> below 1 throws before HTTP.
        /// </summary>
        public Task<DocumentListResponse> ListDocumentsByMetadataAsync(ListDocumentsInput input, IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            if (metadata == null)
            {
                throw new ArgumentNullException(nameof(metadata));
            }

            var count = input.Count ?? Options.DocumentListPageSize;
            if (count < 1 || count > PandaDocClientOptions.DocumentListPageSizeLimit)
            {
                throw new ArgumentOutOfRangeException(nameof(input), count, "ListDocumentsInput.Count must be from 1 through " + PandaDocClientOptions.DocumentListPageSizeLimit + ".");
            }

            var page = input.Page ?? 1;
            if (page < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(input), page, "ListDocumentsInput.Page must be at least 1.");
            }

            return FetchDocumentPageAsync(input, metadata, null, page, count, cancellationToken);
        }

        /// <summary>
        /// Walks documents one page at a time, starting at <see cref="ListDocumentsInput.Page"/> (default 1) with
        /// <see cref="ListDocumentsInput.Count"/> rows per page (default <see cref="PandaDocClientOptions.DocumentListPageSize"/>,
        /// at most <see cref="PandaDocClientOptions.DocumentListPageSizeLimit"/>).
        /// With no <see cref="ListDocumentsInput.OrderBy"/>, pages are read in <c>date_created</c> order, which a status change does not reorder;
        /// PandaDoc's own default (<c>date_status_changed</c>) moves rows between pages while a walk runs and can skip them.
        /// Rows are unique by id inside one walk. A row deleted (or leaving the filter) mid-walk still shifts later rows one place earlier,
        /// so one row can be missed; run a change walk (<see cref="EnumerateDocumentChangesAsync"/>) when that matters.
        /// A run of full pages past <see cref="PandaDocClientOptions.DocumentListMaxPages"/> throws <see cref="PandaDocPageLimitException"/>:
        /// set <see cref="ListDocumentsInput.Page"/> to its <see cref="PandaDocPageLimitException.ResumePage"/> and call again with the same input.
        /// Pass the status as <paramref name="status"/> or as <see cref="ListDocumentsInput.Status"/>; two different values throw.
        /// </summary>
        public IAsyncEnumerable<DocumentListItem> EnumerateDocumentsAsync(ListDocumentsInput? input, IReadOnlyDictionary<string, string>? metadata = null, DocumentStatusEnum? status = null, CancellationToken cancellationToken = default)
        {
            input ??= new ListDocumentsInput();
            if (input.Metadata != null)
            {
                throw new ArgumentException("Filter documents with metadata_{key}. The metadata query parameter is not a PandaDoc filter.", nameof(input));
            }

            if (status != null && input.Status != null && input.Status.Value != PandaDocListStatus.For(status.Value))
            {
                throw new ArgumentException("Set the status once: either the status argument or ListDocumentsInput.Status, not two different values.", nameof(status));
            }

            var count = input.Count ?? Options.DocumentListPageSize;
            if (count < 1 || count > PandaDocClientOptions.DocumentListPageSizeLimit)
            {
                throw new ArgumentOutOfRangeException(nameof(input), count, "ListDocumentsInput.Count must be from 1 through " + PandaDocClientOptions.DocumentListPageSizeLimit + ".");
            }

            var startPage = input.Page ?? 1;
            var maxPages = Options.DocumentListMaxPages;
            if (startPage < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(input), startPage, "ListDocumentsInput.Page must be at least 1.");
            }

            if (maxPages < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(Options.DocumentListMaxPages), maxPages, "DocumentListMaxPages must be at least 1.");
            }

            if ((long)startPage > (long)int.MaxValue - maxPages)
            {
                throw new ArgumentOutOfRangeException(nameof(input), startPage, "ListDocumentsInput.Page leaves no room to finish this walk.");
            }

            var authorization = CaptureAuthorization();
            var frozen = FreezeList(input);
            frozen.OrderBy ??= StableListOrder;
            var frozenMetadata = FreezeMetadata(metadata);
            return WalkDocumentsAsync(frozen, frozenMetadata, status, authorization, startPage, count, maxPages, cancellationToken);
        }

        /// <summary>Order for a document walk whose caller set none: creation time does not change, so a status change cannot move a row between pages.</summary>
        internal const DocumentOrderingFieldsEnum StableListOrder = DocumentOrderingFieldsEnum.DateCreated;

        private async IAsyncEnumerable<DocumentListItem> WalkDocumentsAsync(ListDocumentsInput input, IReadOnlyDictionary<string, string>? metadata, DocumentStatusEnum? status, string? authorization, int startPage, int count, int maxPages, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var page = startPage;
            for (var fetched = 0; fetched < maxPages; fetched++, page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DocumentListResponse output;
                using (var pin = PinAuthorization(authorization))
                {
                    output = await FetchDocumentPageAsync(input, metadata, status, page, count, cancellationToken).ConfigureAwait(false);
                }

                var rows = 0;
                foreach (var item in output.Results!) // ParseDocumentList never returns null results
                {
                    rows++;
                    if (item == null || (!string.IsNullOrEmpty(item.Id) && !seen.Add(item.Id)))
                    {
                        continue;
                    }

                    yield return item;
                }

                if (rows < count)
                {
                    yield break;
                }
            }

            throw new PandaDocPageLimitException(
                "PandaDoc stopped after " + maxPages + " full pages of " + count + ". Set ListDocumentsInput.Page to ResumePage and call again, or narrow the query.", page);
        }

        /// <summary>
        /// Walks documents modified since <paramref name="modifiedSince"/>, one page at a time.
        /// The query starts <see cref="PandaDocClientOptions.SyncOverlap"/> earlier so a row that changed during the previous walk is seen again.
        /// Pages are read in <c>date_modified</c> order and the lower bound moves forward after each full page, so rows that change mid-walk do not shift others out of view.
        /// On <see cref="PandaDocPageLimitException"/>, call again with <see cref="PandaDocPageLimitException.ModifiedSince"/> and <see cref="PandaDocPageLimitException.ResumePage"/>.
        /// A finished walk means the caller can advance its stored cursor to the time the walk started. Rows are unique by id inside one walk and can repeat across walks.
        /// Deletions never appear: PandaDoc leaves deleted documents out of this list. Track them with the <c>document_deleted</c> webhook
        /// (<see cref="PandaDocWebhooks.TrackingTriggers"/> includes it), or with a separate <see cref="EnumerateDocumentsAsync"/> walk with
        /// <see cref="ListDocumentsInput.Deleted"/> set to true.
        /// Arguments are checked when this is called, before the first page.
        /// </summary>
        public IAsyncEnumerable<DocumentListItem> EnumerateDocumentChangesAsync(DateTimeOffset modifiedSince, int startPage = 1, IReadOnlyDictionary<string, string>? metadata = null, DocumentStatusEnum? status = null, CancellationToken cancellationToken = default)
        {
            if (startPage < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(startPage), startPage, "startPage must be at least 1.");
            }

            var frozenMetadata = FreezeMetadata(metadata);
            var count = Options.DocumentListPageSize;
            var maxPages = Options.DocumentListMaxPages;
            if (count < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(Options.DocumentListPageSize), count, "DocumentListPageSize must be at least 1.");
            }

            if (maxPages < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(Options.DocumentListMaxPages), maxPages, "DocumentListMaxPages must be at least 1.");
            }

            if ((long)startPage > (long)int.MaxValue - maxPages)
            {
                throw new ArgumentOutOfRangeException(nameof(startPage), startPage, "startPage leaves no room to finish this walk.");
            }

            var from = PandaDocTime.SubtractOverlap(modifiedSince, Options.SyncOverlap);
            var authorization = CaptureAuthorization();
            return WalkDocumentChangesAsync(modifiedSince, from, startPage, frozenMetadata, status, authorization, count, maxPages, cancellationToken);
        }

        private async IAsyncEnumerable<DocumentListItem> WalkDocumentChangesAsync(DateTimeOffset modifiedSince, DateTimeOffset from, int startPage, IReadOnlyDictionary<string, string>? frozenMetadata, DocumentStatusEnum? status, string? authorization, int count, int maxPages, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            // Keyset walk in date_modified order: after each full page the lower bound moves up to the last row's time, so a row
            // that leaves the filter or changes mid-walk cannot shift a later row past an offset.
            // modified_from goes on the wire to the whole second, and PandaDoc includes that second (>=). So the next bound is the last
            // row's time floored to its second: every unseen row is at or after that time, and rows sharing the second are fetched again and dropped by id.
            // The bound moves only when its wire value moves; a full page still inside the same second steps by offset instead.
            var cursor = from;
            var page = startPage;
            var fetched = 0;
            while (fetched < maxPages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fetched++;
                var input = new ListDocumentsInput { ModifiedFrom = cursor, OrderBy = DocumentOrderingFieldsEnum.DateModified };
                DocumentListResponse output;
                using (var pin = PinAuthorization(authorization))
                {
                    output = await FetchDocumentPageAsync(input, frozenMetadata, status, page, count, cancellationToken).ConfigureAwait(false);
                }

                var rows = 0;
                DateTimeOffset? latest = null;
                foreach (var item in output.Results!) // ParseDocumentList never returns null results
                {
                    rows++;
                    if (item != null && PandaDocTime.TryParse(item.DateModified, out var modified) && (latest == null || modified > latest))
                    {
                        latest = modified;
                    }

                    if (item == null || string.IsNullOrEmpty(item.Id) || !seen.Add(item.Id))
                    {
                        continue;
                    }

                    yield return item;
                }

                if (rows < count)
                {
                    yield break;
                }

                var next = latest == null ? cursor : PandaDocTime.FloorToSecond(latest.Value);
                if (next > PandaDocTime.FloorToSecond(cursor))
                {
                    cursor = next;
                    page = 1;
                }
                else
                {
                    // A full page with no newer second on the wire: step by offset within this bound.
                    page = checked(page + 1);
                }
            }

            // Resuming with ModifiedSince subtracts SyncOverlap again, so hand back the bound plus that overlap.
            var resumeSince = cursor == from ? modifiedSince : cursor + Options.SyncOverlap;
            throw new PandaDocPageLimitException(resumeSince, page);
        }

        private async Task<DocumentListResponse> FetchDocumentPageAsync(ListDocumentsInput input, IReadOnlyDictionary<string, string>? metadata, DocumentStatusEnum? status, int page, int count, CancellationToken cancellationToken)
        {
            if (input.Metadata != null)
            {
                throw new ArgumentException("Filter documents with metadata_{key}. The metadata query parameter is not a PandaDoc filter.", nameof(input));
            }

            var url = BuildDocumentListUrl(input, metadata, status, page, count);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            HttpResponseMessage sent;
            using (PandaDocCall.Enter("GET", "/public/v1/documents"))
            {
                sent = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }

            using var response = sent;
            var body = response.Content == null ? "" : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var failure = new PandaDocApiException("PandaDoc document list failed.", (int)response.StatusCode, body, HeaderMap(response), null);
                PandaDocOutcome.NoteMethod(failure, "GET");
                throw failure;
            }

            return ParseDocumentList(response, body);
        }

        /// <summary>
        /// Settings for the hand-written document list read. <see cref="JsonSerializer.Create(JsonSerializerSettings)"/> ignores
        /// <see cref="JsonConvert.DefaultSettings"/>, so a host's global strict or type-name settings cannot change this read.
        /// Date strings stay as sent, which is what <see cref="PandaDocTime.TryParse"/> reads.
        /// </summary>
        private static readonly JsonSerializerSettings DocumentListSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            CheckAdditionalContent = true
        };

        /// <summary>
        /// Reads a 2xx document list body. A blank body, or one without <c>results</c>, throws <see cref="PandaDocApiException"/>
        /// (sent, GET, not a success) instead of reading as an empty page that would end a walk as complete.
        /// A body that is not JSON throws the same sent GET failure, with the <see cref="JsonException"/> as the inner exception.
        /// Neither message includes the body.
        /// </summary>
        internal static DocumentListResponse ParseDocumentList(HttpResponseMessage response, string body)
        {
            DocumentListResponse? list = null;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var reader = new JsonTextReader(new StringReader(body));
                    list = JsonSerializer.Create(DocumentListSettings).Deserialize<DocumentListResponse>(reader);
                }
                catch (JsonException ex)
                {
                    // The body is left out of the message and Response: it can carry document data.
                    var invalid = new PandaDocApiException("PandaDoc answered the document list with a body that is not valid JSON.", (int)response.StatusCode, null, HeaderMap(response), ex);
                    PandaDocOutcome.NoteMethod(invalid, "GET");
                    throw invalid;
                }
            }

            if (list?.Results == null)
            {
                // The body is left out of the message and Response: it can carry document data.
                var failure = new PandaDocApiException(
                    string.IsNullOrWhiteSpace(body) ? "PandaDoc answered the document list with an empty body." : "PandaDoc answered the document list without results.",
                    (int)response.StatusCode, null, HeaderMap(response), null);
                PandaDocOutcome.NoteMethod(failure, "GET");
                throw failure;
            }

            return list;
        }

        /// <summary>Characters that would split or end a query pair, so a metadata key holding one is not a single query token.</summary>
        private static readonly char[] MetadataKeyBreakers = { '&', '=', '?', '#', ' ', '\n', '\r' };

        private static void RequireMetadataKey(string? key, string paramName)
        {
            if (string.IsNullOrWhiteSpace(key) || key.IndexOfAny(MetadataKeyBreakers) >= 0)
            {
                throw new ArgumentException("A metadata key must be a single query token.", paramName);
            }
        }

        private string BuildDocumentListUrl(ListDocumentsInput input, IReadOnlyDictionary<string, string>? metadata, DocumentStatusEnum? status, int page, int count)
        {
            var url = new StringBuilder(_retrieveDocumentsDetails.BaseUrl);
            url.Append("public/v1/documents?");
            Append(url, "template_id", input.TemplateId);
            Append(url, "form_id", input.FormId);
            Append(url, "folder_uuid", input.FolderUuid);
            Append(url, "contact_id", input.ContactId);
            Append(url, "count", count.ToString(CultureInfo.InvariantCulture));
            Append(url, "page", page.ToString(CultureInfo.InvariantCulture));
            if (input.OrderBy != null)
            {
                Append(url, "order_by", OrderWire(input.OrderBy.Value));
            }

            AppendTime(url, "created_from", input.CreatedFrom);
            AppendTime(url, "created_to", input.CreatedTo);
            if (input.Deleted != null)
            {
                Append(url, "deleted", input.Deleted.Value ? "true" : "false");
            }

            Append(url, "id", input.Id);
            AppendTime(url, "completed_from", input.CompletedFrom);
            AppendTime(url, "completed_to", input.CompletedTo);
            Append(url, "membership_id", input.MembershipId);
            if (metadata != null)
            {
                foreach (var pair in metadata)
                {
                    RequireMetadataKey(pair.Key, nameof(metadata));
                    Append(url, "metadata_" + pair.Key, pair.Value ?? "");
                }
            }

            AppendTime(url, "modified_from", input.ModifiedFrom);
            AppendTime(url, "modified_to", input.ModifiedTo);
            Append(url, "q", input.Q);
            var filter = status == null ? input.Status : PandaDocListStatus.For(status.Value);
            if (filter != null)
            {
                Append(url, "status", ((int)filter.Value).ToString(CultureInfo.InvariantCulture));
            }

            if (input.StatusNe != null)
            {
                Append(url, "status__ne", ((int)input.StatusNe.Value).ToString(CultureInfo.InvariantCulture));
            }

            Append(url, "tag", input.Tag);
            if (url[url.Length - 1] == '?' || url[url.Length - 1] == '&')
            {
                url.Length--;
            }

            return url.ToString();
        }

        private static ListDocumentsInput FreezeList(ListDocumentsInput input)
        {
            return new ListDocumentsInput
            {
                TemplateId = input.TemplateId,
                FormId = input.FormId,
                FolderUuid = input.FolderUuid,
                ContactId = input.ContactId,
                OrderBy = input.OrderBy,
                CreatedFrom = input.CreatedFrom,
                CreatedTo = input.CreatedTo,
                Deleted = input.Deleted,
                Id = input.Id,
                CompletedFrom = input.CompletedFrom,
                CompletedTo = input.CompletedTo,
                MembershipId = input.MembershipId,
                ModifiedFrom = input.ModifiedFrom,
                ModifiedTo = input.ModifiedTo,
                Q = input.Q,
                Status = input.Status,
                StatusNe = input.StatusNe,
                Tag = input.Tag
            };
        }

        /// <summary>Copies the metadata filter and checks every key with <see cref="RequireMetadataKey"/>, so a bad key throws when the walk is created.</summary>
        private static IReadOnlyDictionary<string, string>? FreezeMetadata(IReadOnlyDictionary<string, string>? metadata)
        {
            if (metadata == null)
            {
                return null;
            }

            var copy = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
            foreach (var pair in metadata)
            {
                RequireMetadataKey(pair.Key, nameof(metadata));
                copy[pair.Key] = pair.Value;
            }

            return copy;
        }

        private static void AppendTime(StringBuilder url, string name, DateTimeOffset? value)
        {
            if (value == null)
            {
                return;
            }

            Append(url, name, PandaDocTime.Query(value.Value));
        }

        private static void Append(StringBuilder url, string name, string? value)
        {
            if (value == null)
            {
                return;
            }

            if (url[url.Length - 1] != '?')
            {
                url.Append('&');
            }

            url.Append(Uri.EscapeDataString(name));
            url.Append('=');
            url.Append(Uri.EscapeDataString(value));
        }

        private static string OrderWire(DocumentOrderingFieldsEnum value)
        {
            var name = value.ToString();
            var field = typeof(DocumentOrderingFieldsEnum).GetField(name);
            var member = field?.GetCustomAttribute<System.Runtime.Serialization.EnumMemberAttribute>();
            return string.IsNullOrEmpty(member?.Value) ? name : member!.Value;
        }

    }

}
