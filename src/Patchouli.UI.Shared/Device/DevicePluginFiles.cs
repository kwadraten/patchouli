using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

/// <summary>DeclaredName is an opaque validated manifest-relative identifier, NOT a local filesystem path.</summary>
public sealed record DevicePluginFileStatus(
    string DeclaredName,
    bool Ready,
    bool Mismatch,
    long? ExpectedBytes,
    string? Sha256,
    string? Version);

public sealed record DevicePluginFilesStatus(
    string PluginId,
    IReadOnlyList<DevicePluginFileStatus> Files,
    bool AllReady);

public interface IDevicePluginFiles
{
    Result<DevicePluginFilesStatus> Status(string pluginId);
    Task<Result<DevicePluginFilesStatus>> EnsureAsync(string pluginId, CancellationToken cancellationToken = default);
}
