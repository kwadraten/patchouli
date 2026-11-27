using System.Xml.Linq;
using FluentAssertions;

namespace Patchouli.Tests;

public sealed class PdfWorkspaceLayoutTests
{
    [Fact]
    public void PdfWorkspace_xaml_positions_bbox_item_containers_on_canvas()
    {
        string pdfXaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));

        pdfXaml.Should().Contain("<ItemsControl.ItemContainerTheme>");
        pdfXaml.Should().Contain("<ControlTheme TargetType=\"ContentPresenter\" x:DataType=\"vm:PdfBBoxViewModel\">");
        pdfXaml.Should().Contain("<Setter Property=\"Canvas.Left\" Value=\"{Binding Left}\" />");
        pdfXaml.Should().Contain("<Setter Property=\"Canvas.Top\" Value=\"{Binding Top}\" />");
        pdfXaml.Should().NotContain("Canvas.Left=\"{Binding Left}\"");
        pdfXaml.Should().NotContain("Canvas.Top=\"{Binding Top}\"");
    }

    [Fact]
    public void PdfWorkspace_uses_no_parallel_bbox_conflict_flyout_or_overwrite_action()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));

        xaml.Should().NotContain("ResolveConflictOverwriteCommand").And.NotContain("强制覆盖");
        viewModel.Should().NotContain("ResolveConflictOverwriteAsync").And.NotContain("CheckOverlap");
    }

    [Fact]
    public void Chapter_expander_uses_lucide_chevrons_instead_of_text_glyphs()
    {
        string path = TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml");
        XElement toggle = XDocument.Load(path).Descendants()
            .Single(element => element.Name.LocalName == "ToggleButton" &&
                               (string?)element.Attribute("Theme") == "{StaticResource ChapterExpanderTheme}");

        toggle.Attribute("Content").Should().BeNull();
        toggle.Descendants().Where(element => element.Name.LocalName == "Lucide")
            .Select(icon => ((string?)icon.Attribute("Icon"), (string?)icon.Attribute("IsVisible")))
            .Should().Equal(("ChevronRight", "{Binding !IsExpanded}"), ("ChevronDown", "{Binding IsExpanded}"));
        File.ReadAllText(path).Should().NotContain("▸").And.NotContain("▾").And.NotContain("ExpanderGlyph");
    }

    [Fact]
    public void PdfWorkspace_sidebar_shows_centered_empty_state_for_empty_preview_and_box_list()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));

        xaml.Should().Contain("Text=\"空\"");
        xaml.Should().Contain("IsVisible=\"{Binding HasNoPreviewBlocks}\"");
        xaml.Should().Contain("IsVisible=\"{Binding HasNoBoundingBoxes}\"");
    }

    [Fact]
    public void PdfWorkspace_binds_edit_text_immediately_and_exposes_save_command()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "BoxEditorDialog.axaml"));
        string codeBehind = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "BoxEditorDialog.axaml.cs"));

        xaml.Should().Contain("UpdateSourceTrigger=PropertyChanged");
        codeBehind.Should().Contain("SaveTextCommand");
    }

    [Fact]
    public void PdfWorkspace_exposes_box_tree_edit_commands_and_media_payload_fields()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));
        string editorXaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "BoxEditorDialog.axaml"));
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfBBoxViewModel.cs"));

        xaml.Should().Contain("SplitSelectedCommand")
            .And.Contain("MergeSelectedCommand")
            .And.Contain("MoveSelectedUpCommand")
            .And.Contain("MoveSelectedDownCommand")
            .And.Contain("IndentSelectedCommand")
            .And.Contain("OutdentSelectedCommand")
            .And.Contain("DeleteSelectedCommand")
            .And.Contain("ToggleSuppressedCommand")
            .And.Contain("TreeBoxes")
            .And.Contain("OnTreeExpandToggle")
            .And.Contain("OnPageNumberKeyDown");
        editorXaml.Should().Contain("AssetId");
        viewModel.Should().Contain("MediaBoxPayload(AssetId")
            .And.Contain("DeleteBoxAsync")
            .And.Contain("SetSuppressedAsync");
    }

    [Fact]
    public void PdfWorkspace_renders_paragraph_continuation_links_and_cross_page_badges()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));
        string codeBehind = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml.cs"));
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));

        xaml.Should().Contain("x:Name=\"ContinuationItems\"")
            .And.Contain("ItemsSource=\"{Binding ContinuationLinks}\"")
            .And.Contain("x:Name=\"CrossPageContinuationItems\"")
            .And.Contain("Classes=\"continuationLink\"")
            .And.Contain("Classes=\"crossPageMark\"")
            .And.Contain("Classes.continuation=\"{Binding IsContinuation}\"")
            .And.Contain("跳转到接续源框")
            .And.Contain("JumpToContinuationSourceCommand");
        codeBehind.Should().Contain("OnCrossPageMarkPressed");
        viewModel.Should().Contain("UpdateContinuationLinksAsync")
            .And.Contain("JumpToContinuationSourceAsync");
    }

    [Fact]
    public void PdfWorkspace_preview_uses_page_render_service_and_disposes_pixel_lease()
    {
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));
        string contracts = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.Ocr", "PageRenderContracts.cs"));

        viewModel.Should().Contain("services.PageRenders.RenderPreviewAsync");
        viewModel.Should().Contain("using PdfPagePixelBufferLease raster = preview.Value");
        contracts.Should().Contain("class PdfPagePixelBufferLease : IDisposable");
    }

    [Fact]
    public void PdfWorkspace_prefetches_the_adjacent_window_with_generation_and_cancellation_guards()
    {
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));

        viewModel.Should().Contain("SchedulePrefetchAsync")
            .And.Contain("PrefetchPageAsync")
            .And.Contain("PrefetchWindow")
            .And.Contain("_prefetchSubject")
            .And.Contain("_lastNavigationDirection")
            .And.Contain("_renderGeneration")
            .And.Contain("preview.Value.Dispose()")
            .And.Contain("Pre-fetch must never affect the current page's success state");
    }

    [Fact]
    public void PdfWorkspace_prefetch_never_overwrites_the_current_page()
    {
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));

        viewModel.Should().NotContain("Image = preview.Value");
    }

    [Fact]
    public void PdfWorkspace_document_ocr_uses_background_queue_without_modal_operation()
    {
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));
        int start = viewModel.IndexOf("private async Task RunDocumentOcrAsync()", StringComparison.Ordinal);
        int end = viewModel.IndexOf("private Task RunCurrentPageOcrAsync()", start, StringComparison.Ordinal);

        start.Should().BeGreaterThanOrEqualTo(0);
        end.Should().BeGreaterThan(start);
        string method = viewModel[start..end];
        method.Should().Contain("QueueDocumentOcrAsync")
            .And.Contain("OcrQueue.ObserveQueue")
            .And.Contain("OcrQueuePriority.UserStartedDocument")
            .And.NotContain("RunOcrModalAsync")
            .And.NotContain("LogicalPageOcr.RunDocumentAsync");
    }

    [Fact]
    public void PdfWorkspace_native_preview_renders_markdown_without_debug_labels_and_links_selection()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));

        xaml.Should().NotContain("<TextBlock Text=\"{Binding Kind}\"");
        xaml.Should().Contain("<reading:ReadingView");
        xaml.Should().Contain("SourceScene=\"{Binding ReadingScene}\"");
        xaml.Should().Contain("SelectedBoxId=\"{Binding ReadingSelectedBoxId}\"");
        // Page markdown is copied through the reading surface's own selection (Ctrl+C / 复制), so
        // the sidebar header carries no 复制 Markdown button.
        xaml.Should().NotContain("复制 Markdown");
        xaml.Should().Contain("Classes.selected=\"{Binding IsSelected}\"");
        xaml.Should().Contain("x:Name=\"PdfScrollViewer\"");
        xaml.Should().Contain("x:Name=\"PreviewScrollViewer\"");
        viewModel.Should().Contain("_previewSelectedBoxId = _selectedBox?.BoxId")
            .And.Contain("block.IsSelected = block.BoxId == _previewSelectedBoxId")
            .And.Contain("new PreviewSnapshot(ReadingSceneBuilder.Build(")
            .And.Contain("ReadingScene = snapshot.Scene")
            .And.Contain("RunCurrentPageOcrCommand")
            .And.Contain("CopyMarkdownCommand")
            .And.Contain("LocalOcrSourceText")
            .And.NotContain("CandidateBoxes[0]");
    }

    [Fact]
    public void PdfWorkspace_reading_page_rail_is_inside_the_scroller_so_badges_keep_block_alignment()
    {
        string xaml =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));

        int scroller = xaml.IndexOf("x:Name=\"BookReadingScroller\"", StringComparison.Ordinal);
        int rail = xaml.IndexOf("x:Name=\"BookReadingBadgeRail\"", StringComparison.Ordinal);
        int view = xaml.IndexOf("x:Name=\"BookReadingView\"", StringComparison.Ordinal);

        scroller.Should().BeGreaterThanOrEqualTo(0);
        rail.Should().BeGreaterThan(scroller,
            "the badge rail must be part of the scroller content, otherwise the badges stay at their " +
            "first measured offsets while the text scrolls and stop lining up with their blocks");
        view.Should().BeGreaterThan(rail, "the rail keeps the page gutter to the left of the reading view");
    }

    [Fact]
    public void PdfWorkspace_overlaps_use_the_revision_keyed_lazy_projection_and_invalidate_on_edit()
    {
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));
        string detector = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.Core", "Documents", "DocumentBoxOverlap.cs"));

        string capability = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.Host", "UseCases", "LocalPageContentUseCases.cs"));
        System.Text.RegularExpressions.Regex.Replace(capability, @"\s+", " ").Should()
            .Contain(
                "overlaps.GetOrCreateAsync(revision, request.PageId, DocumentBoxOverlapDetector.PolicyBasis, _ => Task.FromResult(boxes), token)")
            .And.Contain("DocumentBoxOverlapDetector.PolicyBasis")
            .And.Contain("overlaps.Invalidate");
        viewModel.Should().Contain("owner.ReadAsync(request")
            .And.Contain("(await PageContentAsync()).Invalidate(pageId)")
            .And.NotContain("services.Overlaps")
            .And.NotContain("DocumentBoxOverlapDetector.Detect(_loadedBoxes)");
        detector.Should().Contain("PolicyBasis");
    }

    [Fact]
    public void PdfWorkspace_overlap_projection_never_touches_the_source_file()
    {
        string capability = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.Host", "UseCases", "LocalPageContentUseCases.cs"));

        int start = capability.IndexOf("private async Task<Result<PageContentSnapshot>> ReadCoreAsync",
            StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        int end = capability.IndexOf("public Task<Result<PageEditStart>> BeginPageEditAsync", start,
            StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        string method = capability[start..end];
        method.Should().NotContain("PageRenders")
            .And.NotContain("SourceFingerprint")
            .And.NotContain("ResolveFile");
    }

    [Fact]
    public void PdfWorkspace_preview_selection_is_drawn_by_the_reading_view_not_local_styles()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));
        string viewModel = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "ViewModels", "Ocr", "PdfWorkspaceViewModel.cs"));

        int start = xaml.IndexOf("<reading:ReadingView", StringComparison.Ordinal);

        start.Should().BeGreaterThanOrEqualTo(0);
        string readingView = xaml[start..xaml.IndexOf("/>", start)];
        readingView.Should().NotContain("Background=");
        xaml.Should().NotContain("Button Classes=\"PreviewBlock\"");
        xaml.Should().NotContain("Button.PreviewBlock");
        viewModel.Should().Contain("ReadingSelectedBoxId = _previewSelectedBoxId");
    }

    [Fact]
    public void BoxEditor_local_ocr_candidate_is_a_scrollable_side_by_side_comparison()
    {
        string xaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "BoxEditorDialog.axaml"));

        xaml.Should().Contain("x:Name=\"LocalOcrCandidateScrollViewer\"")
            .And.Contain("ColumnDefinitions=\"*,*\"")
            .And.Contain("x:Name=\"LocalOcrSourceColumn\"")
            .And.Contain("VerticalScrollBarVisibility=\"Auto\"")
            .And.NotContain("MaxHeight=\"80\"");
    }

    [Fact]
    public void Box_operation_candidates_use_a_dialog_instead_of_sidebar_panels()
    {
        string workspaceXaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"));
        string dialogXaml = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "BoxOperationDialog.axaml"));
        string codeBehind = File.ReadAllText(TestPaths.FromRepositoryRoot(
            "src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml.cs"));

        workspaceXaml.Should().NotContain("Classes=\"WizardCard\"")
            .And.NotContain("Text=\"选择接续源框\"")
            .And.NotContain("ItemsSource=\"{Binding SplitDraftBoxes}\"");
        dialogXaml.Should().Contain("Text=\"拆分边界框\"")
            .And.Contain("x:Name=\"SplitScrollViewer\"")
            .And.Contain("x:Name=\"SplitDrawingSurface\"")
            .And.Contain("ItemsSource=\"{Binding SplitDraftBoxes}\"")
            .And.Contain("Text=\"边界框 1\"")
            .And.Contain("Text=\"边界框 2\"")
            .And.Contain("Text=\"确认合并内容\"")
            .And.Contain("Text=\"选择接续源框\"");
        codeBehind.Should().Contain("SynchronizeBoxOperationDialog")
            .And.Contain("_boxOperationDialog.Show(owner)");
    }
}
