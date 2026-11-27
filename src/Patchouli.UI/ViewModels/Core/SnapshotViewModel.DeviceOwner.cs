using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UI.Services;
using Patchouli.UseCases;

namespace Patchouli.UI.ViewModels;

public sealed partial class SnapshotViewModel
{
    /// <summary>Device presentation and explicitly BLOCKED path/plan interactions. Not a Library/peer contract.</summary>
    public interface ISnapshotPageOwner
    {
        IHostActivityTracker ActivityTracker { get; }
        IModalOperationRunner ModalOperations { get; }
        int LibraryGeneration { get; }
        string DeviceSummary { get; }
        Task<ISnapshotSyncCoordinator> DeviceOperationsAsync();
        bool IsCurrentLibraryContext(ISnapshotSyncCoordinator coordinator, int generation);
        bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation);
        Task LogOperationAsync(string operation, string message);
        Task RefreshSyncedMetadataLookupAsync();

        Task<Result<ConflictResolutionResult>> ResolveConflictAsync(ConflictDescriptor conflict,
            IConflictActionExecutor executor);
    }

    /// <summary>UNCHANGED device-path adapter remains attributed to this existing audited owner, never a new ratchet exception.</summary>
    public sealed class DeviceOwner(
        Func<Task<HostServices>> services,
        Func<HostServices, int, bool> isCurrentDevice,
        Func<ILibraryUseCases, int, bool> isCurrentLibrary,
        Func<int> generation,
        Func<string> deviceSummary,
        IHostActivityTracker activityTracker,
        IModalOperationRunner modalOperations,
        Func<string, string, Task> logOperation,
        Func<Task> refreshMetadata,
        Func<ConflictDescriptor, IConflictActionExecutor, Task<Result<ConflictResolutionResult>>> resolveConflict)
        : ISnapshotPageOwner
    {
        private HostServices? _deviceServices;
        public IHostActivityTracker ActivityTracker => activityTracker;
        public IModalOperationRunner ModalOperations => modalOperations;
        public int LibraryGeneration => generation();
        public string DeviceSummary => deviceSummary();

        public async Task<ISnapshotSyncCoordinator> DeviceOperationsAsync()
        {
            _deviceServices = await services();
            return _deviceServices.SnapshotSync;
        }

        public bool IsCurrentLibraryContext(ISnapshotSyncCoordinator coordinator, int currentGeneration)
        {
            return _deviceServices is { } current && ReferenceEquals(current.SnapshotSync, coordinator) &&
                   isCurrentDevice(current, currentGeneration);
        }

        public bool IsCurrentLibraryContext(ILibraryUseCases useCases, int currentGeneration)
        {
            return isCurrentLibrary(useCases, currentGeneration);
        }

        public Task LogOperationAsync(string operation, string message)
        {
            return logOperation(operation, message);
        }

        public Task RefreshSyncedMetadataLookupAsync()
        {
            return refreshMetadata();
        }

        public Task<Result<ConflictResolutionResult>> ResolveConflictAsync(ConflictDescriptor conflict,
            IConflictActionExecutor executor)
        {
            return resolveConflict(conflict, executor);
        }
    }
}
