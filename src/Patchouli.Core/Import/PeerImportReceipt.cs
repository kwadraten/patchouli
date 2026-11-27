using Patchouli.Core.Ids;

namespace Patchouli.Core.Import;

/// <summary>Optional peer-only replay context; ordinary imports retain their existing path and cost.</summary>
public sealed record PeerImportOperation(Guid OperationId, string Fingerprint);

/// <summary>Path-free committed outcome, persisted atomically with the PDF import.</summary>
public sealed record PeerImportReceipt(
    Guid OperationId,
    string Fingerprint,
    LibraryId LibraryId,
    ItemId ItemId,
    DocumentInstanceId DocumentInstanceId,
    int PageCount,
    bool Reused,
    string ImportStatus,
    long LibraryRevision,
    bool PlacedInManagedRoot = true);

public static class PeerImportErrors
{
    public const string Conflict = "import_operation_conflict";
    public const string Expired = "import_operation_expired";
    public const string InvalidOperation = "invalid_import_operation";
    public const string Capacity = "import_receipt_capacity";
    public const string InvalidatedByRestore = "import_operation_invalidated_by_restore";
}

public static class PeerImportReplayPolicy
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    public const int MaxReceipts = 4096;

    public static long CreatedUnixMilliseconds(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, true, out _);
        long milliseconds = 0;
        for (int index = 0; index < 6; index++)
        {
            milliseconds = (milliseconds << 8) | bytes[index];
        }

        return milliseconds;
    }

    /// <summary>Timestamped ids make pruning safe: an expired operation can never become a fresh import.</summary>
    public static string? Validate(PeerImportOperation operation, DateTimeOffset now)
    {
        if (operation.OperationId.Version != 7 || operation.Fingerprint.Length != 64 ||
            operation.Fingerprint.Any(c => !Uri.IsHexDigit(c)))
        {
            return PeerImportErrors.InvalidOperation;
        }

        Span<byte> bytes = stackalloc byte[16];
        operation.OperationId.TryWriteBytes(bytes, true, out _);
        long milliseconds = CreatedUnixMilliseconds(operation.OperationId);

        if ((bytes[8] & 0xc0) != 0x80 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return PeerImportErrors.InvalidOperation;
        }

        DateTimeOffset created = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        if (created < now - Retention)
        {
            return PeerImportErrors.Expired;
        }

        return created > now.AddMinutes(5) ? PeerImportErrors.InvalidOperation : null;
    }
}
