using System.Data.Common;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Files;

namespace Patchouli.Infrastructure.Import;

public sealed record PdfImportPagePlaceholder(
    int PageIndex,
    string DiagnosticCode,
    string Reason);

public sealed record PdfImportBatch(
    DateTimeOffset Now,
    FileAsset FileAsset,
    string NormalizedFilePath,
    ItemMetadata Item,
    IReadOnlyList<ItemCreatorInput> Creators,
    IReadOnlyList<ItemDateInput> Dates,
    DocumentInstance DocumentInstance,
    IReadOnlyList<Page> Pages,
    IReadOnlyList<PdfImportPagePlaceholder> PagePlaceholders,
    PeerImportOperation? Operation = null);

/// <summary>
/// Issue #59 M3: one attachment-mode atomic import. The document instance attaches to an
/// EXISTING item (no item rows are created); the writer decides primary semantics from the
/// item's existing documents inside the same transaction.
/// </summary>
public sealed record AttachmentImportBatch(
    DateTimeOffset Now,
    FileAsset FileAsset,
    string NormalizedFilePath,
    ItemId ParentItemId,
    DocumentInstance DocumentInstance,
    IReadOnlyList<Page> Pages,
    IReadOnlyList<PdfImportPagePlaceholder> PagePlaceholders);

public sealed record PdfImportCommitResult(
    FileAssetId FileAssetId,
    FileImportOwner? ExistingOwner,
    PeerImportReceipt? Receipt = null);

/// <summary>Commit outcome of <see cref="ImportBatchWriter.CommitAttachmentAsync"/>.</summary>
/// <param name="AlreadyPresent">True when the same content was already attached to the same
/// item (idempotent); <paramref name="DocumentInstanceId"/> is that existing instance.</param>
public sealed record PdfAttachmentCommitResult(
    FileAssetId FileAssetId,
    DocumentInstanceId DocumentInstanceId,
    bool AlreadyPresent);

public sealed class ImportBatchWriter
{
    private const int PageWriteBatchSize = 500;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly ILibraryRevisionService? _revisions;

    public ImportBatchWriter(SqliteConnectionFactory connectionFactory, ILibraryRevisionService? revisions = null)
    {
        _connectionFactory = connectionFactory;
        _revisions = revisions;
    }

    public async Task<Result<FileImportOwner?>> TryReuseAsync(
        FileAsset fileAsset, string normalizedPath, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileAsset.FullBlake3))
        {
            return Result<FileImportOwner?>.Failure(AppErrorCodes.ValidationFailed,
                "Automatic import requires verified file content.");
        }

        try
        {
            await using (SqliteConnection read = _connectionFactory.CreateReadConnection())
            {
                await read.OpenAsync(cancellationToken);
                if (await FileImportDeduplication.FindOwnerAsync(read, null, fileAsset.LibraryId,
                        fileAsset.FileAssetId, fileAsset.FullBlake3, cancellationToken) is null)
                {
                    return Result<FileImportOwner?>.Success(null);
                }
            }

            using IDisposable writeLease = await _connectionFactory.EnterWriteAsync(cancellationToken);
            await using SqliteConnection connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
            FileImportOwner? owner = await FileImportDeduplication.FindOwnerAsync(connection, transaction,
                fileAsset.LibraryId, fileAsset.FileAssetId, fileAsset.FullBlake3, cancellationToken);
            if (owner is not null)
            {
                Result<LibraryChangeSet?> revision = await UpdateExistingFileAsync(
                    connection, transaction, owner, fileAsset, normalizedPath, now, cancellationToken);
                if (revision.IsFailure)
                {
                    return Result<FileImportOwner?>.Failure(revision.ErrorCode!, revision.ErrorMessage!);
                }

                await transaction.CommitAsync(cancellationToken);
                PublishRevision(revision.Value);
                return Result<FileImportOwner?>.Success(owner);
            }

            await transaction.CommitAsync(cancellationToken);
            return Result<FileImportOwner?>.Success(owner);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.import-batch"))
        {
            return Result<FileImportOwner?>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    public async Task<Result<PdfImportCommitResult>> CommitAsync(PdfImportBatch batch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(batch.FileAsset.FullBlake3))
        {
            return Result<PdfImportCommitResult>.Failure(AppErrorCodes.ValidationFailed,
                "Automatic import requires verified file content.");
        }

        try
        {
            using IDisposable writeLease = await _connectionFactory.EnterWriteAsync(cancellationToken);
            await using SqliteConnection connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            FileAsset fileAsset = batch.FileAsset;
            PeerImportReceiptStore? receipts =
                batch.Operation is null ? null : new PeerImportReceiptStore(_connectionFactory);
            if (receipts is not null)
            {
                Result<PeerImportReceipt?> replay = await receipts.ReadAsync(connection, transaction,
                    fileAsset.LibraryId, batch.Operation!, cancellationToken);
                if (replay.IsFailure)
                {
                    return Result<PdfImportCommitResult>.Failure(replay.ErrorCode!, replay.ErrorMessage!);
                }

                if (replay.Value is { } saved)
                {
                    return Result<PdfImportCommitResult>.Success(new PdfImportCommitResult(fileAsset.FileAssetId, null,
                        saved));
                }
            }

            // Recheck in the same single-writer transaction that creates the item, closing
            // the race between concurrent importers' optimistic probes.
            FileImportOwner? owner = await FileImportDeduplication.FindOwnerAsync(connection, transaction,
                fileAsset.LibraryId, fileAsset.FileAssetId, fileAsset.FullBlake3, cancellationToken);
            if (owner is not null)
            {
                Result<LibraryChangeSet?> duplicateRevision = await UpdateExistingFileAsync(
                    connection, transaction, owner, fileAsset, batch.NormalizedFilePath, batch.Now, cancellationToken);
                if (duplicateRevision.IsFailure)
                {
                    return Result<PdfImportCommitResult>.Failure(duplicateRevision.ErrorCode!,
                        duplicateRevision.ErrorMessage!);
                }

                Result<PeerImportReceipt?> receipt = await RecordReceiptAsync(connection, transaction, batch, owner,
                    duplicateRevision.Value, receipts, cancellationToken);
                if (receipt.IsFailure)
                {
                    return Result<PdfImportCommitResult>.Failure(receipt.ErrorCode!, receipt.ErrorMessage!);
                }

                await transaction.CommitAsync(cancellationToken);
                PublishRevision(duplicateRevision.Value);
                return Result<PdfImportCommitResult>.Success(new PdfImportCommitResult(
                    FileAssetId.Parse(owner.FileAssetId), owner, receipt.Value));
            }

            Result<FileAsset> written = await WriteFileAssetAsync(connection, transaction, fileAsset,
                batch.NormalizedFilePath, batch.Now, cancellationToken);
            if (written.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<PdfImportCommitResult>.Failure(written.ErrorCode!, written.ErrorMessage!);
            }

            fileAsset = written.Value;

            await connection.ExecuteAsync(
                """
                insert into items (
                    item_id, library_id, item_type, citation_key, title, subtitle, title_short, creators_json, date,
                    publication_title, container_title_short, collection_title, publisher, place, edition, genre,
                    number, chapter_number, volume, version, issue, pages, language, status, note, abstract,
                    tags_json, collections_json, custom_fields_json, created_at, updated_at, deleted_at
                )
                values (
                    @ItemId, @LibraryId, @ItemType, @CitationKey, @Title, @Subtitle, @TitleShort, @CreatorsJson, @Date,
                    @PublicationTitle, @ContainerTitleShort, @CollectionTitle, @Publisher, @Place, @Edition, @Genre,
                    @Number, @ChapterNumber, @Volume, @Version, @Issue, @Pages, @Language, @Status, @Note, @Abstract,
                    @TagsJson, @CollectionsJson, @CustomFieldsJson, @CreatedAt, @UpdatedAt, null
                );
                """,
                ItemService.ToParameters(batch.Item),
                transaction);

            await ItemService.ReplaceCreatorsAsync(
                connection, transaction, batch.Item.ItemId, batch.Creators, batch.Now);
            await ItemService.ReplaceDatesAsync(
                connection, transaction, batch.Item.ItemId, batch.Dates, batch.Now);

            await connection.ExecuteAsync(
                """
                insert into document_instances (
                    document_instance_id, item_id, file_asset_id, title, instance_type,
                    is_primary, status, created_at, updated_at
                )
                values (
                    @DocumentInstanceId, @ItemId, @FileAssetId, @Title, @InstanceType,
                    @IsPrimary, @Status, @CreatedAt, @UpdatedAt
                );
                """,
                ToDocumentInstanceParameters(batch.DocumentInstance, fileAsset.FileAssetId),
                transaction);

            foreach (Page[] chunk in batch.Pages.Chunk(PageWriteBatchSize))
            {
                await InsertPagesAsync(connection, transaction, chunk);
            }

            foreach (PdfImportPagePlaceholder placeholder in batch.PagePlaceholders)
            {
                await InsertPagePlaceholderAsync(connection, transaction, batch.Pages, batch.DocumentInstance,
                    batch.Now,
                    placeholder);
            }

            Result<LibraryChangeSet?> revision = await IncrementRevisionAsync(connection, transaction,
                batch.NormalizedFilePath, batch.Item.ItemId, batch.DocumentInstance.DocumentInstanceId, batch.Pages,
                cancellationToken);
            if (revision.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<PdfImportCommitResult>.Failure(revision.ErrorCode!, revision.ErrorMessage!);
            }

            Result<PeerImportReceipt?> committedReceipt = await RecordReceiptAsync(connection, transaction, batch, null,
                revision.Value, receipts, cancellationToken);
            if (committedReceipt.IsFailure)
            {
                return Result<PdfImportCommitResult>.Failure(committedReceipt.ErrorCode!,
                    committedReceipt.ErrorMessage!);
            }

            await transaction.CommitAsync(cancellationToken);
            PublishRevision(revision.Value);
            return Result<PdfImportCommitResult>.Success(new PdfImportCommitResult(fileAsset.FileAssetId, null,
                committedReceipt.Value));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.import-batch"))
        {
            return Result<PdfImportCommitResult>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Issue #59 M3: attaches a verified file to an EXISTING item in one transaction —FileAsset
    /// registration, known location, document instance (with the same primary semantics as the
    /// attach service: the item's first document becomes its primary), every page and the
    /// placeholder revisions. Content already attached to the target item is idempotent; content
    /// owned by a different item is an explicit conflict that writes nothing.
    /// </summary>
    public async Task<Result<PdfAttachmentCommitResult>> CommitAttachmentAsync(
        AttachmentImportBatch batch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(batch.FileAsset.FullBlake3))
        {
            return Result<PdfAttachmentCommitResult>.Failure(AppErrorCodes.ValidationFailed,
                "Automatic import requires verified file content.");
        }

        try
        {
            using IDisposable writeLease = await _connectionFactory.EnterWriteAsync(cancellationToken);
            await using SqliteConnection connection = _connectionFactory.CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

            ItemProbeRow? item = await connection.QuerySingleOrDefaultAsync<ItemProbeRow>(
                "select item_id as ItemId, library_id as LibraryId from items where item_id = @ItemId;",
                new { ItemId = batch.ParentItemId.ToString() },
                transaction);
            if (item is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<PdfAttachmentCommitResult>.Failure(AppErrorCodes.NotFound,
                    "The parent item was not found.");
            }

            if (!string.Equals(item.LibraryId, batch.FileAsset.LibraryId.ToString(), StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<PdfAttachmentCommitResult>.Failure(
                    AppErrorCodes.LibraryMismatch,
                    "The parent item belongs to a different library than the uploaded file.");
            }

            FileImportOwner? owner = await FileImportDeduplication.FindOwnerAsync(connection, transaction,
                batch.FileAsset.LibraryId, batch.FileAsset.FileAssetId, batch.FileAsset.FullBlake3, cancellationToken);
            if (owner is not null)
            {
                if (!string.Equals(owner.ItemId, batch.ParentItemId.ToString(), StringComparison.Ordinal))
                {
                    // The same FileAsset must not silently gain a second owning item through the
                    // capture path: the metadata batch is already committed, so the attachment
                    // fails explicitly and can be retried against the owning item.
                    await transaction.RollbackAsync(cancellationToken);
                    return Result<PdfAttachmentCommitResult>.Failure(PdfAttachmentImportStatuses.Conflict,
                        "The same file content is already attached to another item.");
                }

                // A verified exact-repeat attachment is not a location observation: do not refresh
                // timestamps, rewrite known locations, or publish a spurious Library revision.
                bool unchanged = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                    """
                    select exists(select 1 from file_assets f
                        join known_file_locations k on k.file_asset_id=f.file_asset_id and k.path=@Path
                        where f.file_asset_id=@Id and f.library_id=@Library and f.original_path=@Path
                            and f.size_bytes=@Size and f.mtime_utc=@Mtime and f.quick_hash=@Quick
                            and f.full_blake3=@Full and f.status='available' and k.status='available');
                    """, new
                    {
                        Id = owner.FileAssetId, Library = batch.FileAsset.LibraryId.ToString(),
                        Path = batch.NormalizedFilePath,
                        Size = batch.FileAsset.SizeBytes,
                        Mtime = batch.FileAsset.MtimeUtc?.ToUniversalTime().ToString("O"),
                        Quick = batch.FileAsset.QuickHash, Full = batch.FileAsset.FullBlake3
                    }, transaction, cancellationToken: cancellationToken));
                Result<LibraryChangeSet?> idempotentRevision = unchanged
                    ? Result<LibraryChangeSet?>.Success(null)
                    : await UpdateExistingFileAsync(
                        connection, transaction, owner, batch.FileAsset, batch.NormalizedFilePath, batch.Now,
                        cancellationToken);
                if (idempotentRevision.IsFailure)
                {
                    return Result<PdfAttachmentCommitResult>.Failure(idempotentRevision.ErrorCode!,
                        idempotentRevision.ErrorMessage!);
                }

                await transaction.CommitAsync(cancellationToken);
                PublishRevision(idempotentRevision.Value);
                return Result<PdfAttachmentCommitResult>.Success(new PdfAttachmentCommitResult(
                    FileAssetId.Parse(owner.FileAssetId), DocumentInstanceId.Parse(owner.DocumentInstanceId), true));
            }

            Result<FileAsset> written = await WriteFileAssetAsync(connection, transaction, batch.FileAsset,
                batch.NormalizedFilePath, batch.Now, cancellationToken);
            if (written.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<PdfAttachmentCommitResult>.Failure(written.ErrorCode!, written.ErrorMessage!);
            }

            FileAsset fileAsset = written.Value;
            int existingCount = await connection.ExecuteScalarAsync<int>(
                "select count(1) from document_instances where item_id = @ItemId;",
                new { ItemId = batch.ParentItemId.ToString() },
                transaction);
            // The same attach rule as the document instance service: the item's first document
            // becomes its primary document; a later attachment is a non-primary supplement.
            bool shouldBePrimary = existingCount == 0;
            if (shouldBePrimary)
            {
                await connection.ExecuteAsync(
                    "update document_instances set is_primary = 0, updated_at = @UpdatedAt where item_id = @ItemId;",
                    new { UpdatedAt = FormatUtc(batch.Now), ItemId = batch.ParentItemId.ToString() },
                    transaction);
            }

            await connection.ExecuteAsync(
                """
                insert into document_instances (
                    document_instance_id, item_id, file_asset_id, title, instance_type,
                    is_primary, status, created_at, updated_at
                )
                values (
                    @DocumentInstanceId, @ItemId, @FileAssetId, @Title, @InstanceType,
                    @IsPrimary, @Status, @CreatedAt, @UpdatedAt
                );
                """,
                ToDocumentInstanceParameters(batch.DocumentInstance with { IsPrimary = shouldBePrimary },
                    fileAsset.FileAssetId),
                transaction);

            foreach (Page[] chunk in batch.Pages.Chunk(PageWriteBatchSize))
            {
                await InsertPagesAsync(connection, transaction, chunk);
            }

            foreach (PdfImportPagePlaceholder placeholder in batch.PagePlaceholders)
            {
                await InsertPagePlaceholderAsync(connection, transaction, batch.Pages, batch.DocumentInstance,
                    batch.Now,
                    placeholder);
            }

            Result<LibraryChangeSet?> revision = await IncrementRevisionAsync(connection, transaction,
                batch.NormalizedFilePath, batch.ParentItemId, batch.DocumentInstance.DocumentInstanceId, batch.Pages,
                cancellationToken);
            if (revision.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken);
                return Result<PdfAttachmentCommitResult>.Failure(revision.ErrorCode!, revision.ErrorMessage!);
            }

            await transaction.CommitAsync(cancellationToken);
            PublishRevision(revision.Value);
            return Result<PdfAttachmentCommitResult>.Success(new PdfAttachmentCommitResult(
                fileAsset.FileAssetId, batch.DocumentInstance.DocumentInstanceId, false));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (UnexpectedExceptionReporter.ReportCatch(exception,
                                              "infrastructure.import-batch"))
        {
            return Result<PdfAttachmentCommitResult>.Failure(AppErrorCodes.DatabaseError,
                $"Database operation failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Read-only content-owner probe: the item currently holding the content hash, if any. The
    /// attach workflow uses it to fail fast or skip page extraction; the commit re-checks inside
    /// its own transaction, so races stay covered.
    /// </summary>
    public async Task<FileImportOwner?> ProbeOwnerAsync(
        FileAsset fileAsset,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection read = _connectionFactory.CreateReadConnection();
        await read.OpenAsync(cancellationToken);
        return await FileImportDeduplication.FindOwnerAsync(read, null, fileAsset.LibraryId,
            fileAsset.FileAssetId, fileAsset.FullBlake3, cancellationToken);
    }

    /// <summary>
    /// Registers or refreshes the FileAsset row —content-id probe, cross-library check, re-id on
    /// a confirmed content change —and records the known location, inside the caller's single
    /// transaction. The returned asset carries the id actually written.
    /// </summary>
    private static async Task<Result<FileAsset>> WriteFileAssetAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        FileAsset fileAsset,
        string normalizedPath,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        FileAssetProbeRow? existing = await connection.QuerySingleOrDefaultAsync<FileAssetProbeRow>(
            "select library_id as LibraryId, full_blake3 as FullBlake3 from file_assets where file_asset_id = @FileAssetId;",
            new { FileAssetId = fileAsset.FileAssetId.ToString() },
            transaction);

        if (existing is not null)
        {
            if (LibraryId.Parse(existing.LibraryId) != fileAsset.LibraryId)
            {
                return Result<FileAsset>.Failure(
                    AppErrorCodes.LibraryMismatch,
                    "File content already exists in a different library.");
            }

            if (!string.Equals(existing.FullBlake3, fileAsset.FullBlake3, StringComparison.Ordinal))
            {
                // A confirmed content change can retain the old content-derived ID.
                // Preserve that source and allocate a distinct asset for the original content.
                fileAsset = fileAsset with { FileAssetId = FileAssetId.New() };
                existing = null;
            }
        }

        if (existing is not null)
        {
            await connection.ExecuteAsync(
                """
                update file_assets
                set size_bytes = @SizeBytes,
                    mtime_utc = @MtimeUtc,
                    quick_hash = @QuickHash,
                    full_blake3 = @FullBlake3,
                    status = @Status,
                    updated_at = @UpdatedAt
                where file_asset_id = @FileAssetId;
                """,
                new
                {
                    FileAssetId = fileAsset.FileAssetId.ToString(),
                    fileAsset.SizeBytes,
                    MtimeUtc = fileAsset.MtimeUtc?.ToUniversalTime().ToString("O"),
                    fileAsset.QuickHash,
                    fileAsset.FullBlake3,
                    fileAsset.Status,
                    UpdatedAt = FormatUtc(now)
                },
                transaction);
        }
        else
        {
            await connection.ExecuteAsync(
                """
                insert into file_assets (
                    file_asset_id, library_id, original_path, file_name, size_bytes,
                    mtime_utc, quick_hash, full_blake3, page_count, pdf_trailer_id,
                    status, created_at, updated_at
                )
                values (
                    @FileAssetId, @LibraryId, @OriginalPath, @FileName, @SizeBytes,
                    @MtimeUtc, @QuickHash, @FullBlake3, @PageCount, @PdfTrailerId,
                    @Status, @CreatedAt, @UpdatedAt
                );
                """,
                FileAssetService.ToParameters(fileAsset),
                transaction);
        }

        await FileAssetService.UpsertKnownLocationAsync(
            connection,
            transaction,
            fileAsset.FileAssetId,
            normalizedPath,
            FileAssetStatus.Available,
            now);
        return Result<FileAsset>.Success(fileAsset);
    }

    /// <summary>Document-instance insert parameters over the file asset actually written.</summary>
    private static object ToDocumentInstanceParameters(DocumentInstance instance, FileAssetId fileAssetId)
    {
        return new
        {
            DocumentInstanceId = instance.DocumentInstanceId.ToString(),
            ItemId = instance.ItemId.ToString(),
            FileAssetId = fileAssetId.ToString(),
            instance.Title,
            instance.InstanceType,
            IsPrimary = instance.IsPrimary ? 1 : 0,
            instance.Status,
            CreatedAt = FormatUtc(instance.CreatedAt),
            UpdatedAt = FormatUtc(instance.UpdatedAt)
        };
    }

    private sealed class ItemProbeRow
    {
        public string ItemId { get; init; } = string.Empty;
        public string LibraryId { get; init; } = string.Empty;
    }

    private async Task<Result<LibraryChangeSet?>> UpdateExistingFileAsync(
        SqliteConnection connection, DbTransaction transaction, FileImportOwner owner,
        FileAsset fileAsset, string normalizedPath, DateTimeOffset now, CancellationToken cancellationToken)
    {
        FileAssetId fileAssetId = FileAssetId.Parse(owner.FileAssetId);
        bool changed = await VerifiedFileLocationWriter.RecordAsync(connection, transaction, fileAssetId,
            new FileFingerprint(normalizedPath, Path.GetFileName(normalizedPath), fileAsset.SizeBytes,
                fileAsset.MtimeUtc!.Value, fileAsset.QuickHash!, fileAsset.FullBlake3),
            now, new FileFingerprintService(), cancellationToken);
        if (!changed || _revisions is null)
        {
            return Result<LibraryChangeSet?>.Success(null);
        }

        FileImpact[] impacts = (await connection.QueryAsync<FileImpact>(new CommandDefinition(
                """
                with affected_assets as (
                    select @Id as file_asset_id
                    union
                    select k.file_asset_id
                    from known_file_locations k
                    where k.path = @Path
                )
                select distinct d.item_id as ItemId, d.document_instance_id as DocumentInstanceId
                from affected_assets a
                join document_instances d on d.file_asset_id = a.file_asset_id;
                """,
                new { Id = owner.FileAssetId, Path = normalizedPath }, transaction,
                cancellationToken: cancellationToken)))
            .ToArray();
        Result<LibraryChangeSet> revision = await _revisions.IncrementInTransactionAsync(
            connection, transaction, LibraryChangeSet.Empty with
            {
                ItemIds = impacts.Select(impact => ItemId.Parse(impact.ItemId)).Distinct().ToArray(),
                DocumentInstanceIds = impacts.Select(impact => DocumentInstanceId.Parse(impact.DocumentInstanceId))
                    .Distinct().ToArray()
            }, cancellationToken);
        return revision.IsSuccess
            ? Result<LibraryChangeSet?>.Success(revision.Value)
            : Result<LibraryChangeSet?>.Failure(revision.ErrorCode!, revision.ErrorMessage!);
    }

    private sealed class FileImpact
    {
        public string ItemId { get; init; } = "";
        public string DocumentInstanceId { get; init; } = "";
    }

    private async Task<Result<LibraryChangeSet?>> IncrementRevisionAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        string normalizedFilePath,
        ItemId affectedItemId,
        DocumentInstanceId documentInstanceId,
        IReadOnlyList<Page> pages,
        CancellationToken cancellationToken)
    {
        if (_revisions is null)
        {
            return Result<LibraryChangeSet?>.Success(null);
        }

        FileImpact[] impacts = (await connection.QueryAsync<FileImpact>(new CommandDefinition(
            """
            select distinct d.item_id as ItemId, d.document_instance_id as DocumentInstanceId
            from known_file_locations k
            join document_instances d on d.file_asset_id = k.file_asset_id
            where k.path = @Path;
            """, new { Path = normalizedFilePath }, transaction,
            cancellationToken: cancellationToken))).ToArray();
        Result<LibraryChangeSet> revision = await _revisions.IncrementInTransactionAsync(
            connection,
            transaction,
            LibraryChangeSet.Empty with
            {
                ItemIds = impacts.Select(impact => ItemId.Parse(impact.ItemId)).Append(affectedItemId).Distinct()
                    .ToArray(),
                DocumentInstanceIds = impacts.Select(impact => DocumentInstanceId.Parse(impact.DocumentInstanceId))
                    .Append(documentInstanceId).Distinct().ToArray(),
                PageIds = pages.Select(page => page.PageId).ToArray()
            },
            cancellationToken);
        return revision.IsSuccess
            ? Result<LibraryChangeSet?>.Success(revision.Value)
            : Result<LibraryChangeSet?>.Failure(revision.ErrorCode!, revision.ErrorMessage!);
    }

    private void PublishRevision(LibraryChangeSet? changeSet)
    {
        if (changeSet is not null)
        {
            _revisions!.PublishCommitted(changeSet);
        }
    }

    private static async Task InsertPagesAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        IReadOnlyList<Page> pages)
    {
        StringBuilder values = new();
        Dictionary<string, object?> parameters = new();
        for (int i = 0; i < pages.Count; i++)
        {
            Page page = pages[i];
            if (i > 0)
            {
                values.Append(',');
            }

            values.Append("(@p").Append(i).Append("_PageId,@p").Append(i).Append("_DocumentInstanceId,@p").Append(i)
                .Append("_PageIndex,@p").Append(i).Append("_PageLabel,@p").Append(i).Append("_Width,@p").Append(i)
                .Append("_Height,@p").Append(i).Append("_Rotation,@p").Append(i).Append("_UserRotation,@p").Append(i)
                .Append("_CoordinateBasis,@p")
                .Append(i).Append("_BasisWidth,@p").Append(i).Append("_BasisHeight,@p").Append(i)
                .Append("_RendererBasisVersion,@p").Append(i).Append("_SourceFileHash,@p").Append(i)
                .Append("_CreatedAt,@p").Append(i).Append("_UpdatedAt)");
            string prefix = "p" + i + "_";
            parameters[prefix + "PageId"] = page.PageId.ToString();
            parameters[prefix + "DocumentInstanceId"] = page.DocumentInstanceId.ToString();
            parameters[prefix + "PageIndex"] = page.PageIndex;
            parameters[prefix + "PageLabel"] = page.PageLabel;
            parameters[prefix + "Width"] = page.Width;
            parameters[prefix + "Height"] = page.Height;
            parameters[prefix + "Rotation"] = page.Rotation;
            parameters[prefix + "UserRotation"] = page.UserRotation;
            parameters[prefix + "CoordinateBasis"] = page.CoordinateBasis;
            parameters[prefix + "BasisWidth"] = page.BasisWidth;
            parameters[prefix + "BasisHeight"] = page.BasisHeight;
            parameters[prefix + "RendererBasisVersion"] = page.RendererBasisVersion;
            parameters[prefix + "SourceFileHash"] = page.SourceFileHash;
            parameters[prefix + "CreatedAt"] = FormatUtc(page.CreatedAt);
            parameters[prefix + "UpdatedAt"] = FormatUtc(page.UpdatedAt);
        }

        await connection.ExecuteAsync(
            "insert into pages (" +
            "page_id, document_instance_id, page_index, page_label, width, height, rotation, user_rotation, coordinate_basis, " +
            "basis_width, basis_height, renderer_basis_version, source_file_hash, created_at, updated_at) values " +
            values,
            parameters,
            transaction);
    }

    private static async Task InsertPagePlaceholderAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        IReadOnlyList<Page> pages,
        DocumentInstance documentInstance,
        DateTimeOffset now,
        PdfImportPagePlaceholder placeholder)
    {
        Page page = pages[placeholder.PageIndex];
        DocumentTreeRevisionId revisionId = DocumentTreeRevisionId.New();
        await connection.ExecuteAsync(
            """
            insert into document_tree_revisions (
                tree_revision_id, document_instance_id, page_id, parent_tree_revision_id,
                source, status, is_current, edit_session_id, created_at, committed_at,
                reverted_from_tree_revision_id)
            values (@TreeRevisionId, @DocumentInstanceId, @PageId, @ParentTreeRevisionId,
                @Source, @Status, @IsCurrent, @EditSessionId, @CreatedAt, @CommittedAt,
                @RevertedFromTreeRevisionId);
            """,
            new
            {
                TreeRevisionId = revisionId.ToString(),
                DocumentInstanceId = documentInstance.DocumentInstanceId.ToString(),
                PageId = page.PageId.ToString(),
                ParentTreeRevisionId = (string?)null,
                Source = DocumentTreeRevisionSource.Import,
                Status = DocumentTreeRevisionStatus.Committed,
                IsCurrent = 1,
                EditSessionId = (string?)null,
                CreatedAt = FormatUtc(now),
                CommittedAt = FormatUtc(now),
                RevertedFromTreeRevisionId = (string?)null
            },
            transaction);

        await MarkSearchStaleAsync(
            connection, transaction, documentInstance.DocumentInstanceId, page.PageId, now);

        DocumentBox box = new(
            revisionId,
            DocumentBoxId.New(),
            documentInstance.DocumentInstanceId,
            page.PageId,
            null,
            null,
            DocumentBoxType.LogicalPage,
            null,
            new NormalizedBBox(0, 0, 1, 1),
            new TextBoxPayload($"Import failed for this page: {placeholder.Reason}"),
            null,
            null,
            null,
            false,
            null);
        await connection.ExecuteAsync(
            """
            insert into document_boxes (
                tree_revision_id, box_id, document_instance_id, page_id, parent_box_id, next_sibling_box_id,
                box_type, sub_type, bbox_x, bbox_y, bbox_width, bbox_height, payload_json,
                heading_level, code_language, confidence, suppressed, continues_from_box_id, continuation_state
            )
            values (
                @TreeRevisionId, @BoxId, @DocumentInstanceId, @PageId, @ParentBoxId, @NextSiblingBoxId,
                @BoxType, @SubType, @BBoxX, @BBoxY, @BBoxWidth, @BBoxHeight, @PayloadJson,
                @HeadingLevel, @CodeLanguage, @Confidence, @Suppressed, @ContinuesFromBoxId, @ContinuationState
            );
            """,
            new
            {
                TreeRevisionId = box.TreeRevisionId.ToString(),
                BoxId = box.BoxId.ToString(),
                DocumentInstanceId = box.DocumentInstanceId.ToString(),
                PageId = box.PageId.ToString(),
                ParentBoxId = box.ParentBoxId?.ToString(),
                NextSiblingBoxId = box.NextSiblingBoxId?.ToString(),
                box.BoxType,
                box.SubType,
                BBoxX = box.BBox.X,
                BBoxY = box.BBox.Y,
                BBoxWidth = box.BBox.Width,
                BBoxHeight = box.BBox.Height,
                PayloadJson = DocumentBoxPayloadSerializer.Serialize(box.Payload),
                box.HeadingLevel,
                box.CodeLanguage,
                box.Confidence,
                Suppressed = box.Suppressed ? 1 : 0,
                ContinuesFromBoxId = box.ContinuesFromBoxId?.ToString(),
                ContinuationState = box.ContinuationState
            },
            transaction);
    }

    private static Task MarkSearchStaleAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        DocumentInstanceId documentInstanceId,
        PageId pageId,
        DateTimeOffset now)
    {
        return connection.ExecuteAsync(
            """
            update search_units set status = 'stale', updated_at = @Now
            where document_instance_id = @DocumentInstanceId and page_id = @PageId and status = 'current';
            """,
            new
            {
                DocumentInstanceId = documentInstanceId.ToString(),
                PageId = pageId.ToString(),
                Now = FormatUtc(now)
            },
            transaction);
    }

    private static string FormatUtc(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O");
    }

    private sealed class FileAssetProbeRow
    {
        public string LibraryId { get; init; } = string.Empty;
        public string? FullBlake3 { get; init; }
    }

    /// <summary>
    /// Records the replay receipt inside the caller's import transaction. Ordinary imports carry no
    /// operation context and keep their existing path and cost.
    /// </summary>
    private static async Task<Result<PeerImportReceipt?>> RecordReceiptAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        PdfImportBatch batch,
        FileImportOwner? owner,
        LibraryChangeSet? revision,
        PeerImportReceiptStore? receipts,
        CancellationToken cancellationToken)
    {
        if (receipts is null || batch.Operation is null)
        {
            return Result<PeerImportReceipt?>.Success(null);
        }

        PeerImportReceipt receipt = new(
            batch.Operation.OperationId,
            batch.Operation.Fingerprint,
            batch.Item.LibraryId,
            owner is null ? batch.Item.ItemId : ItemId.Parse(owner.ItemId),
            owner is null
                ? batch.DocumentInstance.DocumentInstanceId
                : DocumentInstanceId.Parse(owner.DocumentInstanceId),
            batch.Pages.Count,
            owner is not null,
            owner is not null ? owner.IsDeleted ? "already_imported_deleted" : "already_imported"
            : batch.PagePlaceholders.Count > 0 ? "imported_with_page_failures" : "imported",
            revision?.NewRevision ?? await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "select library_revision from library_metadata where library_id = @Id;",
                new { Id = batch.Item.LibraryId.ToString() }, transaction, cancellationToken: cancellationToken)));
        Result<PeerImportReceipt> written = await receipts
            .WriteAsync(connection, transaction, receipt, cancellationToken).ConfigureAwait(false);
        return written.IsFailure
            ? Result<PeerImportReceipt?>.Failure(written.ErrorCode!, written.ErrorMessage!)
            : Result<PeerImportReceipt?>.Success(written.Value);
    }
}
