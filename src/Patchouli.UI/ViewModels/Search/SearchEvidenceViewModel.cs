using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.Composition;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UseCases;
using Patchouli.UseCases.Search;

namespace Patchouli.UI.ViewModels;

public sealed partial class SearchEvidenceViewModel : ViewModelBase
{
    private static readonly TimeSpan DefaultSearchThrottle = TimeSpan.Zero;

    private readonly MainWindowViewModel _main;
    private readonly ILibrarySearchUseCases? _searchUseCases;
    private readonly IScheduler _timingScheduler;
    private readonly IScheduler _uiScheduler;
    private readonly TimeSpan _searchThrottle;
    private readonly Subject<Unit> _searchRequests = new();
    private int _activeSearchId;
    private bool _suppressHitExpansionChanged;

    public string DocumentInstanceId { get; set; } = "";
    [ObservableProperty] public partial string UnitId { get; private set; } = "";
    [ObservableProperty] public partial string VersionedUri { get; private set; } = "";
    [ObservableProperty] public partial string Markdown { get; internal set; } = "";
    [ObservableProperty] public partial string Output { get; internal set; } = "";
    [ObservableProperty] public partial string IndexStatus { get; private set; } = "";
    [ObservableProperty] public partial string AffectedScopesSummary { get; private set; } = "";
    [ObservableProperty] public partial string EstimatedTotalText { get; private set; } = "";
    public ObservableCollection<string> SearchUnits { get; } = new();
    public ObservableCollection<SearchHitItemViewModel> FullTextResults { get; } = new();

    [ObservableProperty] public partial bool HasResults { get; private set; }

    [ObservableProperty] public partial bool HasNoResults { get; private set; }

    [ObservableProperty] public partial bool AreAllHitsExpanded { get; private set; }

    [ObservableProperty] public partial string ToggleAllHitsExpandedText { get; private set; } = "全部展开";

    public event Action<SearchHitItemViewModel>? HitExpansionChanged;

    /// <summary>Raised once after all hit rows were expanded or collapsed together.</summary>
    public event Action<bool>? AllHitsExpansionChanged;

    public AsyncCommand RebuildCommand { get; }
    public AsyncCommand SearchCommand { get; }
    public AsyncCommand MarkdownCommand { get; }
    public AsyncCommand CopyMarkdownCommand { get; }
    public RelayCommand ToggleAllHitsExpandedCommand { get; }

    [ObservableProperty] public partial bool IsSearching { get; private set; }
    [ObservableProperty] private partial bool SearchFailed { get; set; }

    public SearchEvidenceViewModel(MainWindowViewModel m)
        : this(m, null)
    {
    }

    public SearchEvidenceViewModel(MainWindowViewModel m, ILibrarySearchUseCases? searchUseCases)
        : this(
            m,
            TaskPoolScheduler.Default,
            SynchronizationContext.Current is { } synchronizationContext
                ? new SynchronizationContextScheduler(synchronizationContext)
                : CurrentThreadScheduler.Instance,
            searchUseCases: searchUseCases)
    {
    }

    internal SearchEvidenceViewModel(
        MainWindowViewModel m,
        IScheduler timingScheduler,
        IScheduler uiScheduler,
        TimeSpan? searchThrottle = null,
        ILibrarySearchUseCases? searchUseCases = null)
    {
        using IDisposable commandActivityTracker = AsyncCommand.UseActivityTracker(m.ActivityTracker);
        _main = m;
        _searchUseCases = searchUseCases;
        _timingScheduler = timingScheduler;
        _uiScheduler = uiScheduler;
        _searchThrottle = searchThrottle ?? DefaultSearchThrottle;

        Register(_searchRequests);

        RebuildCommand = new AsyncCommand(async () =>
        {
            HostServices s = await _main.ServicesAsync();
            int libraryGeneration = _main.LibraryGeneration;
            Result a = await s.SearchUnits.RebuildForDocumentInstanceAsync(
                Patchouli.Core.Ids.DocumentInstanceId.Parse(DocumentInstanceId));
            Result b = await s.SearchIndex.RebuildFtsForDocumentInstanceAsync(
                Patchouli.Core.Ids.DocumentInstanceId.Parse(DocumentInstanceId));
            if (!_main.IsCurrentLibraryContext(s, libraryGeneration))
            {
                return;
            }

            Output = a.IsSuccess && b.IsSuccess ? "搜索单元和 FTS 已重建。" : $"ERROR {a.ErrorCode ?? b.ErrorCode}";
            await _main.LogOperationAsync("rebuild_search_fts", Output);
        });
        SearchCommand = new AsyncCommand(ExecuteSearchCommandAsync);
        MarkdownCommand = new AsyncCommand(async cancellationToken =>
        {
            int libraryGeneration = _main.LibraryGeneration;
            Result<EvidencePageText> result = await ResolveEvidenceAsync(VersionedUri, cancellationToken);
            if (libraryGeneration != _main.LibraryGeneration)
            {
                return;
            }

            Markdown = result.IsSuccess ? result.Value.Markdown : "";
            if (result.IsSuccess)
            {
                Output = Markdown;
            }
            else
            {
                ReportFailure(result.ErrorCode, result.ErrorMessage);
            }
        });
        CopyMarkdownCommand = new AsyncCommand(async () =>
        {
            if (string.IsNullOrWhiteSpace(Markdown))
            {
                Output = "ERROR validation_failed: 请先生成证据 Markdown。";
            }
            else
            {
                try
                {
                    await _main.Clipboard.SetTextAsync(Markdown);
                    Output = "Copied Evidence Markdown";
                }
                catch (Exception ex)
                {
                    Output = $"ERROR clipboard_unavailable: {ex.Message}";
                }
            }

            await _main.LogOperationAsync("copy_evidence_markdown", Output);
        });
        ToggleAllHitsExpandedCommand = new RelayCommand(_ => SetAllHitsExpanded(!AreAllHitsExpanded));

        Register(ReactiveUiFlow.SubscribeLatest(
            _searchRequests,
            _searchThrottle,
            _timingScheduler,
            _uiScheduler,
            ExecuteSearchAsync,
            exception => _main.ReportError($"搜索失败：{exception.Message}")));

        IObservable<EventPattern<PropertyChangedEventArgs>> propertyChanges = Observable
            .FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => PropertyChanged += h,
                h => PropertyChanged -= h);

        IObservable<Unit> searchStateChanged = propertyChanges
            .Where(e => e.EventArgs.PropertyName is nameof(Query) or nameof(IsSearching) or nameof(SearchFailed))
            .Select(_ => Unit.Default);

        IObservable<EventPattern<NotifyCollectionChangedEventArgs>> fullTextCollectionChanges = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => FullTextResults.CollectionChanged += h,
                h => FullTextResults.CollectionChanged -= h);

        IObservable<Unit> fullTextRowsChanged = fullTextCollectionChanges.Select(_ => Unit.Default);

        fullTextRowsChanged
            .Select(_ => FullTextResults.Count > 0)
            .BindOutput(this, has => HasResults = has, ImmediateScheduler.Instance, null, true,
                FullTextResults.Count > 0);

        Observable.Merge(fullTextRowsChanged, searchStateChanged)
            .Select(_ => FullTextResults.Count == 0 && !IsSearching && !SearchFailed &&
                         !string.IsNullOrWhiteSpace(Query))
            .BindOutput(this, no => HasNoResults = no, ImmediateScheduler.Instance, null, true,
                FullTextResults.Count == 0 && !IsSearching && !SearchFailed && !string.IsNullOrWhiteSpace(Query));

        IObservable<SearchHitItemViewModel?> hitChanges = fullTextCollectionChanges
            .Select(_ =>
            {
                SearchHitItemViewModel[] items = FullTextResults.ToArray();
                if (items.Length == 0)
                {
                    return Observable.Return<SearchHitItemViewModel?>(null);
                }

                IObservable<SearchHitItemViewModel?> itemChanges = items
                    .Select(ObserveHitExpansion)
                    .Merge();

                return itemChanges.StartWith((SearchHitItemViewModel?)null);
            })
            .Switch()
            .Publish()
            .RefCount();

        hitChanges
            .Select(_ => FullTextResults.Count > 0 && FullTextResults.All(hit => hit.IsExpanded))
            .BindOutput(this, all => AreAllHitsExpanded = all, ImmediateScheduler.Instance, null, true,
                FullTextResults.Count > 0 && FullTextResults.All(hit => hit.IsExpanded));

        hitChanges
            .Select(_ => FullTextResults.Count > 0 && FullTextResults.All(hit => hit.IsExpanded) ? "全部收起" : "全部展开")
            .BindOutput(this, text => ToggleAllHitsExpandedText = text, ImmediateScheduler.Instance, null, true,
                FullTextResults.Count > 0 && FullTextResults.All(hit => hit.IsExpanded) ? "全部收起" : "全部展开");

        Register(hitChanges
            .ObserveOn(ImmediateScheduler.Instance)
            .Subscribe(item =>
            {
                if (item is not null && !_suppressHitExpansionChanged)
                {
                    HitExpansionChanged?.Invoke(item);
                }
            }));
    }

    private IObservable<SearchHitItemViewModel?> ObserveHitExpansion(SearchHitItemViewModel hit)
    {
        IObservable<SearchHitItemViewModel?> changes = Observable
            .FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                h => hit.PropertyChanged += h,
                h => hit.PropertyChanged -= h)
            .Where(e => e.EventArgs.PropertyName == nameof(SearchHitItemViewModel.IsExpanded))
            .Select(_ => (SearchHitItemViewModel?)hit);

        if (hit.Snippets is not ExpandableSearchSnippets snippets)
        {
            return changes;
        }

        // Load on explicit expansion so the initial search stays a single page request.
        return changes.Publish(shared => Observable.Create<SearchHitItemViewModel?>(observer =>
            new CompositeDisposable(shared.Subscribe(observer),
                ReactiveUiFlow.SubscribeLatest(shared.Select(_ => Unit.Default), TimeSpan.Zero, _timingScheduler,
                    _uiScheduler,
                    token => hit.IsExpanded && !snippets.ContextLoaded
                        ? ExpandHitContextAsync(hit, snippets, token)
                        : Task.CompletedTask,
                    exception => _main.ReportError($"无法读取搜索上下文：{exception.Message}")))));
    }

    [ObservableProperty] public partial string Query { get; set; } = "";

    /// <summary>The Library shell whose item commands the result context menu reuses.</summary>
    [ExcludeFromDerivedGeneration]
    public LibraryShellViewModel Shell => _main.Shell;

    /// <summary>Drops hits whose items are no longer active (trashed, merged or purged).</summary>
    internal void RemoveHits(IReadOnlySet<string> itemIds)
    {
        if (itemIds.Count == 0)
        {
            return;
        }

        Shell.RemoveSearchSelection(itemIds);
        for (int index = FullTextResults.Count - 1; index >= 0; index--)
        {
            if (itemIds.Contains(FullTextResults[index].Item.ItemId))
            {
                FullTextResults.RemoveAt(index);
            }
        }
    }

    /// <summary>Re-checks hits touched by a committed change and drops the ones that left the active scope.</summary>
    internal async Task ReconcileHitsAsync(HostServices services, IReadOnlyCollection<ItemId> changedItemIds,
        CancellationToken cancellationToken)
    {
        HashSet<string> shown = FullTextResults.Select(hit => hit.Item.ItemId).ToHashSet(StringComparer.Ordinal);
        ItemId[] touched = changedItemIds.Where(id => shown.Contains(id.ToString())).Distinct().ToArray();
        if (touched.Length == 0)
        {
            return;
        }

        int libraryGeneration = _main.LibraryGeneration;
        Result<IReadOnlyList<LibraryItemRow>> active = await Task.Run(
            () => services.LibraryItems.GetRowsByIdsAsync(touched, cancellationToken), cancellationToken);
        if (active.IsFailure || !_main.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return;
        }

        HashSet<string> stillActive = active.Value.Select(row => row.ItemId.ToString())
            .ToHashSet(StringComparer.Ordinal);
        RemoveHits(touched.Select(id => id.ToString()).Where(id => !stillActive.Contains(id))
            .ToHashSet(StringComparer.Ordinal));
    }

    [ExcludeFromDerivedGeneration] public bool ShowItemTypeColumn => GetColumnVisibility("ItemType");
    [ExcludeFromDerivedGeneration] public bool ShowYearColumn => GetColumnVisibility("Year");
    [ExcludeFromDerivedGeneration] public bool ShowAuthorColumn => GetColumnVisibility("Author");
    [ExcludeFromDerivedGeneration] public bool ShowTitleColumn => GetColumnVisibility("Title");
    [ExcludeFromDerivedGeneration] public bool ShowSourceColumn => GetColumnVisibility("Source");
    [ExcludeFromDerivedGeneration] public bool ShowStatusColumn => GetColumnVisibility("Status");
    [ExcludeFromDerivedGeneration] public bool ShowPagesColumn => GetColumnVisibility("Pages");
    [ExcludeFromDerivedGeneration] public bool ShowFileColumn => GetColumnVisibility("File");

    public bool TryGetColumnWidth(string key, out double width)
    {
        return _main.DeviceSettingsOwner.PresentedUiPreferences.LibraryGridColumnWidths.TryGetValue(key, out width);
    }

    public bool TryGetColumnOrder(string key, out int order)
    {
        return _main.DeviceSettingsOwner.PresentedUiPreferences.LibraryGridColumnOrder.TryGetValue(key, out order);
    }

    public async Task CopyVersionedUriAsync(string? versionedUri)
    {
        if (string.IsNullOrWhiteSpace(versionedUri))
        {
            Output = "ERROR validation_failed: 缺少版本化证据 URI。";
            await _main.LogOperationAsync("copy_evidence_uri", Output);
            return;
        }

        try
        {
            await _main.Clipboard.SetTextAsync(versionedUri);
            VersionedUri = versionedUri;
            Output = "Copied Evidence URI";
        }
        catch (Exception ex)
        {
            Output = $"ERROR clipboard_unavailable: {ex.Message}";
        }

        await _main.LogOperationAsync("copy_evidence_uri", Output);
    }

    public async Task CopyVersionedUriForSearchUnitAsync(SearchMatchedUnitViewModel unit)
    {
        string uri = unit.VersionedUri;
        string text = $"{uri}\n\n> {unit.Text}";
        await CopyVersionedUriAsync(text);
    }

    public async Task CopyEvidenceMarkdownAsync(string? versionedUri)
    {
        if (string.IsNullOrWhiteSpace(versionedUri))
        {
            Output = "ERROR validation_failed: 缺少版本化证据 URI。";
            await _main.LogOperationAsync("copy_search_result_evidence_markdown", Output);
            return;
        }

        int libraryGeneration = _main.LibraryGeneration;
        Result<EvidencePageText> markdown = await ResolveEvidenceAsync(versionedUri, CancellationToken.None);
        if (libraryGeneration != _main.LibraryGeneration)
        {
            return;
        }

        if (markdown.IsFailure)
        {
            ReportFailure(markdown.ErrorCode, markdown.ErrorMessage);
            await _main.LogOperationAsync("copy_search_result_evidence_markdown", Output);
            return;
        }

        try
        {
            await _main.Clipboard.SetTextAsync(markdown.Value.Markdown);
            VersionedUri = versionedUri;
            Markdown = markdown.Value.Markdown;
            Output = "Copied Evidence Markdown";
            _main.Report("已复制证据 Markdown。");
        }
        catch (Exception ex)
        {
            Output = $"ERROR clipboard_unavailable: {ex.Message}";
        }

        await _main.LogOperationAsync("copy_search_result_evidence_markdown", Output);
    }

    public async Task CopyEvidenceMarkdownForSearchUnitAsync(SearchMatchedUnitViewModel unit)
    {
        await CopyEvidenceMarkdownAsync(unit.VersionedUri);
    }

    public string BuildVersionedUri(SearchMatchedUnitViewModel unit)
    {
        return unit.VersionedUri;
    }

    public void RaiseMarkdown()
    {
        Raise(nameof(Markdown));
    }

    public void RaiseOutput()
    {
        Raise(nameof(Output));
    }

    public void RaiseColumnVisibility()
    {
        Raise(nameof(ShowItemTypeColumn));
        Raise(nameof(ShowYearColumn));
        Raise(nameof(ShowAuthorColumn));
        Raise(nameof(ShowTitleColumn));
        Raise(nameof(ShowSourceColumn));
        Raise(nameof(ShowStatusColumn));
        Raise(nameof(ShowPagesColumn));
        Raise(nameof(ShowFileColumn));
    }

    private bool GetColumnVisibility(string key)
    {
        return !_main.DeviceSettingsOwner.PresentedUiPreferences.LibraryGridVisibleColumns.TryGetValue(key,
            out bool visible) || visible;
    }

    private async Task<ILibrarySearchUseCases> SearchUseCasesAsync()
    {
        return _searchUseCases ?? (await _main.UseCasesAsync()).Search;
    }

    private async Task<Result<EvidencePageText>> ResolveEvidenceAsync(string? versionedUri,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(versionedUri))
        {
            return Result<EvidencePageText>.Failure(AppErrorCodes.ValidationFailed, "缺少版本化证据 URI。");
        }

        PatchouliNavigationParseResult parsed = PatchouliUriNavigationParser.ParseInput(versionedUri);
        if (!parsed.IsSuccess || parsed.Target is not { Kind: PatchouliNavigationKind.TextPage } target)
        {
            return Result<EvidencePageText>.Failure(AppErrorCodes.ValidationFailed, "无法解析版本化证据 URI。");
        }

        ILibrarySearchUseCases searchUseCases = await SearchUseCasesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        LibraryEvidenceRequest request = new(
            Patchouli.Core.Ids.DocumentInstanceId.Parse(target.ResourceId),
            (target.PageIndex ?? 0) + 1,
            target.RevisionId,
            target.BoxId);
        Result<EvidencePageText> result = await searchUseCases.ResolveEvidenceAsync(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private void ReportFailure(string? code, string? message)
    {
        Output = code == SessionErrorCodes.CapabilityUnavailable
            ? $"ERROR {code}: 当前资料库会话不支持此操作。"
            : $"ERROR {code}: {message}";
        _main.ReportError(Output);
    }

    private Task ExecuteSearchCommandAsync()
    {
        if (!_searchRequests.IsDisposed)
        {
            _searchRequests.OnNext(Unit.Default);
        }

        return Task.CompletedTask;
    }

    private async Task ExecuteSearchAsync(CancellationToken cancellationToken)
    {
        using IActivityScope activity =
            _main.ActivityTracker.BeginScope("搜索", HostActivityKind.UiCommand, "查询与投影结果");
        int searchId = Interlocked.Increment(ref _activeSearchId);
        int libraryGeneration = _main.LibraryGeneration;
        LibraryFullTextSearchRequest request = new(Query.Trim(), ItemFilters: _main.SearchFilters.BuildFilters());
        IsSearching = true;
        SearchFailed = false;
        try
        {
            await SearchFullTextAsync(libraryGeneration, request, cancellationToken);
        }
        finally
        {
            if (Volatile.Read(ref _activeSearchId) == searchId &&
                libraryGeneration == _main.LibraryGeneration)
            {
                IsSearching = false;
            }
        }
    }

    private async Task RunOnUiThreadAsync(Action action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<Unit> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable scheduled = _uiScheduler.Schedule(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                else
                {
                    action();
                    tcs.TrySetResult(Unit.Default);
                }
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!cancellationToken.CanBeCanceled)
        {
            await tcs.Task.ConfigureAwait(false);
            return;
        }

        CancellationTokenRegistration registration = cancellationToken.Register(() =>
        {
            scheduled.Dispose();
            tcs.TrySetCanceled(cancellationToken);
        });

        try
        {
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            registration.Dispose();
        }
    }

    private async Task SearchFullTextAsync(
        int libraryGeneration,
        LibraryFullTextSearchRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string query = request.Query;
        if (query.Length == 0)
        {
            await RunOnUiThreadAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (libraryGeneration != _main.LibraryGeneration)
                {
                    return;
                }

                ClearResults();
                Output = "";
                RaiseResultProperties();
                _main.Report("请输入搜索词。");
            }, cancellationToken);
            return;
        }

        ILibrarySearchUseCases searchUseCases = await SearchUseCasesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (libraryGeneration != _main.LibraryGeneration)
        {
            return;
        }

        Result<LibrarySearchPage> r = await searchUseCases.SearchAsync(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (r.IsFailure)
        {
            await RunOnUiThreadAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (libraryGeneration != _main.LibraryGeneration)
                {
                    return;
                }

                SearchFailed = true;
                ClearResults();
                if (r.ErrorCode == LibrarySearchErrorCodes.IndexUnavailable)
                {
                    IndexStatus = SearchIndexStatusValue.Unavailable;
                }

                ReportFailure(r.ErrorCode, r.ErrorMessage);
                RaiseResultProperties();
            }, cancellationToken);
            return;
        }

        Dictionary<ItemId, IReadOnlyList<SearchPageResult>> pagesByItem = r.Value.Results
            .GroupBy(page => page.ItemId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<SearchPageResult>)group.ToArray());
        Dictionary<ItemId, LibraryItemRow> rowsByItem =
            await GetLocalItemRowsAsync(pagesByItem.Keys, libraryGeneration, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        bool expandHits = _main.DeviceSettingsOwner.PresentedUiPreferences.ExpandFullTextSearchResults;
        List<SearchHitItemViewModel> hits = new();
        List<string> units = new();
        string? firstMatchedUnit = default;
        foreach ((ItemId itemId, IReadOnlyList<SearchPageResult> itemPages) in pagesByItem)
        {
            ExpandableSearchSnippets snippets = new(query);
            foreach (SearchPageResult page in itemPages.OrderBy(page => page.PageIndex))
            {
                foreach (SearchMatchedUnit unit in page.MatchedUnits)
                {
                    units.Add($"{unit.UnitId} | {unit.Text}");
                    snippets.Add(CreateSnippet(unit, page.DocumentInstanceId, page.PageIndex, query));
                    firstMatchedUnit ??= unit.UnitId.ToString();
                }
            }

            hits.Add(rowsByItem.TryGetValue(itemId, out LibraryItemRow? row)
                ? SearchHitItemViewModel.HitItem(CreateItemViewModel(row), snippets, expandHits)
                : SearchHitItemViewModel.FallbackItem(itemPages[0].ItemTitle, snippets, expandHits));
        }

        await RunOnUiThreadAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (libraryGeneration != _main.LibraryGeneration)
            {
                return;
            }

            SearchUnits.Clear();
            foreach (string unit in units)
            {
                SearchUnits.Add(unit);
            }

            // Replacing the results invalidates any borrowed selection of the previous hits.
            Shell.EndSearchSelection();
            FullTextResults.Clear();
            foreach (SearchHitItemViewModel hit in hits)
            {
                FullTextResults.Add(hit);
            }

            UnitId = firstMatchedUnit ?? "";
            VersionedUri = "";
            IndexStatus = r.Value.IndexStatus;
            // The use-case page exposes the index status without storage diagnostics.
            AffectedScopesSummary = "";
            EstimatedTotalText = r.Value.EstimatedTotal?.ToString() ?? $"{r.Value.Results.Count} 页";
            Output = JsonSerializer.Serialize(r.Value, new JsonSerializerOptions { WriteIndented = true });
            RaiseColumnVisibility();
            RaiseResultProperties();
            _main.Report(hits.Count > 0
                ? $"搜索完成：{hits.Count} 条题录命中，索引状态={IndexStatus}。"
                : $"搜索完成：没有命中结果，索引状态={IndexStatus}。");
        }, cancellationToken);
    }

    private async Task<Dictionary<ItemId, LibraryItemRow>> GetLocalItemRowsAsync(
        IReadOnlyCollection<ItemId> itemIds, int libraryGeneration, CancellationToken cancellationToken)
    {
        if (itemIds.Count == 0 || libraryGeneration != _main.LibraryGeneration ||
            _main.IsRemoteSession || !_main.HasOpenRuntimeDatabase)
        {
            return new Dictionary<ItemId, LibraryItemRow>();
        }

        HostServices services = await _main.ServicesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (!_main.IsCurrentLibraryContext(services, libraryGeneration))
        {
            return new Dictionary<ItemId, LibraryItemRow>();
        }

        Result<IReadOnlyList<LibraryItemRow>> items = await Task.Run(() =>
            services.LibraryItems.GetRowsByIdsAsync(itemIds, cancellationToken), cancellationToken);
        return items.IsSuccess
            ? items.Value.ToDictionary(row => row.ItemId)
            : new Dictionary<ItemId, LibraryItemRow>();
    }

    private async Task ExpandHitContextAsync(SearchHitItemViewModel hit, ExpandableSearchSnippets snippets,
        CancellationToken cancellationToken)
    {
        int libraryGeneration = _main.LibraryGeneration;
        SearchHitSnippetViewModel[] matches = snippets.ToArray();
        if (matches.Length == 0)
        {
            return;
        }

        ILibrarySearchUseCases searchUseCases = await SearchUseCasesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<string, SearchHitSnippetViewModel> combined =
            matches.ToDictionary(snippet => snippet.Unit.UnitId, StringComparer.Ordinal);
        foreach (SearchHitSnippetViewModel snippet in matches)
        {
            SearchMatchedUnitViewModel match = snippet.Unit;
            SearchUnitId unitId = SearchUnitId.Parse(match.UnitId);
            Result<IReadOnlyList<SearchMatchedUnit>> context =
                await searchUseCases.GetContextAsync(new LibrarySearchContextRequest(unitId), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (context.IsFailure)
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (libraryGeneration == _main.LibraryGeneration)
                    {
                        ReportFailure(context.ErrorCode, context.ErrorMessage);
                    }
                }, cancellationToken);
                return;
            }

            SearchMatchedUnit? anchor = context.Value.FirstOrDefault(unit => unit.UnitId == unitId);
            if (anchor is null || anchor.TreeRevisionId != match.TreeRevisionId)
            {
                continue;
            }

            foreach (SearchMatchedUnit unit in context.Value)
            {
                if (unit.PageId == anchor.PageId && unit.TreeRevisionId == anchor.TreeRevisionId &&
                    !combined.ContainsKey(unit.UnitId.ToString()))
                {
                    combined.Add(unit.UnitId.ToString(),
                        CreateSnippet(unit with { IsMatch = false }, match.DocumentInstanceId, match.PageIndex,
                            snippets.Query));
                }
            }
        }

        await RunOnUiThreadAsync(() =>
        {
            if (libraryGeneration != _main.LibraryGeneration || !hit.IsExpanded)
            {
                return;
            }

            snippets.ContextLoaded = true;
            if (combined.Count == snippets.Count)
            {
                return;
            }

            SearchHitSnippetViewModel[] ordered = combined.Values.OrderBy(snippet => snippet.Unit.PageIndex)
                .ThenBy(snippet => snippet.Unit.DocumentInstanceId.Value)
                .ThenBy(snippet => snippet.Unit.ReadingOrder).ToArray();
            snippets.Clear();
            foreach (SearchHitSnippetViewModel snippet in ordered)
            {
                snippets.Add(snippet);
            }

            hit.NotifySnippetLayoutChanged();
        }, cancellationToken);
    }

    internal void DetachLibraryContext()
    {
        Interlocked.Increment(ref _activeSearchId);
        IsSearching = false;
        Query = "";
        SearchFailed = false;
        ClearResults();
        Output = "";
        IndexStatus = "";
        AffectedScopesSummary = "";
        EstimatedTotalText = "";
        RaiseResultProperties();
    }

    private SearchHitSnippetViewModel CreateSnippet(SearchMatchedUnit unit,
        DocumentInstanceId documentId, int pageIndex, string query)
    {
        SearchMatchedUnitViewModel viewModel = new(unit.UnitId.ToString(), unit.Text, unit.BoxType, unit.Ordinal,
            unit.IsMatch, documentId, pageIndex, unit.BoxId, unit.TreeRevisionId);
        return new SearchHitSnippetViewModel(viewModel, query, JumpToHitAsync);
    }

    private async Task JumpToHitAsync(SearchMatchedUnitViewModel unit)
    {
        int libraryGeneration = _main.LibraryGeneration;
        Result<EvidencePageText> result = await ResolveEvidenceAsync(unit.VersionedUri, CancellationToken.None);
        if (libraryGeneration != _main.LibraryGeneration)
        {
            return;
        }

        if (result.IsFailure)
        {
            ReportFailure(result.ErrorCode, result.ErrorMessage);
            return;
        }

        // The page URI lets the shell open the PDF without resolving the evidence a second time.
        await _main.NavigateToSearchHitAsync(
            PatchouliUriNavigationParser.BuildTextPageUri(unit.DocumentInstanceId, unit.PageIndex));
        if (libraryGeneration == _main.LibraryGeneration && _main.ActiveTab?.Content is PdfWorkspaceViewModel pdf &&
            pdf.PageIndex == unit.PageIndex &&
            string.Equals(pdf.Item.DocumentInstanceId, unit.DocumentInstanceId.ToString(),
                StringComparison.OrdinalIgnoreCase))
        {
            _main.Report(pdf.TryHighlightBox(unit.BoxId)
                ? $"已打开并高亮证据（版本 {result.Value.TreeRevisionId}）。"
                : $"已打开证据页面；当前布局中没有可高亮的原 Box（{result.Value.TreeRevisionId}）。");
        }
    }

    private LibraryItemViewModel CreateItemViewModel(LibraryItemRow row)
    {
        return new LibraryItemViewModel(
            row.ItemId.ToString(),
            row.Title,
            row.ItemType,
            row.Authors,
            row.Year ?? "",
            row.PublicationTitle ?? "",
            row.Publisher,
            row.DocumentInstanceId?.ToString(),
            row.FileAssetId,
            row.LinkedFileName ?? "",
            row.SourcePath,
            row.PageCount,
            row.SearchUnitCount,
            row.IndexStatus,
            RunOcrForItemAsync,
            item => _main.EditItemByIdAsync(item.ItemId),
            item => _main.ShowReadingAsync(item),
            createdAt: row.CreatedAt,
            primaryDocumentOcrIndexState: row.PrimaryDocumentOcrIndexState,
            hasOcrText: row.HasOcrText);
    }

    private Task RunOcrForItemAsync(LibraryItemViewModel item)
    {
        return _main.Shell.RunOcrForItemAsync(item);
    }

    private void SetAllHitsExpanded(bool expanded)
    {
        _suppressHitExpansionChanged = true;
        try
        {
            foreach (SearchHitItemViewModel hit in FullTextResults)
            {
                hit.IsExpanded = expanded;
            }
        }
        finally
        {
            _suppressHitExpansionChanged = false;
        }

        AllHitsExpansionChanged?.Invoke(expanded);
    }

    private void ClearResults()
    {
        Shell.EndSearchSelection();
        SearchUnits.Clear();
        FullTextResults.Clear();
        UnitId = "";
        VersionedUri = "";
        IndexStatus = "";
        AffectedScopesSummary = "";
        EstimatedTotalText = "";
    }

    private void RaiseResultProperties()
    {
        Raise(nameof(FullTextResults));
    }

    private sealed class ExpandableSearchSnippets(string query) : ObservableCollection<SearchHitSnippetViewModel>
    {
        public string Query { get; } = query;
        public bool ContextLoaded { get; set; }
    }
}

public sealed partial class SearchHitItemViewModel
{
    // Search context can change the height while the grid is displaying this row.
    internal void NotifySnippetLayoutChanged()
    {
        Raise(nameof(DetailsHeight));
        Raise(nameof(DetailsContainerHeight));
    }
}
