using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Patchouli.Tests;

/// <summary>Records complete bounded frames while the real HTTP stream is consumed, never buffers it to EOF.</summary>
internal sealed class PeerStreamRecordingContent(HttpContent inner, ConcurrentQueue<string> frames) : HttpContent
{
    public static HttpContent Wrap(HttpContent content, ConcurrentQueue<string> frames)
    {
        PeerStreamRecordingContent wrapper = new(content, frames);
        foreach (KeyValuePair<string, IEnumerable<string>> header in content.Headers)
        {
            wrapper.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return wrapper;
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        return inner.CopyToAsync(stream);
    }

    protected override async Task<Stream> CreateContentReadStreamAsync()
    {
        return new RecordingStream(await inner.ReadAsStreamAsync(), frames);
    }

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
    {
        return new RecordingStream(await inner.ReadAsStreamAsync(cancellationToken), frames);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class RecordingStream(Stream inner, ConcurrentQueue<string> frames) : Stream
    {
        private readonly MemoryStream _pending = new();
        private readonly object _gate = new();
        private bool _disposed;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        private void Capture(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                foreach (byte value in bytes)
                {
                    if (value == (byte)'\n')
                    {
                        frames.Enqueue(Encoding.UTF8.GetString(_pending.GetBuffer(), 0, (int)_pending.Length));
                        _pending.SetLength(0);
                    }
                    else
                    {
                        if (_pending.Length >= UseCases.Changes.LibraryChangeLimits.MaxFrameBytes)
                        {
                            throw new InvalidDataException();
                        }

                        _pending.WriteByte(value);
                    }
                }
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            Capture(buffer.AsSpan(offset, read));
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken);
            Capture(buffer.Span[..read]);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_gate)
                {
                    _disposed = true;
                    _pending.Dispose();
                }

                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
