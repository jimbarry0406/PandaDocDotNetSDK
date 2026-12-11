using System;
using System.IO;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Checks an upload and keeps the caller's stream open.
    /// The generated client disposes the request, and that dispose would otherwise close the stream the caller still needs for a retry.
    /// </summary>
    internal static class PandaDocUploadFile
    {

        private static readonly ConditionalWeakTable<Stream, SemaphoreSlim> Gates = new ConditionalWeakTable<Stream, SemaphoreSlim>();

        internal static void Require(FileParameter? file)
        {
            if (file == null || file.Data == null)
            {
                throw new ArgumentException("A file is required.", nameof(file));
            }

            RequireStream(file.Data, nameof(file));
            _ = Name(file.FileName, nameof(file));
            RequireContentType(file.ContentType, nameof(file));
        }

        internal static FileParameter Detach(FileParameter file)
        {
            return new FileParameter(new LeaveOpenStream(file.Data), Name(file.FileName, nameof(file)), file.ContentType);
        }

        internal static FileParameter Create(Stream content, string? fileName, string? contentType)
        {
            if (content == null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            RequireStream(content, nameof(content));
            var name = Name(fileName, nameof(fileName));
            RequireContentType(contentType, nameof(contentType));
            content.Position = 0;
            return new FileParameter(content, name, contentType);
        }

        internal static SemaphoreSlim Gate(Stream stream)
        {
            return Gates.GetValue(stream, static _ => new SemaphoreSlim(1, 1));
        }

        internal static string Name(string? fileName, string paramName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new ArgumentException("The file name needs an extension.", paramName);
            }

            var trimmed = fileName.Trim();
            var cut = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
            var name = cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
            if (name.Length == 0 || name.IndexOf('"') >= 0 || HasControl(name) || Path.GetExtension(name).Length < 2)
            {
                throw new ArgumentException("The file name needs an extension.", paramName);
            }

            return name;
        }

        private static void RequireStream(Stream content, string paramName)
        {
            if (!content.CanRead || !content.CanSeek)
            {
                throw new ArgumentException("The file stream must be readable and seekable so a rejected upload can be sent again.", paramName);
            }

            if (content.Length == 0)
            {
                throw new ArgumentException("The file is empty.", paramName);
            }
        }

        private static void RequireContentType(string? contentType, string paramName)
        {
            if (string.IsNullOrEmpty(contentType))
            {
                return;
            }

            if (HasControl(contentType))
            {
                throw new ArgumentException("The content type is not a media type.", paramName);
            }

            try
            {
                _ = MediaTypeHeaderValue.Parse(contentType);
            }
            catch (FormatException)
            {
                throw new ArgumentException("The content type is not a media type.", paramName);
            }
        }

        private static bool HasControl(string value)
        {
            foreach (var character in value)
            {
                if (char.IsControl(character))
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class LeaveOpenStream : Stream
        {

            private readonly Stream _inner;

            public LeaveOpenStream(Stream inner)
            {
                _inner = inner;
            }

            public override bool CanRead => _inner.CanRead;

            public override bool CanSeek => _inner.CanSeek;

            public override bool CanWrite => _inner.CanWrite;

            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }

            public override void Flush()
            {
                _inner.Flush();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return _inner.Read(buffer, offset, count);
            }

            public override int Read(Span<byte> buffer)
            {
                return _inner.Read(buffer);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return _inner.ReadAsync(buffer, offset, count, cancellationToken);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                return _inner.ReadAsync(buffer, cancellationToken);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                return _inner.Seek(offset, origin);
            }

            public override void SetLength(long value)
            {
                _inner.SetLength(value);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _inner.Write(buffer);
            }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
            }

        }

    }

}
