using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.Infrastructure.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task
        Put_advertisement_independently_lists_item_and_negotiated_page_scopes_with_missing_page_zero_attempts(
            bool remoteMode, bool items, bool pages)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        StrongBox<int> attempts = new(0);
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token), () =>
            {
                HttpMessageHandler handler = new AuxiliaryAttemptCounter(new HttpClientHandler(), attempts);
                if (!items)
                {
                    handler = new PeerCapabilityOmissionHandler(handler, "itemWrite");
                }

                if (!pages)
                {
                    handler = new PeerCapabilityOmissionHandler(handler, "pageContent");
                }

                return handler;
            });
        await using RemoteLibrarySession remote = connected.Value;
        ILibraryUseCases cases = remoteMode ? remote : new PutScopeCases(peer.Session.UseCases, items, pages);
        McpProtocolHandler protocol = new(cases, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        int before = Volatile.Read(ref attempts.Value);
        using JsonDocument tools =
            JsonDocument.Parse(await protocol.HandleAsync("{\"jsonrpc\":\"2.0\",\"id\":17,\"method\":\"tools/list\"}"));
        JsonElement[] puts = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Where(tool => tool.GetProperty("name").GetString() == "patchouli.put").ToArray();
        puts.Should().HaveCount(items || pages ? 1 : 0);
        if (puts.Length == 1)
        {
            string description = puts[0].GetProperty("description").GetString()!;
            description.Should().Be(PagePutAdvertisementExpectations.Description(items, pages));
            if (pages)
            {
                description.Should().Contain("source-page box batches").And.Contain("source_revision");
            }
            else
            {
                description.Should().Contain("Only negotiated item metadata writes are delivered");
            }

            if (!items)
            {
                description.Should().Contain("Item metadata and other put scopes are capability_unavailable");
            }
        }

        if (!pages)
        {
            string uri = McpResourceUris.PageUri(_library.DocumentA, 1);
            McpPutRequest request = new(uri, SourceRevision: Guid.NewGuid().ToString(),
                Boxes: [new McpBoxReplacement(Guid.NewGuid().ToString(), "<bad/>")]);
            McpCommandResult<McpPutMeta, McpPutResult> denied = await new McpCommandService(cases).PutAsync(request);
            denied.IsSuccess.Should().BeFalse();
            denied.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
            denied.Envelope!.Entries.Should().BeEmpty();
            denied.Envelope.Meta.LibraryRevision.Should().Be("lib:0");
            denied.Error.Detail.Should().Contain(SessionErrorCodes.CapabilityUnavailable);
            string json = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 18, method = "tools/call",
                @params = new
                {
                    name = "patchouli.put",
                    arguments = new
                    {
                        uri, source_revision = request.SourceRevision,
                        boxes = new[] { new { box_id = request.Boxes![0].BoxId, content = "<bad/>" } }
                    }
                }
            });
            (await protocol.HandleAsync(json)).Should().Contain(SessionErrorCodes.CapabilityUnavailable);
            if (remoteMode)
            {
                (await remote.PageContent.ResolveSourcePutTargetAsync(_library.DocumentA, 1)).ErrorCode.Should()
                    .Be(SessionErrorCodes.CapabilityUnavailable);
                (await remote.PageContent.BeginPageEditAtRevisionAsync(_library.DocumentA, _library.PageA1,
                    DocumentTreeRevisionId.New())).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                (await remote.PageContent.ReplaceSourceBoxesAsync(PageEditSessionId.New(), [])).ErrorCode.Should()
                    .Be(SessionErrorCodes.CapabilityUnavailable);
                (await remote.PageContent.AbandonPagePutAsync(PageEditSessionId.New())).ErrorCode.Should()
                    .Be(SessionErrorCodes.CapabilityUnavailable);
            }
        }

        Volatile.Read(ref attempts.Value).Should().Be(before,
            "advertisement/missing page contract fails before ANY attempted request, including catalog/error formatting");
    }

    private sealed class PutScopeCases(ILibraryUseCases inner, bool items, bool pages) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => inner.Kind;

        public LibrarySessionCapabilities Capabilities =>
            inner.Capabilities with { ItemWrite = items, PageContent = pages };

        public ICitationUseCases Citations => inner.Citations;
        public IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public ILibraryItemWriteUseCases ItemWrite => inner.ItemWrite;
        public IPageContentUseCases PageContent => inner.PageContent;
    }
}
