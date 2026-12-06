using System.Text.Json;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public sealed record DevicePluginViewInfo(
    string ViewId,
    string Title,
    string Placement,
    string Uri,
    string SourceUri,
    string SourcePath);

public sealed record DevicePluginViewContent(string ContentType, string Content);

public sealed record DevicePluginViewSendOutcome(string State, object? Result);

/// <summary>Plugin view content and document requests behind the device registry's verb grants.</summary>
public interface IDevicePluginViews
{
    bool AllowsVerb(string pluginId, string verb);

    Task<Result<DevicePluginViewContent>> FetchAsync(string pluginId, string relativePath,
        CancellationToken cancellationToken = default);

    Task<Result<DevicePluginViewSendOutcome>> SendAsync(string pluginId, string endpointPath, string action,
        JsonElement args, string? requestId, CancellationToken cancellationToken = default);
}

public sealed record DeviceFileSearchRootRescanSummary(
    int ImportedPdfCount,
    int SkippedKnownPdfCount,
    int FailedPdfCount);

/// <summary>File search root settings scoped to the library that supplied them.</summary>
public interface IDeviceLibrarySearchRoots
{
    bool IsCurrent { get; }

    Task<Result<IReadOnlyList<FileSearchRoot>>> ListAsync();
    Task<Result<FileSearchRoot>> AddAsync(SelectedFileSearchRoot selectedRoot);
    Task<Result> DeleteAsync(FileSearchRootId rootId);
    Task<Result> SetOrderAsync(IReadOnlyList<FileSearchRootId> orderedIds);
}
