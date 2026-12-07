using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed class RemotePageNegotiationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task
        PageContent_negotiation_adds_source_box_put_scope_and_absence_fails_closed_without_a_transport_attempt(
            bool delivered)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        Func<HttpMessageHandler> transport = peer.Transport;
        StrongBox<int> attempts = new(0);
        Result<RemoteLibrarySession> result = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token), () =>
                new Counter(delivered ? transport() : new PeerCapabilityOmissionHandler(transport(), "pageContent"),
                    () => Interlocked.Increment(ref attempts.Value)));
        result.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = result.Value;
        remote.Capabilities.PageContent.Should().Be(delivered);
        LibraryDataDelivery.PageContent(remote).Should().Be(delivered);
        int before = Volatile.Read(ref attempts.Value);
        McpProtocolHandler handler = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        using JsonDocument tools =
            JsonDocument.Parse(await handler.HandleAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"));
        JsonElement[] entries = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        entries.Select(tool => tool.GetProperty("name").GetString()).Should().Equal("patchouli.find", "patchouli.fetch",
            "patchouli.put", "patchouli.add");
        remote.Capabilities.Should().Be(new LibrarySessionCapabilities(true, true, true, true, true, true,
                false, true, true, false, delivered, true, true,
                false, false, false, false, false) with
            {
                OcrQueue = true, OcrPresets = true, DocumentMedia = true, Search = true
            });
        string putDescription = entries.Single(tool => tool.GetProperty("name").GetString() == "patchouli.put")
            .GetProperty("description").GetString()!;
        putDescription.Should().Be(PagePutAdvertisementExpectations.Description(true, delivered));
        if (delivered)
        {
            putDescription.Should().Contain("canonical item metadata").And.Contain("source-page box batches").And
                .Contain("source_revision").And.Contain("expected_updated_at");
        }
        else
        {
            putDescription.Should().Contain("Only negotiated item metadata");
        }

        if (!delivered)
        {
            IPageContentUseCases group = remote.PageContent;
            DocumentInstanceId doc = DocumentInstanceId.New();
            PageId page = PageId.New();
            PageEditSessionId session = PageEditSessionId.New();
            (await group.ReadAsync(new PageContentRead(doc, page))).ErrorCode.Should()
                .Be(SessionErrorCodes.CapabilityUnavailable);
            (await group.BeginPageEditAsync(doc, page)).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
            (await group.GetCurrentRevisionAsync(doc, page)).ErrorCode.Should()
                .Be(SessionErrorCodes.CapabilityUnavailable);
            (await group.ListRevisionsAsync(doc, page)).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
            (await group.CommitPageEditAsync(session)).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
            (await group.DiscardPageEditAsync(session)).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
            group.AdoptPageEdit(session).IsFailure.Should().BeTrue();
            group.IsSessionActive(session).Should().BeFalse();
        }

        Volatile.Read(ref attempts.Value).Should().Be(before);
    }

    private sealed class Counter(HttpMessageHandler inner, Action attempted) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            attempted();
            return base.SendAsync(request, token);
        }
    }
}
