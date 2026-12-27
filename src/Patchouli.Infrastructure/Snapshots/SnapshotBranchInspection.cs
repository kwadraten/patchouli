using System.Data.Common;
using System.Text.Json;
using Dapper;
using Patchouli.Core.Conflicts;
using Patchouli.Core.Operations;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Infrastructure.Conflicts;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Documents;
using Microsoft.Data.Sqlite;

namespace Patchouli.Infrastructure.Snapshots;

public sealed record SnapshotBranchInspectionInfo(
    string BranchId,
    LibraryId LibraryId,
    string SnapshotId,
    string DeviceId,
    DateTimeOffset CreatedAt,
    string ManifestPath,
    string StagingDatabasePath,
    bool IsLibraryMatch,
    IReadOnlyList<string> Warnings);

public sealed record BranchItemSummary(
    ItemId ItemId,
    string Title,
    string ItemType,
    string? Date,
    string CreatorSummary,
    int DocumentInstanceCount,
    bool HasOcr,
    bool HasSearchUnits,
    string? Warning);

public sealed record BranchDocumentInstanceSummary(
    DocumentInstanceId DocumentInstanceId,
    ItemId ItemId,
    string? Title,
    string InstanceType,
    bool IsPrimary,
    int PageCount,
    int TreeRevisionCount,
    int SearchUnitCount,
    string SourceFileStatus,
    string? Warning);

public sealed record BranchImportPlan(
    string PlanId,
    SnapshotBranchInspectionInfo SourceBranch,
    LibraryId TargetLibraryId,
    IReadOnlyList<ItemId> ItemsToImport,
    IReadOnlyList<DocumentInstanceId> DocumentInstancesToImport,
    int PagesToImport,
    int TreeRevisionsToImport,
    int SearchUnitsToImport,
    int FileAssetsToImport,
    IReadOnlyList<ConflictDescriptor> Conflicts,
    IReadOnlyList<string> Warnings,
    bool RequiresUserConfirmation)
{
    public IReadOnlyDictionary<string, ConflictActionSelection> ConflictResolutions { get; init; } =
        new Dictionary<string, ConflictActionSelection>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> ItemIdRemappings { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, bool> DocumentPrimaryOverrides { get; init; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, ItemBranchStateOverride> ItemStateOverrides { get; init; } =
        new Dictionary<string, ItemBranchStateOverride>(StringComparer.Ordinal);

    /// <summary>
    /// Per-document page-map conflict resolutions: document id -> whether the incoming branch
    /// map wins. Absent entries keep the default import behavior (incoming map replaces local).
    /// </summary>
    public IReadOnlyDictionary<string, bool> DocumentPageMapOverrides { get; init; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);
}

public sealed record ItemBranchStateOverride(string? DeletedAt, string? MergedIntoItemId);

public sealed record BranchImportResult(
    bool Applied,
    int ImportedItems,
    int ImportedDocuments,
    int ImportedPages,
    int ImportedSearchUnits,
    IReadOnlyList<ConflictDescriptor> UnresolvedConflicts,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<DocumentInstanceId> DocumentsRequiringFtsRebuild);

public interface ISnapshotBranchInspectionService
{
    Task<Result<SnapshotBranchInspectionInfo>> OpenBranchForInspectionAsync(string manifestPath, string stagingRoot,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<BranchItemSummary>>> ListBranchItemsAsync(SnapshotBranchInspectionInfo branch,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<BranchDocumentInstanceSummary>>> ListBranchDocumentInstancesAsync(
        SnapshotBranchInspectionInfo branch, ItemId? itemId = null, CancellationToken cancellationToken = default);

    Task<Result<BranchImportPlan>> BuildImportPlanAsync(SnapshotBranchInspectionInfo branch,
        IReadOnlyList<ItemId> itemIds, IReadOnlyList<DocumentInstanceId> documentIds,
        CancellationToken cancellationToken = default);

    Task<Result<BranchImportPlan>> ResolveConflictAsync(
        BranchImportPlan plan,
        string conflictId,
        ConflictActionSelection selection,
        CancellationToken cancellationToken = default);

    Task<Result<BranchImportResult>> ApplyImportPlanAsync(BranchImportPlan plan, bool userConfirmed,
        IReadOnlyCollection<string>? enabledSettingKeys = null,
        CancellationToken cancellationToken = default);

    Task<Result> DiscardBranchAsync(SnapshotBranchInspectionInfo branch, CancellationToken cancellationToken = default);

    Task<Result<string>> KeepBranchAsSeparateLibraryCopyAsync(SnapshotBranchInspectionInfo branch,
        string destinationPath, CancellationToken cancellationToken = default);
}

public sealed class SnapshotBranchInspectionService : ISnapshotBranchInspectionService
{
    private readonly ISnapshotImporter _importer;
    private readonly SqliteConnectionFactory _target;
    private readonly ILibraryIdentityService _library;

    public SnapshotBranchInspectionService(
        ISnapshotImporter importer,
        SqliteConnectionFactory target,
        ILibraryIdentityService library)
    {
        _importer = importer;
        _target = target;
        _library = library;
    }

    public async Task<Result<SnapshotBranchInspectionInfo>> OpenBranchForInspectionAsync(
        string manifestPath,
        string stagingRoot,
        CancellationToken cancellationToken = default)
    {
        Result<LibraryMetadata> local = await _library.GetCurrentLibraryAsync(cancellationToken);
        if (local.IsFailure)
        {
            return Result<SnapshotBranchInspectionInfo>.Failure(local.ErrorCode!, local.ErrorMessage!);
        }

        Result<SnapshotValidationResult> validation =
            await _importer.ValidateSnapshotAsync(manifestPath, cancellationToken);
        if (validation.IsFailure || !validation.Value.IsValid || validation.Value.Manifest is null)
        {
            return Result<SnapshotBranchInspectionInfo>.Failure(
                AppErrorCodes.ValidationFailed,
                validation.IsFailure ? validation.ErrorMessage! : string.Join("; ", validation.Value.Errors));
        }

        Result<SnapshotImportResult> imported =
            await _importer.ImportSnapshotToStagingAsync(new SnapshotImportRequest(manifestPath, stagingRoot),
                cancellationToken);
        if (imported.IsFailure || imported.Value.StagingDatabasePath is null)
        {
            return Result<SnapshotBranchInspectionInfo>.Failure(
                AppErrorCodes.ValidationFailed,
                imported.IsFailure ? imported.ErrorMessage! : string.Join("; ", imported.Value.Warnings));
        }

        SnapshotManifest? manifest = validation.Value.Manifest;
        bool mismatch = !string.Equals(manifest.LibraryId, local.Value.LibraryId.ToString(),
            StringComparison.OrdinalIgnoreCase);
        return Result<SnapshotBranchInspectionInfo>.Success(new SnapshotBranchInspectionInfo(
            Guid.NewGuid().ToString("D"),
            LibraryId.Parse(manifest.LibraryId),
            manifest.SnapshotId,
            manifest.DeviceId,
            manifest.CreatedAt,
            manifestPath,
            imported.Value.StagingDatabasePath,
            !mismatch,
            mismatch
                ? ["Branch library differs from active runtime library; import is blocked."]
                : imported.Value.Warnings));
    }

    public async Task<Result<IReadOnlyList<BranchItemSummary>>> ListBranchItemsAsync(
        SnapshotBranchInspectionInfo branch,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            await using SqliteConnection connection = OpenRead(branch.StagingDatabasePath);
            IEnumerable<ItemRow> rows = await connection.QueryAsync<ItemRow>(
                """
                select i.item_id ItemId,
                       i.title Title,
                       i.item_type ItemType,
                       i.date Date,
                       i.creators_json CreatorsJson,
                       (select count(*) from document_instances d where d.item_id = i.item_id) DocumentCount,
                       (select count(*)
                          from document_instances d
                          join document_tree_revisions r on r.document_instance_id = d.document_instance_id and r.is_current = 1 and r.status = 'committed'
                          join document_boxes n on n.tree_revision_id = r.tree_revision_id
                         where d.item_id = i.item_id
                           and n.suppressed = 0
                           and n.payload_json is not null) OcrCount,
                       (select count(*) from search_units s join document_instances d on d.document_instance_id = s.document_instance_id where d.item_id = i.item_id) SearchCount
                from items i
                order by i.title;
                """);

            return Result<IReadOnlyList<BranchItemSummary>>.Success(rows.Select(row => new BranchItemSummary(
                ItemId.Parse(row.ItemId),
                row.Title,
                row.ItemType,
                row.Date,
                row.CreatorsJson,
                row.DocumentCount,
                row.OcrCount > 0,
                row.SearchCount > 0,
                null)).ToArray());
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Result<IReadOnlyList<BranchItemSummary>>.Failure(AppErrorCodes.DatabaseError, exception.Message);
        }
    }

    public async Task<Result<IReadOnlyList<BranchDocumentInstanceSummary>>> ListBranchDocumentInstancesAsync(
        SnapshotBranchInspectionInfo branch,
        ItemId? itemId = null,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            await using SqliteConnection connection = OpenRead(branch.StagingDatabasePath);
            IEnumerable<DocRow> rows = await connection.QueryAsync<DocRow>(
                """
                select d.document_instance_id DocumentId,
                       d.item_id ItemId,
                       d.title Title,
                       d.instance_type InstanceType,
                       d.is_primary IsPrimary,
                       coalesce(f.status, 'unknown') SourceStatus,
                       (select count(*) from pages p where p.document_instance_id = d.document_instance_id) Pages,
                       (select count(*) from document_tree_revisions r where r.document_instance_id = d.document_instance_id and r.status = 'committed') Revisions,
                       (select count(*) from search_units s where s.document_instance_id = d.document_instance_id) Units
                from document_instances d
                left join file_assets f on f.file_asset_id = d.file_asset_id
                where (@ItemId is null or d.item_id = @ItemId)
                order by d.created_at;
                """,
                new { ItemId = itemId?.ToString() });

            return Result<IReadOnlyList<BranchDocumentInstanceSummary>>.Success(rows.Select(row =>
                new BranchDocumentInstanceSummary(
                    DocumentInstanceId.Parse(row.DocumentId),
                    ItemId.Parse(row.ItemId),
                    row.Title,
                    row.InstanceType,
                    row.IsPrimary != 0,
                    row.Pages,
                    row.Revisions,
                    row.Units,
                    row.SourceStatus,
                    null)).ToArray());
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Result<IReadOnlyList<BranchDocumentInstanceSummary>>.Failure(AppErrorCodes.DatabaseError,
                exception.Message);
        }
    }

    public async Task<Result<BranchImportPlan>> BuildImportPlanAsync(
        SnapshotBranchInspectionInfo branch,
        IReadOnlyList<ItemId> itemIds,
        IReadOnlyList<DocumentInstanceId> documentIds,
        CancellationToken cancellationToken = default)
    {
        Result<LibraryMetadata> current = await _library.GetCurrentLibraryAsync(cancellationToken);
        if (current.IsFailure)
        {
            return Result<BranchImportPlan>.Failure(current.ErrorCode!, current.ErrorMessage!);
        }

        if (!branch.IsLibraryMatch)
        {
            return Result<BranchImportPlan>.Failure(AppErrorCodes.LibraryMismatch,
                "Branch library does not match active runtime library.");
        }

        try
        {
            await using SqliteConnection source = OpenRead(branch.StagingDatabasePath);
            HashSet<string> selectedItems = new(itemIds.Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase);
            HashSet<string> selectedDocuments =
                new(documentIds.Select(id => id.ToString()), StringComparer.OrdinalIgnoreCase);

            foreach (DocumentInstanceId documentId in documentIds)
            {
                string? owner = await source.ExecuteScalarAsync<string?>(
                    "select item_id from document_instances where document_instance_id = @Id;",
                    new { Id = documentId.ToString() });
                if (!string.IsNullOrWhiteSpace(owner))
                {
                    selectedItems.Add(owner);
                }
            }

            foreach (string item in selectedItems.ToArray())
            {
                IEnumerable<string> itemDocuments = await source.QueryAsync<string>(
                    "select document_instance_id from document_instances where item_id = @Id;",
                    new { Id = item });
                foreach (string documentId in itemDocuments)
                {
                    selectedDocuments.Add(documentId);
                }
            }

            List<ConflictDescriptor> conflicts = new();
            Dictionary<string, string> itemRemappings = new(StringComparer.Ordinal);
            await using SqliteConnection target = _target.CreateConnection();
            await target.OpenAsync(cancellationToken);

            foreach (string item in selectedItems)
            {
                ItemContent? sourceItem = await source.QuerySingleOrDefaultAsync<ItemContent>(
                    "select item_id Id, title Title, item_type ItemType, deleted_at DeletedAt, merged_into_item_id MergedIntoItemId from items where item_id = @Id;",
                    new { Id = item });
                ItemContent? targetItem = await target.QuerySingleOrDefaultAsync<ItemContent>(
                    "select item_id Id, title Title, item_type ItemType, deleted_at DeletedAt, merged_into_item_id MergedIntoItemId from items where item_id = @Id;",
                    new { Id = item });

                int purgeRecordCount = await target.ExecuteScalarAsync<int>(
                    "select count(1) from item_purge_records where item_id = @Id;",
                    new { Id = item });
                if (purgeRecordCount > 0)
                {
                    itemRemappings[item] = ItemId.New().ToString();
                    continue;
                }

                if (sourceItem is not null
                    && targetItem is not null
                    && (sourceItem.Title != targetItem.Title || sourceItem.ItemType != targetItem.ItemType))
                {
                    conflicts.Add(ConflictDescriptorMapper.SameItemDifferentContent(
                            ItemId.Parse(item),
                            targetItem.Title,
                            targetItem.ItemType,
                            sourceItem.Title,
                            sourceItem.ItemType) with
                        {
                            ConflictId = CreateConflictId(branch, ConflictCode.SameIdDifferentContent, item)
                        });
                }

                if (sourceItem is not null
                    && targetItem is not null
                    && HasItemLevelStatusDifference(sourceItem, targetItem))
                {
                    conflicts.Add(ConflictDescriptorMapper.ItemLevelBranchConflict(
                            ItemId.Parse(item),
                            targetItem.DeletedAt,
                            targetItem.MergedIntoItemId,
                            sourceItem.DeletedAt,
                            sourceItem.MergedIntoItemId) with
                        {
                            ConflictId = CreateConflictId(branch, ConflictCode.ItemLevelBranch, item)
                        });
                }
            }

            string[] documentList = selectedDocuments.ToArray();
            foreach (string documentId in documentList)
            {
                DocumentContent? sourceDocument = await source.QuerySingleOrDefaultAsync<DocumentContent>(
                    "select document_instance_id Id, item_id ItemId, file_asset_id FileAssetId, title Title, instance_type InstanceType from document_instances where document_instance_id = @Id;",
                    new { Id = documentId });
                DocumentContent? targetDocument = await target.QuerySingleOrDefaultAsync<DocumentContent>(
                    "select document_instance_id Id, item_id ItemId, file_asset_id FileAssetId, title Title, instance_type InstanceType from document_instances where document_instance_id = @Id;",
                    new { Id = documentId });
                if (sourceDocument is not null && targetDocument is not null && sourceDocument != targetDocument)
                {
                    return Result<BranchImportPlan>.Failure("id_content_collision",
                        $"Document instance {documentId} already exists with different content. Reinspect or import it under a new identity.");
                }

                int branchPrimary = await source.ExecuteScalarAsync<int>(
                    "select is_primary from document_instances where document_instance_id = @Id;",
                    new { Id = documentId });
                if (branchPrimary == 0)
                {
                    continue;
                }

                string? ownerItemId = await source.ExecuteScalarAsync<string?>(
                    "select item_id from document_instances where document_instance_id = @Id;",
                    new { Id = documentId });
                if (string.IsNullOrWhiteSpace(ownerItemId))
                {
                    continue;
                }

                string? existingPrimaryId = await target.ExecuteScalarAsync<string?>(
                    """
                    select document_instance_id
                    from document_instances
                    where item_id = @ItemId
                      and is_primary = 1
                    limit 1;
                    """,
                    new { ItemId = ownerItemId });
                if (!string.IsNullOrWhiteSpace(existingPrimaryId))
                {
                    conflicts.Add(ConflictDescriptorMapper.PrimaryDocumentConflict(
                            ItemId.Parse(ownerItemId),
                            DocumentInstanceId.Parse(existingPrimaryId),
                            DocumentInstanceId.Parse(documentId)) with
                        {
                            ConflictId = CreateConflictId(branch, ConflictCode.PrimaryDocumentConflict, documentId)
                        });
                }

                // Page-map conflict: both sides define a different chapter/pagination map for the
                // same document. Surface it instead of silently last-writer-winning the import.
                string? sourceMapJson = await ReadPageMapDefinitionAsync(source, documentId);
                string? targetMapJson = await ReadPageMapDefinitionAsync(target, documentId);
                if (sourceMapJson is not null && targetMapJson is not null &&
                    !string.Equals(sourceMapJson, targetMapJson, StringComparison.Ordinal))
                {
                    conflicts.Add(ConflictDescriptorMapper.DocumentPageMapConflict(
                            DocumentInstanceId.Parse(documentId),
                            SummarizePageMap(targetMapJson),
                            SummarizePageMap(sourceMapJson)) with
                        {
                            ConflictId = CreateConflictId(branch, ConflictCode.DocumentPageMapConflict, documentId)
                        });
                }
            }

            ItemId[] itemsToImport = selectedItems.Select(ItemId.Parse).ToArray();
            DocumentInstanceId[] documentsToImport = documentList.Select(DocumentInstanceId.Parse).ToArray();

            int pagesToImport = documentList.Length == 0
                ? 0
                : await source.ExecuteScalarAsync<int>(
                    "select count(*) from pages where document_instance_id in @Docs;", new { Docs = documentList });
            int treeRevisionsToImport = documentList.Length == 0
                ? 0
                : await source.ExecuteScalarAsync<int>(
                    "select count(*) from document_tree_revisions where document_instance_id in @Docs and status = 'committed';",
                    new { Docs = documentList });
            int searchUnitsToImport = documentList.Length == 0
                ? 0
                : await source.ExecuteScalarAsync<int>(
                    "select count(*) from search_units where document_instance_id in @Docs;",
                    new { Docs = documentList });

            return Result<BranchImportPlan>.Success(new BranchImportPlan(
                Guid.NewGuid().ToString("D"),
                branch,
                current.Value.LibraryId,
                itemsToImport,
                documentsToImport,
                pagesToImport,
                treeRevisionsToImport,
                searchUnitsToImport,
                documentList.Length,
                conflicts,
                [
                    "Original files, local FTS cache, render cache, and provider secrets are not imported. Rebuild FTS after import."
                ],
                true)
            {
                ItemIdRemappings = itemRemappings
            });
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Result<BranchImportPlan>.Failure(AppErrorCodes.DatabaseError, exception.Message);
        }
    }

    public async Task<Result<BranchImportPlan>> ResolveConflictAsync(
        BranchImportPlan plan,
        string conflictId,
        ConflictActionSelection selection,
        CancellationToken cancellationToken = default)
    {
        ConflictDescriptor? conflict = plan.Conflicts.SingleOrDefault(candidate =>
            string.Equals(candidate.ConflictId, conflictId, StringComparison.Ordinal));
        if (conflict is null)
        {
            return Result<BranchImportPlan>.Failure("conflict_not_found",
                "The conflict does not belong to this import plan.");
        }

        Result<ConflictDescriptor> valid = ConflictResolutionTransitions.ValidateSelection(conflict, selection);
        if (valid.IsFailure)
        {
            return Result<BranchImportPlan>.Failure(valid.ErrorCode!, valid.ErrorMessage!, valid.Conflicts);
        }

        ItemId[] items = plan.ItemsToImport.ToArray();
        DocumentInstanceId[] documents = plan.DocumentInstancesToImport.ToArray();
        Dictionary<string, string> itemRemappings = new(plan.ItemIdRemappings, StringComparer.Ordinal);
        Dictionary<string, bool> primaryOverrides = new(plan.DocumentPrimaryOverrides, StringComparer.Ordinal);
        Dictionary<string, ItemBranchStateOverride> itemStateOverrides =
            new(plan.ItemStateOverrides, StringComparer.Ordinal);
        Dictionary<string, bool> pageMapOverrides =
            new(plan.DocumentPageMapOverrides, StringComparer.Ordinal);

        try
        {
            switch (conflict.ConflictCode)
            {
                case ConflictCode.SameIdDifferentContent:
                    if (selection.ActionId is "keep_local" or "skip")
                    {
                        string[] dependentDocuments = await GetSelectedDocumentsForItemAsync(plan, conflict.ObjectId,
                            cancellationToken);
                        items = items.Where(item => item.ToString() != conflict.ObjectId).ToArray();
                        documents = documents.Where(document => !dependentDocuments.Contains(document.ToString(),
                            StringComparer.Ordinal)).ToArray();
                    }
                    else if (selection.ActionId == "import_as_new_item")
                    {
                        itemRemappings[conflict.ObjectId] = ItemId.New().ToString();
                    }
                    else
                    {
                        return Result<BranchImportPlan>.Failure("conflict_action_unknown",
                            "The selected action is not executable for the item conflict.", [conflict]);
                    }

                    break;

                case ConflictCode.PrimaryDocumentConflict:
                    if (selection.ActionId == "keep_local_with_incoming_secondary")
                    {
                        primaryOverrides[conflict.ObjectId] = false;
                    }
                    else if (selection.ActionId == "keep_local_without_incoming")
                    {
                        documents = documents.Where(document => document.ToString() != conflict.ObjectId).ToArray();
                    }
                    else
                    {
                        return Result<BranchImportPlan>.Failure("conflict_action_unknown",
                            "The selected action is not executable for the primary-document conflict.", [conflict]);
                    }

                    break;

                case ConflictCode.ItemLevelBranch:
                    if (selection.ActionId != "resolve_item_branch")
                    {
                        return Result<BranchImportPlan>.Failure("conflict_action_unknown",
                            "The selected action is not executable for the item-level branch conflict.", [conflict]);
                    }

                    if (selection.OptionId == "keep_local_item")
                    {
                        string[] dependentDocuments = await GetSelectedDocumentsForItemAsync(plan, conflict.ObjectId,
                            cancellationToken);
                        items = items.Where(item => item.ToString() != conflict.ObjectId).ToArray();
                        documents = documents.Where(document => !dependentDocuments.Contains(document.ToString(),
                            StringComparer.Ordinal)).ToArray();
                    }
                    else if (selection.OptionId == "use_incoming_item")
                    {
                        itemStateOverrides[conflict.ObjectId] = ReadIncomingItemBranchState(conflict);
                    }
                    else
                    {
                        return Result<BranchImportPlan>.Failure("conflict_option_unknown",
                            "The selected option is not offered for the item-level branch conflict.", [conflict]);
                    }

                    break;

                case ConflictCode.DocumentPageMapConflict:
                    if (selection.ActionId is not ("keep_local" or "use_incoming"))
                    {
                        return Result<BranchImportPlan>.Failure("conflict_action_unknown",
                            "The selected action is not executable for the page-map conflict.", [conflict]);
                    }

                    pageMapOverrides[conflict.ObjectId] = string.Equals(selection.ActionId, "use_incoming",
                        StringComparison.Ordinal);
                    break;

                default:
                    return Result<BranchImportPlan>.Failure("conflict_executor_unavailable",
                        $"No branch-plan executor is registered for {conflict.ConflictCode}.", [conflict]);
            }
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Result<BranchImportPlan>.Failure(AppErrorCodes.DatabaseError, exception.Message);
        }

        Dictionary<string, ConflictActionSelection> resolutions = new(plan.ConflictResolutions, StringComparer.Ordinal)
        {
            [conflictId] = selection
        };
        ConflictDescriptor resolved = ConflictResolutionTransitions.Resolve(conflict, selection.ActionId);
        return Result<BranchImportPlan>.Success(plan with
        {
            ItemsToImport = items,
            DocumentInstancesToImport = documents,
            Conflicts = plan.Conflicts.Select(candidate => candidate.ConflictId == conflictId ? resolved : candidate)
                .ToArray(),
            ConflictResolutions = resolutions,
            ItemIdRemappings = itemRemappings,
            DocumentPrimaryOverrides = primaryOverrides,
            ItemStateOverrides = itemStateOverrides,
            DocumentPageMapOverrides = pageMapOverrides
        });
    }

    public async Task<Result<BranchImportResult>> ApplyImportPlanAsync(
        BranchImportPlan plan,
        bool userConfirmed,
        IReadOnlyCollection<string>? enabledSettingKeys = null,
        CancellationToken cancellationToken = default)
    {
        if (!userConfirmed)
        {
            return Result<BranchImportResult>.Failure("requires_confirmation",
                "Selective import requires explicit user confirmation.");
        }

        ConflictDescriptor[] unresolvedBlockingConflicts = plan.Conflicts
            .Where(conflict => conflict.Severity == ConflictSeverity.Blocking &&
                               conflict.ResolutionStatus == ConflictResolutionStatus.Unresolved)
            .ToArray();
        if (unresolvedBlockingConflicts.Length > 0)
        {
            return Result<BranchImportResult>.Failure(
                "conflict_unresolved",
                "Import plan has unresolved conflicts.",
                unresolvedBlockingConflicts);
        }

        ConflictDescriptor[] resolvedWithoutSelection = plan.Conflicts
            .Where(conflict => conflict.ResolutionStatus == ConflictResolutionStatus.Resolved &&
                               (string.IsNullOrWhiteSpace(conflict.ConflictId) ||
                                !plan.ConflictResolutions.TryGetValue(conflict.ConflictId,
                                    out ConflictActionSelection? selection) ||
                                !string.Equals(selection.ActionId, conflict.SelectedAction, StringComparison.Ordinal)))
            .ToArray();
        if (resolvedWithoutSelection.Length > 0)
        {
            return Result<BranchImportResult>.Failure(
                "conflict_resolution_missing",
                "A resolved conflict has no plan-local action selection.",
                resolvedWithoutSelection);
        }

        ConflictDescriptor[] superseded = await FindSupersededConflictsAsync(plan, cancellationToken);
        if (superseded.Length > 0)
        {
            return Result<BranchImportResult>.Failure(
                "plan_stale",
                "The local or incoming state changed after conflict resolution. Recheck the branch before importing.",
                superseded);
        }

        try
        {
            Result treeValidation = await ValidateStagedTreesAsync(plan.SourceBranch.StagingDatabasePath,
                cancellationToken);
            if (treeValidation.IsFailure)
            {
                return Result<BranchImportResult>.Failure(treeValidation.ErrorCode!, treeValidation.ErrorMessage!,
                    treeValidation.Conflicts);
            }

            await using SqliteConnection connection = _target.CreateAdminConnection();
            await connection.OpenAsync(cancellationToken);
            await connection.ExecuteAsync("attach database @Path as branch;",
                new { Path = plan.SourceBranch.StagingDatabasePath });
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            Result settingRecordsValid = await ValidateEnabledSettingRecordsAsync(
                connection,
                transaction,
                enabledSettingKeys ?? [],
                cancellationToken);
            if (settingRecordsValid.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<BranchImportResult>.Failure(settingRecordsValid.ErrorCode!,
                    settingRecordsValid.ErrorMessage!);
            }

            string[] items = plan.ItemsToImport.Select(itemId => itemId.ToString()).ToArray();
            string[] documents = plan.DocumentInstancesToImport.Select(documentId => documentId.ToString()).ToArray();
            bool sameLibrary = plan.SourceBranch.LibraryId == plan.TargetLibraryId;

            // Older snapshots were taken before migration 040 and therefore have no collection
            // tables. Importing them must still succeed: collection copying is skipped when the
            // branch predates the tables, and empty Collections are copied even when no Items are
            // selected because collections are independent of item membership.
            bool branchHasCollections = await TableExistsAsync(connection, "branch", "collections");
            bool branchHasItemCollections = await TableExistsAsync(connection, "branch", "item_collections");
            if (sameLibrary && await TableExistsAsync(connection, "branch", "library_tag_definitions"))
            {
                await connection.ExecuteAsync(
                    "insert or ignore into library_tag_definitions (library_id, tag) select @TargetLibraryId, tag from branch.library_tag_definitions where library_id = @TargetLibraryId;",
                    new { TargetLibraryId = plan.TargetLibraryId.ToString() }, transaction);
            }

            if (sameLibrary && branchHasCollections)
            {
                await connection.ExecuteAsync(
                    """
                    insert or ignore into collections (collection_id, library_id, name, created_at, updated_at)
                    select collection_id, @TargetLibraryId, name, created_at, updated_at
                    from branch.collections
                    where library_id = @TargetLibraryId;
                    """,
                    new { TargetLibraryId = plan.TargetLibraryId.ToString() },
                    transaction);
            }

            if (items.Length > 0)
            {
                foreach (string sourceItemId in items)
                {
                    string targetItemId = plan.ItemIdRemappings.GetValueOrDefault(sourceItemId, sourceItemId);
                    bool remapped = !string.Equals(sourceItemId, targetItemId, StringComparison.Ordinal);
                    await connection.ExecuteAsync(
                        """
                        insert into items (
                            item_id, library_id, item_type, title, subtitle, creators_json, date,
                            publication_title, publisher, place, volume, issue, pages, language, abstract,
                            tags_json, collections_json, custom_fields_json, created_at, updated_at,
                            citation_key, title_short, container_title_short, collection_title, edition, genre,
                            number, chapter_number, version, status, note, deleted_at
                        )
                        select @TargetItemId, library_id, item_type, title, subtitle, creators_json, date,
                               publication_title, publisher, place, volume, issue, pages, language, abstract,
                               tags_json, collections_json, custom_fields_json, created_at, updated_at,
                               case when @Remapped = 1 then lower(replace(@TargetItemId, '-', '')) else citation_key end,
                               title_short, container_title_short, collection_title, edition, genre,
                               number, chapter_number, version, status, note, deleted_at
                        from branch.items
                        where item_id = @SourceItemId
                          and (@Remapped = 1 or not exists(
                              select 1 from items where item_id = @TargetItemId
                          ));

                         insert or ignore into item_identifiers
                        select identifier_id, @TargetItemId, scheme, value, note, created_at
                        from branch.item_identifiers
                        where item_id = @SourceItemId;

                         insert or ignore into item_creators
                        select creator_id, @TargetItemId, role, family, given, literal, suffix, particles,
                               sequence_index, created_at
                        from branch.item_creators
                        where item_id = @SourceItemId;

                         insert or ignore into item_dates
                        select date_id, @TargetItemId, role, date_parts_json, circa, season, literal, created_at
                        from branch.item_dates
                        where item_id = @SourceItemId;

                         insert or ignore into item_type_inferences
                        select inference_id, @TargetItemId, suggested_type, confidence, source, evidence_summary,
                               created_at, accepted_at
                        from branch.item_type_inferences
                        where item_id = @SourceItemId;
                        """,
                        new { SourceItemId = sourceItemId, TargetItemId = targetItemId, Remapped = remapped ? 1 : 0 },
                        transaction);

                    if (branchHasItemCollections)
                    {
                        await connection.ExecuteAsync(
                            """
                            insert or ignore into item_collections (collection_id, item_id, added_at)
                            select collection_id, @TargetItemId, added_at
                            from branch.item_collections
                            where item_id = @SourceItemId;
                            """,
                            new { SourceItemId = sourceItemId, TargetItemId = targetItemId },
                            transaction);
                    }
                }

                if (plan.ItemStateOverrides.Count > 0)
                {
                    string now = DateTimeOffset.UtcNow.ToString("O");
                    foreach (string itemId in plan.ItemStateOverrides.Keys)
                    {
                        await connection.ExecuteAsync(
                            """
                            update items
                            set deleted_at = (select deleted_at from branch.items where item_id = @ItemId),
                                merged_into_item_id = (select merged_into_item_id from branch.items where item_id = @ItemId),
                                updated_at = @Now
                            where item_id = @ItemId;
                            """,
                            new { ItemId = itemId, Now = now },
                            transaction);
                    }
                }
            }

            if (documents.Length > 0)
            {
                await connection.ExecuteAsync(
                    """
                    insert into file_assets
                    select f.*
                    from branch.file_assets f
                    join branch.document_instances d on d.file_asset_id = f.file_asset_id
                    where d.document_instance_id in @Docs
                      and not exists(select 1 from file_assets x where x.file_asset_id = f.file_asset_id);
                    """,
                    new { Docs = documents },
                    transaction);

                foreach (string sourceDocumentId in documents)
                {
                    string? sourceItemId = await connection.ExecuteScalarAsync<string?>(
                        "select item_id from branch.document_instances where document_instance_id = @DocumentId;",
                        new { DocumentId = sourceDocumentId }, transaction);
                    if (string.IsNullOrWhiteSpace(sourceItemId))
                    {
                        throw new InvalidOperationException("Incoming document instance has no owning item.");
                    }

                    string targetItemId = plan.ItemIdRemappings.GetValueOrDefault(sourceItemId, sourceItemId);
                    bool hasPrimaryOverride = plan.DocumentPrimaryOverrides.TryGetValue(sourceDocumentId,
                        out bool primaryOverride);
                    await connection.ExecuteAsync(
                        """
                         insert or ignore into document_instances (
                            document_instance_id, item_id, file_asset_id, title, instance_type, is_primary,
                            status, created_at, updated_at
                        )
                        select document_instance_id, @TargetItemId, file_asset_id, title, instance_type,
                               case when @HasPrimaryOverride = 1 then @PrimaryOverride else is_primary end,
                               status, created_at, updated_at
                        from branch.document_instances
                        where document_instance_id = @DocumentId;
                        """,
                        new
                        {
                            DocumentId = sourceDocumentId,
                            TargetItemId = targetItemId,
                            HasPrimaryOverride = hasPrimaryOverride ? 1 : 0,
                            PrimaryOverride = primaryOverride ? 1 : 0
                        },
                        transaction);
                }

                bool hasReadings = await connection.ExecuteScalarAsync<bool>(
                    "select exists(select 1 from pragma_table_info('search_units', 'branch') where name = 'reading_text');",
                    transaction: transaction);
                await connection.ExecuteAsync(
                    $"""
                     insert or ignore into pages select * from branch.pages where document_instance_id in @Docs;
                     insert or ignore into document_tree_revisions
                     select * from branch.document_tree_revisions where document_instance_id in @Docs and status = 'committed';
                     insert or ignore into document_boxes
                     select b.* from branch.document_boxes b
                     join branch.document_tree_revisions r on r.tree_revision_id = b.tree_revision_id
                     where b.document_instance_id in @Docs and r.status = 'committed';
                     insert or ignore into search_units (
                         unit_id, document_instance_id, page_id, box_id, tree_revision_id, resolved_text, bbox_json,
                         box_type, ordinal, status, supersedes_unit_id, superseded_by_unit_id, created_at, updated_at, reading_text)
                     select unit_id, document_instance_id, page_id, box_id, tree_revision_id, resolved_text, bbox_json,
                         box_type, ordinal, status, supersedes_unit_id, superseded_by_unit_id, created_at, updated_at,
                         {(hasReadings ? "reading_text" : "null")}
                     from branch.search_units where document_instance_id in @Docs;
                     insert or ignore into document_commits
                     select * from branch.document_commits where document_instance_id in @Docs;
                     insert or ignore into document_commit_pages
                     select cp.* from branch.document_commit_pages cp
                     join branch.document_commits c on c.commit_id = cp.commit_id
                     where c.document_instance_id in @Docs;
                     """,
                    new { Docs = documents },
                    transaction);

                // Branch import copies committed revisions directly, including historical PIM boxes.
                bool hasPim = await connection.ExecuteScalarAsync<bool>(
                    """
                    select exists (
                        select 1 from document_tree_revisions r
                        join document_boxes b on b.tree_revision_id = r.tree_revision_id
                        where r.document_instance_id in @Docs and r.status = 'committed'
                          and json_extract(b.payload_json, '$.contentFormat') in ('pim', 'pim-list')
                    );
                    """, new { Docs = documents }, transaction);
                if (hasPim)
                {
                    await DocumentTreeService.RequirePimHostAsync(connection, transaction);
                }

                // Page maps travel with their document instances. A conflict resolved as
                // keep_local skips the incoming map; every other case takes the branch map.
                bool branchHasPageMaps = await TableExistsAsync(connection, "branch", "document_page_maps");
                if (branchHasPageMaps)
                {
                    foreach (string documentId in documents)
                    {
                        bool keepLocal = plan.DocumentPageMapOverrides.TryGetValue(documentId,
                            out bool useIncoming) && !useIncoming;
                        if (keepLocal)
                        {
                            continue;
                        }

                        await connection.ExecuteAsync(
                            """
                            insert into document_page_maps
                                (document_instance_id, definition_json, created_at, updated_at)
                            select document_instance_id, definition_json, created_at, updated_at
                            from branch.document_page_maps
                            where document_instance_id = @DocumentId
                            on conflict (document_instance_id) do update set
                                definition_json = excluded.definition_json,
                                updated_at = excluded.updated_at;
                            """,
                            new { DocumentId = documentId },
                            transaction);
                    }
                }

                foreach (string documentId in documents)
                {
                    await connection.ExecuteAsync(
                        """
                        insert into search_index_status (
                            scope_type, scope_id, status, pending_document_count, pending_unit_count,
                            progress_percent, affected_scopes_summary, reason, updated_at
                        )
                        values (
                            'document_instance', @Id, 'stale', 1, 0,
                            null, 'Selective branch import requires FTS rebuild', null, @Now
                        )
                        on conflict(scope_type, scope_id) do update set
                            status = 'stale',
                            affected_scopes_summary = excluded.affected_scopes_summary,
                            updated_at = excluded.updated_at;
                        """,
                        new { Id = documentId, Now = DateTimeOffset.UtcNow.ToString("O") },
                        transaction);
                }
            }

            if (sameLibrary)
            {
                await connection.ExecuteAsync(
                    """
                    insert into file_search_root_definitions (
                        root_id, library_id, display_name, purpose, is_enabled, created_at, updated_at)
                    select root_id, library_id, display_name, purpose, is_enabled, created_at, updated_at
                    from branch.file_search_root_definitions
                    where 1 = 1
                    on conflict(root_id) do update set
                        display_name = excluded.display_name,
                        purpose = excluded.purpose,
                        is_enabled = excluded.is_enabled,
                        updated_at = excluded.updated_at;
                    """, transaction: transaction);

                string[] enabledSettings = LibrarySettingCatalog.NormalizeSnapshotKeys(enabledSettingKeys).ToArray();
                if (enabledSettings.Length > 0)
                {
                    await connection.ExecuteAsync(
                        """
                        insert into library_setting_records (
                            setting_key, schema_version, value_json, revision, updated_at, updated_by_device_id, merge_policy)
                        select setting_key, schema_version, value_json, revision, updated_at, updated_by_device_id, merge_policy
                        from branch.library_setting_records
                        where setting_key in @EnabledSettings
                        on conflict(setting_key) do update set
                            schema_version = excluded.schema_version,
                            value_json = excluded.value_json,
                            revision = excluded.revision,
                            updated_at = excluded.updated_at,
                            updated_by_device_id = excluded.updated_by_device_id,
                            merge_policy = excluded.merge_policy;
                        """, new { EnabledSettings = enabledSettings }, transaction);
                }
            }

            int importedPages = documents.Length == 0
                ? 0
                : await connection.ExecuteScalarAsync<int>(
                    "select count(*) from branch.pages where document_instance_id in @Docs;",
                    new { Docs = documents }, transaction);
            int importedSearchUnits = documents.Length == 0
                ? 0
                : await connection.ExecuteScalarAsync<int>(
                    "select count(*) from branch.search_units where document_instance_id in @Docs;",
                    new { Docs = documents }, transaction);
            ConflictDescriptor[] continuingWarnings = plan.Conflicts
                .Where(conflict => conflict.Severity != ConflictSeverity.Blocking &&
                                   conflict.ResolutionStatus != ConflictResolutionStatus.Resolved)
                .ToArray();

            await transaction.CommitAsync(cancellationToken);
            await connection.ExecuteAsync("detach database branch;");
            return Result<BranchImportResult>.Success(new BranchImportResult(
                true,
                items.Length,
                documents.Length,
                importedPages,
                importedSearchUnits,
                continuingWarnings,
                plan.Warnings,
                documents.Select(DocumentInstanceId.Parse).ToArray()));
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Result<BranchImportResult>.Failure(AppErrorCodes.DatabaseError, exception.Message);
        }
    }

    public Task<Result> DiscardBranchAsync(
        SnapshotBranchInspectionInfo branch,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            new SqliteConnectionFactory(branch.StagingDatabasePath).DeleteDatabaseFiles();
            return Task.FromResult(Result.Success());
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Task.FromResult(Result.Failure(AppErrorCodes.DatabaseError, exception.Message));
        }
    }

    public Task<Result<string>> KeepBranchAsSeparateLibraryCopyAsync(
        SnapshotBranchInspectionInfo branch,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
            File.Copy(branch.StagingDatabasePath, destinationPath, true);
            return Task.FromResult(Result<string>.Success(destinationPath));
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.snapshot-branch-inspection"))
        {
            return Task.FromResult(Result<string>.Failure(AppErrorCodes.DatabaseError, exception.Message));
        }
    }

    private static SqliteConnection OpenRead(string path)
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string schema, string table)
    {
        return await connection.ExecuteScalarAsync<int>(
            $"select count(1) from {schema}.sqlite_master where type in ('table','view') and name = @Table;",
            new { Table = table }) > 0;
    }

    private static async Task<Result> ValidateStagedTreesAsync(string path, CancellationToken cancellationToken)
    {
        DocumentTreeService trees = new(new SqliteConnectionFactory(path), new Core.Time.SystemClock(),
            new MarkdigMarkdownEngine());
        return await trees.ValidateStoredTreesAsync(cancellationToken);
    }

    private static async Task<Result> ValidateEnabledSettingRecordsAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        IReadOnlyCollection<string> enabledSettingKeys,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        int exists = await connection.ExecuteScalarAsync<int>(
            """
            select count(1)
            from branch.sqlite_master
            where type = 'table' and name = 'library_setting_records';
            """, transaction: transaction);
        if (exists == 0)
        {
            return Result.Success();
        }

        string[] enabled = LibrarySettingCatalog.NormalizeSnapshotKeys(enabledSettingKeys).ToArray();
        if (enabled.Length == 0)
        {
            return Result.Success();
        }

        SettingRecordRow[] records = (await connection.QueryAsync<SettingRecordRow>(
            """
            select setting_key as SettingKey, schema_version as SchemaVersion, value_json as Value,
                   revision as Revision, updated_at as UpdatedAt, updated_by_device_id as UpdatedByDeviceId,
                   merge_policy as MergePolicy
            from branch.library_setting_records
            where setting_key in @Enabled
            order by setting_key;
            """, new { Enabled = enabled }, transaction)).ToArray();
        foreach (SettingRecordRow row in records)
        {
            Result validation = LibrarySettingCatalog.ValidateRecord(row.ToRecord());
            if (validation.IsFailure)
            {
                return Result.Failure(AppErrorCodes.ValidationFailed,
                    $"Library setting '{row.SettingKey}' cannot be applied: {validation.ErrorMessage}");
            }
        }

        return Result.Success();
    }

    private static bool HasItemLevelStatusDifference(ItemContent sourceItem, ItemContent targetItem)
    {
        bool sourceDeleted = !string.IsNullOrWhiteSpace(sourceItem.DeletedAt);
        bool targetDeleted = !string.IsNullOrWhiteSpace(targetItem.DeletedAt);
        bool sourceMerged = !string.IsNullOrWhiteSpace(sourceItem.MergedIntoItemId);
        bool targetMerged = !string.IsNullOrWhiteSpace(targetItem.MergedIntoItemId);

        if (sourceDeleted != targetDeleted)
        {
            return true;
        }

        if (sourceMerged != targetMerged)
        {
            return true;
        }

        return sourceMerged && targetMerged &&
               sourceItem.MergedIntoItemId != targetItem.MergedIntoItemId;
    }

    private static ItemBranchStateOverride ReadIncomingItemBranchState(ConflictDescriptor conflict)
    {
        if (string.IsNullOrWhiteSpace(conflict.IncomingSnapshot))
        {
            return new ItemBranchStateOverride(null, null);
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(conflict.IncomingSnapshot);
            JsonElement root = document.RootElement;
            string? deletedAt = root.TryGetProperty("deleted_at", out JsonElement deletedAtElement) &&
                                deletedAtElement.ValueKind != JsonValueKind.Null
                ? deletedAtElement.GetString()
                : null;
            string? mergedIntoItemId = root.TryGetProperty("merged_into_item_id", out JsonElement mergedElement) &&
                                       mergedElement.ValueKind != JsonValueKind.Null
                ? mergedElement.GetString()
                : null;
            return new ItemBranchStateOverride(deletedAt, mergedIntoItemId);
        }
        catch (JsonException)
        {
            return new ItemBranchStateOverride(null, null);
        }
    }

    private static string CreateConflictId(SnapshotBranchInspectionInfo branch, string conflictCode, string objectId)
    {
        return $"{branch.BranchId}:{conflictCode}:{objectId}";
    }

    /// <summary>
    /// Reads a document's stored page-map definition JSON, or null when the database predates
    /// migration 048 or the document has no map.
    /// </summary>
    private static async Task<bool> IsPageMapConflictCurrentAsync(
        SqliteConnection source,
        SqliteConnection target,
        ConflictDescriptor conflict)
    {
        string? incoming = await ReadPageMapDefinitionAsync(source, conflict.ObjectId);
        string? local = await ReadPageMapDefinitionAsync(target, conflict.ObjectId);
        return incoming is not null && local is not null &&
               conflict.LocalSnapshot == SummarizePageMap(local) &&
               conflict.IncomingSnapshot == SummarizePageMap(incoming);
    }

    private static async Task<string?> ReadPageMapDefinitionAsync(DbConnection connection, string documentId)
    {
        int tableCount = await connection.ExecuteScalarAsync<int>(
            "select count(1) from sqlite_master where type = 'table' and name = 'document_page_maps';");
        if (tableCount == 0)
        {
            return null;
        }

        return await connection.ExecuteScalarAsync<string?>(
            "select definition_json from document_page_maps where document_instance_id = @Id;",
            new { Id = documentId });
    }

    private static string SummarizePageMap(string definitionJson)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(definitionJson);
            JsonElement root = document.RootElement;
            int physicalRules = root.TryGetProperty("physical_rules", out JsonElement physical)
                ? physical.GetArrayLength()
                : 0;
            int logicalRules = root.TryGetProperty("logical_rules", out JsonElement logical)
                ? logical.GetArrayLength()
                : 0;
            int labels = root.TryGetProperty("page_labels", out JsonElement labelElement)
                ? labelElement.GetArrayLength()
                : 0;
            int chapters = root.TryGetProperty("chapters", out JsonElement chapterElement)
                ? chapterElement.GetArrayLength()
                : 0;
            return JsonSerializer.Serialize(new
            {
                physical_rules = physicalRules,
                logical_rules = logicalRules,
                page_labels = labels,
                top_level_chapters = chapters,
                content_sha256 = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(definitionJson)))
            });
        }
        catch (JsonException)
        {
            return "{\"unparseable\":true}";
        }
    }

    private async Task<ConflictDescriptor[]> FindSupersededConflictsAsync(
        BranchImportPlan plan,
        CancellationToken cancellationToken)
    {
        ConflictDescriptor[] resolved = plan.Conflicts.Where(conflict =>
                conflict.ResolutionStatus is ConflictResolutionStatus.Resolved or ConflictResolutionStatus.Ignored)
            .ToArray();
        if (resolved.Length == 0)
        {
            return [];
        }

        List<ConflictDescriptor> superseded = new();
        await using SqliteConnection source = OpenRead(plan.SourceBranch.StagingDatabasePath);
        await using SqliteConnection target = _target.CreateConnection();
        await target.OpenAsync(cancellationToken);

        foreach (ConflictDescriptor conflict in resolved)
        {
            bool unchanged = conflict.ConflictCode switch
            {
                ConflictCode.SameIdDifferentContent => await IsSameItemConflictCurrentAsync(source, target, conflict),
                ConflictCode.PrimaryDocumentConflict => await IsPrimaryDocumentConflictCurrentAsync(source, target,
                    conflict),
                ConflictCode.ItemLevelBranch => await IsItemLevelConflictCurrentAsync(source, target, conflict),
                ConflictCode.DocumentPageMapConflict => await IsPageMapConflictCurrentAsync(source, target, conflict),
                _ => true
            };
            if (!unchanged)
            {
                superseded.Add(conflict with { ResolutionStatus = ConflictResolutionStatus.Superseded });
            }
        }

        return superseded.ToArray();
    }

    private static async Task<bool> IsSameItemConflictCurrentAsync(
        SqliteConnection source,
        SqliteConnection target,
        ConflictDescriptor conflict)
    {
        ItemContent? incoming = await source.QuerySingleOrDefaultAsync<ItemContent>(
            "select item_id Id, title Title, item_type ItemType from items where item_id = @Id;",
            new { Id = conflict.ObjectId });
        ItemContent? local = await target.QuerySingleOrDefaultAsync<ItemContent>(
            "select item_id Id, title Title, item_type ItemType from items where item_id = @Id;",
            new { Id = conflict.ObjectId });
        return incoming is not null && local is not null &&
               conflict.LocalSnapshot == JsonSerializer.Serialize(new
               {
                   title = local.Title,
                   item_type = local.ItemType
               }) &&
               conflict.IncomingSnapshot == JsonSerializer.Serialize(new
               {
                   title = incoming.Title,
                   item_type = incoming.ItemType
               });
    }

    private static async Task<bool> IsPrimaryDocumentConflictCurrentAsync(
        SqliteConnection source,
        SqliteConnection target,
        ConflictDescriptor conflict)
    {
        string? incomingItemId = await source.ExecuteScalarAsync<string?>(
            "select item_id from document_instances where document_instance_id = @Id and is_primary = 1;",
            new { Id = conflict.ObjectId });
        if (string.IsNullOrWhiteSpace(incomingItemId))
        {
            return false;
        }

        string? localPrimaryId = await target.ExecuteScalarAsync<string?>(
            """
            select document_instance_id
            from document_instances
            where item_id = @ItemId and is_primary = 1
            limit 1;
            """,
            new { ItemId = incomingItemId });
        return !string.IsNullOrWhiteSpace(localPrimaryId) &&
               conflict.LocalSnapshot == JsonSerializer.Serialize(new
               {
                   item_id = incomingItemId,
                   primary_document_id = localPrimaryId
               }) &&
               conflict.IncomingSnapshot == JsonSerializer.Serialize(new
               {
                   item_id = incomingItemId,
                   primary_document_id = conflict.ObjectId
               });
    }

    private static async Task<bool> IsItemLevelConflictCurrentAsync(
        SqliteConnection source,
        SqliteConnection target,
        ConflictDescriptor conflict)
    {
        ItemBranchStateOverride? localState = ReadItemBranchState(conflict.LocalSnapshot);
        ItemBranchStateOverride? incomingState = ReadItemBranchState(conflict.IncomingSnapshot);
        if (localState is null || incomingState is null)
        {
            return false;
        }

        ItemContent? currentIncoming = await source.QuerySingleOrDefaultAsync<ItemContent>(
            "select item_id Id, title Title, item_type ItemType, deleted_at DeletedAt, merged_into_item_id MergedIntoItemId from items where item_id = @Id;",
            new { Id = conflict.ObjectId });
        ItemContent? currentLocal = await target.QuerySingleOrDefaultAsync<ItemContent>(
            "select item_id Id, title Title, item_type ItemType, deleted_at DeletedAt, merged_into_item_id MergedIntoItemId from items where item_id = @Id;",
            new { Id = conflict.ObjectId });
        return MatchesItemBranchState(localState, currentLocal) &&
               MatchesItemBranchState(incomingState, currentIncoming);
    }

    private static ItemBranchStateOverride? ReadItemBranchState(string? snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(snapshot);
            JsonElement root = document.RootElement;
            string? deletedAt = root.TryGetProperty("deleted_at", out JsonElement deletedAtElement) &&
                                deletedAtElement.ValueKind != JsonValueKind.Null
                ? deletedAtElement.GetString()
                : null;
            string? mergedIntoItemId = root.TryGetProperty("merged_into_item_id", out JsonElement mergedElement) &&
                                       mergedElement.ValueKind != JsonValueKind.Null
                ? mergedElement.GetString()
                : null;
            return new ItemBranchStateOverride(deletedAt, mergedIntoItemId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool MatchesItemBranchState(ItemBranchStateOverride state, ItemContent? item)
    {
        bool isDeleted = !string.IsNullOrWhiteSpace(state.DeletedAt);
        bool isMerged = !string.IsNullOrWhiteSpace(state.MergedIntoItemId);
        bool itemDeleted = !string.IsNullOrWhiteSpace(item?.DeletedAt);
        bool itemMerged = !string.IsNullOrWhiteSpace(item?.MergedIntoItemId);
        if (isDeleted != itemDeleted || isMerged != itemMerged)
        {
            return false;
        }

        return !isMerged || state.MergedIntoItemId == item!.MergedIntoItemId;
    }

    private static async Task<string[]> GetSelectedDocumentsForItemAsync(
        BranchImportPlan plan,
        string itemId,
        CancellationToken cancellationToken)
    {
        if (plan.DocumentInstancesToImport.Count == 0)
        {
            return [];
        }

        await using SqliteConnection source = OpenRead(plan.SourceBranch.StagingDatabasePath);
        IEnumerable<string> documents = await source.QueryAsync<string>(
            """
            select document_instance_id
            from document_instances
            where item_id = @ItemId
              and document_instance_id in @DocumentIds;
            """,
            new
            {
                ItemId = itemId,
                DocumentIds = plan.DocumentInstancesToImport.Select(document => document.ToString()).ToArray()
            });
        cancellationToken.ThrowIfCancellationRequested();
        return documents.ToArray();
    }

    private sealed class ItemRow
    {
        public string ItemId { get; set; } = "";
        public string Title { get; set; } = "";
        public string ItemType { get; set; } = "";
        public string? Date { get; set; }
        public string CreatorsJson { get; set; } = "";
        public int DocumentCount { get; set; }
        public int OcrCount { get; set; }
        public int SearchCount { get; set; }
    }

    private sealed class DocRow
    {
        public string DocumentId { get; set; } = "";
        public string ItemId { get; set; } = "";
        public string? Title { get; set; }
        public string InstanceType { get; set; } = "";
        public int IsPrimary { get; set; }
        public string SourceStatus { get; set; } = "";
        public int Pages { get; set; }
        public int Revisions { get; set; }
        public int Units { get; set; }
    }

    private sealed class ItemContent
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string ItemType { get; set; } = "";
        public string? DeletedAt { get; set; }
        public string? MergedIntoItemId { get; set; }
    }

    private sealed class SettingRecordRow
    {
        public string SettingKey { get; set; } = "";
        public int SchemaVersion { get; set; }
        public string Value { get; set; } = "";
        public long Revision { get; set; }
        public string UpdatedAt { get; set; } = "";
        public string UpdatedByDeviceId { get; set; } = "";
        public string MergePolicy { get; set; } = "";

        public SettingRecord ToRecord()
        {
            return new SettingRecord(SettingKey, SchemaVersion, Value, Revision, DateTimeOffset.Parse(UpdatedAt),
                UpdatedByDeviceId, MergePolicy);
        }
    }

    private sealed record DocumentContent(
        string Id,
        string ItemId,
        string? FileAssetId,
        string? Title,
        string InstanceType);
}
