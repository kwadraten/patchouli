using System.Text;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Rendering;
using Avalonia.Threading;
using Avalonia.Utilities;
using Avalonia.VisualTree;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;

namespace Patchouli.Reading;

public sealed class ReadingView : Control, ICustomHitTest
{
    private const double BodyBlockGap = 8;
    private const double HeadingTopGap = 16;
    private const double CodePadding = 8;
    private const double EquationPadding = 6;
    private const double MediaPadding = 12;
    private const double MediaCaptionGap = 6;
    private const double PlaceholderPadding = 6;
    private const double MaxMediaImageHeight = 240;
    private const double TableCellPadX = 6;
    private const double TableCellPadY = 4;
    private const double MinColumnWidth = 36;
    private const double FallbackWidth = 600;
    private const double CompareGutter = 20;
    private const double StackedInnerGap = 4;
    private const double StackedTranslationIndent = 12;

    private static readonly FontFamily MonospaceFont = new("Consolas, Menlo, monospace");

    private static readonly ImmutableSolidColorBrush FallbackForeground = new(Color.Parse("#1B1C1C"));
    private static readonly ImmutableSolidColorBrush FallbackMuted = new(Color.Parse("#484553"));
    private static readonly ImmutableSolidColorBrush FallbackSurfaceHigh = new(Color.Parse("#E9E8E7"));
    private static readonly ImmutableSolidColorBrush FallbackOutline = new(Color.Parse("#CAC4D5"));
    private static readonly ImmutableSolidColorBrush FallbackCodeBackground = new(Color.Parse("#ECE6F0"));
    private static readonly ImmutableSolidColorBrush FallbackLink = new(Color.Parse("#553BB5"));
    private static readonly ImmutableSolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    public static readonly StyledProperty<ReadingScene?> SourceSceneProperty =
        AvaloniaProperty.Register<ReadingView, ReadingScene?>(nameof(SourceScene));

    public static readonly StyledProperty<ReadingScene?> TranslationSceneProperty =
        AvaloniaProperty.Register<ReadingView, ReadingScene?>(nameof(TranslationScene));

    public static readonly StyledProperty<ReadingCompareMode> CompareModeProperty =
        AvaloniaProperty.Register<ReadingView, ReadingCompareMode>(nameof(CompareMode),
            ReadingCompareMode.SideBySide);

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<ReadingView, double>(nameof(FontSize), 14);

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<ReadingView, FontFamily>(nameof(FontFamily), FontFamily.Default);

    public static readonly StyledProperty<DocumentBoxId?> SelectedBoxIdProperty =
        AvaloniaProperty.Register<ReadingView, DocumentBoxId?>(nameof(SelectedBoxId));

    public static readonly StyledProperty<IReadingImageSource?> ImageSourceProperty =
        AvaloniaProperty.Register<ReadingView, IReadingImageSource?>(nameof(ImageSource));

    public static readonly StyledProperty<IBrush?> SelectionAccentBrushProperty =
        AvaloniaProperty.Register<ReadingView, IBrush?>(nameof(SelectionAccentBrush));

    public static readonly StyledProperty<bool> CanEditSelectionProperty =
        AvaloniaProperty.Register<ReadingView, bool>(nameof(CanEditSelection));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<ReadingView, bool>(nameof(IsActive), true);

    static ReadingView()
    {
        SourceSceneProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.OnSceneChanged());
        TranslationSceneProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.OnSceneChanged());
        CompareModeProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.OnLayoutInputChanged());
        FontSizeProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.OnLayoutInputChanged());
        FontFamilyProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.OnLayoutInputChanged());
        SelectedBoxIdProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.InvalidateVisual());
        ImageSourceProperty.Changed.AddClassHandler<ReadingView>((view, _) => view.OnImageSourceChanged());
        SelectionAccentBrushProperty.Changed.AddClassHandler<ReadingView>((view, _) =>
            view.InvalidateVisual());
        IsActiveProperty.Changed.AddClassHandler<ReadingView>((view, change) =>
            view.OnActiveChanged(change.GetNewValue<bool>()));
    }

    public ReadingView()
    {
        Focusable = true;
        _contextFlyout.Items.Add(_copyItem);
        _contextFlyout.Items.Add(_editItem);
        _copyItem.Click += OnCopyItemClick;
        _editItem.Click += OnEditItemClick;
        ContextRequested += OnContextRequested;
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public ReadingScene? SourceScene
    {
        get => GetValue(SourceSceneProperty);
        set => SetValue(SourceSceneProperty, value);
    }

    public ReadingScene? TranslationScene
    {
        get => GetValue(TranslationSceneProperty);
        set => SetValue(TranslationSceneProperty, value);
    }

    public ReadingCompareMode CompareMode
    {
        get => GetValue(CompareModeProperty);
        set => SetValue(CompareModeProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public DocumentBoxId? SelectedBoxId
    {
        get => GetValue(SelectedBoxIdProperty);
        set => SetValue(SelectedBoxIdProperty, value);
    }

    public IReadingImageSource? ImageSource
    {
        get => GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    public IBrush? SelectionAccentBrush
    {
        get => GetValue(SelectionAccentBrushProperty);
        set => SetValue(SelectionAccentBrushProperty, value);
    }

    public bool CanEditSelection
    {
        get => GetValue(CanEditSelectionProperty);
        set => SetValue(CanEditSelectionProperty, value);
    }

    public event EventHandler? Measured;

    public event EventHandler<ReadingBlockActivation>? BlockClicked;

    public event EventHandler<ReadingEditSelectionRequest>? EditSelectionRequested;

    public event EventHandler<ReadingLinkActivation>? LinkClicked;

    public ReadingSelection? Selection => _selection;

    public bool HasSelection => _selection is { IsEmpty: false };

    private ImmutableSolidColorBrush _foreground = FallbackForeground;
    private ImmutableSolidColorBrush _muted = FallbackMuted;
    private ImmutableSolidColorBrush _surfaceHigh = FallbackSurfaceHigh;
    private ImmutableSolidColorBrush _outline = FallbackOutline;
    private ImmutableSolidColorBrush _codeBackground = FallbackCodeBackground;
    private ImmutableSolidColorBrush _link = FallbackLink;
    private ImmutablePen _gridPen = new(FallbackOutline, 1);
    private ImmutablePen _dividerPen = new(FallbackOutline, 1);

    private ImmutableSolidColorBrush? _selectionFill;
    private ImmutableSolidColorBrush? _selectionBar;
    private Color _selectionAccentColor;

    private readonly List<BlockLayout> _sourceBlocks = [];
    private readonly List<BlockLayout> _translationBlocks = [];
    private double _totalHeight;
    private double _layoutWidth = -1;
    private bool _layoutValid;

    private ReadingSelection? _selection;

    private bool _selecting;

    private string? _pressedLinkUrl;

    private readonly MenuFlyout _contextFlyout = new();
    private readonly MenuItem _copyItem = new() { Header = ReadingText.Get("Copy") };
    private readonly MenuItem _editItem = new() { Header = ReadingText.Get("EditSelection") };

    private readonly Dictionary<string, IImage> _images = new(StringComparer.Ordinal);
    private readonly HashSet<string> _imagesInFlight = new(StringComparer.Ordinal);
    private readonly HashSet<string> _imagesFailed = new(StringComparer.Ordinal);
    private CancellationTokenSource? _imageLoadCancellation;
    private IReadingImageSource? _cachedImageSource;
    private int _imageGeneration;
    private ScrollViewer? _imageScrollViewer;

    public bool HitTest(Point point)
    {
        return new Rect(Bounds.Size).Contains(point);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ResolveThemeBrushes();
        _layoutValid = false;
        if (IsActive)
        {
            _imageLoadCancellation ??= new CancellationTokenSource();
        }

        _imageScrollViewer = this.FindAncestorOfType<ScrollViewer>();
        if (_imageScrollViewer is not null)
        {
            _imageScrollViewer.ScrollChanged += OnImageScrollChanged;
        }

        InvalidateMeasure();
        InvalidateVisual();
        if (IsActive)
        {
            EnsureImageLoads();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_imageScrollViewer is not null)
        {
            _imageScrollViewer.ScrollChanged -= OnImageScrollChanged;
            _imageScrollViewer = null;
        }

        CancelImageLoads();
        ReleaseAllImages();
    }

    private void OnImageScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        InvalidateVisual();
        if (IsActive)
        {
            EnsureImageLoads();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        double width = NormalizeWidth(availableSize.Width);
        EnsureLayout(width);
        Measured?.Invoke(this, EventArgs.Empty);
        return new Size(width, _totalHeight);
    }

    public override void Render(DrawingContext context)
    {
        double width = NormalizeWidth(Bounds.Width);
        EnsureLayout(width);
        EnsureImageLoads();
        context.FillRectangle(TransparentBrush, new Rect(Bounds.Size));
        (double visibleTop, double visibleBottom) = VisibleRange();
        foreach (BlockLayout layout in AllBlocks())
        {
            if (layout.Top + layout.Height < visibleTop || layout.Top > visibleBottom)
            {
                continue;
            }

            DrawSelection(context, layout);
            DrawBlock(context, layout);
        }
    }

    public IReadOnlyList<ReadingMeasuredBlock> GetMeasuredBlocks()
    {
        EnsureLayout(_layoutWidth > 0 ? _layoutWidth : NormalizeWidth(Bounds.Width));
        List<ReadingMeasuredBlock> measured = new(_sourceBlocks.Count + _translationBlocks.Count);
        foreach (BlockLayout layout in AllBlocks())
        {
            measured.Add(new ReadingMeasuredBlock(layout.Column, layout.BlockIndex,
                new Rect(layout.Left, layout.Top, layout.Width, layout.Height),
                layout.Source.Kind, layout.Source.BoxId, layout.Source.PageIndex));
            if (layout.Source.Segments is { Count: > 0 } segments)
            {
                foreach (ReadingBlockSegment segment in segments.Skip(1))
                {
                    Rect textPosition = layout.Text is { } text && layout.Source.Text.Length > 0
                        ? text.HitTestTextPosition(Math.Clamp(segment.Start, 0, layout.Source.Text.Length - 1))
                        : new Rect(0, 0, 0, Math.Max(1, FontSize));
                    measured.Add(new ReadingMeasuredBlock(layout.Column, layout.BlockIndex,
                        new Rect(layout.Left, layout.Top + textPosition.Y, layout.Width,
                            Math.Max(1, textPosition.Height)),
                        layout.Source.Kind, segment.BoxId, segment.PageIndex));
                }
            }
        }

        return measured;
    }

    public bool TryHitTestPosition(
        Point point, out ReadingColumnRole column, out int blockIndex, out int characterIndex)
    {
        EnsureLayout(_layoutWidth > 0 ? _layoutWidth : NormalizeWidth(Bounds.Width));
        foreach (ReadingColumnRole candidate in new[] { ReadingColumnRole.Source, ReadingColumnRole.Translation })
        {
            BlockLayout? layout = FindBlockAt(candidate, point);
            if (layout is null)
            {
                continue;
            }

            column = candidate;
            blockIndex = layout.BlockIndex;
            characterIndex = HitTestCharacterIndex(layout, point);
            return true;
        }

        column = ReadingColumnRole.Source;
        blockIndex = -1;
        characterIndex = 0;
        return false;
    }

    public bool TryGetLinkAt(Point point, out string url)
    {
        return TryGetLinkAt(point, out _, out url);
    }

    private bool TryGetLinkAt(Point point, out ReadingColumnRole column, out string url)
    {
        EnsureLayout(_layoutWidth > 0 ? _layoutWidth : NormalizeWidth(Bounds.Width));
        foreach (ReadingColumnRole candidate in new[] { ReadingColumnRole.Source, ReadingColumnRole.Translation })
        {
            BlockLayout? layout = FindBlockAt(candidate, point);
            if (layout is not null && TryGetLinkInBlock(layout, point, out url))
            {
                column = candidate;
                return true;
            }
        }

        column = ReadingColumnRole.Source;
        url = string.Empty;
        return false;
    }

    private static bool TryGetLinkInBlock(BlockLayout layout, Point point, out string url)
    {
        if (layout is { Links.Count: > 0, Text: { } text })
        {
            Point local = new(point.X - layout.Left, point.Y - layout.Top);
            if (TryHitLinkSpan(text, local, layout.Links, out url))
            {
                return true;
            }
        }

        if (layout.Table is { } table)
        {
            foreach (ReadingCellLayout cell in table.Cells)
            {
                if (cell.Links is not { Count: > 0 } links)
                {
                    continue;
                }

                double cellX = layout.Left + table.ColumnWidths.Take(cell.Column).Sum();
                double cellY = layout.Top + table.RowHeights.Take(cell.Row).Sum();
                Rect bounds = new(cellX, cellY,
                    table.ColumnWidths.Skip(cell.Column).Take(cell.ColumnSpan).Sum(),
                    table.RowHeights.Skip(cell.Row).Take(cell.RowSpan).Sum());
                if (!bounds.Contains(point))
                {
                    continue;
                }

                Point local = new(point.X - cellX - TableCellPadX, point.Y - cellY - TableCellPadY);
                if (TryHitLinkSpan(cell.Text, local, links, out url))
                {
                    return true;
                }
            }
        }

        url = string.Empty;
        return false;
    }

    private static bool TryHitLinkSpan(
        TextLayout text, Point local, IReadOnlyList<ReadingLinkSpan> links, out string url)
    {
        int index = text.HitTestPoint(local).TextPosition;
        foreach (ReadingLinkSpan span in links)
        {
            if (index >= span.Start && index < span.Start + span.Length)
            {
                url = span.Url;
                return true;
            }
        }

        url = string.Empty;
        return false;
    }

    public void BeginSelection(ReadingColumnRole column, int blockIndex, int characterIndex)
    {
        ReadingTextPosition position = ClampPosition(column, blockIndex, characterIndex);
        _selection = new ReadingSelection(column, position, position);
        InvalidateVisual();
    }

    public void ExtendSelection(ReadingColumnRole column, int blockIndex, int characterIndex)
    {
        if (_selection is not { } selection)
        {
            BeginSelection(column, blockIndex, characterIndex);
            return;
        }

        ReadingTextPosition focus = column == selection.Column
            ? ClampPosition(column, blockIndex, characterIndex)
            : ClampToColumnBounds(selection.Column, blockIndex, characterIndex, selection.Start);
        _selection = selection with { Focus = focus };
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        if (_selection is not null)
        {
            _selection = null;
            InvalidateVisual();
        }
    }

    public string GetSelectedText()
    {
        if (_selection is not { } selection || selection.IsEmpty)
        {
            return string.Empty;
        }

        IReadOnlyList<BlockLayout> blocks = ColumnBlocks(selection.Column);
        ReadingTextPosition start = selection.Start;
        ReadingTextPosition end = selection.End;
        List<string> parts = [];
        for (int index = Math.Max(0, start.BlockIndex); index <= end.BlockIndex && index < blocks.Count; index++)
        {
            string text = blocks[index].PlainText;
            int from = index == start.BlockIndex ? Math.Clamp(start.CharacterIndex, 0, text.Length) : 0;
            int to = index == end.BlockIndex ? Math.Clamp(end.CharacterIndex, 0, text.Length) : text.Length;
            if (to > from)
            {
                parts.Add(text.Substring(from, to - from));
            }
        }

        return string.Join("\n", parts);
    }

    public IReadOnlyList<DocumentBoxId> GetSelectedBoxIds()
    {
        if (_selection is not { } selection)
        {
            return [];
        }

        IReadOnlyList<BlockLayout> blocks = ColumnBlocks(selection.Column);
        ReadingTextPosition start = selection.Start;
        ReadingTextPosition end = selection.End;
        List<DocumentBoxId> ids = [];
        for (int index = Math.Max(0, start.BlockIndex); index <= end.BlockIndex && index < blocks.Count; index++)
        {
            BlockLayout layout = blocks[index];
            int from = index == start.BlockIndex ? start.CharacterIndex : 0;
            int to = index == end.BlockIndex ? end.CharacterIndex : layout.PlainText.Length;
            if (layout.Source.Segments is { Count: > 0 } segments)
            {
                foreach (ReadingBlockSegment segment in segments)
                {
                    if (SegmentSelectionContainsText(layout.PlainText, segment, from, to) &&
                        !ids.Contains(segment.BoxId))
                    {
                        ids.Add(segment.BoxId);
                    }
                }
            }
            else if (layout.Source.BoxId is { } boxId && !ids.Contains(boxId))
            {
                ids.Add(boxId);
            }
        }

        return ids;
    }

    public string GetPlainText()
    {
        StringBuilder builder = new();
        AppendPlainText(builder, _sourceBlocks);
        if (TranslationScene is not null)
        {
            AppendPlainText(builder, _translationBlocks);
        }

        return builder.ToString();
    }

    public async Task<bool> CopySelectionAsync()
    {
        if (!HasSelection)
        {
            return false;
        }

        IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return false;
        }

        await clipboard.SetTextAsync(GetSelectedText());
        return true;
    }

    protected override AutomationPeer OnCreateAutomationPeer()
    {
        return new ReadingAutomationPeer(this);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point point = e.GetPosition(this);
        Focus();
        _pressedLinkUrl = TryGetLinkAt(point, out string? pressedUrl) ? pressedUrl : null;
        if (TryHitTestPosition(point, out ReadingColumnRole column, out int blockIndex, out int characterIndex))
        {
            BeginSelection(column, blockIndex, characterIndex);
            BlockLayout layout = ColumnBlocks(column)[blockIndex];
            BlockClicked?.Invoke(this,
                new ReadingBlockActivation(column, BoxIdAtCharacter(layout.Source, characterIndex)));
        }
        else
        {
            ClearSelection();
            BlockClicked?.Invoke(this, new ReadingBlockActivation(ReadingColumnRole.Source, null));
        }

        _selecting = true;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point point = e.GetPosition(this);
        if (_selecting && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (TryHitTestPosition(point, out ReadingColumnRole column, out int blockIndex, out int characterIndex))
            {
                ExtendSelection(column, blockIndex, characterIndex);
            }

            return;
        }

        bool overLink = TryGetLinkAt(point, out _);
        bool overBox = TryHitTestPosition(point, out ReadingColumnRole hovered, out int hoveredIndex, out _) &&
                       ColumnBlocks(hovered)[hoveredIndex].Source.BoxId is not null;
        Cursor = overLink || overBox ? HandCursor : Cursor.Default;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        bool wasSelecting = _selecting;
        _selecting = false;
        e.Pointer.Capture(null);
        string? pressedLink = _pressedLinkUrl;
        _pressedLinkUrl = null;
        if (wasSelecting &&
            e.InitialPressMouseButton == MouseButton.Left &&
            pressedLink is not null &&
            (_selection is null || _selection.IsEmpty) &&
            TryGetLinkAt(e.GetPosition(this), out ReadingColumnRole column, out string url) &&
            string.Equals(pressedLink, url, StringComparison.Ordinal))
        {
            LinkClicked?.Invoke(this, new ReadingLinkActivation(column, url));
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Cursor = Cursor.Default;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && HasSelection)
        {
            e.Handled = true;
            _ = CopySelectionAsync();
        }
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        _copyItem.IsEnabled = HasSelection;
        _editItem.IsVisible = CanEditSelection && _selection?.Column == ReadingColumnRole.Source && HasSelection;
        _contextFlyout.ShowAt(this, true);
    }

    private void OnCopyItemClick(object? sender, RoutedEventArgs e)
    {
        _ = CopySelectionAsync();
    }

    private void OnEditItemClick(object? sender, RoutedEventArgs e)
    {
        RaiseEditSelection();
    }

    public void RaiseEditSelection()
    {
        if (_selection is not { Column: ReadingColumnRole.Source } selection || selection.IsEmpty)
        {
            return;
        }

        IReadOnlyList<BlockLayout> blocks = ColumnBlocks(selection.Column);
        int pageIndex = SelectedStartPageIndex(selection, blocks);
        EditSelectionRequested?.Invoke(this,
            new ReadingEditSelectionRequest(GetSelectedBoxIds(), GetSelectedText(), pageIndex));
    }

    private static bool SegmentSelectionContainsText(string text, ReadingBlockSegment segment, int from, int to)
    {
        int start = Math.Max(from, segment.Start);
        int end = Math.Min(to, segment.Start + segment.Length);
        if (end <= start || start < 0 || start >= text.Length)
        {
            return false;
        }

        end = Math.Min(end, text.Length);
        for (int index = start; index < end; index++)
        {
            if (!char.IsWhiteSpace(text[index]))
            {
                return true;
            }
        }

        return false;
    }

    private static int SelectedStartPageIndex(ReadingSelection selection, IReadOnlyList<BlockLayout> blocks)
    {
        ReadingTextPosition start = selection.Start;
        ReadingTextPosition end = selection.End;
        for (int index = Math.Max(0, start.BlockIndex); index <= end.BlockIndex && index < blocks.Count; index++)
        {
            BlockLayout layout = blocks[index];
            int from = index == start.BlockIndex ? start.CharacterIndex : 0;
            int to = index == end.BlockIndex ? end.CharacterIndex : layout.PlainText.Length;
            if (layout.Source.Segments is { Count: > 0 } segments)
            {
                foreach (ReadingBlockSegment segment in segments.OrderBy(item => item.Start))
                {
                    if (SegmentSelectionContainsText(layout.PlainText, segment, from, to))
                    {
                        return segment.PageIndex;
                    }
                }
            }

            if (to > from)
            {
                return layout.Source.PageIndex;
            }
        }

        return -1;
    }

    private void OnSceneChanged()
    {
        ResetImageLoads();
        ReleaseAllImages();
        _layoutValid = false;
        ClearSelection();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnLayoutInputChanged()
    {
        _layoutValid = false;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnImageSourceChanged()
    {
        ResetImageLoads();
        ReleaseAllImages();
        _layoutValid = false;
        InvalidateMeasure();
        InvalidateVisual();
        EnsureImageLoads();
    }

    private static double NormalizeWidth(double width)
    {
        return double.IsNaN(width) || double.IsInfinity(width) || width <= 0 ? FallbackWidth : width;
    }

    private void ResolveThemeBrushes()
    {
        _foreground = ResolveBrush("OnSurfaceBrush", FallbackForeground);
        _muted = ResolveBrush("OnSurfaceVariantBrush", FallbackMuted);
        _surfaceHigh = ResolveBrush("SurfaceContainerHighBrush", FallbackSurfaceHigh);
        _outline = ResolveBrush("OutlineVariantBrush", FallbackOutline);
        _codeBackground = ResolveBrush("SurfaceContainerHighBrush", FallbackCodeBackground);
        _link = ResolveBrush("PrimaryBrush", FallbackLink);
        _gridPen = new ImmutablePen(_outline, 1);
        _dividerPen = new ImmutablePen(_outline, 1);
    }

    private ImmutableSolidColorBrush ResolveBrush(string key, ImmutableSolidColorBrush fallback)
    {
        return this.TryFindResource(key, out object? value) && value is ISolidColorBrush brush
            ? new ImmutableSolidColorBrush(brush.Color)
            : fallback;
    }

    private void EnsureLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        if (_layoutValid && Math.Abs(width - _layoutWidth) < 0.01)
        {
            return;
        }

        BuildLayout(width);
        EnsureImageLoads();
    }

    private void BuildLayout(double width)
    {
        _sourceBlocks.Clear();
        _translationBlocks.Clear();
        IReadOnlyList<ReadingBlock> source = SourceScene?.Blocks ?? [];
        IReadOnlyList<ReadingBlock> translation = TranslationScene?.Blocks ?? [];
        bool compare = TranslationScene is not null;
        int rowCount = Math.Max(source.Count, compare ? translation.Count : 0);
        double y = 0;
        if (!compare)
        {
            foreach (ReadingBlock block in source)
            {
                y = PlaceSingleColumn(block, width, y);
            }
        }
        else if (CompareMode == ReadingCompareMode.SideBySide)
        {
            double columnWidth = Math.Max(1, (width - CompareGutter) / 2);
            for (int index = 0; index < rowCount; index++)
            {
                ReadingBlock sourceBlock = index < source.Count ? source[index] : ReadingBlock.Empty();
                ReadingBlock translationBlock = index < translation.Count
                    ? translation[index]
                    : ReadingBlock.Untranslated(sourceBlock.BoxId, sourceBlock.PageIndex);
                BlockLayout left = BuildBlock(sourceBlock, columnWidth);
                BlockLayout right = BuildBlock(translationBlock, columnWidth);
                double top = y + Math.Max(TopGap(sourceBlock.Kind), TopGap(translationBlock.Kind));
                left.Column = ReadingColumnRole.Source;
                left.BlockIndex = index;
                left.Left = 0;
                left.Top = top;
                right.Column = ReadingColumnRole.Translation;
                right.BlockIndex = index;
                right.Left = columnWidth + CompareGutter;
                right.Top = top;
                _sourceBlocks.Add(left);
                _translationBlocks.Add(right);
                y = top + Math.Max(left.Height, right.Height) +
                    Math.Max(BottomGap(sourceBlock.Kind), BottomGap(translationBlock.Kind));
            }
        }
        else
        {
            for (int index = 0; index < rowCount; index++)
            {
                ReadingBlock sourceBlock = index < source.Count ? source[index] : ReadingBlock.Empty();
                ReadingBlock translationBlock = index < translation.Count
                    ? translation[index]
                    : ReadingBlock.Untranslated(sourceBlock.BoxId, sourceBlock.PageIndex);
                BlockLayout above = BuildBlock(sourceBlock, width);
                BlockLayout below = BuildBlock(translationBlock, Math.Max(1, width - StackedTranslationIndent));
                double top = y + TopGap(sourceBlock.Kind);
                above.Column = ReadingColumnRole.Source;
                above.BlockIndex = index;
                above.Left = 0;
                above.Top = top;
                below.Column = ReadingColumnRole.Translation;
                below.BlockIndex = index;
                below.Left = StackedTranslationIndent;
                below.Top = top + above.Height + StackedInnerGap;
                _sourceBlocks.Add(above);
                _translationBlocks.Add(below);
                y = below.Top + below.Height + BottomGap(sourceBlock.Kind);
            }
        }

        _totalHeight = y;
        _layoutWidth = width;
        _layoutValid = true;
    }

    private double PlaceSingleColumn(ReadingBlock block, double width, double y)
    {
        BlockLayout layout = BuildBlock(block, width);
        layout.Column = ReadingColumnRole.Source;
        layout.BlockIndex = _sourceBlocks.Count;
        layout.Left = 0;
        layout.Top = y + TopGap(block.Kind);
        _sourceBlocks.Add(layout);
        return layout.Top + layout.Height + BottomGap(block.Kind);
    }

    private BlockLayout BuildBlock(ReadingBlock block, double width)
    {
        BlockLayout layout = new() { Source = block, PlainText = block.Text, Width = width };
        double contentWidth = Math.Max(1, width);
        double bodySize = double.IsNaN(FontSize) || FontSize <= 0 ? 14 : FontSize;
        switch (block.Kind)
        {
            case "heading":
                layout.Text = BuildRawLayout(
                    block.Text, BodyBoldTypeface(), HeadingFontSize(block.Level, bodySize), _foreground,
                    contentWidth);
                layout.Height = layout.Text.Height;
                break;
            case "code":
                layout.Text = BuildRawLayout(
                    block.Text, MonoTypeface(), bodySize, _foreground, contentWidth - 2 * CodePadding);
                layout.Height = layout.Text.Height + 2 * CodePadding;
                break;
            case "equation" when block.Image is not null:
                layout = BuildMedia(block, contentWidth, bodySize);
                break;
            case "equation":
                layout.Text = BuildRawLayout(
                    block.Text, BodyTypeface(), bodySize, _foreground, contentWidth - 2 * EquationPadding,
                    TextAlignment.Center, FontStyle.Italic);
                layout.Height = layout.Text.Height + 2 * EquationPadding;
                break;
            case "table" when block.Table is { Rows.Count: > 0 } table:
                layout.Table = BuildTable(table, contentWidth, bodySize);
                layout.PlainText = TablePlainText(table);
                layout.Height = layout.Table.Height;
                break;
            case "table":
                layout.Text = BuildRawLayout(
                    block.Text, MonoTypeface(), bodySize, _foreground, contentWidth);
                layout.Height = layout.Text.Height;
                break;
            case "media":
                layout = BuildMedia(block, contentWidth, bodySize);
                break;
            case "divider":
                layout.Height = 1;
                break;
            case ReadingBlock.UntranslatedKind:
                layout.Text = BuildRawLayout(
                    block.Text, BodyTypeface(), bodySize, _muted, contentWidth - 2 * PlaceholderPadding,
                    fontStyle: FontStyle.Italic);
                layout.Height = layout.Text.Height + 2 * PlaceholderPadding;
                break;
            default:
                layout.Text = BuildTextLayout(block, contentWidth, bodySize, layout);
                layout.Height = layout.Text.Height;
                break;
        }

        return layout;
    }

    private TextLayout BuildTextLayout(ReadingBlock block, double width, double bodySize, BlockLayout layout)
    {
        IBrush foreground = block.Kind == "quote" ? _muted : _foreground;
        if (block.Inlines is { Count: > 0 } inlines)
        {
            List<ReadingLinkSpan> links = [];
            TextLayout text = BuildInlineLayout(inlines, foreground, width, bodySize, links);
            if (links.Count > 0)
            {
                layout.Links = links;
            }

            return text;
        }

        return BuildRawLayout(block.Text, BodyTypeface(), bodySize, foreground, width);
    }

    private TextLayout BuildRawLayout(
        string text,
        Typeface typeface,
        double fontSize,
        IBrush foreground,
        double maxWidth,
        TextAlignment alignment = TextAlignment.Left,
        FontStyle fontStyle = FontStyle.Normal,
        TextWrapping wrapping = TextWrapping.Wrap,
        double lineSpacing = double.NaN)
    {
        Typeface face = fontStyle == FontStyle.Normal
            ? typeface
            : new Typeface(typeface.FontFamily, fontStyle, typeface.Weight);
        return new TextLayout(
            text,
            face,
            fontSize,
            foreground,
            alignment,
            wrapping,
            TextTrimming.None,
            null,
            FlowDirection.LeftToRight,
            Math.Max(1, maxWidth));
    }

    private TextLayout BuildInlineLayout(
        IReadOnlyList<MarkdownInlineModel> inlines,
        IBrush foreground,
        double maxWidth,
        double bodySize,
        List<ReadingLinkSpan> links)
    {
        StringBuilder builder = new();
        List<ValueSpan<TextRunProperties>> spans = [];
        AppendInlines(inlines, InlineStyle.Default, foreground, bodySize, builder, spans, links);
        if (spans.Count == 0)
        {
            return BuildRawLayout(string.Empty, BodyTypeface(), bodySize, foreground, maxWidth);
        }

        return new TextLayout(
            builder.ToString(),
            BodyTypeface(),
            bodySize,
            foreground,
            TextAlignment.Left,
            TextWrapping.Wrap,
            TextTrimming.None,
            null,
            FlowDirection.LeftToRight,
            Math.Max(1, maxWidth),
            double.PositiveInfinity,
            double.NaN,
            0,
            0,
            null,
            spans);
    }

    private void AppendInlines(
        IReadOnlyList<MarkdownInlineModel> inlines,
        InlineStyle style,
        IBrush foreground,
        double bodySize,
        StringBuilder builder,
        List<ValueSpan<TextRunProperties>> spans,
        List<ReadingLinkSpan> links)
    {
        foreach (MarkdownInlineModel inline in inlines)
        {
            switch (inline.Kind)
            {
                case "text":
                    AppendRun(inline.Text, style, foreground, bodySize, builder, spans, links);
                    break;
                case "line_break":
                    AppendRun("\n", style, foreground, bodySize, builder, spans, links);
                    break;
                case "strong":
                    AppendChildren(inline, style with { Bold = true }, foreground, bodySize, builder, spans,
                        links);
                    break;
                case "emphasis":
                    AppendChildren(inline, style with { Italic = true }, foreground, bodySize, builder, spans,
                        links);
                    break;
                case "strikethrough":
                    AppendChildren(inline, style with { Strikethrough = true }, foreground, bodySize, builder,
                        spans, links);
                    break;
                case "code":
                    AppendRun(inline.Text, style with { Code = true }, foreground, bodySize, builder, spans,
                        links);
                    break;
                case "link":
                    AppendChildren(inline, style with { Link = true, LinkUrl = inline.Text }, foreground,
                        bodySize, builder, spans, links);
                    break;
                case "superscript":
                    AppendChildren(inline, style with { Baseline = BaselineAlignment.Superscript }, foreground,
                        bodySize, builder, spans, links);
                    break;
                case "subscript":
                    AppendChildren(inline, style with { Baseline = BaselineAlignment.Subscript }, foreground,
                        bodySize, builder, spans, links);
                    break;
                default:
                    AppendChildren(inline, style, foreground, bodySize, builder, spans, links);
                    break;
            }
        }
    }

    private void AppendChildren(
        MarkdownInlineModel inline,
        InlineStyle style,
        IBrush foreground,
        double bodySize,
        StringBuilder builder,
        List<ValueSpan<TextRunProperties>> spans,
        List<ReadingLinkSpan> links)
    {
        if (inline.Children is { Count: > 0 } children)
        {
            AppendInlines(children, style, foreground, bodySize, builder, spans, links);
        }
        else
        {
            AppendRun(inline.Text, style, foreground, bodySize, builder, spans, links);
        }
    }

    private void AppendRun(
        string? text,
        InlineStyle style,
        IBrush foreground,
        double bodySize,
        StringBuilder builder,
        List<ValueSpan<TextRunProperties>> spans,
        List<ReadingLinkSpan> links)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        int start = builder.Length;
        builder.Append(text);
        spans.Add(new ValueSpan<TextRunProperties>(start, text.Length,
            CreateRunProperties(style, foreground, bodySize)));
        if (!string.IsNullOrEmpty(style.LinkUrl))
        {
            links.Add(new ReadingLinkSpan(start, text.Length, style.LinkUrl));
        }
    }

    private TextRunProperties CreateRunProperties(InlineStyle style, IBrush foreground, double bodySize)
    {
        FontStyle fontStyle = style.Italic ? FontStyle.Italic : FontStyle.Normal;
        FontWeight fontWeight = style.Bold ? FontWeight.SemiBold : FontWeight.Normal;
        Typeface typeface = new(style.Code ? MonospaceFont : FontFamily.Default, fontStyle, fontWeight);

        TextDecorationCollection? decorations = null;
        if (style.Link)
        {
            decorations = style.Strikethrough
                ? CreateDecorations(TextDecorationLocation.Underline, TextDecorationLocation.Strikethrough)
                : CreateDecorations(TextDecorationLocation.Underline);
        }
        else if (style.Strikethrough)
        {
            decorations = CreateDecorations(TextDecorationLocation.Strikethrough);
        }

        IBrush runForeground = style.Link ? _link : foreground;
        IBrush? background = style.Code ? _codeBackground : null;
        double fontSize = style.Baseline == BaselineAlignment.Baseline ? bodySize : bodySize * 0.8;
        return new GenericTextRunProperties(typeface, fontSize, decorations, runForeground, background,
            style.Baseline, null, null);
    }

    private static TextDecorationCollection CreateDecorations(params TextDecorationLocation[] locations)
    {
        TextDecorationCollection decorations = [];
        foreach (TextDecorationLocation location in locations)
        {
            decorations.Add(new TextDecoration { Location = location });
        }

        return decorations;
    }

    private TableLayout BuildTable(ReadingTable table, double width, double bodySize)
    {
        int rows = table.Rows.Count;
        int columns = 1;
        foreach (IReadOnlyList<string> row in table.Rows)
        {
            columns = Math.Max(columns, row.Count);
        }

        double available = Math.Max(MinColumnWidth, width - 1);
        ReadingTableCell[] cells = (table.Cells ?? table.Rows.SelectMany((row, rowIndex) =>
                row.Select((text, columnIndex) => new ReadingTableCell(rowIndex, columnIndex, text,
                    IsHeader: table.HasHeader && rowIndex == 0))))
            .ToArray();
        double[] natural = new double[columns];
        Array.Fill(natural, MinColumnWidth);
        for (int column = 0; column < columns; column++)
        {
            foreach (ReadingTableCell cell in cells.Where(cell => cell.Column == column && cell.ColumnSpan == 1))
            {
                if (cell.Text.Length == 0)
                {
                    continue;
                }

                TextLayout measure = BuildRawLayout(
                    cell.Text, BodyTypeface(), bodySize, _foreground, double.PositiveInfinity,
                    wrapping: TextWrapping.NoWrap);
                natural[column] = Math.Max(natural[column], measure.Width + 2 * TableCellPadX);
            }
        }

        foreach (ReadingTableCell cell in cells.Where(cell => cell.ColumnSpan > 1))
        {
            TextLayout measure = BuildRawLayout(cell.Text, BodyTypeface(), bodySize, _foreground,
                double.PositiveInfinity, wrapping: TextWrapping.NoWrap);
            double current = natural.Skip(cell.Column).Take(cell.ColumnSpan).Sum();
            double required = measure.Width + 2 * TableCellPadX;
            if (current < required)
            {
                double extra = (required - current) / cell.ColumnSpan;
                for (int column = cell.Column; column < Math.Min(columns, cell.Column + cell.ColumnSpan); column++)
                {
                    natural[column] += extra;
                }
            }
        }

        double total = 0;
        double cap = Math.Max(80, available * 0.55);
        for (int column = 0; column < columns; column++)
        {
            natural[column] = Math.Min(natural[column], cap);
            total += natural[column];
        }

        double[] columnWidths = new double[columns];
        double assigned = 0;
        for (int column = 0; column < columns; column++)
        {
            columnWidths[column] = Math.Max(MinColumnWidth,
                total <= 0 ? available / columns : natural[column] / total * available);
            assigned += columnWidths[column];
        }

        if (assigned > 0)
        {
            double scale = available / assigned;
            for (int column = 0; column < columns; column++)
            {
                columnWidths[column] *= scale;
            }
        }

        TableLayout result = new()
        {
            Rows = rows,
            Columns = columns,
            ColumnWidths = columnWidths,
            RowHeights = new double[rows],
            Cells = [],
            Width = available
        };
        Array.Fill(result.RowHeights, 18);
        List<ReadingCellLayout> layouts = [];
        foreach (ReadingTableCell cell in cells)
        {
            if (cell.Row < 0 || cell.Row >= rows || cell.Column < 0 || cell.Column >= columns)
            {
                continue;
            }

            int columnSpan = Math.Clamp(cell.ColumnSpan, 1, columns - cell.Column);
            int rowSpan = Math.Clamp(cell.RowSpan, 1, rows - cell.Row);
            double cellWidth = columnWidths.Skip(cell.Column).Take(columnSpan).Sum();
            TextLayout textLayout = BuildCellTextLayout(cell, bodySize,
                Math.Max(8, cellWidth - 2 * TableCellPadX));
            double requiredHeight = Math.Max(18, textLayout.Height + 2 * TableCellPadY);
            double currentHeight = result.RowHeights.Skip(cell.Row).Take(rowSpan).Sum();
            if (currentHeight < requiredHeight)
            {
                double extra = (requiredHeight - currentHeight) / rowSpan;
                for (int row = cell.Row; row < cell.Row + rowSpan; row++)
                {
                    result.RowHeights[row] += extra;
                }
            }

            layouts.Add(new ReadingCellLayout(cell.Row, cell.Column, rowSpan, columnSpan, cell.IsHeader,
                textLayout, cell.Links));
        }

        result.Cells = layouts.ToArray();

        double tableHeight = 0;
        foreach (double rowHeight in result.RowHeights)
        {
            tableHeight += rowHeight;
        }

        result.Height = tableHeight;
        return result;
    }

    private TextLayout BuildCellTextLayout(ReadingTableCell cell, double bodySize, double maxWidth)
    {
        Typeface typeface = cell.IsHeader ? BodyBoldTypeface() : BodyTypeface();
        if (cell.Links is not { Count: > 0 } links)
        {
            return BuildRawLayout(cell.Text, typeface, bodySize, _foreground, maxWidth);
        }

        GenericTextRunProperties linkProperties = new(typeface, bodySize,
            CreateDecorations(TextDecorationLocation.Underline), _link,
            null, BaselineAlignment.Baseline, null, null);
        List<ValueSpan<TextRunProperties>> spans = [];
        foreach (ReadingLinkSpan link in links)
        {
            int start = Math.Clamp(link.Start, 0, cell.Text.Length);
            int length = Math.Clamp(link.Length, 0, cell.Text.Length - start);
            if (length > 0)
            {
                spans.Add(new ValueSpan<TextRunProperties>(start, length, linkProperties));
            }
        }

        if (spans.Count == 0)
        {
            return BuildRawLayout(cell.Text, typeface, bodySize, _foreground, maxWidth);
        }

        return new TextLayout(
            cell.Text,
            typeface,
            bodySize,
            _foreground,
            TextAlignment.Left,
            TextWrapping.Wrap,
            TextTrimming.None,
            null,
            FlowDirection.LeftToRight,
            Math.Max(1, maxWidth),
            double.PositiveInfinity,
            double.NaN,
            0,
            0,
            null,
            spans);
    }

    private BlockLayout BuildMedia(ReadingBlock block, double width, double bodySize)
    {
        BlockLayout layout = new()
        {
            Source = block,
            Width = Math.Max(1, width),
            PlainText = block.Kind == "equation"
                ? block.Text
                : string.IsNullOrWhiteSpace(block.Text)
                    ? block.MediaLabel ?? string.Empty
                    : $"{block.MediaLabel ?? string.Empty}\n{block.Text}"
        };
        double innerWidth = Math.Max(1, width - 2 * MediaPadding);
        layout.MediaLabel = BuildRawLayout(
            block.MediaLabel ?? ReadingText.Get("Media"), BodyBoldTypeface(), bodySize, _foreground, innerWidth,
            TextAlignment.Center);
        layout.Text = block.Kind == "equation" || string.IsNullOrWhiteSpace(block.Text)
            ? null
            : BuildRawLayout(block.Text, BodyTypeface(), bodySize, _muted, innerWidth, TextAlignment.Center);
        double captionHeight = layout.MediaLabel.Height + (layout.Text is null ? 0 : 4 + layout.Text.Height);
        IImage? image = block.Image is { } region && region.ImageKey.Length > 0 &&
                        _images.TryGetValue(region.ImageKey, out IImage? loaded)
            ? loaded
            : null;
        if (image is null || block.Image is not { } imageRegion)
        {
            layout.Height = 2 * MediaPadding + captionHeight;
            return layout;
        }

        (Rect source, Size destination) = ReadingMediaGeometry.ComputeDrawRects(
            image.Size, imageRegion.Region, innerWidth, MaxMediaImageHeight);
        layout.MediaImage = image;
        layout.MediaSourceRect = source;
        layout.MediaDestWidth = destination.Width;
        layout.MediaDestHeight = destination.Height;
        layout.Height = 2 * MediaPadding + destination.Height + MediaCaptionGap + captionHeight;
        return layout;
    }

    private void DrawSelection(DrawingContext context, BlockLayout layout)
    {
        if (TryGetSelectionBrushes(out ImmutableSolidColorBrush fill, out _) &&
            SelectionSpansBlock(layout))
        {
            DrawBlockHighlight(context, layout, fill);
        }

        if (SelectedBoxId is { } selected &&
            (layout.Source.BoxId == selected || layout.Source.SourceBoxIds?.Contains(selected) == true) &&
            TryGetSelectionBrushes(out fill, out ImmutableSolidColorBrush bar))
        {
            double top = Math.Max(0, layout.Top - 3);
            double bottom = layout.Top + layout.Height + 3;
            context.FillRectangle(fill, new Rect(layout.Left, top, layout.Width, bottom - top));
            context.FillRectangle(bar, new Rect(layout.Left, top, 3, bottom - top));
        }
    }

    private static DocumentBoxId? BoxIdAtCharacter(ReadingBlock block, int characterIndex)
    {
        if (block.Segments is not { Count: > 0 } segments)
        {
            return block.BoxId;
        }

        ReadingBlockSegment? segment = segments.LastOrDefault(candidate =>
            characterIndex >= candidate.Start && characterIndex < candidate.Start + candidate.Length);
        return segment?.BoxId ?? block.BoxId;
    }

    private void DrawBlockHighlight(DrawingContext context, BlockLayout layout, ImmutableSolidColorBrush fill)
    {
        if (layout.Text is { } text)
        {
            ReadingSelection selection = _selection!;
            string plain = layout.PlainText;
            int from = layout.BlockIndex == selection.Start.BlockIndex
                ? Math.Clamp(selection.Start.CharacterIndex, 0, plain.Length)
                : 0;
            int to = layout.BlockIndex == selection.End.BlockIndex
                ? Math.Clamp(selection.End.CharacterIndex, 0, plain.Length)
                : plain.Length;
            foreach (Rect rect in text.HitTestTextRange(from, Math.Max(0, to - from)))
            {
                context.FillRectangle(fill,
                    new Rect(layout.Left + rect.X, layout.Top + rect.Y, rect.Width, rect.Height));
            }

            return;
        }

        context.FillRectangle(fill, new Rect(layout.Left, layout.Top, layout.Width, layout.Height));
    }

    private bool SelectionSpansBlock(BlockLayout layout)
    {
        if (_selection is not { } selection || selection.IsEmpty || selection.Column != layout.Column)
        {
            return false;
        }

        return layout.BlockIndex >= selection.Start.BlockIndex && layout.BlockIndex <= selection.End.BlockIndex;
    }

    internal bool TryGetSelectionBrushes(
        out ImmutableSolidColorBrush fill,
        out ImmutableSolidColorBrush bar)
    {
        if (SelectionAccentBrush is not ISolidColorBrush accent)
        {
            _selectionFill = null;
            _selectionBar = null;
            fill = FallbackForeground;
            bar = FallbackForeground;
            return false;
        }

        if (_selectionFill is null || _selectionAccentColor != accent.Color)
        {
            _selectionAccentColor = accent.Color;
            _selectionFill = new ImmutableSolidColorBrush(Color.FromArgb(30, accent.Color.R, accent.Color.G,
                accent.Color.B));
            _selectionBar = new ImmutableSolidColorBrush(Color.FromRgb(accent.Color.R, accent.Color.G,
                accent.Color.B));
        }

        fill = _selectionFill;
        bar = _selectionBar!;
        return true;
    }

    private void DrawBlock(DrawingContext context, BlockLayout layout)
    {
        double width = layout.Width;
        switch (layout.Source.Kind)
        {
            case "heading":
                layout.Text?.Draw(context, new Point(layout.Left, layout.Top));
                break;
            case "code":
                context.FillRectangle(_surfaceHigh,
                    new Rect(layout.Left, layout.Top, width, layout.Height), 4);
                layout.Text?.Draw(context, new Point(layout.Left + CodePadding, layout.Top + CodePadding));
                break;
            case "equation" when layout.Source.Image is not null:
                DrawMedia(context, layout);
                break;
            case "equation":
                context.FillRectangle(_surfaceHigh,
                    new Rect(layout.Left, layout.Top, width, layout.Height), 4);
                layout.Text?.Draw(context,
                    new Point(layout.Left + EquationPadding, layout.Top + EquationPadding));
                break;
            case "table" when layout.Table is { } table:
                DrawTable(context, layout, table);
                break;
            case "media":
                DrawMedia(context, layout);
                break;
            case "divider":
                double y = layout.Top + layout.Height / 2;
                context.DrawLine(_dividerPen, new Point(layout.Left, y), new Point(layout.Left + width, y));
                break;
            case ReadingBlock.UntranslatedKind:
                context.FillRectangle(_surfaceHigh,
                    new Rect(layout.Left, layout.Top, width, layout.Height), 4);
                layout.Text?.Draw(context,
                    new Point(layout.Left + PlaceholderPadding, layout.Top + PlaceholderPadding));
                break;
            default:
                layout.Text?.Draw(context, new Point(layout.Left, layout.Top));
                break;
        }
    }

    private void DrawTable(DrawingContext context, BlockLayout layout, TableLayout table)
    {
        foreach (ReadingCellLayout cell in table.Cells)
        {
            double x = layout.Left + table.ColumnWidths.Take(cell.Column).Sum();
            double y = layout.Top + table.RowHeights.Take(cell.Row).Sum();
            double width = table.ColumnWidths.Skip(cell.Column).Take(cell.ColumnSpan).Sum();
            double height = table.RowHeights.Skip(cell.Row).Take(cell.RowSpan).Sum();
            Rect bounds = new(x, y, width, height);
            if (cell.IsHeader)
            {
                context.FillRectangle(_surfaceHigh, bounds);
            }

            cell.Text.Draw(context, new Point(x + TableCellPadX, y + TableCellPadY));
            context.DrawRectangle(null, _gridPen, bounds);
        }
    }

    private void DrawMedia(DrawingContext context, BlockLayout layout)
    {
        if (layout.MediaImage is { } image)
        {
            double x = layout.Left + (layout.Width - layout.MediaDestWidth) / 2;
            context.DrawImage(
                image,
                layout.MediaSourceRect,
                new Rect(x, layout.Top + MediaPadding, layout.MediaDestWidth, layout.MediaDestHeight));
            DrawMediaCaption(context, layout, layout.Top + MediaPadding + layout.MediaDestHeight +
                                              MediaCaptionGap);
            return;
        }

        Rect card = new(layout.Left, layout.Top, layout.Width, layout.Height);
        context.FillRectangle(_surfaceHigh, card, 6);
        context.DrawRectangle(_gridPen, card, 6);
        DrawMediaCaption(context, layout, layout.Top + MediaPadding);
    }

    private void DrawMediaCaption(DrawingContext context, BlockLayout layout, double top)
    {
        double y = top;
        if (layout.MediaLabel is { } label)
        {
            label.Draw(context, new Point(layout.Left + MediaPadding, y));
            y += label.Height + 4;
        }

        layout.Text?.Draw(context, new Point(layout.Left + MediaPadding, y));
    }

    private void EnsureImageLoads()
    {
        IReadingImageSource? source = ImageSource;
        if (!IsActive || source is null || _imageLoadCancellation is not { } cancellation ||
            cancellation.IsCancellationRequested)
        {
            return;
        }

        (double visibleTop, double visibleBottom) = VisibleRange();
        HashSet<string> visibleKeys = new(StringComparer.Ordinal);
        foreach (BlockLayout layout in AllBlocks())
        {
            if (layout.Top + layout.Height < visibleTop || layout.Top > visibleBottom)
            {
                continue;
            }

            string? key = layout.Source.Image?.ImageKey;
            if (key is not { Length: > 0 })
            {
                continue;
            }

            visibleKeys.Add(key);
            if (
                _images.ContainsKey(key) ||
                _imagesInFlight.Contains(key) ||
                _imagesFailed.Contains(key))
            {
                continue;
            }

            _imagesInFlight.Add(key);
            _ = LoadImageAsync(key, source, cancellation.Token, _imageGeneration);
        }

        foreach (string key in _images.Keys.Where(key => !visibleKeys.Contains(key)).ToArray())
        {
            source.ReleaseImage(key, _images[key]);
            _images.Remove(key);
        }

        _imagesFailed.RemoveWhere(key => !visibleKeys.Contains(key));
    }

    private async Task LoadImageAsync(
        string imageKey, IReadingImageSource source, CancellationToken cancellationToken, int generation)
    {
        IImage? image = null;
        try
        {
            image = await source.LoadImageAsync(imageKey, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"reading-view image load failed ({imageKey}): {exception}");
        }
        finally
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ApplyImage(imageKey, image, source, generation);
            }
            else
            {
                Dispatcher.UIThread.Post(() => ApplyImage(imageKey, image, source, generation));
            }
        }
    }

    private void ApplyImage(string imageKey, IImage? image, IReadingImageSource source, int generation)
    {
        if (generation != _imageGeneration)
        {
            if (image is not null)
            {
                source.ReleaseImage(imageKey, image);
            }

            return;
        }

        if (!_imagesInFlight.Remove(imageKey))
        {
            if (image is not null)
            {
                source.ReleaseImage(imageKey, image);
            }

            return;
        }

        if (image is null)
        {
            _imagesFailed.Add(imageKey);
            return;
        }

        _images[imageKey] = image;
        _cachedImageSource = source;
        _layoutValid = false;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void CancelImageLoads()
    {
        _imageGeneration++;
        CancellationTokenSource? cancellation = _imageLoadCancellation;
        _imageLoadCancellation = null;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }

        _imagesInFlight.Clear();
    }

    private void OnActiveChanged(bool isActive)
    {
        if (isActive)
        {
            if (VisualRoot is not null)
            {
                _imageLoadCancellation ??= new CancellationTokenSource();
                EnsureImageLoads();
            }

            return;
        }

        CancelImageLoads();
        ReleaseAllImages();
    }

    private void ResetImageLoads()
    {
        bool wasActive = _imageLoadCancellation is not null;
        CancelImageLoads();
        if (wasActive)
        {
            _imageLoadCancellation = new CancellationTokenSource();
        }
    }

    private void ReleaseAllImages()
    {
        if (_cachedImageSource is { } source)
        {
            foreach ((string key, IImage image) in _images)
            {
                source.ReleaseImage(key, image);
            }
        }

        _images.Clear();
        _imagesFailed.Clear();
        _cachedImageSource = null;
    }

    private IEnumerable<BlockLayout> AllBlocks()
    {
        foreach (BlockLayout layout in _sourceBlocks)
        {
            yield return layout;
        }

        foreach (BlockLayout layout in _translationBlocks)
        {
            yield return layout;
        }
    }

    private IReadOnlyList<BlockLayout> ColumnBlocks(ReadingColumnRole column)
    {
        return column == ReadingColumnRole.Source ? _sourceBlocks : _translationBlocks;
    }

    private BlockLayout? FindBlockAt(ReadingColumnRole column, Point point)
    {
        IReadOnlyList<BlockLayout> blocks = ColumnBlocks(column);
        if (blocks.Count == 0 || point.Y < blocks[0].Top - 4)
        {
            return null;
        }

        int low = 0;
        int high = blocks.Count - 1;
        int found = -1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (blocks[mid].Top <= point.Y + 4)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0)
        {
            return null;
        }

        BlockLayout layout = blocks[found];
        if (point.Y > layout.Top + layout.Height + 4 ||
            point.X < layout.Left - 4 || point.X > layout.Left + layout.Width + 4)
        {
            return null;
        }

        return layout;
    }

    private int HitTestCharacterIndex(BlockLayout layout, Point point)
    {
        if (layout.Text is not { } text)
        {
            return point.Y < layout.Top + layout.Height / 2 ? 0 : layout.PlainText.Length;
        }

        Point local = new(point.X - layout.Left, point.Y - layout.Top);
        TextHitTestResult hit = text.HitTestPoint(in local);
        int index = hit.TextPosition + (hit.IsTrailing ? 1 : 0);
        return Math.Clamp(index, 0, layout.PlainText.Length);
    }

    private ReadingTextPosition ClampPosition(ReadingColumnRole column, int blockIndex, int characterIndex)
    {
        IReadOnlyList<BlockLayout> blocks = ColumnBlocks(column);
        if (blocks.Count == 0)
        {
            return new ReadingTextPosition(0, 0);
        }

        int clampedBlock = Math.Clamp(blockIndex, 0, blocks.Count - 1);
        int clampedCharacter = Math.Clamp(characterIndex, 0, blocks[clampedBlock].PlainText.Length);
        return new ReadingTextPosition(clampedBlock, clampedCharacter);
    }

    private ReadingTextPosition ClampToColumnBounds(
        ReadingColumnRole column, int blockIndex, int characterIndex, ReadingTextPosition inColumnStart)
    {
        IReadOnlyList<BlockLayout> blocks = ColumnBlocks(column);
        if (blocks.Count == 0)
        {
            return new ReadingTextPosition(0, 0);
        }

        if ((blockIndex < inColumnStart.BlockIndex && characterIndex <= 0) || blockIndex < 0)
        {
            return new ReadingTextPosition(0, 0);
        }

        if (blockIndex >= blocks.Count)
        {
            return new ReadingTextPosition(blocks.Count - 1, blocks[^1].PlainText.Length);
        }

        return ClampPosition(column, blockIndex, characterIndex);
    }

    private static void AppendPlainText(StringBuilder builder, IReadOnlyList<BlockLayout> blocks)
    {
        foreach (BlockLayout layout in blocks)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(layout.PlainText);
        }
    }

    private Typeface BodyTypeface()
    {
        return new Typeface(FontFamily);
    }

    private Typeface BodyBoldTypeface()
    {
        return new Typeface(FontFamily, FontStyle.Normal, FontWeight.SemiBold);
    }

    private static Typeface MonoTypeface()
    {
        return new Typeface(MonospaceFont);
    }

    private static double HeadingFontSize(int level, double bodySize)
    {
        double scale = level switch
        {
            <= 1 => 1.6,
            2 => 1.4,
            3 => 1.25,
            >= 4 and <= 5 => 1.1,
            _ => 1.0
        };
        return bodySize * scale;
    }

    private static string TablePlainText(ReadingTable table)
    {
        return string.Join("\n", table.Rows.Select(row => string.Join("\t", row)));
    }

    private (double Top, double Bottom) VisibleRange()
    {
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroller &&
            scroller.TranslatePoint(default, this) is { } viewTop &&
            scroller.TranslatePoint(new Point(0, scroller.Viewport.Height), this) is { } viewBottom)
        {
            double slack = Math.Max(400, viewBottom.Y - viewTop.Y);
            return (viewTop.Y - slack, viewBottom.Y + slack);
        }

        return (0, Bounds.Height);
    }

    private static double TopGap(string kind)
    {
        return kind switch
        {
            "heading" => HeadingTopGap,
            "code" or "equation" or "table" or "media" => 4,
            "divider" => BodyBlockGap,
            _ => 0
        };
    }

    private static double BottomGap(string kind)
    {
        return kind switch
        {
            "heading" => BodyBlockGap,
            "table" => 10,
            _ => BodyBlockGap
        };
    }

    private sealed class BlockLayout
    {
        public ReadingBlock Source = null!;
        public ReadingColumnRole Column;
        public int BlockIndex;
        public double Left;
        public double Top;
        public double Width;
        public double Height;
        public string PlainText = string.Empty;

        public TextLayout? Text;

        public List<ReadingLinkSpan>? Links;
        public TextLayout? MediaLabel;
        public TableLayout? Table;
        public IImage? MediaImage;
        public Rect MediaSourceRect;
        public double MediaDestWidth;
        public double MediaDestHeight;
    }

    private sealed class TableLayout
    {
        public int Rows;
        public int Columns;
        public double[] ColumnWidths = [];
        public double[] RowHeights = [];
        public ReadingCellLayout[] Cells = [];
        public double Width;
        public double Height;
    }

    private sealed record ReadingCellLayout(
        int Row,
        int Column,
        int RowSpan,
        int ColumnSpan,
        bool IsHeader,
        TextLayout Text,
        IReadOnlyList<ReadingLinkSpan>? Links = null);

    private readonly record struct InlineStyle(
        bool Bold,
        bool Italic,
        bool Strikethrough,
        bool Code,
        bool Link,
        BaselineAlignment Baseline,
        string? LinkUrl)
    {
        public static readonly InlineStyle Default =
            new(false, false, false, false, false, BaselineAlignment.Baseline, null);
    }
}
