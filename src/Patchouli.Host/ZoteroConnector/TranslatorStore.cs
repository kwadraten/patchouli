using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Patchouli.UI.Device;

namespace Patchouli.Host.ZoteroConnector;

internal sealed partial class TranslatorStore(TranslatorRegistry registry, Func<HttpClient> createClient)
    : IDeviceTranslatorStore
{
    private const string OfficialUrl = "https://repo.zotero.org/repo/metadata?version=5.0.218&last=0";

    private const string CatalogUrl =
        "https://raw.githubusercontent.com/l0o0/translators_CN/master/data/translators.json";

    private const string ArchiveUrl = "https://codeload.github.com/l0o0/translators_CN/zip/refs/heads/master";
    private const string Prefix = "translators_CN-master/";

    internal TranslatorSnapshot Current => registry.Current;

    public IReadOnlyList<InstalledTranslator> Installed
    {
        get
        {
            TranslatorState state = registry.Current.State;
            return state.Scripts.Select(script =>
                new InstalledTranslator(script.Listing, !state.Selected.Contains(script.Id))).ToArray();
        }
    }

    public async Task<IReadOnlyList<TranslatorListing>> RefreshAsync(CancellationToken token)
    {
        byte[] catalog = await DownloadAsync(CatalogUrl, 512 * 1024, token).ConfigureAwait(false);
        TranslatorListing[] entries = ParseCatalog(catalog);
        if (registry.Current.Hash is not null)
        {
            await RefreshOfficialAsync(token).ConfigureAwait(false);
        }

        return entries;
    }

    internal async Task RefreshOfficialIfDueAsync(CancellationToken token)
    {
        if (registry.NeedsOfficialRefresh)
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await RefreshOfficialAsync(timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task RefreshOfficialAsync(CancellationToken token)
    {
        JsonElement[] official = await DownloadOfficialAsync(token).ConfigureAwait(false);
        await registry.ChangeAsync(state => state with { Official = official }, token).ConfigureAwait(false);
    }

    public async Task InstallAsync(TranslatorListing listing, CancellationToken token)
    {
        byte[] bytes = await DownloadAsync(ArchiveUrl, 8 * 1024 * 1024, token).ConfigureAwait(false);
        TranslatorScript[] package = ReadPackage(bytes, listing);
        JsonElement[] official = await DownloadOfficialAsync(token).ConfigureAwait(false);
        await registry.ChangeAsync(state =>
        {
            Dictionary<string, TranslatorScript> scripts = state.Scripts.ToDictionary(script => script.Id);
            foreach (TranslatorScript script in package)
            {
                scripts[script.Id] = script;
            }

            string root = package.Single(script => script.Listing == listing).Id;
            string[] selected = state.Selected.Append(root).Distinct().ToArray();
            return new TranslatorState(official, scripts.Values.ToArray(), selected).Prune();
        }, token).ConfigureAwait(false);
    }

    public Task RemoveAsync(string fileName, CancellationToken token)
    {
        return registry.ChangeAsync(state =>
        {
            string[] selected = state.Scripts.Where(script =>
                    script.Listing.FileName != fileName && state.Selected.Contains(script.Id))
                .Select(script => script.Id).ToArray();
            return (state with { Selected = selected }).Prune();
        }, token);
    }

    private async Task<JsonElement[]> DownloadOfficialAsync(CancellationToken token)
    {
        byte[] data = await DownloadAsync(OfficialUrl, 4 * 1024 * 1024, token).ConfigureAwait(false);
        if (JsonSerializer.Deserialize<JsonElement[]>(data) is not { Length: > 0 } headers)
        {
            throw new InvalidDataException("Empty official translator catalog.");
        }

        return headers;
    }

    private async Task<byte[]> DownloadAsync(string url, int limit, CancellationToken token)
    {
        using HttpClient client = createClient();
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(limit, token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    private static TranslatorListing[] ParseCatalog(byte[] bytes)
    {
        Dictionary<string, CatalogEntry>? index =
            JsonSerializer.Deserialize<Dictionary<string, CatalogEntry>>(bytes, JsonSerializerOptions.Web);
        if (index is not { Count: > 0 and <= 500 } || index.Any(pair =>
                !pair.Key.EndsWith(".js", StringComparison.Ordinal) || pair.Key.IndexOfAny(['/', '\\']) >= 0 ||
                pair.Value is null || string.IsNullOrWhiteSpace(pair.Value.Label) ||
                string.IsNullOrWhiteSpace(pair.Value.LastUpdated)))
        {
            throw new InvalidDataException("Invalid community translator catalog.");
        }

        return index.Select(pair => new TranslatorListing(pair.Key, pair.Value.Label, pair.Value.LastUpdated))
            .ToArray();
    }

    private static TranslatorScript[] ReadPackage(byte[] bytes, TranslatorListing listing)
    {
        using ZipArchive archive = new(new MemoryStream(bytes), ZipArchiveMode.Read);
        int remaining = 24 * 1024 * 1024;

        byte[] ReadEntry(string name)
        {
            ZipArchiveEntry? entry = archive.GetEntry(Prefix + name);
            if (entry is null || entry.Length > Math.Min(remaining, 2 * 1024 * 1024))
            {
                throw new InvalidDataException("Missing or oversized translator entry.");
            }

            byte[] data = new byte[(int)entry.Length];
            remaining -= data.Length;
            using Stream stream = entry.Open();
            stream.ReadExactly(data);
            return data;
        }

        TranslatorListing[] catalog = ParseCatalog(ReadEntry("data/translators.json"));
        if (!catalog.Contains(listing))
        {
            throw new InvalidDataException("Translator changed. Refresh the catalog.");
        }

        Dictionary<string, TranslatorScript> scripts = new();
        foreach (TranslatorListing entry in catalog)
        {
            string code = Encoding.UTF8.GetString(ReadEntry(entry.FileName)).TrimStart('\uFEFF');
            Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(code));
            JsonElement header = JsonElement.ParseValue(ref reader);
            string id = TranslatorSnapshot.ReadId(header);
            if (!Guid.TryParseExact(id, "D", out _) ||
                header.GetProperty("lastUpdated").GetString() != entry.LastUpdated ||
                !scripts.TryAdd(id, new TranslatorScript(entry, header, code, [])))
            {
                throw new InvalidDataException("Inconsistent translator archive.");
            }
        }

        TranslatorScript root = scripts.Values.Single(script => script.Listing == listing);
        foreach (TranslatorScript script in scripts.Values.ToArray())
        {
            string[] dependencies = DependencyPattern().Matches(script.Code)
                .Select(match => match.Groups[1].Value).Where(scripts.ContainsKey).Distinct().ToArray();
            scripts[script.Id] = script with { Dependencies = dependencies };
        }

        return new TranslatorState([], scripts.Values.ToArray(), [root.Id]).Prune().Scripts;
    }

    [GeneratedRegex("""setTranslator\s*\(\s*['"]([0-9a-f-]{36})['"]""")]
    private static partial Regex DependencyPattern();

    private sealed record CatalogEntry(string Label, string LastUpdated);
}
