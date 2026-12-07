using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Remote;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_page_draft_survives_stream_loss_and_commits_after_takeover(bool restartPeer)
    {
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath,
            source: inner => new PageLeaseSource(inner, leases));
        using CancellationTokenSource cut = new();
        ReconnectObservation first = new();
        await using RemoteLibrarySession remote = await peer.ConnectAsync(decorate: inner =>
            new ReconnectObserver(new CutPageOwnerHandler(inner, cut.Token), first));
        RemotePageContentUseCases original = (RemotePageContentUseCases)remote.PageContent;
        DocumentInstanceId document = _library.DocumentA;
        PageId page = _library.PageA1;
        DocumentTreeRevisionId head = (await original.GetCurrentRevisionAsync(document, page)).Value.TreeRevisionId;
        long revision = await ItemRevision(_library.ConnectionFactory);
        Result<PageEditStart> begun = await original.BeginPageEditAsync(document, page);
        begun.IsSuccess.Should().BeTrue(begun.ErrorMessage);
        PageEditStart start = begun.Value;
        DocumentBoxId box = start.Baseline.Boxes.Single().BoxId;
        const string edit = "Uncommitted text from the disconnected editor";
        Result updated = await original.UpdateLeafAsync(start.Session.SessionId,
            new UpdateLeafCommand(box, DocumentBoxType.Text, new TextBoxPayload(edit)));
        updated.IsSuccess.Should().BeTrue(updated.ErrorMessage);

        await using (RemoteLibrarySession concurrent = await peer.ConnectAsync())
        {
            (await concurrent.PageContent.BeginPageEditAsync(document, page)).ErrorCode
                .Should().Be(PageEditConcurrencyErrors.StaleDraft);
        }

        Task ownerEnded = original.OwnersEnded;
        Task drained = leases.Drained;
        cut.Cancel();
        await ownerEnded.WaitAsync(TimeSpan.FromSeconds(10));
        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        original.IsSessionActive(start.Session.SessionId).Should().BeFalse();
        (await peer.Session.Services.DocumentTrees.GetPageEditAsync(start.Session.SessionId)).Value
            .Should().Be(start.Session);
        (await peer.Session.Services.DocumentTrees.ListBoxesAsync(start.Session.DraftRevisionId))
            .Value.Single().Payload.Should().Be(new TextBoxPayload(edit));
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision);

        if (restartPeer)
        {
            await peer.Server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            peer.ServerOverride = new CatalogPeerHost(new PageLeaseSource(peer.Runtime, leases), (_, _, _) => { });
            await peer.Server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
            CatalogPeerCredentialGrant grant = await peer.Server.IssueCredentialAsync(TimeSpan.FromHours(1));
            peer.Token = grant.TakeSecret()!;
        }

        ReconnectObservation second = new();
        await using RemoteLibrarySession reconnect = await peer.ConnectAsync(decorate: inner =>
            new ReconnectObserver(inner, second));
        second.ClientSessionId.Should().NotBe(first.ClientSessionId);
        second.Descriptor.Identity.LibraryId.Should().Be(first.Descriptor.Identity.LibraryId);
        Guid.TryParse(first.Descriptor.HostInstanceId, out _).Should().BeTrue();
        first.Descriptor.HostEpoch.Should().BePositive();
        (await reconnect.PageContent.GetCurrentRevisionAsync(document, page)).Value.TreeRevisionId.Should().Be(head);

        Result<PageEditStart> recovered;
        if (restartPeer)
        {
            Guid.TryParse(second.Descriptor.HostInstanceId, out _).Should().BeTrue();
            second.Descriptor.HostInstanceId.Should().NotBe(first.Descriptor.HostInstanceId);
            second.Descriptor.HostEpoch.Should().BeGreaterThan(first.Descriptor.HostEpoch);
            (await reconnect.PageContent.BeginPageEditAsync(document, page)).ErrorCode
                .Should().Be(PageEditConcurrencyErrors.StaleDraft);
            IPeerPageDraftRecovery recovery = (IPeerPageDraftRecovery)reconnect.PageContent;
            (await recovery.RecoverPageEditAsync(document, page, PageEditSessionId.New(), head)).ErrorCode
                .Should().Be(AppErrorCodes.NotFound);
            (await recovery.RecoverPageEditAsync(document, page, start.Session.SessionId,
                    start.Session.DraftRevisionId))
                .ErrorCode.Should().Be(AppErrorCodes.Conflict);
            recovered = await recovery.RecoverPageEditAsync(document, page, start.Session.SessionId, head);
        }
        else
        {
            second.Descriptor.HostInstanceId.Should().Be(first.Descriptor.HostInstanceId);
            second.Descriptor.HostEpoch.Should().Be(first.Descriptor.HostEpoch);
            recovered = await reconnect.PageContent.BeginPageEditAsync(document, page);
        }

        recovered.IsSuccess.Should().BeTrue(recovered.ErrorMessage);
        recovered.Value.Session.Should().Be(start.Session);
        recovered.Value.Baseline.Boxes.Single().Payload.Should().Be(new TextBoxPayload(edit));
        second.OwnerId.Should().NotBe(first.OwnerId);

        using HttpClient stale = new();
        stale.DefaultRequestHeaders.Add(CatalogPeerProtocol.ClientSessionIdHeader, first.ClientSessionId.ToString());
        (await PageOwnerRpc<PeerPageAck>(stale, peer, first.OwnerId, start.Session.SessionId, "discard", new { }))
            .ErrorCode.Should().Be(PageEditConcurrencyErrors.EndedSession);
        (await PageOwnerRpc<PeerPageAck>(stale, peer, second.OwnerId, start.Session.SessionId, "discard", new { }))
            .ErrorCode.Should().Be(CatalogPeerProtocol.Unauthorized);

        Result<DocumentTreeRevision> committed =
            await reconnect.PageContent.CommitPageEditAsync(start.Session.SessionId);
        committed.IsSuccess.Should().BeTrue(committed.ErrorMessage);
        committed.Value.TreeRevisionId.Should().Be(start.Session.DraftRevisionId);
        committed.Value.ParentTreeRevisionId.Should().Be(head);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision + 1);
        PageContentSnapshot snapshot =
            (await reconnect.PageContent.ReadAsync(new PageContentRead(document, page))).Value;
        snapshot.RevisionId.Should().Be(committed.Value.TreeRevisionId);
        snapshot.Boxes.Single().Payload.Should().Be(new TextBoxPayload(edit));
    }

    private sealed class ReconnectObservation
    {
        internal Guid ClientSessionId;
        internal Guid OwnerId;
        internal CatalogPeerSession Descriptor = null!;
    }

    private sealed class ReconnectObserver(HttpMessageHandler inner, ReconnectObservation observed)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (uri.AbsolutePath == CatalogPeerProtocol.SessionPath)
            {
                observed.ClientSessionId = Guid.Parse(request.Headers
                    .GetValues(CatalogPeerProtocol.ClientSessionIdHeader).Single());
                observed.Descriptor = JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                    await response.Content.ReadAsStringAsync(cancellationToken), CatalogPeerProtocol.Json)!.Value!;
            }
            else if (uri.AbsolutePath == PeerPageContentProtocol.OwnerPath)
            {
                observed.OwnerId = Guid.Parse(uri.Query.Split('&', 2)[0]["?owner=".Length..]);
            }

            return response;
        }
    }
}
