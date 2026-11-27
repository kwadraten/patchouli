using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Resources;

public sealed record LegacyBibReadResult(string Biblatex);

public interface ILegacyBibReadUseCases
{
    Task<Result<LegacyBibReadResult>> ReadAsync(ItemId itemId, bool includeKeywords,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableLegacyBibRead : ILegacyBibReadUseCases
{
    public static UnavailableLegacyBibRead Instance { get; } = new();

    public Task<Result<LegacyBibReadResult>> ReadAsync(ItemId itemId, bool includeKeywords,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LegacyBibReadResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Obsolete BibLaTeX reads are not delivered by this session."));
    }
}
