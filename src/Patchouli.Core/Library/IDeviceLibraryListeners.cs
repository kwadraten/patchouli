namespace Patchouli.Core.Library;

/// <summary>Device listener status/lifecycle surfaces, independent of an admitted Library.</summary>
public interface IDeviceLibraryListeners<out TMcp, out TCitation>
{
    TMcp Mcp { get; }
    TCitation CitationInterop { get; }
}
