using System.Text;
using Avalonia.Threading;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.ManagedFiles;
using Patchouli.UI.Device;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels;

internal sealed record ManagedFileDialogText(
    string Title,
    string RepairTitle,
    string IntroMissing,
    string IntroRepairing,
    string StaleContextMessage,
    string CancelledMessage,
    string DeclinedMessage,
    string DeclinedCode,
    string CancelledCode);

internal static class ManagedFileDialogs
{
    public static async Task<Result> ConfirmAndDownloadAsync(
        MainWindowViewModel main, HostServices services, int libraryGeneration,
        ManagedFilesPlan plan,
        Func<IProgress<double>?, CancellationToken, Task<Result>> download,
        ManagedFileDialogText text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(services);
        return await ConfirmDevicePlanAsync(main, services, libraryGeneration,
            HostServices.ToDeviceManagedFilesPlan(plan), download, text, cancellationToken).ConfigureAwait(false);
    }

    internal static Task<Result> ConfirmDevicePlanAsync(
        MainWindowViewModel main, HostServices services, int libraryGeneration,
        DeviceManagedFilesPlan plan,
        Func<IProgress<double>?, CancellationToken, Task<Result>> download,
        ManagedFileDialogText text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(services);
        IDeviceManagedFileDownloads downloads = services.CreateDeviceManagedFileDownloads(
            new DownloadOperationRunner(main.Dialogs).RunAsync);
        return ConfirmDevicePlanAsync(main.Dialogs, () => main.IsCurrentLibraryContext(services, libraryGeneration),
            downloads, plan, download, text, cancellationToken);
    }

    private static async Task<Result> ConfirmDevicePlanAsync(
        IDialogService dialogs, Func<bool> isCurrent, IDeviceManagedFileDownloads downloads,
        DeviceManagedFilesPlan plan,
        Func<IProgress<double>?, CancellationToken, Task<Result>> download,
        ManagedFileDialogText text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(text);
        if (plan.IsEmpty)
        {
            return Result.Success();
        }

        try
        {
            bool current = await OnUiAsync(() => Task.FromResult(isCurrent()));
            if (!current)
            {
                return Result.Failure(AppErrorCodes.InvalidState, text.StaleContextMessage);
            }

            ConfirmDialogResult? choice = await OnUiAsync(() =>
                ShowConfirmationAsync(dialogs, isCurrent, plan, text, cancellationToken));
            if (cancellationToken.IsCancellationRequested)
            {
                return Result.Failure(text.CancelledCode, text.CancelledMessage);
            }

            if (choice != ConfirmDialogResult.Confirm)
            {
                return Result.Failure(text.DeclinedCode, text.DeclinedMessage);
            }

            current = await OnUiAsync(() => Task.FromResult(isCurrent()));
            if (!current)
            {
                return Result.Failure(AppErrorCodes.InvalidState, text.StaleContextMessage);
            }

            bool repairing = plan.Files.Any(file => file.OverwritesExisting);
            DeviceManagedFileDownloadResult result = await downloads
                .RunAsync(repairing ? text.RepairTitle : text.Title, plan, download, cancellationToken)
                .ConfigureAwait(false);
            return result.IsCancelled
                ? Result.Failure(text.CancelledCode, text.CancelledMessage)
                : result.Result;
        }
        catch (OperationCanceledException)
        {
            return Result.Failure(text.CancelledCode, text.CancelledMessage);
        }
    }

    private static async Task<ConfirmDialogResult?> ShowConfirmationAsync(
        IDialogService dialogs, Func<bool> isCurrent, DeviceManagedFilesPlan plan,
        ManagedFileDialogText text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isCurrent())
        {
            return ConfirmDialogResult.Cancel;
        }

        bool repairing = plan.Files.Any(file => file.OverwritesExisting);
        ConfirmDialogViewModel dialog = new(repairing ? text.RepairTitle : text.Title,
            DescribePlan(plan, text), repairing ? UiText.Get("DownloadAndRepair") : UiText.Get("Download"),
            confirmDanger: repairing);
        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            Dispatcher.UIThread.Post(() =>
                dialog.RequestClose?.Invoke(ConfirmDialogResult.Cancel)));
        return await dialogs.ShowDialogAsync<ConfirmDialogResult>(dialog);
    }

    internal static string DescribePlan(DeviceManagedFilesPlan plan, ManagedFileDialogText text)
    {
        bool repairing = plan.Files.Any(file => file.OverwritesExisting);
        StringBuilder message = new();
        message.Append(string.Format(repairing ? text.IntroRepairing : text.IntroMissing,
            plan.DisplayName));
        message.Append('\n');
        foreach (DeviceManagedFile file in plan.Files)
        {
            string host = file.DownloadHost ?? UiText.Get("UnknownSource");
            string size = file.ExpectedBytes is { } bytes
                ? UiText.Format("AboutFormat", FormatBytes(bytes))
                : UiText.Get("UnknownSizeLabel");
            message.Append(UiText.Format("ManagedFileEntry", file.RelativePath, host, size, file.DestinationPath));
            if (file.OverwritesExisting)
            {
                message.Append(UiText.Get("ExistingContentDiffersAndWillBeReplaced"));
            }
        }

        message.Append(UiText.Format("Files", plan.Files.Count));
        if (plan.TotalExpectedBytes > 0)
        {
            message.Append(UiText.Format("AboutTotal", FormatBytes(plan.TotalExpectedBytes)));
        }

        message.Append(UiText.Get("MessageEnd"));
        return message.ToString();
    }

    private static string FormatBytes(long bytes)
    {
        const long KiB = 1024, MiB = KiB * 1024, GiB = MiB * 1024;
        return bytes switch
        {
            >= GiB => $"{bytes / (double)GiB:0.0} GB",
            >= MiB => $"{bytes / (double)MiB:0.0} MB",
            >= KiB => $"{bytes / (double)KiB:0.0} KB",
            _ => $"{bytes} B"
        };
    }

    private static Task<T> OnUiAsync<T>(Func<Task<T>> action)
    {
        return Dispatcher.UIThread.CheckAccess()
            ? action()
            : Dispatcher.UIThread.InvokeAsync(action);
    }
}
