using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.Diagnostics;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class CaywSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private bool _isConstructing = true;
    private bool _isSyncing;

    public CaywSettingsViewModel(MainWindowViewModel main)
    {
        _main = main;
        RestartServiceCommand = new AsyncCommand(RestartServiceAsync);
        CopyEndpointCommand = new AsyncCommand(CopyEndpointAsync);
        Register(System.Reactive.Linq.Observable
            .FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                handler => _main.PropertyChanged += handler,
                handler => _main.PropertyChanged -= handler)
            .Subscribe(_ => RaiseServiceStatus()));
        SyncFromSettings(_main.DeviceSettingsOwner.DeviceSettings.CitationInterop);
        _isConstructing = false;
    }

    [ObservableProperty] public partial bool Enabled { get; set; }

    [ObservableProperty] public partial int Port { get; set; } = CitationInteropAppSettings.DefaultPort;

    [ObservableProperty] public partial bool ZoteroConnectorEnabled { get; set; }

    public AsyncCommand RestartServiceCommand { get; }
    public AsyncCommand CopyEndpointCommand { get; }

    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    [ExcludeFromDerivedGeneration] public string Endpoint => new CitationInteropAppSettings(Enabled, Port).Endpoint;

    [ExcludeFromDerivedGeneration] public string ServiceStatusText => _main.CitationInteropStatusText;

    [ExcludeFromDerivedGeneration] public string ServiceStatusDetail => _main.CitationInteropStatusDetail;

    [ExcludeFromDerivedGeneration] public string RunningEndpoint => _main.CitationInteropEndpoint;

    [ExcludeFromDerivedGeneration] public bool ServiceRunning => _main.CitationInteropRunning;

    public static string SupportedText =>
        UiText.Get("SupportedCitationRequests");

    public static string UnsupportedText =>
        UiText.Get("UnsupportedExplicitErrorsStatefulPOSTPickerEta") +
        UiText.Get("MmdJupyterAsciidoctorBibtexAndTheFull");

    partial void OnEnabledChanged(bool value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        QueueSave();
    }

    partial void OnZoteroConnectorEnabledChanged(bool value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        QueueSave();
    }

    partial void OnPortChanged(int value)
    {
        Raise(nameof(Endpoint));
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        QueueSave();
    }

    public override bool SupportsEditing => true;

    public override bool IsDirty => false;

    public override bool CanSave => false;

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        SyncFromSettings(_main.DeviceSettingsOwner.DeviceSettings.CitationInterop);
        RaiseServiceStatus();
        SetStatus(string.Empty);
        return Task.CompletedTask;
    }

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return LoadAsync();
    }

    private void SyncFromSettings(CitationInteropAppSettings settings)
    {
        _isSyncing = true;
        try
        {
            Enabled = settings.Enabled;
            ZoteroConnectorEnabled = settings.ZoteroConnectorEnabled;
            Port = CitationInteropAppSettings.NormalizePort(settings.Port);
        }
        finally
        {
            _isSyncing = false;
        }

        Raise(nameof(Endpoint));
    }

    private void RaiseServiceStatus()
    {
        Raise(nameof(ServiceStatusText));
        Raise(nameof(ServiceStatusDetail));
        Raise(nameof(RunningEndpoint));
        Raise(nameof(ServiceRunning));
    }

    private async Task RestartServiceAsync()
    {
        await _main.RestartCitationInteropAsync();
        RaiseServiceStatus();
    }

    private async Task CopyEndpointAsync()
    {
        try
        {
            await _main.Clipboard.SetTextAsync(RunningEndpoint);
            _main.Report(UiText.Get("CAYWServiceAddressCopiedToClipboard"));
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, nameof(CaywSettingsViewModel), "CopyEndpoint");
            _main.ReportError(UiText.Format("FailedToCopyCAYWAddress", exception.Message));
        }
    }

    private async Task SaveNowAsync()
    {
        if (Port is < 1 or > 65535)
        {
            ValidationState = SettingsValidationState.Invalid;
            LastError = UiText.Get("PortMustBeBetween1And65535");
            SetStatus(UiText.Format("SaveFailed", LastError));
            return;
        }

        ValidationState = SettingsValidationState.Valid;
        SaveState = SettingsSaveState.Saving;
        SetStatus(UiText.Get("SavingStatus"));
        try
        {
            SettingsSaveResult saved = await _main.DeviceSettingsOwner.SaveCitationInteropAsync(
                Enabled, Port, ZoteroConnectorEnabled);
            if (!saved.IsSuccess)
            {
                LastError = saved.ErrorMessage ?? UiText.Get("SaveFailedMessage");
                SaveState = SettingsSaveState.Failed;
                SetStatus(UiText.Format("SaveFailed", LastError));
                return;
            }

            LastError = null;
            SaveState = SettingsSaveState.Saved;
            SetStatus(UiText.Get("SavedRestartingCompatibilityServiceWithNewSettings"));
            await _main.RestartCitationInteropAsync();
            RaiseServiceStatus();
            SetStatus(_main.CitationInteropRunning || !(Enabled || ZoteroConnectorEnabled)
                ? UiText.Get("SavedMessage")
                : UiText.Format("SavedServiceOffline", _main.CitationInteropStatusDetail));
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            SaveState = SettingsSaveState.Failed;
            SetStatus(UiText.Format("SaveFailed", exception.Message));
        }
    }

    private void QueueSave()
    {
        PendingSave = SaveNowAsync();
        PendingSave.Observe("settings", "save-cayw-settings");
    }

    private void SetStatus(string status)
    {
        Status = status;
    }
}
