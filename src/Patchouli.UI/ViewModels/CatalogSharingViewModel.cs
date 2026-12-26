using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Library;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels;

public sealed partial class CatalogSharingViewModel : ViewModelBase
{
    private const int DefaultTtlMinutes = 15;
    private const int MaxTtlMinutes = 525600;
    private readonly Func<ICatalogPeerControl?> _control;
    private readonly Func<bool> _canShare;
    private readonly Func<string, Task> _copy;
    private readonly Func<bool, int, string, bool, int, Task>? _persistSettings;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private string? _handle;
    private string _appliedPersistentToken = "";
    private bool _appliedPersistentReadOnly;
    private bool _configuredEnabled;
    private bool _loadingSettings;
    private bool _hasLoadedSettings;
    [ObservableProperty] private int _port = 4537;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] public partial bool IsListening { get; private set; }
    [ObservableProperty] [JsonIgnore] public partial string PersistentToken { get; set; } = "";
    [ObservableProperty] public partial bool PersistentReadOnly { get; set; }
    [ObservableProperty] public partial int ShortLivedTtlMinutes { get; set; } = DefaultTtlMinutes;
    [ObservableProperty] public partial bool ShortLivedReadOnly { get; set; }
    [ObservableProperty] [JsonIgnore] public partial string IssuedSecret { get; private set; } = "";
    [ObservableProperty] private string _expiresLabel = "";
    [ObservableProperty] private string _statusText = UiText.Get("SharingStoppedActiveRequests0IdleConnections");
    [ExcludeFromDerivedGeneration] public bool HasSecret => IssuedSecret.Length != 0;
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand IssueCommand { get; }
    public AsyncCommand RevokeCommand { get; }
    public AsyncCommand CopyCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand GeneratePersistentTokenCommand { get; }
    public AsyncCommand ApplyPersistentTokenCommand { get; }
    public AsyncCommand ClearPersistentTokenCommand { get; }
    public AsyncCommand CopyPersistentTokenCommand { get; }
    public RelayCommand SetShortLivedTtl15Command { get; }
    public RelayCommand SetShortLivedTtl60Command { get; }

    public CatalogSharingViewModel(Func<ICatalogPeerControl?> control, Func<bool> canShare, Func<string, Task> copy)
        : this(control, canShare, copy, null)
    {
    }

    public CatalogSharingViewModel(Func<ICatalogPeerControl?> control, Func<bool> canShare, Func<string, Task> copy,
        Func<bool, int, string, bool, int, Task>? persistSettings)
    {
        _control = control;
        _canShare = canShare;
        _copy = copy;
        _persistSettings = persistSettings;
        ToggleCommand = new AsyncCommand(ToggleAsync, () => !Busy && (Enabled || _canShare()));
        IssueCommand = new AsyncCommand(IssueAsync, () => !Busy && IsListening && _canShare() && _handle is null);
        RevokeCommand = new AsyncCommand(RevokeAsync, () => !Busy && _handle is not null);
        CopyCommand = new AsyncCommand(CopyAsync, () => !Busy && HasSecret);
        RefreshCommand = new AsyncCommand(() =>
        {
            RefreshStatus();
            return Task.CompletedTask;
        }, () => !Busy);
        GeneratePersistentTokenCommand = new AsyncCommand(
            () => SavePersistentCredentialAsync("pc1." + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32))),
            CanEditPersistentCredential);
        ApplyPersistentTokenCommand = new AsyncCommand(
            () => SavePersistentCredentialAsync(PersistentToken), CanEditPersistentCredential);
        ClearPersistentTokenCommand = new AsyncCommand(() => SavePersistentCredentialAsync(""),
            () => CanEditPersistentCredential() &&
                  (PersistentToken.Length != 0 || _appliedPersistentToken.Length != 0));
        CopyPersistentTokenCommand = new AsyncCommand(() => CopyCredentialAsync(PersistentToken),
            () => !Busy && !string.IsNullOrWhiteSpace(PersistentToken));
        SetShortLivedTtl15Command = new RelayCommand(_ => ShortLivedTtlMinutes = DefaultTtlMinutes);
        SetShortLivedTtl60Command = new RelayCommand(_ => ShortLivedTtlMinutes = 60);
        RefreshStatus();
    }

    public void LoadSettings(bool enabled, int port, string persistentToken, bool persistentReadOnly,
        int shortLivedTtlMinutes)
    {
        _loadingSettings = true;
        try
        {
            _hasLoadedSettings = true;
            _configuredEnabled = enabled;
            Enabled = enabled;
            Port = Math.Clamp(port, 1, 65535);
            _appliedPersistentToken = PersistentToken = persistentToken;
            _appliedPersistentReadOnly = PersistentReadOnly = persistentReadOnly;
            ShortLivedTtlMinutes = Math.Clamp(shortLivedTtlMinutes, 1, MaxTtlMinutes);
            NotifyCommands();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    internal async Task StartConfiguredSharingAsync()
    {
        await _settingsGate.WaitAsync();
        bool wasBusy = Busy;
        try
        {
            if (_configuredEnabled && _canShare() &&
                _control() is { } control && control.Status.State != CatalogPeerState.Listening)
            {
                Busy = true;
                int port = Port;
                await Task.Run(() => control.StartAsync(port));
            }

            UpdateStatus();
        }
        catch (Exception)
        {
            UpdateStatus();
            StatusText = UiText.Get("CannotStartRemoteAccessCheckTheLocal");
            throw;
        }
        finally
        {
            _settingsGate.Release();
            Busy = wasBusy;
        }
    }

    private bool CanEditPersistentCredential()
    {
        return !Busy && _canShare();
    }

    partial void OnPortChanged(int value)
    {
        SavePreferences();
    }

    partial void OnShortLivedTtlMinutesChanged(int value)
    {
        SavePreferences();
    }

    partial void OnPersistentTokenChanged(string value)
    {
        ClearPersistentTokenCommand?.NotifyCanExecuteChanged();
        CopyPersistentTokenCommand?.NotifyCanExecuteChanged();
    }

    partial void OnBusyChanged(bool value)
    {
        NotifyCommands();
    }

    partial void OnIssuedSecretChanged(string value)
    {
        Raise(nameof(HasSecret));
        CopyCommand?.NotifyCanExecuteChanged();
    }

    private void NotifyCommands()
    {
        ToggleCommand?.NotifyCanExecuteChanged();
        IssueCommand?.NotifyCanExecuteChanged();
        RevokeCommand?.NotifyCanExecuteChanged();
        CopyCommand?.NotifyCanExecuteChanged();
        RefreshCommand?.NotifyCanExecuteChanged();
        GeneratePersistentTokenCommand?.NotifyCanExecuteChanged();
        ApplyPersistentTokenCommand?.NotifyCanExecuteChanged();
        ClearPersistentTokenCommand?.NotifyCanExecuteChanged();
        CopyPersistentTokenCommand?.NotifyCanExecuteChanged();
    }

    public void ClearSecret()
    {
        IssuedSecret = "";
    }

    public void RefreshStatus()
    {
        ClearSecret();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        CatalogPeerStatus snapshot = _control()?.Status ?? new CatalogPeerStatus(CatalogPeerState.Stopped, null, 0);
        IsListening = snapshot.State == CatalogPeerState.Listening;
        Enabled = _hasLoadedSettings ? _configuredEnabled : IsListening;
        Raise(nameof(Enabled));
        if (!_hasLoadedSettings)
        {
            _configuredEnabled = IsListening;
            if (_persistSettings is null && snapshot.Endpoint is not null)
            {
                Port = new Uri(snapshot.Endpoint).Port;
            }
        }

        if (!IsListening)
        {
            _handle = null;
            ClearSecret();
            ExpiresLabel = "";
        }

        StatusText = snapshot.State switch
        {
            CatalogPeerState.Listening => UiText.Format("ActiveRequestsIdleConnectionsExcluded", snapshot.Endpoint,
                snapshot.ActiveRequests),
            CatalogPeerState.Error => UiText.Format("SharingFailed", snapshot.ErrorCode),
            _ => UiText.Get("SharingStoppedActiveRequests0IdleConnections")
        };
        NotifyCommands();
    }

    private Task ToggleAsync()
    {
        return ChangeSettingsAsync(async () =>
        {
            ClearSecret();
            ICatalogPeerControl control = _control() ?? throw new InvalidOperationException();
            if (Enabled)
            {
                await control.StopAsync();
                _configuredEnabled = false;
            }
            else
            {
                await control.StartAsync(Port);
                _configuredEnabled = true;
            }

            await PersistSettingsAsync();
        }, UiText.Get("SharingFailedCheckTheLocalLibraryPort"));
    }

    private Task SavePersistentCredentialAsync(string token)
    {
        return ChangeSettingsAsync(async () =>
        {
            ICatalogPeerControl control = _control() ?? throw new InvalidOperationException();
            string savedToken = string.IsNullOrWhiteSpace(token) ? "" : token;
            bool readOnly = PersistentReadOnly;
            await control.SetPersistentCredentialAsync(savedToken.Length == 0 ? null : savedToken, readOnly);
            _appliedPersistentToken = PersistentToken = savedToken;
            _appliedPersistentReadOnly = readOnly;
            await PersistSettingsAsync();
        }, UiText.Get("LongTermCredentialApplyFailed"));
    }

    private async Task ChangeSettingsAsync(Func<Task> change, string errorMessage)
    {
        if (Busy)
        {
            return;
        }

        Busy = true;
        await _settingsGate.WaitAsync();
        try
        {
            await change();
            UpdateStatus();
        }
        catch (Exception)
        {
            UpdateStatus();
            StatusText = errorMessage;
        }
        finally
        {
            _settingsGate.Release();
            Busy = false;
        }
    }

    private void SavePreferences()
    {
        if (!_loadingSettings && _persistSettings is not null)
        {
            SavePreferencesAsync().Observe("catalog-peer", "save-preferences");
        }
    }

    private async Task SavePreferencesAsync()
    {
        await _settingsGate.WaitAsync();
        try
        {
            await PersistSettingsAsync();
        }
        catch (Exception)
        {
            StatusText = UiText.Get("CannotSaveRemoteAccessSettings");
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    private Task PersistSettingsAsync()
    {
        return _persistSettings?.Invoke(_configuredEnabled, Math.Clamp(Port, 1, 65535),
            _appliedPersistentToken, _appliedPersistentReadOnly,
            Math.Clamp(ShortLivedTtlMinutes, 1, MaxTtlMinutes)) ?? Task.CompletedTask;
    }

    private async Task IssueAsync()
    {
        Busy = true;
        ClearSecret();
        try
        {
            ICatalogPeerControl control = _control() ?? throw new InvalidOperationException();
            TimeSpan lifetime = TimeSpan.FromMinutes(Math.Clamp(ShortLivedTtlMinutes, 1, MaxTtlMinutes));
            CatalogPeerCredentialGrant grant = ShortLivedReadOnly || lifetime != TimeSpan.FromMinutes(DefaultTtlMinutes)
                ? await control.IssueCredentialAsync(lifetime, ShortLivedReadOnly)
                : await control.IssueCredentialAsync(lifetime);
            _handle = grant.Handle;
            ExpiresLabel = UiText.Format("ValidUntil", grant.ExpiresAt.ToLocalTime());
            UpdateStatus();
            IssuedSecret = grant.TakeSecret() ?? "";
        }
        catch (Exception)
        {
            StatusText = UiText.Get("CannotIssueCredentialOpenALocalLibrary");
        }
        finally
        {
            Busy = false;
        }
    }

    private Task RevokeAsync()
    {
        if (_handle is not null)
        {
            _control()?.RevokeCredential(_handle);
        }

        _handle = null;
        ExpiresLabel = "";
        RefreshStatus();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearSecret();
        }

        base.Dispose(disposing);
    }

    private Task CopyAsync()
    {
        return CopyCredentialAsync(IssuedSecret);
    }

    private async Task CopyCredentialAsync(string credential)
    {
        if (string.IsNullOrWhiteSpace(credential))
        {
            return;
        }

        try
        {
            await _copy(credential);
        }
        catch (Exception)
        {
            StatusText = UiText.Get("CannotCopyCredential");
        }
    }
}
