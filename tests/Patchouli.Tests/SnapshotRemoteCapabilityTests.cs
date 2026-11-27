using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.Remote;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task
        Snapshot_remote_descriptor_is_false_and_actual_page_commands_and_unavailable_port_attempt_ZERO_catalog_descriptor_or_transport_calls()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        StrongBox<int> attempts = new(0);
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new AuxiliaryAttemptCounter(new HttpClientHandler(), attempts));
        await using RemoteLibrarySession remote = connected.Value;
        peer.Session.UseCases.Capabilities.Snapshot.Should().BeTrue();
        remote.Capabilities.Snapshot.Should().BeFalse();
        using (HttpClient http = new())
        {
            using HttpRequestMessage request = new(HttpMethod.Get,
                peer.Server.Endpoint + CatalogPeerProtocol.SessionPath);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", peer.Token);
            using HttpResponseMessage response = await http.SendAsync(request);
            CatalogPeerSession descriptor =
                JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                    await response.Content.ReadAsStringAsync(), CatalogPeerProtocol.Json)!.Value!;
            descriptor.Capabilities.Snapshot.Should().BeFalse();
        }

        int before = Volatile.Read(ref attempts.Value);
        ISnapshotSyncCoordinator device =
            DispatchProxy.Create<ISnapshotSyncCoordinator, SnapshotPageContractTests.MemorySnapshotStore>();
        SnapshotPageContractTests.MemorySnapshotStore store =
            (SnapshotPageContractTests.MemorySnapshotStore)(object)device;
        using SnapshotPageContractTests.DeviceOwner owner = new(device, store.Events);
        ILibraryUseCases cases = (ILibraryUseCases)remote;
        SnapshotViewModel vm = new(() => Task.FromResult(cases), owner);
        await vm.RefreshCommand.ExecuteAsync();
        vm.OperationMessage.Should().Contain("not delivered");
        await vm.PublishCommand.ExecuteAsync();
        vm.OperationMessage.Should().Contain("not delivered");
        owner.DeviceAcquires.Should().Be(0);
        store.Events.Should().NotContain(entry =>
            entry == "status" || entry == "publish" || entry.StartsWith("log:", StringComparison.Ordinal));
        (await remote.Snapshots.GetStatusAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.Snapshots.PublishAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        Volatile.Read(ref attempts.Value).Should().Be(before,
            "no snapshot MCP or peer entry exists; no catalog/revision/descriptor/device fallback may be manufactured");
    }
}
