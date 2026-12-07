using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

/// <summary>「启动」settings tab: the startup behavior that used to live inside the Library
/// device card. It owns only the <c>Runtime</c> settings category so saving it never rewrites
/// scanning rules or unrelated sections.</summary>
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
        // The next-launch label follows the toggle, including during sync loads and discards.
        Raise(nameof(RuntimeDatabasePath));
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        MarkDirty();
    }

    /// <summary>The database a NEXT launch opens: the remembered choice or the device default. It is this
    /// device's startup preference, never the current session's live path.</summary>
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
        SetStatus("已放弃更改");
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        long revision = _editRevision;
        // Only a path this session successfully opened (or the previously persisted preference) may
        // become the remembered database; a typed-but-failed open must not poison the next launch.
        string? rememberedPath = RememberLastDatabase && !string.IsNullOrWhiteSpace(_main.NextLaunchRuntimeDatabasePath)
            ? Path.GetFullPath(_main.NextLaunchRuntimeDatabasePath)
            : null;

        SaveState = SettingsSaveState.Saving;
        SetStatus("正在保存...");
        SettingsSaveResult saved = await _main.DeviceSettingsOwner.SaveStartupRuntimePreferencesAsync(
            RememberLastDatabase, rememberedPath);
        if (saved.IsSuccess)
        {
            _isDirty = revision != _editRevision;
            SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
            ValidationState = SettingsValidationState.Valid;
            LastError = null;
            SetStatus(IsDirty ? "有未保存的更改" : "已保存");
        }
        else
        {
            SaveState = SettingsSaveState.Failed;
            LastError = saved.ErrorMessage;
            ValidationState = SettingsValidationState.Valid;
            SetStatus($"保存失败：{saved.ErrorMessage}");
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
        SetStatus("有未保存的更改");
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
