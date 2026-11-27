using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Time;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.Tests;

public sealed partial class SnapshotTests
{
    [Fact]
    public async Task
        Snapshot_contract_publishes_using_existing_coordinator_and_device_package_roundtrip_stays_on_existing_path()
    {
        await using SnapshotTestContext c = await SnapshotTestContext.CreateAsync();
        MemorySnapshotSyncBindingStore bindings = new(new SnapshotSyncBinding(c.Database.Path, "sync-root-a",
            c.SyncRoot, c.StagingRoot, "device-a", SnapshotSyncLocalState.NotConfigured));
        FixedClock clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        SnapshotSyncCoordinator coordinator = new(c.Publisher, c.Importer,
            new SnapshotBranchInspectionService(c.Importer, c.Database.ConnectionFactory,
                new LibraryIdentityService(c.Database.ConnectionFactory, clock)), bindings, clock);
        LocalLibrarySnapshotUseCases port = new(coordinator);
        Result<SnapshotPublished> published = await port.PublishAsync();
        published.IsSuccess.Should().BeTrue(published.ErrorMessage);
        bindings.State.LastPublishedSnapshotId.Should().Be(published.Value.SnapshotId);
        SnapshotCurrentPointer current =
            (await SnapshotPublisher.ReadJsonAsync<SnapshotCurrentPointer>(Path.Combine(c.SyncRoot, "current.json"),
                default))!;
        current.SnapshotId.Should().Be(published.Value.SnapshotId);
        current.LogicalGeneration.Should().Be(published.Value.LogicalGeneration);
        SnapshotSyncStatus nativeStatus = (await coordinator.GetStatusAsync()).Value;
        SnapshotPageStatus status = (await port.GetStatusAsync()).Value;
        status.LibraryId.Should().Be(nativeStatus.LibraryId);
        status.SyncRootId.Should().Be(nativeStatus.SyncRootId);
        status.RemoteSnapshotId.Should().Be(nativeStatus.RemoteCurrent!.SnapshotId);
        status.LocalState.LastPublishedSnapshotId.Should().Be(nativeStatus.LocalState.LastPublishedSnapshotId);
        status.Warnings.Should().Equal(nativeStatus.Warnings);
        string destination = c.SyncRoot + "-cp19-device-export";
        try
        {
            Result<SnapshotExportResult> exported =
                await coordinator.ExportAsync(new SnapshotExportRequest(destination));
            exported.IsSuccess.Should().BeTrue(exported.ErrorMessage);
            File.Exists(exported.Value.ManifestPath).Should().BeTrue();
            File.Exists(Path.Combine(destination, "current.json")).Should().BeFalse();
            (await c.Importer.ValidateSnapshotAsync(exported.Value.ManifestPath)).Value.IsValid.Should().BeTrue();
            // A package recipient has its OWN device binding, with no unrelated producer current pointer.
            // Inspect and apply observe the SAME freshness state; never weaken EnsurePlanIsCurrentAsync.
            MemorySnapshotSyncBindingStore recipientBindings = new(new SnapshotSyncBinding(c.Database.Path,
                "sync-root-a", c.SyncRoot + "-recipient", c.StagingRoot, "device-a",
                SnapshotSyncLocalState.NotConfigured));
            SnapshotSyncCoordinator recipient = new(c.Publisher, c.Importer,
                new SnapshotBranchInspectionService(c.Importer, c.Database.ConnectionFactory,
                    new LibraryIdentityService(c.Database.ConnectionFactory, clock)), recipientBindings, clock);
            Result<SnapshotIncomingPlan> inspected = await recipient.InspectIncomingAsync(
                new SnapshotIncomingRequest(SnapshotIncomingSource.ExportPackage, exported.Value.ManifestPath));
            inspected.IsSuccess.Should().BeTrue(inspected.ErrorMessage);
            SnapshotContentResolutionPlan reviewed = inspected.Value.ContentPlan;
            List<string> resolvedIds = new();
            while (reviewed.BranchImportPlan.Conflicts.FirstOrDefault(conflict =>
                       conflict.Severity == ConflictSeverity.Blocking &&
                       conflict.ResolutionStatus == ConflictResolutionStatus.Unresolved) is { } conflict)
            {
                string action = conflict.ConflictCode switch
                {
                    ConflictCode.SameIdDifferentContent => "keep_local",
                    ConflictCode.PrimaryDocumentConflict => "keep_local_without_incoming",
                    _ => throw new InvalidOperationException("Unexpected roundtrip conflict: " + conflict.ConflictCode)
                };
                Result<SnapshotContentResolutionPlan> resolution =
                    await recipient.ResolveContentConflictAsync(reviewed, conflict.ConflictId!,
                        new ConflictActionSelection(action));
                resolution.IsSuccess.Should().BeTrue(resolution.ErrorMessage);
                reviewed = resolution.Value;
                reviewed.BranchImportPlan.Conflicts.Single(candidate => candidate.ConflictId == conflict.ConflictId)
                    .ResolutionStatus.Should().Be(ConflictResolutionStatus.Resolved,
                        "same existing review action workflow as SnapshotTests, not conflict removal");
                resolvedIds.Add(conflict.ConflictId!);
            }

            resolvedIds.Should().NotBeEmpty();
            reviewed.BranchImportPlan.Conflicts.Where(conflict => resolvedIds.Contains(conflict.ConflictId!)).Should()
                .HaveCount(resolvedIds.Count).And.OnlyContain(conflict =>
                    conflict.ResolutionStatus == ConflictResolutionStatus.Resolved);
            Result<SnapshotApplyResult> applied =
                await recipient.ApplyAsync(reviewed with { IsExplicitlyConfirmed = true });
            applied.IsSuccess.Should().BeTrue(applied.ErrorMessage);
            recipientBindings.State.LastAppliedSnapshotId.Should().Be(exported.Value.SnapshotId);
            (await SnapshotPublisher.ReadJsonAsync<SnapshotCurrentPointer>(Path.Combine(c.SyncRoot, "current.json"),
                default))!.SnapshotId.Should().Be(current.SnapshotId, "export/import must not republish sync current");
        }
        finally
        {
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, true);
            }

            await port.StopAsync();
        }
    }

    [Fact]
    public async Task
        Snapshot_contract_preserves_existing_publish_validation_message_without_another_validation_or_packager()
    {
        await using SnapshotTestContext c = await SnapshotTestContext.CreateAsync();
        MemorySnapshotSyncBindingStore bindings = new(new SnapshotSyncBinding(c.Database.Path, "", "", c.StagingRoot,
            "device-a", SnapshotSyncLocalState.NotConfigured));
        FixedClock clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        SnapshotSyncCoordinator coordinator = new(c.Publisher, c.Importer,
            new SnapshotBranchInspectionService(c.Importer, c.Database.ConnectionFactory,
                new LibraryIdentityService(c.Database.ConnectionFactory, clock)), bindings, clock);
        LocalLibrarySnapshotUseCases port = new(coordinator);
        Result<SnapshotPublishResult> expected = await coordinator.PublishAsync();
        Result<SnapshotPublished> actual = await port.PublishAsync();
        actual.IsFailure.Should().BeTrue();
        actual.ErrorCode.Should().Be(expected.ErrorCode);
        actual.ErrorMessage.Should().Be(expected.ErrorMessage);
        File.Exists(Path.Combine(c.SyncRoot, "current.json")).Should().BeFalse();
        await port.StopAsync();
        (await port.PublishAsync()).ErrorCode.Should().Be(UseCases.SessionErrorCodes.Unavailable);
    }

    [Fact]
    public async Task Snapshot_device_plan_is_rejected_when_real_sync_current_changes_between_inspection_and_apply()
    {
        await using SnapshotTestContext c = await SnapshotTestContext.CreateAsync();
        MemorySnapshotSyncBindingStore bindings = new(new SnapshotSyncBinding(c.Database.Path, "sync-root-a",
            c.SyncRoot, c.StagingRoot, "device-a", SnapshotSyncLocalState.NotConfigured));
        FixedClock clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        SnapshotSyncCoordinator coordinator = new(c.Publisher, c.Importer,
            new SnapshotBranchInspectionService(c.Importer, c.Database.ConnectionFactory,
                new LibraryIdentityService(c.Database.ConnectionFactory, clock)), bindings, clock);
        (await coordinator.PublishAsync()).IsSuccess.Should().BeTrue();
        Result<SnapshotIncomingPlan> inspected =
            await coordinator.InspectIncomingAsync(SnapshotIncomingRequest.CurrentSyncRoot);
        inspected.IsSuccess.Should().BeTrue(inspected.ErrorMessage);
        Result<SnapshotPublishResult> advanced = await coordinator.PublishAsync();
        advanced.IsSuccess.Should().BeTrue();
        Result<SnapshotApplyResult> rejected =
            await coordinator.ApplyAsync(inspected.Value.ContentPlan with { IsExplicitlyConfirmed = true });
        rejected.ErrorCode.Should().Be("snapshot_plan_superseded");
        rejected.ErrorMessage.Should()
            .Be("The remote current snapshot changed after inspection. Inspect the snapshot again before applying it.");
        bindings.State.LastAppliedSnapshotId.Should().BeNull();
        (await SnapshotPublisher.ReadJsonAsync<SnapshotCurrentPointer>(Path.Combine(c.SyncRoot, "current.json"),
            default))!.SnapshotId.Should().Be(advanced.Value.SnapshotId);
    }
}
