using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.UI;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class SyncSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly SettingsDraftStore _draftStore;
    private readonly IDeviceSyncSettings _syncSettings;
    [ExcludeFromDerivedGeneration] private string DraftKey => "sync:" + Path.GetFullPath(_main.RuntimeDatabasePath);
    private IDeviceSyncDraft _persisted;
    private IDeviceSyncDraft _draft;
    private LibraryId? _libraryId;
    private int _libraryGeneration = -1;
    private long _editGeneration;
    private long _loadGeneration;
    private bool _isDirty;
    private bool _isConstructing;
    private bool _isSyncing;
    private readonly ObservableCollection<SyncSettingScopeRowViewModel> _settingScopeRows = new();

    public SyncSettingsViewModel(MainWindowViewModel main)
    {
        _isConstructing = true;
        _main = main;
        _draftStore = new SettingsDraftStore(main.SettingsFilePath);
        _syncSettings = HostServices.CreateDeviceSyncSettings(() => main.AppOptions.Sync, main.UpdateSyncBindingAsync,
            main.SetMetadataLookupSyncEnabledAsync);
        _persisted = _syncSettings.Read();
        _draft = _persisted;
        OpenSyncCenterCommand = new AsyncCommand(main.OpenSyncCenterAsync);
        PublishSnapshotCommand = new AsyncCommand(PublishSnapshotAsync);
        CheckIncomingSnapshotCommand = new AsyncCommand(CheckIncomingSnapshotAsync);
        ExportSnapshotPackageCommand = new AsyncCommand(ExportSnapshotPackageAsync);
        Status = UiText.Get("Saved");
        SyncFromDraft(_draft);
        _isConstructing = false;
    }

    [ExcludeFromDerivedGeneration] public string DeviceId => _draft.Preferences.DeviceId;

    [ObservableProperty] public partial string DeviceName { get; set; } = "";

    partial void OnDeviceNameChanged(string value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        _draft = _draft.WithDeviceName(value);
        MarkDirty();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial string SyncRoot { get; set; } = "";

    partial void OnSyncRootChanged(string value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        _draft = _draft.WithSyncRoot(value);
        MarkDirty();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MetadataLookupScopeText))]
    [NotifyPropertyChangedFor(nameof(MetadataLookupEffectiveSourceText))]
    public partial bool SyncMetadataLookup { get; set; }

    partial void OnSyncMetadataLookupChanged(bool value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        _draft = _draft.WithMetadataLookupSync(value);
        MarkDirty();
        RefreshScopeRows();
    }

    [ExcludeFromDerivedGeneration]
    public string MetadataLookupScopeText =>
        SyncMetadataLookup ? UiText.Get("SyncWithCurrentLibrarySnapshots") : UiText.Get("ThisDeviceOnly");

    [ExcludeFromDerivedGeneration]
    public string MetadataLookupEffectiveSourceText =>
        SyncMetadataLookup ? UiText.Get("LibrarySettingsRecord") : UiText.Get("LocalJSONSettings");

    [ExcludeFromDerivedGeneration]
    public string MetadataLookupSchemaText
    {
        get
        {
            SettingCatalogEntry entry = LibrarySettingCatalog.GetRequired(LibrarySettingKeys.MetadataLookup);
            return $"{entry.SettingKey} · schema {entry.SchemaVersion} · {entry.MergePolicy}";
        }
    }

    public AsyncCommand OpenSyncCenterCommand { get; }
    public AsyncCommand PublishSnapshotCommand { get; }
    public AsyncCommand CheckIncomingSnapshotCommand { get; }
    public AsyncCommand ExportSnapshotPackageCommand { get; }

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<SyncSettingScopeRowViewModel> SettingScopeRows => _settingScopeRows;

    [ExcludeFromDerivedGeneration] public string SnapshotOperationStateText => _main.GetSnapshotOperationStateText();

    [ExcludeFromDerivedGeneration] public string SnapshotOperationMessage => _main.GetSnapshotOperationMessage();

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty;

    public override async Task SaveAsync()
    {
        long editRevision = _editGeneration;
        IDeviceSyncDraft draft = _draft;
        string syncRoot = draft.Preferences.SyncRoot;
        string draftKey = DraftKey;
        int generation = _main.LibraryGeneration;
        string? incompleteReason = string.IsNullOrWhiteSpace(syncRoot) ? UiText.Get("EnterALocalSyncFolder") : null;
        if (incompleteReason is null)
        {
            try
            {
                _ = Path.GetFullPath(syncRoot);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException
                                                  or PathTooLongException)
            {
                incompleteReason = UiText.Format("CorrectTheLocalSyncFolder", exception.Message);
            }
        }

        if (incompleteReason is not null)
        {
            await SaveIncompleteDraftAsync(draft, draftKey, editRevision, incompleteReason);
            return;
        }

        Result<LibraryId> library = await EnsureLibraryIdAsync();
        if (library.IsFailure)
        {
            if (library.ErrorCode == AppErrorCodes.NotFound && generation == _main.LibraryGeneration)
            {
                await SaveIncompleteDraftAsync(draft, draftKey, editRevision,
                    UiText.Get("OpenOrCreateALibraryToFinish"));
                return;
            }

            LastError = library.ErrorMessage;
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("SaveFailed", library.ErrorMessage);
            RaiseState();
            return;
        }

        if (generation != _main.LibraryGeneration)
        {
            LastError = UiText.Get("LibraryChangedReloadSyncSettingsBeforeSaving");
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("SaveFailed", LastError);
            RaiseState();
            return;
        }

        SaveState = SettingsSaveState.Saving;
        Status = UiText.Get("Saving");
        (SettingsSaveResult result, IDeviceSyncDraft? savedDraft) = await _syncSettings.SaveAsync(library.Value,
            _persisted, draft, () => generation == _main.LibraryGeneration);

        if (result.IsSuccess && savedDraft is not null)
        {
            await _draftStore.WriteAsync<JsonObject>(draftKey, null);
            _persisted = savedDraft;
            if (editRevision == _editGeneration && generation == _main.LibraryGeneration)
            {
                SyncFromDraft(_persisted);
                _isDirty = false;
            }

            LastError = null;
            ValidationState = SettingsValidationState.Valid;
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            Status = UiText.Get("Saved");
        }
        else
        {
            LastError = result.ErrorMessage;
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("SaveFailed", result.ErrorMessage);
        }

        RaiseState();
    }

    private async Task SaveIncompleteDraftAsync(IDeviceSyncDraft draft, string key, long revision, string reason)
    {
        await _draftStore.WriteAsync(key, draft.Serialize());
        _persisted = draft;
        _isDirty = revision != _editGeneration;
        LastError = reason;
        ValidationState = SettingsValidationState.Invalid;
        SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
        Status = UiText.Format("DraftSaved", reason);
        RaiseState();
    }

    public override Task DiscardAsync()
    {
        _editGeneration++;
        _loadGeneration++;
        SyncFromDraft(_persisted);
        _isDirty = false;
        SaveState = SettingsSaveState.Clean;
        Status = UiText.Get("ChangesDiscarded");
        RaiseState();
        return Task.CompletedTask;
    }

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (IsDirty)
        {
            Status = UiText.Get("UnsavedSyncSettingsCurrentDraftRetained");
            return;
        }

        long loadGeneration = ++_loadGeneration;
        long editGeneration = _editGeneration;
        int generation = _main.LibraryGeneration;
        JsonObject? serializedDraft = await _draftStore.ReadAsync<JsonObject>(DraftKey, cancellationToken);
        if (serializedDraft is not null && loadGeneration == _loadGeneration && editGeneration == _editGeneration &&
            generation == _main.LibraryGeneration && !IsDirty)
        {
            IDeviceSyncDraft savedForm = _syncSettings.RestoreDraft(serializedDraft);
            _persisted = savedForm;
            SyncFromDraft(savedForm);
            ValidationState = SettingsValidationState.Invalid;
            LastError = string.IsNullOrWhiteSpace(savedForm.Preferences.SyncRoot)
                ? UiText.Get("EnterALocalSyncFolder")
                : UiText.Get("OpenOrCreateALibraryThenConfirm");
            SaveState = SettingsSaveState.Saved;
            Status = UiText.Format("DraftRestored", LastError);
            RaiseState();
            return;
        }

        Result<LibraryId> library = await EnsureLibraryIdAsync(cancellationToken);
        if (loadGeneration != _loadGeneration ||
            editGeneration != _editGeneration ||
            IsDirty ||
            generation != _main.LibraryGeneration)
        {
            return;
        }

        if (library.IsFailure)
        {
            LastError = library.ErrorMessage;
            SaveState = SettingsSaveState.Failed;
            Status = UiText.Format("LoadFailed", library.ErrorMessage);
            RaiseState();
            return;
        }

        _persisted = _syncSettings.Read(library.Value);
        SyncFromDraft(_persisted);
        _isDirty = false;
        LastError = null;
        SaveState = SettingsSaveState.Clean;
        Status = UiText.Get("SyncSettingsLoaded");
        RaiseState();
    }

    private void MarkDirty()
    {
        _editGeneration++;
        _loadGeneration++;
        _isDirty = true;
        SaveState = SettingsSaveState.Dirty;
        Status = UiText.Get("UnsavedChanges");
        RaiseState();
    }

    private void RaiseState()
    {
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    public void NotifyLibraryContextChanged()
    {
        _loadGeneration++;
        _libraryId = null;
        _libraryGeneration = -1;
        if (IsDirty)
        {
            return;
        }

        _persisted = _syncSettings.Read();
        SyncFromDraft(_persisted);
        SaveState = SettingsSaveState.Clean;
        Status = UiText.Get("SyncSettingsWillRefreshWhenTheNew");
        RaiseState();
    }

    private async Task<Result<LibraryId>> EnsureLibraryIdAsync(CancellationToken cancellationToken = default)
    {
        int generation = _main.LibraryGeneration;
        if (_libraryId is not null && _libraryGeneration == generation)
        {
            return Result<LibraryId>.Success(_libraryId.Value);
        }

        HostServices services = await _main.ServicesAsync();
        Result<LibraryMetadata> library =
            await Task.Run(() => services.Library.GetCurrentLibraryAsync(cancellationToken), cancellationToken);
        if (library.IsFailure)
        {
            return Result<LibraryId>.Failure(library.ErrorCode!, library.ErrorMessage!);
        }

        if (generation != _main.LibraryGeneration)
        {
            return Result<LibraryId>.Failure(AppErrorCodes.InvalidState,
                "The active library changed while loading settings.");
        }

        _libraryId = library.Value.LibraryId;
        _libraryGeneration = generation;
        return Result<LibraryId>.Success(_libraryId.Value);
    }

    private void SyncFromDraft(IDeviceSyncDraft draft)
    {
        _isSyncing = true;
        _draft = draft;
        DeviceSyncPreferences preferences = draft.Preferences;
        DeviceName = preferences.DeviceName;
        SyncRoot = preferences.SyncRoot;
        SyncMetadataLookup = preferences.EnabledSettingKeys.Contains(LibrarySettingKeys.MetadataLookup,
            StringComparer.Ordinal);
        _isSyncing = false;
        Raise(nameof(DeviceId));
        RefreshScopeRows();
    }

    private void RefreshScopeRows()
    {
        _settingScopeRows.Clear();
        IReadOnlyList<string> enabledKeys = _draft.Preferences.EnabledSettingKeys;
        foreach (SettingCatalogEntry entry in LibrarySettingCatalog.All)
        {
            bool enabled = entry.IsSnapshotEligible &&
                           enabledKeys.Contains(entry.SettingKey, StringComparer.Ordinal);
            _settingScopeRows.Add(new SyncSettingScopeRowViewModel(entry, enabled));
        }

        Raise(nameof(SettingScopeRows));
    }

    public void NotifySnapshotStateChanged()
    {
        Raise(nameof(SnapshotOperationStateText));
        Raise(nameof(SnapshotOperationMessage));
    }

    private async Task PublishSnapshotAsync()
    {
        if (!CanRunOperation())
        {
            return;
        }

        await _main.OpenSyncCenterAsync();
        await _main.Snapshot.PublishCommand.ExecuteAsync();
    }

    private async Task CheckIncomingSnapshotAsync()
    {
        if (!CanRunOperation())
        {
            return;
        }

        await _main.OpenSyncCenterAsync();
        await _main.Snapshot.CheckCurrentCommand.ExecuteAsync();
    }

    private async Task ExportSnapshotPackageAsync()
    {
        if (!CanRunOperation())
        {
            return;
        }

        await _main.OpenSyncCenterAsync();
    }

    private bool CanRunOperation()
    {
        if (!IsDirty)
        {
            return true;
        }

        LastError = UiText.Get("SaveOrDiscardSyncSettingsBeforeSyncing");
        Status = LastError;
        RaiseState();
        return false;
    }
}

public sealed class SyncSettingScopeRowViewModel
{
    public SyncSettingScopeRowViewModel(SettingCatalogEntry entry, bool enabled)
    {
        SettingKey = entry.SettingKey;
        DisplayName = DisplayNameFor(entry.SettingKey);
        AllowedSyncText = entry.IsSnapshotEligible ? UiText.Get("AllowLibrarySync") : UiText.Get("SyncUnavailable");
        EnabledText = entry.IsSnapshotEligible
            ? enabled ? UiText.Get("Enabled") : UiText.Get("NotEnabled")
            : UiText.Get("Exclude");
        OwnerText = OwnerTextFor(entry);
        SourceText = SourceTextFor(entry, enabled);
        SchemaText = $"schema {entry.SchemaVersion} · {entry.MergePolicy}";
    }

    public string SettingKey { get; }
    public string DisplayName { get; }
    public string AllowedSyncText { get; }
    public string EnabledText { get; }
    public string OwnerText { get; }
    public string SourceText { get; }
    public string SchemaText { get; }

    private static string DisplayNameFor(string settingKey)
    {
        return settingKey switch
        {
            LibrarySettingKeys.MetadataLookup => UiText.Get("MetadataSourcePriority"),
            "runtime" => UiText.Get("RuntimePathsAndStartupOptions"),
            "mineru" => UiText.Get("MinerUProviderSettings"),
            "ui" => UiText.Get("InterfacePreferences"),
            "file_scanning" => UiText.Get("FileScanExclusions"),
            "sync_binding" => UiText.Get("SyncRootBinding"),
            "mcp" => UiText.Get("MCPServiceSettings"),
            "credentials" => UiText.Get("ProviderCredentials"),
            "device_bindings" => UiText.Get("DeviceRootBinding"),
            "snapshot_runtime_state" => UiText.Get("SnapshotRuntimeStatus"),
            _ => settingKey
        };
    }

    private static string OwnerTextFor(SettingCatalogEntry entry)
    {
        if (entry.Scope == SettingStorageScope.RuntimeOnly)
        {
            return UiText.Get("Runtime");
        }

        return entry.IsSnapshotEligible ? UiText.Get("LibrarySettingsRecord") : UiText.Get("LocalDeviceSettings");
    }

    private static string SourceTextFor(SettingCatalogEntry entry, bool enabled)
    {
        if (entry.IsSecret)
        {
            return UiText.Get("LocalEncryptionAndRedaction");
        }

        if (entry.Scope == SettingStorageScope.RuntimeOnly)
        {
            return UiText.Get("RuntimeStateExcludedFromSnapshots");
        }

        return entry.IsSnapshotEligible && enabled
            ? UiText.Get("PublishAndReceiveWithContentSnapshots")
            : UiText.Get("LocalJSONOrDeviceBinding");
    }
}
