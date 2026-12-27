using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class LibrarySettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly ObservableCollection<FileSearchRootSettingsRowViewModel> _fileSearchRoots = new();
    private string _persistedExclusionPatternsText;
    private bool _isDirty;
    private bool _isConstructing;
    private bool _isSyncing;
    private long _editRevision;
    private readonly SettingsDraftStore _draftStore;

    private sealed record LibraryDraft(string ExclusionPatternsText);

    public LibrarySettingsViewModel(MainWindowViewModel main)
    {
        _isConstructing = true;
        _main = main;
        RemoteSharing = main.RemoteLibrary.Sharing;
        _draftStore = new SettingsDraftStore(main.SettingsFilePath);
        AddFileSearchRootCommand = new AsyncCommand(AddFileSearchRootAsync);
        RescanFileSearchRootsCommand = new AsyncCommand(RescanFileSearchRootsAsync);
        _persistedExclusionPatternsText =
            string.Join(Environment.NewLine, _main.DeviceSettingsOwner.PresentedFileScanningExclusionPatterns);
        ExclusionPatternsText = _persistedExclusionPatternsText;
        _isConstructing = false;
        LoadFileSearchRootsAsync().Observe(nameof(LibrarySettingsViewModel), nameof(LoadFileSearchRootsAsync));
    }

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        RemoteSharing.RefreshStatus();
        long revision = _editRevision;
        LibraryDraft? draft = await _draftStore.ReadAsync<LibraryDraft>("library", cancellationToken);
        if (!IsDirty && revision == _editRevision && draft is not null)
        {
            _isSyncing = true;
            ExclusionPatternsText = draft.ExclusionPatternsText;
            _isSyncing = false;
            ValidationState = SettingsValidationState.Invalid;
            LastError = UiText.Get("CompleteTheExclusionRules");
            Status = UiText.Get("DraftRestoredCompleteTheExclusionRules");
        }

        await LoadFileSearchRootsAsync();
    }

    public async Task LoadFileSearchRootsAsync()
    {
        _fileSearchRoots.Clear();
        if (!_main.HasOpenRuntimeDatabase)
        {
            Raise(nameof(FileSearchRoots));
            return;
        }

        IDeviceLibrarySearchRoots searchRoots = await _main.DeviceLibrarySearchRootsAsync();
        Result<IReadOnlyList<FileSearchRoot>> roots = await searchRoots.ListAsync();
        if (!searchRoots.IsCurrent)
        {
            return;
        }

        if (roots.IsFailure)
        {
            SetStatus(roots.ErrorMessage ?? UiText.Get("CannotReadFileSearchRoots"));
            return;
        }

        foreach (FileSearchRoot root in roots.Value)
        {
            _fileSearchRoots.Add(new FileSearchRootSettingsRowViewModel(this, root));
        }

        Raise(nameof(FileSearchRoots));
    }

    [ExcludeFromDerivedGeneration] public string RuntimeDatabasePath => _main.RuntimeDatabasePath;

    [ExcludeFromDerivedGeneration] public string DefaultSyncRootPath => _main.DefaultSyncRootPath;

    public CatalogSharingViewModel RemoteSharing { get; }

    public void NotifyRuntimeDatabasePathChanged()
    {
        Raise(nameof(RuntimeDatabasePath));
    }

    [ObservableProperty] public partial string FileSearchRootInput { get; set; } = "";

    [ObservableProperty] public partial string ExclusionPatternsText { get; set; } = "";

    partial void OnExclusionPatternsTextChanged(string value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        MarkDirty();
    }

    [ObservableProperty] public partial SelectedFileSearchRoot? SelectedFileSearchRoot { get; set; }

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<FileSearchRootSettingsRowViewModel> FileSearchRoots => _fileSearchRoots;

    public AsyncCommand AddFileSearchRootCommand { get; }
    public AsyncCommand RescanFileSearchRootsCommand { get; }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty;

    public override Task DiscardAsync()
    {
        _isSyncing = true;
        try
        {
            ExclusionPatternsText = _persistedExclusionPatternsText;
        }
        finally
        {
            _isSyncing = false;
        }

        _isDirty = false;
        Raise(nameof(ExclusionPatternsText));
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        SaveState = SettingsSaveState.Clean;
        SetStatus(UiText.Get("ChangesDiscarded"));
        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        long revision = _editRevision;
        LibraryDraft draft = new(ExclusionPatternsText);
        SaveState = SettingsSaveState.Saving;
        Status = UiText.Get("Saving");
        string[] patterns = draft.ExclusionPatternsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries |
                                                                            StringSplitOptions.TrimEntries);
        if (!MainWindowViewModel.TryValidateDeviceExclusionPatterns(patterns, out string? error))
        {
            await _draftStore.WriteAsync("library", draft);
            _isDirty = revision != _editRevision;
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            ValidationState = SettingsValidationState.Invalid;
            SetStatus(UiText.Format("DraftSavedCompleteExclusionRules", error));
            LastError = error;
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
            return;
        }

        SettingsSaveResult saved = await _main.DeviceSettingsOwner.SaveFileScanningExclusionPatternsAsync(patterns);
        if (saved.IsSuccess)
        {
            await _draftStore.WriteAsync<LibraryDraft>("library", null);
            _persistedExclusionPatternsText = draft.ExclusionPatternsText;
            _isDirty = revision != _editRevision;
            LastError = null;
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            ValidationState = SettingsValidationState.Valid;
            SetStatus(UiText.Get("Saved"));
        }
        else
        {
            LastError = saved.ErrorMessage;
            SaveState = SettingsSaveState.Failed;
            SetStatus(UiText.Format("SaveFailed", saved.ErrorMessage));
        }

        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        await Task.CompletedTask;
    }

    private void SetStatus(string text)
    {
        Status = text;
        if (!string.IsNullOrWhiteSpace(text))
        {
            _main.Report(text);
        }
    }

    private void MarkDirty()
    {
        _editRevision++;
        _isDirty = true;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        SaveState = SettingsSaveState.Dirty;
        Status = UiText.Get("UnsavedChanges");
    }

    private async Task AddFileSearchRootAsync()
    {
        if (SelectedFileSearchRoot is null)
        {
            return;
        }

        SetStatus(UiText.Get("RegisteringAndScanningFileSearchRoot"));
        try
        {
            IDeviceLibrarySearchRoots searchRoots = await _main.DeviceLibrarySearchRootsAsync();
            SelectedFileSearchRoot selectedRoot = SelectedFileSearchRoot;
            Result<FileSearchRoot> added = await searchRoots.AddAsync(selectedRoot);
            await _main.LogOperationAsync("file-scan",
                $"Search root registration (trigger=add-root): {selectedRoot.DisplayPath} -> " +
                (added.IsSuccess ? "registered" : $"{added.ErrorCode}: {added.ErrorMessage}"));
            if (added.IsFailure && added.ErrorCode != AppErrorCodes.InvalidState)
            {
                SetStatus(added.ErrorMessage ?? UiText.Get("FileSearchRootRegistrationFailed"));
                return;
            }

            FileSearchRootInput = "";
            SelectedFileSearchRoot = null;

            await LoadFileSearchRootsAsync();
            await _main.RefreshSidebarPathsAsync();
            await _main.RescanDeviceFileSearchRootsAsync(UiText.Get("SearchRootRegisteredAndRescanComplete"),
                "add-root");
            SetStatus(added.IsSuccess
                ? UiText.Get("SearchRootRegisteredAndScanResultsRecorded")
                : UiText.Get("SearchRootExistsStatusRefreshed"));
        }
        catch (Exception ex)
        {
            SetStatus(UiText.Format("SaveFailed", ex.Message));
        }
    }

    private async Task RescanFileSearchRootsAsync()
    {
        Result<DeviceFileSearchRootRescanSummary> result =
            await _main.RescanDeviceFileSearchRootsAsync(UiText.Get("ManualRescanComplete"));
        if (result.IsSuccess)
        {
            await LoadFileSearchRootsAsync();
            string message = UiText.Format("RescanCompleteAddedExistingFailed", result.Value.ImportedPdfCount,
                result.Value.SkippedKnownPdfCount, result.Value.FailedPdfCount);
            if (result.Value.PendingDownloadCount > 0)
            {
                message += " " + UiText.Format("RescanPendingDownloads", result.Value.PendingDownloadCount);
            }

            SetStatus(message);
        }
    }

    internal async Task DeleteFileSearchRootAsync(FileSearchRootId rootId, string rootPath)
    {
        ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("RemoveSearchDirectory"),
                UiText.Format("StopTrackingThisFolderImportedItemsWill", rootPath),
                UiText.Get("Remove"),
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        IDeviceLibrarySearchRoots searchRoots = await _main.DeviceLibrarySearchRootsAsync();
        Result deleted = await searchRoots.DeleteAsync(rootId);
        if (deleted.IsFailure)
        {
            SetStatus(deleted.ErrorMessage ?? UiText.Get("FailedToRemoveFileSearchRoot"));
            return;
        }

        await LoadFileSearchRootsAsync();
        await _main.RefreshSidebarPathsAsync();
        SetStatus(UiText.Format("RemovedFileSearchRoot", rootPath));
    }

    internal async Task MoveFileSearchRootAsync(FileSearchRootId rootId, int direction)
    {
        int index = -1;
        for (int i = 0; i < _fileSearchRoots.Count; i++)
        {
            if (_fileSearchRoots[i].RootId.Equals(rootId))
            {
                index = i;
                break;
            }
        }

        int target = index + direction;
        if (index < 0 || target < 0 || target >= _fileSearchRoots.Count)
        {
            return;
        }

        IDeviceLibrarySearchRoots searchRoots = await _main.DeviceLibrarySearchRootsAsync();
        List<FileSearchRootId> orderedIds = _fileSearchRoots.Select(row => row.RootId).ToList();
        (orderedIds[index], orderedIds[target]) = (orderedIds[target], orderedIds[index]);
        Result reordered = await searchRoots.SetOrderAsync(orderedIds);
        if (reordered.IsFailure)
        {
            SetStatus(reordered.ErrorMessage ?? UiText.Get("FailedToSaveSearchRootOrder"));
            return;
        }

        await LoadFileSearchRootsAsync();
        SetStatus(UiText.Get("SearchRootOrderChanged"));
    }
}

public sealed partial class FileSearchRootSettingsRowViewModel : ViewModelBase
{
    private readonly LibrarySettingsViewModel _parent;

    public FileSearchRootSettingsRowViewModel(LibrarySettingsViewModel parent, FileSearchRoot root)
    {
        _parent = parent;
        RootId = root.RootId;
        RootPath = root.RootPath;
        DeleteCommand = new AsyncCommand(() => _parent.DeleteFileSearchRootAsync(RootId, RootPath));
        MoveUpCommand = new AsyncCommand(() => _parent.MoveFileSearchRootAsync(RootId, -1));
        MoveDownCommand = new AsyncCommand(() => _parent.MoveFileSearchRootAsync(RootId, 1));
    }

    public FileSearchRootId RootId { get; }
    public string RootPath { get; }
    public AsyncCommand DeleteCommand { get; }
    public AsyncCommand MoveUpCommand { get; }
    public AsyncCommand MoveDownCommand { get; }
}
