using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Globalization;
using Patchouli.UI.Controls;
using Patchouli.Host.Composition;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI;

public sealed partial class MainWindow : Window
{
    private readonly bool _closeToTray;
    private readonly MainWindowViewModel _viewModel;
    private readonly CultureInfo _interfaceCulture = CultureInfo.CurrentUICulture;
    private bool _exitConfirmed;
    private bool _exitRequested;
    internal bool RestartRequested { get; private set; }
    private Func<Task<bool>>? _beforeConfirmedExit;
    private bool _startupScheduled;
    private Task _protocolNavigation = Task.CompletedTask;
    private CatStatusIndicator? _catIndicator;
    private DispatcherTimer? _geometryClampDebounce;
    private Task<bool>? _trayProbe;
    private bool _trayProbeResolving;
    private bool _trayProbeFinished;
    private bool _trayHostAvailable;

    private CatStatusIndicator? CatIndicatorControl =>
        _catIndicator ??= this.FindControl<CatStatusIndicator>("CatIndicator");

    public MainWindow()
        : this(new MainWindowViewModel(autoStartMcpServer: true, enforceRuntimeHostOwnership: true), true)
    {
    }

    public MainWindow(MainWindowViewModel viewModel)
        : this(viewModel, false)
    {
    }

    internal MainWindow(MainWindowViewModel viewModel, bool closeToTray)
        : this(viewModel, closeToTray, null)
    {
    }

    internal MainWindow(MainWindowViewModel viewModel, bool closeToTray,
        Func<Task<bool>>? trayHostProbe)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _closeToTray = closeToTray;
        _viewModel = viewModel;
        _viewModel.LanguageSaved += OnLanguageSaved;
        if (closeToTray)
        {
            Task<bool> probe = (trayHostProbe ?? TrayHostAvailability.IsAvailableAsync)();
            if (probe.IsCompletedSuccessfully)
            {
                _trayProbeFinished = true;
                _trayHostAvailable = probe.Result;
            }
            else
            {
                _trayProbe = probe;
            }
        }

        DataContext = _viewModel;
        InitializeComponent();
        Opened += OnFirstOpened;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
        if (CatIndicatorControl is { } cat)
        {
            cat.IsWindowMinimized = WindowState == WindowState.Minimized;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            if (CatIndicatorControl is { } cat)
            {
                cat.IsWindowMinimized = WindowState == WindowState.Minimized;
            }

            if (WindowState == WindowState.Normal
                && change.GetOldValue<WindowState>() == WindowState.Maximized)
            {
                Dispatcher.UIThread.Post(
                    () => ClampToWorkingArea(false),
                    DispatcherPriority.Background);
            }
        }
    }

    public async Task ShowFirstRunIfNeededAsync(bool startMcpServer = true)
    {
        await _viewModel.RunStartupAsync(startMcpServer);
    }

    internal void OpenProtocolUri(string uri)
    {
        if (_viewModel.DeviceSettingsOwner.PresentedUiPreferences.ActivateWindowOnProtocolOpen)
        {
            App.ActivateWindow(this);
        }
        else if (!IsVisible || WindowState == WindowState.Minimized)
        {
            WindowAttentionService.RequestAttention(this);
        }

        _protocolNavigation = OpenProtocolUriAfterAsync(_protocolNavigation, uri);
        _protocolNavigation.Observe("protocol-activation", "open-uri");
    }

    private async Task OpenProtocolUriAfterAsync(Task previous, string uri)
    {
        try
        {
            await previous;
            await _viewModel.OpenProtocolUriAsync(uri);
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "protocol-activation", "navigate-uri");
            _viewModel.ReportError(UiText.Format("CannotOpenReferenceLink", exception.Message));
        }
    }

    public void StartStartupAfterFirstFrame()
    {
        if (_startupScheduled)
        {
            return;
        }

        _startupScheduled = true;
        if (IsVisible)
        {
            ScheduleStartup();
            return;
        }

        Opened += OnOpened;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        Opened -= OnOpened;
        ScheduleStartup();
    }

    private void OnFirstOpened(object? sender, EventArgs e)
    {
        Opened -= OnFirstOpened;
        Screens.Changed += OnScreensChanged;
        PositionChanged += OnPositionChanged;
        Resized += OnWindowResized;
        Dispatcher.UIThread.Post(
            () => ClampToWorkingArea(true),
            DispatcherPriority.Loaded);
    }

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        ClampToWorkingArea(false);
    }

    private void OnPositionChanged(object? sender, PixelPointEventArgs e)
    {
        ScheduleGeometryClamp();
    }

    private void OnWindowResized(object? sender, WindowResizedEventArgs e)
    {
        ScheduleGeometryClamp();
    }

    private void ScheduleGeometryClamp()
    {
        if (WindowState != WindowState.Normal)
        {
            return;
        }

        _geometryClampDebounce ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(600),
            DispatcherPriority.Background,
            OnGeometryClampDebounceTick);
        _geometryClampDebounce.Stop();
        _geometryClampDebounce.Start();
    }

    private void OnGeometryClampDebounceTick(object? sender, EventArgs e)
    {
        _geometryClampDebounce?.Stop();
        ClampToWorkingArea(false);
    }

    private void ClampToWorkingArea(bool recenter)
    {
        if (WindowState != WindowState.Normal)
        {
            return;
        }

        Screen? screen;
        try
        {
            screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (screen is null)
        {
            return;
        }

        const double margin = 40;
        double scaling = screen.Scaling > 0 ? screen.Scaling : 1;
        PixelRect workingArea = screen.WorkingArea;
        double maxWidth = Math.Max(margin * 2, workingArea.Width / scaling - margin * 2);
        double maxHeight = Math.Max(margin * 2, workingArea.Height / scaling - margin * 2);
        double targetWidth = Math.Min(Width, maxWidth);
        double targetHeight = Math.Min(Height, maxHeight);

        if (targetWidth < MinWidth)
        {
            MinWidth = targetWidth;
        }

        if (targetHeight < MinHeight)
        {
            MinHeight = targetHeight;
        }

        Width = targetWidth;
        Height = targetHeight;

        Size frameExtra = FrameSize is { } frame
            ? new Size(Math.Max(0, frame.Width - Width), Math.Max(0, frame.Height - Height))
            : new Size(14, 45);
        int windowWidth = (int)Math.Ceiling((targetWidth + frameExtra.Width) * scaling);
        int windowHeight = (int)Math.Ceiling((targetHeight + frameExtra.Height) * scaling);
        int maxX = workingArea.X + Math.Max(0, workingArea.Width - windowWidth);
        int maxY = workingArea.Y + Math.Max(0, workingArea.Height - windowHeight);
        int x = recenter
            ? workingArea.X + Math.Max(0, (workingArea.Width - windowWidth) / 2)
            : Math.Clamp(Position.X, workingArea.X, Math.Max(workingArea.X, maxX));
        int y = recenter
            ? workingArea.Y + Math.Max(0, (workingArea.Height - windowHeight) / 2)
            : Math.Clamp(Position.Y, workingArea.Y, Math.Max(workingArea.Y, maxY));
        if (x != Position.X || y != Position.Y)
        {
            Position = new PixelPoint(x, y);
        }
    }

    private void ScheduleStartup()
    {
        Dispatcher.UIThread.Post(
            () => RunStartupAfterFirstFrameAsync().Observe("application-initialization", "startup-after-first-frame"),
            DispatcherPriority.Background);
    }

    private async Task RunStartupAfterFirstFrameAsync()
    {
        try
        {
            Task<Core.Results.Result> skillMaintenance =
                Task.Run(() => _viewModel.AgentSkills.UpdateUserInstallationsAsync());
            await _viewModel.RunInitialStartupAsync(false);
            HostServices.DeviceLlmCatalog
                .RefreshModelsInBackgroundAsync(new PlatformAppPaths().Resolve().CacheDirectory)
                .Observe("models-dev", "refresh");
            if (_viewModel.HasOpenRuntimeDatabase)
            {
                _viewModel.StartMcpServerInBackground();
            }

            Core.Results.Result skillResult = await skillMaintenance;
            if (skillResult.IsFailure)
            {
                _viewModel.ReportError(UiText.Format("FailedToUpdateTheUserLevelPatchouli", skillResult.ErrorMessage));
            }
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "application-initialization", "startup-after-first-frame");
            _viewModel.ReportError(UiText.Format("StartupFailed", exception.Message));
        }
    }

    public void StartMcpServerInBackground()
    {
        _viewModel.StartMcpServerInBackground();
    }

    private void OnToolbarSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel.ToolbarSearchMode.Mode == SearchMode.Settings)
        {
            switch (e.Key)
            {
                case Key.Down:
                    e.Handled = true;
                    _viewModel.MoveSettingsSearchSelection(1);
                    return;
                case Key.Up:
                    e.Handled = true;
                    _viewModel.MoveSettingsSearchSelection(-1);
                    return;
                case Key.Escape:
                    e.Handled = true;
                    _viewModel.DismissSettingsSearch();
                    return;
                case Key.Enter when _viewModel.HasSettingsSearchResults &&
                                    !(_viewModel.DeviceSettingsOwner.PresentedUiPreferences
                                          .ParseVirtualLinksInSearchBar &&
                                      _viewModel.ToolbarSearchQuery.TrimStart().StartsWith("patchouli://",
                                          StringComparison.OrdinalIgnoreCase)):
                    e.Handled = true;
                    _viewModel.AcceptSettingsSearchResultAsync()
                        .Observe("settings-search", "accept-result");
                    return;
            }
        }

        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        _viewModel.RunToolbarSearchCommand.Execute(null);
    }

    private void OnSettingsSearchResultsTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel.SelectedSettingsSearchIndex < 0)
        {
            return;
        }

        _viewModel.AcceptSettingsSearchResultAsync().Observe("settings-search", "select-result");
    }

    private void OnToolbarSearchFilterOpened(object? sender, EventArgs e)
    {
        _viewModel.LoadToolbarSearchFiltersCommand.Execute(null);
    }

    private void OnToolbarSearchFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.IsToolbarSearchFilterOpen)
        {
            e.Handled = true;
            _viewModel.IsToolbarSearchFilterOpen = false;
            ToolbarSearchFilterButton.Focus();
        }
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (e.DataTransfer.Contains(DataFormat.File)
            && PdfDragDropImporter.LooksLikePdfDrop(GetDroppedPaths(e)))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled || !e.DataTransfer.Contains(DataFormat.File))
        {
            return;
        }

        List<string> files = GetDroppedPaths(e);
        if (files.Count == 0)
        {
            return;
        }

        e.Handled = true;
        await UnexpectedExceptionBoundary.RunAsync(
            () => ImportDroppedPdfsAsync(files), "pdf-drag-drop-import");
    }

    private static List<string> GetDroppedPaths(DragEventArgs e)
    {
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        List<string> paths = [];
        if (items is null)
        {
            return paths;
        }

        foreach (IStorageItem item in items)
        {
            string? path = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private async Task ImportDroppedPdfsAsync(IReadOnlyList<string> files)
    {
        PdfDragDropImporter importer = new((await _viewModel.UseCasesAsync()).Import, _viewModel.ModalOperations,
            _viewModel.Dialogs);
        await importer.ImportAsync(files);
    }

    private void OnOcrMenuOpened(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source))
        {
            return;
        }

        UnexpectedExceptionBoundary.RunAsync(_viewModel.RefreshOcrPresetMenuAsync, "ocr-preset-menu-refresh")
            .Observe("ui-event", "ocr-preset-menu-refresh");
    }

    private void OnExtensionMenuOpened(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source))
        {
            return;
        }

        UnexpectedExceptionBoundary.RunAsync(_viewModel.RefreshExtensionMenuAsync, "extension-menu-refresh")
            .Observe("ui-event", "extension-menu-refresh");
    }

    private async void OnCopyMcpAddressClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            await _viewModel.Clipboard.SetTextAsync(_viewModel.McpEndpoint);
            _viewModel.Report(UiText.Get("MCPServiceAddressCopiedToClipboard"));
        }
        catch (Exception ex)
        {
            UnexpectedExceptions.Sink.Report(ex, "ui-event", "copy-mcp-address");
            _viewModel.Report(UiText.Format("CopyFailed", ex.Message));
        }
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (_closeToTray && !_exitRequested &&
            e.CloseReason is not WindowCloseReason.ApplicationShutdown and not WindowCloseReason.OSShutdown)
        {
            if (!_trayProbeFinished && _trayProbe is { IsCompleted: false })
            {
                e.Cancel = true;
                base.OnClosing(e);
                if (!_trayProbeResolving)
                {
                    _trayProbeResolving = true;
                    ResolveTrayProbeThenCloseAsync().Observe("window-lifecycle", "tray-probe-close");
                }

                return;
            }

            if ((_trayProbeFinished && _trayHostAvailable)
                || (!_trayProbeFinished && _trayProbe is { IsCompletedSuccessfully: true, Result: true }))
            {
                e.Cancel = true;
                _trayProbeFinished = true;
                _trayHostAvailable = true;
                Hide();
                base.OnClosing(e);
                return;
            }
        }

        if (_exitConfirmed)
        {
            base.OnClosing(e);
            return;
        }

        if (!_viewModel.HasDirtySettings && !_viewModel.HasPendingMcpSettings &&
            _beforeConfirmedExit is null)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        base.OnClosing(e);
        if (!await _viewModel.ConfirmMcpSettingsBeforeExitAsync())
        {
            ClearPendingExitAction();
            return;
        }

        if (!_viewModel.HasDirtySettings)
        {
            await CompleteConfirmedExitAsync();
            return;
        }

        ConfirmDialogResult? choice = await _viewModel.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("SaveSettingsBeforeQuitting"),
                UiText.Get("YouHaveUnsavedSettings"),
                UiText.Get("SaveAndExit"),
                UiText.Get("DiscardAndQuit")));
        if (choice == ConfirmDialogResult.Confirm)
        {
            _exitRequested = true;
            bool saved = await _viewModel.SaveDirtySettingsAsync();
            if (!saved)
            {
                ClearPendingExitAction();
                return;
            }
        }
        else if (choice != ConfirmDialogResult.Discard)
        {
            ClearPendingExitAction();
            return;
        }

        await CompleteConfirmedExitAsync();
    }

    private async Task ResolveTrayProbeThenCloseAsync()
    {
        try
        {
            _trayHostAvailable = await _trayProbe!.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            _trayHostAvailable = false;
        }

        _trayProbeFinished = true;

        if (_trayHostAvailable)
        {
            Hide();
        }
        else
        {
            Dispatcher.UIThread.Post(Close);
        }
    }

    private void OnLanguageSaved(string preference)
    {
        ConfirmLanguageRestartAsync(preference).Observe("window-lifecycle", "language-restart");
    }

    private async Task ConfirmLanguageRestartAsync(string preference)
    {
        await _viewModel.Settings.WaitForAutoSaveAsync();
        if (_exitRequested || _exitConfirmed || !IsVisible ||
            _viewModel.Settings.AppearanceSettings.SelectedLanguage.Id != preference)
        {
            return;
        }

        CultureInfo target = CultureInfo.GetCultureInfo(UiText.ResolveLanguage(preference));
        if (target.TwoLetterISOLanguageName == _interfaceCulture.TwoLetterISOLanguageName)
        {
            return;
        }

        string Bilingual(string key, string separator = " / ")
        {
            return UiText.Get(key, _interfaceCulture) + separator + UiText.Get(key, target);
        }

        ConfirmDialogViewModel dialog = new(Bilingual("LanguageChanged"), Bilingual("RestartForLanguage", "\n\n"),
            Bilingual("RestartNow"), cancelText: Bilingual("RestartLater"));
        if (await _viewModel.Dialogs.ShowDialogAsync<ConfirmDialogResult>(dialog) == ConfirmDialogResult.Confirm)
        {
            RequestExitAfterAsync(() =>
            {
                RestartRequested = true;
                return Task.FromResult(true);
            });
        }
    }

    internal void RequestExit()
    {
        _exitRequested = true;
        Close();
    }

    internal void RequestExitAfterAsync(Func<Task<bool>> beforeConfirmedExit)
    {
        ArgumentNullException.ThrowIfNull(beforeConfirmedExit);
        _beforeConfirmedExit = beforeConfirmedExit;
        RequestExit();
    }

    private async Task CompleteConfirmedExitAsync()
    {
        Func<Task<bool>>? beforeExit = _beforeConfirmedExit;
        _beforeConfirmedExit = null;
        if (beforeExit is not null)
        {
            bool proceed;
            try
            {
                proceed = await beforeExit();
            }
            catch (Exception exception)
            {
                UnexpectedExceptions.Sink.Report(exception, "update", "pre-exit-action");
                proceed = false;
            }

            if (!proceed)
            {
                _exitRequested = false;
                return;
            }
        }

        _exitConfirmed = true;
        Close();
    }

    private void ClearPendingExitAction()
    {
        _beforeConfirmedExit = null;
        _exitRequested = false;
    }

    protected override async void OnClosed(EventArgs e)
    {
        _viewModel.LanguageSaved -= OnLanguageSaved;
        try
        {
            await _viewModel.ShutdownAsync();
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "window-shutdown", "shutdown-view-model");
        }
        finally
        {
            base.OnClosed(e);
        }
    }
}
