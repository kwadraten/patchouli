using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;

namespace Patchouli.Tests.Capture;

/// <summary>Pure Zotero translator item → Patchouli mapping (issue #59, zotero-schema v45).</summary>
public sealed class ZoteroItemMapperTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-20T10:00:00Z");

    private static Result<ZoteroMappedItem> Map(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return ZoteroItemMapper.Map(document.RootElement.Clone(), Now);
    }

    private static ZoteroMappedItem MapOk(string json)
    {
        Result<ZoteroMappedItem> result = Map(json);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        return result.Value;
    }

    [Fact]
    public void Every_regular_type_maps_to_a_supported_csl_type_and_the_table_matches_schema_v45()
    {
        ZoteroSchema.ItemTypes.Should().HaveCount(37);
        foreach ((string zoteroType, ZoteroItemTypeDefinition definition) in ZoteroSchema.ItemTypes)
        {
            CslItemTypeValidation.Validate(definition.CslType).IsSuccess.Should().BeTrue(zoteroType);
            definition.CreatorTypes.Should().Contain(definition.PrimaryCreatorType, zoteroType);
        }

        ZoteroSchema.CslTypeByItemType["bookSection"].Should().Be("chapter");
        ZoteroSchema.CslTypeByItemType["case"].Should().Be("legal_case");
        ZoteroSchema.CslTypeByItemType["videoRecording"].Should().Be("motion_picture");
        ZoteroSchema.CslTypeByItemType["email"].Should().Be("personal_communication");
        ZoteroSchema.CslTypeByItemType["preprint"].Should().Be("article");
    }

    [Fact]
    public void Journal_article_maps_fields_creators_dates_identifiers_and_tags()
    {
        ZoteroMappedItem mapped = MapOk("""
                                        {
                                          "id": "a1b2c3d4", "itemType": "journalArticle", "title": "Deep Results",
                                          "shortTitle": "Deep", "abstractNote": "Abstract.", "publicationTitle": "Journal of Tests",
                                          "journalAbbreviation": "J. Tests", "volume": "12", "issue": "3", "pages": "1-10",
                                          "date": "2024-03-05", "accessDate": "CURRENT_TIMESTAMP", "language": "English",
                                          "DOI": "10.1000/xyz", "ISSN": "1234-5678 8765-4321", "PMID": "123", "url": "https://example.org/a",
                                          "extra": "Note text", "citationKey": "zot2024",
                                          "creators": [
                                            {"firstName": "Ada", "lastName": "Lovelace", "creatorType": "author"},
                                            {"lastName": "Committee", "fieldMode": 1, "creatorType": "editor"},
                                            {"name": "Bob Translator", "creatorType": "translator"}
                                          ],
                                          "tags": [{"tag": " alpha ", "type": 1}, "beta", {"tag": "alpha"}],
                                          "attachments": [], "notes": []
                                        }
                                        """);

        CreateItemRequest request = mapped.Request;
        mapped.SourceKey.Should().Be("a1b2c3d4");
        request.ItemType.Should().Be("article-journal");
        request.Title.Should().Be("Deep Results");
        request.TitleShort.Should().Be("Deep");
        request.AbstractText.Should().Be("Abstract.");
        request.PublicationTitle.Should().Be("Journal of Tests");
        request.ContainerTitleShort.Should().Be("J. Tests");
        (request.Volume, request.Issue, request.Pages).Should().Be(("12", "3", "1-10"));
        request.Language.Should().Be("English", "language normalization stays in the Core write path");
        request.Note.Should().Be("Note text", "official CSL maps extra to note");
        request.Creators.Should().Equal(
            new ItemCreatorInput("author", "Lovelace", "Ada"),
            new ItemCreatorInput("editor", null, null, "Committee"),
            new ItemCreatorInput("translator", null, null, "Bob Translator"));
        request.Dates.Should().ContainEquivalentOf(new ItemDateInput("issued", "[[2024,3,5]]"));
        request.Dates.Should().ContainEquivalentOf(new ItemDateInput("accessed", "[[2026,11,20]]"));
        request.Identifiers.Should().BeEquivalentTo(new[]
        {
            new ItemIdentifierInput("doi", "10.1000/xyz"), new ItemIdentifierInput("issn", "1234-5678"),
            new ItemIdentifierInput("issn", "8765-4321"), new ItemIdentifierInput("pmid", "123"),
            new ItemIdentifierInput("url", "https://example.org/a")
        });
        JsonSerializer.Deserialize<string[]>(request.TagsJson!).Should().Equal("alpha", "beta");

        using JsonDocument provenance = JsonDocument.Parse(mapped.ProvenanceJson);
        provenance.RootElement.GetProperty("citationKey").GetString().Should().Be("zot2024");
        provenance.RootElement.GetProperty("sourceKey").GetString().Should().Be("a1b2c3d4");
        mapped.Warnings.Should().Contain(w => w.Code == ZoteroItemMapper.WarningCitationKey);
    }

    [Fact]
    public void Type_specific_fields_resolve_through_base_fields()
    {
        ZoteroMappedItem section = MapOk("""
                                         {"itemType":"bookSection","title":"Ch","bookTitle":"The Book","series":"Series A","seriesNumber":"4",
                                          "creators":[{"lastName":"Book","firstName":"A","creatorType":"bookAuthor"}]}
                                         """);
        section.Request.PublicationTitle.Should().Be("The Book");
        section.Request.CollectionTitle.Should().Be("Series A");
        section.Request.Creators.Should().Equal(new ItemCreatorInput("container-author", "Book", "A"));
        section.Warnings.Should()
            .Contain(w => w.Field == "seriesNumber" && w.Code == ZoteroItemMapper.WarningUnmappedField);

        ZoteroMappedItem thesis = MapOk("""{"itemType":"thesis","title":"T","university":"Uni","thesisType":"PhD"}""");
        thesis.Request.Publisher.Should().Be("Uni");
        thesis.Request.Genre.Should().Be("PhD");

        ZoteroMappedItem legal =
            MapOk(
                """{"itemType":"case","caseName":"A v. B","court":"High","dateDecided":"1990","docketNumber":"12","reporterVolume":"5","firstPage":"77"}""");
        legal.Request.ItemType.Should().Be("legal_case");
        legal.Request.Title.Should().Be("A v. B");
        (legal.Request.Number, legal.Request.Volume, legal.Request.Pages).Should().Be(("12", "5", "77"));
        legal.Request.Dates.Should().ContainEquivalentOf(new ItemDateInput("issued", "[[1990]]"));
        legal.Warnings.Should().Contain(w => w.Field == "court", "authority has no Patchouli column");

        ZoteroMappedItem patent =
            MapOk(
                """{"itemType":"patent","title":"P","filingDate":"2020-01-02","issueDate":"2021","priorityDate":"2019"}""");
        patent.Request.Dates.Should().ContainEquivalentOf(new ItemDateInput("submitted", "[[2020,1,2]]"));
        patent.Request.Dates.Should().ContainEquivalentOf(new ItemDateInput("issued", "[[2021]]"));
        patent.Request.Dates.Should().ContainEquivalentOf(new ItemDateInput("original-date", "[[2019]]"));
    }

    [Fact]
    public void Primary_creator_type_is_author_and_unmapped_roles_go_to_provenance_never_author()
    {
        ZoteroMappedItem film = MapOk("""
                                      {"itemType":"film","title":"F","creators":[
                                        {"lastName":"Dir","creatorType":"director"},
                                        {"lastName":"Prod","creatorType":"producer"},
                                        {"lastName":"Narr","creatorType":"narrator"}]}
                                      """);
        film.Request.Creators.Should().Equal(
            new ItemCreatorInput("author", "Dir"), new ItemCreatorInput("producer", "Prod"));
        film.Warnings.Should().ContainSingle(w => w.Code == ZoteroItemMapper.WarningUnmappedCreator);
        using JsonDocument provenance = JsonDocument.Parse(film.ProvenanceJson);
        provenance.RootElement.GetProperty("unmappedCreators")[0].GetProperty("lastName").GetString()
            .Should().Be("Narr");

        ZoteroMappedItem article = MapOk("""
                                         {"itemType":"journalArticle","title":"A","creators":[
                                           {"lastName":"C","creatorType":"contributor"},{"lastName":"X","creatorType":"inventedRole"}]}
                                         """);
        article.Request.Creators.Should().BeEmpty("contributor and unknown roles have no Patchouli role");
        article.Warnings.Count(w => w.Code == ZoteroItemMapper.WarningUnmappedCreator).Should().Be(2);
    }

    [Fact]
    public void Unparseable_dates_are_kept_as_literals()
    {
        ZoteroMappedItem mapped =
            MapOk("""{"itemType":"book","title":"B","date":"Spring 1999","originalDate":"2001-13-01"}""");
        mapped.Request.Dates.Should().ContainEquivalentOf(new ItemDateInput("issued", "[]", Literal: "Spring 1999"));
        mapped.Request.Dates.Should()
            .ContainEquivalentOf(new ItemDateInput("original-date", "[]", Literal: "2001-13-01"));
    }

    [Fact]
    public void Unmapped_unknown_and_off_type_fields_are_reported_and_kept()
    {
        ZoteroMappedItem mapped = MapOk("""
                                        {"itemType":"webpage","title":"W","websiteTitle":"Site","libraryCatalog":"Cat","archive":"Arch",
                                         "rights":"CC","customField":"x","numPages":"10"}
                                        """);
        mapped.Request.PublicationTitle.Should().Be("Site");
        using JsonDocument provenance = JsonDocument.Parse(mapped.ProvenanceJson);
        JsonElement unmapped = provenance.RootElement.GetProperty("unmappedFields");
        unmapped.GetProperty("libraryCatalog").GetString().Should().Be("Cat");
        unmapped.GetProperty("rights").GetString().Should().Be("CC");
        unmapped.GetProperty("customField").GetString().Should().Be("x");
        unmapped.GetProperty("archive").GetString().Should().Be("Arch");
        unmapped.GetProperty("numPages").GetString().Should().Be("10");
        mapped.Warnings.Should()
            .Contain(w => w.Field == "customField" && w.Code == ZoteroItemMapper.WarningUnknownField);
        mapped.Warnings.Should().Contain(w => w.Field == "archive" && w.Code == ZoteroItemMapper.WarningFieldNotInType);
    }

    [Fact]
    public void Connector_keeps_arxiv_comments_in_provenance_separate_from_extra()
    {
        ZoteroMappedItem mapped = MapOk("""
                                        {"itemType":"preprint","title":"Paper","extra":"arXiv:1706.03762",
                                         "notes":[{"note":"Comment: 15 pages, 5 figures"}]}
                                        """);
        mapped.Request.Note.Should().Be("arXiv:1706.03762");
        using JsonDocument provenance = JsonDocument.Parse(mapped.ProvenanceJson);
        provenance.RootElement.GetProperty("notes")[0].GetProperty("note").GetString()
            .Should().Be("Comment: 15 pages, 5 figures");
        mapped.Warnings.Should().Contain(w => w.Code == ZoteroItemMapper.WarningChildNotes);
    }

    [Theory]
    [InlineData("""{"itemType":"journalArticle","title":"A","attachments":[{"title":"PDF","url":"https://x/a.pdf"}]}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"journalArticle","title":"A","notes":[{"note":"n","other":{}}]}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"note","note":"n"}""", WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"attachment","title":"PDF"}""", WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"annotation"}""", WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"journalArticle","title":"A","parentItem":"abc"}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"journalArticle","title":"A","volume":{"x":1}}""",
        WebCaptureErrorCodes.UnsupportedPayload)]
    [InlineData("""{"itemType":"spaceship","title":"A"}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"title":"A"}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"itemType":"book","title":"   "}""", WebCaptureErrorCodes.TitleRequired)]
    [InlineData("""{"itemType":"book","url":"https://example.org"}""", WebCaptureErrorCodes.TitleRequired)]
    [InlineData("""{"itemType":"book","title":"A","creators":[{"creatorType":"author"}]}""",
        WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"itemType":"book","title":"A","tags":[5]}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""{"itemType":"case","title":"A","caseName":"B"}""", WebCaptureErrorCodes.InvalidItem)]
    [InlineData("""["not","an","object"]""", WebCaptureErrorCodes.InvalidItem)]
    public void Unsupported_or_invalid_items_fail_with_stable_codes(string json, string code)
    {
        Result<ZoteroMappedItem> result = Map(json);
        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(code);
    }

    [Fact]
    public void Overlong_item_key_is_rejected()
    {
        Map($$"""{"itemType":"book","title":"A","id":"{{new string('k', 65)}}"}""").ErrorCode
            .Should().Be(WebCaptureErrorCodes.InvalidItem);
    }

    [Fact]
    public void Url_is_only_taken_from_the_item_never_invented()
    {
        ZoteroMappedItem mapped = MapOk("""{"itemType":"book","title":"No URL"}""");
        mapped.Request.Identifiers.Should().BeEmpty();
    }
}
