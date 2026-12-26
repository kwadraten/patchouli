using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.Composition;
using Patchouli.Host.Network;
using Patchouli.Host.Settings;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels.Settings;

public sealed class NetworkProxyModeOption
{
    public NetworkProxyModeOption(string value, string displayName)
    {
        Value = value;
        DisplayName = displayName;
    }

    public string Value { get; }

    public string DisplayName { get; }

    public static IReadOnlyList<NetworkProxyModeOption> All { get; } =
    [
        new(NetworkProxyModes.System, UiText.Get("SystemProxy")),
        new(NetworkProxyModes.Manual, UiText.Get("Manual")),
        new(NetworkProxyModes.None, UiText.Get("NoProxy"))
    ];

    public static NetworkProxyModeOption FromValue(string? value)
    {
        string normalized = NetworkProxyModes.Normalize(value);
        return All.First(option => option.Value == normalized);
    }
}

public sealed partial class NetworkProxySettingsViewModel : SettingsSectionViewModelBase
{
    private const string CredentialDisplayName = "Network proxy password";

    private readonly MainWindowViewModel _main;
    private NetworkAppSettings _persisted;
    private bool _isDirty;
    private bool _isSyncing;
    private int _testGeneration;
    private CancellationTokenSource? _testCancellation;

    private Func<HostServices, CancellationToken, Task<DeviceNetworkConnectionResult>> _connectionTester =
        (services, cancellationToken) => ((IDeviceNetworkProxy)services).TestConnectionAsync(cancellationToken);

    public NetworkProxySettingsViewModel(MainWindowViewModel main)
    {
        _main = main;
        _persisted = main.DeviceSettingsOwner.PresentedNetworkPreferences.Normalize();
        TestConnectionCommand = new AsyncCommand(TestConnectionAsync);
        CancelTestCommand = new AsyncCommand(CancelTestAsync);
        ClearCredentialCommand = new AsyncCommand(ClearCredentialAsync);
        SyncFromPersisted();
    }

    public IReadOnlyList<NetworkProxyModeOption> ModeOptions => NetworkProxyModeOption.All;

    [ObservableProperty]
    public partial NetworkProxyModeOption SelectedMode { get; set; } =
        NetworkProxyModeOption.FromValue(NetworkProxyModes.System);

    [ObservableProperty] public partial string ProxyAddress { get; set; } = "";

    [ObservableProperty] public partial string BypassText { get; set; } = "";

    [ObservableProperty] public partial string ProxyUsername { get; set; } = "";

    [ObservableProperty] public partial string ProxyPasswordInput { get; set; } = "";

    [ObservableProperty] public partial bool HasProxyPassword { get; private set; }

    [ObservableProperty] public partial string ValidationText { get; private set; } = "";

    [ObservableProperty] public partial string ConnectionResultText { get; private set; } = "";

    [ObservableProperty] public partial bool IsTesting { get; private set; }

    [ExcludeFromDerivedGeneration] public bool IsManual => SelectedMode.Value == NetworkProxyModes.Manual;

    [ExcludeFromDerivedGeneration] public bool HasValidationText => ValidationText.Length > 0;

    [ExcludeFromDerivedGeneration] public bool HasConnectionResult => ConnectionResultText.Length > 0;

    [ExcludeFromDerivedGeneration]
    public string PasswordStateText => HasProxyPassword ? UiText.Get("SavedLeaveBlankToKeep") : UiText.Get("Optional");

    public AsyncCommand TestConnectionCommand { get; }
    public AsyncCommand CancelTestCommand { get; }
    public AsyncCommand ClearCredentialCommand { get; }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty && !IsSaving;

    partial void OnSelectedModeChanged(NetworkProxyModeOption value)
    {
        Raise(nameof(IsManual));
        OnDraftEdited();
    }

    partial void OnProxyAddressChanged(string value)
    {
        OnDraftEdited();
    }

    partial void OnBypassTextChanged(string value)
    {
        OnDraftEdited();
    }

    partial void OnProxyUsernameChanged(string value)
    {
        OnDraftEdited();
    }

    partial void OnProxyPasswordInputChanged(string value)
    {
        OnDraftEdited();
    }

    partial void OnHasProxyPasswordChanged(bool value)
    {
        Raise(nameof(PasswordStateText));
    }

    partial void OnValidationTextChanged(string value)
    {
        Raise(nameof(HasValidationText));
    }

    partial void OnConnectionResultTextChanged(string value)
    {
        Raise(nameof(HasConnectionResult));
    }

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!IsDirty)
        {
            SyncFromPersisted();
        }

        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        NetworkAppSettings draft = BuildDraft();
        string? problem = DescribeValidation(draft);
        if (problem is not null)
        {
            ValidationText = problem;
            FailSave(problem, SettingsValidationState.Invalid);
            return;
        }

        SaveState = SettingsSaveState.Saving;
        Status = UiText.Get("Saving");
        string password = ProxyPasswordInput;
        bool storePassword = !string.IsNullOrWhiteSpace(password);
        IDeviceNetworkProxy? proxy = null;
        try
        {
            if (storePassword)
            {
                HostServices services = await _main.ServicesAsync();
                proxy = services;
                Result<ProviderCredentialMetadata> stored = await Task.Run(() =>
                    services.Credentials.SaveAsync(ProviderIds.NetworkProxy, CredentialDisplayName, password));
                if (stored.IsFailure)
                {
                    FailSave(UiText.Get("CannotSaveProxyPassword"), SettingsValidationState.Valid);
                    return;
                }

                draft = draft with { HasProxyPassword = true };
            }

            SettingsSaveResult saved = SettingsEqual(draft, _persisted) && !storePassword
                ? SettingsSaveResult.Success
                : await _main.DeviceSettingsOwner.SaveNetworkPreferencesAsync(draft);
            if (!saved.IsSuccess)
            {
                FailSave(UiText.Get("CannotSaveNetworkProxySettings"), SettingsValidationState.Valid);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            FailSave(UiText.Get("LibrarySwitchingProxySettingsUnsaved"), SettingsValidationState.Valid);
            return;
        }
        catch (Exception)
        {
            FailSave(UiText.Get("CannotSaveNetworkProxySettings"), SettingsValidationState.Valid);
            return;
        }

        _persisted = draft;
        HasProxyPassword = draft.HasProxyPassword;
        if (storePassword)
        {
            SetWithoutDirtyTracking(() => ProxyPasswordInput = "");
            proxy?.InvalidateCredentials();
        }

        RefreshDirtyState();
        ValidationText = "";
        LastError = null;
        ValidationState = SettingsValidationState.Valid;
        SaveState = IsDirty ? SettingsSaveState.Dirty : SettingsSaveState.Saved;
        Status = UiText.Get("Saved");
    }

    public override Task DiscardAsync()
    {
        SyncFromPersisted();
        LastError = null;
        SaveState = SettingsSaveState.Clean;
        ValidationState = SettingsValidationState.Unknown;
        Status = "";
        return Task.CompletedTask;
    }

    public void NotifyLibraryContextChanged()
    {
        _testGeneration++;
        _testCancellation?.Cancel();
        IsTesting = false;
        ConnectionResultText = "";
    }

    internal void UseConnectionTester(
        Func<HostServices, CancellationToken, Task<NetworkConnectionTestResult>> tester)
    {
        ArgumentNullException.ThrowIfNull(tester);
        _connectionTester = async (services, cancellationToken) =>
            HostServices.ProjectDeviceNetworkConnectionResult(await tester(services, cancellationToken));
    }

    internal static string DescribeTestResult(DeviceNetworkConnectionResult result)
    {
        string status = result.HttpStatus is { } code ? UiText.Format("HttpStatusSuffix", code) : "";
        return result.Kind switch
        {
            DeviceNetworkConnectionKind.Ok => UiText.Get("ConnectionSuccessful"),
            DeviceNetworkConnectionKind.ProxyTunnel => UiText.Format("ProxyRefusedConnection", status),
            DeviceNetworkConnectionKind.Tls => UiText.Get("TLSHandshakeFailedIfYourProxyDecrypts"),
            DeviceNetworkConnectionKind.Dns => UiText.Get("CannotResolveDomain"),
            DeviceNetworkConnectionKind.Connection => UiText.Get("CannotEstablishConnection"),
            DeviceNetworkConnectionKind.Authentication => UiText.Format("AuthenticationFailedCheckUsernameAndPassword",
                status),
            DeviceNetworkConnectionKind.Timeout => UiText.Get("ConnectionTimedOut"),
            DeviceNetworkConnectionKind.Http => UiText.Format("ServerReturnedAnError", status),
            DeviceNetworkConnectionKind.InvalidConfiguration => UiText.Get("InvalidProxySettings"),
            DeviceNetworkConnectionKind.Canceled => UiText.Get("Canceled"),
            _ => UiText.Get("ConnectionTestFailed")
        };
    }

    internal static string? DescribeValidation(NetworkAppSettings settings)
    {
        IReadOnlyList<string> errors = settings.Validate();
        if (errors.Count == 0)
        {
            return null;
        }

        return errors[0] switch
        {
            "proxy_address_required" => UiText.Get("EnterProxyAddress"),
            "proxy_scheme_unsupported" => UiText.Get("OnlyHttpHttpsSocks5AndSocks5hAre"),
            "proxy_credentials_in_url" => UiText.Get("RemoveCredentialsFromTheAddress"),
            _ => UiText.Get("InvalidProxyAddress")
        };
    }

    private async Task TestConnectionAsync(CancellationToken commandToken)
    {
        _testCancellation?.Cancel();
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(commandToken);
        CancellationToken cancellationToken = cancellation.Token;
        _testCancellation = cancellation;
        int token = ++_testGeneration;
        IsTesting = true;
        ConnectionResultText = UiText.Get("Testing");
        try
        {
            if (IsDirty)
            {
                await SaveAsync();
            }

            if (token != _testGeneration)
            {
                return;
            }

            if (IsDirty || DescribeValidation(_persisted) is not null)
            {
                ConnectionResultText = UiText.Get("InvalidOrUnsavedProxySettings");
                return;
            }

            HostServices services = await _main.ServicesAsync();
            int libraryGeneration = _main.LibraryGeneration;
            IDeviceNetworkProxy proxy = services;
            proxy.ApplySettings(_persisted);
            Func<HostServices, CancellationToken, Task<DeviceNetworkConnectionResult>> tester = _connectionTester;
            DeviceNetworkConnectionResult result = await Task.Run(
                () => tester(services, cancellationToken), CancellationToken.None);
            if (token != _testGeneration)
            {
                return;
            }

            ConnectionResultText = _main.IsCurrentLibraryContext(services, libraryGeneration)
                ? DescribeTestResult(result)
                : "";
        }
        catch (OperationCanceledException)
        {
            if (token == _testGeneration)
            {
                ConnectionResultText = cancellationToken.IsCancellationRequested
                    ? UiText.Get("Canceled")
                    : UiText.Get("LibrarySwitchingTryAgainLater");
            }
        }
        catch (Exception)
        {
            if (token == _testGeneration)
            {
                ConnectionResultText = UiText.Get("ConnectionTestFailed");
            }
        }
        finally
        {
            if (ReferenceEquals(_testCancellation, cancellation))
            {
                _testCancellation = null;
            }

            if (token == _testGeneration)
            {
                IsTesting = false;
            }
        }
    }

    private Task CancelTestAsync()
    {
        _testCancellation?.Cancel();
        return Task.CompletedTask;
    }

    private async Task ClearCredentialAsync()
    {
        try
        {
            HostServices services = await _main.ServicesAsync();
            int libraryGeneration = _main.LibraryGeneration;
            Result removed = await Task.Run(() => services.Credentials.RemoveAsync(ProviderIds.NetworkProxy));
            if (removed.IsFailure)
            {
                Status = UiText.Get("CannotClearCredentials");
                return;
            }

            NetworkAppSettings next = _main.DeviceSettingsOwner.PresentedNetworkPreferences.Normalize() with
            {
                HasProxyPassword = false
            };
            SettingsSaveResult saved = await _main.DeviceSettingsOwner.SaveNetworkPreferencesAsync(next);
            if (_main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                ((IDeviceNetworkProxy)services).InvalidateCredentials();
            }

            if (!saved.IsSuccess)
            {
                Status = UiText.Get("CredentialsClearedSettingsUnsaved");
                return;
            }

            _persisted = _persisted with { HasProxyPassword = false };
            HasProxyPassword = false;
            SetWithoutDirtyTracking(() => ProxyPasswordInput = "");
            RefreshDirtyState();
            Status = UiText.Get("CredentialsCleared");
        }
        catch (OperationCanceledException)
        {
            Status = UiText.Get("LibrarySwitchingTryAgainLater");
        }
        catch (Exception)
        {
            Status = UiText.Get("CannotClearCredentials");
        }
    }

    private void OnDraftEdited()
    {
        if (_isSyncing)
        {
            return;
        }

        RefreshDirtyState();
        string? problem = DescribeValidation(BuildDraft());
        ValidationText = problem ?? "";
        ValidationState = problem is null ? SettingsValidationState.Valid : SettingsValidationState.Invalid;
        LastError = problem;
        SaveState = SettingsSaveState.Dirty;
        Status = UiText.Get("UnsavedChanges");
    }

    private void FailSave(string message, SettingsValidationState validation)
    {
        LastError = message;
        ValidationState = validation;
        SaveState = SettingsSaveState.Failed;
        Status = validation == SettingsValidationState.Invalid
            ? UiText.Format("ChangesUnsaved", message)
            : UiText.Get("SaveFailedLabel");
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private NetworkAppSettings BuildDraft()
    {
        string[] bypass =
            BypassText.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return new NetworkAppSettings(SelectedMode.Value, ProxyAddress, ProxyUsername, _persisted.HasProxyPassword,
            bypass).Normalize();
    }

    private void SyncFromPersisted()
    {
        _persisted = _main.DeviceSettingsOwner.PresentedNetworkPreferences.Normalize();
        SetWithoutDirtyTracking(() =>
        {
            SelectedMode = NetworkProxyModeOption.FromValue(_persisted.ProxyMode);
            ProxyAddress = _persisted.ProxyAddress;
            BypassText = string.Join(Environment.NewLine, _persisted.BypassList);
            ProxyUsername = _persisted.ProxyUsername;
            ProxyPasswordInput = "";
        });
        HasProxyPassword = _persisted.HasProxyPassword;
        ValidationText = DescribeValidation(_persisted) ?? "";
        _isDirty = false;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private void SetWithoutDirtyTracking(Action update)
    {
        bool previous = _isSyncing;
        _isSyncing = true;
        try
        {
            update();
        }
        finally
        {
            _isSyncing = previous;
        }
    }

    private void RefreshDirtyState()
    {
        _isDirty = !SettingsEqual(BuildDraft(), _persisted) || !string.IsNullOrWhiteSpace(ProxyPasswordInput);
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private static bool SettingsEqual(NetworkAppSettings left, NetworkAppSettings right)
    {
        return left.ProxyMode == right.ProxyMode &&
               left.ProxyAddress == right.ProxyAddress &&
               left.ProxyUsername == right.ProxyUsername &&
               left.HasProxyPassword == right.HasProxyPassword &&
               left.BypassList.SequenceEqual(right.BypassList, StringComparer.Ordinal);
    }
}
