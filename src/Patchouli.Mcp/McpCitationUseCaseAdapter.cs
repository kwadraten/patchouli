using Patchouli.Core.Csl;
using Patchouli.Core.Results;
using Patchouli.UseCases.Citations;

namespace Patchouli.Mcp;

/// <summary>DTO-only adapter. URI, permission, error and envelope rules stay in McpCommandService.</summary>
internal sealed class McpCitationUseCaseAdapter(ICitationUseCases citations)
{
    internal async Task<Result<McpRenderBibliographyResponse>> RenderAsync(McpRenderBibliographyRequest request,
        CancellationToken cancellationToken)
    {
        Result<CslRenderResult> rendered = await citations.RenderBibliographyAsync(
            new CslRenderRequest(request.ItemIds, request.StyleId, request.Locale,
                AllowGeneralAsMisc: request.AllowGeneralAsMisc), cancellationToken).ConfigureAwait(false);
        if (rendered.IsFailure)
        {
            return Result<McpRenderBibliographyResponse>.Failure(rendered.ErrorCode!, rendered.ErrorMessage!);
        }

        CslRenderResult result = rendered.Value;
        return Result<McpRenderBibliographyResponse>.Success(new McpRenderBibliographyResponse(
            result.StyleId, result.StyleDisplayName, result.Locale, result.ItemIds,
            result.RenderedText, result.RenderedHtml, result.Warnings, result.Errors));
    }
}
