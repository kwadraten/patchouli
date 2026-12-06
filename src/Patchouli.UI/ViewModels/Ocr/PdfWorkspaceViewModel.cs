using Patchouli.UseCases.Documents;
using ManualPageSnapshot = Patchouli.UseCases.Documents.PageContentSnapshot;
using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Documents;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Pagination;
using Patchouli.Ocr;
using System.Linq;
using Patchouli.Core.Results;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI;
using Patchouli.UI.Controls;
using Patchouli.UI.Reading;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.Host.Composition;
using Patchouli.Reading;
using Patchouli.UseCases;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class PdfWorkspaceViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly Func<Task<ILibraryUseCases>> _getUseCases;
    private bool _isConstructing = true;
    private int _lastNavigationDirection;
    private readonly Subject<PrefetchRequest> _prefetchSubject = new();

    private readonly record struct PrefetchRequest(
        IDocumentMediaUseCases? Media,
        IReadOnlyList<DocumentPageImageRequest> Targets);

    private sealed record WorkspacePage(PageId PageId, int UserRotation = 0);

    private int _renderGeneration;
    private AsyncOperationLifetime _operations = new();

    internal IDisposable? EnterOperation()
    {
        return _operations.TryEnter();
    }

    /// <summary>Test seam: when set, intercepts preview page rendering requests so tests can
    /// simulate slow renders, cancellation, and concurrency without PDFium.</summary>
    internal Func<PageRenderRequest, CancellationToken, Task<Result<PdfPagePixelBufferLease>>>?
        PageRenderPreviewHandler { get; set; }

    /// <summary>Test seam: when set, intercepts document-box loading so tests can gate a
    /// superseded generation's box load deterministically.</summary>
    internal Func<DocumentTreeRevisionId, Task<IReadOnlyList<DocumentBox>>>?
        DocumentBoxesLoadHandler { get; set; }

    private PdfBBoxViewModel? _selectedBox;
    private DocumentTreeRevisionId? _currentRevisionId;

    private DocumentTreeRevisionId? _draftRevisionId;

    // Box-set snapshot of the draft revision captured when the edit session starts. The leave
    // guard compares the live draft against it, so a session that only entered edit mode
    // auto-discards silently and only actual edits prompt save/discard/cancel.
    private IReadOnlyList<DocumentBox>? _editBaseline;
    private bool _editTransitionInProgress;
    private PageId? _currentPageId;
    private IReadOnlyList<DocumentBox> _loadedBoxes = [];
    private IList<WorkspacePage> _pages = [];

    // The document this workspace was loaded for. The library row's DocumentInstanceId is
    // rewritten when the instance is removed and a sibling is promoted, so revision matching
    // must keep tracking the captured id to notice the deletion.
    private DocumentInstanceId? _loadedDocumentInstanceId;

    private readonly Dictionary<DocumentBoxId, (int PageIndex, DocumentBoxId HeadBoxId)>
        _crossPageContinuationSources = [];

    private readonly HashSet<DocumentBoxId> _collapsedBoxIds = [];
    private Point _selectionStartPoint;
    private DocumentBoxId? _localOcrTargetBoxId;
    private DocumentBoxId? _previewSelectedBoxId;
    private int _translationLoadGeneration;
    private string? _translationMarkdown;
    private DocumentTreeRevisionId? _liveCurrentRevisionId;
    private CancellationTokenSource? _bookReadingCancellation;
    private IReadOnlyList<string>? _bookReadingFontFamilies;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageNumberText))]
    public partial int PageIndex { get; private set; }

    partial void OnPageIndexChanged(int value)
    {
        PreviousPageCommand?.NotifyCanExecuteChanged();
        NextPageCommand?.NotifyCanExecuteChanged();
        UpdateChapterSelection();
        PushPluginViewPageUri();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageNumberText))]
    public partial int PageCount { get; private set; }

    partial void OnPageCountChanged(int value)
    {
        PreviousPageCommand?.NotifyCanExecuteChanged();
        NextPageCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial int WidthPixels { get; private set; }
    [ObservableProperty] public partial int HeightPixels { get; private set; }

    [ObservableProperty] public partial PageEditSessionId? EditSessionId { get; private set; }

    partial void OnEditSessionIdChanged(PageEditSessionId? value)
    {
        InsertPendingBoxCommand?.NotifyCanExecuteChanged();
        ConfirmSplitCommand?.NotifyCanExecuteChanged();
        AcceptLocalOcrCommand?.NotifyCanExecuteChanged();
        SaveAndExitCommand?.NotifyCanExecuteChanged();
        CancelEditModeCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial NormalizedBBox? PendingBBox { get; private set; }

    partial void OnPendingBBoxChanged(NormalizedBBox? value)
    {
        InsertPendingBoxCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial DocumentBox? SplitSource { get; private set; }

    [ObservableProperty] public partial NormalizedBBox? SplitFirstBBox { get; private set; }

    partial void OnSplitFirstBBoxChanged(NormalizedBBox? value)
    {
        ConfirmSplitCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial NormalizedBBox? SplitSecondBBox { get; private set; }

    partial void OnSplitSecondBBoxChanged(NormalizedBBox? value)
    {
        ConfirmSplitCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial OcrRegionCandidate? LocalOcrCandidate { get; private set; }

    partial void OnLocalOcrCandidateChanged(OcrRegionCandidate? value)
    {
        AcceptLocalOcrCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial string LocalOcrSourceText { get; private set; } = string.Empty;
    [ObservableProperty] public partial DocumentBox[] PendingMergeBoxes { get; private set; } = [];

    // Reading mode loads a window of pages around the current page and grows it on demand as the
    // reader scrolls. The session keeps every delivered page (so a view recreated on a tab switch
    // can replay it) and the set of already-loaded indices (so on-demand windows deduplicate).
    private readonly List<BookReadingPage> _bookReadingDelivered = new();
    private readonly HashSet<int> _bookReadingLoaded = new();
    private int[] _bookReadingIndices = [];
    private int _bookReadingStartIndex;
    private int _bookReadingLo;
    private int _bookReadingHi;
    private int _bookReadingPlannedLo;
    private int _bookReadingPlannedHi;
    private bool _bookReadingInitialWindowPending;
    private readonly Subject<Func<CancellationToken, Task>> _bookReadingSubject = new();
    private IBookReadingStream? _bookReadingStream;
    private DocumentInstanceId? _bookReadingDocumentInstanceId;

    public PdfWorkspaceViewModel(MainWindowViewModel main, LibraryItemViewModel item)
        : this(main, item, main.UseCasesAsync)
    {
    }

    internal PdfWorkspaceViewModel(MainWindowViewModel main, LibraryItemViewModel item,
        Func<Task<ILibraryUseCases>> getUseCases)
    {
        using IDisposable commandActivityTracker = AsyncCommand.UseActivityTracker(main.ActivityTracker);
        _main = main;
        _getUseCases = getUseCases;
        Item = item;
        ChapterEditor = new ChapterSidebarViewModel(async () =>
            {
                HostServices services = await _main.ServicesAsync();
                return new ChapterSidebarServices(services.DocumentPageMaps, services.ChapterScanner, services.Pages,
                    services.DocumentTrees);
            }, () => TryGetDocumentInstanceId(out DocumentInstanceId id) ? id : null,
            () => PageIndex + 1, NavigateToChapterPositionAsync, LoadChapterMapAsync);
        Register(ChapterEditor);
        ChapterEditor.PropertyChanged += OnChapterEditorPropertyChanged;
        Register(System.Reactive.Disposables.Disposable.Create(() =>
            ChapterEditor.PropertyChanged -= OnChapterEditorPropertyChanged));
        ReadingImages = new CurrentPageImageSource(() => Image);
        PreviousPageCommand = new AsyncCommand(PreviousPageAsync, () => PageIndex > 0);
        NextPageCommand =
            new AsyncCommand(NextPageAsync, () => PageCount > 0 && PageIndex < PageCount - 1);
        ReloadCommand = new AsyncCommand(ReloadAsync);
        ZoomInCommand = new AsyncCommand(() =>
        {
            SetZoom(Zoom + ZoomStep);
            return Task.CompletedTask;
        }, () => Zoom < MaxZoom);
        ZoomOutCommand = new AsyncCommand(() =>
        {
            SetZoom(Zoom - ZoomStep);
            return Task.CompletedTask;
        }, () => Zoom > MinZoom);

        EnterEditModeCommand = new AsyncCommand(EnterEditModeAsync, () => !IsEditMode);
        SaveAndExitCommand = new AsyncCommand(SaveAndExitAsync, () => EditSessionId is not null);
        CancelEditModeCommand = new AsyncCommand(CancelEditModeAsync, () => EditSessionId is not null);
        SelectToolCommand = new AsyncCommand(() =>
        {
            SetActiveTool(PdfWorkspaceTool.Select);
            return Task.CompletedTask;
        });
        MarqueeToolCommand = new AsyncCommand(() =>
        {
            SetActiveTool(PdfWorkspaceTool.MarqueeSelect);
            return Task.CompletedTask;
        });
        CreateBoxToolCommand = new AsyncCommand(() =>
        {
            SetActiveTool(PdfWorkspaceTool.CreateBox);
            return Task.CompletedTask;
        });
        InsertPendingBoxCommand =
            new AsyncCommand(PersistDraftBoxAsync, () => EditSessionId is not null && PendingBBox is not null);
        CancelPendingBoxCommand = new AsyncCommand(() =>
        {
            ClearPendingBox();
            return Task.CompletedTask;
        });
        RunPendingOcrPrefillCommand = new AsyncCommand(RunPendingOcrPrefillAsync);
        SplitSelectedCommand = new AsyncCommand(SplitSelectedAsync);
        ConfirmSplitCommand = new AsyncCommand(ConfirmSplitAsync, () => EditSessionId is not null && CanConfirmSplit);
        CancelSplitCommand = new AsyncCommand(() =>
        {
            ClearSplit();
            return Task.CompletedTask;
        });
        RunLocalOcrCommand = new AsyncCommand(RunLocalOcrAsync);
        AcceptLocalOcrCommand = new AsyncCommand(AcceptLocalOcrAsync,
            () => EditSessionId is not null && LocalOcrCandidate is not null);
        RejectLocalOcrCommand = new AsyncCommand(() =>
        {
            ClearLocalOcrCandidate();
            Status = "已拒绝局部 OCR 候选结果；未写入识别记录或工作版本。";
            return Task.CompletedTask;
        });
        RunLogicalPageOcrCommand = new AsyncCommand(RunLogicalPageOcrAsync);
        RunCurrentPageOcrCommand = new AsyncCommand(RunCurrentPageOcrAsync);
        RunDocumentOcrCommand = new AsyncCommand(() => RunDocumentOcrAsync());
        CopyMarkdownCommand = new AsyncCommand(CopyMarkdownAsync);
        ShowContentTabCommand = new AsyncCommand(() => SwitchSidebarTabAsync(SidebarTab.Content));
        ShowHistoryTabCommand = new AsyncCommand(() => SwitchSidebarTabAsync(SidebarTab.History));
        ShowTranslationTabCommand = new AsyncCommand(() => SwitchSidebarTabAsync(SidebarTab.Translation));
        ShowChaptersTabCommand = new AsyncCommand(() => SwitchSidebarTabAsync(SidebarTab.Chapters));
        ShowBoxEditorTabCommand = new AsyncCommand(ShowBoxEditorTabAsync);
        ToggleTranslationCompareCommand =
            new RelayCommand(_ => IsTranslationCompareVisible = !IsTranslationCompareVisible);
        MergeSelectedCommand = new AsyncCommand(MergeSelectedAsync);
        ConfirmMergeCommand = new AsyncCommand(ConfirmMergeAsync);
        CancelMergeCommand = new AsyncCommand(() =>
        {
            ClearMerge();
            return Task.CompletedTask;
        });
        DeleteSelectedCommand = new AsyncCommand(DeleteSelectedAsync);
        MoveSelectedUpCommand = new AsyncCommand(() => MoveSelectedAsync(false));
        MoveSelectedDownCommand = new AsyncCommand(() => MoveSelectedAsync(true));
        IndentSelectedCommand = new AsyncCommand(IndentSelectedAsync);
        OutdentSelectedCommand = new AsyncCommand(OutdentSelectedAsync);
        ToggleSuppressedCommand = new AsyncCommand(ToggleSelectedSuppressedAsync);

        IObservable<Unit> boundingBoxesChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => BoundingBoxes.CollectionChanged += h,
                h => BoundingBoxes.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        boundingBoxesChanged
            .Select(_ => BoundingBoxes.Count == 0)
            .BindOutput(this, no => HasNoBoundingBoxes = no, ImmediateScheduler.Instance, null, true,
                BoundingBoxes.Count == 0);

        IObservable<Unit> previewBlocksChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => PreviewBlocks.CollectionChanged += h,
                h => PreviewBlocks.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        previewBlocksChanged
            .Select(_ => PreviewBlocks.Count == 0)
            .BindOutput(this, no => HasNoPreviewBlocks = no, ImmediateScheduler.Instance, null, true,
                PreviewBlocks.Count == 0);

        IObservable<Unit> pageRevisionsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => PageRevisions.CollectionChanged += h,
                h => PageRevisions.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        pageRevisionsChanged
            .Select(_ => PageRevisions.Count > 0)
            .BindOutput(this, has => HasPageRevisions = has, ImmediateScheduler.Instance, null, true,
                PageRevisions.Count > 0);

        Register(_prefetchSubject
            .Select(request => Observable.FromAsync(async cancellationToken =>
            {
                if (request.Media is null || request.Targets.Count == 0)
                {
                    return;
                }

                await PrefetchWindowAsync(request.Media, request.Targets, cancellationToken);
            }))
            .Switch()
            .Subscribe(
                _ => { },
                ex => UnexpectedExceptions.Sink.Report(ex, nameof(PdfWorkspaceViewModel), "PrefetchStream")));

        Register(_bookReadingSubject
            .Select(operation => Observable.FromAsync(operation))
            .Concat()
            .Subscribe(
                _ => { },
                ex => UnexpectedExceptions.Sink.Report(ex, nameof(PdfWorkspaceViewModel), "BookReadingStream")));

        EnterBookReadingCommand = new AsyncCommand(EnterBookReadingAsync);
        ExitBookReadingCommand = new RelayCommand(_ => ExitBookReading());
        BookReadingResetFontSizeCommand =
            new RelayCommand(_ => BookReadingFontSize = ReadingFontCatalog.DefaultFontSize);
        UiPreferences ui = _main.DeviceSettingsOwner.PresentedUiPreferences;
        BookReadingFontSize = ReadingFontCatalog.ClampSize(ui.ReadingFontSize);
        BookReadingFontFamily = FamilyToDisplay(ui.ReadingFontFamily);
        BookReadingCompareMode = PersistedToCompareMode(ui.ReadingCompareMode);
        _isConstructing = false;
    }

    [ObservableProperty] public partial Bitmap? Image { get; private set; }
    public LibraryItemViewModel Item { get; }

    /// <summary>Issue #21: links embedded in the reading surfaces (原文预览、译文预览、整书阅读)
    /// route through the shared link navigation service, so every page gets the same
    /// patchouli:// in-app routing and http(s) confirm-before-open policy.</summary>
    [ExcludeFromDerivedGeneration]
    public LinkNavigator Links => _main.Links;

    public bool HasImage => Image is not null;
    public bool HasNoImage => Image is null;
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    [ObservableProperty] public partial string Status { get; set; } = "选择题录后可预览 PDF。";

    partial void OnStatusChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (value.Contains("失败", StringComparison.Ordinal) || value.Contains("不可用", StringComparison.Ordinal) ||
                value.StartsWith("ERROR", StringComparison.Ordinal))
            {
                _main.ReportError(value);
            }
            else
            {
                _main.Report(value);
            }
        }
    }

    [ExcludeFromDerivedGeneration] public string PageNumberText => PageCount == 0 ? "-" : (PageIndex + 1).ToString();
    public string PageTotalText => PageCount == 0 ? "/ -" : $"/ {PageCount}";

    /// <summary>Smallest page zoom (manual and fit modes), low enough to shrink very large pages.</summary>
    public const double MinZoom = 0.05;

    /// <summary>Largest page zoom (manual and fit modes).</summary>
    public const double MaxZoom = 4.0;

    private const double ZoomStep = 0.1;
    private const double MinZoomInputPercent = 1;
    private const double MaxZoomInputPercent = 400;

    [ExcludeFromDerivedGeneration] public string ZoomText => $"{Math.Round(Zoom * 100):0}%";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomText))]
    public partial double Zoom { get; private set; } = 1.0;

    partial void OnZoomChanged(double value)
    {
        ZoomInCommand?.NotifyCanExecuteChanged();
        ZoomOutCommand?.NotifyCanExecuteChanged();
    }

    public double ActualWidthPixels => WidthPixels;
    public double ActualHeightPixels => HeightPixels;

    /// <summary>
    /// Last-known source validation state for the currently rendered page (AC16). It stays
    /// <see cref="SourceValidationStatus.Unverified"/> until a render lazily validates the
    /// source, transitions through <see cref="SourceValidationStatus.Validating"/> only while a
    /// render that may validate is in flight, and then settles on
    /// <see cref="SourceValidationStatus.Current"/>, <see cref="SourceValidationStatus.Changed"/>
    /// or <see cref="SourceValidationStatus.Unavailable"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceWarning))]
    public partial string SourceValidationState { get; private set; } = SourceValidationStatus.Unverified;

    /// <summary>True only while a render that may lazily validate the source is in flight.</summary>
    public bool IsSourceValidating => SourceValidationState == SourceValidationStatus.Validating;

    /// <summary>Distinct source warning (e.g. source_changed/bbox_basis_stale) for the page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceWarning))]
    public partial string? SourceWarning { get; private set; }

    /// <summary>True when the source warning is present and validation is not still running.</summary>
    [ExcludeFromDerivedGeneration]
    public bool HasSourceWarning => !string.IsNullOrWhiteSpace(SourceWarning) && !IsSourceValidating;

    [ObservableProperty] public partial bool IsEditMode { get; private set; }

    partial void OnIsEditModeChanged(bool value)
    {
        if (!value)
        {
            TreeBoxes.Clear();
        }

        PreviousPageCommand?.NotifyCanExecuteChanged();
        NextPageCommand?.NotifyCanExecuteChanged();
        EnterEditModeCommand?.NotifyCanExecuteChanged();
        foreach (PdfBBoxViewModel box in BoundingBoxes)
        {
            box.NotifyEditModeChanged();
        }

        foreach (PdfBBoxViewModel box in CandidateBoxes)
        {
            box.NotifyEditModeChanged();
        }
    }

    /// <summary>
    /// View-mode sidebar tab. This enum is the single source of truth for the sidebar surface; the
    /// boolean projections below only let the view bind visibility without an equality converter.
    /// </summary>
    [ObservableProperty]
    public partial SidebarTab ActiveSidebarTab { get; private set; }

    public bool IsContentTabActive => ActiveSidebarTab == SidebarTab.Content;
    public bool IsHistoryTabActive => ActiveSidebarTab == SidebarTab.History;
    public bool IsTranslationTabActive => ActiveSidebarTab == SidebarTab.Translation;
    public bool IsChaptersTabActive => ActiveSidebarTab == SidebarTab.Chapters;

    /// <summary>The box editor is the edit session's own sidebar surface, selected through
    /// <see cref="ShowBoxEditorTabCommand"/> in the same menu as the view tabs.</summary>
    public bool IsBoxEditorTabActive => IsEditMode;

    public bool IsNavigationSidebarVisible => !IsEditMode;
    public bool IsBoxSidebarVisible => IsEditMode;
    public ChapterSidebarViewModel ChapterEditor { get; }

    /// <summary>
    /// Whether the draft revision's box tree differs from the snapshot taken when the edit
    /// session started. Refreshed whenever draft boxes reload and re-verified against the
    /// service before a guarded leave; pending UI work (drawn but uninserted boxes, splits,
    /// local OCR candidates, merges) counts separately through
    /// <see cref="HasUnsavedPageChanges"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool DraftContentDiffers { get; private set; }

    /// <summary>
    /// True while leaving the page would lose work: the draft tree differs from the session
    /// start, or a draft operation (pending box, split, local OCR candidate, merge) is open.
    /// </summary>
    public bool HasUnsavedPageChanges =>
        IsEditMode &&
        (DraftContentDiffers || IsNewBoxPending || IsSplitPending || HasCandidate || IsMergePending);

    public string SidebarTabTitle => IsEditMode
        ? "边界框列表"
        : ActiveSidebarTab switch
        {
            SidebarTab.History => "版本历史",
            SidebarTab.Translation => "翻译",
            SidebarTab.Chapters => "章节",
            SidebarTab.Search => "全书搜索",
            SidebarTab.Plugin => ActivePluginView?.Title ?? "插件",
            _ => "页面内容"
        };

    // Chapter navigation (issue #4): the flattened chapter tree of the document's page map.
    // The tree is rebuilt from the resolved map; expansion is preserved across reloads by
    // chapter id, the current page and active tab are never touched by a reload.
    public System.Collections.ObjectModel.ObservableCollection<ChapterTreeNodeViewModel> ChapterNodes { get; } =
        new();

    [ObservableProperty] public partial bool HasChapterMap { get; private set; }
    [ObservableProperty] public partial bool HasNoChapters { get; private set; } = true;

    [ObservableProperty] public partial string ChapterMapStatusText { get; private set; } = string.Empty;

    partial void OnChapterMapStatusTextChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Status = value;
        }
    }

    [ObservableProperty] public partial ChapterTreeNodeViewModel? SelectedChapterNode { get; private set; }

    private int _chapterMapGeneration;
    private IDisposable? _chapterMapSubscription;
    private ILibraryRevisionService? _chapterMapRevisions;

    [ObservableProperty] public partial bool IsViewingHistoricalRevision { get; private set; }

    public IReadOnlyList<string> NewBoxTypeOptions { get; } =
    [
        DocumentBoxType.Text, DocumentBoxType.Title, DocumentBoxType.RefText, DocumentBoxType.List,
        DocumentBoxType.Table, DocumentBoxType.Code, DocumentBoxType.Equation, DocumentBoxType.LogicalPage,
        DocumentBoxType.Image, DocumentBoxType.Chart
    ];

    public IReadOnlyList<string> EditableBoxTypeOptions { get; } =
    [
        DocumentBoxType.Text, DocumentBoxType.Title, DocumentBoxType.RefText, DocumentBoxType.Equation,
        DocumentBoxType.List, DocumentBoxType.Image, DocumentBoxType.Table, DocumentBoxType.Chart,
        DocumentBoxType.Code, DocumentBoxType.ImageCaption, DocumentBoxType.ImageFootnote,
        DocumentBoxType.TableCaption, DocumentBoxType.TableFootnote, DocumentBoxType.ChartCaption,
        DocumentBoxType.ChartFootnote, DocumentBoxType.CodeCaption, DocumentBoxType.CodeFootnote,
        DocumentBoxType.Header, DocumentBoxType.Footer, DocumentBoxType.PageNumber, DocumentBoxType.AsideText,
        DocumentBoxType.PageFootnote
    ];

    public bool IsNewBoxPending => PendingBBox is not null;
    public bool IsSplitPending => SplitSource is not null;
    public bool CanConfirmSplit => SplitFirstBBox is not null && SplitSecondBBox is not null;

    public string SplitStepText => SplitFirstBBox is null
        ? "请在页面框出第一个替代区域。"
        : SplitSecondBBox is null
            ? "请在页面框出第二个替代区域。"
            : "两个区域已就绪；检查两份内容后确认拆分。";

    public bool HasCandidate => LocalOcrCandidate is not null;
    public bool IsMergePending => PendingMergeBoxes.Length > 0;

    [ObservableProperty] public partial string MergeText { get; set; } = string.Empty;

    public string OcrPresetStatusText => "使用当前文献库的工作页 OCR 预设；在 设置 → OCR 预设编排 中配置。";

    [ObservableProperty] public partial string SplitFirstText { get; set; } = string.Empty;

    [ObservableProperty] public partial string SplitSecondText { get; set; } = string.Empty;

    [ObservableProperty] public partial string NewBoxText { get; set; } = string.Empty;

    [ObservableProperty] public partial string NewBoxType { get; set; } = DocumentBoxType.Text;

    public bool NewBoxIsTitle => NewBoxType == DocumentBoxType.Title;
    public bool NewBoxIsCode => NewBoxType is DocumentBoxType.Code or DocumentBoxType.Algorithm;

    [ObservableProperty] public partial int NewHeadingLevel { get; set; } = 1;

    partial void OnNewHeadingLevelChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 6);
        if (value != clamped)
        {
            NewHeadingLevel = clamped;
        }
    }

    [ObservableProperty] public partial string NewCodeLanguage { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsSidebarOpen { get; set; }

    public double SidebarMaxWidth => IsSidebarOpen ? 800.0 : 0.0;
    public double SidebarMinWidth => IsSidebarOpen ? 200.0 : 0.0;

    [ObservableProperty] public partial PdfWorkspaceTool ActiveTool { get; private set; } = PdfWorkspaceTool.Select;

    public bool IsSelectToolActive => ActiveTool == PdfWorkspaceTool.Select;
    public bool IsMarqueeToolActive => ActiveTool == PdfWorkspaceTool.MarqueeSelect;
    public bool IsCreateBoxToolActive => ActiveTool == PdfWorkspaceTool.CreateBox;
    public bool IsRectToolActive => ActiveTool != PdfWorkspaceTool.Select;

    private void SetActiveTool(PdfWorkspaceTool tool)
    {
        ActiveTool = tool;
    }

    [ObservableProperty] public partial bool IsDrawing { get; private set; }

    [ObservableProperty] public partial double SelectionLeft { get; private set; }

    [ObservableProperty] public partial double SelectionTop { get; private set; }

    [ObservableProperty] public partial double SelectionWidth { get; private set; }

    [ObservableProperty] public partial double SelectionHeight { get; private set; }

    public bool SelectionVisible => (IsDrawing || IsNewBoxPending) && SelectionWidth > 0 && SelectionHeight > 0;

    private readonly SnapshotObservableCollection<PdfBBoxViewModel> _boundingBoxSnapshot = new();

    [ExcludeFromDerivedGeneration]
    public System.Collections.ObjectModel.ObservableCollection<PdfBBoxViewModel> BoundingBoxes => _boundingBoxSnapshot;

    public System.Collections.ObjectModel.ObservableCollection<PdfBBoxViewModel> SelectedBoxes { get; } = new();

    public System.Collections.ObjectModel.ObservableCollection<SplitDraftBoxViewModel> SplitDraftBoxes { get; } =
        new();

    private readonly SnapshotObservableCollection<MarkdownPreviewBlockViewModel> _previewBlockSnapshot = new();

    [ExcludeFromDerivedGeneration]
    public System.Collections.ObjectModel.ObservableCollection<MarkdownPreviewBlockViewModel> PreviewBlocks =>
        _previewBlockSnapshot;

    public System.Collections.ObjectModel.ObservableCollection<PdfBBoxViewModel> CandidateBoxes { get; } = new();

    public System.Collections.ObjectModel.ObservableCollection<PageRevisionViewModel> PageRevisions { get; } = new();

    private readonly SnapshotObservableCollection<PdfOverlapMarkerViewModel> _overlapMarkerSnapshot = new();

    [ExcludeFromDerivedGeneration]
    public System.Collections.ObjectModel.ObservableCollection<PdfOverlapMarkerViewModel> OverlapMarkers =>
        _overlapMarkerSnapshot;

    public System.Collections.ObjectModel.ObservableCollection<PdfContinuationLinkViewModel>
        ContinuationLinks { get; } =
        new();

    public System.Collections.ObjectModel.ObservableCollection<PdfCrossPageContinuationViewModel>
        CrossPageContinuationMarkers { get; } = new();

    // Visible rows of the edit-mode box tree: BoundingBoxes minus collapsed subtrees.
    private readonly SnapshotObservableCollection<PdfBBoxViewModel> _treeBoxSnapshot = new();

    [ExcludeFromDerivedGeneration]
    public System.Collections.ObjectModel.ObservableCollection<PdfBBoxViewModel> TreeBoxes => _treeBoxSnapshot;

    [ObservableProperty] public partial bool HasNoBoundingBoxes { get; private set; } = true;
    [ObservableProperty] public partial bool HasPageRevisions { get; private set; }
    [ObservableProperty] public partial bool HasNoPreviewBlocks { get; private set; } = true;

    // Render-ready snapshot of the page content; the sidebar's reading view draws this instead of
    // the per-block MarkdownPreviewBlockViewModel list.
    [ObservableProperty] public partial ReadingScene? ReadingScene { get; private set; }

    [ObservableProperty] public partial DocumentBoxId? ReadingSelectedBoxId { get; private set; }

    // Render-ready snapshot of the page's translation, or null when the page has no translation
    // (or none has loaded yet); the sidebar shows its placeholder while this is null.
    [ObservableProperty] public partial ReadingScene? TranslationScene { get; private set; }

    public bool HasNoTranslation => TranslationScene is null;

    // Supplies the reading view's media blocks with the current page's in-memory bitmap; media
    // regions are drawn straight out of it by normalized BBox (see the loader type).
    public IReadingImageSource ReadingImages { get; }

    public bool HasOverlapWarnings => OverlapMarkers.Count > 0;
    public bool HasContinuationLinks => ContinuationLinks.Count > 0;
    public bool HasCrossPageContinuationMarkers => CrossPageContinuationMarkers.Count > 0;
    public bool IsSingleSelection => SelectedBoxes.Count <= 1;
    public bool IsMultiSelection => SelectedBoxes.Count > 1;

    public PdfBBoxViewModel? SelectedBox
    {
        get => _selectedBox;
        set => ApplySelection(value is null ? [] : [value], false);
    }

    public void SelectBox(PdfBBoxViewModel box, bool additive)
    {
        ApplySelection([box], additive);
    }

    internal void ToggleTreeExpansion(PdfBBoxViewModel box)
    {
        if (!_collapsedBoxIds.Remove(box.BoxId))
        {
            _collapsedBoxIds.Add(box.BoxId);
        }

        box.IsTreeExpanded = !_collapsedBoxIds.Contains(box.BoxId);
        RebuildTreeBoxes();
    }

    private void RebuildTreeBoxes()
    {
        // The edit tree has rich row templates. Do not realize an invisible second copy of every
        // page box while the reader is only using the raster/Markdown surfaces.
        if (!IsEditMode)
        {
            _treeBoxSnapshot.ReplaceWith([]);
            return;
        }

        List<PdfBBoxViewModel> visible = [];
        int skipBelowDepth = -1;
        foreach (PdfBBoxViewModel box in BoundingBoxes)
        {
            if (skipBelowDepth >= 0 && box.Depth >= skipBelowDepth)
            {
                continue;
            }

            skipBelowDepth = -1;
            visible.Add(box);
            if (box.HasChildren && !box.IsTreeExpanded)
            {
                skipBelowDepth = box.Depth + 1;
            }
        }

        _treeBoxSnapshot.ReplaceWith(visible);
    }

    public void ClearSelection()
    {
        SelectedBox = null;
    }

    private void ApplySelection(IReadOnlyList<PdfBBoxViewModel> boxes, bool additive)
    {
        if (additive)
        {
            foreach (PdfBBoxViewModel box in boxes)
            {
                if (SelectedBoxes.Remove(box))
                {
                    box.IsSelected = false;
                }
                else
                {
                    SelectedBoxes.Add(box);
                    box.IsSelected = true;
                }
            }
        }
        else
        {
            foreach (PdfBBoxViewModel old in SelectedBoxes)
            {
                old.IsSelected = false;
            }

            SelectedBoxes.Clear();
            foreach (PdfBBoxViewModel box in boxes)
            {
                if (!SelectedBoxes.Contains(box))
                {
                    SelectedBoxes.Add(box);
                    box.IsSelected = true;
                }
            }
        }

        SetPrimaryBox(SelectedBoxes.Count > 0 ? SelectedBoxes[^1] : null);
        RaiseSelectionFlags();
    }

    private void SetPrimaryBox(PdfBBoxViewModel? value)
    {
        if (_selectedBox == value)
        {
            return;
        }

        _selectedBox = value;
        if (_selectedBox is null || !_selectedBox.IsSuppressed)
        {
            _previewSelectedBoxId = _selectedBox?.BoxId;
        }

        foreach (MarkdownPreviewBlockViewModel block in PreviewBlocks)
        {
            block.IsSelected = block.BoxId == _previewSelectedBoxId;
        }

        ReadingSelectedBoxId = _previewSelectedBoxId;
        Raise(nameof(SelectedBox));
    }

    public AsyncCommand PreviousPageCommand { get; }
    public AsyncCommand NextPageCommand { get; }
    public AsyncCommand ReloadCommand { get; }
    public AsyncCommand ZoomInCommand { get; }
    public AsyncCommand ZoomOutCommand { get; }
    public AsyncCommand EnterEditModeCommand { get; }
    public AsyncCommand SaveAndExitCommand { get; }
    public AsyncCommand CancelEditModeCommand { get; }
    public AsyncCommand SelectToolCommand { get; }
    public AsyncCommand MarqueeToolCommand { get; }
    public AsyncCommand CreateBoxToolCommand { get; }
    public AsyncCommand InsertPendingBoxCommand { get; }
    public AsyncCommand CancelPendingBoxCommand { get; }
    public AsyncCommand RunPendingOcrPrefillCommand { get; }
    public AsyncCommand SplitSelectedCommand { get; }
    public AsyncCommand ConfirmSplitCommand { get; }
    public AsyncCommand CancelSplitCommand { get; }
    public AsyncCommand RunLocalOcrCommand { get; }
    public AsyncCommand AcceptLocalOcrCommand { get; }
    public AsyncCommand RejectLocalOcrCommand { get; }
    public AsyncCommand RunLogicalPageOcrCommand { get; }
    public AsyncCommand RunCurrentPageOcrCommand { get; }
    public AsyncCommand RunDocumentOcrCommand { get; }
    public AsyncCommand CopyMarkdownCommand { get; }
    public AsyncCommand ShowContentTabCommand { get; }
    public AsyncCommand ShowHistoryTabCommand { get; }
    public AsyncCommand ShowTranslationTabCommand { get; }
    public AsyncCommand ShowChaptersTabCommand { get; }

    /// <summary>Selects the box editor sidebar surface: while editing it simply shows the box
    /// list; from view mode it enters edit mode on the current page (same as
    /// <see cref="EnterEditModeCommand"/>).</summary>
    public AsyncCommand ShowBoxEditorTabCommand { get; }

    public RelayCommand ToggleTranslationCompareCommand { get; }
    public AsyncCommand MergeSelectedCommand { get; }
    public AsyncCommand ConfirmMergeCommand { get; }
    public AsyncCommand CancelMergeCommand { get; }
    public AsyncCommand DeleteSelectedCommand { get; }
    public AsyncCommand MoveSelectedUpCommand { get; }
    public AsyncCommand MoveSelectedDownCommand { get; }
    public AsyncCommand IndentSelectedCommand { get; }
    public AsyncCommand OutdentSelectedCommand { get; }
    public AsyncCommand ToggleSuppressedCommand { get; }

    public void OnPointerPressed(double x, double y)
    {
        if (SplitSource is null && ActiveTool == PdfWorkspaceTool.Select)
        {
            return;
        }

        if (SplitSource is null && ActiveTool == PdfWorkspaceTool.CreateBox && !IsEditMode)
        {
            return;
        }

        _selectionStartPoint = new Point(x, y);
        SelectionLeft = x;
        SelectionTop = y;
        SelectionWidth = 0;
        SelectionHeight = 0;
        IsDrawing = true;
    }

    public void OnPointerMoved(double x, double y)
    {
        if (!IsDrawing)
        {
            return;
        }

        Point currentPoint = new(x, y);
        SelectionLeft = Math.Min(_selectionStartPoint.X, currentPoint.X);
        SelectionTop = Math.Min(_selectionStartPoint.Y, currentPoint.Y);
        SelectionWidth = Math.Max(_selectionStartPoint.X, currentPoint.X) - SelectionLeft;
        SelectionHeight = Math.Max(_selectionStartPoint.Y, currentPoint.Y) - SelectionTop;
    }

    public void OnPointerReleased(bool additive)
    {
        if (!IsDrawing)
        {
            return;
        }

        IsDrawing = false;
        if (SelectionWidth > 5 && SelectionHeight > 5)
        {
            if (ActiveTool == PdfWorkspaceTool.MarqueeSelect)
            {
                ApplyMarqueeSelection(additive);
                SetActiveTool(PdfWorkspaceTool.Select);
            }
            else
            {
                CreateBBoxFromSelection();
            }
        }

        if (PendingBBox is null)
        {
            SelectionWidth = 0;
            SelectionHeight = 0;
        }
    }

    private void ApplyMarqueeSelection(bool additive)
    {
        if (WidthPixels <= 0 || HeightPixels <= 0)
        {
            return;
        }

        double x = SelectionLeft / WidthPixels;
        double y = SelectionTop / HeightPixels;
        double width = SelectionWidth / WidthPixels;
        double height = SelectionHeight / HeightPixels;
        List<PdfBBoxViewModel> hits = BoundingBoxes.Where(box =>
            (!box.IsLogicalPage ||
             (box.NormalizedX >= x && box.NormalizedY >= y &&
              box.NormalizedX + box.NormalizedWidth <= x + width &&
              box.NormalizedY + box.NormalizedHeight <= y + height)) &&
            box.NormalizedX < x + width && box.NormalizedX + box.NormalizedWidth > x &&
            box.NormalizedY < y + height && box.NormalizedY + box.NormalizedHeight > y).ToList();
        if (additive)
        {
            foreach (PdfBBoxViewModel hit in hits)
            {
                if (!SelectedBoxes.Contains(hit))
                {
                    SelectedBoxes.Add(hit);
                    hit.IsSelected = true;
                }
            }

            if (SelectedBoxes.Count > 0)
            {
                SetPrimaryBox(SelectedBoxes[^1]);
            }
        }
        else
        {
            ApplySelection(hits, false);
        }

        RaiseSelectionFlags();
    }

    private void RaiseSelectionFlags()
    {
        Raise(nameof(IsSingleSelection));
        Raise(nameof(IsMultiSelection));
    }

    private void CreateBBoxFromSelection()
    {
        if (_draftRevisionId is null || _currentPageId is null || WidthPixels <= 0 || HeightPixels <= 0)
        {
            Status = "请先进入编辑模式并加载页面。";
            return;
        }

        double x = Math.Clamp(SelectionLeft / WidthPixels, 0, 1);
        double y = Math.Clamp(SelectionTop / HeightPixels, 0, 1);
        double width = Math.Clamp(SelectionWidth / WidthPixels, 0.0001, 1 - x);
        double height = Math.Clamp(SelectionHeight / HeightPixels, 0.0001, 1 - y);
        if (SplitSource is not null)
        {
            if (SplitFirstBBox is null)
            {
                SplitFirstBBox = new NormalizedBBox(x, y, width, height);
                SplitDraftBoxes.Add(new SplitDraftBoxViewModel(
                    x * WidthPixels, y * HeightPixels, width * WidthPixels, height * HeightPixels, "1"));
            }
            else
            {
                SplitSecondBBox = new NormalizedBBox(x, y, width, height);
                SplitDraftBoxes.Add(new SplitDraftBoxViewModel(
                    x * WidthPixels, y * HeightPixels, width * WidthPixels, height * HeightPixels, "2"));
            }

            Status = SplitStepText;
            return;
        }

        PendingBBox = new NormalizedBBox(x, y, width, height);
        NewBoxText = string.Empty;
        NewBoxType = DocumentBoxType.Text;
        NewHeadingLevel = 1;
        NewCodeLanguage = string.Empty;
        Status = _loadedBoxes.Count == 0
            ? "填写类型和内容后插入第一个根边界框。"
            : "填写类型和内容后插入到边界框列表末尾。";
        OpenNewBoxEditorAsync().Observe(nameof(PdfWorkspaceViewModel), nameof(OpenNewBoxEditorAsync));
    }

    private async Task PersistDraftBoxAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || _draftRevisionId is null || _currentPageId is null)
        {
            return;
        }

        if (PendingBBox is null)
        {
            return;
        }

        DocumentBoxId? after = OrderSiblings(_loadedBoxes.Where(box => box.ParentBoxId is null))
            .LastOrDefault()?.BoxId;
        IPageContentUseCases editor = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        NormalizedBBox bbox = PendingBBox.Value;
        Result<DocumentBox> result;
        if (NewBoxType == DocumentBoxType.LogicalPage)
        {
            if (_loadedBoxes.Any(box => box.ParentBoxId is null && box.BoxType != DocumentBoxType.LogicalPage))
            {
                Status = "普通根边界框不能自动转换为逻辑页；请在草稿中先显式移除或重建直属内容。";
                return;
            }

            result = await editor.InsertLogicalPageAsync(sessionId, after, bbox);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(NewBoxText))
            {
                Status = "新建叶子边界框必须填写有效内容。";
                return;
            }

            InsertLeafCommand command = new(null, after, NewBoxType, null, bbox,
                CreatePayload(NewBoxType, NewBoxText),
                NewBoxType == DocumentBoxType.Title ? NewHeadingLevel : null,
                NewBoxType == DocumentBoxType.Code && !string.IsNullOrWhiteSpace(NewCodeLanguage)
                    ? NewCodeLanguage.Trim()
                    : null);
            result = await editor.DrawAndInsertLeafAsync(sessionId, command);
        }

        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"新增边界框未写入草稿：{result.ErrorMessage}";
            return;
        }

        await RefreshBoxesAsync();
        SelectedBox = BoundingBoxes.FirstOrDefault(box => box.BoxId == result.Value.BoxId);
        ClearPendingBox();
        await RefreshPreviewAsync();
        Status = "已创建边界框；右侧文本保存到页面草稿，提交前不会影响当前版本。";
    }

    private static DocumentBoxPayload CreatePayload(string boxType, string text, DocumentBoxPayload? existing = null)
    {
        return boxType switch
        {
            DocumentBoxType.List => new ListBoxPayload(text),
            DocumentBoxType.Table => new TableBoxPayload(text),
            DocumentBoxType.Code => new CodeBoxPayload(text),
            DocumentBoxType.Equation => new EquationBoxPayload(text),
            DocumentBoxType.Image or DocumentBoxType.Chart => new MediaBoxPayload(
                (existing as MediaBoxPayload)?.AssetId, string.IsNullOrWhiteSpace(text) ? null : text),
            _ => new TextBoxPayload(text)
        };
    }

    /// <summary>
    ///     Page OCR preset resolution: the stored per-library/per-scope selection wins;
    ///     without one the Library-owning Host ensures the implicit default from its own device
    ///     engine configuration. Missing/archived/cross-library stored ids surface an actionable
    ///     error instead of silently picking another preset.
    /// </summary>
    private async Task<OcrPresetId?> ResolveOcrPresetIdAsync(OcrScope scope)
    {
        ILibraryUseCases useCases = await _getUseCases();
        // The use-case entry owns its worker boundary (SQLite + sidecar IO off the dispatcher);
        // only the Status message below is applied on the UI context.
        Result<OcrPresetId> preset =
            await useCases.OcrPresets.ResolvePresetForScopeAsync(MainWindowViewModel.LibraryOcrPresetScope(scope));
        if (preset.IsFailure)
        {
            Status = $"OCR preset 不可用：{preset.ErrorMessage}";
            return null;
        }

        return preset.Value;
    }

    // Issue #43: interactive OCR keeps its modal blocking dialog but never executes business
    // work on the UI dispatcher. Callers capture immutable inputs, services and context
    // generations on the UI thread. A registered thread-pool task begins business work only
    // after the runner supplies its modal context, even if the runner invokes delegates inline.
    // Results are applied here on the UI thread only while the captured context is still current.
    private async Task RunOcrModalAsync<TWork>(
        string title,
        string initialStatus,
        Func<ModalOperationContext, Task<Result<TWork>>> operation,
        Action<Result<TWork>> apply,
        CancellationToken cancellationToken)
    {
        if (_interactiveOcrTask is { IsCompleted: false })
        {
            return;
        }

        // Publish the actual work task before displaying the dialog. Shutdown waits for this
        // task, not for a dialog acknowledgement, even if a native call ignores cancellation.
        TaskCompletionSource<ModalOperationContext> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Result<TWork>> work = Task.Run(async () =>
        {
            ModalOperationContext context = await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            Result<TWork> result = await operation(context).ConfigureAwait(false);
            context.CancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);
        _interactiveOcrTask = work;
        try
        {
            Result<TWork> result = await _main.ModalOperations.RunAsync(
                new ModalOperationOptions(title, initialStatus),
                context =>
                {
                    ready.TrySetResult(context);
                    return work;
                }, cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                apply(result);
            }
        }
        finally
        {
            // A runner that fails before invoking its delegate must not leave a waiting worker.
            ready.TrySetCanceled();
            if (work.IsCompleted && ReferenceEquals(_interactiveOcrTask, work))
            {
                _interactiveOcrTask = null;
            }
        }
    }

    // A late interactive-OCR completion or cancellation must not write into a newer page,
    // library or draft: the captured services instance, library generation, render
    // generation, page and edit session must all still be the live ones.
    private bool IsCurrentOcrApplyContext(HostServices services, int libraryGeneration, int renderGeneration,
        PageId pageId, PageEditSessionId? editSessionId, DocumentTreeRevisionId? draftRevisionId)
    {
        return _main.IsCurrentLibraryContext(services, libraryGeneration) &&
               renderGeneration == _renderGeneration &&
               _currentPageId == pageId &&
               EditSessionId == editSessionId &&
               _draftRevisionId == draftRevisionId;
    }

    private async Task RunPendingOcrPrefillAsync()
    {
        if (PendingBBox is null || _currentPageId is null || string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            Status = "请先框出区域，再运行 OCR 预填。";
            return;
        }

        DocumentInstanceId documentId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        PageId pageId = _currentPageId.Value;
        NormalizedBBox region = PendingBBox.Value;
        int rotationDegrees = (int)ViewportRotationAngle;
        int libraryGeneration = _main.LibraryGeneration;
        int renderGeneration = _renderGeneration;
        PageEditSessionId? editSessionId = EditSessionId;
        DocumentTreeRevisionId? draftRevisionId = _draftRevisionId;
        CancellationToken workspaceToken = _workspaceCancellation.Token;
        HostServices services = await _main.ServicesAsync();
        // The Library-owning Host resolves the preset choice NOW, at capture time (the stored
        // selection wins; without one the Host's own engine configuration is ensured once), and
        // the frozen preset id crosses into the modal — an in-flight settings edit during the
        // modal wait can no longer alter this click. This device's settings never feed the choice;
        // a session that does not deliver the operation fails honestly before the modal opens.
        ILibraryUseCases useCases = await _getUseCases();
        if (!IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId, editSessionId,
                draftRevisionId) || PendingBBox != region)
        {
            return;
        }

        Result<OcrPresetId> preset = await useCases.OcrPresets.ResolvePresetForScopeAsync(
            MainWindowViewModel.LibraryOcrPresetScope(OcrScope.Region), workspaceToken);
        if (!IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId, editSessionId,
                draftRevisionId) || PendingBBox != region)
        {
            return;
        }

        if (preset.IsFailure)
        {
            // The same final status the in-modal resolve failure produced.
            Status = $"局部 OCR 预填失败：OCR preset 不可用：{preset.ErrorMessage}";
            return;
        }

        await RunOcrModalAsync("局部 OCR 预填", "正在识别所选区域...",
            async context =>
            {
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                    context.CancellationToken, workspaceToken);
                return await services.Ocr.RecognizeRegionCandidateAsync(
                    documentId, preset.Value, pageId, region, linked.Token, rotationDegrees);
            },
            result =>
            {
                if (!IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId,
                        editSessionId, draftRevisionId) || PendingBBox != region)
                {
                    return;
                }

                if (result.IsFailure)
                {
                    Status = $"局部 OCR 预填失败：{result.ErrorMessage}";
                    return;
                }

                OcrRegionCandidate candidate = result.Value;
                NewBoxType = candidate.BoxType;
                NewBoxText = PayloadTextFor(new DocumentBox(
                    _draftRevisionId ?? _currentRevisionId ?? DocumentTreeRevisionId.New(),
                    DocumentBoxId.New(),
                    documentId,
                    candidate.PageId,
                    null,
                    null,
                    candidate.BoxType,
                    null,
                    candidate.BBox,
                    candidate.Payload,
                    candidate.HeadingLevel,
                    null,
                    candidate.Confidence,
                    false)) ?? string.Empty;
                if (candidate.HeadingLevel is { } level)
                {
                    NewHeadingLevel = level;
                }

                Status = "OCR 预填完成；确认或修改内容后插入草稿。";
            }, workspaceToken);
    }

    private async Task SplitSelectedAsync()
    {
        if (EditSessionId is null || SelectedBox is null || SelectedBox.IsLogicalPage)
        {
            Status = "请选择一个叶子边界框后再拆分。";
            return;
        }

        DocumentBox? original = _loadedBoxes.FirstOrDefault(box => box.BoxId == SelectedBox.BoxId);
        if (original is null)
        {
            Status = "选中的边界框已不在当前草稿中。";
            return;
        }

        string text = SelectedBox.Text ?? string.Empty;
        string[] parts = text.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.None);
        SplitSource = original;
        SplitFirstText = parts.Length > 1 ? parts[0] : text[..(text.Length / 2)];
        SplitSecondText = parts.Length > 1 ? string.Join("\n\n", parts.Skip(1)) : text[(text.Length / 2)..];
        Status = SplitStepText;
        await Task.CompletedTask;
    }

    private async Task ConfirmSplitAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || SplitSource is null || SplitFirstBBox is null || SplitSecondBBox is null ||
            string.IsNullOrWhiteSpace(SplitFirstText) || string.IsNullOrWhiteSpace(SplitSecondText))
        {
            Status = "必须先框出两个替代区域，并分别填写非空内容。";
            return;
        }

        IPageContentUseCases content = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        SplitLeafCommand command = new(SplitSource.BoxId, SplitFirstBBox.Value,
            CreatePayload(SplitSource.BoxType, SplitFirstText, SplitSource.Payload), SplitSecondBBox.Value,
            CreatePayload(SplitSource.BoxType, SplitSecondText, SplitSource.Payload));
        Result<IReadOnlyList<DocumentBox>> result =
            await content.SplitLeafAsync(sessionId, command);
        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"拆分边界框失败：{result.ErrorMessage}";
            return;
        }

        ClearSplit();
        await RefreshBoxesAsync();
        Status = "边界框已原子拆分为两个带区域的叶子边界框，并写入页面草稿。";
    }

    private async Task RunLocalOcrAsync()
    {
        if (_currentPageId is null || string.IsNullOrWhiteSpace(Item.DocumentInstanceId) || SelectedBox is null)
        {
            Status = "请先选择叶子边界框并加载页面。";
            return;
        }

        DocumentBox? source = _loadedBoxes.FirstOrDefault(box => box.BoxId == SelectedBox.BoxId);
        if (source is null || source.BoxType == DocumentBoxType.LogicalPage)
        {
            Status = "局部 OCR 只能作用于叶子边界框。";
            return;
        }

        DocumentInstanceId documentId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        PageId pageId = _currentPageId.Value;
        DocumentBox targetBox = source;
        int rotationDegrees = (int)ViewportRotationAngle;
        int libraryGeneration = _main.LibraryGeneration;
        int renderGeneration = _renderGeneration;
        PageEditSessionId? editSessionId = EditSessionId;
        DocumentTreeRevisionId? draftRevisionId = _draftRevisionId;
        CancellationToken workspaceToken = _workspaceCancellation.Token;
        HostServices services = await _main.ServicesAsync();
        // The Library-owning Host resolves the preset choice NOW, at capture time (the stored
        // selection wins; without one the Host's own engine configuration is ensured once), and
        // the frozen preset id crosses into the modal — an in-flight settings edit during the
        // modal wait can no longer alter this click. This device's settings never feed the choice;
        // a session that does not deliver the operation fails honestly before the modal opens.
        ILibraryUseCases useCases = await _getUseCases();
        if (!IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId, editSessionId,
                draftRevisionId))
        {
            return;
        }

        Result<OcrPresetId> preset = await useCases.OcrPresets.ResolvePresetForScopeAsync(
            MainWindowViewModel.LibraryOcrPresetScope(OcrScope.Region), workspaceToken);
        if (!IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId, editSessionId,
                draftRevisionId))
        {
            return;
        }

        if (preset.IsFailure)
        {
            // The same final status the in-modal resolve failure produced.
            Status = $"局部 OCR 失败：OCR preset 不可用：{preset.ErrorMessage}";
            return;
        }

        await RunOcrModalAsync("局部 OCR", "正在识别所选边界框区域...",
            async context =>
            {
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                    context.CancellationToken, workspaceToken);
                return await services.Ocr.RecognizeRegionCandidateAsync(
                    documentId, preset.Value, pageId, targetBox.BBox, linked.Token, rotationDegrees);
            },
            result =>
            {
                if (!IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId,
                        editSessionId, draftRevisionId))
                {
                    return;
                }

                if (result.IsFailure)
                {
                    Status = $"局部 OCR 失败：{result.ErrorMessage}";
                    return;
                }

                OcrRegionCandidate candidate = result.Value;
                LocalOcrCandidate = candidate;
                _localOcrTargetBoxId = targetBox.BoxId;
                LocalOcrSourceText = PayloadTextFor(targetBox) ?? string.Empty;
                CandidateBoxes.Clear();
                CandidateBoxes.Add(new PdfBBoxViewModel(_main, this, new DocumentBox(
                    _draftRevisionId ?? _currentRevisionId ?? DocumentTreeRevisionId.New(),
                    DocumentBoxId.New(),
                    documentId,
                    candidate.PageId,
                    null,
                    null,
                    candidate.BoxType,
                    null,
                    candidate.BBox,
                    candidate.Payload,
                    candidate.HeadingLevel,
                    null,
                    candidate.Confidence,
                    false), WidthPixels, HeightPixels, true));

                Status = "局部 OCR 候选结果已生成；这是一个短生命周期的完整内容差异，不会写入识别记录或工作版本。";
            }, workspaceToken);
        if (IsCurrentOcrApplyContext(services, libraryGeneration, renderGeneration, pageId, editSessionId,
                draftRevisionId) && LocalOcrCandidate is not null && _localOcrTargetBoxId is { } targetId &&
            BoundingBoxes.FirstOrDefault(box => box.BoxId == targetId) is { } target)
        {
            await OpenBoxEditorAsync(target);
        }
    }

    private async Task AcceptLocalOcrAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || _localOcrTargetBoxId is null || LocalOcrCandidate is null)
        {
            Status = "请先运行局部 OCR 并选择目标叶子边界框。";
            return;
        }

        DocumentBox? target = _loadedBoxes.FirstOrDefault(box => box.BoxId == _localOcrTargetBoxId.Value);
        if (target is null)
        {
            Status = "候选结果与目标边界框无法匹配。";
            return;
        }

        IPageContentUseCases content = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        LocalOcrCandidate candidate = new(LocalOcrCandidate.BoxType, LocalOcrCandidate.Payload,
            LocalOcrCandidate.HeadingLevel);
        Result result = await content.AcceptLocalOcrCandidateAsync(
            sessionId, target.BoxId, candidate);
        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"接受局部 OCR 候选结果失败：{result.ErrorMessage}";
            return;
        }

        ClearLocalOcrCandidate();
        await RefreshBoxesAsync();
        Status = "局部 OCR 候选结果已接受并写入页面草稿。";
    }

    private void ClearLocalOcrCandidate()
    {
        CandidateBoxes.Clear();
        LocalOcrCandidate = null;
        _localOcrTargetBoxId = null;
        LocalOcrSourceText = string.Empty;
    }

    private Task RunLogicalPageOcrAsync()
    {
        return RunPageEditOcrAsync(true);
    }

    internal async Task RunDocumentOcrAsync(DocumentOcrPageRange? pageRange = null)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (!TryGetDocumentInstanceId(out DocumentInstanceId documentId))
        {
            Status = "该题录没有可识别的文档实例。";
            return;
        }

        int generation = _renderGeneration;
        int libraryGeneration = _main.LibraryGeneration;
        CancellationToken token = _workspaceCancellation.Token;
        ILibraryUseCases useCases = await _getUseCases();
        if (IsStaleGeneration(generation) || libraryGeneration != _main.LibraryGeneration)
        {
            return;
        }

        ILibraryOcrQueueUseCases queue = useCases.OcrQueue;
        _main.OcrQueue.ObserveQueue(queue);
        Result<DocumentOcrEnqueueResult> queued = await queue.EnqueueDocumentOcrAsync(
            new DocumentOcrEnqueueRequest(documentId, PageRange: pageRange), token);
        if (IsStaleGeneration(generation) || libraryGeneration != _main.LibraryGeneration)
        {
            return;
        }

        if (queued.IsFailure)
        {
            Status = $"文档级 OCR 入队失败：{queued.ErrorMessage}";
            return;
        }

        Status = $"文档级 OCR 已加入后台队列：{queued.Value.TaskId}";
        Item.OcrStatus = Status;
        _main.Report(Status);
        await _main.OcrQueue.RefreshAsync();
    }

    private Task RunCurrentPageOcrAsync()
    {
        return BeginCurrentPageOcrAsync();
    }

    private async Task BeginCurrentPageOcrAsync()
    {
        int rotationDegrees = (int)ViewportRotationAngle;
        if (IsBusy || _editTransitionInProgress)
        {
            return;
        }

        if (!IsEditMode)
        {
            await EnterEditModeAsync();
        }

        if (IsEditMode)
        {
            await RunPageEditOcrAsync(false, rotationDegrees);
        }
    }

    private IPageContentUseCases? _editContent;
    private HostServices? _editServices;
    private HostServices? _documentServices;
    private CancellationTokenSource _workspaceCancellation = new();
    private Task? _interactiveOcrTask;
    private Task? _pageEditOcrTask;

    private Task RunPageEditOcrAsync(bool requireLogicalPages, int? rotationDegrees = null)
    {
        if (_pageEditOcrTask is { IsCompleted: false })
        {
            return _pageEditOcrTask;
        }

        return _pageEditOcrTask = RunPageEditOcrCoreAsync(requireLogicalPages,
            rotationDegrees ?? (int)ViewportRotationAngle);
    }

    private async Task RunPageEditOcrCoreAsync(bool requireLogicalPages, int rotationDegrees)
    {
        if (!IsEditMode || EditSessionId is not { } sessionId || _draftRevisionId is null || _currentPageId is null)
        {
            Status = "请先进入当前页面的编辑模式。";
            return;
        }

        if (requireLogicalPages && _loadedBoxes.All(box => box.BoxType != DocumentBoxType.LogicalPage))
        {
            Status = "当前页面草稿没有逻辑页；请使用整页 OCR。";
            return;
        }

        OcrPresetId? presetId = await ResolveOcrPresetIdAsync(OcrScope.Page);
        if (presetId is null)
        {
            return;
        }

        HostServices services = _editServices ?? await _main.ServicesAsync();
        int libraryGeneration = _main.LibraryGeneration;
        int renderGeneration = _renderGeneration;
        CancellationToken workspaceToken = _workspaceCancellation.Token;
        Result<PhysicalPageOcrResult> result = await _main.ModalOperations.RunAsync(
            new ModalOperationOptions("本页 OCR", "正在识别当前页面草稿...", true),
            async context =>
            {
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                    context.CancellationToken, workspaceToken);
                return await services.LogicalPageOcr.RunPageEditAsync(
                    presetId.Value, sessionId, linked.Token, rotationDegrees);
            });
        if (!_main.IsCurrentLibraryContext(services, libraryGeneration) || renderGeneration != _renderGeneration ||
            EditSessionId != sessionId)
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"本页 OCR 失败：{result.ErrorMessage}";
            return;
        }

        if (_draftRevisionId == result.Value.WorkingTreeRevisionId)
        {
            ClearPendingBox();
            ClearSplit();
            ClearMerge();
            ClearLocalOcrCandidate();
            await RefreshBoxesAsync();
            if (renderGeneration != _renderGeneration || EditSessionId != sessionId)
            {
                return;
            }

            Status = result.Value.UsedLogicalPages
                ? $"本页 OCR 已按 {result.Value.RunIds.Count} 个逻辑页更新页面草稿；保存后生效。"
                : "本页整页 OCR 已更新页面草稿；保存后生效。";
        }
    }

    private static async Task<Result<LogicalDocumentOcrPagePlan>> CreatePageOcrPlanAsync(
        HostServices services,
        DocumentInstanceId documentId,
        PageId pageId)
    {
        Result<DocumentTreeRevision>
            revision = await services.DocumentTrees.GetCurrentRevisionAsync(documentId, pageId);
        if (revision.IsFailure)
        {
            return Result<LogicalDocumentOcrPagePlan>.Failure(revision.ErrorCode!, revision.ErrorMessage!);
        }

        Result<IReadOnlyList<DocumentBox>> boxes =
            await services.DocumentTrees.ListBoxesAsync(revision.Value.TreeRevisionId);
        if (boxes.IsFailure)
        {
            return Result<LogicalDocumentOcrPagePlan>.Failure(boxes.ErrorCode!, boxes.ErrorMessage!);
        }

        DocumentBox[] logicalPages = boxes.Value.Where(box => box.BoxType == DocumentBoxType.LogicalPage).ToArray();
        return Result<LogicalDocumentOcrPagePlan>.Success(new LogicalDocumentOcrPagePlan(pageId,
            OrderSiblings(logicalPages).Select(box => new LogicalPageOcrTarget(box.BoxId, box.BBox)).ToArray()));
    }

    private void ClearSplit()
    {
        SplitSource = null;
        SplitFirstBBox = null;
        SplitSecondBBox = null;
        SplitDraftBoxes.Clear();
        SplitFirstText = string.Empty;
        SplitSecondText = string.Empty;
    }

    private async Task MergeSelectedAsync()
    {
        if (EditSessionId is null)
        {
            Status = "请先进入编辑模式，再合并边界框。";
            return;
        }

        if (SelectedBoxes.Count < 2)
        {
            Status = "请框选或按住 Ctrl 点选至少两个相邻的叶子边界框后再合并。";
            return;
        }

        DocumentBox[] selected = SelectedBoxes
            .Select(view => _loadedBoxes.FirstOrDefault(box => box.BoxId == view.BoxId))
            .Where(box => box is not null)
            .Cast<DocumentBox>()
            .ToArray();
        DocumentBoxId? parent = selected.Length > 0 ? selected[0].ParentBoxId : null;
        bool valid = selected.Length == SelectedBoxes.Count &&
                     selected.All(box => box.ParentBoxId == parent) &&
                     selected.All(box => !_loadedBoxes.Any(child => child.ParentBoxId == box.BoxId));
        DocumentBox[] mergeBoxes = [];
        if (valid)
        {
            List<DocumentBox> ordered = OrderSiblings(_loadedBoxes.Where(box => box.ParentBoxId == parent)).ToList();
            HashSet<DocumentBoxId> selectedIds = selected.Select(box => box.BoxId).ToHashSet();
            mergeBoxes = ordered.Where(box => selectedIds.Contains(box.BoxId)).ToArray();
            int start = ordered.FindIndex(box => box.BoxId == mergeBoxes[0].BoxId);
            bool contiguous = start >= 0 && ordered.Skip(start).Take(mergeBoxes.Length)
                .Select(box => box.BoxId).SequenceEqual(mergeBoxes.Select(box => box.BoxId));
            valid = mergeBoxes.Length >= 2 && contiguous &&
                    mergeBoxes.All(box =>
                        box.BoxType == mergeBoxes[0].BoxType && box.HeadingLevel == mergeBoxes[0].HeadingLevel);
        }

        if (!valid)
        {
            Status = "合并需要同一父级下、阅读顺序连续且类型相同的叶子边界框。";
            return;
        }

        PendingMergeBoxes = mergeBoxes;
        MergeText = string.Join("\n\n", mergeBoxes.Select(PayloadTextFor)
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        Status = "请检查并编辑合并结果内容，然后显式确认。";
        await Task.CompletedTask;
    }

    private async Task ConfirmMergeAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || PendingMergeBoxes.Length < 2 || string.IsNullOrWhiteSpace(MergeText))
        {
            Status = "合并结果必须提供非空内容。";
            return;
        }

        DocumentBox selected = PendingMergeBoxes[0];
        IPageContentUseCases content = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        MergeLeavesCommand command = new(PendingMergeBoxes.Select(box => box.BoxId).ToArray(), CreatePayload(
            selected.BoxType, MergeText,
            selected.Payload));
        Result<DocumentBox> result =
            await content.MergeLeavesAsync(sessionId, command);
        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"合并边界框失败：{result.ErrorMessage}";
            return;
        }

        ClearMerge();
        await RefreshBoxesAsync();
        Status = "相邻边界框已合并到页面草稿。";
    }

    private void ClearMerge()
    {
        PendingMergeBoxes = [];
        MergeText = string.Empty;
    }

    private async Task DeleteSelectedAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (!IsEditMode || EditSessionId is not { } sessionId)
        {
            return;
        }

        HashSet<DocumentBoxId> selectedIds = SelectedBoxes.Select(box => box.BoxId).ToHashSet();
        PdfBBoxViewModel[] targets = SelectedBoxes
            .Where(box => box.ParentBoxId is not { } parent || !selectedIds.Contains(parent)).ToArray();
        if (targets.Length == 0)
        {
            Status = "请先选择要删除的边界框。";
            return;
        }

        IPageContentUseCases editor = await PageContentAsync();
        DocumentBoxId[] boxIds = targets.Select(target => target.BoxId).ToArray();
        Result deleted = await Task.Run(async () =>
        {
            foreach (DocumentBoxId boxId in boxIds)
            {
                Result result = await editor.DeleteBoxAsync(sessionId, boxId);
                if (result.IsFailure)
                {
                    return result;
                }
            }

            return Result.Success();
        });
        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        if (deleted.IsFailure)
        {
            await RefreshBoxesAsync();
            Status = $"删除边界框失败：{deleted.ErrorMessage}";
            return;
        }

        await RefreshBoxesAsync();
        Status = "选中边界框及其子级已从页面草稿删除；提交后才会生成新版本。";
    }

    private async Task ToggleSelectedSuppressedAsync()
    {
        PdfBBoxViewModel[] targets = SelectedBoxes.ToArray();
        if (targets.Length == 0)
        {
            Status = "请先选择要排除/纳入的边界框。";
            return;
        }

        foreach (PdfBBoxViewModel target in targets)
        {
            await target.ToggleSuppressedAsync();
        }

        if (targets.Length > 1)
        {
            Status = $"已切换 {targets.Length} 个边界框的文档流状态。";
        }
    }

    private async Task MoveSelectedAsync(bool down)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || SelectedBoxes.Count == 0)
        {
            Status = "请先选择要移动的边界框。";
            return;
        }

        PageEditSessionId sessionId = EditSessionId.Value;
        HashSet<DocumentBoxId> selectedIds = SelectedBoxes.Select(box => box.BoxId).ToHashSet();
        List<DocumentBoxId?> parents = _loadedBoxes
            .Where(box => selectedIds.Contains(box.BoxId))
            .Select(box => box.ParentBoxId)
            .Distinct()
            .ToList();
        if (parents.Count == 0)
        {
            return;
        }

        bool moved = false;
        foreach (DocumentBoxId? parent in parents)
        {
            moved |= await MoveSiblingGroupAsync(sessionId, parent, selectedIds, down);
        }

        if (!moved)
        {
            Status = "边界框已在该父级的边界位置。";
            return;
        }

        await RefreshBoxesAsync();
        Status = "边界框顺序已写入页面草稿。";
    }

    // Moves every selected sibling within one parent one step up/down as a block:
    // each contiguous run of selected boxes swaps with the unselected box next to it.
    private async Task<bool> MoveSiblingGroupAsync(
        PageEditSessionId sessionId,
        DocumentBoxId? parentId,
        HashSet<DocumentBoxId> selectedIds,
        bool down)
    {
        List<DocumentBox> ordered = OrderSiblings(_loadedBoxes.Where(box => box.ParentBoxId == parentId)).ToList();
        List<DocumentBox> desired = [.. ordered];
        for (int i = 0; i < desired.Count;)
        {
            if (!selectedIds.Contains(desired[i].BoxId))
            {
                i++;
                continue;
            }

            int runStart = i;
            while (i < desired.Count && selectedIds.Contains(desired[i].BoxId))
            {
                i++;
            }

            int runEnd = i;
            int swapIndex = down ? runEnd : runStart - 1;
            if (swapIndex < 0 || swapIndex >= desired.Count)
            {
                continue;
            }

            DocumentBox other = desired[swapIndex];
            desired.RemoveAt(swapIndex);
            desired.Insert(down ? runStart : runEnd - 1, other);
            if (down)
            {
                i = runEnd + 1;
            }
        }

        // Apply only the moves needed to reach the desired order, top to bottom,
        // so each box is anchored after a predecessor that is already in place.
        bool moved = false;
        List<DocumentBox> current = [.. ordered];
        for (int position = 0; position < desired.Count; position++)
        {
            DocumentBox box = desired[position];
            DocumentBoxId? after = position > 0 ? desired[position - 1].BoxId : null;
            int currentIndex = current.FindIndex(candidate => candidate.BoxId == box.BoxId);
            DocumentBoxId? currentPredecessor = currentIndex > 0 ? current[currentIndex - 1].BoxId : null;
            if (Equals(currentPredecessor, after))
            {
                continue;
            }

            IPageContentUseCases content = await PageContentAsync();
            MoveBoxCommand command = new(box.BoxId, parentId, after);
            Result result = await content.MoveBoxAsync(sessionId, command);
            if (!IsCurrentManualEdit(sessionId))
            {
                return moved;
            }

            if (result.IsFailure)
            {
                Status = $"移动边界框失败：{result.ErrorMessage}";
                return moved;
            }

            current.RemoveAt(currentIndex);
            current.Insert(after is null ? 0 : current.FindIndex(candidate => candidate.BoxId == after) + 1, box);
            moved = true;
        }

        return moved;
    }

    internal async Task MoveBoxToAsync(PdfBBoxViewModel movingView, PdfBBoxViewModel targetView, bool insertBefore)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || movingView.BoxId == targetView.BoxId)
        {
            return;
        }

        // Dragging a box that belongs to a multi-selection moves the whole selection,
        // keeping the selection's reading order.
        List<PdfBBoxViewModel> movingViews = SelectedBoxes.Count > 1 && SelectedBoxes.Contains(movingView)
            ? SelectedBoxes.OrderBy(view => BoundingBoxes.IndexOf(view)).ToList()
            : [movingView];
        if (movingViews.Any(view => view.BoxId == targetView.BoxId))
        {
            return;
        }

        DocumentBox? target = _loadedBoxes.FirstOrDefault(box => box.BoxId == targetView.BoxId);
        if (target is null)
        {
            return;
        }

        DocumentBoxId? parent;
        DocumentBoxId? after;
        if (!insertBefore && target.BoxType == DocumentBoxType.LogicalPage)
        {
            parent = target.BoxId;
            after = LastSiblingForParent(target.BoxId)?.BoxId;
        }
        else
        {
            parent = target.ParentBoxId;
            if (insertBefore)
            {
                List<DocumentBox> siblings = OrderSiblings(
                    _loadedBoxes.Where(box => box.ParentBoxId == target.ParentBoxId)).ToList();
                int targetIndex = siblings.FindIndex(box => box.BoxId == target.BoxId);
                after = targetIndex > 0 ? siblings[targetIndex - 1].BoxId : null;
            }
            else
            {
                after = target.BoxId;
            }
        }

        IPageContentUseCases editor = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        foreach (PdfBBoxViewModel view in movingViews)
        {
            DocumentBox? moving = _loadedBoxes.FirstOrDefault(box => box.BoxId == view.BoxId);
            if (moving is null)
            {
                continue;
            }

            MoveBoxCommand command = new(moving.BoxId, parent, after);
            Result result = await editor.MoveBoxAsync(sessionId, command);
            if (!IsCurrentManualEdit(sessionId))
            {
                return;
            }

            if (result.IsFailure)
            {
                Status = $"拖放移动失败：{result.ErrorMessage}";
                return;
            }

            after = moving.BoxId;
        }

        await RefreshBoxesAsync();
        Status = movingViews.Count > 1
            ? "选中边界框已通过拖放移动到页面草稿。"
            : "边界框已通过拖放移动到页面草稿。";
    }

    internal async Task OpenBoxEditorAsync(PdfBBoxViewModel box)
    {
        if (box.IsLogicalPage)
        {
            return;
        }

        await _main.Dialogs.ShowDialogAsync(box);
    }

    private List<DocumentBox> OrderedSelectedLoadedBoxes()
    {
        HashSet<DocumentBoxId> selectedIds = SelectedBoxes.Select(box => box.BoxId).ToHashSet();
        return OrderedTree(_loadedBoxes)
            .Select(item => item.Box)
            .Where(box => selectedIds.Contains(box.BoxId))
            .ToList();
    }

    // Level changes require a single-level selection: multi-select either reorders within one
    // parent (move up/down, drag) or changes level as a whole group, never both at once.
    private async Task IndentSelectedAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || SelectedBoxes.Count == 0)
        {
            Status = "请先选择要移入的边界框。";
            return;
        }

        List<DocumentBox> selected = OrderedSelectedLoadedBoxes();
        if (selected.Count == 0)
        {
            return;
        }

        DocumentBoxId? parent = selected[0].ParentBoxId;
        if (selected.Any(box => box.ParentBoxId != parent))
        {
            Status = "多选移入/移出要求选区在同一父级下。";
            return;
        }

        if (selected.Any(box => box.BoxType == DocumentBoxType.LogicalPage))
        {
            Status = "逻辑页不能移入其他边界框。";
            return;
        }

        HashSet<DocumentBoxId> selectedIds = selected.Select(box => box.BoxId).ToHashSet();
        List<DocumentBox> siblings = OrderSiblings(_loadedBoxes.Where(box => box.ParentBoxId == parent)).ToList();
        int firstIndex = siblings.FindIndex(box => selectedIds.Contains(box.BoxId));
        DocumentBox? newParent = null;
        for (int i = firstIndex - 1; i >= 0; i--)
        {
            if (!selectedIds.Contains(siblings[i].BoxId))
            {
                newParent = siblings[i];
                break;
            }
        }

        if (newParent is null)
        {
            Status = "上方没有可作为父级的兄弟边界框。";
            return;
        }

        IPageContentUseCases editor = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        DocumentBoxId? after = LastSiblingForParent(newParent.BoxId)?.BoxId;
        foreach (DocumentBox box in selected)
        {
            MoveBoxCommand command = new(box.BoxId, newParent.BoxId, after);
            Result result = await editor.MoveBoxAsync(sessionId, command);
            if (!IsCurrentManualEdit(sessionId))
            {
                return;
            }

            if (result.IsFailure)
            {
                Status = $"移入边界框失败：{result.ErrorMessage}";
                return;
            }

            after = box.BoxId;
        }

        await RefreshBoxesAsync();
        Status = "选中边界框已移入上方兄弟框。";
    }

    private async Task OutdentSelectedAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null || SelectedBoxes.Count == 0)
        {
            Status = "请先选择要移出的边界框。";
            return;
        }

        List<DocumentBox> selected = OrderedSelectedLoadedBoxes();
        if (selected.Count == 0)
        {
            return;
        }

        DocumentBoxId? parent = selected[0].ParentBoxId;
        if (selected.Any(box => box.ParentBoxId != parent))
        {
            Status = "多选移入/移出要求选区在同一父级下。";
            return;
        }

        if (parent is null)
        {
            Status = "选中的边界框已在顶层，无法移出。";
            return;
        }

        DocumentBox? parentBox = _loadedBoxes.FirstOrDefault(box => box.BoxId == parent.Value);
        if (parentBox is null)
        {
            return;
        }

        IPageContentUseCases editor = await PageContentAsync();
        PageEditSessionId sessionId = EditSessionId.Value;
        DocumentBoxId? after = parent.Value;
        foreach (DocumentBox box in selected)
        {
            MoveBoxCommand command = new(box.BoxId, parentBox.ParentBoxId, after);
            Result result = await editor.MoveBoxAsync(sessionId, command);
            if (!IsCurrentManualEdit(sessionId))
            {
                return;
            }

            if (result.IsFailure)
            {
                Status = $"移出边界框失败：{result.ErrorMessage}";
                return;
            }

            after = box.BoxId;
        }

        await RefreshBoxesAsync();
        Status = "选中边界框已移出到上一级。";
    }

    private async Task OpenNewBoxEditorAsync()
    {
        await _main.Dialogs.ShowDialogAsync(this);
    }

    private static IEnumerable<DocumentBox> OrderSiblings(IEnumerable<DocumentBox> boxes)
    {
        DocumentBox[] values = boxes.ToArray();
        Dictionary<DocumentBoxId, DocumentBox> byId = values.ToDictionary(box => box.BoxId);
        HashSet<DocumentBoxId> referenced = values.Where(box => box.NextSiblingBoxId is not null)
            .Select(box => box.NextSiblingBoxId!.Value).ToHashSet();
        DocumentBox? current = values.FirstOrDefault(box => !referenced.Contains(box.BoxId));
        HashSet<DocumentBoxId> visited = [];
        while (current is not null && visited.Add(current.BoxId))
        {
            yield return current;
            current = current.NextSiblingBoxId is { } next && byId.TryGetValue(next, out DocumentBox? following)
                ? following
                : null;
        }
    }

    private string? PayloadTextFor(DocumentBox box)
    {
        return box.Payload switch
        {
            TextBoxPayload value => value.Markdown,
            ListBoxPayload value => value.Markdown,
            TableBoxPayload value => value.Markdown,
            AlgorithmBoxPayload algorithm => algorithm.Markdown,
            EquationBoxPayload value => value.Latex,
            CodeBoxPayload value => value.Code,
            MediaBoxPayload value => value.Description,
            _ => null
        };
    }

    private void ClearPendingBox()
    {
        PendingBBox = null;
        NewBoxText = string.Empty;
        SelectionWidth = 0;
        SelectionHeight = 0;
    }

    public void RemoveBBox(PdfBBoxViewModel bbox)
    {
        BoundingBoxes.Remove(bbox);
        SelectedBoxes.Remove(bbox);
        bbox.IsSelected = false;
        foreach (MarkdownPreviewBlockViewModel block in PreviewBlocks.Where(block => block.BoxId == bbox.BoxId)
                     .ToArray())
        {
            PreviewBlocks.Remove(block);
        }

        if (_selectedBox == bbox)
        {
            SetPrimaryBox(null);
        }
    }

    public async Task LoadAsync()
    {
        PageIndex = 0;
        _lastNavigationDirection = 0;
        _renderGeneration++;
        DocumentInstanceId? documentId = TryGetDocumentInstanceId(out DocumentInstanceId openedId)
            ? openedId
            : null;
        if (_loadedDocumentInstanceId != documentId)
        {
            _pages = [];
        }

        _loadedDocumentInstanceId = documentId;
        PushPluginViewPageUri();
        await RenderCurrentPageAsync();
        if (_documentServices is not null)
        {
            await EnsureChapterMapLoadedAsync();
            await RefreshPluginSidebarViewsAsync();
        }
    }

    public void Clear()
    {
        ResetBookSearchState();
        _prefetchSubject.OnNext(default);
        ExitBookReading();
        Image?.Dispose();
        Image = null;
        PageIndex = 0;
        PageCount = 0;
        WidthPixels = 0;
        HeightPixels = 0;
        _renderGeneration++;
        IsBusy = false;
        IsEditMode = false;
        IsViewingHistoricalRevision = false;
        IsSidebarOpen = false;
        SetActiveTool(PdfWorkspaceTool.Select);
        BoundingBoxes.Clear();
        TreeBoxes.Clear();
        PageRevisions.Clear();
        OverlapMarkers.Clear();
        ContinuationLinks.Clear();
        CrossPageContinuationMarkers.Clear();
        _crossPageContinuationSources.Clear();
        _pages = [];
        _currentPageId = null;
        _pendingRotations.Clear();
        ViewportRotationAngle = 0;
        PreviewBlocks.Clear();
        ResetTranslationState();
        ReadingScene = null;
        SelectedBox = null;
        _currentRevisionId = null;
        _draftRevisionId = null;
        _editBaseline = null;
        DraftContentDiffers = false;
        EditSessionId = null;
        _editServices = null;
        _editContent = null;
        _loadedBoxes = [];
        _collapsedBoxIds.Clear();
        ClearSplit();
        ClearPendingBox();
        ClearLocalOcrCandidate();
        ClearSourceValidation();
        // Invalidate any in-flight chapter-map load so a late response can never populate the
        // cleared workspace, and drop the revision subscription (recreated on next load).
        _chapterMapGeneration++;
        ChapterEditor.Reset();
        ChapterNodes.Clear();
        SelectedChapterNode = null;
        HasChapterMap = false;
        HasNoChapters = true;
        ChapterMapStatusText = string.Empty;
        _chapterMapSubscription?.Dispose();
        _chapterMapSubscription = null;
        _chapterMapRevisions = null;
        _loadedDocumentInstanceId = null;
        DeactivatePluginView();
        PushPluginViewPageUri();
        Status = "选择题录后可预览 PDF。";
    }

    public async Task<bool> ClearAsync()
    {
        await StopAsync();
        if (!await DiscardDraftAsync())
        {
            _workspaceCancellation.Dispose();
            _workspaceCancellation = new CancellationTokenSource();
            _operations = new AsyncOperationLifetime();
            ChapterEditor.ResumeAfterFailedClose();
            return false;
        }

        Clear();
        return true;
    }

    // Shutdown leaves manual drafts for the next exclusive Host's startup recovery.
    public async Task StopAsync()
    {
        ResetBookSearchState();
        _renderGeneration++;
        _chapterMapGeneration++;
        _workspaceCancellation.Cancel();
        _prefetchSubject.OnNext(default);
        ExitBookReading();
        if (_interactiveOcrTask is { } interactiveOcr)
        {
            try
            {
                await interactiveOcr;
            }
            catch (OperationCanceledException) when (_workspaceCancellation.IsCancellationRequested)
            {
            }
        }

        if (_pageEditOcrTask is not null)
        {
            try
            {
                await _pageEditOcrTask;
            }
            catch (OperationCanceledException) when (_workspaceCancellation.IsCancellationRequested)
            {
            }
        }

        await ChapterEditor.DrainAsync();
        await _operations.DisposeAsync();
        await ReleaseDocumentSessionAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_prefetchSubject.IsDisposed)
        {
            _operations.Dispose();
            Clear();
            _prefetchSubject.Dispose();
            _bookReadingSubject.Dispose();
            _workspaceCancellation.Cancel();
            _workspaceCancellation.Dispose();
            _bookReadingInitialWindowPending = false;
            _chapterMapSubscription?.Dispose();
            _chapterMapSubscription = null;
            _chapterMapRevisions = null;
        }

        base.Dispose(disposing);
    }

    private async Task PreviousPageAsync()
    {
        if (PageIndex <= 0)
        {
            return;
        }

        await GoToPageIndexAsync(PageIndex - 1);
    }

    private async Task NextPageAsync()
    {
        if (PageCount <= 0 || PageIndex >= PageCount - 1)
        {
            return;
        }

        await GoToPageIndexAsync(PageIndex + 1);
    }

    internal async Task GoToPageAsync(int pageNumber)
    {
        if (PageCount <= 0)
        {
            return;
        }

        int target = Math.Clamp(pageNumber - 1, 0, PageCount - 1);
        if (target == PageIndex)
        {
            Raise(nameof(PageNumberText));
            return;
        }

        await GoToPageIndexAsync(target);
    }

    /// <summary>
    /// Zero-based page jump shared by the toolbar, page-number box, chapter navigation, search
    /// results and continuation jumps. While editing it first resolves the current draft
    /// (prompting only when actual edits exist), then re-opens an edit session on the
    /// destination page so navigation keeps the user editing.
    /// </summary>
    private async Task GoToPageIndexAsync(int targetIndex)
    {
        if (_editTransitionInProgress)
        {
            Raise(nameof(PageNumberText));
            return;
        }

        bool keepEditing = IsEditMode;
        _editTransitionInProgress = keepEditing;
        try
        {
            if (keepEditing && !await ConfirmLeavingEditedPageAsync())
            {
                Raise(nameof(PageNumberText));
                return;
            }

            _lastNavigationDirection =
                targetIndex > PageIndex ? 1 : targetIndex < PageIndex ? -1 : _lastNavigationDirection;
            PageIndex = targetIndex;
            await RenderCurrentPageAsync();
            if (keepEditing && PageIndex == targetIndex && SourceValidationState == SourceValidationStatus.Current)
            {
                await EnterEditModeAsync();
            }
        }
        finally
        {
            if (keepEditing)
            {
                _editTransitionInProgress = false;
            }
        }
    }

    internal bool TryHighlightBox(DocumentBoxId boxId)
    {
        PdfBBoxViewModel? box = BoundingBoxes.FirstOrDefault(candidate => candidate.BoxId == boxId);
        if (box is null)
        {
            return false;
        }

        SelectedBox = box;
        IsSidebarOpen = true;
        return true;
    }

    private Task ReloadAsync()
    {
        _pages = [];
        return RenderCurrentPageAsync();
    }

    public void AdjustZoom(double delta)
    {
        SetZoom(Zoom + delta);
    }

    /// <summary>
    /// Applies a typed zoom percentage ("80", "80%", " 80 % "). Input outside
    /// <see cref="MinZoomInputPercent"/>..<see cref="MaxZoomInputPercent"/> or unparseable text is
    /// rejected and leaves the zoom untouched; accepted input is clamped to
    /// <see cref="MinZoom"/>..<see cref="MaxZoom"/> and switches the viewport to free zoom.
    /// </summary>
    public bool TrySetZoomFromText(string? text)
    {
        if (!TryParseZoomPercent(text, out double zoom))
        {
            return false;
        }

        SetZoom(zoom);
        return true;
    }

    /// <summary>Parses a typed zoom percentage into a zoom factor (100% → 1.0). Accepts an
    /// optional trailing % (half- or full-width) and surrounding whitespace.</summary>
    public static bool TryParseZoomPercent(string? text, out double zoom)
    {
        zoom = 0;
        string value = (text ?? "").Trim();
        if (value.EndsWith('%') || value.EndsWith('％'))
        {
            value = value[..^1].TrimEnd();
        }

        if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out double percent) || !double.IsFinite(percent) ||
            percent is < MinZoomInputPercent or > MaxZoomInputPercent)
        {
            return false;
        }

        zoom = percent / 100;
        return true;
    }

    private void SetZoom(double value)
    {
        OnManualZoomChanging();
        Zoom = Math.Clamp(value, MinZoom, MaxZoom);
    }

    private async Task RenderCurrentPageAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        // Issue #31 render-then-swap: the current image stays on screen while the next page
        // renders. It is only replaced after a new bitmap has been produced successfully, so
        // a failed or slow render never flashes a blank page.
        int generation = ++_renderGeneration;
        int libraryGeneration = _main.LibraryGeneration;
        CancellationToken token = _workspaceCancellation.Token;
        _prefetchSubject.OnNext(default);
        IsBusy = true;
        BeginSourceValidation();
        Status = "正在渲染 PDF 预览...";

        try
        {
            if (!TryGetDocumentInstanceId(out DocumentInstanceId documentInstanceId))
            {
                ClearSourceValidation();
                ClearPreviewImage();
                Status = "该题录没有可预览的 PDF 文件。";
                return;
            }

            ILibraryUseCases useCases = await _getUseCases();
            HostServices? services = useCases.Kind == LibrarySessionKind.Local && _main.HasOpenRuntimeDatabase
                ? await _main.ServicesAsync()
                : null;
            if (!IsCurrentRender())
            {
                return;
            }

            _documentServices = services;
            IDocumentMediaUseCases media = useCases.DocumentMedia;
            if (_pages.Count == 0)
            {
                Result<int> count = await media.GetPageCountAsync(documentInstanceId, token);
                if (!IsCurrentRender())
                {
                    return;
                }

                if (count.IsFailure)
                {
                    ClearSourceValidation();
                    Status = $"ERROR {count.ErrorCode}: {count.ErrorMessage}";
                    return;
                }

                if (count.Value > 0)
                {
                    Result<DocumentPageNavigation> navigation =
                        await useCases.DocumentPageRead.GetPagesAsync(documentInstanceId, token);
                    if (!IsCurrentRender())
                    {
                        return;
                    }

                    if (navigation.IsFailure)
                    {
                        ClearSourceValidation();
                        Status = $"ERROR {navigation.ErrorCode}: {navigation.ErrorMessage}";
                        return;
                    }

                    _pages = navigation.Value.Pages.Select(page => new WorkspacePage(page.PageId)).ToArray();
                }
            }

            PageCount = _pages.Count;
            if (PageCount == 0)
            {
                ClearSourceValidation();
                ClearPreviewImage();
                Status = "该文档还没有页面记录。";
                return;
            }

            PageIndex = Math.Clamp(PageIndex, 0, PageCount - 1);
            int pageIndex = PageIndex;
            WorkspacePage selectedPage = _pages[pageIndex];
            PageId pageId = selectedPage.PageId;
            _currentPageId = pageId;
            Result<DocumentPageGeometry> geometry =
                await media.GetPageGeometryAsync(documentInstanceId, pageId, token);
            if (!IsCurrentRender())
            {
                return;
            }

            DocumentPageImageRequest request = new(documentInstanceId, pageId);
            Result<DocumentPageImage> preview = await RenderPreviewWithRetryAsync(media, request, generation, token);
            if (!IsCurrentRender())
            {
                return;
            }

            if (preview.IsFailure)
            {
                string? sourceWarning = services is not null && PageRenderPreviewHandler is null &&
                                        preview.ErrorCode == AppErrorCodes.ValidationFailed
                    ? await ReadChangedSourceWarningAsync(services, documentInstanceId, token)
                    : null;
                if (IsCurrentRender())
                {
                    ApplyPreviewFailure(preview.ErrorCode, sourceWarning ?? preview.ErrorMessage);
                    Status = $"ERROR {preview.ErrorCode}: {sourceWarning ?? preview.ErrorMessage}";
                }

                return;
            }

            DocumentPageImage raster = preview.Value;
            WorkspacePage currentPage = _pages[pageIndex];
            int storedRotation = geometry.IsSuccess ? geometry.Value.UserRotationDegrees : raster.UserRotationDegrees;
            int rotation = _pendingRotations.TryGetValue(pageId, out int pending)
                ? pending
                : ReferenceEquals(selectedPage, currentPage)
                    ? storedRotation
                    : currentPage.UserRotation;
            WriteableBitmap bitmap = CreateBitmap(raster);
            _pages[pageIndex] = currentPage with { UserRotation = rotation };
            ViewportRotationAngle = rotation;
            SwapPreviewImage(bitmap);
            WidthPixels = raster.WidthPixels;
            HeightPixels = raster.HeightPixels;

            BoundingBoxes.Clear();
            PreviewBlocks.Clear();
            ResetTranslationState();
            ReadingScene = null;
            SelectedBox = null;
            if (IsEditMode && _draftRevisionId != null)
            {
                await LoadBoxesIntoViewAsync(_draftRevisionId.Value, true, generation);
            }
            else
            {
                Result<DocumentTreeRevision> rev =
                    await PageCurrentRevisionAsync(documentInstanceId, pageId);
                if (!IsCurrentRender())
                {
                    return;
                }

                if (rev.IsSuccess)
                {
                    _currentRevisionId = rev.Value.TreeRevisionId;
                    _liveCurrentRevisionId = rev.Value.TreeRevisionId;
                    IsViewingHistoricalRevision = false;
                    PushPluginViewPageUri();
                    await LoadBoxesIntoViewAsync(rev.Value.TreeRevisionId, false, generation);
                }
            }

            if (!IsCurrentRender())
            {
                // Superseded during the post-swap loads: the newer generation owns the
                // status line, the source-validation state and the prefetch schedule.
                return;
            }

            await LoadPageRevisionsAsync(documentInstanceId, pageId, generation);
            if (!IsCurrentRender())
            {
                return;
            }

            Status =
                $"{Item.Title} · 第 {PageIndex + 1}/{PageCount} 页 · {raster.WidthPixels}x{raster.HeightPixels}";
            CompleteSourceValidation(SourceValidationStatus.Current, null);
            if (useCases.Kind == LibrarySessionKind.Local)
            {
                SchedulePrefetch(media, documentInstanceId);
            }
        }
        catch (Exception ex)
        {
            // Render-then-swap: a failed render leaves the previous image untouched; only the
            // current generation may publish its failure to the status line.
            if (IsCurrentRender())
            {
                ClearSourceValidation();
                Status = $"PDF 预览失败：{ex.Message}";
            }
        }
        finally
        {
            if (generation == _renderGeneration)
            {
                IsBusy = false;
            }
        }

        bool IsCurrentRender()
        {
            return !IsStaleGeneration(generation) && libraryGeneration == _main.LibraryGeneration;
        }
    }

    // Transient preview failures are retried with a short exponential backoff (at most two
    // retries, 200 ms then 400 ms). A superseded generation stops retrying immediately.
    // Failures arrive on two channels and both are retried: thrown exceptions, and failed
    // Results — the production render service reports renderer failures as a failed
    // Result and lets only cancellation escape as an exception. For the Result channel
    // only the transient codes retry (see IsTransientPreviewFailure); deterministic
    // failures (not_found, source_changed, validation, ...) return immediately.
    private async Task<Result<DocumentPageImage>> RenderPreviewWithRetryAsync(IDocumentMediaUseCases media,
        DocumentPageImageRequest request, int generation, CancellationToken cancellationToken)
    {
        const int maxRetries = 2;
        for (int attempt = 0;; attempt++)
        {
            Result<DocumentPageImage> result;
            try
            {
                result = PageRenderPreviewHandler is { } handler
                    ? await RenderLegacyTestPreviewAsync(handler, request, cancellationToken)
                    : await media.RenderPageAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < maxRetries &&
                                       generation == _renderGeneration)
            {
                await Task.Delay(200 << attempt, cancellationToken);
                if (generation != _renderGeneration)
                {
                    throw;
                }

                continue;
            }

            if (result.IsSuccess || !IsTransientPreviewFailure(result) ||
                attempt >= maxRetries || generation != _renderGeneration)
            {
                return result;
            }

            await Task.Delay(200 << attempt, cancellationToken);
            if (generation != _renderGeneration)
            {
                return result;
            }
        }
    }

    // The transient Result codes, in the shared PageRenderStatus vocabulary: the render
    // itself failed, or the renderer timed out. The render service produces exactly these
    // two codes for its render-execution failure paths; every other failure it returns
    // (not_found, validation_failed incl. source_changed/conflict/DPI, conflict, and the
    // codes it passes through from resolution/materialization) is deterministic.
    private static bool IsTransientPreviewFailure(Result<DocumentPageImage> result)
    {
        return result.ErrorCode is PageRenderStatus.RenderFailed or PageRenderStatus.RendererTimeout;
    }

    // Existing preview tests supply leases. Normalize them at the test seam so the rest of the
    // workspace always consumes the same managed raster shape as a Library session.
    private static Task<Result<DocumentPageImage>> RenderLegacyTestPreviewAsync(
        Func<PageRenderRequest, CancellationToken, Task<Result<PdfPagePixelBufferLease>>> handler,
        DocumentPageImageRequest request, CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            Result<PdfPagePixelBufferLease> rendered = await handler(
                new PageRenderRequest(request.DocumentId, request.PageId, Dpi: request.Dpi,
                    Purpose: PageRenderPurpose.Preview), cancellationToken);
            if (rendered.IsFailure)
            {
                return Result<DocumentPageImage>.Failure(rendered.ErrorCode!, rendered.ErrorMessage!);
            }

            using PdfPagePixelBufferLease raster = rendered.Value;
            ReadOnlyMemory<byte> bytes = raster.BgraBytes;
            int length = checked(raster.Stride * raster.HeightPixels);
            if (bytes.Length < length)
            {
                // Older test fixtures can specify dimensions larger than their sample pixels.
                byte[] padded = new byte[length];
                bytes.CopyTo(padded);
                bytes = padded;
            }

            return Result<DocumentPageImage>.Success(new DocumentPageImage(request.DocumentId, request.PageId,
                request.Dpi, raster.WidthPixels, raster.HeightPixels, raster.Stride, 0, 0, raster.WidthPixels,
                raster.HeightPixels, raster.Rotation, 0, raster.CoordinateBasis, bytes));
        }, cancellationToken);
    }

    /// <summary>Replaces the preview image on the UI thread and disposes the replaced bitmap.</summary>
    private void SwapPreviewImage(Bitmap newImage)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Bitmap? oldImage = Image;
            Image = newImage;
            oldImage?.Dispose();
        }
        else
        {
            Dispatcher.UIThread.Post(() => SwapPreviewImage(newImage));
        }
    }

    private void ClearPreviewImage()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Image?.Dispose();
            Image = null;
            WidthPixels = 0;
            HeightPixels = 0;
        }
        else
        {
            Dispatcher.UIThread.Post(ClearPreviewImage);
        }
    }

    // AC16: the workspace exposes a lazy source-validation state machine. It stays unverified
    // until a render that may validate runs, is observed as "validating" only while that render
    // is in flight (UI stays interactive), and settles on a terminal state with a distinct
    // warning for changed/unavailable sources. Non-source outcomes leave it unverified.
    private void BeginSourceValidation()
    {
        SourceWarning = null;
        SourceValidationState = SourceValidationStatus.Validating;
    }

    private void CompleteSourceValidation(string terminalState, string? warning)
    {
        SourceWarning = warning;
        SourceValidationState = terminalState;
    }

    private void ClearSourceValidation()
    {
        CompleteSourceValidation(SourceValidationStatus.Unverified, null);
    }

    private void ApplyPreviewFailure(string? errorCode, string? errorMessage)
    {
        string message = errorMessage ?? string.Empty;
        if (errorCode == PageRenderStatus.SourceChanged ||
            message.Contains("bbox_basis_stale", StringComparison.Ordinal) ||
            message.Contains("source_changed", StringComparison.Ordinal))
        {
            CompleteSourceValidation(SourceValidationStatus.Changed, message);
            return;
        }

        if (errorCode is AppErrorCodes.NotFound or PageRenderStatus.SourceMissing ||
            message.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("source file", StringComparison.OrdinalIgnoreCase))
        {
            CompleteSourceValidation(SourceValidationStatus.Unavailable, message);
            return;
        }

        ClearSourceValidation();
    }

    // Adjacent-page pre-fetch. Current page rendering keeps the highest priority; prefetch
    // only warms the shared preview raster cache (bounded LRU), never mutates the current
    // page, and failures are swallowed so a prefetch can never change the current page's
    // success state. Fast navigation cancels the previous prefetch window.
    private void SchedulePrefetch(IDocumentMediaUseCases media, DocumentInstanceId documentInstanceId)
    {
        // Keep the window ordered and render it serially. Starting all neighbours at once can
        // put low-priority PDFium work ahead of the page the user has just requested. Identical
        // foreground/prefetch requests still merge in PageRenderService's in-flight cache.
        DocumentPageImageRequest[] targets = PrefetchWindow(PageIndex, PageCount, _lastNavigationDirection)
            .Select(index => new DocumentPageImageRequest(documentInstanceId, _pages[index].PageId)).ToArray();
        _prefetchSubject.OnNext(new PrefetchRequest(media, targets));
    }

    private async Task PrefetchWindowAsync(IDocumentMediaUseCases media,
        IReadOnlyList<DocumentPageImageRequest> requests, CancellationToken cancellationToken)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        try
        {
            foreach (DocumentPageImageRequest request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await media.RenderPageAsync(request, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer page selection owns the next prefetch window.
        }
        catch (Exception ex)
        {
            UnexpectedExceptions.Sink.Report(ex, nameof(PdfWorkspaceViewModel), nameof(PrefetchWindowAsync));
        }
    }

    // Default working set is current, previous, and the next two pages. While navigating
    // forward/back the window is ordered by direction so the pages closest to the user's
    // next move are prefetched first.
    private static int[] PrefetchWindow(int current, int pageCount, int direction)
    {
        int[] window = direction > 0
            ? [current + 1, current + 2, current - 1]
            : direction < 0
                ? [current - 1, current - 2, current + 1]
                : [current - 1, current + 1, current + 2];
        return window.Where(index => index >= 0 && index < pageCount && index != current)
            .Distinct()
            .ToArray();
    }

    private static Task<string?> ReadChangedSourceWarningAsync(HostServices services,
        DocumentInstanceId documentInstanceId, CancellationToken cancellationToken)
    {
        // The media boundary returns a generic validation message. Recover the existing local
        // source-change warning only on failure, without issuing a second render.
        return Task.Run(async () =>
        {
            Result<FileAssetId> asset = await services.Pages.GetFileAssetIdAsync(documentInstanceId, cancellationToken);
            if (asset.IsFailure)
            {
                return null;
            }

            Result<FileResolutionResult> source = await services.FileResolution.ResolveFileAsync(asset.Value,
                ResolveFilePurpose.RenderPage, cancellationToken);
            return source.IsSuccess && source.Value.Status == FileAssetStatus.Changed
                ? "source_changed: existing bbox values may be bbox_basis_stale."
                : null;
        }, cancellationToken);
    }

    private static unsafe WriteableBitmap CreateBitmap(DocumentPageImage raster)
    {
        // Avalonia copies the raster into its bitmap. Pin the existing BGRA buffer for that
        // copy so the in-process media result needs no intermediate managed allocation.
        fixed (byte* pixels = raster.BgraBytes.Span)
        {
            return new WriteableBitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, (IntPtr)pixels,
                new PixelSize(raster.WidthPixels, raster.HeightPixels), new Vector(96, 96), raster.Stride);
        }
    }

    private async Task<bool> DiscardDraftAsync()
    {
        if (EditSessionId is not { } sessionId)
        {
            return true;
        }

        try
        {
            IPageContentUseCases content = _editContent ?? throw new InvalidOperationException("编辑会话所属的书库服务不可用。");
            Result discarded = await content.DiscardPageEditAsync(sessionId);
            if (discarded.IsFailure)
            {
                Status = $"放弃页面草稿失败：{discarded.ErrorMessage}";
                _main.ReportError($"放弃页面草稿失败：{discarded.ErrorMessage}");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _main.ReportError($"放弃页面草稿失败：{ex.Message}");
            Status = $"放弃页面草稿失败：{ex.Message}";
            return false;
        }
    }

    private async Task ReleaseDocumentSessionAsync()
    {
        if (string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            return;
        }

        await ReleaseDocumentSessionAsync(DocumentInstanceId.Parse(Item.DocumentInstanceId));
    }

    /// <summary>
    /// Releases the render session for an explicit document. The row's DocumentInstanceId may
    /// already have been rewritten to a promoted sibling when a removal is being handled, so
    /// the deleted-workspace teardown passes its captured id here instead.
    /// </summary>
    private async Task ReleaseDocumentSessionAsync(DocumentInstanceId documentId)
    {
        try
        {
            if (_documentServices is { } services)
            {
                await Task.Run(() => services.PageRenders.ReleaseDocumentSessionAsync(documentId));
            }
        }
        catch (Exception ex)
        {
            _main.ReportError($"释放 PDF 会话失败：{ex.Message}");
        }
    }

    private DocumentBox? LastSiblingForParent(DocumentBoxId parentBoxId)
    {
        List<DocumentBox> siblings = _loadedBoxes.Where(box => box.ParentBoxId == parentBoxId).ToList();
        if (siblings.Count == 0)
        {
            return null;
        }

        HashSet<DocumentBoxId> siblingIds = siblings.Select(box => box.BoxId).ToHashSet();
        DocumentBox? current = siblings.FirstOrDefault(box => box.NextSiblingBoxId is null ||
                                                              !siblingIds.Contains(box.NextSiblingBoxId.Value));
        while (current?.NextSiblingBoxId is not null && siblingIds.Contains(current.NextSiblingBoxId.Value))
        {
            current = siblings.First(box => box.BoxId == current.NextSiblingBoxId.Value);
        }

        return current;
    }

    internal Func<Task<IPageContentUseCases>>? PageContentUseCasesHandler { get; set; }

    private long _manualPageReadSequence;

    private readonly Dictionary<IPageContentUseCases, int> _manualContentGenerations =
        new(ReferenceEqualityComparer.Instance);

    private async Task<IPageContentUseCases> PageContentAsync()
    {
        if (_editContent is { } edit)
        {
            return edit;
        }

        int generation = _main.LibraryGeneration;
        IPageContentUseCases owner = PageContentUseCasesHandler is { } handler
            ? await handler()
            : (await _getUseCases()).PageContent;
        if (generation != _main.LibraryGeneration)
        {
            throw new OperationCanceledException();
        }

        _manualContentGenerations.TryAdd(owner, generation);
        return owner;
    }

    private bool IsCurrentManualOwner(IPageContentUseCases owner)
    {
        return !_workspaceCancellation.IsCancellationRequested &&
               _manualContentGenerations.TryGetValue(owner, out int generation) &&
               generation == _main.LibraryGeneration;
    }

    private bool IsCurrentManualEdit(PageEditSessionId? sessionId)
    {
        return sessionId is { } id && EditSessionId == id &&
               _editContent is { } owner && IsCurrentManualOwner(owner) && owner.IsSessionActive(id);
    }

    private async Task<(IPageContentUseCases Owner, Result<ManualPageSnapshot> Read)> ReadManualSnapshotAsync(
        DocumentTreeRevisionId revisionId, bool isDraft)
    {
        IPageContentUseCases owner = await PageContentAsync();
        if (_currentPageId is not { } pageId || !TryGetDocumentInstanceId(out DocumentInstanceId document))
        {
            return (owner, Result<ManualPageSnapshot>.Failure(AppErrorCodes.NotFound, "Page was not loaded."));
        }

        PageContentRead request = new(document, pageId, revisionId, isDraft ? EditSessionId : null,
            IsViewingHistoricalRevision);
        IReadOnlyList<DocumentBox>? testBoxes =
            DocumentBoxesLoadHandler is { } handler
                ? await Task.Run(() => handler(revisionId), _workspaceCancellation.Token)
                : null;
        Result<ManualPageSnapshot> read = await owner.ReadAsync(request, _workspaceCancellation.Token);
        if (read.IsSuccess && testBoxes is not null)
        {
            read = Result<ManualPageSnapshot>.Success(read.Value with { Boxes = testBoxes });
        }

        return (owner, read);
    }

    private async Task<Result<DocumentTreeRevision>> PageCurrentRevisionAsync(DocumentInstanceId documentId,
        PageId pageId)
    {
        IPageContentUseCases owner = await PageContentAsync();
        Result<DocumentTreeRevision> result = await owner.GetCurrentRevisionAsync(documentId, pageId);
        return IsCurrentManualOwner(owner)
            ? result
            : Result<DocumentTreeRevision>.Failure(PageEditConcurrencyErrors.StaleDraft,
                "The Library changed during the page read.");
    }

    private async Task<IReadOnlyList<DocumentBox>> LoadBoxesAsync(DocumentTreeRevisionId revisionId)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return [];
        }

        HostServices services = await _main.ServicesAsync();
        Func<DocumentTreeRevisionId, Task<IReadOnlyList<DocumentBox>>>? handler = DocumentBoxesLoadHandler;
        return await Task.Run(() => LoadBoxesCoreAsync(services, revisionId, handler));
    }

    private static async Task<IReadOnlyList<DocumentBox>> LoadBoxesCoreAsync(HostServices services,
        DocumentTreeRevisionId revisionId, Func<DocumentTreeRevisionId, Task<IReadOnlyList<DocumentBox>>>? handler)
    {
        if (handler is not null)
        {
            return await handler(revisionId);
        }

        Result<IReadOnlyList<DocumentBox>> result =
            await services.DocumentTrees.ListBoxesAsync(revisionId);
        return result.IsSuccess ? result.Value : [];
    }

    // Issue #31: post-swap publication guard. RenderCurrentPageAsync passes its render
    // generation down this chain; every step that publishes view state after an await
    // re-checks that the generation is still current, so a superseded page load can
    // never write its boxes, markers, preview blocks or revision rows over the newer
    // page. Callers outside the render path pass no generation and are never stale.
    private bool IsStaleGeneration(int? generation)
    {
        return _workspaceCancellation.IsCancellationRequested ||
               (generation is not null && generation.Value != _renderGeneration);
    }

    private async Task LoadBoxesIntoViewAsync(DocumentTreeRevisionId revisionId, bool isDraft,
        int? generation = null)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        // Load into a local first: the loaded set is committed to the view (_loadedBoxes
        // and BoundingBoxes) only after the generation re-check, so a superseded load
        // leaves the newer page's boxes untouched.
        int renderGeneration = generation ?? _renderGeneration;
        PageId? pageId = _currentPageId;
        long requestSequence = ++_manualPageReadSequence;
        (IPageContentUseCases owner, Result<ManualPageSnapshot> read) =
            await ReadManualSnapshotAsync(revisionId, isDraft);
        if (requestSequence != _manualPageReadSequence || IsStaleGeneration(renderGeneration) ||
            pageId != _currentPageId ||
            (isDraft && _draftRevisionId != revisionId) || !IsCurrentManualOwner(owner) ||
            (read.IsSuccess && !owner.IsCurrent(read.Value)))
        {
            return;
        }

        if (read.IsFailure)
        {
            Status = read.ErrorMessage ?? "Page content could not be read.";
            return;
        }

        ManualPageSnapshot manual = read.Value;
        PageContentSnapshot snapshot = await Task.Run(() => new PageContentSnapshot(manual.Boxes,
            OrderedTree(manual.Boxes).ToArray(), manual.Boxes.Where(box => box.ParentBoxId is not null)
                .Select(box => box.ParentBoxId!.Value).ToHashSet(), manual.Overlaps,
            CreatePreviewSnapshot(manual.Markdown, manual.Boxes)));
        if (requestSequence != _manualPageReadSequence || IsStaleGeneration(renderGeneration) ||
            pageId != _currentPageId || !IsCurrentManualOwner(owner) ||
            !owner.IsCurrent(manual) ||
            (isDraft && _draftRevisionId != revisionId))
        {
            return;
        }

        _loadedBoxes = snapshot.Boxes;
        if (isDraft)
        {
            // The first draft load of a session doubles as the leave-guard baseline; later
            // draft reloads measure real edits against it.
            if (_editBaseline is { } baseline)
            {
                DraftContentDiffers = !BoxFingerprintsEqual(snapshot.Boxes, baseline);
            }
            else
            {
                _editBaseline = snapshot.Boxes;
                DraftContentDiffers = false;
            }
        }

        int readingOrder = 0;
        List<PdfBBoxViewModel> views = [];
        foreach ((DocumentBox Box, int Depth) item in snapshot.Ordered)
        {
            DocumentBox box = item.Box;
            views.Add(new PdfBBoxViewModel(
                _main, this, box, WidthPixels, HeightPixels, isDraft, ++readingOrder, item.Depth)
            {
                HasChildren = snapshot.Parents.Contains(box.BoxId),
                IsTreeExpanded = !_collapsedBoxIds.Contains(box.BoxId)
            });
        }

        _boundingBoxSnapshot.ReplaceWith(views);

        RebuildTreeBoxes();
        ApplyOverlapWarnings(snapshot.Overlaps);

        await UpdateContinuationLinksAsync(renderGeneration);
        if (IsStaleGeneration(renderGeneration))
        {
            return;
        }

        ApplyPreviewSnapshot(snapshot.Preview);

        if (!isDraft && !IsViewingHistoricalRevision)
        {
            // Translations are derived from the live (HEAD) tree only: an edit draft and a
            // historical preview both leave the translation tab showing its placeholder.
            await LoadTranslationAsync();
        }
    }

    private async Task UpdateContinuationLinksAsync(int? generation = null)
    {
        ContinuationLinks.Clear();
        CrossPageContinuationMarkers.Clear();
        _crossPageContinuationSources.Clear();
        Dictionary<DocumentBoxId, PdfBBoxViewModel> byId = BoundingBoxes.ToDictionary(box => box.BoxId);
        List<PdfBBoxViewModel> unresolved = [];
        foreach (PdfBBoxViewModel box in BoundingBoxes)
        {
            box.ContinuationSourceLabel = null;
            if (box.ContinuesFromBoxId is not { } headId)
            {
                continue;
            }

            if (byId.TryGetValue(headId, out PdfBBoxViewModel? head))
            {
                box.ContinuationSourceLabel = ContinuationHint(box, "接续自本页源框");
                ContinuationLinks.Add(new PdfContinuationLinkViewModel(head, box));
            }
            else
            {
                unresolved.Add(box);
            }
        }

        if (unresolved.Count > 0 && _documentServices is { } services &&
            !string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            DocumentInstanceId documentInstanceId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
            for (int pageIndex = Math.Min(PageIndex - 1, _pages.Count - 1);
                 pageIndex >= 0 && unresolved.Count > 0;
                 pageIndex--)
            {
                PageId pageId = _pages[pageIndex].PageId;
                Result<DocumentTreeRevision> revision = await Task.Run(() => services.DocumentTrees
                    .GetCurrentRevisionAsync(documentInstanceId, pageId));
                if (IsStaleGeneration(generation))
                {
                    return;
                }

                if (revision.IsFailure)
                {
                    continue;
                }

                IReadOnlyList<DocumentBox> candidates = await LoadBoxesAsync(revision.Value.TreeRevisionId);
                if (IsStaleGeneration(generation))
                {
                    return;
                }

                foreach (PdfBBoxViewModel box in unresolved.ToArray())
                {
                    DocumentBox? head = candidates.FirstOrDefault(candidate =>
                        candidate.BoxId == box.ContinuesFromBoxId);
                    if (head is null)
                    {
                        continue;
                    }

                    box.ContinuationSourceLabel =
                        ContinuationHint(box, $"接续自第 {pageIndex + 1} 页");
                    _crossPageContinuationSources[box.BoxId] = (pageIndex, head.BoxId);
                    CrossPageContinuationMarkers.Add(
                        new PdfCrossPageContinuationViewModel(box, pageIndex + 1));
                    unresolved.Remove(box);
                }
            }
        }

        Raise(nameof(HasContinuationLinks));
        Raise(nameof(HasCrossPageContinuationMarkers));
    }

    internal async Task JumpToContinuationSourceAsync(PdfBBoxViewModel box)
    {
        if (box.ContinuesFromBoxId is not { } headId)
        {
            return;
        }

        PdfBBoxViewModel? local = BoundingBoxes.FirstOrDefault(candidate => candidate.BoxId == headId);
        if (local is not null)
        {
            SelectedBox = local;
            Status = "已选中同页的接续源框。";
            return;
        }

        if (!_crossPageContinuationSources.TryGetValue(
                box.BoxId, out (int PageIndex, DocumentBoxId HeadBoxId) target))
        {
            Status = "未能定位接续源框。";
            return;
        }

        await GoToPageAsync(target.PageIndex + 1);
        if (PageIndex != target.PageIndex)
        {
            // The pending-edit resolution kept us on the current page.
            return;
        }

        SelectedBox = BoundingBoxes.FirstOrDefault(candidate => candidate.BoxId == target.HeadBoxId);
    }

    // AC16: overlap markers are a bounded, revision-keyed lazy projection. The workspace requests
    // the projection for the page it entered; immutable revisions are reused from cache, Box edits
    // invalidate only this page, and the projection never reads the source file or computes a full
    // hash. The in-memory box set is passed through as the provider so there is no second read.
    private void ApplyOverlapWarnings(IReadOnlyList<DocumentBoxOverlap> overlaps)
    {
        List<PdfOverlapMarkerViewModel> markers = [];
        Dictionary<DocumentBoxId, PdfBBoxViewModel> byId = BoundingBoxes.ToDictionary(box => box.BoxId);
        foreach (PdfBBoxViewModel box in BoundingBoxes)
        {
            box.HasOverlapWarning = false;
        }

        foreach (DocumentBoxOverlap overlap in overlaps)
        {
            if (byId.TryGetValue(overlap.First.BoxId, out PdfBBoxViewModel? first) &&
                byId.TryGetValue(overlap.Second.BoxId, out PdfBBoxViewModel? second))
            {
                first.HasOverlapWarning = true;
                second.HasOverlapWarning = true;
                markers.Add(new PdfOverlapMarkerViewModel(
                    first, second, overlap.Intersection, WidthPixels, HeightPixels));
            }
        }

        _overlapMarkerSnapshot.ReplaceWith(markers);

        Raise(nameof(HasOverlapWarnings));
    }

    private static IEnumerable<(DocumentBox Box, int Depth)> OrderedTree(IReadOnlyList<DocumentBox> boxes)
    {
        ILookup<DocumentBoxId?, DocumentBox> children = boxes.ToLookup(box => box.ParentBoxId);
        foreach (DocumentBox root in OrderSiblings(children[null]))
        {
            foreach ((DocumentBox Box, int Depth) item in OrderedSubtree(children, root, 0))
            {
                yield return item;
            }
        }
    }

    private static IEnumerable<(DocumentBox Box, int Depth)> OrderedSubtree(
        ILookup<DocumentBoxId?, DocumentBox> children,
        DocumentBox box,
        int depth)
    {
        yield return (box, depth);
        foreach (DocumentBox child in OrderSiblings(children[box.BoxId]))
        {
            foreach ((DocumentBox Box, int Depth) item in OrderedSubtree(children, child, depth + 1))
            {
                yield return item;
            }
        }
    }

    internal async Task RefreshPreviewAsync()
    {
        DocumentTreeRevisionId? revisionId = IsEditMode ? _draftRevisionId : _currentRevisionId;
        if (revisionId is not null)
        {
            await LoadPreviewAsync(revisionId.Value);
        }
    }

    // 接续关系提示：来源说明之外，旧版未恢复接续必须如实标注文字仍在源框，
    // 不能让空框看起来像已有局部文字。
    private static string ContinuationHint(PdfBBoxViewModel box, string sourceDescription)
    {
        return box.IsLegacyContinuation
            ? $"{sourceDescription}；旧版接续，文字尚未分配（全文在源框）"
            : sourceDescription;
    }

    /// <summary>正在为其挑选接续源框的框；为空表示未处于挑选状态。</summary>
    [ObservableProperty]
    public partial PdfBBoxViewModel? ContinuationPickFollower { get; private set; }

    partial void OnContinuationPickFollowerChanged(PdfBBoxViewModel? value)
    {
        Raise(nameof(IsPickingContinuationSource));
    }

    public bool IsPickingContinuationSource => ContinuationPickFollower is not null;

    /// <summary>挑选期间可作为接续源框的候选（全书合法同类型框，含页码与文字预览）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ContinuationSourceCandidate>
        ContinuationSourceCandidates { get; } = new();

    /// <summary>
    /// 进入接续源框挑选：候选范围与服务端阅读顺序约束一致——只有排在目标框
    /// 之前的同类型适用框（text/ref_text/list/table 且同类型、未抑制）。
    /// 更早的页以各页当前已提交修订为准；当前页改以已加载的草稿框为准
    /// （草稿中新建的框可选、已删除的框不出现、类型按草稿编辑后的值过滤），
    /// 且只保留阅读序中更早的框；更晚的页整体不列。
    /// 其余合法性（循环等）由 DocumentTreeEditor.SetContinuationAsync 统一校验。
    /// </summary>
    internal async Task BeginContinuationPickAsync(PdfBBoxViewModel follower)
    {
        if (ContinuationPickFollower == follower)
        {
            CancelContinuationPick();
            return;
        }

        ContinuationPickFollower = follower;
        ContinuationSourceCandidates.Clear();
        if (string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            Status = "当前文档缺少实例标识，无法建立接续。";
            return;
        }

        HostServices services = await _main.ServicesAsync();
        DocumentInstanceId documentInstanceId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        for (int pageIndex = 0; pageIndex < PageIndex && pageIndex < _pages.Count; pageIndex++)
        {
            int generation = _renderGeneration;
            PageId pageId = _pages[pageIndex].PageId;
            Result<DocumentTreeRevision> revision = await Task.Run(() => services.DocumentTrees
                .GetCurrentRevisionAsync(documentInstanceId, pageId));
            if (generation != _renderGeneration || ContinuationPickFollower != follower)
            {
                return;
            }

            if (revision.IsFailure)
            {
                continue;
            }

            IReadOnlyList<DocumentBox> boxes = await LoadBoxesAsync(revision.Value.TreeRevisionId);
            foreach (DocumentBox candidate in boxes)
            {
                if (candidate.BoxId == follower.BoxId || candidate.Suppressed ||
                    !DocumentContinuationRules.CanContinue(follower.BoxType, candidate.BoxType))
                {
                    continue;
                }

                AddContinuationCandidate(pageIndex + 1, candidate.BoxId,
                    PdfBBoxViewModel.PayloadText(candidate.Payload), false);
            }
        }

        // 当前页口径与别页不同：直接取已加载的草稿框（BoundingBoxes 反映草稿的
        // 增删与类型编辑），不再回读已提交修订，避免草稿新框不可选、已删框可选
        // 后被服务端拒绝、按旧类型过滤三类不一致。
        foreach (PdfBBoxViewModel candidate in BoundingBoxes)
        {
            if (candidate.BoxId == follower.BoxId || candidate.IsSuppressed ||
                candidate.ReadingOrder >= follower.ReadingOrder ||
                !DocumentContinuationRules.CanContinue(follower.BoxType, candidate.BoxType))
            {
                continue;
            }

            AddContinuationCandidate(PageIndex + 1, candidate.BoxId, candidate.Text, true);
        }

        Status = ContinuationSourceCandidates.Count == 0
            ? "没有可作为接续源框的同类型框。"
            : "请选择接续源框（接续只记录关系，不会搬移任何框的文字）。";
    }

    private void AddContinuationCandidate(
        int pageNumber, DocumentBoxId boxId, string? previewText, bool isCurrentPage)
    {
        string preview = previewText?.Trim() ?? string.Empty;
        if (preview.Length > 40)
        {
            preview = preview[..40] + "…";
        }

        ContinuationSourceCandidate entry = new(pageNumber, boxId, preview, isCurrentPage);
        entry.ChooseCommand = new AsyncCommand(() => ChooseContinuationSourceAsync(entry));
        ContinuationSourceCandidates.Add(entry);
    }

    internal void CancelContinuationPick()
    {
        ContinuationPickFollower = null;
        ContinuationSourceCandidates.Clear();
    }

    [ExcludeFromDerivedGeneration]
    public AsyncCommand CancelContinuationPickCommand => _cancelContinuationPickCommand ??=
        new AsyncCommand(() =>
        {
            CancelContinuationPick();
            return Task.CompletedTask;
        });

    private AsyncCommand? _cancelContinuationPickCommand;

    internal async Task ChooseContinuationSourceAsync(ContinuationSourceCandidate candidate)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        PdfBBoxViewModel? follower = ContinuationPickFollower;
        PageEditSessionId? sessionId = EditSessionId;
        if (follower is null || sessionId is null)
        {
            return;
        }

        IPageContentUseCases content = await PageContentAsync();
        DocumentBoxId followerId = follower.BoxId;
        DocumentBoxId sourceId = candidate.BoxId;
        Result result = await content.SetContinuationAsync(
            sessionId.Value, followerId, sourceId);
        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        CancelContinuationPick();
        if (result.IsFailure)
        {
            Status = $"建立接续失败: {result.ErrorMessage}";
            return;
        }

        await RefreshBoxesAsync();
        Status = "接续已写入页面草稿；提交后才会生成新版本。";
    }

    internal async Task ClearContinuationAsync(PdfBBoxViewModel box)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        PageEditSessionId? sessionId = EditSessionId;
        if (sessionId is null)
        {
            return;
        }

        IPageContentUseCases content = await PageContentAsync();
        DocumentBoxId boxId = box.BoxId;
        Result result = await content.SetContinuationAsync(
            sessionId.Value, boxId, null);
        if (!IsCurrentManualEdit(sessionId))
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"解除接续失败: {result.ErrorMessage}";
            return;
        }

        await RefreshBoxesAsync();
        Status = "接续已解除（未改动任何框的文字）；提交后才会生成新版本。";
    }

    internal async Task RefreshBoxesAsync()
    {
        if (_draftRevisionId is null)
        {
            return;
        }

        // AC16: a Box edit invalidates only the affected page's cached overlap projection;
        // the recompute that follows never reads the source file or computes a full hash.
        if (_currentPageId is { } pageId)
        {
            (await PageContentAsync()).Invalidate(pageId);
        }

        BoundingBoxes.Clear();
        SelectedBox = null;
        await LoadBoxesIntoViewAsync(_draftRevisionId.Value, true);
    }

    private async Task LoadPreviewAsync(DocumentTreeRevisionId revisionId, int? generation = null)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        int renderGeneration = generation ?? _renderGeneration;
        (IPageContentUseCases owner, Result<ManualPageSnapshot> read) =
            await ReadManualSnapshotAsync(revisionId, IsEditMode);
        if (read.IsFailure || !IsCurrentManualOwner(owner) || IsStaleGeneration(renderGeneration) ||
            !owner.IsCurrent(read.Value))
        {
            return;
        }

        PreviewSnapshot snapshot = await Task.Run(() => CreatePreviewSnapshot(read.Value.Markdown, read.Value.Boxes));
        if (IsCurrentManualOwner(owner) && !IsStaleGeneration(renderGeneration) && owner.IsCurrent(read.Value))
        {
            ApplyPreviewSnapshot(snapshot);
        }
    }

    private static PreviewSnapshot CreatePreviewSnapshot(CompiledMarkdown compiled, IReadOnlyList<DocumentBox> boxes)
    {
        MarkdownDocumentModel model = compiled.Document ??
                                      throw new InvalidOperationException(
                                          "Page content did not include parsed Markdown.");
        Dictionary<DocumentBoxId, string> types = boxes.ToDictionary(box => box.BoxId, box => box.BoxType);
        DocumentBoxId?[] sources = new DocumentBoxId?[model.Blocks.Count];
        bool[] mapped = new bool[sources.Length];
        foreach (MarkdownSourceMapEntry entry in compiled.SourceMap)
        {
            int end = Math.Min(sources.Length, entry.PreviewNodeStart + entry.PreviewNodeCount);
            for (int index = Math.Max(0, entry.PreviewNodeStart); index < end; index++)
            {
                if (!mapped[index])
                {
                    sources[index] = entry.BoxId;
                    mapped[index] = true;
                }
            }
        }

        List<PreviewBlockSnapshot> blocks = [];
        for (int index = 0; index < model.Blocks.Count; index++)
        {
            MarkdownBlock block = model.Blocks[index];
            DocumentBoxId? boxId = sources[index];
            string kind = boxId is { } id && types.TryGetValue(id, out string? type) ? type : block.Kind;
            blocks.Add(new PreviewBlockSnapshot(kind, MarkdownFor(block, compiled.Markdown), block, boxId));
        }

        return new PreviewSnapshot(ReadingSceneBuilder.Build(model, compiled.SourceMap, boxes,
            ReadingPageImageKey, markdownSource: compiled.Markdown), blocks);
    }

    private void ApplyPreviewSnapshot(PreviewSnapshot snapshot)
    {
        List<MarkdownPreviewBlockViewModel> blocks = [];
        foreach (PreviewBlockSnapshot block in snapshot.Blocks)
        {
            DocumentBoxId? boxId = block.BoxId;
            blocks.Add(new MarkdownPreviewBlockViewModel(
                block.Kind, block.Markdown, block.Block, block.Block.Level, boxId,
                () =>
                {
                    SelectPreviewBox(boxId);
                    return Task.CompletedTask;
                }));

            blocks[^1].IsSelected = boxId == _previewSelectedBoxId;
        }

        _previewBlockSnapshot.ReplaceWith(blocks);
        ReadingScene = snapshot.Scene;
    }

    private sealed record PreviewBlockSnapshot(string Kind, string Markdown, MarkdownBlock Block, DocumentBoxId? BoxId);

    private sealed record PreviewSnapshot(ReadingScene? Scene, IReadOnlyList<PreviewBlockSnapshot> Blocks);

    private sealed record PageContentSnapshot(
        IReadOnlyList<DocumentBox> Boxes,
        IReadOnlyList<(DocumentBox Box, int Depth)> Ordered,
        HashSet<DocumentBoxId> Parents,
        IReadOnlyList<DocumentBoxOverlap> Overlaps,
        PreviewSnapshot Preview);

    private async Task CopyMarkdownAsync()
    {
        if (ActiveSidebarTab == SidebarTab.Translation)
        {
            await CopyTranslationMarkdownAsync();
            return;
        }

        DocumentTreeRevisionId? revisionId = IsEditMode ? _draftRevisionId : _currentRevisionId;
        if (revisionId is null)
        {
            Status = "请先加载可复制 Markdown 的页面。";
            return;
        }

        (IPageContentUseCases owner, Result<ManualPageSnapshot> read) =
            await ReadManualSnapshotAsync(revisionId.Value, IsEditMode);
        if (!IsCurrentManualOwner(owner) || (read.IsSuccess && !owner.IsCurrent(read.Value)))
        {
            return;
        }

        Result<CompiledMarkdown> compiled = read.IsSuccess
            ? Result<CompiledMarkdown>.Success(read.Value.Markdown)
            : Result<CompiledMarkdown>.Failure(read.ErrorCode!, read.ErrorMessage!);
        if (compiled.IsFailure)
        {
            Status = $"复制 Markdown 失败：{compiled.ErrorMessage}";
            return;
        }

        try
        {
            await _main.Clipboard.SetTextAsync(compiled.Value.Markdown);
            Status = "已复制当前页面 Markdown。";
        }
        catch (Exception exception)
        {
            Status = $"复制 Markdown 失败：{exception.Message}";
        }
    }

    /// <summary>
    /// Shared sidebar selector entry: every view tab (and the search worker's
    /// <c>SidebarTab.Search</c>) routes here. While an edit session is active the draft is
    /// resolved first — a real edit prompts save/discard/cancel, an untouched session
    /// auto-discards — and the tab only switches when leaving is allowed.
    /// </summary>
    public async Task SwitchSidebarTabAsync(SidebarTab tab)
    {
        if (_editTransitionInProgress)
        {
            return;
        }

        if (tab == SidebarTab.BoxEditor)
        {
            await ShowBoxEditorTabAsync();
            return;
        }

        bool wasEditing = IsEditMode;
        _editTransitionInProgress = wasEditing;
        try
        {
            if (wasEditing)
            {
                if (!await ConfirmLeavingEditedPageAsync())
                {
                    return;
                }

                await RenderCurrentPageAsync();
            }

            await ActivateSidebarTabAsync(tab);
        }
        finally
        {
            if (wasEditing)
            {
                _editTransitionInProgress = false;
            }
        }
    }

    private async Task ActivateSidebarTabAsync(SidebarTab tab)
    {
        switch (tab)
        {
            case SidebarTab.Translation:
                ActiveSidebarTab = SidebarTab.Translation;
                await LoadTranslationAsync();
                break;
            case SidebarTab.Chapters:
                ActiveSidebarTab = SidebarTab.Chapters;
                await EnsureChapterMapLoadedAsync();
                break;
            default:
                ActiveSidebarTab = tab;
                break;
        }
    }

    /// <summary>The selector's 编辑页面/边界框列表 entry: shows the editing surface while a
    /// session is active, enters edit mode from view mode otherwise.</summary>
    private async Task ShowBoxEditorTabAsync()
    {
        if (IsEditMode)
        {
            IsSidebarOpen = true;
            return;
        }

        await EnterEditModeAsync();
    }

    /// <summary>
    /// Subscribes to the Library revision stream (once per Library) and loads the chapter
    /// navigation. Map writes publish a <see cref="LibraryChangeSet"/> carrying the
    /// DocumentInstanceId, so an open workspace reloads its navigation here.
    /// </summary>
    private async Task EnsureChapterMapLoadedAsync()
    {
        HostServices services = await _main.ServicesAsync();
        ILibraryRevisionService revisions = services.LibraryRevisions;
        if (!ReferenceEquals(_chapterMapRevisions, revisions))
        {
            _chapterMapSubscription?.Dispose();
            _chapterMapRevisions = revisions;
            _chapterMapSubscription = Observable
                .FromEventPattern<LibraryRevisionCommittedEventArgs>(
                    handler => revisions.ChangeCommitted += handler,
                    handler => revisions.ChangeCommitted -= handler)
                .Select(pattern => pattern.EventArgs.ChangeSet)
                .Subscribe(OnLibraryChangeSet);
        }

        await LoadChapterMapAsync();
    }

    private void OnLibraryChangeSet(LibraryChangeSet changeSet)
    {
        DocumentInstanceId? openDocument = _loadedDocumentInstanceId
                                           ?? (TryGetDocumentInstanceId(out DocumentInstanceId liveId) ? liveId : null);
        if (openDocument is not { } documentId ||
            !changeSet.DocumentInstanceIds.Contains(documentId))
        {
            return;
        }

        // Reload navigation preserving the current page, tab, and chapter expansion. The load
        // marshals its UI updates back to the UI thread itself.
        Dispatcher.UIThread.InvokeAsync(() =>
            ReloadAfterLibraryChangeAsync(documentId)
                .Observe(nameof(PdfWorkspaceViewModel), "document-change-reload"));
    }

    /// <summary>
    /// A document removal publishes the same change-set shape as a content update. When the
    /// instance this workspace was loaded for is gone, the open tab must stop using it: clear
    /// the rendered payload and surface the deletion instead of silently rendering a promoted
    /// sibling or a stale page list.
    /// </summary>
    private async Task ReloadAfterLibraryChangeAsync(DocumentInstanceId documentId)
    {
        HostServices services = await _main.ServicesAsync();
        Result<DocumentInstance> instance =
            await Task.Run(() => services.Documents.GetDocumentInstanceAsync(documentId));
        if (instance.IsFailure && instance.ErrorCode == AppErrorCodes.NotFound)
        {
            await ReleaseDocumentSessionAsync(documentId);
            Clear();
            Status = "该文档已被删除。";
            return;
        }

        await LoadChapterMapAsync();
    }

    private async Task LoadChapterMapAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        int generation = ++_chapterMapGeneration;
        if (!TryGetDocumentInstanceId(out DocumentInstanceId documentId))
        {
            await Dispatcher.UIThread.InvokeAsync(() => ApplyChapterMap(null));
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<ResolvedDocumentPageMap?> resolved =
            await Task.Run(() => services.DocumentPageMaps.GetResolvedAsync(documentId));

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != _chapterMapGeneration)
            {
                // Stale: the document was switched or cleared while loading; drop the result so
                // a late response can never populate the wrong document's navigation.
                return;
            }

            if (resolved.IsFailure)
            {
                HasChapterMap = false;
                ChapterMapStatusText = $"章节映射加载失败：{resolved.ErrorMessage}";
                return;
            }

            ApplyChapterMap(resolved.Value);
        });
        if (generation == _chapterMapGeneration)
        {
            await ChapterEditor.RefreshAsync();
        }
    }

    private bool TryGetDocumentInstanceId(out DocumentInstanceId documentInstanceId)
    {
        if (Guid.TryParse(Item.DocumentInstanceId, out Guid guid))
        {
            documentInstanceId = new DocumentInstanceId(guid);
            return true;
        }

        documentInstanceId = default;
        return false;
    }

    /// <summary>
    /// Rebuilds the flattened chapter tree. Expansion is preserved by chapter id; the current
    /// page and the active tab are never touched by a reload.
    /// </summary>
    private void ApplyChapterMap(ResolvedDocumentPageMap? resolved)
    {
        HashSet<string> expanded = ChapterNodes
            .Where(node => node.IsExpanded)
            .Select(node => node.ChapterId)
            .ToHashSet(StringComparer.Ordinal);

        string? selectedId = ChapterEditor.SelectedChapterId ?? SelectedChapterNode?.ChapterId;
        Dictionary<string, bool> expansion =
            ChapterNodes.ToDictionary(n => n.ChapterId, n => n.IsExpanded, StringComparer.Ordinal);
        ChapterNodes.Clear();
        HasNoChapters = true;
        SelectedChapterNode = null;

        if (resolved is null || !resolved.HasMap)
        {
            HasChapterMap = false;
            ChapterMapStatusText = string.Empty;
            return;
        }

        HasChapterMap = true;
        foreach (ResolvedChapterNode chapter in resolved.Chapters)
        {
            AppendChapterNode(chapter, 0, expanded);
        }

        HasNoChapters = ChapterNodes.Count == 0;

        foreach (ChapterTreeNodeViewModel node in ChapterNodes)
        {
            if (expansion.TryGetValue(node.ChapterId, out bool wasExpanded))
            {
                node.IsExpanded = wasExpanded;
            }

            node.IsSelected = node.ChapterId == selectedId;
        }

        SelectedChapterNode = ChapterNodes.FirstOrDefault(n => n.ChapterId == selectedId);
        RefreshChapterVisibility();
        UpdateChapterSelection();

        ChapterMapStatusText = string.Join("\n", resolved.Diagnostics.Select(diagnostic => diagnostic.Message)
            .Concat(ChapterNodes.Where(node => node.HasDiagnostics).Select(node => node.DiagnosticText)).Distinct());
    }

    private void AppendChapterNode(
        ResolvedChapterNode chapter, int depth, HashSet<string> expanded)
    {
        bool hasChildren = chapter.Children.Count > 0;
        ChapterTreeNodeViewModel node = new(
            chapter,
            depth,
            hasChildren,
            hasChildren && (depth == 0 || expanded.Contains(chapter.ChapterId)),
            NavigateToChapterAsync,
            _ => RefreshChapterVisibility(), ChapterEditor);
        ChapterNodes.Add(node);
        foreach (ResolvedChapterNode child in chapter.Children)
        {
            AppendChapterNode(child, depth + 1, expanded);
        }
    }

    /// <summary>A flattened node is visible only when every ancestor is expanded.</summary>
    private void RefreshChapterVisibility()
    {
        Stack<(int Depth, bool SubtreeVisible)> stack = new();
        foreach (ChapterTreeNodeViewModel node in ChapterNodes)
        {
            while (stack.Count > 0 && stack.Peek().Depth >= node.Depth)
            {
                stack.Pop();
            }

            bool visible = stack.Count == 0 || stack.Peek().SubtreeVisible;
            node.IsVisible = visible;
            stack.Push((node.Depth, visible && (!node.HasChildren || node.IsExpanded)));
        }
    }

    /// <summary>
    /// Page-level stable matching for v1: every chapter targeting the current page is marked
    /// selected; the first one becomes the selected node.
    /// </summary>
    private void UpdateChapterSelection()
    {
        int pdfPage = PageIndex + 1;
        foreach (ChapterTreeNodeViewModel node in ChapterNodes)
        {
            node.IsCurrentPage = node.PdfPage == pdfPage;
        }
    }

    private void OnChapterEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChapterSidebarViewModel.Status) &&
            !string.IsNullOrWhiteSpace(ChapterEditor.Status))
        {
            Status = ChapterEditor.Status;
        }

        if (e.PropertyName != nameof(ChapterSidebarViewModel.SelectedChapterId))
        {
            return;
        }

        SelectedChapterNode = ChapterNodes.FirstOrDefault(node => node.ChapterId == ChapterEditor.SelectedChapterId);
        foreach (ChapterTreeNodeViewModel node in ChapterNodes)
        {
            node.IsSelected = node == SelectedChapterNode;
        }
    }

    /// <summary>
    /// Chapter click: jump to the page FIRST via <see cref="GoToPageAsync"/>, confirm the jump
    /// actually landed, and only then highlight the logical region. Draft-blocking never leads
    /// to operating on the wrong page because the highlight is skipped unless the page matches.
    /// </summary>
    private async Task NavigateToChapterAsync(ChapterTreeNodeViewModel? node)
    {
        if (node is null)
        {
            return;
        }

        SelectedChapterNode = node;
        ChapterEditor.SelectedChapterId = node.ChapterId;
        foreach (ChapterTreeNodeViewModel chapter in ChapterNodes)
        {
            chapter.IsSelected = chapter == node;
        }

        await NavigateToChapterPositionAsync(new NavigationPosition(node.PdfPage, node.LogicalBoxId));
    }

    private async Task NavigateToChapterPositionAsync(NavigationPosition target)
    {
        await GoToPageAsync(target.PdfPage);

        if (PageIndex != target.PdfPage - 1)
        {
            Status = $"未能跳转到 PDF 第 {target.PdfPage} 页，未执行章节高亮。";
            return;
        }

        if (target.LogicalPage.HasValue && !TryHighlightBox(target.LogicalPage.Value))
        {
            Status = $"已到达 PDF 第 {target.PdfPage} 页，但未找到该章节的逻辑页区域（可能版本已变化）。"
                     + "章节条目已保留，可继续使用物理页码。";
            UpdateChapterSelection();
            return;
        }

        UpdateChapterSelection();
    }

    private async Task CopyTranslationMarkdownAsync()
    {
        if (string.IsNullOrEmpty(_translationMarkdown))
        {
            Status = "本页尚无翻译可复制。";
            return;
        }

        try
        {
            await _main.Clipboard.SetTextAsync(_translationMarkdown);
            Status = "已复制当前页面译文 Markdown。";
        }
        catch (Exception exception)
        {
            Status = $"复制 Markdown 失败：{exception.Message}";
        }
    }

    // Compiles the page's translated markdown into the same reading scene shape as the source
    // preview, so the source map's box ids keep the click-to-select link with the canvas.
    private async Task LoadTranslationAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        int generation = ++_translationLoadGeneration;
        TranslationScene = null;
        _translationMarkdown = null;
        if (IsEditMode || _currentPageId is not { } pageId ||
            string.IsNullOrWhiteSpace(Item.DocumentInstanceId) || _documentServices is not { } services)
        {
            return;
        }

        DocumentInstanceId documentInstanceId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        IReadOnlyList<DocumentBox> boxes = _loadedBoxes;
        (TranslatedPageMarkdown? translation, ReadingScene? scene) = await Task.Run(async () =>
        {
            TranslatedPageMarkdown? translated =
                await services.PageTranslations.GetPageTranslationAsync(documentInstanceId, pageId);
            return translated is null
                ? (null, (ReadingScene?)null)
                : (translated, ReadingSceneBuilder.Build(services.Markdown.Parse(translated.Markdown),
                    translated.SourceMap,
                    boxes, ReadingPageImageKey, markdownSource: translated.Markdown));
        });
        if (generation != _translationLoadGeneration || translation is null || _currentPageId != pageId)
        {
            return;
        }

        _translationMarkdown = translation.Markdown;
        TranslationScene = scene;
    }

    private void ResetTranslationState()
    {
        _translationLoadGeneration++;
        TranslationScene = null;
        _translationMarkdown = null;
    }

    private static string MarkdownFor(MarkdownBlock block, string markdown)
    {
        int start = Math.Clamp(block.Start, 0, markdown.Length);
        int length = Math.Clamp(block.Length, 0, markdown.Length - start);
        return markdown.Substring(start, length);
    }

    private void SelectPreviewBox(DocumentBoxId? boxId)
    {
        if (boxId is not null)
        {
            SelectedBox = BoundingBoxes.FirstOrDefault(box => box.BoxId == boxId.Value);
        }
    }

    // Click in the sidebar reading view: reuse the preview-block selection path so box selection,
    // canvas highlighting and the reading view stay in sync. A null BoxId means "empty space".
    internal void SelectReadingBlock(DocumentBoxId? boxId)
    {
        if (boxId is null)
        {
            ClearSelection();
        }
        else
        {
            SelectPreviewBox(boxId);
        }
    }

    private async Task EnterEditModeAsync()
    {
        if (IsEditMode)
        {
            return;
        }

        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            Status = "该题录没有可编辑的文档实例。";
            return;
        }

        if (IsViewingHistoricalRevision)
        {
            Status = "当前正在查看历史版本，请重新加载页面后再进入编辑模式。";
            return;
        }

        if (_currentPageId is not { } pageId)
        {
            Status = "请先加载需要编辑的页面。";
            return;
        }

        DocumentInstanceId docId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        int generation = _renderGeneration;
        IPageContentUseCases content = await PageContentAsync();
        Result<PageEditStart> start = await content.BeginPageEditAsync(docId, pageId, _workspaceCancellation.Token);
        if (start.IsFailure)
        {
            if (!IsStaleGeneration(generation) && IsCurrentManualOwner(content))
            {
                Status = $"无法进入编辑模式：{start.ErrorMessage}";
            }

            return;
        }

        bool adopted = false;
        try
        {
            if (generation != _renderGeneration || _currentPageId != pageId || !IsCurrentManualOwner(content) ||
                !content.IsCurrent(start.Value.Baseline))
            {
                return;
            }

            Result adoption = content.AdoptPageEdit(start.Value.Session.SessionId);
            if (adoption.IsFailure)
            {
                return;
            }

            _editContent = content;
            // Legacy native OCR uses the SAME Core session/draft on the document's already-captured runtime.
            _editServices = _documentServices;
            EditSessionId = start.Value.Session.SessionId;
            _draftRevisionId = start.Value.Session.DraftRevisionId;
            _editBaseline = start.Value.Baseline.Boxes;
            DraftContentDiffers = false;
            IsEditMode = true;
            IsSidebarOpen = true;
            SetActiveTool(PdfWorkspaceTool.Select);
            adopted = true;
            await ReloadAsync();
        }
        finally
        {
            if (!adopted)
            {
                await content.DiscardPageEditAsync(start.Value.Session.SessionId);
            }
        }
    }

    private async Task SaveAndExitAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (EditSessionId is null)
        {
            return;
        }

        if (!await CommitEditSessionAsync())
        {
            return;
        }

        await ReloadAsync();
    }

    private async Task CancelEditModeAsync()
    {
        if (!await DiscardEditSessionAsync())
        {
            return;
        }

        await ReloadAsync();
    }

    /// <summary>
    /// Resolves the current page's edit session before a page or sidebar transition. An
    /// untouched draft is discarded silently; a real edit prompts save/discard/cancel and
    /// only proceeds on success. A false return leaves the session, page and editing state
    /// untouched.
    /// </summary>
    private async Task<bool> ConfirmLeavingEditedPageAsync()
    {
        if (!IsEditMode)
        {
            return true;
        }

        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return false;
        }

        if (EditSessionId is null)
        {
            ClearEditSessionState();
            return true;
        }

        if (!HasPendingDraftUiState && !await DraftEditsDifferFromStartAsync())
        {
            return await DiscardEditSessionAsync();
        }

        ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "未保存的编辑",
                "当前页面有未保存的编辑。是否保存后继续？",
                "保存并继续",
                "放弃更改"));
        switch (choice)
        {
            case ConfirmDialogResult.Confirm:
                return await CommitEditSessionAsync();
            case ConfirmDialogResult.Discard:
                return await DiscardEditSessionAsync();
            default:
                Status = "已取消离开；仍在编辑当前页面。";
                return false;
        }
    }

    /// <summary>
    /// Authoritative dirty check against the service: payload, geometry, tree structure,
    /// suppression, continuation and OCR adoption all land in the same working-revision box
    /// rows, so comparing the live draft against the session-start snapshot covers every edit.
    /// </summary>
    private async Task<bool> DraftEditsDifferFromStartAsync()
    {
        if (_editBaseline is not { } baseline || _draftRevisionId is not { } revisionId)
        {
            return false;
        }

        (IPageContentUseCases owner, Result<ManualPageSnapshot> read) = await ReadManualSnapshotAsync(revisionId, true);
        if (read.IsFailure || !IsCurrentManualOwner(owner) || !owner.IsCurrent(read.Value))
        {
            return true;
        }

        bool differs = !BoxFingerprintsEqual(read.Value.Boxes, baseline);
        DraftContentDiffers = differs;
        return differs;
    }

    /// <summary>Unsaved in-flight draft work that never reached the box rows (drawn but
    /// uninserted box, split in progress, local OCR candidate, merge wizard).</summary>
    private bool HasPendingDraftUiState =>
        PendingBBox is not null || SplitSource is not null || LocalOcrCandidate is not null ||
        IsMergePending;

    /// <summary>Commits the draft and, on success only, tears down the edit session state.</summary>
    private async Task<bool> CommitEditSessionAsync()
    {
        if (HasPendingDraftUiState)
        {
            Status = "请先完成或取消当前边界框操作，再保存页面。";
            return false;
        }

        if (EditSessionId is not { } sessionId)
        {
            return true;
        }

        IPageContentUseCases content =
            _editContent ?? throw new InvalidOperationException("编辑会话所属的书库服务不可用。");
        Result<DocumentTreeRevision> result =
            await content.CommitPageEditAsync(sessionId);
        if (EditSessionId != sessionId || !IsCurrentManualOwner(content))
        {
            return false;
        }

        if (result.IsFailure)
        {
            Status = $"保存失败：{result.ErrorMessage}";
            return false;
        }

        ClearEditSessionState();
        return true;
    }

    /// <summary>Discards the draft and, on success only, tears down the edit session state.</summary>
    private async Task<bool> DiscardEditSessionAsync()
    {
        if (!await DiscardDraftAsync())
        {
            return false;
        }

        ClearEditSessionState();
        return true;
    }

    private void ClearEditSessionState()
    {
        IsEditMode = false;
        _draftRevisionId = null;
        _editBaseline = null;
        DraftContentDiffers = false;
        EditSessionId = null;
        _editServices = null;
        _editContent = null;
        ClearPendingBox();
        ClearSplit();
        ClearLocalOcrCandidate();
        CancelContinuationPick();
        ClearMerge();
    }

    private static bool BoxFingerprintsEqual(IReadOnlyList<DocumentBox> first,
        IReadOnlyList<DocumentBox> second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        return first.Select(BoxFingerprint).OrderBy(fingerprint => fingerprint, StringComparer.Ordinal)
            .SequenceEqual(
                second.Select(BoxFingerprint).OrderBy(fingerprint => fingerprint, StringComparer.Ordinal));
    }

    /// <summary>
    /// Canonical comparison key covering every persisted box field. Payloads serialize through
    /// JSON so content and annotation differences compare by value — record equality would
    /// compare the annotation list by reference and report false edits on untouched sessions.
    /// </summary>
    private static string BoxFingerprint(DocumentBox box)
    {
        return string.Join('',
            box.BoxId.Value.ToString("N"),
            box.ParentBoxId?.Value.ToString("N"),
            box.NextSiblingBoxId?.Value.ToString("N"),
            box.BoxType,
            box.SubType,
            box.BBox.X.ToString("R", CultureInfo.InvariantCulture),
            box.BBox.Y.ToString("R", CultureInfo.InvariantCulture),
            box.BBox.Width.ToString("R", CultureInfo.InvariantCulture),
            box.BBox.Height.ToString("R", CultureInfo.InvariantCulture),
            box.Payload is null ? null : JsonSerializer.Serialize(box.Payload, box.Payload.GetType()),
            box.HeadingLevel,
            box.CodeLanguage,
            box.Confidence?.ToString("R", CultureInfo.InvariantCulture),
            box.Suppressed,
            box.ContinuesFromBoxId?.Value.ToString("N"),
            box.ContinuationState);
    }

    private async Task LoadPageRevisionsAsync(DocumentInstanceId documentInstanceId,
        PageId pageId, int? generation = null)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        IPageContentUseCases content = await PageContentAsync();
        Result<IReadOnlyList<DocumentTreeRevision>> revisions =
            await content.ListRevisionsAsync(documentInstanceId, pageId);
        if (IsStaleGeneration(generation) || !IsCurrentManualOwner(content) || _currentPageId != pageId)
        {
            // Superseded while listing: leave the newer page's revision rows untouched.
            return;
        }

        if (revisions.IsFailure)
        {
            PageRevisions.Clear();
            return;
        }

        // Build the rows locally and swap the collection in only after the generation
        // re-check, so a superseded load never clears or replaces the newer page's rows.
        List<PageRevisionViewModel> rows = revisions.Value
            .Select(revision => new PageRevisionViewModel(revision, ViewPageRevisionAsync, RevertPageRevisionAsync))
            .ToList();
        HistoryRowMetadata.Apply(
            rows,
            row => row.RevisionId.ToString(),
            row => row.RevertedFromRevisionId,
            (row, isNewest, isOldest, revertOffset) =>
            {
                row.IsNewest = isNewest;
                row.IsOldest = isOldest;
                row.RevertRowOffset = revertOffset;
            });

        PageRevisions.Clear();
        foreach (PageRevisionViewModel row in rows)
        {
            PageRevisions.Add(row);
        }
    }

    private async Task ViewPageRevisionAsync(PageRevisionViewModel revision)
    {
        if (IsEditMode)
        {
            Status = "请先提交或放弃当前页面草稿，再查看历史版本。";
            return;
        }

        if (_currentPageId is null || string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            Status = "请先加载页面。";
            return;
        }

        BoundingBoxes.Clear();
        PreviewBlocks.Clear();
        ResetTranslationState();
        ReadingScene = null;
        SelectedBox = null;
        IsViewingHistoricalRevision = true;
        _currentRevisionId = revision.RevisionId;
        PushPluginViewPageUri();
        await LoadBoxesIntoViewAsync(revision.RevisionId, false);
        Status = $"正在查看历史版本 {revision.RevisionId}（来源：{revision.Source}）。重新加载页面可返回当前版本。";
    }

    private async Task RevertPageRevisionAsync(PageRevisionViewModel revision)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        if (IsEditMode)
        {
            Status = "请先提交或放弃当前页面草稿，再恢复历史版本。";
            return;
        }

        if (_currentPageId is null || string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            Status = "请先加载页面。";
            return;
        }

        ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "恢复历史版本",
                $"确定要将此页面恢复到版本 {revision.RevisionId} 吗？这将创建一个新的提交，不会删除后续版本。",
                "恢复",
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        IPageContentUseCases content = await PageContentAsync();
        DocumentInstanceId documentInstanceId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
        PageId pageId = _currentPageId.Value;
        DocumentTreeRevisionId revisionId = revision.RevisionId;
        int generation = _renderGeneration;
        Result<DocumentTreeRevision> result = await content.RevertToRevisionAsync(
            documentInstanceId, pageId, revisionId);
        if (generation != _renderGeneration || !IsCurrentManualOwner(content) || _currentPageId != pageId)
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"恢复版本失败：{result.ErrorMessage}";
            return;
        }

        IsViewingHistoricalRevision = false;
        await RenderCurrentPageAsync();
        Status = $"已恢复到版本 {result.Value.TreeRevisionId}（来源：{result.Value.Source}）。";
    }

    // ── Whole-book reading mode (B1) ─────────────────────────────────────────────
    // The PDF workspace's secondary "read the whole book" surface. Entering swaps the
    // toolbar+canvas+sidebar layout for a single streaming read-only ReadingView that renders
    // the document's committed page content from the page the user was viewing, streaming the
    // surrounding pages on demand so the reading flow stays anchored. Font family and size
    // are tuned live and persisted through MainWindowViewModel.SaveReadingFont.

    public const string SystemDefaultReadingFontLabel = "系统默认";

    // Initial window around the current page: enough context behind for the reader to scroll up,
    // a longer run ahead because reading is mostly forward. Scrolling near an edge pulls the next
    // batch of the same size, so a large book never compiles all at once.
    private const int BookReadingInitialBehind = 2;
    private const int BookReadingInitialAhead = 8;
    private const int BookReadingBatchSize = 8;

    /// <summary>Raised once when reading mode is entered, before any page arrives, so the view can
    /// reset the editor, apply the current font and zero the scroll offset. Also raised by
    /// <see cref="ReplayBookReading"/> when a recreated view re-attaches.</summary>
    public event Action? BookReadingStarted;

    /// <summary>Raised on the UI thread for each delivered page. The view appends non-prepended
    /// pages and front-inserts (with scroll compensation) the prepended ones; the view model owns
    /// the delivery order so page order is preserved without the view tracking block counts.</summary>
    public event Action<BookReadingPage>? BookReadingPageReady;

    /// <summary>Raised on the UI thread when the initial window has been fully delivered (inside
    /// the serial pipeline, before the prefetch guard lifts) and when <see cref="ReplayBookReading"/>
    /// finishes, so the view can snap the scroll offset to the start page it has been tracking.
    /// Anchoring while the guard is still up keeps the trailing layout scroll events from
    /// cascading backward prefetch requests to page zero.</summary>
    public event Action? BookReadingAnchorRequested;

    /// <summary>Test seam: when set, the workspace builds the reading stream from this factory
    /// instead of constructing a real <see cref="BookReadingStream"/> from the Library session. The
    /// substituted stream ignores the services argument, so a unit test can drive page ordering
    /// and progress text without opening a real database.</summary>
    internal Func<HostServices, IBookReadingStream>? BookReadingStreamFactory { get; set; }

    /// <summary>Test seam: overrides the page the reading session starts at. The workspace's own
    /// page index is private, so a test cannot otherwise enter reading mode on a non-zero start
    /// page. Null uses the workspace's current page.</summary>
    internal int? BookReadingStartPageOverride { get; set; }

    public AsyncCommand EnterBookReadingCommand { get; }
    public RelayCommand ExitBookReadingCommand { get; }
    public RelayCommand BookReadingResetFontSizeCommand { get; }

    [ObservableProperty] public partial bool IsBookReadingMode { get; private set; }

    [ObservableProperty] public partial string BookReadingProgressText { get; private set; } = string.Empty;

    /// <summary>Whether reading mode shows the translation pane beside the source pane. Off by
    /// default, so the single-pane reading surface is byte-for-byte the pre-compare behavior;
    /// toggling it on pairs source and translation blocks in the selected compare layout.</summary>
    [ObservableProperty]
    public partial bool IsTranslationCompareVisible { get; private set; }

    /// <summary>Runtime compare layout: side-by-side (matched source/translation block tops) or
    /// stacked (translation beneath its source paragraph, immersive-translate style). Read from
    /// the persisted 设置 → 外观与显示 → 阅读模式 preference at construction; the reading view
    /// re-flows when it changes.</summary>
    [ObservableProperty]
    public partial ReadingCompareMode BookReadingCompareMode { get; set; } = ReadingCompareMode.SideBySide;

    private static ReadingCompareMode PersistedToCompareMode(string? persisted)
    {
        return UiPreferences.NormalizeReadingCompareMode(persisted) == UiPreferences.ReadingCompareModeStacked
            ? ReadingCompareMode.Stacked
            : ReadingCompareMode.SideBySide;
    }

    /// <summary>The zero-based page the reading session anchored on; the view resolves its
    /// measured top for the initial scroll snap.</summary>
    [ExcludeFromDerivedGeneration]
    internal int BookReadingStartPageForBadge => _bookReadingStartIndex;

    /// <summary>Live reading font size in points, clamped to [10, 28]. Setting it persists
    /// immediately through <see cref="MainWindowViewModel.SaveReadingFont"/> so the choice
    /// survives a restart, and raises so the view re-stamps the editor runs.</summary>
    [ObservableProperty]
    public partial double BookReadingFontSize { get; set; }

    partial void OnBookReadingFontSizeChanged(double value)
    {
        double clamped = ReadingFontCatalog.ClampSize(value);
        if (Math.Abs(value - clamped) > double.Epsilon)
        {
            BookReadingFontSize = clamped;
            return;
        }

        if (!_isConstructing)
        {
            _main.SaveReadingFont(DisplayToPersistedFontFamily(BookReadingFontFamily), clamped);
        }

        Raise(nameof(BookReadingFontSizeText));
    }

    [ExcludeFromDerivedGeneration] public string BookReadingFontSizeText => $"{Math.Round(BookReadingFontSize):0}pt";

    /// <summary>Display label of the selected reading font family. The first entry of
    /// <see cref="BookReadingFontFamilies"/> is <see cref="SystemDefaultReadingFontLabel"/>
    /// and maps to the persisted empty string. Setting it persists immediately.</summary>
    [ObservableProperty]
    public partial string BookReadingFontFamily { get; set; } = string.Empty;

    partial void OnBookReadingFontFamilyChanged(string value)
    {
        string normalized = (value ?? string.Empty).Trim();
        if (value != normalized)
        {
            BookReadingFontFamily = normalized;
            return;
        }

        if (!_isConstructing)
        {
            _main.SaveReadingFont(DisplayToPersistedFontFamily(normalized), BookReadingFontSize);
        }
    }

    /// <summary>Picker source for the reading font family: the system-default label first, then
    /// the host's installed font family names de-duplicated and sorted. Built lazily on first
    /// access so the view model constructor never touches the Avalonia font manager.</summary>
    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<string> BookReadingFontFamilies
    {
        get
        {
            _bookReadingFontFamilies ??= BuildBookReadingFontFamilies();
            return _bookReadingFontFamilies;
        }
    }

    [ExcludeFromDerivedGeneration] internal bool BookReadingInitialWindowPending => _bookReadingInitialWindowPending;

    /// <summary>The page index currently at the reading viewport centre; drives the whole-book
    /// media cache's keep-window. Updated by the view as the reader scrolls.</summary>
    [ExcludeFromDerivedGeneration]
    internal int BookReadingVisiblePage { get; set; }

    /// <summary>Renders one page of the current document instance to an in-memory bitmap for the
    /// whole-book reading media blocks. Used by <see cref="BookReadingImageSource"/>; the caller
    /// owns the returned bitmap. Returns null when the page cannot be rendered.</summary>
    internal async Task<Bitmap?> RenderBookReadingPageAsync(int pageIndex, CancellationToken cancellationToken)
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return null;
        }

        if (_bookReadingDocumentInstanceId is not { } documentInstanceId ||
            _bookReadingStream is not { } currentStream)
        {
            return null;
        }

        try
        {
            BookReadingStream stream =
                currentStream as BookReadingStream ?? new BookReadingStream(await _getUseCases());
            DocumentPageImage? image;
            if (PageRenderPreviewHandler is { } handler)
            {
                PageId? pageId = await stream.GetPageIdAsync(documentInstanceId, pageIndex, cancellationToken);
                if (pageId is not { } id)
                {
                    return null;
                }

                Result<DocumentPageImage> preview = await RenderLegacyTestPreviewAsync(handler,
                    new DocumentPageImageRequest(documentInstanceId, id), cancellationToken);
                image = preview.IsSuccess ? preview.Value : null;
            }
            else
            {
                image = await stream.RenderPageAsync(documentInstanceId, pageIndex, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return image is not null && ReferenceEquals(_bookReadingStream, currentStream) ? CreateBitmap(image) : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, nameof(PdfWorkspaceViewModel),
                nameof(RenderBookReadingPageAsync));
            return null;
        }
    }

    private async Task EnterBookReadingAsync()
    {
        if (IsBookReadingMode)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Item.DocumentInstanceId))
        {
            Status = "该题录没有可阅读的文档实例。";
            return;
        }

        _bookReadingCancellation?.Cancel();
        _bookReadingCancellation?.Dispose();
        CancellationTokenSource cancellation = new();
        _bookReadingCancellation = cancellation;
        CancellationToken token = cancellation.Token;

        IsBookReadingMode = true;
        BookReadingProgressText = "正在准备阅读视图...";
        // Reset the session cache before announcing the start so the view is empty and the only
        // pages it ever sees are the ones this session delivers or replays.
        _bookReadingDelivered.Clear();
        _bookReadingLoaded.Clear();
        BookReadingStarted?.Invoke();

        try
        {
            IBookReadingStream stream;
            if (BookReadingStreamFactory is { } factory)
            {
                // Test seam: the substituted stream ignores the services argument, so a unit test
                // can drive page ordering without opening a real database.
                stream = factory(null!);
            }
            else
            {
                ILibraryUseCases useCases = await _getUseCases();
                HostServices? local = useCases.Kind == LibrarySessionKind.Local && _main.HasOpenRuntimeDatabase
                    ? await _main.ServicesAsync()
                    : null;
                stream = new BookReadingStream(useCases, local?.PageTranslations, local?.Markdown);
            }

            // The stream lives for the whole session: on-demand windows reuse it until exit, so
            // the cancellation source is not disposed here (ExitBookReading owns its lifetime).
            token.ThrowIfCancellationRequested();
            DocumentInstanceId documentInstanceId = DocumentInstanceId.Parse(Item.DocumentInstanceId);
            _bookReadingDocumentInstanceId = documentInstanceId;
            _bookReadingStream = stream;
            IReadOnlyList<int> indices = await Task
                .Run(() => stream.ListPageIndicesAsync(documentInstanceId, token), token)
                .ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (indices.Count == 0)
            {
                BookReadingProgressText = "该文档没有可阅读的页面。";
                return;
            }

            _bookReadingIndices = indices.ToArray();
            int start = Math.Clamp(BookReadingStartPageOverride ?? PageIndex, 0, _bookReadingIndices.Length - 1);
            _bookReadingStartIndex = start;
            _bookReadingLo = start;
            _bookReadingHi = start;
            int lo = Math.Max(0, start - BookReadingInitialBehind);
            int hi = Math.Min(_bookReadingIndices.Length - 1, start + BookReadingInitialAhead);

            // The view derives a prepend's insertion offset from the already-recorded page with
            // the next higher index, so the start page and everything after it must arrive first:
            // {start} ∪ (start..hi] ∪ [lo..start).
            List<int> ordered = [start];
            ordered.AddRange(Enumerable.Range(start + 1, Math.Max(0, hi - start)));
            ordered.AddRange(Enumerable.Range(lo, start - lo));
            _bookReadingPlannedLo = lo;
            _bookReadingPlannedHi = hi;
            _bookReadingInitialWindowPending = true;
            try
            {
                await EnqueueBookReadingBatchAsync(
                    stream,
                    documentInstanceId,
                    ordered,
                    token,
                    () => _bookReadingInitialWindowPending = false,
                    () => Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (IsBookReadingMode)
                        {
                            BookReadingAnchorRequested?.Invoke();
                        }
                    }).GetTask()).ConfigureAwait(true);
            }
            finally
            {
                _bookReadingInitialWindowPending = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Exiting reading mode cancels the in-flight load; progress is cleared by ExitBookReading.
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            BookReadingProgressText = string.Empty;
            Status = $"阅读模式加载失败：{exception.Message}";
            _main.ReportError($"阅读模式加载失败：{exception.Message}");
        }
    }

    /// <summary>Loads the pages in the caller-supplied order, delivering each to the view as it
    /// finishes. Order is the caller's responsibility: a prepend must not be delivered before the
    /// page that follows it, or the view cannot compute its insertion offset. Batches are
    /// serialized sequentially through Rx Concat so batches never overlap.</summary>
    private async Task LoadBookReadingPagesAsync(
        IBookReadingStream stream,
        DocumentInstanceId documentInstanceId,
        IEnumerable<int> orderedIndices,
        CancellationToken token)
    {
        foreach (int pageIndex in orderedIndices)
        {
            token.ThrowIfCancellationRequested();
            if (_bookReadingLoaded.Contains(pageIndex))
            {
                continue;
            }

            int total = _bookReadingIndices.Length;
            BookReadingPage page = await Task.Run(() => stream.LoadPageAsync(
                    documentInstanceId, pageIndex, total, token), token)
                .ConfigureAwait(true);
            await DeliverBookReadingPageAsync(page).ConfigureAwait(true);
            _bookReadingLo = Math.Min(_bookReadingLo, page.PageIndex);
            _bookReadingHi = Math.Max(_bookReadingHi, page.PageIndex);
        }
    }

    private async Task DeliverBookReadingPageAsync(BookReadingPage raw)
    {
        BookReadingPage page = raw with { IsPrepend = raw.PageIndex < _bookReadingStartIndex };
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!IsBookReadingMode)
            {
                return;
            }

            _bookReadingDelivered.Add(page);
            _bookReadingLoaded.Add(page.PageIndex);
            BookReadingProgressText = _bookReadingLoaded.Count >= _bookReadingIndices.Length
                ? string.Empty
                : $"已加载 {_bookReadingLoaded.Count}/{_bookReadingIndices.Length} 页";
            BookReadingPageReady?.Invoke(page);
        });
    }

    /// <summary>Loads the next window of pages after the highest page delivered so far. Called by
    /// the view when the reader scrolls near the bottom; a no-op at the end of the book, while the
    /// initial window is loading, or outside reading mode. Requests enqueue onto a serial (Concat)
    /// pipeline, so batches load one at a time without overlap or loss. Never throws: a failed batch
    /// sets the status line and leaves reading mode usable.</summary>
    public Task RequestBookReadingForwardAsync()
    {
        if (!IsBookReadingMode || _bookReadingInitialWindowPending || _bookReadingStream is not { } stream ||
            _bookReadingDocumentInstanceId is not { } documentInstanceId ||
            _bookReadingPlannedHi >= _bookReadingIndices.Length - 1)
        {
            return Task.CompletedTask;
        }

        int lo = _bookReadingPlannedHi + 1;
        int hi = Math.Min(_bookReadingIndices.Length - 1, _bookReadingPlannedHi + BookReadingBatchSize);
        _bookReadingPlannedHi = hi;

        List<int> ordered = [];
        for (int i = lo; i <= hi; i++)
        {
            ordered.Add(i);
        }

        CancellationToken token = _bookReadingCancellation?.Token ?? CancellationToken.None;
        return EnqueueBookReadingBatchAsync(stream, documentInstanceId, ordered, token);
    }

    /// <summary>Loads the window of pages before the lowest page delivered so far. Called by the
    /// view when the reader scrolls near the top; a no-op at the start of the book, while the
    /// initial window is loading, or outside reading mode. Requests enqueue onto the same serial
    /// (Concat) pipeline as forward loads.</summary>
    public Task RequestBookReadingBackwardAsync()
    {
        if (!IsBookReadingMode || _bookReadingInitialWindowPending || _bookReadingStream is not { } stream ||
            _bookReadingDocumentInstanceId is not { } documentInstanceId ||
            _bookReadingPlannedLo <= 0)
        {
            return Task.CompletedTask;
        }

        int hi = _bookReadingPlannedLo - 1;
        int lo = Math.Max(0, _bookReadingPlannedLo - BookReadingBatchSize);
        _bookReadingPlannedLo = lo;

        List<int> ordered = [];
        for (int i = lo; i <= hi; i++)
        {
            ordered.Add(i);
        }

        CancellationToken token = _bookReadingCancellation?.Token ?? CancellationToken.None;
        return EnqueueBookReadingBatchAsync(stream, documentInstanceId, ordered, token);
    }

    private Task EnqueueBookReadingBatchAsync(
        IBookReadingStream stream,
        DocumentInstanceId documentInstanceId,
        IReadOnlyList<int> orderedIndices,
        CancellationToken callerToken,
        Action? onCompleted = null,
        Func<Task>? onSuccessAsync = null)
    {
        if (!IsBookReadingMode)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sessionToken = _bookReadingCancellation?.Token ?? CancellationToken.None;

        _bookReadingSubject.OnNext(async streamToken =>
        {
            if (!IsBookReadingMode || sessionToken.IsCancellationRequested || callerToken.IsCancellationRequested)
            {
                try
                {
                    onCompleted?.Invoke();
                }
                finally
                {
                    tcs.TrySetCanceled();
                }

                return;
            }

            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(streamToken, sessionToken, callerToken);
            try
            {
                await LoadBookReadingPagesAsync(stream, documentInstanceId, orderedIndices, linked.Token)
                    .ConfigureAwait(true);
                if (onSuccessAsync is not null)
                {
                    await onSuccessAsync().ConfigureAwait(true);
                }

                onCompleted?.Invoke();
                tcs.TrySetResult();
            }
            catch (OperationCanceledException)
            {
                onCompleted?.Invoke();
                tcs.TrySetCanceled();
            }
            catch (Exception ex)
            {
                Status = $"阅读模式加载失败：{ex.Message}";
                _main.ReportError($"阅读模式加载失败：{ex.Message}");
                onCompleted?.Invoke();
                tcs.TrySetResult();
            }
        });

        return tcs.Task;
    }

    /// <summary>Re-raises the start event and every page delivered so far in ascending page
    /// order, so a view recreated by a tab switch repopulates without a reload. In-flight loads
    /// keep delivering through the live events; the loaded-page set keeps late arrivals from
    /// duplicating what the replay already restored.</summary>
    public void ReplayBookReading()
    {
        if (!IsBookReadingMode)
        {
            return;
        }

        BookReadingStarted?.Invoke();
        foreach (BookReadingPage page in _bookReadingDelivered.OrderBy(page => page.PageIndex))
        {
            BookReadingPageReady?.Invoke(page);
        }

        BookReadingAnchorRequested?.Invoke();
    }

    private void ExitBookReading()
    {
        _bookReadingCancellation?.Cancel();
        _bookReadingCancellation?.Dispose();
        _bookReadingCancellation = null;
        _bookReadingStream = null;
        _bookReadingDocumentInstanceId = null;
        _bookReadingDelivered.Clear();
        _bookReadingLoaded.Clear();
        _bookReadingIndices = [];
        _bookReadingPlannedLo = 0;
        _bookReadingPlannedHi = 0;
        _bookReadingLo = 0;
        _bookReadingHi = 0;
        _bookReadingInitialWindowPending = false;
        BookReadingProgressText = string.Empty;
        IsBookReadingMode = false;
    }

    /// <summary>Exits reading mode and navigates the PDF workbench to the given zero-based page,
    /// so the user can fix what they spotted while reading. Invoked from the rail badges.</summary>
    internal async Task ExitBookReadingToPageAsync(int pageIndex)
    {
        ExitBookReading();
        await GoToPageAsync(pageIndex + 1);
    }

    /// <summary>Leaves reading mode, enters edit mode on the page that owns the first selected box
    /// and opens that box in the editor dialog. Invoked from the reading surface's 编辑选中文本
    /// context command; the box ids come from the selection in reading order.</summary>
    internal async Task EditBookReadingSelectionAsync(IReadOnlyList<DocumentBoxId> boxIds, int pageIndex)
    {
        if (boxIds.Count == 0 || IsEditMode)
        {
            return;
        }

        ExitBookReading();
        if (pageIndex >= 0)
        {
            await GoToPageAsync(pageIndex + 1);
        }

        await EnterEditModeAsync();
        if (!IsEditMode)
        {
            // EnterEditModeAsync already reported why the edit session could not start.
            return;
        }

        PdfBBoxViewModel? box = BoundingBoxes.FirstOrDefault(candidate => candidate.BoxId == boxIds[0]);
        if (box is null)
        {
            Status = "未能在当前页面找到选中文本对应的边界框。";
            return;
        }

        SelectBox(box, false);
        await OpenBoxEditorAsync(box);
    }

    private static IReadOnlyList<string> BuildBookReadingFontFamilies()
    {
        List<string> names = [SystemDefaultReadingFontLabel];
        try
        {
            List<string> systemFonts = FontManager.Current.SystemFonts
                .Select(static font => font.Name)
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToList();
            names.AddRange(systemFonts);
        }
        catch (InvalidOperationException)
        {
            // Headless or uninitialized platforms expose no font manager; the system-default
            // entry stays as the only choice until the UI host initializes Avalonia.
        }

        return names.AsReadOnly();
    }

    // The persisted form uses the empty string for the system default; the view binds the combo
    // box to the localized label, so the two helpers below cross-map at the read/write boundaries.
    private static string FamilyToDisplay(string? persisted)
    {
        return string.IsNullOrWhiteSpace(persisted) ? SystemDefaultReadingFontLabel : persisted!.Trim();
    }

    private static string DisplayToPersistedFontFamily(string? display)
    {
        if (string.IsNullOrWhiteSpace(display) ||
            string.Equals(display, SystemDefaultReadingFontLabel, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return display.Trim();
    }

    // The sidebar reading surface shows exactly one physical page, so every media block shares one
    // image key: the current page bitmap. Scene building stamps this key onto each media region.
    private const string ReadingPageImageKey = "page";

    // Reading-view media previews are the current page's in-memory render bitmap (the same pixels
    // the raster pane shows). Media blocks carry their normalized BBox region, so the reading view
    // draws the box's page region straight out of this bitmap — including when the box has no
    // MediaBoxPayload.AssetId. No cropped image file is produced. The bitmap is the workspace's
    // own Image instance: the source never disposes it (the workspace replaces it on page change).
    private sealed class CurrentPageImageSource(Func<Bitmap?> currentImage) : IReadingImageSource
    {
        public Task<IImage?> LoadImageAsync(string imageKey, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(imageKey, ReadingPageImageKey, StringComparison.Ordinal))
            {
                return Task.FromResult<IImage?>(null);
            }

            return Task.FromResult<IImage?>(currentImage());
        }
    }
}

/// <summary>接续源框候选：页码（一基）、框 ID、本框文字预览与选择命令。</summary>
public sealed record ContinuationSourceCandidate(
    int PageNumber,
    DocumentBoxId BoxId,
    string Preview,
    bool IsCurrentPage)
{
    public AsyncCommand ChooseCommand { get; set; } = null!;

    public string Display => $"第 {PageNumber} 页{(IsCurrentPage ? "（本页）" : string.Empty)} · {Preview}";
}
