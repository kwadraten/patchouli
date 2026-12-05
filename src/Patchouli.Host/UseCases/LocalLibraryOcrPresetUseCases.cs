using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Host.UseCases;

/// <summary>
///     Local delivery of the Library's OCR preset interactions. The implicit default resolves from
///     THIS host's live device engine configuration (the live source injected at composition),
///     never from a caller-supplied engine id; stored selections keep their existing validating
///     service, sidecar store and materialization behaviour.
/// </summary>
internal sealed class LocalLibraryOcrPresetUseCases(
    OcrPresetSelectionService selections,
    IOcrPresetService presets,
    OcrPresetDefaults defaults,
    Func<OcrEnginesAppSettings> engines) : ILibraryOcrPresetUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    private static OcrScope ScopeFor(OcrPresetScope scope)
    {
        // Exhaustive: an unsupported contract scope rejects explicitly instead of silently
        // resolving as Document and mutating the wrong scope.
        return scope switch
        {
            OcrPresetScope.Document => OcrScope.Document,
            OcrPresetScope.Page => OcrScope.Page,
            OcrPresetScope.Region => OcrScope.Region,
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unsupported OCR preset scope.")
        };
    }

    internal Task StopAdmissionAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result> EnsureDefaultsAsync(CancellationToken cancellationToken = default)
    {
        return Command(async () =>
        {
            // Per-engine materialization failures are already contained per engine by design;
            // callers keep reporting only genuine exceptions.
            await defaults.EnsureDefaultsAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    public Task<Result<IReadOnlyList<OcrPresetOptionData>>> ListActivePresetsAsync(
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<IReadOnlyList<OcrPreset>> list = await presets.ListPresetsAsync(false, cancellationToken)
                .ConfigureAwait(false);
            return list.IsSuccess
                ? Result<IReadOnlyList<OcrPresetOptionData>>.Success(list.Value
                    .Select(preset => new OcrPresetOptionData(preset.PresetId.ToString(), preset.Name))
                    .ToArray())
                : Result<IReadOnlyList<OcrPresetOptionData>>.Failure(list.ErrorCode!, list.ErrorMessage!);
        }, cancellationToken);
    }

    public Task<Result<OcrPresetSelectionData>> ReadSelectionsAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<OcrPresetSelections> stored = await selections.ReadStoredSelectionsAsync(cancellationToken)
                .ConfigureAwait(false);
            return stored.IsSuccess
                ? Result<OcrPresetSelectionData>.Success(new OcrPresetSelectionData(
                    stored.Value.DocumentPresetId, stored.Value.PagePresetId, stored.Value.RegionPresetId))
                : Result<OcrPresetSelectionData>.Failure(stored.ErrorCode!, stored.ErrorMessage!);
        }, cancellationToken);
    }

    public Task<Result> SaveSelectionAsync(OcrPresetScope scope, OcrPresetId? presetId,
        CancellationToken cancellationToken = default)
    {
        // The contract scope is rejected before admission; the existing validating service stays
        // the single authority (no duplicated engine/preset validation is added here).
        OcrScope mapped = ScopeFor(scope);
        // The existing validating service; this menu path never wakes the scheduler.
        return Command(() => selections.SaveSelectionAsync(mapped, presetId, cancellationToken),
            cancellationToken);
    }

    public Task<Result<OcrPresetId>> ResolvePresetForScopeAsync(OcrPresetScope scope,
        CancellationToken cancellationToken = default)
    {
        // Rejected before admission, exactly like SaveSelectionAsync.
        OcrScope mapped = ScopeFor(scope);
        return _execution.RunAsync(
            () => selections.ResolveForScopeAsync(mapped,
                token => defaults.EnsurePresetAsync(engines().EngineFor(mapped), token),
                cancellationToken), cancellationToken);
    }

    private async Task<Result> Command(Func<Task<Result>> command, CancellationToken token)
    {
        Result<bool> result = await _execution.RunAsync(async () =>
        {
            Result outcome = await command().ConfigureAwait(false);
            return outcome.IsSuccess
                ? Result<bool>.Success(true)
                : Result<bool>.Failure(outcome.ErrorCode!, outcome.ErrorMessage!, outcome.Conflicts,
                    outcome.Details);
        }, token).ConfigureAwait(false);
        return result.IsSuccess
            ? Result.Success()
            : Result.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }
}
