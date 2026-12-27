using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class DocumentTreeServiceTests
{
    private static LocalPageContentUseCases PageGroup(Context context, IDocumentTreeService? trees = null,
        IDocumentMarkdownCompiler? compiler = null)
    {
        return new LocalPageContentUseCases(trees ?? context.Trees, context.Editor,
            (IPageEditExpectationProvider)context.Editor,
            compiler ?? context.Compiler, new MarkdigMarkdownEngine(), new OverlapProjectionService());
    }

    private static UpdateLeafCommand TextUpdate(DocumentBox box, string text)
    {
        return new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text, new TextBoxPayload(text));
    }

    private static PageContentRead Draft(PageEditSession session)
    {
        return new PageContentRead(session.DocumentInstanceId, session.PageId, session.DraftRevisionId,
            session.SessionId);
    }

    [Fact]
    public async Task Pim_draft_can_be_read_committed_and_opened_again()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "漢");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        PimTextPayload payload = new([new PimParagraph([new PimRuby([new PimText("漢")], "かん")])]);
        UpdateLeafCommand update = new(start.Baseline.Boxes.Single().BoxId, DocumentBoxType.Text, payload);
        (await group.UpdateLeafAsync(start.Session.SessionId, update)).IsSuccess.Should().BeTrue();
        (await group.ReadAsync(Draft(start.Session))).Value.Boxes.Single().Payload.Should().Be(payload);
        (await group.CommitPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        PageEditStart reopened = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        reopened.Baseline.Boxes.Single().Payload.Should().Be(payload);
        await group.StopAsync();
    }

    [Fact]
    public async Task Page_group_construct_and_committed_read_never_begin_an_edit_or_open_a_native_snapshot()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "read only");
        (IDocumentTreeService trees, PageTreeProxy counter) = CountingTrees(context.Trees);
        LocalPageContentUseCases group = PageGroup(context, trees);
        counter.LastSession.Should().BeNull();
        Result<PageContentSnapshot> content =
            await group.ReadAsync(new PageContentRead(context.DocumentId, context.PageId));
        content.IsSuccess.Should().BeTrue(content.ErrorMessage);
        content.Value.Markdown.Markdown.Should().Contain("read only");
        counter.LastSession.Should().BeNull();
        counter.Discards.Should().Be(0);
        typeof(IPageContentUseCases).GetMethods().SelectMany(method => method.GetParameters())
            .Select(parameter => parameter.ParameterType.Assembly.GetName().Name)
            .Should().NotContain(name =>
                name == "Patchouli.Host" || name == "Patchouli.Infrastructure" || name == "Patchouli.Ocr");
        await group.StopAsync();
    }

    [Fact]
    public async Task Page_group_OCR_first_rejects_stale_manual_inside_transaction_without_writes()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        PageEditSession session = start.Session;
        DocumentBox[] native = start.Baseline.Boxes
            .Select(box => box with { Payload = new TextBoxPayload("native winner") }).ToArray();
        (await context.Editor.ApplyPageOcrAsync(session, start.Baseline.Boxes, native)).IsSuccess.Should().BeTrue();
        Result manual = await group.UpdateLeafAsync(session.SessionId,
            TextUpdate(start.Baseline.Boxes.Single(), "stale manual"));
        manual.ErrorCode.Should().Be(PageEditConcurrencyErrors.StaleDraft);
        group.IsCurrent(start.Baseline).Should()
            .BeFalse("the conflict proves that this response is stale even before refresh");
        manual.ErrorCode.Should().NotBe(AppErrorCodes.ValidationFailed).And.NotBe(AppErrorCodes.NotFound);
        (await context.Trees.ListBoxesAsync(session.DraftRevisionId)).Value.Should().Equal(native);
        (await group.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
        PageContentSnapshot refreshed = (await group.ReadAsync(Draft(session))).Value;
        (await group.UpdateLeafAsync(session.SessionId, TextUpdate(refreshed.Boxes.Single(), "fresh manual"))).IsSuccess
            .Should().BeTrue();
        (await group.UpdateBBoxAsync(session.SessionId, refreshed.Boxes.Single().BoxId,
            new NormalizedBBox(.1, .1, .5, .5))).IsSuccess.Should().BeTrue(
            "sequential manual writes use the exact rows captured INSIDE the preceding writer transaction");
        await group.StopAsync();
    }

    [Fact]
    public async Task Page_group_manual_first_preserves_existing_OCR_CAS_error_and_rejects_ended_session()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox box = start.Baseline.Boxes.Single();
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(box, "manual winner"))).IsSuccess.Should()
            .BeTrue();
        group.IsCurrent(start.Baseline).Should().BeFalse("an old response is rejected, never merged");
        Result native = await context.Editor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes,
            [box with { Payload = new TextBoxPayload("stale OCR") }]);
        native.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        native.ErrorMessage.Should().Be("The page draft changed during OCR; the result was not applied.");
        ((TextBoxPayload)(await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).Value.Single().Payload!)
            .Markdown.Should().Be("manual winner");
        (await group.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(box, "ended"))).ErrorCode.Should()
            .Be(PageEditConcurrencyErrors.EndedSession);
        (await group.ReadAsync(Draft(start.Session))).ErrorCode.Should().Be(PageEditConcurrencyErrors.EndedSession);
        (await group.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
        await group.StopAsync();
    }

    [Fact]
    public async Task Page_group_commit_failure_is_atomic_and_success_promotes_one_revision_with_stable_ids()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision head = await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory,
            context.Clock, context.DocumentId, context.PageId, "baseline");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(start.Baseline.Boxes.Single(), "edited")))
            .IsSuccess.Should().BeTrue();
        IReadOnlyList<DocumentBox> working = (await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).Value;
        await using SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
                                      create trigger reject_manual_commit before update of status on document_tree_revisions
                                      when new.status = 'committed' begin select raise(abort, 'injected commit failure'); end;
                                      """);
        (await group.CommitPageEditAsync(start.Session.SessionId)).IsFailure.Should().BeTrue();
        group.IsSessionActive(start.Session.SessionId).Should().BeTrue();
        (await context.Trees.GetCurrentRevisionAsync(context.DocumentId, context.PageId)).Value.TreeRevisionId.Should()
            .Be(head.TreeRevisionId);
        (await context.Trees.ListBoxesAsync(start.Session.DraftRevisionId)).Value.Should().Equal(working);
        (await group.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
        await connection.ExecuteAsync("drop trigger reject_manual_commit;");
        Result<DocumentTreeRevision> committed = await group.CommitPageEditAsync(start.Session.SessionId);
        committed.IsSuccess.Should().BeTrue(committed.ErrorMessage);
        committed.Value.TreeRevisionId.Should().Be(start.Session.DraftRevisionId);
        (await context.Trees.ListBoxesAsync(committed.Value.TreeRevisionId)).Value.Select(box => box.BoxId).Should()
            .Equal(working.Select(box => box.BoxId));
        (await group.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().HaveCount(2);
        group.IsCurrent(start.Baseline).Should().BeFalse();
        (await group.ReadAsync(new PageContentRead(context.DocumentId, context.PageId, head.TreeRevisionId))).ErrorCode
            .Should().Be(PageEditConcurrencyErrors.StaleDraft);
        await group.StopAsync();
    }

    [Fact]
    public async Task Page_group_discard_and_revert_restore_baseline_markdown_boxes_and_overlap_state()
    {
        await using Context context = await Context.CreateAsync();
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart initial = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox first = (await group.DrawAndInsertLeafAsync(initial.Session.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .5, .5),
                new TextBoxPayload("first")))).Value;
        DocumentBox second = (await group.DrawAndInsertLeafAsync(initial.Session.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null, new NormalizedBBox(.2, .2, .5, .5),
                new TextBoxPayload("second")))).Value;
        DocumentTreeRevision baselineRevision = (await group.CommitPageEditAsync(initial.Session.SessionId)).Value;
        PageContentSnapshot baseline =
            (await group.ReadAsync(new PageContentRead(context.DocumentId, context.PageId))).Value;
        baseline.Overlaps.Should().NotBeEmpty();
        PageEditStart edit = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await group.UpdateBBoxAsync(edit.Session.SessionId, second.BoxId, new NormalizedBBox(.8, .8, .1, .1)))
            .IsSuccess.Should().BeTrue();
        (await group.UpdateLeafAsync(edit.Session.SessionId, TextUpdate(edit.Baseline.Boxes.First(), "different")))
            .IsSuccess.Should().BeTrue();
        PageContentSnapshot changed = (await group.ReadAsync(Draft(edit.Session))).Value;
        changed.Markdown.Markdown.Should().NotBe(baseline.Markdown.Markdown);
        changed.Overlaps.Should().BeEmpty();
        (await group.DiscardPageEditAsync(edit.Session.SessionId)).IsSuccess.Should().BeTrue();
        PageContentSnapshot restored =
            (await group.ReadAsync(new PageContentRead(context.DocumentId, context.PageId))).Value;
        restored.Markdown.Should().BeEquivalentTo(baseline.Markdown);
        restored.Boxes.Should().Equal(baseline.Boxes);
        restored.Overlaps.Should().BeEquivalentTo(baseline.Overlaps);
        PageEditStart next = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await group.UpdateLeafAsync(next.Session.SessionId, TextUpdate(next.Baseline.Boxes.First(), "new commit")))
            .IsSuccess.Should().BeTrue();
        (await group.CommitPageEditAsync(next.Session.SessionId)).IsSuccess.Should().BeTrue();
        Result<DocumentTreeRevision> reverted =
            await group.RevertToRevisionAsync(context.DocumentId, context.PageId, baselineRevision.TreeRevisionId);
        reverted.IsSuccess.Should().BeTrue(reverted.ErrorMessage);
        reverted.Value.TreeRevisionId.Should().NotBe(baselineRevision.TreeRevisionId);
        PageContentSnapshot revertedContent =
            (await group.ReadAsync(new PageContentRead(context.DocumentId, context.PageId))).Value;
        revertedContent.Markdown.Markdown.Should().Be(baseline.Markdown.Markdown);
        revertedContent.Boxes.Select(box => (box.BoxId, box.BBox, box.Payload)).Should()
            .Equal(baseline.Boxes.Select(box => (box.BoxId, box.BBox, box.Payload)));
        revertedContent.Overlaps.Select(overlap => (overlap.First.BoxId, overlap.Second.BoxId)).Should()
            .BeEquivalentTo(baseline.Overlaps.Select(overlap => (overlap.First.BoxId, overlap.Second.BoxId)));
        (await group.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().HaveCount(3);
        await group.StopAsync();
    }

    [Fact]
    public async Task Failed_baseline_cleans_orphan_exactly_once_and_creates_no_history()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        (IDocumentTreeService trees, PageTreeProxy counter) = CountingTrees(context.Trees);
        LocalPageContentUseCases group = PageGroup(context, trees,
            new DelegateCompiler((_, _) =>
                Task.FromResult(Result<CompiledMarkdown>.Failure("read_failure", "injected baseline failure"))));
        Result<PageEditStart> result = await group.BeginPageEditAsync(context.DocumentId, context.PageId);
        result.ErrorCode.Should().Be("read_failure");
        counter.Discards.Should().Be(1);
        (await context.Trees.GetPageEditAsync(counter.LastSession!.SessionId)).IsFailure.Should().BeTrue();
        (await group.DiscardPageEditAsync(counter.LastSession.SessionId)).IsSuccess.Should().BeTrue();
        await group.StopAsync();
        counter.Discards.Should().Be(1);
        (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Library_close_or_cancellation_during_baseline_drains_and_discards_exactly_once(bool cancel)
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        (IDocumentTreeService trees, PageTreeProxy counter) = CountingTrees(context.Trees);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IDocumentMarkdownCompiler baselineCompiler = context.Compiler;
        LocalPageContentUseCases group = PageGroup(context, trees, new DelegateCompiler(async (revision, token) =>
        {
            entered.TrySetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
            return await baselineCompiler.CompilePageMarkdownAsync(revision, false, token);
        }));
        using CancellationTokenSource cts = new();
        Task<Result<PageEditStart>> begin = group.BeginPageEditAsync(context.DocumentId, context.PageId, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task close = group.StopAsync();
        close.IsCompleted.Should().BeFalse("the accepted Begin plus baseline and its draft are still owned");
        if (cancel)
        {
            cts.Cancel();
        }

        release.TrySetResult();
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => begin);
        }
        else
        {
            (await begin).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        }

        await close;
        counter.Discards.Should().Be(1);
        (await context.Trees.GetPageEditAsync(counter.LastSession!.SessionId)).IsFailure.Should().BeTrue();
        (await group.ListRevisionsAsync(context.DocumentId, context.PageId)).ErrorCode.Should()
            .Be(SessionErrorCodes.Unavailable);
        (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should().ContainSingle();
    }

    [Fact]
    public async Task Closing_an_adopted_session_rejects_all_late_responses_and_cleans_the_same_core_identity()
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "baseline");
        (IDocumentTreeService trees, PageTreeProxy counter) = CountingTrees(context.Trees);
        LocalPageContentUseCases group = PageGroup(context, trees);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await context.Trees.GetPageEditAsync(start.Session.SessionId)).Value.Should().Be(start.Session);
        group.IsCurrent(start.Baseline).Should().BeTrue();
        await group.StopAsync();
        group.IsCurrent(start.Baseline).Should().BeFalse();
        group.IsSessionActive(start.Session.SessionId).Should().BeFalse();
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(start.Baseline.Boxes.Single(), "late")))
            .ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        await group.DiscardPageEditAsync(start.Session.SessionId);
        counter.Discards.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Switch_discards_but_shutdown_seals_and_preserves_adopted_durable_working_payload(bool shutdown)
    {
        await using Context context = await Context.CreateAsync();
        await BoxTreeTestData.CommitTextAsync(context.DatabaseConnectionFactory, context.Clock, context.DocumentId,
            context.PageId, "committed baseline");
        LocalPageContentUseCases group = PageGroup(context);
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        group.AdoptPageEdit(start.Session.SessionId).IsSuccess.Should().BeTrue();
        (await group.UpdateLeafAsync(start.Session.SessionId,
            TextUpdate(start.Baseline.Boxes.Single(), "durable uncommitted edit"))).IsSuccess.Should().BeTrue();
        PageContentSnapshot snapshot = (await group.ReadAsync(Draft(start.Session))).Value;
        await group.StopAsync(shutdown);
        await using SqliteConnection fresh = context.DatabaseConnectionFactory.CreateConnection();
        await fresh.OpenAsync();
        string? payload = await fresh.QuerySingleOrDefaultAsync<string>(
            "select payload_json from document_boxes where tree_revision_id = @Revision and box_id = @Box;",
            new
            {
                Revision = start.Session.DraftRevisionId.ToString(),
                Box = start.Baseline.Boxes.Single().BoxId.ToString()
            });
        if (shutdown)
        {
            payload.Should().Contain("durable uncommitted edit");
        }
        else
        {
            payload.Should().BeNull("a Library switch/orphan close is intentionally not application shutdown");
        }

        (await context.Trees.GetPageEditAsync(start.Session.SessionId)).IsSuccess.Should().Be(shutdown);
        group.IsCurrent(snapshot).Should().BeFalse();
        group.IsSessionActive(start.Session.SessionId).Should().BeFalse();
        (await group.UpdateLeafAsync(start.Session.SessionId, TextUpdate(start.Baseline.Boxes.Single(), "late")))
            .ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await group.ReadAsync(Draft(start.Session))).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value.Should()
            .ContainSingle("shutdown does not commit working edits into history");
    }

    private sealed class DelegateCompiler(
        Func<DocumentTreeRevisionId, CancellationToken, Task<Result<CompiledMarkdown>>> run) : IDocumentMarkdownCompiler
    {
        public Task<Result<CompiledMarkdown>> CompilePageMarkdownAsync(DocumentTreeRevisionId revision,
            bool includeSuppressed = false, CancellationToken token = default, bool includeComplexTableHtml = false)
        {
            return run(revision, token);
        }
    }

    private static (IDocumentTreeService Service, PageTreeProxy Counter) CountingTrees(IDocumentTreeService actual)
    {
        IDocumentTreeService proxy = System.Reflection.DispatchProxy.Create<IDocumentTreeService, PageTreeProxy>();
        PageTreeProxy state = (PageTreeProxy)(object)proxy;
        state.Actual = actual;
        return (proxy, state);
    }

    public class PageTreeProxy : System.Reflection.DispatchProxy
    {
        public IDocumentTreeService Actual = null!;
        public int Discards;
        public PageEditSession? LastSession;
        public Func<PageEditSessionId, CancellationToken, Task<Result>>? DiscardOverride;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == nameof(IDocumentTreeService.DiscardPageEditAsync))
            {
                Interlocked.Increment(ref Discards);
                if (DiscardOverride is { } discard)
                {
                    return discard((PageEditSessionId)arguments![0]!, (CancellationToken)arguments[1]!);
                }
            }

            object? result = method.Invoke(Actual, arguments);
            return method.Name == nameof(IDocumentTreeService.BeginPageEditAsync)
                ? Observe((Task<Result<PageEditSession>>)result!)
                : result;
        }

        private async Task<Result<PageEditSession>> Observe(Task<Result<PageEditSession>> begin)
        {
            Result<PageEditSession> result = await begin;
            if (result.IsSuccess)
            {
                LastSession = result.Value;
            }

            return result;
        }
    }
}
