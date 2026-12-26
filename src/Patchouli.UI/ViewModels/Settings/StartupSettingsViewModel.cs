using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class StartupSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private bool _isConstructing;
    private bool _isSyncing;
    private bool _isDirty;
    private long _editRevision;

    public StartupSettingsViewModel(MainWindowViewModel main)
    {
        _isConstructing = true;
        _main = main;
        RememberLastDatabase = main.DeviceSettingsOwner.PresentedRuntimePreferences.RememberLastDatabase;
        _isConstructing = false;
    }

    [ObservableProperty] public partial bool RememberLastDatabase { get; set; }

    partial void OnRememberLastDatabaseChanged(bool value)
    {
        Raise(nameof(RuntimeDatabasePath));
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        MarkDirty();
    }

    [ExcludeFromDerivedGeneration]
    public string RuntimeDatabasePath => RememberLastDatabase
        ? _main.NextLaunchRuntimeDatabasePath
        : _main.DefaultRuntimeDatabasePath;

    public void NotifyRuntimeDatabasePathChanged()
    {
        Raise(nameof(RuntimeDatabasePath));
    }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty;

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!_isDirty)
        {
            _isSyncing = true;
            try
            {
                RememberLastDatabase = _main.DeviceSettingsOwner.PresentedRuntimePreferences.RememberLastDatabase;
            }
            finally
            {
                _isSyncing = false;
            }
        }

        Raise(nameof(RuntimeDatabasePath));
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        _isSyncing = true;
        try
        {
            RememberLastDatabase = _main.DeviceSettingsOwner.PresentedRuntimePreferences.RememberLastDatabase;
        }
        finally
        {
            _isSyncing = false;
        }

        _isDirty = false;
        SaveState = SettingsSaveState.Clean;
        LastError = null;
        SetStatus(UiText.Get("ChangesDiscarded"));
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        long revision = _editRevision;
        string? rememberedPath = RememberLastDatabase && !string.IsNullOrWhiteSpace(_main.NextLaunchRuntimeDatabasePath)
            ? Path.GetFullPath(_main.NextLaunchRuntimeDatabasePath)
            : null;

        SaveState = SettingsSaveState.Saving;
        SetStatus(UiText.Get("Saving"));
        SettingsSaveResult saved = await _main.DeviceSettingsOwner.SaveStartupRuntimePreferencesAsync(
            RememberLastDatabase, rememberedPath);
        if (saved.IsSuccess)
        {
            _isDirty = revision != _editRevision;
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            ValidationState = SettingsValidationState.Valid;
            LastError = null;
            SetStatus(IsDirty ? UiText.Get("UnsavedChanges") : UiText.Get("Saved"));
        }
        else
        {
            SaveState = SettingsSaveState.Failed;
            LastError = saved.ErrorMessage;
            ValidationState = SettingsValidationState.Valid;
            SetStatus(UiText.Format("SaveFailed", saved.ErrorMessage));
        }

        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private void MarkDirty()
    {
        _editRevision++;
        _isDirty = true;
        SaveState = SettingsSaveState.Dirty;
        LastError = null;
        SetStatus(UiText.Get("UnsavedChanges"));
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private void SetStatus(string text)
    {
        Status = text;
        if (!string.IsNullOrWhiteSpace(text))
        {
            _main.Report(text);
        }
    }
}
