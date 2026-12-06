using System.Text.Json;
using System.Text.Json.Nodes;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.ManagedFiles;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public static StringComparer DeviceLocalFilePathComparer => ManagedFileService.PathComparer();

    public static DeviceManagedFileGroup ProjectDeviceManagedFileGroup(ManagedInventoryGroup group)
    {
        static DeviceDeclaredFile ProjectFile(ManagedFileDownload file)
        {
            return new DeviceDeclaredFile(file.RelativePath, file.DestinationPath);
        }

        return new DeviceManagedFileGroup(group.Name, group.DirectoryKind, group.Directory,
            group.Files.Select(ProjectFile).ToArray(), group.Missing.Select(ProjectFile).ToArray());
    }

    public IDeviceLocalFilesScope CreateDeviceLocalFilesScope(Func<bool> isCurrent,
        Func<DeviceManagedFilesPlan, Func<IProgress<double>?, CancellationToken, Task<Result>>, CancellationToken,
            Task<Result>> confirmAndDownload)
    {
        return new LocalFilesScope(this, isCurrent, confirmAndDownload);
    }

    public static IDeviceSyncSettings CreateDeviceSyncSettings(Func<SyncAppSettings> read,
        Func<SyncAppSettings, DeviceRootBindingAppSettings, CancellationToken, Task<SettingsSaveResult>> saveBinding,
        Func<bool, SyncAppSettings, Task<SettingsSaveResult>> saveMetadataLookup)
    {
        return new SyncSettingsEditor(read, saveBinding, saveMetadataLookup);
    }

    private sealed class LocalFilesScope(
        HostServices services,
        Func<bool> isCurrent,
        Func<DeviceManagedFilesPlan, Func<IProgress<double>?, CancellationToken, Task<Result>>, CancellationToken,
            Task<Result>> confirmAndDownload) : IDeviceLocalFilesScope
    {
        public bool IsCurrent => isCurrent();
        public CancellationToken LifetimeToken => services.LifetimeToken;

        public DeviceLocalWorkDirectories WorkDirectories => new(services.OcrStorage.MinerUWorkDirectory,
            services.OcrStorage.NdlKotenWorkDirectory, services.OcrStorage.NdlLiteWorkDirectory,
            services.OcrStorage.RapidOcrWorkDirectory);

        public async Task<IReadOnlyList<DeviceManagedFileGroup>> DescribeAsync(
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ManagedInventoryGroup> groups = await Task.Run(
                    () => services.ManagedFileInventory.DescribeAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            return groups.Select(ProjectDeviceManagedFileGroup).ToArray();
        }

        public async Task<Result<DevicePageRenderCache>> DescribePageRenderCacheAsync(
            CancellationToken cancellationToken = default)
        {
            Result<PageRenderCacheDescription> result = await Task.Run(
                    () => services.ManagedFileInventory.DescribePageRenderCacheAsync(cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.IsFailure)
            {
                return Result<DevicePageRenderCache>.Failure(result.ErrorCode!, result.ErrorMessage!,
                    result.Conflicts, result.Details);
            }

            PageRenderCacheDescription cache = result.Value;
            return Result<DevicePageRenderCache>.Success(
                new DevicePageRenderCache(cache.Directory, cache.FileCount, cache.TotalBytes));
        }

        public Task<Result> ClearPageRenderCacheAsync()
        {
            return Task.Run(() => services.ManagedFileInventory.ClearPageRenderCacheAsync(services.LifetimeToken));
        }

        public async Task<Result<IDeviceManagedFileDownload>> PrepareDownloadAsync(string directory,
            CancellationToken cancellationToken = default)
        {
            Result<ManagedInventoryDownload> prepared = await Task.Run(
                    () => services.ManagedFileInventory.PrepareDownloadAsync(directory, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            if (prepared.IsFailure)
            {
                return Result<IDeviceManagedFileDownload>.Failure(prepared.ErrorCode!, prepared.ErrorMessage!,
                    prepared.Conflicts, prepared.Details);
            }

            ManagedInventoryDownload download = prepared.Value;
            DeviceManagedFilesPlan plan = ToDeviceManagedFilesPlan(download.Plan);
            return Result<IDeviceManagedFileDownload>.Success(new LocalFilesDownload(plan.IsEmpty,
                token => confirmAndDownload(plan, download.Download, token)));
        }
    }

    private sealed class LocalFilesDownload(bool isEmpty, Func<CancellationToken, Task<Result>> confirmAndDownload)
        : IDeviceManagedFileDownload
    {
        public bool IsEmpty { get; } = isEmpty;

        public Task<Result> ConfirmAndDownloadAsync(CancellationToken cancellationToken = default)
        {
            return confirmAndDownload(cancellationToken);
        }
    }

    private sealed class SyncSettingsEditor(
        Func<SyncAppSettings> read,
        Func<SyncAppSettings, DeviceRootBindingAppSettings, CancellationToken, Task<SettingsSaveResult>> saveBinding,
        Func<bool, SyncAppSettings, Task<SettingsSaveResult>> saveMetadataLookup) : IDeviceSyncSettings
    {
        public IDeviceSyncDraft Read(LibraryId? libraryId = null)
        {
            SyncAppSettings settings = read();
            return new SyncDraft(libraryId is { } id
                ? ToLibraryDraft(settings, settings.CurrentSyncRootBinding(id))
                : settings);
        }

        public IDeviceSyncDraft RestoreDraft(JsonObject savedDraft)
        {
            SyncAppSettings settings = savedDraft.Deserialize<SyncAppSettings>()
                                       ?? throw new JsonException("The sync settings draft is empty.");
            return new SyncDraft(settings);
        }

        public async Task<(SettingsSaveResult Result, IDeviceSyncDraft? Draft)> SaveAsync(LibraryId libraryId,
            IDeviceSyncDraft persisted, IDeviceSyncDraft draft, Func<bool> isCurrent)
        {
            SyncAppSettings previous = ((SyncDraft)persisted).Settings;
            SyncAppSettings next = ((SyncDraft)draft).Settings;
            string fullPath = Path.GetFullPath(next.SyncRoot);
            bool rootChanged = string.IsNullOrWhiteSpace(previous.SyncRoot) ||
                               !string.Equals(Path.GetFullPath(previous.SyncRoot), fullPath,
                                   StringComparison.OrdinalIgnoreCase);
            string logicalRootId = rootChanged || string.IsNullOrWhiteSpace(previous.SyncRootId)
                ? await ResolveSyncRootIdAsync(fullPath)
                : previous.SyncRootId;
            if (!isCurrent())
            {
                return (new SettingsSaveResult(false, AppErrorCodes.InvalidState,
                    "资料库已切换，请重新加载同步设置后再保存。", "library_identity", true), null);
            }

            IReadOnlyList<string> enabledKeys = next.EnabledSettingKeys;
            SnapshotSyncLocalState snapshotState = rootChanged
                ? SnapshotSyncLocalState.NotConfigured
                : previous.SnapshotState ?? SnapshotSyncLocalState.NotConfigured;
            DeviceRootBindingAppSettings binding = new(
                libraryId.ToString(), LogicalRootKinds.SyncRoot, logicalRootId, next.DeviceId, fullPath,
                "settings_ui", Directory.Exists(next.SyncRoot), FileSearchRootAuthorizationKinds.None,
                UpdatedAt: DateTimeOffset.UtcNow.ToString("O"), SnapshotState: snapshotState,
                SyncedSettingKeys: enabledKeys);
            SyncAppSettings saved = ToLibraryDraft(next.WithDeviceBinding(binding), binding);
            bool syncMetadataLookup = saved.IsSettingEnabled(LibrarySettingKeys.MetadataLookup);
            SettingsSaveResult result =
                syncMetadataLookup == previous.IsSettingEnabled(LibrarySettingKeys.MetadataLookup)
                    ? await saveBinding(saved, binding, CancellationToken.None)
                    : await saveMetadataLookup(syncMetadataLookup, saved);
            return (result, result.IsSuccess ? new SyncDraft(saved) : null);
        }

        private static SyncAppSettings ToLibraryDraft(SyncAppSettings sync, DeviceRootBindingAppSettings? binding)
        {
            IReadOnlyList<string> enabledKeys = LibrarySettingCatalog.NormalizeSnapshotKeys(binding?.SyncedSettingKeys);
            return sync with
            {
                SyncRoot = binding?.LocalPath ?? "",
                SyncRootId = binding?.LogicalRootId ?? "",
                SnapshotState = binding?.SnapshotState ?? SnapshotSyncLocalState.NotConfigured,
                SyncedSettingKeys = enabledKeys,
                SyncMetadataLookup = enabledKeys.Contains(LibrarySettingKeys.MetadataLookup, StringComparer.Ordinal)
            };
        }

        private static async Task<string> ResolveSyncRootIdAsync(string syncRoot)
        {
            try
            {
                SnapshotCurrentPointer? current =
                    await Patchouli.Infrastructure.Snapshots.SnapshotPublisher.ReadJsonAsync<SnapshotCurrentPointer>(
                        Path.Combine(syncRoot, "current.json"), CancellationToken.None);
                if (current is not null && !string.IsNullOrWhiteSpace(current.SyncRootId))
                {
                    return current.SyncRootId.Trim();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                _ = exception;
            }

            return Guid.NewGuid().ToString("D");
        }
    }

    private sealed class SyncDraft(SyncAppSettings settings) : IDeviceSyncDraft
    {
        public SyncAppSettings Settings { get; } = settings;

        public DeviceSyncPreferences Preferences { get; } = new(settings.DeviceId, settings.DeviceName,
            settings.SyncRoot, settings.EnabledSettingKeys);

        public IDeviceSyncDraft WithDeviceName(string value)
        {
            return new SyncDraft(Settings with { DeviceName = value });
        }

        public IDeviceSyncDraft WithSyncRoot(string value)
        {
            return new SyncDraft(Settings with { SyncRoot = value });
        }

        public IDeviceSyncDraft WithMetadataLookupSync(bool enabled)
        {
            return new SyncDraft(Settings.WithSettingEnabled(LibrarySettingKeys.MetadataLookup, enabled));
        }

        public JsonObject Serialize()
        {
            return JsonSerializer.SerializeToNode(Settings)!.AsObject();
        }
    }
}
