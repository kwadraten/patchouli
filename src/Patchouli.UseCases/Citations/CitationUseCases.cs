using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.CitationInterop;
using Patchouli.Core.Csl;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Citations;

public static class CitationLimits
{
    public const int MaxPickEntries = 100;
    public const int MaxPickerResults = 500;
    public const int MaxImportTextLength = 1024 * 1024;
}

/// <summary>Untrusted picker input. Keys are re-read by the Library owner at confirmation.</summary>
public sealed record CitationBridgePickEntry(
    ItemId ItemId,
    string? Locator = null,
    string? Label = null,
    string? Prefix = null,
    string? Suffix = null,
    bool SuppressAuthor = false);

public enum CitationPickOutcome
{
    /// <summary>The user confirmed a pick (which may still be empty).</summary>
    Confirmed,

    /// <summary>The user cancelled or closed the picker: a normal empty result.</summary>
    Cancelled,

    /// <summary>No interactive UI exists in this host (headless).</summary>
    Unavailable
}

/// <summary>The pure result of one picker interaction, before domain validation.</summary>
public sealed record CitationPickBridgeResult(
    CitationPickOutcome Outcome,
    IReadOnlyList<CitationBridgePickEntry> Entries)
{
    public static readonly CitationPickBridgeResult CancelledResult = new(CitationPickOutcome.Cancelled, []);
    public static readonly CitationPickBridgeResult UnavailableResult = new(CitationPickOutcome.Unavailable, []);
}

public sealed record CitationFormattedOutput(string Body, string ContentType);

/// <summary>
/// Path-free picker row. Never carries host or peer resource locations such as source
/// paths, linked file names or FileAsset ids; the Library owner maps its internal rows.
/// </summary>
public sealed record CitationPickerItem(
    ItemId ItemId,
    string Title,
    string ItemType,
    string Authors,
    string? Year,
    string? PublicationTitle);

/// <summary>One confirmed-pick interaction, including validation and output generation.</summary>
public sealed record CitationOutputRequest(
    IReadOnlyList<CitationBridgePickEntry> Entries,
    string? Format,
    CitationFormatOptions Options,
    string? StyleId = null,
    string? Locale = null,
    bool PreferHtml = false);

public sealed record CitationOutput(CitationPick Pick, CitationFormattedOutput Formatted);

/// <summary>
/// Path-free projection of one metadata-only import preview. The Library owner
/// revalidates the chosen entry at apply time; this projection carries no host or peer
/// file paths, mapped-item internals or execution plans.
/// </summary>
public sealed record BibliographyImportPreview(
    string SourceEntryKey,
    string SourceEntryType,
    string ItemType,
    string Title,
    IReadOnlyList<string> Authors,
    string? PublicationTitle,
    string? Publisher,
    IReadOnlyList<string> Warnings);

/// <summary>An import choice with its original entry; applying it revalidates rather than trusting the mapped preview.</summary>
public sealed record BibliographyImportCandidate(BiblatexEntryDto Entry, BibliographyImportPreview Preview);

/// <summary>
/// Bounded citation and metadata-only bibliography interactions. Domain rules run once on the
/// Library-owning Host. The local implementation returns in-process results and owns its worker
/// boundary; callers await directly. Cancellation is not proof a write did not complete.
/// </summary>
public interface ICitationUseCases
{
    /// <summary>
    /// Renders the complete bibliography interaction using the Library's renderer and style
    /// resolution. The rich result retains resolved style/locale, both output forms and diagnostics.
    /// Unsupported sessions fail explicitly; callers must not fall back to another Library graph.
    /// </summary>
    Task<Result<CslRenderResult>> RenderBibliographyAsync(CslRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<CslRenderResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Bibliography rendering is unavailable in this session."));
    }

    /// <summary>Bounded TexPile search with CSL projections; corrupt item data is skipped, infrastructure failures are not.</summary>
    Task<Result<IReadOnlyList<CitationItemProjection>>> SearchAsync(string? query,
        CancellationToken cancellationToken = default);

    /// <summary>Picker search, bounded to MaxPickerResults, filtered to citable items
    /// before limiting, and projected onto the path-free picker row.</summary>
    Task<Result<IReadOnlyList<CitationPickerItem>>> QueryPickerAsync(string? query, int limit,
        CancellationToken cancellationToken = default);

    Task<Result<CitationItemProjection>> ProjectAsync(ItemId itemId, CancellationToken cancellationToken = default);

    Task<Result<CitationPick>> ValidatePickAsync(IReadOnlyList<CitationBridgePickEntry> entries,
        CancellationToken cancellationToken = default);

    Task<Result<CitationFormattedOutput>> FormatPickAsync(CitationPick pick, string? format,
        CitationFormatOptions options, string? styleId = null, string? locale = null, bool preferHtml = false,
        CancellationToken cancellationToken = default);

    Task<Result<CitationOutput>> ProduceCitationAsync(CitationOutputRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>All-or-nothing, bounded key-based BibTeX/BibLaTeX export, preserving first-occurrence order.</summary>
    Task<Result<string>> ExportAsync(IReadOnlyList<string> citationKeys, string? translator,
        CancellationToken cancellationToken = default);

    /// <summary>Parses text and previews new bibliographic items, without opening files or UI.</summary>
    Task<Result<IReadOnlyList<BibliographyImportCandidate>>> PreviewImportAsync(string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates one new item from a selected entry, revalidating it on the Library owner. No existing
    /// item updates, linked-file imports or client-supplied mapped plans; those need separate contracts.
    /// Returns only after the business write completes, not an accepted background task.
    /// </summary>
    Task<Result<BiblatexImportApplyResult>> ImportEntryAsync(BiblatexEntryDto entry,
        CancellationToken cancellationToken = default);
}
