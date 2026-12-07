using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed class DocumentExportCapabilityTests
{
    [Fact]
    public async Task
        Local_export_is_not_advertised_by_peer_or_remote_and_unavailable_requests_do_no_transport_or_fallback()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        peer.Session.UseCases.Capabilities.DocumentExport.Should().BeTrue();
        peer.Session.UseCases.Capabilities.PageContent.Should().BeTrue();
        RemoteCatalogSessionTests.Wire wire = await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath);
        wire.Status.Should().Be(200);
        CatalogPeerReply<CatalogPeerSession>? descriptor =
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(wire.Body, CatalogPeerProtocol.Json)!;
        descriptor.Value!.Capabilities.DocumentExport.Should().BeFalse();
        Func<HttpMessageHandler> transport = peer.Transport;
        Result<RemoteLibrarySession> connection = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new PeerCapabilityOmissionHandler(transport(), "pageContent"));
        connection.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connection.Value;
        remote.Capabilities.DocumentExport.Should().BeFalse();
        descriptor.Value.Capabilities.PageContent.Should().BeTrue(
            "CP14 delivers page content; client below intentionally sees an old descriptor missing the flag");
        remote.Capabilities.PageContent.Should().BeFalse();
        int requests = peer.RecordedBodies.Length;
        Result<DocumentExportPayload> result =
            await remote.DocumentExport.ExportMarkdownAsync(DocumentInstanceId.New(), DocumentExportMode.Source);
        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.PageContent.ReadAsync(new PageContentRead(DocumentInstanceId.New(), PageId.New()))).ErrorCode
            .Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.PageContent.BeginPageEditAsync(DocumentInstanceId.New(), PageId.New())).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        peer.RecordedBodies.Should().HaveCount(requests,
            "unsupported export cannot issue a request or fall back to local HostServices");
        peer.ScanBodies();
    }
}
