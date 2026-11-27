using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Snapshots;

namespace Patchouli.Tests;

public sealed class SnapshotPageContractTests
{
    [Fact]
    public async Task
        Snapshot_page_is_constructible_with_contract_and_device_owner_fake_store_NO_MainWindow_or_database_and_preserves_status_and_order()
    {
        ISnapshotSyncCoordinator coordinator = DispatchProxy.Create<ISnapshotSyncCoordinator, MemorySnapshotStore>();
        MemorySnapshotStore store = (MemorySnapshotStore)(object)coordinator;
        LocalLibrarySnapshotUseCases port = new(coordinator);
        ILibraryUseCases cases = new SnapshotCases(port);
        using DeviceOwner owner = new(coordinator, store.Events);
        SnapshotViewModel vm = new(() => Task.FromResult(cases), owner);
        await vm.RefreshCommand.ExecuteAsync();
        vm.OperationState.Should().Be(SnapshotOperationState.Published);
        vm.OperationStateText.Should().Be("已发布");
        vm.SyncRootSummary.Should().Be("已就绪（绑定 binding-id）");
        vm.LibrarySummary.Should().Be("library-id");
        vm.DeviceSummary.Should().Be("Fake device（fake-device）");
        vm.LocalSnapshotSummary.Should().Be("本机分支：lineage-");
        vm.RemoteSnapshotSummary.Should().Be("同步目录当前快照：remote-s");
        vm.BranchDetailSummary.Should().Be("最近发布：publishe；最近应用：applied-；最近远端：seen-rem");
        vm.LastErrorText.Should().Be("最近错误：prior error");
        vm.OperationMessage.Should().Be("status warning");
        SnapshotPageStatus projected = (await port.GetStatusAsync()).Value;
        projected.LocalState.UpdatedAt.Should().Be(store.Status.LocalState.UpdatedAt);
        projected.LocalState.OperationState.Should().Be((SnapshotOperationState)store.Status.LocalState.OperationState);
        JsonSerializer.Serialize(projected).Should().NotContain(MemorySnapshotStore.DevicePath);
        Enum.GetNames<SnapshotOperationState>().Should().Equal(Enum.GetNames<SnapshotSyncOperationState>());
        store.Events.Clear();
        await vm.PublishCommand.ExecuteAsync();
        store.Events.Should().Equal("modal:发布到同步目录", "publish", "modal.complete", "log:publish_snapshot", "status");
        vm.OperationMessage.Should().Be("快照已发布到同步目录。");
        owner.DeviceAcquires.Should().Be(0);
        JsonSerializer.Serialize((await port.PublishAsync()).Value).Should().NotContain(MemorySnapshotStore.DevicePath);
        store.FailPublish = true;
        store.Events.Clear();
        await vm.PublishCommand.ExecuteAsync();
        vm.OperationMessage.Should().Be("操作失败：Existing validation message.");
        store.Events.Should().Equal("modal:发布到同步目录", "publish", "modal.complete", "log:publish_snapshot", "status");
        await port.StopAsync();
    }

    [Fact]
    public async Task Snapshot_page_retains_blocked_device_package_paths_without_laundering_them_into_Library_contract()
    {
        ISnapshotSyncCoordinator coordinator = DispatchProxy.Create<ISnapshotSyncCoordinator, MemorySnapshotStore>();
        MemorySnapshotStore store = (MemorySnapshotStore)(object)coordinator;
        LocalLibrarySnapshotUseCases port = new(coordinator);
        ILibraryUseCases cases = new SnapshotCases(port);
        using DeviceOwner owner = new(coordinator, store.Events);
        SnapshotViewModel vm = new(() => Task.FromResult(cases), owner)
        {
            ExportDestinationDirectory = MemorySnapshotStore.DevicePath + "export",
            PackageManifestPath = MemorySnapshotStore.DevicePath + "manifest.json"
        };
        await vm.ExportCommand.ExecuteAsync();
        store.ExportRequest!.DestinationDirectory.Should().Be(vm.ExportDestinationDirectory);
        store.Events.Should().Equal("device.acquire", "modal:导出快照包", "export", "modal.complete",
            "log:export_snapshot_package", "status");
        store.Events.Clear();
        await vm.OpenPackageCommand.ExecuteAsync();
        store.IncomingRequest!.ManifestPath.Should().Be(vm.PackageManifestPath);
        store.IncomingRequest.Source.Should().Be(SnapshotIncomingSource.ExportPackage);
        vm.OperationMessage.Should().Be("操作失败：Existing device package validation.");
        store.Events.Should().Equal("device.acquire", "modal:打开快照目录包", "inspect", "modal.complete",
            "log:inspect_snapshot_package", "status");
        store.Events.Clear();
        await vm.CheckCurrentCommand.ExecuteAsync();
        store.IncomingRequest.Should().Be(SnapshotIncomingRequest.CurrentSyncRoot);
        typeof(ILibrarySnapshotUseCases).GetMethods().Select(method => method.Name).Should()
            .Equal("GetStatusAsync", "PublishAsync");
        typeof(ILibrarySnapshotUseCases).GetMethods().SelectMany(method => method.GetParameters()).Should()
            .OnlyContain(parameter => parameter.ParameterType == typeof(CancellationToken));
        await port.StopAsync();
    }

    public sealed class SnapshotCases(ILibrarySnapshotUseCases snapshots) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Local;
        public LibrarySessionCapabilities Capabilities => new(true, true, Snapshot: true);
        public ICitationUseCases Citations => throw new NotSupportedException();
        public IWebCaptureService Capture => throw new NotSupportedException();
        public ILibrarySnapshotUseCases Snapshots => snapshots;

        public UseCases.Catalog.ILibraryCatalogUseCases Catalog =>
            throw new NotSupportedException("Snapshot page must not query catalog.");
    }

    public class MemorySnapshotStore : DispatchProxy
    {
        public const string DevicePath = "C:\\DEVICE-ONLY-DO-NOT-TRANSPORT\\";
        public List<string> Events = [];
        public bool FailPublish;
        public SnapshotExportRequest? ExportRequest;
        public SnapshotIncomingRequest? IncomingRequest;

        public SnapshotSyncStatus Status = new(SnapshotSyncOperationState.Published, "library-id", "binding-id", true,
            new SnapshotCurrentPointer("remote-snapshot", DevicePath + "remote-manifest", "library-id", 17,
                DateTimeOffset.UnixEpoch),
            new SnapshotSyncLocalState("published-id", "applied-id", "seen-remote", "lineage-id",
                SnapshotSyncOperationState.Published, "prior error", DateTimeOffset.UnixEpoch), ["status warning"]);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(ISnapshotSyncCoordinator.GetStatusAsync):
                    Events.Add("status");
                    return Task.FromResult(Result<SnapshotSyncStatus>.Success(Status));
                case nameof(ISnapshotSyncCoordinator.PublishAsync):
                    Events.Add("publish");
                    return Task.FromResult(FailPublish
                        ? Result<SnapshotPublishResult>.Failure(AppErrorCodes.ValidationFailed,
                            "Existing validation message.")
                        : Result<SnapshotPublishResult>.Success(new SnapshotPublishResult("published-id",
                            DevicePath + "manifest", DevicePath + "current", [], 17, "warning")));
                case nameof(ISnapshotSyncCoordinator.ExportAsync):
                    Events.Add("export");
                    ExportRequest = (SnapshotExportRequest)args![0]!;
                    return Task.FromResult(Result<SnapshotExportResult>.Success(new SnapshotExportResult("export-id",
                        ExportRequest.DestinationDirectory, DevicePath + "manifest", [], null)));
                case nameof(ISnapshotSyncCoordinator.InspectIncomingAsync):
                    Events.Add("inspect");
                    IncomingRequest = (SnapshotIncomingRequest)args![0]!;
                    return Task.FromResult(Result<SnapshotIncomingPlan>.Failure(AppErrorCodes.ValidationFailed,
                        "Existing device package validation."));
                default: throw new InvalidOperationException("Unexpected snapshot operation: " + method.Name);
            }
        }
    }

    public sealed class DeviceOwner : SnapshotViewModel.ISnapshotPageOwner, IDisposable
    {
        private readonly HostActivityTracker _tracker = new(TimeSpan.Zero);
        private readonly ISnapshotSyncCoordinator _device;
        private readonly List<string> _events;

        public DeviceOwner(ISnapshotSyncCoordinator device, List<string> events)
        {
            _device = device;
            _events = events;
            ModalOperations = new Modal(events);
        }

        public IHostActivityTracker ActivityTracker => _tracker;
        public IModalOperationRunner ModalOperations { get; }
        public int LibraryGeneration => 1;
        public string DeviceSummary => "Fake device（fake-device）";
        public int DeviceAcquires;

        public Task<ISnapshotSyncCoordinator> DeviceOperationsAsync()
        {
            DeviceAcquires++;
            _events.Add("device.acquire");
            return Task.FromResult(_device);
        }

        public bool IsCurrentLibraryContext(ISnapshotSyncCoordinator coordinator, int generation)
        {
            return generation == LibraryGeneration;
        }

        public bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation)
        {
            return generation == LibraryGeneration;
        }

        public Task LogOperationAsync(string operation, string message)
        {
            _events.Add("log:" + operation);
            return Task.CompletedTask;
        }

        public Task RefreshSyncedMetadataLookupAsync()
        {
            return Task.CompletedTask;
        }

        public Task<Result<ConflictResolutionResult>> ResolveConflictAsync(ConflictDescriptor conflict,
            IConflictActionExecutor executor)
        {
            throw new NotSupportedException();
        }

        public void Dispose()
        {
            _tracker.Dispose();
        }

        private sealed class Modal(List<string> events) : IModalOperationRunner
        {
            public async Task<T> RunAsync<T>(ModalOperationOptions options,
                Func<ModalOperationContext, Task<T>> operation, CancellationToken cancellationToken = default)
            {
                events.Add("modal:" + options.Title);
                T result = await operation(new ModalOperationContext(new BlockingOperationDialogViewModel(),
                    cancellationToken, false));
                events.Add("modal.complete");
                return result;
            }
        }
    }
}
