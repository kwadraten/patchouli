using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Import;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Import;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibraryImports(HostServices services) : ILibraryImportUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    public Task<Result<FileImportResult>> AddFileAsync(LibraryAddRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(() => services.FileImport.ImportAsync(new FileImportRequest(
                request.LocalPath, request.Kind,
                request.Origin == LibraryImportOrigin.McpAdd ? FileImportTrigger.McpAdd : FileImportTrigger.DragDrop,
                kind => Task.FromResult((request.AllowedKinds & (kind == LocalImportKind.Pdf ? LibraryImportKinds.Pdf
                    : kind == LocalImportKind.Csl ? LibraryImportKinds.Csl : LibraryImportKinds.None)) != 0
                    ? Result.Success()
                    : Result.Failure(AppErrorCodes.UnsupportedOperation,
                        "add is disabled for this domain by the host's MCP permissions."))), cancellationToken),
            cancellationToken);
    }

    public Task<Result<LibraryFileImportOutcome>> ImportFileAsync(LibraryFileImportRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<FileImportResult> imported = await services.FileImport.ImportAsync(
                new FileImportRequest(request.LocalPath, "pdf", FileImportTrigger.DragDrop), cancellationToken);
            if (imported.IsFailure)
            {
                return Failure(imported.ErrorCode!);
            }

            Result<LibraryMetadata> identity = await services.Library.GetCurrentLibraryAsync(cancellationToken);
            if (identity.IsFailure)
            {
                return Failure(identity.ErrorCode!);
            }

            FileImportResult result = imported.Value;
            if (result.ItemUri is null || result.TextUri is null)
            {
                return Failure(FileImportErrorCodes.ImportFailed);
            }

            string item = new Uri(result.ItemUri).AbsolutePath.Trim('/').Split('/')[0]
                .Replace(".yml", "", StringComparison.Ordinal);
            string document = new Uri(result.TextUri).AbsolutePath.Trim('/');
            return Result<LibraryFileImportOutcome>.Success(new LibraryFileImportOutcome(ItemId.Parse(item),
                DocumentInstanceId.Parse(document),
                result.PageCount, result.Reused, result.ImportStatus ?? "imported",
                new LibraryWatermark(identity.Value.LibraryId, identity.Value.LibraryRevision),
                result.Moved ? LocalSourceDisposition.Moved : LocalSourceDisposition.Unchanged, result.Moved));
        }, cancellationToken);
    }

    internal Task<Result<LibraryFileImportOutcome>> ImportStagedAsync(string path, string name,
        PeerImportOperation operation, CancellationToken cancellationToken)
    {
        return _execution.RunAsync(async () =>
        {
            Result<FileImportResult> imported = await services.FileImport.ImportAsync(new FileImportRequest(path, "pdf",
                FileImportTrigger.PeerUpload,
                TargetFileName: name, Operation: operation), cancellationToken);
            if (imported.IsFailure)
            {
                return Failure(imported.ErrorCode!);
            }

            return imported.Value.Receipt is { } receipt
                ? Result<LibraryFileImportOutcome>.Success(FromReceipt(receipt))
                : Failure(FileImportErrorCodes.ImportFailed);
        }, cancellationToken);
    }

    internal PeerImportReceiptStore Receipts { get; } = new(services.ConnectionFactory);

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    internal static LibraryFileImportOutcome FromReceipt(PeerImportReceipt receipt)
    {
        return new LibraryFileImportOutcome(receipt.ItemId, receipt.DocumentInstanceId, receipt.PageCount,
            receipt.Reused, receipt.ImportStatus,
            new LibraryWatermark(receipt.LibraryId, receipt.LibraryRevision), LocalSourceDisposition.Unchanged,
            receipt.PlacedInManagedRoot);
    }

    private static Result<LibraryFileImportOutcome> Failure(string error)
    {
        return Result<LibraryFileImportOutcome>.Failure(error, "File import failed.");
    }
}
