using Patchouli.Core.Agents;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public enum DeviceAgentInstallStage
{
    Downloading,
    Extracting,
    Activating,
    Completed
}

public sealed record DeviceAgentInstallProgress(
    DeviceAgentInstallStage Stage,
    double Fraction,
    long BytesReceived,
    long? TotalBytes);

public sealed record DeviceAgentInstallResult(string Version, string InstallDirectory, string ExecutablePath);

public interface IDeviceAgentInstaller
{
    /// <summary>Installs a confirmed platform archive and propagates cancellation.</summary>
    Task<Result<DeviceAgentInstallResult>> InstallAsync(
        AgentInstallOffer offer, IProgress<DeviceAgentInstallProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed record DeviceAgentMcpConfiguration(AgentMcpConfigDocument Document, string WorkspaceDirectory);

/// <summary>CLI detection and launch preparation for the current library's Agent workspace.</summary>
public interface IDeviceAgentRuntime
{
    AgentIntegrationAppSettings Settings { get; }

    void UpdateSettings(AgentIntegrationAppSettings settings);

    /// <summary>Checks a catalog entry, including the availability status of ACP-only entries.</summary>
    Task<AgentDetectionResult> DetectAsync(
        AgentCatalogEntry entry, AgentIntegrationAppSettings settings, bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentDetectionResult>> DetectAllAsync(
        AgentIntegrationAppSettings settings, bool forceRefresh = false, CancellationToken cancellationToken = default);

    /// <summary>Prepares a validated native TUI session for the caller to start.</summary>
    Task<Result<AgentLaunchSpec>> PrepareLaunchAsync(
        string agentId, AgentIntegrationAppSettings settings, AgentLaunchContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Prepares connection content and the workspace where the caller can write it after confirmation.</summary>
    DeviceAgentMcpConfiguration PrepareMcpConfiguration(AgentCatalogEntry entry, AgentMcpConnection connection);
}
