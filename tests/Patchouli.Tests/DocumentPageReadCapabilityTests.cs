using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed class DocumentPageReadCapabilityTests
{
    [Fact]
    public async Task Old_peer_missing_page_read_flag_rejects_before_catalog_descriptor_or_any_transport_request()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        peer.Session.UseCases.Capabilities.DocumentPageRead.Should().BeTrue();
        RemoteCatalogSessionTests.Wire descriptorWire =
            await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath);
        CatalogPeerReply<CatalogPeerSession>? descriptor =
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(descriptorWire.Body,
                CatalogPeerProtocol.Json)!;
        descriptor.Value!.Capabilities.DocumentPageRead.Should().BeTrue(
            "CP13 delivers this endpoint; the client below sees the flag omitted by an authenticated older peer");
        System.Runtime.CompilerServices.StrongBox<int> attemptedRequests = new(0);
        Func<HttpMessageHandler> peerTransport = peer.Transport;
        Result<RemoteLibrarySession> connection = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new AttemptCounter(new PeerCapabilityOmissionHandler(peerTransport(), "documentPageRead"),
                () => Interlocked.Increment(ref attemptedRequests.Value)));
        connection.IsSuccess.Should().BeTrue(connection.ErrorMessage);
        await using RemoteLibrarySession remote = connection.Value;
        remote.Capabilities.DocumentPageRead.Should().BeFalse();
        int before = peer.RecordedBodies.Length;
        int beforeAttempts = Volatile.Read(ref attemptedRequests.Value);
        McpCommandService commands = new(remote);
        peer.RecordedBodies.Should().HaveCount(before,
            "constructing the remote fetch adapter performs no descriptor/catalog/transport work");
        Volatile.Read(ref attemptedRequests.Value).Should().Be(beforeAttempts);
        DocumentInstanceId document = DocumentInstanceId.New();
        foreach (string[] uris in new[]
                 {
                     new[] { McpResourceUris.DocumentUri(document) },
                     new[] { McpResourceUris.PageUri(document, 1) },
                     new[]
                     {
                         McpResourceUris.EvidencePageUri(document, 1, DocumentTreeRevisionId.New(), DocumentBoxId.New())
                     },
                     new[] { McpResourceUris.ItemUri(ItemId.New()), McpResourceUris.PageUri(document, 1) }
                 })
        {
            McpCommandResult<McpFetchMeta, McpFetchResult> result =
                await commands.FetchAsync(new McpFetchRequest(uris, null, null));
            result.IsSuccess.Should().BeFalse();
            result.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
            result.Error.Detail.Should().Contain(SessionErrorCodes.CapabilityUnavailable);
            Volatile.Read(ref attemptedRequests.Value).Should().Be(beforeAttempts,
                "ZERO attempted requests, including failed/empty-body GETs, not just zero recorded response bodies");
            peer.RecordedBodies.Should().HaveCount(before,
                "unsupported scopes reject BEFORE catalog/session-descriptor/transport and cannot fall back to HostServices");
        }

        (await remote.DocumentPageRead.GetPagesAsync(document)).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.DocumentPageRead.ReadTextAsync(new CommittedPageTextRequest(document, PageId.New(), 1))).ErrorCode
            .Should().Be(SessionErrorCodes.CapabilityUnavailable);
        peer.RecordedBodies.Should().HaveCount(before);
        Volatile.Read(ref attemptedRequests.Value).Should().Be(beforeAttempts);
        peer.ScanBodies();
    }

    private sealed class AttemptCounter(HttpMessageHandler inner, Action attempted) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            attempted();
            return base.SendAsync(request, cancellationToken);
        }
    }
}
