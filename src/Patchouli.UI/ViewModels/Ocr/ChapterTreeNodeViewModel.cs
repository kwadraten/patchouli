using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Pagination;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels;

public sealed partial class ChapterTreeNodeViewModel : ViewModelBase
{
    private readonly Func<ChapterTreeNodeViewModel, Task> _navigate;

    public ChapterTreeNodeViewModel(
        ResolvedChapterNode node,
        int depth,
        bool hasChildren,
        bool isExpanded,
        Func<ChapterTreeNodeViewModel, Task> navigate,
        Action<ChapterTreeNodeViewModel>? expandedChanged = null,
        ChapterSidebarViewModel? editor = null)
    {
        ChapterId = node.ChapterId;
        Title = node.Title;
        PdfPage = node.Target.PdfPage;
        LogicalBoxId = node.Target.LogicalPage;
        Depth = depth;
        HasChildren = hasChildren;
        PrintedNumber = node.PrintedNumber;
        DisplayLabel = node.DisplayLabel;
        HasDiagnostics = node.Diagnostics.Count > 0;
        DiagnosticText = string.Join("\n", node.Diagnostics.Select(diagnostic => diagnostic.Message));
        _navigate = navigate;
        _expandedChanged = expandedChanged;
        NavigateCommand = new AsyncCommand(() => _navigate(this));
        EditCommand = new AsyncCommand(() => editor?.BeginEditAsync(ChapterId) ?? Task.CompletedTask);
        AddSiblingCommand = new AsyncCommand(() => editor?.BeginAddAsync(ChapterId, false) ?? Task.CompletedTask);
        AddChildCommand = new AsyncCommand(() => editor?.BeginAddAsync(ChapterId, true) ?? Task.CompletedTask);
        SetCurrentPositionCommand =
            new AsyncCommand(() => editor?.SetCurrentPositionAsync(ChapterId) ?? Task.CompletedTask);
        DeleteCommand = new RelayCommand(_ => editor?.RequestDelete(ChapterId));
        MoveUpCommand = new AsyncCommand(() => editor?.MoveAsync(ChapterId, -1) ?? Task.CompletedTask);
        MoveDownCommand = new AsyncCommand(() => editor?.MoveAsync(ChapterId, 1) ?? Task.CompletedTask);
        IndentCommand = new AsyncCommand(() => editor?.IndentAsync(ChapterId) ?? Task.CompletedTask);
        OutdentCommand = new AsyncCommand(() => editor?.OutdentAsync(ChapterId) ?? Task.CompletedTask);
        IsExpanded = isExpanded;
    }

    private readonly Action<ChapterTreeNodeViewModel>? _expandedChanged;

    public string ChapterId { get; }

    public string Title { get; }

    public int PdfPage { get; }

    public DocumentBoxId? LogicalBoxId { get; }

    public int Depth { get; }

    public bool HasChildren { get; }

    public int? PrintedNumber { get; }

    public string? DisplayLabel { get; }

    public bool HasDiagnostics { get; }

    public string DiagnosticText { get; }

    public AsyncCommand NavigateCommand { get; }
    public AsyncCommand EditCommand { get; }
    public AsyncCommand AddSiblingCommand { get; }
    public AsyncCommand AddChildCommand { get; }
    public AsyncCommand SetCurrentPositionCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public AsyncCommand MoveUpCommand { get; }
    public AsyncCommand MoveDownCommand { get; }
    public AsyncCommand IndentCommand { get; }
    public AsyncCommand OutdentCommand { get; }

    public Thickness Indent => new(Depth * 16, 0, 0, 0);

    [ExcludeFromDerivedGeneration]
    public string PositionText
    {
        get
        {
            string printed = PrintedNumber.HasValue ? UiText.Format("PrintedPage", PrintedNumber.Value) : string.Empty;
            string label = !string.IsNullOrWhiteSpace(DisplayLabel) && DisplayLabel != PrintedNumber?.ToString()
                ? UiText.Format("QuotedLabel", DisplayLabel)
                : string.Empty;
            return UiText.Format("PDFPageFormat", printed, PdfPage, label);
        }
    }

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        _expandedChanged?.Invoke(this);
    }

    [ObservableProperty] public partial bool IsVisible { get; set; } = true;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        Raise(nameof(TitleFontWeight));
    }

    [ObservableProperty] public partial bool IsCurrentPage { get; set; }

    public FontWeight TitleFontWeight => IsCurrentPage ? FontWeight.Bold : FontWeight.Normal;
}
