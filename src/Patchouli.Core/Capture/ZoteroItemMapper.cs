using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Results;

namespace Patchouli.Core.Capture;

/// <summary>A Zotero item mapped to a create request plus the capture provenance payload and reported decisions.</summary>
public sealed record ZoteroMappedItem(
    string? SourceKey,
    string ZoteroItemType,
    CreateItemRequest Request,
    string ProvenanceJson,
    IReadOnlyList<WebCaptureWarning> Warnings);

/// <summary>
/// Pure mapping from Zotero Connector translator item JSON to a Patchouli
/// <see cref="CreateItemRequest"/> (issue #59 "数据映射"). Item types, base fields, CSL
/// variables and creator roles follow <see cref="ZoteroSchema"/> (schema v45). Every field
/// without a Patchouli column, every creator without a Patchouli role, the Zotero
/// <c>citationKey</c> and any unknown scalar field are kept in the capture provenance payload
/// and reported as a warning.
/// </summary>
public static partial class ZoteroItemMapper
{
    public const string ProvenanceSchema = "patchouli.capture.zotero-item/1";
    public const int MaxSourceKeyLength = 64;

    public const string WarningUnmappedField = "unmapped_field";
    public const string WarningUnknownField = "unknown_field";
    public const string WarningFieldNotInType = "field_not_in_item_type";
    public const string WarningUnmappedCreator = "unmapped_creator_role";
    public const string WarningCreatorTypeDefaulted = "creator_type_defaulted";
    public const string WarningCitationKey = "citation_key_not_authoritative";
    public const string WarningChildNotes = "child_notes_in_provenance";
    public const string WarningRelations = "relations_not_imported";
    public const string WarningFieldConflict = "field_conflict";

    // Keys of translator item JSON that are structure, not bibliographic fields.
    private static readonly HashSet<string> StructuralKeys = new(StringComparer.Ordinal)
    {
        "itemType", "id", "itemID", "key", "version", "creators", "tags", "attachments", "notes",
        "seeAlso", "relations", "collections", "parentItem", "complete"
    };

    // Base field → Patchouli column. Values with no entry here go to provenance.
    private static readonly Dictionary<string, Func<CreateItemRequest, string, CreateItemRequest>> TextColumns =
        new(StringComparer.Ordinal)
        {
            ["title"] = static (r, v) => r with { Title = v },
            ["shortTitle"] = static (r, v) => r with { TitleShort = v },
            ["abstractNote"] = static (r, v) => r with { AbstractText = v },
            ["publicationTitle"] = static (r, v) => r with { PublicationTitle = v },
            ["reporter"] = static (r, v) => r with { PublicationTitle = v },
            ["code"] = static (r, v) => r with { PublicationTitle = v },
            ["journalAbbreviation"] = static (r, v) => r with { ContainerTitleShort = v },
            ["series"] = static (r, v) => r with { CollectionTitle = v },
            ["seriesTitle"] = static (r, v) => r with { CollectionTitle = v },
            ["publisher"] = static (r, v) => r with { Publisher = v },
            ["place"] = static (r, v) => r with { Place = v },
            ["edition"] = static (r, v) => r with { Edition = v },
            ["type"] = static (r, v) => r with { Genre = v },
            ["programmingLanguage"] = static (r, v) => r with { Genre = v },
            ["number"] = static (r, v) => r with { Number = v },
            ["session"] = static (r, v) => r with { ChapterNumber = v },
            ["volume"] = static (r, v) => r with { Volume = v },
            ["codeNumber"] = static (r, v) => r with { Volume = v },
            ["versionNumber"] = static (r, v) => r with { Version = v },
            ["issue"] = static (r, v) => r with { Issue = v },
            ["priorityNumbers"] = static (r, v) => r with { Issue = v },
            ["pages"] = static (r, v) => r with { Pages = v },
            ["language"] = static (r, v) => r with { Language = v },
            ["status"] = static (r, v) => r with { Status = v },
            ["extra"] = static (r, v) => r with { Note = v }
        };

    // Columns shared by several base fields; the first one present wins, later ones stay in provenance.
    private static readonly Dictionary<string, string> ColumnGroup = new(StringComparer.Ordinal)
    {
        ["publicationTitle"] = "container-title",
        ["reporter"] = "container-title",
        ["code"] = "container-title",
        ["series"] = "collection-title",
        ["seriesTitle"] = "collection-title",
        ["type"] = "genre",
        ["programmingLanguage"] = "genre",
        ["volume"] = "volume",
        ["codeNumber"] = "volume",
        ["issue"] = "issue",
        ["priorityNumbers"] = "issue"
    };

    private static readonly Dictionary<string, string> IdentifierSchemes = new(StringComparer.Ordinal)
    {
        ["DOI"] = BuiltInIdentifierSchemes.DOI,
        ["ISBN"] = BuiltInIdentifierSchemes.ISBN,
        ["ISSN"] = BuiltInIdentifierSchemes.ISSN,
        ["PMID"] = BuiltInIdentifierSchemes.Pmid,
        ["PMCID"] = BuiltInIdentifierSchemes.Pmcid,
        ["url"] = BuiltInIdentifierSchemes.URL,
        ["callNumber"] = BuiltInIdentifierSchemes.CallNumber
    };

    /// <summary>Maps one translator item. Failures carry a <see cref="WebCaptureErrorCodes"/> code.</summary>
    public static Result<ZoteroMappedItem> Map(JsonElement item, DateTimeOffset now)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, null, "Each item must be a JSON object.");
        }

        if (!TryReadString(item, "itemType", out string? itemType) || string.IsNullOrWhiteSpace(itemType))
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, "itemType", "Item type is required.");
        }

        itemType = itemType.Trim();
        if (ZoteroSchema.NonRegularItemTypes.Contains(itemType))
        {
            return Fail(WebCaptureErrorCodes.UnsupportedPayload, "itemType",
                $"Top-level '{itemType}' items are not supported; only bibliographic items can be saved.");
        }

        if (!ZoteroSchema.ItemTypes.TryGetValue(itemType, out ZoteroItemTypeDefinition? definition))
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, "itemType", $"Unsupported Zotero item type '{itemType}'.");
        }

        string? sourceKey = null;
        if (item.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind != JsonValueKind.Null)
        {
            if (idElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idElement.GetString()) ||
                idElement.GetString()!.Length > MaxSourceKeyLength)
            {
                return Fail(WebCaptureErrorCodes.InvalidItem, "id",
                    $"Item id must be a non-empty string of at most {MaxSourceKeyLength} characters.");
            }

            sourceKey = idElement.GetString();
        }

        if (item.TryGetProperty("attachments", out JsonElement attachments) &&
            attachments.ValueKind != JsonValueKind.Null)
        {
            if (attachments.ValueKind != JsonValueKind.Array)
            {
                return Fail(WebCaptureErrorCodes.InvalidItem, "attachments", "'attachments' must be an array.");
            }

            if (attachments.GetArrayLength() > 0)
            {
                return Fail(WebCaptureErrorCodes.UnsupportedPayload, "attachments",
                    "Inline attachments are not supported.");
            }
        }

        item.TryGetProperty("notes", out JsonElement notes);
        if (notes.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array))
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, "notes", "'notes' must be an array.");
        }

        if (notes.ValueKind == JsonValueKind.Array && notes.EnumerateArray().Any(note =>
                note.ValueKind != JsonValueKind.Object || !TryReadString(note, "note", out _) ||
                note.EnumerateObject().Any(field => field.Name != "note")))
        {
            return Fail(WebCaptureErrorCodes.UnsupportedPayload, "notes",
                "Only translator notes containing a single note string are supported.");
        }

        if (item.TryGetProperty("parentItem", out JsonElement parent) && parent.ValueKind is not JsonValueKind.Null
                and not JsonValueKind.False)
        {
            return Fail(WebCaptureErrorCodes.UnsupportedPayload, "parentItem", "Child items are not supported.");
        }

        List<WebCaptureWarning> warnings = new();
        JsonObject unmappedFields = new();
        Dictionary<string, (string Field, string Value)> baseValues = new(StringComparer.Ordinal);

        foreach (JsonProperty property in item.EnumerateObject())
        {
            string name = property.Name;
            if (StructuralKeys.Contains(name))
            {
                continue;
            }

            if (!TryReadScalar(property.Value, out string? value))
            {
                return Fail(WebCaptureErrorCodes.UnsupportedPayload, name,
                    $"Field '{name}' has an unsupported structured value.");
            }

            if (value is null)
            {
                continue;
            }

            string? baseField = ResolveBaseField(definition, name);
            if (baseField is null)
            {
                unmappedFields[name] = value;
                warnings.Add(ZoteroSchema.AllFields.Contains(name)
                    ? new WebCaptureWarning(WarningFieldNotInType, name,
                        $"Field '{name}' is not defined for '{itemType}' and was kept in capture provenance.")
                    : new WebCaptureWarning(WarningUnknownField, name,
                        $"Unknown field '{name}' was kept in capture provenance."));
                continue;
            }

            if (baseValues.TryGetValue(baseField, out (string Field, string Value) existing))
            {
                if (!string.Equals(existing.Value, value, StringComparison.Ordinal))
                {
                    return Fail(WebCaptureErrorCodes.InvalidItem, name,
                        $"Fields '{existing.Field}' and '{name}' carry conflicting values.");
                }

                continue;
            }

            baseValues[baseField] = (name, value);
        }

        if (!baseValues.TryGetValue("title", out (string Field, string Value) title) ||
            string.IsNullOrWhiteSpace(title.Value))
        {
            return Fail(WebCaptureErrorCodes.TitleRequired, "title", "Item title is required.");
        }

        CreateItemRequest request = new(definition.CslType, title.Value);
        List<ItemDateInput> dates = new();
        List<ItemIdentifierInput> identifiers = new();
        HashSet<string> filledGroups = new(StringComparer.Ordinal);
        string? citationKey = null;

        foreach ((string baseField, (string field, string value)) in baseValues)
        {
            if (baseField == "title")
            {
                continue;
            }

            if (baseField == "citationKey")
            {
                citationKey = value;
                warnings.Add(new WebCaptureWarning(WarningCitationKey, field,
                    "The Zotero citation key was kept in capture provenance; Patchouli generates its own key."));
                continue;
            }

            if (ZoteroSchema.CslDateByField.TryGetValue(baseField, out string? dateRole))
            {
                dates.Add(MapDate(dateRole, value, now));
                continue;
            }

            if (IdentifierSchemes.TryGetValue(baseField, out string? scheme))
            {
                identifiers.AddRange(SplitIdentifier(baseField, value)
                    .Select(identifier => new ItemIdentifierInput(scheme, identifier)));
                continue;
            }

            if (TextColumns.TryGetValue(baseField, out Func<CreateItemRequest, string, CreateItemRequest>? apply))
            {
                if (ColumnGroup.TryGetValue(baseField, out string? group) && !filledGroups.Add(group))
                {
                    unmappedFields[field] = value;
                    warnings.Add(new WebCaptureWarning(WarningFieldConflict, field,
                        $"Field '{field}' shares its Patchouli field with another value and was kept in capture provenance."));
                    continue;
                }

                request = apply(request, value);
                continue;
            }

            unmappedFields[field] = value;
            warnings.Add(new WebCaptureWarning(WarningUnmappedField, field,
                $"Field '{field}' has no Patchouli field and was kept in capture provenance."));
        }

        Result<(List<ItemCreatorInput> Creators, JsonArray Unmapped)> creators =
            MapCreators(item, definition, warnings);
        if (creators.IsFailure)
        {
            return Result<ZoteroMappedItem>.Failure(creators.ErrorCode!, creators.ErrorMessage!,
                details: creators.Details);
        }

        Result<IReadOnlyList<string>> tags = MapTags(item);
        if (tags.IsFailure)
        {
            return Result<ZoteroMappedItem>.Failure(tags.ErrorCode!, tags.ErrorMessage!, details: tags.Details);
        }

        JsonObject relations = new();
        foreach (string relationKey in new[] { "seeAlso", "relations" })
        {
            if (item.TryGetProperty(relationKey, out JsonElement relation) && !IsEmptyStructure(relation))
            {
                relations[relationKey] = JsonNode.Parse(relation.GetRawText());
                warnings.Add(new WebCaptureWarning(WarningRelations, relationKey,
                    $"'{relationKey}' was kept in capture provenance; item relations are not imported."));
            }
        }

        request = request with
        {
            Creators = creators.Value.Creators,
            Dates = dates,
            Identifiers = identifiers,
            TagsJson = JsonSerializer.Serialize(tags.Value)
        };

        JsonObject provenance = new()
        {
            ["schema"] = ProvenanceSchema,
            ["zoteroSchemaVersion"] = ZoteroSchema.SchemaVersion,
            ["itemType"] = itemType,
            ["sourceKey"] = sourceKey,
            ["citationKey"] = citationKey,
            ["unmappedFields"] = unmappedFields,
            ["unmappedCreators"] = creators.Value.Unmapped
        };
        if (!IsEmptyStructure(notes))
        {
            provenance["notes"] = JsonNode.Parse(notes.GetRawText());
            warnings.Add(new WebCaptureWarning(WarningChildNotes, "notes",
                "Translator child notes were retained only in capture provenance."));
        }

        if (relations.Count > 0)
        {
            provenance["relations"] = relations;
        }

        return Result<ZoteroMappedItem>.Success(new ZoteroMappedItem(sourceKey, itemType, request,
            provenance.ToJsonString(), warnings));
    }

    /// <summary>
    /// Resolves the key to the base field it fills for this type: a type-specific field maps to
    /// its base field; a base field name is accepted when the type defines a field based on it.
    /// Returns <see langword="null"/> when the type does not define the field.
    /// </summary>
    private static string? ResolveBaseField(ZoteroItemTypeDefinition definition, string name)
    {
        if (definition.Fields.TryGetValue(name, out string? baseField))
        {
            return baseField ?? name;
        }

        return definition.Fields.Values.Any(value => string.Equals(value, name, StringComparison.Ordinal))
            ? name
            : null;
    }

    private static Result<(List<ItemCreatorInput>, JsonArray)> MapCreators(JsonElement item,
        ZoteroItemTypeDefinition definition, List<WebCaptureWarning> warnings)
    {
        List<ItemCreatorInput> creators = new();
        JsonArray unmapped = new();
        if (!item.TryGetProperty("creators", out JsonElement array) || array.ValueKind == JsonValueKind.Null)
        {
            return Result<(List<ItemCreatorInput>, JsonArray)>.Success((creators, unmapped));
        }

        if (array.ValueKind != JsonValueKind.Array)
        {
            return CreatorFailure("'creators' must be an array.");
        }

        foreach (JsonElement creator in array.EnumerateArray())
        {
            if (creator.ValueKind != JsonValueKind.Object)
            {
                return CreatorFailure("Each creator must be an object.");
            }

            if (!TryReadOptionalString(creator, "lastName", out string? lastName) ||
                !TryReadOptionalString(creator, "firstName", out string? firstName) ||
                !TryReadOptionalString(creator, "name", out string? fullName) ||
                !TryReadOptionalString(creator, "creatorType", out string? creatorType))
            {
                return CreatorFailure("Creator names and creatorType must be strings.");
            }

            bool singleField = creator.TryGetProperty("fieldMode", out JsonElement mode) &&
                               mode.ValueKind == JsonValueKind.Number && mode.TryGetInt32(out int fieldMode) &&
                               fieldMode == 1;
            string? literal = fullName ?? (singleField ? lastName : null);
            string? family = literal is null ? lastName : null;
            string? given = literal is null ? firstName : null;
            if (literal is null && family is null && given is null)
            {
                return CreatorFailure("A creator has no name.");
            }

            if (creatorType is null)
            {
                creatorType = definition.PrimaryCreatorType;
                warnings.Add(new WebCaptureWarning(WarningCreatorTypeDefaulted, "creators",
                    $"A creator without creatorType was recorded as the primary creator type '{creatorType}'."));
            }

            string? role = ZoteroSchema.AllCreatorTypes.Contains(creatorType)
                ? ZoteroSchema.ResolveCreatorRole(definition, creatorType)
                : null;
            if (role is null)
            {
                unmapped.Add(JsonNode.Parse(creator.GetRawText()));
                warnings.Add(new WebCaptureWarning(WarningUnmappedCreator, "creators",
                    $"Creator role '{creatorType}' has no Patchouli role and was kept in capture provenance."));
                continue;
            }

            creators.Add(new ItemCreatorInput(role, family, given, literal));
        }

        return Result<(List<ItemCreatorInput>, JsonArray)>.Success((creators, unmapped));

        static Result<(List<ItemCreatorInput>, JsonArray)> CreatorFailure(string message)
        {
            return Result<(List<ItemCreatorInput>, JsonArray)>.Failure(WebCaptureErrorCodes.InvalidItem, message,
                details: new WebCaptureFailureDetails(null, "creators"));
        }
    }

    private static Result<IReadOnlyList<string>> MapTags(JsonElement item)
    {
        if (!item.TryGetProperty("tags", out JsonElement array) || array.ValueKind == JsonValueKind.Null)
        {
            return Result<IReadOnlyList<string>>.Success([]);
        }

        if (array.ValueKind != JsonValueKind.Array)
        {
            return TagFailure();
        }

        List<string?> tags = new();
        foreach (JsonElement tag in array.EnumerateArray())
        {
            switch (tag.ValueKind)
            {
                case JsonValueKind.String:
                    tags.Add(tag.GetString());
                    break;
                // The Zotero automatic-tag marker ("type": 1) is not persisted.
                case JsonValueKind.Object when tag.TryGetProperty("tag", out JsonElement value) &&
                                               value.ValueKind == JsonValueKind.String:
                    tags.Add(value.GetString());
                    break;
                default:
                    return TagFailure();
            }
        }

        return Result<IReadOnlyList<string>>.Success(TagNormalizer.NormalizeMany(tags));

        static Result<IReadOnlyList<string>> TagFailure()
        {
            return Result<IReadOnlyList<string>>.Failure(WebCaptureErrorCodes.InvalidItem,
                "Tags must be an array of strings or {tag} objects.",
                details: new WebCaptureFailureDetails(null, "tags"));
        }
    }

    /// <summary>
    /// ISO-like dates ("2024", "2024-03", "2024-03-05", optionally followed by a time) become
    /// CSL date-parts; anything else is kept verbatim as a literal. <c>CURRENT_TIMESTAMP</c>
    /// (the translator placeholder for accessDate) resolves to the capture time.
    /// </summary>
    public static ItemDateInput MapDate(string role, string value, DateTimeOffset now)
    {
        string trimmed = value.Trim();
        if (string.Equals(trimmed, "CURRENT_TIMESTAMP", StringComparison.Ordinal))
        {
            DateTimeOffset utc = now.ToUniversalTime();
            return new ItemDateInput(role, JsonSerializer.Serialize(new[] { new[] { utc.Year, utc.Month, utc.Day } }));
        }

        Match match = IsoDate().Match(trimmed);
        if (!match.Success)
        {
            return new ItemDateInput(role, Literal: trimmed);
        }

        List<int> parts = [int.Parse(match.Groups["y"].Value, CultureInfo.InvariantCulture)];
        if (match.Groups["m"].Success)
        {
            int month = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
            if (month is < 1 or > 12)
            {
                return new ItemDateInput(role, Literal: trimmed);
            }

            parts.Add(month);
            if (match.Groups["d"].Success)
            {
                int day = int.Parse(match.Groups["d"].Value, CultureInfo.InvariantCulture);
                if (day < 1 || day > DateTime.DaysInMonth(Math.Clamp(parts[0], 1, 9999), month))
                {
                    return new ItemDateInput(role, Literal: trimmed);
                }

                parts.Add(day);
            }
        }

        return new ItemDateInput(role, JsonSerializer.Serialize(new[] { parts }));
    }

    private static IEnumerable<string> SplitIdentifier(string field, string value)
    {
        // Zotero stores several ISBNs/ISSNs in one field separated by spaces or commas.
        return field is "ISBN" or "ISSN"
            ? value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
            : [value.Trim()];
    }

    private static bool TryReadScalar(JsonElement element, out string? value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                value = null;
                return true;
            case JsonValueKind.String:
                string text = element.GetString()!;
                value = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                return true;
            case JsonValueKind.Number:
                value = element.GetRawText();
                return true;
            default:
                value = null;
                return false;
        }
    }

    private static bool TryReadString(JsonElement element, string name, out string? value)
    {
        value = element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return value is not null;
    }

    private static bool TryReadOptionalString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out JsonElement property) || property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = string.IsNullOrWhiteSpace(property.GetString()) ? null : property.GetString()!.Trim();
        return true;
    }

    private static bool IsEmptyStructure(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => true,
            JsonValueKind.Array => element.GetArrayLength() == 0,
            JsonValueKind.Object => !element.EnumerateObject().Any(),
            _ => false
        };
    }

    private static Result<ZoteroMappedItem> Fail(string code, string? field, string message)
    {
        return Result<ZoteroMappedItem>.Failure(code, message, details: new WebCaptureFailureDetails(null, field));
    }

    [GeneratedRegex(
        @"^(?<y>\d{4})(?:[-/](?<m>\d{1,2})(?:[-/](?<d>\d{1,2}))?)?(?:[ T]\d{1,2}:\d{2}(?::\d{2})?(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();
}
