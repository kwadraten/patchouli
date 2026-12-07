using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Core.Library;

/// <summary>
/// One device-local file location of an item's primary document: a display file name and the
/// local path the file was last seen at. It is device state, never Library data (ADR 0058):
/// local paths do not cross a remote session, and consumers resolve them only for rows they are
/// actually displaying or acting on — never to refill a whole list page by default.
/// </summary>
public sealed record LocalFileLocation(string FileName, string SourcePath);

public static class LocalFileLocationLimits
{
    /// <summary>Hard ceiling of item ids per lookup call; a larger set fails explicitly.</summary>
    public const int MaxItemIds = 500;
}

/// <summary>
/// Host-owned device-local lookup of file locations for a bounded batch of item ids, backed by
/// the existing first-screen query. It is deliberately not part of the Library session's
/// use-case contract (ADR 0058): the path-free catalog page stays the single list source, and
/// this port serves only the selected-row inspector, explicit open/reveal/OCR actions, and a
/// visible File column.
/// </summary>
public interface ILocalFileLocationLookup
{
    /// <summary>
    /// Resolves the local file locations of the requested items. Items without a usable local
    /// source path are simply absent from the result; a call with more than
    /// <see cref="LocalFileLocationLimits.MaxItemIds"/> ids is an explicit validation failure.
    /// </summary>
    Task<Result<IReadOnlyDictionary<ItemId, LocalFileLocation>>> LocateAsync(
        IReadOnlyCollection<ItemId> itemIds,
        CancellationToken cancellationToken = default);
}
