using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Patchouli.Core.Agents;
using Patchouli.Core.Downloads;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Downloads;
using Patchouli.UI.Device;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class AgentIntegrationSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel? _main;
    private readonly IDeviceAppSettingsOwner _owner;

    private readonly IDeviceAgentSkills? _skills;

    private readonly IDeviceAgentInstaller? _installer;

    internal string? DefaultInstallRoot { get; init; }

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private AgentIntegrationAppSettings _draft;
    private AgentIntegrationRowViewModel? _selectedRow;
    private CancellationTokenSource? _activeOperation;
    private bool _isDirty;
    private bool _isConstructing;
    private bool _isSyncing;
    private bool _isConfirmingInstall;
    private long _editRevision;

    public AgentIntegrationSettingsViewModel(MainWindowViewModel main, IDeviceAgentSkills? skills = null,
        IDeviceAgentInstaller? installer = null)
        : this(main, (main ?? throw new ArgumentNullException(nameof(main))).DeviceSettingsOwner,
            skills ?? main.AgentSkills, installer)
    {
    }

    internal AgentIntegrationSettingsViewModel(MainWindowViewModel main, object installer)
        : this(main, null, HostServices.AdaptLegacyDeviceAgentInstaller(installer))
    {
    }

    public AgentIntegrationSettingsViewModel(IDeviceAppSettingsOwner owner)
        : this(null, owner, null, null)
    {
    }

    private AgentIntegrationSettingsViewModel(MainWindowViewModel? main, IDeviceAppSettingsOwner owner,
        IDeviceAgentSkills? skills, IDeviceAgentInstaller? installer)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _isConstructing = true;
        _main = main;
        _owner = owner;
        _skills = skills;
        _draft = owner.NormalizeAgentPreferences(owner.PresentedSettings.Agents);
        _installer = installer;
        foreach (AgentCatalogEntry entry in AgentCatalog.All)
        {
            AgentIntegrationRowViewModel row = new(this, entry);
            if (string.Equals(entry.Id, _draft.SelectedAgentId, StringComparison.Ordinal))
            {
                _selectedRow = row;
            }

            Agents.Add(row);
        }

        Enabled = _draft.Enabled;
        DetectAllCommand = new AsyncCommand(DetectAllFromCommandAsync);
        CancelOperationCommand = new RelayCommand(_ => CancelActiveOperation());
        _isConstructing = false;
    }

    private MainWindowViewModel RequireLegacyContext()
    {
        return _main ?? throw new NotSupportedException(
            "Agent detection, installation and skill operations require the existing device runtime context.");
    }

    private IDeviceAgentSkills RequireLegacySkills()
    {
        return _skills ?? throw new NotSupportedException(
            "Agent skill operations require the existing device skill service.");
    }

    [ExcludeFromDerivedGeneration] public ObservableCollection<AgentIntegrationRowViewModel> Agents { get; } = new();

    [ObservableProperty] public partial bool Enabled { get; set; }

    partial void OnEnabledChanged(bool value)
    {
        if (_isConstructing || _isSyncing)
        {
            return;
        }

        _draft = _draft with { Enabled = value };
        NotifyRowsOperationStateChanged();
        MarkDirty();
        Status = value
            ? UiText.Get("AgentIntegrationEnabledSaveToApply")
            : UiText.Get("AgentIntegrationDisabledSaveToApply");
    }

    [ObservableProperty] public partial bool IsDetecting { get; private set; }

    [ObservableProperty] public partial bool IsInstalling { get; private set; }

    public AsyncCommand DetectAllCommand { get; }
    public RelayCommand CancelOperationCommand { get; }

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty && !IsSaving;

    [ExcludeFromDerivedGeneration] public bool CanCancelOperation => _activeOperation is not null;

    [ExcludeFromDerivedGeneration] internal bool HasActiveOperation => _activeOperation is not null;

    [ExcludeFromDerivedGeneration] internal AgentIntegrationRowViewModel? SelectedRow => _selectedRow;

    [ExcludeFromDerivedGeneration] public string SelectedAgentId => _draft.SelectedAgentId;

    public override Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_main is not null)
        {
            RefreshSkills();
        }

        if (_isDirty)
        {
            Status = UiText.Get("UnsavedAgentSettingsCurrentDraftRetained");
            return Task.CompletedTask;
        }

        SyncFromSettings();
        if (_main is not null)
        {
            _ = DetectAllAsync(false, cancellationToken);
        }

        return Task.CompletedTask;
    }

    public override async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            long revision = _editRevision;
            AgentIntegrationAppSettings draft = _owner.NormalizeAgentPreferences(_draft);
            SaveState = SettingsSaveState.Saving;
            Status = UiText.Get("Saving");
            SettingsSaveResult saved = await _owner.SaveAgentPreferencesAsync(draft);
            if (!saved.IsSuccess)
            {
                LastError = saved.ErrorMessage;
                SaveState = SettingsSaveState.Failed;
                Status = UiText.Format("SaveFailed", saved.ErrorMessage);
                return;
            }

            LastError = null;
            ValidationState = SettingsValidationState.Valid;
            if (revision == _editRevision)
            {
                _draft = draft;
                _isDirty = false;
                SyncFromSettings();
                SaveState = SettingsSaveState.Saved;
                Status = UiText.Get("Saved");
            }
            else
            {
                _isDirty = true;
                SaveState = SettingsSaveState.Dirty;
                Status = UiText.Get("PreviousVersionSavedNewChangesPending");
            }

            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public override Task DiscardAsync()
    {
        _activeOperation?.Cancel();
        _isDirty = false;
        LastError = null;
        ValidationState = SettingsValidationState.Unknown;
        SaveState = SettingsSaveState.Clean;
        SyncFromSettings();
        Status = UiText.Get("ChangesDiscardedSelectDetectAgainToRefresh");
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
        return Task.CompletedTask;
    }

    internal void SelectAgent(AgentIntegrationRowViewModel row)
    {
        if (_isSyncing || ReferenceEquals(_selectedRow, row))
        {
            return;
        }

        _selectedRow = row;
        _draft = _draft with { SelectedAgentId = row.Entry.Id };
        NotifySelectionChanged();
        Raise(nameof(SelectedAgentId));
        MarkDirty();
        Status = UiText.Format("SetAsDefaultAgentSaveToApply", row.DisplayName);
    }

    internal void ApplyCustomPath(AgentIntegrationRowViewModel row, string? path)
    {
        if (_isSyncing)
        {
            return;
        }

        _draft = _owner.WithAgentCustomPath(_draft, row.Entry.Id, path);
        string? normalized = _draft.FindCustomPath(row.Entry.Id);
        MarkDirty();
        Status = normalized is null
            ? UiText.Format("AutomaticPathDetectionRestoredFor", row.DisplayName)
            : UiText.Format("CustomPathSetForDetectingAgain", row.DisplayName);
        StartRowDetection(row);
    }

    internal async Task RedetectRowAsync(AgentIntegrationRowViewModel row, CancellationToken commandToken)
    {
        if (!TryBeginOperation(commandToken, out CancellationTokenSource operation, out CancellationToken token))
        {
            Status = UiText.Get("AgentOperationPending");
            return;
        }

        row.BeginDetection();
        try
        {
            IDeviceAgentRuntime runtime = (await RequireLegacyContext().ServicesAsync()).CreateDeviceAgentRuntime();
            RefreshSkills();
            AgentDetectionResult result = await runtime.DetectAsync(row.Entry, _draft, true, token);
            row.ApplyDetection(result);
            Status = UiText.Format("DetectionCompleteFor", row.DisplayName);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            row.CancelDetection();
            Status = UiText.Get("AgentDetectionCanceled");
        }
        catch (Exception exception)
        {
            row.CancelDetection();
            row.ErrorText = UiText.Format("DetectionFailed", exception.Message);
            Status = UiText.Format("DetectionFailedFor", row.DisplayName, exception.Message);
        }
        finally
        {
            EndOperation(operation);
        }
    }

    internal async Task InstallAsync(AgentIntegrationRowViewModel row, CancellationToken commandToken)
    {
        if (row.Offer is not { HasPlatformBinary: true } offer)
        {
            row.SetInstallError(UiText.Get("NoOfficialInstallerAvailableForThisPlatform"));
            return;
        }

        if (_isConfirmingInstall)
        {
            return;
        }

        _isConfirmingInstall = true;
        ConfirmDialogResult? choice;
        try
        {
            string targetDirectory = HostServices.GetDefaultAgentInstallDirectory(row.Entry.Id);
            choice = await RequireLegacyContext().Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    UiText.Get("QuickInstallOpenCode"),
                    UiText.Format("VersionLine", FormatVersion(offer.RegistryVersion)) +
                    UiText.Format("DownloadURL", offer.DownloadUrl) +
                    UiText.Get("SizeUnknownProvidedByServer") +
                    UiText.Format("Destination", targetDirectory) +
                    UiText.Get("OfficialPackageInstallHint"),
                    UiText.Get("DownloadAndInstall")));
        }
        finally
        {
            _isConfirmingInstall = false;
        }

        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        if (!TryBeginOperation(commandToken, out CancellationTokenSource operation, out CancellationToken token))
        {
            row.SetInstallError(UiText.Get("AgentOperationPending"));
            return;
        }

        bool installed = false;
        IsInstalling = true;
        row.BeginInstall();
        try
        {
            MainWindowViewModel main = RequireLegacyContext();
            HostServices hostServices = await main.ServicesAsync();
            int generation = main.LibraryGeneration;
            IDeviceAgentRuntime runtime = hostServices.CreateDeviceAgentRuntime();
            IDeviceAgentInstaller installer = _installer ?? hostServices.CreateDeviceAgentInstaller(DefaultInstallRoot);
            TaskCompletionSource<DeviceAgentInstallResult> installedResult =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            string archiveName = "agent-install";
            if (Uri.TryCreate(offer.DownloadUrl, UriKind.Absolute, out Uri? offerUri) &&
                Path.GetFileName(offerUri.AbsolutePath) is { Length: > 0 } name)
            {
                archiveName = name;
            }

            DownloadTaskHandle handle = hostServices.DownloadTasks.Start(
                UiText.Format("InstallFormat", row.DisplayName), async (worker, workerToken) =>
                {
                    IDownloadProgress? rich = worker as IDownloadProgress;
                    DownloadFileProgress current = new(archiveName, "running", 0, null);
                    rich?.ReportFile(current);
                    Result<DeviceAgentInstallResult> inner;
                    try
                    {
                        inner = await installer.InstallAsync(offer,
                            new SynchronousProgress<DeviceAgentInstallProgress>(value =>
                            {
                                if (main.IsCurrentLibraryContext(hostServices, generation))
                                {
                                    Dispatcher.UIThread.Post(() =>
                                    {
                                        if (main.IsCurrentLibraryContext(hostServices, generation))
                                        {
                                            row.ApplyInstallProgress(value);
                                        }
                                    });
                                }

                                current = value.Stage == DeviceAgentInstallStage.Downloading
                                    ? new DownloadFileProgress(archiveName, "running",
                                        value.BytesReceived, value.TotalBytes)
                                    : current with
                                    {
                                        State = value.Stage == DeviceAgentInstallStage.Completed
                                            ? "succeeded"
                                            : "verifying"
                                    };
                                rich?.ReportFile(current);
                            }), workerToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        rich?.ReportFile(current with { State = "cancelled" });
                        throw;
                    }

                    if (inner.IsSuccess)
                    {
                        installedResult.SetResult(inner.Value);
                        rich?.ReportFile(current with { State = "succeeded" });
                        return Result.Success();
                    }

                    rich?.ReportFile(current with { State = "failed", ErrorMessage = inner.ErrorMessage });
                    return Result.Failure(inner.ErrorCode!, inner.ErrorMessage!);
                }, token,
                [new DownloadFileProgress(archiveName, "queued", 0, null)], false);
            Result outcome = await new DownloadOperationRunner(main.Dialogs)
                .RunAsync(UiText.Format("InstallFormat", row.DisplayName), hostServices.DownloadTasks, handle);
            if (!main.IsCurrentLibraryContext(hostServices, generation))
            {
                return;
            }

            if (outcome.ErrorCode == DownloadTaskService.CancelledErrorCode)
            {
                row.SetInstallCancelled();
                Status = UiText.Get("InstallationCanceledTemporaryFilesRemoved");
                LastError = null;
                return;
            }

            if (outcome.IsFailure)
            {
                row.SetInstallFailure(outcome.ErrorMessage ?? UiText.Get("InstallationFailed"));
                Status = UiText.Format("InstallationFailedFormat", outcome.ErrorMessage);
                LastError = outcome.ErrorMessage;
                return;
            }

            DeviceAgentInstallResult installation = await installedResult.Task;
            installed = true;
            row.ApplyInstalledPath(installation.ExecutablePath);
            _draft = _draft.WithCustomPath(row.Entry.Id, installation.ExecutablePath);
            MarkDirty();
            row.CompleteInstall();
            Status = UiText.Format("InstalledAt", row.DisplayName, FormatVersion(installation.Version),
                installation.InstallDirectory);
            LastError = null;

            try
            {
                AgentDetectionResult detection =
                    await runtime.DetectAsync(row.Entry, _draft, true, token);
                if (main.IsCurrentLibraryContext(hostServices, generation))
                {
                    row.ApplyDetection(detection);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                row.ErrorText = UiText.Get("InstallationCompleteDetectionCanceled");
            }
            catch (Exception exception)
            {
                row.ErrorText = UiText.Format("InstallationCompleteDetectionFailed", exception.Message);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (installed)
            {
                row.ErrorText = UiText.Get("InstallationCompleteRemainingStepsCanceled");
                Status = UiText.Get("InstallationCompleteRemainingStepsCanceled");
            }
            else
            {
                row.SetInstallCancelled();
                Status = UiText.Get("InstallationCanceledTemporaryFilesRemoved");
            }
        }
        catch (Exception exception)
        {
            row.SetInstallFailure(exception.Message);
            LastError = exception.Message;
            Status = UiText.Format("InstallationFailedFormat", exception.Message);
        }
        finally
        {
            row.EndInstall();
            IsInstalling = false;
            EndOperation(operation);
        }
    }

    internal async Task ToggleSkillAsync(AgentIntegrationRowViewModel row, CancellationToken commandToken)
    {
        if (!TryBeginOperation(commandToken, out CancellationTokenSource operation, out CancellationToken token))
        {
            return;
        }

        try
        {
            Result<DeviceAgentSkillStatus> status = RequireLegacySkills().GetStatus(row.Entry.Id);
            row.ApplySkillStatus(status);
            if (status.IsFailure)
            {
                Status = status.ErrorMessage ?? UiText.Get("CannotReadSkillStatus");
                return;
            }

            bool clear = status.Value.IsInstalled;
            ConfirmDialogResult? choice = await RequireLegacyContext().Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    clear ? UiText.Get("RemoveExistingPatchouliSkill") : UiText.Get("InstallPatchouliSkill"),
                    UiText.Format("AgentUserDirectoryAllProjects", status.Value.Directory, status.Value.DiscoveryNote) +
                    (clear
                        ? UiText.Get("ThisDeletesTheUserLevelPatchouliFolder")
                        : UiText.Get("ThisWritesThePatchouliFolderReplacingExisting") +
                          UiText.Get("AppUpgradesUpdateRegisteredInstallationsAndMay")) +
                    UiText.Get("MCPSettingsTokensAndPermissionsStayUnchanged"),
                    clear ? UiText.Get("RemoveExisting") : UiText.Get("Inject"), confirmDanger: clear));
            if (choice != ConfirmDialogResult.Confirm)
            {
                return;
            }

            token.ThrowIfCancellationRequested();
            Result result = clear
                ? await RequireLegacySkills().ClearAsync(row.Entry.Id, token)
                : await RequireLegacySkills().InstallAsync(row.Entry.Id, token);
            RefreshSkills();
            LastError = result.ErrorMessage;
            row.SkillErrorText = result.ErrorMessage;
            Status = result.IsSuccess
                ? UiText.Format("UserLevelPatchouliSkillForActiveSessions",
                    clear ? UiText.Get("Clear") : UiText.Get("Inject"), row.DisplayName)
                : UiText.Format("SkillOperationFailed", result.ErrorMessage);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = UiText.Get("SkillOperationCanceled");
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            row.SkillErrorText = exception.Message;
            Status = UiText.Format("SkillOperationFailed", exception.Message);
            try
            {
                RefreshSkills();
            }
            catch (Exception refreshException)
            {
                UnexpectedExceptions.Sink.Report(refreshException, nameof(AgentIntegrationSettingsViewModel),
                    nameof(RefreshSkills));
            }
        }
        finally
        {
            EndOperation(operation);
        }
    }

    internal Task RefreshSkillsAsync()
    {
        RefreshSkills();
        return Task.CompletedTask;
    }

    private void RefreshSkills()
    {
        foreach (AgentIntegrationRowViewModel row in Agents)
        {
            row.ApplySkillStatus(RequireLegacySkills().GetStatus(row.Entry.Id));
        }
    }

    private Task DetectAllFromCommandAsync(CancellationToken cancellationToken)
    {
        return DetectAllAsync(true, cancellationToken);
    }

    private async Task DetectAllAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!TryBeginOperation(cancellationToken, out CancellationTokenSource operation, out CancellationToken token))
        {
            Status = UiText.Get("AgentOperationPending");
            return;
        }

        IsDetecting = true;
        foreach (AgentIntegrationRowViewModel row in Agents)
        {
            row.BeginDetection();
        }

        try
        {
            IDeviceAgentRuntime runtime = (await RequireLegacyContext().ServicesAsync()).CreateDeviceAgentRuntime();
            RefreshSkills();
            IReadOnlyList<AgentDetectionResult> results =
                await runtime.DetectAllAsync(_draft, forceRefresh, token);
            foreach (AgentDetectionResult result in results)
            {
                AgentIntegrationRowViewModel? row =
                    Agents.FirstOrDefault(item =>
                        string.Equals(item.Entry.Id, result.Entry.Id, StringComparison.Ordinal));
                row?.ApplyDetection(result);
            }

            Status = _isDirty
                ? UiText.Get("AgentDetectionCompleteUnsavedChangesRemain")
                : UiText.Get("AgentDetectionComplete");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            foreach (AgentIntegrationRowViewModel row in Agents)
            {
                row.CancelDetection();
            }

            Status = UiText.Get("AgentDetectionCanceled");
        }
        catch (Exception exception)
        {
            foreach (AgentIntegrationRowViewModel row in Agents)
            {
                row.CancelDetection();
            }

            LastError = exception.Message;
            Status = UiText.Format("AgentDetectionFailed", exception.Message);
        }
        finally
        {
            IsDetecting = false;
            EndOperation(operation);
        }
    }

    internal void ReportRepositoryLaunchFailure(string displayName, Exception exception)
    {
        LastError = exception.Message;
        Status = UiText.Format("CannotOpenInstallationGuideFor", displayName, exception.Message);
    }

    private void StartRowDetection(AgentIntegrationRowViewModel row)
    {
        if (_main is null)
        {
            return;
        }

        RedetectRowAsync(row, CancellationToken.None)
            .Observe(nameof(AgentIntegrationSettingsViewModel), nameof(RedetectRowAsync));
    }

    private bool TryBeginOperation(CancellationToken commandToken, out CancellationTokenSource operation,
        out CancellationToken token)
    {
        if (_activeOperation is not null)
        {
            operation = null!;
            token = default;
            return false;
        }

        operation = CancellationTokenSource.CreateLinkedTokenSource(commandToken);
        _activeOperation = operation;
        token = operation.Token;
        Raise(nameof(CanCancelOperation));
        NotifyRowsOperationStateChanged();
        return true;
    }

    private void EndOperation(CancellationTokenSource operation)
    {
        if (ReferenceEquals(_activeOperation, operation))
        {
            _activeOperation = null;
        }

        operation.Dispose();
        Raise(nameof(CanCancelOperation));
        NotifyRowsOperationStateChanged();
    }

    internal void CancelActiveOperation()
    {
        _activeOperation?.Cancel();
    }

    private void SyncFromSettings()
    {
        _isSyncing = true;
        try
        {
            _draft = _owner.NormalizeAgentPreferences(_owner.PresentedSettings.Agents);
            Enabled = _draft.Enabled;
            _selectedRow = Agents.FirstOrDefault(row =>
                string.Equals(row.Entry.Id, _draft.SelectedAgentId, StringComparison.Ordinal));
            Raise(nameof(SelectedAgentId));
            foreach (AgentIntegrationRowViewModel row in Agents)
            {
                row.SetCustomPathFromSettings(_draft.FindCustomPath(row.Entry.Id));
                row.RaiseSelectionChanged();
                row.RaiseOperationStateChanged();
            }
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void NotifySelectionChanged()
    {
        foreach (AgentIntegrationRowViewModel row in Agents)
        {
            row.RaiseSelectionChanged();
        }
    }

    private void NotifyRowsOperationStateChanged()
    {
        foreach (AgentIntegrationRowViewModel row in Agents)
        {
            row.RaiseOperationStateChanged();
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

    private static string FormatVersion(string? version)
    {
        return string.IsNullOrWhiteSpace(version)
            ? UiText.Get("UnknownVersion")
            : UiText.Format("VersionFormat", version.Trim());
    }
}

public sealed partial class AgentIntegrationRowViewModel : ViewModelBase
{
    private readonly AgentIntegrationSettingsViewModel _parent;
    private bool _isApplyingPath;

    public AgentIntegrationRowViewModel(AgentIntegrationSettingsViewModel parent, AgentCatalogEntry entry)
    {
        _parent = parent;
        Entry = entry;
        RedetectCommand = new AsyncCommand(ct => _parent.RedetectRowAsync(this, ct));
        InstallCommand = new AsyncCommand(ct => _parent.InstallAsync(this, ct));
        ToggleSkillCommand = new AsyncCommand(ct => _parent.ToggleSkillAsync(this, ct));
        TogglePathEditorCommand = new RelayCommand(_ => IsPathEditorOpen = !IsPathEditorOpen);
        ClearCustomPathCommand = new RelayCommand(_ => CustomPath = null);
        OpenRepositoryCommand = new RelayCommand(_ => OpenRepository());
        CancelInstallCommand = new RelayCommand(_ => _parent.CancelActiveOperation());
    }

    public AgentCatalogEntry Entry { get; }

    [ExcludeFromDerivedGeneration] public string DisplayName => Entry.DisplayName;

    [ExcludeFromDerivedGeneration] public string Description => Entry.Description;

    [ExcludeFromDerivedGeneration] public bool IsDefault => Entry.IsDefault;

    [ExcludeFromDerivedGeneration]
    public bool IsOpenCode =>
        string.Equals(Entry.Id, AgentIntegrationAppSettings.DefaultAgentId, StringComparison.Ordinal);

    [ExcludeFromDerivedGeneration]
    public bool IsSelected
    {
        get => ReferenceEquals(_parent.SelectedRow, this);
        set
        {
            if (value)
            {
                _parent.SelectAgent(this);
            }
        }
    }

    [ObservableProperty] public partial bool IsDetecting { get; private set; }

    [ObservableProperty] public partial bool IsInstalling { get; private set; }

    [ObservableProperty] public partial string StatusText { get; private set; } = UiText.Get("NotCheckedYetText");

    [ObservableProperty] public partial string VersionText { get; private set; } = "";

    [ObservableProperty] public partial string PathText { get; private set; } = "";

    [ObservableProperty] public partial string? ErrorText { get; set; }

    [ObservableProperty] public partial double InstallProgress { get; private set; }

    [ObservableProperty] public partial string InstallStageText { get; private set; } = "";

    [ObservableProperty] public partial string? InstallErrorText { get; private set; }

    [ObservableProperty] public partial bool CanInstall { get; private set; }

    [ObservableProperty] public partial string? RepositoryUrl { get; private set; }

    [ObservableProperty] public partial string? CustomPath { get; set; }

    [ObservableProperty] public partial bool IsPathEditorOpen { get; set; }

    [ObservableProperty] public partial bool HasSkill { get; private set; }

    [ObservableProperty] public partial string? SkillErrorText { get; internal set; }

    [ObservableProperty]
    public partial string SkillToolTip { get; private set; } = UiText.Get("ExternalAgentUserDirectoryForAllProjects");

    [ExcludeFromDerivedGeneration] public bool HasSkillStatus { get; private set; }

    [ExcludeFromDerivedGeneration] public bool CanManageSkill => CanOperate && HasSkillStatus;

    [ExcludeFromDerivedGeneration]
    public string SkillActionText => HasSkill ? UiText.Get("RemoveExisting") : UiText.Get("Inject");

    [ExcludeFromDerivedGeneration] public string SkillActionIcon => HasSkill ? "Trash2" : "Download";

    [ExcludeFromDerivedGeneration] public bool HasCustomPath => !string.IsNullOrWhiteSpace(CustomPath);

    [ExcludeFromDerivedGeneration] public bool HasRepository => !string.IsNullOrWhiteSpace(RepositoryUrl);

    [ExcludeFromDerivedGeneration] public bool ShowInstallHelp => HasDetection && !IsInstalled;

    [ExcludeFromDerivedGeneration] public bool CanOperate => !_parent.HasActiveOperation;

    [ExcludeFromDerivedGeneration] public bool CanManageAgent => CanOperate && _parent.Enabled;

    [ExcludeFromDerivedGeneration]
    public string InstallHelpText => IsOpenCode
        ? Offer is null
            ? UiText.Get("OfficialInstallationDetailsUnavailableSetACustom")
            : CanInstall
                ? UiText.Get("DownloadTheOfficialReleaseIntoAPatchouli")
                : UiText.Get("NoOfficialBinaryForThisPlatformFollow")
        : UiText.Get("AgentMissingSetACustomExecutablePath");

    [ExcludeFromDerivedGeneration] public bool HasDetection { get; private set; }

    [ExcludeFromDerivedGeneration] public bool IsInstalled { get; private set; }

    public AgentInstallOffer? Offer { get; internal set; }

    public AsyncCommand RedetectCommand { get; }

    public AsyncCommand InstallCommand { get; }

    public AsyncCommand ToggleSkillCommand { get; }

    public RelayCommand TogglePathEditorCommand { get; }

    public RelayCommand ClearCustomPathCommand { get; }

    public RelayCommand OpenRepositoryCommand { get; }

    public RelayCommand CancelInstallCommand { get; }

    partial void OnCustomPathChanged(string? value)
    {
        Raise(nameof(HasCustomPath));
        if (!_isApplyingPath)
        {
            _parent.ApplyCustomPath(this, value);
        }
    }

    partial void OnRepositoryUrlChanged(string? value)
    {
        Raise(nameof(HasRepository));
    }

    internal void RaiseSelectionChanged()
    {
        Raise(nameof(IsSelected));
    }

    internal void RaiseOperationStateChanged()
    {
        Raise(nameof(CanOperate));
        Raise(nameof(CanManageSkill));
        Raise(nameof(CanManageAgent));
    }

    internal void ApplySkillStatus(Result<DeviceAgentSkillStatus> status)
    {
        HasSkillStatus = status.IsSuccess;
        SkillErrorText = status.ErrorMessage;
        if (status.IsSuccess)
        {
            HasSkill = status.Value.IsInstalled;
            SkillToolTip = UiText.Format("ExternalAgentUserDirectoryAllProjects", status.Value.Directory) +
                           $"{status.Value.DiscoveryNote}\n" +
                           UiText.Get("ReinstallFolderHint") +
                           UiText.Get("MCPSettingsTokensAndPermissionsUnchangedActive");
        }
        else
        {
            SkillToolTip = status.ErrorMessage ?? UiText.Get("CannotReadSkillStatusDetectAgain");
        }

        Raise(nameof(HasSkillStatus));
        Raise(nameof(CanManageSkill));
        Raise(nameof(SkillActionText));
        Raise(nameof(SkillActionIcon));
    }

    internal void SetCustomPathFromSettings(string? value)
    {
        _isApplyingPath = true;
        try
        {
            CustomPath = value;
        }
        finally
        {
            _isApplyingPath = false;
        }
    }

    internal void BeginDetection()
    {
        IsDetecting = true;
        StatusText = UiText.Get("Detecting");
        VersionText = "";
        PathText = "";
        ErrorText = null;
        Raise(nameof(ShowInstallHelp));
    }

    internal void CancelDetection()
    {
        IsDetecting = false;
        StatusText = HasDetection ? StatusText : UiText.Get("DetectionCanceled");
        Raise(nameof(ShowInstallHelp));
    }

    internal void ApplyDetection(AgentDetectionResult result)
    {
        IsDetecting = false;
        HasDetection = true;
        IsInstalled = result.IsFound;
        Offer = result.InstallOffer;
        StatusText = result.Status switch
        {
            AgentDetectionStatus.Found => UiText.Get("InstalledLabel"),
            AgentDetectionStatus.NotInstalled => UiText.Get("NotInstalled"),
            AgentDetectionStatus.InvalidCustomPath => UiText.Get("NotInstalledInvalidCustomPath"),
            AgentDetectionStatus.InvalidExecutable => UiText.Get("InstalledButCannotStart"),
            AgentDetectionStatus.VersionTooOld => UiText.Get("VersionTooOld"),
            AgentDetectionStatus.Unsupported => UiText.Get("LaunchUnsupported"),
            _ => UiText.Get("NotInstalled")
        };
        VersionText = result.IsFound ? FormatVersion(result.Version) : "";
        PathText = result.IsFound ? result.ExecutablePath ?? "" : "";
        ErrorText = result.IsFound ? null : result.ErrorMessage;
        RepositoryUrl = result.InstallOffer?.Repository;
        CanInstall = IsOpenCode && result.InstallOffer?.HasPlatformBinary == true;
        Raise(nameof(HasDetection));
        Raise(nameof(IsInstalled));
        Raise(nameof(ShowInstallHelp));
        Raise(nameof(InstallHelpText));
    }

    internal void BeginInstall()
    {
        IsInstalling = true;
        InstallProgress = 0;
        InstallStageText = UiText.Get("PreparingDownload");
        InstallErrorText = null;
        CanInstall = false;
    }

    internal void ApplyInstallProgress(DeviceAgentInstallProgress progress)
    {
        InstallProgress = Math.Clamp(progress.Fraction, 0, 1);
        InstallStageText = progress.Stage switch
        {
            DeviceAgentInstallStage.Downloading => DescribeDownload(progress),
            DeviceAgentInstallStage.Extracting => UiText.Get("ExtractingPackage"),
            DeviceAgentInstallStage.Activating => UiText.Get("FinishingInstallation"),
            DeviceAgentInstallStage.Completed => UiText.Get("InstallationComplete"),
            _ => InstallStageText
        };
    }

    internal void CompleteInstall()
    {
        InstallProgress = 1;
        InstallStageText = UiText.Get("InstallationComplete");
        InstallErrorText = null;
    }

    internal void EndInstall()
    {
        IsInstalling = false;
    }

    internal void SetInstallFailure(string message)
    {
        InstallErrorText = message;
        InstallStageText = UiText.Get("InstallationFailed");
        InstallProgress = 0;
        CanInstall = CreateCanInstallState();
    }

    internal void SetInstallError(string message)
    {
        InstallErrorText = message;
    }

    internal void SetInstallCancelled()
    {
        InstallErrorText = UiText.Get("InstallationCanceledTemporaryFilesRemoved");
        InstallStageText = "";
        InstallProgress = 0;
        CanInstall = CreateCanInstallState();
    }

    internal void ApplyInstalledPath(string executablePath)
    {
        SetCustomPathFromSettings(executablePath);
    }

    private bool CreateCanInstallState()
    {
        return IsOpenCode && Offer?.HasPlatformBinary == true;
    }

    private static string DescribeDownload(DeviceAgentInstallProgress progress)
    {
        string received = FormatBytes(progress.BytesReceived);
        if (progress.TotalBytes is > 0)
        {
            double ratio = progress.Fraction / 0.8;
            return UiText.Format("DownloadingFormat", ratio, received, FormatBytes(progress.TotalBytes.Value));
        }

        return UiText.Format("DownloadProgress", received);
    }

    private static string FormatVersion(string? version)
    {
        return string.IsNullOrWhiteSpace(version)
            ? UiText.Get("UnknownVersion")
            : UiText.Format("VersionFormat", version.Trim());
    }

    private static string FormatBytes(long bytes)
    {
        const long kilo = 1024;
        const long mega = kilo * 1024;
        const long giga = mega * 1024;
        if (bytes >= giga)
        {
            return $"{bytes / (double)giga:0.00} GB";
        }

        if (bytes >= mega)
        {
            return $"{bytes / (double)mega:0.00} MB";
        }

        return bytes >= kilo ? $"{bytes / (double)kilo:0.00} KB" : $"{bytes} B";
    }

    private void OpenRepository()
    {
        if (string.IsNullOrWhiteSpace(RepositoryUrl))
        {
            return;
        }

        try
        {
            if (!Uri.TryCreate(RepositoryUrl, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return;
            }

            using Process? browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, nameof(AgentIntegrationRowViewModel), "OpenRepository");
            _parent.ReportRepositoryLaunchFailure(DisplayName, exception);
        }
    }
}
