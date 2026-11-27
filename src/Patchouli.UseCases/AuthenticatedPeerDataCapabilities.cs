using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Patchouli.Remote")]

namespace Patchouli.UseCases;

// Deliberately internal and friended ONLY to the authenticated transport assembly, never Host/tests.
// A capability record or a convenient synthetic remote wrapper cannot implement negotiation evidence.
internal interface IAuthenticatedPeerDataNegotiation
{
    AuthenticatedPeerDataCapabilities? NegotiatedDataCapabilities { get; }
}

internal sealed record AuthenticatedPeerDataCapabilities(
    bool ItemRead,
    bool DocumentPageRead,
    bool ItemWrite,
    bool PageContent);

/// <summary>Only the three credential-negotiated data groups; not a general capability/transport service locator.</summary>
public static class LibraryDataDelivery
{
    public static bool PageContent(ILibraryUseCases session)
    {
        return session.Capabilities.PageContent &&
               (session.Kind == LibrarySessionKind.Local || session is IAuthenticatedPeerDataNegotiation
               {
                   NegotiatedDataCapabilities.PageContent: true
               });
    }

    public static bool DocumentPageRead(ILibraryUseCases session)
    {
        return session.Capabilities.DocumentPageRead &&
               (session.Kind == LibrarySessionKind.Local || session is IAuthenticatedPeerDataNegotiation
               {
                   NegotiatedDataCapabilities.DocumentPageRead: true
               });
    }

    public static bool ItemWrite(ILibraryUseCases session)
    {
        return session.Capabilities.ItemWrite &&
               (session.Kind == LibrarySessionKind.Local || session is IAuthenticatedPeerDataNegotiation
               {
                   NegotiatedDataCapabilities.ItemWrite: true
               });
    }
}
