using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

/// <summary>
/// Neutral per-agent user-level skill status: only the fields the settings rows consume.
/// The directory describes THIS device's native user-level location, never a Library peer's
/// filesystem.
/// </summary>
public sealed record DeviceAgentSkillStatus(string Directory, bool IsInstalled, string DiscoveryNote);

/// <summary>
/// Device-local Patchouli Agent Skill operations on this device's user-level directories.
/// Implementations need no Library, session or peer and never acquire one; the existing
/// filesystem-safe worker stays authoritative and this contract adds no validation of its
/// own. <see cref="GetStatus"/> is a synchronous presence-only read that never creates
/// directories; install and clear run only after the caller's own confirmation.
/// Library-local workspace preparation stays on the Host worker, not here. Cancellation
/// propagates unchanged and is never converted into a failure result.
/// </summary>
public interface IDeviceAgentSkills
{
    /// <summary>Reads the native user-level directory status; presence-only and never creates anything.</summary>
    Result<DeviceAgentSkillStatus> GetStatus(string agentId);

    /// <summary>Installs or replaces the registered user-level copy after the caller's confirmation.</summary>
    Task<Result> InstallAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>Deletes the registered user-level copy after the caller's confirmation.</summary>
    Task<Result> ClearAsync(string agentId, CancellationToken cancellationToken = default);

    /// <summary>Updates explicit user installs after an application version change; missing installs stay missing.</summary>
    Task<Result> UpdateUserInstallationsAsync(CancellationToken cancellationToken = default);
}
