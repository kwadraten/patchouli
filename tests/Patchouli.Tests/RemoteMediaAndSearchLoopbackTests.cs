using System.Net;
using System.Text.Json;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.Composition;
using Patchouli.Host.Remote;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Import;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Search;

namespace Patchouli.Tests;

public sealed class RemoteMediaAndSearchLoopbackTests
{
    [Fact]
    public async Task Read_scope_delivers_geometry_and_cropped_bgra_pixels_for_a_real_pdf()
    {
        await using RemotePdfImportTests.Fixture fixture = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession importer = await fixture.ConnectAsync();
        LibraryFileImportOutcome imported = Require(await importer.Import.ImportFileAsync(
            new LibraryFileImportRequest(fixture.Source, Guid.CreateVersion7())));
        HostServices services = fixture.Peer.Session.Services;
        DocumentInstanceId document = imported.DocumentInstanceId;
        Page page = Require(await services.Pages.ListPagesAsync(document))[0];
        Page rotated = Require(await services.Pages.UpdateUserRotationAsync(page.PageId, 90));

        string token = await IssueAsync(fixture.Server, CatalogPeerScope.Read);
        await using RemoteLibrarySession remote = await ConnectAsync(fixture.Server, token);
        Assert.True(remote.Capabilities.DocumentMedia);
        Assert.True(remote.Capabilities.Search);
        Assert.False(remote.Capabilities.FileImport);
        Assert.Equal(3, Require(await remote.DocumentMedia.GetPageCountAsync(document)));
        DocumentPageGeometry geometry = Require(await remote.DocumentMedia.GetPageGeometryAsync(document, page.PageId));
        Assert.Equal(new DocumentPageGeometry(document, page.PageId, rotated.PageIndex, rotated.Width, rotated.Height,
            rotated.Rotation, 90, rotated.CoordinateBasis, rotated.BasisWidth, rotated.BasisHeight), geometry);

        DocumentPageImageRequest request = new(document, page.PageId, 72,
            new NormalizedBBox(.25, .25, .5, .5));
        DocumentPageImage expected =
            Require(await fixture.Peer.Session.UseCases.DocumentMedia.RenderPageAsync(request));
        DocumentPageImage actual = Require(await remote.DocumentMedia.RenderPageAsync(request));
        Assert.Equal(expected with { BgraBytes = default }, actual with { BgraBytes = default });
        Assert.Equal(90, actual.UserRotationDegrees);
        Assert.True(actual.LeftPixels > 0 && actual.TopPixels > 0);
        Assert.Equal(actual.Stride * actual.HeightPixels, actual.BgraBytes.Length);
        Assert.Equal(expected.BgraBytes.ToArray(), actual.BgraBytes.ToArray());
    }

    [Fact]
    public async Task Read_scope_searches_indexed_boxes_reads_context_and_resolves_committed_evidence()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        HostServices services = peer.Session.Services;
        ItemMetadata item = Require(await services.Items.CreateItemAsync("book", "Indexed through the peer"));
        DocumentInstance document = Require(await services.Documents.AttachDocumentInstanceAsync(
            item.ItemId, null, DocumentInstanceType.PrimaryScan));
        DocumentInstanceId documentId = document.DocumentInstanceId;
        Page page = Require(await services.Pages.CreatePageAsync(documentId, 0, "1", null, null, 0,
            CoordinateBasis.NormalizedPage, null, null, "test", null));
        const string previous = "The neighboring text";
        const string matched = "peerneedle indexed text";
        DocumentTreeRevision working = Require(await services.DocumentTrees.BeginWorkingRevisionAsync(
            documentId, page.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload(previous)),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(.1, .3, .8, .1),
                    new TextBoxPayload(matched))
            ],
            DocumentTreeRevisionSource.Import));
        Assert.True((await services.DocumentTrees.CommitWorkingRevisionAsync(working.TreeRevisionId)).IsSuccess);
        Assert.True((await services.SearchUnits.RebuildForDocumentInstanceAsync(documentId)).IsSuccess);
        Assert.True((await services.SearchIndex.RebuildFtsForDocumentInstanceAsync(documentId)).IsSuccess);

        string token = await IssueAsync(peer.Server, CatalogPeerScope.Read);
        await using RemoteLibrarySession remote = await ConnectAsync(peer.Server, token);
        LibrarySearchPage results = Require(await remote.Search.SearchAsync(
            new LibraryFullTextSearchRequest("peerneedle", documentId, 1)));
        SearchPageResult hit = Assert.Single(results.Results);
        Assert.Equal((item.ItemId, documentId, page.PageId, 0),
            (hit.ItemId, hit.DocumentInstanceId, hit.PageId, hit.PageIndex));
        Assert.Null(results.NextCursor);
        SearchMatchedUnit match = Assert.Single(hit.MatchedUnits);
        Assert.Equal(matched, match.Text);
        Assert.Equal(working.TreeRevisionId, match.TreeRevisionId);

        IReadOnlyList<SearchMatchedUnit> context = Require(await remote.Search.GetContextAsync(
            new LibrarySearchContextRequest(match.UnitId, 1, 0)));
        Assert.Collection(context,
            unit =>
            {
                Assert.Equal(previous, unit.Text);
                Assert.False(unit.IsMatch);
            },
            unit => Assert.Equal(match, unit));

        EvidencePageText evidence = Require(await remote.Search.ResolveEvidenceAsync(
            new LibraryEvidenceRequest(documentId, 1, match.TreeRevisionId, match.BoxId)));
        Assert.Equal((documentId, page.PageId, 1, match.TreeRevisionId, (DocumentBoxId?)match.BoxId),
            (evidence.DocumentInstanceId, evidence.PageId, evidence.PageIndex1Based, evidence.TreeRevisionId,
                evidence.BoxId));
        Assert.Contains(matched, evidence.Markdown);
        EvidencePageText current =
            Require(await remote.Search.ResolveEvidenceAsync(new LibraryEvidenceRequest(documentId, 1)));
        Assert.Equal(match.TreeRevisionId, current.TreeRevisionId);
        Assert.Contains(previous, current.Markdown);

        Assert.Equal(AppErrorCodes.NotFound,
            (await remote.DocumentMedia.RenderPageAsync(new DocumentPageImageRequest(documentId, page.PageId)))
            .ErrorCode);
        Assert.Equal(AppErrorCodes.NotFound,
            (await remote.Search.GetContextAsync(new LibrarySearchContextRequest(SearchUnitId.New()))).ErrorCode);
        Assert.Null(remote.ConnectionError);
    }

    [Fact]
    public async Task Credential_without_read_gets_unavailable_use_cases_and_all_six_routes_return_403()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        string token = await IssueAsync(peer.Server, CatalogPeerScope.ItemWrite);
        await using RemoteLibrarySession remote = await ConnectAsync(peer.Server, token);
        Assert.False(remote.Capabilities.DocumentMedia);
        Assert.False(remote.Capabilities.Search);
        Assert.Same(UnavailableDocumentMediaUseCases.Instance, remote.DocumentMedia);
        Assert.Same(UnavailableLibrarySearchUseCases.Instance, remote.Search);
        LibraryId library = remote.Identity.LibraryId;
        DocumentInstanceId document = DocumentInstanceId.New();
        PageId page = PageId.New();
        LibraryFullTextSearchRequest query = new("peerneedle");
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await remote.DocumentMedia.GetPageCountAsync(document)).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable, (await remote.Search.SearchAsync(query)).ErrorCode);

        (string Path, object Body)[] requests =
        [
            (CatalogPeerProtocol.DocumentPageCountPath,
                new CatalogPeerReadRequest<CatalogPeerPageCountRequest>(library,
                    new CatalogPeerPageCountRequest(document))),
            (CatalogPeerProtocol.DocumentPageGeometryPath,
                new CatalogPeerReadRequest<CatalogPeerPageGeometryRequest>(library,
                    new CatalogPeerPageGeometryRequest(document, page))),
            (CatalogPeerProtocol.DocumentPageImagePath,
                new CatalogPeerReadRequest<DocumentPageImageRequest>(library,
                    new DocumentPageImageRequest(document, page))),
            (CatalogPeerProtocol.FullTextSearchPath,
                new CatalogPeerReadRequest<LibraryFullTextSearchRequest>(library, query)),
            (CatalogPeerProtocol.SearchContextPath,
                new CatalogPeerReadRequest<LibrarySearchContextRequest>(library,
                    new LibrarySearchContextRequest(SearchUnitId.New()))),
            (CatalogPeerProtocol.SearchEvidencePath,
                new CatalogPeerReadRequest<LibraryEvidenceRequest>(library, new LibraryEvidenceRequest(document, 1)))
        ];
        foreach ((string path, object body) in requests)
        {
            RemoteCatalogSessionTests.Wire response = await peer.SendAsync(HttpMethod.Post, path, body, token);
            Assert.Equal((int)HttpStatusCode.Forbidden, response.Status);
            using JsonDocument error = JsonDocument.Parse(response.Body);
            Assert.Equal("insufficient_scope", error.RootElement.GetProperty("errorCode").GetString());
        }

        RemoteCatalogSessionTests.Wire wrongLibrary = await peer.SendAsync(HttpMethod.Post,
            CatalogPeerProtocol.FullTextSearchPath, new CatalogPeerReadRequest<LibraryFullTextSearchRequest>(
                LibraryId.New(), query));
        Assert.Equal((int)HttpStatusCode.Unauthorized, wrongLibrary.Status);
    }

    private static async Task<string> IssueAsync(CatalogPeerHost host, CatalogPeerScope scope)
    {
        CatalogPeerCredentialGrant grant = await host.IssueCredentialAsync(scope, TimeSpan.FromHours(1));
        return grant.TakeSecret()!;
    }

    private static async Task<RemoteLibrarySession> ConnectAsync(CatalogPeerHost host, string token)
    {
        return Require(
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(host.Endpoint!, token)));
    }

    private static T Require<T>(Result<T> result)
    {
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return result.Value;
    }
}
