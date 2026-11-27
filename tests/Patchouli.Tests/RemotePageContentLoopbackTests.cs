using System.Text.Json;
using Dapper;
using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.Remote;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task
        Remote_page_snapshot_is_byte_identical_to_fresh_local_projection_including_markdown_overlaps_and_stamp()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.PageContent.Should().BeTrue();
        HostServices s = peer.Session.Services;
        LocalPageContentUseCases local = new(s.DocumentTrees, s.DocumentTreeEditor,
            (IPageEditExpectationProvider)s.DocumentTrees, s.DocumentMarkdown, s.Markdown, s.Overlaps);
        PageContentRead request = new(_library.DocumentA, _library.PageA1);
        Result<PageContentSnapshot> expected = await local.ReadAsync(request);
        Result<PageContentSnapshot> actual = await remote.PageContent.ReadAsync(request);
        actual.IsSuccess.Should().BeTrue(actual.ErrorMessage);
        JsonSerializer.Serialize(actual.Value, CatalogPeerProtocol.Json).Should()
            .Be(JsonSerializer.Serialize(expected.Value, CatalogPeerProtocol.Json));
        remote.PageContent.IsCurrent(actual.Value).Should().BeTrue();
        await local.StopAsync();
        peer.AssertSafe();
    }

    [Fact]
    public async Task
        Remote_page_manual_mutations_commit_history_discard_and_revert_use_same_core_identity_and_transaction()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        IPageContentUseCases group = remote.PageContent;
        Result<PageEditStart> begun = await group.BeginPageEditAsync(_library.DocumentA, _library.PageA1);
        begun.IsSuccess.Should().BeTrue(begun.ErrorMessage);
        PageEditStart start = begun.Value;
        PageEditSessionId id = start.Session.SessionId;
        group.AdoptPageEdit(id).IsSuccess.Should().BeTrue();
        (await peer.Session.Services.DocumentTrees.GetPageEditAsync(id)).Value.Should().Be(start.Session);
        DocumentBox first = start.Baseline.Boxes.Single();
        DocumentBoxId secondId = DocumentBoxId.New();
        Result<DocumentBox> second = await group.DrawAndInsertLeafAsync(id,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null, new NormalizedBBox(.1, .4, .6, .1),
                new TextBoxPayload("second"), BoxId: secondId));
        second.IsSuccess.Should().BeTrue(second.ErrorMessage);
        second.Value.BoxId.Should().Be(secondId);
        await AssertRemoteDraft(group, peer, start.Session);
        (await group.UpdateLeafAsync(id,
                new UpdateLeafCommand(first.BoxId, DocumentBoxType.Text, new TextBoxPayload("manual")))).IsSuccess
            .Should()
            .BeTrue();
        (await group.UpdateBBoxAsync(id, first.BoxId, new NormalizedBBox(.1, .1, .7, .15))).IsSuccess.Should().BeTrue();
        (await group.MoveBoxAsync(id, new MoveBoxCommand(first.BoxId, null, secondId))).IsSuccess.Should().BeTrue();
        Result<IReadOnlyList<DocumentBox>> split = await group.SplitLeafAsync(id,
            new SplitLeafCommand(first.BoxId, new NormalizedBBox(.1, .1, .3, .1), new TextBoxPayload("left"),
                new NormalizedBBox(.5, .1, .3, .1), new TextBoxPayload("right")));
        split.IsSuccess.Should().BeTrue(split.ErrorMessage);
        split.Value.Should().HaveCount(2);
        Result<DocumentBox> merge = await group.MergeLeavesAsync(id,
            new MergeLeavesCommand(split.Value.Select(box => box.BoxId).ToArray(), new TextBoxPayload("merged")));
        merge.IsSuccess.Should().BeTrue(merge.ErrorMessage);
        DocumentBoxId survivor = merge.Value.BoxId;
        (await group.SetSuppressedAsync(id, survivor, true)).IsSuccess.Should().BeTrue();
        (await group.SetSuppressedAsync(id, survivor, false)).IsSuccess.Should().BeTrue();
        (await group.SetContinuationAsync(id, survivor, secondId)).IsSuccess.Should().BeTrue();
        (await group.SetContinuationAsync(id, survivor, null)).IsSuccess.Should().BeTrue();
        (await group.AcceptLocalOcrCandidateAsync(id, survivor,
                new LocalOcrCandidate(DocumentBoxType.Text, new TextBoxPayload("adopted candidate"), null))).IsSuccess
            .Should().BeTrue();
        (await group.DeleteBoxAsync(id, secondId)).IsSuccess.Should().BeTrue();
        Result<DocumentBox> logical =
            await group.InsertLogicalPageAsync(id, survivor, new NormalizedBBox(0, .6, 1, .4));
        logical.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed,
            "the unchanged validator rejects mixing direct leaves with logical-page roots");
        await AssertRemoteDraft(group, peer, start.Session);
        PageContentSnapshot snapshot =
            (await group.ReadAsync(new PageContentRead(_library.DocumentA, _library.PageA1,
                start.Session.DraftRevisionId, id))).Value;
        long revision = await ItemRevision(_library.ConnectionFactory);
        Result<DocumentTreeRevision> committed = await group.CommitPageEditAsync(id);
        committed.IsSuccess.Should().BeTrue(committed.ErrorMessage);
        committed.Value.TreeRevisionId.Should().Be(start.Session.DraftRevisionId);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision + 1);
        (await peer.Session.Services.DocumentTrees.ListBoxesAsync(committed.Value.TreeRevisionId)).Value
            .Select(box => box.BoxId).Should().Equal(snapshot.Boxes.Select(box => box.BoxId));
        Result<IReadOnlyList<DocumentTreeRevision>> history =
            await group.ListRevisionsAsync(_library.DocumentA, _library.PageA1);
        JsonSerializer.Serialize(history.Value, CatalogPeerProtocol.Json).Should().Be(
            JsonSerializer.Serialize(
                (await peer.Session.Services.DocumentTrees.ListRevisionsAsync(_library.DocumentA, _library.PageA1))
                .Value, CatalogPeerProtocol.Json));
        PageEditStart edit2 = (await group.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        (await group.DeleteBoxAsync(edit2.Session.SessionId, survivor)).IsSuccess.Should().BeTrue();
        (await group.DiscardPageEditAsync(edit2.Session.SessionId)).IsSuccess.Should().BeTrue();
        PageContentSnapshot restored =
            (await group.ReadAsync(new PageContentRead(_library.DocumentA, _library.PageA1))).Value;
        restored.Boxes.Should().Equal(snapshot.Boxes);
        DocumentTreeRevision target = history.Value.First(row => row.TreeRevisionId != committed.Value.TreeRevisionId);
        Result<DocumentTreeRevision> revert =
            await group.RevertToRevisionAsync(_library.DocumentA, _library.PageA1, target.TreeRevisionId);
        revert.IsSuccess.Should().BeTrue(revert.ErrorMessage);
        (await group.ReadAsync(new PageContentRead(_library.DocumentA, _library.PageA1))).Value.Boxes
            .Select(box => box.Payload).Should().Equal(start.Baseline.Boxes.Select(box => box.Payload));
        peer.AssertSafe();
    }

    [Fact]
    public async Task Remote_logical_page_insert_uses_valid_hierarchy_and_discard_restores_exact_baseline()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        IPageContentUseCases group = remote.PageContent;
        PageEditStart start = (await group.BeginPageEditAsync(_library.DocumentA, _library.PageA2)).Value;
        foreach (DocumentBox box in start.Baseline.Boxes)
        {
            (await group.DeleteBoxAsync(start.Session.SessionId, box.BoxId)).IsSuccess.Should().BeTrue();
        }

        Result<DocumentBox> logical =
            await group.InsertLogicalPageAsync(start.Session.SessionId, null, new NormalizedBBox(0, 0, 1, 1));
        logical.IsSuccess.Should().BeTrue(logical.ErrorMessage);
        Result<DocumentBox> leaf = await group.DrawAndInsertLeafAsync(start.Session.SessionId,
            new InsertLeafCommand(logical.Value.BoxId, null, DocumentBoxType.Text, null,
                new NormalizedBBox(.1, .1, .7, .1), new TextBoxPayload("nested remote leaf")));
        leaf.IsSuccess.Should().BeTrue(leaf.ErrorMessage);
        await AssertRemoteDraft(group, peer, start.Session);
        (await group.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        PageContentSnapshot restored =
            (await group.ReadAsync(new PageContentRead(_library.DocumentA, _library.PageA2))).Value;
        restored.Boxes.Select(box => (box.BoxId, box.ParentBoxId, box.Payload)).Should()
            .Equal(start.Baseline.Boxes.Select(box => (box.BoxId, box.ParentBoxId, box.Payload)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task
        Remote_manual_and_local_OCR_serialize_both_orders_on_the_SAME_core_draft_and_cached_active_never_bypasses_guard(
            bool ocrFirst)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        IPageContentUseCases group = remote.PageContent;
        PageEditStart start = (await group.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBox box = start.Baseline.Boxes.Single();
        group.IsSessionActive(start.Session.SessionId).Should().BeTrue();
        group.IsCurrent(start.Baseline).Should().BeTrue();
        DocumentBox[] native = start.Baseline.Boxes
            .Select(row => row with { Payload = new TextBoxPayload("OCR winner") }).ToArray();
        if (ocrFirst)
        {
            (await peer.Session.Services.DocumentTreeEditor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes,
                native)).IsSuccess.Should().BeTrue();
            group.IsSessionActive(start.Session.SessionId).Should()
                .BeTrue("the cache has not been refreshed and is ONLY a hint");
            Result result = await group.UpdateLeafAsync(start.Session.SessionId,
                new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text, new TextBoxPayload("stale manual")));
            result.ErrorCode.Should().Be(PageEditConcurrencyErrors.StaleDraft);
            group.IsCurrent(start.Baseline).Should().BeFalse();
            group.IsSessionActive(start.Session.SessionId).Should().BeFalse();
            (await peer.Session.Services.DocumentTrees.ListBoxesAsync(start.Session.DraftRevisionId)).Value.Should()
                .Equal(native);
        }
        else
        {
            (await group.UpdateLeafAsync(start.Session.SessionId,
                    new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text, new TextBoxPayload("manual winner"))))
                .IsSuccess
                .Should().BeTrue();
            Result result =
                await peer.Session.Services.DocumentTreeEditor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes,
                    native);
            result.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
            ((TextBoxPayload)(await peer.Session.Services.DocumentTrees.ListBoxesAsync(start.Session.DraftRevisionId))
                .Value.Single().Payload!).Markdown.Should().Be("manual winner");
        }

        (await group.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        (await group.UpdateLeafAsync(start.Session.SessionId,
                new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text, new TextBoxPayload("ended")))).ErrorCode.Should()
            .Be(PageEditConcurrencyErrors.EndedSession);
    }

    private static async Task AssertRemoteDraft(IPageContentUseCases group, DataPeer peer, PageEditSession session)
    {
        Result<PageContentSnapshot> value = await group.ReadAsync(new PageContentRead(session.DocumentInstanceId,
            session.PageId, session.DraftRevisionId, session.SessionId));
        value.IsSuccess.Should().BeTrue(value.ErrorMessage);
        JsonSerializer.Serialize(value.Value.Boxes, CatalogPeerProtocol.Json).Should().Be(
            JsonSerializer.Serialize(
                (await peer.Session.Services.DocumentTrees.ListBoxesAsync(session.DraftRevisionId)).Value,
                CatalogPeerProtocol.Json));
        value.Value.Markdown.Markdown.Should()
            .Be((await peer.Session.Services.DocumentMarkdown.CompilePageMarkdownAsync(session.DraftRevisionId)).Value
                .Markdown);
    }
}
