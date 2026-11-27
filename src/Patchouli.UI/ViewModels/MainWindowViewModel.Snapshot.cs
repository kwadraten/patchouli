using Patchouli.UseCases;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal bool IsCurrentSnapshotUseCases(ILibraryUseCases useCases, int generation)
    {
        return Volatile.Read(ref _librarySwitchInProgress) == 0 && generation == LibraryGeneration &&
               ReferenceEquals(useCases, _remoteSession?.UseCases ?? (_session as ILibraryUseCaseSource)?.UseCases);
    }
}
