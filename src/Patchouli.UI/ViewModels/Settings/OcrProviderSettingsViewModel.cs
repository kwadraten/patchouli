using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels.Settings;

/// <summary>
///     "OCR 预设编排" settings tab: per-scope preset selection (document/page/region)
///     plus the inline composition table. Rows combine registry components — an image OCR engine
///     and an independent text-layer provider. The settings scope saves metadata and any new
///     immutable version atomically. A rename keeps the frozen version. Component configuration
///     stays in the component catalog dialogs.
/// </summary>
public sealed partial class OcrProviderSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel? _main;
    private readonly IDeviceAppSettingsOwner _owner;
    private readonly Func<Task<IDeviceOcrConfigurationScope>> _scopeFactory;
    private readonly Func<int> _generation;
    private long _editRevision;
    private bool _isDirty;
    private bool _isConstructing;
    private bool _isSyncing;
    private IReadOnlyList<OcrEngineOption> _engineOptions = [];

    private IReadOnlyList<OcrTextLayerProviderOption> _providerOptions =
        [OcrTextLayerProviderOption.Disabled];

    private List<OcrPresetOption> _activePresetOptions = [];
    private DeviceOcrSelections _persistedSelections;

    public OcrProviderSettingsViewModel(MainWindowViewModel main)
        : this(main, (main ?? throw new ArgumentNullException(nameof(main))).DeviceSettingsOwner,
            async () => (await main.ServicesAsync()).DeviceOcrConfiguration, () => main.LibraryGeneration)
    {
    }

    public OcrProviderSettingsViewModel(IDeviceAppSettingsOwner owner,
        Func<Task<IDeviceOcrConfigurationScope>> scopeFactory, Func<int>? generation = null)
        : this(null, owner, scopeFactory, generation ?? (() => 0))
    {
    }

    private OcrProviderSettingsViewModel(MainWindowViewModel? main, IDeviceAppSettingsOwner owner,
        Func<Task<IDeviceOcrConfigurationScope>> scopeFactory, Func<int> generation)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _isConstructing = true;
        _main = main;
        _owner = owner;
        _scopeFactory = scopeFactory;
        _generation = generation;
        _persistedSelections = owner.EmptyOcrSelections;
        AddPresetRowCommand = new AsyncCommand(AddPresetRow);
        RefreshPresetRowsCommand = new AsyncCommand(RefreshConfigurationAsync);
        DocumentPresetPicker = new OcrPresetScopePickerViewModel(OcrScope.Document, "文档级 OCR");
        PagePresetPicker = new OcrPresetScopePickerViewModel(OcrScope.Page, "页面级 OCR");
        RegionPresetPicker = new OcrPresetScopePickerViewModel(OcrScope.Region, "区域级 OCR");
        foreach (OcrPresetScopePickerViewModel picker in
                 new[] { DocumentPresetPicker, PagePresetPicker, RegionPresetPicker })
        {
            picker.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(OcrPresetScopePickerViewModel.SelectedOption) &&
                    !_isConstructing && !_isSyncing)
                {
                    UpdateDirtyState();
                    MarkDirty("有未保存的更改");
                }
            };
        }

        _isConstructing = false;
    }

    private async Task<CompositionContext> GetCompositionContextAsync()
    {
        MainWindowViewModel main = _main ?? throw new NotSupportedException(
            "OCR composition rows require the existing immutable-version and model-location context.");
        HostServices services = await main.ServicesAsync();
        int generation = _generation();
        return new CompositionContext(services.DeviceOcrSettings,
            () => main.IsCurrentLibraryContext(services, generation));
    }

    // Used by the compatibility constructor that accepts a stored OCR version.
    internal static string? ReadLegacyMissingTextPolicy(string parametersJson)
    {
        return HostServices.ReadDeviceOcrMissingTextPolicy(parametersJson);
    }

    private async Task RefreshConfigurationAsync()
    {
        if (_main is not null)
        {
            await RefreshPresetRowsAsync(await GetCompositionContextAsync(), CancellationToken.None);
        }
        else
        {
            IDeviceOcrConfigurationScope scope = await _scopeFactory();
            await RefreshConfigurationOnlyAsync(scope, _generation(), CancellationToken.None);
        }
    }

    private async Task RefreshConfigurationOnlyAsync(IDeviceOcrConfigurationScope scope, int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => _owner.EnsureOcrDefaultsAsync(scope, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            PresetStatus = $"预设默认值初始化失败:{exception.Message}";
        }

        Result<IReadOnlyList<DeviceOcrPresetOption>> options =
            await Task.Run(() => _owner.ReadOcrPresetOptionsAsync(scope, cancellationToken), cancellationToken);
        if (options.IsFailure)
        {
            PresetStatus = $"预设列表不可用:{options.ErrorMessage}";
            return;
        }

        Result<DeviceOcrSelections> stored =
            await Task.Run(() => _owner.ReadOcrSelectionsAsync(scope, cancellationToken), cancellationToken);
        if (cancellationToken.IsCancellationRequested || generation != _generation())
        {
            return;
        }

        ApplyConfigurationSelections(stored,
            options.Value.Select(option => new OcrPresetOption(option.PresetId, option.Label, option.EngineId))
                .ToList());
    }

    /// <summary>Header plus button — appends one unsaved composition row.</summary>
    public AsyncCommand AddPresetRowCommand { get; }

    /// <summary>Header refresh — reloads preset rows and scope selections from storage.</summary>
    public AsyncCommand RefreshPresetRowsCommand { get; }

    public OcrPresetScopePickerViewModel DocumentPresetPicker { get; }
    public OcrPresetScopePickerViewModel PagePresetPicker { get; }
    public OcrPresetScopePickerViewModel RegionPresetPicker { get; }

    [ObservableProperty] public partial bool EnableDifferentOcrPresetsParallel { get; set; }

    partial void OnEnableDifferentOcrPresetsParallelChanged(bool value)
    {
        if (!_isConstructing && !_isSyncing)
        {
            UpdateDirtyState();
            MarkDirty("有未保存的更改");
        }
    }

    /// <summary>The inline composition rows; unsaved rows survive refreshes.</summary>
    [ExcludeFromDerivedGeneration]
    public ObservableCollection<OcrPresetCompositionRowViewModel> PresetRows { get; } = new();

    [ObservableProperty] public partial string? PresetStatus { get; set; }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        long revision = _editRevision;
        try
        {
            CompositionContext? context = _main is null ? null : await GetCompositionContextAsync();
            IDeviceOcrConfigurationScope scope = context?.Settings.Configuration ?? await _scopeFactory();
            int generation = _generation();
            DeviceOcrRegistryMetadata registry = _owner.ReadOcrRegistry(scope);
            _engineOptions = registry.Engines.Select(option => new OcrEngineOption(option.Id, option.DisplayName))
                .ToArray();
            _providerOptions =
            [
                OcrTextLayerProviderOption.Disabled,
                ..registry.TextLayerProviders.Select(option =>
                    new OcrTextLayerProviderOption(option.Id, option.DisplayName))
            ];
            if (context is not null)
            {
                await RefreshPresetRowsAsync(context, cancellationToken);
            }
            else
            {
                await RefreshConfigurationOnlyAsync(scope, generation, cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested ||
                !(context?.IsCurrent() ?? generation == _generation()) || revision != _editRevision)
            {
                return;
            }

            if (IsDirty)
            {
                Status = "OCR 设置有未保存的更改，已保留当前草稿。";
                return;
            }

            LastError = null;
            ValidationState = SettingsValidationState.Valid;
            Status = PresetStatus ?? "OCR 预设已加载。";
        }
        catch (Exception exception)
        {
            Status = $"加载 OCR 预设失败：{exception.Message}";
        }
    }

    public override Task DiscardAsync()
    {
        _isSyncing = true;
        try
        {
            DocumentPresetPicker.Apply(_activePresetOptions, _persistedSelections.DocumentPresetId);
            PagePresetPicker.Apply(_activePresetOptions, _persistedSelections.PagePresetId);
            RegionPresetPicker.Apply(_activePresetOptions, _persistedSelections.RegionPresetId);
            EnableDifferentOcrPresetsParallel = _persistedSelections.EnableDifferentOcrPresetsParallel;
        }
        finally
        {
            _isSyncing = false;
        }

        _isDirty = false;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        SaveState = SettingsSaveState.Clean;
        Status = "已放弃更改";
        return Task.CompletedTask;
    }

    /// <summary>Persists the three scope selections; composition rows save through their own commands.</summary>
    public override async Task SaveAsync()
    {
        SaveState = SettingsSaveState.Saving;
        Status = "正在保存...";

        IDeviceOcrConfigurationScope scope = await _scopeFactory();
        DeviceOcrSelections selections = new(
            SelectedPresetId(DocumentPresetPicker),
            SelectedPresetId(PagePresetPicker),
            SelectedPresetId(RegionPresetPicker), _owner.EmptyOcrSelections.EnableDifferentOcrPresetsParallel);
        // Scopes still showing an "unavailable" stored id are left out of the write entirely —
        // an unrelated settings save must never clear a stale explicit choice or reassign it to
        // Automatic / the latest preset behind the user's back.
        Dictionary<OcrScope, OcrPresetId?> selectionWrites = new();
        if (!DocumentPresetPicker.SelectedOption.IsUnavailable)
        {
            selectionWrites[OcrScope.Document] = ParsePresetId(selections.DocumentPresetId);
        }

        if (!PagePresetPicker.SelectedOption.IsUnavailable)
        {
            selectionWrites[OcrScope.Page] = ParsePresetId(selections.PagePresetId);
        }

        if (!RegionPresetPicker.SelectedOption.IsUnavailable)
        {
            selectionWrites[OcrScope.Region] = ParsePresetId(selections.RegionPresetId);
        }

        // ADO.NET/file IO off the dispatcher — SQLite async often runs synchronously.
        Result selectionsSaved =
            await Task.Run(() => _owner.SaveOcrSelectionsAsync(scope, selectionWrites,
                EnableDifferentOcrPresetsParallel != _persistedSelections.EnableDifferentOcrPresetsParallel
                    ? EnableDifferentOcrPresetsParallel
                    : null));
        if (selectionsSaved.IsFailure)
        {
            LastError = selectionsSaved.ErrorMessage;
            SaveState = SettingsSaveState.Failed;
            Status = "预设选择保存失败";
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
            return;
        }

        _persistedSelections = new DeviceOcrSelections(
            DocumentPresetPicker.SelectedOption.IsUnavailable
                ? _persistedSelections.DocumentPresetId
                : selections.DocumentPresetId,
            PagePresetPicker.SelectedOption.IsUnavailable
                ? _persistedSelections.PagePresetId
                : selections.PagePresetId,
            RegionPresetPicker.SelectedOption.IsUnavailable
                ? _persistedSelections.RegionPresetId
                : selections.RegionPresetId,
            EnableDifferentOcrPresetsParallel);
        await _owner.NotifyOcrSelectionsChangedAsync(scope);

        _editRevision++;
        UpdateDirtyState();
        LastError = null;
        SaveState = _isDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
        ValidationState = SettingsValidationState.Valid;
        Status = "已保存";
    }

    /// <summary>
    ///     Saves one composition row. A name-only change persists metadata and keeps the frozen
    ///     version; an engine/provider change captures the components' current resolved
    ///     configuration into a new immutable version via the composition service, then commits
    ///     metadata + version pointer atomically through the settings scope.
    /// </summary>
    internal async Task SavePresetRowAsync(OcrPresetCompositionRowViewModel row)
    {
        await SavePresetRowAsync(row, false);
    }

    /// <summary>
    ///     Explicit row refresh: always recaptures the selected components into a NEW immutable
    ///     version — the documented way to fold edited component configuration into a preset.
    /// </summary>
    internal async Task RefreshPresetRowConfigAsync(OcrPresetCompositionRowViewModel row)
    {
        await SavePresetRowAsync(row, true);
    }

    private async Task SavePresetRowAsync(OcrPresetCompositionRowViewModel row, bool forceNewVersion)
    {
        if (string.IsNullOrWhiteSpace(row.Name))
        {
            row.MarkFailed("预设名称不能为空。");
            return;
        }

        if (row.SelectedEngine is null || string.IsNullOrWhiteSpace(row.SelectedEngineId))
        {
            row.MarkFailed("请选择 OCR 引擎。");
            return;
        }

        if (row.SelectedEngine.IsUnavailable)
        {
            row.MarkFailed($"引擎 '{row.SelectedEngineId}' 当前不可用；请重新选择可用的引擎后再保存。");
            return;
        }

        if (row.SelectedProvider is { IsUnavailable: true })
        {
            row.MarkFailed($"文本层提供器 '{row.SelectedProviderId}' 当前不可用；请重新选择后再保存。");
            return;
        }

        CompositionContext context = await GetCompositionContextAsync();
        int rowRevision = row.EditRevision;
        // Capture UI state + app-level MinerU options on the dispatcher before background IO.
        DeviceMinerUPresetPreferences minerU = _owner.PresentedMinerUPresetPreferences;
        string name = row.Name.Trim();
        string engineId = row.SelectedEngineId;
        string? providerId = row.SelectedProviderId;
        bool applyOnSuccess = row.IsNew || row.PersistedApplyOnSuccess;
        string missingTextPolicy = row.SelectedMissingTextPolicy;
        bool componentsChanged = row.IsNew || forceNewVersion ||
                                 !string.Equals(engineId, row.PersistedEngineId ?? "",
                                     StringComparison.Ordinal) ||
                                 !string.Equals(
                                     OcrPresetCompositionRowViewModel.NormalizeProviderId(providerId),
                                     OcrPresetCompositionRowViewModel.NormalizeProviderId(
                                         row.PersistedProviderId),
                                     StringComparison.Ordinal) ||
                                 !string.Equals(missingTextPolicy,
                                     row.PersistedMissingTextPolicy, StringComparison.Ordinal);
        DeviceOcrPresetEdit edit = new(row.PresetId, row.BaselineVersionId, name, row.PersistedDescription,
            engineId, providerId, applyOnSuccess, missingTextPolicy, componentsChanged);

        row.IsBusy = true;
        try
        {
            DeviceOcrPresetSaveResult save = await Task.Run(() => context.Settings.SavePresetRowAsync(edit, minerU));
            if (!context.IsCurrent())
            {
                return;
            }

            Result<DeviceOcrPresetRow> saved = save.Result;
            if (saved.IsFailure)
            {
                if (rowRevision == row.EditRevision)
                {
                    if (save.CaptureFailed)
                    {
                        row.MarkFailed($"组件配置捕获失败:{saved.ErrorMessage}");
                    }
                    else if (saved.ErrorCode == AppErrorCodes.Conflict)
                    {
                        row.MarkConflict(
                            $"预设在编辑期间已被更新:{saved.ErrorMessage}（请刷新后重试）");
                    }
                    else
                    {
                        row.MarkFailed($"保存失败:{saved.ErrorMessage}");
                    }
                }

                return;
            }

            if (rowRevision != row.EditRevision)
            {
                // The user kept editing while the save was in flight: the persisted baseline
                // still moves forward, but the row stays dirty with the newer edits visible.
                row.ApplyPersisted(saved.Value, _engineOptions, _providerOptions,
                    "已保存（行内容随后又被修改）", true);
                return;
            }

            row.ApplyPersisted(saved.Value, _engineOptions, _providerOptions);
            PresetStatus = $"已保存预设「{saved.Value.Name}」。";
            await RefreshPresetRowsAsync(context, CancellationToken.None);
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    /// <summary>Archives a persisted row; an unsaved row is simply removed from the table.</summary>
    internal async Task ArchivePresetRowAsync(OcrPresetCompositionRowViewModel row)
    {
        if (row.IsNew)
        {
            PresetRows.Remove(row);
            return;
        }

        CompositionContext context = await GetCompositionContextAsync();
        OcrPresetId presetId = row.PresetId!.Value;
        row.IsBusy = true;
        try
        {
            Result archived = await Task.Run(() => context.Settings.ArchivePresetAsync(presetId));
            if (!context.IsCurrent())
            {
                return;
            }

            if (archived.IsFailure)
            {
                row.MarkFailed($"归档失败:{archived.ErrorMessage}");
                return;
            }

            row.MarkArchived();
            PresetStatus = "已归档;历史版本保留。";
            await RefreshPresetRowsAsync(context, CancellationToken.None);
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    private Task AddPresetRow()
    {
        PresetRows.Add(new OcrPresetCompositionRowViewModel(this, _engineOptions, _providerOptions));
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Compatibility surface for existing MainWindow call-sites: MinerU credential state now
    ///     lives on the MinerU component dialog; engine-token notifications no longer own state
    ///     here. Kept as thin no-ops so notification paths compile unchanged.
    /// </summary>
    internal void LoadPersistedToken(string token)
    {
    }

    internal void LoadPersistedCredential(string token)
    {
    }

    /// <summary>
    ///     Reloads preset rows, scope selections, and registry options. Clean rows refresh in
    ///     place; dirty/new rows are never rewritten; presets that vanished stay visible through
    ///     <see cref="OcrPresetCompositionRowViewModel.MarkRemoved" />.
    /// </summary>
    private async Task RefreshPresetRowsAsync(CompositionContext context,
        CancellationToken cancellationToken)
    {
        IDeviceOcrConfigurationScope scope = context.Settings.Configuration;
        // Presets are the only selectable unit: materialize each registered engine's managed
        // default before listing so an unused engine (e.g. RapidOCR) stays reachable here.
        try
        {
            await Task.Run(() => _owner.EnsureOcrDefaultsAsync(scope, cancellationToken),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            PresetStatus = $"预设默认值初始化失败:{exception.Message}";
        }

        Result<DeviceOcrPresetListing> presets = await Task.Run(
            () => context.Settings.ReadPresetRowsAsync(cancellationToken),
            cancellationToken);
        if (presets.IsFailure)
        {
            PresetStatus = $"预设列表不可用:{presets.ErrorMessage}";
            return;
        }

        Result<DeviceOcrSelections> stored = await Task.Run(
            () => _owner.ReadOcrSelectionsAsync(scope, cancellationToken),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested || !context.IsCurrent())
        {
            return;
        }

        ApplyPresetSnapshots(presets.Value.Rows);
        ApplyConfigurationSelections(stored,
            presets.Value.Options
                .Select(option => new OcrPresetOption(option.PresetId, option.Label, option.EngineId)).ToList());
    }

    private void ApplyConfigurationSelections(Result<DeviceOcrSelections> stored, List<OcrPresetOption> options)
    {
        DeviceOcrSelections selections = stored.IsSuccess ? stored.Value : _owner.EmptyOcrSelections;
        bool preserveParallelChoice =
            EnableDifferentOcrPresetsParallel != _persistedSelections.EnableDifferentOcrPresetsParallel;
        _persistedSelections = selections;
        _activePresetOptions = options;

        _isSyncing = true;
        try
        {
            DocumentPresetPicker.Apply(_activePresetOptions, selections.DocumentPresetId);
            PagePresetPicker.Apply(_activePresetOptions, selections.PagePresetId);
            RegionPresetPicker.Apply(_activePresetOptions, selections.RegionPresetId);
            if (!preserveParallelChoice)
            {
                EnableDifferentOcrPresetsParallel = selections.EnableDifferentOcrPresetsParallel;
            }
        }
        finally
        {
            _isSyncing = false;
        }

        PresetStatus = stored.IsFailure ? $"预设选择读取失败:{stored.ErrorMessage}" : null;
        UpdateDirtyState();
    }

    /// <summary>
    ///     Merge pass: clean rows update in place, dirty/unsaved rows are untouched, and rows
    ///     whose preset disappeared are marked removed rather than silently dropped.
    /// </summary>
    private void ApplyPresetSnapshots(IReadOnlyList<DeviceOcrPresetRow> snapshots)
    {
        HashSet<OcrPresetId> seen = [];
        foreach (DeviceOcrPresetRow snapshot in snapshots)
        {
            seen.Add(snapshot.PresetId);
            string? statusOverride = snapshot.VersionReadError is { } error
                ? $"版本读取失败:{error}"
                : snapshot.Version is null
                    ? "无可执行版本"
                    : null;
            OcrPresetCompositionRowViewModel? row = PresetRows.FirstOrDefault(candidate =>
                candidate.PresetId == snapshot.PresetId);
            if (row is null)
            {
                PresetRows.Add(new OcrPresetCompositionRowViewModel(this, _engineOptions,
                    _providerOptions, snapshot, statusOverride));
            }
            else if (!row.IsDirty && !row.IsNew)
            {
                row.ApplyPersisted(snapshot, _engineOptions, _providerOptions, statusOverride);
            }
        }

        foreach (OcrPresetCompositionRowViewModel row in PresetRows)
        {
            if (row is { IsNew: false, IsDirty: false } && !seen.Contains(row.PresetId!.Value))
            {
                row.MarkRemoved();
            }
        }
    }

    private static string? SelectedPresetId(OcrPresetScopePickerViewModel picker)
    {
        return string.IsNullOrWhiteSpace(picker.SelectedOption.PresetId)
            ? null
            : picker.SelectedOption.PresetId;
    }

    private static OcrPresetId? ParsePresetId(string? value)
    {
        return Guid.TryParse(value, out Guid guid) ? new OcrPresetId(guid) : null;
    }

    private void UpdateDirtyState()
    {
        _isDirty = SelectedPresetId(DocumentPresetPicker) != _persistedSelections.DocumentPresetId ||
                   SelectedPresetId(PagePresetPicker) != _persistedSelections.PagePresetId ||
                   SelectedPresetId(RegionPresetPicker) != _persistedSelections.RegionPresetId ||
                   EnableDifferentOcrPresetsParallel != _persistedSelections.EnableDifferentOcrPresetsParallel;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private void MarkDirty(string message)
    {
        _editRevision++;
        SaveState = SettingsSaveState.Dirty;
        Status = message;
    }

    private sealed record CompositionContext(IDeviceOcrSettings Settings, Func<bool> IsCurrent);
}
