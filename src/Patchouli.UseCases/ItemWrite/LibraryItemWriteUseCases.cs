using System.Globalization;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.ItemWrite;

/// <summary>Exactly one existing item, caller-supplied optimistic timestamp, and the existing item YAML replacement projection.</summary>
public sealed record LibraryItemWriteRequest(
    ItemId ItemId,
    DateTimeOffset ExpectedUpdatedAt,
    string Yaml,
    bool PreserveTags = false,
    bool PreserveCollections = false);

public sealed record LibraryItemWriteResult(
    bool Committed,
    int ContentBytes,
    IReadOnlyList<string>? Warnings,
    string? Summary);

public interface ILibraryItemWriteUseCases
{
    Task<Result<LibraryItemWriteResult>> WriteAsync(LibraryItemWriteRequest request,
        CancellationToken cancellationToken = default);
}

public static class ItemWritePreconditions
{
    public const string MissingPrecondition = "missing_precondition";

    public static Result<DateTimeOffset> Parse(string? value)
    {
        return DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out DateTimeOffset timestamp)
            ? Result<DateTimeOffset>.Success(timestamp)
            : Result<DateTimeOffset>.Failure(MissingPrecondition,
                "expected_updated_at is required and must be the exact round-trip timestamp from extensions.patchouli.updated_at; fetch the item again.");
    }
}

public sealed class UnavailableLibraryItemWrite : ILibraryItemWriteUseCases
{
    public static UnavailableLibraryItemWrite Instance { get; } = new();

    public Task<Result<LibraryItemWriteResult>> WriteAsync(LibraryItemWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryItemWriteResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Item metadata writes are unavailable in this Library session."));
    }
}
