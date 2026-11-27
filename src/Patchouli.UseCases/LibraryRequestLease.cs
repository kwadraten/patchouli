namespace Patchouli.UseCases;

/// <summary>Admission to one Library generation. Release in a finally after consuming its result.</summary>
public interface ILibraryRequestLease : IDisposable
{
    ILibraryUseCases UseCases { get; }
    long Generation { get; }
    bool IsCurrent { get; }

    /// <summary>Switch notification for interactive waits only; short business work must drain.</summary>
    CancellationToken Invalidation { get; }
}

public interface ILibraryRequestSource
{
    long Generation { get; }
    bool IsAvailable { get; }
    ILibraryRequestLease? TryAcquire();
}
