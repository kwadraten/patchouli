using System.Globalization;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.Host.Composition;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibraryItemLifecycleUseCases(HostServices services) : ILibraryItemLifecycleUseCases
{
    private const int MaxListEntries = 5000;
    private const int MaxImportEntries = 500;
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<ItemMetadata>> CreateItemAsync(string itemType, string title,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<ItemMetadata> created = await services.Items.CreateItemAsync(itemType, title,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return created.IsSuccess ? created : Failure<ItemMetadata>(created.ErrorCode);
        }, cancellationToken);
    }

    public Task<Result<int>> SoftDeleteItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return ApplyBatchAsync(itemIds, services.Items.DeleteItemsAsync, cancellationToken);
    }

    public Task<Result<IReadOnlyList<LibraryTrashItemSummary>>> ListTrashItemsAsync(
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<LibraryItemPage> result = await services.LibraryItems.ListTrashedRowsAsync(
                MaxListEntries, null, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return Failure<IReadOnlyList<LibraryTrashItemSummary>>(result.ErrorCode);
            }

            if (result.Value.HasMore)
            {
                return Result<IReadOnlyList<LibraryTrashItemSummary>>.Failure(AppErrorCodes.InvalidState,
                    "The trash exceeds the lifecycle list limit.");
            }

            List<LibraryTrashItemSummary> items = new(result.Value.Rows.Count);
            foreach (LibraryItemRow row in result.Value.Rows)
            {
                if (!DateTimeOffset.TryParse(row.DeletedAt, CultureInfo.InvariantCulture, DateTimeStyles.None,
                        out DateTimeOffset deletedAt))
                {
                    return Result<IReadOnlyList<LibraryTrashItemSummary>>.Failure(AppErrorCodes.InvalidState,
                        "A trash item has an invalid deletion timestamp.");
                }

                items.Add(new LibraryTrashItemSummary(row.ItemId, row.Title, row.ItemType, row.Authors,
                    row.Year, deletedAt));
            }

            return Result<IReadOnlyList<LibraryTrashItemSummary>>.Success(items);
        }, cancellationToken);
    }

    public Task<Result<int>> RestoreItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return ApplyBatchAsync(itemIds, services.Items.RestoreItemsAsync, cancellationToken);
    }

    public Task<Result<int>> PurgeItemsAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        return ApplyBatchAsync(itemIds, (ids, token) => services.PurgeItems.PurgeItemsAsync(ids, token),
            cancellationToken);
    }

    public Task<Result<ItemId>> MergeItemsAsync(ItemId survivorItemId, IReadOnlyList<ItemId> sourceItemIds,
        CancellationToken cancellationToken = default)
    {
        ItemId[] sources = sourceItemIds.Distinct().ToArray();
        return _execution.RunAsync(async () =>
        {
            if (sources.Length == 0 || sources.Contains(survivorItemId))
            {
                return Result<ItemId>.Failure(AppErrorCodes.ValidationFailed,
                    "Select at least one source item distinct from the survivor.");
            }

            foreach (ItemId source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Result merged = await services.MergeItems.MergeAsync(source, survivorItemId, [],
                    static _ => false, cancellationToken).ConfigureAwait(false);
                if (merged.IsFailure)
                {
                    return Failure<ItemId>(merged.ErrorCode);
                }
            }

            return Result<ItemId>.Success(survivorItemId);
        }, cancellationToken);
    }

    public Task<Result<LibraryDuplicateDetectionResult>> DetectDuplicatesAsync(
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => DetectDuplicatesCoreAsync(cancellationToken), cancellationToken);
    }

    public Task<Result<string>> ExportBiblatexAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        ItemId[] ids = itemIds.Distinct().ToArray();
        return _execution.RunAsync(async () =>
        {
            List<ItemMetadata> items = new(ids.Length);
            foreach (ItemId id in ids)
            {
                Result<ItemMetadata> item = await services.Items.GetItemAsync(id, cancellationToken)
                    .ConfigureAwait(false);
                if (item.IsFailure)
                {
                    return Failure<string>(item.ErrorCode);
                }

                items.Add(item.Value);
            }

            // The shared export mapper preserves custom BibLaTeX fields. Filter file references
            // in its structured output before passing entries to the shared writer.
            Result<IReadOnlyList<BiblatexWriteEntryDto>> mapped = BiblatexExportMapper.MapItems(items);
            if (mapped.IsFailure)
            {
                return Failure<string>(mapped.ErrorCode);
            }

            BiblatexWriteEntryDto[] entries = mapped.Value
                .Select(static entry => entry with { Fields = BibliographicFields(entry.Fields) }).ToArray();
            Result<string> written = await services.BiblatexHelper.WriteAsync(entries, cancellationToken)
                .ConfigureAwait(false);
            return written.IsSuccess ? written : Failure<string>(written.ErrorCode);
        }, cancellationToken);
    }

    public Task<Result<LibraryBiblatexImportTextResult>> ImportBiblatexTextAsync(string biblatexText,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => ImportBiblatexCoreAsync(biblatexText, cancellationToken), cancellationToken);
    }

    public Task<Result<LibraryMetadataLookupBatchResult>> LookupMetadataBatchAsync(IReadOnlyList<ItemId> itemIds,
        CancellationToken cancellationToken = default)
    {
        ItemId[] ids = itemIds.Distinct().ToArray();
        return _execution.RunAsync(async () =>
        {
            Result<MetadataBatchResult> result = await services.MetadataLookup.LookupAndApplyBatchAsync(ids,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.IsFailure
                ? Failure<LibraryMetadataLookupBatchResult>(result.ErrorCode)
                : Result<LibraryMetadataLookupBatchResult>.Success(new LibraryMetadataLookupBatchResult(ids.Length,
                    result.Value.SucceededCount, result.Value.FailedCount, null));
        }, cancellationToken);
    }

    public Task<Result<LibraryFullTranslationEnqueueResult>> StartFullTranslationAsync(DocumentInstanceId documentId,
        string? targetLanguage = null, CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<TranslationRunStatus> result = await services.TranslationRuns.StartAsync(
                    new TranslationRunStartRequest(documentId, [], targetLanguage), cancellationToken)
                .ConfigureAwait(false);
            return result.IsFailure
                ? Failure<LibraryFullTranslationEnqueueResult>(result.ErrorCode)
                : Result<LibraryFullTranslationEnqueueResult>.Success(new LibraryFullTranslationEnqueueResult(
                    result.Value.RunId, result.Value.DocumentInstanceId, result.Value.State.ToString()));
        }, cancellationToken);
    }

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    private Task<Result<int>> ApplyBatchAsync(IReadOnlyList<ItemId> itemIds,
        Func<IReadOnlyList<ItemId>, CancellationToken, Task<Result>> apply, CancellationToken cancellationToken)
    {
        ItemId[] ids = itemIds.Distinct().ToArray();
        return _execution.RunAsync(async () =>
        {
            Result result = await apply(ids, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess ? Result<int>.Success(ids.Length) : Failure<int>(result.ErrorCode);
        }, cancellationToken);
    }

    private async Task<Result<LibraryDuplicateDetectionResult>> DetectDuplicatesCoreAsync(
        CancellationToken cancellationToken)
    {
        Result<LibraryMetadata> before = await services.Library.GetCurrentLibraryAsync(cancellationToken)
            .ConfigureAwait(false);
        if (before.IsFailure)
        {
            return Failure<LibraryDuplicateDetectionResult>(before.ErrorCode);
        }

        IReadOnlyList<DuplicateItemPair> matches = await services.DuplicateItemDetection
            .FindDuplicatesAsync(cancellationToken).ConfigureAwait(false);
        if (matches.Count > MaxListEntries)
        {
            return Result<LibraryDuplicateDetectionResult>.Failure(AppErrorCodes.InvalidState,
                "The duplicate pairs exceed the lifecycle list limit.");
        }

        ItemId[] ids = matches.SelectMany(static pair => new[] { pair.ItemIdA, pair.ItemIdB }).Distinct().ToArray();
        Dictionary<ItemId, string> titles = new(ids.Length);
        foreach (ItemId[] batch in ids.Chunk(500))
        {
            Result<IReadOnlyList<LibraryItemRow>> rows = await services.LibraryItems
                .GetRowsByIdsAsync(batch, cancellationToken).ConfigureAwait(false);
            if (rows.IsFailure)
            {
                return Failure<LibraryDuplicateDetectionResult>(rows.ErrorCode);
            }

            foreach (LibraryItemRow row in rows.Value)
            {
                titles.Add(row.ItemId, row.Title);
            }
        }

        Result<LibraryMetadata> after = await services.Library.GetCurrentLibraryAsync(cancellationToken)
            .ConfigureAwait(false);
        if (after.IsFailure)
        {
            return Failure<LibraryDuplicateDetectionResult>(after.ErrorCode);
        }

        // The detector and title query use separate connections. Only publish a stable observation.
        LibraryWatermark watermark = new(before.Value.LibraryId, before.Value.LibraryRevision);
        if (after.Value.LibraryId != watermark.LibraryId || after.Value.LibraryRevision != watermark.LibraryRevision ||
            titles.Count != ids.Length)
        {
            return Result<LibraryDuplicateDetectionResult>.Failure(SessionErrorCodes.Unavailable,
                "The library changed during duplicate detection.");
        }

        LibraryDuplicatePair[] pairs = matches.Select(pair => new LibraryDuplicatePair(
                pair.ItemIdA, titles[pair.ItemIdA], pair.ItemIdB, titles[pair.ItemIdB], string.Join(", ", pair.Reasons),
                1))
            .ToArray();
        return Result<LibraryDuplicateDetectionResult>.Success(new LibraryDuplicateDetectionResult(pairs, watermark));
    }

    private async Task<Result<LibraryBiblatexImportTextResult>> ImportBiblatexCoreAsync(string text,
        CancellationToken cancellationToken)
    {
        IBiblatexImportService biblatex = services.BiblatexImport;
        Result<IReadOnlyList<BiblatexEntryDto>> parsed = await biblatex.ParseTextAsync(text, cancellationToken)
            .ConfigureAwait(false);
        if (parsed.IsFailure)
        {
            return Failure<LibraryBiblatexImportTextResult>(parsed.ErrorCode);
        }

        if (parsed.Value.Count > MaxImportEntries)
        {
            return Result<LibraryBiblatexImportTextResult>.Failure(AppErrorCodes.ValidationFailed,
                "The BibLaTeX text contains too many entries.");
        }

        // A null base directory alone still lets the importer open absolute attachment paths.
        BiblatexEntryDto[] entries = parsed.Value.Select(static entry => entry with
        {
            File = null, Fields = BibliographicFields(entry.Fields)
        }).ToArray();
        Result<BiblatexBatchImportPreview> preview = await biblatex.PreviewBatchAsync(entries, cancellationToken)
            .ConfigureAwait(false);
        if (preview.IsFailure)
        {
            return Failure<LibraryBiblatexImportTextResult>(preview.ErrorCode);
        }

        BiblatexBatchImportPlan plan = preview.Value.Plan;
        BiblatexSourceMatchGroup[] groups = plan.Groups.Where(static group => group.Candidates.Count <= 1).ToArray();
        int skipped = plan.Groups.Count - groups.Length;
        if (groups.Length == 0)
        {
            return Result<LibraryBiblatexImportTextResult>.Success(
                new LibraryBiblatexImportTextResult(0, 0, skipped, []));
        }

        Dictionary<string, string> choices = new(StringComparer.Ordinal);
        foreach (BiblatexSourceMatchGroup group in groups)
        {
            if (!choices.TryAdd(group.Source.SourceEntryKey, group.Candidates.SingleOrDefault()?.ItemId ?? "new"))
            {
                return Result<LibraryBiblatexImportTextResult>.Failure(AppErrorCodes.ValidationFailed,
                    "BibLaTeX entry keys must be unique.");
            }
        }

        Result<BiblatexImportApplyResult> applied = await biblatex.ApplyBatchAsync(
            plan with { Groups = groups }, choices, null, cancellationToken).ConfigureAwait(false);
        if (applied.IsFailure)
        {
            return Failure<LibraryBiblatexImportTextResult>(applied.ErrorCode);
        }

        BiblatexImportApplyResult result = applied.Value;
        ItemId[] affected = result.CreatedItemIds.Concat(result.UpdatedItemIds).Select(ItemId.Parse).Distinct()
            .ToArray();
        return Result<LibraryBiblatexImportTextResult>.Success(new LibraryBiblatexImportTextResult(
            result.CreatedItemIds.Count, result.UpdatedItemIds.Count, skipped, affected));
    }

    private static IReadOnlyDictionary<string, string> BibliographicFields(IReadOnlyDictionary<string, string> fields)
    {
        return fields.Where(static field => field.Key.Trim().ToLowerInvariant() switch
        {
            "file" or "files" or "filename" or "filepath" or "file_path" or "path" or "source-path" or "source_path" or
                "local-path" or "local_path" or "attachment" or "attachments" => false,
            "url" => !IsLocalReference(field.Value),
            _ => true
        }).ToDictionary(static field => field.Key, static field => field.Value, StringComparer.Ordinal);
    }

    private static bool IsLocalReference(string value)
    {
        string trimmed = value.Trim();
        return trimmed.StartsWith('/') || trimmed.StartsWith('\\') ||
               (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && uri.IsFile);
    }

    private static Result<T> Failure<T>(string? code)
    {
        return Result<T>.Failure(code ?? SessionErrorCodes.Unavailable, "The item lifecycle operation failed.");
    }
}
