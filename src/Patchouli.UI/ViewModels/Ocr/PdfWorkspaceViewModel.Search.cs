using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels;

public sealed partial class PdfWorkspaceViewModel
{
    private const int BookSearchPageSize = 100;

    private int _bookSearchGeneration;
    private CancellationTokenSource? _bookSearchCancellation;
    private BookSearchResultViewModel? _selectedBookSearchRow;

    private AsyncCommand? _showSearchTabCommand;
    private AsyncCommand? _runBookSearchCommand;
    private AsyncCommand? _previousBookSearchMatchCommand;
    private AsyncCommand? _nextBookSearchMatchCommand;

    internal Func<SearchRequest, CancellationToken, Task<Result<SearchResultPage>>>? BookSearchHandler { get; set; }

    [ObservableProperty] public partial string BookSearchQuery { get; set; } = string.Empty;

    partial void OnBookSearchQueryChanged(string value)
    {
        ResetBookSearchState();
    }

    private readonly SnapshotObservableCollection<BookSearchResultViewModel> _bookSearchResults = new();

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<BookSearchResultViewModel> BookSearchResults => _bookSearchResults;

    [ObservableProperty] public partial bool IsBookSearchRunning { get; private set; }

    [ObservableProperty]
    public partial string BookSearchStatusText { get; private set; } =
        string.Empty;

    [ObservableProperty] public partial bool HasNoBookSearchResults { get; private set; } = true;

    [ObservableProperty]
    public partial string BookSearchMatchPositionText { get; private set; } =
        string.Empty;

    [ObservableProperty] public partial BookSearchResultViewModel? SelectedBookSearchResult { get; private set; }

    partial void OnSelectedBookSearchResultChanged(BookSearchResultViewModel? value)
    {
        if (!ReferenceEquals(_selectedBookSearchRow, value))
        {
            if (_selectedBookSearchRow is not null)
            {
                _selectedBookSearchRow.IsSelected = false;
            }

            _selectedBookSearchRow = value;
        }

        if (value is not null)
        {
            value.IsSelected = true;
        }

        UpdateBookSearchMatchPosition();
    }

    public bool IsSearchTabActive => !IsEditMode && !IsBookReadingMode && ActiveSidebarTab == SidebarTab.Search;

    [ExcludeFromDerivedGeneration]
    public AsyncCommand ShowSearchTabCommand => _showSearchTabCommand ??= new AsyncCommand(ShowSearchTabAsync);

    [ExcludeFromDerivedGeneration]
    public AsyncCommand RunBookSearchCommand => _runBookSearchCommand ??= new AsyncCommand(RunBookSearchAsync);

    [ExcludeFromDerivedGeneration]
    public AsyncCommand PreviousBookSearchMatchCommand => _previousBookSearchMatchCommand ??=
        new AsyncCommand(() => MoveBookSearchMatchAsync(-1), () => BookSearchResults.Count > 0);

    [ExcludeFromDerivedGeneration]
    public AsyncCommand NextBookSearchMatchCommand => _nextBookSearchMatchCommand ??=
        new AsyncCommand(() => MoveBookSearchMatchAsync(1), () => BookSearchResults.Count > 0);

    private async Task ShowSearchTabAsync()
    {
        ExitBookReading();
        IsSidebarOpen = true;
        await SwitchSidebarTabAsync(SidebarTab.Search);
    }

    private async Task RunBookSearchAsync()
    {
        using IDisposable? operation = EnterOperation();
        if (operation is null)
        {
            return;
        }

        int generation = ++_bookSearchGeneration;
        CancellationTokenSource cancellation = ReplaceBookSearchCancellation();
        CancellationToken token = cancellation.Token;
        IsBookSearchRunning = false;
        string query = BookSearchQuery.Trim();
        if (query.Length == 0)
        {
            ClearBookSearchResults();
            BookSearchStatusText = UiText.Get("EnterASearchTerm");
            return;
        }

        if (!TryGetDocumentInstanceId(out DocumentInstanceId documentId))
        {
            ClearBookSearchResults();
            BookSearchStatusText = UiText.Get("CurrentItemHasNoSearchableDocuments");
            return;
        }

        IsBookSearchRunning = true;
        BookSearchStatusText = UiText.Get("SearchingBookMessage");
        try
        {
            HostServices services = await _main.ServicesAsync();
            IDevicePdfWorkspace device = services.DevicePdfWorkspace;
            int libraryGeneration = _main.LibraryGeneration;
            List<BookSearchResultViewModel> collected = [];
            string? cursor = null;
            string indexStatus = SearchIndexStatusValue.Current;
            string? affectedScopes = null;
            int matchedPages = 0;
            do
            {
                SearchRequest request = new(query, documentId, BookSearchPageSize, cursor)
                {
                    IncludeAllMatchedUnits = true,
                    IncludeAllDocumentPages = true
                };
                Result<SearchResultPage> page = BookSearchHandler is { } handler
                    ? await handler(request, token)
                    : await device.SearchBookAsync(request, token);
                token.ThrowIfCancellationRequested();
                if (page.IsFailure)
                {
                    if (IsCurrentBookSearchContext(generation, services, libraryGeneration, documentId))
                    {
                        ClearBookSearchResults();
                        BookSearchStatusText = $"ERROR {page.ErrorCode}: {page.ErrorMessage}";
                        Status = BookSearchStatusText;
                    }

                    return;
                }

                matchedPages += page.Value.Results.Count;
                int firstIndex = collected.Count;
                List<BookSearchResultViewModel> batch = await Task.Run(() =>
                {
                    List<BookSearchResultViewModel> rows = [];
                    foreach (SearchPageResult hit in page.Value.Results)
                    {
                        foreach (SearchMatchedUnit unit in hit.MatchedUnits.Where(unit => unit.IsMatch))
                        {
                            rows.Add(new BookSearchResultViewModel(
                                new SearchMatchedUnitViewModel(
                                    unit.UnitId.ToString(), unit.Text, unit.BoxType, unit.Ordinal,
                                    unit.IsMatch, hit.DocumentInstanceId, hit.PageIndex, unit.BoxId,
                                    unit.TreeRevisionId),
                                query, hit.PageLabel, firstIndex + rows.Count));
                        }
                    }

                    return rows;
                }, token);
                collected.AddRange(batch);

                cursor = page.Value.NextCursor;
                indexStatus = page.Value.IndexStatus;
                affectedScopes = page.Value.AffectedScopesSummary;
            } while (cursor is not null && !token.IsCancellationRequested);

            if (!IsCurrentBookSearchContext(generation, services, libraryGeneration, documentId))
            {
                return;
            }

            ReplaceBookSearchResults(collected);
            string status = collected.Count == 0
                ? UiText.Get("NoMatches")
                : UiText.Format("HitsPages", collected.Count, matchedPages);

            if (indexStatus != SearchIndexStatusValue.Current)
            {
                status += UiText.Format("IndexStatus", indexStatus);
            }

            if (!string.IsNullOrWhiteSpace(affectedScopes))
            {
                status += $" {affectedScopes}";
            }

            BookSearchStatusText = status;
            Status = collected.Count == 0
                ? UiText.Format("NoMatchesForInThisBook", query)
                : UiText.Format("FoundMatchesForInThisBook", collected.Count, query);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (Volatile.Read(ref _bookSearchGeneration) == generation)
            {
                IsBookSearchRunning = false;
            }
        }
    }

    internal void ResetBookSearchState()
    {
        Interlocked.Increment(ref _bookSearchGeneration);
        CancellationTokenSource? cancellation = _bookSearchCancellation;
        _bookSearchCancellation = null;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }

        ClearBookSearchResults();
        IsBookSearchRunning = false;
        BookSearchStatusText = string.Empty;
    }

    internal async Task JumpToBookSearchResultAsync(BookSearchResultViewModel result)
    {
        if (!BookSearchResults.Contains(result))
        {
            return;
        }

        int pageNumber = result.PageIndex + 1;
        if (PageIndex != result.PageIndex)
        {
            await GoToPageAsync(pageNumber);
        }

        if (PageIndex != result.PageIndex || !BookSearchResults.Contains(result))
        {
            return;
        }

        SelectedBookSearchResult = result;
        if (!TryHighlightBox(result.BoxId))
        {
            Status = UiText.Format("OpenedPageMatchingBoxMissingInThis", pageNumber);
        }
    }

    private Task MoveBookSearchMatchAsync(int delta)
    {
        if (BookSearchResults.Count == 0)
        {
            return Task.CompletedTask;
        }

        int current = SelectedBookSearchResult?.Index ?? (delta > 0 ? -1 : 0);
        int next = (current + delta + BookSearchResults.Count) % BookSearchResults.Count;
        return JumpToBookSearchResultAsync(BookSearchResults[next]);
    }

    private bool IsCurrentBookSearchContext(int generation, HostServices services, int libraryGeneration,
        DocumentInstanceId documentId)
    {
        return Volatile.Read(ref _bookSearchGeneration) == generation &&
               _main.IsCurrentLibraryContext(services, libraryGeneration) &&
               TryGetDocumentInstanceId(out DocumentInstanceId current) &&
               current.Equals(documentId);
    }

    private CancellationTokenSource ReplaceBookSearchCancellation()
    {
        CancellationTokenSource? previous = _bookSearchCancellation;
        _bookSearchCancellation = null;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        _bookSearchCancellation = _workspaceCancellation.IsCancellationRequested
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(_workspaceCancellation.Token);
        return _bookSearchCancellation;
    }

    private void ClearBookSearchResults()
    {
        SelectedBookSearchResult = null;
        BookSearchResults.Clear();
        HasNoBookSearchResults = true;
        UpdateBookSearchMatchPosition();
        NotifyBookSearchMatchCommands();
    }

    private void ReplaceBookSearchResults(List<BookSearchResultViewModel> results)
    {
        SelectedBookSearchResult = null;
        _bookSearchResults.ReplaceWith(results);

        HasNoBookSearchResults = results.Count == 0;
        UpdateBookSearchMatchPosition();
        NotifyBookSearchMatchCommands();
    }

    private void UpdateBookSearchMatchPosition()
    {
        BookSearchMatchPositionText = BookSearchResults.Count == 0
            ? string.Empty
            : $"{(SelectedBookSearchResult?.Index ?? -1) + 1} / {BookSearchResults.Count}";
    }

    private void NotifyBookSearchMatchCommands()
    {
        _previousBookSearchMatchCommand?.NotifyCanExecuteChanged();
        _nextBookSearchMatchCommand?.NotifyCanExecuteChanged();
    }
}
