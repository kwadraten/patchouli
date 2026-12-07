using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Composition;
using Patchouli.UI;
using Patchouli.Reading;

namespace Patchouli.Tests;

public sealed partial class DocumentTreeServiceTests
{
    [Theory]
    [InlineData(RuntimeHostKind.Desktop)]
    [InlineData(RuntimeHostKind.Headless)]
    public async Task New_owned_host_recovers_manual_drafts_and_preserves_other_revisions(RuntimeHostKind kind)
    {
        await using Context context = await Context.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        string path = context.DatabaseConnectionFactory.DatabasePath;
        DocumentTreeRevision committed = await BoxTreeTestData.CommitTextAsync(
            context.DatabaseConnectionFactory, context.Clock, context.DocumentId, context.PageId, "committed");
        PageEditSession saved = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await context.Trees.CommitPageEditAsync(saved.SessionId)).IsSuccess.Should().BeTrue();
        PageEditSession draft = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentTreeRevision ocr = (await context.Trees.BeginWorkingRevisionAsync(context.DocumentId, context.PageId,
            [], DocumentTreeRevisionSource.Import)).Value;

        // Shutdown and unowned service construction do not discard manual drafts.
        HostServices unowned = await HostServices.CreateAsync(path, settingsPath: settings.Path);
        await unowned.ShutdownAsync();
        (await context.Trees.GetPageEditAsync(draft.SessionId)).IsSuccess.Should().BeTrue();
        await using RuntimeHostLease lease = RuntimeHostCoordinator.TryAcquire(path, kind)!;
        HostServices owned = await HostServices.CreateAsync(path, settingsPath: settings.Path, runtimeHostLease: lease);
        try
        {
            (await owned.DocumentTrees.GetPageEditAsync(draft.SessionId)).IsFailure.Should().BeTrue();
            (await owned.DocumentTrees.ListBoxesAsync(draft.DraftRevisionId)).IsFailure.Should().BeTrue();
            (await owned.DocumentTrees.ListBoxesAsync(committed.TreeRevisionId)).Value.Should().ContainSingle();
            (await owned.DocumentTrees.ListBoxesAsync(ocr.TreeRevisionId)).IsSuccess.Should().BeTrue();
            (await owned.DocumentTrees.GetCurrentRevisionAsync(context.DocumentId, context.PageId)).Value
                .TreeRevisionId.Should().Be(saved.DraftRevisionId);
            (await owned.DocumentTrees.BeginPageEditAsync(context.DocumentId, context.PageId)).IsSuccess.Should()
                .BeTrue();
        }
        finally
        {
            await owned.ShutdownAsync();
        }
    }

    [Fact]
    public async Task Startup_recovery_requires_a_live_lease_for_the_same_database_and_rolls_back_on_failure()
    {
        await using Context context = await Context.CreateAsync();
        string path = context.DatabaseConnectionFactory.DatabasePath;
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        await context.Editor.DrawAndInsertLeafAsync(edit.SessionId, new InsertLeafCommand(null, null,
            DocumentBoxType.Text, null, new NormalizedBBox(0, 0, 1, 1), new TextBoxPayload("draft")));
        await using RuntimeHostLease lease = RuntimeHostCoordinator.TryAcquire(path, RuntimeHostKind.Desktop)!;
        Task wrongDatabase = PageEditSessionRecovery.RecoverAsync(context.DatabaseConnectionFactory,
            lease, path + ".other");
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrongDatabase);

        await using SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync("""
                                      create trigger fail_draft_delete before delete on document_tree_revisions
                                      when old.status = 'working'
                                      begin select raise(abort, 'injected failure'); end;
                                      """);
        Task failing = PageEditSessionRecovery.RecoverAsync(context.DatabaseConnectionFactory, lease, path);
        await Assert.ThrowsAsync<SqliteException>(() => failing);
        (await context.Trees.GetPageEditAsync(edit.SessionId)).IsSuccess.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value.Should().ContainSingle();
        await lease.DisposeAsync();
        Task disposed = PageEditSessionRecovery.RecoverAsync(context.DatabaseConnectionFactory, lease, path);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposed);
    }

    [Fact]
    public async Task Invalid_page_ocr_replacement_rolls_back_the_draft()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        await context.Editor.DrawAndInsertLeafAsync(edit.SessionId, new InsertLeafCommand(null, null,
            DocumentBoxType.Text, null, new NormalizedBBox(0, 0, 1, 1), new TextBoxPayload("draft")));
        IReadOnlyList<DocumentBox> original = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value;

        Result result = await context.Editor.ApplyPageOcrAsync(edit, original,
            [original.Single() with { ParentBoxId = DocumentBoxId.New() }]);

        result.IsFailure.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value.Should().Equal(original);
        (await context.Trees.GetPageEditAsync(edit.SessionId)).Value.Should().Be(edit);
    }

    [Fact]
    public async Task Saving_a_page_draft_rejects_a_changed_current_revision()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentTreeRevision replacement = (await context.Trees.BeginWorkingRevisionAsync(context.DocumentId,
            context.PageId, [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0, 0, 1, 1),
                    new TextBoxPayload("new current"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(replacement.TreeRevisionId);

        Result<DocumentTreeRevision> result = await context.Trees.CommitPageEditAsync(edit.SessionId);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(AppErrorCodes.Conflict);
        (await context.Trees.GetPageEditAsync(edit.SessionId)).Value.Should().Be(edit);
        (await context.Trees.GetCurrentRevisionAsync(context.DocumentId, context.PageId)).Value.TreeRevisionId
            .Should().Be(replacement.TreeRevisionId);
    }

    [Fact]
    public async Task Deleting_logical_page_removes_children_and_preserves_sibling_order_and_committed_revision()
    {
        await using Context context = await Context.CreateAsync();
        DocumentBoxId before = DocumentBoxId.New();
        DocumentBoxId parent = DocumentBoxId.New();
        DocumentBoxId child = DocumentBoxId.New();
        DocumentBoxId after = DocumentBoxId.New();
        DocumentBoxId continuation = DocumentBoxId.New();
        DocumentTreeRevision working = (await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId, context.PageId,
            [
                new DocumentBoxSeed(before, null, 0, DocumentBoxType.LogicalPage, null, new NormalizedBBox(0, 0, 1, .1),
                    null),
                new DocumentBoxSeed(parent, null, 1, DocumentBoxType.LogicalPage, null,
                    new NormalizedBBox(0, .1, 1, .5), null),
                new DocumentBoxSeed(child, parent, 0, DocumentBoxType.Text, null, new NormalizedBBox(.05, .2, .9, .1),
                    new TextBoxPayload("Child")),
                new DocumentBoxSeed(after, null, 2, DocumentBoxType.LogicalPage, null, new NormalizedBBox(0, .6, 1, .4),
                    null),
                new DocumentBoxSeed(continuation, after, 0, DocumentBoxType.Text, null,
                    new NormalizedBBox(.05, .8, .9, .1), new TextBoxPayload(""), ContinuesFromBoxId: child)
            ], DocumentTreeRevisionSource.Import)).Value;
        (await context.Trees.CommitWorkingRevisionAsync(working.TreeRevisionId)).IsSuccess.Should().BeTrue();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;

        (await context.Editor.DeleteBoxAsync(edit.SessionId, parent)).IsSuccess.Should().BeTrue();

        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value;
        boxes.Select(box => box.BoxId).Should().BeEquivalentTo([before, after, continuation]);
        boxes.Single(box => box.BoxId == before).NextSiblingBoxId.Should().Be(after);
        boxes.Single(box => box.BoxId == continuation).ContinuesFromBoxId.Should().BeNull();
        (await context.Trees.ListBoxesAsync(working.TreeRevisionId)).Value.Should().HaveCount(5);
        (await context.Trees.CommitPageEditAsync(edit.SessionId)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Page_edit_creates_a_working_revision_and_commit_keeps_its_id()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;

        DocumentBox title = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                null,
                DocumentBoxType.Title,
                null,
                new NormalizedBBox(0.05, 0.05, 0.9, 0.1),
                new TextBoxPayload("A **title**"),
                2))).Value;
        DocumentBox paragraph = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                title.BoxId,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.05, 0.25, 0.9, 0.2),
                new TextBoxPayload("First paragraph.")))).Value;

        DocumentTreeRevision committed = (await context.Trees.CommitPageEditAsync(edit.SessionId)).Value;
        CompiledMarkdown markdown = (await context.Compiler.CompilePageMarkdownAsync(committed.TreeRevisionId)).Value;

        committed.IsCurrent.Should().BeTrue();
        committed.Status.Should().Be(DocumentTreeRevisionStatus.Committed);
        committed.TreeRevisionId.Should().Be(edit.DraftRevisionId);
        markdown.Markdown.Should().Be("## A **title**\n\nFirst paragraph.");
        markdown.SourceMap.Select(entry => entry.BoxId).Should().Equal(title.BoxId, paragraph.BoxId);

        PageEditSession correction = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        (await context.Editor.UpdateLeafAsync(
                correction.SessionId,
                new UpdateLeafCommand(
                    paragraph.BoxId,
                    DocumentBoxType.Text,
                    new TextBoxPayload("Corrected paragraph."))))
            .IsSuccess.Should().BeTrue();
        DocumentTreeRevision corrected = (await context.Trees.CommitPageEditAsync(correction.SessionId)).Value;

        (await context.Compiler.CompilePageMarkdownAsync(committed.TreeRevisionId)).Value.Markdown
            .Should().EndWith("First paragraph.");
        (await context.Compiler.CompilePageMarkdownAsync(corrected.TreeRevisionId)).Value.Markdown
            .Should().EndWith("Corrected paragraph.");
        corrected.ParentTreeRevisionId.Should().Be(committed.TreeRevisionId);
    }

    [Fact]
    public async Task Draft_mutation_invalidates_compiled_markdown_cache_across_commit()
    {
        await using Context context = await Context.CreateAsync();
        CompiledMarkdownCache cache = new();
        MarkdigMarkdownEngine markdown = new();
        DocumentTreeService trees = new(context.DatabaseConnectionFactory, context.Clock, markdown,
            null, cache);
        CachedDocumentMarkdownCompiler compiler = new(new DocumentMarkdownCompiler(trees, markdown), cache);

        PageEditSession edit = (await trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox leaf = (await trees.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                null,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.05, 0.05, 0.9, 0.1),
                new TextBoxPayload("Original text.")))).Value;

        (await compiler.CompilePageMarkdownAsync(edit.DraftRevisionId)).Value.Markdown
            .Should().Contain("Original text.");

        (await trees.UpdateLeafAsync(
                edit.SessionId,
                new UpdateLeafCommand(leaf.BoxId, DocumentBoxType.Text, new TextBoxPayload("Edited text."))))
            .IsSuccess.Should().BeTrue();

        (await compiler.CompilePageMarkdownAsync(edit.DraftRevisionId)).Value.Markdown
            .Should().Contain("Edited text.");

        DocumentTreeRevision committed = (await trees.CommitPageEditAsync(edit.SessionId)).Value;
        committed.TreeRevisionId.Should().Be(edit.DraftRevisionId);
        (await compiler.CompilePageMarkdownAsync(committed.TreeRevisionId)).Value.Markdown
            .Should().Contain("Edited text.");
    }

    [Fact]
    public async Task Update_leaf_normalizes_heading_level_and_code_language_for_the_new_type()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;

        DocumentBox text = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                null,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.05, 0.05, 0.9, 0.1),
                new TextBoxPayload("Paragraph.")))).Value;
        DocumentBox title = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                text.BoxId,
                DocumentBoxType.Title,
                null,
                new NormalizedBBox(0.05, 0.2, 0.9, 0.1),
                new TextBoxPayload("Heading."),
                2))).Value;
        DocumentBox code = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                title.BoxId,
                DocumentBoxType.Code,
                null,
                new NormalizedBBox(0.05, 0.35, 0.9, 0.1),
                new CodeBoxPayload("x = 1"),
                null,
                "python"))).Value;

        (await context.Editor.UpdateLeafAsync(
                edit.SessionId,
                new UpdateLeafCommand(text.BoxId, DocumentBoxType.Title, new TextBoxPayload("Paragraph."))))
            .IsSuccess.Should().BeTrue();
        (await context.Editor.UpdateLeafAsync(
                edit.SessionId,
                new UpdateLeafCommand(title.BoxId, DocumentBoxType.Text, new TextBoxPayload("Heading."), 2)))
            .IsSuccess.Should().BeTrue();
        (await context.Editor.UpdateLeafAsync(
                edit.SessionId,
                new UpdateLeafCommand(code.BoxId, DocumentBoxType.Text, new TextBoxPayload("x = 1"), null, "python")))
            .IsSuccess.Should().BeTrue();

        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value;
        DocumentBox promoted = boxes.Single(box => box.BoxId == text.BoxId);
        promoted.BoxType.Should().Be(DocumentBoxType.Title);
        promoted.HeadingLevel.Should().Be(1);
        DocumentBox demoted = boxes.Single(box => box.BoxId == title.BoxId);
        demoted.BoxType.Should().Be(DocumentBoxType.Text);
        demoted.HeadingLevel.Should().BeNull();
        DocumentBox plainCode = boxes.Single(box => box.BoxId == code.BoxId);
        plainCode.BoxType.Should().Be(DocumentBoxType.Text);
        plainCode.CodeLanguage.Should().BeNull();
    }

    [Fact]
    public async Task Ordinary_overlap_is_allowed_and_no_longer_a_conflict()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                null,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.1, 0.1, 0.5, 0.3),
                new TextBoxPayload("Existing")));

        Result<DocumentBox> overlapping = await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                null,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.2, 0.2, 0.5, 0.3),
                new TextBoxPayload("Overlap")));

        overlapping.IsSuccess.Should().BeTrue(overlapping.ErrorMessage);
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value.Should().HaveCount(2);
    }

    [Fact]
    public async Task Working_revision_preserves_overlaps_and_commit_accepts_them()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.6, 0.4),
                    new TextBoxPayload("First")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(0.2, 0.2, 0.6, 0.4),
                    new TextBoxPayload("Second"))
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        Result<DocumentTreeRevision> committed =
            await context.Trees.CommitWorkingRevisionAsync(working.Value.TreeRevisionId);
        committed.IsSuccess.Should().BeTrue(committed.ErrorMessage);
        (await context.Trees.ListBoxesAsync(committed.Value.TreeRevisionId)).Value.Should().HaveCount(2);
    }

    [Fact]
    public async Task Working_revision_nests_contained_boxes_under_the_containing_box()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Image, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.8),
                    new MediaBoxPayload(null, "Figure")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(0.2, 0.2, 0.2, 0.1),
                    new TextBoxPayload("Embedded label")),
                new DocumentBoxSeed(null, null, 2, DocumentBoxType.Text, null, new NormalizedBBox(0.5, 0.6, 0.2, 0.1),
                    new TextBoxPayload("Embedded note"))
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(working.Value.TreeRevisionId)).Value;
        DocumentBox parent = boxes.Single(box => box.BoxType == DocumentBoxType.Image);
        boxes.Where(box => box.BoxType == DocumentBoxType.Text)
            .Should().OnlyContain(box => box.ParentBoxId == parent.BoxId);
        boxes.Where(box => box.BoxType == DocumentBoxType.Text)
            .Select(box => ((TextBoxPayload)box.Payload!).Markdown)
            .Should().BeEquivalentTo("Embedded label", "Embedded note");
        (await context.Trees.CommitWorkingRevisionAsync(working.Value.TreeRevisionId))
            .IsSuccess.Should().BeTrue();

        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox editableChild = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value
            .Single(box => box.Payload is TextBoxPayload { Markdown: "Embedded label" });
        (await context.Editor.UpdateLeafAsync(
                edit.SessionId,
                new UpdateLeafCommand(editableChild.BoxId, DocumentBoxType.Text,
                    new TextBoxPayload("Edited label"))))
            .IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Working_revision_nests_multi_level_containment_under_immediate_parents()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.8),
                    new TextBoxPayload("Outer")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(0.2, 0.2, 0.5, 0.5),
                    new TextBoxPayload("Middle")),
                new DocumentBoxSeed(null, null, 2, DocumentBoxType.Text, null, new NormalizedBBox(0.3, 0.3, 0.2, 0.2),
                    new TextBoxPayload("Inner"))
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(working.Value.TreeRevisionId)).Value;
        DocumentBox outer = boxes.Single(box => box.Payload is TextBoxPayload { Markdown: "Outer" });
        DocumentBox middle = boxes.Single(box => box.Payload is TextBoxPayload { Markdown: "Middle" });
        DocumentBox inner = boxes.Single(box => box.Payload is TextBoxPayload { Markdown: "Inner" });
        middle.ParentBoxId.Should().Be(outer.BoxId);
        inner.ParentBoxId.Should().Be(middle.BoxId);
        (await context.Trees.CommitWorkingRevisionAsync(working.Value.TreeRevisionId))
            .IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Working_revision_nests_nearly_contained_boxes_with_ratio_tolerance()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.5, 0.5),
                    new TextBoxPayload("Container")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null,
                    new NormalizedBBox(0.15, 0.15, 0.45, 0.455), new TextBoxPayload("Protruding"))
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(working.Value.TreeRevisionId)).Value;
        DocumentBox container = boxes.Single(box => box.Payload is TextBoxPayload { Markdown: "Container" });
        DocumentBox protruding = boxes.Single(box => box.Payload is TextBoxPayload { Markdown: "Protruding" });
        protruding.ParentBoxId.Should().Be(container.BoxId);
    }

    [Fact]
    public async Task Working_revision_does_not_nest_equal_area_duplicate_boxes()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.4, 0.4),
                    new TextBoxPayload("First")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.4, 0.4),
                    new TextBoxPayload("Duplicate"))
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(working.Value.TreeRevisionId)).Value;
        boxes.Should().OnlyContain(box => box.ParentBoxId == null);
    }

    [Fact]
    public async Task Suppressed_auxiliary_boxes_do_not_conflict_with_document_flow_boxes()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.6, 0.4),
                    new TextBoxPayload("Body")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Header, null, new NormalizedBBox(0.1, 0.1, 0.6, 0.4),
                    new TextBoxPayload("Header"), Suppressed: true)
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        (await context.Trees.CommitWorkingRevisionAsync(working.Value.TreeRevisionId))
            .IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Logical_pages_compile_children_with_a_fixed_separator_and_suppression_is_opt_in()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox firstPage = (await context.Editor.InsertLogicalPageAsync(
            edit.SessionId, null, new NormalizedBBox(0, 0, 1, 0.48))).Value;
        DocumentBox secondPage = (await context.Editor.InsertLogicalPageAsync(
            edit.SessionId, firstPage.BoxId, new NormalizedBBox(0, 0.52, 1, 0.48))).Value;
        await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                firstPage.BoxId,
                null,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.05, 0.05, 0.9, 0.2),
                new TextBoxPayload("Top")));
        DocumentBox footer = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                secondPage.BoxId,
                null,
                DocumentBoxType.Footer,
                null,
                new NormalizedBBox(0.05, 0.8, 0.9, 0.1),
                new TextBoxPayload("Bottom"),
                Suppressed: true))).Value;
        DocumentTreeRevision committed = (await context.Trees.CommitPageEditAsync(edit.SessionId)).Value;

        (await context.Compiler.CompilePageMarkdownAsync(committed.TreeRevisionId)).Value.Markdown
            .Should().Be("Top\n\n---");
        CompiledMarkdown includingSuppressed =
            (await context.Compiler.CompilePageMarkdownAsync(committed.TreeRevisionId, true)).Value;
        includingSuppressed.Markdown.Should().Be("Top\n\n---\n\nBottom");
        includingSuppressed.SourceMap.Should().Contain(entry => entry.BoxId == footer.BoxId);
    }

    [Fact]
    public async Task Split_and_merge_reject_empty_result_payloads_without_mutating_draft()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox first = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(.05, .05, .4, .2),
                new TextBoxPayload("First")))).Value;
        DocumentBox second = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null, new NormalizedBBox(.55, .05, .4, .2),
                new TextBoxPayload("Second")))).Value;

        Result<IReadOnlyList<DocumentBox>> split = await context.Editor.SplitLeafAsync(edit.SessionId,
            new SplitLeafCommand(first.BoxId, new NormalizedBBox(.05, .05, .18, .2),
                new TextBoxPayload("First A"), new NormalizedBBox(.27, .05, .18, .2),
                new TextBoxPayload(" ")));
        Result<DocumentBox> merge = await context.Editor.MergeLeavesAsync(edit.SessionId,
            new MergeLeavesCommand([first.BoxId, second.BoxId], new TextBoxPayload("")));

        split.IsFailure.Should().BeTrue();
        merge.IsFailure.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value.Select(box => box.BoxId)
            .Should().BeEquivalentTo([first.BoxId, second.BoxId]);
    }

    [Fact]
    public async Task Split_merge_and_delete_repoint_continuation_links()
    {
        await using Context context = await Context.CreateAsync();
        DocumentBoxId headId = DocumentBoxId.New();
        DocumentTreeRevision working = (await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(headId, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.05, .05, .4, .2),
                    new TextBoxPayload("Head text")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(.55, .05, .4, .2),
                    new TextBoxPayload(""),
                    ContinuesFromBoxId: headId)
            ],
            DocumentTreeRevisionSource.Import)).Value;
        (await context.Trees.CommitWorkingRevisionAsync(working.TreeRevisionId)).IsSuccess.Should().BeTrue();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;

        IReadOnlyList<DocumentBox> split = (await context.Editor.SplitLeafAsync(edit.SessionId,
            new SplitLeafCommand(headId, new NormalizedBBox(.05, .05, .18, .2),
                new TextBoxPayload("Head A"), new NormalizedBBox(.27, .05, .18, .2),
                new TextBoxPayload("Head B")))).Value;
        DocumentBox tail = split[1];

        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value;
        DocumentBox continuation = boxes.Single(box => box.BoxId != tail.BoxId && box.BoxId != split[0].BoxId);
        continuation.ContinuesFromBoxId.Should().Be(tail.BoxId);
        tail.ContinuesFromBoxId.Should().BeNull();

        DocumentBox merged = (await context.Editor.MergeLeavesAsync(edit.SessionId,
            new MergeLeavesCommand([split[0].BoxId, tail.BoxId], new TextBoxPayload("Head text")))).Value;
        boxes = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value;
        boxes.Single(box => box.BoxId == continuation.BoxId).ContinuesFromBoxId.Should().Be(merged.BoxId);
        merged.ContinuesFromBoxId.Should().BeNull();

        (await context.Editor.DeleteBoxAsync(edit.SessionId, merged.BoxId)).IsSuccess.Should().BeTrue();
        boxes = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value;
        boxes.Single(box => box.BoxId == continuation.BoxId).ContinuesFromBoxId.Should().BeNull();
    }

    [Fact]
    public void Markdig_engine_rejects_dangerous_html_but_allows_bibliographic_brackets_and_gfm_tables()
    {
        MarkdigMarkdownEngine engine = new();

        engine.ValidateLeaf(DocumentBoxType.Text, new TextBoxPayload("<script>alert(1)</script>"))
            .IsFailure.Should().BeTrue();
        engine.ValidateLeaf(DocumentBoxType.Text, new TextBoxPayload("<iframe src=\"x\"></iframe>"))
            .IsFailure.Should().BeTrue();
        engine.ValidateLeaf(DocumentBoxType.Text, new TextBoxPayload(
                "6878-2 ff.1rv 1572, <Carta de confirmação de D. Sebastião a favor dos jesuítas da Índia>"))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(DocumentBoxType.Text, new TextBoxPayload("DocBook markers use <tag> sequences."))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(DocumentBoxType.Text, new TextBoxPayload("one\n\n- two"))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(DocumentBoxType.Text, new TextBoxPayload("- first item\n- second item"))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(DocumentBoxType.List, new ListBoxPayload("- first item\n- second item"))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(
                DocumentBoxType.Table,
                new TableBoxPayload("| A | B |\n|---|---|\n| 1 | 2 |"))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(
                DocumentBoxType.Table,
                new TableBoxPayload("[Table]", "<table><tr><td>cell</td></tr></table>"))
            .IsSuccess.Should().BeTrue();
        engine.ValidateLeaf(
                DocumentBoxType.Table,
                new TableBoxPayload("[Table]", "<table><tr><td><script>x</script></td></tr></table>"))
            .IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Compiler_maps_multiple_markdown_paragraphs_back_to_one_text_box()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox box = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(
                null,
                null,
                DocumentBoxType.Text,
                null,
                new NormalizedBBox(0.05, 0.05, 0.9, 0.4),
                new TextBoxPayload("First paragraph.\n\nSecond paragraph.")))).Value;
        DocumentTreeRevision committed = (await context.Trees.CommitPageEditAsync(edit.SessionId)).Value;

        CompiledMarkdown compiled = (await context.Compiler.CompilePageMarkdownAsync(committed.TreeRevisionId)).Value;

        compiled.Markdown.Should().Be("First paragraph.\n\nSecond paragraph.");
        MarkdownSourceMapEntry map = compiled.SourceMap.Should().ContainSingle().Which;
        map.BoxId.Should().Be(box.BoxId);
        map.PreviewNodeCount.Should().Be(2);
    }

    [Fact]
    public async Task CommitWorkingRevisionAsync_promotes_in_place_and_keeps_boxes()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.1),
                    new TextBoxPayload("Working text"))
            ],
            DocumentTreeRevisionSource.Import);

        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        IReadOnlyList<DocumentBox> boxesBefore =
            (await context.Trees.ListBoxesAsync(working.Value.TreeRevisionId)).Value;

        Result<DocumentTreeRevision> committed =
            await context.Trees.CommitWorkingRevisionAsync(working.Value.TreeRevisionId);
        committed.IsSuccess.Should().BeTrue(committed.ErrorMessage);
        committed.Value.Status.Should().Be(DocumentTreeRevisionStatus.Committed);
        committed.Value.IsCurrent.Should().BeTrue();
        committed.Value.TreeRevisionId.Should().Be(working.Value.TreeRevisionId);

        IReadOnlyList<DocumentBox> boxesAfter =
            (await context.Trees.ListBoxesAsync(committed.Value.TreeRevisionId)).Value;
        boxesAfter.Should().HaveCount(boxesBefore.Count);
        boxesAfter.Select(box => box.BoxId).Should().Equal(boxesBefore.Select(box => box.BoxId));
    }

    [Fact]
    public async Task RevertToRevisionAsync_creates_a_new_committed_revision_equal_to_target()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision first = await BoxTreeTestData.CommitTextAsync(
            context.DatabaseConnectionFactory, context.Clock, context.DocumentId, context.PageId, "target text");

        context.Clock.UtcNow = context.Clock.UtcNow.AddMinutes(1);
        DocumentTreeRevision second = await BoxTreeTestData.CommitTextAsync(
            context.DatabaseConnectionFactory, context.Clock, context.DocumentId, context.PageId, "later text");

        context.Clock.UtcNow = context.Clock.UtcNow.AddMinutes(1);
        Result<DocumentTreeRevision> revert = await context.Trees.RevertToRevisionAsync(
            context.DocumentId, context.PageId, first.TreeRevisionId);
        revert.IsSuccess.Should().BeTrue(revert.ErrorMessage);

        DocumentTreeRevision reverted = revert.Value;
        reverted.Status.Should().Be(DocumentTreeRevisionStatus.Committed);
        reverted.IsCurrent.Should().BeTrue();
        reverted.Source.Should().Be(DocumentTreeRevisionSource.Revert);
        reverted.RevertedFromTreeRevisionId.Should().Be(first.TreeRevisionId);
        reverted.ParentTreeRevisionId.Should().Be(second.TreeRevisionId);
        reverted.TreeRevisionId.Should().NotBe(first.TreeRevisionId);

        IReadOnlyList<DocumentBox> revertedBoxes = (await context.Trees.ListBoxesAsync(reverted.TreeRevisionId)).Value;
        string revertedText = ((TextBoxPayload)revertedBoxes.Single().Payload!).Markdown;
        revertedText.Should().Be("target text");

        IReadOnlyList<DocumentTreeRevision> history =
            (await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId)).Value;
        history.Select(revision => revision.TreeRevisionId).Should().Equal(
            [reverted.TreeRevisionId, second.TreeRevisionId, first.TreeRevisionId]);
    }

    [Fact]
    public async Task CreateDocumentCommitAsync_and_CommitWorkingRevisionAsync_write_document_commit_pages()
    {
        await using Context context = await Context.CreateAsync();
        Result<DocumentCommit> commit = await context.Trees.CreateDocumentCommitAsync(
            context.DocumentId, DocumentTreeRevisionSource.ManualEdit, "first commit");
        commit.IsSuccess.Should().BeTrue(commit.ErrorMessage);

        Result<DocumentTreeRevision> working = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.1),
                    new TextBoxPayload("Committed via document commit"))
            ],
            DocumentTreeRevisionSource.ManualEdit);
        working.IsSuccess.Should().BeTrue(working.ErrorMessage);

        Result<DocumentTreeRevision> committed = await context.Trees.CommitWorkingRevisionAsync(
            working.Value.TreeRevisionId, commit.Value.CommitId);
        committed.IsSuccess.Should().BeTrue(committed.ErrorMessage);

        context.Clock.UtcNow = context.Clock.UtcNow.AddMinutes(1);
        Result<DocumentCommit> secondCommit = await context.Trees.CreateDocumentCommitAsync(
            context.DocumentId, DocumentTreeRevisionSource.ManualEdit, "second commit");
        secondCommit.IsSuccess.Should().BeTrue(secondCommit.ErrorMessage);
        Result<DocumentTreeRevision> secondWorking = await context.Trees.BeginWorkingRevisionAsync(
            context.DocumentId,
            context.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.1),
                    new TextBoxPayload("Second"))
            ],
            DocumentTreeRevisionSource.ManualEdit);
        secondWorking.IsSuccess.Should().BeTrue(secondWorking.ErrorMessage);
        Result<DocumentTreeRevision> secondCommitted = await context.Trees.CommitWorkingRevisionAsync(
            secondWorking.Value.TreeRevisionId, secondCommit.Value.CommitId);
        secondCommitted.IsSuccess.Should().BeTrue(secondCommitted.ErrorMessage);

        Result<IReadOnlyList<DocumentCommitDetail>> details =
            await context.Trees.ListDocumentCommitsAsync(context.DocumentId);
        details.IsSuccess.Should().BeTrue();
        details.Value.Should().HaveCount(2);
        details.Value[0].Commit.CommitId.Should().Be(secondCommit.Value.CommitId);
        details.Value[1].Commit.CommitId.Should().Be(commit.Value.CommitId);
        details.Value[0].Commit.ParentCommitId.Should().Be(commit.Value.CommitId);
        details.Value[0].Pages.Should().ContainSingle()
            .Which.TreeRevisionId.Should().Be(secondWorking.Value.TreeRevisionId);
        details.Value[1].Pages.Should().ContainSingle()
            .Which.TreeRevisionId.Should().Be(working.Value.TreeRevisionId);
    }

    [Fact]
    public async Task CommitPageEditAsync_creates_chained_document_commits_for_the_saved_page()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession firstEdit = (await context.Trees.BeginPageEditAsync(
            context.DocumentId, context.PageId)).Value;
        (await context.Editor.DrawAndInsertLeafAsync(
                firstEdit.SessionId,
                new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.1),
                    new TextBoxPayload("First"))))
            .IsSuccess.Should().BeTrue();

        DocumentTreeRevision first = (await context.Trees.CommitPageEditAsync(firstEdit.SessionId)).Value;
        context.Clock.UtcNow = context.Clock.UtcNow.AddMinutes(1);
        PageEditSession secondEdit = (await context.Trees.BeginPageEditAsync(
            context.DocumentId, context.PageId)).Value;
        DocumentTreeRevision second = (await context.Trees.CommitPageEditAsync(secondEdit.SessionId)).Value;

        Result<IReadOnlyList<DocumentCommitDetail>> result =
            await context.Trees.ListDocumentCommitsAsync(context.DocumentId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.Should().HaveCount(2);
        result.Value[0].Commit.Source.Should().Be(DocumentTreeRevisionSource.ManualEdit);
        result.Value[0].Commit.Message.Should().BeNull();
        result.Value[0].Commit.ParentCommitId.Should().Be(result.Value[1].Commit.CommitId);
        result.Value[0].Pages.Should().ContainSingle()
            .Which.TreeRevisionId.Should().Be(second.TreeRevisionId);
        result.Value[1].Pages.Should().ContainSingle()
            .Which.TreeRevisionId.Should().Be(first.TreeRevisionId);
        first.TreeRevisionId.Should().Be(firstEdit.DraftRevisionId);
        second.TreeRevisionId.Should().Be(secondEdit.DraftRevisionId);
    }

    [Fact]
    public async Task CommitPageEditAsync_does_not_create_a_document_commit_when_validation_fails()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox box = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.1),
                new TextBoxPayload("Invalidated")))).Value;
        (await context.Editor.DrawAndInsertLeafAsync(
                edit.SessionId,
                new InsertLeafCommand(null, box.BoxId, DocumentBoxType.Text, null,
                    new NormalizedBBox(0.1, 0.3, 0.8, 0.1), new TextBoxPayload("Unreachable"))))
            .IsSuccess.Should().BeTrue();
        await using (SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "update document_boxes set next_sibling_box_id = null where tree_revision_id = @RevisionId and box_id = @BoxId;",
                new { RevisionId = edit.DraftRevisionId.ToString(), BoxId = box.BoxId.ToString() });
        }

        Result<DocumentTreeRevision> result = await context.Trees.CommitPageEditAsync(edit.SessionId);

        result.IsFailure.Should().BeTrue();
        await using SqliteConnection verification = context.DatabaseConnectionFactory.CreateConnection();
        await verification.OpenAsync();
        (await verification.ExecuteScalarAsync<int>("select count(1) from document_commits;")).Should().Be(0);
        (await verification.ExecuteScalarAsync<int>("select count(1) from document_commit_pages;")).Should().Be(0);
        string? status = await verification.ExecuteScalarAsync<string>(
            "select status from document_tree_revisions where tree_revision_id = @RevisionId;",
            new { RevisionId = edit.DraftRevisionId.ToString() });
        status.Should().Be(DocumentTreeRevisionStatus.Working);
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("draft")]
    [InlineData("discarded")]
    public async Task Legacy_status_rows_are_invisible_to_read_paths(string legacyStatus)
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision committed = await BoxTreeTestData.CommitTextAsync(
            context.DatabaseConnectionFactory, context.Clock, context.DocumentId, context.PageId, "visible");

        string legacyRevisionId = DocumentTreeRevisionId.New().ToString();
        string now = DateTimeOffset.UtcNow.ToString("O");
        await using (SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                """
                insert into document_tree_revisions (
                    tree_revision_id, document_instance_id, page_id, parent_tree_revision_id,
                    source, status, is_current, edit_session_id, created_at, committed_at, reverted_from_tree_revision_id)
                values (
                    @RevisionId, @DocumentId, @PageId, null,
                    'import', @Status, 0, null, @Now, null, null);
                """,
                new
                {
                    RevisionId = legacyRevisionId,
                    DocumentId = context.DocumentId.ToString(),
                    PageId = context.PageId.ToString(),
                    Status = legacyStatus,
                    Now = now
                });
        }

        Result<IReadOnlyList<DocumentTreeRevision>> revisions =
            await context.Trees.ListRevisionsAsync(context.DocumentId, context.PageId);
        revisions.Value.Should().ContainSingle().Which.TreeRevisionId.Should().Be(committed.TreeRevisionId);

        Result<DocumentTreeRevision> current =
            await context.Trees.GetCurrentRevisionAsync(context.DocumentId, context.PageId);
        current.Value.TreeRevisionId.Should().Be(committed.TreeRevisionId);
    }

    [Fact]
    public async Task Committed_revision_immutability_trigger_still_blocks_box_updates()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision committed = await BoxTreeTestData.CommitTextAsync(
            context.DatabaseConnectionFactory, context.Clock, context.DocumentId, context.PageId, "immutable");

        IReadOnlyList<DocumentBox> boxes = (await context.Trees.ListBoxesAsync(committed.TreeRevisionId)).Value;
        DocumentBox box = boxes.Single();
        SqliteConnectionFactory factory = context.DatabaseConnectionFactory;
        string boxId = box.BoxId.ToString();

        Func<Task> act = async () =>
        {
            await using SqliteConnection connection = factory.CreateConnection();
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "update document_boxes set payload_json = @Payload where box_id = @BoxId;",
                new { Payload = "{\"markdown\":\"touched\"}", BoxId = boxId });
        };

        await act.Should().ThrowAsync<SqliteException>()
            .Where(ex => ex.Message.Contains("committed document tree revisions are immutable"));
    }

    [Fact]
    public async Task DiscardPageEditAsync_deletes_the_working_revision_and_its_boxes()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;

        DocumentBox box = (await context.Editor.DrawAndInsertLeafAsync(
            edit.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(0.1, 0.1, 0.8, 0.1),
                new TextBoxPayload("Draft")))).Value;

        Result discard = await context.Trees.DiscardPageEditAsync(edit.SessionId);
        discard.IsSuccess.Should().BeTrue();

        (await context.Trees.GetCurrentRevisionAsync(context.DocumentId, context.PageId)).IsFailure.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).IsFailure.Should().BeTrue();

        await using SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        int revisionCount = await connection.ExecuteScalarAsync<int>(
            "select count(1) from document_tree_revisions where tree_revision_id = @RevisionId;",
            new { RevisionId = edit.DraftRevisionId.ToString() });
        int boxCount = await connection.ExecuteScalarAsync<int>(
            "select count(1) from document_boxes where tree_revision_id = @RevisionId;",
            new { RevisionId = edit.DraftRevisionId.ToString() });
        revisionCount.Should().Be(0);
        boxCount.Should().Be(0);
    }

    [Fact]
    public async Task Working_edits_write_only_changed_boxes_and_preserve_untouched_rows()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox first = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.1, 0.8, 0.1), new TextBoxPayload("First")))).Value;
        DocumentBox second = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.3, 0.8, 0.1), new TextBoxPayload("Second")))).Value;
        DocumentBox third = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, second.BoxId, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.5, 0.8, 0.1), new TextBoxPayload("Third")))).Value;

        await using SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            $"""
             create table box_write_audit(operation text not null, box_id text not null);
             create trigger box_write_insert after insert on document_boxes
             when new.tree_revision_id = '{edit.DraftRevisionId}'
             begin insert into box_write_audit values ('insert', new.box_id); end;
             create trigger box_write_update after update on document_boxes
             when new.tree_revision_id = '{edit.DraftRevisionId}'
             begin insert into box_write_audit values ('update', new.box_id); end;
             create trigger box_write_delete after delete on document_boxes
             when old.tree_revision_id = '{edit.DraftRevisionId}'
             begin insert into box_write_audit values ('delete', old.box_id); end;
             """);

        (await context.Editor.UpdateLeafAsync(edit.SessionId,
                new UpdateLeafCommand(second.BoxId, DocumentBoxType.Text, new TextBoxPayload("Second edited"))))
            .IsSuccess.Should().BeTrue();
        (await connection.QueryAsync<string>(
                "select operation || ':' || box_id from box_write_audit;"))
            .Should().Equal("update:" + second.BoxId);

        await connection.ExecuteAsync("delete from box_write_audit;");
        (await context.Editor.UpdateBBoxAsync(edit.SessionId, second.BoxId, second.BBox))
            .IsSuccess.Should().BeTrue();
        (await connection.ExecuteScalarAsync<int>("select count(*) from box_write_audit;")).Should().Be(0);

        (await context.Editor.MoveBoxAsync(edit.SessionId, new MoveBoxCommand(third.BoxId, null, null)))
            .IsSuccess.Should().BeTrue();
        (await connection.ExecuteScalarAsync<int>(
                "select count(*) from box_write_audit where operation in ('insert', 'delete');"))
            .Should().Be(0);
        (await connection.ExecuteScalarAsync<int>(
            "select count(*) from box_write_audit where box_id = @BoxId;",
            new { BoxId = first.BoxId.ToString() })).Should().Be(0);

        await connection.ExecuteAsync("delete from box_write_audit;");
        DocumentBox inserted = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.2, 0.8, 0.1), new TextBoxPayload("Inserted")))).Value;
        (await connection.QueryAsync<string>(
                "select operation || ':' || box_id from box_write_audit where operation in ('insert', 'delete');"))
            .Should().Equal("insert:" + inserted.BoxId);
        (await connection.ExecuteScalarAsync<int>(
            "select count(*) from box_write_audit where box_id = @BoxId;",
            new { BoxId = third.BoxId.ToString() })).Should().Be(0);

        await connection.ExecuteAsync("delete from box_write_audit;");
        (await context.Editor.DeleteBoxAsync(edit.SessionId, inserted.BoxId)).IsSuccess.Should().BeTrue();
        (await connection.QueryAsync<string>(
                "select operation || ':' || box_id from box_write_audit where operation in ('insert', 'delete');"))
            .Should().Equal("delete:" + inserted.BoxId);

        await connection.ExecuteAsync("delete from box_write_audit;");
        (await context.Editor.SetContinuationAsync(edit.SessionId, second.BoxId, first.BoxId))
            .IsSuccess.Should().BeTrue();
        (await connection.QueryAsync<string>(
                "select operation || ':' || box_id from box_write_audit;"))
            .Should().Equal("update:" + second.BoxId);

        (await context.Trees.CommitPageEditAsync(edit.SessionId)).IsSuccess.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value.Select(box => box.BoxId)
            .Should().BeEquivalentTo([first.BoxId, second.BoxId, third.BoxId]);
    }

    [Fact]
    public async Task Failed_working_delta_write_rolls_back_predecessor_changes()
    {
        await using Context context = await Context.CreateAsync();
        PageEditSession edit = (await context.Trees.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        DocumentBox first = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.1, 0.8, 0.1), new TextBoxPayload("First")))).Value;
        DocumentBox second = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, first.BoxId, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.3, 0.8, 0.1), new TextBoxPayload("Second")))).Value;
        DocumentBox third = (await context.Editor.DrawAndInsertLeafAsync(edit.SessionId,
            new InsertLeafCommand(null, second.BoxId, DocumentBoxType.Text, null,
                new NormalizedBBox(0.1, 0.5, 0.8, 0.1), new TextBoxPayload("Third")))).Value;
        string[] before = (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value
            .Select(box => $"{box.BoxId}:{box.NextSiblingBoxId}").ToArray();

        await using SqliteConnection connection = context.DatabaseConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            $"""
             create trigger reject_working_move before update on document_boxes
             when old.tree_revision_id = '{edit.DraftRevisionId}' and old.box_id = '{third.BoxId}'
             begin select raise(abort, 'injected failure'); end;
             """);

        (await context.Editor.MoveBoxAsync(edit.SessionId, new MoveBoxCommand(third.BoxId, null, null)))
            .IsFailure.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(edit.DraftRevisionId)).Value
            .Select(box => $"{box.BoxId}:{box.NextSiblingBoxId}").Should().Equal(before);
        (await connection.ExecuteScalarAsync<int>("select count(*) from pragma_foreign_key_check;"))
            .Should().Be(0);
    }

    private sealed class Context : IAsyncDisposable
    {
        private readonly TemporarySqliteDatabase _database;

        private Context(
            TemporarySqliteDatabase database,
            DocumentInstanceId documentId,
            PageId pageId,
            DocumentTreeService trees,
            DocumentMarkdownCompiler compiler,
            FixedClock clock)
        {
            _database = database;
            DocumentId = documentId;
            PageId = pageId;
            Trees = trees;
            Editor = trees;
            Compiler = compiler;
            Clock = clock;
            DatabaseConnectionFactory = database.ConnectionFactory;
        }

        public DocumentInstanceId DocumentId { get; }
        public PageId PageId { get; }
        public IDocumentTreeService Trees { get; }
        public IDocumentTreeEditor Editor { get; }
        public IDocumentMarkdownCompiler Compiler { get; }
        public FixedClock Clock { get; }
        public SqliteConnectionFactory DatabaseConnectionFactory { get; }

        public static async Task<Context> CreateAsync()
        {
            TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
            await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
            DocumentInstanceId documentId = DocumentInstanceId.New();
            PageId pageId = PageId.New();
            FixedClock clock = new(new DateTimeOffset(2026, 7, 13, 0, 0, 0, TimeSpan.Zero));
            await using (SqliteConnection connection = database.ConnectionFactory.CreateConnection())
            {
                await connection.OpenAsync();
                string now = DateTimeOffset.UtcNow.ToString("O");
                string libraryId = LibraryId.New().ToString();
                string itemId = ItemId.New().ToString();
                await connection.ExecuteAsync(
                    """
                    insert into library_metadata values (@LibraryId, 'Test', 2, @Now, @Now, 1, '0.4.2');
                    insert into items (
                        item_id, library_id, item_type, title, creators_json, tags_json,
                        collections_json, custom_fields_json, created_at, updated_at)
                    values (@ItemId, @LibraryId, 'book', 'Test', '[]', '[]', '[]', '{}', @Now, @Now);
                    insert into document_instances (
                        document_instance_id, item_id, file_asset_id, title, instance_type,
                        is_primary, status, created_at, updated_at)
                    values (@DocumentId, @ItemId, null, 'Test', 'scan', 1, 'active', @Now, @Now);
                    insert into pages (
                        page_id, document_instance_id, page_index, page_label, width, height,
                        rotation, coordinate_basis, basis_width, basis_height,
                        renderer_basis_version, source_file_hash, created_at, updated_at)
                    values (@PageId, @DocumentId, 0, '1', 100, 100, 0, 'upright_render',
                        100, 100, 'test-v1', null, @Now, @Now);
                    """,
                    new
                    {
                        LibraryId = libraryId,
                        ItemId = itemId,
                        DocumentId = documentId.ToString(),
                        PageId = pageId.ToString(),
                        Now = now
                    });
            }

            MarkdigMarkdownEngine markdown = new();
            DocumentTreeService trees = new(database.ConnectionFactory, clock, markdown);
            return new Context(database, documentId, pageId, trees, new DocumentMarkdownCompiler(trees, markdown),
                clock);
        }

        public ValueTask DisposeAsync()
        {
            return _database.DisposeAsync();
        }
    }
}
