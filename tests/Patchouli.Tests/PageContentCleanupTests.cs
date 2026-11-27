using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class DocumentTreeServiceTests
{
    [Theory]
    [InlineData("revision")]
    [InlineData("document")]
    [InlineData("page")]
    public async Task Empty_draft_CAS_pins_the_same_revision_document_and_page_columns_as_native_OCR(string mismatch)
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession session = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        PageEditSession wrong = mismatch switch
        {
            "revision" => session with { DraftRevisionId = Core.Ids.DocumentTreeRevisionId.New() },
            "document" => session with { DocumentInstanceId = Core.Ids.DocumentInstanceId.New() },
            _ => session with { PageId = Core.Ids.PageId.New() }
        };
        using (((Infrastructure.Documents.IPageEditExpectationProvider)context.Editor).ExpectDraft(wrong, []))
        {
            (await context.Editor.DrawAndInsertLeafAsync(session.SessionId,
                    new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .4, .1),
                        new TextBoxPayload("must not write"))))
                .ErrorCode.Should().Be(PageEditConcurrencyErrors.StaleDraft);
            (await context.Trees.CommitPageEditAsync(session.SessionId)).ErrorCode.Should()
                .Be(PageEditConcurrencyErrors.StaleDraft);
        }

        (await context.Trees.ListBoxesAsync(session.DraftRevisionId)).Value.Should().BeEmpty();
        (await context.Trees.GetPageEditAsync(session.SessionId)).Value.Should().Be(session);
        (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().BeEmpty();
        (await context.Trees.DiscardPageEditAsync(session.SessionId)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Sequential_manual_reorder_and_middle_insert_use_canonical_written_rows_without_readback()
    {
        await using Context context = await Context.CreateAsync();
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox first = (await group.DrawAndInsertLeafAsync(start.Session.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .3, .1),
                new TextBoxPayload("first")))).Value;
        DocumentBox last = (await group.DrawAndInsertLeafAsync(start.Session.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null, new NormalizedBBox(.1, .7, .3, .1),
                new TextBoxPayload("last")))).Value;
        DocumentBox middle = (await group.DrawAndInsertLeafAsync(start.Session.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null, new NormalizedBBox(.1, .4, .3, .1),
                new TextBoxPayload("middle")))).Value;
        // Mutation list append order differs from the canonical sibling-chain order returned by the existing reader.
        (await group.UpdateBBoxAsync(start.Session.SessionId, middle.BoxId, new NormalizedBBox(.1, .4, .4, .1)))
            .IsSuccess.Should().BeTrue();
        (await group.MoveBoxAsync(start.Session.SessionId, new MoveBoxCommand(last.BoxId, null, null))).IsSuccess
            .Should().BeTrue();
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(last, "moved first"))).IsSuccess.Should()
            .BeTrue();
        (await group.CommitPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        IReadOnlyList<DocumentBox> rows =
            (await group.ReadAsync(new PageContentRead(context.DocumentId, context.PageId))).Value.Boxes;
        rows.Select(box => box.BoxId).Should().Equal(last.BoxId, first.BoxId, middle.BoxId);
        await group.StopAsync();
    }

    [Fact]
    public async Task Continuation_custom_transaction_checks_the_same_CAS_and_captures_rows_for_the_next_manual_write()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "head");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox head = start.Baseline.Boxes.Single();
        DocumentBox[] native = new[] { head with { Payload = new TextBoxPayload("native head") } };
        (await context.Editor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes, native)).IsSuccess.Should()
            .BeTrue();
        await using SqliteConnection audit = context.DatabaseConnectionFactory.CreateConnection();
        await audit.OpenAsync();
        await audit.ExecuteAsync($"""
                                  create table manual_cas_write_audit(kind text not null);
                                  create trigger manual_cas_audit_update after update on document_boxes when new.tree_revision_id = '{start.Session.DraftRevisionId}'
                                  begin insert into manual_cas_write_audit values ('update'); end;
                                  create trigger manual_cas_audit_insert after insert on document_boxes when new.tree_revision_id = '{start.Session.DraftRevisionId}'
                                  begin insert into manual_cas_write_audit values ('insert'); end;
                                  create trigger manual_cas_audit_delete after delete on document_boxes when old.tree_revision_id = '{start.Session.DraftRevisionId}'
                                  begin insert into manual_cas_write_audit values ('delete'); end;
                                  """);
        (await group.SetContinuationAsync(start.Session.SessionId, head.BoxId, null)).ErrorCode.Should()
            .Be(PageEditConcurrencyErrors.StaleDraft);
        (await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).Value.Should().Equal(native);
        (await audit.ExecuteScalarAsync<int>("select count(*) from manual_cas_write_audit;")).Should().Be(0,
            "a stale continuation performs ZERO insert/update/delete row writes, not merely a stale error");
        (await group.ReadAsync(Draft(start.Session))).IsSuccess.Should().BeTrue();
        DocumentBox follower = (await group.DrawAndInsertLeafAsync(start.Session.SessionId,
            new InsertLeafCommand(null, head.BoxId, DocumentBoxType.Text, null, new NormalizedBBox(.1, .7, .5, .1),
                new TextBoxPayload("follower")))).Value;
        (await group.SetContinuationAsync(start.Session.SessionId, follower.BoxId, head.BoxId)).IsSuccess.Should()
            .BeTrue();
        // No readback in between: the expectation must be the rows actually changed by the custom transaction.
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(follower, "edited follower"))).IsSuccess
            .Should().BeTrue();
        (await group.CommitPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        await group.StopAsync();
    }

    [Fact]
    public async Task Admitted_cleanup_ignores_caller_cancellation_completes_transaction_and_discards_exactly_once()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        (IDocumentTreeService trees, PageTreeProxy count) = CountingTrees(context.Trees);
        LocalPageContentUseCases group = PageGroup(context, trees);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IDocumentTreeService originalTrees = context.Trees;
        count.DiscardOverride = async (id, token) =>
        {
            token.CanBeCanceled.Should()
                .BeFalse("once cleanup is admitted it must finish the atomic discard, even if the UI has ended");
            entered.TrySetResult();
            await release.Task;
            return await originalTrees.DiscardPageEditAsync(id, token);
        };
        using CancellationTokenSource caller = new();
        Task<Result> pending = group.DiscardPageEditAsync(start.Session.SessionId, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        caller.Cancel();
        release.TrySetResult();
        (await pending).IsSuccess.Should().BeTrue();
        (await context.Trees.GetPageEditAsync(start.Session.SessionId)).IsFailure.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).IsFailure.Should().BeTrue();
        (await group.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        await group.StopAsync();
        count.Discards.Should().Be(1);
        (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
    }

    [Fact]
    public async Task Failed_cleanup_reports_failure_and_rolls_back_already_deleted_boxes_before_retry()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await group.UpdateLeafAsync(start.Session.SessionId,
            TextUpdate(start.Baseline.Boxes.Single(), "working edit"))).IsSuccess.Should().BeTrue();
        IReadOnlyList<DocumentBox> before = (await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).Value;
        await using SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        // Discard deletes boxes before the revision row: failing the SECOND statement must restore the first.
        await connection.ExecuteAsync($"""
                                       create trigger reject_cleanup after delete on document_tree_revisions
                                       when old.tree_revision_id = '{start.Session.DraftRevisionId}'
                                       begin select raise(abort, 'injected cleanup failure'); end;
                                       """);
        Result failed = await group.DiscardPageEditAsync(start.Session.SessionId);
        failed.IsFailure.Should()
            .BeTrue("cleanup reports failure rather than marking a partially discarded session ended");
        group.IsSessionActive(start.Session.SessionId).Should().BeTrue();
        (await context.Trees.GetPageEditAsync(start.Session.SessionId)).Value.Should().Be(start.Session);
        (await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).Value.Should().Equal(before);
        (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
        await connection.ExecuteAsync("drop trigger reject_cleanup;");
        (await group.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        (await context.Trees.GetPageEditAsync(start.Session.SessionId)).IsFailure.Should().BeTrue();
        await group.StopAsync();
    }
}
