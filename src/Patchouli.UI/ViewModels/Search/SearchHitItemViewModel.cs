using CommunityToolkit.Mvvm.ComponentModel;

namespace Patchouli.UI.ViewModels;

public sealed class SearchHitSnippetViewModel : ViewModelBase
{
    public SearchHitSnippetViewModel(SearchMatchedUnitViewModel unit, string query,
        Func<SearchMatchedUnitViewModel, Task> jumpAsync)
    {
        Unit = unit;
        SearchSnippetParts parts = SearchSnippetFormatter.Format(unit.Text, query);
        Prefix = parts.Prefix;
        Hit = parts.Hit;
        Suffix = parts.Suffix;
        PageLabel = UiText.Format("PageFormat", unit.PageIndex + 1);
        JumpCommand = new AsyncCommand(() => jumpAsync(unit));
    }

    public SearchMatchedUnitViewModel Unit { get; }
    public string Prefix { get; }
    public string Hit { get; }
    public string Suffix { get; }
    public string PageLabel { get; }
    public AsyncCommand JumpCommand { get; }

    public string NodeTypeLabel => string.IsNullOrWhiteSpace(Unit.NodeType) ? UiText.Get("Text") : Unit.NodeType;

    public string BadgeText => $"{NodeTypeLabel} · {PageLabel}";
}

public sealed partial class SearchHitItemViewModel : ViewModelBase
{
    private SearchHitItemViewModel(LibraryItemViewModel item, IReadOnlyList<SearchHitSnippetViewModel> snippets,
        bool isExpanded)
    {
        Item = item;
        Snippets = snippets;
        IsExpanded = isExpanded;
        ToggleExpandedCommand = new RelayCommand(_ => IsExpanded = !IsExpanded);
    }

    public LibraryItemViewModel Item { get; }
    public IReadOnlyList<SearchHitSnippetViewModel> Snippets { get; }
    [ExcludeFromDerivedGeneration] public bool HasSnippets => Snippets.Count > 0;
    [ExcludeFromDerivedGeneration] public double DetailsHeight => Snippets.Count * 28 + 10;
    [ExcludeFromDerivedGeneration] public double DetailsContainerHeight => DetailsHeight + 10;
    public RelayCommand ToggleExpandedCommand { get; }

    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;

    public static SearchHitItemViewModel HitItem(LibraryItemViewModel item,
        IReadOnlyList<SearchHitSnippetViewModel> snippets, bool isExpanded = true)
    {
        return new SearchHitItemViewModel(item, snippets, isExpanded);
    }

    public static SearchHitItemViewModel FallbackItem(string title, IReadOnlyList<SearchHitSnippetViewModel> snippets,
        bool isExpanded = true)
    {
        LibraryItemViewModel item = new(
            "",
            title,
            "",
            "",
            "",
            "",
            null,
            null,
            null,
            "",
            "",
            0,
            0,
            "not_indexed",
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);
        return new SearchHitItemViewModel(item, snippets, isExpanded);
    }
}
