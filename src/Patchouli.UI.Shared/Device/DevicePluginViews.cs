using System.Text.Json;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public sealed record DevicePluginMountInfo(string PluginId, string Name, string State);

public sealed record DevicePluginViewInfo(
    string ViewId,
    string Title,
    string Placement,
    string Uri,
    string SourceUri,
    string SourcePath);

public sealed record DevicePluginViewContent(string ContentType, string Content);

public sealed record DevicePluginViewSendOutcome(string State, object? Result);

/// <summary>Mounted plugin view declarations and grant-gated content and document requests.</summary>
public interface IDevicePluginViews
{
    IReadOnlyList<DevicePluginMountInfo> Mounts { get; }
    IReadOnlyList<DevicePluginViewInfo> Views(string pluginId);
    DevicePluginViewInfo? FindView(string pluginId, string viewId);
    bool AllowsVerb(string pluginId, string verb);

    Task<Result<DevicePluginViewContent>> FetchAsync(string pluginId, string relativePath,
        CancellationToken cancellationToken = default);

    Task<Result<DevicePluginViewSendOutcome>> SendAsync(string pluginId, string endpointPath, string action,
        JsonElement args, string? requestId, CancellationToken cancellationToken = default);
}

public sealed record DeviceFileSearchRootRescanSummary(
    int ImportedPdfCount,
    int SkippedKnownPdfCount,
    int FailedPdfCount)
{
    public int PendingDownloadCount { get; init; }
}

/// <summary>File search root settings scoped to the library that supplied them.</summary>
public interface IDeviceLibrarySearchRoots
{
    bool IsCurrent { get; }

    Task<Result<IReadOnlyList<FileSearchRoot>>> ListAsync();
    Task<Result<FileSearchRoot>> AddAsync(SelectedFileSearchRoot selectedRoot);
    Task<Result> DeleteAsync(FileSearchRootId rootId);
    Task<Result> SetOrderAsync(IReadOnlyList<FileSearchRootId> orderedIds);
}
