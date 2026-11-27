using Patchouli.Core.Ids;
using Patchouli.UseCases.Citations;

namespace Patchouli.Host.CitationInterop;

/// <summary>
/// The desktop interaction surface the citation interop service needs, defined
/// by the Host and implemented by the UI (issue #14 §2). The Host never
/// references Avalonia types; the UI never owns the HTTP listener or the
/// request gate. Every method is invoked by the interop host while it owns the
/// request lifecycle; implementations must honor the cancellation token (the
/// picker closes when it fires) and must not block an HTTP thread on UI work
/// without dispatching.
/// </summary>
public interface ICitationDesktopBridge
{
    /// <summary>True when a user-facing picker can be shown in this process.</summary>
    bool IsInteractiveAvailable { get; }

    /// <summary>Shows the citation picker and waits for the user's decision.
    /// Cancellation closes the picker and completes as
    /// <see cref="CitationPickOutcome.Cancelled"/> where possible.</summary>
    Task<CitationPickBridgeResult> PickCitationsAsync(ICitationUseCases citations, CancellationToken cancellationToken);

    /// <summary>Returns an immutable snapshot of the library's currently selected
    /// item ids, in selection order, taken on the UI dispatcher.</summary>
    Task<IReadOnlyList<ItemId>> GetSelectedItemIdsAsync(CancellationToken cancellationToken);

    /// <summary>Writes text to the system clipboard (CAYW <c>clipboard</c> flag).</summary>
    Task SetClipboardTextAsync(string text, CancellationToken cancellationToken);

    /// <summary>Selects the given items in the library view (CAYW <c>select</c> flag).</summary>
    Task SelectItemsAsync(IReadOnlyList<ItemId> itemIds, CancellationToken cancellationToken);

    /// <summary>Minimizes the main window (CAYW <c>minimize</c> flag; only invoked
    /// after a result has been produced).</summary>
    Task MinimizeMainWindowAsync(CancellationToken cancellationToken);

    /// <summary>Restores and activates the main window, e.g. when a picker is
    /// requested while the window is minimized or in the tray.</summary>
    Task ActivateMainWindowAsync(CancellationToken cancellationToken);
}

/// <summary>The bridge used by hosts without a desktop UI: every interaction is
/// unavailable, and non-interactive work (JSON-RPC search/export) never touches it.</summary>
public sealed class UnavailableCitationDesktopBridge : ICitationDesktopBridge
{
    public static readonly UnavailableCitationDesktopBridge Instance = new();

    public bool IsInteractiveAvailable => false;

    public Task<CitationPickBridgeResult> PickCitationsAsync(ICitationUseCases citations,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(CitationPickBridgeResult.UnavailableResult);
    }

    public Task<IReadOnlyList<ItemId>> GetSelectedItemIdsAsync(CancellationToken cancellationToken)
    {
        throw new CitationUiUnavailableException();
    }

    public Task SetClipboardTextAsync(string text, CancellationToken cancellationToken)
    {
        throw new CitationUiUnavailableException();
    }

    public Task SelectItemsAsync(IReadOnlyList<ItemId> itemIds, CancellationToken cancellationToken)
    {
        throw new CitationUiUnavailableException();
    }

    public Task MinimizeMainWindowAsync(CancellationToken cancellationToken)
    {
        throw new CitationUiUnavailableException();
    }

    public Task ActivateMainWindowAsync(CancellationToken cancellationToken)
    {
        throw new CitationUiUnavailableException();
    }
}

/// <summary>Raised when a desktop-only CAYW side effect is requested from a host
/// without an interactive UI. The HTTP layer maps it to a stable
/// <c>ui_unavailable</c> error.</summary>
public sealed class CitationUiUnavailableException : InvalidOperationException
{
    public CitationUiUnavailableException()
        : base("No interactive desktop UI is available in this host.")
    {
    }
}
