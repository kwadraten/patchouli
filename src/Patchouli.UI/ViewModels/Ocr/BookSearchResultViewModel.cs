using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;

namespace Patchouli.UI.ViewModels;

public sealed partial class BookSearchResultViewModel : ViewModelBase
{
    public BookSearchResultViewModel(
        SearchMatchedUnitViewModel unit,
        string query,
        string? pageLabel,
        int index)
    {
        Unit = unit;
        Index = index;
        BoxId = unit.BoxId;
        PageIndex = unit.PageIndex;
        SearchSnippetParts parts = SearchSnippetFormatter.Format(unit.Text, query);
        Prefix = parts.Prefix;
        Hit = parts.Hit;
        Suffix = parts.Suffix;
        PageNumberText = string.IsNullOrWhiteSpace(pageLabel)
            ? UiText.Format("PageFormat", PageIndex + 1)
            : UiText.Format("PageFormat", pageLabel);
        NodeTypeLabel = string.IsNullOrWhiteSpace(unit.NodeType) ? UiText.Get("Text") : unit.NodeType;
        BadgeText = $"{NodeTypeLabel} · {PageNumberText}";
    }

    public SearchMatchedUnitViewModel Unit { get; }

    public int Index { get; }

    public DocumentBoxId BoxId { get; }

    public int PageIndex { get; }

    public string PageNumberText { get; }

    public string NodeTypeLabel { get; }

    public string BadgeText { get; }

    public string Prefix { get; }

    public string Hit { get; }

    public string Suffix { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }
}
