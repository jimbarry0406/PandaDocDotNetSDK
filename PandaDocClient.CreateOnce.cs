using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace PandaDocDotNetSDK
{

    public partial class PandaDocClient
    {

        private static readonly object FlightLock = new object();

        private static readonly Dictionary<string, PandaDocSingleFlight<DocumentCreateResponse>> Flights = new Dictionary<string, PandaDocSingleFlight<DocumentCreateResponse>>(StringComparer.Ordinal);

        public Task<DocumentCreateResponse> CreateDocumentOnceAsync(CreateDocumentInput input, string token, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            // Every field the work reads is copied here, before the first await: a caller that reuses one input for its next call
            // must not change what this token's flight sends, and the request checked is the request sent.
            var body = input.Body;
            if (body == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            if (!IsRequestToken(token))
            {
                throw new ArgumentException("token must be 8 to 128 letters, digits, underscores, or hyphens.", nameof(token));
            }

            RejectForeignRequestId(body.Metadata, token);
            var request = new CreateDocumentInput
            {
                Body = CopyBody(body, token, _createDocuments.JsonSerializerSettings),
                EditorVer = input.EditorVer,
                UseFormFieldProperties = input.UseFormFieldProperties
            };
            return ShareCreateAsync(token, cancellationToken, (authorization, flight) => CreateOrFindAsync(request, token, authorization, flight));
        }

        /// <summary>
        /// Creates one document from a file for this token. The stream must be readable and seekable so a rejected upload can be sent again.
        /// A second call with the same token joins the first, including a template create that used that token.
        /// </summary>
        public Task<DocumentCreateResponse> CreateDocumentFromUploadOnceAsync(CreateDocumentFromUploadInput input, string token, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            // Copied before the first await, as in CreateDocumentOnceAsync. FileParameter is immutable, so its reference is the snapshot.
            var file = input.File;
            RequireUpload(file, token);
            var data = input.Data;
            RejectForeignRequestId(data?.Metadata, token);
            var request = new CreateDocumentFromUploadInput
            {
                EditorVer = input.EditorVer,
                UseFormFieldProperties = input.UseFormFieldProperties,
                File = file,
                Data = CopyUpload(data, token)
            };
            var gate = PandaDocUploadFile.Gate(file.Data);
            return ShareCreateAsync(token, cancellationToken, (authorization, flight) => UploadOrFindAsync(request, gate, token, authorization, flight));
        }

        /// <summary>
        /// Creates one document from a markdown file for this token. The stream must be readable and seekable.
        /// A second call with the same token joins the first.
        /// </summary>
        public Task<DocumentCreateResponse> CreateDocumentFromMarkdownUploadOnceAsync(CreateDocumentFromMarkdownUploadInput input, string token, CancellationToken cancellationToken = default)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            // Copied before the first await, as in CreateDocumentOnceAsync.
            var file = input.File;
            RequireUpload(file, token);
            var data = input.Data;
            RejectForeignRequestId(data?.Metadata, token);
            var request = new CreateDocumentFromMarkdownUploadInput
            {
                File = file,
                Data = CopyMarkdown(data, token)
            };
            var gate = PandaDocUploadFile.Gate(file.Data);
            return ShareCreateAsync(token, cancellationToken, (authorization, flight) => MarkdownOrFindAsync(request, gate, token, authorization, flight));
        }

        private Task<DocumentCreateResponse> ShareCreateAsync(string token, CancellationToken cancellationToken, Func<string?, PandaDocFlightWork, Task<DocumentCreateResponse>> work)
        {
            var authorization = CaptureAuthorization();
            if (!TryOnceCredential(authorization, out var credential, out var refused))
            {
                return Task.FromException<DocumentCreateResponse>(refused);
            }

            var key = credential + "\n" + token;
            return PandaDocSingleFlight.ShareWorkAsync(FlightLock, Flights, key, cancellationToken, flight => work(authorization, flight));
        }

        /// <summary>
        /// The per-credential key the once-methods share flights and holds on (<see cref="PandaDocRateGate.Tenant"/>), never the quota owner:
        /// two workspaces with one quota owner must not join each other's create or replay each other's hold. A client with no identifiable credential would share the anonymous key with
        /// every other such client in the process, and could join another tenant's flight or replay its hold, so it is refused before any HTTP.
        /// </summary>
        private bool TryOnceCredential(string? authorization, out string credential, out Exception refused)
        {
            credential = OnceKey(authorization);
            if (string.IsNullOrEmpty(credential) || string.Equals(credential, PandaDocRateGate.AnonymousCredential, StringComparison.Ordinal))
            {
                refused = new PandaDocRejectedException(
                    "PandaDoc once-methods need an API key, OAuth credential, or Authorization header on the client before the call, so the call is not shared with another tenant. Nothing was sent.");
                return false;
            }

            refused = null!;
            return true;
        }

        /// <summary>The per-credential key for this call's authorization: the credential id, else a hash of the Authorization header.</summary>
        private string OnceKey(string? authorization)
        {
            using var probe = new HttpRequestMessage(HttpMethod.Get, "https://api.pandadoc.com/public/v1/documents");
            Stamp(probe, authorization);
            return PandaDocRateGate.Tenant(probe);
        }

        /// <summary>Thrown by once-work whose callers all left before its send point. Nothing was sent.</summary>
        private static PandaDocCanceledException NotSent(PandaDocFlightWork flight)
        {
            return new PandaDocCanceledException("The PandaDoc call was cancelled before the shared request was sent.", false, null, flight.Token);
        }

        private PandaDocHoldLease CreateHolds(string? authorization)
        {
            // Keep the create answer's text on a PandaDocApiException, so a 2xx body the client cannot read still yields the new document's id (RecoverCreated).
            // Only ever set to true; create answers are small.
            _createDocuments.ReadResponseAsString = true;
            var lease = PandaDocHoldMap.Acquire(PandaDocSharedLease.CreateScope, OnceKey(authorization));
            try
            {
                lease.Map.UseLimits(Options.CreateHoldCapacity, Options.CreateHoldFor, Options.CreateRememberCapacity);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        // request: the caller's input as copied at entry, with the token in its metadata. Never the caller's object.
        private async Task<DocumentCreateResponse> CreateOrFindAsync(CreateDocumentInput request, string token, string? authorization, PandaDocFlightWork flight)
        {
            using var pin = PinAuthorization(authorization);
            var cancellationToken = flight.Token;
            // One leased map for the whole operation: the lookup can outlast the idle eviction, and the hold must land on the shared map.
            using var lease = CreateHolds(authorization);
            var holds = lease.Map;
            var found = await FindOrHoldAsync(token, holds, cancellationToken).ConfigureAwait(false);
            if (found != null)
            {
                return found;
            }

            try
            {
                if (!flight.MarkSent())
                {
                    throw NotSent(flight);
                }

                var created = await CreateDocumentAsync(request, cancellationToken).ConfigureAwait(false);
                // Remember the document so a quick repeat does not depend on the eventually consistent metadata search.
                holds.Remember(token, created);
                return created;
            }
            catch (Exception ex) when (IsUncertainCreate(ex))
            {
                // PandaDoc created the document and named it in a body the generated client refused: that is the answer, not a failure.
                var recovered = HoldOrRemember(holds, token, ex);
                if (recovered != null)
                {
                    return recovered;
                }

                throw;
            }
            catch
            {
                holds.Release(token);
                throw;
            }
        }

        // snapshot: the caller's input as copied at entry, never the caller's object. gate: its stream's upload gate, taken at entry so nothing throws after the reservation.
        private async Task<DocumentCreateResponse> UploadOrFindAsync(CreateDocumentFromUploadInput snapshot, SemaphoreSlim gate, string token, string? authorization, PandaDocFlightWork flight)
        {
            using var pin = PinAuthorization(authorization);
            var cancellationToken = flight.Token;
            using var lease = CreateHolds(authorization);
            var holds = lease.Map;
            var found = await FindOrHoldAsync(token, holds, cancellationToken).ConfigureAwait(false);
            if (found != null)
            {
                return found;
            }

            // Nothing that can throw sits between the reservation and this try, so a failure always releases the token.
            var locked = false;
            try
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                locked = true;
                Rewind(snapshot.File);
                var request = new CreateDocumentFromUploadInput
                {
                    EditorVer = snapshot.EditorVer,
                    UseFormFieldProperties = snapshot.UseFormFieldProperties,
                    File = PandaDocUploadFile.Detach(snapshot.File),
                    Data = snapshot.Data
                };
                if (!flight.MarkSent())
                {
                    throw NotSent(flight);
                }

                var created = await CreateDocumentFromUploadAsync(request, cancellationToken).ConfigureAwait(false);
                // Remember the document so a quick repeat does not depend on the eventually consistent metadata search.
                holds.Remember(token, created);
                return created;
            }
            catch (Exception ex) when (IsUncertainCreate(ex))
            {
                // PandaDoc created the document and named it in a body the generated client refused: that is the answer, not a failure.
                var recovered = HoldOrRemember(holds, token, ex);
                if (recovered != null)
                {
                    return recovered;
                }

                throw;
            }
            catch
            {
                holds.Release(token);
                throw;
            }
            finally
            {
                if (locked)
                {
                    gate.Release();
                }
            }
        }

        // snapshot: the caller's input as copied at entry, never the caller's object. gate: its stream's upload gate, taken at entry so nothing throws after the reservation.
        private async Task<DocumentCreateResponse> MarkdownOrFindAsync(CreateDocumentFromMarkdownUploadInput snapshot, SemaphoreSlim gate, string token, string? authorization, PandaDocFlightWork flight)
        {
            using var pin = PinAuthorization(authorization);
            var cancellationToken = flight.Token;
            using var lease = CreateHolds(authorization);
            var holds = lease.Map;
            var found = await FindOrHoldAsync(token, holds, cancellationToken).ConfigureAwait(false);
            if (found != null)
            {
                return found;
            }

            // Nothing that can throw sits between the reservation and this try, so a failure always releases the token.
            var locked = false;
            try
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                locked = true;
                Rewind(snapshot.File);
                var request = new CreateDocumentFromMarkdownUploadInput
                {
                    File = PandaDocUploadFile.Detach(snapshot.File),
                    Data = snapshot.Data
                };
                if (!flight.MarkSent())
                {
                    throw NotSent(flight);
                }

                var created = await CreateDocumentFromMarkdownUploadAsync(request, cancellationToken).ConfigureAwait(false);
                // Remember the document so a quick repeat does not depend on the eventually consistent metadata search.
                holds.Remember(token, created);
                return created;
            }
            catch (Exception ex) when (IsUncertainCreate(ex))
            {
                // PandaDoc created the document and named it in a body the generated client refused: that is the answer, not a failure.
                var recovered = HoldOrRemember(holds, token, ex);
                if (recovered != null)
                {
                    return recovered;
                }

                throw;
            }
            catch
            {
                holds.Release(token);
                throw;
            }
            finally
            {
                if (locked)
                {
                    gate.Release();
                }
            }
        }

        private async Task<DocumentCreateResponse?> FindOrHoldAsync(string token, PandaDocHoldMap holds, CancellationToken cancellationToken)
        {
            if (holds.TryRecall<DocumentCreateResponse>(token, out var remembered))
            {
                return remembered;
            }

            // A token the map already knows is answered from it below. Otherwise a full map refuses now, before the lookup spends a list call on a create it could not reserve.
            if (!holds.HasRoomFor(token))
            {
                throw CreateBusy(holds);
            }

            var found = await FindByRequestTokenAsync(token, cancellationToken).ConfigureAwait(false);
            if (found != null)
            {
                // Found, not created here: PandaDoc already lists it, so it is remembered as a droppable shortcut that takes no room from creates.
                holds.RememberFound(token, found);
                return found;
            }

            var reserved = holds.TryReserve<DocumentCreateResponse>(token, out var replay, out var recalled);
            switch (reserved)
            {
                case PandaDocHoldReserve.Replay:
                    throw replay!;
                case PandaDocHoldReserve.Remembered when recalled != null:
                    // Remembered by another call while this one looked the token up.
                    return recalled;
                case PandaDocHoldReserve.InProgress:
                case PandaDocHoldReserve.Remembered:
                    throw PandaDocHoldMap.InProgress();
                case PandaDocHoldReserve.Full:
                    throw CreateBusy(holds);
                default:
                    return null;
            }
        }

        /// <summary>
        /// Temporary: room returns as reservations finish and holds and remembered creates expire. Nothing was sent, so it is busy, not refused.
        /// RetryAfter is when the limit that is full frees a slot, so a retry does not spend another lookup before there is room.
        /// </summary>
        private PandaDocBusyException CreateBusy(PandaDocHoldMap holds)
        {
            return new PandaDocBusyException(holds.RoomIn(Options.BusyRetryAfter), "PandaDoc create hold capacity is full. Nothing was sent; retry later with the same token.");
        }

        private async Task<DocumentCreateResponse?> FindByRequestTokenAsync(string token, CancellationToken cancellationToken)
        {
            var url = _retrieveDocumentsDetails.BaseUrl + "public/v1/documents?metadata_sdk_request_id=" + Uri.EscapeDataString(token) + "&count=2";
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
                var failure = new PandaDocApiException("PandaDoc document lookup failed.", (int)response.StatusCode, body, HeaderMap(response), null);
                // A read: a server error on the lookup, before any create, stays retryable.
                PandaDocOutcome.NoteMethod(failure, "GET");
                throw failure;
            }

            if (!HasResultList(body))
            {
                // A 2xx with no result list is not "no document": the create may exist. Creating now could make a second one.
                var unreadable = new PandaDocApiException("PandaDoc document lookup answered without a result list.", (int)response.StatusCode, body, HeaderMap(response), null);
                PandaDocOutcome.NoteMethod(unreadable, "GET");
                throw unreadable;
            }

            var list = ParseDocumentList(response, body);
            var matches = new List<DocumentListItem>();
            if (list.Results != null)
            {
                foreach (var item in list.Results)
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.Id))
                    {
                        matches.Add(item);
                    }
                }
            }

            if (matches.Count == 0)
            {
                return null;
            }

            if (matches.Count > 1)
            {
                throw new PandaDocRejectedException("PandaDoc found more than one document for sdk_request_id.");
            }

            var match = matches[0];
            return new DocumentCreateResponse
            {
                Id = match.Id,
                Name = match.Name,
                DateCreated = match.DateCreated,
                DateModified = match.DateModified,
                ExpirationDate = match.ExpirationDate,
                Version = match.Version,
                Status = PandaDocStatuses.Parse(match.Status)
            };
        }

        /// <summary>True when <paramref name="body"/> is a JSON object whose <c>results</c> is an array (possibly empty).</summary>
        private static bool HasResultList(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return false;
            }

            try
            {
                return Newtonsoft.Json.Linq.JToken.Parse(body) is Newtonsoft.Json.Linq.JObject root
                    && root["results"] is Newtonsoft.Json.Linq.JArray;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// True when a failed create may have happened and its token must be held. Marks an HTTP failure as a write either way,
        /// so <see cref="PandaDocOutcome.IsRetryable"/> is false for a server error on it.
        /// </summary>
        private static bool IsUncertainCreate(Exception exception)
        {
            if (exception is PandaDocApiException)
            {
                PandaDocOutcome.MarkNonIdempotentWrite(exception);
            }

            return PandaDocHoldMap.IsUncertain(exception);
        }

        /// <summary>
        /// Holds an uncertain create, or, when PandaDoc answered 2xx with a body the generated client could not read but that names the new document,
        /// remembers that document so a repeat with this token returns it instead of creating another.
        /// Returns the recovered document, which the once-method returns to its caller; null when the create was held.
        /// </summary>
        private static DocumentCreateResponse? HoldOrRemember(PandaDocHoldMap holds, string token, Exception exception)
        {
            var created = exception is PandaDocApiException api ? RecoverCreated(api) : null;
            if (created != null)
            {
                holds.Remember(token, created);
                return created;
            }

            holds.Hold(token, exception);
            return null;
        }

        /// <summary>The created document's id and plain fields from a 2xx body the generated client refused, or null when it names no id.</summary>
        internal static DocumentCreateResponse? RecoverCreated(PandaDocApiException api)
        {
            if (!PandaDocHoldMap.IsSuccessStatus(api.StatusCode) || string.IsNullOrWhiteSpace(api.Response))
            {
                return null;
            }

            RecoveredCreate? parsed;
            try
            {
                parsed = JsonConvert.DeserializeObject<RecoveredCreate>(api.Response, RecoverSettings);
            }
            catch (JsonException)
            {
                return null;
            }

            if (parsed == null || string.IsNullOrWhiteSpace(parsed.Id))
            {
                return null;
            }

            return new DocumentCreateResponse
            {
                Id = parsed.Id,
                Name = parsed.Name,
                Uuid = parsed.Uuid,
                DateCreated = parsed.DateCreated,
                DateModified = parsed.DateModified,
                ExpirationDate = parsed.ExpirationDate,
                Version = parsed.Version,
                // An unknown status reads as null rather than failing again.
                Status = PandaDocStatuses.Parse(parsed.Status)
            };
        }

        private static readonly JsonSerializerSettings RecoverSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            MissingMemberHandling = MissingMemberHandling.Ignore
        };

        /// <summary>The fields of a create answer read as plain strings, so an unknown enum value cannot fail the read.</summary>
        private sealed class RecoveredCreate
        {

            [JsonProperty("id")]
            public string? Id { get; set; }

            [JsonProperty("name")]
            public string? Name { get; set; }

            [JsonProperty("uuid")]
            public string? Uuid { get; set; }

            [JsonProperty("status")]
            public string? Status { get; set; }

            [JsonProperty("date_created")]
            public string? DateCreated { get; set; }

            [JsonProperty("date_modified")]
            public string? DateModified { get; set; }

            [JsonProperty("expiration_date")]
            public string? ExpirationDate { get; set; }

            [JsonProperty("version")]
            public string? Version { get; set; }

        }

        private static bool IsRequestToken(string? token)
        {
            if (string.IsNullOrEmpty(token) || token.Length < 8 || token.Length > 128)
            {
                return false;
            }

            foreach (var character in token)
            {
                if (character is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-')
                {
                    continue;
                }

                return false;
            }

            return true;
        }

        private static void RejectForeignRequestId(IDictionary<string, object>? metadata, string token)
        {
            if (metadata == null)
            {
                return;
            }

            foreach (var pair in metadata)
            {
                if (pair.Key == null || !pair.Key.Equals("sdk_request_id", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = pair.Value as string ?? Convert.ToString(pair.Value, CultureInfo.InvariantCulture);
                if (!string.Equals(text, token, StringComparison.Ordinal))
                {
                    throw new ArgumentException("sdk_request_id does not match the request token.", nameof(token));
                }
            }
        }

        private static void RequireUpload(FileParameter? file, string token)
        {
            if (!IsRequestToken(token))
            {
                throw new ArgumentException("token must be 8 to 128 letters, digits, underscores, or hyphens.", nameof(token));
            }

            PandaDocUploadFile.Require(file);
        }

        private static void Rewind(FileParameter file)
        {
            file.Data.Position = 0;
        }

        private DocumentCreateByPdfRequest CopyUpload(DocumentCreateByPdfRequest? body, string token)
        {
            var copy = body == null
                ? new DocumentCreateByPdfRequest()
                : JsonConvert.DeserializeObject<DocumentCreateByPdfRequest>(JsonConvert.SerializeObject(body, _createDocuments.JsonSerializerSettings), _createDocuments.JsonSerializerSettings);
            if (copy == null)
            {
                throw new PandaDocRejectedException("PandaDoc could not copy the create request.");
            }

            copy.Metadata = CopyMetadata(copy.Metadata, token);
            return copy;
        }

        private DocumentCreateByMarkdownRequest CopyMarkdown(DocumentCreateByMarkdownRequest? body, string token)
        {
            var copy = body == null
                ? new DocumentCreateByMarkdownRequest()
                : JsonConvert.DeserializeObject<DocumentCreateByMarkdownRequest>(JsonConvert.SerializeObject(body, _createDocuments.JsonSerializerSettings), _createDocuments.JsonSerializerSettings);
            if (copy == null)
            {
                throw new PandaDocRejectedException("PandaDoc could not copy the create request.");
            }

            copy.Metadata = CopyMetadata(copy.Metadata, token);
            return copy;
        }

        private static IDictionary<string, object> CopyMetadata(IDictionary<string, object>? source, string token)
        {
            var metadata = new Dictionary<string, object>(StringComparer.Ordinal);
            if (source != null)
            {
                foreach (var pair in source)
                {
                    var key = pair.Key;
                    if (string.IsNullOrEmpty(key) || key.Equals("sdk_request_id", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    metadata[key] = pair.Value;
                }
            }

            metadata["sdk_request_id"] = token;
            return metadata;
        }

        private static DocumentCreateRequest CopyBody(DocumentCreateRequest body, string token, JsonSerializerSettings settings)
        {
            var copy = JsonConvert.DeserializeObject<DocumentCreateRequest>(JsonConvert.SerializeObject(body, settings), settings);
            if (copy == null)
            {
                throw new PandaDocRejectedException("PandaDoc could not copy the create request.");
            }

            copy.Metadata = CopyMetadata(copy.Metadata, token);
            return copy;
        }

        private static Dictionary<string, IEnumerable<string>> HeaderMap(HttpResponseMessage response)
        {
            var headers = new Dictionary<string, IEnumerable<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
            {
                headers[header.Key] = CopyHeaderValues(header.Value);
            }

            if (response.Content != null)
            {
                foreach (var header in response.Content.Headers)
                {
                    headers[header.Key] = CopyHeaderValues(header.Value);
                }
            }

            return headers;
        }

        private static string[] CopyHeaderValues(IEnumerable<string> values)
        {
            var copy = new List<string>();
            foreach (var value in values)
            {
                copy.Add(value);
            }

            return copy.ToArray();
        }

    }

}
