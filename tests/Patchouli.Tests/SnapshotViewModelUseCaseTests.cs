using FluentAssertions;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Operations;
using Patchouli.Core.Results;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UseCases;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.Tests;

public sealed class SnapshotViewModelUseCaseTests
{
    [Fact]
    public async Task Publish_export_and_check_current_use_the_snapshot_port()
    {
        FakeSnapshots snapshots = new();
        using PageOwner owner = new();
        SnapshotViewModel page = CreatePage(snapshots, owner);
        page.ExportDestinationDirectory = "snapshot-package";

        await page.PublishCommand.ExecuteAsync();
        page.OperationMessage.Should().Be("快照已发布到同步目录。");
        await page.ExportCommand.ExecuteAsync();
        page.OperationMessage.Should().Contain("目录包已导出");
        await page.CheckCurrentCommand.ExecuteAsync();

        snapshots.Calls.Should().Equal("publish", "status", "export:snapshot-package", "status", "check-current",
            "status");
        owner.LoggedOperations.Should().Equal("publish_snapshot", "export_snapshot_package", "inspect_sync_current");
        page.HasIncomingPlan.Should().BeTrue();
        page.IncomingItemCount.Should().Be(3);
        page.IncomingDocumentCount.Should().Be(2);
        page.WarningCount.Should().Be(1);
        page.CanApply.Should().BeFalse();
    }

    [Fact]
    public async Task Package_import_resolves_conflict_then_applies_the_revised_review_with_new_confirmation()
    {
        ConflictDescriptor conflict = new(ConflictCode.SameIdDifferentContent, ConflictDomain.SnapshotSync,
            ConflictSeverity.Blocking, "item", "item-1", "Both devices changed this item.", null, null,
            [new ConflictAction("keep_local", "Keep local")], ConflictId: "conflict-1");
        FakeSnapshots snapshots = new()
        {
            Review = new SnapshotIncomingReview(Guid.NewGuid(), 1, 0, [conflict], [])
        };
        Guid inspectedReviewId = snapshots.Review.ReviewId;
        using PageOwner owner = new();
        SnapshotViewModel page = CreatePage(snapshots, owner);
        page.PackageManifestPath = "incoming/manifest.json";

        await page.OpenPackageCommand.ExecuteAsync();
        snapshots.Calls.Should().Contain("inspect-package:incoming/manifest.json");
        page.BlockingConflictCount.Should().Be(1);
        page.ConfirmApply = true;
        page.CanApply.Should().BeFalse();
        page.CanResolveContentConflicts.Should().BeTrue();

        await page.ResolveConflictsCommand.ExecuteAsync();
        snapshots.ResolvedReviewId.Should().Be(inspectedReviewId);
        snapshots.ResolvedConflictId.Should().Be("conflict-1");
        snapshots.Selection.Should().Be(new ConflictActionSelection("keep_local"));
        snapshots.Review.ReviewId.Should().NotBe(inspectedReviewId);
        page.BlockingConflictCount.Should().Be(0);
        page.CanResolveContentConflicts.Should().BeFalse();
        page.ConfirmApply.Should().BeFalse();
        page.CanApply.Should().BeFalse();

        page.ConfirmApply = true;
        page.CanApply.Should().BeTrue();
        await page.ApplyCommand.ExecuteAsync();

        snapshots.AppliedReviewId.Should().Be(snapshots.Review.ReviewId);
        snapshots.AppliedWithConfirmation.Should().BeTrue();
        owner.MetadataRefreshes.Should().Be(1);
        page.HasIncomingPlan.Should().BeFalse();
        page.ConfirmApply.Should().BeFalse();
        page.OperationMessage.Should().Contain("快照内容已应用");
    }

    [Fact]
    public async Task Capability_unavailable_is_displayed_without_logging_or_refreshing_status()
    {
        ISnapshotUseCases snapshots = new UnavailableSnapshots();
        (await snapshots.InspectCurrentAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        using PageOwner owner = new();
        SnapshotViewModel page = CreatePage(snapshots, owner);

        await page.PublishCommand.ExecuteAsync();
        page.OperationMessage.Should().Be("操作失败：Snapshot operations are not delivered by this session.");
        await page.CheckCurrentCommand.ExecuteAsync();
        page.OperationMessage.Should().Be("操作失败：Snapshot operations are not delivered by this session.");
        await page.OpenPackageCommand.ExecuteAsync();
        page.OperationMessage.Should().Be("操作失败：Snapshot operations are not delivered by this session.");
        await page.ExportCommand.ExecuteAsync();
        page.OperationMessage.Should().Be("操作失败：Snapshot operations are not delivered by this session.");

        page.HasIncomingPlan.Should().BeFalse();
        owner.LoggedOperations.Should().BeEmpty();
        owner.MetadataRefreshes.Should().Be(0);
    }

    private static SnapshotViewModel CreatePage(ISnapshotUseCases snapshots, PageOwner owner)
    {
        ILibraryUseCases library = new SnapshotPageContractTests.SnapshotCases(snapshots);
        return new SnapshotViewModel(() => Task.FromResult(library), owner);
    }

    private sealed class UnavailableSnapshots : ISnapshotUseCases
    {
        public Task<Result<SnapshotPageStatus>> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("An unavailable operation should not trigger a status refresh.");
        }

        public Task<Result<SnapshotPublished>> PublishAsync(CancellationToken cancellationToken = default)
        {
            return UnavailableLibrarySnapshots.Instance.PublishAsync(cancellationToken);
        }
    }

    private sealed class FakeSnapshots : ISnapshotUseCases
    {
        private static readonly SnapshotLocalStatus LocalStatus = new(null, null, null, null,
            SnapshotOperationState.Ready, null, DateTimeOffset.UnixEpoch);

        public List<string> Calls { get; } = [];
        public SnapshotIncomingReview Review { get; set; } = new(Guid.NewGuid(), 3, 2, [], ["review warning"]);
        public Guid ResolvedReviewId { get; private set; }
        public string? ResolvedConflictId { get; private set; }
        public ConflictActionSelection? Selection { get; private set; }
        public Guid AppliedReviewId { get; private set; }
        public bool AppliedWithConfirmation { get; private set; }

        public Task<Result<SnapshotPageStatus>> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("status");
            return Task.FromResult(Result<SnapshotPageStatus>.Success(new SnapshotPageStatus(
                SnapshotOperationState.Ready, "library", "sync-root", true, "current", LocalStatus, [])));
        }

        public Task<Result<SnapshotPublished>> PublishAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("publish");
            return Task.FromResult(Result<SnapshotPublished>.Success(new SnapshotPublished("published", 1, null)));
        }

        public Task<Result<SnapshotExported>> ExportAsync(string destinationDirectory,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("export:" + destinationDirectory);
            return Task.FromResult(Result<SnapshotExported>.Success(new SnapshotExported("exported", null)));
        }

        public Task<Result<SnapshotIncomingReview>> InspectCurrentAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("check-current");
            return Task.FromResult(Result<SnapshotIncomingReview>.Success(Review));
        }

        public Task<Result<SnapshotIncomingReview>> InspectPackageAsync(string manifestPath,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("inspect-package:" + manifestPath);
            return Task.FromResult(Result<SnapshotIncomingReview>.Success(Review));
        }

        public Task<Result<SnapshotIncomingReview>> ResolveContentConflictAsync(Guid reviewId, string conflictId,
            ConflictActionSelection selection, CancellationToken cancellationToken = default)
        {
            ResolvedReviewId = reviewId;
            ResolvedConflictId = conflictId;
            Selection = selection;
            Review = Review with
            {
                ReviewId = Guid.NewGuid(),
                Conflicts = [ConflictResolutionTransitions.Resolve(Review.Conflicts.Single(), selection.ActionId)]
            };
            return Task.FromResult(Result<SnapshotIncomingReview>.Success(Review));
        }

        public Task<Result<SnapshotLocalStatus>> ApplyAsync(Guid reviewId, bool isExplicitlyConfirmed,
            CancellationToken cancellationToken = default)
        {
            AppliedReviewId = reviewId;
            AppliedWithConfirmation = isExplicitlyConfirmed;
            return Task.FromResult(Result<SnapshotLocalStatus>.Success(LocalStatus));
        }
    }

    private sealed class PageOwner : SnapshotViewModel.ISnapshotPageOwner, IModalOperationRunner, IDisposable
    {
        private readonly HostActivityTracker _tracker = new(TimeSpan.Zero);

        public IHostActivityTracker ActivityTracker => _tracker;
        public IModalOperationRunner ModalOperations => this;
        public int LibraryGeneration => 1;
        public string DeviceSummary => "Test device";
        public List<string> LoggedOperations { get; } = [];
        public int MetadataRefreshes { get; private set; }

        public bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation)
        {
            return generation == LibraryGeneration;
        }

        public Task LogOperationAsync(string operation, string message)
        {
            LoggedOperations.Add(operation);
            return Task.CompletedTask;
        }

        public Task RefreshSyncedMetadataLookupAsync()
        {
            MetadataRefreshes++;
            return Task.CompletedTask;
        }

        public async Task<Result<ConflictResolutionResult>> ResolveConflictAsync(ConflictDescriptor conflict,
            IConflictActionExecutor executor)
        {
            Result<ConflictExecutionResult> result =
                await executor.ExecuteAsync(conflict, new ConflictActionSelection("keep_local"));
            return result.IsSuccess
                ? Result<ConflictResolutionResult>.Success(
                    new ConflictResolutionResult(result.Value.Descriptor, result.Value.Disposition, true))
                : Result<ConflictResolutionResult>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts);
        }

        public Task<T> RunAsync<T>(ModalOperationOptions options, Func<ModalOperationContext, Task<T>> operation,
            CancellationToken cancellationToken = default)
        {
            return operation(
                new ModalOperationContext(new BlockingOperationDialogViewModel(), cancellationToken, false));
        }

        public void Dispose()
        {
            _tracker.Dispose();
        }
    }
}
