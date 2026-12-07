using System.Net;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Remote;
using Patchouli.Host.UseCases;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed class RemoteLifecycleAndBiblatexLoopbackTests
{
    private static readonly string[] ReadPaths =
    [
        PeerLifecycleProtocol.ListTrashItemsPath, PeerLifecycleProtocol.DetectDuplicatesPath,
        PeerLifecycleProtocol.ExportBiblatexPath
    ];

    private static readonly string[] WritePaths =
    [
        PeerLifecycleProtocol.CreateItemPath, PeerLifecycleProtocol.SoftDeleteItemsPath,
        PeerLifecycleProtocol.RestoreItemsPath, PeerLifecycleProtocol.PurgeItemsPath,
        PeerLifecycleProtocol.MergeItemsPath, PeerLifecycleProtocol.LookupMetadataPath
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Item_lifecycle_delegates_to_the_library_in_process_and_over_peer(bool usePeer)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId library = Success(await peer.Session.Services.Library.GetCurrentLibraryAsync()).LibraryId;
        await using RemoteLibrarySession? remote = usePeer ? await peer.ConnectAsync() : null;
        ILibraryItemLifecycleUseCases lifecycle = UseCases(peer, remote, library);

        ItemMetadata survivor = Success(await lifecycle.CreateItemAsync("book", "Lifecycle survivor"));
        ItemMetadata source = Success(await lifecycle.CreateItemAsync("book", "Lifecycle source"));
        survivor.LibraryId.Should().Be(library);
        survivor.ItemType.Should().Be("book");

        Success(await lifecycle.SoftDeleteItemsAsync([source.ItemId, source.ItemId])).Should().Be(1);
        LibraryTrashItemSummary trash = Success(await lifecycle.ListTrashItemsAsync()).Should().ContainSingle().Which;
        trash.ItemId.Should().Be(source.ItemId);
        trash.Title.Should().Be(source.Title);
        trash.DeletedAt.Should().BeAfter(DateTimeOffset.UnixEpoch);
        Success(await lifecycle.RestoreItemsAsync([source.ItemId])).Should().Be(1);
        Success(await lifecycle.ListTrashItemsAsync()).Should().BeEmpty();

        LibraryMetadataLookupBatchResult lookup = Success(await lifecycle.LookupMetadataBatchAsync(
            [survivor.ItemId, survivor.ItemId]));
        lookup.Should().Be(new LibraryMetadataLookupBatchResult(1, 0, 1, null));

        IItemService items = peer.Session.Services.Items;
        foreach (ItemId id in new[] { survivor.ItemId, source.ItemId })
        {
            Success(await items.AddIdentifierAsync(id, BuiltInIdentifierSchemes.DOI, "10.1234/lifecycle", null));
        }

        LibraryDuplicateDetectionResult duplicates = Success(await lifecycle.DetectDuplicatesAsync());
        duplicates.Watermark.LibraryId.Should().Be(library);
        duplicates.Watermark.LibraryRevision.Should().Be(
            Success(await peer.Session.Services.Library.GetCurrentLibraryAsync()).LibraryRevision);
        LibraryDuplicatePair pair = duplicates.Pairs.Should().ContainSingle().Which;
        new[] { pair.FirstItemId, pair.SecondItemId }.Should().BeEquivalentTo([survivor.ItemId, source.ItemId]);
        new[] { pair.FirstTitle, pair.SecondTitle }.Should().BeEquivalentTo([survivor.Title, source.Title]);
        pair.Reason.Should().Be(nameof(DuplicateItemReason.IdentifierMatch));

        Success(await lifecycle.MergeItemsAsync(survivor.ItemId, [source.ItemId])).Should().Be(survivor.ItemId);
        ItemLifecycleInfo merged = Success(await items.GetItemLifecycleAsync(source.ItemId));
        merged.State.Should().Be(ItemLifecycleState.Merged);
        merged.MergedIntoItemId.Should().Be(survivor.ItemId);
        Success(await items.GetItemAsync(survivor.ItemId)).Title.Should().Be(survivor.Title);
        Success(await lifecycle.DetectDuplicatesAsync()).Pairs.Should().BeEmpty();

        (await lifecycle.PurgeItemsAsync([survivor.ItemId])).ErrorCode.Should().Be(AppErrorCodes.NotFound);
        Success(await lifecycle.SoftDeleteItemsAsync([survivor.ItemId])).Should().Be(1);
        Success(await lifecycle.PurgeItemsAsync([survivor.ItemId])).Should().Be(1);
        Success(await items.GetItemLifecycleAsync(survivor.ItemId)).State.Should().Be(ItemLifecycleState.Purged);
        Success(await lifecycle.ListTrashItemsAsync()).Should().BeEmpty();
        peer.ScanBodies();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Biblatex_text_round_trips_without_host_file_references(bool usePeer)
    {
        BiblatexHelperTestSupport.RequireStagedHelperPath();
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId library = Success(await peer.Session.Services.Library.GetCurrentLibraryAsync()).LibraryId;
        await using RemoteLibrarySession? remote = usePeer ? await peer.ConnectAsync() : null;
        ILibraryItemLifecycleUseCases lifecycle = UseCases(peer, remote, library);

        string hostPath = peer.Database.Path.Replace('\\', '/');
        string biblatex = $$"""
                            @book{lifecycle-book,
                              title = {Lifecycle Round Trip},
                              author = {Lovelace, Ada},
                              date = {1843},
                              publisher = {Loopback Press},
                              file = { {{hostPath}} }
                            }
                            """;
        LibraryBiblatexImportTextResult imported = Success(await lifecycle.ImportBiblatexTextAsync(biblatex));
        imported.CreatedCount.Should().Be(1);
        imported.UpdatedCount.Should().Be(0);
        imported.SkippedCount.Should().Be(0);
        ItemId book = imported.AffectedItemIds.Should().ContainSingle().Which;
        Success(await peer.Session.Services.Documents.ListDocumentInstancesForItemAsync(book)).Should().BeEmpty();

        ItemMetadata pathBearing = Success(await peer.Session.Services.Items.CreateItemAsync(new CreateItemRequest(
            "book", "Custom field export",
            CustomFieldsJson: JsonSerializer.Serialize(new Dictionary<string, string> { ["file"] = hostPath }))));
        string sanitized = Success(await lifecycle.ExportBiblatexAsync([pathBearing.ItemId]));
        sanitized.Should().Contain("Custom field export").And.NotContain("file =").And.NotContain(hostPath);

        string exported = Success(await lifecycle.ExportBiblatexAsync([book]));
        exported.Should().Contain("Lifecycle Round Trip").And.NotContain("file =").And.NotContain(hostPath);
        LibraryBiblatexImportTextResult repeated = Success(await lifecycle.ImportBiblatexTextAsync(exported));
        repeated.CreatedCount.Should().Be(0);
        repeated.UpdatedCount.Should().Be(1);
        repeated.SkippedCount.Should().Be(0);
        repeated.AffectedItemIds.Should().Equal(book);
        peer.ScanBodies();
    }

    [Fact]
    public void Lifecycle_protocol_recognizes_only_its_endpoints()
    {
        string[] paths =
        [
            .. ReadPaths, .. WritePaths, PeerLifecycleProtocol.ImportBiblatexPath,
            PeerLifecycleProtocol.StartFullTranslationPath
        ];
        paths.Should().OnlyHaveUniqueItems();
        foreach (string path in paths)
        {
            path.Should().StartWith("/peer/v1/lifecycle/");
            PeerLifecycleProtocol.IsPath(path).Should().BeTrue();
            PeerLifecycleProtocol.IsPath(path + "/").Should().BeFalse();
        }

        PeerLifecycleProtocol.IsPath(PeerLifecycleProtocol.PathPrefix).Should().BeFalse();
        PeerLifecycleProtocol.IsPath(PeerLifecycleProtocol.PathPrefix + "items/unknown").Should().BeFalse();
        PeerLifecycleProtocol.IsPath(PeerOcrProtocol.QueuePath).Should().BeFalse();
    }

    [Fact]
    public async Task Lifecycle_endpoint_scopes_are_independent()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId library = Success(await peer.Session.Services.Library.GetCurrentLibraryAsync()).LibraryId;
        string read = (await peer.Server.IssueCredentialAsync(CatalogPeerScope.Read, TimeSpan.FromHours(1)))
            .TakeSecret()!;
        string write = (await peer.Server.IssueCredentialAsync(CatalogPeerScope.ItemWrite, TimeSpan.FromHours(1)))
            .TakeSecret()!;
        string import = (await peer.Server.IssueCredentialAsync(CatalogPeerScope.BibliographyImport,
            TimeSpan.FromHours(1))).TakeSecret()!;
        string translation = (await peer.Server.IssueCredentialAsync(CatalogPeerScope.TranslationInvocation,
            TimeSpan.FromHours(1))).TakeSecret()!;

        foreach (string path in ReadPaths)
        {
            AssertError(await SendAsync(peer, library, path, new { }, write), HttpStatusCode.Forbidden,
                "insufficient_scope");
        }

        foreach (string path in WritePaths)
        {
            AssertError(await SendAsync(peer, library, path, new { }, read), HttpStatusCode.Forbidden,
                "insufficient_scope");
        }

        const string importPath = PeerLifecycleProtocol.ImportBiblatexPath;
        const string translationPath = PeerLifecycleProtocol.StartFullTranslationPath;
        AssertError(await SendAsync(peer, library, importPath, new { }, write), HttpStatusCode.Forbidden,
            "insufficient_scope");
        AssertError(await SendAsync(peer, library, translationPath, new { }, write), HttpStatusCode.Forbidden,
            "insufficient_scope");
        AssertError(await SendAsync(peer, library, translationPath, new { }, import), HttpStatusCode.Forbidden,
            "insufficient_scope");
        AssertError(await SendAsync(peer, library, importPath, new { }, translation), HttpStatusCode.Forbidden,
            "insufficient_scope");
        AssertError(await SendAsync(peer, library, importPath, new { }, import), HttpStatusCode.BadRequest,
            CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, library, translationPath, new { }, translation), HttpStatusCode.BadRequest,
            CatalogPeerProtocol.InvalidRequest);

        (await SendAsync(peer, library, PeerLifecycleProtocol.ListTrashItemsPath, new { }, read))
            .Status.Should().Be((int)HttpStatusCode.OK);
        (await SendAsync(peer, library, PeerLifecycleProtocol.CreateItemPath,
                new PeerLifecycleCreateItem("book", "Write scope item"), write))
            .Status.Should().Be((int)HttpStatusCode.OK);
        peer.ScanBodies(read, write, import, translation);
    }

    [Fact]
    public async Task Lifecycle_rejects_nonmatching_envelopes_and_unbounded_or_malformed_payloads()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId library = Success(await peer.Session.Services.Library.GetCurrentLibraryAsync()).LibraryId;
        const string list = PeerLifecycleProtocol.ListTrashItemsPath;
        const string delete = PeerLifecycleProtocol.SoftDeleteItemsPath;

        AssertError(await SendAsync(peer, library, list, new { }, operation: "duplicates/detect"),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, LibraryId.New(), list, new { }), HttpStatusCode.Unauthorized,
            CatalogPeerProtocol.Unauthorized);
        AssertError(await SendAsync(peer, library, list, new { path = "unexpected" }),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, library, delete, new PeerLifecycleItems([default])),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        ItemId[] tooMany = Enumerable.Range(0, PeerLifecycleProtocol.MaxItemIds + 1)
            .Select(static _ => ItemId.New()).ToArray();
        AssertError(await SendAsync(peer, library, delete, new PeerLifecycleItems(tooMany)),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        AssertError(await SendAsync(peer, library, PeerLifecycleProtocol.ImportBiblatexPath,
                new PeerLifecycleText(new string('x', PeerLifecycleProtocol.MaxBiblatexTextLength + 1))),
            HttpStatusCode.BadRequest, CatalogPeerProtocol.InvalidRequest);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Missing_lifecycle_capability_fails_explicitly()
    {
        (await UnavailableLibraryItemLifecycle.Instance.ListTrashItemsAsync()).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        (await UnavailableLibraryItemLifecycle.Instance.StartFullTranslationAsync(DocumentInstanceId.New()))
            .ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
    }

    private static ILibraryItemLifecycleUseCases UseCases(RemoteCatalogSessionTests.Peer peer,
        RemoteLibrarySession? remote, LibraryId library)
    {
        return remote is null
            ? new LocalLibraryItemLifecycleUseCases(peer.Session.Services)
            : new RemoteItemLifecycleUseCases(remote, static () => true, static () => true, static () => true,
                static () => true, () => library);
    }

    private static T Success<T>(Result<T> result)
    {
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        return result.Value;
    }

    private static Task<RemoteCatalogSessionTests.Wire> SendAsync(RemoteCatalogSessionTests.Peer peer,
        LibraryId library, string path, object payload, string? credential = null, string? operation = null)
    {
        PeerInteractionRequest request = new(library, operation ?? path[PeerLifecycleProtocol.PathPrefix.Length..],
            JsonSerializer.SerializeToElement(payload, payload.GetType(), CatalogPeerProtocol.Json));
        return peer.SendAsync(HttpMethod.Post, path, request, credential);
    }

    private static void AssertError(RemoteCatalogSessionTests.Wire response, HttpStatusCode status, string errorCode)
    {
        response.Status.Should().Be((int)status);
        using JsonDocument body = JsonDocument.Parse(response.Body);
        body.RootElement.GetProperty("errorCode").GetString().Should().Be(errorCode);
    }
}
