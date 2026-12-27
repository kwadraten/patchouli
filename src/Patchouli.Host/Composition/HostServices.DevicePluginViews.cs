using System.Text.Json;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Watching;
using Patchouli.Infrastructure.Files;
using Patchouli.Mcp;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDevicePluginViews CreateDevicePluginViews()
    {
        return AdaptDevicePluginViews(Plugins);
    }

    /// <summary>Adapts the plugin double supplied through the UI's test seam.</summary>
    public static IDevicePluginViews ResolveDevicePluginViews(object pluginApi)
    {
        return pluginApi switch
        {
            IDevicePluginViews views => views,
            IMcpPluginApi plugins => AdaptDevicePluginViews(plugins),
            _ => throw new ArgumentException("The plugin API does not provide plugin views.", nameof(pluginApi))
        };
    }

    public static IDevicePluginViews AdaptDevicePluginViews(IMcpPluginApi plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        return new DevicePluginViews(plugins);
    }

    public static DevicePluginViewInfo ProjectDevicePluginView(McpPluginViewInfo view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new DevicePluginViewInfo(view.ViewId, view.Title, view.Placement, view.Uri, view.SourceUri,
            view.SourcePath);
    }

    public IDeviceLibrarySearchRoots CreateDeviceLibrarySearchRoots(Func<bool> isCurrent)
    {
        return new DeviceLibrarySearchRoots(FileResolution, isCurrent);
    }

    public static bool TryValidateDeviceExclusionPatterns(IEnumerable<string> patterns, out string? error)
    {
        return FileSearchRootAccess.TryValidateExclusionPatterns(patterns, out error);
    }

    public static Result<DeviceFileSearchRootRescanSummary> ProjectDeviceFileSearchRootRescan(
        Result<FileSearchRootRescanSummary> result)
    {
        return ProjectDeviceResult(result, static summary => new DeviceFileSearchRootRescanSummary(
            summary.ImportedPdfCount, summary.SkippedKnownPdfCount, summary.FailedPdfCount)
        {
            PendingDownloadCount = summary.PendingDownloadCount
        });
    }

    private static Result<TTarget> ProjectDeviceResult<TSource, TTarget>(Result<TSource> result,
        Func<TSource, TTarget> map)
    {
        return result.IsSuccess
            ? Result<TTarget>.Success(map(result.Value))
            : Result<TTarget>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }

    private sealed class DevicePluginViews(IMcpPluginApi plugins) : IDevicePluginViews
    {
        public IReadOnlyList<DevicePluginMountInfo> Mounts => plugins.Mounts
            .Select(static mount => new DevicePluginMountInfo(mount.PluginId, mount.Name, mount.State))
            .ToArray();

        public IReadOnlyList<DevicePluginViewInfo> Views(string pluginId)
        {
            return plugins.Views(pluginId).Select(ProjectDevicePluginView).ToArray();
        }

        public DevicePluginViewInfo? FindView(string pluginId, string viewId)
        {
            McpPluginViewInfo? view = plugins.FindView(pluginId, viewId);
            return view is null ? null : ProjectDevicePluginView(view);
        }

        public bool AllowsVerb(string pluginId, string verb)
        {
            return plugins.AllowsVerb(pluginId, verb);
        }

        public async Task<Result<DevicePluginViewContent>> FetchAsync(string pluginId, string relativePath,
            CancellationToken cancellationToken = default)
        {
            Result<McpPluginFetchContent> result = await plugins.FetchAsync(pluginId, relativePath, cancellationToken)
                .ConfigureAwait(false);
            return ProjectDeviceResult(result,
                static content => new DevicePluginViewContent(content.ContentType, content.Content));
        }

        public async Task<Result<DevicePluginViewSendOutcome>> SendAsync(string pluginId, string endpointPath,
            string action, JsonElement args, string? requestId, CancellationToken cancellationToken = default)
        {
            Result<McpPluginSendOutcome> result = await plugins.SendAsync(pluginId, endpointPath, action, args,
                requestId, cancellationToken).ConfigureAwait(false);
            return ProjectDeviceResult(result,
                static outcome => new DevicePluginViewSendOutcome(outcome.State, outcome.Result));
        }
    }

    private sealed class DeviceLibrarySearchRoots(IFileResolutionService fileResolution, Func<bool> isCurrent)
        : IDeviceLibrarySearchRoots
    {
        public bool IsCurrent => isCurrent();

        public Task<Result<IReadOnlyList<FileSearchRoot>>> ListAsync()
        {
            return Task.Run(() => fileResolution.ListSearchRootsAsync());
        }

        public Task<Result<FileSearchRoot>> AddAsync(SelectedFileSearchRoot selectedRoot)
        {
            // Registration walks the directory tree and may call native file APIs.
            return Task.Run(() => fileResolution.AddSearchRootAsync(selectedRoot));
        }

        public Task<Result> DeleteAsync(FileSearchRootId rootId)
        {
            return Task.Run(() => fileResolution.DeleteSearchRootAsync(rootId));
        }

        public Task<Result> SetOrderAsync(IReadOnlyList<FileSearchRootId> orderedIds)
        {
            return Task.Run(() => fileResolution.SetSearchRootOrderAsync(orderedIds));
        }
    }
}
