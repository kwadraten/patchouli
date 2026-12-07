using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibraryItemWriteUseCases(IMcpWriteApi writer) : ILibraryItemWriteUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    public Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<LibraryItemWriteResult>> WriteAsync(LibraryItemWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<McpPutResponse> written = await writer.PutItemMetadataAsync(request.ItemId, request.Yaml,
                request.ExpectedUpdatedAt,
                request.PreserveTags, request.PreserveCollections, cancellationToken).ConfigureAwait(false);
            return written.IsFailure
                ? Result<LibraryItemWriteResult>.Failure(written.ErrorCode!, written.ErrorMessage!)
                : Result<LibraryItemWriteResult>.Success(new LibraryItemWriteResult(written.Value.Committed,
                    written.Value.ContentBytes,
                    written.Value.Warnings, written.Value.Summary));
        }, cancellationToken);
    }
}
