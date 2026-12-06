using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Patchouli.Core.Downloads;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Update;
using Patchouli.Host.Composition;
using Patchouli.Host.Downloads;
using Patchouli.Tests.Architecture;
using Patchouli.UI.Device;
using Patchouli.UI.Services;

namespace Patchouli.Tests;

public sealed class DeviceDownloadAndNavigationContractTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public void Migrated_services_only_keep_the_download_runner_compatibility_edges()
    {
        IReadOnlySet<TypeDependency> dependencies = AssemblyDependencyScanner.Scan(
            typeof(UpdateFlowService).Assembly.Location, UiBusinessBoundaryTests.RestrictedAssemblies);

        dependencies.Should().NotContain(edge => edge.Owner == typeof(UpdateFlowService).FullName ||
                                                 edge.Owner == typeof(PatchouliUriNavigationParser).FullName);
        dependencies.Where(edge => edge.Owner == typeof(DownloadOperationRunner).FullName)
            .Should().OnlyContain(edge => edge.TargetAssembly == "Patchouli.Host" &&
                                          (edge.TargetType == typeof(DownloadTaskService).FullName ||
                                           edge.TargetType == typeof(DownloadTaskHandle).FullName));
    }

    [Fact]
    public void Navigation_preserves_canonical_page_addresses_and_toolbar_input_policy()
    {
        IDeviceNavigationUris uris = HostServices.DeviceNavigationUris;
        DocumentInstanceId document = DocumentInstanceId.New();
        DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
        DocumentBoxId box = DocumentBoxId.New();
        string uri = uris.BuildTextPageUri(document, 1, revision, box);

        uri.Should().Be($"patchouli://texts/{document}/page-2.xml?rev={revision}&box={box}");
        uris.Parse(uri).Value.Should().Be(new DeviceNavigationTarget(DeviceNavigationKind.TextPage, uri,
            document.ToString(), 1, revision, box));
        PatchouliUriNavigationParser.ParseInput($"见 [第二页]({uri})").Target.Should().Be(
            new PatchouliNavigationTarget(PatchouliNavigationKind.TextPage, uri, document.ToString(), 1,
                revision, box));
        PatchouliUriNavigationParser.ParseInput($"translations/{document}/page-2.xml").Target!
            .PageIndex.Should().Be(1);
        PatchouliUriNavigationParser.ParseInput("library.yml").HasProtocolPrefix.Should().BeFalse();
        PatchouliUriNavigationParser.ParseInput("patchouli://library.yml").ErrorMessage.Should()
            .Be("Unsupported navigation resource.");
        uris.Parse($"patchouli://texts/{document}/page-0.xml").IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Observation_tracks_the_admitted_task_and_disposes_only_the_subscription()
    {
        await using DownloadTaskService queue = new();
        TaskCompletionSource<IDownloadProgress> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DownloadTaskHandle handle = queue.Start("model", async (reporter, token) =>
        {
            ready.SetResult((IDownloadProgress)reporter!);
            await release.Task.WaitAsync(token);
            return Result.Success();
        });
        IDeviceDownloadObservation observation = HostServices.ObserveDeviceDownload(queue, handle.TaskId);
        ChangeCounter changes = new();
        try
        {
            IDownloadProgress reporter = await ready.Task.WaitAsync(Deadline);
            using (observation.Subscribe(changes.Record))
            {
                reporter.ReportFile(new DownloadFileProgress("model.bin", "running", 25, 100));
                changes.Count.Should().Be(1);
                observation.GetStatus()!.Progress.Should().Be(0.25);
                observation.GetStatus()!.Files.Should().ContainSingle().Which.DownloadedBytes.Should().Be(25);
            }

            reporter.ReportFile(new DownloadFileProgress("model.bin", "running", 50, 100));
            changes.Count.Should().Be(1);
            observation.GetStatus()!.Progress.Should().Be(0.5);
            handle.Completion.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
            await handle.Completion.WaitAsync(Deadline);
        }

        observation.GetStatus()!.State.Should().Be("succeeded");
        HostServices.ObserveDeviceDownload(queue, Guid.NewGuid()).GetStatus().Should().BeNull();
        queue.List().Should().ContainSingle().Which.TaskId.Should().Be(observation.TaskId);
    }

    [Fact]
    public async Task Standalone_update_reports_verified_completion_and_can_delete_a_dismissed_installer()
    {
        const string name = "Patchouli-setup.exe";
        byte[] payload = "offline update fixture"u8.ToArray();
        using TemporaryAppSettingsFile profile = new();
        (IDeviceUpdateChecks checks, _) = HostServices.CreateDeviceUpdateChecks(profile.Path,
            new HostInfrastructureOptions { HttpHandlerFactory = _ => new UpdateHandler(name, payload) });
        IDeviceUpdateDownloads updates = HostServices.CreateDeviceUpdateDownloads(null);
        ReleaseAssetInfo asset = new(name, $"https://example.test/{name}", payload.Length,
            ChecksumSidecarStatus.Present);
        TaskCompletionSource<DeviceDownloadStatus?> finalStatus =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        DeviceUpdateDownloadOutcome outcome = await updates.DownloadAsync("update", checks, asset,
            async (_, observation, completion) =>
            {
                await completion;
                finalStatus.SetResult(observation.GetStatus());
            }).WaitAsync(Deadline);

        outcome.Download.IsSuccess.Should().BeTrue(outcome.Download.ErrorMessage);
        DeviceVerifiedUpdate verified = outcome.Download.Value;
        try
        {
            outcome.IsCancelled.Should().BeFalse();
            verified.Sha256Verified.Should().BeTrue();
            (await File.ReadAllBytesAsync(verified.FilePath)).Should().Equal(payload);
            DeviceDownloadStatus status = (await finalStatus.Task.WaitAsync(Deadline))!;
            status.State.Should().Be("succeeded");
            status.Files.Should().ContainSingle().Which.DownloadedBytes.Should().Be(payload.Length);
        }
        finally
        {
            updates.DeleteDownload(verified.FilePath);
        }

        File.Exists(verified.FilePath).Should().BeFalse();
        (await updates.LaunchInstallerAsync(verified.FilePath)).ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
    }

    private sealed class ChangeCounter
    {
        public int Count { get; private set; }

        public void Record()
        {
            Count++;
        }
    }

    private sealed class UpdateHandler(string name, byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
                ? new StringContent($"{Convert.ToHexString(SHA256.HashData(payload))}  {name}")
                : new ByteArrayContent(payload);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
