using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    private OcrPresetSelectionData _presetMenuSelections = OcrPresetSelectionData.Empty;
    private int _presetMenuEpoch;
    private int _presetMenuSelectionsGeneration = -1;
    private int _presetMenuEntriesGeneration = -1;

    /// <summary>
    ///     Contract scope for one device OCR scope. Unsupported values reject explicitly instead of
    ///     silently resolving as Document and mutating the wrong scope; the mapping stays at this
    ///     boundary and no engine validation is duplicated here.
    /// </summary>
    internal static OcrPresetScope LibraryOcrPresetScope(OcrScope scope)
    {
        return scope switch
        {
            OcrScope.Document => OcrPresetScope.Document,
            OcrScope.Page => OcrPresetScope.Page,
            OcrScope.Region => OcrPresetScope.Region,
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unsupported device OCR scope.")
        };
    }

    /// <summary>
    ///     Test seam: awaited inside <see cref="RefreshOcrPresetMenuAsync" /> after the
    ///     background reads complete but before any menu state is applied, so an older refresh
    ///     can be held past a newer one's epoch.
    /// </summary>
    internal Func<Task>? OcrMenuRefreshApplyGate { get; set; }

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<OcrPresetMenuEntryViewModel> DocumentOcrPresetMenuEntries { get; } =
        new();

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<OcrPresetMenuEntryViewModel> PageOcrPresetMenuEntries { get; } =
        new();

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<OcrPresetMenuEntryViewModel> RegionOcrPresetMenuEntries { get; } =
        new();

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<TranslationEngineMenuEntryViewModel> TranslationEngineMenuEntries { get; } = new();

    /// <summary>
    ///     The stored engine id resolved the same way the runtime does: a blank/missing value
    ///     normalizes to <see cref="TranslationSettings.DefaultEngineId" />, an explicit
    ///     unavailable id stays itself — never remapped.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    internal string EffectiveTranslationEngineId
    {
        get
        {
            string? raw = DeviceSettingsOwner.PresentedTranslationEngineId;
            return string.IsNullOrWhiteSpace(raw) ? TranslationSettings.DefaultEngineId : raw.Trim();
        }
    }

    /// <summary>
    ///     Rebuilds the 文献加工 submenu: real per-library presets for each scope (from the preset
    ///     table, never guessed engine choices) plus the registered translation engines. The
    ///     refresh first WRITES the managed default presets through the session's use cases, then
    ///     reads selections and presets — it is never a pure read. Only the latest refresh may
    ///     apply — a slower overlapping read for the same host can never overwrite newer choices.
    ///     Read failures stay visible: a stored-selection failure never reuses the previous
    ///     library's ids, and a preset-list failure never wipes this library's current entries.
    ///     A session that does not deliver OCR preset operations (a remote pass-through) reports
    ///     one stable unavailable state and keeps the menu empty instead of resolving anything
    ///     from this device's engine configuration.
    /// </summary>
    public async Task RefreshOcrPresetMenuAsync()
    {
        int epoch = ++_presetMenuEpoch;
        ILibraryUseCases useCases = await UseCasesAsync();
        int generation = LibraryGeneration;
        if (useCases.Kind != LibrarySessionKind.Local || !useCases.Capabilities.OcrPresets)
        {
            // Only the refresh that still owns the current epoch and context may clear the menu:
            // a stale overlapping refresh must never wipe what a newer context applied.
            if (epoch == _presetMenuEpoch && IsCurrentSnapshotUseCases(useCases, generation))
            {
                ReportError(
                    "文献加工菜单不可用：capability_unavailable: OCR preset operations are not delivered by this session.");
                _presetMenuSelections = OcrPresetSelectionData.Empty;
                _presetMenuSelectionsGeneration = -1;
                ClearPresetMenuEntries();
            }

            return;
        }

        // Translation discovery stays on this device; Library preset materialization stays on the session.
        HostServices services = await ServicesAsync();
        ILibraryOcrPresetUseCases presets = useCases.OcrPresets;
        // Presets are the menu's only selectable unit: materialize each registered engine's
        // managed default before listing so an unused engine (e.g. RapidOCR) stays reachable.
        try
        {
            Result ensured = await presets.EnsureDefaultsAsync();
            if (ensured.IsFailure)
            {
                // Non-success here means the write was not admitted (session closing/closed).
                // Per-engine materialization failures stay contained per engine inside the use
                // case, exactly as before — they never surface through this Result.
                ReportError($"无法初始化 OCR 引擎默认预设：{ensured.ErrorMessage}");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportError($"无法初始化 OCR 引擎默认预设：{exception.Message}");
        }

        Result<OcrPresetSelectionData> stored = await presets.ReadSelectionsAsync();
        Result<IReadOnlyList<OcrPresetOptionData>> presetList = await presets.ListActivePresetsAsync();
        IReadOnlyList<DeviceTranslationEngine> engines =
            await Task.Run(() => services.DeviceTranslationEngines.ListAsync());
        if (OcrMenuRefreshApplyGate is { } applyGate)
        {
            await applyGate();
        }

        if (epoch != _presetMenuEpoch || !IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (stored.IsSuccess)
        {
            _presetMenuSelections = stored.Value;
            _presetMenuSelectionsGeneration = generation;
        }
        else
        {
            ReportError(stored.ErrorMessage ?? "无法读取当前文献库的 OCR 预设选择。");
            if (generation != _presetMenuSelectionsGeneration)
            {
                // The previous library's ids must never present as this library's choice.
                _presetMenuSelections = OcrPresetSelectionData.Empty;
            }
        }

        if (presetList.IsFailure)
        {
            ReportError(presetList.ErrorMessage ?? "无法列出当前文献库的 OCR 预设。");
            if (generation != _presetMenuEntriesGeneration)
            {
                ClearPresetMenuEntries();
            }
        }
        else
        {
            PopulatePresetMenu(DocumentOcrPresetMenuEntries, OcrScope.Document, presetList.Value,
                _presetMenuSelections.DocumentPresetId, generation);
            PopulatePresetMenu(PageOcrPresetMenuEntries, OcrScope.Page, presetList.Value,
                _presetMenuSelections.PagePresetId, generation);
            PopulatePresetMenu(RegionOcrPresetMenuEntries, OcrScope.Region, presetList.Value,
                _presetMenuSelections.RegionPresetId, generation);
            _presetMenuEntriesGeneration = generation;
        }

        PopulateTranslationEngineMenu(engines, generation);
    }

    /// <summary>
    ///     Persists one scope's preset choice for the active library through the session's
    ///     validating selection use cases — a missing/archived/cross-library id fails visibly
    ///     instead of silently remapping. Null restores the implicit engine-default resolution.
    ///     Menu entries carry the library generation they were created for: a stale entry after a
    ///     library switch refuses to write rather than mutating the new host.
    /// </summary>
    internal async Task SelectOcrPresetAsync(OcrScope scope, string? presetId,
        int? expectedGeneration = null)
    {
        if (expectedGeneration is { } expected && expected != LibraryGeneration)
        {
            ReportError("文献库已切换；请重新打开文献加工菜单选择 OCR 预设。");
            return;
        }

        OcrPresetId? id;
        if (string.IsNullOrWhiteSpace(presetId))
        {
            id = null;
        }
        else if (Guid.TryParse(presetId, out Guid guid))
        {
            id = new OcrPresetId(guid);
        }
        else
        {
            ReportError($"预设标识 '{presetId}' 无效；请在设置中重新选择预设。");
            return;
        }

        ILibraryUseCases useCases = await UseCasesAsync();
        int generation = LibraryGeneration;
        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        // Same validating service as before; this menu path never wakes the OCR scheduler.
        Result saved = await useCases.OcrPresets.SaveSelectionAsync(LibraryOcrPresetScope(scope), id);
        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            // The save targeted the captured session; the new context owns its own UI/report state.
            return;
        }

        if (saved.IsFailure)
        {
            ReportError(saved.ErrorMessage ?? "无法保存 OCR 预设选择。");
            return;
        }

        _presetMenuSelections = _presetMenuSelections.WithPreset(LibraryOcrPresetScope(scope), id?.ToString());
        _presetMenuSelectionsGeneration = generation;
        RefreshOcrPresetMenuChecks();
        Report("OCR 预设选择已保存。");
    }

    /// <summary>
    ///     Persists the translation engine choice. Before writing, the id is revalidated
    ///     against the same metadata-only catalog the menu listed — a stale entry (package
    ///     edited, removed, or re-kinded since the menu opened) or an unavailable marker fails
    ///     instead of storing an id that can never activate. Only
    ///     <c>EngineId</c> changes; every other
    ///     translation/model preference is read from the live settings record at merge time.
    /// </summary>
    internal async Task SelectTranslationEngineAsync(string engineId,
        int? expectedGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            ReportError("翻译引擎标识为空；请重新选择。");
            return;
        }

        if (expectedGeneration is { } expected && expected != LibraryGeneration)
        {
            ReportError("文献库已切换；请重新打开文献加工菜单选择翻译引擎。");
            return;
        }

        HostServices services = await ServicesAsync();
        int generation = LibraryGeneration;
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        IReadOnlyList<DeviceTranslationEngine> engines =
            await Task.Run(() => services.DeviceTranslationEngines.ListAsync());
        DeviceTranslationEngine? match = engines.FirstOrDefault(item =>
            string.Equals(item.Id, engineId, StringComparison.Ordinal));
        if (match is null || !match.Selectable)
        {
            ReportError(match is null
                ? $"翻译引擎 '{engineId}' 已不可用；请重新选择。"
                : $"翻译引擎 '{engineId}' 当前不可作为翻译引擎使用。");
            return;
        }

        // Field-level save: only the Llm.Translation.EngineId member changes — the record is
        // rebuilt from the live store so newer edits made elsewhere survive this write.
        SettingsSaveResult saved = await DeviceSettingsOwner.SaveTranslationEngineAsync(engineId);
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? "无法保存翻译引擎设置。");
            return;
        }

        RefreshTranslationEngineMenuChecks();
        Report("翻译引擎已切换。");
    }

    internal string? PresetMenuSelectionFor(OcrScope scope)
    {
        return _presetMenuSelections.PresetIdFor(LibraryOcrPresetScope(scope));
    }

    internal void RefreshOcrPresetMenuChecks()
    {
        foreach (OcrPresetMenuEntryViewModel entry in DocumentOcrPresetMenuEntries
                     .Concat(PageOcrPresetMenuEntries)
                     .Concat(RegionOcrPresetMenuEntries))
        {
            entry.RefreshSelection();
        }
    }

    internal void RefreshTranslationEngineMenuChecks()
    {
        foreach (TranslationEngineMenuEntryViewModel entry in TranslationEngineMenuEntries)
        {
            entry.RefreshSelection();
        }
    }

    private void ClearPresetMenuEntries()
    {
        DocumentOcrPresetMenuEntries.Clear();
        PageOcrPresetMenuEntries.Clear();
        RegionOcrPresetMenuEntries.Clear();
    }

    private void PopulatePresetMenu(ObservableCollection<OcrPresetMenuEntryViewModel> entries,
        OcrScope scope, IReadOnlyList<OcrPresetOptionData> presets, string? stored, int generation)
    {
        entries.Clear();
        entries.Add(new OcrPresetMenuEntryViewModel(this, scope, null, "自动", generation));
        bool storedListed = string.IsNullOrWhiteSpace(stored);
        foreach (OcrPresetOptionData preset in presets)
        {
            string id = preset.PresetId;
            storedListed |= string.Equals(id, stored, StringComparison.Ordinal);
            entries.Add(new OcrPresetMenuEntryViewModel(this, scope, id, preset.Name, generation));
        }

        if (!storedListed)
        {
            // A stored choice that no longer resolves stays visible so the check mark is honest;
            // selecting it surfaces the validation error rather than remapping to another preset.
            entries.Add(new OcrPresetMenuEntryViewModel(this, scope, stored,
                $"已选项不可用 ({stored})", generation));
        }
    }

    /// <summary>
    ///     Rebuilds the translation engine submenu from discovered entries only. An explicit
    ///     stored id that no longer resolves is appended as a checkable unavailable marker —
    ///     honest about the persisted choice instead of silently checking the default.
    /// </summary>
    private void PopulateTranslationEngineMenu(IReadOnlyList<DeviceTranslationEngine> engines,
        int generation)
    {
        string effectiveId = EffectiveTranslationEngineId;
        bool effectiveListed = false;
        TranslationEngineMenuEntries.Clear();
        foreach (DeviceTranslationEngine engine in engines)
        {
            effectiveListed |= string.Equals(engine.Id, effectiveId, StringComparison.Ordinal);
            TranslationEngineMenuEntries.Add(new TranslationEngineMenuEntryViewModel(this,
                engine.Id, engine.Selectable ? engine.Name : $"{engine.Name}（不可用）", generation));
        }

        if (!effectiveListed)
        {
            // The stored id resolves to nothing the catalog offers — show it truthfully checked.
            TranslationEngineMenuEntries.Add(new TranslationEngineMenuEntryViewModel(this,
                effectiveId, $"已选项不可用 ({effectiveId})", generation));
        }
    }
}

/// <summary>One checkable preset choice (or 自动) for a single OCR scope.</summary>
public sealed class OcrPresetMenuEntryViewModel : ViewModelBase
{
    private readonly int _generation;
    private readonly MainWindowViewModel _main;
    private readonly string? _presetId;
    private readonly OcrScope _scope;

    public OcrPresetMenuEntryViewModel(MainWindowViewModel main, OcrScope scope, string? presetId,
        string header, int generation)
    {
        _main = main;
        _scope = scope;
        _presetId = presetId;
        _generation = generation;
        Header = header;
        SelectCommand = new AsyncCommand(SelectAsync);
    }

    public string Header { get; }
    public AsyncCommand SelectCommand { get; }

    public bool IsSelected => _presetId is null
        ? string.IsNullOrWhiteSpace(_main.PresetMenuSelectionFor(_scope))
        : string.Equals(_presetId, _main.PresetMenuSelectionFor(_scope), StringComparison.Ordinal);

    internal void RefreshSelection()
    {
        Raise(nameof(IsSelected));
    }

    private Task SelectAsync()
    {
        // Entries created for a previous library context must never write the new host.
        return _main.SelectOcrPresetAsync(_scope, _presetId, _generation);
    }
}

/// <summary>One checkable translation engine entry in the 文献加工 menu.</summary>
public sealed class TranslationEngineMenuEntryViewModel : ViewModelBase
{
    private readonly string _engineId;
    private readonly int _generation;
    private readonly MainWindowViewModel _main;

    public TranslationEngineMenuEntryViewModel(MainWindowViewModel main, string engineId,
        string header, int generation)
    {
        _main = main;
        _engineId = engineId;
        _generation = generation;
        Header = header;
        SelectCommand = new AsyncCommand(SelectAsync);
    }

    public string Header { get; }
    public AsyncCommand SelectCommand { get; }

    public bool IsSelected =>
        string.Equals(_main.EffectiveTranslationEngineId, _engineId, StringComparison.Ordinal);

    internal void RefreshSelection()
    {
        Raise(nameof(IsSelected));
    }

    private Task SelectAsync()
    {
        return _main.SelectTranslationEngineAsync(_engineId, _generation);
    }
}
