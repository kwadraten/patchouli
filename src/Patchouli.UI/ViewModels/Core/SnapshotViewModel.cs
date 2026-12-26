using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Results;
using Patchouli.UI.Services;
using Patchouli.UseCases;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.UI.ViewModels;

public enum SyncCenterSection
{
    Overview,
    Publish,
    Receive
}

public sealed partial class SnapshotViewModel : ViewModelBase
{
    private readonly ISnapshotPageOwner _owner;
    private readonly Func<Task<ILibraryUseCases>> _useCases;
    private SnapshotPageStatus? _status;
    private SnapshotIncomingReview? _incoming;

    [ObservableProperty] public partial NavCategoryViewModel ActiveNavSection { get; set; }
    [ObservableProperty] public partial string ExportDestinationDirectory { get; set; } = "";
    [ObservableProperty] public partial string PackageManifestPath { get; set; } = "";

    [ObservableProperty] public partial bool ConfirmApply { get; set; }

    [ObservableProperty] public partial string IncomingCopyDestinationPath { get; set; } = "";

    [ObservableProperty]
    public partial string OperationMessage { get; private set; } = UiText.Get("SyncFolderUnchecked");

    partial void OnConfirmApplyChanged(bool value)
    {
        Raise(nameof(CanApply));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    partial void OnIncomingCopyDestinationPathChanged(string value)
    {
        KeepIncomingCopyCommand.NotifyCanExecuteChanged();
    }

    public SnapshotViewModel(Func<Task<ILibraryUseCases>> useCases, ISnapshotPageOwner owner)
    {
        using IDisposable commandActivityTracker = AsyncCommand.UseActivityTracker(owner.ActivityTracker);
        _owner = owner;
        _useCases = useCases;
        RefreshCommand = new AsyncCommand(RefreshAsync);
        PublishCommand = new AsyncCommand(PublishAsync);
        ExportCommand = new AsyncCommand(ExportAsync);
        CheckCurrentCommand = new AsyncCommand(CheckCurrentAsync);
        OpenPackageCommand = new AsyncCommand(OpenPackageAsync);
        ResolveConflictsCommand = new AsyncCommand(ResolveConflictsAsync, () => CanResolveContentConflicts);
        ApplyCommand = new AsyncCommand(ApplyAsync, () => CanApply);
        DiscardIncomingCommand = new AsyncCommand(DiscardIncomingAsync, () => HasIncomingPlan);
        KeepIncomingCopyCommand = new AsyncCommand(KeepIncomingCopyAsync,
            () => HasIncomingPlan && !string.IsNullOrWhiteSpace(IncomingCopyDestinationPath));
        ActiveNavSection = NavSections[0];
    }

    public ObservableCollection<NavCategoryViewModel> NavSections { get; } =
    [
        new(UiText.Get("Overview"), "Info", SyncCenterSection.Overview),
        new(UiText.Get("PublishAndExport"), "Cloud", SyncCenterSection.Publish),
        new(UiText.Get("ReceiveAndInspect"), "Search", SyncCenterSection.Receive)
    ];

    public bool IsOverviewSectionActive => ActiveNavSection?.Content is SyncCenterSection.Overview;
    public bool IsPublishSectionActive => ActiveNavSection?.Content is SyncCenterSection.Publish;
    public bool IsReceiveSectionActive => ActiveNavSection?.Content is SyncCenterSection.Receive;

    [ExcludeFromDerivedGeneration]
    public SnapshotOperationState OperationState =>
        _status?.State ?? SnapshotOperationState.NotConfigured;

    [ExcludeFromDerivedGeneration]
    public string OperationStateText => OperationState switch
    {
        SnapshotOperationState.NotConfigured => UiText.Get("NotConfigured"),
        SnapshotOperationState.Ready => UiText.Get("ReadyStatus"),
        SnapshotOperationState.Validating => UiText.Get("Validating"),
        SnapshotOperationState.Publishing => UiText.Get("Publishing"),
        SnapshotOperationState.Published => UiText.Get("Published"),
        SnapshotOperationState.Exporting => UiText.Get("Exporting"),
        SnapshotOperationState.CheckingIncoming => UiText.Get("CheckingIncomingSnapshot"),
        SnapshotOperationState.InspectingBranch => UiText.Get("CheckingSnapshotBranches"),
        SnapshotOperationState.AwaitingContentConflicts => UiText.Get("AwaitingConflictResolution"),
        SnapshotOperationState.Applying => UiText.Get("Applying"),
        SnapshotOperationState.Applied => UiText.Get("Applied"),
        SnapshotOperationState.Cancelled => UiText.Get("Canceled"),
        SnapshotOperationState.Failed => UiText.Get("OperationFailed"),
        _ => OperationState.ToString()
    };

    [ExcludeFromDerivedGeneration]
    public string SyncRootSummary => _status is { IsSyncRootAvailable: true, SyncRootId: not null }
        ? UiText.Format("ReadyBinding", _status.SyncRootId)
        : UiText.Get("UnavailableOrUnconfigured");

    [ExcludeFromDerivedGeneration]
    public string LibrarySummary => _status?.LibraryId is { Length: > 0 } libraryId
        ? libraryId
        : UiText.Get("UnknownIdentity");

    [ExcludeFromDerivedGeneration] public string DeviceSummary => _owner.DeviceSummary;

    [ExcludeFromDerivedGeneration]
    public string BranchDetailSummary
    {
        get
        {
            if (_status is null)
            {
                return UiText.Get("SyncStatusPending");
            }

            SnapshotLocalStatus local = _status.LocalState;
            return
                UiText.Format("LastPublishedLastAppliedLastRemote", ShortId(local.LastPublishedSnapshotId),
                    ShortId(local.LastAppliedSnapshotId), ShortId(local.LastSeenRemoteSnapshotId));
        }
    }

    [ExcludeFromDerivedGeneration]
    public string LastErrorText => _status?.LocalState.LastError is { Length: > 0 } error
        ? UiText.Format("LastError", error)
        : "";

    [ExcludeFromDerivedGeneration] public bool HasLastError => LastErrorText.Length > 0;

    [ExcludeFromDerivedGeneration]
    public string LocalSnapshotSummary => _status?.LocalState.LineageSnapshotId is { Length: > 0 } snapshotId
        ? UiText.Format("LocalBranch", ShortId(snapshotId))
        : UiText.Get("NoSnapshotsPublishedOrAppliedLocally");

    [ExcludeFromDerivedGeneration]
    public string RemoteSnapshotSummary => _status?.RemoteSnapshotId is { Length: > 0 } snapshotId
        ? UiText.Format("CurrentSnapshotInSyncFolder", ShortId(snapshotId))
        : UiText.Get("NoSnapshotAvailableInSyncFolder");

    [ExcludeFromDerivedGeneration] public int IncomingItemCount => _incoming?.ItemCount ?? 0;

    [ExcludeFromDerivedGeneration] public int IncomingDocumentCount => _incoming?.DocumentCount ?? 0;

    [ExcludeFromDerivedGeneration]
    public int BlockingConflictCount => _incoming?.Conflicts.Count(conflict =>
        conflict.Severity == ConflictSeverity.Blocking &&
        conflict.ResolutionStatus == ConflictResolutionStatus.Unresolved) ?? 0;

    [ExcludeFromDerivedGeneration] public int WarningCount => _incoming?.Warnings.Count ?? 0;

    [ExcludeFromDerivedGeneration] public bool HasIncomingPlan => _incoming is not null;

    [ExcludeFromDerivedGeneration]
    public bool CanResolveContentConflicts => _incoming?.Conflicts.Any(IsExecutableContentConflict) == true;

    [ExcludeFromDerivedGeneration]
    public bool CanApply => HasIncomingPlan && ConfirmApply && BlockingConflictCount == 0;

    [ExcludeFromDerivedGeneration]
    public string IncomingSummary => _incoming is null
        ? UiText.Get("NoIncomingSnapshotOpen")
        : UiText.Format("IncomingSnapshotItemsDocumentInstancesBlockingConflicts", IncomingItemCount,
            IncomingDocumentCount, BlockingConflictCount);

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand PublishCommand { get; }
    public AsyncCommand ExportCommand { get; }
    public AsyncCommand CheckCurrentCommand { get; }
    public AsyncCommand OpenPackageCommand { get; }
    public AsyncCommand ResolveConflictsCommand { get; }
    public AsyncCommand ApplyCommand { get; }
    public AsyncCommand DiscardIncomingCommand { get; }
    public AsyncCommand KeepIncomingCopyCommand { get; }

    public async Task RefreshAsync()
    {
        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        Result<SnapshotPageStatus> result = await Task.Run(() => services.Snapshots.GetStatusAsync());
        if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return;
        }

        if (result.IsSuccess)
        {
            _status = result.Value;
            OperationMessage = result.Value.Warnings.Count == 0
                ? UiText.Get("SyncStatusUpdated")
                : string.Join(" ", result.Value.Warnings);
        }
        else
        {
            OperationMessage = DescribeFailure(result);
        }

        RaiseStatus();
    }

    private async Task PublishAsync()
    {
        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        try
        {
            Result<SnapshotPublished> result = await _owner.ModalOperations.RunAsync(
                new ModalOperationOptions(UiText.Get("PublishToSyncFolder"),
                    UiText.Get("CreatingAndValidatingSnapshot"), true),
                async context => await services.Snapshots.PublishAsync(context.CancellationToken));
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            OperationMessage = result.IsSuccess
                ? UiText.Get("SnapshotPublishedToSyncFolder")
                : DescribeFailure(result);
            await RefreshAfterOperationAsync("publish_snapshot", result.IsSuccess, services, libraryGeneration,
                result.ErrorCode);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                OperationMessage = UiText.Get("OperationCanceled");
                await RefreshAfterCancellationAsync("publish_snapshot", services, libraryGeneration);
            }
        }
    }

    private async Task ExportAsync()
    {
        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        ISnapshotUseCases snapshots = await GetSnapshotOperationsAsync(services);
        try
        {
            Result<SnapshotExported> result = await _owner.ModalOperations.RunAsync(
                new ModalOperationOptions(UiText.Get("ExportSnapshotPackage"),
                    UiText.Get("CreatingAPortableSnapshotDirectoryPackage"), true),
                context => snapshots.ExportAsync(ExportDestinationDirectory, context.CancellationToken));
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            OperationMessage = result.IsSuccess
                ? UiText.Get("SnapshotExportedSyncFolderUnchanged")
                : DescribeFailure(result);
            await RefreshAfterOperationAsync("export_snapshot_package", result.IsSuccess, services,
                libraryGeneration, result.ErrorCode);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                OperationMessage = UiText.Get("OperationCanceled");
                await RefreshAfterCancellationAsync("export_snapshot_package", services, libraryGeneration);
            }
        }
    }

    private Task CheckCurrentAsync()
    {
        return InspectAsync(static (snapshots, cancellationToken) => snapshots.InspectCurrentAsync(cancellationToken),
            UiText.Get("CheckSnapshotsInSyncRoot"), "inspect_sync_current");
    }

    private Task OpenPackageAsync()
    {
        return InspectAsync(
            (snapshots, cancellationToken) => snapshots.InspectPackageAsync(PackageManifestPath, cancellationToken),
            UiText.Get("OpenSnapshotDirectoryPackage"),
            "inspect_snapshot_package");
    }

    private async Task InspectAsync(
        Func<ISnapshotUseCases, CancellationToken, Task<Result<SnapshotIncomingReview>>> inspect,
        string title, string operation)
    {
        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        ISnapshotUseCases snapshots = await GetSnapshotOperationsAsync(services);
        try
        {
            Result<SnapshotIncomingReview> result = await _owner.ModalOperations.RunAsync(
                new ModalOperationOptions(title, UiText.Get("ValidatingAndInspectingIncomingContent"), true),
                context => inspect(snapshots, context.CancellationToken));
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            if (result.IsSuccess)
            {
                _incoming = result.Value;
                ConfirmApply = false;
                OperationMessage = BlockingConflictCount > 0
                    ? UiText.Get("ResolveBlockingConflictsBeforeApplying")
                    : UiText.Get("IncomingSnapshotCheckedConfirmBeforeApplying");
            }
            else
            {
                ClearIncomingPlan();
                OperationMessage = DescribeFailure(result);
            }

            if (result.ErrorCode == SessionErrorCodes.CapabilityUnavailable)
            {
                RaiseIncoming();
            }

            await RefreshAfterOperationAsync(operation, result.IsSuccess, services, libraryGeneration,
                result.ErrorCode);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                OperationMessage = UiText.Get("OperationCanceled");
                await RefreshAfterCancellationAsync(operation, services, libraryGeneration);
            }
        }
    }

    private async Task ApplyAsync()
    {
        if (_incoming is not { } review)
        {
            OperationMessage = UiText.Get("CheckAnIncomingSnapshotFirst");
            RaiseIncoming();
            return;
        }

        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        ISnapshotUseCases snapshots = await GetSnapshotOperationsAsync(services);
        try
        {
            Result<SnapshotLocalStatus> result = await _owner.ModalOperations.RunAsync(
                new ModalOperationOptions(UiText.Get("ApplySnapshotContent"),
                    UiText.Get("ValidatingAndApplyingIncomingContent"), true),
                context => snapshots.ApplyAsync(review.ReviewId, ConfirmApply, context.CancellationToken));
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            if (result.IsSuccess)
            {
                ClearIncomingPlan();
                await _owner.RefreshSyncedMetadataLookupAsync();
                if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
                {
                    return;
                }

                OperationMessage = UiText.Get("SnapshotAppliedIndexPending");
            }
            else
            {
                OperationMessage = DescribeFailure(result);
            }

            await RefreshAfterOperationAsync("apply_snapshot_plan", result.IsSuccess, services, libraryGeneration,
                result.ErrorCode);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                OperationMessage = UiText.Get("OperationCanceled");
                await RefreshAfterCancellationAsync("apply_snapshot_plan", services, libraryGeneration);
            }
        }
    }

    private async Task DiscardIncomingAsync()
    {
        if (_incoming is not { } review)
        {
            OperationMessage = UiText.Get("CheckAnIncomingSnapshotFirst");
            RaiseIncoming();
            return;
        }

        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        ISnapshotUseCases snapshots = await GetSnapshotOperationsAsync(services);
        try
        {
            Result result = await _owner.ModalOperations.RunAsync(
                new ModalOperationOptions(UiText.Get("DiscardIncomingSnapshot"),
                    UiText.Get("CleaningUpReviewedContent"), true),
                context => snapshots.DiscardIncomingAsync(review.ReviewId, context.CancellationToken));
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            if (result.IsSuccess)
            {
                ClearIncomingPlan();
                OperationMessage = UiText.Get("IncomingContentDiscardedCurrentLibraryUnchanged");
            }
            else
            {
                OperationMessage = DescribeFailure(result);
            }

            await RefreshAfterOperationAsync("discard_snapshot_branch", result.IsSuccess, services,
                libraryGeneration, result.ErrorCode);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                OperationMessage = UiText.Get("OperationCanceled");
                await RefreshAfterCancellationAsync("discard_snapshot_branch", services, libraryGeneration);
            }
        }
    }

    private async Task KeepIncomingCopyAsync()
    {
        if (_incoming is not { } review)
        {
            OperationMessage = UiText.Get("CheckAnIncomingSnapshotFirst");
            RaiseIncoming();
            return;
        }

        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        ISnapshotUseCases snapshots = await GetSnapshotOperationsAsync(services);
        try
        {
            Result<string> result = await _owner.ModalOperations.RunAsync(
                new ModalOperationOptions(UiText.Get("KeepIncomingCopy"),
                    UiText.Get("CreatingIndependentLibraryCopyAndCleaningUp"), true),
                context => snapshots.KeepIncomingAsSeparateLibraryCopyAsync(review.ReviewId,
                    IncomingCopyDestinationPath,
                    context.CancellationToken));
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            if (result.IsSuccess)
            {
                ClearIncomingPlan();
                OperationMessage = UiText.Format("IndependentLibraryCopySavedAt", result.Value);
            }
            else
            {
                OperationMessage = DescribeFailure(result);
            }

            await RefreshAfterOperationAsync("keep_snapshot_branch_copy", result.IsSuccess, services,
                libraryGeneration, result.ErrorCode);
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
            if (_owner.IsCurrentLibraryContext(services, libraryGeneration))
            {
                OperationMessage = UiText.Get("OperationCanceled");
                await RefreshAfterCancellationAsync("keep_snapshot_branch_copy", services, libraryGeneration);
            }
        }
    }

    private async Task ResolveConflictsAsync()
    {
        if (_incoming is null)
        {
            OperationMessage = UiText.Get("CheckAnIncomingSnapshotFirst");
            RaiseIncoming();
            return;
        }

        ILibraryUseCases services = await _useCases();
        int libraryGeneration = _owner.LibraryGeneration;
        ISnapshotUseCases snapshots = await GetSnapshotOperationsAsync(services);
        while (_owner.IsCurrentLibraryContext(services, libraryGeneration) &&
               _incoming is { } review && review.Conflicts.FirstOrDefault(IsExecutableContentConflict) is { } conflict)
        {
            SnapshotContentConflictActionExecutor executor = new(snapshots, review, conflict.ConflictCode);
            Result<ConflictResolutionResult> resolution = await _owner.ResolveConflictAsync(conflict, executor);
            if (!_owner.IsCurrentLibraryContext(services, libraryGeneration) || !ReferenceEquals(_incoming, review))
            {
                return;
            }

            if (resolution.IsFailure)
            {
                OperationMessage = DescribeFailure(resolution);
                await RefreshAfterOperationAsync("resolve_snapshot_content_conflict", false, services,
                    libraryGeneration, resolution.ErrorCode);
                return;
            }

            if (!resolution.Value.WasExecuted)
            {
                OperationMessage = UiText.Get("ContentConflictsRemainReopenConflictResolution");
                RaiseIncoming();
                return;
            }

            _incoming = executor.Review;
            ConfirmApply = false;
            RaiseIncoming();
        }

        if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return;
        }

        OperationMessage = BlockingConflictCount == 0
            ? UiText.Get("ConflictsResolvedConfirmAgainBeforeApplyingIncoming")
            : UiText.Get("UnsupportedBlockingConflictsPreventApplyingIncomingContent");
        await RefreshAfterOperationAsync("resolve_snapshot_content_conflict", BlockingConflictCount == 0, services,
            libraryGeneration);
    }

    private async Task<ISnapshotUseCases> GetSnapshotOperationsAsync(ILibraryUseCases services)
    {
        if (!services.Capabilities.Snapshot || services.Snapshots is not ISnapshotUseCases snapshots)
        {
            return UnavailableLibrarySnapshots.Instance;
        }

        await _owner.PrepareSnapshotOperationAsync();
        return snapshots;
    }

    private async Task RefreshAfterOperationAsync(string operation, bool succeeded, ILibraryUseCases services,
        int libraryGeneration, string? errorCode = null)
    {
        if (errorCode == SessionErrorCodes.CapabilityUnavailable ||
            !_owner.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return;
        }

        await _owner.LogOperationAsync(operation,
            succeeded ? "Snapshot sync operation completed." : "Snapshot sync operation failed.");
        await RefreshStatusAsync(services, libraryGeneration);
    }

    private async Task RefreshAfterCancellationAsync(string operation, ILibraryUseCases services, int libraryGeneration)
    {
        if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return;
        }

        await _owner.LogOperationAsync(operation, "Snapshot sync operation cancelled.");
        await RefreshStatusAsync(services, libraryGeneration);
    }

    private async Task RefreshStatusAsync(ILibraryUseCases services, int libraryGeneration)
    {
        Result<SnapshotPageStatus> status = await services.Snapshots.GetStatusAsync();
        if (!_owner.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return;
        }

        if (status.IsSuccess)
        {
            _status = status.Value;
        }

        RaiseStatus();
        RaiseIncoming();
    }

    internal void DetachLibraryContext()
    {
        _status = null;
        ClearIncomingPlan();
        OperationMessage = UiText.Get("WaitingForRuntimeDatabaseToOpen");
        RaiseStatus();
    }

    private void RaiseStatus()
    {
        Raise(nameof(OperationState));
        Raise(nameof(OperationStateText));
        Raise(nameof(SyncRootSummary));
        Raise(nameof(LocalSnapshotSummary));
        Raise(nameof(RemoteSnapshotSummary));
        Raise(nameof(LibrarySummary));
        Raise(nameof(DeviceSummary));
        Raise(nameof(BranchDetailSummary));
        Raise(nameof(LastErrorText));
        Raise(nameof(HasLastError));
    }

    private void RaiseIncoming()
    {
        Raise(nameof(IncomingItemCount));
        Raise(nameof(IncomingDocumentCount));
        Raise(nameof(BlockingConflictCount));
        Raise(nameof(WarningCount));
        Raise(nameof(HasIncomingPlan));
        Raise(nameof(CanResolveContentConflicts));
        Raise(nameof(CanApply));
        Raise(nameof(IncomingSummary));
        ApplyCommand.NotifyCanExecuteChanged();
        ResolveConflictsCommand.NotifyCanExecuteChanged();
        DiscardIncomingCommand.NotifyCanExecuteChanged();
        KeepIncomingCopyCommand.NotifyCanExecuteChanged();
    }

    private static bool IsExecutableContentConflict(ConflictDescriptor conflict)
    {
        return conflict.ResolutionStatus == ConflictResolutionStatus.Unresolved &&
               conflict.Severity == ConflictSeverity.Blocking &&
               conflict.ConflictCode is ConflictCode.SameIdDifferentContent or ConflictCode.PrimaryDocumentConflict;
    }

    private void ClearIncomingPlan()
    {
        _incoming = null;
        ConfirmApply = false;
    }

    private static string ShortId(string? snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            return UiText.Get("None");
        }

        return snapshotId.Length <= 8 ? snapshotId : snapshotId[..8];
    }

    private static string DescribeFailure(IOperationOutcome result)
    {
        return UiText.Format("OperationFailedFormat", result.ErrorMessage ?? UiText.Get("UnknownError"));
    }
}
