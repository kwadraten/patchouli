using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;

namespace Patchouli.UI.ViewModels.Editor;

public sealed class DocumentCommitPageViewModel
{
    public DocumentCommitPageViewModel(
        PageId pageId,
        string? pageLabel,
        int pageIndex,
        DocumentTreeRevisionId treeRevisionId,
        Func<DocumentCommitPageViewModel, Task> revert)
    {
        PageId = pageId;
        PageLabel = string.IsNullOrWhiteSpace(pageLabel) ? UiText.Format("PageFormat", pageIndex + 1) : pageLabel;
        TreeRevisionId = treeRevisionId;
        RevertCommand = new AsyncCommand(() => revert(this));
    }

    public PageId PageId { get; }
    public string PageLabel { get; }
    public DocumentTreeRevisionId TreeRevisionId { get; }
    public AsyncCommand RevertCommand { get; }
}

public sealed partial class DocumentCommitViewModel : ViewModelBase
{
    private const double RowHeight = 30;

    public DocumentCommitViewModel(
        DocumentCommitDetail detail,
        IReadOnlyList<Page> pages,
        Func<DocumentCommitPageViewModel, Task> revertPage)
    {
        CommitId = detail.Commit.CommitId;
        Source = detail.Commit.Source;
        Message = detail.Commit.Message;
        CreatedAt = detail.Commit.CreatedAt;
        PageCount = detail.Pages.Count;
        RevertedFromRevisionId = detail.Pages
            .FirstOrDefault(page => page.RevertedFromTreeRevisionId is not null)
            ?.RevertedFromTreeRevisionId?.ToString();
        Pages = detail.Pages
            .Select(page =>
            {
                Page? matched = pages.FirstOrDefault(p => p.PageId == page.PageId);
                return new DocumentCommitPageViewModel(
                    page.PageId,
                    matched?.PageLabel,
                    matched?.PageIndex ?? 0,
                    page.TreeRevisionId,
                    revertPage);
            })
            .ToArray();
    }

    public DocumentCommitId CommitId { get; }
    public string Source { get; }
    public string? Message { get; }
    public DateTimeOffset CreatedAt { get; }
    public int PageCount { get; }
    public string? RevertedFromRevisionId { get; }
    public IReadOnlyList<DocumentCommitPageViewModel> Pages { get; }

    [ObservableProperty] private bool _isCurrent;

    [ObservableProperty] private bool _isNewest;

    [ObservableProperty] private bool _isOldest;

    [ObservableProperty] private int? _revertRowOffset;

    partial void OnRevertRowOffsetChanged(int? value)
    {
        OnPropertyChanged(nameof(RevertLinkGeometry));
    }

    [ExcludeFromDerivedGeneration] public string ShortId => CommitId.ToString()[..8];

    [ExcludeFromDerivedGeneration] public string DateText => $"{CreatedAt:yyyy-MM-dd HH:mm}";

    [ExcludeFromDerivedGeneration]
    public string DescriptionText =>
        !string.IsNullOrWhiteSpace(Message) ? Message : UiText.Format("PagesFormat", PageCount);

    public bool HasRevertLink => RevertRowOffset > 0;

    [ExcludeFromDerivedGeneration]
    public Geometry? RevertLinkGeometry => RevertRowOffset > 0 ? BuildRevertLink(RevertRowOffset.Value) : null;

    private static Geometry BuildRevertLink(int rowOffset)
    {
        double endY = 15 + RowHeight * rowOffset;
        return StreamGeometry.Parse(FormattableString.Invariant($"M 12,15 C 2,15 2,{endY} 12,{endY}"));
    }
}
