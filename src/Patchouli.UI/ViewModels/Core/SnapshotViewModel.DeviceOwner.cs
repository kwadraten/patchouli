using Patchouli.Core.Conflicts;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Operations;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UI.Services;
using Patchouli.UseCases;

namespace Patchouli.UI.ViewModels;

public sealed partial class SnapshotViewModel
{
    /// <summary>Provides presentation services and identifies the active library context.</summary>
    public interface ISnapshotPageOwner
    {
        IHostActivityTracker ActivityTracker { get; }
        IModalOperationRunner ModalOperations { get; }
        int LibraryGeneration { get; }

        string DeviceSummary { get; }

        // Older owners can still perform their preparation step before a local snapshot operation.
        Task<ISnapshotSyncCoordinator>? DeviceOperationsAsync()
        {
            return null;
        }

        bool IsCurrentLibraryContext(ISnapshotSyncCoordinator coordinator, int generation)
        {
            return generation == LibraryGeneration;
        }

        Task PrepareSnapshotOperationAsync()
        {
            return DeviceOperationsAsync() ?? Task.CompletedTask;
        }

        bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation);
        Task LogOperationAsync(string operation, string message);
        Task RefreshSyncedMetadataLookupAsync();

        Task<Result<ConflictResolutionResult>> ResolveConflictAsync(ConflictDescriptor conflict,
            IConflictActionExecutor executor);
    }

    public sealed class DeviceOwner(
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
        // MainWindow still passes the device delegates through this constructor.
        public DeviceOwner(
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
            : this(isCurrentLibrary, generation, deviceSummary, activityTracker, modalOperations, logOperation,
                refreshMetadata, resolveConflict)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(isCurrentDevice);
        }

        public IHostActivityTracker ActivityTracker => activityTracker;
        public IModalOperationRunner ModalOperations => modalOperations;
        public int LibraryGeneration => generation();
        public string DeviceSummary => deviceSummary();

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
