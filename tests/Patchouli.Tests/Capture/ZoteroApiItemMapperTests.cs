using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;

namespace Patchouli.Tests.Capture;

public sealed class ZoteroApiItemMapperTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-20T00:00:00Z");

    private static Result<ZoteroMappedItem> Map(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return ZoteroItemMapper.MapApi(document.RootElement, Now);
    }

    [Fact]
    public void Api_identity_creators_and_tag_objects_reuse_the_connector_mapping_rules()
    {
        const string api = """
                           {"key":"APIKEY01","version":7,"itemType":"bookSection","title":"Chapter",
                            "bookTitle":"Book","date":"Spring 2001","DOI":"10.1/test","citationKey":"foreign",
                            "creators":[{"creatorType":"author","firstName":"Ada","lastName":"Lovelace"},
                                        {"creatorType":"editor","name":"The Committee"},
                                        {"creatorType":"invented","name":"Unmapped"}],
                            "tags":[{"tag":" alpha ","type":1},{"tag":"alpha","type":0}],"rights":"CC"}
                           """;
        Result<ZoteroMappedItem> mapped = Map(api);
        mapped.IsSuccess.Should().BeTrue(mapped.ErrorMessage);
        mapped.Value.SourceKey.Should().Be("APIKEY01");
        mapped.Value.Request.Creators.Should().Equal(new ItemCreatorInput("author", "Lovelace", "Ada"),
            new ItemCreatorInput("editor", null, null, "The Committee"));
        mapped.Value.Request.PublicationTitle.Should().Be("Book");
        mapped.Value.Request.TagsJson.Should().Be("[\"alpha\"]");
        mapped.Value.Request.Dates.Should().ContainEquivalentOf(new ItemDateInput("issued", Literal: "Spring 2001"));
        mapped.Value.Warnings.Should().Contain(w => w.Code == ZoteroItemMapper.WarningUnmappedCreator);
        mapped.Value.Warnings.Should().Contain(w => w.Code == ZoteroItemMapper.WarningCitationKey);

        JsonObject connector = JsonNode.Parse(api)!.AsObject();
        connector.Remove("key");
        connector.Remove("version");
        connector["id"] = "APIKEY01";
        ZoteroMappedItem baseline = ZoteroItemMapper.Map(JsonSerializer.SerializeToElement(connector), Now).Value;
        mapped.Value.Request.Should().BeEquivalentTo(baseline.Request);
        mapped.Value.Warnings.Should().BeEquivalentTo(baseline.Warnings);
        using JsonDocument provenance = JsonDocument.Parse(mapped.Value.ProvenanceJson);
        provenance.RootElement.GetProperty("apiIdentity").GetProperty("key").GetString().Should().Be("APIKEY01");
        provenance.RootElement.GetProperty("apiIdentity").GetProperty("version").GetInt64().Should().Be(7);
        provenance.RootElement.GetProperty("unmappedFields").GetProperty("rights").GetString().Should().Be("CC");
    }

    [Theory]
    [InlineData("""{"key":"N","version":0,"itemType":"note","parentItem":"P","note":"<p>Child</p>"}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"key":"A","version":0,"itemType":"attachment","parentItem":"P","title":"PDF"}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"key":"B","version":0,"itemType":"book","title":"Child","parentItem":"P"}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"id":"connector","version":0,"itemType":"book","title":"B"}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"key":"B","version":-1,"itemType":"book","title":"B"}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"key":"B","version":"0","itemType":"book","title":"B"}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"key":"B","version":0,"itemType":"book","title":"B","tags":["connector-tag"]}""",
        WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"key":"B","version":0,"itemType":"book","title":"B","tags":[{"tag":"t","type":2}]}""",
        WebCaptureErrorCodes.InvalidItem)]
    [InlineData(
        """{"key":"B","version":0,"itemType":"book","title":"B","creators":[{"name":"Corp","lastName":"Other"}]}""",
        WebCaptureErrorCodes.InvalidItem)]
    [InlineData(
        """{"key":"B","version":0,"itemType":"book","title":"B","creators":[{"lastName":"Corp","fieldMode":1}]}""",
        WebCaptureErrorCodes.InvalidItem)]
    public void Child_objects_and_mixed_or_invalid_wire_formats_are_explicitly_rejected(string json, string code)
    {
        Map(json).ErrorCode.Should().Be(code);
    }

    [Fact]
    public void Every_regular_type_uses_the_same_schema_and_role_table()
    {
        foreach (string type in ZoteroSchema.ItemTypes.Keys)
        {
            Result<ZoteroMappedItem> mapped = Map(JsonSerializer.Serialize(new
            {
                key = "K", version = 0, itemType = type, title = "Type fixture"
            }));
            mapped.IsSuccess.Should().BeTrue(type + ": " + mapped.ErrorMessage);
            mapped.Value.Request.ItemType.Should().Be(ZoteroSchema.CslTypeByItemType[type]);
        }
    }
}
