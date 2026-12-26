using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Patchouli.Core.Bibliography;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Dialogs;

public sealed class PurgeConfirmDialogViewModel : ViewModelBase
{
    public const int PreviewLimit = 20;

    public PurgeConfirmDialogViewModel(
        IReadOnlyList<string> titles,
        IReadOnlyList<ItemPurgeDependencyReport> reports,
        bool deleteLocalFiles = false)
    {
        DeleteLocalFiles = deleteLocalFiles;
        Titles = titles.ToArray();
        Reports = reports.ToArray();
        DisplayedTitles = Titles.Take(PreviewLimit).ToArray();
        DisplayedReports = Reports.Take(PreviewLimit).ToArray();
        ToggleDetailsCommand = new AsyncCommand(ToggleDetailsAsync);
        ConfirmCommand = new RelayCommand(_ => RequestClose?.Invoke(true));
        CancelCommand = new RelayCommand(_ => RequestClose?.Invoke(false));
    }

    public IReadOnlyList<string> Titles { get; }

    public IReadOnlyList<ItemPurgeDependencyReport> Reports { get; }
    public IReadOnlyList<string> DisplayedTitles { get; }
    public IReadOnlyList<ItemPurgeDependencyReport> DisplayedReports { get; }
    public bool HasHiddenPreviewItems => Titles.Count > PreviewLimit || Reports.Count > PreviewLimit;

    public string PreviewLimitMessage => HasHiddenPreviewItems
        ? UiText.Format("PreviewingTheFirstOnlyConfirmingDeletesAll", PreviewLimit, Titles.Count)
        : "";

    public bool DeleteLocalFiles { get; }

    public string SummaryMessage => DeleteLocalFiles
        ? UiText.Format("ConfirmPermanentItemDeletion", Titles.Count)
        : UiText.Format("TheFollowingItemsTheirPageTreesAndFormat", Titles.Count);

    public string LocalFileWarning => DeleteLocalFiles
        ? UiText.Get("AlsoPermanentlyDeleteUnsharedLocalFilesIncluding")
        : "";

    public string ConfirmText =>
        DeleteLocalFiles ? UiText.Get("DeleteItemsAndFilesPermanently") : UiText.Get("DeletePermanently");

    public int TotalSnapshotCount => Reports.Sum(report => report.SnapshotCount);

    public bool AnyActiveOcr => Reports.Any(report => report.HasActiveOcr);

    public bool AnyOcrCandidates => Reports.Any(report => report.HasOcrCandidates);

    public bool AnyWorking => Reports.Any(report => report.HasWorking);

    public string DependencySummaryMessage =>
        UiText.Format("SelectionDependenciesSnapshotShardReferencesActiveOCR", TotalSnapshotCount, AnyActiveOcr,
            AnyOcrCandidates, AnyWorking);

    private bool _isDetailsVisible;

    public bool IsDetailsVisible
    {
        get => _isDetailsVisible;
        set
        {
            if (_isDetailsVisible != value)
            {
                _isDetailsVisible = value;
                Raise();
                Raise(nameof(DetailsToggleText));
            }
        }
    }

    public string DetailsToggleText => IsDetailsVisible ? UiText.Get("HideDetails") : UiText.Get("ShowDetails");

    public AsyncCommand ToggleDetailsCommand { get; }

    public RelayCommand ConfirmCommand { get; }

    public RelayCommand CancelCommand { get; }

    public Action<bool?>? RequestClose { get; set; }

    private Task ToggleDetailsAsync()
    {
        IsDetailsVisible = !IsDetailsVisible;
        return Task.CompletedTask;
    }
}
