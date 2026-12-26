using System.Collections.Specialized;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Patchouli.UI.ViewModels;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Controls;

namespace Patchouli.UI.Views;

public sealed partial class SearchResultsPage : UserControl, IWorkspaceTabPage
{
    private static readonly MethodInfo? s_detailsTableWriter = typeof(DataGrid).GetMethod(
        "OnRowDetailsVisibilityPropertyChanged",
        BindingFlags.Instance | BindingFlags.NonPublic);

    private SearchEvidenceViewModel? _search;
    private bool _isAttached;
    private bool _isActive;
    private bool _isClosed;
    private bool _pendingCollapseReset;
    private bool _pendingSlotReset;
    private bool _rowsSyncScheduled;

    static SearchResultsPage()
    {
        DataContextProperty.Changed.AddClassHandler<DataGridRow>((row, _) =>
            ApplyDetailsVisibility(row));
    }

    public SearchResultsPage()
    {
        InitializeComponent();
        FullTextGrid.AddHandler(PointerPressedEvent, OnFullTextGridPointerPressed, RoutingStrategies.Tunnel,
            true);
    }

    private void OnFullTextGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(FullTextGrid).Properties.IsRightButtonPressed ||
            e.Source is not Control source ||
            source.FindAncestorOfType<DataGridRow>(true)?.DataContext is not SearchHitItemViewModel hit)
        {
            return;
        }

        FullTextGrid.SelectedItem = hit;
        SelectHit(hit);
    }

    private void OnFullTextGridSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        SelectHit(FullTextGrid.SelectedItem as SearchHitItemViewModel);
    }

    private void OnFullTextGridContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        SelectHit(FullTextGrid.SelectedItem as SearchHitItemViewModel);
    }

    private void SelectHit(SearchHitItemViewModel? hit)
    {
        if (!_isActive || _isClosed || _search is null)
        {
            return;
        }

        if (hit is null && !_search.Shell.IsSearchSelectionActive)
        {
            return;
        }

        _search.Shell.SelectSearchHit(hit?.Item);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (!_isClosed)
        {
            _isActive = true;
            AttachSearch(DataContext as SearchEvidenceViewModel);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isActive = false;
        _isAttached = false;
        DetachSearch();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        DetachSearch();
        base.OnDataContextChanged(e);
        if (_isAttached && !_isClosed)
        {
            AttachSearch(DataContext as SearchEvidenceViewModel);
        }
    }

    public void OnTabActivated()
    {
        if (_isClosed || _isActive)
        {
            return;
        }

        _isActive = true;
        if (_pendingCollapseReset || _pendingSlotReset)
        {
            _pendingCollapseReset = false;
            _pendingSlotReset = false;
            ResetDetailsVisibilityTable();
        }

        ApplyAllRealizedRows();
        SelectHit(FullTextGrid.SelectedItem as SearchHitItemViewModel);
    }

    public void OnTabDeactivated()
    {
        _isActive = false;
        _search?.Shell.EndSearchSelection();
    }

    public void OnTabClosed()
    {
        if (_isClosed)
        {
            return;
        }

        _isClosed = true;
        _isActive = false;
        DetachSearch();
    }

    private void DetachSearch()
    {
        if (_search is null)
        {
            return;
        }

        _search.HitExpansionChanged -= OnHitExpansionChanged;
        _search.AllHitsExpansionChanged -= OnAllHitsExpansionChanged;
        _search.FullTextResults.CollectionChanged -= OnFullTextResultsChanged;
        _search.Shell.EndSearchSelection();
        _search = null;
    }

    private void AttachSearch(SearchEvidenceViewModel? search)
    {
        if (_isClosed || ReferenceEquals(_search, search))
        {
            return;
        }

        DetachSearch();
        _search = search;
        if (_search is not null)
        {
            _search.HitExpansionChanged += OnHitExpansionChanged;
            _search.AllHitsExpansionChanged += OnAllHitsExpansionChanged;
            _search.FullTextResults.CollectionChanged += OnFullTextResultsChanged;
        }
    }

    private void OnFullTextResultsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _pendingSlotReset = true;
        }

        ScheduleRealizedRowsSync();
    }

    private void OnFullTextGridLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        ScheduleRealizedRowsSync();
    }

    private void ScheduleRealizedRowsSync()
    {
        if (_rowsSyncScheduled)
        {
            return;
        }

        _rowsSyncScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rowsSyncScheduled = false;
            if (!_isActive || _isClosed)
            {
                return;
            }

            if (_pendingSlotReset)
            {
                _pendingSlotReset = false;
                ResetDetailsVisibilityTable();
            }

            ApplyAllRealizedRows();
        }, DispatcherPriority.Loaded);
    }

    private void OnFullTextGridLoaded(object? sender, RoutedEventArgs e)
    {
        ApplyColumnLayout(FullTextGrid);
        AttachSearch(DataContext as SearchEvidenceViewModel);
    }

    private void OnHitExpansionChanged(SearchHitItemViewModel hit)
    {
        if (!_isActive)
        {
            return;
        }

        ApplyAllRealizedRows();
    }

    private void OnAllHitsExpansionChanged(bool expanded)
    {
        if (!_isActive)
        {
            _pendingCollapseReset |= !expanded;
            return;
        }

        if (!expanded)
        {
            ResetDetailsVisibilityTable();
        }

        ApplyAllRealizedRows();
    }

    private void ResetDetailsVisibilityTable()
    {
        FullTextGrid.RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.VisibleWhenSelected;
        FullTextGrid.RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.Collapsed;
    }

    private void ApplyAllRealizedRows()
    {
        foreach (DataGridRow row in FullTextGrid.GetVisualDescendants().OfType<DataGridRow>())
        {
            if (row.IsVisible)
            {
                ApplyDetailsVisibility(row);
            }
        }
    }

    private static void ApplyDetailsVisibility(DataGridRow row)
    {
        if (row.OwningGrid is null || row.Index < 0 ||
            row.DataContext is not SearchHitItemViewModel hit)
        {
            return;
        }

        if (row.AreDetailsVisible != hit.IsExpanded)
        {
            row.AreDetailsVisible = hit.IsExpanded;
        }
        else
        {
            SyncDetailsTableEntry(row.OwningGrid, row.Index, hit.IsExpanded);
        }
    }

    private static void SyncDetailsTableEntry(DataGrid grid, int rowIndex, bool isVisible)
    {
        try
        {
            s_detailsTableWriter?.Invoke(grid, new object[] { rowIndex, isVisible });
        }
        catch (TargetInvocationException)
        {
        }
    }

    private void ApplyColumnLayout(DataGrid grid)
    {
        if (DataContext is not SearchEvidenceViewModel search)
        {
            return;
        }

        foreach (DataGridColumn? column in grid.Columns)
        {
            if (column is null || ColumnKey(column) is not { } key)
            {
                continue;
            }

            if (search.TryGetColumnWidth(key, out double width) && width > 0)
            {
                column.Width = new DataGridLength(width);
            }

            if (search.TryGetColumnOrder(key, out int order) && order >= 0 && order < grid.Columns.Count)
            {
                column.DisplayIndex = order;
            }
        }
    }

    private static string? ColumnKey(DataGridColumn column)
    {
        return column.Tag as string;
    }

    private async void OnCopySearchUnitEvidenceUriClick(object? sender, RoutedEventArgs e)
    {
        await UnexpectedExceptionBoundary.RunAsync(
            () => CopySearchUnitEvidenceUriAsync(sender),
            "copy-search-unit-evidence-uri");
    }

    private async Task CopySearchUnitEvidenceUriAsync(object? sender)
    {
        if (ResolveUnit(sender) is not { } unit ||
            TopLevel.GetTopLevel(this)?.DataContext is not MainWindowViewModel main)
        {
            return;
        }

        await main.SearchEvidence.CopyVersionedUriForSearchUnitAsync(unit);
    }

    private async void OnCopySearchUnitEvidenceMarkdownClick(object? sender, RoutedEventArgs e)
    {
        await UnexpectedExceptionBoundary.RunAsync(
            () => CopySearchUnitEvidenceMarkdownAsync(sender),
            "copy-search-unit-evidence-markdown");
    }

    private async Task CopySearchUnitEvidenceMarkdownAsync(object? sender)
    {
        if (ResolveUnit(sender) is not { } unit ||
            TopLevel.GetTopLevel(this)?.DataContext is not MainWindowViewModel main)
        {
            return;
        }

        await main.SearchEvidence.CopyEvidenceMarkdownForSearchUnitAsync(unit);
    }

    private async void OnExportSearchUnitEvidenceMarkdownClick(object? sender, RoutedEventArgs e)
    {
        await UnexpectedExceptionBoundary.RunAsync(
            () => ExportSearchUnitEvidenceMarkdownAsync(sender),
            "export-search-unit-evidence-markdown");
    }

    private async Task ExportSearchUnitEvidenceMarkdownAsync(object? sender)
    {
        if (ResolveUnit(sender) is not { } unit ||
            TopLevel.GetTopLevel(this)?.DataContext is not MainWindowViewModel main)
        {
            return;
        }

        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
        {
            return;
        }

        string versionedUri = main.SearchEvidence.BuildVersionedUri(unit);

        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = UiText.Get("ExportEvidenceMarkdown"),
            SuggestedFileName = "evidence.md",
            DefaultExtension = "md",
            FileTypeChoices =
            [
                new FilePickerFileType(UiText.Get("MarkdownFile")) { Patterns = ["*.md"] },
                FilePickerFileTypes.All
            ]
        });

        if (file?.Path.LocalPath is { Length: > 0 } path)
        {
            await main.ExportEvidenceMarkdownToFileAsync(versionedUri, path);
        }
    }

    private static SearchMatchedUnitViewModel? ResolveUnit(object? sender)
    {
        if (sender is not Control control)
        {
            return null;
        }

        return control.DataContext switch
        {
            SearchMatchedUnitViewModel unit => unit,
            SearchHitSnippetViewModel snippet => snippet.Unit,
            _ => null
        };
    }
}
