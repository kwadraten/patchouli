using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Mcp;
using Patchouli.Remote;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("same")]
    [InlineData("invalid")]
    [InlineData("stale")]
    [InlineData("unknown-document")]
    [InlineData("unknown-page")]
    [InlineData("trashed")]
    [InlineData("merged")]
    public async Task Page_source_put_legacy_local_remote_parity_includes_lifecycle_correction_and_atomic_failure(
        string scenario)
    {
        if (scenario == "trashed")
        {
            (await _library.Items.DeleteItemAsync(_library.BookA)).IsSuccess.Should().BeTrue();
        }

        if (scenario == "merged")
        {
            await using SqliteConnection setup = _library.ConnectionFactory.CreateConnection();
            await setup.OpenAsync();
            await setup.ExecuteAsync("update items set merged_into_item_id=@Other where item_id=@Id",
                new { Other = _library.BookB.ToString(), Id = _library.BookA.ToString() });
        }

        await using TemporarySqliteDatabase leftDb = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using TemporarySqliteDatabase middleDb = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using TemporarySqliteDatabase rightDb = await TemporarySqliteDatabase.CreateMigratedAsync();
        foreach (string path in new[] { leftDb.Path, middleDb.Path, rightDb.Path })
        {
            await using SqliteConnection source = _library.ConnectionFactory.CreateConnection();
            await source.OpenAsync();
            await using SqliteConnection destination = new("Data Source=" + path);
            await destination.OpenAsync();
            source.BackupDatabase(destination);
        }

        await using DataPeer legacyPeer = await DataPeer.CreateAsync(leftDb.Path);
        await using DataPeer localPeer = await DataPeer.CreateAsync(middleDb.Path);
        await using DataPeer remotePeer = await DataPeer.CreateAsync(rightDb.Path);
        await using RemoteLibrarySession remote = await remotePeer.ConnectAsync();
        HostServices s = legacyPeer.Session.Services;
        McpCommandService legacy = new(s.Mcp, s.McpWrites, null, s.Items, null);
        McpCommandService local = new(localPeer.Session.UseCases);
        McpCommandService transported = new(remote);
        Result<McpPageXmlResponse> xml =
            await s.Mcp.GetPageXmlAsync(new McpPageXmlRequest(_library.DocumentA, _library.PageA1, 1));
        XElement box = XElement.Parse(xml.Value.Xml).Descendants("box").First();
        string id = (string)box.Attribute("id")!;
        if (scenario == "success")
        {
            box.Element("payload")!.Value = "parity source replacement";
        }

        string uri = scenario == "unknown-document"
            ? McpResourceUris.PageUri(DocumentInstanceId.New(), 1)
            : McpResourceUris.PageUri(_library.DocumentA, scenario == "unknown-page" ? 999 : 1);
        McpPutRequest request = new(uri,
            SourceRevision: scenario == "stale" ? Guid.NewGuid().ToString() : xml.Value.SourceRevision,
            Boxes: [new McpBoxReplacement(id, scenario == "invalid" ? "<broken>" : box.ToString())]);
        long[] before =
        [
            await ItemRevision(s.ConnectionFactory), await ItemRevision(localPeer.Session.Services.ConnectionFactory),
            await ItemRevision(remotePeer.Session.Services.ConnectionFactory)
        ];
        McpCommandResult<McpPutMeta, McpPutResult> expected = await legacy.PutAsync(request);
        McpCommandResult<McpPutMeta, McpPutResult> actual = await local.PutAsync(request);
        McpCommandResult<McpPutMeta, McpPutResult> wire = await transported.PutAsync(request);
        CanonicalPut(actual).Should().Be(CanonicalPut(expected),
            "only the newly generated revision GUID is normalized; envelope fields/order/errors stay exact");
        CanonicalPut(wire).Should().Be(CanonicalPut(expected));
        (actual.Error?.Detail).Should().Be(expected.Error?.Detail);
        (wire.Error?.Detail).Should().Be(expected.Error?.Detail);
        bool success = scenario is "success" or "same";
        foreach ((DataPeer, long) pair in new[]
                     { (legacyPeer, before[0]), (localPeer, before[1]), (remotePeer, before[2]) })
        {
            (await ItemRevision(pair.Item1.Session.Services.ConnectionFactory)).Should()
                .Be(pair.Item2 + (success ? 1 : 0));
            await using SqliteConnection db = pair.Item1.Session.Services.ConnectionFactory.CreateConnection();
            await db.OpenAsync();
            (await db.ExecuteScalarAsync<int>(
                "select count(*) from document_tree_revisions where edit_session_id is not null")).Should().Be(0);
            if (!success)
            {
                (await db.ExecuteScalarAsync<string>(
                    "select tree_revision_id from document_tree_revisions where page_id=@Page and is_current=1 and status='committed'",
                    new { Page = _library.PageA1.ToString() })).Should().Be(xml.Value.SourceRevision);
            }
        }

        if (scenario == "trashed")
        {
            actual.Error!.Code.Should().Be((int)McpErrorCode.ItemInTrash);
            actual.Error.Detail.Should().Contain("is in trash (deleted_at:");
        }

        if (scenario == "merged")
        {
            actual.Error!.Code.Should().Be((int)McpErrorCode.ItemMerged);
            actual.Error.Detail.Should().Contain("is merged into " + _library.BookB);
        }

        actual.IsSuccess.Should().Be(success);
        remotePeer.AssertSafe();
    }

    private static string CanonicalPut(McpCommandResult<McpPutMeta, McpPutResult> result)
    {
        JsonNode node = JsonSerializer.SerializeToNode(result)!;
        foreach (McpPutResult entry in result.Envelope?.Entries ?? [])
        {
            if (entry.SourceRevision is { } revision)
            {
                return node.ToJsonString().Replace(revision, "<generated-revision>", StringComparison.Ordinal);
            }
        }

        return node.ToJsonString();
    }
}
