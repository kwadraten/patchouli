using System.ComponentModel;
using System.Reactive.Concurrency;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.UI;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;
using Patchouli.UseCases.Search;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class SearchEvidenceUseCaseTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Full_text_command_sends_the_trimmed_query_and_filters_and_projects_hits()
    {
        HitFixture hit = new();
        LibraryFullTextSearchRequest? request = null;
        using Harness harness = new(new FakeSearchUseCases
        {
            Search = (query, _) =>
            {
                request = query;
                return Task.FromResult(hit.SearchResult());
            }
        });
        SearchFilterRowViewModel filter = Assert.Single(harness.Main.SearchFilters.FilterRows);
        filter.Key = SearchFilterKeyOption.For(BibliographicSearchFilterKeys.Author);
        filter.Value = "LeCun";

        await RunSearchAsync(harness.ViewModel, "  needle  ");

        Assert.NotNull(request);
        Assert.Equal("needle", request.Query);
        Assert.Equal(new BibliographicSearchFilter(BibliographicSearchFilterKeys.Author, "LeCun"),
            Assert.Single(request.ItemFilters!));
        SearchHitItemViewModel row = Assert.Single(harness.ViewModel.FullTextResults);
        Assert.Equal("Test item", row.Item.Title);
        SearchHitSnippetViewModel snippet = Assert.Single(row.Snippets);
        Assert.Equal("needle", snippet.Hit);
        Assert.Equal(hit.Match.UnitId.ToString(), harness.ViewModel.UnitId);
        Assert.Equal(SearchIndexStatusValue.Current, harness.ViewModel.IndexStatus);
        Assert.Equal("42", harness.ViewModel.EstimatedTotalText);
        Assert.True(harness.ViewModel.HasResults);
        Assert.False(harness.ViewModel.IsSearching);
    }

    [Fact]
    public async Task Expanding_a_hit_fetches_context_and_preserves_the_hit_in_reading_order()
    {
        HitFixture hit = new();
        SearchMatchedUnit before = hit.Neighbor("Before", 0);
        SearchMatchedUnit after = hit.Neighbor("After", 2);
        List<LibrarySearchContextRequest> requests = [];
        using Harness harness = new(new FakeSearchUseCases
        {
            Search = (_, _) => Task.FromResult(hit.SearchResult()),
            Context = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(Result<IReadOnlyList<SearchMatchedUnit>>.Success([before, hit.Match, after]));
            }
        });
        await RunSearchAsync(harness.ViewModel, "needle");
        SearchHitItemViewModel row = Assert.Single(harness.ViewModel.FullTextResults);
        SearchHitSnippetViewModel original = Assert.Single(row.Snippets);
        Assert.Empty(requests);
        row.IsExpanded = false;

        TaskCompletionSource resized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(row.DetailsContainerHeight))
            {
                resized.TrySetResult();
            }
        };
        row.ToggleExpandedCommand.Execute(null);
        await resized.Task.WaitAsync(Timeout);

        Assert.Equal(new LibrarySearchContextRequest(hit.Match.UnitId), Assert.Single(requests));
        Assert.Equal(new[] { before.Text, hit.Match.Text, after.Text }, row.Snippets.Select(s => s.Unit.Text));
        Assert.Same(original, row.Snippets[1]);
        Assert.False(row.Snippets[0].Unit.IsMatch);
        Assert.False(row.Snippets[2].Unit.IsMatch);
        Assert.Equal(hit.Document, row.Snippets[0].Unit.DocumentInstanceId);
        Assert.Equal(before.BoxId, row.Snippets[0].Unit.BoxId);
        Assert.Equal(94d, row.DetailsHeight);
        row.ToggleExpandedCommand.Execute(null);
        row.ToggleExpandedCommand.Execute(null);
        Assert.Single(requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Markdown_command_resolves_the_versioned_box_or_the_page_at_head(bool versionedBox)
    {
        HitFixture hit = new();
        DocumentTreeRevisionId? revision = versionedBox ? hit.Match.TreeRevisionId : null;
        DocumentBoxId? box = versionedBox ? hit.Match.BoxId : null;
        LibraryEvidenceRequest? request = null;
        using Harness harness = new(new FakeSearchUseCases
        {
            Evidence = (evidence, _) =>
            {
                request = evidence;
                return Task.FromResult(Result<EvidencePageText>.Success(new EvidencePageText(hit.Document,
                    hit.Match.PageId, 3, null, "Test item", hit.Match.TreeRevisionId, box, "# Evidence")));
            }
        });
        string uri = PatchouliUriNavigationParser.BuildTextPageUri(hit.Document, 2, revision, box);
        await harness.ViewModel.CopyVersionedUriAsync(uri);

        await harness.ViewModel.MarkdownCommand.ExecuteAsync();

        Assert.Equal(new LibraryEvidenceRequest(hit.Document, 3, revision, box), request);
        Assert.Equal("# Evidence", harness.ViewModel.Markdown);
        Assert.Equal("# Evidence", harness.ViewModel.Output);
    }

    [Fact]
    public async Task New_search_cancels_the_previous_use_case_and_publishes_its_own_result()
    {
        HitFixture hit = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Harness harness = new(new FakeSearchUseCases
        {
            Search = async (request, token) =>
            {
                if (request.Query == "old query")
                {
                    started.SetResult();
                    try
                    {
                        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        cancelled.TrySetResult();
                        throw;
                    }
                }

                return hit.SearchResult();
            }
        });
        SearchEvidenceViewModel viewModel = harness.ViewModel;
        viewModel.Query = "old query";
        await viewModel.SearchCommand.ExecuteAsync();
        await started.Task.WaitAsync(Timeout);
        Assert.True(viewModel.IsSearching);

        await RunSearchAsync(viewModel, "needle");
        await cancelled.Task.WaitAsync(Timeout);

        Assert.Equal(hit.Match.UnitId.ToString(), viewModel.UnitId);
        Assert.Single(viewModel.FullTextResults);
        Assert.False(harness.Main.StatusIsError);
    }

    [Fact]
    public async Task Collapsing_a_hit_cancels_its_context_request()
    {
        HitFixture hit = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Harness harness = new(new FakeSearchUseCases
        {
            Search = (_, _) => Task.FromResult(hit.SearchResult()),
            Context = async (_, token) =>
            {
                using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
                started.SetResult();
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
                return Result<IReadOnlyList<SearchMatchedUnit>>.Success([]);
            }
        });
        await RunSearchAsync(harness.ViewModel, "needle");
        SearchHitItemViewModel row = Assert.Single(harness.ViewModel.FullTextResults);
        row.IsExpanded = false;
        row.ToggleExpandedCommand.Execute(null);
        await started.Task.WaitAsync(Timeout);

        row.ToggleExpandedCommand.Execute(null);
        await cancelled.Task.WaitAsync(Timeout);

        Assert.Single(row.Snippets);
        Assert.False(harness.Main.StatusIsError);
    }

    [Fact]
    public async Task Unavailable_search_clears_previous_hits_and_reports_a_session_error()
    {
        HitFixture hit = new();
        using Harness harness = new(new FakeSearchUseCases
        {
            Search = (request, _) => Task.FromResult(request.Query == "needle"
                ? hit.SearchResult()
                : Result<LibrarySearchPage>.Failure(SessionErrorCodes.CapabilityUnavailable, "Unavailable"))
        });
        SearchEvidenceViewModel viewModel = harness.ViewModel;
        await RunSearchAsync(viewModel, "needle");
        Assert.True(viewModel.HasResults);

        await RunSearchAsync(viewModel, "unavailable");

        Assert.Empty(viewModel.FullTextResults);
        Assert.Empty(viewModel.SearchUnits);
        Assert.False(viewModel.HasResults);
        Assert.False(viewModel.HasNoResults);
        Assert.False(viewModel.IsSearching);
        Assert.Contains(SessionErrorCodes.CapabilityUnavailable, viewModel.Output);
        Assert.Contains("当前资料库会话不支持", harness.Main.Status);
        Assert.Equal(viewModel.Output, harness.Main.Status);
        Assert.True(harness.Main.StatusIsError);
    }

    [Fact]
    public async Task Unavailable_evidence_is_reported_before_jump_or_copy()
    {
        HitFixture hit = new();
        List<LibraryEvidenceRequest> requests = [];
        using Harness harness = new(new FakeSearchUseCases
        {
            Search = (_, _) => Task.FromResult(hit.SearchResult()),
            Evidence = (request, _) =>
            {
                requests.Add(request);
                return Task.FromResult(
                    Result<EvidencePageText>.Failure(SessionErrorCodes.CapabilityUnavailable, "Unavailable"));
            }
        });
        SearchEvidenceViewModel viewModel = harness.ViewModel;
        await RunSearchAsync(viewModel, "needle");
        SearchHitSnippetViewModel snippet = Assert.Single(Assert.Single(viewModel.FullTextResults).Snippets);

        await snippet.JumpCommand.ExecuteAsync();
        await viewModel.CopyEvidenceMarkdownForSearchUnitAsync(snippet.Unit);

        LibraryEvidenceRequest expected = new(hit.Document, 3, hit.Match.TreeRevisionId, hit.Match.BoxId);
        Assert.Equal(new[] { expected, expected }, requests);
        Assert.Null(harness.Clipboard.Text);
        Assert.Empty(viewModel.Markdown);
        Assert.Contains(SessionErrorCodes.CapabilityUnavailable, viewModel.Output);
        Assert.Equal(viewModel.Output, harness.Main.Status);
        Assert.True(harness.Main.StatusIsError);
    }

    private static async Task RunSearchAsync(SearchEvidenceViewModel viewModel, string query)
    {
        TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(viewModel.IsSearching) && !viewModel.IsSearching)
            {
                published.TrySetResult();
            }
        }

        viewModel.Query = query;
        viewModel.PropertyChanged += OnPropertyChanged;
        try
        {
            await viewModel.SearchCommand.ExecuteAsync();
            await published.Task.WaitAsync(Timeout);
        }
        finally
        {
            viewModel.PropertyChanged -= OnPropertyChanged;
        }
    }

    private sealed class HitFixture
    {
        public DocumentInstanceId Document { get; } = DocumentInstanceId.New();

        public SearchMatchedUnit Match { get; } = new(SearchUnitId.New(), PageId.New(), DocumentBoxId.New(),
            "A needle in the text", "text", 1, DocumentTreeRevisionId.New(), true);

        public SearchMatchedUnit Neighbor(string text, int ordinal)
        {
            return new SearchMatchedUnit(SearchUnitId.New(), Match.PageId, DocumentBoxId.New(), text, "text",
                ordinal, Match.TreeRevisionId, false);
        }

        public Result<LibrarySearchPage> SearchResult()
        {
            SearchPageResult page = new(ItemId.New(), "Test item", Document, Match.PageId, null, 2, [Match], false,
                SearchIndexStatusValue.Current);
            return Result<LibrarySearchPage>.Success(new LibrarySearchPage([page], null, 42,
                SearchIndexStatusValue.Current));
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly TemporaryAppSettingsFile _settings = new();

        public Harness(ILibrarySearchUseCases useCases)
        {
            Main = new MainWindowViewModel(Clipboard, settingsPath: _settings.Path);
            ViewModel = new SearchEvidenceViewModel(Main, ImmediateScheduler.Instance, ImmediateScheduler.Instance,
                searchUseCases: useCases);
        }

        public FakeClipboard Clipboard { get; } = new();
        public MainWindowViewModel Main { get; }
        public SearchEvidenceViewModel ViewModel { get; }

        public void Dispose()
        {
            ViewModel.Dispose();
            Main.Dispose();
            _settings.Dispose();
        }
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public Task SetTextAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync()
        {
            return Task.FromResult(Text);
        }
    }

    private sealed class FakeSearchUseCases : ILibrarySearchUseCases
    {
        public Func<LibraryFullTextSearchRequest, CancellationToken, Task<Result<LibrarySearchPage>>> Search
        {
            get;
            init;
        }
            = (_, _) => throw new InvalidOperationException("Unexpected search request.");

        public Func<LibrarySearchContextRequest, CancellationToken, Task<Result<IReadOnlyList<SearchMatchedUnit>>>>
            Context { get; init; } = (_, _) => throw new InvalidOperationException("Unexpected context request.");

        public Func<LibraryEvidenceRequest, CancellationToken, Task<Result<EvidencePageText>>> Evidence { get; init; }
            = (_, _) => throw new InvalidOperationException("Unexpected evidence request.");

        public Task<Result<LibrarySearchPage>> SearchAsync(LibraryFullTextSearchRequest request,
            CancellationToken cancellationToken = default)
        {
            return Search(request, cancellationToken);
        }

        public Task<Result<IReadOnlyList<SearchMatchedUnit>>> GetContextAsync(LibrarySearchContextRequest request,
            CancellationToken cancellationToken = default)
        {
            return Context(request, cancellationToken);
        }

        public Task<Result<EvidencePageText>> ResolveEvidenceAsync(LibraryEvidenceRequest request,
            CancellationToken cancellationToken = default)
        {
            return Evidence(request, cancellationToken);
        }
    }
}
