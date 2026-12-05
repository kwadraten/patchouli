using System.Reflection;
using FluentAssertions;
using Patchouli.Core.Results;
using Patchouli.Host.Agents;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;

namespace Patchouli.Tests;

/// <summary>
/// Row7 (issue #84) device agent-skills contract: the status read, confirmed install and
/// upgrade maintenance forward to the SAME existing AgentSkillService worker through the
/// HostServices composition. No HostServices instance, Library session, ServicesAsync or
/// database exists in these tests, and every path is an isolated temporary location; the
/// real user profile is never read or mutated.
/// </summary>
public sealed class AgentSkillsDeviceContractTests : IDisposable
{
    private readonly AgentTestDirectory _isolated = new();

    public void Dispose()
    {
        _isolated.Dispose();
    }

    [Fact]
    public void Device_composition_is_static_and_needs_no_HostServices_instance_or_Library()
    {
        typeof(HostServices).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Should().Contain(method => method.Name == nameof(HostServices.CreateDeviceAgentSkills),
                "user-level skill operations run without Library composition and must not acquire a session");
        // Building the view only resolves the device's own locations; none of its operations
        // is invoked here, so the real user profile stays untouched.
        IDeviceAgentSkills device = HostServices.CreateDeviceAgentSkills();
        device.Should().BeAssignableTo<IDeviceAgentSkills>();
        typeof(IDeviceAgentSkills).Assembly.GetName().Name.Should().Be("Patchouli.UI.Shared");
    }

    [Fact]
    public void The_contract_surface_stays_device_only_with_only_consumed_members()
    {
        typeof(IDeviceAgentSkills).GetMethods().Select(method => method.Name).Should().BeEquivalentTo(
            ["GetStatus", "InstallAsync", "ClearAsync", "UpdateUserInstallationsAsync"],
            "workspace preparation, clear-all and per-library launching stay on the Host worker");
        typeof(DeviceAgentSkillStatus).GetProperties().Select(property => property.Name).Should()
            .BeEquivalentTo(["Directory", "IsInstalled", "DiscoveryNote"]);
        typeof(IDeviceAgentSkills).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(assembly => assembly.Name).Should().Equal("Patchouli.Core");
    }

    [Fact]
    public void Status_read_is_a_pure_presence_read_that_never_creates_directories()
    {
        IDeviceAgentSkills device = Device();

        Result<DeviceAgentSkillStatus> status = device.GetStatus("opencode");

        status.IsSuccess.Should().BeTrue();
        status.Value.IsInstalled.Should().BeFalse();
        status.Value.Directory.Should().Be(Path.GetFullPath(Combine("home", ".config", "opencode", "skills",
            "patchouli")));
        status.Value.DiscoveryNote.Should().NotBeNullOrWhiteSpace();
        Directory.Exists(status.Value.Directory).Should().BeFalse("a status read never creates the target");
        Directory.GetFileSystemEntries(Combine("home")).Should().BeEmpty(
            "a status read never creates intermediate components");
        Directory.GetFileSystemEntries(Combine("state")).Should().BeEmpty(
            "reading status never writes the registration file");
    }

    [Fact]
    public async Task Maintenance_on_missing_installs_stays_a_successful_no_op()
    {
        IDeviceAgentSkills device = Device();

        Result maintained = await device.UpdateUserInstallationsAsync();

        maintained.IsSuccess.Should().BeTrue("missing installs stay missing");
        Directory.GetFileSystemEntries(Combine("home")).Should().BeEmpty();
        Directory.GetFileSystemEntries(Combine("state")).Should().BeEmpty(
            "maintenance without registrations writes nothing");
    }

    [Fact]
    public async Task Confirmed_install_creates_the_registered_user_copy_through_the_device_contract()
    {
        IDeviceAgentSkills device = Device();

        Result installed = await device.InstallAsync("opencode");

        installed.IsSuccess.Should().BeTrue();
        Result<DeviceAgentSkillStatus> status = device.GetStatus("opencode");
        status.Value.IsInstalled.Should().BeTrue();
        File.Exists(Path.Combine(status.Value.Directory, "SKILL.md")).Should().BeTrue(
            "the embedded Patchouli skill is materialized by the existing worker");
        File.Exists(Combine("state", "agent-skills.json")).Should().BeTrue(
            "install records the user-level copy in the worker registration file");

        Result maintained = await device.UpdateUserInstallationsAsync();

        maintained.IsSuccess.Should().BeTrue();
        File.Exists(Path.Combine(status.Value.Directory, "SKILL.md")).Should().BeTrue(
            "the registered copy survives same-version maintenance");
    }

    [Fact]
    public void Status_failures_keep_the_worker_error_code_and_message()
    {
        IDeviceAgentSkills device = Device();
        string target = Combine("home", ".config", "opencode", "skills", "patchouli");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "not a directory");

        Result<DeviceAgentSkillStatus> status = device.GetStatus("opencode");

        status.IsFailure.Should().BeTrue();
        status.ErrorCode.Should().Be("agent_skill_unavailable");
        status.ErrorMessage.Should().Contain("必须是目录",
            "the neutral projection forwards the worker failure unchanged");
    }

    [Fact]
    public async Task Pre_cancelled_operations_propagate_cancellation_instead_of_returning_a_result()
    {
        IDeviceAgentSkills device = Device();
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        CancellationToken token = cancelled.Token;

        Func<Task> install = () => device.InstallAsync("opencode", token);
        Func<Task> clear = () => device.ClearAsync("opencode", token);

        await install.Should().ThrowAsync<OperationCanceledException>(
            "the existing worker propagates cancellation and the device contract never converts it into a failure");
        await clear.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFileSystemEntries(Combine("home")).Should().BeEmpty("a cancelled operation creates nothing");
        Directory.GetFileSystemEntries(Combine("state")).Should().BeEmpty();
    }

    private IDeviceAgentSkills Device()
    {
        return HostServices.CreateDeviceAgentSkills(new AgentSkillService(Locations()));
    }

    private AgentSkillLocations Locations()
    {
        Directory.CreateDirectory(Combine("home"));
        Directory.CreateDirectory(Combine("state"));
        return new AgentSkillLocations(Combine("home"), Combine("state"));
    }

    private string Combine(params string[] segments)
    {
        return _isolated.Combine(segments);
    }
}
