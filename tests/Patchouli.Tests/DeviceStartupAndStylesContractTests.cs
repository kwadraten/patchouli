using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Patchouli.Core.Csl;
using Patchouli.Core.Downloads;
using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Downloads;
using Patchouli.Host.Import;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class DeviceStartupAndStylesContractTests
{
    private const string StyleUrl = "https://csl-contract.invalid/styles/contract-style.csl";

    private const string StyleXml = """
                                    <style xmlns="http://purl.org/net/xbiblio/csl" version="1.0" class="in-text">
                                      <info>
                                        <id>https://csl-contract.invalid/styles/contract-style</id>
                                        <title>Contract Style</title>
                                      </info>
                                      <citation><layout><text variable="title"/></layout></citation>
                                      <bibliography><layout><text variable="title"/></layout></bibliography>
                                    </style>
                                    """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Csl_installation_reports_the_host_download_and_validates_before_storing(bool invalidXml)
    {
        using TemporaryAppSettingsFile profile = new();
        string body = invalidXml ? "<invalid />" : StyleXml;
        HostServices host = await HostServices.CreateAsync(profile.CreateDatabasePath("csl-contract"),
            settingsPath: profile.Path, infrastructure: new HostInfrastructureOptions
            {
                HttpHandlerFactory = purpose => new StyleHandler(purpose, body)
            });
        try
        {
            (await host.Library.CreateLibraryAsync("CSL contract")).IsSuccess.Should().BeTrue();
            DownloadPresentation presentation = new();
            IDeviceCslStyles styles = host.CreateDeviceCslStyles(presentation.ShowAsync);
            styles.Catalog.Sources.Should().NotBeEmpty();
            CslCatalogStyle style = new("contract-style", "Contract Style", StyleUrl, "contract");

            Result result = await styles.InstallCatalogStyleAsync(style);

            result.IsSuccess.Should().Be(!invalidXml, result.ErrorMessage);
            DownloadTaskStatus task = host.DownloadTasks.List().Should().ContainSingle().Which;
            task.CanRetry.Should().BeFalse();
            DeviceDownloadStatus? observed = presentation.Status;
            Assert.NotNull(observed);
            observed.TaskId.Should().Be(task.TaskId);
            observed.State.Should()
                .Be(invalidXml ? DownloadTaskService.FailedState : DownloadTaskService.SucceededState);
            DownloadFileProgress file = observed.Files.Should().ContainSingle().Which;
            file.RelativePath.Should().Be("contract-style.csl");
            file.State.Should().Be(observed.State);
            file.DownloadedBytes.Should().Be(Encoding.UTF8.GetByteCount(body));
            file.TotalBytes.Should().Be(file.DownloadedBytes);
            (await styles.Store.GetStyleAsync(style.StyleId)).IsSuccess.Should().Be(!invalidXml);
            if (invalidXml)
            {
                result.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
                file.ErrorMessage.Should().Be(result.ErrorMessage);
            }
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [Fact]
    public async Task First_run_bridge_inspects_the_database_and_projects_the_scan_after_registering_the_root()
    {
        using TemporaryAppSettingsFile profile = new();
        string databasePath = profile.CreateDatabasePath("startup-contract");
        PatchouliAppSettings settings = PatchouliAppSettings.Load(profile.Path);
        settings = settings with { Sync = settings.Sync with { DeviceId = "startup-contract-device" } };
        settings.Save(profile.Path).IsSuccess.Should().BeTrue();
        HostServices host = await HostServices.CreateAsync(databasePath, settings, profile.Path);
        try
        {
            IDeviceFirstRunWorkflow workflow = HostServices.AdaptDeviceFirstRunWorkflow(
                new LibraryImportOrchestrator(host))!;
            FirstRunWorkflowState created = await workflow.CreateLibraryAsync("Startup contract");
            created.IsSuccess.Should().BeTrue(created.LastError);
            created.CurrentStep.Should().Be(FirstRunStep.Scan);
            ExistingDatabaseSetup setup = await HostServices.InspectDeviceFirstRunDatabaseAsync(databasePath);
            setup.LibraryId.Should().Be(created.CreatedLibraryId);
            setup.CurrentStep.Should().Be(FirstRunStep.Scan);

            string rootPath = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(databasePath)!, "pdf"))
                .FullName;
            TestFixtures.CopyRealThreePagePdfTo(rootPath);
            SelectedFileSearchRoot root = new(rootPath, "test_picker", FileSearchRootAuthorizationKinds.None,
                null, null, DateTimeOffset.UtcNow);
            ConcurrentQueue<string> messages = new();

            DeviceFirstRunImportResult result = await workflow.ScanAndImportAsync(root, created.CreatedLibraryId,
                progress: (_, _, message, _) => messages.Enqueue(message));

            result.IsSuccess.Should().BeTrue(result.ErrorMessage);
            result.IsCancelled.Should().BeFalse();
            result.State.CurrentStep.Should().Be(FirstRunStep.MinerUConfig);
            result.ScanResult.Candidates.Should().ContainSingle();
            result.ImportedCount.Should().Be(1);
            result.FailedCount.Should().Be(0);
            messages.Should().NotBeEmpty();
            (await host.FileResolution.ListSearchRootsAsync()).Value.Should().ContainSingle();
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [Fact]
    public void First_run_scan_exposes_cancellation_to_the_modal_runner()
    {
        FirstRunWorkflowState state = FirstRunWorkflowState.Initial() with
        {
            CurrentStep = FirstRunStep.Scan,
            LastError = "扫描已取消。"
        };
        IOperationOutcome outcome = new DeviceFirstRunImportResult(state,
            new PdfScanResult([], 0, "root", ScanStatus: FileSearchRootScanStatuses.Cancelled), 0, 0);

        outcome.IsCancelled.Should().BeTrue();
        outcome.IsSuccess.Should().BeFalse();
        outcome.ErrorMessage.Should().Be(state.LastError);
    }

    private sealed class DownloadPresentation
    {
        public DeviceDownloadStatus? Status { get; private set; }

        public async Task ShowAsync(string title, IDeviceDownloadObservation source, Task<Result> completion)
        {
            await completion;
            DeviceDownloadStatus? status = source.GetStatus();
            Assert.NotNull(status);
            status.DisplayName.Should().Be(title);
            Status = status;
        }
    }

    private sealed class StyleHandler(HostHttpPurpose purpose, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(purpose == HostHttpPurpose.CslCatalog && request.RequestUri?.AbsoluteUri == StyleUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
