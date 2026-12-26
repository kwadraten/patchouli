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

    [ExcludeFromDerivedGeneration]
    internal string EffectiveTranslationEngineId
    {
        get
        {
            string? raw = DeviceSettingsOwner.PresentedTranslationEngineId;
            return string.IsNullOrWhiteSpace(raw) ? TranslationSettings.DefaultEngineId : raw.Trim();
        }
    }

    public async Task RefreshOcrPresetMenuAsync()
    {
        int epoch = ++_presetMenuEpoch;
        ILibraryUseCases useCases = await UseCasesAsync();
        int generation = LibraryGeneration;
        if (useCases.Kind != LibrarySessionKind.Local || !useCases.Capabilities.OcrPresets)
        {
            if (epoch == _presetMenuEpoch && IsCurrentSnapshotUseCases(useCases, generation))
            {
                ReportError(
                    UiText.Get("DocumentProcessingMenuUnavailableCapabilityUnavailableOCR"));
                _presetMenuSelections = OcrPresetSelectionData.Empty;
                _presetMenuSelectionsGeneration = -1;
                ClearPresetMenuEntries();
            }

            return;
        }

        HostServices services = await ServicesAsync();
        ILibraryOcrPresetUseCases presets = useCases.OcrPresets;
        try
        {
            Result ensured = await presets.EnsureDefaultsAsync();
            if (ensured.IsFailure)
            {
                ReportError(UiText.Format("CannotInitializeDefaultOCRPresets", ensured.ErrorMessage));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportError(UiText.Format("CannotInitializeDefaultOCRPresets", exception.Message));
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
            ReportError(stored.ErrorMessage ?? UiText.Get("CannotReadThisLibrarySOCRPreset"));
            if (generation != _presetMenuSelectionsGeneration)
            {
                _presetMenuSelections = OcrPresetSelectionData.Empty;
            }
        }

        if (presetList.IsFailure)
        {
            ReportError(presetList.ErrorMessage ?? UiText.Get("CannotListThisLibrarySOCRPresets"));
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

    internal async Task SelectOcrPresetAsync(OcrScope scope, string? presetId,
        int? expectedGeneration = null)
    {
        if (expectedGeneration is { } expected && expected != LibraryGeneration)
        {
            ReportError(UiText.Get("LibraryChangedReopenDocumentProcessingToSelect"));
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
            ReportError(UiText.Format("InvalidPresetId", presetId));
            return;
        }

        ILibraryUseCases useCases = await UseCasesAsync();
        int generation = LibraryGeneration;
        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        Result saved = await useCases.OcrPresets.SaveSelectionAsync(LibraryOcrPresetScope(scope), id);
        if (!IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (saved.IsFailure)
        {
            ReportError(saved.ErrorMessage ?? UiText.Get("CannotSaveOCRPresetSelection"));
            return;
        }

        _presetMenuSelections = _presetMenuSelections.WithPreset(LibraryOcrPresetScope(scope), id?.ToString());
        _presetMenuSelectionsGeneration = generation;
        RefreshOcrPresetMenuChecks();
        Report(UiText.Get("OCRPresetSelectionSaved"));
    }

    internal async Task SelectTranslationEngineAsync(string engineId,
        int? expectedGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            ReportError(UiText.Get("MissingTranslationEngineIDChooseAnEngine"));
            return;
        }

        if (expectedGeneration is { } expected && expected != LibraryGeneration)
        {
            ReportError(UiText.Get("LibraryChangedReopenDocumentProcessingToSelectMessage"));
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
                ? UiText.Format("TranslationEngineUnavailableChooseAnotherEngine", engineId)
                : UiText.Format("CannotCurrentlyBeUsedForTranslation", engineId));
            return;
        }

        SettingsSaveResult saved = await DeviceSettingsOwner.SaveTranslationEngineAsync(engineId);
        if (!IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!saved.IsSuccess)
        {
            ReportError(saved.ErrorMessage ?? UiText.Get("CannotSaveTranslationEngineSettings"));
            return;
        }

        RefreshTranslationEngineMenuChecks();
        Report(UiText.Get("TranslationEngineSwitched"));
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
        entries.Add(new OcrPresetMenuEntryViewModel(this, scope, null, UiText.Get("Auto"), generation));
        bool storedListed = string.IsNullOrWhiteSpace(stored);
        foreach (OcrPresetOptionData preset in presets)
        {
            string id = preset.PresetId;
            storedListed |= string.Equals(id, stored, StringComparison.Ordinal);
            entries.Add(new OcrPresetMenuEntryViewModel(this, scope, id, preset.Name, generation));
        }

        if (!storedListed)
        {
            entries.Add(new OcrPresetMenuEntryViewModel(this, scope, stored,
                UiText.Format("SelectionUnavailable", stored), generation));
        }
    }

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
                engine.Id, engine.Selectable ? engine.Name : UiText.Format("UnavailableFormat", engine.Name),
                generation));
        }

        if (!effectiveListed)
        {
            TranslationEngineMenuEntries.Add(new TranslationEngineMenuEntryViewModel(this,
                effectiveId, UiText.Format("SelectionUnavailable", effectiveId), generation));
        }
    }
}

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
        return _main.SelectOcrPresetAsync(_scope, _presetId, _generation);
    }
}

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
