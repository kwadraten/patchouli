using Patchouli.Core.Results;

namespace Patchouli.UseCases.Resources;

public sealed record StyleResourceReadResult(
    string StyleId,
    string DisplayName,
    string? Locale,
    bool Enabled,
    string? SourceUrl,
    string ContentHash,
    string ContentXml);

public interface IStyleReadUseCases
{
    Task<Result<StyleResourceReadResult>> ReadAsync(string styleId, CancellationToken cancellationToken = default);
}

public sealed record LibraryAggregateTag(string Tag, int ItemCount);

public sealed record LibraryAggregateCollection(string CollectionId, string Name, int ItemCount);

public sealed record LibraryAggregateReadResult(
    string LibraryId,
    string DisplayName,
    IReadOnlyList<LibraryAggregateTag>? Tags,
    IReadOnlyList<LibraryAggregateCollection>? Collections);

public interface ILibraryAggregateReadUseCases
{
    Task<Result<LibraryAggregateReadResult>> ReadAsync(bool includeTags, bool includeCollections,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableStyleRead : IStyleReadUseCases
{
    public static UnavailableStyleRead Instance { get; } = new();

    public Task<Result<StyleResourceReadResult>> ReadAsync(string styleId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<StyleResourceReadResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Style resource reads are not delivered by this session."));
    }
}

public sealed class UnavailableLibraryAggregateRead : ILibraryAggregateReadUseCases
{
    public static UnavailableLibraryAggregateRead Instance { get; } = new();

    public Task<Result<LibraryAggregateReadResult>> ReadAsync(bool includeTags, bool includeCollections,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryAggregateReadResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Library aggregate reads are not delivered by this session."));
    }
}
