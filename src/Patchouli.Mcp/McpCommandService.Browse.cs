using System.Text;
using System.Text.Json;
using Patchouli.Core.Ids;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.UseCases.Browse;

namespace Patchouli.Mcp;

public sealed partial class McpCommandService
{
    private async Task<McpCommandResult<McpFindMeta, object>?> FindDeliveredItemsAsync(McpFindRequest request,
        CancellationToken ct)
    {
        List<string> warnings = [];
        string? query = request.Query;
        if (query is { Length: > 0 } && string.IsNullOrWhiteSpace(query))
        {
            AddWarning(warnings, McpWarningCodes.WhitespaceQueryTreatedAsBrowse);
            query = null;
        }

        IReadOnlyList<McpWhereClause>? where = NormalizeWhere(request.Where, warnings);
        string? scope = request.In is null ? null : McpResourceUris.Normalize(request.In);
        bool literal = request.Literal;
        ItemBrowseToken? token = null;
        if (request.Cursor is { } cursor)
        {
            if (cursor.StartsWith("ib2.", StringComparison.Ordinal))
            {
                token = ItemBrowseToken.Decode(cursor);
                if (token is null)
                {
                    return Invalid("Invalid items/ keyset cursor.");
                }

                if (scope != "patchouli://items/" || query != token.Query || literal != token.Literal ||
                    !WhereEqual(where, token.Where))
                {
                    AddWarning(warnings, McpWarningCodes.CursorContextRestored);
                }

                scope = "patchouli://items/";
                query = token.Query;
                literal = token.Literal;
                where = token.Where;
            }
            else
            {
                McpCursor? old = McpCursor.TryDecode(cursor);
                if (scope == "patchouli://items/" || old?.Scope is "patchouli://items/" or "items/")
                {
                    return Invalid("items/ v1 offset cursors are no longer supported; restart without a cursor.");
                }

                if (!_useCasesOnly)
                {
                    return null; // Other local find scopes retain their existing cursor contract.
                }

                return Invalid("Invalid remote find cursor.");
            }
        }

        if (scope is null or "patchouli://" or "")
        {
            if (!_useCasesOnly)
            {
                return null;
            }

            if (!_browseAdvertised)
            {
                return Unavailable();
            }

            if (!string.IsNullOrWhiteSpace(query) || where is { Count: > 0 })
            {
                return Invalid("Root discovery accepts no query or filters.");
            }

            McpServerSettings? permissions = await PermissionSettingsAsync(ct);
            List<object> roots = Allowed(permissions, "find", "patchouli://items/")
                ? [new McpFindEntry("patchouli://items/", "/items", "directory")]
                : [];
            return McpCommandResult<McpFindMeta, object>.Ok(McpEnvelope<McpFindMeta, object>.Create(new McpFindMeta(
                await CurrentLibraryRevisionAsync(ct), roots.Count, roots.Count, roots.Count), roots));
        }

        if (scope != "patchouli://items/")
        {
            return _useCasesOnly ? Unavailable() : null;
        }

        McpServerSettings? permission = await PermissionSettingsAsync(ct);
        if (!Allowed(permission, "find", scope))
        {
            return McpCommandResult<McpFindMeta, object>.Fail(McpErrorCode.PermissionDenied,
                "find is disabled for this domain.");
        }

        string? exposure = ValidateExposure(where);
        if (exposure is not null)
        {
            return McpCommandResult<McpFindMeta, object>.Fail(McpErrorCode.PermissionDenied, exposure);
        }

        Result<LibraryBrowsePage> browse = await _browse!.BrowseAsync(new LibraryBrowseRequest(request.Limit, query,
            where?.Select(filter => new LibraryBrowseFilter(filter.Key, filter.Value)).ToArray(), token?.After), ct);
        if (browse.IsFailure)
        {
            return McpCommandResult<McpFindMeta, object>.Fail(McpErrorMappings.ToReadError(browse.ErrorCode),
                browse.ErrorMessage ?? "Item browse failed.");
        }

        LibraryBrowsePage page = browse.Value;
        if (token is not null && token.Library != page.Watermark.LibraryId)
        {
            return Invalid("The items/ cursor belongs to another Library; restart without a cursor.");
        }

        List<object> entries = page.Items.Select(item => BuildItemEntry(new McpBrowseItemRow(item.ItemId, item.Title,
            item.ItemType,
            item.Status, item.CitationKey, item.UpdatedAt, item.PrimaryDocumentOcrIndexStatus), request.Long)).ToList();
        string? next = page.Next is null
            ? null
            : new ItemBrowseToken(2, query, literal, where, page.Next, page.Watermark.LibraryId).Encode();
        if (request.Cursor is not null || next is not null)
        {
            AddWarning(warnings, McpWarningCodes.ResultSetMayHaveChanged);
        }

        McpFindMeta meta =
            new("lib:" + page.Watermark.LibraryRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                page.DomainTotal, page.FilteredTotal, entries.Count)
            {
                Summary =
                    $"{(string.IsNullOrWhiteSpace(query) ? "Browsed" : "Searched")} {scope}; returned {entries.Count} of {page.FilteredTotal} matching entries." +
                    (next is null ? " No further results." : " Continue with continuation.")
            };
        return McpCommandResult<McpFindMeta, object>.Ok(McpEnvelope<McpFindMeta, object>.Create(meta, entries, next,
            warnings.Count == 0 ? null : new McpMessage(null, warnings)));
    }

    private static McpCommandResult<McpFindMeta, object> Invalid(string message)
    {
        return McpCommandResult<McpFindMeta, object>.Fail(McpErrorCode.InvalidArgument, message);
    }

    private static McpCommandResult<McpFindMeta, object> Unavailable()
    {
        return McpCommandResult<McpFindMeta, object>.Fail(McpErrorCode.Unavailable,
            "capability_unavailable: This find scope has no delivered remote read capability.");
    }

    private sealed record ItemBrowseToken(
        int Version,
        string? Query,
        bool Literal,
        IReadOnlyList<McpWhereClause>? Where,
        LibraryBrowseCursor After,
        LibraryId Library)
    {
        internal string Encode()
        {
            return "ib2." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)));
        }

        internal static ItemBrowseToken? Decode(string value)
        {
            if (value.Length > 16384)
            {
                return null;
            }

            try
            {
                ItemBrowseToken? token =
                    JsonSerializer.Deserialize<ItemBrowseToken>(Convert.FromBase64String(value[4..]));
                return token is { Version: 2, After: not null } && token.Library.Value != Guid.Empty ? token : null;
            }
            catch (JsonException)
            {
                return null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
