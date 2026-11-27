using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.CitationInterop;
using Patchouli.Core.Csl;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Citations;

namespace Patchouli.Remote;

internal sealed class RemoteCitationUseCases(IPeerInteractionClient peer) : ICitationUseCases
{
    private Task<Result<T>> Call<T>(string operation, object payload, CancellationToken token) where T : class
    {
        return peer.InvokeAsync<T>(PeerInteractionProtocol.CitationsPath, operation, payload, token);
    }

    public Task<Result<CslRenderResult>> RenderBibliographyAsync(CslRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        return Call<CslRenderResult>("render", request, cancellationToken);
    }

    public async Task<Result<IReadOnlyList<CitationItemProjection>>> SearchAsync(string? query,
        CancellationToken cancellationToken = default)
    {
        Result<IReadOnlyList<CitationItemProjection>> result =
            await Call<IReadOnlyList<CitationItemProjection>>("search", new PeerCitationQuery(query),
                cancellationToken);
        return result.IsSuccess
            ? Result<IReadOnlyList<CitationItemProjection>>.Success(result.Value.Select(Normalize).ToArray())
            : result;
    }

    public Task<Result<IReadOnlyList<CitationPickerItem>>> QueryPickerAsync(string? query, int limit,
        CancellationToken cancellationToken = default)
    {
        return Call<IReadOnlyList<CitationPickerItem>>("picker", new PeerCitationQuery(query, limit),
            cancellationToken);
    }

    public async Task<Result<CitationItemProjection>> ProjectAsync(ItemId itemId,
        CancellationToken cancellationToken = default)
    {
        Result<CitationItemProjection> result =
            await Call<CitationItemProjection>("project", new PeerCitationItem(itemId), cancellationToken);
        return result.IsSuccess ? Result<CitationItemProjection>.Success(Normalize(result.Value)) : result;
    }

    private static CitationItemProjection Normalize(CitationItemProjection value)
    {
        return value with
        {
            CslVariables = value.CslVariables.ToDictionary(pair => pair.Key, pair => ConvertValue(pair.Value))
        };
    }

    private static object? ConvertValue(object? value)
    {
        if (value is not System.Text.Json.JsonElement element)
        {
            return value;
        }

        return element.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(p => p.Name, p => ConvertValue(p.Value)),
            System.Text.Json.JsonValueKind.Array => element.EnumerateArray().Select(item => ConvertValue(item))
                .ToArray(),
            System.Text.Json.JsonValueKind.String => element.GetString(),
            System.Text.Json.JsonValueKind.Number => element.TryGetInt64(out long integer)
                ? integer
                : element.GetDouble(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            _ => null
        };
    }

    public Task<Result<CitationPick>> ValidatePickAsync(IReadOnlyList<CitationBridgePickEntry> entries,
        CancellationToken cancellationToken = default)
    {
        return Call<CitationPick>("validate", entries, cancellationToken);
    }

    public Task<Result<CitationFormattedOutput>> FormatPickAsync(CitationPick pick, string? format,
        CitationFormatOptions options,
        string? styleId = null, string? locale = null, bool preferHtml = false,
        CancellationToken cancellationToken = default)
    {
        return Call<CitationFormattedOutput>("format",
            new PeerCitationFormat(pick, format, options, styleId, locale, preferHtml), cancellationToken);
    }

    public Task<Result<CitationOutput>> ProduceCitationAsync(CitationOutputRequest request,
        CancellationToken cancellationToken = default)
    {
        return Call<CitationOutput>("produce", request, cancellationToken);
    }

    public Task<Result<string>> ExportAsync(IReadOnlyList<string> citationKeys, string? translator,
        CancellationToken cancellationToken = default)
    {
        return Call<string>("export", new PeerCitationExport(citationKeys, translator), cancellationToken);
    }

    public Task<Result<IReadOnlyList<BibliographyImportCandidate>>> PreviewImportAsync(string text,
        CancellationToken cancellationToken = default)
    {
        return Call<IReadOnlyList<BibliographyImportCandidate>>("preview", new PeerCitationText(text),
            cancellationToken);
    }

    public Task<Result<BiblatexImportApplyResult>> ImportEntryAsync(BiblatexEntryDto entry,
        CancellationToken cancellationToken = default)
    {
        return Call<BiblatexImportApplyResult>("import-entry", entry, cancellationToken);
    }
}
