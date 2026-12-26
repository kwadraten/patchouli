using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.Diagnostics;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class MinerUConfigurationDialogViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private HostServices? _services;
    private int _libraryGeneration;
    private int _editVersion;
    private string _persistedToken = "";
    private string _persistedModelVersion;
    private int _persistedPollingTimeoutSeconds;
    private bool _isSyncing;

    public MinerUConfigurationDialogViewModel(MainWindowViewModel main)
    {
        ArgumentNullException.ThrowIfNull(main);
        _main = main;
        Device.DeviceMinerUModelPreferences preferences = main.DeviceSettingsOwner.PresentedMinerUModelPreferences;
        _persistedModelVersion = NormalizeModelVersion(preferences.ModelVersion);
        _persistedPollingTimeoutSeconds = preferences.PollingTimeoutSeconds;
        MinerUModelVersion = _persistedModelVersion;
        MinerUPollingTimeoutSeconds = _persistedPollingTimeoutSeconds;
        SaveCommand = new AsyncCommand(SaveAsync);
        RemoveCredentialCommand = new AsyncCommand(RemoveCredentialAsync);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MinerUCredentialStatus))]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial string MinerUTokenInput { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial string MinerUModelVersion { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial int MinerUPollingTimeoutSeconds { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "";

    [ObservableProperty] public partial string? LastError { get; set; }

    public IReadOnlyList<string> MinerUModelVersionOptions { get; } =
        new ReadOnlyCollection<string>(["vlm", "pipeline"]);

    [ExcludeFromDerivedGeneration] public bool HasPersistedCredential => !string.IsNullOrWhiteSpace(_persistedToken);

    [ExcludeFromDerivedGeneration]
    public string MinerUCredentialStatus =>
        (HasPersistedCredential ? UiText.Get("ProviderCredentialConfigured") : UiText.Get("NoProviderCredential")) +
        (MinerUTokenInput.Trim().Length > 0 && MinerUTokenInput.Trim() != _persistedToken
            ? UiText.Get("NewTokenEnteredSaveToApply")
            : "");

    [ExcludeFromDerivedGeneration] public bool CanEdit => !IsBusy;

    [ExcludeFromDerivedGeneration]
    public bool IsDirty => MinerUTokenInput.Trim() != _persistedToken ||
                           MinerUModelVersion != _persistedModelVersion ||
                           MinerUPollingTimeoutSeconds != _persistedPollingTimeoutSeconds;

    [ExcludeFromDerivedGeneration] public bool CanSave => IsDirty && !IsBusy;

    public AsyncCommand SaveCommand { get; }
    public AsyncCommand RemoveCredentialCommand { get; }

    public Action<bool>? RequestClose { get; set; }

    [ExcludeFromDerivedGeneration]
    private bool IsStaleContext =>
        _services is not null && !_main.IsCurrentLibraryContext(_services, _libraryGeneration);

    public async Task LoadAsync()
    {
        HostServices services = await _main.ServicesAsync();
        Result<string> secret =
            await Task.Run(() => services.Credentials.GetActiveSecretForProviderAsync(ProviderIds.MinerU));
        _services = services;
        _libraryGeneration = _main.LibraryGeneration;
        if (IsStaleContext)
        {
            Status = UiText.Get("LibraryChangedReopenMinerUSettings");
            return;
        }

        string token = secret.IsSuccess ? secret.Value : "";
        _isSyncing = true;
        try
        {
            _persistedToken = token;
            MinerUTokenInput = token;
            Device.DeviceMinerUModelPreferences preferences = _main.DeviceSettingsOwner.PresentedMinerUModelPreferences;
            _persistedModelVersion = NormalizeModelVersion(preferences.ModelVersion);
            MinerUModelVersion = _persistedModelVersion;
            _persistedPollingTimeoutSeconds = preferences.PollingTimeoutSeconds;
            MinerUPollingTimeoutSeconds = _persistedPollingTimeoutSeconds;
        }
        finally
        {
            _isSyncing = false;
        }

        Raise(nameof(HasPersistedCredential));
        Raise(nameof(MinerUCredentialStatus));
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    partial void OnMinerUTokenInputChanged(string value)
    {
        if (!_isSyncing)
        {
            _editVersion++;
        }
    }

    partial void OnMinerUModelVersionChanged(string value)
    {
        if (!_isSyncing)
        {
            _editVersion++;
        }
    }

    partial void OnMinerUPollingTimeoutSecondsChanged(int value)
    {
        if (_isSyncing)
        {
            return;
        }

        _editVersion++;
        int clamped = Math.Clamp(value, 30, 3600);
        if (clamped != value)
        {
            _isSyncing = true;
            MinerUPollingTimeoutSeconds = clamped;
            _isSyncing = false;
        }
    }

    private async Task SaveAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (IsStaleContext)
        {
            LastError = UiText.Get("LibraryChangedReopenMinerUSettingsBeforeSaving");
            Status = UiText.Get("CannotSave");
            return;
        }

        IsBusy = true;
        LastError = null;
        int editVersion = _editVersion;
        try
        {
            string token = MinerUTokenInput.Trim();
            string modelVersion = NormalizeModelVersion(MinerUModelVersion);
            int pollingTimeout = Math.Clamp(MinerUPollingTimeoutSeconds, 30, 3600);
            bool saved = token.Length > 0
                ? await _main.SaveMinerUSettingsAsync(token, modelVersion, pollingTimeout)
                : await _main.SaveMinerUModelSettingsAsync(modelVersion, pollingTimeout);
            if (!saved)
            {
                LastError = UiText.Get("FailedToSaveMinerUSettings");
                Status = UiText.Get("SaveFailedLabel");
                return;
            }

            _persistedModelVersion = modelVersion;
            _persistedPollingTimeoutSeconds = pollingTimeout;
            if (token.Length > 0)
            {
                _persistedToken = token;
            }

            if (IsStaleContext)
            {
                Status = UiText.Get("SettingsSavedLibraryChanged");
                return;
            }

            if (_editVersion == editVersion)
            {
                _isSyncing = true;
                MinerUTokenInput = _persistedToken;
                MinerUModelVersion = modelVersion;
                MinerUPollingTimeoutSeconds = pollingTimeout;
                _isSyncing = false;
                Status = UiText.Get("Saved");
                RequestClose?.Invoke(true);
            }
            else
            {
                Status = UiText.Get("SavedNewEditsDetectedSaveAgain");
            }

            Raise(nameof(HasPersistedCredential));
            Raise(nameof(MinerUCredentialStatus));
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "mineru-config-dialog", nameof(SaveAsync));
            LastError = exception.Message;
            Status = UiText.Get("SaveFailedPrefix") + exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RemoveCredentialAsync()
    {
        if (!HasPersistedCredential || IsBusy)
        {
            return;
        }

        if (IsStaleContext)
        {
            LastError = UiText.Get("LibraryChangedReopenMinerUSettingsBeforeRemoving");
            Status = UiText.Get("CannotRemoveCredentials");
            return;
        }

        IsBusy = true;
        LastError = null;
        int editVersion = _editVersion;
        try
        {
            bool removed = await _main.RemoveMinerUCredentialAsync();
            if (!removed)
            {
                Status = UiText.Get("CredentialsRetained");
                return;
            }

            _persistedToken = "";
            if (IsStaleContext)
            {
                Status = UiText.Get("MinerUCredentialRemovalLibraryChanged");
                return;
            }

            if (_editVersion == editVersion)
            {
                _isSyncing = true;
                MinerUTokenInput = "";
                _isSyncing = false;
            }

            Status = UiText.Get("MinerUCredentialsRemoved");
            Raise(nameof(HasPersistedCredential));
            Raise(nameof(MinerUCredentialStatus));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string NormalizeModelVersion(string? value)
    {
        return string.Equals(value, "pipeline", StringComparison.OrdinalIgnoreCase) ? "pipeline" : "vlm";
    }
}
