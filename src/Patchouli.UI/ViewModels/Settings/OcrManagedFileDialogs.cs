using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Extensions;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels.Settings;

public static class OcrManagedFileDialogs
{
    public static void EnsureAttached(MainWindowViewModel main, HostServices services)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(services);
        services.AttachDeviceExtensionManagedFiles(
            new DesktopManagedFileInteraction(main, services, main.LibraryGeneration),
            existing => existing.Matches(main, services));
    }

    internal sealed class DesktopManagedFileInteraction : IExtensionManagedFileInteraction,
        IDeviceManagedFileInteraction
    {
        internal const string DeclinedCode = "managed_file_download_declined";
        internal const string CancelledCode = "managed_file_download_cancelled";

        private static readonly ManagedFileDialogText Text = new(
            UiText.Get("DownloadExtensionFiles"),
            UiText.Get("DownloadAndRepairExtensionFiles"),
            UiText.Get("ExtensionDownloadPrompt"),
            UiText.Get("ExtensionRepairPrompt"),
            UiText.Get("ExtensionDownloadLibraryChanged"),
            UiText.Get("ExtensionFileDownloadCanceled"),
            UiText.Get("CanceledExtensionFileDownload"),
            DeclinedCode,
            CancelledCode);

        private readonly MainWindowViewModel _main;
        private readonly HostServices _services;
        private readonly int _libraryGeneration;

        internal DesktopManagedFileInteraction(MainWindowViewModel main, HostServices services,
            int libraryGeneration)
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

        public Task<Result> ConfirmAndDownloadAsync(ExtensionManagedFilesPlan plan,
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
