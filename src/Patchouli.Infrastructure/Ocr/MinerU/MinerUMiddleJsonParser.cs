using System.Text.Json;
using System.Text.Json.Nodes;
using Patchouli.Core.Documents;

namespace Patchouli.Infrastructure.Ocr.MinerU;

internal sealed class UnsupportedMiddleJsonSemanticsException(string message) : InvalidOperationException(message);

/// <summary>Adapts the shared Middle JSON 2.0 contract to the page-local import boundary.</summary>
internal static class MinerUMiddleJsonParser
{
    public static MinerUContentListDocument Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (String(root, "schema") != "docvortex.middle" || String(root, "schema_version") != "2.0")
        {
            throw new InvalidOperationException("Expected docvortex.middle schema version 2.0.");
        }

        JsonArray result = [];
        List<List<PimPayload?>> structured = [];
        int previousPage = -1;
        foreach (JsonElement page in root.GetProperty("pages").EnumerateArray())
        {
            int pageIndex = page.GetProperty("page_idx").GetInt32();
            if (pageIndex <= previousPage)
            {
                throw new InvalidOperationException("Middle JSON page indices must be unique and increasing.");
            }

            previousPage = pageIndex;
            JsonArray blocks = [];
            List<PimPayload?> payloads = [];
            structured.Add(payloads);
            int previousOrder = -1;
            foreach (JsonElement block in page.GetProperty("blocks").EnumerateArray())
            {
                int order = block.GetProperty("index").GetInt32();
                if (order <= previousOrder)
                {
                    throw new InvalidOperationException("Middle JSON block indices must be unique and increasing.");
                }

                previousOrder = order;
                blocks.Add(ConvertBlock(block, out PimPayload? payload));
                payloads.Add(payload);
            }

            // Keep empty pages and original source page numbers, including selected-page results.
            result.Add(new JsonObject
                { ["page_num"] = pageIndex + 1, ["width"] = 1000, ["height"] = 1000, ["blocks"] = blocks });
        }

        MinerUContentListDocument parsed =
            new MinerUContentListParser().Parse(new JsonObject { ["pages"] = result }.ToJsonString())
            ?? throw new InvalidOperationException("Middle JSON contains no readable pages.");
        // Middle JSON 2.0 是 v4 产物：continues_prev 显式标记是唯一接续来源，绝不走旧版空框推断。
        return parsed with
        {
            ContinuationSemantics = MinerUContinuationSemantics.Explicit,
            Pages = parsed.Pages.Select((page, pageIndex) => page with
            {
                Blocks = page.Blocks.Select((block, index) => block with
                {
                    Structured = structured[pageIndex][index]
                }).ToArray()
            }).ToArray()
        };
    }

    private static JsonObject ConvertBlock(JsonElement block, out PimPayload? payload)
    {
        payload = null;
        int linkSequence = 0;
        string type = String(block, "type") ?? throw new InvalidOperationException("Block type is required.");
        JsonElement content = block.GetProperty("content");
        string? subtype = String(block, "sub_type");
        if (type == "code" && (subtype is not ("code" or "algorithm") ||
                               (subtype == "code" && string.IsNullOrWhiteSpace(String(block, "guess_lang"))) ||
                               (subtype == "algorithm" && String(block, "guess_lang") is not null)))
        {
            throw new InvalidOperationException("Code subtype, body and language must agree.");
        }

        JsonObject item = new()
        {
            ["type"] = type,
            ["sub_type"] = subtype,
            ["bbox"] = BBox(block),
            ["level"] = block.TryGetProperty("level", out JsonElement level) ? level.GetInt32() : null
        };
        // v4 接续标记：后框以 continues_prev=true 声明自己延续阅读顺序中的前一个同类框；
        // 它不是前框 ID 指针，也不能按数组相邻位置猜测，由 mapper 按阅读顺序与类型约束解析。
        if (block.TryGetProperty("continues_prev", out JsonElement continuesPrev) &&
            continuesPrev.ValueKind == JsonValueKind.True)
        {
            item["continues_prev"] = true;
        }

        switch (type)
        {
            case "equation":
                item["latex"] = content.GetString() ?? string.Empty;
                break;
            case "image" or "table" or "chart" or "code":
            {
                string bodyType = type == "code" && subtype == "algorithm" ? "algorithm_body" : type + "_body";
                JsonElement[] bodies = content.EnumerateArray().Where(child => String(child, "type") == bodyType)
                    .ToArray();
                if (bodies.Length != 1)
                {
                    throw new InvalidOperationException($"{type} requires exactly one {bodyType}.");
                }

                JsonElement body = bodies[0].GetProperty("content");
                if (subtype == "algorithm" && RequiresPim(body))
                {
                    payload = new PimTextPayload([new PimParagraph(StructuredInlines(body, ref linkSequence))]);
                }

                string text = payload != null ? PimContent.BaseText(payload) :
                    body.ValueKind == JsonValueKind.String ? body.GetString() ?? string.Empty : Inlines(body);
                item[type == "table" ? "table_body" : "text"] = text;
                item["code_language"] = String(block, "guess_lang");
                JsonArray annotations = [];
                foreach (JsonElement child in content.EnumerateArray()
                             .Where(child => String(child, "type") != bodyType))
                {
                    string annotationType = String(child, "type") ?? string.Empty;
                    if (annotationType != type + "_caption" && annotationType != type + "_footnote")
                    {
                        throw new InvalidOperationException($"Unsupported {type} child '{annotationType}'.");
                    }

                    annotations.Add(new JsonObject
                        { ["type"] = annotationType, ["markdown"] = Inlines(child.GetProperty("content")) });
                }

                item["annotations"] = annotations;
                break;
            }
            case "list" or "index":
                payload = List(block);
                item["text"] = PimContent.Markdown(payload);
                break;
            default:
                if (RequiresPim(content) || type is "phonetic" or "ruby")
                {
                    IReadOnlyList<PimInline> nodes = StructuredInlines(content, ref linkSequence);
                    if (type is "phonetic" or "ruby")
                    {
                        nodes =
                        [
                            new PimRuby(nodes, String(block, "rt") ?? String(block, "reading") ??
                                throw new UnsupportedMiddleJsonSemanticsException("Missing block reading."))
                        ];
                        item["type"] = "text";
                    }

                    payload = new PimTextPayload([new PimParagraph(nodes)]);
                    item["text"] = PimContent.BaseText(payload);
                }
                else
                {
                    item["text"] = Inlines(content);
                }

                break;
        }

        return item;
    }

    private static JsonArray BBox(JsonElement block)
    {
        double[] values = block.GetProperty("bbox").EnumerateArray().Select(value => value.GetDouble()).ToArray();
        if (values.Length != 4 || values.Any(value => !double.IsFinite(value) || value is < 0 or > 1) ||
            values[2] <= values[0] || values[3] <= values[1])
        {
            throw new InvalidOperationException("Middle JSON requires a valid normalized block bbox.");
        }

        return new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value * 1000)).ToArray());
    }

    private static PimListPayload List(JsonElement block)
    {
        List<PimListItem> items = [];
        int linkSequence = 0;

        void Append(JsonElement children, int depth)
        {
            foreach (JsonElement child in children.EnumerateArray())
            {
                string? type = String(child, "type");
                JsonElement content = child.GetProperty("content");
                if (type is "list" or "index")
                {
                    Append(content, depth + 1);
                }
                else if (type is "text" or "ref_text" or "doc_title" or "paragraph_title")
                {
                    items.Add(new PimListItem($"i{items.Count + 1}",
                        child.TryGetProperty("level", out JsonElement level) ? level.GetInt32() : depth,
                        String(child, "markerText") ?? String(child, "marker"),
                        child.TryGetProperty("continuesPrevItem", out JsonElement partial) && partial.GetBoolean(),
                        StructuredInlines(content, ref linkSequence)));
                }
                else
                {
                    throw new InvalidOperationException($"Unsupported list child '{type}'.");
                }
            }
        }

        Append(block.GetProperty("content"), 0);
        return new PimListPayload(
            block.TryGetProperty("ordered", out JsonElement ordered) && ordered.ValueKind != JsonValueKind.Null
                ? ordered.GetBoolean()
                : null,
            block.TryGetProperty("start", out JsonElement start) && start.ValueKind != JsonValueKind.Null
                ? start.GetInt32()
                : null,
            String(block, "markerStyle") ?? "unknown", items.Count + 1, items);
    }

    private static bool RequiresPim(JsonElement spans)
    {
        return spans.ValueKind == JsonValueKind.Array && spans.EnumerateArray().Any(span =>
            String(span, "type") is "phonetic" or "ruby" or "underline" ||
            (span.TryGetProperty("styles", out JsonElement styles) &&
             styles.EnumerateArray().Any(style => style.GetString() == "underline")) ||
            (span.TryGetProperty("content", out JsonElement content) && RequiresPim(content)));
    }

    private static IReadOnlyList<PimInline> StructuredInlines(JsonElement spans, ref int linkSequence)
    {
        List<PimInline> nodes = [];
        foreach (JsonElement span in spans.EnumerateArray())
        {
            string? type = String(span, "type");
            JsonElement content = span.GetProperty("content");
            string? literal = content.ValueKind == JsonValueKind.String ? content.GetString() : null;
            if (literal == "")
            {
                continue;
            }

            IReadOnlyList<PimInline> children = literal is null
                ? StructuredInlines(content, ref linkSequence)
                : [new PimText(literal)];
            switch (type)
            {
                case "text":
                    if (span.TryGetProperty("styles", out JsonElement styles))
                    {
                        foreach (JsonElement style in styles.EnumerateArray())
                        {
                            string kind = style.GetString() switch
                            {
                                "bold" => "strong", "italic" or "emphasis" => "em", "strikethrough" => "strike",
                                "superscript" => "sup", "subscript" => "sub", "underline" => "underline",
                                _ => throw new UnsupportedMiddleJsonSemanticsException("Unknown inline style.")
                            };
                            children = [new PimMark(kind, children)];
                        }
                    }

                    nodes.AddRange(children);
                    break;
                case "underline":
                case "code_inline":
                    nodes.Add(new PimMark(type == "underline" ? type : "code", children));
                    break;
                case "ruby":
                case "phonetic":
                    string? reading = String(span, "rt") ?? String(span, "reading") ?? String(span, "phonetic");
                    if (string.IsNullOrEmpty(reading))
                    {
                        throw new UnsupportedMiddleJsonSemanticsException("Ruby requires an explicit reading.");
                    }

                    nodes.Add(new PimRuby(children, reading, String(span, "side") ?? "right",
                        String(span, "kind") ?? "furigana"));
                    break;
                case "hyperlink":
                    nodes.Add(new PimLink($"link{++linkSequence}", String(span, "url") ?? "", children));
                    break;
                case "equation_inline" when literal != null:
                    nodes.Add(new PimOpaqueInline("latex", 1, literal, literal));
                    break;
                default:
                    throw new UnsupportedMiddleJsonSemanticsException($"Unsupported inline type '{type}'.");
            }
        }

        return nodes;
    }

    internal static string Inlines(JsonElement spans)
    {
        if (spans.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Expected typed inline spans.");
        }

        return string.Concat(spans.EnumerateArray().Select(span =>
        {
            string type = String(span, "type") ?? string.Empty;
            JsonElement content = span.GetProperty("content");
            string text = content.ValueKind == JsonValueKind.Array
                ? Inlines(content)
                : content.GetString() ?? string.Empty;
            switch (type)
            {
                case "equation_inline": return "$" + text + "$";
                case "code_inline":
                {
                    string fence = new('`', Math.Max(1, text.Split('`').Length));
                    return fence + " " + text + " " + fence;
                }
                case "hyperlink":
                {
                    string url = String(span, "url") ?? string.Empty;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                        uri.Scheme is not ("http" or "https" or "mailto"))
                    {
                        return text;
                    }

                    return "[" + text + "](<" + url.Replace(">", "%3E", StringComparison.Ordinal) + ">)";
                }
                case "text":
                    text = EscapeText(text);
                    if (span.TryGetProperty("styles", out JsonElement styles))
                    {
                        foreach (JsonElement style in styles.EnumerateArray())
                        {
                            text = style.GetString() switch
                            {
                                "bold" => "**" + text + "**",
                                "italic" or "emphasis" => "*" + text + "*",
                                "strikethrough" => "~~" + text + "~~",
                                "superscript" => "^" + text + "^",
                                "subscript" => "~" + text + "~",
                                "underline" => throw new UnsupportedMiddleJsonSemanticsException(
                                    "Middle JSON underline text spans cannot be represented by the current safe " +
                                    "Markdown renderer; adoption was refused to avoid dropping the underline."),
                                _ => text
                            };
                        }
                    }

                    return text;
                default: throw new InvalidOperationException($"Unsupported inline type '{type}'.");
            }
        }));
    }

    private static string EscapeText(string text)
    {
        foreach (char character in "\\`*_{}[]$<>^~")
        {
            text = text.Replace(character.ToString(), "\\" + character, StringComparison.Ordinal);
        }

        return text;
    }

    private static string? String(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
