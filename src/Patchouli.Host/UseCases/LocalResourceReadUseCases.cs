using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.UseCases.Resources;

namespace Patchouli.Host.UseCases;

internal sealed class LocalStyleReadUseCases(IMcpReadApi read) : IStyleReadUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<StyleResourceReadResult>> ReadAsync(string styleId,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<McpCslStyleResponse> result = await read.GetCslStyleAsync(styleId, cancellationToken);
            return result.IsSuccess
                ? Result<StyleResourceReadResult>.Success(new StyleResourceReadResult(result.Value.StyleId,
                    result.Value.DisplayName,
                    result.Value.Locale, result.Value.Enabled, result.Value.SourceUrl, result.Value.ContentHash,
                    result.Value.ContentXml))
                : Result<StyleResourceReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }
}

internal sealed class LocalLibraryAggregateReadUseCases(IMcpReadApi read) : ILibraryAggregateReadUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<LibraryAggregateReadResult>> ReadAsync(bool includeTags, bool includeCollections,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result<McpLibraryProjection> result =
                await read.GetLibraryProjectionAsync(includeTags, includeCollections, cancellationToken);
            return result.IsSuccess
                ? Result<LibraryAggregateReadResult>.Success(new LibraryAggregateReadResult(result.Value.LibraryId,
                    result.Value.DisplayName,
                    result.Value.Tags?.Select(tag => new LibraryAggregateTag(tag.Tag, tag.ItemCount)).ToArray(),
                    result.Value.Collections?.Select(collection =>
                            new LibraryAggregateCollection(collection.CollectionId, collection.Name,
                                collection.ItemCount))
                        .ToArray()))
                : Result<LibraryAggregateReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }
}
