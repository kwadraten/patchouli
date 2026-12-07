using Patchouli.UseCases.Browse;

namespace Patchouli.Infrastructure.LibraryIdentity;

/// <summary>Predicates/projections shared with the isolated legacy MCP offset compatibility adapter.</summary>
internal static class LibraryBrowseSql
{
    internal static (string Sql, Dictionary<string, object> Parameters) Filters(
        IReadOnlyList<LibraryBrowseFilter>? filters)
    {
        List<string> clauses = [];
        Dictionary<string, object> parameters = new(StringComparer.Ordinal);
        foreach (LibraryBrowseFilter filter in filters ?? [])
        {
            switch (filter.Key)
            {
                case "item_type":
                    clauses.Add("item_type = @ItemType");
                    parameters["ItemType"] = filter.Value;
                    break;
                case "item_status":
                    clauses.Add("coalesce(status, 'unset') = @ItemStatus");
                    parameters["ItemStatus"] = filter.Value;
                    break;
                case "citable":
                    clauses.Add(string.Equals(filter.Value, "true", StringComparison.OrdinalIgnoreCase)
                        ? "(item_type <> 'general' or length(trim(title)) > 0)"
                        : "(item_type = 'general' and length(trim(title)) = 0)"); break;
                case "primary_document_ocr_index_status":
                    clauses.Add(PrimaryOcr("items.item_id") + " = @PrimaryDocumentOcrIndexStatus");
                    parameters["PrimaryDocumentOcrIndexStatus"] = filter.Value;
                    break;
                case "tag":
                    clauses.Add(
                        "items.item_id in (select item_id from item_tag_memberships where tag = @Tag and is_active = 1)");
                    parameters["Tag"] = filter.Value.Trim();
                    break;
                case "collection_id":
                    clauses.Add(
                        "exists (select 1 from item_collections ic where ic.item_id = items.item_id and ic.collection_id = @CollectionId)");
                    parameters["CollectionId"] = filter.Value.Trim();
                    break;
            }
        }

        return (clauses.Count == 0 ? "" : " and " + string.Join(" and ", clauses), parameters);
    }

    internal const string Search = """
                                   (instr(lower(title), @Pattern) > 0 or instr(lower(citation_key), @Pattern) > 0
                                    or instr(lower(creators_json), @Pattern) > 0
                                    or exists (select 1 from item_identifiers ident where ident.item_id = items.item_id
                                               and (instr(lower(ident.value), @Pattern) > 0 or instr(lower(ident.scheme), @Pattern) > 0)))
                                   """;

    internal static string PrimaryOcr(string item)
    {
        return $"""
                coalesce((select {DocumentOcr("primary_di.document_instance_id")} from document_instances primary_di
                          where primary_di.item_id = {item} and primary_di.is_primary = 1 limit 1), 'no_primary_document')
                """;
    }

    internal static string DocumentOcr(string document)
    {
        return $"""
                case when (select r.state from ocr_runs r where r.document_instance_id = {document} and r.hidden = 0
                           order by r.created_at desc, r.ocr_run_id desc limit 1) in ('failed', 'completed_with_errors') then 'ocr_failed'
                when (select r.state from ocr_runs r where r.document_instance_id = {document} and r.hidden = 0
                      order by r.created_at desc, r.ocr_run_id desc limit 1) = 'running' then 'ocr_running'
                when not exists (select 1 from document_tree_revisions revision where revision.document_instance_id = {document}
                                 and revision.status = 'committed' and revision.is_current = 1) then 'no_ocr'
                when exists (select 1 from search_index_status search_status where search_status.scope_type = 'document_instance'
                             and search_status.scope_id = {document} and search_status.status = 'current') then 'indexed'
                else 'ocr_not_indexed' end
                """;
    }
}
