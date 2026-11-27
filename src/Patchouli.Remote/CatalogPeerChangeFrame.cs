using System.Text.Json;
using Patchouli.UseCases.Changes;

namespace Patchouli.Remote;

public sealed record CatalogPeerChangeFrame(
    CatalogPeerPage? Snapshot = null,
    LibraryChangeNotice? Notice = null,
    bool Heartbeat = false);

/// <summary>Byte-bounded NDJSON reader; never calls unbounded ReadLineAsync on peer input.</summary>
public sealed class CatalogPeerFrameReader(Stream stream)
{
    private readonly byte[] _chunk = new byte[8192];
    private int _offset;
    private int _count;

    public async Task<CatalogPeerChangeFrame?> ReadAsync(CancellationToken cancellationToken)
    {
        using MemoryStream frame = new();
        while (true)
        {
            if (_offset == _count)
            {
                _count = await stream.ReadAsync(_chunk, cancellationToken).ConfigureAwait(false);
                _offset = 0;
                if (_count == 0)
                {
                    if (frame.Length != 0)
                    {
                        throw new InvalidDataException();
                    }

                    return null;
                }
            }

            int newline = Array.IndexOf(_chunk, (byte)'\n', _offset, _count - _offset);
            int length = (newline < 0 ? _count : newline) - _offset;
            if (frame.Length + length > LibraryChangeLimits.MaxFrameBytes)
            {
                throw new InvalidDataException();
            }

            frame.Write(_chunk, _offset, length);
            _offset += length;
            if (newline >= 0)
            {
                _offset++;
                return JsonSerializer.Deserialize<CatalogPeerChangeFrame>(
                           frame.GetBuffer().AsSpan(0, (int)frame.Length), CatalogPeerProtocol.Json)
                       ?? throw new InvalidDataException();
            }
        }
    }
}
