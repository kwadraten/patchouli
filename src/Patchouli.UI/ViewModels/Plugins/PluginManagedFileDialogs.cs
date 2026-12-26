using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Plugins;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

internal static class PluginManagedFileDialogs
{
    internal const string CancelledCode = "cancelled";
    internal const string UnsupportedCode = "unsupported";

    public static void EnsureAttached(MainWindowViewModel main, HostServices services)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(services);
        services.AttachDevicePluginManagedFiles(
            new DesktopPluginManagedFileInteraction(main, services, main.LibraryGeneration),
            existing => existing.Matches(main, services));
    }

    internal static async Task<Result<PluginManagedFilesView>> StatusAsync(
        MainWindowViewModel main, string pluginId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        try
        {
            if (main.PluginFilesStatusOverride is { } probe)
            {
                return await probe(pluginId, cancellationToken).ConfigureAwait(false);
            }

            IDevicePluginFiles? api = await main.DevicePluginFilesAsync();
            return api is not null
                ? ToView(api.Status(pluginId))
                : Result<PluginManagedFilesView>.Failure(UnsupportedCode,
                    "The host does not expose a managed-files capability.");
        }
        catch (OperationCanceledException)
        {
            return Result<PluginManagedFilesView>.Failure(CancelledCode, UiText.Get("OperationCanceled"));
        }
    }

    internal static async Task<Result<PluginManagedFilesView>> EnsureAsync(
        MainWindowViewModel main, string pluginId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        try
        {
            if (main.PluginFilesEnsureOverride is { } probe)
            {
                return await probe(pluginId, cancellationToken).ConfigureAwait(false);
            }

            IDevicePluginFiles? api = await main.DevicePluginFilesAsync();
            if (api is null)
            {
                return Result<PluginManagedFilesView>.Failure(UnsupportedCode,
                    "The host does not expose a managed-files capability.");
            }

            Result<DevicePluginFilesStatus> ensured = await api.EnsureAsync(pluginId, cancellationToken)
                .ConfigureAwait(false);
            if (ensured.IsFailure)
            {
                return Result<PluginManagedFilesView>.Failure(ensured.ErrorCode!,
                    ensured.ErrorMessage!);
            }

            Result<PluginManagedFilesView> view = ToView(ensured);
            return view.IsSuccess
                ? Result<PluginManagedFilesView>.Success(view.Value with { State = "completed" })
                : view;
        }
        catch (OperationCanceledException)
        {
            return Result<PluginManagedFilesView>.Failure(CancelledCode, UiText.Get("PluginFileDownloadCanceled"));
        }
    }

    internal static Result<PluginManagedFilesView> ToView(Result<DevicePluginFilesStatus> status)
    {
        if (status.IsFailure)
        {
            return Result<PluginManagedFilesView>.Failure(status.ErrorCode!, status.ErrorMessage!);
        }

        DevicePluginFilesStatus value = status.Value;
        PluginManagedFileView[] files = value.Files.Select(file => new PluginManagedFileView(
            file.DeclaredName,
            file.Ready ? "present" : file.Mismatch ? "invalid" : "missing",
            file.ExpectedBytes,
            file.Sha256,
            file.Version)).ToArray();
        string state = files.Length == 0 || value.AllReady ? "satisfied" : "missing";
        return Result<PluginManagedFilesView>.Success(
            new PluginManagedFilesView(value.PluginId, state, files));
    }

    internal sealed class DesktopPluginManagedFileInteraction : IPluginManagedFileInteraction,
        IDeviceManagedFileInteraction
    {
        internal const string DeclinedCode = "plugin_managed_file_download_declined";
        internal const string CancelledCode = "plugin_managed_file_download_cancelled";

        private static readonly ManagedFileDialogText Text = new(
            UiText.Get("DownloadPluginFiles"),
            UiText.Get("DownloadAndRepairPluginFiles"),
            UiText.Get("DownloadMissingFilesToUsePlugin"),
            UiText.Get("PluginRepairPrompt"),
            UiText.Get("PluginDownloadLibraryChanged"),
            UiText.Get("PluginFileDownloadCanceled"),
            UiText.Get("CanceledPluginFileDownload"),
            DeclinedCode,
            CancelledCode);

        private readonly MainWindowViewModel _main;
        private readonly HostServices _services;
        private readonly int _libraryGeneration;

        internal DesktopPluginManagedFileInteraction(MainWindowViewModel main,
            HostServices services, int libraryGeneration)
        {
            _main = main;
            _services = services;
            _libraryGeneration = libraryGeneration;
        }

        internal bool Matches(MainWindowViewModel main, HostServices services)
        {
            return ReferenceEquals(main, _main) && ReferenceEquals(services, _services) &&
                   _libraryGeneration == main.LibraryGeneration;
        }

        public Task<Result> ConfirmAndDownloadAsync(PluginManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download,
            CancellationToken cancellationToken = default)
        {
            return ((IDeviceManagedFileInteraction)this).ConfirmAndDownloadAsync(
                HostServices.ToDeviceManagedFilesPlan(plan), download, cancellationToken);
        }

        Task<Result> IDeviceManagedFileInteraction.ConfirmAndDownloadAsync(DeviceManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download,
            CancellationToken cancellationToken)
        {
            return ManagedFileDialogs.ConfirmDevicePlanAsync(_main, _services, _libraryGeneration,
                plan, download, Text, cancellationToken);
        }
    }
}
