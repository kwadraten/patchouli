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

/// <summary>Library data delivery authorized by the local session or the authenticated peer descriptor.</summary>
public static class LibraryDataDelivery
{
    public static bool ItemBrowse(ILibraryUseCases session)
    {
        return session.Capabilities.ItemBrowse && HasAuthenticatedDescriptor(session);
    }

    public static bool ItemRead(ILibraryUseCases session)
    {
        return session.Capabilities.ItemRead &&
               (session.Kind == LibrarySessionKind.Local || session is IAuthenticatedPeerDataNegotiation
               {
                   NegotiatedDataCapabilities.ItemRead: true
               });
    }

    public static bool FileImport(ILibraryUseCases session)
    {
        return session.Capabilities.FileImport && HasAuthenticatedDescriptor(session);
    }

    private static bool HasAuthenticatedDescriptor(ILibraryUseCases session)
    {
        return session.Kind == LibrarySessionKind.Local ||
               session is IAuthenticatedPeerDataNegotiation { NegotiatedDataCapabilities: not null };
    }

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
