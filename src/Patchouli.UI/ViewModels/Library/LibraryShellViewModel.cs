using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Credentials;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Core.Settings;
using Patchouli.Ocr;
using Avalonia.Threading;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Library;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.Host;
using Patchouli.Host.Composition;
using Patchouli.Host.Import;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;
using Patchouli.UseCases.Resources;

namespace Patchouli.UI.ViewModels;

public sealed partial class LibraryShellViewModel : ViewModelBase, IAsyncDisposable
{
    internal const int LibraryPageSize = 100;
    private const string LocalLibraryOnlyMessage = "此操作仅在本机书库中可用。";
    private static readonly TimeSpan FilterSelectionThrottle = TimeSpan.FromMilliseconds(30);

    private static readonly TimeSpan SidebarEventThrottle = TimeSpan.Zero;
    private static readonly TimeSpan CollectionMembershipThrottle = TimeSpan.FromMilliseconds(50);
    private readonly MainWindowViewModel _main;
    private readonly AsyncOperationLifetime _operationLifetime = new();
    private int _pagingDisposed;
    private readonly IScheduler _timingScheduler = TaskPoolScheduler.Default;
    private readonly IScheduler _uiScheduler;
    private readonly Subject<Unit> _selectionChangedRequests = new();
    private readonly Subject<Unit> _tagReconcileRequests = new();
    private readonly Subject<Unit> _collectionReconcileRequests = new();
    private readonly Subject<Unit> _collectionMembershipRefreshRequests = new();
    private readonly List<AsyncCommand> _localCommands = [];
    private readonly AsyncCommand _unavailableLocalCommand;

    private CancellationTokenSource _pagingSession = new();
    private TaskCompletionSource _refreshCompletion = NewRefreshCompletion(true);
    private LibraryPageQuery? _pageQuery;
    private BibliographicItemSearch? _metadataSearch;
    private LibraryItemCursor? _nextPageCursor;
    private int _pageLoadInFlight;
    private int _pagingGeneration;
    private int _cursorVersion;
    private int _filterSelectionGeneration;
    private bool _sidebarCatalogLoaded;
    private bool _resettingSidebarSession;
    private ItemId? _pendingInspectorItemId;
    private bool _sessionChangesEnabled;
    private CancellationTokenSource? _purgeCancellation;
    private AsyncOperationLifetime? _purgeWorkLifetime;
    internal Func<IItemPurgeService, IItemPurgeService>? ItemPurgeDecorator { get; set; }

    public LibraryShellViewModel(MainWindowViewModel main)
    {
        _main = main;
        _unavailableLocalCommand = new AsyncCommand(() =>
        {
            _main.Report(LocalLibraryOnlyMessage);
            return Task.CompletedTask;
        }, () => false);
        _uiScheduler = SynchronizationContext.Current is { } synchronizationContext
            ? new SynchronizationContextScheduler(synchronizationContext)
            : CurrentThreadScheduler.Instance;
        Sidebar = new LibrarySidebarViewModel();
        Inspector = new ItemInspectorViewModel(
            async () => (await _main.ServicesAsync()).Items,
            async () => (await _main.ServicesAsync()).Tags,
            async () => (await _main.ServicesAsync()).ItemTypeProfiles,
            async () => (await _main.ServicesAsync()).Collections);
        Register(Sidebar);
        Register(Inspector);


        // The sidebar replaces its collection catalog on every reload, so the shell must re-raise
        // the computed context-menu source and visibility flags or the item context menu keeps a
        // stale ItemsSource reference.
        Register(Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                handler => Sidebar.PropertyChanged += handler,
                handler => Sidebar.PropertyChanged -= handler)
            .Subscribe(
                pattern =>
                {
                    if (string.IsNullOrEmpty(pattern.EventArgs.PropertyName) ||
                        pattern.EventArgs.PropertyName == nameof(LibrarySidebarViewModel.Collections))
                    {
                        Raise(nameof(CollectionContextItems));
                        Raise(nameof(HasCollections));
                        // LoadCollections replaces the collection item instances, so the context-menu
                        // membership checkmarks must be recomputed for the new view models.
                        _collectionMembershipRefreshRequests.OnNext(Unit.Default);
                    }
                },
                exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-sidebar-watch")));

        Register(ReactiveUiFlow.SubscribeLatest(
            Observable.FromEventPattern(handler => Sidebar.ScopeChanged += handler,
                    handler => Sidebar.ScopeChanged -= handler)
                .Where(_ => !_resettingSidebarSession)
                .Select(_ => Unit.Default),
            SidebarEventThrottle,
            _timingScheduler,
            _uiScheduler,
            RefreshScopeChangedAsync,
            exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-scope-refresh"),
            _operationLifetime));

        IObservable<Unit> tagSelectionChanges = Observable.FromEventPattern(
                handler => Sidebar.TagSelectionChanged += handler,
                handler => Sidebar.TagSelectionChanged -= handler)
            .Select(_ => Unit.Default);
        IObservable<Unit> collectionSelectionChanges = Observable.FromEventPattern(
                handler => Sidebar.CollectionSelectionChanged += handler,
                handler => Sidebar.CollectionSelectionChanged -= handler)
            .Select(_ => Unit.Default);
        Register(ReactiveUiFlow.SubscribeLatest(
            tagSelectionChanges.Merge(collectionSelectionChanges).Where(_ => !_resettingSidebarSession).Do(_ =>
            {
                Interlocked.Increment(ref _filterSelectionGeneration);
                Interlocked.Increment(ref _pagingGeneration);
                // A generation bump supersedes any in-flight refresh: release waiters on the
                // previous completion signal even if that refresh is stuck in a wait that does
                // not observe the paging-session token.
                Interlocked.Exchange(ref _refreshCompletion, NewRefreshCompletion(false))
                    .TrySetResult();
                _pagingSession.Cancel();
                IsRefreshingItems = true;
            }),
            FilterSelectionThrottle,
            _timingScheduler,
            _uiScheduler,
            RefreshItemsFromFilterSelectionAsync,
            exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-filter-refresh"),
            _operationLifetime));

        // Rapid selection changes must not stack inspector loads: only the latest selection
        // resolves, and the inspector pipeline cancels the superseded fetch. The selected row's
        // device-local file location resolves in the same latest-wins pipeline: the catalog page
        // is path-free, so the inspector asks the Host-owned lookup for exactly the selected id.
        Register(ReactiveUiFlow.SubscribeLatest(
            _selectionChangedRequests,
            SidebarEventThrottle,
            _timingScheduler,
            _uiScheduler,
            token => LoadInspectorWithLocationAsync(_pendingInspectorItemId, token),
            exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-inspector-load"),
            _operationLifetime));

        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<TagListItemViewModel>(handler => Sidebar.PinToggled += handler,
                handler => Sidebar.PinToggled -= handler),
            (tag, _) => ToggleTagPinAsync(tag));
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<TagListItemViewModel>(handler => Sidebar.RemoveRequested += handler,
                handler => Sidebar.RemoveRequested -= handler),
            (tag, _) => RemoveTagAsync(tag));
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<TagListItemViewModel>(handler => Sidebar.RenameRequested += handler,
                handler => Sidebar.RenameRequested -= handler),
            (tag, _) => RenameTagAsync(tag));
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<TagListItemViewModel>(handler => Sidebar.MergeIntoRequested += handler,
                handler => Sidebar.MergeIntoRequested -= handler),
            (tag, _) => MergeTagAsync(tag));
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern(handler => Sidebar.CreateCollectionRequested += handler,
                handler => Sidebar.CreateCollectionRequested -= handler),
            (_, _) => CreateCollectionAsync());
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<CollectionListItemViewModel>(
                handler => Sidebar.RenameCollectionRequested += handler,
                handler => Sidebar.RenameCollectionRequested -= handler),
            (collection, _) => RenameCollectionAsync(collection));
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<CollectionListItemViewModel>(
                handler => Sidebar.DissolveCollectionRequested += handler,
                handler => Sidebar.DissolveCollectionRequested -= handler),
            (collection, _) => DissolveCollectionAsync(collection));
        RegisterSequentialSidebarEvent(
            Observable.FromEventPattern<CollectionListItemViewModel>(
                handler => Sidebar.AddToSelectionRequested += handler,
                handler => Sidebar.AddToSelectionRequested -= handler),
            (collection, _) => AddSelectedItemsToCollectionAsync(collection.CollectionId));

        // The batch-selection derived state is collection-driven: project it from
        // CollectionChanged instead of raising it by hand at every mutation site.
        IObservable<Unit> selectedItemsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                handler => SelectedItems.CollectionChanged += handler,
                handler => SelectedItems.CollectionChanged -= handler)
            .Select(_ => Unit.Default);
        selectedItemsChanged
            .Select(_ => SelectedItems.Count)
            .BindOutput(this, count => SelectedItemCount = count, ImmediateScheduler.Instance, null, true,
                SelectedItems.Count);
        selectedItemsChanged
            .Select(_ => SelectedItems.Count > 0)
            .BindOutput(this, hasItems => HasBatchSelection = hasItems, ImmediateScheduler.Instance, null, true,
                SelectedItems.Count > 0);
        selectedItemsChanged
            .Select(_ => SelectedItems.Count <= 1)
            .BindOutput(this, single => IsSingleSelectionOrNone = single, ImmediateScheduler.Instance, null, true,
                true);
        selectedItemsChanged
            .Select(_ => SelectedItems.Count == 2)
            .BindOutput(this, canMerge => CanMergeSelectedItems = canMerge, ImmediateScheduler.Instance, null, true,
                false);
        // The "add to collection" submenu checkmarks follow the batch selection; pushing the
        // change into a latest-wins pipeline keeps rapid selection shifts from stacking queries.
        Register(selectedItemsChanged
            .Subscribe(
                _ => _collectionMembershipRefreshRequests.OnNext(Unit.Default),
                exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-membership-trigger")));

        // Committed-change reconciles reload sidebar state from a fresh snapshot; a latest-wins
        // pipeline discards stale runs when commits arrive faster than the reload completes.
        Register(ReactiveUiFlow.SubscribeLatest(
            _tagReconcileRequests,
            SidebarEventThrottle,
            _timingScheduler,
            _uiScheduler,
            ReconcileTagsAfterCommittedChangeAsync,
            exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-tag-reconcile"),
            _operationLifetime));
        Register(ReactiveUiFlow.SubscribeLatest(
            _collectionReconcileRequests,
            SidebarEventThrottle,
            _timingScheduler,
            _uiScheduler,
            ReconcileCollectionsAfterCommittedChangeAsync,
            exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-collection-reconcile"),
            _operationLifetime));
        // Membership checkmarks in the item context menu are latest-wins: a superseded run is
        // cancelled instead of racing the newer selection against N member-list queries.
        Register(ReactiveUiFlow.SubscribeLatest(
            _collectionMembershipRefreshRequests,
            CollectionMembershipThrottle,
            _timingScheduler,
            _uiScheduler,
            RefreshCollectionMembershipAsync,
            exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-collection-membership"),
            _operationLifetime));

        RemoveSelectedItemsFromCurrentCollectionCommand =
            new AsyncCommand(RemoveSelectedItemsFromCurrentCollectionAsync);
        CreateCollectionCommand = new AsyncCommand(CreateCollectionAsync);
        RefreshCommand = new AsyncCommand(async () =>
        {
            await _main.RestartSessionChangesAsync();
            await RefreshItemsAsync();
        });
        ShowRecentItemsCommand = new AsyncCommand(ShowRecentItemsAsync);
        SwitchToReadingModeCommand = CreateLocalCommand(SwitchToReadingModeAsync);
        LookupMetadataBatchCommand = new AsyncCommand(LookupMetadataBatchAsync);
        CancelMetadataBatchCommand = new AsyncCommand(CancelMetadataBatchAsync);
        DetectDuplicatesCommand = new AsyncCommand(DetectDuplicatesAsync);
        MergeSelectedItemsCommand = new AsyncCommand(MergeSelectedItemsAsync);
        DeleteSelectedItemsCommand = new AsyncCommand(DeleteSelectedItemsAsync);
        RestoreSelectedItemsCommand = new AsyncCommand(RestoreSelectedItemsAsync);
        PurgeSelectedItemsCommand = new AsyncCommand(PurgeSelectedItemsAsync);
        PurgeSelectedItemsWithLocalFilesCommand = CreateLocalCommand(PurgeSelectedItemsWithLocalFilesAsync);
        QuickFillOcrCommand = CreateLocalCommand(RunQuickFillOcrAsync);

        // Sorting is a UI-layer concern: the persisted key selects one of the grid columns (empty
        // means "database order", i.e. created_at descending), and unknown/stale keys are dropped.
        UiPreferences ui = _main.DeviceSettingsOwner.PresentedUiPreferences;
        SortColumnKey = IsSortableColumnKey(ui.LibraryGridSortColumn)
            ? ui.LibraryGridSortColumn
            : "";
        SortDescending = SortColumnKey.Length > 0 && ui.LibraryGridSortDescending;
    }

    private AsyncCommand CreateLocalCommand(Func<Task> operation)
    {
        AsyncCommand command = new(() => RunLocalActionAsync(operation), () => CanUseLocalLibrary);
        _localCommands.Add(command);
        return command;
    }

    private Task RunLocalActionAsync(Func<Task> operation)
    {
        return RequireLocalLibrary() ? operation() : Task.CompletedTask;
    }

    private bool RequireLocalLibrary()
    {
        if (CanUseLocalLibrary)
        {
            return true;
        }

        _main.Report(LocalLibraryOnlyMessage);
        return false;
    }

    private void RegisterSequentialSidebarEvent<TEventArgs>(
        IObservable<EventPattern<TEventArgs>> source,
        Func<TEventArgs, CancellationToken, Task> operation)
    {
        // Command-style sidebar requests must all be handled in order (no latest-wins dropping),
        // so they concatenate instead of switching.
        Register(source
            .Select(pattern =>
            {
                int generation = _main.LibraryGeneration;
                return Observable.FromAsync(cancellationToken =>
                    RunSidebarEventSafelyAsync(pattern.EventArgs, operation, generation, cancellationToken));
            })
            .Concat()
            .Subscribe());
    }

    private async Task RunSidebarEventSafelyAsync<TEventArgs>(
        TEventArgs eventArgs,
        Func<TEventArgs, CancellationToken, Task> operation,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await DispatcherTasks.RunAsync(
                () => generation == _main.LibraryGeneration
                    ? operation(eventArgs, cancellationToken)
                    : Task.CompletedTask, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // The reporter is an error-boundary callback and must never escape into Rx OnError.
            try
            {
                UnexpectedExceptions.Sink.Report(exception, "library-shell-sidebar-event");
            }
            catch (Exception reportException)
            {
                Debug.WriteLine(
                    $"Sidebar event reportError callback failed: {reportException}");
            }
        }
    }

    private async Task RefreshScopeChangedAsync(CancellationToken cancellationToken)
    {
        Raise(nameof(CanModifyLibraryItems));
        await RefreshItemsCoreAsync(cancellationToken);
    }

    /// <summary>
    /// Binds this shell to the revision stream for the currently open Library. The main window
    /// owns Library lifetime and calls this again with <see langword="null"/> before switching
    /// databases, so a notification from a previous Library cannot update the new shell.
    /// </summary>
    internal void ObserveLibraryRevisions(ILibraryRevisionService? revisions)
    {
        ObserveSessionChanges(revisions is not null);
    }

    internal void ObserveSessionChanges(bool enabled)
    {
        if (_sessionChangesEnabled == enabled)
        {
            return;
        }

        _sessionChangesEnabled = enabled;
        if (!enabled)
        {
            // The main window detaches before switching databases: cancel any metadata batch in
            // flight so its completion cannot refresh the grid or editors against the next Library.
            CancelMetadataBatchForLibrarySwitch();
            Interlocked.Increment(ref _pagingGeneration);
            Interlocked.Increment(ref _filterSelectionGeneration);
            IsRefreshingItems = false;
            Interlocked.Exchange(ref _refreshCompletion, NewRefreshCompletion(false))
                .TrySetResult();
            _pagingSession.Cancel();
            _pageQuery = null;
            _metadataSearch = null;
            _nextPageCursor = null;
            _sidebarCatalogLoaded = false;
            Interlocked.Increment(ref _cursorVersion);
            HasMoreItems = false;
        }
    }

    internal async Task WaitForVisibleRefreshAsync(CancellationToken cancellationToken)
    {
        while (_sessionChangesEnabled && IsRefreshingItems)
        {
            await CurrentRefreshCompletion.WaitAsync(cancellationToken);
        }
    }

    internal async Task ApplySessionChangeAsync(LibraryChangeSet change, CancellationToken cancellationToken)
    {
        await WaitForVisibleRefreshAsync(cancellationToken);
        if (_sessionChangesEnabled)
        {
            await ApplyChangeSetAsync(change, cancellationToken);
        }
    }

    internal async Task RefreshForSessionChangeAsync(CancellationToken cancellationToken)
    {
        await WaitForVisibleRefreshAsync(cancellationToken);
        if (!_sessionChangesEnabled)
        {
            return;
        }

        _sidebarCatalogLoaded = false;
        await RefreshItemsCoreAsync(cancellationToken);
        if (CanUseLocalLibrary)
        {
            await ReconcileTagsAfterCommittedChangeAsync(cancellationToken);
            await ReconcileCollectionsAfterCommittedChangeAsync(cancellationToken);
        }
    }

    internal static LibraryChangeSet MergeChangeSets(IReadOnlyList<LibraryChangeSet> changeSets)
    {
        if (changeSets.Count == 0)
        {
            return LibraryChangeSet.Empty;
        }

        return new LibraryChangeSet(
                changeSets.Max(changeSet => changeSet.NewRevision),
                changeSets.SelectMany(changeSet => changeSet.ItemIds).Distinct().ToArray(),
                changeSets.SelectMany(changeSet => changeSet.DocumentInstanceIds).Distinct().ToArray(),
                changeSets.SelectMany(changeSet => changeSet.StyleIds).Distinct(StringComparer.Ordinal).ToArray(),
                changeSets.SelectMany(changeSet => changeSet.PageIds).Distinct().ToArray(),
                changeSets.SelectMany(changeSet => changeSet.OcrRunIds).Distinct().ToArray(),
                changeSets.SelectMany(changeSet => changeSet.CollectionIds).Distinct().ToArray())
            { TagCatalogChanged = changeSets.Any(changeSet => changeSet.TagCatalogChanged) };
    }

    [ObservableProperty] public partial string LibraryName { get; set; } = "我的书库";

    [ExcludeFromDerivedGeneration] public bool CanUseLocalLibrary => !_main.IsRemoteSession;

    internal void NotifyRemoteContextChanged()
    {
        Raise(nameof(CanUseLocalLibrary));
        Raise(nameof(CanModifyLibraryItems));
        Raise(nameof(RescanFileSearchRootsCommand));
        Raise(nameof(CreateItemMenuCommand));
        Raise(nameof(OpenCslStyleManagerCommand));
        Raise(nameof(RunSelectedItemOcrCommand));
        Raise(nameof(StartFullTranslationCommand));
        foreach (AsyncCommand command in _localCommands)
        {
            command.NotifyCanExecuteChanged();
        }
    }

    internal void ClearForRemoteSession()
    {
        Interlocked.Increment(ref _pagingGeneration);
        _pagingSession.Cancel();
        _pageQuery = null;
        _nextPageCursor = null;
        _metadataSearch = null;
        _sidebarCatalogLoaded = false;
        IsRefreshingItems = false;
        Interlocked.Exchange(ref _refreshCompletion, NewRefreshCompletion(true)).TrySetResult();
        Interlocked.Increment(ref _cursorVersion);
        HasMoreItems = false;
        _resettingSidebarSession = true;
        try
        {
            Sidebar.SelectedSection = Sidebar.Sections[0];
            Sidebar.ClearTagSelection();
            Sidebar.LoadTags([], 0, []);
            Sidebar.LoadCollections([]);
        }
        finally
        {
            _resettingSidebarSession = false;
        }

        _librarySelectionPrimaryId = null;
        _librarySelectionIds = null;
        IsSearchSelectionActive = false;
        Items.Clear();
        SelectedItems.Clear();
        SelectedItem = null;
        Inspector.Clear();
        RecentItems.Clear();
        RecentDocuments.Clear();
        Raise(nameof(LoadedItemCount));
        Raise(nameof(HasSelectedCollectionFilter));
        Raise(nameof(SelectedCollectionFilterName));
        LibraryName = "远程书库";
    }

    public LibrarySidebarViewModel Sidebar { get; }
    public ItemInspectorViewModel Inspector { get; }
    public ObservableCollection<string> RecentItems { get; private set; } = new();
    public ObservableCollection<string> RecentDocuments { get; private set; } = new();
    public ObservableCollection<LibraryItemViewModel> Items { get; private set; } = new();
    public ObservableCollection<LibraryItemViewModel> SelectedItems { get; } = new();

    [ExcludeFromDerivedGeneration] public string StatusText => _main.Status;

    [ObservableProperty] public partial string MinerUToken { get; set; } = "";

    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial bool HasMoreItems { get; private set; }

    [ObservableProperty] public partial bool IsLoadingMoreItems { get; private set; }
    [ObservableProperty] public partial bool IsRefreshingItems { get; private set; }

    [ExcludeFromDerivedGeneration] public int LoadedItemCount => Items.Count;

    /// <summary>
    /// Replaces the current selection with the loaded items matching
    /// <paramref name="itemIds"/> (CAYW <c>select</c> flag, issue #14). Must be
    /// called on the UI thread. Returns how many items were selected; items
    /// that are not part of the currently loaded list are skipped.
    /// </summary>
    public int SelectItemsByIds(IReadOnlyList<ItemId> itemIds)
    {
        HashSet<string> wanted = itemIds.Select(static id => id.ToString()).ToHashSet(StringComparer.Ordinal);
        List<LibraryItemViewModel> matches = Items
            .Where(item => wanted.Contains(item.ItemId))
            .ToList();
        SelectedItems.Clear();
        foreach (LibraryItemViewModel match in matches)
        {
            SelectedItems.Add(match);
        }

        return matches.Count;
    }

    private static ItemId? ParseItemIdOrNull(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        try
        {
            return ItemId.Parse(itemId);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    [ObservableProperty] public partial LibraryItemViewModel? SelectedItem { get; set; }

    partial void OnSelectedItemChanged(LibraryItemViewModel? value)
    {
        // The derived Inspector*/HasSelectedItem/NoSelectedItem notifications come from the
        // derived-property generator; the inspector load goes through the latest-wins pipeline
        // registered in the constructor so rapid selection changes cancel the superseded fetch.
        _pendingInspectorItemId = ParseItemIdOrNull(value?.ItemId);
        if (!CanUseLocalLibrary)
        {
            Inspector.Clear();
        }

        _selectionChangedRequests.OnNext(Unit.Default);
    }

    public bool HasSelectedItem => SelectedItem is not null;
    public bool NoSelectedItem => SelectedItem is null;

    [ExcludeFromDerivedGeneration] public bool IsLibraryLeftSidebarVisible => _main.IsLibraryLeftSidebarVisible;

    [ExcludeFromDerivedGeneration] public bool IsLibraryRightSidebarVisible => _main.IsLibraryRightSidebarVisible;

    [ExcludeFromDerivedGeneration] public bool IsLibraryVisible => _main.IsLibraryVisible;

    [ExcludeFromDerivedGeneration] public string RuntimeDatabasePath => _main.RuntimeDatabasePath;

    [ExcludeFromDerivedGeneration] public string DefaultSyncRootPath => _main.DefaultSyncRootPath;

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<SidebarFileSearchRootViewModel> FileSearchRoots => _main.FileSearchRoots;

    [ExcludeFromDerivedGeneration] public bool HasFileSearchRoots => _main.HasFileSearchRoots;

    [ExcludeFromDerivedGeneration] public bool NoFileSearchRoots => _main.NoFileSearchRoots;

    [ExcludeFromDerivedGeneration]
    public AsyncCommand RescanFileSearchRootsCommand =>
        CanUseLocalLibrary ? _main.RescanFileSearchRootsCommand : _unavailableLocalCommand;

    [ExcludeFromDerivedGeneration] public AsyncCommand EditSelectedItemCommand => _main.EditSelectedItemCommand;

    [ExcludeFromDerivedGeneration] public AsyncCommand CreateItemMenuCommand => _main.CreateItemMenuCommand;

    [ExcludeFromDerivedGeneration]
    public AsyncCommand OpenCslStyleManagerCommand =>
        CanUseLocalLibrary ? _main.OpenCslStyleManagerCommand : _unavailableLocalCommand;

    [ExcludeFromDerivedGeneration]
    public UiCommandDescriptor ImportBiblatexBatchDescriptor => _main.ImportBiblatexBatchDescriptor;

    [ExcludeFromDerivedGeneration]
    public UiCommandDescriptor ExportBiblatexDescriptor => _main.ExportBiblatexDescriptor;

    [ExcludeFromDerivedGeneration] public UiCommandDescriptor CopyBiblatexDescriptor => _main.CopyBiblatexDescriptor;

    [ExcludeFromDerivedGeneration] public AsyncCommand ShowReadingCommand => _main.ShowReadingCommand;

    [ExcludeFromDerivedGeneration] public AsyncCommand RunSelectedItemOcrCommand => _main.RunSelectedItemOcrCommand;

    /// <summary>Full-document translation for the selected item's main document (issue #20).</summary>
    [ExcludeFromDerivedGeneration]
    public AsyncCommand StartFullTranslationCommand => _main.StartFullTranslationCommand;

    [ExcludeFromDerivedGeneration]
    public UiCommandDescriptor CopyCslBibliographyDescriptor => _main.CopyCslBibliographyDescriptor;

    [ExcludeFromDerivedGeneration] public UiCommandDescriptor ExportItemDescriptor => _main.ExportItemDescriptor;

    [ObservableProperty] public partial bool IsReadingMode { get; set; }

    public bool ShowLibraryList => !IsReadingMode;
    public bool ShowPdfWorkspace => IsReadingMode;
    public string InspectorTitle => SelectedItem?.Title ?? "";

    public string InspectorStatus => SelectedItem?.OcrStatus ?? "未选择文档";
    public string InspectorPath => SelectedItem?.SourcePath ?? "";
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ShowRecentItemsCommand { get; }
    public AsyncCommand SwitchToReadingModeCommand { get; }
    public AsyncCommand LookupMetadataBatchCommand { get; }
    public AsyncCommand CancelMetadataBatchCommand { get; }
    public AsyncCommand DetectDuplicatesCommand { get; }
    public AsyncCommand MergeSelectedItemsCommand { get; }
    public AsyncCommand DeleteSelectedItemsCommand { get; }
    public AsyncCommand RestoreSelectedItemsCommand { get; }
    public AsyncCommand PurgeSelectedItemsCommand { get; }
    public AsyncCommand PurgeSelectedItemsWithLocalFilesCommand { get; }
    public AsyncCommand QuickFillOcrCommand { get; }
    public AsyncCommand RemoveSelectedItemsFromCurrentCollectionCommand { get; }
    public AsyncCommand CreateCollectionCommand { get; }

    /// <summary>Collections offered as context-menu targets for the current selection.</summary>
    [ExcludeFromDerivedGeneration]
    public ObservableCollection<CollectionListItemViewModel> CollectionContextItems => Sidebar.Collections;

    [ExcludeFromDerivedGeneration] public bool HasCollections => Sidebar.Collections.Count > 0;

    [ExcludeFromDerivedGeneration] public bool HasSelectedCollectionFilter => Sidebar.HasSelectedCollection;

    [ExcludeFromDerivedGeneration] public string SelectedCollectionFilterName => Sidebar.SelectedCollectionName;

    /// <summary>
    /// Active-item commands apply either to the Library's active scope or to a borrowed full-text
    /// search selection; search hits are always active items, whatever scope the sidebar shows.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    public bool CanModifyLibraryItems => _main.CanWriteLibraryItems &&
                                         (IsSearchSelectionActive || Sidebar.IsActiveSelected);

    /// <summary>True while the full-text search tab owns <see cref="SelectedItems"/>.</summary>
    [ObservableProperty]
    public partial bool IsSearchSelectionActive { get; private set; }

    partial void OnIsSearchSelectionActiveChanged(bool value)
    {
        Raise(nameof(CanModifyLibraryItems));
    }

    private string? _librarySelectionPrimaryId;
    private HashSet<string>? _librarySelectionIds;

    /// <summary>
    /// Lets the full-text search tab drive the item commands with the exact hit instance. The
    /// Library's own selection is remembered and restored by <see cref="EndSearchSelection"/>.
    /// A hit without a resolvable active item (trashed, missing) clears the selection instead.
    /// </summary>
    public void SelectSearchHit(LibraryItemViewModel? item)
    {
        if (!IsSearchSelectionActive)
        {
            _librarySelectionPrimaryId = SelectedItem?.ItemId;
            _librarySelectionIds = SelectedItems.Select(selected => selected.ItemId)
                .ToHashSet(StringComparer.Ordinal);
            IsSearchSelectionActive = true;
        }

        LibraryItemViewModel? target = item is not null && ParseItemIdOrNull(item.ItemId) is not null ? item : null;
        SelectedItem = target;
        SetSelectedItems(target is null ? [] : [target]);
    }

    /// <summary>Returns the selection to the Library grid; a no-op when search does not own it.</summary>
    public void EndSearchSelection()
    {
        if (!IsSearchSelectionActive)
        {
            return;
        }

        string? primaryId = _librarySelectionPrimaryId;
        HashSet<string> selectedIds = _librarySelectionIds ?? new HashSet<string>(StringComparer.Ordinal);
        _librarySelectionPrimaryId = null;
        _librarySelectionIds = null;
        IsSearchSelectionActive = false;
        SelectedItem = primaryId is null ? null : Items.FirstOrDefault(item => item.ItemId == primaryId);
        SetSelectedItems(Items.Where(item => selectedIds.Contains(item.ItemId)));
    }

    /// <summary>Drops a borrowed search selection whose item is no longer an active item.</summary>
    internal void RemoveSearchSelection(IReadOnlySet<string> inactiveItemIds)
    {
        if (IsSearchSelectionActive && SelectedItems.Any(item => inactiveItemIds.Contains(item.ItemId)))
        {
            SelectSearchHit(null);
        }
    }

    private CancellationTokenSource? _metadataBatchCancellation;
    private bool _cancelMetadataBatchForLibrarySwitch;

    [ObservableProperty] public partial bool IsMetadataBatchBusy { get; private set; }

    [ObservableProperty] public partial double MetadataBatchProgress { get; private set; }

    [ObservableProperty] public partial string MetadataBatchStatus { get; private set; } = "";

    partial void OnMetadataBatchStatusChanged(string value)
    {
        Raise(nameof(HasMetadataBatchStatus));
    }

    [ExcludeFromDerivedGeneration]
    public bool HasMetadataBatchStatus => !string.IsNullOrWhiteSpace(MetadataBatchStatus);

    [ObservableProperty] public partial int SelectedItemCount { get; private set; }

    [ObservableProperty] public partial bool HasBatchSelection { get; private set; }

    [ObservableProperty] public partial bool IsSingleSelectionOrNone { get; private set; } = true;

    [ObservableProperty] public partial bool CanMergeSelectedItems { get; private set; }

    public void SetSelectedItems(IEnumerable<LibraryItemViewModel> items)
    {
        LibraryItemViewModel[] selected = items.Distinct().ToArray();
        SelectedItems.Clear();
        foreach (LibraryItemViewModel item in selected)
        {
            SelectedItems.Add(item);
        }

        // SelectedItemCount/HasBatchSelection/IsSingleSelectionOrNone/CanMergeSelectedItems are
        // projected from CollectionChanged by the pipeline registered in the constructor.
        Raise(nameof(SelectedItems));
    }

    public bool ShowItemTypeColumn
    {
        get => GetColumnVisibility("ItemType", true);
        set => SetColumnVisibility("ItemType", value);
    }

    public bool ShowYearColumn
    {
        get => GetColumnVisibility("Year", true);
        set => SetColumnVisibility("Year", value);
    }

    public bool ShowAuthorColumn
    {
        get => GetColumnVisibility("Author", true);
        set => SetColumnVisibility("Author", value);
    }

    public bool ShowTitleColumn
    {
        get => GetColumnVisibility("Title", true);
        set => SetColumnVisibility("Title", value);
    }

    public bool ShowSourceColumn
    {
        get => GetColumnVisibility("Source", true);
        set => SetColumnVisibility("Source", value);
    }

    public bool ShowStatusColumn
    {
        get => GetColumnVisibility("Status", false);
        set => SetColumnVisibility("Status", value);
    }

    public bool ShowPagesColumn
    {
        get => GetColumnVisibility("Pages", false);
        set => SetColumnVisibility("Pages", value);
    }

    public bool ShowFileColumn
    {
        get => GetColumnVisibility("File", false);
        set => SetColumnVisibility("File", value);
    }

    private bool GetColumnVisibility(string key, bool defaultValue)
    {
        if (_main.DeviceSettingsOwner.PresentedUiPreferences.LibraryGridVisibleColumns.TryGetValue(key,
                out bool visible))
        {
            return visible;
        }

        return defaultValue;
    }

    private void SetColumnVisibility(string key, bool value)
    {
        _main.DeviceSettingsOwner.UpdateUiPreferencesDeferred(ui =>
        {
            Dictionary<string, bool> columns = new(ui.LibraryGridVisibleColumns, StringComparer.Ordinal);
            columns[key] = value;
            return ui with { LibraryGridVisibleColumns = columns };
        });
        Raise($"Show{key}Column");
    }

    public bool TryGetColumnWidth(string key, out double width)
    {
        return _main.DeviceSettingsOwner.PresentedUiPreferences.LibraryGridColumnWidths.TryGetValue(key, out width);
    }

    public bool TryGetColumnOrder(string key, out int order)
    {
        return _main.DeviceSettingsOwner.PresentedUiPreferences.LibraryGridColumnOrder.TryGetValue(key, out order);
    }

    public void SetColumnWidth(string key, double width)
    {
        if (width <= 0)
        {
            return;
        }

        _main.DeviceSettingsOwner.UpdateUiPreferencesDeferred(ui =>
        {
            Dictionary<string, double> widths = new(ui.LibraryGridColumnWidths, StringComparer.Ordinal);
            widths[key] = width;
            return ui with { LibraryGridColumnWidths = widths };
        });
    }

    public void SetColumnOrder(string key, int order)
    {
        if (order < 0)
        {
            return;
        }

        _main.DeviceSettingsOwner.UpdateUiPreferencesDeferred(ui =>
        {
            Dictionary<string, int> orders = new(ui.LibraryGridColumnOrder, StringComparer.Ordinal);
            orders[key] = order;
            return ui with { LibraryGridColumnOrder = orders };
        });
    }

    // ---------- Grid sorting (UI layer only; the database query keeps ordering by created_at) ----------

    // Column Tag values eligible for sorting; "" means the grid is not sorted.
    private static readonly string[] SortableColumnKeys =
        ["ItemType", "Year", "Author", "Title", "Source", "Status", "Pages", "File"];

    public string SortColumnKey { get; private set; } = "";

    public bool SortDescending { get; private set; }

    private static bool IsSortableColumnKey(string key)
    {
        return SortableColumnKeys.Contains(key, StringComparer.Ordinal);
    }

    /// <summary>Header click cycle: unsorted -> ascending -> descending -> ascending; switching
    /// columns always starts at ascending.</summary>
    public void ApplyColumnSort(string columnKey)
    {
        if (!IsSortableColumnKey(columnKey))
        {
            return;
        }

        if (SortColumnKey == columnKey)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumnKey = columnKey;
            SortDescending = false;
        }

        PersistSortState();
        ResortLoadedItems();
    }

    /// <summary>Header double-click drops the sort and restores the created_at descending order.</summary>
    public void ClearColumnSort()
    {
        if (SortColumnKey.Length == 0)
        {
            return;
        }

        SortColumnKey = "";
        SortDescending = false;
        PersistSortState();
        ResortLoadedItems();
    }

    private void PersistSortState()
    {
        _main.DeviceSettingsOwner.UpdateUiPreferencesDeferred(ui => ui with
        {
            LibraryGridSortColumn = SortColumnKey,
            LibraryGridSortDescending = SortDescending
        });
    }

    private bool HasActiveSort => SortColumnKey.Length > 0;

    private void SortRefreshedItems(List<LibraryItemViewModel> items)
    {
        if (!HasActiveSort)
        {
            return;
        }

        items.Sort(CreateSortComparison(SortDescending));
    }

    private void ResortLoadedItems()
    {
        string? primaryItemId = SelectedItem?.ItemId;
        HashSet<string> selectedItemIds =
            SelectedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
        List<LibraryItemViewModel> sorted = Items.ToList();
        sorted.Sort(HasActiveSort
            ? CreateSortComparison(SortDescending)
            : CreatedAtDescendingComparison);
        Items = new ObservableCollection<LibraryItemViewModel>(sorted);
        Raise(nameof(Items));
        if (IsSearchSelectionActive)
        {
            return;
        }

        SelectedItem = Items.FirstOrDefault(item => item.ItemId == primaryItemId);
        SetSelectedItems(Items.Where(item => selectedItemIds.Contains(item.ItemId)));
    }

    private static readonly Comparison<LibraryItemViewModel> CreatedAtDescendingComparison = (a, b) =>
    {
        // created_at is ISO-8601 UTC, so ordinal comparison matches time order; ItemId keeps the
        // order deterministic when two rows share a timestamp.
        int result = string.CompareOrdinal(b.CreatedAt, a.CreatedAt);
        return result != 0 ? result : string.CompareOrdinal(b.ItemId, a.ItemId);
    };

    private Comparison<LibraryItemViewModel> CreateSortComparison(bool descending)
    {
        Comparison<LibraryItemViewModel> primary = SortColumnKey switch
        {
            "ItemType" => (a, b) =>
                CompareDisplayText(CslItemTypeDisplayNames.For(a.ItemType),
                    CslItemTypeDisplayNames.For(b.ItemType), descending),
            "Year" => (a, b) => CompareYear(a, b, descending),
            "Author" => (a, b) => CompareDisplayText(a.Authors, b.Authors, descending),
            "Title" => (a, b) => CompareDisplayText(a.Title, b.Title, descending),
            "Source" => (a, b) => CompareDisplayText(a.SourceText, b.SourceText, descending),
            "Status" => (a, b) => CompareDisplayText(a.OcrIndexStateLabel, b.OcrIndexStateLabel, descending),
            "Pages" => (a, b) => ComparePageCount(a, b, descending),
            "File" => (a, b) =>
            {
                int result = string.Compare(a.SourcePath, b.SourcePath,
                    StringComparison.OrdinalIgnoreCase);
                return descending ? -result : result;
            },
            _ => static (a, b) => 0
        };

        return (a, b) =>
        {
            int result = primary(a, b);
            // Deterministic fallback so rows with equal keys keep a stable, reproducible order.
            return result != 0 ? result : CreatedAtDescendingComparison(a, b);
        };
    }

    private static int CompareDisplayText(string? a, string? b, bool descending)
    {
        int result = string.Compare(a, b, StringComparison.CurrentCulture);
        return descending ? -result : result;
    }

    private static int CompareYear(LibraryItemViewModel a, LibraryItemViewModel b, bool descending)
    {
        bool hasA = TryParseYear(a.Year, out int yearA);
        bool hasB = TryParseYear(b.Year, out int yearB);
        if (hasA && hasB)
        {
            int result = yearA.CompareTo(yearB);
            return descending ? -result : result;
        }

        // Unparseable or empty years sink to the bottom in both directions.
        return hasA ? -1 : hasB ? 1 : 0;
    }

    private static bool TryParseYear(string? year, out int value)
    {
        return int.TryParse(year?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static int ComparePageCount(LibraryItemViewModel a, LibraryItemViewModel b, bool descending)
    {
        bool hasA = a.PageCount > 0;
        bool hasB = b.PageCount > 0;
        if (hasA && hasB)
        {
            int result = a.PageCount.CompareTo(b.PageCount);
            return descending ? -result : result;
        }

        return hasA ? -1 : hasB ? 1 : 0;
    }

    private int FindSortedInsertIndex(LibraryItemViewModel item)
    {
        Comparison<LibraryItemViewModel> comparison = CreateSortComparison(SortDescending);
        int low = 0;
        int high = Items.Count;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            if (comparison(Items[mid], item) <= 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    /// <summary>Inserts a committed (new or re-appearing) row at the position dictated by the
    /// active sort, or by created_at when the grid is unsorted.</summary>
    private void InsertItemByCurrentOrder(LibraryItemViewModel item)
    {
        if (!HasActiveSort)
        {
            InsertItemByCreatedAt(item);
            return;
        }

        Items.Insert(FindSortedInsertIndex(item), item);
    }

    /// <summary>Refreshes the "add to collection" submenu checkmarks: a collection is checked when
    /// every selected item belongs to it, and nothing is checked without a selection.</summary>
    private async Task RefreshCollectionMembershipAsync(CancellationToken cancellationToken)
    {
        ObservableCollection<CollectionListItemViewModel> collections = Sidebar.Collections;
        if (collections.Count == 0)
        {
            return;
        }

        LibraryItemViewModel[] selected = SelectedItems.ToArray();
        HashSet<CollectionId> containingCollections = new();
        if (!CanUseLocalLibrary && selected.Length > 0)
        {
            int generation = _main.LibraryGeneration;
            ILibraryUseCases useCases = await _main.UseCasesAsync();
            if (LibraryDataDelivery.ItemRead(useCases))
            {
                containingCollections.UnionWith(collections.Select(collection => collection.CollectionId));
                foreach (LibraryItemViewModel item in selected)
                {
                    if (containingCollections.Count == 0)
                    {
                        break;
                    }

                    Result<LibraryItemReadResult> read = await useCases.ItemRead.ReadAsync(
                        new LibraryItemReadRequest(ItemId.Parse(item.ItemId)), cancellationToken);
                    containingCollections.IntersectWith(read.IsSuccess ? read.Value.Collections : []);
                }
            }

            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }
        }
        else if (selected.Length > 0)
        {
            HostServices services = await _main.ServicesAsync();
            HashSet<string> selectedIds =
                selected.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            foreach (CollectionListItemViewModel collection in collections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Result<IReadOnlyList<ItemId>> members = await Task.Run(
                    () => services.Collections.GetCollectionItemIdsAsync(collection.CollectionId,
                        cancellationToken),
                    cancellationToken);
                if (members.IsSuccess &&
                    selectedIds.IsSubsetOf(members.Value.Select(id => id.ToString())))
                {
                    containingCollections.Add(collection.CollectionId);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await DispatcherTasks.RunAsync(() =>
        {
            foreach (CollectionListItemViewModel collection in collections)
            {
                collection.ContainsSelection = containingCollections.Contains(collection.CollectionId);
            }

            return Task.CompletedTask;
        }, cancellationToken);
    }

    public Task RefreshItemsAsync()
    {
        return RefreshItemsCoreAsync(CancellationToken.None);
    }

    internal Task ApplyMetadataSearchAsync(BibliographicItemSearch search)
    {
        _metadataSearch = string.IsNullOrWhiteSpace(search.Query) && search.Filters.Count == 0 ? null : search;
        if (Sidebar.IsTrashSelected)
        {
            Sidebar.SelectedSection = Sidebar.Sections[0];
        }

        return RefreshItemsCoreAsync(CancellationToken.None, false);
    }

    private Task RefreshItemsCoreAsync(CancellationToken cancellationToken, bool reloadSidebar = true)
    {
        return _operationLifetime.RunAsync(() => RefreshItemsTrackedAsync(cancellationToken, reloadSidebar));
    }

    private async Task RefreshItemsTrackedAsync(CancellationToken cancellationToken, bool reloadSidebar)
    {
        int pagingGeneration = Interlocked.Increment(ref _pagingGeneration);
        int filterGeneration = Volatile.Read(ref _filterSelectionGeneration);
        TaskCompletionSource refreshCompletion = NewRefreshCompletion(false);
        Interlocked.Exchange(ref _refreshCompletion, refreshCompletion).TrySetResult();
        IsRefreshingItems = true;
        CancellationTokenSource nextPagingSession = new();
        CancellationTokenSource previousPagingSession = Interlocked.Exchange(ref _pagingSession, nextPagingSession);
        previousPagingSession.Cancel();
        previousPagingSession.Dispose();
        using CancellationTokenSource refreshCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, nextPagingSession.Token);
        CancellationToken refreshToken = refreshCancellation.Token;
        try
        {
            refreshToken.ThrowIfCancellationRequested();
            // While search borrows the selection, the Library's own selection is the remembered one;
            // this refresh may complete after the borrow ends.
            string? primaryItemId = IsSearchSelectionActive ? _librarySelectionPrimaryId : SelectedItem?.ItemId;
            HashSet<string> selectedItemIds = IsSearchSelectionActive
                ? new HashSet<string>(_librarySelectionIds ?? [], StringComparer.Ordinal)
                : SelectedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            int libraryGeneration = _main.LibraryGeneration;
            ILibraryUseCases useCases = await _main.UseCasesAsync();
            bool isLocal = useCases.Kind == LibrarySessionKind.Local;
            await _main.AwaitLibraryChangeBaselineAsync(refreshToken);
            refreshToken.ThrowIfCancellationRequested();
            Result<LibraryCatalogIdentity> library = await useCases.Catalog.GetIdentityAsync(refreshToken);
            refreshToken.ThrowIfCancellationRequested();

            bool isTrashScope = Sidebar.IsTrashSelected;
            bool loadSidebar = !isTrashScope && (reloadSidebar || !_sidebarCatalogLoaded);
            IReadOnlyList<string> requiredTags = isTrashScope ? [] : Sidebar.GetSelectedTagNames();
            CollectionId? requiredCollectionId = isTrashScope ? null : Sidebar.SelectedCollection?.CollectionId;
            IReadOnlyList<Collection> refreshedCollections = [];
            IReadOnlyList<string> pinnedTags = [];
            IReadOnlyList<TagInfo> refreshedTags = [];
            int refreshedUntaggedCount = 0;
            if (loadSidebar && !isLocal)
            {
                Result<TaxonomyTagListResult> tags = await useCases.Taxonomy.ListTagsAsync(refreshToken);
                Result<TaxonomyCollectionListResult> collections =
                    await useCases.Taxonomy.ListCollectionsAsync(refreshToken);
                refreshToken.ThrowIfCancellationRequested();
                loadSidebar = tags.IsSuccess && collections.IsSuccess;
                if (loadSidebar)
                {
                    refreshedTags = tags.Value.Tags.Select(tag => new TagInfo(tag.Name, tag.ItemCount)).ToArray();
                    pinnedTags = tags.Value.Tags.Where(tag => tag.IsPinned).Select(tag => tag.Name).ToArray();
                    refreshedUntaggedCount = tags.Value.UntaggedItemCount;
                    refreshedCollections = collections.Value.Collections.Select(collection => new Collection(
                        collection.CollectionId, collections.Value.Watermark.LibraryId,
                        collection.Name, collection.ItemCount, default, default)).ToArray();
                    HashSet<string> names = refreshedTags.Select(tag => tag.Name).ToHashSet(StringComparer.Ordinal);
                    requiredTags = requiredTags.Where(names.Contains).ToArray();
                }
                else
                {
                    _main.ReportError($"无法加载远程标签或集合：{tags.ErrorMessage ?? collections.ErrorMessage}");
                }
            }
            else if (loadSidebar)
            {
                Result<IReadOnlyList<Collection>> collections =
                    await LoadCollectionCatalogAsync(useCases, refreshToken);
                if (collections.IsFailure)
                {
                    throw new InvalidOperationException(collections.ErrorMessage);
                }

                refreshToken.ThrowIfCancellationRequested();
                refreshedCollections = collections.Value;
                HostServices services = await _main.ServicesAsync();
                pinnedTags = await Task.Run(
                    () => LoadPinnedTagsAsync(services, refreshToken),
                    refreshToken);
                Result<IReadOnlyList<TagInfo>> tags = await Task.Run(
                    () => services.Tags.ListTagsAsync(refreshToken), refreshToken);
                Result<int> untaggedCount = await Task.Run(
                    () => services.LibraryItems.CountUntaggedItemsAsync(refreshToken), refreshToken);
                if (tags.IsFailure || untaggedCount.IsFailure)
                {
                    throw new InvalidOperationException(tags.ErrorMessage ?? untaggedCount.ErrorMessage);
                }

                refreshToken.ThrowIfCancellationRequested();
                refreshedTags = tags.Value;
                refreshedUntaggedCount = untaggedCount.Value;
            }

            if (loadSidebar && requiredCollectionId is { } selectedCollectionId &&
                !refreshedCollections.Any(collection => collection.CollectionId == selectedCollectionId))
            {
                requiredCollectionId = null;
            }

            bool noTagSelected = !isTrashScope && Sidebar.IsNoTagSelected;
            LibraryPageQuery pageQuery = new(
                isTrashScope,
                noTagSelected,
                requiredTags.ToArray(),
                requiredCollectionId,
                _metadataSearch,
                libraryGeneration,
                pagingGeneration);
            Result<LibraryVisiblePage> fetched = await FetchVisiblePageAsync(useCases, pageQuery, null, refreshToken);

            refreshToken.ThrowIfCancellationRequested();
            if (pagingGeneration != Volatile.Read(ref _pagingGeneration) ||
                filterGeneration != Volatile.Read(ref _filterSelectionGeneration) ||
                pageQuery.LibraryGeneration != _main.LibraryGeneration)
            {
                return;
            }

            if (fetched.IsFailure)
            {
                if (!isLocal)
                {
                    _pageQuery = null;
                    _nextPageCursor = null;
                    Interlocked.Increment(ref _cursorVersion);
                    HasMoreItems = false;
                }

                HandleBrowseFailure(fetched, isLocal);
                return;
            }

            LibraryVisiblePage page = fetched.Value;
            if (library.IsSuccess && LibraryName != library.Value.DisplayName)
            {
                LibraryName = library.Value.DisplayName;
                _main.RaiseLibraryTitleChanged();
            }

            if (loadSidebar)
            {
                Sidebar.LoadCollections(refreshedCollections);
                Raise(nameof(HasCollections));
                Raise(nameof(HasSelectedCollectionFilter));
                Raise(nameof(SelectedCollectionFilterName));
                Sidebar.LoadTags(refreshedTags, refreshedUntaggedCount, pinnedTags);
                Sidebar.ApplyPinnedOrder(pinnedTags);
                _sidebarCatalogLoaded = true;
            }

            List<LibraryItemViewModel> refreshedItems = CreateItemViewModels(page);
            Dictionary<string, LibraryItemViewModel> existingById =
                Items.ToDictionary(item => item.ItemId, StringComparer.Ordinal);
            for (int index = 0; index < refreshedItems.Count; index++)
            {
                LibraryItemViewModel replacement = refreshedItems[index];
                if (existingById.TryGetValue(replacement.ItemId, out LibraryItemViewModel? existing))
                {
                    if (page.CatalogItems is not null)
                    {
                        existing.ApplyCatalogItem(page.CatalogItems[index]);
                    }
                    else
                    {
                        existing.ApplyRow(page.TrashRows![index]);
                    }

                    refreshedItems[index] = existing;
                }
            }

            // After the row application, one pass fills the resolved device-local file names
            // for the rows that asked for them (a visible File column).
            ApplyLocalFileLocations(page, refreshedItems);
            SortRefreshedItems(refreshedItems);
            Items = new ObservableCollection<LibraryItemViewModel>(refreshedItems);
            RecentItems = new ObservableCollection<string>(isTrashScope || page.CatalogItems is null
                ? []
                : page.CatalogItems.Select(static item => item.Title));
            RecentDocuments = new ObservableCollection<string>(BuildRecentDocumentNames(page));
            _pageQuery = pageQuery;
            _nextPageCursor = page.NextCursor;
            Interlocked.Increment(ref _cursorVersion);
            HasMoreItems = page.HasMore;

            Raise(nameof(Items));
            Raise(nameof(LoadedItemCount));
            Raise(nameof(RecentItems));
            Raise(nameof(RecentDocuments));

            // Publish the new Items collection before restoring the selection. The DataGrid selection
            // model only accepts items that belong to its current ItemsSource, and the ItemsSource
            // binding still points at the previous collection until the notification above is processed.
            // A borrowed search selection keeps ownership; the Library selection returns when it ends.
            if (!IsSearchSelectionActive)
            {
                LibraryItemViewModel? selected =
                    Items.FirstOrDefault(item => item.ItemId == primaryItemId) ?? Items.FirstOrDefault();
                List<LibraryItemViewModel> restoredSelection =
                    Items.Where(item => selectedItemIds.Contains(item.ItemId)).ToList();
                if (!isLocal && selected is not null && restoredSelection.Count == 0)
                {
                    // The grid synchronizes its batch selection with this list, including on the first page.
                    restoredSelection.Add(selected);
                }

                if (!isLocal && selected is not null && ReferenceEquals(SelectedItem, selected))
                {
                    Raise(nameof(InspectorTitle));
                    _selectionChangedRequests.OnNext(Unit.Default);
                }

                SelectedItem = selected;
                SetSelectedItems(restoredSelection);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                 pagingGeneration != Volatile.Read(ref _pagingGeneration))
        {
            // A newer scope/filter refresh or a database switch owns publication now.
        }
        finally
        {
            if (pagingGeneration == Volatile.Read(ref _pagingGeneration) &&
                filterGeneration == Volatile.Read(ref _filterSelectionGeneration))
            {
                IsRefreshingItems = false;
            }

            refreshCompletion.TrySetResult();
        }
    }

    /// <summary>
    /// Completes when the paging refresh that was current at read time settles — whether it
    /// published, was superseded by a newer generation, or faulted. A completed task means no
    /// refresh was in flight; awaiters must re-check <see cref="GetPagingStatus"/> afterwards
    /// because a newer refresh may already have started.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    public Task CurrentRefreshCompletion => Volatile.Read(ref _refreshCompletion).Task;

    /// <summary>
    /// Privacy-safe snapshot of paging/refresh state for bounded waits and diagnostics:
    /// generation, loading flags, row count, and cursor presence/version only — never item
    /// content or file system paths.
    /// </summary>
    public LibraryPagingStatus GetPagingStatus()
    {
        return new LibraryPagingStatus(
            Volatile.Read(ref _pagingGeneration),
            IsRefreshingItems,
            IsLoadingMoreItems,
            HasMoreItems,
            _pageQuery is not null,
            _nextPageCursor is not null,
            Items.Count,
            Volatile.Read(ref _cursorVersion));
    }

    private static TaskCompletionSource NewRefreshCompletion(bool completed)
    {
        TaskCompletionSource source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed)
        {
            source.SetResult();
        }

        return source;
    }

    public Task LoadNextPageAsync()
    {
        return LoadNextPageAsync(CancellationToken.None);
    }

    /// <summary>
    /// Loads the next keyset page. The caller token is linked to the paging-session token, so
    /// caller cancellation surfaces as <see cref="OperationCanceledException"/> while an
    /// internal generation switch (a newer refresh, library switch, or disposal) quietly
    /// abandons the superseded fetch without publishing it.
    /// </summary>
    public Task LoadNextPageAsync(CancellationToken cancellationToken)
    {
        return _operationLifetime.RunAsync(() => LoadNextPageTrackedAsync(cancellationToken));
    }

    private async Task LoadNextPageTrackedAsync(CancellationToken cancellationToken)
    {
        if (IsRefreshingItems || !HasMoreItems || _pageQuery is null || _nextPageCursor is null ||
            Interlocked.CompareExchange(ref _pageLoadInFlight, 1, 0) != 0)
        {
            return;
        }

        IsLoadingMoreItems = true;
        LibraryPageQuery query = _pageQuery;
        LibraryItemCursor cursor = _nextPageCursor;
        CancellationToken sessionToken = _pagingSession.Token;
        using CancellationTokenSource linked =
            CancellationTokenSource.CreateLinkedTokenSource(sessionToken, cancellationToken);
        CancellationToken pageToken = linked.Token;
        try
        {
            ILibraryUseCases useCases = await _main.UseCasesAsync();
            pageToken.ThrowIfCancellationRequested();
            Result<LibraryVisiblePage> fetched = await FetchVisiblePageAsync(useCases, query, cursor, pageToken);
            pageToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(query, _pageQuery) ||
                query.PagingGeneration != Volatile.Read(ref _pagingGeneration) ||
                query.LibraryGeneration != _main.LibraryGeneration)
            {
                return;
            }

            if (fetched.IsFailure)
            {
                HandleBrowseFailure(fetched, useCases.Kind == LibrarySessionKind.Local);
                return;
            }

            LibraryVisiblePage page = fetched.Value;
            HashSet<string> presentIds = Items.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            AppendVisiblePage(page, presentIds);

            _nextPageCursor = page.NextCursor;
            Interlocked.Increment(ref _cursorVersion);
            HasMoreItems = page.HasMore;
            Raise(nameof(LoadedItemCount));
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            // A newer paging generation or shell disposal superseded this page load; the
            // caller itself was not cancelled, so this is not an error for the caller.
        }
        finally
        {
            IsLoadingMoreItems = false;
            Interlocked.Exchange(ref _pageLoadInFlight, 0);
        }
    }

    /// <summary>
    /// Fetches one visible page. The active scope goes through the session's catalog use case
    /// (issue #84: in-process for a local session, pass-through for a remote one); the
    /// trash scope keeps the legacy read-model query. When the File column is visible, the
    /// page's ids also resolve through the device-local file location lookup — with the default
    /// columns no such extra query is made, and the active list never has a second paging path.
    /// </summary>
    private async Task<Result<LibraryVisiblePage>> FetchVisiblePageAsync(
        ILibraryUseCases useCases,
        LibraryPageQuery query,
        LibraryItemCursor? after,
        CancellationToken cancellationToken)
    {
        if (query.IsTrashScope)
        {
            if (useCases.Kind == LibrarySessionKind.Remote)
            {
                Result<IReadOnlyList<LibraryTrashItemSummary>> trash =
                    await useCases.ItemLifecycle.ListTrashItemsAsync(cancellationToken);
                if (trash.IsFailure)
                {
                    return Result<LibraryVisiblePage>.Failure(trash.ErrorCode!, trash.ErrorMessage!);
                }

                LibraryItemRow[] rows = trash.Value.Select(item => new LibraryItemRow(
                    item.ItemId, item.Title, item.ItemType, item.Authors, item.Year, null, null, null, null, null,
                    "", "", 0, 0, false, PrimaryDocumentOcrIndexState.Resolve(false, null, null, false, false), "",
                    item.DeletedAt.ToString("O", CultureInfo.InvariantCulture))).ToArray();
                return Result<LibraryVisiblePage>.Success(new LibraryVisiblePage(rows, null, null, false, null));
            }

            HostServices services = await _main.ServicesAsync();
            Result<LibraryItemPage> trashed = await Task.Run(
                () => services.LibraryItems.ListTrashedRowsAsync(LibraryPageSize, after, cancellationToken),
                cancellationToken);
            if (trashed.IsFailure)
            {
                return Result<LibraryVisiblePage>.Failure(trashed.ErrorCode!, trashed.ErrorMessage!);
            }

            return Result<LibraryVisiblePage>.Success(new LibraryVisiblePage(
                trashed.Value.Rows, null, trashed.Value.NextCursor, trashed.Value.HasMore, null));
        }

        Result<LibraryCatalogPage> browsed = await useCases.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(
                LibraryPageSize,
                after,
                query.RequiredTags.Count == 0 ? null : query.RequiredTags,
                query.RequiredCollectionId,
                query.NoTagSelected,
                query.MetadataSearch),
            cancellationToken);
        if (browsed.IsFailure)
        {
            return Result<LibraryVisiblePage>.Failure(browsed.ErrorCode!, browsed.ErrorMessage!);
        }

        LibraryCatalogPage page = browsed.Value;
        IReadOnlyDictionary<ItemId, LocalFileLocation>? localFiles = null;
        if (useCases.Kind == LibrarySessionKind.Local && ShowFileColumn && page.Items.Count > 0)
        {
            HostServices services = await _main.ServicesAsync();
            Result<IReadOnlyDictionary<ItemId, LocalFileLocation>> located = await Task.Run(
                () => services.LocalFileLocations.LocateAsync(
                    page.Items.Select(static item => item.ItemId).ToArray(), cancellationToken),
                cancellationToken);
            // A failed auxiliary lookup leaves the column blank rather than failing the page:
            // the catalog rows themselves are complete.
            localFiles = located.IsSuccess ? located.Value : null;
        }

        return Result<LibraryVisiblePage>.Success(
            new LibraryVisiblePage(null, page.Items, page.NextCursor, page.HasMore, localFiles));
    }

    private void HandleBrowseFailure(Result<LibraryVisiblePage> failure, bool isLocal)
    {
        if (isLocal)
        {
            throw new InvalidOperationException(failure.ErrorMessage);
        }

        _main.ReportError($"无法加载远程书库题录：{failure.ErrorMessage}");
    }

    /// <summary>Appends a fetched page's rows, keeping the active sort order and the recent lists.</summary>
    private void AppendVisiblePage(LibraryVisiblePage page, HashSet<string> presentIds)
    {
        if (page.CatalogItems is { } catalogItems)
        {
            foreach (LibraryCatalogItem row in catalogItems)
            {
                if (!presentIds.Add(row.ItemId.ToString()))
                {
                    continue;
                }

                LibraryItemViewModel addedItem = CreateItemViewModel(row);
                ApplyLocalFileLocations(page, [addedItem]);
                InsertLoadedItem(addedItem);
                RecentItems.Add(row.Title);
                if (!string.IsNullOrWhiteSpace(addedItem.FileName))
                {
                    RecentDocuments.Add(addedItem.FileName);
                }
            }

            return;
        }

        foreach (LibraryItemRow row in page.TrashRows!)
        {
            if (!presentIds.Add(row.ItemId.ToString()))
            {
                continue;
            }

            InsertLoadedItem(CreateItemViewModel(row));
        }
    }

    /// <summary>Inserts one committed row at the position dictated by the active sort, or appends it.</summary>
    private void InsertLoadedItem(LibraryItemViewModel addedItem)
    {
        if (HasActiveSort)
        {
            // The already-loaded rows are in sort order, so each new row lands at its
            // sorted position and the whole list stays ordered.
            Items.Insert(FindSortedInsertIndex(addedItem), addedItem);
        }
        else
        {
            Items.Add(addedItem);
        }
    }

    private List<LibraryItemViewModel> CreateItemViewModels(LibraryVisiblePage page)
    {
        return page.CatalogItems is { } catalogItems
            ? catalogItems.Select(CreateItemViewModel).ToList()
            : page.TrashRows!.Select(CreateItemViewModel).ToList();
    }

    /// <summary>
    /// Applies the page's resolved device-local file locations to the given rows. The catalog
    /// page itself stays path-free; a null map means no consumer asked for locations.
    /// </summary>
    private static void ApplyLocalFileLocations(LibraryVisiblePage page,
        IReadOnlyList<LibraryItemViewModel> targets)
    {
        if (page.LocalFiles is not { } localFiles)
        {
            return;
        }

        foreach (LibraryItemViewModel target in targets)
        {
            if (ParseItemIdOrNull(target.ItemId) is { } itemId &&
                localFiles.TryGetValue(itemId, out LocalFileLocation? location))
            {
                target.ApplyLocalFileLocation(location.FileName, location.SourcePath);
            }
        }
    }

    /// <summary>
    /// Recent document names from the page's resolved local locations, in page order. Without a
    /// resolved map (File column hidden) this stays empty — no extra query is made for it.
    /// </summary>
    private static IEnumerable<string> BuildRecentDocumentNames(LibraryVisiblePage page)
    {
        return page.CatalogItems is { } catalogItems && page.LocalFiles is { } localFiles
            ? catalogItems
                .Where(item => localFiles.TryGetValue(item.ItemId, out LocalFileLocation? location) &&
                               !string.IsNullOrWhiteSpace(location.FileName))
                .Select(item => localFiles[item.ItemId].FileName)
            : [];
    }

    /// <summary>
    /// Loads the inspector for the selected row, then resolves that row's device-local file
    /// location — the selected-row consumer of the Host-owned lookup (ADR 0058). The catalog
    /// page is path-free, so the path is resolved for exactly the selected id, latest-wins.
    /// </summary>
    private async Task LoadInspectorWithLocationAsync(ItemId? itemId, CancellationToken cancellationToken)
    {
        if (!CanUseLocalLibrary)
        {
            await LoadRemoteItemDetailsAsync(itemId, cancellationToken);
            return;
        }

        await Inspector.LoadAsync(itemId, cancellationToken);
        await ResolveSelectedFileLocationAsync(cancellationToken);
    }

    private async Task LoadRemoteItemDetailsAsync(ItemId? itemId, CancellationToken cancellationToken)
    {
        if (itemId is not { } selectedId)
        {
            return;
        }

        int generation = _main.LibraryGeneration;
        ILibraryUseCases useCases = await _main.UseCasesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (useCases.Kind != LibrarySessionKind.Remote || _pendingInspectorItemId != selectedId ||
            !_main.IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (!LibraryDataDelivery.ItemRead(useCases))
        {
            Inspector.ShowUnavailableStatus("远程书库未提供题录详情。");
            return;
        }

        Result<LibraryItemReadResult> result =
            await useCases.ItemRead.ReadAsync(new LibraryItemReadRequest(selectedId), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_pendingInspectorItemId != selectedId || !_main.IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (result.IsFailure || result.Value is not { State: LibraryItemReadState.Active, Metadata: { } metadata })
        {
            Inspector.ShowUnavailableStatus(result.IsFailure
                ? $"无法加载题录详情：{result.ErrorMessage}"
                : "题录已不可用。");
            return;
        }

        Dictionary<CollectionId, string> collectionNames =
            Sidebar.Collections.ToDictionary(collection => collection.CollectionId, collection => collection.Name);
        if (result.Value.Collections.Any(id => !collectionNames.ContainsKey(id)))
        {
            Result<TaxonomyCollectionListResult> catalog =
                await useCases.Taxonomy.ListCollectionsAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_pendingInspectorItemId != selectedId || !_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (catalog.IsSuccess)
            {
                collectionNames = catalog.Value.Collections.ToDictionary(collection => collection.CollectionId,
                    collection => collection.Name);
            }
        }

        Inspector.LoadFromRemoteMetadata(result.Value.Watermark.LibraryId, metadata, result.Value.Collections,
            collectionNames, useCases.Capabilities.ItemWrite
                ? (id, name, add) => RunRemoteMutationAsync(
                    async cases => add
                        ? await cases.Taxonomy.AddTagToItemAsync(id, name)
                        : await cases.Taxonomy.RemoveTagFromItemAsync(id, name),
                    add ? "添加标签失败" : "移除标签失败", generation)
                : null);
    }

    private async Task ResolveSelectedFileLocationAsync(CancellationToken cancellationToken)
    {
        LibraryItemViewModel? selected = SelectedItem;
        if (!CanUseLocalLibrary || selected is null || !string.IsNullOrWhiteSpace(selected.SourcePath) ||
            ParseItemIdOrNull(selected.ItemId) is not { } selectedId)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        Result<IReadOnlyDictionary<ItemId, LocalFileLocation>> located = await Task.Run(
            () => services.LocalFileLocations.LocateAsync([selectedId], cancellationToken), cancellationToken);
        if (!_main.IsCurrentLibraryContext(services, generation) || located.IsFailure)
        {
            // An unavailable lookup leaves the inspector path blank; the row itself stays intact.
            return;
        }

        if (located.Value.TryGetValue(selectedId, out LocalFileLocation? location) &&
            ReferenceEquals(selected, SelectedItem))
        {
            selected.ApplyLocalFileLocation(location.FileName, location.SourcePath);
            Raise(nameof(InspectorPath));
        }
    }

    /// <summary>
    /// Resolves the device-local file locations an explicit OCR/open action needs, applying them
    /// to the rows so the enqueue gate sees fresh paths. Only rows whose path is still unknown
    /// are looked up, in bounded chunks; a failed lookup aborts the action explicitly.
    /// </summary>
    private async Task<Dictionary<string, LocalFileLocation>?> ResolveActionFileLocationsAsync(
        IReadOnlyList<LibraryItemViewModel> items)
    {
        ItemId[] unresolved = items
            .Where(item => string.IsNullOrWhiteSpace(item.SourcePath))
            .Select(item => ParseItemIdOrNull(item.ItemId))
            .OfType<ItemId>()
            .Distinct()
            .ToArray();
        if (unresolved.Length == 0)
        {
            return new Dictionary<string, LocalFileLocation>(StringComparer.Ordinal);
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        Dictionary<string, LocalFileLocation> locations = new(StringComparer.Ordinal);
        foreach (ItemId[] chunk in unresolved.Chunk(LocalFileLocationLimits.MaxItemIds))
        {
            Result<IReadOnlyDictionary<ItemId, LocalFileLocation>> located =
                await Task.Run(() => services.LocalFileLocations.LocateAsync(chunk));
            if (!_main.IsCurrentLibraryContext(services, generation))
            {
                return null;
            }

            if (located.IsFailure)
            {
                _main.ReportError($"无法确定所选题录的本地文件位置：{located.ErrorMessage}");
                return null;
            }

            foreach (KeyValuePair<ItemId, LocalFileLocation> pair in located.Value)
            {
                locations[pair.Key.ToString()] = pair.Value;
            }
        }

        foreach (LibraryItemViewModel item in items)
        {
            if (string.IsNullOrWhiteSpace(item.SourcePath) &&
                locations.TryGetValue(item.ItemId, out LocalFileLocation? location))
            {
                item.ApplyLocalFileLocation(location.FileName, location.SourcePath);
            }
        }

        return locations;
    }

    private async Task<IReadOnlyList<string>> LoadPinnedTagsAsync(
        HostServices services,
        CancellationToken cancellationToken = default)
    {
        Result<PinnedTagsAppSettings?> result =
            await services.LibrarySettingCoordinator.ReadAsync<PinnedTagsAppSettings>(
                LibrarySettingKeys.PinnedTags, true, cancellationToken);
        if (result.IsFailure || result.Value is null)
        {
            return Array.Empty<string>();
        }

        return TagNormalizer.NormalizeMany(result.Value.Tags);
    }

    private async Task<Result<IReadOnlyList<Collection>>> LoadCollectionCatalogAsync(
        ILibraryUseCases useCases, CancellationToken cancellationToken)
    {
        if (!useCases.Capabilities.LibraryAggregateRead)
        {
            HostServices services = await _main.ServicesAsync();
            return await Task.Run(() => services.Collections.ListCollectionsAsync(cancellationToken),
                cancellationToken);
        }

        Result<LibraryAggregateReadResult> loaded =
            await useCases.LibraryAggregateRead.ReadAsync(false, true, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<IReadOnlyList<Collection>>.Failure(loaded.ErrorCode!, loaded.ErrorMessage!);
        }

        LibraryId libraryId = LibraryId.Parse(loaded.Value.LibraryId);
        // Sidebar navigation consumes only collection ids, names and counts.
        Collection[] collections = (loaded.Value.Collections ?? [])
            .Select(collection => new Collection(CollectionId.Parse(collection.CollectionId), libraryId,
                collection.Name, collection.ItemCount, default, default))
            .ToArray();
        return Result<IReadOnlyList<Collection>>.Success(collections);
    }

    private async Task SavePinnedTagsAsync(IReadOnlyList<string> pinnedTags)
    {
        HostServices services = await _main.ServicesAsync();
        Result<LibraryMetadata> library = await services.Library.GetCurrentLibraryAsync();
        if (library.IsFailure)
        {
            return;
        }

        PinnedTagsAppSettings settings = new(pinnedTags.ToArray());
        await services.LibrarySettingCoordinator.SaveEnabledAsync(
            LibrarySettingKeys.PinnedTags,
            settings,
            _main.DeviceSettingsOwner.PresentedDeviceId,
            _ => Task.FromResult(SettingsSaveResult.Success));
    }

    private async Task ToggleTagPinAsync(TagListItemViewModel tag)
    {
        if (!CanUseLocalLibrary)
        {
            bool pinned = Sidebar.Tags.FirstOrDefault(item => item.Name == tag.Name)?.IsPinned ?? tag.IsPinned;
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.SetTagPinnedAsync(tag.Name, !pinned),
                "更新标签置顶失败", _main.LibraryGeneration);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        IReadOnlyList<string> pinnedTags = await LoadPinnedTagsAsync(services);
        List<string> next = new(pinnedTags);
        if (tag.IsPinned)
        {
            next.RemoveAll(name => string.Equals(name, tag.Name, StringComparison.Ordinal));
            tag.IsPinned = false;
        }
        else
        {
            if (!next.Contains(tag.Name, StringComparer.Ordinal))
            {
                next.Add(tag.Name);
            }

            tag.IsPinned = true;
        }

        await SavePinnedTagsAsync(next);
        Sidebar.ApplyPinnedOrder(next);
    }

    private async Task RemoveTagAsync(TagListItemViewModel tag)
    {
        if (tag.IsNoTagEntry)
        {
            return;
        }

        int generation = _main.LibraryGeneration;
        ConfirmDialogResult? result = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "移除标签",
                $"将从所有活动题录中移除标签“{tag.Name}”。",
                "移除",
                confirmDanger: true));
        if (result != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
        {
            return;
        }

        string name = tag.Name;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.DeleteTagAsync(name),
                "移除标签失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result deleteResult = await Task.Run(() => services.Tags.RemoveTagAsync(name));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!deleteResult.IsSuccess)
        {
            _main.ReportError($"移除标签失败：{deleteResult.ErrorMessage}");
        }
    }

    private async Task RenameTagAsync(TagListItemViewModel tag)
    {
        if (tag.IsNoTagEntry)
        {
            return;
        }

        int generation = _main.LibraryGeneration;
        string? input = await _main.Dialogs.ShowDialogAsync<string?>(
            new TagNamePromptDialogViewModel(
                "重命名标签",
                $"将标签“{tag.Name}”重命名为：",
                "重命名"));
        string? newName = TagNormalizer.Normalize(input);
        if (newName is null || generation != _main.LibraryGeneration)
        {
            return;
        }

        if (string.Equals(newName, tag.Name, StringComparison.Ordinal))
        {
            return;
        }

        bool targetExists = Sidebar.Tags.Any(t => !t.IsNoTagEntry &&
                                                  string.Equals(t.Name, newName, StringComparison.Ordinal));
        if (targetExists)
        {
            ConfirmDialogResult? confirm = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    "合并标签",
                    $"标签“{newName}”已存在。是否将“{tag.Name}”合并到“{newName}”？",
                    "合并",
                    confirmDanger: true));
            if (confirm != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
            {
                return;
            }
        }

        string name = tag.Name;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => targetExists
                    ? await cases.Taxonomy.MergeTagsAsync(name, newName)
                    : await cases.Taxonomy.RenameTagAsync(name, newName),
                "重命名标签失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result result = await Task.Run(() => services.Tags.RenameTagAsync(name, newName));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"重命名标签失败：{result.ErrorMessage}");
        }
    }

    private async Task MergeTagAsync(TagListItemViewModel tag)
    {
        if (tag.IsNoTagEntry)
        {
            return;
        }

        int generation = _main.LibraryGeneration;
        string? input = await _main.Dialogs.ShowDialogAsync<string?>(
            new TagNamePromptDialogViewModel(
                "合并标签",
                $"将标签“{tag.Name}”合并到：",
                "合并"));
        string? targetName = TagNormalizer.Normalize(input);
        if (targetName is null || string.Equals(targetName, tag.Name, StringComparison.Ordinal) ||
            generation != _main.LibraryGeneration)
        {
            return;
        }

        ConfirmDialogResult? confirm = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "合并标签",
                $"是否将标签“{tag.Name}”合并到“{targetName}”？",
                "合并",
                confirmDanger: true));
        if (confirm != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
        {
            return;
        }

        string name = tag.Name;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.MergeTagsAsync(name, targetName),
                "合并标签失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result result = await Task.Run(() => services.Tags.MergeTagsAsync(name, targetName));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"合并标签失败：{result.ErrorMessage}");
        }
    }

    /// <summary>
    /// Drops the selected library items onto a tag, adding that tag to each item.
    /// </summary>
    public async Task DropItemsOnTagAsync(IReadOnlyList<LibraryItemViewModel> items, string tagName)
    {
        if (!RequireLocalLibrary() || items.Count == 0)
        {
            return;
        }

        string? normalized = TagNormalizer.Normalize(tagName);
        if (normalized is null)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        ItemId[] itemIds = items.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        int generation = _main.LibraryGeneration;
        Result result = await Task.Run(() => services.Tags.AddTagsToItemsAsync(itemIds, [normalized]));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"添加标签失败：{result.ErrorMessage}");
        }
    }

    /// <summary>
    /// Merges the two selected library items after previewing the field choices. The dialog can
    /// swap which item is the source and which is the target.
    /// </summary>
    private async Task MergeSelectedItemsAsync()
    {
        if (SelectedItems.Count != 2 || !CanModifyLibraryItems)
        {
            return;
        }

        LibraryItemViewModel source = SelectedItems[0];
        LibraryItemViewModel target = SelectedItems[1];
        if (string.Equals(source.ItemId, target.ItemId, StringComparison.Ordinal))
        {
            return;
        }

        ItemId sourceId = ItemId.Parse(source.ItemId);
        ItemId targetId = ItemId.Parse(target.ItemId);
        int generation = _main.LibraryGeneration;
        if (!CanUseLocalLibrary)
        {
            await ConfirmRemoteMergeAsync(sourceId, source.Title, targetId, target.Title, generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<ItemMergePreview> previewResult =
            await Task.Run(() => services.MergeItems.BuildMergePreviewAsync(sourceId, targetId));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (previewResult.IsFailure)
        {
            _main.ReportError($"无法预览合并：{previewResult.ErrorMessage}");
            return;
        }

        ItemMergePreviewDialogViewModel dialog = new(
            previewResult.Value,
            async (swapSource, swapTarget, cancellationToken) =>
                await Task.Run(
                    () => services.MergeItems.BuildMergePreviewAsync(swapSource, swapTarget, cancellationToken),
                    cancellationToken));

        ItemMergeDialogResult? result = await _main.Dialogs.ShowDialogAsync<ItemMergeDialogResult?>(dialog);
        if (result != ItemMergeDialogResult.Merge || !_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        ItemId mergeSourceId = dialog.CurrentSourceItemId;
        ItemId mergeTargetId = dialog.CurrentTargetItemId;
        IReadOnlyList<MergeFieldChoice> choices = dialog.GetChoices();
        HashSet<ItemId> unsaved = new[] { mergeSourceId, mergeTargetId }.Where(_main.ItemHasUnsavedEdits).ToHashSet();
        Result mergeResult = await Task.Run(() =>
            services.MergeItems.MergeAsync(mergeSourceId, mergeTargetId, choices, unsaved.Contains));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!mergeResult.IsSuccess)
        {
            _main.ReportError($"合并失败：{mergeResult.ErrorMessage}");
        }
    }

    /// <summary>
    /// Drops the selected library items onto the "no tag" entry after confirmation,
    /// clearing every tag from those items.
    /// </summary>
    public async Task DropItemsOnNoTagAsync(IReadOnlyList<LibraryItemViewModel> items)
    {
        if (!RequireLocalLibrary() || items.Count == 0)
        {
            return;
        }

        ConfirmDialogResult? result = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "清空标签",
                $"将清空 {items.Count} 个题录的全部标签。",
                "清空",
                confirmDanger: true));
        if (result != ConfirmDialogResult.Confirm)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        ItemId[] itemIds = items.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        int generation = _main.LibraryGeneration;
        Result clearResult = await Task.Run(() => services.Tags.SetTagsAsync(itemIds, Array.Empty<string>()));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!clearResult.IsSuccess)
        {
            _main.ReportError($"清空标签失败：{clearResult.ErrorMessage}");
        }
    }

    /// <summary>
    /// Drops one tag onto another, merging the source tag into the target tag after confirmation.
    /// </summary>
    public async Task DropTagOnTagAsync(string sourceTag, string targetTag)
    {
        if (!RequireLocalLibrary())
        {
            return;
        }

        string? normalizedSource = TagNormalizer.Normalize(sourceTag);
        string? normalizedTarget = TagNormalizer.Normalize(targetTag);
        if (normalizedSource is null || normalizedTarget is null ||
            string.Equals(normalizedSource, normalizedTarget, StringComparison.Ordinal))
        {
            return;
        }

        ConfirmDialogResult? result = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "合并标签",
                $"是否将标签“{normalizedSource}”合并到“{normalizedTarget}”？",
                "合并",
                confirmDanger: true));
        if (result != ConfirmDialogResult.Confirm)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        Result mergeResult = await Task.Run(() => services.Tags.MergeTagsAsync(normalizedSource, normalizedTarget));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!mergeResult.IsSuccess)
        {
            _main.ReportError($"合并标签失败：{mergeResult.ErrorMessage}");
        }
    }

    private async Task RefreshItemsFromFilterSelectionAsync(CancellationToken cancellationToken)
    {
        Raise(nameof(CanModifyLibraryItems));
        Raise(nameof(HasSelectedCollectionFilter));
        Raise(nameof(SelectedCollectionFilterName));
        await RefreshItemsCoreAsync(cancellationToken, false);
    }

    private async Task CreateCollectionAsync()
    {
        int generation = _main.LibraryGeneration;
        string? name = await _main.Dialogs.ShowDialogAsync<string?>(
            new TagNamePromptDialogViewModel(
                "新建集合",
                "集合名称：",
                "创建"));
        if (string.IsNullOrWhiteSpace(name) || generation != _main.LibraryGeneration)
        {
            return;
        }

        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.CreateCollectionAsync(name),
                "创建集合失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<Collection> result = await Task.Run(() => services.Collections.CreateCollectionAsync(name));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (result.IsFailure)
        {
            _main.ReportError($"创建集合失败：{result.ErrorMessage}");
            return;
        }

        await RefreshItemsAsync();
    }

    private async Task RenameCollectionAsync(CollectionListItemViewModel collection)
    {
        int generation = _main.LibraryGeneration;
        string? name = await _main.Dialogs.ShowDialogAsync<string?>(
            new TagNamePromptDialogViewModel(
                "重命名集合",
                $"将集合“{collection.Name}”重命名为：",
                "重命名"));
        if (string.IsNullOrWhiteSpace(name) || generation != _main.LibraryGeneration)
        {
            return;
        }

        CollectionId collectionId = collection.CollectionId;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.RenameCollectionAsync(collectionId, name),
                "重命名集合失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<Collection> result =
            await Task.Run(() => services.Collections.RenameCollectionAsync(collectionId, name));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (result.IsFailure)
        {
            _main.ReportError($"重命名集合失败：{result.ErrorMessage}");
            return;
        }

        await RefreshItemsAsync();
    }

    private async Task DissolveCollectionAsync(CollectionListItemViewModel collection)
    {
        int generation = _main.LibraryGeneration;
        ConfirmDialogResult? confirm = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "解散集合",
                $"将解散集合“{collection.Name}”。集合中的题录不会被删除。",
                "解散",
                confirmDanger: true));
        if (confirm != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
        {
            return;
        }

        CollectionId collectionId = collection.CollectionId;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.DissolveCollectionAsync(collectionId),
                "解散集合失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result result = await Task.Run(() => services.Collections.DissolveCollectionAsync(collectionId));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"解散集合失败：{result.ErrorMessage}");
            return;
        }

        if (Sidebar.SelectedCollection?.CollectionId == collection.CollectionId)
        {
            Sidebar.ClearCollectionSelection();
        }

        await RefreshItemsAsync();
    }

    private Task AddSelectedItemsToCollectionAsync(CollectionId collectionId)
    {
        LibraryItemViewModel[] items = SelectedItems.Count > 0
            ? SelectedItems.ToArray()
            : SelectedItem is null
                ? []
                : [SelectedItem];
        return DropItemsOnCollectionAsync(items, collectionId);
    }

    private async Task RemoveSelectedItemsFromCurrentCollectionAsync()
    {
        if (Sidebar.SelectedCollection is not { } collection || SelectedItems.Count == 0)
        {
            return;
        }

        ItemId[] itemIds = SelectedItems.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        int generation = _main.LibraryGeneration;
        CollectionId collectionId = collection.CollectionId;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(
                async cases => await cases.Taxonomy.RemoveItemsFromCollectionAsync(collectionId, itemIds),
                "从集合移除失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result result = await Task.Run(() => services.Collections.RemoveItemsAsync(collectionId, itemIds));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"从集合移除失败：{result.ErrorMessage}");
            return;
        }

        await RefreshItemsAsync();
    }

    /// <summary>Drops library items onto a collection, adding each item as a member.</summary>
    public async Task DropItemsOnCollectionAsync(IReadOnlyList<LibraryItemViewModel> items,
        CollectionId collectionId)
    {
        if (items.Count == 0)
        {
            return;
        }

        ItemId[] itemIds = items.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        int generation = _main.LibraryGeneration;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(
                async cases => await cases.Taxonomy.AddItemsToCollectionAsync(collectionId, itemIds),
                "添加到集合失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result result = await Task.Run(() => services.Collections.AddItemsAsync(collectionId, itemIds));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"添加到集合失败：{result.ErrorMessage}");
            return;
        }

        await RefreshItemsAsync();
    }

    private async Task<bool> RunRemoteMutationAsync(Func<ILibraryUseCases, Task<IOperationOutcome>> operation,
        string failureMessage, int generation)
    {
        if (CanUseLocalLibrary || generation != _main.LibraryGeneration)
        {
            return false;
        }

        ILibraryUseCases useCases = await _main.UseCasesAsync();
        if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
        {
            return false;
        }

        IOperationOutcome result = await operation(useCases);
        if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"{failureMessage}：{result.ErrorMessage}");
            return false;
        }

        await RefreshItemsAsync();
        return _main.IsCurrentSnapshotUseCases(useCases, generation);
    }

    /// <summary>
    /// Detects duplicate library items and lets the user process or skip each pair.
    /// </summary>
    public async Task DetectDuplicatesAsync()
    {
        if (!CanUseLocalLibrary)
        {
            await DetectRemoteDuplicatesAsync();
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        (IReadOnlyList<DuplicateItemPair> pairs, Dictionary<ItemId, string> titles) = await Task.Run(async () =>
        {
            IReadOnlyList<DuplicateItemPair> found = await services.DuplicateItemDetection.FindDuplicatesAsync();
            ItemId[] ids = found.SelectMany(pair => new[] { pair.ItemIdA, pair.ItemIdB }).Distinct().ToArray();
            Result<IReadOnlyList<LibraryItemRow>> rows = await services.LibraryItems.GetRowsByIdsAsync(ids);
            Dictionary<ItemId, string> names = rows.IsSuccess
                ? rows.Value.ToDictionary(row => row.ItemId, row => row.Title)
                : new Dictionary<ItemId, string>();
            foreach (ItemId id in ids)
            {
                names.TryAdd(id, id.ToString());
            }

            return (found, names);
        });
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        await ShowDuplicateItemsAsync(pairs, titles, pair => ProcessDuplicatePairAsync(services, pair));
    }

    private async Task DetectRemoteDuplicatesAsync()
    {
        int generation = _main.LibraryGeneration;
        ILibraryUseCases useCases = await _main.UseCasesAsync();
        Result<LibraryDuplicateDetectionResult> result = await useCases.ItemLifecycle.DetectDuplicatesAsync();
        if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (result.IsFailure)
        {
            _main.ReportError($"检测重复题录失败：{result.ErrorMessage}");
            return;
        }

        Dictionary<ItemId, string> titles = new();
        List<DuplicateItemPair> pairs = new();
        foreach (LibraryDuplicatePair pair in result.Value.Pairs)
        {
            titles[pair.FirstItemId] = pair.FirstTitle;
            titles[pair.SecondItemId] = pair.SecondTitle;
            DuplicateItemReason[] reasons = pair.Reason.Split(',', StringSplitOptions.TrimEntries)
                .SelectMany(reason => Enum.TryParse(reason, out DuplicateItemReason match)
                    ? new[] { match }
                    : Array.Empty<DuplicateItemReason>()).ToArray();
            pairs.Add(new DuplicateItemPair(pair.FirstItemId, pair.SecondItemId, reasons, pair.SecondItemId));
        }

        await ShowDuplicateItemsAsync(pairs, titles, pair => ConfirmRemoteMergeAsync(
            pair.ItemIdA, titles[pair.ItemIdA], pair.ItemIdB, titles[pair.ItemIdB], generation));
    }

    private async Task ShowDuplicateItemsAsync(IReadOnlyList<DuplicateItemPair> pairs,
        IReadOnlyDictionary<ItemId, string> titles, Func<DuplicateItemPair, Task<bool>> processPairAsync)
    {
        if (pairs.Count == 0)
        {
            await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    "检测重复题录",
                    "未检测到重复题录。",
                    "确定"));
            return;
        }

        DuplicateItemsDialogViewModel dialog = new(pairs, titles, processPairAsync);
        await _main.Dialogs.ShowDialogAsync<DuplicateItemsDialogResult>(dialog);
    }

    private async Task<bool> ConfirmRemoteMergeAsync(ItemId sourceId, string sourceTitle, ItemId targetId,
        string targetTitle, int generation)
    {
        if (generation != _main.LibraryGeneration)
        {
            return false;
        }

        while (true)
        {
            ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel("合并题录",
                    $"将“{sourceTitle}”合并到“{targetTitle}”。字段冲突时保留目标题录的值。",
                    "合并", "交换合并方向", true, false));
            if (generation != _main.LibraryGeneration)
            {
                return false;
            }

            if (choice == ConfirmDialogResult.Confirm)
            {
                break;
            }

            if (choice != ConfirmDialogResult.Discard)
            {
                return false;
            }

            (sourceId, targetId) = (targetId, sourceId);
            (sourceTitle, targetTitle) = (targetTitle, sourceTitle);
        }

        if (_main.ItemHasUnsavedEdits(sourceId) || _main.ItemHasUnsavedEdits(targetId))
        {
            _main.ReportError("请先处理待合并题录中未保存的编辑。");
            return false;
        }

        ItemId survivor = targetId;
        ItemId source = sourceId;
        bool merged = await RunRemoteMutationAsync(
            async cases => await cases.ItemLifecycle.MergeItemsAsync(survivor, [source]), "合并失败", generation);
        if (merged)
        {
            await _main.RefreshOpenItemEditorsAsync([source, survivor], null);
        }

        return merged;
    }

    private async Task<bool> ProcessDuplicatePairAsync(HostServices services, DuplicateItemPair pair)
    {
        int generation = _main.LibraryGeneration;
        ItemId sourceId = pair.ItemIdA == pair.DefaultTargetItemId ? pair.ItemIdB : pair.ItemIdA;
        ItemId targetId = pair.DefaultTargetItemId;

        Result<ItemMergePreview> preview =
            await Task.Run(() => services.MergeItems.BuildMergePreviewAsync(sourceId, targetId));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return false;
        }

        if (preview.IsFailure)
        {
            _main.ReportError($"无法预览合并：{preview.ErrorMessage}");
            return false;
        }

        ItemMergePreviewDialogViewModel dialog = new(
            preview.Value,
            async (swapSource, swapTarget, cancellationToken) =>
                await Task.Run(
                    () => services.MergeItems.BuildMergePreviewAsync(swapSource, swapTarget, cancellationToken),
                    cancellationToken));

        ItemMergeDialogResult? result = await _main.Dialogs.ShowDialogAsync<ItemMergeDialogResult?>(dialog);
        if (result != ItemMergeDialogResult.Merge || !_main.IsCurrentLibraryContext(services, generation))
        {
            return false;
        }

        ItemId mergeSourceId = dialog.CurrentSourceItemId;
        ItemId mergeTargetId = dialog.CurrentTargetItemId;
        IReadOnlyList<MergeFieldChoice> choices = dialog.GetChoices();
        HashSet<ItemId> unsaved = new[] { mergeSourceId, mergeTargetId }.Where(_main.ItemHasUnsavedEdits).ToHashSet();
        Result mergeResult = await Task.Run(() =>
            services.MergeItems.MergeAsync(mergeSourceId, mergeTargetId, choices, unsaved.Contains));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return false;
        }

        if (!mergeResult.IsSuccess)
        {
            _main.ReportError($"合并失败：{mergeResult.ErrorMessage}");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Applies a host commit notification by fetching only the changed rows and updating the
    /// collection by stable primary key. Never clears and reloads the whole Library, and never
    /// runs a long database query synchronously on the UI dispatcher.
    /// </summary>
    public Task ApplyChangeSetAsync(IReadOnlyCollection<ItemId> itemIds)
    {
        return ApplyChangeSetAsync(itemIds, CancellationToken.None);
    }

    public async Task ApplyChangeSetAsync(IReadOnlyCollection<ItemId> itemIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (itemIds.Count == 0)
        {
            return;
        }

        bool hasActiveFilter = _metadataSearch is not null || Sidebar.HasSelectedCollection ||
                               Sidebar.IsNoTagSelected ||
                               Sidebar.GetSelectedTagNames().Count > 0;
        if (!CanUseLocalLibrary || Sidebar.SelectedScope == LibrarySidebarScope.Trash || hasActiveFilter)
        {
            // Incremental row lookup returns active items by ID without applying the current
            // current filters. Re-run the filtered query to keep membership correct after edits and imports.
            await DispatcherTasks.RunAsync(() => RefreshItemsCoreAsync(cancellationToken), cancellationToken);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<IReadOnlyList<LibraryItemRow>> rowsResult =
            await Task.Run(() => services.LibraryItems.GetRowsByIdsAsync(itemIds, cancellationToken),
                cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (rowsResult.IsFailure)
        {
            await DispatcherTasks.RunAsync(() => RefreshItemsCoreAsync(cancellationToken), cancellationToken);
            return;
        }

        await DispatcherTasks.RunAsync(() =>
        {
            ApplyRows(rowsResult.Value, itemIds);
            return Task.CompletedTask;
        }, cancellationToken);
    }

    private void ApplyRows(IReadOnlyList<LibraryItemRow> rows, IReadOnlyCollection<ItemId>? removedItemIds = null)
    {
        Dictionary<string, int> indexByItemId = new(StringComparer.Ordinal);
        for (int index = 0; index < Items.Count; index++)
        {
            indexByItemId[Items[index].ItemId] = index;
        }

        bool selectedChanged = false;
        bool selectedItemRemoved = false;
        string? selectedItemId = SelectedItem?.ItemId;
        foreach (LibraryItemRow row in rows)
        {
            string key = row.ItemId.ToString();
            if (indexByItemId.TryGetValue(key, out int existingIndex))
            {
                Items[existingIndex].ApplyRow(row);
            }
            else
            {
                InsertItemByCurrentOrder(CreateItemViewModel(row));
            }

            if (selectedItemId is not null &&
                string.Equals(selectedItemId, key, StringComparison.OrdinalIgnoreCase))
            {
                selectedChanged = true;
            }
        }

        if (removedItemIds is not null)
        {
            HashSet<string> returnedIds = rows.Select(row => row.ItemId.ToString())
                .ToHashSet(StringComparer.Ordinal);
            HashSet<string> removedIds = removedItemIds.Select(id => id.ToString())
                .Where(id => !returnedIds.Contains(id))
                .ToHashSet(StringComparer.Ordinal);
            for (int index = Items.Count - 1; index >= 0; index--)
            {
                if (!removedIds.Contains(Items[index].ItemId))
                {
                    continue;
                }

                if (selectedItemId is not null &&
                    string.Equals(selectedItemId, Items[index].ItemId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedChanged = true;
                    selectedItemRemoved = true;
                }

                Items.RemoveAt(index);
            }
        }

        if (selectedItemRemoved && SelectedItem is not null)
        {
            // The selected row was deleted or merged away: drop it from the batch selection and
            // clear the inspector instead of reloading it for an id that no longer resolves.
            // The batch-selection derived properties update through the CollectionChanged pipeline.
            SelectedItems.Remove(SelectedItem);
            SelectedItem = null;
        }
        else if (SelectedItem is not null &&
                 removedItemIds is not null &&
                 removedItemIds.Any(id => string.Equals(id.ToString(), SelectedItem.ItemId, StringComparison.Ordinal)))
        {
            _ = Inspector.LoadAsync(ParseItemIdOrNull(SelectedItem.ItemId));
        }

        if (selectedChanged)
        {
            Raise(nameof(InspectorTitle));
            Raise(nameof(InspectorStatus));
            Raise(nameof(InspectorPath));
        }
    }

    /// <summary>
    /// Routes the complete host notification to its affected item rows. Both item and document
    /// changes are projected by stable IDs; no full Library refresh is needed after a commit.
    /// </summary>
    public Task ApplyChangeSetAsync(LibraryChangeSet changeSet)
    {
        return ApplyChangeSetAsync(changeSet, CancellationToken.None);
    }

    public async Task ApplyChangeSetAsync(LibraryChangeSet changeSet, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanUseLocalLibrary)
        {
            await DispatcherTasks.RunAsync(() => RefreshItemsCoreAsync(cancellationToken), cancellationToken);
            return;
        }

        bool hasTagFilter = Sidebar.IsNoTagSelected || Sidebar.GetSelectedTagNames().Count > 0;
        if (!hasTagFilter)
        {
            await ApplyChangeSetAsync(changeSet.ItemIds, cancellationToken);
            await ApplyDocumentChangeSetAsync(changeSet.DocumentInstanceIds, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (changeSet.ItemIds.Count > 0 || changeSet.DocumentInstanceIds.Count > 0 || changeSet.TagCatalogChanged)
        {
            // An active tag filter is reconciled from one refreshed cache snapshot below. Avoid
            // first projecting unfiltered rows by ID, which would expose a transient invalid grid
            // state between the incremental update and the tag-membership pass. The reconcile is
            // latest-wins: it runs on the pipeline registered in the constructor.
            _tagReconcileRequests.OnNext(Unit.Default);
        }

        // Collection counts follow item lifecycle and membership changes; the catalog itself
        // changes when a Collection is created, renamed, or dissolved. Reload it reactively so
        // the sidebar and an active collection filter never observe a stale catalog.
        if (changeSet.CollectionIds.Count > 0)
        {
            _collectionReconcileRequests.OnNext(Unit.Default);
        }
    }

    /// <summary>
    /// Resolves the owning items of the given document instances and refreshes only those rows by
    /// stable primary key, so a terminal OCR event updates just the affected row instead of
    /// clearing and rebuilding the whole Library.
    /// </summary>
    public Task ApplyDocumentChangeSetAsync(IReadOnlyCollection<DocumentInstanceId> documentInstanceIds)
    {
        return ApplyDocumentChangeSetAsync(documentInstanceIds, CancellationToken.None);
    }

    public async Task ApplyDocumentChangeSetAsync(IReadOnlyCollection<DocumentInstanceId> documentInstanceIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (documentInstanceIds.Count == 0)
        {
            return;
        }

        if (!CanUseLocalLibrary)
        {
            await DispatcherTasks.RunAsync(() => RefreshItemsCoreAsync(cancellationToken), cancellationToken);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<IReadOnlyList<ItemId>> itemIds = await Task.Run(() =>
                services.LibraryItems.GetItemIdsByDocumentInstanceIdsAsync(documentInstanceIds, cancellationToken),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (itemIds.IsSuccess)
        {
            await ApplyChangeSetAsync(itemIds.Value, cancellationToken);
        }
    }

    /// <summary>
    /// Reloads the sidebar tag list after a committed changeset and re-evaluates the active tag
    /// filter so the grid follows tag edits published by write services (add/remove/rename/merge).
    /// Pin state and selection survive the reload; a selected tag that no longer exists is dropped
    /// by <see cref="LibrarySidebarViewModel.LoadTags"/>, and the filter re-run then reflects
    /// the surviving selection. The pipeline discards stale runs when commits arrive faster than
    /// the reload completes by cancelling the superseded run's token.
    /// </summary>
    private async Task ReconcileTagsAfterCommittedChangeAsync(CancellationToken cancellationToken)
    {
        if (!CanUseLocalLibrary || Sidebar.SelectedScope == LibrarySidebarScope.Trash)
        {
            // The trash path routes through RefreshItemsAsync, which already reloads tags.
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<IReadOnlyList<TagInfo>> tags = await Task.Run(
            () => services.Tags.ListTagsAsync(cancellationToken), cancellationToken);
        Result<int> untaggedCount = await Task.Run(
            () => services.LibraryItems.CountUntaggedItemsAsync(cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (tags.IsFailure || untaggedCount.IsFailure)
        {
            return;
        }

        IReadOnlyList<string> pinnedTags = await Task.Run(() => LoadPinnedTagsAsync(services), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        bool filterWasActive = Sidebar.IsNoTagSelected || Sidebar.GetSelectedTagNames().Count > 0;
        Sidebar.LoadTags(tags.Value, untaggedCount.Value, pinnedTags);
        Sidebar.ApplyPinnedOrder(pinnedTags);
        cancellationToken.ThrowIfCancellationRequested();

        // Re-run the filter whenever it was or still is active: item tag membership may have
        // changed even though the sidebar selection did not.
        if (filterWasActive || Sidebar.IsNoTagSelected || Sidebar.GetSelectedTagNames().Count > 0)
        {
            await ApplyTagFilterMembershipAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Reloads the sidebar collection catalog after a committed change so names, membership
    /// counts, and the active collection filter follow writes published by any host surface. The
    /// pipeline discards stale runs by cancelling the superseded run's token; the active filter
    /// re-runs only when a collection is selected or the selected collection disappeared.
    /// </summary>
    private async Task ReconcileCollectionsAfterCommittedChangeAsync(CancellationToken cancellationToken)
    {
        if (!CanUseLocalLibrary || Sidebar.SelectedScope == LibrarySidebarScope.Trash)
        {
            return;
        }

        ILibraryUseCases useCases = await _main.UseCasesAsync();
        Result<IReadOnlyList<Collection>> collections =
            await LoadCollectionCatalogAsync(useCases, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (collections.IsFailure)
        {
            return;
        }

        CollectionId? previousSelection = Sidebar.SelectedCollection?.CollectionId;
        await DispatcherTasks.RunAsync(() =>
        {
            Sidebar.LoadCollections(collections.Value);
            return Task.CompletedTask;
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        CollectionId? currentSelection = Sidebar.SelectedCollection?.CollectionId;
        if (previousSelection != currentSelection || currentSelection is not null)
        {
            // The filter selection changed or an active collection's membership may have changed.
            await RefreshItemsCoreAsync(cancellationToken, false);
        }
    }

    /// <summary>
    /// Re-runs the active tag filter through the same keyset-paged first-screen path. This keeps a
    /// committed tag change from expanding the grid back to the cache's complete row snapshot.
    /// </summary>
    private async Task ApplyTagFilterMembershipAsync(CancellationToken cancellationToken)
    {
        await RefreshItemsCoreAsync(cancellationToken, false);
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
            EditMetadataForItemAsync,
            ViewPdfForItemAsync,
            createdAt: row.CreatedAt,
            primaryDocumentOcrIndexState: row.PrimaryDocumentOcrIndexState,
            hasOcrText: row.HasOcrText);
    }

    /// <summary>
    /// Creates a row from the path-free catalog page (issue #84). The file columns stay empty
    /// here on purpose: the device-local lookup fills them only for rows that are actually
    /// being displayed with the File column visible, selected, or acted on.
    /// </summary>
    private LibraryItemViewModel CreateItemViewModel(LibraryCatalogItem item)
    {
        return new LibraryItemViewModel(
            item.ItemId.ToString(),
            item.Title,
            item.ItemType,
            item.Authors,
            item.Year ?? "",
            item.PublicationTitle ?? "",
            item.Publisher,
            item.DocumentInstanceId?.ToString(),
            null,
            "",
            "",
            item.PageCount,
            item.SearchUnitCount,
            item.IndexStatus,
            RunOcrForItemAsync,
            EditMetadataForItemAsync,
            ViewPdfForItemAsync,
            createdAt: item.CreatedAt,
            primaryDocumentOcrIndexState: item.PrimaryDocumentOcrIndexState,
            hasOcrText: item.HasOcrText);
    }

    private void InsertItemByCreatedAt(LibraryItemViewModel item)
    {
        int insertAt = Items.Count;
        for (int index = 0; index < Items.Count; index++)
        {
            // created_at is stored as ISO-8601 UTC ("O"), so ordinal comparison matches time order.
            if (string.CompareOrdinal(Items[index].CreatedAt, item.CreatedAt) < 0)
            {
                insertAt = index;
                break;
            }
        }

        Items.Insert(insertAt, item);
    }

    public async Task<LibraryItemViewModel?> ResolveDocumentItemAsync(string documentInstanceId)
    {
        if (!CanUseLocalLibrary)
        {
            return await ResolveRemoteDocumentItemAsync(documentInstanceId);
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        DocumentInstanceId documentId = DocumentInstanceId.Parse(documentInstanceId);
        Result<DocumentNavigationRow?> result =
            await Task.Run(() => services.LibraryItems.GetDocumentNavigationAsync(documentId));
        if (!_main.IsCurrentLibraryContext(services, generation) || result.IsFailure || result.Value is null)
        {
            return null;
        }

        DocumentNavigationRow row = result.Value;

        LibraryItemViewModel? item = Items.FirstOrDefault(candidate =>
            string.Equals(candidate.ItemId, row.ItemId.ToString(), StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            Result<IReadOnlyList<LibraryItemRow>> resolved =
                await Task.Run(() => services.LibraryItems.GetRowsByIdsAsync([row.ItemId]));
            if (!_main.IsCurrentLibraryContext(services, generation) || resolved.IsFailure || resolved.Value.Count == 0)
            {
                return null;
            }

            // Navigation can target an older item outside the loaded paging window. Do not insert
            // that row into Items and corrupt its cursor/loaded-count invariants.
            item = CreateItemViewModel(resolved.Value[0]);
        }

        if (string.Equals(item.DocumentInstanceId, row.DocumentInstanceId.ToString(),
                StringComparison.OrdinalIgnoreCase))
        {
            return item;
        }

        return new LibraryItemViewModel(
            item.ItemId,
            item.Title,
            item.ItemType,
            item.Authors,
            item.Year,
            item.PublicationTitle,
            item.Publisher,
            row.DocumentInstanceId.ToString(),
            row.FileAssetId,
            row.FileName,
            row.SourcePath,
            row.PageCount,
            row.SearchUnitCount,
            row.IndexStatus,
            RunOcrForItemAsync,
            EditMetadataForItemAsync,
            ViewPdfForItemAsync);
    }

    private async Task<LibraryItemViewModel?> ResolveRemoteDocumentItemAsync(string documentInstanceId)
    {
        if (!_main.CanOpenDocument)
        {
            return null;
        }

        LibraryItemViewModel? visibleItem = Items.FirstOrDefault(item =>
            string.Equals(item.DocumentInstanceId, documentInstanceId, StringComparison.OrdinalIgnoreCase));
        if (visibleItem is not null)
        {
            return visibleItem;
        }

        // Search results and virtual links can target documents outside the current catalog page.
        int generation = _main.LibraryGeneration;
        ILibraryUseCases useCases = await _main.UseCasesAsync();
        if (!LibraryDataDelivery.DocumentPageRead(useCases))
        {
            return null;
        }

        DocumentInstanceId documentId = DocumentInstanceId.Parse(documentInstanceId);
        Result<DocumentPageNavigation> result = await useCases.DocumentPageRead.GetPagesAsync(documentId);
        if (!_main.IsCurrentSnapshotUseCases(useCases, generation) || result.IsFailure ||
            result.Value.ItemId is not { } itemId)
        {
            return null;
        }

        return new LibraryItemViewModel(itemId.ToString(), result.Value.Title ?? "", "", "", "", "", null,
            documentInstanceId, null, "", "", result.Value.Pages.Count, 0, "not_indexed",
            RunOcrForItemAsync, EditMetadataForItemAsync, ViewPdfForItemAsync);
    }

    private Task RefreshItemsOnUiThreadAsync()
    {
        return DispatcherTasks.RunAsync(RefreshItemsAsync);
    }

    public Task RunOcrForItemAsync(LibraryItemViewModel item)
    {
        SelectedItem = item;
        return RunOcrForItemsAsync([item], OcrQueuePriority.UserStartedDocument, "OCR");
    }

    public Task RunOcrBatchAsync(IReadOnlyList<LibraryItemViewModel> items)
    {
        return RunOcrForItemsAsync(items, OcrQueuePriority.BatchCollection, "所选题录 OCR");
    }

    private async Task RunQuickFillOcrAsync()
    {
        IReadOnlyList<LibraryItemViewModel> candidates = SelectQuickFillOcrCandidates(Items);
        if (candidates.Count == 0)
        {
            _main.Report("当前筛选结果中没有可快速补全 OCR 的文献。");
            return;
        }

        // The candidate filter is path-free; the batch gate resolves the local documents, so
        // quick fill only offers rows that actually have a usable local file.
        if (await ResolveActionFileLocationsAsync(candidates) is null)
        {
            return;
        }

        List<LibraryItemViewModel> withLocalFile = candidates
            .Where(item => !string.IsNullOrWhiteSpace(item.SourcePath))
            .ToList();
        if (withLocalFile.Count == 0)
        {
            _main.Report("当前筛选结果中没有可快速补全 OCR 的文献。");
            return;
        }

        await RunOcrForItemsAsync(withLocalFile, OcrQueuePriority.BatchCollection, "快速补全 OCR");
    }

    /// <summary>
    /// OCR-eligible loaded rows: path-free by design (issue #84) — a document id is enough to
    /// try; the local document source is resolved by the action that actually enqueues.
    /// </summary>
    internal static IReadOnlyList<LibraryItemViewModel> SelectQuickFillOcrCandidates(
        IEnumerable<LibraryItemViewModel> items)
    {
        return items.Where(static item =>
                !item.HasOcrText &&
                item.OcrIndexState != PrimaryDocumentOcrIndexState.OcrRunning &&
                !string.IsNullOrWhiteSpace(item.DocumentInstanceId))
            .ToArray();
    }

    private async Task RunOcrForItemsAsync(IReadOnlyList<LibraryItemViewModel> items, string priority, string operation)
    {
        if (!RequireLocalLibrary())
        {
            return;
        }

        if (items.Count == 0)
        {
            _main.Report("请先选择题录。");
            return;
        }

        IsBusy = true;
        Raise(nameof(InspectorStatus));
        LibraryItemViewModel[] selected = items.ToArray();
        string minerUToken = MinerUToken;
        try
        {
            // The catalog rows are path-free: an explicit OCR action resolves the device-local
            // document sources for exactly the rows it enqueues before building the batch.
            if (await ResolveActionFileLocationsAsync(selected) is null)
            {
                return;
            }

            OcrEnqueueItem[] enqueueItems = selected
                .Select(item => new OcrEnqueueItem(item.Title, item.DocumentInstanceId, item.SourcePath, item.ItemId))
                .ToArray();
            ILibraryUseCases useCases = await _main.UseCasesAsync();
            int generation = _main.LibraryGeneration;
            LibraryImportOrchestrator orchestrator = await _main.ImportOrchestratorAsync();
            // Issue #43: the per-library document-scope preset choice wins; without one the
            // Library-owning Host ensures the implicit default from its own engine configuration.
            // Stored ids are validated library-safely, so a preset UUID from another library
            // errors instead of enqueueing silently. The use-case entry owns its worker boundary;
            // results are applied below on the UI context.
            Result<OcrPresetId> preset = await useCases.OcrPresets.ResolvePresetForScopeAsync(
                MainWindowViewModel.LibraryOcrPresetScope(OcrScope.Document));
            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (preset.IsFailure)
            {
                _main.ReportError($"OCR preset 不可用：{preset.ErrorMessage}");
                return;
            }

            Result<OcrEnqueueSummary> result =
                await Task.Run(() => orchestrator.EnqueueOcrForItemsAsync(
                    enqueueItems,
                    preset.Value,
                    priority,
                    minerUToken,
                    CancellationToken.None));
            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                if (result.ErrorCode == LibraryImportOrchestrator.MinerUTokenRequiredErrorCode)
                {
                    await _main.OpenSettingsAsync("ocr_components",
                        "运行 OCR 前需要 MinerU API token。请先在设置中完成配置。");
                    _main.Report("运行 OCR 前需要 MinerU API token。请先在设置中完成配置。");
                    return;
                }

                _main.ReportError(result.ErrorMessage ?? "未知错误");
                return;
            }

            OcrEnqueueSummary summary = result.Value;
            Dictionary<string, OcrEnqueueFailure> failures = summary.Failures
                .Where(failure => failure.ItemId is not null).DistinctBy(failure => failure.ItemId)
                .ToDictionary(failure => failure.ItemId!, StringComparer.Ordinal);
            foreach (LibraryItemViewModel item in selected)
            {
                if (failures.TryGetValue(item.ItemId, out OcrEnqueueFailure? failure))
                {
                    _main.ReportError($"{item.Title} OCR 入队失败：{failure.Message}");
                }
                else if (string.IsNullOrWhiteSpace(item.DocumentInstanceId) ||
                         string.IsNullOrWhiteSpace(item.SourcePath))
                {
                    item.ApplyPrimaryDocumentOcrIndexState(
                        PrimaryDocumentOcrIndexState.Resolve(false, null, null, false, false));
                }
                else
                {
                    item.ApplyPrimaryDocumentOcrIndexState(
                        PrimaryDocumentOcrIndexState.Resolve(true, "running", null, false, false));
                }
            }

            string text = $"{operation}：成功入队 {summary.Succeeded}，失败 {summary.Failed}，无可用文档源 {summary.Skipped}。";
            if (summary.Failed > 0)
            {
                _main.ReportError(text);
            }
            else
            {
                _main.Report(text);
            }

            Raise(nameof(InspectorStatus));
            _main.OcrQueue.ObserveQueue(useCases.OcrQueue);
            await _main.OcrQueue.RefreshAsync();
        }
        finally
        {
            IsBusy = false;
            Raise(nameof(InspectorStatus));
        }
    }

    private async Task LookupMetadataBatchAsync()
    {
        if (IsMetadataBatchBusy || SelectedItems.Count == 0 || !CanModifyLibraryItems)
        {
            return;
        }

        ItemId[] itemIds = SelectedItems.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        if (!CanUseLocalLibrary)
        {
            await LookupRemoteMetadataBatchAsync(itemIds);
            return;
        }

        CancellationTokenSource cancellation = new();
        _metadataBatchCancellation = cancellation;
        IsMetadataBatchBusy = true;
        MetadataBatchProgress = 0;
        MetadataBatchStatus = $"正在获取 0/{itemIds.Length} 个题录的元数据...";
        MetadataLookupProgressInfo latest = new(0, itemIds.Length, 0, 0, null);
        HostServices services = await _main.ServicesAsync();
        int libraryGeneration = _main.LibraryGeneration;
        try
        {
            MetadataLookupOutcome outcome = await MetadataLookupUiBridge.LookupBatchAsync(
                services,
                itemIds,
                progress =>
                {
                    if (_cancelMetadataBatchForLibrarySwitch ||
                        !_main.IsCurrentLibraryContext(services, libraryGeneration))
                    {
                        return;
                    }

                    latest = progress;
                    MetadataBatchProgress = progress.Total <= 0 ? 0 : 100d * progress.Completed / progress.Total;
                    MetadataBatchStatus =
                        $"正在获取 {progress.Completed}/{Math.Max(progress.Total, itemIds.Length)} 个题录的元数据...";
                },
                cancellation.Token);

            if (_cancelMetadataBatchForLibrarySwitch || !_main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            await RefreshItemsOnUiThreadAsync();
            await _main.RefreshOpenItemEditorsAsync(itemIds);
            int failed = Math.Max(latest.Failed, outcome.FailedCount);
            int succeeded = Math.Max(latest.Succeeded, outcome.SucceededCount);
            if (!outcome.IsSuccess && failed == 0)
            {
                failed = itemIds.Length - succeeded;
            }

            MetadataBatchProgress = 100;
            MetadataBatchStatus = failed > 0
                ? $"批量获取完成：成功 {succeeded} 个，失败 {failed} 个。{outcome.Message}"
                : $"批量获取完成：成功 {Math.Max(succeeded, itemIds.Length)} 个。";
            if (failed > 0)
            {
                _main.ReportError(MetadataBatchStatus);
            }
            else
            {
                _main.Report(MetadataBatchStatus);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_cancelMetadataBatchForLibrarySwitch && _main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                await RefreshItemsOnUiThreadAsync();
                await _main.RefreshOpenItemEditorsAsync(itemIds);
                MetadataBatchStatus = $"批量获取已取消：已处理 {latest.Completed}/{itemIds.Length} 个。";
                _main.Report(MetadataBatchStatus);
            }
        }
        catch (Exception exception)
        {
            if (!_cancelMetadataBatchForLibrarySwitch && _main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                MetadataBatchStatus = $"批量获取失败：{exception.Message}";
                _main.ReportError(MetadataBatchStatus);
            }
        }
        finally
        {
            if (ReferenceEquals(_metadataBatchCancellation, cancellation))
            {
                _metadataBatchCancellation = null;
                IsMetadataBatchBusy = false;
                _cancelMetadataBatchForLibrarySwitch = false;
            }

            cancellation.Dispose();
        }
    }

    private void CancelMetadataBatchForLibrarySwitch()
    {
        if (_metadataBatchCancellation is null)
        {
            return;
        }

        // The completion path must not refresh the grid or editors against the next Library.
        _cancelMetadataBatchForLibrarySwitch = true;
        _metadataBatchCancellation.Cancel();
    }

    private async Task LookupRemoteMetadataBatchAsync(ItemId[] itemIds)
    {
        int generation = _main.LibraryGeneration;
        using CancellationTokenSource cancellation = new();
        _metadataBatchCancellation = cancellation;
        IsMetadataBatchBusy = true;
        MetadataBatchProgress = 0;
        MetadataBatchStatus = $"正在获取 {itemIds.Length} 个题录的元数据…";
        CancellationToken token = cancellation.Token;
        try
        {
            ILibraryUseCases useCases = await _main.UseCasesAsync();
            Result<LibraryMetadataLookupBatchResult> result =
                await useCases.ItemLifecycle.LookupMetadataBatchAsync(itemIds, token);
            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                MetadataBatchStatus = $"批量获取失败：{result.ErrorMessage}";
                _main.ReportError(MetadataBatchStatus);
                return;
            }

            await RefreshItemsAsync();
            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            await _main.RefreshOpenItemEditorsAsync(itemIds, null);
            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            LibraryMetadataLookupBatchResult outcome = result.Value;
            MetadataBatchProgress = 100;
            MetadataBatchStatus = $"批量获取完成：更新 {outcome.UpdatedCount} 个，失败 {outcome.FailedCount} 个。{outcome.Summary}";
            if (outcome.FailedCount > 0)
            {
                _main.ReportError(MetadataBatchStatus);
            }
            else
            {
                _main.Report(MetadataBatchStatus);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_cancelMetadataBatchForLibrarySwitch && generation == _main.LibraryGeneration)
            {
                MetadataBatchStatus = "已取消等待批量获取元数据。";
                _main.Report(MetadataBatchStatus);
            }
        }
        finally
        {
            _metadataBatchCancellation = null;
            IsMetadataBatchBusy = false;
            _cancelMetadataBatchForLibrarySwitch = false;
        }
    }

    private Task CancelMetadataBatchAsync()
    {
        _metadataBatchCancellation?.Cancel();
        return Task.CompletedTask;
    }

    public Task EditMetadataForItemAsync(LibraryItemViewModel item)
    {
        SelectedItem = item;
        return _main.EditSelectedItemCommand.ExecuteAsync();
    }

    public Task ViewPdfForItemAsync(LibraryItemViewModel item)
    {
        return !CanUseLocalLibrary && string.IsNullOrWhiteSpace(item.DocumentInstanceId)
            ? Task.CompletedTask
            : _main.ShowReadingAsync(item);
    }

    private async Task DeleteSelectedItemsAsync()
    {
        if (SelectedItems.Count == 0 || !CanModifyLibraryItems)
        {
            return;
        }

        bool fromSearch = IsSearchSelectionActive;
        ItemId[] itemIds = SelectedItems.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        int generation = _main.LibraryGeneration;
        if (!CanUseLocalLibrary)
        {
            if (!await RunRemoteMutationAsync(async cases => await cases.ItemLifecycle.SoftDeleteItemsAsync(itemIds),
                    "删除题录失败", generation))
            {
                return;
            }
        }
        else
        {
            HostServices services = await _main.ServicesAsync();
            Result result = await Task.Run(() => services.Items.DeleteItemsAsync(itemIds));
            if (!_main.IsCurrentLibraryContext(services, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                _main.ReportError($"删除题录失败：{result.ErrorMessage}");
                return;
            }
        }

        if (fromSearch)
        {
            // Trashed hits leave the search results immediately so they cannot be operated on again.
            _main.SearchEvidence.RemoveHits(itemIds.Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal));
        }
    }

    private Task PurgeSelectedItemsAsync()
    {
        return PurgeSelectedItemsCoreAsync(false);
    }

    private Task PurgeSelectedItemsWithLocalFilesAsync()
    {
        return PurgeSelectedItemsCoreAsync(true);
    }

    private async Task PurgeSelectedItemsCoreAsync(bool deleteLocalFiles)
    {
        // Search-hit selections are active items borrowed by the search tab; they can never be
        // purge targets even when the Library sidebar happens to show the trash.
        if (SelectedItems.Count == 0 || Sidebar.SelectedScope != LibrarySidebarScope.Trash ||
            IsSearchSelectionActive)
        {
            return;
        }

        // The original selection, not whatever is selected after the report/dialog awaits, owns
        // the request. A dictionary makes title matching linear even for a very large batch.
        Dictionary<ItemId, string> titles = SelectedItems.DistinctBy(item => item.ItemId)
            .ToDictionary(item => ItemId.Parse(item.ItemId), item => item.Title);
        ItemId[] itemIds = titles.Keys.ToArray();
        int generation = _main.LibraryGeneration;
        if (!CanUseLocalLibrary)
        {
            if (deleteLocalFiles)
            {
                return;
            }

            ConfirmDialogResult? confirm = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel("永久删除", $"将永久删除所选 {itemIds.Length} 个题录，无法还原。",
                    "永久删除", confirmDanger: true));
            if (confirm == ConfirmDialogResult.Confirm)
            {
                await RunRemoteMutationAsync(async cases => await cases.ItemLifecycle.PurgeItemsAsync(itemIds),
                    "永久删除失败", generation);
            }

            return;
        }

        HostServices services = await _main.ServicesAsync();
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        IItemPurgeService purge = ItemPurgeDecorator?.Invoke(services.PurgeItems) ?? services.PurgeItems;
        using CancellationTokenSource cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(services.LifetimeToken);
        CancellationToken token = cancellation.Token;
        AsyncOperationLifetime work = new();
        _purgeCancellation = cancellation;
        _purgeWorkLifetime = work;
        bool purgeCommitted = false;
        try
        {
            _main.Report("正在生成永久删除依赖报告...");
            Result<IReadOnlyList<ItemPurgeDependencyReport>> reportResult = await Task.Run(async () =>
            {
                using IDisposable? lease = work.TryEnter();
                if (lease is null)
                {
                    throw new OperationCanceledException(token);
                }

                token.ThrowIfCancellationRequested();
                return await purge.BuildPurgeReportsAsync(itemIds, token);
            });
            if (!_main.IsCurrentLibraryContext(services, generation) || token.IsCancellationRequested)
            {
                return;
            }

            if (reportResult.IsFailure)
            {
                _main.ReportError($"无法生成删除报告：{reportResult.ErrorMessage}");
                return;
            }

            long uiStarted = Stopwatch.GetTimestamp();
            IReadOnlyList<ItemPurgeDependencyReport> reports = reportResult.Value;
            if (reports.Count != itemIds.Length ||
                reports.Select(report => report.ItemId).Distinct().Count() != itemIds.Length ||
                reports.Any(report => !titles.ContainsKey(report.ItemId)))
            {
                _main.ReportError("无法永久删除：依赖报告与原始选择不一致。");
                return;
            }

            if (reports.Any(report => report.HasActiveOcr))
            {
                _main.ReportError("无法永久删除：选中题录存在活动 OCR 任务。");
                return;
            }

            using PurgeConfirmDialogViewModel dialog = new(reports.Select(report => titles[report.ItemId]).ToArray(),
                reports, deleteLocalFiles);
            await _main.LogOperationAsync("item-purge-phase", string.Create(CultureInfo.InvariantCulture,
                $"phase=ui_prepare; elapsed_ms={Stopwatch.GetElapsedTime(uiStarted).TotalMilliseconds:F3}"));
            if (!_main.IsCurrentLibraryContext(services, generation) || token.IsCancellationRequested)
            {
                return;
            }

            bool? confirmed = await _main.Dialogs.ShowDialogAsync<bool?>(dialog);
            if (confirmed != true || !_main.IsCurrentLibraryContext(services, generation) ||
                token.IsCancellationRequested)
            {
                return;
            }

            Result result = await _main.ModalOperations.RunAsync(
                new ModalOperationOptions("永久删除题录", "正在永久删除选中题录、页面树及全部正文历史...", true),
                async context =>
                {
                    using IDisposable? lease = work.TryEnter();
                    if (lease is null)
                    {
                        throw new OperationCanceledException(token);
                    }

                    using CancellationTokenSource linked =
                        CancellationTokenSource.CreateLinkedTokenSource(token, context.CancellationToken);
                    return await purge.PurgeItemsAsync(itemIds, linked.Token, new PurgeModalProgress(context));
                }, token);
            if (!_main.IsCurrentLibraryContext(services, generation) || token.IsCancellationRequested)
            {
                return;
            }

            if (result.IsFailure)
            {
                _main.ReportError($"永久删除失败：{result.ErrorMessage}");
                return;
            }

            // The item purge is committed from here on: nothing below may report it as cancelled or
            // failed, and the list must refresh even when the local-file pass does not complete.
            purgeCommitted = true;
            FileAssetId[] fileAssetIds = reports.SelectMany(report => report.FileAssetIds).Distinct().ToArray();
            string completion = $"已永久删除 {itemIds.Length} 个题录；原始文件保留。";
            bool localFilesIncomplete = false;
            if (deleteLocalFiles)
            {
                (completion, localFilesIncomplete) =
                    await DeleteLocalFilesAfterPurgeAsync(services, work, fileAssetIds, itemIds.Length, token);
            }
            else
            {
                ScheduleFileAssetGc(services, fileAssetIds);
            }

            long uiUpdateStarted = Stopwatch.GetTimestamp();
            try
            {
                // Include the real list projection in the UI timing, not just the status text.
                // The revision stream may already have refreshed it while the result dialog was
                // awaiting acknowledgment; this also provides a completion barrier for the command.
                using IDisposable? lease = work.TryEnter();
                if (lease is null)
                {
                    throw new OperationCanceledException(token);
                }

                await RefreshItemsCoreAsync(token);
                if (_main.IsCurrentLibraryContext(services, generation) && !token.IsCancellationRequested)
                {
                    ReportPurgeCompletion(completion, localFilesIncomplete);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                UnexpectedExceptions.Sink.Report(exception, "item-purge-ui-refresh");
                if (_main.IsCurrentLibraryContext(services, generation) && !token.IsCancellationRequested)
                {
                    _main.ReportError($"{completion} 列表刷新失败：{exception.Message}");
                }
            }
            catch (OperationCanceledException) when (_main.IsCurrentLibraryContext(services, generation))
            {
                // A retired Library or shutdown cancels the refresh; the committed result still stands.
                ReportPurgeCompletion(completion, localFilesIncomplete);
            }
            finally
            {
                await _main.LogOperationAsync("item-purge-phase", string.Create(CultureInfo.InvariantCulture,
                    $"phase=ui_update; elapsed_ms={Stopwatch.GetElapsedTime(uiUpdateStarted).TotalMilliseconds:F3}"));
            }
        }
        catch (OperationCanceledException exception) when (!purgeCommitted &&
                                                           (token.IsCancellationRequested ||
                                                            exception.CancellationToken.IsCancellationRequested))
        {
            if (_main.IsCurrentLibraryContext(services, generation))
            {
                _main.Report("永久删除已取消。");
            }
        }
        finally
        {
            await work.DisposeAsync();
            if (ReferenceEquals(_purgeWorkLifetime, work))
            {
                _purgeWorkLifetime = null;
                _purgeCancellation = null;
            }
        }
    }

    /// <summary>Test seam for the post-purge local-file deletion pass.</summary>
    internal Func<IFileAssetGcService, IFileAssetGcService>? FileAssetGcDecorator { get; set; }

    private async Task<(string Message, bool Incomplete)> DeleteLocalFilesAfterPurgeAsync(
        HostServices services,
        AsyncOperationLifetime work,
        IReadOnlyList<FileAssetId> fileAssetIds,
        int itemCount,
        CancellationToken token)
    {
        string purged = $"已永久删除 {itemCount} 个题录";
        if (fileAssetIds.Count == 0)
        {
            return ($"{purged}；没有需要删除的本地文件。", false);
        }

        IFileAssetGcService gc = FileAssetGcDecorator?.Invoke(services.FileAssetGc) ?? services.FileAssetGc;
        _main.Report($"{purged}，正在删除本地文件...");
        try
        {
            FileAssetGcResult result = await Task.Run(async () =>
            {
                using IDisposable? lease = work.TryEnter();
                if (lease is null)
                {
                    throw new OperationCanceledException(token);
                }

                return await gc.RunCandidatesAsync(fileAssetIds, new FileAssetGcOptions(DeleteLocalFiles: true),
                    token);
            });
            return DescribeLocalFileDeletion(purged, fileAssetIds, result);
        }
        catch (OperationCanceledException)
        {
            return ($"{purged}；本地文件删除被中断，可能未全部删除。", true);
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "item-purge-local-files");
            return ($"{purged}；本地文件删除失败：{exception.Message}", true);
        }
    }

    internal static (string Message, bool Incomplete) DescribeLocalFileDeletion(
        string purged,
        IReadOnlyList<FileAssetId> requested,
        FileAssetGcResult result)
    {
        // Candidates that were neither deleted nor failed are still referenced (shared with another
        // item or pinned by a snapshot) and were intentionally kept.
        HashSet<FileAssetId> handled = result.Deleted.Concat(result.Failed.Select(failure => failure.FileAssetId))
            .ToHashSet();
        int retained = requested.Distinct().Count(id => !handled.Contains(id));
        string retainedText = retained > 0 ? $"，{retained} 个共享或快照引用的文件已保留" : "";
        if (result.Failed.Count > 0)
        {
            return ($"{purged}，但 {result.Failed.Count} 个本地文件未能删除{retainedText}：{result.Failed[0].ErrorMessage}",
                true);
        }

        return ($"{purged}；已删除 {result.Deleted.Count} 个本地文件{retainedText}。", false);
    }

    private void ReportPurgeCompletion(string message, bool localFilesIncomplete)
    {
        if (localFilesIncomplete)
        {
            _main.ReportError(message);
        }
        else
        {
            _main.Report(message);
        }
    }

    internal async Task CancelAndDrainItemPurgeAsync()
    {
        _purgeCancellation?.Cancel();
        if (_purgeWorkLifetime is { } work)
        {
            await work.DisposeAsync();
        }
    }

    private sealed class PurgeModalProgress(ModalOperationContext context) : IProgress<ItemPurgeProgress>
    {
        public void Report(ItemPurgeProgress update)
        {
            string? detail = update.IsCompleted
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{update.Phase}: {update.ElapsedMilliseconds:F3} ms; FTS 重建={update.FtsCacheRebuilt}; SQLite={update.SqliteErrorCode}")
                : null;
            context.Report(null, null, update.Message, detail);
        }
    }

    private async Task RestoreSelectedItemsAsync()
    {
        if (SelectedItems.Count == 0 || Sidebar.SelectedScope != LibrarySidebarScope.Trash || IsSearchSelectionActive)
        {
            return;
        }

        ItemId[] itemIds = SelectedItems.Select(item => ItemId.Parse(item.ItemId)).ToArray();
        int generation = _main.LibraryGeneration;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.ItemLifecycle.RestoreItemsAsync(itemIds),
                "还原题录失败", generation);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result result = await Task.Run(() => services.Items.RestoreItemsAsync(itemIds));
        if (!_main.IsCurrentLibraryContext(services, generation))
        {
            return;
        }

        if (!result.IsSuccess)
        {
            _main.ReportError($"还原题录失败：{result.ErrorMessage}");
        }
    }

    /// <summary>
    /// Fire-and-forget FileAsset GC scheduling shared by item purge and document removal:
    /// both keep the FileAsset records and hand every payload-referenced asset id here.
    /// </summary>
    internal static void ScheduleFileAssetGc(HostServices services, IReadOnlyList<FileAssetId> fileAssetIds)
    {
#pragma warning disable CS4014
        Task.Run(async () =>
        {
            try
            {
                await services.FileAssetGc.RunCandidatesAsync(fileAssetIds,
                    new FileAssetGcOptions(TimeSpan.FromSeconds(2)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _ = exception;
            }
        });
#pragma warning restore CS4014
    }

    public void RaisePageStateChanged()
    {
        Raise(nameof(IsLibraryLeftSidebarVisible));
        Raise(nameof(IsLibraryRightSidebarVisible));
        Raise(nameof(IsLibraryVisible));
        Raise(nameof(RuntimeDatabasePath));
        Raise(nameof(DefaultSyncRootPath));
        Raise(nameof(FileSearchRoots));
        Raise(nameof(HasFileSearchRoots));
        Raise(nameof(NoFileSearchRoots));
    }

    public async Task ShowRecentItemsAsync()
    {
        await RefreshItemsAsync();
        _main.Report("正在显示最近项目。");
    }

    private async Task SwitchToReadingModeAsync()
    {
        // ShowLibraryList/ShowPdfWorkspace follow IsReadingMode through the derived-property generator.
        IsReadingMode = true;
        await _main.ShowReadingAsync();
    }

    public void ExitReadingMode()
    {
        if (!IsReadingMode)
        {
            return;
        }

        IsReadingMode = false;
    }

    public async Task RefreshAsync()
    {
        await UnexpectedExceptionBoundary.RunAsync(RefreshItemsAsync, "refresh-library-shell");
        Raise(nameof(StatusText));
        Raise(nameof(LibraryName));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _pagingDisposed, 1) == 0)
        {
            _operationLifetime.Dispose();
            Interlocked.Increment(ref _pagingGeneration);
            CancellationTokenSource pagingSession =
                Interlocked.Exchange(ref _pagingSession, new CancellationTokenSource());
            pagingSession.Cancel();
            pagingSession.Dispose();
            _pagingSession.Dispose();
            // Wake any completion awaiters so they can re-check the detached paging state
            // instead of waiting for a refresh that disposal already superseded.
            Volatile.Read(ref _refreshCompletion).TrySetResult();
        }

        base.Dispose(disposing);
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAndDrainItemPurgeAsync();
        Dispose();
        // Rx cancellation and latest-wins completion signals do not mean SQLite work that
        // already reached the thread pool has returned its connection. Drain it before the
        // host clears its pools or the owning runtime database can be removed.
        await Inspector.DisposeAsync();
        await _operationLifetime.DisposeAsync();
    }
}

/// <summary>
/// Privacy-safe snapshot of <see cref="LibraryShellViewModel"/> paging state: generation,
/// loading flags, row count, and cursor presence/version. Contains no item content or file
/// system paths, so it can be embedded in bounded-wait diagnostics.
/// </summary>
public sealed record LibraryPagingStatus(
    int PagingGeneration,
    bool IsRefreshingItems,
    bool IsLoadingMoreItems,
    bool HasMoreItems,
    bool HasPageQuery,
    bool HasNextPageCursor,
    int RowCount,
    int CursorVersion);

internal sealed record LibraryPageQuery(
    bool IsTrashScope,
    bool NoTagSelected,
    IReadOnlyList<string> RequiredTags,
    CollectionId? RequiredCollectionId,
    BibliographicItemSearch? MetadataSearch,
    int LibraryGeneration,
    int PagingGeneration);

/// <summary>
/// One fetched page for the shell. The active scope carries the catalog use case's path-free
/// items plus the optional device-local file locations resolved for a visible File column; the
/// trash scope keeps the legacy read-model rows until its own migration slice. Exactly one of
/// the two row lists is non-null.
/// </summary>
internal sealed record LibraryVisiblePage(
    IReadOnlyList<LibraryItemRow>? TrashRows,
    IReadOnlyList<LibraryCatalogItem>? CatalogItems,
    LibraryItemCursor? NextCursor,
    bool HasMore,
    IReadOnlyDictionary<ItemId, LocalFileLocation>? LocalFiles);

internal sealed record MetadataLookupOutcome(
    bool IsSuccess,
    string Message,
    int SucceededCount = 0,
    int FailedCount = 0);

internal sealed record MetadataLookupProgressInfo(int Completed, int Total, int Succeeded, int Failed, string? Message);

internal static class MetadataLookupUiBridge
{
    public static bool CanLookup(HostServices services, string scheme)
    {
        return services.MetadataLookup.CanLookup(scheme);
    }

    public static async Task<MetadataLookupOutcome> LookupAsync(
        HostServices services,
        ItemId itemId,
        ItemIdentifier identifier,
        CancellationToken cancellationToken)
    {
        Result<Patchouli.Core.Bibliography.MetadataLookup.MetadataLookupOutcome> result =
            await services.MetadataLookup.LookupAndApplyAsync(itemId, identifier, cancellationToken);
        return result.IsFailure
            ? new MetadataLookupOutcome(false, result.ErrorMessage ?? "元数据获取失败。")
            : new MetadataLookupOutcome(true, $"已从 {result.Value.Candidate.SourceId} 获取元数据。");
    }

    public static async Task<MetadataLookupOutcome> LookupBatchAsync(
        HostServices services,
        IReadOnlyList<ItemId> itemIds,
        Action<MetadataLookupProgressInfo> onProgress,
        CancellationToken cancellationToken)
    {
        return await LookupBatchAsync(services.MetadataRuns, itemIds, onProgress, cancellationToken);
    }

    internal static async Task<MetadataLookupOutcome> LookupBatchAsync(
        IMetadataRunService metadataRuns,
        IReadOnlyList<ItemId> itemIds,
        Action<MetadataLookupProgressInfo> onProgress,
        CancellationToken cancellationToken)
    {
        // Keep polling independent of the UI while delivering progress on the caller's context,
        // when one exists. Non-UI consumers are invoked directly.
        SynchronizationContext? progressContext = SynchronizationContext.Current;
        cancellationToken.ThrowIfCancellationRequested();
        Result<MetadataBatchRunStatus> startResult =
            await metadataRuns.StartBatchAsync(itemIds, cancellationToken: cancellationToken);
        if (startResult.IsFailure)
        {
            return new MetadataLookupOutcome(false, startResult.ErrorMessage ?? "批量元数据获取失败。");
        }

        Guid taskId = startResult.Value.TaskId;
        MetadataBatchRunStatus current = startResult.Value;
        try
        {
            await ReportProgressAsync(progressContext, onProgress,
                new MetadataLookupProgressInfo(current.Completed, current.Total, current.Succeeded, current.Failed,
                    current.ErrorMessage), cancellationToken);
            while (current.State == MetadataRunState.Running)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                Result<MetadataBatchRunStatus> statusResult =
                    await metadataRuns.GetAsync(taskId, CancellationToken.None);
                if (statusResult.IsFailure)
                {
                    return new MetadataLookupOutcome(false, statusResult.ErrorMessage ?? "获取元数据任务状态失败。");
                }

                current = statusResult.Value;
                await ReportProgressAsync(progressContext, onProgress,
                    new MetadataLookupProgressInfo(current.Completed, current.Total, current.Succeeded, current.Failed,
                        current.ErrorMessage), cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested || current.State == MetadataRunState.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (current.State == MetadataRunState.Failed)
            {
                return new MetadataLookupOutcome(false, current.ErrorMessage ?? "批量元数据获取失败。",
                    current.Succeeded, current.Failed);
            }

            bool allSucceeded = current.Failed == 0;
            string message = allSucceeded ? "" : current.ErrorMessage ?? $"{current.Failed} 个题录获取失败。";
            return new MetadataLookupOutcome(allSucceeded, message, current.Succeeded, current.Failed);
        }
        finally
        {
            // Once accepted, the Host run belongs to this caller. Cancellation while posting
            // progress or polling must cancel that run rather than leave it orphaned.
            if (cancellationToken.IsCancellationRequested && current.State == MetadataRunState.Running)
            {
                await metadataRuns.CancelAsync(taskId, CancellationToken.None);
            }
        }
    }

    private static Task ReportProgressAsync(SynchronizationContext? context,
        Action<MetadataLookupProgressInfo> onProgress, MetadataLookupProgressInfo progress,
        CancellationToken cancellationToken)
    {
        if (context is null || ReferenceEquals(SynchronizationContext.Current, context))
        {
            onProgress(progress);
            return Task.CompletedTask;
        }

        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                onProgress(progress);
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }, null);
        return completion.Task.WaitAsync(cancellationToken);
    }
}

public sealed partial class LibraryItemViewModel : ViewModelBase
{
    private PrimaryDocumentOcrIndexState _primaryDocumentOcrIndexState;

    public LibraryItemViewModel(
        string itemId,
        string title,
        string itemType,
        string authors,
        string year,
        string publicationTitle,
        string? publisher,
        string? documentInstanceId,
        string? fileAssetId,
        string fileName,
        string sourcePath,
        int pageCount,
        int searchUnitCount,
        string indexStatus,
        Func<LibraryItemViewModel, Task> runOcr,
        Func<LibraryItemViewModel, Task> editMetadata,
        Func<LibraryItemViewModel, Task>? viewPdf = null,
        string? ocrStatus = null,
        string? createdAt = null,
        PrimaryDocumentOcrIndexState? primaryDocumentOcrIndexState = null,
        bool hasOcrText = false)
    {
        ItemId = itemId;
        Title = title;
        ItemType = itemType;
        Authors = authors;
        Year = year;
        PublicationTitle = publicationTitle;
        Publisher = publisher;
        DocumentInstanceId = documentInstanceId;
        FileAssetId = fileAssetId;
        FileName = fileName;
        SourcePath = sourcePath;
        PageCount = pageCount;
        SearchUnitCount = searchUnitCount;
        IndexStatus = indexStatus;
        CreatedAt = createdAt ?? "";
        _primaryDocumentOcrIndexState = primaryDocumentOcrIndexState ??
                                        PrimaryDocumentOcrIndexState.Resolve(documentInstanceId is not null, null, null,
                                            false, false);
        HasOcrText = hasOcrText;
        OcrStatus = ocrStatus ?? _primaryDocumentOcrIndexState.Detail;
        RunOcrCommand = new AsyncCommand(() => runOcr(this));
        EditMetadataCommand = new AsyncCommand(() => editMetadata(this));
        ViewPdfCommand = new AsyncCommand(() => (viewPdf ?? editMetadata)(this));
    }

    public string ItemId { get; }
    public string CreatedAt { get; }

    [ObservableProperty] public partial string Title { get; set; }

    [ObservableProperty] public partial string ItemType { get; set; }

    [ObservableProperty] public partial string Authors { get; set; }

    [ObservableProperty] public partial string Year { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceText))]
    public partial string PublicationTitle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceText))]
    public partial string? Publisher { get; set; }

    // The resolver is a method call, so the derived-property generator cannot classify this
    // getter; PublicationTitle/Publisher notify it through NotifyPropertyChangedFor instead.
    [ExcludeFromDerivedGeneration]
    public string SourceText => ItemSourceTextResolver.Resolve(ItemType, PublicationTitle, Publisher);

    [ObservableProperty] public partial string? DocumentInstanceId { get; set; }

    [ObservableProperty] public partial string? FileAssetId { get; set; }

    [ObservableProperty] public partial string FileName { get; set; }

    [ObservableProperty] public partial string SourcePath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageCountDisplay))]
    public partial int PageCount { get; set; }

    [ObservableProperty] public partial int SearchUnitCount { get; set; }

    [ObservableProperty] public partial string IndexStatus { get; set; }

    // PageCountDisplay calls ToString(), which the derived-property generator classifies as an
    // unsafe method call; PageCount notifies it through NotifyPropertyChangedFor instead.
    [ExcludeFromDerivedGeneration] public string PageCountDisplay => PageCount <= 0 ? "-" : PageCount.ToString();

    public AsyncCommand RunOcrCommand { get; }
    public AsyncCommand EditMetadataCommand { get; }
    public AsyncCommand ViewPdfCommand { get; }

    [ObservableProperty] public partial string OcrStatus { get; set; }

    // These three read the mutable non-readonly backing field directly, so they stay manual and
    // are raised by ApplyPrimaryDocumentOcrIndexState.
    [ExcludeFromDerivedGeneration] public string OcrIndexState => _primaryDocumentOcrIndexState.Value;

    [ExcludeFromDerivedGeneration] public string OcrIndexStateLabel => _primaryDocumentOcrIndexState.ChineseLabel;

    [ExcludeFromDerivedGeneration] public string OcrIndexStateDetail => _primaryDocumentOcrIndexState.Detail;

    [ObservableProperty] public partial bool HasOcrText { get; private set; }

    public void ApplyPrimaryDocumentOcrIndexState(PrimaryDocumentOcrIndexState state)
    {
        _primaryDocumentOcrIndexState = state;
        // OcrStatus notifies through its Toolkit setter; the index-state projections are
        // excluded from derived generation and stay manual.
        OcrStatus = state.Detail;
        Raise(nameof(OcrIndexState));
        Raise(nameof(OcrIndexStateLabel));
        Raise(nameof(OcrIndexStateDetail));
    }

    /// <summary>
    /// Replaces every mutable display field from a fresh read-model row while keeping the
    /// stable ItemId and the collection position, so selection and virtualization survive.
    /// </summary>
    public void ApplyRow(LibraryItemRow row)
    {
        Title = row.Title;
        ItemType = row.ItemType;
        Authors = row.Authors;
        Year = row.Year ?? "";
        PublicationTitle = row.PublicationTitle ?? "";
        Publisher = row.Publisher;
        DocumentInstanceId = row.DocumentInstanceId?.ToString();
        FileAssetId = row.FileAssetId;
        FileName = row.LinkedFileName ?? "";
        SourcePath = row.SourcePath;
        PageCount = row.PageCount;
        SearchUnitCount = row.SearchUnitCount;
        IndexStatus = row.IndexStatus;
        HasOcrText = row.HasOcrText;
        ApplyPrimaryDocumentOcrIndexState(row.PrimaryDocumentOcrIndexState);
    }

    /// <summary>
    /// Replaces the domain fields from a path-free catalog row (issue #84). The file columns
    /// reset to unknown: the catalog page cannot know them, and the device-local lookup is the
    /// only source allowed to fill them for rows actually displayed or acted on.
    /// </summary>
    public void ApplyCatalogItem(LibraryCatalogItem item)
    {
        Title = item.Title;
        ItemType = item.ItemType;
        Authors = item.Authors;
        Year = item.Year ?? "";
        PublicationTitle = item.PublicationTitle ?? "";
        Publisher = item.Publisher;
        DocumentInstanceId = item.DocumentInstanceId?.ToString();
        FileAssetId = null;
        FileName = "";
        SourcePath = "";
        PageCount = item.PageCount;
        SearchUnitCount = item.SearchUnitCount;
        IndexStatus = item.IndexStatus;
        HasOcrText = item.HasOcrText;
        ApplyPrimaryDocumentOcrIndexState(item.PrimaryDocumentOcrIndexState);
    }

    /// <summary>Applies one device-local file location resolved by the Host-owned lookup.</summary>
    public void ApplyLocalFileLocation(string fileName, string sourcePath)
    {
        FileName = fileName;
        SourcePath = sourcePath;
    }
}
