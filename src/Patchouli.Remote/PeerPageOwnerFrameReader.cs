using System.Text;

namespace Patchouli.Remote;

/// <summary>Only the 1KiB control frames; no unbounded line allocation on peer input.</summary>
internal sealed class PeerPageOwnerFrameReader(Stream stream) : IDisposable
{
    private readonly byte[] _chunk = new byte[1024];
    private int _offset;
    private int _count;

    internal async Task<string?> ReadLineAsync(CancellationToken token)
    {
        using MemoryStream frame = new();
        while (true)
        {
            if (_offset == _count)
            {
                _count = await stream.ReadAsync(_chunk, token);
                _offset = 0;
                if (_count == 0)
                {
                    if (frame.Length > 0)
                    {
                        throw new InvalidDataException("Partial owner frame.");
                    }

                    return null;
                }
            }

            int newline = Array.IndexOf(_chunk, (byte)'\n', _offset, _count - _offset);
            int length = (newline < 0 ? _count : newline) - _offset;
            if (frame.Length + length > 1024)
            {
                throw new InvalidDataException("Oversized owner frame.");
            }

            frame.Write(_chunk, _offset, length);
            _offset += length;
            if (newline >= 0)
            {
                _offset++;
                return Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
            }
        }
    }

    public void Dispose()
    {
        stream.Dispose();
    }
}
