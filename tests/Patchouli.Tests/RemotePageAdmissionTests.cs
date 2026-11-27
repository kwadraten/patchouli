using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("hello")]
    [InlineData("begin")]
    public async Task
        Transport_killed_during_owner_registration_or_before_begin_publication_never_orphans_or_double_releases(
            string phase)
    {
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath,
            source: inner => new PageLeaseSource(inner, leases));
        await CreateRemoteCleanupAudit();
        OwnerPublicationFault fault = new(phase);
        await using RemoteLibrarySession remote =
            await peer.ConnectAsync(decorate: inner => new PublicationFaultHandler(inner, fault));
        Task<Result<PageEditStart>>
            pending = remote.PageContent.BeginPageEditAsync(_library.DocumentA, _library.PageA1);
        await fault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task drained = leases.Drained;
        fault.Release.TrySetResult();
        (await pending.WaitAsync(TimeSpan.FromSeconds(10))).IsFailure.Should().BeTrue();
        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>(
            "select count(*) from document_tree_revisions where edit_session_id is not null")).Should().Be(0);
        (await db.ExecuteScalarAsync<int>("select count(*) from remote_cleanup_audit")).Should()
            .Be(phase == "begin" ? 1 : 0);
        leases.Active.Should().Be(0);
        leases.Duplicates.Should().Be(0);
        leases.Acquired.Should().Be(leases.Released);
    }

    [Fact]
    public async Task Owner_stream_quotas_are_two_per_credential_and_eight_global()
    {
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath,
            source: inner => new PageLeaseSource(inner, leases));
        LibraryId library = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId;
        using HttpClient http = new();
        List<HttpResponseMessage> responses = new();
        try
        {
            for (int credential = 0; credential < 4; credential++)
            {
                CatalogPeerCredentialGrant grant = await peer.Server.IssueCredentialAsync(TimeSpan.FromHours(1));
                string token = grant.TakeSecret()!;
                for (int owner = 0; owner < 2; owner++)
                {
                    HttpResponseMessage response = await OpenRawOwner(http, peer, library, Guid.NewGuid(), token);
                    response.StatusCode.Should().Be(HttpStatusCode.OK);
                    responses.Add(response);
                }

                if (credential == 0)
                {
                    using HttpResponseMessage third = await OpenRawOwner(http, peer, library, Guid.NewGuid(), token);
                    third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                }
            }

            using HttpResponseMessage ninth = await OpenRawOwner(http, peer, library, Guid.NewGuid(), peer.Token);
            ninth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            await leases.WhenActive(8).WaitAsync(TimeSpan.FromSeconds(5));
            leases.Active.Should().Be(8);
            await peer.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await leases.Drained.WaitAsync(TimeSpan.FromSeconds(5));
            leases.Duplicates.Should().Be(0);
            leases.Acquired.Should().Be(leases.Released);
        }
        finally
        {
            foreach (HttpResponseMessage response in responses)
            {
                response.Dispose();
            }
        }
    }

    private static async Task<HttpResponseMessage> OpenRawOwner(HttpClient http, DataPeer peer, LibraryId library,
        Guid owner, string token)
    {
        using HttpRequestMessage request = new(HttpMethod.Get,
            peer.Server.Endpoint + PeerPageContentProtocol.OwnerPath + "?owner=" + owner + "&library=" + library);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private sealed class OwnerPublicationFault(string phase)
    {
        public string Phase => phase;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PublicationFaultHandler(HttpMessageHandler inner, OwnerPublicationFault fault)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken token)
        {
            bool cut = fault.Phase == "hello" && request.RequestUri!.AbsolutePath == PeerPageContentProtocol.OwnerPath;
            if (fault.Phase == "begin" && request.RequestUri!.AbsolutePath == PeerPageContentProtocol.Path &&
                request.Content is not null)
            {
                using JsonDocument body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
                cut = body.RootElement.GetProperty("operation").GetString() == "begin";
            }

            HttpResponseMessage response = await base.SendAsync(request, token);
            if (cut)
            {
                fault.Entered.TrySetResult();
                await fault.Release.Task.WaitAsync(token);
                response.Dispose();
                throw new HttpRequestException("Injected transport death before ownership publication.");
            }

            return response;
        }
    }
}
