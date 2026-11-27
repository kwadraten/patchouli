namespace Patchouli.Core.Library;

/// <summary>Device-owned listener lifetime and the single admitted Library (ADR 0058).</summary>
public interface ILibraryDeviceRuntime : IAsyncDisposable
{
    long Generation { get; }
    Task<object> OpenAsync(LibrarySessionOpenRequest request, CancellationToken cancellationToken = default);
    Task<object> OpenRemoteAsync(RemoteLibraryConnectionProfile profile, CancellationToken cancellationToken = default);
    Task CloseAsync(CancellationToken cancellationToken = default);
}
