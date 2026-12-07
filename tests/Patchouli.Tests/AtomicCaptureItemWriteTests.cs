using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Migrations;

namespace Patchouli.Tests;

public sealed class AtomicCaptureItemWriteTests
{
    [Fact]
    public async Task Single_and_batch_creation_persist_the_same_metadata_rows_and_provenance()
    {
        await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        (ItemService items, LibraryIdentityService library) = await CreateServicesAsync(database);
        CollectionService collections = new(database.ConnectionFactory, library, new FixedClock(DateTimeOffset.UtcNow));
        Collection collection = (await collections.CreateCollectionAsync("Inbox")).Value;
        CreateItemRequest request = Request() with { Collections = [collection.CollectionId] };
        long before = (await library.GetCurrentLibraryAsync()).Value.LibraryRevision;

        Result<ItemMetadata> single = await items.CreateItemAsync(request);
        Result<IReadOnlyList<ItemId>> batch = await items.CreateItemsAsync([request, request]);

        single.IsSuccess.Should().BeTrue(single.ErrorMessage);
        batch.IsSuccess.Should().BeTrue(batch.ErrorMessage);
        (await library.GetCurrentLibraryAsync()).Value.LibraryRevision.Should().Be(before + 2);
        foreach (ItemId id in new[] { single.Value.ItemId }.Concat(batch.Value))
        {
            ItemMetadata item = (await items.GetItemAsync(id)).Value;
            item.Title.Should().Be(request.Title);
            item.Creators.Should().ContainSingle(creator => creator.Role == "editor" && creator.Family == "Example");
            item.Dates.Should().ContainSingle(date => date.Role == "issued");
            item.Identifiers.Should()
                .ContainSingle(identifier => identifier.Scheme == "doi" && identifier.Value == "10.1/shared");
            (await collections.GetCollectionItemIdsAsync(collection.CollectionId)).Value.Should().Contain(id);
        }

        await using SqliteConnection connection = database.ConnectionFactory.CreateReadConnection();
        await connection.OpenAsync();
        (await connection.ExecuteScalarAsync<int>(
                "select count(*) from item_capture_provenance where source = 'test' and payload_json = '{\"unmapped\":true}';"))
            .Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provenance_failure_rolls_back_every_row_and_does_not_publish_a_revision(bool batch)
    {
        await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        (ItemService items, LibraryIdentityService library) = await CreateServicesAsync(database);
        long before = (await library.GetCurrentLibraryAsync()).Value.LibraryRevision;
        await using SqliteConnection connection = database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
                                      create trigger reject_provenance before insert on item_capture_provenance
                                      when new.source = 'reject'
                                      begin select raise(abort, 'provenance rejected'); end;
                                      """);
        CreateItemRequest rejected = Request() with
        {
            CaptureProvenance = new ItemCaptureProvenance("reject", null, "{}")
        };

        string? error;
        if (batch)
        {
            error = (await items.CreateItemsAsync([Request(), rejected])).ErrorCode;
        }
        else
        {
            error = (await items.CreateItemAsync(rejected)).ErrorCode;
        }

        error.Should().Be(AppErrorCodes.DatabaseError);
        (await library.GetCurrentLibraryAsync()).Value.LibraryRevision.Should().Be(before);
        foreach (string table in new[]
                     { "items", "item_creators", "item_dates", "item_identifiers", "item_capture_provenance" })
        {
            (await connection.ExecuteScalarAsync<int>($"select count(*) from {table};")).Should().Be(0, table);
        }
    }

    [Fact]
    public async Task Missing_collection_rejects_a_batch_before_any_item_is_created()
    {
        await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        (ItemService items, LibraryIdentityService library) = await CreateServicesAsync(database);
        long before = (await library.GetCurrentLibraryAsync()).Value.LibraryRevision;

        Result<IReadOnlyList<ItemId>> result = await items.CreateItemsAsync([
            Request(), Request() with { Collections = [CollectionId.New()] }
        ]);

        result.ErrorCode.Should().Be(AppErrorCodes.NotFound);
        (await library.GetCurrentLibraryAsync()).Value.LibraryRevision.Should().Be(before);
        await using SqliteConnection connection = database.ConnectionFactory.CreateReadConnection();
        await connection.OpenAsync();
        (await connection.ExecuteScalarAsync<int>("select count(*) from items;")).Should().Be(0);
    }

    private static CreateItemRequest Request()
    {
        return new CreateItemRequest("book", "Shared creation",
            Creators: [new ItemCreatorInput("editor", "Example", "A")],
            Dates: [new ItemDateInput("issued", "[[2024]]")],
            Identifiers: [new ItemIdentifierInput("doi", "10.1/shared"), new ItemIdentifierInput("doi", "10.1/shared")],
            CaptureProvenance: new ItemCaptureProvenance("test", null, "{\"unmapped\":true}"));
    }

    private static async Task<(ItemService Items, LibraryIdentityService Library)> CreateServicesAsync(
        TemporarySqliteDatabase database)
    {
        await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
        FixedClock clock = new(DateTimeOffset.Parse("2026-11-20T00:00:00Z"));
        LibraryIdentityService library = new(database.ConnectionFactory, clock);
        (await library.CreateLibraryAsync("Capture writes")).IsSuccess.Should().BeTrue();
        ItemService items = new(database.ConnectionFactory, library, clock,
            new LibraryRevisionService(database.ConnectionFactory));
        return (items, library);
    }
}
