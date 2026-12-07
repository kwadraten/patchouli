using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Bibliography.Biblatex;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Csl;
using Patchouli.Infrastructure.Operations;
using Patchouli.Infrastructure.Search;
using Patchouli.Mcp;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("same_content_rewrite")]
    [InlineData("stale")]
    [InlineData("unknown")]
    [InlineData("trash")]
    [InlineData("merged")]
    [InlineData("invalid_field")]
    public async Task Item_write_session_boundary_preserves_existing_pipeline_envelope_and_atomic_state(string scenario)
    {
        ItemMetadata originalIdentity = (await _library.Items.GetItemAsync(_library.BookA)).Value;
        ItemId id = scenario == "unknown" ? ItemId.New() : _library.BookA;
        string yaml = (await _library.Api.GetItemYamlAsync(_library.BookA, true)).Value;
        JsonObject root = McpYamlCodec.Decode(yaml).AsObject();
        DateTimeOffset expected = DateTimeOffset.ParseExact(
            root["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>(), "O", CultureInfo.InvariantCulture);
        if (scenario != "same_content_rewrite")
        {
            root["csl"]!["title"] = "Changed through the one writer";
        }

        if (scenario == "invalid_field")
        {
            root["csl"]!["invalid-csl-field"] = true;
        }

        yaml = McpYamlCodec.Encode(root);
        if (scenario == "stale")
        {
            expected = expected.AddSeconds(-1);
            // Existing membership keeps Alpha known; the writer must roll back the definition it recreates BEFORE CAS.
            await using SqliteConnection tags = _library.ConnectionFactory.CreateConnection();
            await tags.OpenAsync();
            await tags.ExecuteAsync("delete from library_tag_definitions where tag = @Tag", new { Tag = "Alpha" });
        }

        if (scenario is "trash" or "merged")
        {
            await using SqliteConnection connection = _library.ConnectionFactory.CreateConnection();
            await connection.OpenAsync();
            if (scenario == "trash")
            {
                await connection.ExecuteAsync("update items set deleted_at = @Now where item_id = @Id",
                    new { Now = expected.ToString("O"), Id = id.ToString() });
            }
            else
            {
                await connection.ExecuteAsync("update items set merged_into_item_id = @Other where item_id = @Id",
                    new { Other = _library.BookB.ToString(), Id = id.ToString() });
            }
        }

        await using TemporarySqliteDatabase baseline = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using (SqliteConnection source = _library.ConnectionFactory.CreateConnection())
        await using (SqliteConnection destination = baseline.ConnectionFactory.CreateConnection())
        {
            await source.OpenAsync();
            await destination.OpenAsync();
            source.BackupDatabase(destination);
        }

        FixedClock clock = new(expected.AddHours(2));
        (McpReadApi Read, McpWriteApi Writer, ItemService Items) actual = ItemWriter(_library.ConnectionFactory, clock);
        (McpReadApi Read, McpWriteApi Writer, ItemService Items) reference =
            ItemWriter(baseline.ConnectionFactory, clock);
        IMcpWriteApi referenceApi = DispatchProxy.Create<IMcpWriteApi, ExistingItemCasWriter>();
        ((ExistingItemCasWriter)(object)referenceApi).Writer = reference.Writer;
        McpCommandService legacyCommands = new(reference.Read, referenceApi, _library.Biblatex, reference.Items,
            _library.EvidenceReader);
        LocalLibraryItemWriteUseCases port = new(actual.Writer);
        McpCommandService commands = new(actual.Read, actual.Writer, _library.Biblatex, actual.Items,
            _library.EvidenceReader, itemWrite: port);
        string before = await ItemWriteState(_library.ConnectionFactory);
        long revision = await ItemRevision(_library.ConnectionFactory);
        McpPutRequest request = new(McpResourceUris.ItemUri(id), yaml,
            ExpectedUpdatedAt: expected.ToString("O", CultureInfo.InvariantCulture));
        McpCommandResult<McpPutMeta, McpPutResult> old = await legacyCommands.PutAsync(request);
        McpCommandResult<McpPutMeta, McpPutResult> result = await commands.PutAsync(request);
        JsonSerializer.Serialize(result).Should().Be(JsonSerializer.Serialize(old),
            "only the boundary changes; CAS reference invokes the existing timestamp-aware writer");
        McpCommandService.RenderText(result.Envelope!, "toon").Should()
            .Be(McpCommandService.RenderText(old.Envelope!, "toon"));
        if (scenario is "success" or "same_content_rewrite")
        {
            result.IsSuccess.Should().BeTrue(result.Error?.Detail);
            (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision + 1,
                "same-content puts still rewrite and advance one revision");
            ItemMetadata value = (await actual.Items.GetItemAsync(id)).Value;
            value.ItemId.Should().Be(id);
            value.LibraryId.Should().Be(originalIdentity.LibraryId);
            value.CitationKey.Should().Be(originalIdentity.CitationKey);
        }
        else
        {
            (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
            result.Error!.Code.Should().Be((int)(scenario switch
            {
                "stale" => McpErrorCode.RevisionConflict, "unknown" => McpErrorCode.NotFound,
                "trash" => McpErrorCode.ItemInTrash, "merged" => McpErrorCode.ItemMerged,
                _ => McpErrorCode.InvalidContent
            }));
        }

        await port.StopAsync();
    }

    [Fact]
    public async Task Every_other_put_scope_retains_its_old_pipeline_and_never_calls_the_item_write_port()
    {
        McpCommandService commands = new(_library.Api, _library.Writes, _library.Biblatex, _library.Items,
            _library.EvidenceReader,
            itemWrite: new ForbiddenOtherScopeWrite());
        foreach (string uri in new[]
                 {
                     McpResourceUris.PageUri(_library.DocumentA, 1), McpResourceUris.MapUri(_library.DocumentA),
                     McpResourceUris.TranslationPageUri(_library.DocumentA, 1), McpResourceUris.StyleUri("apa"),
                     "patchouli://plugin/test/resource"
                 })
        {
            McpPutRequest request = new(uri, "invalid replacement that must not commit");
            JsonSerializer.Serialize(await commands.PutAsync(request)).Should()
                .Be(JsonSerializer.Serialize(await _library.Commands.PutAsync(request)));
        }
    }

    private sealed class ForbiddenOtherScopeWrite : ILibraryItemWriteUseCases
    {
        public Task<Result<LibraryItemWriteResult>> WriteAsync(LibraryItemWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Only canonical items/ may reach the item-write capability.");
        }
    }

    private static (McpReadApi Read, McpWriteApi Writer, ItemService Items) ItemWriter(SqliteConnectionFactory db,
        FixedClock clock)
    {
        LibraryIdentityService identity = new(db, clock);
        ItemService items = new(db, identity, clock, new LibraryRevisionService(db));
        SearchProfileService profiles = new(db, identity, clock, new OpenccTextConverter());
        CslStyleStore styles = new(db, clock, blockingOperations: new BlockingOperationService(db, clock));
        return (new McpReadApi(db, new SqliteSearchService(db, profiles)),
            new McpWriteApi(items, new BiblatexHelperClient(), styles), items);
    }

    private static async Task<long> ItemRevision(SqliteConnectionFactory db)
    {
        await using SqliteConnection c = db.CreateReadConnection();
        await c.OpenAsync();
        return await c.ExecuteScalarAsync<long>("select library_revision from library_metadata limit 1");
    }

    private static async Task<string> ItemWriteState(SqliteConnectionFactory db)
    {
        await using SqliteConnection c = db.CreateReadConnection();
        await c.OpenAsync();
        List<object> snapshots = new();
        foreach (string table in new[]
                 {
                     "items", "item_creators", "item_dates", "item_identifiers", "item_collections",
                     "library_tag_definitions", "library_metadata"
                 })
        {
            snapshots.Add((await c.QueryAsync("select * from " + table)).ToArray());
        }

        return JsonSerializer.Serialize(snapshots);
    }

    public class ExistingItemCasWriter : DispatchProxy
    {
        public McpWriteApi Writer = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IMcpWriteApi.PutAsync))
            {
                McpPutRequest request = (McpPutRequest)args![0]!;
                ItemId id = McpResourceUris.Parse(request.Uri).Value.ItemId!.Value;
                DateTimeOffset expected = ItemWritePreconditions.Parse(request.ExpectedUpdatedAt).Value;
                return Writer.PutItemMetadataAsync(id, request.Content!, expected, request.PreserveTags,
                    request.PreserveCollections, (CancellationToken)args[1]!);
            }

            return method.Invoke(Writer, args);
        }
    }
}
