using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// A downloaded file as a stream. Dispose it to release the connection. The body read times out after the download attempt timeout.
    /// </summary>
    public sealed class PandaDocFile : IDisposable
    {

        /// <summary>Longest file name kept from <c>Content-Disposition</c>. Most file systems allow 255 characters.</summary>
        private const int MaxFileNameLength = 255;

        internal static readonly HttpRequestOptionsKey<bool> StreamFile = new HttpRequestOptionsKey<bool>("PandaDocStreamFile");

        private readonly HttpResponseMessage _response;

        private readonly CancellationTokenSource _timeout;

        private readonly CancellationTokenRegistration _registration;

        private readonly TimeSpan _attemptTimeout;

        private int _disposed;

        private int _released;

        private PandaDocFile(HttpResponseMessage response, Stream content, TimeSpan attemptTimeout)
        {
            _response = response;
            _attemptTimeout = attemptTimeout;
            StatusCode = (int)response.StatusCode;
            ContentType = response.Content?.Headers.ContentType?.ToString();
            ContentLength = response.Content?.Headers.ContentLength;
            FileName = SafeFileName(response.Content?.Headers.ContentDisposition);
            _timeout = new CancellationTokenSource();
            Content = new BoundStream(content, _timeout, attemptTimeout, ReleaseConnection, response.RequestMessage?.Method.Method ?? HttpMethod.Get.Method);
            _registration = _timeout.Token.Register(static state => ((PandaDocFile)state!).ReleaseConnection(), this);
            if (attemptTimeout > TimeSpan.Zero && attemptTimeout != Timeout.InfiniteTimeSpan)
            {
                var max = TimeSpan.FromMilliseconds(int.MaxValue - 1);
                _timeout.CancelAfter(attemptTimeout > max ? max : attemptTimeout);
            }
        }

        /// <summary>The HTTP status: 200, or 206 for a partial body.</summary>
        public int StatusCode { get; }

        /// <summary>The <c>Content-Type</c> PandaDoc sent, or null.</summary>
        public string? ContentType { get; }

        /// <summary>The body length in bytes from <c>Content-Length</c>, or null when PandaDoc did not send one.</summary>
        public long? ContentLength { get; }

        /// <summary>
        /// The file name from <c>Content-Disposition</c> (the RFC 5987 <c>filename*</c> when present), or null.
        /// It is reduced to a bare name: no directory, no quotes, no control characters, at most 255 characters.
        /// Still treat it as untrusted text before using it in a path.
        /// </summary>
        public string? FileName { get; }

        /// <summary>The body. Read it once.</summary>
        public Stream Content { get; }

        internal static async Task<PandaDocFile> CreateAsync(HttpResponseMessage response, TimeSpan attemptTimeout, CancellationToken cancellationToken)
        {
            if (response == null)
            {
                throw new ArgumentNullException(nameof(response));
            }

            var content = response.Content == null
                ? Stream.Null
                : await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new PandaDocFile(response, content, attemptTimeout);
        }

        /// <summary>Releases the connection and the body.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ReleaseConnection();
            try
            {
                _registration.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                _timeout.Dispose();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>A bare file name from the header, or null when there is none worth keeping.</summary>
        internal static string? SafeFileName(ContentDispositionHeaderValue? disposition)
        {
            if (disposition == null)
            {
                return null;
            }

            var raw = string.IsNullOrWhiteSpace(disposition.FileNameStar) ? disposition.FileName : disposition.FileNameStar;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var cleaned = new StringBuilder(raw.Length);
            foreach (var character in raw)
            {
                if (char.IsControl(character) || character == '"' || character == '\'')
                {
                    continue;
                }

                cleaned.Append(character == '\\' ? '/' : character);
            }

            var name = Path.GetFileName(cleaned.ToString()).Trim().Trim('.', ' ');
            var slash = name.LastIndexOf('/');
            if (slash >= 0)
            {
                name = name[(slash + 1)..];
            }

            if (name.Length == 0)
            {
                return null;
            }

            return name.Length > MaxFileNameLength ? name[..MaxFileNameLength] : name;
        }

        private void ReleaseConnection()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            try
            {
                Content?.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                _response.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private sealed class BoundStream : Stream
        {

            private readonly Stream _inner;

            private readonly CancellationTokenSource _timeout;

            private readonly TimeSpan _attemptTimeout;

            private readonly System.Action _release;

            // The request method, stamped on a body failure so a GET download that fails mid-body reads as retryable.
            private readonly string _method;

            private int _disposed;

            public BoundStream(Stream inner, CancellationTokenSource timeout, TimeSpan attemptTimeout, System.Action release, string method)
            {
                _inner = inner;
                _timeout = timeout;
                _attemptTimeout = attemptTimeout;
                _release = release;
                _method = method;
            }

            public override bool CanRead => _inner.CanRead;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ValidateBufferArguments(buffer, offset, count);
                return Read(buffer.AsSpan(offset, count));
            }

            public override int Read(Span<byte> buffer)
            {
                ThrowIfTimedOut();
                try
                {
                    return _inner.Read(buffer);
                }
                catch (Exception ex) when (PandaDocOutcome.NoteMethod(ex, _method))
                {
                    // NoteMethod returns false: the filter only stamps the method and never catches.
                    throw;
                }
                catch (Exception ex) when (TimedOut(default))
                {
                    throw DownloadTimedOut(ex);
                }
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                return ReadCoreAsync(buffer, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ValidateBufferArguments(buffer, offset, count);
                return ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            }

            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            {
                ValidateCopyToArguments(destination, bufferSize);
                var buffer = new byte[bufferSize];
                while (true)
                {
                    var read = await ReadCoreAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                {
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

            private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                ThrowIfTimedOut();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timeout.Token);
                try
                {
                    return await _inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (PandaDocOutcome.NoteMethod(ex, _method))
                {
                    // NoteMethod returns false: the filter only stamps the method and never catches.
                    throw;
                }
                catch (Exception ex) when (TimedOut(cancellationToken))
                {
                    throw DownloadTimedOut(ex);
                }
            }

            private void ThrowIfTimedOut()
            {
                if (_timeout.IsCancellationRequested)
                {
                    throw DownloadTimedOut(null);
                }
            }

            private bool TimedOut(CancellationToken caller)
            {
                return _timeout.IsCancellationRequested && !caller.IsCancellationRequested;
            }

            private PandaDocTimeoutException DownloadTimedOut(Exception? inner)
            {
                try
                {
                    _release();
                }
                catch (Exception)
                {
                }

                var timedOut = new PandaDocTimeoutException("PandaDoc download body timed out after " + _attemptTimeout + ".", true, inner);
                PandaDocOutcome.NoteMethod(timedOut, _method);
                return timedOut;
            }

        }

    }

}
