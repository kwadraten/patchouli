using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

public sealed class OcrPresetCapabilityTests
{
    [Fact]
    public async Task Peer_advertises_local_presets_and_older_descriptor_disables_preset_calls()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        peer.Session.UseCases.Capabilities.OcrPresets.Should().BeTrue();
        RemoteCatalogSessionTests.Wire wire = await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath);
        wire.Status.Should().Be(200);
        CatalogPeerReply<CatalogPeerSession>? descriptor =
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(wire.Body, CatalogPeerProtocol.Json)!;
        descriptor.Value!.Capabilities.OcrPresets.Should().BeTrue();
        Result<RemoteLibrarySession> connection = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new PeerCapabilityOmissionHandler(peer.Transport(), "ocrPresets"));
        connection.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connection.Value;
        remote.Capabilities.OcrPresets.Should().BeFalse();
        remote.Capabilities.OcrQueue.Should().BeTrue();
        int requests = peer.RecordedBodies.Length;
        ILibraryOcrPresetUseCases presets = remote.OcrPresets;
        presets.Should().BeSameAs(UnavailableOcrPresets.Instance);
        (await presets.EnsureDefaultsAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await presets.ListActivePresetsAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await presets.ReadSelectionsAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await presets.SaveSelectionAsync(OcrPresetScope.Document, OcrPresetId.New())).ErrorCode
            .Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await presets.ResolvePresetForScopeAsync(OcrPresetScope.Document)).ErrorCode
            .Should().Be(SessionErrorCodes.CapabilityUnavailable);
        peer.RecordedBodies.Should().HaveCount(requests,
            "unsupported preset operations cannot issue a request or fall back to local device configuration");
        peer.ScanBodies();
    }
}
