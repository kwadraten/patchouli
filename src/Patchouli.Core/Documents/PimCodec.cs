using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Patchouli.Core.Results;

namespace Patchouli.Core.Documents;

public static class PimCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        AllowOutOfOrderMetadataProperties = true
    };

    public static string Serialize(PimPayload payload)
    {
        if (!PimContent.IsValid(payload))
        {
            throw new JsonException("Invalid PIM content.");
        }

        return JsonSerializer.Serialize(payload, payload.GetType(), Options);
    }

    public static PimPayload Deserialize(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("contentFormat", out JsonElement format) || format.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("contentFormatVersion", out JsonElement version) ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out int number) || number != 1)
        {
            throw new JsonException("Unsupported PIM version.");
        }

        PimPayload? payload = format.GetString() switch
        {
            "pim" => root.Deserialize<PimTextPayload>(Options),
            "pim-list" => root.Deserialize<PimListPayload>(Options),
            _ => null
        };
        return payload is not null && PimContent.IsValid(payload)
            ? payload
            : throw new JsonException("Invalid PIM payload.");
    }

    public static XElement Encode(PimPayload payload)
    {
        JsonObject root = JsonSerializer.SerializeToNode(payload, payload.GetType(), Options)!.AsObject();
        root.Remove("annotations");
        root.Remove("contentFormat");
        root.Remove("contentFormatVersion");
        XElement element = new("payload", new XAttribute("format", payload.ContentFormat + "-v1"));
        WriteFields(element, root);
        return element;
    }

    private static void WriteFields(XElement parent, JsonObject fields)
    {
        foreach ((string name, JsonNode? value) in fields)
        {
            if (name == "node" || value is null)
            {
                continue;
            }

            if (value is JsonArray children)
            {
                foreach (JsonNode? child in children)
                {
                    if (child is JsonArray line)
                    {
                        XElement row = new("line");
                        foreach (JsonNode? part in line)
                        {
                            row.Add(WriteNode(part!.AsObject()));
                        }

                        parent.Add(row);
                    }
                    else
                    {
                        parent.Add(WriteNode(child!.AsObject()));
                    }
                }
            }
            else if (name == "t")
            {
                parent.Add(new XText(value.GetValue<string>()));
            }
            else
            {
                parent.SetAttributeValue(name, value.GetValueKind() == JsonValueKind.String
                    ? value.GetValue<string>()
                    : value.ToJsonString());
            }
        }
    }

    private static XElement WriteNode(JsonObject node)
    {
        XElement element = new(node["node"]?.GetValue<string>() ?? "item");
        WriteFields(element, node);
        return element;
    }

    public static Result<PimPayload> Decode(string xml, DocumentBoxPayload source, bool translation = false)
    {
        try
        {
            using StringReader input = new(xml);
            using XmlReader reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16 * 1024 * 1024
            });
            return Decode(XElement.Load(reader, LoadOptions.PreserveWhitespace), source, translation);
        }
        catch (XmlException exception)
        {
            return Invalid(exception.Message);
        }
    }

    public static Result<PimPayload> Decode(XElement element, DocumentBoxPayload source, bool translation)
    {
        try
        {
            bool list = source is PimListPayload or ListBoxPayload;
            string format = list ? "pim-list" : "pim";
            if (element.Name != "payload" || (string?)element.Attribute("format") != format + "-v1" ||
                source is not (PimPayload or TextBoxPayload or AlgorithmBoxPayload or ListBoxPayload) ||
                (translation && source is not PimPayload))
            {
                return Invalid("PIM payload format does not match the source.");
            }

            JsonObject root = ReadFields(element, 0);
            root.Add("contentFormat", format);
            root.Add("contentFormatVersion", 1);
            if (list)
            {
                PimListPayload? prior = source as PimListPayload;
                root.TryAdd("ordered", null);
                root.TryAdd("start", null);
                int next = prior?.NextSeq ?? 1;
                HashSet<string> known = prior?.Items.Select(item => item.ItemId).ToHashSet() ?? [];
                if (root["nextSeq"]?.GetValue<int>() != next)
                {
                    return Invalid("The list sequence counter is read-only.");
                }

                foreach (JsonNode? item in root["items"]!.AsArray())
                {
                    item!.AsObject().TryAdd("marker", null);
                    if (item["itemId"] is { } id)
                    {
                        if (!known.Remove(id.GetValue<string>()))
                        {
                            return Invalid("Unknown or duplicate list item id.");
                        }
                    }
                    else
                    {
                        item["itemId"] = "i" + next.ToString(CultureInfo.InvariantCulture);
                        next = checked(next + 1);
                    }
                }

                root["nextSeq"] = next;
            }

            PimPayload candidate = Deserialize(JsonSerializer.SerializeToElement(root));
            XElement canonical = Encode(candidate);
            XElement? original = source is PimPayload priorPayload ? Encode(priorPayload) : null;
            if (!OpaqueNodes(canonical).SequenceEqual(OpaqueNodes(original), XNode.EqualityComparer))
            {
                return Invalid("Opaque fragments are read-only.");
            }

            if (translation && !SameStructure(original!, canonical))
            {
                return Invalid("Only PIM text nodes can change in a translation.");
            }

            return Result<PimPayload>.Success(candidate with { Annotations = source.Annotations });
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException
                                              or OverflowException or FormatException)
        {
            return Invalid(exception.Message);
        }
    }

    public static bool CanReplace(DocumentBoxPayload? source, DocumentBoxPayload replacement)
    {
        if (source is not PimPayload original)
        {
            return true;
        }

        if (replacement is not PimPayload candidate || candidate.GetType() != original.GetType() ||
            !PimContent.IsValid(candidate) ||
            !OpaqueNodes(Encode(original)).SequenceEqual(OpaqueNodes(Encode(candidate)), XNode.EqualityComparer))
        {
            return false;
        }

        if (original is not PimListPayload prior || candidate is not PimListPayload list)
        {
            return true;
        }

        HashSet<string> known = prior.Items.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
        int next = prior.NextSeq;
        foreach (PimListItem item in list.Items)
        {
            if (known.Contains(item.ItemId))
            {
                continue;
            }

            if (item.ItemId != "i" + next.ToString(CultureInfo.InvariantCulture))
            {
                return false;
            }

            next++;
        }

        return next == list.NextSeq;
    }

    public static bool PreservesOpaqueFragments(IEnumerable<DocumentBoxPayload?> sources,
        IEnumerable<DocumentBoxPayload> replacements)
    {
        static IEnumerable<XElement> Fragments(IEnumerable<DocumentBoxPayload?> payloads)
        {
            return payloads.OfType<PimPayload>().SelectMany(payload => OpaqueNodes(Encode(payload)));
        }

        return Fragments(sources).SequenceEqual(Fragments(replacements), XNode.EqualityComparer);
    }

    private static IEnumerable<XElement> OpaqueNodes(XElement? element)
    {
        return element?.Descendants().Where(child => child.Name == "opaqueBlock" || child.Name == "opaqueInline") ?? [];
    }

    private static IEnumerable<XElement> EditableText(XElement projection)
    {
        return projection.Descendants("text").Where(text => !string.IsNullOrWhiteSpace(text.Value) &&
                                                            !text.Ancestors().Any(parent =>
                                                                parent.Name == "warichu" ||
                                                                parent.Name == "noteBlock"));
    }

    public static string[] TranslationLeaves(PimPayload source)
    {
        return EditableText(Encode(source)).Select(text => text.Value).ToArray();
    }

    public static PimPayload? RealignTranslation(PimPayload current, PimPayload translated)
    {
        XElement projection = Encode(current);
        XElement[] targets = projection.Elements().Where(block => block.Name != "noteBlock").ToArray();
        XElement[] previous = Encode(translated).Elements().Where(block => block.Name != "noteBlock").ToArray();
        if (targets.Length != previous.Length)
        {
            return null;
        }

        foreach ((XElement target, XElement prior) in targets.Zip(previous))
        {
            if (target.Name != prior.Name || (string?)target.Attribute("itemId") != (string?)prior.Attribute("itemId"))
            {
                return null;
            }

            List<List<XElement>> runs = TextRuns(target);
            List<List<XElement>> priorRuns = TextRuns(prior);
            if (runs.Count != priorRuns.Count)
            {
                return null;
            }

            foreach ((List<XElement> leaves, List<XElement> priorLeaves) in runs.Zip(priorRuns))
            {
                if (leaves.Count == priorLeaves.Count)
                {
                    foreach ((XElement leaf, XElement oldLeaf) in leaves.Zip(priorLeaves))
                    {
                        leaf.Value = oldLeaf.Value;
                    }

                    continue;
                }

                // Reflow only across physical line breaks, never through a different inline range.
                string text = string.Concat(priorLeaves.Select(leaf => leaf.Value));
                int[] starts = StringInfo.ParseCombiningCharacters(text);
                if (starts.Length < leaves.Count)
                {
                    return null;
                }

                int start = 0;
                for (int index = 0; index < leaves.Count; index++)
                {
                    int end = index + 1 == leaves.Count
                        ? text.Length
                        : starts[(int)((long)(index + 1) * starts.Length / leaves.Count)];
                    leaves[index].Value = text[start..end];
                    start = end;
                }
            }
        }

        Result<PimPayload> result = Decode(projection, current, true);
        return result.IsSuccess ? result.Value : null;
    }

    private static List<List<XElement>> TextRuns(XElement block)
    {
        List<List<XElement>> runs = [];
        XElement? previous = null;
        foreach (XElement text in EditableText(block))
        {
            if (previous is null || text.PreviousNode is not XElement line || line.Name != "lineBreak" ||
                (string?)line.Attribute("kind") != "physical" || line.PreviousNode != previous)
            {
                runs.Add([]);
            }

            runs[^1].Add(text);
            previous = text;
        }

        return runs;
    }

    public static PimPayload? WithTranslationLeaves(PimPayload source, string[] lines)
    {
        XElement projection = Encode(source);
        XElement[] leaves = EditableText(projection).ToArray();
        if (lines.Length == 0 || lines.Length != leaves.Length || lines.Any(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        for (int index = 0; index < leaves.Length; index++)
        {
            leaves[index].Value = lines[index];
        }

        Result<PimPayload> result = Decode(projection, source, true);
        return result.IsSuccess ? result.Value : null;
    }

    public static bool SameStructure(XElement source, XElement target)
    {
        source = new XElement(source);
        target = new XElement(target);
        foreach (XElement text in EditableText(source).Concat(EditableText(target)))
        {
            text.Value = "";
        }

        return XNode.DeepEquals(source, target);
    }

    private static JsonObject ReadFields(XElement element, int depth)
    {
        if (depth > 24 || element.Name.Namespace != XNamespace.None ||
            element.Nodes().Any(node => node is not (XText or XElement)) ||
            (element.Name != "text" && element.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value))))
        {
            throw new JsonException("Invalid PIM element or nesting depth.");
        }

        string name = element.Name.LocalName;
        JsonObject fields = [];
        if (depth > 0 && name != "item")
        {
            fields.Add("node", name);
        }

        foreach (XAttribute attr in element.Attributes())
        {
            string key = attr.Name.LocalName;
            if (attr.Name.Namespace != XNamespace.None || key is "node" or "annotations" or "t" ||
                (key == "format" && depth != 0))
            {
                throw new JsonException("Unsupported PIM attribute.");
            }

            if (key == "format")
            {
                continue;
            }

            JsonNode? value = key switch
            {
                "ordered" or "continuesPrevItem" => bool.Parse(attr.Value),
                "start" or "nextSeq" or "level" or "extent" or "version" =>
                    int.Parse(attr.Value, CultureInfo.InvariantCulture),
                "cert" => double.Parse(attr.Value, CultureInfo.InvariantCulture),
                _ => attr.Value
            };
            fields.Add(key, value);
        }

        if (name == "text")
        {
            if (element.HasElements)
            {
                throw new JsonException("PIM text must be literal.");
            }

            fields.Add("t", element.Value);
        }
        else if (element.HasElements || depth == 0)
        {
            string key = name switch
            {
                "payload" when depth == 0 => (string?)element.Attribute("format") == "pim-list-v1" ? "items" : "blocks",
                "item" => "content",
                "ruby" => "base",
                "warichu" => "lines",
                "damage" => "supplied",
                _ => "c"
            };
            JsonArray children = [];
            foreach (XElement child in element.Elements())
            {
                if (key == "lines")
                {
                    if (child.Name != "line" || child.HasAttributes)
                    {
                        throw new JsonException("Expected a warichu line.");
                    }

                    children.Add(ReadFields(child, depth + 1)["c"]?.DeepClone());
                    continue;
                }

                if (key == "items" != (child.Name == "item"))
                {
                    throw new JsonException("Invalid list item placement.");
                }

                children.Add(ReadFields(child, depth + 1));
            }

            fields.Add(key, children);
        }

        return fields;
    }

    private static Result<PimPayload> Invalid(string message)
    {
        return Result<PimPayload>.Failure(AppErrorCodes.ValidationFailed, message);
    }
}
