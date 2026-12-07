using Patchouli.Core.Results;
using Patchouli.Host.Agents;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    /// <summary>
    /// Composes one device Agent Skill view over the existing worker. User-level skill work is
    /// this device's filesystem only: it needs no Library, session, peer or HostServices
    /// instance and never acquires one. Each call composes its own view exactly like the
    /// caller-owned worker instance it replaces, so no eager static state runs at type
    /// initialization; the worker's default locations are resolved only when a caller asks
    /// for a view. Library-local workspace preparation stays on the per-library
    /// <see cref="AgentSkills"/> worker used by agent launching.
    /// </summary>
    public static IDeviceAgentSkills CreateDeviceAgentSkills()
    {
        return new AgentSkillWorker(new AgentSkillService());
    }

    /// <summary>Composition seam over an existing worker instance (isolated locations in tests).</summary>
    internal static IDeviceAgentSkills CreateDeviceAgentSkills(AgentSkillService skills)
    {
        return new AgentSkillWorker(skills);
    }

    private sealed class AgentSkillWorker(AgentSkillService skills) : IDeviceAgentSkills
    {
        public Result<DeviceAgentSkillStatus> GetStatus(string agentId)
        {
            Result<AgentSkillStatus> status = skills.GetStatus(agentId);
            return status.IsSuccess
                ? Result<DeviceAgentSkillStatus>.Success(new DeviceAgentSkillStatus(
                    status.Value.Directory, status.Value.IsInstalled, status.Value.DiscoveryNote))
                : Result<DeviceAgentSkillStatus>.Failure(status.ErrorCode!, status.ErrorMessage!);
        }

        public Task<Result> InstallAsync(string agentId, CancellationToken cancellationToken = default)
        {
            return skills.InstallAsync(agentId, cancellationToken);
        }

        public Task<Result> ClearAsync(string agentId, CancellationToken cancellationToken = default)
        {
            return skills.ClearAsync(agentId, cancellationToken);
        }

        public Task<Result> UpdateUserInstallationsAsync(CancellationToken cancellationToken = default)
        {
            return skills.UpdateUserInstallationsAsync(cancellationToken);
        }
    }
}
