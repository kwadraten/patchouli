using System.Text.Json;
using System.Text.Json.Nodes;
using Patchouli.Core.Results;

namespace Patchouli.Core.Capture;

public static partial class ZoteroItemMapper
{
    /// <summary>
    /// Adapts Translation Server's Zotero API JSON, not Connector JSON. Only the wire shape and
    /// identity differ: all bibliographic, creator-role, date and tag rules stay in <see cref="Map"/>.
    /// Unsupported child notes/attachments reject the entire batch before any writes.
    /// </summary>
    public static Result<ZoteroMappedItem> MapApi(JsonElement item, DateTimeOffset now)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, null, "Each API item must be a JSON object.");
        }

        if (!TryReadString(item, "key", out string? key) || string.IsNullOrWhiteSpace(key) ||
            key.Length > MaxSourceKeyLength)
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, "key", "An API item must have a bounded, non-empty key.");
        }

        if (!item.TryGetProperty("version", out JsonElement version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out long number) || number < 0)
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, "version",
                "An API item version must be a non-negative integer.");
        }

        if (item.TryGetProperty("id", out _) || item.TryGetProperty("itemID", out _))
        {
            return Fail(WebCaptureErrorCodes.InvalidItem, "id", "API items use key, not Connector item ids.");
        }

        if (item.TryGetProperty("creators", out JsonElement creators) && creators.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement creator in creators.EnumerateArray())
            {
                if (creator.ValueKind != JsonValueKind.Object ||
                    creator.EnumerateObject()
                        .Any(p => p.Name is not ("creatorType" or "name" or "firstName" or "lastName")) ||
                    (creator.TryGetProperty("name", out _) &&
                     (creator.TryGetProperty("firstName", out _) || creator.TryGetProperty("lastName", out _))))
                {
                    return Fail(WebCaptureErrorCodes.InvalidItem, "creators",
                        "API creators use either name or firstName/lastName, without Connector fieldMode.");
                }
            }
        }

        if (item.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement tag in tags.EnumerateArray())
            {
                if (tag.ValueKind != JsonValueKind.Object ||
                    tag.EnumerateObject().Any(p => p.Name is not ("tag" or "type")) ||
                    (tag.TryGetProperty("type", out JsonElement type) &&
                     (type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out int tagType) ||
                      tagType is not (0 or 1))))
                {
                    return Fail(WebCaptureErrorCodes.InvalidItem, "tags", "API tags must be {tag,type?} objects.");
                }
            }
        }

        if (item.TryGetProperty("notes", out JsonElement notes) &&
            notes.ValueKind == JsonValueKind.Array && notes.GetArrayLength() > 0)
        {
            return Fail(WebCaptureErrorCodes.UnsupportedPayload, "notes", "API child notes are not supported.");
        }

        JsonObject adapted = JsonNode.Parse(item.GetRawText())!.AsObject();
        adapted.Remove("key");
        adapted.Remove("version");
        adapted["id"] = key;
        Result<ZoteroMappedItem> mapped = Map(JsonSerializer.SerializeToElement(adapted), now);
        if (mapped.IsFailure)
        {
            return mapped;
        }

        JsonObject provenance = JsonNode.Parse(mapped.Value.ProvenanceJson)!.AsObject();
        provenance["format"] = "zotero-api-item";
        provenance["apiIdentity"] = new JsonObject { ["key"] = key, ["version"] = number };
        return Result<ZoteroMappedItem>.Success(mapped.Value with { ProvenanceJson = provenance.ToJsonString() });
    }
}
