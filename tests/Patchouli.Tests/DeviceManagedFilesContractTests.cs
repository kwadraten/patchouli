using FluentAssertions;
using Patchouli.Core.Downloads;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Composition;
using Patchouli.Host.Downloads;
using Patchouli.Host.Extensions;
using Patchouli.Host.ManagedFiles;
using Patchouli.Host.Plugins;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class DeviceManagedFilesContractTests
{
    private const string Source = "https://user:password@example.invalid/models/model.onnx?token=secret#fragment";
    private const string FileName = "models/model.onnx";
    private const string Destination = "destination/models/model.onnx";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public void Inventory_extension_and_plugin_plans_expose_the_same_confirmation_data()
    {
        ManagedFilesPlan inventory = new("inventory:models", "Models",
        [
            new ManagedFileDownload(FileName, Source, Destination, 1024) { OverwritesExisting = true },
            new ManagedFileDownload("unknown.onnx", null, "destination/unknown.onnx")
        ]);

        DeviceManagedFilesPlan inventoryPlan = HostServices.ToDeviceManagedFilesPlan(inventory);
        DeviceManagedFilesPlan extensionPlan = HostServices.ToDeviceManagedFilesPlan(ExtensionPlan());
        DeviceManagedFilesPlan pluginPlan = HostServices.ToDeviceManagedFilesPlan(PluginPlan());
        DeviceManagedFile expected = new(FileName, "example.invalid", Destination, 1024, true);

        inventoryPlan.Files.Should().Equal(expected,
            new DeviceManagedFile("unknown.onnx", null, "destination/unknown.onnx", null, false));
        extensionPlan.Files.Should().ContainSingle().Which.Should().Be(expected);
        pluginPlan.Files.Should().ContainSingle().Which.Should().Be(expected);
        foreach (DeviceManagedFilesPlan plan in new[] { inventoryPlan, extensionPlan, pluginPlan })
        {
            plan.DisplayName.Should().Be("Models");
            plan.TotalExpectedBytes.Should().Be(1024);
            plan.IsEmpty.Should().BeFalse();
        }

        HostServices.ToDeviceManagedFilesPlan(inventory with { Files = [] }).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task Typed_host_interactions_forward_the_plan_callback_token_and_decision()
    {
        using ExtensionManagedFileService extension = new(AppContext.BaseDirectory);
        using PluginManagedFileService plugin = new(AppContext.BaseDirectory);
        RecordingInteraction interaction = new();
        HostServices.AttachDeviceExtensionManagedFiles(extension, interaction, static _ => false);
        HostServices.AttachDevicePluginManagedFiles(plugin, interaction, static _ => false);
        CancellationToken token = new(true);
        Func<IProgress<double>?, CancellationToken, Task<Result>> transfer = static (_, _) =>
            throw new InvalidOperationException("A declined interaction must never invoke the transfer.");

        Result extensionResult = await extension.Interaction!.ConfirmAndDownloadAsync(ExtensionPlan(), transfer, token);
        Result pluginResult = await plugin.Interaction!.ConfirmAndDownloadAsync(PluginPlan(), transfer, token);

        extensionResult.Should().BeSameAs(interaction.Decision);
        pluginResult.Should().BeSameAs(interaction.Decision);
        interaction.Calls.Should().HaveCount(2).And.OnlyContain(call =>
            call.Download == transfer && call.Token == token && call.Plan.Files.Count == 1 &&
            call.Plan.Files[0].DownloadHost == "example.invalid" && call.Plan.Files[0].OverwritesExisting);
    }

    [Fact]
    public void Attachment_keeps_current_and_custom_handlers_and_can_replace_a_stale_handler()
    {
        using PluginManagedFileService plugin = new(AppContext.BaseDirectory);
        RecordingInteraction initial = new();
        RecordingInteraction replacement = new();
        HostServices.AttachDevicePluginManagedFiles(plugin, initial, static _ => false);
        IPluginManagedFileInteraction? attached = plugin.Interaction;
        attached.Should().NotBeNull();

        HostServices.AttachDevicePluginManagedFiles(plugin, replacement,
            existing => ReferenceEquals(existing, initial));
        plugin.Interaction.Should().BeSameAs(attached);

        HostServices.AttachDevicePluginManagedFiles(plugin, replacement, static _ => false);
        plugin.Interaction.Should().NotBeSameAs(attached);
        IPluginManagedFileInteraction? updated = plugin.Interaction;
        HostServices.AttachDevicePluginManagedFiles(plugin, initial,
            existing => ReferenceEquals(existing, replacement));
        plugin.Interaction.Should().BeSameAs(updated);

        CustomPluginInteraction custom = new();
        plugin.Interaction = custom;
        HostServices.AttachDevicePluginManagedFiles(plugin, initial, static _ => false);
        plugin.Interaction.Should().BeSameAs(custom);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_queue_seeds_per_file_progress_and_classifies_cancellation(bool cancel)
    {
        await using DownloadTaskService queue = new();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Result failure = Result.Failure("invalid_digest", "The downloaded file failed verification.");
        DeviceManagedFilesPlan plan = HostServices.ToDeviceManagedFilesPlan(PluginPlan());
        IDeviceManagedFileDownloads downloads = HostServices.CreateDeviceManagedFileDownloads(queue,
            (title, tasks, handle) =>
            {
                try
                {
                    title.Should().Be("Repair");
                    DownloadTaskStatus status = tasks.List().Should().ContainSingle().Which;
                    status.DisplayName.Should().Be(plan.DisplayName);
                    status.TaskId.Should().Be(handle.TaskId);
                    status.Files.Should().ContainSingle().Which.Should().Be(
                        new DownloadFileProgress(FileName, DownloadTaskService.QueuedState, 0, 1024));
                    if (cancel)
                    {
                        tasks.Cancel(handle.TaskId).IsSuccess.Should().BeTrue();
                    }
                }
                finally
                {
                    release.TrySetResult();
                }

                return handle.Completion.WaitAsync(Deadline);
            });

        DeviceManagedFileDownloadResult outcome = await downloads.RunAsync("Repair", plan, async (progress, token) =>
        {
            await release.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            progress.Should().BeAssignableTo<IDownloadProgress>();
            return failure;
        });

        outcome.IsCancelled.Should().Be(cancel);
        if (cancel)
        {
            outcome.Result.ErrorCode.Should().Be(DownloadTaskService.CancelledErrorCode);
        }
        else
        {
            outcome.Result.Should().BeSameAs(failure);
        }
    }

    private static ExtensionManagedFilesPlan ExtensionPlan()
    {
        return new ExtensionManagedFilesPlan("ocr.test", "Models",
            new ExtensionConfigSnapshot(new Dictionary<string, string>(), 0),
            [new ExtensionManagedFileDownload(FileName, Source, Destination, 1024) { OverwritesExisting = true }]);
    }

    private static PluginManagedFilesPlan PluginPlan()
    {
        return new PluginManagedFilesPlan("test", "Models",
            [new PluginManagedFileDownload(FileName, Source, Destination, 1024) { OverwritesExisting = true }]);
    }

    private sealed class RecordingInteraction : IDeviceManagedFileInteraction
    {
        public List<(DeviceManagedFilesPlan Plan, Func<IProgress<double>?, CancellationToken, Task<Result>> Download,
            CancellationToken Token)> Calls { get; } = [];

        public Result Decision { get; } = Result.Failure("declined", "The user declined the transfer.");

        public Task<Result> ConfirmAndDownloadAsync(DeviceManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download, CancellationToken cancellationToken)
        {
            Calls.Add((plan, download, cancellationToken));
            return Task.FromResult(Decision);
        }
    }

    private sealed class CustomPluginInteraction : IPluginManagedFileInteraction
    {
        public Task<Result> ConfirmAndDownloadAsync(PluginManagedFilesPlan plan,
            Func<IProgress<double>?, CancellationToken, Task<Result>> download, CancellationToken cancellationToken)
        {
            return Task.FromResult(Result.Failure("unavailable", "Custom interaction is unavailable."));
        }
    }
}
