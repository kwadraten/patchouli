using System.Text.Json;
using System.Xml.Linq;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivered_source_page_put_commits_same_core_draft_one_revision_stable_ids_and_atomic_failures(
        bool remote)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession connection = await peer.ConnectAsync();
        ILibraryUseCases cases = remote ? connection : peer.Session.UseCases;
        McpCommandService commands = new(cases);
        string uri = McpResourceUris.PageUri(_library.DocumentA, 1);
        McpCommandResult<McpFetchMeta, McpFetchResult> fetched =
            await commands.FetchAsync(new McpFetchRequest([uri], null, null));
        XElement page = XElement.Parse(fetched.Envelope!.Entries.Single().Content!);
        XElement box = page.Descendants("box").First();
        string id = (string)box.Attribute("id")!;
        string oldRevision = (string)page.Attribute("source_revision")!;
        box.Element("payload")!.Value = "CP17 source edit";
        long before = await ItemRevision(_library.ConnectionFactory);
        McpCommandResult<McpPutMeta, McpPutResult> written = await commands.PutAsync(new McpPutRequest(uri,
            SourceRevision: oldRevision, Boxes: [new McpBoxReplacement(id, box.ToString())]));
        written.IsSuccess.Should().BeTrue(written.Error?.Detail);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(before + 1);
        DocumentTreeRevision head =
            (await peer.Session.Services.DocumentTrees.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1))
            .Value;
        written.Envelope!.Entries.Single().SourceRevision.Should().Be(head.TreeRevisionId.ToString());
        written.Envelope.Entries.Single().ModifiedBoxIds.Should().Equal(id);
        IReadOnlyList<DocumentBox> currentBoxes =
            (await peer.Session.Services.DocumentTrees.ListBoxesAsync(head.TreeRevisionId)).Value;
        currentBoxes.Select(row => row.BoxId.ToString()).Should()
            .Equal(page.Descendants("box").Select(row => (string)row.Attribute("id")!));
        ((TextBoxPayload)currentBoxes.Single().Payload!).Markdown.Should().Be("CP17 source edit");
        McpProtocolHandler protocol = new(cases,
            Infrastructure.Mcp.McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        string sameRequest = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 17, method = "tools/call",
            @params = new
            {
                name = "patchouli.put",
                arguments = new
                {
                    uri, source_revision = head.TreeRevisionId.ToString(),
                    boxes = new[] { new { box_id = id, content = box.ToString() } }, format = "json"
                }
            }
        });
        using JsonDocument protocolResult =
            System.Text.Json.JsonDocument.Parse(await protocol.HandleAsync(sameRequest));
        protocolResult.RootElement.GetProperty("result").GetProperty("isError").GetBoolean().Should()
            .BeFalse("negotiated page puts must route through the actual protocol, not merely the command service");
        using JsonDocument sameEnvelope = System.Text.Json.JsonDocument.Parse(
            protocolResult.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text")
                .GetString()!);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(before + 2);
        string latest = sameEnvelope.RootElement.GetProperty("entries")[0].GetProperty("source_revision").GetString()!;
        McpCommandResult<McpPutMeta, McpPutResult> invalid = await commands.PutAsync(new McpPutRequest(uri,
            SourceRevision: latest,
            Boxes:
            [
                new McpBoxReplacement(id, box.ToString()), new McpBoxReplacement(Guid.NewGuid().ToString(), "<bad/>")
            ]));
        invalid.Error!.Code.Should().Be((int)McpErrorCode.InvalidContent);
        invalid.Envelope!.Entries.Single().BoxErrors.Should().NotBeEmpty();
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(before + 2);
        (await peer.Session.Services.DocumentTrees.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1)).Value
            .TreeRevisionId.ToString().Should().Be(latest);
        McpCommandResult<McpPutMeta, McpPutResult> stale = await commands.PutAsync(new McpPutRequest(uri,
            SourceRevision: oldRevision, Boxes: [new McpBoxReplacement(id, box.ToString())]));
        stale.Error!.Code.Should().Be((int)McpErrorCode.RevisionConflict);
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>(
            "select count(*) from document_tree_revisions where edit_session_id is not null")).Should().Be(0);
        peer.AssertSafe();
    }
}
