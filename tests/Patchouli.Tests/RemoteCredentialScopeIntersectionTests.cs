using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Host.Remote;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Tests;

public sealed class RemoteCredentialScopeIntersectionTests
{
    [Fact]
    public async Task Read_only_credential_allows_queries_and_forbids_mutation_endpoints()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        CatalogPeerCredentialGrant grant =
            await peer.Server.IssueCredentialAsync(CatalogPeerScope.Read, TimeSpan.FromHours(1));
        string token = grant.TakeSecret()!;
        await using RemoteLibrarySession remote = await ConnectAsync(peer, token);

        remote.Capabilities.Should().Match<LibrarySessionCapabilities>(value =>
            value.Catalog && value.Changes && value.ItemBrowse && value.ItemRead && value.DocumentPageRead &&
            value.CitationInterop && !value.ItemWrite && !value.PageContent && !value.FileImport &&
            !value.BibliographyImport && !value.WebCapture && !value.TranslationInvocation);
        LibraryId library = remote.Identity.LibraryId;
        Result<LibraryCatalogPage> browse = await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(10));
        browse.Value.Items.Should().Contain(item => item.Title == "Alpha");

        McpCommandService commands = new(remote);
        (await commands.FindAsync(new McpFindRequest("Alpha", "patchouli://items/", null)))
            .IsSuccess.Should().BeTrue();
        (await commands.AddAsync(new McpAddRequest("document.pdf"))).Error!.Detail.Should()
            .Contain(SessionErrorCodes.CapabilityUnavailable);

        foreach ((string path, string operation) in new[]
                 {
                     (PeerInteractionProtocol.ItemWritePath, "item"),
                     (PeerPageContentProtocol.Path, "begin"),
                     (PeerInteractionProtocol.CitationsPath, "import-entry"),
                     (PeerInteractionProtocol.CapturePath, "save"),
                     (PeerInteractionProtocol.CapturePath, "translation-web")
                 })
        {
            PeerInteractionRequest request = new(library, operation, JsonSerializer.SerializeToElement(new { }));
            AssertError(await peer.SendAsync(HttpMethod.Post, path, request, token), HttpStatusCode.Forbidden,
                "insufficient_scope");
        }

        AssertError(await peer.SendAsync(HttpMethod.Post, PeerPdfUploadProtocol.Path, credential: token),
            HttpStatusCode.Forbidden, "insufficient_scope");
        AssertError(await peer.SendAsync(HttpMethod.Get, PeerPageContentProtocol.OwnerPath, credential: token),
            HttpStatusCode.Forbidden, "insufficient_scope");
        peer.ScanBodies(token);
    }

    [Fact]
    public async Task Item_write_scope_does_not_authorize_data_reads()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        CatalogPeerCredentialGrant grant =
            await peer.Server.IssueCredentialAsync(CatalogPeerScope.ItemWrite, TimeSpan.FromHours(1));
        string token = grant.TakeSecret()!;
        await using RemoteLibrarySession remote = await ConnectAsync(peer, token);

        remote.Capabilities.ItemWrite.Should().BeTrue();
        remote.Capabilities.ItemRead.Should().BeFalse();
        remote.Capabilities.ItemBrowse.Should().BeFalse();
        remote.Capabilities.Changes.Should().BeFalse();

        CatalogPeerBrowse browse = new(remote.Identity.LibraryId, new LibraryCatalogBrowseRequest(10));
        foreach (string path in new[] { CatalogPeerProtocol.BrowsePath, CatalogPeerProtocol.ChangesPath })
        {
            AssertError(await peer.SendAsync(HttpMethod.Post, path, browse, token), HttpStatusCode.Forbidden,
                "insufficient_scope");
        }

        PeerInteractionRequest read = new(remote.Identity.LibraryId, "item", JsonSerializer.SerializeToElement(
            new { itemId = ItemId.New() }, CatalogPeerProtocol.Json));
        AssertError(await peer.SendAsync(HttpMethod.Post, PeerInteractionProtocol.ItemReadPath, read, token),
            HttpStatusCode.Forbidden, "insufficient_scope");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Mcp_item_write_requires_both_credential_and_local_policy(bool credentialAllowsPut,
        bool localAllowsPut)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        CatalogPeerScope scope = credentialAllowsPut
            ? CatalogPeerScope.Read | CatalogPeerScope.ItemWrite
            : CatalogPeerScope.Read;
        CatalogPeerCredentialGrant grant = await peer.Server.IssueCredentialAsync(scope, TimeSpan.FromHours(1));
        int attempts = 0;
        await using RemoteLibrarySession remote =
            await ConnectAsync(peer, grant.TakeSecret()!, () => Interlocked.Increment(ref attempts));
        remote.Capabilities.ItemWrite.Should().Be(credentialAllowsPut);
        remote.Capabilities.PageContent.Should().BeFalse();
        remote.Capabilities.FileImport.Should().BeFalse();

        Result<LibraryCatalogPage> browse = await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(10));
        ItemId item = browse.Value.Items.Single(row => row.Title == "Alpha").ItemId;
        string uri = McpResourceUris.ItemUri(item);
        McpServerSettings settings = McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
        {
            DomainPermissions = [new McpDomainPermission("items", "put", localAllowsPut)]
        };
        McpCommandService commands = new(remote, permissionSettings: _ => Task.FromResult(settings));
        McpCommandResult<McpFetchMeta, McpFetchResult> fetch = await commands.FetchAsync(new McpFetchRequest([uri],
            null, null));
        fetch.IsSuccess.Should().BeTrue(fetch.Error?.Detail);
        JsonNode yaml = McpYamlCodec.Decode(fetch.Envelope!.Entries.Single().Content!);
        string expected = yaml["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>();
        yaml["csl"]!["title"] = "Updated through MCP";

        int before = Volatile.Read(ref attempts);
        McpCommandResult<McpPutMeta, McpPutResult> put =
            await commands.PutAsync(new McpPutRequest(uri, McpYamlCodec.Encode(yaml), ExpectedUpdatedAt: expected));

        if (credentialAllowsPut && localAllowsPut)
        {
            put.IsSuccess.Should().BeTrue(put.Error?.Detail);
            Volatile.Read(ref attempts).Should().BeGreaterThan(before);
            (await peer.Session.Services.Items.GetItemAsync(item)).Value.Title.Should().Be("Updated through MCP");
        }
        else
        {
            McpErrorCode code = credentialAllowsPut ? McpErrorCode.PermissionDenied : McpErrorCode.Unavailable;
            put.Error!.Code.Should().Be((int)code);
            Volatile.Read(ref attempts).Should().Be(before);
            (await peer.Session.Services.Items.GetItemAsync(item)).Value.Title.Should().Be("Alpha");
        }
    }

    [Fact]
    public async Task Revoking_a_credential_denies_the_next_request_in_an_existing_session()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        CatalogPeerCredentialGrant grant =
            await peer.Server.IssueCredentialAsync(CatalogPeerScope.Read, TimeSpan.FromHours(1));
        string token = grant.TakeSecret()!;
        await using RemoteLibrarySession remote = await ConnectAsync(peer, token);
        LibraryCatalogBrowseRequest query = new(10);
        (await remote.Catalog.BrowseItemsAsync(query)).IsSuccess.Should().BeTrue();

        peer.Server.RevokeCredential(grant.Handle).Should().Be(CatalogPeerRevokeResult.Completed);

        (await remote.Catalog.BrowseItemsAsync(query)).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        AssertError(await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath, credential: token),
            HttpStatusCode.Unauthorized, CatalogPeerProtocol.Unauthorized);
        (await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath)).Status
            .Should().Be((int)HttpStatusCode.OK);
    }

    private static async Task<RemoteLibrarySession> ConnectAsync(RemoteCatalogSessionTests.Peer peer, string token,
        Action? attempted = null)
    {
        Func<HttpMessageHandler> transport = peer.Transport;
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, token),
            () => attempted is null ? transport() : new CountingHandler(transport(), attempted));
        connected.IsSuccess.Should().BeTrue(connected.ErrorCode);
        return connected.Value;
    }

    private static void AssertError(RemoteCatalogSessionTests.Wire response, HttpStatusCode status, string code)
    {
        response.Status.Should().Be((int)status);
        CatalogPeerReply<CatalogPeerSession> reply =
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(response.Body, CatalogPeerProtocol.Json)!;
        reply.Value.Should().BeNull();
        reply.ErrorCode.Should().Be(code);
    }

    private sealed class CountingHandler(HttpMessageHandler inner, Action attempted) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            attempted();
            return base.SendAsync(request, cancellationToken);
        }
    }
}
