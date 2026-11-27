using System.Text.Json.Serialization;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UseCases.Catalog;

namespace Patchouli.UseCases.Import;

public sealed record LibraryFileImportRequest([property: JsonIgnore] string LocalPath, Guid OperationId);

[Flags]
public enum LibraryImportKinds
{
    None = 0,
    Pdf = 1,
    Csl = 2
}

public enum LibraryImportOrigin
{
    McpAdd,
    DragDrop
}

/// <summary>The caller's resolved authorization snapshot is deny-by-default; it is not configuration.</summary>
public sealed record LibraryAddRequest(
    [property: JsonIgnore] string LocalPath,
    Guid OperationId,
    string? Kind = null,
    LibraryImportOrigin Origin = LibraryImportOrigin.McpAdd,
    LibraryImportKinds AllowedKinds = LibraryImportKinds.None);

public enum LocalSourceDisposition
{
    Unchanged,
    Moved
}

public sealed record LibraryFileImportOutcome(
    ItemId ItemId,
    DocumentInstanceId DocumentInstanceId,
    int PageCount,
    bool Reused,
    string ImportStatus,
    LibraryWatermark Watermark,
    LocalSourceDisposition SourceDisposition,
    bool PlacedInManagedRoot);

public interface ILibraryImportUseCases
{
    Task<Result<FileImportResult>> AddFileAsync(LibraryAddRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<FileImportResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "General file add is unavailable."));
    }

    Task<Result<LibraryFileImportOutcome>> ImportFileAsync(LibraryFileImportRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableLibraryImport : ILibraryImportUseCases
{
    public static UnavailableLibraryImport Instance { get; } = new();

    public Task<Result<LibraryFileImportOutcome>> ImportFileAsync(LibraryFileImportRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryFileImportOutcome>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "File import is unavailable."));
    }
}

public static class LibraryImportErrors
{
    public const string TooLarge = "REQUEST_TOO_LARGE";
    public const string LengthMismatch = "CONTENT_LENGTH_MISMATCH";
    public const string HashMismatch = "CONTENT_HASH_MISMATCH";
    public const string Unsupported = "UNSUPPORTED_ATTACHMENT";
    public const string Quota = "upload_quota_exceeded";
    public const string InvalidFile = "invalid_import_file";
}
