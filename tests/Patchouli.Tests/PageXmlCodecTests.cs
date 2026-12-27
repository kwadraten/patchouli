using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Documents.Translations;
using System.Xml.Linq;

namespace Patchouli.Tests;

public sealed class PageXmlCodecTests
{
    [Fact]
    public void Pim_roundtrips_through_storage_and_page_xml_without_flattening_or_unicode_normalization()
    {
        PimTextPayload payload = new([
            new PimHeading(2, [new PimText("題")]),
            new PimParagraph([
                new PimEntity("e1", "person", [new PimRuby([new PimText("\uF900")], "き", "left")]),
                new PimKunten("レ", "す"),
                new PimMark("underline", [new PimText(" ")]),
                new PimWarichu([[new PimText("甲")], [new PimText("乙")]]),
                new PimDamage("wormhole", 1, [new PimText("補")], .5),
                new PimLineBreak("physical"),
                new PimUnclear([new PimText("未")], .25),
                new PimNoteRef("n1", "※"),
                new PimLink("l1", "https://example.org/", [new PimText("外")]),
                new PimXRef("x1", "figure", [new PimText("圖")]),
                new PimCite("c1", [new PimText("書")]),
                new PimDamage("torn"),
                new PimOpaqueInline("latex", 1, "\\alpha")
            ]),
            new PimQuote([new PimText("<&>")]),
            new PimNoteBlock([new PimNoteLabel("※"), new PimText("注")]),
            new PimOpaqueBlock("koji", 1, "unknown()", "hint")
        ]);
        string json = DocumentBoxPayloadSerializer.Serialize(payload)!;
        Assert.DoesNotContain("markdown", json, StringComparison.OrdinalIgnoreCase);
        PimTextPayload stored = Assert.IsType<PimTextPayload>(
            DocumentBoxPayloadSerializer.Deserialize(DocumentBoxType.Text, null, json));
        Assert.Equal("題\n\uF900 補未外圖書\n<&>\nhint", PimContent.BaseText(stored));
        Assert.Contains("き", PimContent.ReadingText(stored));
        DocumentBox box = Box(DocumentBoxId.New(), null, DocumentBoxType.Text, stored);
        string xml = PageXmlCodec.EncodePage(box.DocumentInstanceId, 1, box.TreeRevisionId, [box]);
        Assert.Contains("patchouli-page-3", xml);
        XElement element = XDocument.Parse(xml, LoadOptions.PreserveWhitespace).Descendants("box").Single();
        Result<DocumentBoxPayload> decoded =
            PageXmlCodec.DecodeBox(element.ToString(SaveOptions.DisableFormatting), box, false);
        Assert.True(decoded.IsSuccess, decoded.ErrorMessage);
        Assert.Equal(json, DocumentBoxPayloadSerializer.Serialize(decoded.Value));
        element.Descendants("opaqueBlock").Single().SetAttributeValue("source", "changed");
        Assert.True(PageXmlCodec.DecodeBox(element.ToString(), box, false).IsFailure);
        Assert.Throws<System.Text.Json.JsonException>(() => DocumentBoxPayloadSerializer.Deserialize(
            DocumentBoxType.Text, null, json.Replace("\"contentFormatVersion\":1", "\"contentFormatVersion\":2")));
    }

    [Fact]
    public void Pim_profile_change_reports_the_stale_revision_before_validating_payloads()
    {
        DocumentBox legacy = Box(DocumentBoxId.New(), null, DocumentBoxType.Text, new TextBoxPayload("字"));
        DocumentBox current = legacy with
        {
            TreeRevisionId = DocumentTreeRevisionId.New(),
            Payload = new PimTextPayload([new PimParagraph([new PimText("字")])])
        };
        string xml = PageXmlCodec.EncodePage(legacy.DocumentInstanceId, 1, legacy.TreeRevisionId, [legacy]);
        Assert.Equal(AppErrorCodes.Conflict, PageXmlCodec.DecodePage(xml, current.DocumentInstanceId, 1,
            current.TreeRevisionId, [current]).ErrorCode);
        Assert.Equal(AppErrorCodes.ValidationFailed, PageXmlCodec.DecodePage(xml, current.DocumentInstanceId, 1,
            legacy.TreeRevisionId, [current]).ErrorCode);
    }

    [Fact]
    public void Pim_source_hash_keeps_base_characters_and_ignores_readings_and_physical_lines()
    {
        DocumentBox box = Box(DocumentBoxId.New(), null, DocumentBoxType.Text,
            new PimTextPayload([new PimParagraph([new PimText("\uF900文")])]));
        PimTextPayload marked = new([
            new PimParagraph([
                new PimEntity("n1", "person", [new PimRuby([new PimText("\uF900")], "き")]),
                new PimKunten("レ"), new PimLineBreak("physical"), new PimText("文")
            ])
        ]);
        string hash = TranslationRealigner.ComputeSourceHash(box);
        Assert.Equal(hash, TranslationRealigner.ComputeSourceHash(box with { Payload = marked }));
        Assert.NotEqual(hash, TranslationRealigner.ComputeSourceHash(box with
        {
            Payload = new PimTextPayload([new PimParagraph([new PimText("\uF900文".Normalize())])])
        }));
        Assert.False(PimContent.IsValid(new PimTextPayload([
            new PimParagraph([
                new PimLink("l1", "patchouli://items/1", [new PimText("x")])
            ])
        ])));
    }

    [Fact]
    public void Pim_list_ids_are_allocated_monotonically_and_source_edits_cannot_forge_them()
    {
        PimListPayload list = new(null, null, "unknown", 5, [
            new PimListItem("i1", 0, null, false, [new PimText("甲")]),
            new PimListItem("i4", 1, "一、", false, [new PimText("乙")])
        ]);
        XElement xml = PimCodec.Encode(list);
        Assert.Equal(PimCodec.Serialize(list), PimCodec.Serialize(PimCodec.Decode(xml, list, false).Value));
        XElement item = new("item", new XAttribute("level", 0), new XAttribute("continuesPrevItem", false),
            new XElement("text", "丙"));
        xml.Elements().First().AddAfterSelf(item);
        PimListPayload changed = Assert.IsType<PimListPayload>(PimCodec.Decode(xml, list, false).Value);
        Assert.Equal(["i1", "i5", "i4"], changed.Items.Select(entry => entry.ItemId));
        Assert.Equal(6, changed.NextSeq);
        Assert.True(PimCodec.CanReplace(list, changed));
        Assert.False(PimCodec.CanReplace(changed, list));
        Assert.False(PimCodec.CanReplace(list, list with { NextSeq = 6 }));
        Assert.Equal(new[] { "甲", "丙", "乙" }, PimCodec.TranslationLeaves(changed));
        PimListPayload translated = Assert.IsType<PimListPayload>(
            PimCodec.WithTranslationLeaves(changed, ["one", "three", "two"]));
        Assert.Equal("一、", translated.Items[2].Marker);
        Assert.Equal("i5", translated.Items[1].ItemId);
        Assert.True(PimCodec.Decode(xml, list, true).IsFailure);
        item.SetAttributeValue("itemId", "i3");
        Assert.True(PimCodec.Decode(xml, list, false).IsFailure);
        item.SetAttributeValue("itemId", "i4");
        Assert.True(PimCodec.Decode(xml, list, false).IsFailure);
    }

    [Fact]
    public void Payload_storage_normalizes_invalid_characters_before_json_escaping()
    {
        TextBoxPayload source = new("Before\uFFFEafter")
        {
            Annotations = [new DocumentAnnotation("note", "Note\uFFFEtext")]
        };

        string json = DocumentBoxPayloadSerializer.Serialize(source)!;
        TextBoxPayload restored = Assert.IsType<TextBoxPayload>(
            DocumentBoxPayloadSerializer.Deserialize(DocumentBoxType.Text, null, json));

        Assert.DoesNotContain("\\uFFFE", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Before\uFFFDafter", restored.Markdown);
        Assert.Equal("Note\uFFFDtext", Assert.Single(restored.Annotations!).Markdown);
        Assert.Equal("Before\uFFFEafter", source.Markdown);
    }

    [Fact]
    public void Html_table_payload_normalizes_invalid_characters_on_write_and_legacy_read()
    {
        TableBoxPayload table = new("", "<table><tr><td>Cell\uFFFEtext</td></tr></table>")
        {
            ContentFormat = TableContentFormat.Html,
            ContentFormatVersion = TableContentFormat.AuthoritativeHtmlVersion
        };

        string json = DocumentBoxPayloadSerializer.Serialize(table)!;
        TableBoxPayload restored = Assert.IsType<TableBoxPayload>(
            DocumentBoxPayloadSerializer.Deserialize(DocumentBoxType.Table, null, json));
        TableBoxPayload legacy = Assert.IsType<TableBoxPayload>(
            DocumentBoxPayloadSerializer.Deserialize(DocumentBoxType.Table, null,
                """{"markdown":"","html":"<table><tr><td>Cell\uFFFEtext</td></tr></table>","contentFormat":"html","contentFormatVersion":1}"""));

        Assert.DoesNotContain("\\uFFFE", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("<table><tr><td>Cell\uFFFDtext</td></tr></table>", restored.Html);
        Assert.Equal(restored.Html, legacy.Html);
    }

    [Fact]
    public void Legacy_payload_and_translation_with_invalid_characters_render_as_valid_xml()
    {
        TextBoxPayload legacy = Assert.IsType<TextBoxPayload>(
            DocumentBoxPayloadSerializer.Deserialize(DocumentBoxType.Text, null,
                """{"markdown":"Before\uFFFEafter","annotations":[{"type":"note","markdown":"Note\uFFFEtext"}]}"""));
        Assert.Equal("Before\uFFFDafter", legacy.Markdown);
        DocumentBox box = Box(DocumentBoxId.New(), null, DocumentBoxType.Text, legacy);

        string xml = PageXmlCodec.EncodePage(DocumentInstanceId.New(), 1, DocumentTreeRevisionId.New(), [box],
            new Dictionary<DocumentBoxId, string> { [box.BoxId] = "Translated\uFFFEtext" });
        XElement element = Assert.Single(XDocument.Parse(xml).Descendants("box"));

        Assert.Equal("Translated\uFFFDtext", element.Element("payload")!.Value);
        Assert.Equal("Note\uFFFDtext", element.Element("annotation")!.Value);
    }

    [Fact]
    public void Encode_and_decode_preserves_box_identity_and_suppressed_footnote_translation()
    {
        DocumentInstanceId documentId = DocumentInstanceId.New();
        DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
        DocumentBoxId parentId = DocumentBoxId.New();
        DocumentBoxId footnoteId = DocumentBoxId.New();
        DocumentBox parent = Box(parentId, null, DocumentBoxType.Image,
            new MediaBoxPayload("asset-secret", null));
        DocumentBox footnote = Box(footnoteId, parentId, DocumentBoxType.ImageFootnote,
            new TextBoxPayload("Source & note"), true);
        DocumentBox[] boxes = [parent, footnote];

        string sourceXml = PageXmlCodec.EncodePage(documentId, 3, revision, boxes);

        Assert.Contains("complete=\"true\"", sourceXml, StringComparison.Ordinal);
        Assert.Contains("suppressed=\"true\"", sourceXml, StringComparison.Ordinal);
        Assert.Contains("Source &amp; note", sourceXml, StringComparison.Ordinal);
        Assert.Contains("null=\"true\"", sourceXml, StringComparison.Ordinal);
        Assert.DoesNotContain("asset-secret", sourceXml, StringComparison.Ordinal);
        XElement parentElement = XDocument.Parse(sourceXml).Root!.Element("box")!;
        Result<DocumentBoxPayload> nestedBox =
            PageXmlCodec.DecodeBox(parentElement.ToString(SaveOptions.DisableFormatting), parent);
        Assert.True(nestedBox.IsFailure);
        parentElement.Elements("box").Remove();
        Result<DocumentBoxPayload> decodedParent =
            PageXmlCodec.DecodeBox(parentElement.ToString(SaveOptions.DisableFormatting), parent);
        Assert.True(decodedParent.IsSuccess);
        Assert.Null(Assert.IsType<MediaBoxPayload>(decodedParent.Value).Description);

        string editedXml = PageXmlCodec.EncodePage(
            documentId,
            3,
            revision,
            boxes,
            new Dictionary<DocumentBoxId, string> { [footnoteId] = "Translated <note>" });
        Result<PageXmlDocument> decoded = PageXmlCodec.DecodePage(editedXml, documentId, 3, revision, boxes);

        Assert.True(decoded.IsSuccess);
        Assert.Equal("Translated <note>",
            Assert.IsType<TextBoxPayload>(decoded.Value.TranslatedPayloads[footnoteId]).Markdown);
        Assert.Equal(0, decoded.Value.TranslationVersion);
    }

    [Fact]
    public void Decode_rejects_readonly_attribute_changes_and_external_entities()
    {
        DocumentInstanceId documentId = DocumentInstanceId.New();
        DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
        DocumentBox box = Box(DocumentBoxId.New(), null, DocumentBoxType.Text, new TextBoxPayload("Source"));
        string xml = PageXmlCodec.EncodePage(documentId, 1, revision, [box]);
        string changed = xml.Replace("type=\"text\"", "type=\"code\"", StringComparison.Ordinal);
        string dtd = "<!DOCTYPE page [<!ENTITY x SYSTEM 'file:///c:/Windows/win.ini'>]>" + xml;

        Assert.True(PageXmlCodec.DecodePage(changed, documentId, 1, revision, [box]).IsFailure);
        Assert.True(PageXmlCodec.DecodePage(dtd, documentId, 1, revision, [box]).IsFailure);
    }

    [Fact]
    public void Decode_rejects_translation_of_a_logical_page_even_without_children()
    {
        DocumentInstanceId documentId = DocumentInstanceId.New();
        DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
        DocumentBox logicalPage = Box(
            DocumentBoxId.New(), null, DocumentBoxType.LogicalPage, new TextBoxPayload("logical page content"));
        XDocument edited = XDocument.Parse(PageXmlCodec.EncodePage(documentId, 1, revision, [logicalPage]));
        edited.Root!.Element("box")!.SetAttributeValue("translated", "true");

        Result<PageXmlDocument> result = PageXmlCodec.DecodePage(
            edited.ToString(SaveOptions.DisableFormatting), documentId, 1, revision, [logicalPage]);

        Assert.True(result.IsFailure);
    }

    [Fact]
    public void Decode_box_rejects_a_malformed_continues_from_page_hint()
    {
        DocumentInstanceId documentId = DocumentInstanceId.New();
        DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
        DocumentBoxId headId = DocumentBoxId.New();
        DocumentBoxId followerId = DocumentBoxId.New();
        DocumentBox head = Box(headId, null, DocumentBoxType.Text, new TextBoxPayload("First."))
            with
            {
                NextSiblingBoxId = followerId
            };
        DocumentBox follower = Box(followerId, null, DocumentBoxType.Text, new TextBoxPayload("Second."))
            with
            {
                ContinuesFromBoxId = headId
            };
        DocumentBox[] boxes = [head, follower];
        string xml = PageXmlCodec.EncodePage(documentId, 1, revision, boxes,
            continuationSourcePages: new Dictionary<DocumentBoxId, int> { [headId] = 1 });
        XDocument document = XDocument.Parse(xml);
        XElement followerElement = document.Root!.Elements("box")
            .Single(element => element.Attribute("continues_from") is not null);

        // box 级解码与页级解码共享提示的形式校验：必须是正整数页码。
        followerElement.SetAttributeValue("continues_from_page", "0");
        Assert.True(PageXmlCodec.DecodeBox(
            followerElement.ToString(SaveOptions.DisableFormatting), follower).IsFailure);
        followerElement.SetAttributeValue("continues_from_page", "abc");
        Assert.True(PageXmlCodec.DecodeBox(
            followerElement.ToString(SaveOptions.DisableFormatting), follower).IsFailure);
        // 合法的正整数提示在 box 级被接受；它与源框实际页码是否一致由页级解码校验。
        followerElement.SetAttributeValue("continues_from_page", "2");
        Assert.True(PageXmlCodec.DecodeBox(
            followerElement.ToString(SaveOptions.DisableFormatting), follower).IsSuccess);
        // 页级解码：源框在本页时，提示必须等于本页页码。
        Assert.True(PageXmlCodec.DecodePage(
            document.ToString(SaveOptions.DisableFormatting), documentId, 1, revision, boxes).IsFailure);
    }

    private static DocumentBox Box(
        DocumentBoxId id,
        DocumentBoxId? parent,
        string type,
        DocumentBoxPayload payload,
        bool suppressed = false)
    {
        DocumentInstanceId documentId = new(Guid.Empty);
        PageId pageId = new(Guid.Empty);
        return new DocumentBox(
            new DocumentTreeRevisionId(Guid.Empty), id, documentId, pageId, parent, null,
            type, null, new NormalizedBBox(0, 0, 0.2, 0.2), payload, null, null, null, suppressed);
    }
}
