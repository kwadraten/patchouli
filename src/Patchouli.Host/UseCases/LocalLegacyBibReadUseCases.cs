using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.UseCases.Resources;

namespace Patchouli.Host.UseCases;

/// <summary>Existing agent exporter only: SELECT hydration, pure mapping and helper stdio serialization; no writeback.</summary>
internal sealed class LocalLegacyBibReadUseCases(
    IItemService items,
    IMcpReadApi metadata,
    IBiblatexImportService exporter) : ILegacyBibReadUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<LegacyBibReadResult>> ReadAsync(ItemId itemId, bool includeKeywords,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            // Same lifecycle codes/texts and ordering as legacy FetchItemAsync, factored once for active-item admission.
            Result lifecycle = await ItemWriteLifecycleGuard.ValidateAsync(items, itemId, cancellationToken);
            if (lifecycle.IsFailure)
            {
                return Result<LegacyBibReadResult>.Failure(lifecycle.ErrorCode!, lifecycle.ErrorMessage!);
            }

            Result<McpItemMetadataResponse> projection = await metadata.GetItemMetadataAsync(itemId, cancellationToken);
            if (projection.IsFailure)
            {
                return Result<LegacyBibReadResult>.Failure(projection.ErrorCode!, projection.ErrorMessage!);
            }

            Result<string> result = await exporter.ExportItemForAgentAsync(itemId, includeKeywords, cancellationToken);
            return result.IsSuccess
                ? Result<LegacyBibReadResult>.Success(new LegacyBibReadResult(result.Value))
                : Result<LegacyBibReadResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }, cancellationToken);
    }
}
