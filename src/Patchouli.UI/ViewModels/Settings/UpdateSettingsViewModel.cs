using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class UpdateSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private bool _isConstructing = true;
    private bool _isSyncing;

    public UpdateSettingsViewModel(MainWindowViewModel main)
    {
        _main = main;
        CheckForUpdatesCommand = _main.CheckForUpdatesCommand;
        _isConstructing = false;
    }

    [ObservableProperty] public partial bool AutoCheckEnabled { get; set; } = true;

    [ObservableProperty] public partial string LastCheckText { get; private set; } = UiText.Get("NotCheckedYet");

    partial void OnAutoCheckEnabledChanged(bool value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        SaveNowAsync().Observe("settings", "save-update-check-settings");
    }

    public override bool SupportsEditing => true;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Result<UpdateCheckSettings> result =
                await _main.DeviceUpdateCheckSettings.GetSettingsAsync(cancellationToken);
            if (result.IsFailure)
            {
                SetStatus(UiText.Format("FailedToReadUpdateSettings", result.ErrorMessage));
                return;
            }

            SyncFromSettings(result.Value);
            SetStatus(string.Empty);
        }
        catch (Exception exception)
        {
            SetStatus(UiText.Format("FailedToReadUpdateSettings", exception.Message));
        }
    }

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return LoadAsync();
    }

    public AsyncCommand CheckForUpdatesCommand { get; }

    private async Task SaveNowAsync()
    {
        SaveState = SettingsSaveState.Saving;
        SetStatus(UiText.Get("SavingStatus"));
        try
        {
            Result<UpdateCheckSettings> saved =
                await _main.DeviceUpdateCheckSettings.SaveAutoCheckAsync(AutoCheckEnabled);
            if (saved.IsFailure)
            {
                LastError = saved.ErrorMessage ?? UiText.Get("SaveFailedMessage");
                SaveState = SettingsSaveState.Failed;
                SetStatus(UiText.Format("SaveFailed", LastError));
                return;
            }

            LastError = null;
            SaveState = SettingsSaveState.Saved;
            SyncLastCheckText(saved.Value.LastCheckUtc);
            SetStatus(UiText.Get("SavedMessage"));
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            SaveState = SettingsSaveState.Failed;
            SetStatus(UiText.Format("SaveFailed", exception.Message));
        }
    }

    private void SyncFromSettings(UpdateCheckSettings settings)
    {
        _isSyncing = true;
        try
        {
            AutoCheckEnabled = settings.AutoCheckEnabled;
            SyncLastCheckText(settings.LastCheckUtc);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void SyncLastCheckText(DateTimeOffset? lastCheckUtc)
    {
        LastCheckText = lastCheckUtc.HasValue
            ? UiText.Format("LastChecked", lastCheckUtc.Value.ToLocalTime())
            : UiText.Get("NotCheckedYet");
    }

    private void SetStatus(string message)
    {
        Status = message;
    }
}
