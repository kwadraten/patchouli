using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Infrastructure.Search;
using Patchouli.Mcp;

namespace Patchouli.Tests;

public sealed class CreatorProjectionNameTests
{
    [Fact]
    public async Task Every_role_uses_shared_display_in_mcp_legacy_json_and_merge_without_reordering_name_parts()
    {
        await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
        FixedClock clock = new(DateTimeOffset.Parse("2026-11-20T00:00:00Z"));
        LibraryIdentityService library = new(database.ConnectionFactory, clock);
        (await library.CreateLibraryAsync("Creator projections")).IsSuccess.Should().BeTrue();
        ItemService items = new(database.ConnectionFactory, library, clock);
        ItemMergeService merge = new(database.ConnectionFactory, clock, library);
        McpReadApi mcp = new(database.ConnectionFactory, new SqliteSearchService(database.ConnectionFactory));
        ItemCreatorInput[] inputs = ItemCreatorRoles.Supported.Where(role => role != ItemCreatorRoles.Holder)
            .OrderDescending(StringComparer.Ordinal)
            .SelectMany(role => new ItemCreatorInput[]
            {
                new(role, "松方", "冬子"),
                new(role, "Lovelace", "Ada"),
                new(role, "Beethoven", "Ludwig", Suffix: "III", Particles: "van"),
                new(role, Literal: "九州大学"),
                new(role, "王", "John")
            }).ToArray();
        Result<ItemMetadata> created = await items.CreateItemAsync("book", "Source", creators: inputs);
        created.IsSuccess.Should().BeTrue(created.ErrorMessage);
        ItemMetadata source = created.Value;
        source.Creators.Select(creator => (creator.Role, creator.SequenceIndex)).Should()
            .Equal(source.Creators.OrderBy(creator => creator.Role, StringComparer.Ordinal)
                .ThenBy(creator => creator.SequenceIndex).Select(creator => (creator.Role, creator.SequenceIndex)));
        string[] expectedNames = ["松方冬子", "Ada Lovelace", "Ludwig van Beethoven III", "九州大学", "John 王"];
        foreach (string role in ItemCreatorRoles.Supported.Where(role => role != ItemCreatorRoles.Holder))
        {
            source.Creators.Where(creator => creator.Role == role).Select(creator => creator.DisplayName)
                .Should().Equal(expectedNames);
        }

        await using SqliteConnection connection = database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        string? sourceJson = await connection.ExecuteScalarAsync<string>(
            "select creators_json from items where item_id = @Id", new { Id = source.ItemId.ToString() });
        sourceJson.Should().NotBeNull();
        AssertLegacyJson(sourceJson!, inputs);
        Result<McpItemMetadataResponse> metadata = await mcp.GetItemMetadataAsync(source.ItemId);
        metadata.IsSuccess.Should().BeTrue(metadata.ErrorMessage);
        metadata.Value.Creators.Select(creator => (creator.Role, creator.Family, creator.Given, creator.Literal,
                creator.Suffix, creator.Particles, creator.SequenceIndex, creator.DisplayName)).Should()
            .Equal(source.Creators.Select(creator => (creator.Role, creator.Family, creator.Given, creator.Literal,
                creator.Suffix, creator.Particles, creator.SequenceIndex, creator.DisplayName)));

        Result<ItemMetadata> target = await items.CreateItemAsync("book", "Target");
        target.IsSuccess.Should().BeTrue(target.ErrorMessage);
        Result<ItemMergePreview> preview = await merge.BuildMergePreviewAsync(source.ItemId, target.Value.ItemId);
        preview.IsSuccess.Should().BeTrue(preview.ErrorMessage);
        preview.Value.MissingFields.Single(field => field.FieldName == "creators").SourceValue.Should()
            .Be(string.Join("; ", source.Creators.Select(creator => creator.DisplayName)));
        Result merged = await merge.MergeAsync(source.ItemId, target.Value.ItemId, [], _ => false);
        merged.IsSuccess.Should().BeTrue(merged.ErrorMessage);
        ItemMetadata mergedItem = (await items.GetItemAsync(target.Value.ItemId)).Value;
        mergedItem.Creators.Select(creator => (creator.Role, creator.Family, creator.Given, creator.Literal,
                creator.Suffix, creator.Particles)).Should()
            .Equal(source.Creators.Select(creator => (creator.Role, creator.Family, creator.Given, creator.Literal,
                creator.Suffix, creator.Particles)));
        string? mergedJson = await connection.ExecuteScalarAsync<string>(
            "select creators_json from items where item_id = @Id", new { Id = target.Value.ItemId.ToString() });
        mergedJson.Should().NotBeNull();
        ItemCreatorInput[] orderedInputs = source.Creators.Select(creator => new ItemCreatorInput(creator.Role,
            creator.Family, creator.Given, creator.Literal, creator.Suffix, creator.Particles)).ToArray();
        AssertLegacyJson(mergedJson!, orderedInputs);

        // Exercise the public legacy fallback with deliberately stale display names, not normalized rows.
        string staleJson = JsonSerializer.Serialize(orderedInputs.Select(creator => new
        {
            role = creator.Role, family = creator.Family, given = creator.Given, literal = creator.Literal,
            suffix = creator.Suffix, particles = creator.Particles, name = "obsolete display"
        }));
        await connection.ExecuteAsync("delete from item_creators where item_id = @Id; " +
                                      "update items set creators_json = @Json where item_id = @Id",
            new { Id = target.Value.ItemId.ToString(), Json = staleJson });
        Result<McpItemMetadataResponse> legacy = await mcp.GetItemMetadataAsync(target.Value.ItemId);
        legacy.IsSuccess.Should().BeTrue(legacy.ErrorMessage);
        legacy.Value.Creators.Select(creator => (creator.Role, creator.Family, creator.Given, creator.DisplayName))
            .Should().Equal(orderedInputs.Select(creator => (creator.Role, creator.Family, creator.Given,
                ItemCreatorNameFormatter.Format(creator.Family, creator.Given, creator.Literal,
                    creator.Suffix, creator.Particles))));
        await connection.ExecuteAsync("update items set creators_json = @Json where item_id = @Id",
            new { Id = target.Value.ItemId.ToString(), Json = """[{"role":"editor","name":"名のみ"}]""" });
        Result<McpItemMetadataResponse> nameOnly = await mcp.GetItemMetadataAsync(target.Value.ItemId);
        nameOnly.IsSuccess.Should().BeTrue(nameOnly.ErrorMessage);
        nameOnly.Value.Creators.Should().ContainSingle().Which.DisplayName.Should().Be("名のみ");
        nameOnly.Value.Creators.Single().Literal.Should().Be("名のみ");
    }

    [Fact]
    public async Task Merge_conflicts_keep_part_identity_even_when_display_names_match()
    {
        await using TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
        FixedClock clock = new(DateTimeOffset.Parse("2026-11-20T00:00:00Z"));
        LibraryIdentityService library = new(database.ConnectionFactory, clock);
        await library.CreateLibraryAsync("Creator identity");
        ItemService items = new(database.ConnectionFactory, library, clock);
        ItemMergeService merge = new(database.ConnectionFactory, clock, library);
        Result<ItemMetadata> source = await items.CreateItemAsync("book", "Source", creators:
            [new ItemCreatorInput(ItemCreatorRoles.Translator, "松方", "冬子")]);
        Result<ItemMetadata> target = await items.CreateItemAsync("book", "Target", creators:
            [new ItemCreatorInput(ItemCreatorRoles.Translator, "松", "方冬子")]);
        source.IsSuccess.Should().BeTrue(source.ErrorMessage);
        target.IsSuccess.Should().BeTrue(target.ErrorMessage);
        Result<ItemMergePreview> preview = await merge.BuildMergePreviewAsync(source.Value.ItemId, target.Value.ItemId);
        preview.IsSuccess.Should().BeTrue(preview.ErrorMessage);
        ItemMergeConflictField conflict = preview.Value.ConflictFields.Single(field => field.FieldName == "creators");
        conflict.SourceValue.Should().Be("松方冬子");
        conflict.TargetValue.Should().Be("松方冬子");
    }

    private static void AssertLegacyJson(string json, IReadOnlyList<ItemCreatorInput> expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement[] creators = document.RootElement.EnumerateArray().ToArray();
        creators.Should().HaveCount(expected.Count);
        for (int index = 0; index < expected.Count; index++)
        {
            ItemCreatorInput input = expected[index];
            creators[index].GetProperty("role").GetString().Should().Be(input.Role);
            creators[index].GetProperty("family").GetString().Should().Be(input.Family);
            creators[index].GetProperty("given").GetString().Should().Be(input.Given);
            creators[index].GetProperty("literal").GetString().Should().Be(input.Literal);
            creators[index].GetProperty("suffix").GetString().Should().Be(input.Suffix);
            creators[index].GetProperty("particles").GetString().Should().Be(input.Particles);
            creators[index].GetProperty("name").GetString().Should().Be(ItemCreatorNameFormatter.Format(
                input.Family, input.Given, input.Literal, input.Suffix, input.Particles));
        }
    }
}
