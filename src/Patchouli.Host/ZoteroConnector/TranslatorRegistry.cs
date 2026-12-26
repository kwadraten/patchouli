using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Patchouli.UI.Device;

namespace Patchouli.Host.ZoteroConnector;

internal sealed record TranslatorScript(
    TranslatorListing Listing,
    JsonElement Header,
    string Code,
    string[] Dependencies)
{
    public string Id => Header.GetProperty("translatorID").GetString()!;
}

internal sealed record TranslatorState(JsonElement[] Official, TranslatorScript[] Scripts, string[] Selected)
{
    public static TranslatorState Empty { get; } = new([], [], []);

    public TranslatorState Prune()
    {
        Dictionary<string, TranslatorScript> available = Scripts.ToDictionary(script => script.Id);
        Dictionary<string, TranslatorScript> retained = new();
        Queue<string> pending = new(Selected);
        while (pending.TryDequeue(out string? id))
        {
            if (!available.TryGetValue(id, out TranslatorScript? script))
            {
                throw new InvalidDataException("Missing translator dependency.");
            }

            if (!retained.TryAdd(id, script))
            {
                continue;
            }

            foreach (string dependency in script.Dependencies)
            {
                pending.Enqueue(dependency);
            }
        }

        return this with { Scripts = retained.Values.ToArray() };
    }
}

internal sealed class TranslatorSnapshot
{
    public TranslatorState State { get; }
    public string Metadata { get; }
    public string? Hash { get; }

    public TranslatorSnapshot(TranslatorState state)
    {
        State = state;
        Dictionary<string, JsonElement> headers = new();
        foreach (JsonElement header in state.Official)
        {
            if (!headers.TryAdd(ReadId(header), header))
            {
                throw new InvalidDataException("Duplicate official translator ID.");
            }
        }

        if (headers.Count == 0 && state.Scripts.Length != 0)
        {
            throw new InvalidDataException("Missing official translator catalog.");
        }

        foreach (TranslatorScript script in state.Scripts)
        {
            headers[ReadId(script.Header)] = script.Header;
        }

        Metadata = JsonSerializer.Serialize(headers.Values);
        if (headers.Count > 0)
        {
            string versions = string.Concat(headers.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}:{pair.Value.GetProperty("lastUpdated").GetString()},"));
            Hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(versions)));
        }
    }

    internal static string ReadId(JsonElement header)
    {
        if (header.ValueKind != JsonValueKind.Object ||
            !header.TryGetProperty("translatorID", out JsonElement id) || id.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(id.GetString()) ||
            !header.TryGetProperty("lastUpdated", out JsonElement version) ||
            version.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(version.GetString()) ||
            !header.TryGetProperty("translatorType", out JsonElement type) || type.ValueKind != JsonValueKind.Number ||
            !type.TryGetInt32(out int kind) || kind <= 0)
        {
            throw new InvalidDataException("Invalid translator header.");
        }

        return id.GetString()!;
    }
}

internal sealed class TranslatorRegistry(string dataDirectory)
{
    private readonly string _path = Path.Combine(dataDirectory, "zotero-translators.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile TranslatorSnapshot? _current;

    public TranslatorSnapshot Current
    {
        get
        {
            if (_current is null)
            {
                Interlocked.CompareExchange(ref _current, Read(), null);
            }

            return _current;
        }
    }

    public bool NeedsOfficialRefresh => File.GetLastWriteTimeUtc(_path) < DateTime.UtcNow.AddHours(-12);

    private TranslatorSnapshot Read()
    {
        if (!File.Exists(_path))
        {
            return new TranslatorSnapshot(TranslatorState.Empty);
        }

        using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return new TranslatorSnapshot(JsonSerializer.Deserialize<TranslatorState>(stream)
                                      ?? throw new InvalidDataException("Invalid translator registry."));
    }

    public async Task ChangeAsync(Func<TranslatorState, TranslatorState> change, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        string temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(dataDirectory);
            // Desktop and headless hosts share the registry. Lock a stable sibling across the atomic replacement.
            await using FileStream writer = new(_path + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.None);
            TranslatorSnapshot next = new(change(Read().State));
            await using (FileStream stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, next.State, cancellationToken: token).ConfigureAwait(false);
            }

            File.Move(temporary, _path, true);
            _current = next;
        }
        finally
        {
            _gate.Release();
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
