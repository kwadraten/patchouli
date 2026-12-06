using System.IO.Compression;
using System.Net;
using FluentAssertions;
using Patchouli.Core.Agents;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Agents;
using Patchouli.UI;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

public sealed class DeviceAgentRuntimeContractTests
{
    [Fact]
    public void Device_contracts_only_reference_core_within_patchouli()
    {
        typeof(IDeviceAgentRuntime).Assembly.Should().BeSameAs(typeof(IDeviceAgentInstaller).Assembly);
        typeof(IDeviceAgentRuntime).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(assembly => assembly.Name).Should().Equal("Patchouli.Core");
    }

    [Fact]
    public async Task Runtime_uses_host_detection_settings_and_library_workspace()
    {
        using TemporaryAppSettingsFile profile = new();
        string database = profile.CreateDatabasePath("agent-runtime-contract");
        string root = Path.GetDirectoryName(database)!;
        string executable = Path.Combine(root, OperatingSystem.IsWindows() ? "opencode.exe" : "opencode");
        await File.WriteAllTextAsync(executable, "");
        ScriptedProcessRunner runner = new() { Handler = _ => ScriptedProcessRunner.Output("2.1.2") };
        HostServices host = await HostServices.CreateAsync(database, settingsPath: profile.Path,
            appPaths: new TestAppPaths(root), infrastructure: new HostInfrastructureOptions { ProcessRunner = runner });
        try
        {
            IDeviceAgentRuntime runtime = host.CreateDeviceAgentRuntime();
            AgentCatalogEntry entry = AgentTestCatalog.OpenCode;
            AgentIntegrationAppSettings settings = runtime.Settings.WithCustomPath(entry.Id, executable);
            runtime.UpdateSettings(settings);

            AgentDetectionResult detection = await runtime.DetectAsync(entry, runtime.Settings, true);
            detection.IsFound.Should().BeTrue(detection.ErrorMessage);
            detection.ExecutablePath.Should().Be(executable);
            detection.Version.Should().Be("2.1.2");
            host.AgentDetection.TryGetCached(entry.Id, executable, out AgentDetectionResult? cached).Should().BeTrue();
            cached.Should().BeSameAs(detection);

            AgentCatalogEntry acpOnly = AgentTestCatalog.Create(kind: AgentLaunchKind.AcpOnly);
            (await runtime.DetectAsync(acpOnly, settings)).Status.Should().Be(AgentDetectionStatus.Unsupported);

            CancellationToken cancelled = new(true);
            Func<Task> detectAll = () => runtime.DetectAllAsync(settings, cancellationToken: cancelled);
            await detectAll.Should().ThrowAsync<OperationCanceledException>();

            runtime.UpdateSettings(settings with { Enabled = false });
            Result<AgentLaunchSpec> launch =
                await runtime.PrepareLaunchAsync(entry.Id, runtime.Settings, new AgentLaunchContext());
            launch.ErrorCode.Should().Be(AgentIntegrationErrorCodes.Disabled);
            string workspace = AgentWorkspaceLayout.GetDirectory(root);
            Directory.Exists(workspace).Should().BeFalse();

            const string token = "device-runtime-test-token";
            DeviceAgentMcpConfiguration configuration = runtime.PrepareMcpConfiguration(entry,
                new AgentMcpConnection(new Uri("http://127.0.0.1:4536/mcp"), token));
            configuration.WorkspaceDirectory.Should().Be(workspace);
            configuration.Document.Content.Should().Contain("{env:PATCHOULI_MCP_TOKEN}").And.NotContain(token);
            Directory.GetFileSystemEntries(workspace).Should().BeEmpty();
        }
        finally
        {
            await host.ShutdownAsync();
            SqliteTestCleanup.ReleasePoolsInDirectory(root);
        }
    }

    [Fact]
    public async Task Installer_projects_the_result_and_reports_each_stage()
    {
        using AgentTestDirectory directory = new();
        string executableName = OperatingSystem.IsWindows() ? "opencode.exe" : "opencode";
        byte[] archive = CreateArchive(executableName);
        using HttpClient client = new(new ArchiveHandler(archive));
        IDeviceAgentInstaller installer =
            HostServices.AdaptDeviceAgentInstaller(new AgentInstaller(client, directory.Path));
        RecordingProgress progress = new();

        Result<DeviceAgentInstallResult> installed = await installer.InstallAsync(Offer(executableName), progress);

        installed.IsSuccess.Should().BeTrue(installed.ErrorMessage);
        installed.Value.Should().Be(new DeviceAgentInstallResult("2.1.2",
            directory.Combine("opencode"), directory.Combine("opencode", executableName)));
        File.Exists(installed.Value.ExecutablePath).Should().BeTrue();
        progress.Values.Select(value => value.Stage).Should().ContainInOrder(
            DeviceAgentInstallStage.Downloading, DeviceAgentInstallStage.Extracting,
            DeviceAgentInstallStage.Activating, DeviceAgentInstallStage.Completed);
        progress.Values.Should().Contain(value =>
            value.Stage == DeviceAgentInstallStage.Downloading &&
            value.BytesReceived == archive.Length && value.TotalBytes == archive.Length);
        progress.Values[^1].Fraction.Should().Be(1);
    }

    [Fact]
    public async Task Installer_preserves_worker_failures_and_cancellation()
    {
        using AgentTestDirectory directory = new();
        using HttpClient client = new(new ArchiveHandler([]));
        IDeviceAgentInstaller installer =
            HostServices.AdaptDeviceAgentInstaller(new AgentInstaller(client, directory.Path));
        AgentInstallOffer offer = Offer("opencode");
        Result<DeviceAgentInstallResult> invalid = await installer.InstallAsync(offer with { DownloadUrl = null });
        invalid.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        invalid.ErrorMessage.Should().NotBeNullOrWhiteSpace();

        CancellationToken token = new(true);
        Func<Task> install = () => installer.InstallAsync(offer, cancellationToken: token);
        await install.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFileSystemEntries(directory.Path).Should().BeEmpty();
    }

    private static AgentInstallOffer Offer(string executable)
    {
        return new AgentInstallOffer("opencode", "OpenCode", "2.1.2", null,
            "https://registry.example.test/opencode.zip", null, executable, [], [], null, null, null);
    }

    private static byte[] CreateArchive(string executable)
    {
        using MemoryStream bytes = new();
        using (ZipArchive archive = new(bytes, ZipArchiveMode.Create, true))
        {
            using Stream entry = archive.CreateEntry(executable).Open();
            entry.WriteByte(0);
        }

        return bytes.ToArray();
    }

    private sealed class ArchiveHandler(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(archive) });
        }
    }

    private sealed class RecordingProgress : IProgress<DeviceAgentInstallProgress>
    {
        public List<DeviceAgentInstallProgress> Values { get; } = [];

        public void Report(DeviceAgentInstallProgress value)
        {
            Values.Add(value);
        }
    }
}
