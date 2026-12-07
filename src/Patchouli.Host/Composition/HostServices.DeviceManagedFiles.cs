using Patchouli.Core.Downloads;
using Patchouli.Core.Results;
using Patchouli.Host.Downloads;
using Patchouli.Host.Extensions;
using Patchouli.Host.ManagedFiles;
using Patchouli.Host.Plugins;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    public IDeviceManagedFileDownloads CreateDeviceManagedFileDownloads(
        Func<string, DownloadTaskService, DownloadTaskHandle, Task<Result>> showProgress)
    {
        return CreateDeviceManagedFileDownloads(DownloadTasks, showProgress);
    }

    internal static IDeviceManagedFileDownloads CreateDeviceManagedFileDownloads(DownloadTaskService queue,
        Func<string, DownloadTaskService, DownloadTaskHandle, Task<Result>> showProgress)
    {
        ArgumentNullException.ThrowIfNull(showProgress);
        return new ManagedFileDownloads(queue, showProgress);
    }

    public void AttachDeviceExtensionManagedFiles<TInteraction>(TInteraction interaction,
        Predicate<TInteraction> matches) where TInteraction : class, IDeviceManagedFileInteraction
    {
        ExtensionManagedFileService files = ExtensionFiles ?? throw new InvalidOperationException(
            "HostServices.ExtensionFiles is not registered; managed-file downloads cannot be wired.");
        AttachDeviceExtensionManagedFiles(files, interaction, matches);
    }

    internal static void AttachDeviceExtensionManagedFiles<TInteraction>(ExtensionManagedFileService files,
        TInteraction interaction, Predicate<TInteraction> matches)
        where TInteraction : class, IDeviceManagedFileInteraction
    {
        IExtensionManagedFileInteraction? current = files.Interaction;
        if (ShouldAttach(current, (current as ExtensionInteraction)?.Device, matches))
        {
            // Keep the original handler identity for consumers of the Host interaction property.
            files.Interaction =
                interaction as IExtensionManagedFileInteraction ?? new ExtensionInteraction(interaction);
        }
    }

    public void AttachDevicePluginManagedFiles<TInteraction>(TInteraction interaction,
        Predicate<TInteraction> matches) where TInteraction : class, IDeviceManagedFileInteraction
    {
        AttachDevicePluginManagedFiles(PluginFiles, interaction, matches);
    }

    internal static void AttachDevicePluginManagedFiles<TInteraction>(PluginManagedFileService files,
        TInteraction interaction, Predicate<TInteraction> matches)
        where TInteraction : class, IDeviceManagedFileInteraction
    {
        IPluginManagedFileInteraction? current = files.Interaction;
        if (ShouldAttach(current, (current as PluginInteraction)?.Device, matches))
        {
            files.Interaction = interaction as IPluginManagedFileInteraction ?? new PluginInteraction(interaction);
        }
    }

    private static bool ShouldAttach<TInteraction>(object? current, IDeviceManagedFileInteraction? wrapped,
        Predicate<TInteraction> matches) where TInteraction : class, IDeviceManagedFileInteraction
    {
        return current is null || ((current as TInteraction ?? wrapped as TInteraction) is { } existing &&
                                   !matches(existing));
    }

    public static DeviceManagedFilesPlan ToDeviceManagedFilesPlan(ManagedFilesPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new DeviceManagedFilesPlan(plan.DisplayName, plan.Files.Select(file => ToDeviceManagedFile(
                file.RelativePath, file.DownloadUrl, file.DestinationPath, file.ExpectedBytes, file.OverwritesExisting))
            .ToArray());
    }

    public static DeviceManagedFilesPlan ToDeviceManagedFilesPlan(ExtensionManagedFilesPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new DeviceManagedFilesPlan(plan.DisplayName, plan.Files.Select(file => ToDeviceManagedFile(
                file.RelativePath, file.DownloadUrl, file.DestinationPath, file.ExpectedBytes, file.OverwritesExisting))
            .ToArray());
    }

    public static DeviceManagedFilesPlan ToDeviceManagedFilesPlan(PluginManagedFilesPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new DeviceManagedFilesPlan(plan.DisplayName, plan.Files.Select(file => ToDeviceManagedFile(
                file.RelativePath, file.DownloadUrl, file.DestinationPath, file.ExpectedBytes, file.OverwritesExisting))
            .ToArray());
    }

    private static DeviceManagedFile ToDeviceManagedFile(string relativePath, string? downloadUrl,
        string destinationPath, long? expectedBytes, bool overwritesExisting)
    {
        string? host = Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri) ? uri.Host : null;
        return new DeviceManagedFile(relativePath, host, destinationPath, expectedBytes, overwritesExisting);
    }

    private sealed class ExtensionInteraction(IDeviceManagedFileInteraction device) : IExtensionManagedFileInteraction
    {
        public IDeviceManagedFileInteraction Device { get; } = device;

        public Task<Result> ConfirmAndDownloadAsync(ExtensionManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download, CancellationToken cancellationToken)
        {
            return Device.ConfirmAndDownloadAsync(ToDeviceManagedFilesPlan(plan), download, cancellationToken);
        }
    }

    private sealed class PluginInteraction(IDeviceManagedFileInteraction device) : IPluginManagedFileInteraction
    {
        public IDeviceManagedFileInteraction Device { get; } = device;

        public Task<Result> ConfirmAndDownloadAsync(PluginManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download, CancellationToken cancellationToken)
        {
            return Device.ConfirmAndDownloadAsync(ToDeviceManagedFilesPlan(plan), download, cancellationToken);
        }
    }

    private sealed class ManagedFileDownloads(
        DownloadTaskService queue,
        Func<string, DownloadTaskService, DownloadTaskHandle, Task<Result>> showProgress) : IDeviceManagedFileDownloads
    {
        public async Task<DeviceManagedFileDownloadResult> RunAsync(string title, DeviceManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download, CancellationToken cancellationToken)
        {
            DownloadTaskHandle handle = queue.Start(plan.DisplayName, download, cancellationToken,
                plan.Files.Select(file => new DownloadFileProgress(file.RelativePath, DownloadTaskService.QueuedState,
                    0, file.ExpectedBytes)).ToArray());
            Result result = await showProgress(title, queue, handle).ConfigureAwait(false);
            return new DeviceManagedFileDownloadResult(result,
                result.ErrorCode == DownloadTaskService.CancelledErrorCode);
        }
    }
}
