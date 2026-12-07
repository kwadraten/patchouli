using System.Runtime.CompilerServices;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task
        Stale_translation_fetch_is_explicitly_read_only_while_workflow_still_realigns_through_the_SAME_projection()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        DocumentTreeRevision head = (await s.DocumentTrees.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1))
            .Value;
        DocumentBox box = (await s.DocumentTrees.ListBoxesAsync(head.TreeRevisionId)).Value.Single();
        (await s.PageTranslations.PutBoxPayloadsAsync(_library.DocumentA, _library.PageA1, head.TreeRevisionId, 0,
                new Dictionary<DocumentBoxId, DocumentBoxPayload> { [box.BoxId] = new TextBoxPayload("旧翻译") }))
            .IsSuccess
            .Should().BeTrue();
        PageEditSession edit = (await s.DocumentTrees.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        (await s.DocumentTreeEditor.UpdateLeafAsync(edit.SessionId,
                new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text,
                    new TextBoxPayload("new source after translation"))))
            .IsSuccess.Should().BeTrue();
        DocumentTreeRevision changed = (await s.DocumentTrees.CommitPageEditAsync(edit.SessionId)).Value;
        string before = await AuxiliaryReadState();
        long revision = await ItemRevision(_library.ConnectionFactory);
        McpCommandService commands = new(peer.Session.UseCases);
        McpCommandResult<McpFetchMeta, McpFetchResult> xml =
            await commands.FetchAsync(new McpFetchRequest([McpResourceUris.TranslationPageUri(_library.DocumentA, 1)],
                null, null));
        xml.Envelope!.Entries.Single().Error.Should()
            .Contain("The page translations changed while reading the XML translation.");
        xml.Envelope.Entries.Single().Content.Should().BeNull();
        McpCommandResult<McpFetchMeta, McpFetchResult> md = await commands.FetchAsync(
            new McpFetchRequest([$"patchouli://translations/{_library.DocumentA}/page-1.md"], null, null));
        md.Envelope!.Entries.Single().Error.Should().Contain("has no translation yet").And.Contain("[code 3]");
        xml.Envelope.Entries.Single().Error.Should().Contain("[code 5]");
        McpCommandService legacyRead = new(s.Mcp, null, null, null, null);
        JsonSerializer
            .Serialize(await legacyRead.FetchAsync(
                new McpFetchRequest([McpResourceUris.TranslationPageUri(_library.DocumentA, 1)], null, null))).Should()
            .Be(JsonSerializer.Serialize(xml));
        JsonSerializer
            .Serialize(await legacyRead.FetchAsync(
                new McpFetchRequest([$"patchouli://translations/{_library.DocumentA}/page-1.md"], null, null))).Should()
            .Be(JsonSerializer.Serialize(md));
        Result<TranslationDocumentReadResult> status =
            await peer.Session.UseCases.TranslationRead.GetStatusAsync(_library.DocumentA);
        status.Value.Pages.Single(page => page.PageId == _library.PageA1).Status.Should().Be("stale");
        (await AuxiliaryReadState()).Should().Be(before, "GET must no longer re-anchor header/box rows");
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision);
        Result<PageXmlTranslation> workflow =
            await s.PageTranslations.GetPageXmlAsync(_library.DocumentA, _library.PageA1, 1);
        workflow.IsSuccess.Should().BeTrue(workflow.ErrorMessage);
        workflow.Value.Status.SourceTreeRevisionId.Should().Be(changed.TreeRevisionId);
        workflow.Value.Status.IsCurrent.Should().BeTrue();
        (await AuxiliaryReadState()).Should().NotBe(before, "the existing workflow realignment path remains enabled");
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<string>("select source_tree_revision_id from page_translations where page_id=@Id",
            new { Id = _library.PageA1.ToString() })).Should().Be(changed.TreeRevisionId.ToString());
        McpCommandResult<McpFetchMeta, McpFetchResult> afterRead =
            await commands.FetchAsync(new McpFetchRequest([McpResourceUris.TranslationPageUri(_library.DocumentA, 1)],
                null, null));
        McpCommandService legacy = new(s.Mcp, null, null, null, null);
        JsonSerializer.Serialize(afterRead).Should().Be(JsonSerializer.Serialize(
            await legacy.FetchAsync(new McpFetchRequest([McpResourceUris.TranslationPageUri(_library.DocumentA, 1)],
                null, null))));
    }

    [Fact]
    public async Task
        Remote_map_and_translation_command_protocol_and_ports_fail_before_catalog_descriptor_or_ANY_transport_attempt()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        StrongBox<int> attempts = new(0);
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new AuxiliaryAttemptCounter(new HttpClientHandler(), attempts));
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        peer.Session.UseCases.Capabilities.DocumentMapRead.Should().BeTrue();
        peer.Session.UseCases.Capabilities.TranslationRead.Should().BeTrue();
        remote.Capabilities.DocumentMapRead.Should().BeFalse();
        remote.Capabilities.TranslationRead.Should().BeFalse();
        using (HttpClient descriptorHttp = new())
        {
            using HttpRequestMessage request = new(HttpMethod.Get,
                peer.Server.Endpoint + CatalogPeerProtocol.SessionPath);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", peer.Token);
            using HttpResponseMessage response = await descriptorHttp.SendAsync(request);
            CatalogPeerSession advertised =
                JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                    await response.Content.ReadAsStringAsync(), CatalogPeerProtocol.Json)!.Value!;
            advertised.Capabilities.DocumentMapRead.Should().BeFalse();
            advertised.Capabilities.TranslationRead.Should().BeFalse();
        }

        int before = Volatile.Read(ref attempts.Value);
        McpCommandService command = new(remote);
        McpProtocolHandler handler = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        string[] uris =
        [
            McpResourceUris.MapUri(_library.DocumentA), McpResourceUris.TranslationDocumentUri(_library.DocumentA),
            McpResourceUris.TranslationPageUri(_library.DocumentA, 1),
            $"patchouli://translations/{_library.DocumentA}/page-1.md",
            McpResourceUris.MapUri(DocumentInstanceId.New()),
            McpResourceUris.TranslationPageUri(DocumentInstanceId.New(), 999)
        ];
        foreach (string uri in uris)
        {
            McpCommandResult<McpFetchMeta, McpFetchResult> denied =
                await command.FetchAsync(new McpFetchRequest([uri], null, null));
            denied.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
            denied.Envelope!.Entries.Should().BeEmpty();
            denied.Envelope.Message!.Error.Should().Contain("[code 8]").And
                .Contain(SessionErrorCodes.CapabilityUnavailable);
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 15, method = "tools/call",
                @params = new { name = "patchouli.fetch", arguments = new { uris = new[] { uri } } }
            });
            (await handler.HandleAsync(request)).Should().Contain(SessionErrorCodes.CapabilityUnavailable);
            Volatile.Read(ref attempts.Value).Should().Be(before,
                "command/protocol reject before catalog and even a failed HTTP attempt");
        }

        (await remote.DocumentMapRead.GetPagesAsync(_library.DocumentA)).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.TranslationRead.GetPagesAsync(_library.DocumentA)).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.DocumentMapRead.ReadAsync(_library.DocumentA)).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.TranslationRead.GetStatusAsync(_library.DocumentA)).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.TranslationRead.ReadXmlAsync(new CommittedPageTextRequest(_library.DocumentA, _library.PageA1,
            1))).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        (await remote.TranslationRead.ReadMarkdownAsync(_library.DocumentA, _library.PageA1)).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        Volatile.Read(ref attempts.Value).Should()
            .Be(before, "unavailable ports cannot invoke descriptor/catalog/transport");
    }

    [Fact]
    public async Task
        Auxiliary_read_capabilities_do_not_require_item_or_PageContent_document_text_ports_or_legacy_fallback()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        AuxiliaryOnlyCases only = new(peer.Session.UseCases);
        McpCommandService migrated = new(only);
        McpCommandService legacy = new(peer.Session.Services.Mcp, null, null, null, null);
        foreach (string uri in new[]
                 {
                     McpResourceUris.MapUri(_library.DocumentA),
                     McpResourceUris.TranslationPageUri(_library.DocumentA, 1),
                     $"patchouli://translations/{_library.DocumentA}/page-1.md"
                 })
        {
            McpFetchRequest request = new([uri], null, null);
            JsonSerializer.Serialize(await migrated.FetchAsync(request)).Should()
                .Be(JsonSerializer.Serialize(await legacy.FetchAsync(request)));
        }
    }

    private sealed class AuxiliaryOnlyCases(ILibraryUseCases inner) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Local;

        public LibrarySessionCapabilities Capabilities => inner.Capabilities with
        {
            ItemRead = false, DocumentPageRead = false, PageContent = false
        };

        public UseCases.Citations.ICitationUseCases Citations => inner.Citations;
        public Patchouli.Core.Capture.IWebCaptureService Capture => inner.Capture;
        public UseCases.Catalog.ILibraryCatalogUseCases Catalog => inner.Catalog;
        public IDocumentMapReadUseCases DocumentMapRead => inner.DocumentMapRead;
        public ITranslationReadUseCases TranslationRead => inner.TranslationRead;
    }

    private sealed class AuxiliaryAttemptCounter(HttpMessageHandler inner, StrongBox<int> attempts)
        : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref attempts.Value);
            return base.SendAsync(request, token);
        }
    }
}
