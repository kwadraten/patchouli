using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

/// <summary>
///     ADR 0058: OCR managed defaults materialize from the Library-owning Host's device engine
///     configuration — the peer in a remote session, never the local Host. Until a peer-side
///     preset transport exists, the capability is not advertised, and every preset operation
///     fails with capability_unavailable before any transport or local fallback.
/// </summary>
public sealed class OcrPresetCapabilityTests
{
    [Fact]
    public async Task
        Local_presets_are_not_advertised_by_peer_or_remote_and_unavailable_requests_do_no_transport_or_fallback()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        // The peer's own local session delivers the preset group in process.
        peer.Session.UseCases.Capabilities.OcrPresets.Should().BeTrue();
        RemoteCatalogSessionTests.Wire wire = await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath);
        wire.Status.Should().Be(200);
        CatalogPeerReply<CatalogPeerSession>? descriptor =
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(wire.Body, CatalogPeerProtocol.Json)!;
        descriptor.Value!.Capabilities.OcrPresets.Should().BeFalse();
        Result<RemoteLibrarySession> connection = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
        connection.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connection.Value;
        remote.Capabilities.OcrPresets.Should().BeFalse();
        int requests = peer.RecordedBodies.Length;
        ILibraryOcrPresetUseCases presets = remote.OcrPresets;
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
