using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Ocr;

/// <summary>
///     One processing lane of the Library's per-scope preset choice. Contract enum settled by this
///     slice: the device layer keeps its own <c>Patchouli.UI.OcrScope</c>, and the Host maps between
///     the two at the composition boundary.
/// </summary>
public enum OcrPresetScope
{
    Document,
    Page,
    Region
}

/// <summary>
///     One menu/picker row: preset identity and display name only. No version, frozen payload,
///     engine/model configuration or storage location crosses this contract.
/// </summary>
public sealed record OcrPresetOptionData(string PresetId, string Name);

/// <summary>
///     The raw stored per-scope selections of the active Library, exactly as persisted: ids may be
///     blank, unparsable or stale, and callers display them as-is (the validating paths reject
///     them). This is a display-honest read, not the validating resolution.
/// </summary>
public sealed record OcrPresetSelectionData(
    string? DocumentPresetId = null,
    string? PagePresetId = null,
    string? RegionPresetId = null)
{
    public static readonly OcrPresetSelectionData Empty = new();

    public string? PresetIdFor(OcrPresetScope scope)
    {
        return scope switch
        {
            OcrPresetScope.Document => DocumentPresetId,
            OcrPresetScope.Page => PagePresetId,
            OcrPresetScope.Region => RegionPresetId,
            _ => null
        };
    }

    public OcrPresetSelectionData WithPreset(OcrPresetScope scope, string? presetId)
    {
        string? normalized = string.IsNullOrWhiteSpace(presetId) ? null : presetId.Trim();
        return scope switch
        {
            OcrPresetScope.Document => this with { DocumentPresetId = normalized },
            OcrPresetScope.Page => this with { PagePresetId = normalized },
            OcrPresetScope.Region => this with { RegionPresetId = normalized },
            _ => this
        };
    }
}

/// <summary>
///     Library-owned OCR preset interactions (ADR 0058): the stored per-scope selection wins, and
///     the implicit default materializes from the LIBRARY-OWNING Host's device engine
///     configuration — never from the calling device. Unavailable when
///     <see cref="LibrarySessionCapabilities.OcrPresets" /> is false; there is no local fallback.
/// </summary>
public interface ILibraryOcrPresetUseCases
{
    /// <summary>
    ///     Materializes the managed default preset for every engine the Library-owning Host has
    ///     registered and that has none yet. This is a WRITE before any menu lists presets; it must
    ///     never be treated as a pure read.
    /// </summary>
    Task<Result> EnsureDefaultsAsync(CancellationToken cancellationToken = default);

    /// <summary>Active (non-archived) presets of the Library, including rows whose frozen version is missing.</summary>
    Task<Result<IReadOnlyList<OcrPresetOptionData>>> ListActivePresetsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Raw stored selections; ids are not validated or remapped here.</summary>
    Task<Result<OcrPresetSelectionData>> ReadSelectionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Persists one scope's choice through the validating selection service: a null clears the
    ///     scope back to the implicit default; an explicit id is validated library-safely before it
    ///     is stored. This menu path does not wake the OCR scheduler.
    /// </summary>
    Task<Result> SaveSelectionAsync(OcrPresetScope scope, OcrPresetId? presetId,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     The preset one enqueue/OCR action uses: the stored selection wins; without one the
    ///     Library-owning Host's own device engine default is ensured (which may materialize a new
    ///     managed preset). Missing/archived/cross-library stored ids fail visibly.
    /// </summary>
    Task<Result<OcrPresetId>> ResolvePresetForScopeAsync(OcrPresetScope scope,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableOcrPresets : ILibraryOcrPresetUseCases
{
    public static UnavailableOcrPresets Instance { get; } = new();

    private static Task<Result<T>> Fail<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "OCR preset operations are not delivered by this session."));
    }

    private static Task<Result> Fail()
    {
        return Task.FromResult(Result.Failure(SessionErrorCodes.CapabilityUnavailable,
            "OCR preset operations are not delivered by this session."));
    }

    public Task<Result> EnsureDefaultsAsync(CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result<IReadOnlyList<OcrPresetOptionData>>> ListActivePresetsAsync(
        CancellationToken cancellationToken = default)
    {
        return Fail<IReadOnlyList<OcrPresetOptionData>>();
    }

    public Task<Result<OcrPresetSelectionData>> ReadSelectionsAsync(CancellationToken cancellationToken = default)
    {
        return Fail<OcrPresetSelectionData>();
    }

    public Task<Result> SaveSelectionAsync(OcrPresetScope scope, OcrPresetId? presetId,
        CancellationToken cancellationToken = default)
    {
        return Fail();
    }

    public Task<Result<OcrPresetId>> ResolvePresetForScopeAsync(OcrPresetScope scope,
        CancellationToken cancellationToken = default)
    {
        return Fail<OcrPresetId>();
    }
}
