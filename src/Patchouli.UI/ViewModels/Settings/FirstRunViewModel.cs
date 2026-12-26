using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Host.Composition;
using Patchouli.Host.Import;
using Patchouli.UI.Device;
using Patchouli.UI.Services;

namespace Patchouli.UI.ViewModels;

public sealed partial class FirstRunViewModel : ViewModelBase
{
    private readonly IDeviceFirstRunWorkflow? _standaloneWorkflow;
    private IDeviceFirstRunWorkflow? _openedWorkflow;
    private readonly Func<string, Task<IDeviceFirstRunWorkflow?>>? _openDatabase;
    private readonly IModalOperationRunner? _modalOperations;
    public Action<string>? OnError { get; set; }
    public Action<string>? OnProgress { get; set; }

    private FirstRunWorkflowState _state;
    private ExistingDatabaseSetup? _existingDatabaseSetup;

    private FirstRunWorkflowState State
    {
        get => _state;
        set
        {
            FirstRunWorkflowState newState = value;
            if (!string.IsNullOrWhiteSpace(newState.LastError))
            {
                OnError?.Invoke(newState.LastError);
                newState = new FirstRunWorkflowState(
                    newState.CurrentStep,
                    _state.ProgressText,
                    newState.SelectedPdfPath,
                    newState.CreatedLibraryId,
                    newState.CreatedItemId,
                    newState.CreatedFileAssetId,
                    newState.CreatedDocumentInstanceId,
                    newState.LastError,
                    newState.IsComplete);
            }

            if (EqualityComparer<FirstRunWorkflowState>.Default.Equals(_state, newState))
            {
                return;
            }

            _state = newState;
            if (!string.IsNullOrWhiteSpace(newState.ProgressText))
            {
                OnProgress?.Invoke(newState.ProgressText);
            }

            OnPropertyChanged(nameof(State));
            NotifyStateChanged();
        }
    }

    internal FirstRunViewModel(object workflow, object? discovery)
        : this(MainWindowViewModel.AdaptLegacyFirstRunWorkflow(workflow))
    {
    }

    internal FirstRunViewModel(IDeviceFirstRunWorkflow workflow)
    {
        _standaloneWorkflow = workflow;
        _state = new FirstRunWorkflowState(FirstRunStep.Library, "Create a library identity.", null, null, null, null,
            null, null, false);
        OpenDatabaseCommand = new AsyncCommand(OpenDatabaseAsync);
        CreateLibraryCommand = new AsyncCommand(CreateLibraryAsync);
        ScanCommand = new AsyncCommand(ScanDirectoryAsync);
        ImportCommand = new AsyncCommand(ImportPdfAsync);
        FinishSetupCommand = new AsyncCommand(FinishSetupAsync);
        CompleteCommand = FinishSetupCommand;
    }

    public FirstRunViewModel(
        Func<string, Task<LibraryImportOrchestrator?>> openDatabase,
        IModalOperationRunner? modalOperations = null,
        Func<Task>? complete = null)
    {
        _openDatabase = async path => MainWindowViewModel.AdaptFirstRunOrchestrator(await openDatabase(path));
        _modalOperations = modalOperations;
        _state = FirstRunWorkflowState.Initial();
        OpenDatabaseCommand = new AsyncCommand(OpenDatabaseAsync);
        CreateLibraryCommand = new AsyncCommand(CreateLibraryAsync);
        ScanCommand = new AsyncCommand(ScanDirectoryAsync);
        ImportCommand = new AsyncCommand(ImportPdfAsync);
        FinishSetupCommand = new AsyncCommand(FinishSetupAsync);
        CompleteCommand = new AsyncCommand(complete ?? FinishSetupAsync);
    }

    [ExcludeFromDerivedGeneration] public string CurrentStep => State.CurrentStep;

    [ExcludeFromDerivedGeneration] public string ProgressText => State.ProgressText;

    [ExcludeFromDerivedGeneration] public string? LastError => State.LastError;

    [ExcludeFromDerivedGeneration] public bool IsComplete => State.IsComplete;

    [ExcludeFromDerivedGeneration] public bool HasError => !string.IsNullOrWhiteSpace(LastError);

    [ObservableProperty] public partial string? DatabasePath { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCreateMode))]
    public partial bool IsImportMode { get; set; }

    public bool IsCreateMode
    {
        get => !IsImportMode;
        set
        {
            if (value)
            {
                IsImportMode = false;
            }
        }
    }

    public Controls.PathPickerMode DatabasePickerMode =>
        IsImportMode ? Controls.PathPickerMode.OpenFile : Controls.PathPickerMode.SaveFile;

    [ObservableProperty] public partial string LibraryName { get; set; } = "My Library";

    [ObservableProperty] public partial string ScanRoot { get; set; } = "";

    [ObservableProperty] public partial SelectedFileSearchRoot? SelectedScanRoot { get; set; }

    [ExcludeFromDerivedGeneration] public ObservableCollection<PdfCandidateViewModel> PdfCandidates { get; } = new();

    [ObservableProperty] public partial PdfCandidateViewModel? SelectedPdf { get; set; }

    [ObservableProperty] public partial string ItemTitle { get; set; } = "";

    [ObservableProperty] public partial string ItemAuthors { get; set; } = "";

    [ObservableProperty] public partial string MinerUToken { get; set; } = "";

    [ObservableProperty] public partial int ImportedPdfCount { get; set; }

    [ObservableProperty] public partial int FailedImportCount { get; set; }

    [ExcludeFromDerivedGeneration] public bool ShowInitStep => CurrentStep == FirstRunStep.Database;

    [ExcludeFromDerivedGeneration] public bool ShowLibraryStep => CurrentStep == FirstRunStep.Library;

    [ExcludeFromDerivedGeneration] public bool ShowScanStep => CurrentStep == FirstRunStep.Scan;

    [ExcludeFromDerivedGeneration] public bool ShowImportStep => false;

    [ExcludeFromDerivedGeneration] public bool ShowMinerUConfigStep => CurrentStep == FirstRunStep.MinerUConfig;

    [ExcludeFromDerivedGeneration] public bool ShowExtractStep => CurrentStep == FirstRunStep.Extract;

    [ExcludeFromDerivedGeneration] public bool ShowIndexStep => CurrentStep == FirstRunStep.Index;

    [ExcludeFromDerivedGeneration] public bool ShowVerifyStep => CurrentStep == FirstRunStep.McpVerify;

    [ExcludeFromDerivedGeneration] public bool ShowCompleteStep => CurrentStep == FirstRunStep.Complete;

    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ExcludeFromDerivedGeneration]
    public int ProgressPercent => CurrentStep switch
    {
        FirstRunStep.Database => 25,
        FirstRunStep.Library => 50,
        FirstRunStep.Scan => 75,
        FirstRunStep.MinerUConfig => 90,
        FirstRunStep.Complete => 100,
        _ => 0
    };

    [ExcludeFromDerivedGeneration]
    public string StepProgressText => UiText.Format("FirstRunStepProgress", CurrentStep switch
    {
        FirstRunStep.Library => 2,
        FirstRunStep.Scan => 3,
        FirstRunStep.MinerUConfig or FirstRunStep.Complete => 4,
        _ => 1
    }, 4);

    public AsyncCommand OpenDatabaseCommand { get; }
    public AsyncCommand CreateLibraryCommand { get; }
    public AsyncCommand ScanCommand { get; }
    public AsyncCommand ImportCommand { get; }
    public AsyncCommand FinishSetupCommand { get; }
    public AsyncCommand CompleteCommand { get; }

    public async Task OpenDatabaseAsync()
    {
        if (_openDatabase is null || string.IsNullOrWhiteSpace(DatabasePath))
        {
            return;
        }

        _existingDatabaseSetup = null;

        if (IsImportMode)
        {
            if (!File.Exists(DatabasePath) || new FileInfo(DatabasePath).Length == 0)
            {
                State = new FirstRunWorkflowState(FirstRunStep.Database, UiText.Get("SelectedDatabaseMissingOrEmpty"),
                    null, null, null, null, null,
                    UiText.Get("SelectedDatabaseMissingOrEmpty"), false);
                return;
            }

            try
            {
                string databasePath = DatabasePath;
                ExistingDatabaseSetup setup =
                    await Task.Run(() => MainWindowViewModel.InspectFirstRunDatabaseAsync(databasePath));
                if (DatabasePath != databasePath)
                {
                    return;
                }

                _existingDatabaseSetup = setup;
            }
            catch (Exception ex)
            {
                State = new FirstRunWorkflowState(FirstRunStep.Database,
                    UiText.Get("InvalidPatchouliNETDatabaseFormat"), null, null, null,
                    null, null, UiText.Format("ValidationFailed", ex.Message), false);
                return;
            }
        }

        IsBusy = true;
        try
        {
            _openedWorkflow = await _openDatabase(DatabasePath);
            State = _existingDatabaseSetup is null
                ? new FirstRunWorkflowState(FirstRunStep.Library, UiText.Get("DatabaseReadyCreateALibraryIdentity"),
                    null, null, null, null, null,
                    null, false)
                : ToWorkflowState(_existingDatabaseSetup);
        }
        catch (Exception ex)
        {
            State = new FirstRunWorkflowState(FirstRunStep.Database, UiText.Get("CannotOpenDatabase"), null, null, null,
                null, null,
                ex.Message, false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Resume(LibraryImportOrchestrator orchestrator, ExistingDatabaseSetup? setup)
    {
        _openedWorkflow = MainWindowViewModel.AdaptFirstRunOrchestrator(orchestrator);
        State = setup is null
            ? new FirstRunWorkflowState(FirstRunStep.Library, UiText.Get("DatabaseReadyCreateALibraryIdentity"), null,
                null, null, null, null, null, false)
            : ToWorkflowState(setup);
    }

    public async Task CreateLibraryAsync()
    {
        if (string.IsNullOrWhiteSpace(LibraryName))
        {
            return;
        }

        IDeviceFirstRunWorkflow? workflow = _openedWorkflow ?? _standaloneWorkflow;
        if (workflow is null)
        {
            SetWorkflowMissingError();
            return;
        }

        IsBusy = true;
        try
        {
            string name = LibraryName;
            FirstRunWorkflowState state = await Task.Run(() => workflow.CreateLibraryAsync(name));
            if (ReferenceEquals(workflow, _openedWorkflow ?? _standaloneWorkflow))
            {
                State = state;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ScanDirectoryAsync()
    {
        if (SelectedScanRoot is null)
        {
            return;
        }

        IDeviceFirstRunWorkflow? workflow = _openedWorkflow ?? _standaloneWorkflow;
        if (workflow is null)
        {
            SetWorkflowMissingError();
            return;
        }

        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            SelectedFileSearchRoot scanRoot = SelectedScanRoot;
            string? libraryId = _state.CreatedLibraryId;
            DeviceFirstRunImportResult result = _modalOperations is null
                ? await Task.Run(() => workflow.ScanAndImportAsync(scanRoot, libraryId))
                : await _modalOperations.RunAsync(
                    new ModalOperationOptions(
                        UiText.Get("InitialScanAndImport"),
                        UiText.Get("ScanningFolderAndImportingPDFItems"),
                        true),
                    context => workflow.ScanAndImportAsync(scanRoot, libraryId, context.CancellationToken,
                        context.Report));

            State = result.State;
            PdfCandidates.Clear();
            foreach (PdfCandidate c in result.ScanResult.Candidates)
            {
                PdfCandidates.Add(new PdfCandidateViewModel(c));
            }

            ImportedPdfCount = result.ImportedCount;
            FailedImportCount = result.FailedCount;
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            State = new FirstRunWorkflowState(
                FirstRunStep.Scan,
                UiText.Get("ScanAndImportCanceled"),
                _state.SelectedPdfPath,
                _state.CreatedLibraryId,
                _state.CreatedItemId,
                _state.CreatedFileAssetId,
                _state.CreatedDocumentInstanceId,
                UiText.Get("OperationCanceled"),
                false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ImportPdfAsync()
    {
        if (SelectedPdf is null)
        {
            return;
        }

        IDeviceFirstRunWorkflow? workflow = _openedWorkflow ?? _standaloneWorkflow;
        if (workflow is null)
        {
            SetWorkflowMissingError();
            return;
        }

        IsBusy = true;
        try
        {
            PdfImportRequest request = new(SelectedPdf.Path, ItemTitle, ItemAuthors, null);
            State = _modalOperations is null
                ? await Task.Run(() => workflow.ImportPdfAsync(request))
                : await _modalOperations.RunAsync(
                    new ModalOperationOptions(
                        UiText.Get("ImportPDFItems"),
                        UiText.Get("ReadingPDFsAndCreatingItems"),
                        true),
                    context => workflow.ImportPdfAsync(request, context.CancellationToken));
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            State = new FirstRunWorkflowState(
                FirstRunStep.Import,
                UiText.Get("PDFImportCanceled"),
                SelectedPdf.Path,
                _state.CreatedLibraryId,
                _state.CreatedItemId,
                _state.CreatedFileAssetId,
                _state.CreatedDocumentInstanceId,
                UiText.Get("OperationCanceled"),
                false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task FinishSetupAsync()
    {
        if (string.IsNullOrWhiteSpace(MinerUToken))
        {
            State = new FirstRunWorkflowState(
                FirstRunStep.MinerUConfig,
                UiText.Get("EnterAMinerUAPITokenToFinish"),
                _state.SelectedPdfPath,
                _state.CreatedLibraryId,
                _state.CreatedItemId,
                _state.CreatedFileAssetId,
                _state.CreatedDocumentInstanceId,
                UiText.Get("SetupRequiresAMinerUAPIToken"),
                false);
            return Task.CompletedTask;
        }

        State = new FirstRunWorkflowState(
            FirstRunStep.Complete,
            UiText.Get("SetupCompleteRightClickAnImportedItem"),
            _state.SelectedPdfPath,
            _state.CreatedLibraryId,
            _state.CreatedItemId,
            _state.CreatedFileAssetId,
            _state.CreatedDocumentInstanceId,
            null,
            true);
        return Task.CompletedTask;
    }

    private static FirstRunWorkflowState ToWorkflowState(ExistingDatabaseSetup setup)
    {
        return new FirstRunWorkflowState(setup.CurrentStep, setup.ProgressText, null, setup.LibraryId, null, null,
            null, null, setup.IsComplete);
    }

    private void SetWorkflowMissingError()
    {
        State = new FirstRunWorkflowState(FirstRunStep.Database, UiText.Get("OpenARuntimeDatabaseFirst"), null, null,
            null, null, null,
            UiText.Get("OpenARuntimeDatabaseFirst"), false);
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(CurrentStep));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(LastError));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(ShowInitStep));
        OnPropertyChanged(nameof(ShowLibraryStep));
        OnPropertyChanged(nameof(ShowScanStep));
        OnPropertyChanged(nameof(ShowImportStep));
        OnPropertyChanged(nameof(ShowMinerUConfigStep));
        OnPropertyChanged(nameof(ShowExtractStep));
        OnPropertyChanged(nameof(ShowIndexStep));
        OnPropertyChanged(nameof(ShowVerifyStep));
        OnPropertyChanged(nameof(ShowCompleteStep));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(StepProgressText));
    }
}

public sealed partial class MainWindowViewModel
{
    internal static IDeviceFirstRunWorkflow? AdaptFirstRunOrchestrator(LibraryImportOrchestrator? orchestrator)
    {
        return HostServices.AdaptDeviceFirstRunWorkflow(orchestrator);
    }

    internal static IDeviceFirstRunWorkflow AdaptLegacyFirstRunWorkflow(object workflow)
    {
        return HostServices.AdaptLegacyDeviceFirstRunWorkflow(workflow);
    }

    internal static Task<ExistingDatabaseSetup> InspectFirstRunDatabaseAsync(string databasePath)
    {
        return HostServices.InspectDeviceFirstRunDatabaseAsync(databasePath);
    }
}
