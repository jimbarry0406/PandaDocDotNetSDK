using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Document calls on one connected workspace, by <see cref="PandaDocDocumentRef"/>. <see cref="PandaDocWorkspaces.For(string)"/> returns this.
    /// For any other generated call use <see cref="Client"/>: call <see cref="Ensure"/> and pass <see cref="PandaDocDocumentRef.DocumentId"/>.
    /// The registry owns the client. Do not dispose it; <see cref="PandaDocWorkspaces.Disconnect(string)"/> and <see cref="PandaDocWorkspaces.Dispose"/> close it.
    /// Inputs passed to these methods are never changed: when an input has no document id, a copy carries the ref's id.
    /// </summary>
    public sealed class PandaDocWorkspaceClient : IPandaDocWorkspaceFlow
    {

        private static readonly Func<object, object> ShallowCopy = (Func<object, object>)Delegate.CreateDelegate(
            typeof(Func<object, object>),
            typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!);

        private readonly HttpClient _http;

        private int _closed;

        internal PandaDocWorkspaceClient(PandaDocClient client, HttpClient http, string workspaceId, string name)
        {
            Client = client ?? throw new ArgumentNullException(nameof(client));
            _http = http ?? throw new ArgumentNullException(nameof(http));
            WorkspaceId = workspaceId;
            Name = name;
        }

        /// <summary>The PandaDoc workspace id.</summary>
        public string WorkspaceId { get; }

        /// <summary>The credential object this client's shared limits were leased for. The registry reuses the client only while it is still the live one.</summary>
        internal PandaDocCredential? BuiltFor { get; init; }

        /// <summary>This client's own in-flight requests, so the registry can close it once they finish. No cap of its own.</summary>
        internal PandaDocWorkspaceSlots Requests { get; init; } = new PandaDocWorkspaceSlots(0);

        /// <summary>True once the registry closed this client.</summary>
        internal bool IsClosed => Volatile.Read(ref _closed) != 0;

        /// <summary>The host's log label from the last connect. It is not sent.</summary>
        public string Name { get; internal set; }

        /// <summary>
        /// The underlying client for generated calls that take string ids. It sends with this workspace's credential and shares its caps.
        /// Do not dispose it.
        /// </summary>
        public PandaDocClient Client { get; }

        IPandaDocClient IPandaDocWorkspaceFlow.Client => Client;

        /// <summary>Throws <see cref="ArgumentException"/> before any HTTP when <paramref name="document"/> belongs to another workspace.</summary>
        public void Ensure(PandaDocDocumentRef document)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            if (!string.Equals(document.WorkspaceId, WorkspaceId, StringComparison.Ordinal))
            {
                throw new ArgumentException("PandaDoc document belongs to workspace " + document.WorkspaceId + " and this client is workspace " + WorkspaceId + ".");
            }
        }

        /// <summary>Creates a document once per <paramref name="token"/> and returns a ref in this workspace.</summary>
        public async Task<PandaDocCreatedDocument> CreateDocumentOnceAsync(CreateDocumentInput input, string token, CancellationToken cancellationToken = default)
        {
            var created = await Client.CreateDocumentOnceAsync(input, token, cancellationToken).ConfigureAwait(false);
            return CreatedInWorkspace(created);
        }

        /// <summary>Creates a document from an upload once per <paramref name="token"/> and returns a ref in this workspace.</summary>
        public async Task<PandaDocCreatedDocument> CreateDocumentFromUploadOnceAsync(CreateDocumentFromUploadInput input, string token, CancellationToken cancellationToken = default)
        {
            var created = await Client.CreateDocumentFromUploadOnceAsync(input, token, cancellationToken).ConfigureAwait(false);
            return CreatedInWorkspace(created);
        }

        /// <summary>Creates a document from a markdown upload once per <paramref name="token"/> and returns a ref in this workspace.</summary>
        public async Task<PandaDocCreatedDocument> CreateDocumentFromMarkdownUploadOnceAsync(CreateDocumentFromMarkdownUploadInput input, string token, CancellationToken cancellationToken = default)
        {
            var created = await Client.CreateDocumentFromMarkdownUploadOnceAsync(input, token, cancellationToken).ConfigureAwait(false);
            return CreatedInWorkspace(created);
        }

        /// <summary>Sends the document once. <paramref name="input"/> is not changed.</summary>
        public Task<PandaDocSendOnceResult> SendDocumentOnceAsync(PandaDocDocumentRef document, SendDocumentInput input, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            var bound = Bound(input, document, static item => item.DocumentId, static (item, id) => item.DocumentId = id);
            return Client.SendDocumentOnceAsync(bound, cancellationToken);
        }

        /// <summary>Sends one manual reminder. <paramref name="input"/> is not changed.</summary>
        public Task<DocumentSendManualReminderResponse> CreateManualReminderOnceAsync(PandaDocDocumentRef document, CreateManualReminderInput input, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            var bound = Bound(input, document, static item => item.DocumentId, static (item, id) => item.DocumentId = id);
            return Client.CreateManualReminderOnceAsync(bound, cancellationToken);
        }

        /// <summary>Reads the document's report view.</summary>
        public Task<PandaDocDocumentView> ReadDocumentViewAsync(PandaDocDocumentRef document, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            return Client.ReadDocumentViewAsync(document.DocumentId, cancellationToken);
        }

        /// <summary>Reads report views for documents in this workspace. Every ref is checked before HTTP.</summary>
        public IAsyncEnumerable<PandaDocDocumentView> EnrichDocumentsAsync(IReadOnlyList<PandaDocDocumentRef> documents, CancellationToken cancellationToken = default)
        {
            if (documents == null)
            {
                throw new ArgumentNullException(nameof(documents));
            }

            var ids = new string[documents.Count];
            for (var index = 0; index < documents.Count; index++)
            {
                var document = documents[index];
                if (document == null)
                {
                    throw new ArgumentException("A document ref is required.", nameof(documents));
                }

                Ensure(document);
                ids[index] = document.DocumentId;
            }

            return Client.EnrichDocumentsAsync(ids, cancellationToken);
        }

        /// <summary>Reads document details.</summary>
        public Task<DocumentDetailsResponse> DetailsDocumentAsync(PandaDocDocumentRef document, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            return Client.DetailsDocumentAsync(new DetailsDocumentInput { DocumentId = document.DocumentId }, cancellationToken);
        }

        /// <summary>Creates a recipient signing link.</summary>
        public Task<PandaDocSigningLink> CreateSigningLinkAsync(PandaDocDocumentRef document, string? recipientEmail, string? recipientId, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            return Client.CreateSigningLinkAsync(document.DocumentId, recipientEmail, recipientId, cancellationToken);
        }

        /// <summary>Polls until the document reaches <paramref name="target"/> or the deadline passes.</summary>
        public Task<DocumentStatusResponse> WaitUntilDocumentAsync(PandaDocDocumentRef document, DocumentStatusEnum target, TimeSpan deadline, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            return Client.WaitUntilDocumentAsync(document.DocumentId, target, deadline, cancellationToken);
        }

        /// <summary>Streams the document PDF. <paramref name="input"/> is not changed.</summary>
        public Task<PandaDocFile> DownloadDocumentStreamAsync(PandaDocDocumentRef document, DownloadDocumentInput input, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            var bound = Bound(input, document, static item => item.DocumentId, static (item, id) => item.DocumentId = id);
            return Client.DownloadDocumentStreamAsync(bound, cancellationToken);
        }

        /// <summary>Streams the protected document PDF. <paramref name="input"/> is not changed.</summary>
        public Task<PandaDocFile> DownloadProtectedDocumentStreamAsync(PandaDocDocumentRef document, DownloadProtectedDocumentInput input, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            var bound = Bound(input, document, static item => item.DocumentId, static (item, id) => item.DocumentId = id);
            return Client.DownloadProtectedDocumentStreamAsync(bound, cancellationToken);
        }

        /// <summary>Streams one document attachment. <paramref name="input"/> is not changed.</summary>
        public Task<PandaDocFile> DownloadDocumentAttachmentStreamAsync(PandaDocDocumentRef document, DownloadDocumentAttachmentInput input, CancellationToken cancellationToken = default)
        {
            Ensure(document);
            var bound = Bound(input, document, static item => item.DocumentId, static (item, id) => item.DocumentId = id);
            return Client.DownloadDocumentAttachmentStreamAsync(bound, cancellationToken);
        }

        /// <summary>Describes the client by workspace id and label.</summary>
        public override string ToString()
        {
            return "PandaDocWorkspaceClient(" + WorkspaceId + ", " + Name + ")";
        }

        /// <summary>Closes the HTTP client. Requests in flight on it are cancelled. Called by the registry only.</summary>
        internal void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            try
            {
                Client.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                _http.Dispose();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// The input to send for <paramref name="document"/>: the input itself when its id already matches, a shallow copy carrying the ref's id
        /// when its id is empty, or <see cref="ArgumentException"/> when it names a different document.
        /// </summary>
        private static T Bound<T>(T input, PandaDocDocumentRef document, Func<T, string?> read, Action<T, string> write)
            where T : class
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            var current = read(input);
            if (string.IsNullOrWhiteSpace(current))
            {
                var copy = (T)ShallowCopy(input);
                write(copy, document.DocumentId);
                return copy;
            }

            if (!string.Equals(current.Trim(), document.DocumentId, StringComparison.Ordinal))
            {
                throw new ArgumentException("PandaDoc input names document " + current.Trim() + " but the ref is document " + document.DocumentId + ".", nameof(input));
            }

            return input;
        }

        private PandaDocCreatedDocument CreatedInWorkspace(DocumentCreateResponse created)
        {
            if (created == null || string.IsNullOrWhiteSpace(created.Id))
            {
                throw new PandaDocRejectedException("PandaDoc create returned a document without an id.");
            }

            return new PandaDocCreatedDocument
            {
                Document = new PandaDocDocumentRef(WorkspaceId, created.Id),
                Response = created
            };
        }

    }

    /// <summary>What a workspace handler needs from the registry for one connected workspace.</summary>
    internal interface IPandaDocWorkspaceBinding
    {

        string WorkspaceId { get; }

        /// <summary>In-flight count shared by every client of this workspace.</summary>
        PandaDocWorkspaceSlots Slots { get; }

        /// <summary>True when an OAuth app is configured, so a bearer can be refreshed.</summary>
        bool CanRefresh { get; }

        /// <summary>The current credential and its generation. Throws <see cref="ObjectDisposedException"/> after disconnect or dispose.</summary>
        (PandaDocCredential Credential, int Generation) Pin();

        /// <summary>True while <paramref name="credential"/> at <paramref name="generation"/> is still the workspace's credential.</summary>
        bool Still(PandaDocCredential credential, int generation);

        /// <summary>Refreshes ahead of expiry when needed. A failure while the token is still valid is reported, not thrown.</summary>
        Task EnsureFreshAsync(PandaDocCredential credential, int generation, CancellationToken cancellationToken);

        /// <summary>Refreshes after a 401 for <paramref name="sentSecret"/>. True when the credential now holds a token to replay with.</summary>
        Task<bool> RefreshAfterUnauthorizedAsync(PandaDocCredential credential, int generation, string sentSecret, CancellationToken cancellationToken);

    }

    /// <summary>One workspace's in-flight count and retired flag, shared by every handler built for it.</summary>
    internal sealed class PandaDocWorkspaceSlots
    {

        private readonly object _gate = new object();

        private readonly int _cap;

        private int _inFlight;

        private volatile bool _retired;

        private System.Action? _onIdle;

        public PandaDocWorkspaceSlots(int cap)
        {
            _cap = cap < 0 ? 0 : cap;
        }

        public bool Retired => _retired;

        public int InFlight
        {
            get
            {
                lock (_gate)
                {
                    return _inFlight;
                }
            }
        }

        /// <summary>Takes a slot, or returns false at the workspace cap. Throws <see cref="ObjectDisposedException"/> once retired.</summary>
        public bool TryEnter()
        {
            lock (_gate)
            {
                if (_retired)
                {
                    throw new ObjectDisposedException(nameof(PandaDocWorkspaceClient));
                }

                if (_cap > 0 && _inFlight >= _cap)
                {
                    return false;
                }

                _inFlight++;
                return true;
            }
        }

        public void Release()
        {
            System.Action? idle = null;
            lock (_gate)
            {
                if (_inFlight > 0)
                {
                    _inFlight--;
                }

                if (_retired && _inFlight == 0)
                {
                    idle = _onIdle;
                    _onIdle = null;
                }
            }

            idle?.Invoke();
        }

        /// <summary>
        /// Refuses new requests. <paramref name="onIdle"/> runs once no request is in flight: now when none is,
        /// otherwise when the last held response is released.
        /// </summary>
        public void Retire(System.Action? onIdle = null)
        {
            var now = false;
            lock (_gate)
            {
                _retired = true;
                if (onIdle != null)
                {
                    if (_inFlight == 0)
                    {
                        now = true;
                    }
                    else
                    {
                        _onIdle += onIdle;
                    }
                }
            }

            if (now)
            {
                onIdle!();
            }
        }

    }

    /// <summary>
    /// Applies the workspace credential at send time, refreshes a bearer ahead of expiry, and on a 401 refreshes once and replays once.
    /// Only a bearer with an OAuth app is prepared for replay: a body the transport can rewind is reused, any other body up to
    /// <see cref="PandaDocClientOptions.MaxRetryBufferBytes"/> is buffered once.
    /// </summary>
    internal sealed class PandaDocWorkspaceHandler : DelegatingHandler
    {

        /// <summary>HTTP 401: the bearer was not accepted.</summary>
        private const int UnauthorizedStatus = (int)HttpStatusCode.Unauthorized;

        /// <summary>The Authorization scheme prefix of a bearer header.</summary>
        private const string BearerPrefix = "Bearer ";

        private readonly IPandaDocWorkspaceBinding _binding;

        /// <summary>The owning client's own count, or null. Taken before the workspace slot; throws once that client was superseded.</summary>
        private readonly PandaDocWorkspaceSlots? _requests;

        private readonly PandaDocClientOptions _options;

        private readonly int _maxReplayBytes;

        private readonly TimeSpan _busyAfter;

        public PandaDocWorkspaceHandler(HttpMessageHandler inner, IPandaDocWorkspaceBinding binding, PandaDocClientOptions options, PandaDocWorkspaceSlots? requests = null)
            : base(inner)
        {
            _requests = requests;
            _binding = binding ?? throw new ArgumentNullException(nameof(binding));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _maxReplayBytes = options.MaxRetryBufferBytes < 1 ? 1 : options.MaxRetryBufferBytes;
            _busyAfter = options.MaxQueueWait < TimeSpan.Zero ? TimeSpan.Zero : options.MaxQueueWait;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var pin = _binding.Pin();
            _requests?.TryEnter();
            bool entered;
            try
            {
                entered = _binding.Slots.TryEnter();
            }
            catch
            {
                // The workspace slots were retired: give back the client's count so a superseded client still closes.
                _requests?.Release();
                throw;
            }

            if (!entered)
            {
                _requests?.Release();
                var busy = new PandaDocBusyException(_busyAfter, "PandaDoc workspace is already at its local limit. Retry after " + _busyAfter + ".");
                request.Options.Set(PandaDocCredential.WorkspaceOption, _binding.WorkspaceId);
                PandaDocResilienceHandler.Publish(_options, request, Environment.TickCount64, 0, PandaDocCall.Operation, 0, BudgetBucket(request), null, busy, PandaDocCorrelation.Current);
                throw busy;
            }

            HttpResponseMessage response;
            try
            {
                response = await SendCoreAsync(request, pin.Credential, pin.Generation, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                ReleaseSlots();
                throw;
            }

            try
            {
                return new HeldResponse(response, ReleaseSlots);
            }
            catch
            {
                response.Dispose();
                ReleaseSlots();
                throw;
            }
        }

        private void ReleaseSlots()
        {
            _binding.Slots.Release();
            _requests?.Release();
        }

        protected override void Dispose(bool disposing)
        {
        }

        private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, PandaDocCredential pinned, int generation, CancellationToken cancellationToken)
        {
            var token = IsToken(request);
            var refreshable = !token && pinned.Scheme == PandaDocCredentialScheme.Bearer && _binding.CanRefresh;
            if (refreshable && _binding.Still(pinned, generation))
            {
                await _binding.EnsureFreshAsync(pinned, generation, cancellationToken).ConfigureAwait(false);
            }

            var replay = refreshable ? await PrepareReplayAsync(request, cancellationToken).ConfigureAwait(false) : ReplayBody.None;
            request.Options.Set(PandaDocCredential.WorkspaceOption, _binding.WorkspaceId);
            string sentSecret;
            if (token)
            {
                request.Headers.Remove("Authorization");
                sentSecret = "";
            }
            else
            {
                sentSecret = pinned.ApplySecret(request);
            }

            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (PandaDocApiException ex) when (refreshable && ex.StatusCode == UnauthorizedStatus && IsFile(request))
            {
                if (!await RefreshAsync(pinned, generation, sentSecret, cancellationToken).ConfigureAwait(false) || !replay.CanReplay)
                {
                    throw;
                }

                return await ReplayAsync(request, replay, pinned, cancellationToken).ConfigureAwait(false);
            }

            if (!refreshable || (int)response.StatusCode != UnauthorizedStatus)
            {
                return response;
            }

            bool refreshed;
            try
            {
                refreshed = await RefreshAsync(pinned, generation, sentSecret, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            if (!refreshed || !replay.CanReplay)
            {
                return response;
            }

            response.Dispose();
            return await ReplayAsync(request, replay, pinned, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Refreshes once after a 401. Returns true when the credential holds a newer token than the one sent:
        /// either someone already replaced it, or this refresh did.
        /// </summary>
        private async Task<bool> RefreshAsync(PandaDocCredential pinned, int generation, string sentSecret, CancellationToken cancellationToken)
        {
            if (!_binding.Still(pinned, generation))
            {
                return false;
            }

            if (!string.Equals(pinned.Secret, sentSecret, StringComparison.Ordinal))
            {
                return true;
            }

            var refreshed = await _binding.RefreshAfterUnauthorizedAsync(pinned, generation, sentSecret, cancellationToken).ConfigureAwait(false);
            return refreshed && _binding.Still(pinned, generation) && !string.Equals(pinned.Secret, sentSecret, StringComparison.Ordinal);
        }

        private async Task<HttpResponseMessage> ReplayAsync(HttpRequestMessage original, ReplayBody replay, PandaDocCredential pinned, CancellationToken cancellationToken)
        {
            if (!replay.Rewind())
            {
                throw new PandaDocRejectedException("PandaDoc could not resend the request body after refreshing the access token.");
            }

            var again = new HttpRequestMessage(original.Method, original.RequestUri)
            {
                Version = original.Version,
                VersionPolicy = original.VersionPolicy,
                Content = replay.Content
            };
            foreach (var header in original.Headers)
            {
                again.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var option in original.Options)
            {
                again.Options.TryAdd(option.Key, option.Value);
            }

            again.Options.Set(PandaDocCredential.ReplayOption, true);
            again.Options.Set(PandaDocCredential.WorkspaceOption, _binding.WorkspaceId);
            pinned.Apply(again);
            return await base.SendAsync(again, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Readies the body for one resend. Content whose read stream can seek (byte-array, string, form, seekable stream content)
        /// is reused and rewound. Other content with a known length up to the replay cap is buffered once, presized to that length.
        /// </summary>
        private async Task<ReplayBody> PrepareReplayAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content;
            if (content == null)
            {
                return ReplayBody.Empty;
            }

            if (content is ByteArrayContent || content is StreamContent || content is ReadOnlyMemoryContent)
            {
                var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                if (stream.CanSeek)
                {
                    return new ReplayBody(content, stream, stream.Position, true);
                }
            }

            var length = content.Headers.ContentLength;
            if (length == null || length.Value > _maxReplayBytes)
            {
                return ReplayBody.None;
            }

            var bytes = await ReadExactAsync(content, (int)length.Value, cancellationToken).ConfigureAwait(false);
            var replacement = new ByteArrayContent(bytes);
            CopyContentHeaders(content.Headers, replacement.Headers);
            request.Content = replacement;
            DisposeContent(content);
            var buffered = await replacement.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new ReplayBody(replacement, buffered, 0, true);
        }

        private static async Task<byte[]> ReadExactAsync(HttpContent content, int length, CancellationToken cancellationToken)
        {
            var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[length];
            var filled = 0;
            while (filled < length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(filled, length - filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new InvalidOperationException("The body is shorter than its Content-Length.");
                }

                filled += read;
            }

            var probe = new byte[1];
            if (await stream.ReadAsync(probe.AsMemory(), cancellationToken).ConfigureAwait(false) != 0)
            {
                throw new InvalidOperationException("The body is longer than its Content-Length.");
            }

            return buffer;
        }

        // Label for a busy notice only. The body is not read here, so a JSON document create is labelled (from-pdf);
        // admission itself happens in the resilience handler, which does read the body.
        private string BudgetBucket(HttpRequestMessage request)
        {
            try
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

                return PandaDocRateBudget.Select(request.Method.Method, path, request.Content?.Headers.ContentType?.MediaType, null, _options.Environment).Bucket ?? "";
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static void DisposeContent(HttpContent content)
        {
            try
            {
                content.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private static void CopyContentHeaders(HttpContentHeaders source, HttpContentHeaders target)
        {
            foreach (var header in source)
            {
                if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                target.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        private static bool IsFile(HttpRequestMessage request)
        {
            return request.Options.TryGetValue(PandaDocFile.StreamFile, out var stream) && stream;
        }

        private static bool IsToken(HttpRequestMessage request)
        {
            var path = request.RequestUri == null
                ? ""
                : request.RequestUri.IsAbsoluteUri ? request.RequestUri.AbsolutePath : request.RequestUri.OriginalString;
            var query = path.IndexOf('?', StringComparison.Ordinal);
            if (query >= 0)
            {
                path = path[..query];
            }

            return path.TrimEnd('/').EndsWith(PandaDocOAuth.TokenPath, StringComparison.OrdinalIgnoreCase);
        }

        private sealed class HeldResponse : HttpResponseMessage
        {

            private readonly HttpResponseMessage _inner;

            private readonly System.Action _release;

            private int _released;

            public HeldResponse(HttpResponseMessage inner, System.Action release)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _release = release;
                StatusCode = inner.StatusCode;
                ReasonPhrase = inner.ReasonPhrase;
                Version = inner.Version;
                RequestMessage = inner.RequestMessage;
                foreach (var header in inner.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                foreach (var header in inner.TrailingHeaders)
                {
                    TrailingHeaders.TryAddWithoutValidation(header.Key, header.Value);
                }

                Content = inner.Content;
                inner.Content = null;
            }

            protected override void Dispose(bool disposing)
            {
                if (!disposing || Interlocked.Exchange(ref _released, 1) != 0)
                {
                    return;
                }

                try
                {
                    base.Dispose(true);
                }
                finally
                {
                    try
                    {
                        _inner.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    _release();
                }
            }

        }

        /// <summary>A body ready for one resend, and where its read stream started.</summary>
        private readonly struct ReplayBody
        {

            public static ReplayBody Empty { get; } = new ReplayBody(null, null, 0, true);

            public static ReplayBody None { get; } = new ReplayBody(null, null, 0, false);

            public ReplayBody(HttpContent? content, Stream? stream, long start, bool canReplay)
            {
                Content = content;
                Stream = stream;
                Start = start;
                CanReplay = canReplay;
            }

            public HttpContent? Content { get; }

            public Stream? Stream { get; }

            public long Start { get; }

            public bool CanReplay { get; }

            /// <summary>Moves the read stream back to where it started. False when it cannot.</summary>
            public bool Rewind()
            {
                if (!CanReplay)
                {
                    return false;
                }

                if (Stream == null)
                {
                    return true;
                }

                try
                {
                    Stream.Position = Start;
                    return true;
                }
                catch (Exception ex) when (ex is NotSupportedException or ObjectDisposedException or IOException)
                {
                    return false;
                }
            }

        }

    }

}
