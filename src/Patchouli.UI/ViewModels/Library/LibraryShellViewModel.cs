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
    private static string LocalLibraryOnlyMessage => UiText.Get("OnlyAvailableInALocalLibrary");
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
        Register(selectedItemsChanged
            .Subscribe(
                _ => _collectionMembershipRefreshRequests.OnNext(Unit.Default),
                exception => UnexpectedExceptions.Sink.Report(exception, "library-shell-membership-trigger")));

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

    [ObservableProperty] public partial string LibraryName { get; set; } = UiText.Get("MyLibrary");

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
        LibraryName = UiText.Get("RemoteLibrary");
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

    [ExcludeFromDerivedGeneration] public AsyncCommand StartFullTranslationCommand => _main.StartFullTranslationCommand;

    [ExcludeFromDerivedGeneration]
    public UiCommandDescriptor CopyCslBibliographyDescriptor => _main.CopyCslBibliographyDescriptor;

    [ExcludeFromDerivedGeneration] public UiCommandDescriptor ExportItemDescriptor => _main.ExportItemDescriptor;

    [ObservableProperty] public partial bool IsReadingMode { get; set; }

    public bool ShowLibraryList => !IsReadingMode;
    public bool ShowPdfWorkspace => IsReadingMode;
    public string InspectorTitle => SelectedItem?.Title ?? "";

    public string InspectorStatus => SelectedItem?.OcrStatus ?? UiText.Get("NoDocumentSelected");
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

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<CollectionListItemViewModel> CollectionContextItems => Sidebar.Collections;

    [ExcludeFromDerivedGeneration] public bool HasCollections => Sidebar.Collections.Count > 0;

    [ExcludeFromDerivedGeneration] public bool HasSelectedCollectionFilter => Sidebar.HasSelectedCollection;

    [ExcludeFromDerivedGeneration] public string SelectedCollectionFilterName => Sidebar.SelectedCollectionName;

    [ExcludeFromDerivedGeneration]
    public bool CanModifyLibraryItems => _main.CanWriteLibraryItems &&
                                         (IsSearchSelectionActive || Sidebar.IsActiveSelected);

    [ObservableProperty] public partial bool IsSearchSelectionActive { get; private set; }

    partial void OnIsSearchSelectionActiveChanged(bool value)
    {
        Raise(nameof(CanModifyLibraryItems));
    }

    private string? _librarySelectionPrimaryId;
    private HashSet<string>? _librarySelectionIds;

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

    private static readonly string[] SortableColumnKeys =
        ["ItemType", "Year", "Author", "Title", "Source", "Status", "Pages", "File"];

    public string SortColumnKey { get; private set; } = "";

    public bool SortDescending { get; private set; }

    private static bool IsSortableColumnKey(string key)
    {
        return SortableColumnKeys.Contains(key, StringComparer.Ordinal);
    }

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
        int result = string.CompareOrdinal(b.CreatedAt, a.CreatedAt);
        return result != 0 ? result : string.CompareOrdinal(b.ItemId, a.ItemId);
    };

    private Comparison<LibraryItemViewModel> CreateSortComparison(bool descending)
    {
        Comparison<LibraryItemViewModel> primary = SortColumnKey switch
        {
            "ItemType" => (a, b) =>
                CompareDisplayText(BibliographyText.ItemType(a.ItemType),
                    BibliographyText.ItemType(b.ItemType), descending),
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

    private void InsertItemByCurrentOrder(LibraryItemViewModel item)
    {
        if (!HasActiveSort)
        {
            InsertItemByCreatedAt(item);
            return;
        }

        Items.Insert(FindSortedInsertIndex(item), item);
    }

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
                    _main.ReportError(UiText.Format("CannotLoadRemoteTagsOrCollections",
                        tags.ErrorMessage ?? collections.ErrorMessage));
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

            if (!IsSearchSelectionActive)
            {
                LibraryItemViewModel? selected =
                    Items.FirstOrDefault(item => item.ItemId == primaryItemId) ?? Items.FirstOrDefault();
                List<LibraryItemViewModel> restoredSelection =
                    Items.Where(item => selectedItemIds.Contains(item.ItemId)).ToList();
                if (!isLocal && selected is not null && restoredSelection.Count == 0)
                {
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

    [ExcludeFromDerivedGeneration] public Task CurrentRefreshCompletion => Volatile.Read(ref _refreshCompletion).Task;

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
        }
        finally
        {
            IsLoadingMoreItems = false;
            Interlocked.Exchange(ref _pageLoadInFlight, 0);
        }
    }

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

        _main.ReportError(UiText.Format("CannotLoadRemoteLibraryItems", failure.ErrorMessage));
    }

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

    private void InsertLoadedItem(LibraryItemViewModel addedItem)
    {
        if (HasActiveSort)
        {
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

    private static IEnumerable<string> BuildRecentDocumentNames(LibraryVisiblePage page)
    {
        return page.CatalogItems is { } catalogItems && page.LocalFiles is { } localFiles
            ? catalogItems
                .Where(item => localFiles.TryGetValue(item.ItemId, out LocalFileLocation? location) &&
                               !string.IsNullOrWhiteSpace(location.FileName))
                .Select(item => localFiles[item.ItemId].FileName)
            : [];
    }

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
            Inspector.ShowUnavailableStatus(UiText.Get("RemoteLibraryReturnedNoItemDetails"));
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
                ? UiText.Format("CannotLoadItemDetails", result.ErrorMessage)
                : UiText.Get("ItemUnavailable"));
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
                    add ? UiText.Get("FailedToAddTag") : UiText.Get("FailedToRemoveTag"), generation)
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
            return;
        }

        if (located.Value.TryGetValue(selectedId, out LocalFileLocation? location) &&
            ReferenceEquals(selected, SelectedItem))
        {
            selected.ApplyLocalFileLocation(location.FileName, location.SourcePath);
            Raise(nameof(InspectorPath));
        }
    }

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
                _main.ReportError(UiText.Format("CannotLocateLocalFilesForSelectedItems", located.ErrorMessage));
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
                UiText.Get("FailedToUpdatePinnedTag"), _main.LibraryGeneration);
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
                UiText.Get("RemoveTag"),
                UiText.Format("RemoveTagFromAllActiveItems", tag.Name),
                UiText.Get("Remove"),
                confirmDanger: true));
        if (result != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
        {
            return;
        }

        string name = tag.Name;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.DeleteTagAsync(name),
                UiText.Get("FailedToRemoveTag"), generation);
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
            _main.ReportError(UiText.Format("FailedToRemoveTagFormat", deleteResult.ErrorMessage));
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
                UiText.Get("RenameTag"),
                UiText.Format("RenameTagTo", tag.Name),
                UiText.Get("Rename")));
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
                    UiText.Get("MergeTags"),
                    UiText.Format("TagExistsMergeInto", newName, tag.Name, newName),
                    UiText.Get("Merge"),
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
                UiText.Get("FailedToRenameTag"), generation);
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
            _main.ReportError(UiText.Format("FailedToRenameTagFormat", result.ErrorMessage));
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
                UiText.Get("MergeTags"),
                UiText.Format("MergeTagInto", tag.Name),
                UiText.Get("Merge")));
        string? targetName = TagNormalizer.Normalize(input);
        if (targetName is null || string.Equals(targetName, tag.Name, StringComparison.Ordinal) ||
            generation != _main.LibraryGeneration)
        {
            return;
        }

        ConfirmDialogResult? confirm = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("MergeTags"),
                UiText.Format("MergeTagIntoFormat", tag.Name, targetName),
                UiText.Get("Merge"),
                confirmDanger: true));
        if (confirm != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
        {
            return;
        }

        string name = tag.Name;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.MergeTagsAsync(name, targetName),
                UiText.Get("FailedToMergeTags"), generation);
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
            _main.ReportError(UiText.Format("FailedToMergeTagsFormat", result.ErrorMessage));
        }
    }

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
            _main.ReportError(UiText.Format("FailedToAddTagFormat", result.ErrorMessage));
        }
    }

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
            _main.ReportError(UiText.Format("CannotPreviewMerge", previewResult.ErrorMessage));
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
            _main.ReportError(UiText.Format("MergeFailed", mergeResult.ErrorMessage));
        }
    }

    public async Task DropItemsOnNoTagAsync(IReadOnlyList<LibraryItemViewModel> items)
    {
        if (!RequireLocalLibrary() || items.Count == 0)
        {
            return;
        }

        ConfirmDialogResult? result = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("ClearTags"),
                UiText.Format("ClearAllTagsFromItems", items.Count),
                UiText.Get("ClearAll"),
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
            _main.ReportError(UiText.Format("FailedToClearTags", clearResult.ErrorMessage));
        }
    }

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
                UiText.Get("MergeTags"),
                UiText.Format("MergeTagIntoFormat", normalizedSource, normalizedTarget),
                UiText.Get("Merge"),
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
            _main.ReportError(UiText.Format("FailedToMergeTagsFormat", mergeResult.ErrorMessage));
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
                UiText.Get("NewCollection"),
                UiText.Get("CollectionName"),
                UiText.Get("Create")));
        if (string.IsNullOrWhiteSpace(name) || generation != _main.LibraryGeneration)
        {
            return;
        }

        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.CreateCollectionAsync(name),
                UiText.Get("FailedToCreateCollection"), generation);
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
            _main.ReportError(UiText.Format("FailedToCreateCollectionFormat", result.ErrorMessage));
            return;
        }

        await RefreshItemsAsync();
    }

    private async Task RenameCollectionAsync(CollectionListItemViewModel collection)
    {
        int generation = _main.LibraryGeneration;
        string? name = await _main.Dialogs.ShowDialogAsync<string?>(
            new TagNamePromptDialogViewModel(
                UiText.Get("RenameCollection"),
                UiText.Format("RenameCollectionTo", collection.Name),
                UiText.Get("Rename")));
        if (string.IsNullOrWhiteSpace(name) || generation != _main.LibraryGeneration)
        {
            return;
        }

        CollectionId collectionId = collection.CollectionId;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.RenameCollectionAsync(collectionId, name),
                UiText.Get("FailedToRenameCollection"), generation);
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
            _main.ReportError(UiText.Format("FailedToRenameCollectionFormat", result.ErrorMessage));
            return;
        }

        await RefreshItemsAsync();
    }

    private async Task DissolveCollectionAsync(CollectionListItemViewModel collection)
    {
        int generation = _main.LibraryGeneration;
        ConfirmDialogResult? confirm = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("DissolveCollection"),
                UiText.Format("DissolveAndKeepAllItsItems", collection.Name),
                UiText.Get("Dissolve"),
                confirmDanger: true));
        if (confirm != ConfirmDialogResult.Confirm || generation != _main.LibraryGeneration)
        {
            return;
        }

        CollectionId collectionId = collection.CollectionId;
        if (!CanUseLocalLibrary)
        {
            await RunRemoteMutationAsync(async cases => await cases.Taxonomy.DissolveCollectionAsync(collectionId),
                UiText.Get("FailedToDissolveCollection"), generation);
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
            _main.ReportError(UiText.Format("FailedToDissolveCollectionFormat", result.ErrorMessage));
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
                UiText.Get("FailedToRemoveFromCollection"), generation);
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
            _main.ReportError(UiText.Format("FailedToRemoveFromCollectionFormat", result.ErrorMessage));
            return;
        }

        await RefreshItemsAsync();
    }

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
                UiText.Get("FailedToAddToCollection"), generation);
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
            _main.ReportError(UiText.Format("FailedToAddToCollectionFormat", result.ErrorMessage));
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
            _main.ReportError(UiText.Format("LabelAndValue", failureMessage, result.ErrorMessage));
            return false;
        }

        await RefreshItemsAsync();
        return _main.IsCurrentSnapshotUseCases(useCases, generation);
    }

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
            _main.ReportError(UiText.Format("DuplicateDetectionFailed", result.ErrorMessage));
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
                    UiText.Get("FindDuplicates"),
                    UiText.Get("NoDuplicateItemsFound"),
                    UiText.Get("OK")));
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
                new ConfirmDialogViewModel(UiText.Get("MergeItems"),
                    UiText.Format("MergeIntoKeepTargetValuesForConflicting", sourceTitle, targetTitle),
                    UiText.Get("Merge"), UiText.Get("ReverseMergeDirection"), true, false));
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
            _main.ReportError(UiText.Get("SaveOrDiscardEditsToTheItems"));
            return false;
        }

        ItemId survivor = targetId;
        ItemId source = sourceId;
        bool merged = await RunRemoteMutationAsync(
            async cases => await cases.ItemLifecycle.MergeItemsAsync(survivor, [source]),
            UiText.Get("MergeFailedLabel"), generation);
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
            _main.ReportError(UiText.Format("CannotPreviewMerge", preview.ErrorMessage));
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
            _main.ReportError(UiText.Format("MergeFailed", mergeResult.ErrorMessage));
            return false;
        }

        return true;
    }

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
            _tagReconcileRequests.OnNext(Unit.Default);
        }

        if (changeSet.CollectionIds.Count > 0)
        {
            _collectionReconcileRequests.OnNext(Unit.Default);
        }
    }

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

    private async Task ReconcileTagsAfterCommittedChangeAsync(CancellationToken cancellationToken)
    {
        if (!CanUseLocalLibrary || Sidebar.SelectedScope == LibrarySidebarScope.Trash)
        {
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

        if (filterWasActive || Sidebar.IsNoTagSelected || Sidebar.GetSelectedTagNames().Count > 0)
        {
            await ApplyTagFilterMembershipAsync(cancellationToken);
        }
    }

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
            await RefreshItemsCoreAsync(cancellationToken, false);
        }
    }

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
        return RunOcrForItemsAsync(items, OcrQueuePriority.BatchCollection, UiText.Get("OCRSelectedItems"));
    }

    private async Task RunQuickFillOcrAsync()
    {
        IReadOnlyList<LibraryItemViewModel> candidates = SelectQuickFillOcrCandidates(Items);
        if (candidates.Count == 0)
        {
            _main.Report(UiText.Get("NoItemsInTheCurrentFilterNeed"));
            return;
        }

        if (await ResolveActionFileLocationsAsync(candidates) is null)
        {
            return;
        }

        List<LibraryItemViewModel> withLocalFile = candidates
            .Where(item => !string.IsNullOrWhiteSpace(item.SourcePath))
            .ToList();
        if (withLocalFile.Count == 0)
        {
            _main.Report(UiText.Get("NoItemsInTheCurrentFilterNeed"));
            return;
        }

        await RunOcrForItemsAsync(withLocalFile, OcrQueuePriority.BatchCollection, UiText.Get("CompleteMissingOCR"));
    }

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
            _main.Report(UiText.Get("SelectAnItemFirst"));
            return;
        }

        IsBusy = true;
        Raise(nameof(InspectorStatus));
        LibraryItemViewModel[] selected = items.ToArray();
        string minerUToken = MinerUToken;
        try
        {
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
            Result<OcrPresetId> preset = await useCases.OcrPresets.ResolvePresetForScopeAsync(
                MainWindowViewModel.LibraryOcrPresetScope(OcrScope.Document));
            if (!_main.IsCurrentSnapshotUseCases(useCases, generation))
            {
                return;
            }

            if (preset.IsFailure)
            {
                _main.ReportError(UiText.Format("OCRPresetUnavailable", preset.ErrorMessage));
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
                        UiText.Get("ConfigureAMinerUAPITokenInSettings"));
                    _main.Report(UiText.Get("ConfigureAMinerUAPITokenInSettings"));
                    return;
                }

                _main.ReportError(result.ErrorMessage ?? UiText.Get("UnknownError"));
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
                    _main.ReportError(UiText.Format("FailedToQueueOCR", item.Title, failure.Message));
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

            string text = UiText.Format("QueuedFailedMissingSource", operation, summary.Succeeded, summary.Failed,
                summary.Skipped);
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
        MetadataBatchStatus = UiText.Format("FetchingMetadataFor0Items", itemIds.Length);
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
                        UiText.Format("FetchingMetadataForItems", progress.Completed,
                            Math.Max(progress.Total, itemIds.Length));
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
                ? UiText.Format("BatchCompleteSucceededFailed", succeeded, failed, outcome.Message)
                : UiText.Format("BatchCompleteSucceeded", Math.Max(succeeded, itemIds.Length));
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
                MetadataBatchStatus = UiText.Format("BatchCanceledProcessed", latest.Completed, itemIds.Length);
                _main.Report(MetadataBatchStatus);
            }
        }
        catch (Exception exception)
        {
            if (!_cancelMetadataBatchForLibrarySwitch && _main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                MetadataBatchStatus = UiText.Format("BatchLookupFailed", exception.Message);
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
        MetadataBatchStatus = UiText.Format("FetchingMetadataForItemsFormat", itemIds.Length);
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
                MetadataBatchStatus = UiText.Format("BatchLookupFailed", result.ErrorMessage);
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
            MetadataBatchStatus = UiText.Format("BatchCompleteUpdatedFailed", outcome.UpdatedCount, outcome.FailedCount,
                outcome.Summary);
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
                MetadataBatchStatus = UiText.Get("StoppedWaitingForBatchMetadataLookup");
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
                    UiText.Get("FailedToDeleteItems"), generation))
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
                _main.ReportError(UiText.Format("FailedToDeleteItemsFormat", result.ErrorMessage));
                return;
            }
        }

        if (fromSearch)
        {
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
        if (SelectedItems.Count == 0 || Sidebar.SelectedScope != LibrarySidebarScope.Trash ||
            IsSearchSelectionActive)
        {
            return;
        }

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
                new ConfirmDialogViewModel(UiText.Get("DeletePermanently"),
                    UiText.Format("PermanentlyDeleteSelectedItemsThisCannotBe", itemIds.Length),
                    UiText.Get("DeletePermanently"), confirmDanger: true));
            if (confirm == ConfirmDialogResult.Confirm)
            {
                await RunRemoteMutationAsync(async cases => await cases.ItemLifecycle.PurgeItemsAsync(itemIds),
                    UiText.Get("PermanentDeletionFailed"), generation);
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
            _main.Report(UiText.Get("PreparingDeletionDependencyReport"));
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
                _main.ReportError(UiText.Format("CannotGenerateDeletionReport", reportResult.ErrorMessage));
                return;
            }

            long uiStarted = Stopwatch.GetTimestamp();
            IReadOnlyList<ItemPurgeDependencyReport> reports = reportResult.Value;
            if (reports.Count != itemIds.Length ||
                reports.Select(report => report.ItemId).Distinct().Count() != itemIds.Length ||
                reports.Any(report => !titles.ContainsKey(report.ItemId)))
            {
                _main.ReportError(UiText.Get("CannotDeletePermanentlyDependencyReportDiffersFrom"));
                return;
            }

            if (reports.Any(report => report.HasActiveOcr))
            {
                _main.ReportError(UiText.Get("CannotDeletePermanentlyWhileOCRIsActive"));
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
                new ModalOperationOptions(UiText.Get("PermanentlyDeleteItems"),
                    UiText.Get("DeletingItemsAndHistory"), true),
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
                _main.ReportError(UiText.Format("PermanentDeletionFailedFormat", result.ErrorMessage));
                return;
            }

            purgeCommitted = true;
            FileAssetId[] fileAssetIds = reports.SelectMany(report => report.FileAssetIds).Distinct().ToArray();
            string completion = UiText.Format("PermanentlyDeletedItemsOriginalFilesKept", itemIds.Length);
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
                    _main.ReportError(UiText.Format("ListRefreshFailed", completion, exception.Message));
                }
            }
            catch (OperationCanceledException) when (_main.IsCurrentLibraryContext(services, generation))
            {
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
                _main.Report(UiText.Get("PermanentDeletionCanceled"));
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

    internal Func<IFileAssetGcService, IFileAssetGcService>? FileAssetGcDecorator { get; set; }

    private async Task<(string Message, bool Incomplete)> DeleteLocalFilesAfterPurgeAsync(
        HostServices services,
        AsyncOperationLifetime work,
        IReadOnlyList<FileAssetId> fileAssetIds,
        int itemCount,
        CancellationToken token)
    {
        string purged = UiText.Format("PermanentlyDeletedItems", itemCount);
        if (fileAssetIds.Count == 0)
        {
            return (UiText.Format("NoLocalFilesToDelete", purged), false);
        }

        IFileAssetGcService gc = FileAssetGcDecorator?.Invoke(services.FileAssetGc) ?? services.FileAssetGc;
        _main.Report(UiText.Format("DeletingLocalFiles", purged));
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
            return (UiText.Format("LocalFileDeletionInterruptedSomeFilesMay", purged), true);
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "item-purge-local-files");
            return (UiText.Format("LocalFileDeletionFailed", purged, exception.Message), true);
        }
    }

    internal static (string Message, bool Incomplete) DescribeLocalFileDeletion(
        string purged,
        IReadOnlyList<FileAssetId> requested,
        FileAssetGcResult result)
    {
        HashSet<FileAssetId> handled = result.Deleted.Concat(result.Failed.Select(failure => failure.FileAssetId))
            .ToHashSet();
        int retained = requested.Distinct().Count(id => !handled.Contains(id));
        string retainedText = retained > 0 ? UiText.Format("SharedOrSnapshotLinkedFilesKept", retained) : "";
        if (result.Failed.Count > 0)
        {
            return (
                UiText.Format("FailedToDeleteLocalFiles", purged, result.Failed.Count, retainedText,
                    result.Failed[0].ErrorMessage),
                true);
        }

        return (UiText.Format("DeletedLocalFiles", purged, result.Deleted.Count, retainedText), false);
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
                ? UiText.Format("MsFTSRebuildSQLite", update.Phase, update.ElapsedMilliseconds, update.FtsCacheRebuilt,
                    update.SqliteErrorCode)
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
                UiText.Get("FailedToRestoreItems"), generation);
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
            _main.ReportError(UiText.Format("FailedToRestoreItemsFormat", result.ErrorMessage));
        }
    }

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
        _main.Report(UiText.Get("ShowingRecentItems"));
    }

    private async Task SwitchToReadingModeAsync()
    {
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
            Volatile.Read(ref _refreshCompletion).TrySetResult();
        }

        base.Dispose(disposing);
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAndDrainItemPurgeAsync();
        Dispose();
        await Inspector.DisposeAsync();
        await _operationLifetime.DisposeAsync();
    }
}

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
            ? new MetadataLookupOutcome(false, result.ErrorMessage ?? UiText.Get("MetadataLookupFailedMessage"))
            : new MetadataLookupOutcome(true, UiText.Format("MetadataFetchedFrom", result.Value.Candidate.SourceId));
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
        SynchronizationContext? progressContext = SynchronizationContext.Current;
        cancellationToken.ThrowIfCancellationRequested();
        Result<MetadataBatchRunStatus> startResult =
            await metadataRuns.StartBatchAsync(itemIds, cancellationToken: cancellationToken);
        if (startResult.IsFailure)
        {
            return new MetadataLookupOutcome(false,
                startResult.ErrorMessage ?? UiText.Get("BatchMetadataLookupFailed"));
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
                    return new MetadataLookupOutcome(false,
                        statusResult.ErrorMessage ?? UiText.Get("FailedToFetchMetadataTaskStatus"));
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
                return new MetadataLookupOutcome(false, current.ErrorMessage ?? UiText.Get("BatchMetadataLookupFailed"),
                    current.Succeeded, current.Failed);
            }

            bool allSucceeded = current.Failed == 0;
            string message = allSucceeded
                ? ""
                : current.ErrorMessage ?? UiText.Format("LookupFailedForItems", current.Failed);
            return new MetadataLookupOutcome(allSucceeded, message, current.Succeeded, current.Failed);
        }
        finally
        {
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

    [ExcludeFromDerivedGeneration] public string PageCountDisplay => PageCount <= 0 ? "-" : PageCount.ToString();

    public AsyncCommand RunOcrCommand { get; }
    public AsyncCommand EditMetadataCommand { get; }
    public AsyncCommand ViewPdfCommand { get; }

    [ObservableProperty] public partial string OcrStatus { get; set; }

    [ExcludeFromDerivedGeneration] public string OcrIndexState => _primaryDocumentOcrIndexState.Value;

    [ExcludeFromDerivedGeneration] public string OcrIndexStateLabel => _primaryDocumentOcrIndexState.ChineseLabel;

    [ExcludeFromDerivedGeneration] public string OcrIndexStateDetail => _primaryDocumentOcrIndexState.Detail;

    [ObservableProperty] public partial bool HasOcrText { get; private set; }

    public void ApplyPrimaryDocumentOcrIndexState(PrimaryDocumentOcrIndexState state)
    {
        _primaryDocumentOcrIndexState = state;
        OcrStatus = state.Detail;
        Raise(nameof(OcrIndexState));
        Raise(nameof(OcrIndexStateLabel));
        Raise(nameof(OcrIndexStateDetail));
    }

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

    public void ApplyLocalFileLocation(string fileName, string sourcePath)
    {
        FileName = fileName;
        SourcePath = sourcePath;
    }
}
