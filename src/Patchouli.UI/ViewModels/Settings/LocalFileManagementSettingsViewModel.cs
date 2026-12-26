using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class LocalFileManagementSettingsViewModel : SettingsSectionViewModelBase
{
    private static readonly StringComparer ManagedPathComparer = HostServices.DeviceLocalFilePathComparer;

    private static readonly ManagedFileDialogText DownloadText = new(
        UiText.Get("DownloadFiles"),
        UiText.Get("DownloadAndRepairFiles"),
        UiText.Get("DownloadMissingFilesToUse"),
        UiText.Get("FileRepairPrompt"),
        UiText.Get("DownloadLibraryChanged"),
        UiText.Get("FileDownloadCanceled"),
        UiText.Get("CanceledFileDownload"),
        OcrManagedFileDialogs.DesktopManagedFileInteraction.DeclinedCode,
        OcrManagedFileDialogs.DesktopManagedFileInteraction.CancelledCode);

    private readonly MainWindowViewModel? _main;
    private readonly IDeviceAppSettingsOwner _owner;

    private readonly Dictionary<string, Task> _admittedDownloads = new(ManagedPathComparer);

    private const long BytesPerMiB = 1024L * 1024;

    private long _loadGeneration;
    private long _renderCacheGeneration;
    private bool _isSyncingRenderCache;

    public LocalFileManagementSettingsViewModel(MainWindowViewModel main)
        : this(main, (main ?? throw new ArgumentNullException(nameof(main))).DeviceSettingsOwner)
    {
    }

    public LocalFileManagementSettingsViewModel(IDeviceAppSettingsOwner owner) : this(null, owner)
    {
    }

    private LocalFileManagementSettingsViewModel(MainWindowViewModel? main, IDeviceAppSettingsOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _main = main;
        _owner = owner;
        Locations = new ObservableCollection<ManagedLocationViewModel>();
        RefreshCommand = new AsyncCommand(() => LoadAsync());
        DownloadModelsCommand = new AsyncCommand(DownloadModelsAsync);
        ClearPageRenderCacheCommand = new AsyncCommand(ClearPageRenderCacheAsync);
        OpenPageRenderCacheCommand = new AsyncCommand(OpenPageRenderCacheAsync);
        SyncRenderCacheSettings(_owner.PresentedSettings.RenderCache);
    }

    private MainWindowViewModel RequireLegacyContext()
    {
        return _main ?? throw new NotSupportedException(
            "Inventory, directory identity, downloads, cache deletion and shell operations require the existing device filesystem context.");
    }

    private async Task<IDeviceLocalFilesScope> GetLocalFilesScopeAsync()
    {
        MainWindowViewModel main = RequireLegacyContext();
        HostServices services = await main.ServicesAsync();
        return CreateLocalFilesScope(services, main.LibraryGeneration);
    }

    private IDeviceLocalFilesScope CreateLocalFilesScope(HostServices services, int libraryGeneration)
    {
        MainWindowViewModel main = RequireLegacyContext();
        return services.CreateDeviceLocalFilesScope(() => main.IsCurrentLibraryContext(services, libraryGeneration),
            (plan, download, token) => ManagedFileDialogs.ConfirmDevicePlanAsync(main, services,
                libraryGeneration, plan, download, DownloadText, token));
    }

    [ExcludeFromDerivedGeneration] public ObservableCollection<ManagedLocationViewModel> Locations { get; }

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand DownloadModelsCommand { get; }
    public AsyncCommand ClearPageRenderCacheCommand { get; }
    public AsyncCommand OpenPageRenderCacheCommand { get; }

    [ObservableProperty] public partial bool HasPageRenderCache { get; private set; }

    [ObservableProperty] public partial string PageRenderCacheDirectory { get; private set; } = string.Empty;

    [ObservableProperty] public partial long PageRenderCacheBytes { get; private set; }

    [ObservableProperty] public partial int PageRenderCacheFileCount { get; private set; }

    [ObservableProperty] public partial string PageRenderCacheSizeDisplay { get; private set; } = "0 B";

    [ObservableProperty]
    public partial string PageRenderCacheFileCountDisplay { get; private set; } = UiText.Get("Label0Files");

    [ObservableProperty] public partial double RenderCacheLimitMiB { get; set; }

    [ObservableProperty] public partial double RenderCachePngQuality { get; set; }

    partial void OnRenderCacheLimitMiBChanged(double value)
    {
        QueueRenderCacheSave();
    }

    partial void OnRenderCachePngQualityChanged(double value)
    {
        QueueRenderCacheSave();
    }

    private void QueueRenderCacheSave()
    {
        if (_isSyncingRenderCache)
        {
            return;
        }

        _owner.QueueRenderCachePreferences(RenderCacheLimitMiB, RenderCachePngQuality);
    }

    private void SyncRenderCacheSettings(DeviceRenderCachePreferences settings)
    {
        DeviceRenderCachePreferences normalized = _owner.NormalizeRenderCachePreferences(settings);
        _isSyncingRenderCache = true;
        try
        {
            RenderCacheLimitMiB = Math.Round(normalized.DiskLimitBytes / (double)BytesPerMiB);
            RenderCachePngQuality = normalized.PngQuality;
        }
        finally
        {
            _isSyncingRenderCache = false;
        }
    }

    internal Task RefreshPageRenderCacheAsync(HostServices services, int libraryGeneration,
        CancellationToken cancellationToken = default)
    {
        return RefreshPageRenderCacheAsync(CreateLocalFilesScope(services, libraryGeneration), cancellationToken);
    }

    private async Task RefreshPageRenderCacheAsync(IDeviceLocalFilesScope files,
        CancellationToken cancellationToken = default)
    {
        long generation = Interlocked.Increment(ref _renderCacheGeneration);
        Result<DevicePageRenderCache> described = await files.DescribePageRenderCacheAsync(cancellationToken);
        if (generation != Interlocked.Read(ref _renderCacheGeneration) ||
            !files.IsCurrent ||
            cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (described.IsFailure)
        {
            HasPageRenderCache = false;
            return;
        }

        DevicePageRenderCache cache = described.Value;
        HasPageRenderCache = true;
        PageRenderCacheDirectory = cache.Directory;
        PageRenderCacheBytes = cache.TotalBytes;
        PageRenderCacheFileCount = cache.FileCount;
        PageRenderCacheSizeDisplay = FormatBytes(cache.TotalBytes);
        PageRenderCacheFileCountDisplay = UiText.Format("FilesFormat", cache.FileCount);
    }

    internal async Task ClearPageRenderCacheAsync()
    {
        IDeviceLocalFilesScope files = await GetLocalFilesScopeAsync();
        if (!files.IsCurrent)
        {
            SetStatus(UiText.Get("LibraryChangedRefreshAndRetryCleanup"));
            return;
        }

        ConfirmDialogResult? choice = await RequireLegacyContext().Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("ClearPageRenderCache"),
                UiText.Format("DeleteAllCachedPageRendersAboutPages", PageRenderCacheSizeDisplay),
                UiText.Get("CleanUp"),
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        if (!files.IsCurrent)
        {
            SetStatus(UiText.Get("LibraryChangedCleanupSkipped"));
            return;
        }

        try
        {
            Result cleared = await files.ClearPageRenderCacheAsync();
            if (!files.IsCurrent)
            {
                return;
            }

            await RefreshPageRenderCacheAsync(files);
            if (files.IsCurrent)
            {
                SetStatus(cleared.IsSuccess
                    ? UiText.Get("PageRenderCacheCleared")
                    : UiText.Format("CleanupFailed", cleared.ErrorMessage));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (files.IsCurrent)
            {
                SetStatus(UiText.Format("CleanupFailed", exception.Message));
            }
        }
    }

    private Task OpenPageRenderCacheAsync()
    {
        if (string.IsNullOrEmpty(PageRenderCacheDirectory))
        {
            return Task.CompletedTask;
        }

        Directory.CreateDirectory(PageRenderCacheDirectory);
        Process.Start(new ProcessStartInfo { FileName = PageRenderCacheDirectory, UseShellExecute = true });
        return Task.CompletedTask;
    }

    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        long generation = Interlocked.Increment(ref _loadGeneration);
        if (_main is null)
        {
            SyncRenderCacheSettings(_owner.PresentedSettings.RenderCache);
            return;
        }

        try
        {
            IDeviceLocalFilesScope files = await GetLocalFilesScopeAsync();
            DeviceLocalWorkDirectories storage = files.WorkDirectories;
            IReadOnlyList<DeviceManagedFileGroup> groups = await files.DescribeAsync(cancellationToken);
            if (generation != Volatile.Read(ref _loadGeneration) ||
                !files.IsCurrent ||
                cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Locations.Clear();
            foreach (DeviceManagedFileGroup group in groups)
            {
                Locations.Add(new ManagedLocationViewModel(this, group.Name, group.Directory,
                    true, true, DownloadKindFor(group.DirectoryKind), group));
            }

            Locations.Add(new ManagedLocationViewModel(
                this,
                UiText.Get("MinerUOCRTemporaryFiles"),
                storage.MinerU,
                false,
                true));
            Locations.Add(new ManagedLocationViewModel(
                this,
                UiText.Get("NDLKotenOCRLiteTemporaryFiles"),
                storage.NdlKoten,
                false,
                true));
            Locations.Add(new ManagedLocationViewModel(
                this,
                UiText.Get("NDLOCRLiteTemporaryFiles"),
                storage.NdlLite,
                false,
                true));
            Locations.Add(new ManagedLocationViewModel(
                this,
                UiText.Get("RapidOCRTemporaryFiles"),
                storage.RapidOcr,
                false,
                true));

            foreach (ManagedLocationViewModel location in Locations)
            {
                await location.RefreshAsync(cancellationToken);
            }

            SyncRenderCacheSettings(_owner.PresentedSettings.RenderCache);
            await RefreshPageRenderCacheAsync(files, cancellationToken);

            if (generation == Volatile.Read(ref _loadGeneration) &&
                files.IsCurrent)
            {
                SetStatus(UiText.Get("LocalStorageRefreshed"));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetStatus(UiText.Format("RefreshFailed", exception.Message));
        }
    }

    private static ModelDownloadKind DownloadKindFor(string? directoryKind)
    {
        return directoryKind?.Trim().ToLowerInvariant() switch
        {
            "doclayout-yolo-models" or "doclayout-yolo" => ModelDownloadKind.DocLayoutYolo,
            "pp-doclayout-v3-models" or "pp-doclayout-v3" => ModelDownloadKind.PpDocLayoutV3,
            "ndl-koten-models" or "ndl-koten" => ModelDownloadKind.NdlKoten,
            "ndlocr-lite-models" or "ndlocr-lite" or "ndl-lite" => ModelDownloadKind.NdlLite,
            "rapidocr-models" or "rapidocr" => ModelDownloadKind.RapidOcr,
            _ => ModelDownloadKind.None
        };
    }

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return Task.CompletedTask;
    }

    private async Task DownloadModelsAsync()
    {
        ManagedLocationViewModel? location = Locations.FirstOrDefault(static l => l.CanDownload);
        if (location is null)
        {
            SetStatus(UiText.Get("NoDownloadableFilesAvailable"));
            return;
        }

        await DownloadModelsAsync(location);
    }

    internal async Task DownloadModelsAsync(ManagedLocationViewModel location)
    {
        if (location.Group is null)
        {
            return;
        }

        IDeviceLocalFilesScope files = await GetLocalFilesScopeAsync();
        if (!files.IsCurrent)
        {
            SetStatus(UiText.Get("LibraryChangedRefreshAndRetryDownload"));
            return;
        }

        string key = Path.GetFullPath(location.Path);
        if (ActiveDownload(location.Path) is not null)
        {
            SetStatus(UiText.Format("DownloadAlreadyRunningFor", location.Name));
            return;
        }

        TaskCompletionSource admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _admittedDownloads[key] = admitted.Task;
        try
        {
            Result<IDeviceManagedFileDownload> prepared = await files.PrepareDownloadAsync(location.Path);
            if (!files.IsCurrent)
            {
                return;
            }

            if (prepared.IsFailure)
            {
                SetStatus(UiText.Format("DownloadFailed", prepared.ErrorMessage));
                return;
            }

            IDeviceManagedFileDownload download = prepared.Value;
            if (download.IsEmpty)
            {
                SetStatus(UiText.Format("AllFilesForArePresent", location.Name));
                return;
            }

            SetStatus(UiText.Format("DownloadingFile", location.Name));
            Result result = await download.ConfirmAndDownloadAsync();

            if (!files.IsCurrent)
            {
                return;
            }

            if (result.IsSuccess)
            {
                await location.RefreshAsync();
                if (!files.IsCurrent)
                {
                    return;
                }
            }

            SetStatus(result.IsSuccess
                ? UiText.Format("DownloadCompleteFormat", location.Name)
                : UiText.Format("DownloadIncomplete", result.ErrorMessage));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (files.IsCurrent)
            {
                SetStatus(UiText.Format("DownloadFailed", exception.Message));
            }
        }
        finally
        {
            _admittedDownloads.Remove(key);
            admitted.TrySetResult();
        }
    }

    private Task? ActiveDownload(string path)
    {
        string key = Path.GetFullPath(path);
        if (!_admittedDownloads.TryGetValue(key, out Task? running))
        {
            return null;
        }

        if (!running.IsCompleted)
        {
            return running;
        }

        _admittedDownloads.Remove(key);
        return null;
    }

    internal async Task ClearLocationAsync(ManagedLocationViewModel location)
    {
        if (!Directory.Exists(location.Path))
        {
            SetStatus(UiText.Get("DirectoryMissingOrEmpty"));
            return;
        }

        IDeviceLocalFilesScope files = await GetLocalFilesScopeAsync();
        if (!files.IsCurrent)
        {
            SetStatus(UiText.Get("LibraryChangedRefreshAndRetryCleanup"));
            return;
        }

        if (location.Group is { } declaredGroup)
        {
            await ClearDeclaredGroupAsync(files, location, declaredGroup);
            return;
        }

        ConfirmDialogResult? legacyChoice = await RequireLegacyContext().Dialogs
            .ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    UiText.Format("CleanUpFormat", location.Name),
                    UiText.Format("DeleteAllContentsOfAbout", location.Path, location.SizeDisplay) +
                    UiText.Get("ThisCannotBeUndoneMissingModelsCan"),
                    UiText.Get("CleanUp"),
                    confirmDanger: true));
        if (legacyChoice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        if (!files.IsCurrent)
        {
            SetStatus(UiText.Get("LibraryChangedCleanupSkipped"));
            return;
        }

        try
        {
            await Task.Run(() => ClearDirectoryContents(location.Path));

            await location.RefreshAsync();
            SetStatus(UiText.Format("CleanedUp", location.Name));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetStatus(UiText.Format("CleanupFailed", exception.Message));
        }
    }

    private async Task ClearDeclaredGroupAsync(IDeviceLocalFilesScope files, ManagedLocationViewModel location,
        DeviceManagedFileGroup declaredGroup)
    {
        IReadOnlyList<DeclaredTarget> confirmedTargets =
            await Task.Run(() => DeclaredExistingTargets(declaredGroup));
        if (confirmedTargets.Count == 0)
        {
            SetStatus(UiText.Format("NoDeclaredFilesToRemoveFor", location.Name));
            await location.RefreshAsync();
            return;
        }

        StringBuilder message = new(
            UiText.Format("DeleteDeclaredFilesFor", location.Name, confirmedTargets.Count) +
            UiText.Format("ApproximateSize", FormatBytes(confirmedTargets.Sum(target => target.Bytes))));
        foreach (DeclaredTarget target in confirmedTargets.Take(8))
        {
            message.Append($"\n• {target.Label}");
        }

        if (confirmedTargets.Count > 8)
        {
            message.Append(UiText.Format("Total", confirmedTargets.Count));
        }

        message.Append(UiText.Get("ThisCannotBeUndoneMissingFilesCan"));
        ConfirmDialogResult? choice = await RequireLegacyContext().Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(UiText.Format("CleanUpFormat", location.Name), message.ToString(),
                UiText.Get("CleanUp"),
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        if (!files.IsCurrent)
        {
            SetStatus(UiText.Get("LibraryChangedCleanupSkipped"));
            return;
        }

        DeviceManagedFileGroup? fresh = (await files.DescribeAsync())
            .FirstOrDefault(candidate => ManagedPathComparer.Equals(candidate.Directory, location.Path));
        if (fresh is null || !files.IsCurrent)
        {
            SetStatus(UiText.Get("DirectoryDeclarationChangedCleanupSkipped"));
            return;
        }

        IReadOnlyList<DeclaredTarget> currentTargets = await Task.Run(() => DeclaredExistingTargets(fresh));
        DeclaredTarget[] targets = confirmedTargets.Where(confirmed => currentTargets.Any(current =>
                ManagedPathComparer.Equals(current.Path, confirmed.Path) &&
                current.Bytes == confirmed.Bytes && current.WriteUtcTicks == confirmed.WriteUtcTicks &&
                current.Sha256 == confirmed.Sha256))
            .ToArray();
        try
        {
            int deleted = await Task.Run(() => DeleteDeclaredTargets(targets, files.LifetimeToken));
            await location.RefreshAsync();
            SetStatus(UiText.Format("CleanedUpDeletedDeclaredFiles", location.Name, deleted));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetStatus(UiText.Format("CleanupFailed", exception.Message));
        }
    }

    internal static IReadOnlyList<DeclaredTarget> DeclaredExistingTargets(ManagedInventoryGroup group)
    {
        return DeclaredExistingTargets(HostServices.ProjectDeviceManagedFileGroup(group));
    }

    private static IReadOnlyList<DeclaredTarget> DeclaredExistingTargets(DeviceManagedFileGroup group)
    {
        List<DeclaredTarget> targets = [];
        HashSet<string> seen = new(ManagedPathComparer);
        foreach (DeviceDeclaredFile file in group.Files)
        {
            string destination = Path.GetFullPath(file.DestinationPath);
            if (!seen.Add(destination) || !File.Exists(destination))
            {
                continue;
            }

            try
            {
                FileInfo info = new(destination);
                if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    HasReparseParent(info.Directory))
                {
                    continue;
                }

                using FileStream stream = File.OpenRead(destination);
                targets.Add(new DeclaredTarget(file.RelativePath, destination, info.Length)
                {
                    WriteUtcTicks = info.LastWriteTimeUtc.Ticks,
                    Sha256 = Convert.ToHexString(SHA256.HashData(stream))
                });
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
        }

        return targets;
    }

    internal static int DeleteDeclaredTargets(IReadOnlyList<DeclaredTarget> targets,
        CancellationToken cancellationToken = default)
    {
        int deleted = 0;
        foreach (DeclaredTarget target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                FileInfo info = new(target.Path);
                FileAttributes attributes = File.GetAttributes(target.Path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    HasReparseParent(info.Directory) || info.Length != target.Bytes ||
                    (target.WriteUtcTicks is { } expectedWrite && info.LastWriteTimeUtc.Ticks != expectedWrite))
                {
                    continue;
                }

                if (target.Sha256 is { } expectedHash)
                {
                    using FileStream stream = File.OpenRead(target.Path);
                    if (Convert.ToHexString(SHA256.HashData(stream)) != expectedHash)
                    {
                        continue;
                    }
                }

                File.Delete(target.Path);
                deleted++;
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
        }

        return deleted;
    }

    internal readonly record struct DeclaredTarget(string Label, string Path, long Bytes)
    {
        public long? WriteUtcTicks { get; init; }
        public string? Sha256 { get; init; }
    }

    private static bool HasReparseParent(DirectoryInfo? parent)
    {
        for (; parent is not null; parent = parent.Parent)
        {
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    internal async Task OpenLocationAsync(ManagedLocationViewModel location)
    {
        if (!Directory.Exists(location.Path))
        {
            Directory.CreateDirectory(location.Path);
        }

        Process.Start(new ProcessStartInfo { FileName = location.Path, UseShellExecute = true });
        await Task.CompletedTask;
    }

    private static void ClearDirectoryContents(string path)
    {
        foreach (string file in Directory.GetFiles(path))
        {
            File.Delete(file);
        }

        foreach (string directory in Directory.GetDirectories(path))
        {
            Directory.Delete(directory, true);
        }
    }

    internal static string FormatBytes(long bytes)
    {
        const long kb = 1024;
        const long mb = kb * 1024;
        const long gb = mb * 1024;

        if (bytes >= gb)
        {
            return $"{bytes / (double)gb:0.00} GB";
        }

        if (bytes >= mb)
        {
            return $"{bytes / (double)mb:0.00} MB";
        }

        if (bytes >= kb)
        {
            return $"{bytes / (double)kb:0.00} KB";
        }

        return $"{bytes} B";
    }

    private void SetStatus(string message)
    {
        Status = message;
        RequireLegacyContext().Report(message);
    }
}

public enum ModelDownloadKind
{
    None,
    DocLayoutYolo,
    PpDocLayoutV3,
    NdlKoten,
    NdlLite,
    RapidOcr
}

public sealed partial class ManagedLocationViewModel : ViewModelBase
{
    private readonly LocalFileManagementSettingsViewModel _parent;

    internal ManagedLocationViewModel(
        LocalFileManagementSettingsViewModel parent,
        string name,
        string path,
        bool canDownload,
        bool canClear,
        ModelDownloadKind downloadKind = ModelDownloadKind.None,
        DeviceManagedFileGroup? group = null)
    {
        _parent = parent;
        Name = name;
        Path = path;
        CanDownload = canDownload;
        CanClear = canClear;
        DownloadKind = downloadKind;
        Group = group;
        DownloadCommand = new AsyncCommand(async () => await parent.DownloadModelsAsync(this));
        ClearCommand = new AsyncCommand(async () => await parent.ClearLocationAsync(this));
        OpenCommand = new AsyncCommand(async () => await parent.OpenLocationAsync(this));
    }

    public string Name { get; }
    public string Path { get; }
    public bool CanDownload { get; }
    public bool CanClear { get; }
    public ModelDownloadKind DownloadKind { get; }

    internal DeviceManagedFileGroup? Group { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeDisplay))]
    public partial long SizeBytes { get; private set; }

    [ObservableProperty] public partial int ItemCount { get; private set; }

    [ExcludeFromDerivedGeneration]
    public string SizeDisplay => LocalFileManagementSettingsViewModel.FormatBytes(SizeBytes);

    public string ItemCountDisplay => UiText.Format("Entries", ItemCount);

    public AsyncCommand DownloadCommand { get; }
    public AsyncCommand ClearCommand { get; }
    public AsyncCommand OpenCommand { get; }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await Task.Run(() =>
        {
            if (!Directory.Exists(Path) || (File.GetAttributes(Path) & FileAttributes.ReparsePoint) != 0)
            {
                SizeBytes = 0;
                ItemCount = 0;
                return;
            }

            long totalSize = 0;
            int count = 0;
            Enumerate(Path, ref totalSize, ref count);
            SizeBytes = totalSize;
            ItemCount = count;
        }, cancellationToken);
    }

    private static void Enumerate(string path, ref long totalSize, ref int count)
    {
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (string file in Directory.EnumerateFiles(path, "*", options))
        {
            try
            {
                FileInfo info = new(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != FileAttributes.ReparsePoint)
                {
                    totalSize += info.Length;
                    count++;
                }
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
        }

        foreach (string directory in Directory.EnumerateDirectories(path, "*", options))
        {
            try
            {
                if ((new DirectoryInfo(directory).Attributes & FileAttributes.ReparsePoint) !=
                    FileAttributes.ReparsePoint)
                {
                    count++;
                }
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
        }
    }
}
