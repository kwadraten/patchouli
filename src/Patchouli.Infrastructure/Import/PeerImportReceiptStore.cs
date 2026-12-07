using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Database;

namespace Patchouli.Infrastructure.Import;

/// <summary>Peer-local replay ledger. Only the existing import transaction may insert a committed result.</summary>
public sealed class PeerImportReceiptStore(SqliteConnectionFactory connections, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<Result<PeerImportReceipt?>> GetAsync(LibraryId library, PeerImportOperation operation,
        CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = connections.CreateReadConnection();
        await connection.OpenAsync(cancellationToken);
        return await ReadAsync(connection, null, library, operation, cancellationToken);
    }

    internal async Task<Result<PeerImportReceipt?>> ReadAsync(SqliteConnection connection, DbTransaction? transaction,
        LibraryId library, PeerImportOperation operation, CancellationToken cancellationToken)
    {
        if (PeerImportReplayPolicy.Validate(operation, _clock.GetUtcNow()) is { } error)
        {
            return Result<PeerImportReceipt?>.Failure(error, error);
        }

        long cutoff = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "select restore_cutoff_utc_ms from peer_import_state where singleton = 1;",
            transaction: transaction, cancellationToken: cancellationToken));
        if (PeerImportReplayPolicy.CreatedUnixMilliseconds(operation.OperationId) <= cutoff)
        {
            return Result<PeerImportReceipt?>.Failure(PeerImportErrors.InvalidatedByRestore,
                PeerImportErrors.InvalidatedByRestore);
        }

        string? payload = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "select payload_json from peer_import_receipts where operation_id = @Id;",
            new { Id = operation.OperationId.ToString("D") }, transaction, cancellationToken: cancellationToken));
        if (payload is null)
        {
            return Result<PeerImportReceipt?>.Success(null);
        }

        PeerImportReceipt receipt = JsonSerializer.Deserialize<PeerImportReceipt>(payload)
                                    ?? throw new InvalidDataException("Invalid import receipt.");
        return receipt.LibraryId == library &&
               string.Equals(receipt.Fingerprint, operation.Fingerprint, StringComparison.Ordinal)
            ? Result<PeerImportReceipt?>.Success(receipt)
            : Result<PeerImportReceipt?>.Failure(PeerImportErrors.Conflict, PeerImportErrors.Conflict);
    }

    internal async Task<Result<PeerImportReceipt>> WriteAsync(SqliteConnection connection, DbTransaction transaction,
        PeerImportReceipt receipt, CancellationToken cancellationToken)
    {
        // The age index bounds pruning; live-window receipts are never evicted to make room.
        await PruneAsync(connection, transaction, cancellationToken);
        long count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "select count(*) from peer_import_receipts;", transaction: transaction,
            cancellationToken: cancellationToken));
        if (count >= PeerImportReplayPolicy.MaxReceipts)
        {
            return Result<PeerImportReceipt>.Failure(PeerImportErrors.Capacity, PeerImportErrors.Capacity);
        }

        long created = PeerImportReplayPolicy.CreatedUnixMilliseconds(receipt.OperationId);

        await connection.ExecuteAsync(new CommandDefinition(
            """
            insert into peer_import_receipts(operation_id, library_id, fingerprint, created_utc_ms, payload_json)
            values(@Id, @Library, @Fingerprint, @Created, @Payload);
            """, new
            {
                Id = receipt.OperationId.ToString("D"), Library = receipt.LibraryId.ToString(), receipt.Fingerprint,
                Created = created, Payload = JsonSerializer.Serialize(receipt)
            }, transaction, cancellationToken: cancellationToken));
        return Result<PeerImportReceipt>.Success(receipt);
    }

    /// <summary>Called on the isolated restored database BEFORE it can become live. DDL, empty ledger
    /// and cutoff are one transaction; a crash/failure cannot expose cleared replay history without its epoch.</summary>
    public async Task ResetAfterRestoreAsync(CancellationToken cancellationToken = default)
    {
        string migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
        string receipts = await File.ReadAllTextAsync(Path.Combine(migrations, "063_peer_import_receipts.sql"),
            cancellationToken);
        string state = await File.ReadAllTextAsync(Path.Combine(migrations, "064_peer_import_restore_cutoff.sql"),
            cancellationToken);
        using IDisposable lease = await connections.EnterWriteAsync(cancellationToken);
        await using SqliteConnection connection = connections.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(
            "drop table if exists peer_import_receipts; drop table if exists peer_import_state;",
            transaction: transaction);
        await connection.ExecuteAsync(receipts, transaction: transaction);
        await connection.ExecuteAsync(state, transaction: transaction);
        long cutoff = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        await connection.ExecuteAsync(new CommandDefinition(
            "update peer_import_state set restore_cutoff_utc_ms = @Cutoff where singleton = 1;",
            new { Cutoff = cutoff }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<int> PruneAsync(CancellationToken cancellationToken = default)
    {
        using IDisposable lease = await connections.EnterWriteAsync(cancellationToken);
        await using SqliteConnection connection = connections.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        return await PruneAsync(connection, null, cancellationToken);
    }

    private Task<int> PruneAsync(SqliteConnection connection, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        return connection.ExecuteAsync(new CommandDefinition(
            "delete from peer_import_receipts where created_utc_ms < @Cutoff;",
            new { Cutoff = (_clock.GetUtcNow() - PeerImportReplayPolicy.Retention).ToUnixTimeMilliseconds() },
            transaction, cancellationToken: cancellationToken));
    }
}
