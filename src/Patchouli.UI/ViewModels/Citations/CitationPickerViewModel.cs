using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases.Citations;

namespace Patchouli.UI.ViewModels.Citations;

public sealed partial class CitationPickerResultViewModel : ViewModelBase
{
    public CitationPickerResultViewModel(CitationPickerItem row, ICommand addCommand)
    {
        Row = row;
        AddCommand = addCommand;
    }

    public CitationPickerItem Row { get; }

    public ICommand AddCommand { get; }

    [ExcludeFromDerivedGeneration] public ItemId ItemId => Row.ItemId;

    [ExcludeFromDerivedGeneration] public string Title => Row.Title;

    [ExcludeFromDerivedGeneration]
    public string MetaLine
    {
        get
        {
            List<string> parts = new();
            if (!string.IsNullOrWhiteSpace(Row.Authors))
            {
                parts.Add(Row.Authors);
            }

            if (!string.IsNullOrWhiteSpace(Row.Year))
            {
                parts.Add(Row.Year!);
            }

            if (!string.IsNullOrWhiteSpace(Row.PublicationTitle))
            {
                parts.Add(Row.PublicationTitle!);
            }

            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty] public partial bool IsPicked { get; set; }
}

public sealed partial class CitationPickerEntryViewModel : ViewModelBase
{
    public CitationPickerEntryViewModel(
        CitationPickerItem row,
        ICommand removeCommand,
        ICommand moveUpCommand,
        ICommand moveDownCommand)
    {
        Row = row;
        RemoveCommand = removeCommand;
        MoveUpCommand = moveUpCommand;
        MoveDownCommand = moveDownCommand;
    }

    public CitationPickerItem Row { get; }

    public ICommand RemoveCommand { get; }

    public ICommand MoveUpCommand { get; }

    public ICommand MoveDownCommand { get; }

    [ExcludeFromDerivedGeneration] public ItemId ItemId => Row.ItemId;

    [ExcludeFromDerivedGeneration] public string Title => Row.Title;

    [ExcludeFromDerivedGeneration] public string MetaLine => $"{Row.Authors} {Row.Year}".Trim();

    [ObservableProperty] public partial string Locator { get; set; } = "";

    [ObservableProperty] public partial string Label { get; set; } = "";

    [ObservableProperty] public partial string Prefix { get; set; } = "";

    [ObservableProperty] public partial string Suffix { get; set; } = "";

    [ObservableProperty] public partial bool SuppressAuthor { get; set; }

    public CitationBridgePickEntry ToBridgeEntry()
    {
        return new CitationBridgePickEntry(
            ItemId,
            NullIfWhiteSpace(Locator),
            NullIfWhiteSpace(Label),
            NullIfWhiteSpace(Prefix),
            NullIfWhiteSpace(Suffix),
            SuppressAuthor);
    }

    private static string? NullIfWhiteSpace(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed partial class CitationPickerViewModel : ViewModelBase
{
    private int _searchGeneration;
    private const int PageSize = 50;

    private readonly ICitationUseCases _query;
    private readonly TimeSpan _debounce;
    private CancellationTokenSource? _searchCancellation;
    private int _searchLimit = PageSize;

    public CitationPickerViewModel(ICitationUseCases query, TimeSpan? debounce = null)
    {
        _query = query;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(300);

        AddResultCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<CitationPickerResultViewModel>(AddResult);
        RemoveEntryCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<CitationPickerEntryViewModel>(RemoveEntry);
        MoveUpCommand =
            new CommunityToolkit.Mvvm.Input.RelayCommand<CitationPickerEntryViewModel>(entry => MoveEntry(entry, -1));
        MoveDownCommand =
            new CommunityToolkit.Mvvm.Input.RelayCommand<CitationPickerEntryViewModel>(entry => MoveEntry(entry, +1));
        LoadMoreCommand = new AsyncCommand(LoadMoreAsync, () => HasMore && !IsSearching);
        ConfirmCommand = new RelayCommand(_ => Confirm());
        CancelCommand = new RelayCommand(_ => Cancel());
    }

    public ObservableCollection<CitationPickerResultViewModel> Results { get; } = new();

    public ObservableCollection<CitationPickerEntryViewModel> Picked { get; } = new();

    public ICommand AddResultCommand { get; }

    public ICommand RemoveEntryCommand { get; }

    public ICommand MoveUpCommand { get; }

    public ICommand MoveDownCommand { get; }

    public AsyncCommand LoadMoreCommand { get; }

    public ICommand ConfirmCommand { get; }

    public ICommand CancelCommand { get; }

    public Action<CitationPickBridgeResult>? RequestClose { get; set; }

    [ObservableProperty] public partial string SearchText { get; set; } = "";

    [ObservableProperty] public partial string StatusText { get; set; } = "";

    [ObservableProperty] public partial bool IsSearching { get; set; }

    [ObservableProperty] public partial bool HasMore { get; set; }

    public bool HasPicked => Picked.Count > 0;

    public string PickedSummary =>
        Picked.Count == 0 ? UiText.Get("NoItemsSelected") : UiText.Format("Selected", Picked.Count);

    partial void OnSearchTextChanged(string value)
    {
        ScheduleSearch();
    }

    public Task InitializeAsync()
    {
        return RunSearchAsync(true);
    }

    public Task SearchNowAsync()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        return RunSearchAsync(true, _searchCancellation.Token);
    }

    private void ScheduleSearch()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        CancellationToken token = _searchCancellation.Token;
        _ = DebouncedSearchAsync(token);
    }

    private async Task DebouncedSearchAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_debounce, token);
            await RunSearchAsync(true, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunSearchAsync(bool reset, CancellationToken cancellationToken = default)
    {
        if (reset)
        {
            _searchLimit = PageSize;
            Results.Clear();
        }

        string text = SearchText.Trim();
        int generation = ++_searchGeneration;
        int limit = _searchLimit;
        IsSearching = true;
        StatusText = "";
        try
        {
            Result<IReadOnlyList<CitationPickerItem>> found =
                await _query.QueryPickerAsync(text, limit, cancellationToken);
            if (generation != _searchGeneration || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (found.IsFailure)
            {
                StatusText = UiText.Format("SearchFailed", found.ErrorMessage);
                HasMore = false;
                return;
            }

            IReadOnlyList<CitationPickerItem> rows = found.Value;
            HasMore = rows.Count >= limit && limit < CitationLimits.MaxPickerResults;

            foreach (CitationPickerItem row in rows)
            {
                if (Results.Any(result => result.ItemId == row.ItemId))
                {
                    continue;
                }

                CitationPickerResultViewModel result = new(row, AddResultCommand)
                {
                    IsPicked = Picked.Any(entry => entry.ItemId == row.ItemId)
                };
                Results.Add(result);
            }

            if (Results.Count == 0)
            {
                StatusText = text.Length == 0
                    ? UiText.Get("NoItemsAvailableToCite")
                    : UiText.Format("NoItemsMatch", text);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearching = false;
                LoadMoreCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private async Task LoadMoreAsync()
    {
        _searchLimit = Math.Min(_searchLimit + PageSize, CitationLimits.MaxPickerResults);

        await RunSearchAsync(false);
    }

    private void AddResult(CitationPickerResultViewModel? result)
    {
        if (result is null)
        {
            return;
        }

        if (Picked.Any(entry => entry.ItemId == result.ItemId))
        {
            StatusText = UiText.Get("ItemAlreadyInCitationList");
            return;
        }

        if (Picked.Count >= CitationLimits.MaxPickEntries)
        {
            StatusText = UiText.Format("SelectUpToItemsPerCitationRemove", CitationLimits.MaxPickEntries);
            return;
        }

        Picked.Add(new CitationPickerEntryViewModel(result.Row, RemoveEntryCommand, MoveUpCommand, MoveDownCommand));
        result.IsPicked = true;
        Raise(nameof(HasPicked));
        Raise(nameof(PickedSummary));
    }

    private void RemoveEntry(CitationPickerEntryViewModel? entry)
    {
        if (entry is null || !Picked.Remove(entry))
        {
            return;
        }

        CitationPickerResultViewModel? result = Results.FirstOrDefault(candidate => candidate.ItemId == entry.ItemId);
        if (result is not null)
        {
            result.IsPicked = false;
        }

        Raise(nameof(HasPicked));
        Raise(nameof(PickedSummary));
    }

    private void MoveEntry(CitationPickerEntryViewModel? entry, int delta)
    {
        if (entry is null)
        {
            return;
        }

        int index = Picked.IndexOf(entry);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= Picked.Count)
        {
            return;
        }

        Picked.Move(index, target);
    }

    private void Confirm()
    {
        CitationBridgePickEntry[] entries = Picked.Select(static entry => entry.ToBridgeEntry()).ToArray();
        RequestClose?.Invoke(entries.Length == 0
            ? CitationPickBridgeResult.CancelledResult
            : new CitationPickBridgeResult(CitationPickOutcome.Confirmed, entries));
    }

    private void Cancel()
    {
        RequestClose?.Invoke(CitationPickBridgeResult.CancelledResult);
    }
}
