using Patchouli.Core.Agents;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Agents;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    /// <summary>Uses the current library's existing Agent workers and detection cache.</summary>
    public IDeviceAgentRuntime CreateDeviceAgentRuntime()
    {
        return new AgentRuntimeWorker(this);
    }

    public static string GetDefaultAgentInstallDirectory(string agentId)
    {
        return AgentInstaller.GetInstallDirectory(agentId);
    }

    public IDeviceAgentInstaller CreateDeviceAgentInstaller(string? installRoot)
    {
        return new AgentInstallerWorker(async (offer, progress, token) =>
        {
            using HttpClient client = CreateHttpClient(HostHttpPurpose.AgentDownload);
            AgentInstaller installer = new(client, installRoot);
            return await installer.InstallAsync(offer, progress, token).ConfigureAwait(false);
        });
    }

    /// <summary>Adapts an installer supplied by the caller and preserves its lifetime.</summary>
    public static IDeviceAgentInstaller AdaptDeviceAgentInstaller(AgentInstaller installer)
    {
        ArgumentNullException.ThrowIfNull(installer);
        return new AgentInstallerWorker(installer.InstallAsync);
    }

    private sealed class AgentRuntimeWorker(HostServices host) : IDeviceAgentRuntime
    {
        public AgentIntegrationAppSettings Settings => host.AgentSettings;

        public void UpdateSettings(AgentIntegrationAppSettings settings)
        {
            host.UpdateAgentSettings(settings);
        }

        public Task<AgentDetectionResult> DetectAsync(
            AgentCatalogEntry entry, AgentIntegrationAppSettings settings, bool forceRefresh,
            CancellationToken cancellationToken)
        {
            return host.AgentDetection.DetectAsync(entry, settings, forceRefresh, cancellationToken);
        }

        public Task<IReadOnlyList<AgentDetectionResult>> DetectAllAsync(
            AgentIntegrationAppSettings settings, bool forceRefresh, CancellationToken cancellationToken)
        {
            return host.AgentDetection.DetectAllAsync(settings, forceRefresh, cancellationToken);
        }

        public Task<Result<AgentLaunchSpec>> PrepareLaunchAsync(
            string agentId, AgentIntegrationAppSettings settings, AgentLaunchContext context,
            CancellationToken cancellationToken)
        {
            return host.AgentLauncher.PrepareLaunchAsync(agentId, settings, context, cancellationToken);
        }

        public DeviceAgentMcpConfiguration PrepareMcpConfiguration(
            AgentCatalogEntry entry, AgentMcpConnection connection)
        {
            AgentMcpConfigDocument document = host.AgentMcpConfig.Generate(entry, connection);
            string workspace = host.AgentWorkspace.EnsureWorkspaceDirectory();
            return new DeviceAgentMcpConfiguration(document, workspace);
        }
    }

    private sealed class AgentInstallerWorker(
        Func<AgentInstallOffer, IProgress<AgentInstallProgress>?, CancellationToken, Task<Result<AgentInstallResult>>>
            install)
        : IDeviceAgentInstaller
    {
        public async Task<Result<DeviceAgentInstallResult>> InstallAsync(
            AgentInstallOffer offer, IProgress<DeviceAgentInstallProgress>? progress,
            CancellationToken cancellationToken)
        {
            InstallProgressForwarder? forwarder = progress is null ? null : new InstallProgressForwarder(progress);
            Result<AgentInstallResult>
                result = await install(offer, forwarder, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? Result<DeviceAgentInstallResult>.Success(new DeviceAgentInstallResult(
                    result.Value.Version, result.Value.InstallDirectory, result.Value.ExecutablePath))
                : Result<DeviceAgentInstallResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }
    }

    private sealed class InstallProgressForwarder(IProgress<DeviceAgentInstallProgress> progress)
        : IProgress<AgentInstallProgress>
    {
        public void Report(AgentInstallProgress value)
        {
            DeviceAgentInstallStage stage = value.Stage switch
            {
                AgentInstallStage.Downloading => DeviceAgentInstallStage.Downloading,
                AgentInstallStage.Extracting => DeviceAgentInstallStage.Extracting,
                AgentInstallStage.Activating => DeviceAgentInstallStage.Activating,
                AgentInstallStage.Completed => DeviceAgentInstallStage.Completed,
                _ => throw new ArgumentOutOfRangeException(nameof(value), value.Stage, "Unknown agent install stage.")
            };
            progress.Report(
                new DeviceAgentInstallProgress(stage, value.Fraction, value.BytesReceived, value.TotalBytes));
        }
    }
}
