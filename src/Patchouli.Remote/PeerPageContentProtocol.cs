using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;

namespace Patchouli.Remote;

public sealed record PeerPagePutLocation(DocumentInstanceId DocumentId, int PageIndex);

public sealed record PeerPageSourceReply(
    string? ErrorCode,
    string? ErrorMessage,
    BoxContentFailureDetails? Details = null);

public sealed record PeerPageSourceTargetReply(
    UseCases.Documents.PageSourcePutTarget? Target,
    string? ErrorCode,
    string? ErrorMessage);

public static class PeerPageContentProtocol
{
    public const string Path = "/peer/library/v1/page-content";
    public const string OwnerPath = "/peer/library/v1/page-owner";
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan LossThreshold = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromSeconds(120);
    public const int OwnersPerCredential = 2;
    public const int MaxOwners = 8;

    internal static IJsonTypeInfoResolver PayloadTypes()
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(DocumentBoxPayload))
            {
                return;
            }

            info.PolymorphismOptions = new JsonPolymorphismOptions { TypeDiscriminatorPropertyName = "$payload" };
            foreach ((Type Type, string Name) pair in new (Type Type, string Name)[]
                     {
                         (typeof(TextBoxPayload), "text"), (typeof(EquationBoxPayload), "equation"),
                         (typeof(ListBoxPayload), "list"), (typeof(TableBoxPayload), "table"),
                         (typeof(AlgorithmBoxPayload), "algorithm"),
                         (typeof(PimTextPayload), "pim-v1"), (typeof(PimListPayload), "pim-list-v1"),
                         (typeof(CodeBoxPayload), "code"), (typeof(MediaBoxPayload), "media")
                     })
            {
                info.PolymorphismOptions.DerivedTypes.Add(new JsonDerivedType(pair.Type, pair.Name));
            }
        });
        return resolver;
    }
}

public sealed record PeerPageCall(Guid OwnerId, PageEditSessionId? SessionId, JsonElement Data);

public sealed record PeerPageLocation(
    DocumentInstanceId DocumentId,
    PageId PageId,
    DocumentTreeRevisionId? RevisionId = null);

public sealed record PeerPageBox(
    DocumentBoxId BoxId,
    NormalizedBBox? BBox = null,
    bool? Suppressed = null,
    DocumentBoxId? SourceBoxId = null);

public sealed record PeerLogicalPage(DocumentBoxId? After, NormalizedBBox BBox);

public sealed record PeerOcrAdoption(DocumentBoxId BoxId, LocalOcrCandidate Candidate);

public sealed record PeerPageAck(bool Accepted);

public sealed record PeerPageBoxes(IReadOnlyList<DocumentBox> Boxes);

public sealed record PeerPageHistory(IReadOnlyList<DocumentTreeRevision> Revisions);

public sealed record PeerPageOwnerEnd(string ErrorCode);

public sealed record PeerPageOwnerHello(Guid OwnerId, LibraryId LibraryId, DateTimeOffset Expires);
