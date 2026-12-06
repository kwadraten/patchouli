using System.Net;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Remote;
using Patchouli.Host.UseCases;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Tests;

public sealed class RemoteTaxonomyLoopbackTests
{
    private static readonly string[] ReadPaths =
        [PeerTaxonomyProtocol.ListTagsPath, PeerTaxonomyProtocol.ListCollectionsPath];

    private static readonly string[] WritePaths =
    [
        PeerTaxonomyProtocol.AddTagToItemPath,
        PeerTaxonomyProtocol.RemoveTagFromItemPath,
        PeerTaxonomyProtocol.RenameTagPath,
        PeerTaxonomyProtocol.DeleteTagPath,
        PeerTaxonomyProtocol.SetTagPinnedPath,
        PeerTaxonomyProtocol.MergeTagsPath,
        PeerTaxonomyProtocol.CreateCollectionPath,
        PeerTaxonomyProtocol.RenameCollectionPath,
        PeerTaxonomyProtocol.DissolveCollectionPath,
        PeerTaxonomyProtocol.AddCollectionItemsPath,
        PeerTaxonomyProtocol.RemoveCollectionItemsPath
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tags_and_collections_share_the_same_local_and_peer_operations(bool usePeer)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId libraryId = (await peer.Session.Services.Library.GetCurrentLibraryAsync()).Value.LibraryId;
        ItemId itemId = (await peer.Session.Services.Items.CreateItemAsync("book", "Taxonomy item")).Value.ItemId;
        await using RemoteLibrarySession? remote = usePeer ? await peer.ConnectAsync() : null;
        ILibraryTaxonomyUseCases taxonomy = remote is null
            ? new LocalLibraryTaxonomyUseCases(peer.Session.Services)
            : new RemoteTaxonomyUseCases(remote, static () => true, static () => true, () => libraryId);

        await ExerciseTagsAsync(taxonomy, itemId, libraryId);
        await ExerciseCollectionsAsync(taxonomy, itemId, peer.Group, libraryId);

        (await peer.Session.Services.Items.GetItemAsync(itemId)).IsSuccess.Should().BeTrue();
        peer.ScanBodies();
    }

    [Fact]
    public void Taxonomy_protocol_recognizes_only_the_declared_paths()
    {
        foreach (string path in ReadPaths.Concat(WritePaths))
        {
            path.Should().StartWith("/peer/v1/taxonomy/");
            PeerTaxonomyProtocol.IsPath(path).Should().BeTrue();
            PeerTaxonomyProtocol.IsPath(path + "/").Should().BeFalse();
        }

        PeerTaxonomyProtocol.IsPath(PeerTaxonomyProtocol.PathPrefix).Should().BeFalse();
        PeerTaxonomyProtocol.IsPath(PeerTaxonomyProtocol.PathPrefix + "tags/unknown").Should().BeFalse();
        PeerTaxonomyProtocol.IsPath(PeerOcrProtocol.QueuePath).Should().BeFalse();
    }

    [Fact]
    public async Task Taxonomy_scope_depends_on_the_endpoint()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId libraryId = (await peer.Session.Services.Library.GetCurrentLibraryAsync()).Value.LibraryId;
        const string readToken = "persistent-taxonomy-loopback-read";
        await peer.Server.SetPersistentCredentialAsync(readToken, true);
        CatalogPeerCredentialGrant write = await peer.Server.IssueCredentialAsync(CatalogPeerScope.ItemWrite,
            TimeSpan.FromDays(365));
        string writeToken = write.TakeSecret()!;

        foreach (string path in ReadPaths)
        {
            (await SendAsync(peer, libraryId, path, new { }, readToken)).Status.Should().Be((int)HttpStatusCode.OK);
            AssertError(await SendAsync(peer, libraryId, path, new { }, writeToken), HttpStatusCode.Forbidden,
                "insufficient_scope");
        }

        foreach (string path in WritePaths)
        {
            AssertError(await SendAsync(peer, libraryId, path, new { }, readToken), HttpStatusCode.Forbidden,
                "insufficient_scope");
        }

        (await SendAsync(peer, libraryId, PeerTaxonomyProtocol.CreateCollectionPath,
                new PeerTaxonomyCollectionCreate("Write scope collection", null), writeToken)).Status.Should()
            .Be((int)HttpStatusCode.OK);
        peer.ScanBodies(readToken, writeToken);
    }

    [Fact]
    public async Task Taxonomy_rejects_mismatched_and_malformed_peer_requests()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId libraryId = (await peer.Session.Services.Library.GetCurrentLibraryAsync()).Value.LibraryId;
        string list = PeerTaxonomyProtocol.ListTagsPath;

        AssertError(await SendAsync(peer, libraryId, list, new { }, operation: "collections/list"),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, LibraryId.New(), list, new { }), HttpStatusCode.Unauthorized,
            CatalogPeerProtocol.Unauthorized);
        AssertError(await SendAsync(peer, libraryId, list, new { path = "unexpected-field" }),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, libraryId, PeerTaxonomyProtocol.SetTagPinnedPath, new { tagName = "red" }),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, libraryId, PeerTaxonomyProtocol.AddTagToItemPath,
            new PeerTaxonomyItemTag(default, "red")), HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);

        ItemId[] tooManyIds = Enumerable.Range(0, PeerTaxonomyProtocol.MaxItemIds + 1)
            .Select(static _ => ItemId.New()).ToArray();
        AssertError(await SendAsync(peer, libraryId, PeerTaxonomyProtocol.AddCollectionItemsPath,
                new PeerTaxonomyCollectionItems(peer.Group, tooManyIds)), HttpStatusCode.BadRequest,
            CatalogPeerProtocol.InvalidRequest);

        string oversized = JsonSerializer.Serialize(new PeerInteractionRequest(libraryId, "tags/delete",
            JsonSerializer.SerializeToElement(new PeerTaxonomyTag(new string('x', CatalogPeerProtocol.MaxRequestBytes)),
                CatalogPeerProtocol.Json)), CatalogPeerProtocol.Json);
        (await peer.SendRawAsync(PeerTaxonomyProtocol.DeleteTagPath, oversized)).Status.Should()
            .Be((int)HttpStatusCode.RequestEntityTooLarge);

        peer.ScanBodies();
    }

    [Fact]
    public async Task Missing_taxonomy_capability_fails_explicitly()
    {
        (await UnavailableLibraryTaxonomy.Instance.ListTagsAsync()).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await UnavailableLibraryTaxonomy.Instance.DissolveCollectionAsync(CollectionId.New())).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
    }

    private static async Task ExerciseTagsAsync(ILibraryTaxonomyUseCases taxonomy, ItemId itemId, LibraryId libraryId)
    {
        TaxonomyTagListResult initial = (await taxonomy.ListTagsAsync()).Value;
        initial.Watermark.LibraryId.Should().Be(libraryId);
        initial.Tags.Should().Contain(new TaxonomyTagSummary("red", 2, null, false));

        (await taxonomy.AddTagToItemAsync(itemId, " review ")).IsSuccess.Should().BeTrue();
        (await taxonomy.AddTagToItemAsync(itemId, "review")).IsSuccess.Should().BeTrue();
        TaxonomyTagListResult tagged = (await taxonomy.ListTagsAsync()).Value;
        tagged.Tags.Should().Contain(new TaxonomyTagSummary("review", 1, null, false));
        tagged.UntaggedItemCount.Should().Be(initial.UntaggedItemCount - 1);
        tagged.Watermark.LibraryRevision.Should().BeGreaterThan(initial.Watermark.LibraryRevision);

        (await taxonomy.RenameTagAsync("review", "checked")).IsSuccess.Should().BeTrue();
        TaxonomyTagListResult renamed = (await taxonomy.ListTagsAsync()).Value;
        renamed.Tags.Should().Contain(new TaxonomyTagSummary("checked", 1, null, false));
        renamed.Tags.Should().NotContain(tag => tag.Name == "review");

        (await taxonomy.SetTagPinnedAsync(" checked ", true)).IsSuccess.Should().BeTrue();
        TaxonomyTagListResult pinned = (await taxonomy.ListTagsAsync()).Value;
        pinned.Tags[0].Should().Be(new TaxonomyTagSummary("checked", 1, null, true));
        pinned.Watermark.LibraryRevision.Should().BeGreaterThan(renamed.Watermark.LibraryRevision);
        (await taxonomy.SetTagPinnedAsync("checked", true)).IsSuccess.Should().BeTrue();
        (await taxonomy.ListTagsAsync()).Value.Watermark.Should().Be(pinned.Watermark);

        (await taxonomy.SetTagPinnedAsync("checked", false)).IsSuccess.Should().BeTrue();
        (await taxonomy.ListTagsAsync()).Value.Tags.Should().Contain(new TaxonomyTagSummary("checked", 1, null, false));

        (await taxonomy.AddTagToItemAsync(itemId, "red")).IsSuccess.Should().BeTrue();
        (await taxonomy.MergeTagsAsync("checked", "red")).IsSuccess.Should().BeTrue();
        TaxonomyTagListResult merged = (await taxonomy.ListTagsAsync()).Value;
        merged.Tags.Should().Contain(new TaxonomyTagSummary("red", 3, null, false));
        merged.Tags.Should().NotContain(tag => tag.Name == "checked");

        (await taxonomy.RemoveTagFromItemAsync(itemId, "red")).IsSuccess.Should().BeTrue();
        (await taxonomy.DeleteTagAsync("blue")).IsSuccess.Should().BeTrue();
        TaxonomyTagListResult remaining = (await taxonomy.ListTagsAsync()).Value;
        remaining.Tags.Should().ContainSingle().Which.Should().Be(new TaxonomyTagSummary("red", 2, null, false));
        remaining.UntaggedItemCount.Should().Be(initial.UntaggedItemCount);
    }

    private static async Task ExerciseCollectionsAsync(ILibraryTaxonomyUseCases taxonomy, ItemId itemId,
        CollectionId existing, LibraryId libraryId)
    {
        TaxonomyCollectionListResult initial = (await taxonomy.ListCollectionsAsync()).Value;
        initial.Watermark.LibraryId.Should().Be(libraryId);
        initial.Collections.Should().ContainSingle().Which.Should()
            .Be(new TaxonomyCollectionSummary(existing, "Group", null, 1, 0));

        Result<TaxonomyCollectionSummary> created = await taxonomy.CreateCollectionAsync(" Reading ");
        created.IsSuccess.Should().BeTrue(created.ErrorCode);
        CollectionId id = created.Value.CollectionId;
        created.Value.Should().Be(new TaxonomyCollectionSummary(id, "Reading", null, 0, 0));
        (await taxonomy.CreateCollectionAsync("Nested", id)).ErrorCode.Should().Be(AppErrorCodes.UnsupportedOperation);
        (await taxonomy.CreateCollectionAsync("Reading")).ErrorCode.Should().Be(AppErrorCodes.Conflict);

        (await taxonomy.AddItemsToCollectionAsync(id, [itemId, itemId])).IsSuccess.Should().BeTrue();
        (await taxonomy.RenameCollectionAsync(id, "To review")).IsSuccess.Should().BeTrue();
        TaxonomyCollectionListResult updated = (await taxonomy.ListCollectionsAsync()).Value;
        updated.Collections.Should().Contain(new TaxonomyCollectionSummary(id, "To review", null, 1, 0));
        updated.Watermark.LibraryRevision.Should().BeGreaterThan(initial.Watermark.LibraryRevision);

        (await taxonomy.RemoveItemsFromCollectionAsync(id, [itemId])).IsSuccess.Should().BeTrue();
        (await taxonomy.ListCollectionsAsync()).Value.Collections.Should()
            .Contain(new TaxonomyCollectionSummary(id, "To review", null, 0, 0));
        (await taxonomy.AddItemsToCollectionAsync(id, [itemId])).IsSuccess.Should().BeTrue();
        (await taxonomy.DissolveCollectionAsync(id)).IsSuccess.Should().BeTrue();
        (await taxonomy.ListCollectionsAsync()).Value.Collections.Should().Equal(initial.Collections);
    }

    private static Task<RemoteCatalogSessionTests.Wire> SendAsync(RemoteCatalogSessionTests.Peer peer,
        LibraryId library, string path, object payload, string? credential = null, string? operation = null)
    {
        PeerInteractionRequest request = new(library, operation ?? path[PeerTaxonomyProtocol.PathPrefix.Length..],
            JsonSerializer.SerializeToElement(payload, payload.GetType(), CatalogPeerProtocol.Json));
        return peer.SendAsync(HttpMethod.Post, path, request, credential);
    }

    private static void AssertError(RemoteCatalogSessionTests.Wire response, HttpStatusCode status, string errorCode)
    {
        response.Status.Should().Be((int)status);
        JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(response.Body, CatalogPeerProtocol.Json)!
            .ErrorCode.Should().Be(errorCode);
    }
}
