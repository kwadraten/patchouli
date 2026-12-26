using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Downloads;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.UI.ViewModels;

public sealed partial class OcrQueueViewModel : ViewModelBase
{
    private const string MissingQueueCapabilityMessage = "OCR queue operations are not delivered by this session.";
    private static readonly TimeSpan DefaultRefreshThrottle = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan TitleCacheTtl = TimeSpan.FromSeconds(30);
    internal const int MaxLabelledTaskPages = 16;

    private readonly IQueuePageOwner _owner;
    private readonly Func<Task<ILibraryUseCases>> _useCases;
    private readonly Func<bool>? _isRemoteSession;
    private readonly IScheduler _timingScheduler;
    private readonly IScheduler _uiScheduler;
    private readonly TimeSpan _refreshThrottle;
    private readonly SerialDisposable _queueSubscription = new();
    private readonly SerialDisposable _downloadSubscription = new();
    private readonly Dictionary<Guid, OcrQueueTaskViewModel> _downloads = new();
    private readonly HashSet<Guid> _retryingDownloads = new();
    private readonly SerialDisposable _scheduledRefresh = new();
    private ILibraryOcrQueueUseCases? _subscribedQueue;
    private readonly ObservableCollection<OcrQueueTaskViewModel> _ocrActive = new();
    private readonly ObservableCollection<OcrQueueTaskViewModel> _ocrFinished = new();
    private readonly Dictionary<Guid, OcrQueueTaskViewModel> _translations = new();
    private readonly HashSet<Guid> _hiddenTranslations = new();
    private readonly HashSet<Guid> _retriedTranslations = new();
    private readonly Dictionary<Guid, OcrQueueTaskViewModel> _metadataRuns = new();
    private readonly HashSet<Guid> _hiddenMetadataRuns = new();
    private readonly HashSet<Guid> _retriedMetadataRuns = new();
    private readonly SerialDisposable _polling = new();
    private readonly Dictionary<string, string> _translationTitles = new();
    private readonly Dictionary<string, string> _metadataItemTitles = new();
    private readonly Dictionary<string, IReadOnlyDictionary<PageId, string>> _pageLabels = new();
    private readonly Dictionary<string, DateTimeOffset> _translationTitleResolvedUtc = new();
    private readonly Dictionary<string, DateTimeOffset> _itemTitleResolvedUtc = new();
    private readonly Dictionary<string, DateTimeOffset> _pageLabelsResolvedUtc = new();
    private readonly object _ingressGate = new();
    private readonly object _refreshGate = new();
    private CancellationTokenSource? _activeLoad;
    private long _visibilityEpoch;
    private bool _refreshSuspended = true;
    private bool _refreshScheduled;
    private bool _refreshDirty;
    private bool _snapshotInFlight;
    private bool _queueDisposed;
    private bool _isDetached;
    private bool _queueUnavailable;
    private long _snapshotSequence;
    private long _completedSnapshotSequence;
    private TaskCompletionSource _snapshotCycleFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Func<ILibraryOcrQueueUseCases, ILibraryOcrQueueUseCases>? OcrQueueRowsDecorator { get; set; }

    internal void AddOcrRowForTesting(OcrQueueTaskViewModel row)
    {
        (row.IsActive ? _ocrActive : _ocrFinished).Add(row);
        ApplyTaskFilter();
    }

    [ObservableProperty] public partial int SelectedTaskTabIndex { get; set; }

    private string? _focusedTaskId;

    public string? FocusedTaskId
    {
        get => _focusedTaskId;
        set
        {
            if (_focusedTaskId != value)
            {
                _focusedTaskId = value;
                ApplyTaskFilter();
            }
        }
    }

    private enum TaskFilter
    {
        All,
        Ocr,
        Translation,
        Metadata,
        Download
    }

    private readonly Dictionary<string, TaskFilter> _taskFilters = new()
    {
        [UiText.Get("AllTasks")] = TaskFilter.All,
        ["OCR"] = TaskFilter.Ocr,
        [UiText.Get("Translation")] = TaskFilter.Translation,
        [UiText.Get("Metadata")] = TaskFilter.Metadata,
        [UiText.Get("Download")] = TaskFilter.Download
    };

    public IReadOnlyList<string> TaskTypes { get; }
    [ObservableProperty] public partial string SelectedTaskType { get; set; } = UiText.Get("AllTasks");

    partial void OnSelectedTaskTypeChanged(string value)
    {
        ApplyTaskFilter();
    }

    public void StartObserving()
    {
        lock (_refreshGate)
        {
            if (_queueDisposed)
            {
                return;
            }

            _refreshSuspended = false;
            _visibilityEpoch++;
            if (_snapshotCycleFinished.Task.IsCompleted)
            {
                _snapshotCycleFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        _polling.Disposable = Observable.Interval(TimeSpan.FromSeconds(1), _timingScheduler)
            .Subscribe(_ => RequestRefresh());
        RequestRefresh();
    }

    public void StopObserving()
    {
        lock (_refreshGate)
        {
            _refreshSuspended = true;
            _refreshDirty = true;
            _visibilityEpoch++;
            _refreshScheduled = false;
            _scheduledRefresh.Disposable = null;
            _activeLoad?.Cancel();
            _snapshotCycleFinished.TrySetResult();
        }

        _polling.Disposable = null;
    }

    internal void ApplyTaskFilter()
    {
        OcrQueueTaskViewModel[] all = _ocrActive.Concat(_ocrFinished)
            .Concat(_translations.Values)
            .Concat(_metadataRuns.Values)
            .Concat(_downloads.Values)
            .ToArray();
        string? focused = FocusedTaskId;
        foreach (OcrQueueTaskViewModel row in all)
        {
            row.IsFocused = focused is not null && row.TaskId == focused;
        }

        TaskFilter filter = _taskFilters.GetValueOrDefault(SelectedTaskType ?? "");
        OcrQueueTaskViewModel[] visible = all.Where(row =>
            filter switch
            {
                TaskFilter.Ocr => !row.IsTranslation && !row.IsMetadata && !row.IsDownload,
                TaskFilter.Translation => row.IsTranslation,
                TaskFilter.Metadata => row.IsMetadata,
                TaskFilter.Download => row.IsDownload,
                _ => true
            }).ToArray();
        SyncVisible(ActiveTaskRows, visible.Where(row => row.IsActive)
            .OrderByDescending(row => row.State == "running")
            .ThenByDescending(row => row.IsFocused)
            .ThenByDescending(row => row.SortTimestamp)
            .ThenBy(row => row.TaskId, StringComparer.Ordinal));
        SyncVisible(FinishedTaskRows, visible.Where(row => !row.IsActive)
            .OrderByDescending(row => row.SortTimestamp)
            .ThenBy(row => row.TaskId, StringComparer.Ordinal));
        HasFinishedTasks = _ocrFinished.Count > 0 || _translations.Values.Any(row => !row.IsActive) ||
                           _metadataRuns.Values.Any(row => !row.IsActive) ||
                           _downloads.Values.Any(row => !row.IsActive);
        HasRetryableTasks = _ocrFinished.Concat(_translations.Values).Concat(_metadataRuns.Values)
            .Concat(_downloads.Values)
            .Any(row => row.CanRetry);
    }

    public async Task ShowErrorsAsync(OcrQueueTaskViewModel row)
    {
        if (row.Errors.Count == 0)
        {
            return;
        }

        await _owner.Dialogs.ShowDialogAsync<bool>(
            new TaskQueueErrorsDialogViewModel(row.DocumentTitle, row.Errors.ToArray()));
    }

    private static void SyncVisible(ObservableCollection<OcrQueueTaskViewModel> target,
        IEnumerable<OcrQueueTaskViewModel> source)
    {
        OcrQueueTaskViewModel[] desired = source.ToArray();
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (int i = 0; i < desired.Length; i++)
        {
            int index = target.IndexOf(desired[i]);
            if (index < 0)
            {
                target.Insert(i, desired[i]);
            }
            else if (index != i)
            {
                target.Move(index, i);
            }
        }
    }

    internal void UpdateTranslations(IReadOnlyList<TranslationRunStatus> runs, ITranslationRunService service)
    {
        if (_isDetached)
        {
            return;
        }

        foreach (TranslationRunStatus run in runs)
        {
            if (_hiddenTranslations.Contains(run.RunId))
            {
                continue;
            }

            string title = _translationTitles.GetValueOrDefault(run.DocumentInstanceId.ToString()) ??
                           _owner.DocumentTitle(run.DocumentInstanceId.ToString()) ??
                           run.DocumentInstanceId.ToString();
            if (!_translations.TryGetValue(run.RunId, out OcrQueueTaskViewModel? row))
            {
                int generation = _owner.LibraryGeneration;
                ITranslationTaskControls? controls = service as ITranslationTaskControls;
                row = new OcrQueueTaskViewModel(run, title, async () =>
                    {
                        if (_owner.LibraryGeneration != generation || !_translations.ContainsKey(run.RunId))
                        {
                            return;
                        }

                        Result<TranslationRunStatus> result = await Task.Run(() => service.CancelAsync(run.RunId));
                        if (_owner.LibraryGeneration != generation)
                        {
                            return;
                        }

                        if (result.IsFailure)
                        {
                            _owner.ReportError(UiText.Format("FailedToCancelTranslation", result.ErrorMessage));
                        }

                        await RefreshAfterControlAsync();
                    }, controls is null ? null : () => ControlTranslationAsync(run.RunId, generation, controls, true),
                    controls is null ? null : () => ControlTranslationAsync(run.RunId, generation, controls, false),
                    controls is null ? null : () => RetryTranslationAsync(run.RunId, generation, controls));
                _translations.Add(run.RunId, row);
            }

            row.RetryStarted = _retriedTranslations.Contains(run.RunId);
            row.UpdateTranslation(run, title);
        }

        ApplyTaskFilter();
    }

    private async Task ControlTranslationAsync(Guid runId, int generation, ITranslationTaskControls controls,
        bool paused)
    {
        if (_owner.LibraryGeneration != generation || !_translations.ContainsKey(runId))
        {
            return;
        }

        Result result = await Task.Run(() => controls.SetPausedAsync(paused, runId));
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsFailure)
        {
            _owner.ReportError(UiText.Format("TranslationTaskOperationFailed", result.ErrorMessage));
        }

        await RefreshAfterControlAsync();
    }

    private async Task RetryTranslationAsync(Guid runId, int generation, ITranslationTaskControls controls)
    {
        if (_owner.LibraryGeneration != generation || !_translations.ContainsKey(runId))
        {
            return;
        }

        Result<TranslationRunStatus> result = await Task.Run(() => controls.RetryAsync(runId));
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsSuccess)
        {
            _retriedTranslations.Add(runId);
        }
        else
        {
            _owner.ReportError(UiText.Format("FailedToRetryTranslation", result.ErrorMessage));
        }

        await RefreshAfterControlAsync();
    }

    internal void UpdateMetadataRuns(IReadOnlyList<MetadataBatchRunStatus> runs, IMetadataRunService service)
    {
        if (_isDetached)
        {
            return;
        }

        foreach (MetadataBatchRunStatus run in runs)
        {
            if (_hiddenMetadataRuns.Contains(run.TaskId))
            {
                continue;
            }

            string title;
            if (run.Total == 1 && run.Items.Count > 0)
            {
                string itemKey = run.Items[0].ItemId.ToString();
                title = _metadataItemTitles.GetValueOrDefault(itemKey)
                        ?? _owner.ItemTitle(itemKey)
                        ?? UiText.Format("MetadataLookup", run.Items[0].ItemId);
            }
            else
            {
                title = UiText.Format("BatchMetadataLookupItems", run.Total);
            }

            if (!_metadataRuns.TryGetValue(run.TaskId, out OcrQueueTaskViewModel? row))
            {
                int generation = _owner.LibraryGeneration;
                row = new OcrQueueTaskViewModel(run, title, async () =>
                    {
                        if (_owner.LibraryGeneration != generation || !_metadataRuns.ContainsKey(run.TaskId))
                        {
                            return;
                        }

                        Result<MetadataBatchRunStatus> result = await Task.Run(() => service.CancelAsync(run.TaskId));
                        if (_owner.LibraryGeneration != generation)
                        {
                            return;
                        }

                        if (result.IsFailure)
                        {
                            _owner.ReportError(UiText.Format("FailedToCancelMetadataTask", result.ErrorMessage));
                        }

                        await RefreshAfterControlAsync();
                    },
                    () => RetryMetadataAsync(run.TaskId, generation, service));
                _metadataRuns.Add(run.TaskId, row);
            }

            row.RetryStarted = _retriedMetadataRuns.Contains(run.TaskId);
            row.UpdateMetadata(run, title);
        }

        ApplyTaskFilter();
    }

    private async Task RetryMetadataAsync(Guid taskId, int generation, IMetadataRunService service)
    {
        if (_owner.LibraryGeneration != generation || !_metadataRuns.ContainsKey(taskId))
        {
            return;
        }

        Result<MetadataBatchRunStatus> result = await Task.Run(() => service.RetryAsync(taskId));
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsSuccess)
        {
            _retriedMetadataRuns.Add(taskId);
        }
        else
        {
            _owner.ReportError(UiText.Format("FailedToRetryMetadataTask", result.ErrorMessage));
        }

        await RefreshAfterControlAsync();
    }

    private async Task ApplyTranslationControlAsync(ILibraryUseCases useCases, int generation,
        Func<ITranslationTaskControls, Task<Result>> action)
    {
        if (useCases.Kind != LibrarySessionKind.Local || !_owner.IsCurrentLibraryContext(useCases, generation))
        {
            return;
        }

        IDeviceQueueContext services = await _owner.ServicesAsync();
        if (_owner.IsCurrentLibraryContext(services, generation) &&
            services.TranslationRuns is ITranslationTaskControls controls)
        {
            Result result = await Task.Run(() => action(controls));
            if (!_owner.IsCurrentLibraryContext(services, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                _owner.ReportError(UiText.Format("TranslationTaskOperationFailed", result.ErrorMessage));
            }
        }
    }

    public OcrQueueViewModel(MainWindowViewModel main)
        : this(main,
            TaskPoolScheduler.Default,
            SynchronizationContext.Current is { } synchronizationContext
                ? new SynchronizationContextScheduler(synchronizationContext)
                : new AvaloniaDispatcherScheduler())
    {
    }

    private sealed class AvaloniaDispatcherScheduler : IScheduler
    {
        public DateTimeOffset Now => DateTimeOffset.Now;

        public IDisposable Schedule<TState>(TState state,
            Func<IScheduler, TState, IDisposable> action)
        {
            CancellationDisposable cancelled = new();
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (!cancelled.Token.IsCancellationRequested)
                {
                    action(this, state);
                }
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cancelled.Token.IsCancellationRequested)
                    {
                        action(this, state);
                    }
                });
            }

            return cancelled;
        }

        public IDisposable Schedule<TState>(TState state, TimeSpan dueTime,
            Func<IScheduler, TState, IDisposable> action)
        {
            if (dueTime <= TimeSpan.Zero)
            {
                return Schedule(state, action);
            }

            CancellationDisposable cancelled = new();
            DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = dueTime };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!cancelled.Token.IsCancellationRequested)
                {
                    action(this, state);
                }
            };
            timer.Start();
            return Disposable.Create(() =>
            {
                cancelled.Dispose();
                Dispatcher.UIThread.Post(timer.Stop);
            });
        }

        public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime,
            Func<IScheduler, TState, IDisposable> action)
        {
            return Schedule(state, dueTime - Now, action);
        }
    }

    internal OcrQueueViewModel(MainWindowViewModel main, IScheduler timingScheduler, IScheduler uiScheduler,
        TimeSpan? refreshThrottle = null)
        : this(main.UseCasesAsync, new NativePageOwner(main), timingScheduler, uiScheduler, refreshThrottle,
            () => main.IsRemoteSession)
    {
    }

    public OcrQueueViewModel(Func<Task<ILibraryUseCases>> useCases, IQueuePageOwner owner)
        : this(useCases, owner, TaskPoolScheduler.Default,
            SynchronizationContext.Current is { } context
                ? new SynchronizationContextScheduler(context)
                : new AvaloniaDispatcherScheduler())
    {
    }

    internal OcrQueueViewModel(Func<Task<ILibraryUseCases>> useCases, IQueuePageOwner owner, IScheduler timingScheduler,
        IScheduler uiScheduler, TimeSpan? refreshThrottle = null, Func<bool>? isRemoteSession = null)
    {
        using IDisposable commandActivityTracker = AsyncCommand.UseActivityTracker(owner.ActivityTracker);
        _owner = owner;
        TaskTypes = _taskFilters.Keys.ToArray();
        _useCases = useCases;
        _isRemoteSession = isRemoteSession;
        _timingScheduler = timingScheduler;
        _uiScheduler = uiScheduler;
        _refreshThrottle = refreshThrottle ?? DefaultRefreshThrottle;

        Register(_queueSubscription);
        Register(_downloadSubscription);
        Register(_polling);
        Register(_scheduledRefresh);

        RefreshCommand = new AsyncCommand(() => RefreshAsync());
        EnqueueTestCommand = new AsyncCommand(EnqueueTestTaskAsync, () => !_queueUnavailable);
        StartCommand = new AsyncCommand(StartAsync, () => !_queueUnavailable && IsQueueStopped);
        StopCommand = new AsyncCommand(StopAsync, () => !_queueUnavailable && IsQueueRunning);
        PauseGlobalCommand = new AsyncCommand(() => PauseAsync("global"),
            () => !_queueUnavailable && IsGloballyResumed);
        ResumeGlobalCommand = new AsyncCommand(() => ResumeAsync("global"),
            () => !_queueUnavailable && IsGloballyPaused);
        ClearFinishedCommand = new AsyncCommand(ClearFinishedAsync, () => HasFinishedTasks);
        RetryFailedCommand = new AsyncCommand(RetryFailedAsync, () => HasRetryableTasks);

        IObservable<Unit> activeRowsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => ActiveTaskRows.CollectionChanged += h,
                h => ActiveTaskRows.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        activeRowsChanged
            .Select(_ => ActiveTaskRows.Count)
            .BindOutput(this, count => ActiveTaskCount = count, ImmediateScheduler.Instance, null, true,
                ActiveTaskRows.Count);

        activeRowsChanged
            .Select(_ => UiText.Format("Active", ActiveTaskRows.Count))
            .BindOutput(this, header => ActiveTabHeader = header, ImmediateScheduler.Instance, null, true,
                UiText.Format("Active", ActiveTaskRows.Count));

        activeRowsChanged
            .Select(_ => ActiveTaskRows.Count > 0)
            .BindOutput(this, has => HasActiveTasks = has, ImmediateScheduler.Instance, null, true,
                ActiveTaskRows.Count > 0);

        activeRowsChanged
            .Select(_ => ActiveTaskRows.Count == 0)
            .BindOutput(this, no => NoActiveTasks = no, ImmediateScheduler.Instance, null, true,
                ActiveTaskRows.Count == 0);

        IObservable<Unit> finishedRowsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => FinishedTaskRows.CollectionChanged += h,
                h => FinishedTaskRows.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        finishedRowsChanged
            .Select(_ => FinishedTaskRows.Count)
            .BindOutput(this, count => FinishedTaskCount = count, ImmediateScheduler.Instance, null, true,
                FinishedTaskRows.Count);

        finishedRowsChanged
            .Select(_ => UiText.Format("CompletedFormat", FinishedTaskRows.Count))
            .BindOutput(this, header => FinishedTabHeader = header, ImmediateScheduler.Instance, null, true,
                UiText.Format("CompletedFormat", FinishedTaskRows.Count));

        finishedRowsChanged
            .Select(_ => FinishedTaskRows.Count == 0)
            .BindOutput(this, no => NoFinishedTasks = no, ImmediateScheduler.Instance, null, true,
                FinishedTaskRows.Count == 0);

        finishedRowsChanged
            .Select(_ => FinishedTaskRows.Count > 0)
            .BindOutput(this, has => HasFinishedTasks = has, ImmediateScheduler.Instance, null, true,
                FinishedTaskRows.Count > 0);

        finishedRowsChanged
            .Select(_ => FinishedTaskRows.Any(row => row.CanRetry))
            .BindOutput(this, retryable => HasRetryableTasks = retryable, ImmediateScheduler.Instance, null, true,
                FinishedTaskRows.Any(row => row.CanRetry));
    }

    [ObservableProperty] public partial string StatusSummary { get; private set; } = "";

    [ObservableProperty] public partial bool IsQueueRunning { get; internal set; }

    partial void OnIsQueueRunningChanged(bool value)
    {
        StartCommand?.NotifyCanExecuteChanged();
        StopCommand?.NotifyCanExecuteChanged();
    }

    public bool IsQueueStopped => !IsQueueRunning;

    [ObservableProperty] public partial bool IsGloballyPaused { get; internal set; }

    partial void OnIsGloballyPausedChanged(bool value)
    {
        PauseGlobalCommand?.NotifyCanExecuteChanged();
        ResumeGlobalCommand?.NotifyCanExecuteChanged();
    }

    public bool IsGloballyResumed => !IsGloballyPaused;

    public ObservableCollection<OcrQueueTaskViewModel> ActiveTaskRows { get; } = new();
    public ObservableCollection<OcrQueueTaskViewModel> FinishedTaskRows { get; } = new();

    [ObservableProperty] public partial int ActiveTaskCount { get; private set; }

    [ObservableProperty] public partial int FinishedTaskCount { get; private set; }

    [ObservableProperty] public partial string ActiveTabHeader { get; private set; } = UiText.Format("Active", 0);

    [ObservableProperty]
    public partial string FinishedTabHeader { get; private set; } = UiText.Format("CompletedFormat", 0);

    [ObservableProperty] public partial bool HasActiveTasks { get; private set; }

    [ObservableProperty] public partial bool NoActiveTasks { get; private set; } = true;

    [ObservableProperty] public partial bool HasFinishedTasks { get; private set; }

    partial void OnHasFinishedTasksChanged(bool value)
    {
        ClearFinishedCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial bool NoFinishedTasks { get; private set; } = true;

    [ObservableProperty] public partial bool HasRetryableTasks { get; private set; }

    partial void OnHasRetryableTasksChanged(bool value)
    {
        RetryFailedCommand?.NotifyCanExecuteChanged();
    }

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand EnqueueTestCommand { get; }
    public AsyncCommand StartCommand { get; }
    public AsyncCommand StopCommand { get; }
    public AsyncCommand PauseGlobalCommand { get; }
    public AsyncCommand ResumeGlobalCommand { get; }
    public AsyncCommand ClearFinishedCommand { get; }
    public AsyncCommand RetryFailedCommand { get; }

    private async Task EnqueueTestTaskAsync()
    {
        int generation = _owner.LibraryGeneration;
        ILibraryOcrQueueUseCases? queue = await GetQueueAsync();
        if (queue is null)
        {
            return;
        }

        Result<QueueTaskData> result = await Task.Run(() => queue.EnqueueTestPagesAsync(
            DocumentInstanceId.New(), OcrPresetId.New(), [PageId.New()], "user_started_document"));
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsSuccess)
        {
            _owner.Report(UiText.Get("MockOCRTaskQueued"));
        }
        else
        {
            ReportQueueFailure(UiText.Get("FailedToQueueMockOCRTask"), result.ErrorCode, result.ErrorMessage);
        }

        await RefreshAfterControlAsync();
    }

    private Task StartAsync()
    {
        return SetQueueRunningAsync(true);
    }

    private Task StopAsync()
    {
        return SetQueueRunningAsync(false);
    }

    private async Task SetQueueRunningAsync(bool running)
    {
        ILibraryUseCases available = await _useCases();
        int generation = _owner.LibraryGeneration;
        ILibraryOcrQueueUseCases? queue = GetQueue(available, generation);
        if (queue is null)
        {
            return;
        }

        Result result = await Task.Run(() => running ? queue.StartAsync() : queue.StopAsync());
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsSuccess)
        {
            await ApplyTranslationControlAsync(available, generation,
                controls => controls.SetQueueRunningAsync(running));
            if (_owner.LibraryGeneration != generation)
            {
                return;
            }

            _owner.Report(running ? UiText.Get("TaskQueueStarted") : UiText.Get("TaskQueueStopped"));
        }
        else
        {
            ReportQueueFailure(running ? UiText.Get("FailedToStartTaskQueue") : UiText.Get("FailedToStopTaskQueue"),
                result.ErrorCode, result.ErrorMessage);
        }

        await RefreshAfterControlAsync();
    }

    private async Task RetryFailedAsync()
    {
        ILibraryUseCases available = await _useCases();
        int generation = _owner.LibraryGeneration;
        IDeviceQueueContext? services = available.Kind == LibrarySessionKind.Local
            ? await _owner.ServicesAsync()
            : null;
        if (!IsCurrentQueueContext(available, services, generation))
        {
            return;
        }

        int retried = 0;
        int failed = 0;
        if (services is not null)
        {
            foreach (Guid id in _downloads.Where(pair => pair.Value.CanRetry).Select(pair => pair.Key).ToArray())
            {
                await RetryDownloadAsync(id, generation, services);

                if (!_owner.IsCurrentLibraryContext(services, generation))
                {
                    return;
                }

                if (_downloads.TryGetValue(id, out OcrQueueTaskViewModel? row) && row.RetryStarted)
                {
                    retried++;
                }
                else
                {
                    failed++;
                }
            }
        }

        ILibraryOcrQueueUseCases? queue = GetQueue(available, generation);
        if (queue is null && services is null)
        {
            return;
        }

        if (queue is not null)
        {
            Result<IReadOnlyList<QueueTaskData>> tasks =
                await Task.Run(() => queue.ListTasksAsync());
            if (!IsCurrentQueueContext(available, services, generation))
            {
                return;
            }

            if (tasks.IsFailure)
            {
                ReportQueueFailure(UiText.Get("CannotReadFailedOCRTasks"), tasks.ErrorCode, tasks.ErrorMessage);
                if (services is null)
                {
                    await RefreshAfterControlAsync();
                    return;
                }
            }
            else
            {
                foreach (QueueTaskData task in tasks.Value.Where(task =>
                             task.State is "failed" or "blocked"))
                {
                    Result<QueueTaskData> result = await Task.Run(() => queue.RetryTaskAsync(task.TaskId));
                    if (!IsCurrentQueueContext(available, services, generation))
                    {
                        return;
                    }

                    if (result.IsSuccess)
                    {
                        retried++;
                    }
                    else
                    {
                        failed++;
                    }
                }
            }
        }

        if (services?.TranslationRuns is ITranslationTaskControls controls)
        {
            foreach (Guid id in _translations.Where(pair => pair.Value.CanRetry).Select(pair => pair.Key).ToArray())
            {
                Result<TranslationRunStatus> result = await Task.Run(() => controls.RetryAsync(id));
                if (!IsCurrentQueueContext(available, services, generation))
                {
                    return;
                }

                if (result.IsSuccess)
                {
                    _retriedTranslations.Add(id);
                    retried++;
                }
                else
                {
                    failed++;
                }
            }
        }

        if (services is not null)
        {
            foreach (Guid id in _metadataRuns.Where(pair => pair.Value.CanRetry).Select(pair => pair.Key).ToArray())
            {
                Result<MetadataBatchRunStatus> result = await Task.Run(() => services.MetadataRuns.RetryAsync(id));
                if (!_owner.IsCurrentLibraryContext(services, generation))
                {
                    return;
                }

                if (result.IsSuccess)
                {
                    _retriedMetadataRuns.Add(id);
                    retried++;
                }
                else
                {
                    failed++;
                }
            }
        }

        _owner.Report(failed == 0
            ? UiText.Format("RequeuedFailedOrBlockedTasks", retried)
            : UiText.Format("RequeueResultsSucceededFailed", retried, failed));
        await RefreshAfterControlAsync();
    }

    internal async Task RetryAsync(string taskId)
    {
        ILibraryOcrQueueUseCases? queue = await GetQueueAsync();
        if (queue is null)
        {
            return;
        }

        int generation = _owner.LibraryGeneration;
        try
        {
            Result<QueueTaskData> result = await Task.Run(() => queue.RetryTaskAsync(OcrQueueTaskId.Parse(taskId)));
            if (_owner.LibraryGeneration != generation)
            {
                return;
            }

            if (result.IsSuccess)
            {
                _owner.Report(UiText.Get("OCRTaskRequeued"));
            }
            else
            {
                ReportQueueFailure(UiText.Get("FailedToRetryOCRTask"), result.ErrorCode, result.ErrorMessage);
            }
        }
        catch (Exception exception)
        {
            _owner.ReportError(UiText.Format("FailedToRetryOCRTaskFormat", exception.Message));
        }

        await RefreshAfterControlAsync();
    }

    private async Task ClearFinishedAsync()
    {
        ILibraryUseCases available = await _useCases();
        int generation = _owner.LibraryGeneration;
        IDeviceQueueContext? services = available.Kind == LibrarySessionKind.Local
            ? await _owner.ServicesAsync()
            : null;
        if (!IsCurrentQueueContext(available, services, generation) ||
            (services is not null && !await ClearFinishedDownloadsAsync(services, generation)))
        {
            return;
        }

        ILibraryOcrQueueUseCases? queue = GetQueue(available, generation);
        if (!IsCurrentQueueContext(available, services, generation) || (queue is null && services is null))
        {
            return;
        }

        if (queue is not null)
        {
            Result result = await queue.ClearFinishedAsync();
            if (!IsCurrentQueueContext(available, services, generation))
            {
                return;
            }

            if (result.IsFailure)
            {
                ReportQueueFailure(UiText.Get("FailedToClearCompletedOCRTasks"), result.ErrorCode, result.ErrorMessage);
            }
        }

        if (services is not null)
        {
            foreach (Guid id in _translations.Where(pair => !pair.Value.IsActive).Select(pair => pair.Key).ToArray())
            {
                _hiddenTranslations.Add(id);
                _translations.Remove(id);
            }

            foreach (Guid id in _metadataRuns.Where(pair => !pair.Value.IsActive).Select(pair => pair.Key).ToArray())
            {
                _hiddenMetadataRuns.Add(id);
                _metadataRuns.Remove(id);
            }
        }

        ApplyTaskFilter();
        _owner.Report(UiText.Get("CompletedTasksCleared"));
        await RefreshAfterControlAsync();
    }

    internal async Task PauseAsync(string scope, string? target = null)
    {
        ILibraryUseCases available = await _useCases();
        int generation = _owner.LibraryGeneration;
        ILibraryOcrQueueUseCases? queue = GetQueue(available, generation);
        if (queue is null)
        {
            return;
        }

        Result result = await Task.Run(() => queue.PauseAsync(scope, target));
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsSuccess && scope == "global")
        {
            await ApplyTranslationControlAsync(available, generation, controls => controls.SetPausedAsync(true));
        }

        if (!_owner.IsCurrentLibraryContext(available, generation))
        {
            return;
        }

        if (result.IsSuccess)
        {
            _owner.Report(UiText.Format("Paused", DescribePauseScope(scope)));
        }
        else
        {
            ReportQueueFailure(UiText.Get("PauseFailed"), result.ErrorCode, result.ErrorMessage);
        }

        await RefreshAfterControlAsync();
    }

    internal async Task ResumeAsync(string scope, string? target = null)
    {
        ILibraryUseCases available = await _useCases();
        int generation = _owner.LibraryGeneration;
        ILibraryOcrQueueUseCases? queue = GetQueue(available, generation);
        if (queue is null)
        {
            return;
        }

        Result result = await Task.Run(() => queue.ResumeAsync(scope, target));
        if (_owner.LibraryGeneration != generation)
        {
            return;
        }

        if (result.IsSuccess && scope == "global")
        {
            await ApplyTranslationControlAsync(available, generation, controls => controls.SetPausedAsync(false));
        }

        if (!_owner.IsCurrentLibraryContext(available, generation))
        {
            return;
        }

        if (result.IsSuccess)
        {
            _owner.Report(UiText.Format("Resumed", DescribePauseScope(scope)));
        }
        else
        {
            ReportQueueFailure(UiText.Get("ResumeFailed"), result.ErrorCode, result.ErrorMessage);
        }

        await RefreshAfterControlAsync();
    }

    internal async Task CancelAsync(string taskId)
    {
        ILibraryOcrQueueUseCases? queue = await GetQueueAsync();
        if (queue is null)
        {
            return;
        }

        try
        {
            int generation = _owner.LibraryGeneration;
            Result result = await Task.Run(() => queue.CancelTaskAsync(OcrQueueTaskId.Parse(taskId)));
            if (_owner.LibraryGeneration != generation)
            {
                return;
            }

            if (result.IsSuccess)
            {
                _owner.Report(UiText.Get("TaskCancellationRequested"));
            }
            else
            {
                ReportQueueFailure(UiText.Get("FailedToCancelTask"), result.ErrorCode, result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _owner.ReportError(UiText.Format("FailedToCancelTaskFormat", ex.Message));
        }

        await RefreshAfterControlAsync();
    }

    private async Task RefreshAfterControlAsync()
    {
        long requested;
        lock (_refreshGate)
        {
            requested = _snapshotSequence + 1;
        }

        await RefreshAsync();
        while (true)
        {
            Task finished;
            lock (_refreshGate)
            {
                if (_queueDisposed || _refreshSuspended || _completedSnapshotSequence >= requested)
                {
                    return;
                }

                finished = _snapshotCycleFinished.Task;
            }

            await finished;
        }
    }

    public async Task RefreshAsync()
    {
        lock (_refreshGate)
        {
            if (_queueDisposed || _refreshSuspended)
            {
                _refreshDirty = true;
                return;
            }

            if (_snapshotInFlight)
            {
                _refreshDirty = true;
                return;
            }

            _snapshotInFlight = true;
            _refreshDirty = false;
        }

        await RunSnapshotCycleAsync();
    }

    private void RequestRefresh()
    {
        lock (_refreshGate)
        {
            _refreshDirty = true;
            if (_refreshSuspended || _queueDisposed || _refreshScheduled || _snapshotInFlight)
            {
                return;
            }

            _refreshScheduled = true;
        }

        _scheduledRefresh.Disposable = _timingScheduler.Schedule(_refreshThrottle, OnRefreshScheduledTick);
    }

    private void OnRefreshScheduledTick()
    {
        lock (_refreshGate)
        {
            _refreshScheduled = false;
            _scheduledRefresh.Disposable = null;
            if (_refreshSuspended || _queueDisposed || _snapshotInFlight)
            {
                return;
            }

            _snapshotInFlight = true;
            _refreshDirty = false;
        }

        _uiScheduler.Schedule(BeginSnapshotCycle);
    }

    private void BeginSnapshotCycle()
    {
        lock (_refreshGate)
        {
            if (_refreshSuspended || _queueDisposed)
            {
                _snapshotInFlight = false;
                return;
            }
        }

        if (!_owner.HasOpenRuntimeDatabase && _isRemoteSession?.Invoke() != true)
        {
            lock (_refreshGate)
            {
                _snapshotInFlight = false;
                _refreshDirty = true;
            }

            return;
        }

        RunSnapshotCycleCoreAsync().Observe("ocr-queue-ui", "queue-snapshot");
    }

    private Task RunSnapshotCycleAsync()
    {
        TaskCompletionSource<object?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiScheduler.Schedule(() =>
        {
            RunSnapshotCycleCoreAsync().ContinueWith(task =>
                {
                    if (task.IsCanceled)
                    {
                        completion.TrySetCanceled();
                    }
                    else if (task.Exception is { } exception)
                    {
                        completion.TrySetException(exception.InnerException ?? exception);
                    }
                    else
                    {
                        completion.TrySetResult(null);
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        });
        return completion.Task;
    }

    private Task<T> OnUiAsync<T>(Func<T> action)
    {
        TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiScheduler.Schedule(() =>
        {
            try
            {
                completion.TrySetResult(action());
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task;
    }

    private async Task RunSnapshotCycleCoreAsync()
    {
        CancellationTokenSource? load = new();
        try
        {
            long epoch = await OnUiAsync(() =>
            {
                lock (_refreshGate)
                {
                    if (_refreshSuspended || _queueDisposed)
                    {
                        return -1L;
                    }

                    _isDetached = false;
                    _activeLoad = load;
                    _snapshotSequence++;
                    return _visibilityEpoch;
                }
            }).ConfigureAwait(false);
            if (epoch < 0)
            {
                return;
            }

            ILibraryUseCases useCases = await _useCases().ConfigureAwait(false);
            IDeviceQueueContext? services = useCases.Kind == LibrarySessionKind.Local
                ? await _owner.ServicesAsync().ConfigureAwait(false)
                : null;
            QueueSnapshotContext? context = await OnUiAsync(() =>
            {
                int generation = _owner.LibraryGeneration;
                lock (_refreshGate)
                {
                    if (_refreshSuspended || _queueDisposed || _visibilityEpoch != epoch ||
                        !ReferenceEquals(_activeLoad, load))
                    {
                        return null;
                    }
                }

                if (!IsCurrentQueueContext(useCases, services, generation))
                {
                    return null;
                }

                if (services is not null)
                {
                    SubscribeDownloads(services, generation);
                }

                return new QueueSnapshotContext(
                    services, useCases,
                    generation,
                    epoch,
                    new Dictionary<string, DateTimeOffset>(_translationTitleResolvedUtc,
                        StringComparer.Ordinal),
                    new Dictionary<string, DateTimeOffset>(_itemTitleResolvedUtc,
                        StringComparer.Ordinal),
                    new Dictionary<string, DateTimeOffset>(_pageLabelsResolvedUtc,
                        StringComparer.Ordinal),
                    OcrQueueRowsDecorator);
            }).ConfigureAwait(false);
            if (context is null)
            {
                return;
            }

            OcrQueueSnapshot snapshot;
            CancellationToken loadToken = load.Token;
            snapshot = await Task.Run(() => LoadSnapshotAsync(context, loadToken))
                .ConfigureAwait(false);

            await OnUiAsync(() =>
            {
                ApplySnapshot(context, snapshot);
                return true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_refreshGate)
            {
                _refreshDirty = true;
            }
        }
        catch (Exception exception)
        {
            await OnUiAsync(() =>
            {
                _owner.ReportError(UiText.Format("FailedToRefreshOCRQueue", exception.Message));
                return true;
            }).ConfigureAwait(false);
        }
        finally
        {
            CompleteSnapshotCycle(load);
        }
    }

    private void CompleteSnapshotCycle(CancellationTokenSource? load)
    {
        bool scheduleNext;
        TaskCompletionSource finished;
        lock (_refreshGate)
        {
            if (ReferenceEquals(_activeLoad, load))
            {
                _activeLoad = null;
            }

            load?.Dispose();
            _completedSnapshotSequence = _snapshotSequence;
            finished = _snapshotCycleFinished;
            _snapshotCycleFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _snapshotInFlight = false;
            scheduleNext = _refreshDirty && !_refreshSuspended && !_queueDisposed;
            if (scheduleNext)
            {
                _refreshDirty = false;
                _refreshScheduled = true;
            }
        }

        finished.TrySetResult();
        if (scheduleNext)
        {
            _scheduledRefresh.Disposable =
                _timingScheduler.Schedule(_refreshThrottle, OnRefreshScheduledTick);
        }
    }

    private static async Task<OcrQueueSnapshot> LoadSnapshotAsync(
        QueueSnapshotContext context, CancellationToken cancellationToken)
    {
        IDeviceQueueContext? services = context.Services;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DownloadQueueRowData> downloads = [];
        IReadOnlyList<TranslationRunStatus>? translations = null;
        string? translationsError = null;
        IReadOnlyList<MetadataBatchRunStatus>? metadataRuns = null;
        string? metadataError = null;
        if (services is not null)
        {
            downloads = ReadDownloads(services);
            Result<IReadOnlyList<TranslationRunStatus>> translationResult =
                await services.TranslationRuns.ListAsync(cancellationToken);
            if (translationResult.IsSuccess)
            {
                translations = translationResult.Value;
            }
            else
            {
                translationsError = translationResult.ErrorMessage;
            }

            Result<IReadOnlyList<MetadataBatchRunStatus>> metadataResult =
                await services.MetadataRuns.ListAsync(cancellationToken);
            if (metadataResult.IsSuccess)
            {
                metadataRuns = metadataResult.Value;
            }
            else
            {
                metadataError = metadataResult.ErrorMessage;
            }
        }

        QueueStatusData? status = null;
        IReadOnlyList<QueueRowData>? activeRows = null;
        IReadOnlyList<QueueRowData>? finishedRows = null;
        string? rowsError = null;
        Dictionary<OcrQueueTaskId, QueueStageData> stages = new();
        Dictionary<OcrQueueTaskId, DateTimeOffset> finishedAt = new();
        Dictionary<string, string> translationTitles = new(StringComparer.Ordinal);
        Dictionary<string, string> itemTitles = new(StringComparer.Ordinal);
        Dictionary<string, IReadOnlyDictionary<PageId, string>> pageLabels = new(StringComparer.Ordinal);

        ILibraryOcrQueueUseCases? queue = context.UseCases.Capabilities.OcrQueue ? context.UseCases.OcrQueue : null;
        Result<QueueReadData> queueResult = queue is null
            ? Result<QueueReadData>.Failure(SessionErrorCodes.CapabilityUnavailable, MissingQueueCapabilityMessage)
            : await (context.RowServiceDecorator?.Invoke(queue) ?? queue).ReadAsync(cancellationToken);
        if (queueResult.IsSuccess)
        {
            status = queueResult.Value.Status;
            rowsError = queueResult.Value.StatusError ?? queueResult.Value.RowsError;
            stages = new Dictionary<OcrQueueTaskId, QueueStageData>(queueResult.Value.Stages);
            finishedAt = new Dictionary<OcrQueueTaskId, DateTimeOffset>(queueResult.Value.FinishedAt);
            if (queueResult.Value.Rows is { } rawRows)
            {
                Dictionary<OcrQueueTaskId, QueueRowData> uniqueRows = new();
                foreach (QueueRowData row in rawRows)
                {
                    if (!uniqueRows.TryGetValue(row.TaskId, out QueueRowData? existing) ||
                        row.Task.UpdatedAt >= existing.Task.UpdatedAt)
                    {
                        uniqueRows[row.TaskId] = row;
                    }
                }

                activeRows = uniqueRows.Values.Where(row => IsActiveState(row.Task.State)).ToArray();
                finishedRows = uniqueRows.Values.Where(row => !IsActiveState(row.Task.State)).ToArray();
            }
        }

        List<string> resolvedTitleDocuments = [];
        List<string> resolvedLabelDocuments = [];
        if (services is not null)
        {
            await ResolveTitlesAsync(services, context, translations, metadataRuns, now,
                translationTitles, itemTitles, resolvedTitleDocuments, cancellationToken);
            if (activeRows is not null || finishedRows is not null)
            {
                await ResolvePageLabelsAsync(services, context,
                    (activeRows ?? Enumerable.Empty<QueueRowData>()).Concat(
                        finishedRows ?? Enumerable.Empty<QueueRowData>()),
                    now, pageLabels, resolvedLabelDocuments, cancellationToken);
            }
        }

        return new OcrQueueSnapshot(
            downloads,
            translations, translationsError,
            metadataRuns, metadataError,
            queue, queueResult.ErrorCode, queueResult.ErrorMessage, status,
            activeRows, finishedRows, rowsError,
            stages, finishedAt,
            translationTitles, itemTitles, pageLabels,
            resolvedTitleDocuments, resolvedLabelDocuments);
    }

    private static bool IsStale(IReadOnlyDictionary<string, DateTimeOffset> resolvedUtc,
        string key, DateTimeOffset now)
    {
        return !resolvedUtc.TryGetValue(key, out DateTimeOffset fetched) ||
               now - fetched > TitleCacheTtl;
    }

    private static async Task ResolveTitlesAsync(
        IDeviceQueueContext services,
        QueueSnapshotContext context,
        IReadOnlyList<TranslationRunStatus>? translations,
        IReadOnlyList<MetadataBatchRunStatus>? metadataRuns,
        DateTimeOffset now,
        Dictionary<string, string> translationTitles,
        Dictionary<string, string> itemTitles,
        List<string> resolvedTitleDocuments,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<DocumentInstanceId, ItemId> documentToItem =
            new Dictionary<DocumentInstanceId, ItemId>();
        HashSet<ItemId> itemIds = [];
        if (translations is not null)
        {
            DocumentInstanceId[] staleDocuments = translations
                .Select(run => run.DocumentInstanceId)
                .Distinct()
                .Where(id => IsStale(context.TitleResolvedUtc, id.ToString(), now))
                .ToArray();
            if (staleDocuments.Length > 0)
            {
                Result<IReadOnlyDictionary<DocumentInstanceId, ItemId>> pairs =
                    await services.LibraryItems
                        .GetDocumentItemIdsAsync(staleDocuments, cancellationToken);
                if (pairs.IsSuccess)
                {
                    documentToItem = pairs.Value;
                    resolvedTitleDocuments.AddRange(
                        staleDocuments.Select(id => id.ToString()));
                    itemIds.UnionWith(pairs.Value.Values);
                }
            }
        }

        if (metadataRuns is not null)
        {
            foreach (MetadataBatchItemResult item in metadataRuns
                         .Where(run => run.Total == 1)
                         .SelectMany(run => run.Items.Take(1))
                         .Where(item => IsStale(context.ItemTitleResolvedUtc,
                             item.ItemId.ToString(), now)))
            {
                itemIds.Add(item.ItemId);
            }
        }

        if (itemIds.Count == 0)
        {
            return;
        }

        Result<IReadOnlyList<Patchouli.Core.Library.LibraryItemRow>> rows =
            await services.LibraryItems.GetRowsByIdsAsync(itemIds.ToArray(), cancellationToken);
        if (rows.IsFailure)
        {
            return;
        }

        foreach (Patchouli.Core.Library.LibraryItemRow row in rows.Value)
        {
            itemTitles[row.ItemId.ToString()] = row.Title;
        }

        foreach (KeyValuePair<DocumentInstanceId, ItemId> pair in documentToItem)
        {
            if (itemTitles.TryGetValue(pair.Value.ToString(), out string? title))
            {
                translationTitles[pair.Key.ToString()] = title;
            }
        }
    }

    private static async Task ResolvePageLabelsAsync(
        IDeviceQueueContext services,
        QueueSnapshotContext context,
        IEnumerable<QueueRowData> rows,
        DateTimeOffset now,
        Dictionary<string, IReadOnlyDictionary<PageId, string>> pageLabels,
        List<string> resolvedLabelDocuments,
        CancellationToken cancellationToken)
    {
        string[] documentIds = rows
            .Where(row => row.Task.TaskKind != "document" &&
                          row.Task.PageIds.Count is > 0 and <= MaxLabelledTaskPages)
            .Select(row => row.Task.DocumentInstanceId.ToString())
            .Distinct(StringComparer.Ordinal)
            .Where(id => IsStale(context.PageLabelsResolvedUtc, id, now))
            .ToArray();
        foreach (string documentId in documentIds)
        {
            Result<IReadOnlyList<Patchouli.Core.Layout.Page>> pages = await services.Pages
                .ListPagesAsync(DocumentInstanceId.Parse(documentId), cancellationToken);
            if (pages.IsFailure)
            {
                continue;
            }

            resolvedLabelDocuments.Add(documentId);
            pageLabels[documentId] = pages.Value.ToDictionary(
                page => page.PageId,
                page => !string.IsNullOrWhiteSpace(page.PageLabel)
                    ? page.PageLabel!
                    : (page.PageIndex + 1).ToString(CultureInfo.InvariantCulture));
        }
    }

    private void ApplySnapshot(QueueSnapshotContext context, OcrQueueSnapshot snapshot)
    {
        if (_queueDisposed || _isDetached || _refreshSuspended ||
            context.VisibilityEpoch != _visibilityEpoch ||
            !IsCurrentQueueContext(context.UseCases, context.Services, context.LibraryGeneration))
        {
            lock (_refreshGate)
            {
                if (!_queueDisposed)
                {
                    _refreshDirty = true;
                }
            }

            return;
        }

        DateTimeOffset appliedUtc = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, string> pair in snapshot.TranslationTitles)
        {
            _translationTitles[pair.Key] = pair.Value;
        }

        foreach (string documentKey in snapshot.ResolvedTitleDocuments)
        {
            _translationTitleResolvedUtc[documentKey] = appliedUtc;
        }

        foreach (KeyValuePair<string, string> pair in snapshot.ItemTitles)
        {
            _metadataItemTitles[pair.Key] = pair.Value;
            _itemTitleResolvedUtc[pair.Key] = appliedUtc;
        }

        foreach (KeyValuePair<string, IReadOnlyDictionary<PageId, string>> pair in snapshot.PageLabels)
        {
            _pageLabels[pair.Key] = pair.Value;
        }

        foreach (string documentKey in snapshot.ResolvedLabelDocuments)
        {
            _pageLabelsResolvedUtc[documentKey] = appliedUtc;
        }

        if (context.Services is { } services)
        {
            ApplyDownloads(snapshot.Downloads, services);
            if (snapshot.Translations is not null)
            {
                UpdateTranslations(snapshot.Translations, services.TranslationRuns);
            }
            else if (snapshot.TranslationsError is not null)
            {
                _owner.ReportError(UiText.Format("FailedToReadTranslationTasks", snapshot.TranslationsError));
            }

            if (snapshot.MetadataRuns is not null)
            {
                UpdateMetadataRuns(snapshot.MetadataRuns, services.MetadataRuns);
            }
            else if (snapshot.MetadataError is not null)
            {
                _owner.ReportError(UiText.Format("FailedToReadMetadataTasks", snapshot.MetadataError));
            }
        }

        if (snapshot.Queue is not null && snapshot.QueueErrorCode != SessionErrorCodes.CapabilityUnavailable)
        {
            SubscribeQueue(snapshot.Queue);
        }

        if (snapshot.QueueError is not null)
        {
            ReportQueueFailure(UiText.Get("OCRQueueUnavailableLabel"), snapshot.QueueErrorCode, snapshot.QueueError);
            return;
        }

        if (snapshot.RowsError is not null || snapshot.Status is null ||
            snapshot.ActiveRows is null || snapshot.FinishedRows is null)
        {
            if (IsCurrentQueueContext(context.UseCases, context.Services, context.LibraryGeneration))
            {
                _owner.ReportError(UiText.Format("FailedToReadQueueStatus",
                    snapshot.RowsError ?? UiText.Get("UnknownError")));
            }

            return;
        }

        if (!ReferenceEquals(snapshot.Queue, _subscribedQueue))
        {
            return;
        }

        QueueStatusData status = snapshot.Status;
        IsQueueRunning = status.IsRunning;
        IsGloballyPaused = status.PausedScopes.Contains("global:");
        SetQueueUnavailable(false);
        StatusSummary =
            UiText.Format("OCRQueuedRunningSucceededFailedCanceledBlocked",
                status.IsRunning ? UiText.Get("RunningLabel") : UiText.Get("Stopped"), status.Queued, status.Running,
                status.Succeeded, status.Failed, status.Cancelled, status.Blocked,
                FormatPausedScopes(status.PausedScopes));

        HashSet<string> pausedScopes = new(status.PausedScopes, StringComparer.Ordinal);
        SyncRows(_ocrActive, snapshot.ActiveRows, snapshot.Stages, snapshot.FinishedAt, pausedScopes);
        SyncRows(_ocrFinished, snapshot.FinishedRows, snapshot.Stages, snapshot.FinishedAt, pausedScopes);
        ApplyTaskFilter();
    }

    private static bool IsActiveState(string state)
    {
        return state is "queued" or "running" or "paused";
    }

    private void SyncRows(
        ObservableCollection<OcrQueueTaskViewModel> collection,
        IReadOnlyList<QueueRowData> rows,
        IReadOnlyDictionary<OcrQueueTaskId, QueueStageData> stages,
        IReadOnlyDictionary<OcrQueueTaskId, DateTimeOffset> finishedAt,
        HashSet<string> pausedScopes)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HashSet<string> incomingTaskIds = new(rows.Select(row => row.TaskId.ToString()), StringComparer.Ordinal);
        for (int i = collection.Count - 1; i >= 0; i--)
        {
            if (!incomingTaskIds.Contains(collection[i].TaskId))
            {
                collection.RemoveAt(i);
            }
        }

        Dictionary<string, OcrQueueTaskViewModel> existingMap =
            collection.ToDictionary(row => row.TaskId, StringComparer.Ordinal);

        foreach (QueueRowData row in rows)
        {
            QueueTaskData task = row.Task;
            string taskId = task.TaskId.ToString();
            QueueStageData? stage = stages.GetValueOrDefault(task.TaskId);
            DateTimeOffset? finished = finishedAt.GetValueOrDefault(task.TaskId);
            bool isPaused = pausedScopes.Contains($"task:{taskId}");
            IReadOnlyDictionary<PageId, string>? labels =
                _pageLabels.GetValueOrDefault(task.DocumentInstanceId.ToString());
            if (existingMap.TryGetValue(taskId, out OcrQueueTaskViewModel? existingRow))
            {
                existingRow.Update(task, row.ItemTitle, row.PageProgress, stage, finished, now, row.Outcome);
                existingRow.IsPaused = isPaused;
            }
            else
            {
                OcrQueueTaskViewModel newRow =
                    new(task, row.ItemTitle, this, row.PageProgress, stage, finished, now,
                        row.Outcome, labels)
                    {
                        IsPaused = isPaused
                    };
                collection.Add(newRow);
                existingMap[taskId] = newRow;
            }
        }
    }

    private async Task<ILibraryOcrQueueUseCases?> GetQueueAsync()
    {
        ILibraryUseCases useCases = await _useCases();
        return GetQueue(useCases, _owner.LibraryGeneration);
    }

    private bool IsCurrentQueueContext(ILibraryUseCases useCases, IDeviceQueueContext? services, int generation)
    {
        return _owner.IsCurrentLibraryContext(useCases, generation) &&
               (services is null || _owner.IsCurrentLibraryContext(services, generation));
    }

    private ILibraryOcrQueueUseCases? GetQueue(ILibraryUseCases useCases, int generation)
    {
        if (!_owner.IsCurrentLibraryContext(useCases, generation))
        {
            return null;
        }

        if (!useCases.Capabilities.OcrQueue)
        {
            ApplyQueueUnavailable(MissingQueueCapabilityMessage);
            return null;
        }

        ILibraryOcrQueueUseCases queue = useCases.OcrQueue;
        SubscribeQueue(queue);
        return queue;
    }

    private void ReportQueueFailure(string operation, string? code, string? message)
    {
        if (code == SessionErrorCodes.CapabilityUnavailable)
        {
            ApplyQueueUnavailable(message ?? MissingQueueCapabilityMessage);
        }
        else
        {
            _owner.ReportError(UiText.Format("LabelAndValue", operation, message));
        }
    }

    private void ApplyQueueUnavailable(string details)
    {
        SetQueueUnavailable(true);
        _subscribedQueue = null;
        _queueSubscription.Disposable = null;
        IsQueueRunning = false;
        IsGloballyPaused = false;
        _ocrActive.Clear();
        _ocrFinished.Clear();
        ApplyTaskFilter();

        string message = UiText.Format("OCRQueueUnavailableFormat", SessionErrorCodes.CapabilityUnavailable, details);
        if (StatusSummary != message)
        {
            StatusSummary = message;
            _owner.ReportError(message);
        }
    }

    private void SetQueueUnavailable(bool unavailable)
    {
        if (_queueUnavailable == unavailable)
        {
            return;
        }

        _queueUnavailable = unavailable;
        EnqueueTestCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        PauseGlobalCommand.NotifyCanExecuteChanged();
        ResumeGlobalCommand.NotifyCanExecuteChanged();
    }

    private static string DescribePauseScope(string scope)
    {
        return scope switch
        {
            "global" => UiText.Get("AllTasks"),
            "task" => UiText.Get("CurrentTask"),
            "local" => UiText.Get("LocalOCR"),
            "cloud" => UiText.Get("CloudOCR"),
            "provider" => UiText.Get("ProviderLabel"),
            _ => scope
        };
    }

    private static string FormatPausedScopes(IReadOnlyList<string> scopes)
    {
        return scopes.Count == 0
            ? ""
            : UiText.Format("PausedFormat",
                string.Join(UiText.Get("CommaSeparator"),
                    scopes.Select(scope => DescribePauseScope(scope.Split(':', 2)[0]))));
    }

    private void SubscribeQueue(ILibraryOcrQueueUseCases queue)
    {
        if (ReferenceEquals(_subscribedQueue, queue))
        {
            return;
        }

        _subscribedQueue = queue;
        _queueSubscription.Disposable = Observable
            .FromEventPattern<EventHandler<QueueChangedData>, QueueChangedData>(
                h => queue.Changed += h,
                h => queue.Changed -= h)
            .Subscribe(pattern => OnQueueChanged(pattern.Sender, pattern.EventArgs));
    }

    public void ObserveQueue(ILibraryOcrQueueUseCases queue)
    {
        SubscribeQueue(queue);
    }

    private void OnQueueChanged(object? sender, QueueChangedData e)
    {
        lock (_ingressGate)
        {
            if (sender is not null && !ReferenceEquals(sender, _subscribedQueue))
            {
                return;
            }

            int libraryGeneration = _owner.LibraryGeneration;
            if (e.Task?.State == "succeeded")
            {
                PostStatus(libraryGeneration, () => _owner.Report(UiText.Get("OCRCompleteSearchIndexUpdated")));
                RefreshAffectedItemsAsync(e.Task, libraryGeneration)
                    .Observe("ocr-queue-ui", "refresh-items-after-success");
            }
            else if (e.Task?.State is "failed" or "blocked")
            {
                string message = e.Task.LastErrorMessage ?? UiText.Get("OCRTaskFailed");
                PostStatus(libraryGeneration, () =>
                {
                    _owner.ReportError(message);
                    _owner.ApplyOcrQueueTerminalState(e.Task);
                });
                RefreshAffectedItemsAsync(e.Task, libraryGeneration)
                    .Observe("ocr-queue-ui", "refresh-items-after-failure");
            }
            else if (e.Task?.State == "cancelled")
            {
                PostStatus(libraryGeneration, () => _owner.ApplyOcrQueueTerminalState(e.Task));
            }
            else if (e.Task?.State == "running")
            {
                PostStatus(libraryGeneration, () => _owner.ApplyOcrQueueRunningState(e.Task));
            }

            RequestRefresh();
        }
    }

    private async Task RefreshAffectedItemsAsync(QueueTaskData task, int libraryGeneration)
    {
        if (_owner.LibraryGeneration != libraryGeneration)
        {
            return;
        }

        await DispatcherTasks.RunAsync(() => _owner.ApplyDocumentChangeSetAsync([task.DocumentInstanceId]));
        PostStatus(libraryGeneration, () => _owner.ApplyOcrQueueTerminalState(task));
    }

    private void PostStatus(int libraryGeneration, Action update)
    {
        void UpdateIfCurrent()
        {
            if (_owner.LibraryGeneration == libraryGeneration)
            {
                update();
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            UpdateIfCurrent();
        }
        else
        {
            Dispatcher.UIThread.Post(UpdateIfCurrent);
        }
    }

    internal void DetachLibraryContext()
    {
        lock (_refreshGate)
        {
            _isDetached = true;
            _refreshDirty = false;
            _refreshScheduled = false;
            _scheduledRefresh.Disposable = null;
            _activeLoad?.Cancel();
        }

        _queueSubscription.Disposable = null;
        _downloadSubscription.Disposable = null;
        _subscribedDownloads = null;
        _downloadService = null;
        _downloads.Clear();
        _retryingDownloads.Clear();
        _subscribedQueue = null;
        _ocrActive.Clear();
        _ocrFinished.Clear();
        _translations.Clear();
        _translationTitles.Clear();
        _translationTitleResolvedUtc.Clear();
        _hiddenTranslations.Clear();
        _retriedTranslations.Clear();
        _metadataRuns.Clear();
        _metadataItemTitles.Clear();
        _itemTitleResolvedUtc.Clear();
        _pageLabels.Clear();
        _pageLabelsResolvedUtc.Clear();
        _hiddenMetadataRuns.Clear();
        _retriedMetadataRuns.Clear();
        ActiveTaskRows.Clear();
        FinishedTaskRows.Clear();
        HasFinishedTasks = false;
        HasRetryableTasks = false;
        SetQueueUnavailable(false);
        StatusSummary = UiText.Get("WaitingForRuntimeDatabaseToOpen");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_refreshGate)
            {
                _queueDisposed = true;
                _refreshSuspended = true;
                _refreshScheduled = false;
                _scheduledRefresh.Disposable = null;
                _activeLoad?.Cancel();
            }

            _subscribedQueue = null;
            _subscribedDownloads = null;
            _downloadService = null;
            _downloads.Clear();
            _retryingDownloads.Clear();
        }

        base.Dispose(disposing);
    }

    private sealed record QueueSnapshotContext(
        IDeviceQueueContext? Services,
        ILibraryUseCases UseCases,
        int LibraryGeneration,
        long VisibilityEpoch,
        IReadOnlyDictionary<string, DateTimeOffset> TitleResolvedUtc,
        IReadOnlyDictionary<string, DateTimeOffset> ItemTitleResolvedUtc,
        IReadOnlyDictionary<string, DateTimeOffset> PageLabelsResolvedUtc,
        Func<ILibraryOcrQueueUseCases, ILibraryOcrQueueUseCases>? RowServiceDecorator);

    private sealed record OcrQueueSnapshot(
        IReadOnlyList<DownloadQueueRowData> Downloads,
        IReadOnlyList<TranslationRunStatus>? Translations,
        string? TranslationsError,
        IReadOnlyList<MetadataBatchRunStatus>? MetadataRuns,
        string? MetadataError,
        ILibraryOcrQueueUseCases? Queue,
        string? QueueErrorCode,
        string? QueueError,
        QueueStatusData? Status,
        IReadOnlyList<QueueRowData>? ActiveRows,
        IReadOnlyList<QueueRowData>? FinishedRows,
        string? RowsError,
        IReadOnlyDictionary<OcrQueueTaskId, QueueStageData> Stages,
        IReadOnlyDictionary<OcrQueueTaskId, DateTimeOffset> FinishedAt,
        IReadOnlyDictionary<string, string> TranslationTitles,
        IReadOnlyDictionary<string, string> ItemTitles,
        IReadOnlyDictionary<string, IReadOnlyDictionary<PageId, string>> PageLabels,
        IReadOnlyList<string> ResolvedTitleDocuments,
        IReadOnlyList<string> ResolvedLabelDocuments);
}

public sealed partial class OcrQueueTaskViewModel : ViewModelBase
{
    private string? _stageKey;
    private DateTimeOffset _stageStartedAt;

    public OcrQueueTaskViewModel(QueueTaskData task, string title, OcrQueueViewModel queueViewModel,
        QueueProgressData? pageProgress, QueueStageData? stage, DateTimeOffset? finishedAt,
        DateTimeOffset now, QueueOutcomeData? outcome = null,
        IReadOnlyDictionary<PageId, string>? pageLabels = null)
    {
        TaskId = task.TaskId.ToString();
        ShortTaskId = TaskId.Length <= 8 ? TaskId : TaskId[..8];
        Kind = task.TaskKind;
        Priority = task.Priority;
        EngineId = task.EngineId;
        Source = task.Source;
        ScopeText = BuildScopeText(task, pageLabels);

        PauseCommand = new AsyncCommand(
            () => queueViewModel.PauseAsync("task", TaskId),
            () => !IsPaused &&
                  State is "queued" or "running" or "blocked");
        ResumeCommand = new AsyncCommand(
            () => queueViewModel.ResumeAsync("task", TaskId),
            () => IsPaused);
        CancelCommand = new AsyncCommand(
            () => queueViewModel.CancelAsync(TaskId),
            () => State is "queued" or "running" or "paused");
        RetryCommand = new AsyncCommand(
            () => queueViewModel.RetryAsync(TaskId),
            () => State is "failed" or "blocked");

        Update(task, title, pageProgress, stage, finishedAt, now, outcome);
    }

    public bool IsTranslation { get; }
    public bool IsMetadata { get; }
    public bool IsDownload { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercentText))]
    public partial bool IsDownloadIndeterminate { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDownloadDetails))]
    public partial IReadOnlyList<DownloadFileProgress> DownloadFiles { get; private set; } = [];

    public bool HasDownloadDetails => IsDownload && DownloadFiles.Count > 0;
    private bool TranslationControls { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    public partial bool DownloadRetryable { get; private set; } = true;

    [ObservableProperty] public partial bool RetryStarted { get; internal set; }

    [ObservableProperty] public partial bool IsFocused { get; internal set; }

    public DateTimeOffset SortTimestamp { get; private set; }

    partial void OnRetryStartedChanged(bool value)
    {
        RetryCommand?.NotifyCanExecuteChanged();
    }

    public bool SupportsPause => !IsDownload && !IsMetadata && (!IsTranslation || TranslationControls);

    public bool CanRetry => IsFailed && !IsActive && !RetryStarted &&
                            (!IsTranslation || TranslationControls) &&
                            (!IsDownload || DownloadRetryable);

    public string TaskTypeText => IsDownload ? UiText.Get("Download") :
        IsTranslation ? UiText.Get("Translation") :
        IsMetadata ? UiText.Get("Metadata") : "OCR";

    internal OcrQueueTaskViewModel(OcrQueueViewModel.DownloadQueueRowData status, Func<Task> cancel, Func<Task> retry)
    {
        IsDownload = true;
        TaskId = status.TaskId.ToString();
        ShortTaskId = TaskId[..8];
        Kind = UiText.Get("Download");
        Priority = "";
        EngineId = "";
        Source = "";
        ScopeText = "";
        PauseCommand = new AsyncCommand(() => Task.CompletedTask, () => false);
        ResumeCommand = new AsyncCommand(() => Task.CompletedTask, () => false);
        CancelCommand = new AsyncCommand(cancel, () => IsActive);
        RetryCommand = new AsyncCommand(retry, () => CanRetry);
        UpdateDownload(status);
    }

    internal void UpdateDownload(OcrQueueViewModel.DownloadQueueRowData status)
    {
        DocumentTitle = status.DisplayName;
        IsActive = status.State is "queued" or "running";
        IsFailed = status.State == "failed";
        IsPaused = false;
        State = status.State;
        RetryStarted = status.RetryTaskId is not null;
        SortTimestamp = status.FinishedAt ?? status.UpdatedAt;
        ProgressValue = Math.Clamp(status.Progress, 0, 1) * 100;
        IsDownloadIndeterminate = status.IsIndeterminate && IsActive;
        DownloadFiles = status.Files;
        DownloadRetryable = status.CanRetry;
        StageText = StateText;
        SetErrors(ErrorEntry(status.ErrorMessage, status.ErrorCode) is { } error ? [error] : []);
        MetaText = UiText.Format("TaskDownloadCreated", ShortTaskId, status.CreatedAt.ToLocalTime());
        if (status.FinishedAt is { } finished)
        {
            MetaText += UiText.Format("CompletedAtSuffix", finished.ToLocalTime());
        }

        CancelCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
    }

    public OcrQueueTaskViewModel(TranslationRunStatus run, string title, Func<Task> cancel,
        Func<Task>? pause = null, Func<Task>? resume = null, Func<Task>? retry = null)
    {
        IsTranslation = true;
        TranslationControls = pause is not null && resume is not null && retry is not null;
        TaskId = run.RunId.ToString();
        ShortTaskId = TaskId[..8];
        Kind = UiText.Get("Translation");
        Priority = "";
        EngineId = "";
        Source = "";
        ScopeText = "";
        PauseCommand = new AsyncCommand(pause ?? (() => Task.CompletedTask),
            () => SupportsPause && IsActive && !IsPaused);
        ResumeCommand = new AsyncCommand(resume ?? (() => Task.CompletedTask),
            () => SupportsPause && IsActive && IsPaused);
        RetryCommand = new AsyncCommand(retry ?? (() => Task.CompletedTask), () => CanRetry);
        CancelCommand = new AsyncCommand(cancel, () => IsActive);
        UpdateTranslation(run, title);
    }

    public OcrQueueTaskViewModel(MetadataBatchRunStatus run, string title, Func<Task> cancel,
        Func<Task>? retry = null)
    {
        IsMetadata = true;
        TaskId = run.TaskId.ToString();
        ShortTaskId = TaskId.Length <= 8 ? TaskId : TaskId[..8];
        Kind = UiText.Get("Metadata");
        Priority = "";
        EngineId = "";
        Source = "";
        ScopeText = "";
        PauseCommand = new AsyncCommand(() => Task.CompletedTask, () => false);
        ResumeCommand = new AsyncCommand(() => Task.CompletedTask, () => false);
        CancelCommand = new AsyncCommand(cancel, () => IsActive);
        RetryCommand = new AsyncCommand(retry ?? (() => Task.CompletedTask), () => CanRetry);
        UpdateMetadata(run, title);
    }

    public void UpdateMetadata(MetadataBatchRunStatus run, string title)
    {
        DocumentTitle = title;
        IsActive = run.State == MetadataRunState.Running;
        IsFailed = run.State == MetadataRunState.Failed || run.Failed > 0;
        IsPaused = false;
        State = run.State switch
        {
            MetadataRunState.Running => "running",
            MetadataRunState.Cancelled => "cancelled",
            MetadataRunState.Failed => "failed",
            _ => IsFailed ? "failed" : "succeeded"
        };
        TotalItemCount = run.Total;
        ProcessedCount = run.Completed;
        SucceededCount = run.Succeeded;
        FailedCount = run.Failed;
        PendingCount = Math.Max(0, run.Total - run.Completed);

        PageCount = run.Total;
        ProgressValue = run.Total == 0 ? 0 : 100.0 * run.Completed / run.Total;
        StageText = UiText.Format("ItemsSucceededFailedPending", run.Completed, run.Total, run.Succeeded, run.Failed,
            PendingCount);

        List<string> errors = new();
        if (ErrorEntry(run.ErrorMessage, run.ErrorCode) is { } error)
        {
            errors.Add(error);
        }

        foreach (MetadataBatchItemResult item in run.Items.Where(item => !item.IsSuccess))
        {
            if (ErrorEntry(item.ErrorMessage, item.ErrorCode) is { } itemError)
            {
                errors.Add(UiText.Format("ItemFormat", item.ItemId, itemError));
            }
        }

        SetErrors(errors);
        MetaText = UiText.Format("TaskBatchMetadataLookupItems", ShortTaskId, run.Total);
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    public void UpdateTranslation(TranslationRunStatus run, string title)
    {
        DocumentTitle = title;
        IsActive = run.State == TranslationRunLifecycle.Running;
        IsFailed = run.State == TranslationRunLifecycle.Failed || run.Failed > 0 || run.Partial > 0;
        IsPaused = run.IsPaused;
        State = run.State switch
        {
            TranslationRunLifecycle.Running => run.IsPaused ? "paused" : "running",
            TranslationRunLifecycle.Cancelled => "cancelled",
            TranslationRunLifecycle.Failed => "failed",
            _ => IsFailed ? "failed" : "succeeded"
        };
        PageCount = run.TotalPages;
        ProgressValue = run.TotalPages == 0 ? 0 : 100.0 * run.CompletedPages / run.TotalPages;
        StageText =
            UiText.Format("PagesSucceededPartialFailedSkippedCanceled", run.CompletedPages, run.TotalPages,
                run.Succeeded, run.Partial, run.Failed, run.Skipped, run.CancelledPages);
        if (IsActive && run.CurrentStep is { } step)
        {
            string count = step.Total > 0 ? $" {step.Completed}/{step.Total}" : "";
            StageText += UiText.Format("PageStatusSuffix", step.PageIndex, DescribeTranslationPhase(step.Phase), count);
        }

        List<string> errors = [];
        if (ErrorEntry(run.ErrorMessage, run.ErrorCode) is { } error)
        {
            errors.Add(error);
        }

        foreach (TranslationPageOutcome page in run.Pages)
        {
            if (ErrorEntry(page.ErrorMessage, page.ErrorCode) is { } pageError)
            {
                errors.Add(UiText.Format("PageDetailFormat", page.PageIndex, pageError));
            }
        }

        SetErrors(errors);
        MetaText = UiText.Format("TaskFullTextTranslation", ShortTaskId);
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private static string DescribeTranslationPhase(string phase)
    {
        return phase switch
        {
            "request-wait" => UiText.Get("WaitingForRequestSlotQueuedOrRate"),
            "prepare" => UiText.Get("PreparePage"),
            "protect" => UiText.Get("ProtectStructure"),
            "pack" => UiText.Get("PackSegments"),
            "request" => UiText.Get("SendRequest"),
            "parse" => UiText.Get("ParseResponse"),
            "restore" => UiText.Get("RestoreStructure"),
            "validate" => UiText.Get("ValidateResults"),
            "commit" => UiText.Get("CommitPage"),
            "page-translation" => UiText.Get("ProcessPage"),
            _ => phase
        };
    }

    public string TaskId { get; }
    public string ShortTaskId { get; }
    public string Kind { get; }

    public string EngineId { get; }

    public string Source { get; }

    public string ScopeText { get; }

    [ObservableProperty] public partial string? RunIdShort { get; private set; }

    [ObservableProperty] public partial int PageCount { get; private set; }
    [ObservableProperty] public partial int ProcessedCount { get; private set; }
    [ObservableProperty] public partial int SucceededCount { get; private set; }
    [ObservableProperty] public partial int FailedCount { get; private set; }
    [ObservableProperty] public partial int PendingCount { get; private set; }
    [ObservableProperty] public partial int TotalItemCount { get; private set; }

    public string KindText => Kind switch
    {
        "pages" => UiText.Get("PageOCR"),
        "document" => UiText.Get("DocumentOCR"),
        "region" => UiText.Get("RegionOCRLabel"),
        _ => Kind
    };

    public string Priority { get; }

    public string PriorityText => Priority switch
    {
        "interactive_current_page" => UiText.Get("CurrentPage"),
        "interactive_selected_pages" => UiText.Get("SelectedPages"),
        "user_started_document" => UiText.Get("ManualCommit"),
        "background_retry" => UiText.Get("BackgroundRetry"),
        "batch_collection" => UiText.Get("BatchTask"),
        "maintenance" => UiText.Get("Maintenance"),
        _ => Priority
    };

    public string SourceText => Source switch
    {
        "ui-document" => UiText.Get("UIDocument"),
        "ui-pages" => UiText.Get("UIPage"),
        "ui-region" => UiText.Get("UIRegion"),
        "ui-working" => UiText.Get("UIWorkingPage"),
        "mcp" => "MCP",
        "batch" => UiText.Get("Batch"),
        "retry" => UiText.Get("Retry"),
        "test" => UiText.Get("Test"),
        _ => UiText.Get("UnknownSource")
    };

    [ObservableProperty] public partial string DocumentTitle { get; private set; } = "";

    [ObservableProperty] public partial string State { get; private set; } = "";

    partial void OnStateChanged(string value)
    {
        PauseCommand?.NotifyCanExecuteChanged();
        ResumeCommand?.NotifyCanExecuteChanged();
        CancelCommand?.NotifyCanExecuteChanged();
        RetryCommand?.NotifyCanExecuteChanged();
    }

    [ObservableProperty] public partial bool IsPaused { get; internal set; }

    partial void OnIsPausedChanged(bool value)
    {
        PauseCommand?.NotifyCanExecuteChanged();
        ResumeCommand?.NotifyCanExecuteChanged();
    }

    public string StateText => State switch
    {
        "queued" => UiText.Get("QueuedLabel"),
        "running" => UiText.Get("RunningLabel"),
        "succeeded" => UiText.Get("Completed"),
        "failed" => UiText.Get("FailedLabel"),
        "cancelled" => UiText.Get("Canceled"),
        "blocked" => UiText.Get("Blocked"),
        "paused" => UiText.Get("PausedLabel"),
        _ => State
    };

    [ObservableProperty] public partial bool IsFailed { get; private set; }

    [ObservableProperty] public partial bool IsActive { get; private set; }

    [ObservableProperty] public partial double ProgressValue { get; private set; }

    public string ProgressPercentText =>
        IsDownloadIndeterminate ? "--" : $"{ProgressValue:F0}%";

    [ObservableProperty] public partial string StageText { get; private set; } = "";

    [ObservableProperty] public partial string ErrorText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorCount))]
    [NotifyPropertyChangedFor(nameof(ErrorCountText))]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial IReadOnlyList<string> Errors { get; private set; } = [];

    [ExcludeFromDerivedGeneration] public int ErrorCount => Errors.Count;
    [ExcludeFromDerivedGeneration] public string ErrorCountText => UiText.Format("ErrorFormat", ErrorCount);
    [ExcludeFromDerivedGeneration] public bool HasError => ErrorCount > 0;

    private static string? ErrorEntry(string? message, string? code)
    {
        return !string.IsNullOrWhiteSpace(message) ? message : !string.IsNullOrWhiteSpace(code) ? code : null;
    }

    private void SetErrors(IReadOnlyList<string> errors)
    {
        Errors = errors.ToArray();
        ErrorText = string.Join("\n", Errors);
    }

    [ObservableProperty] public partial string MetaText { get; private set; } = "";

    public AsyncCommand PauseCommand { get; }
    public AsyncCommand ResumeCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public AsyncCommand RetryCommand { get; }

    public void Update(QueueTaskData task, string title, QueueProgressData? pageProgress,
        QueueStageData? stage, DateTimeOffset? finishedAt, DateTimeOffset now,
        QueueOutcomeData? outcome = null)
    {
        DocumentTitle = title;
        State = task.State;
        PageCount = task.PageIds.Count;
        IsActive = task.State is "queued" or "running" or "paused";
        IsFailed = task.State is "failed" or "blocked";
        RunIdShort = Shorten(task.RunId?.ToString());
        SortTimestamp = finishedAt ?? task.UpdatedAt;
        SetErrors(!IsActive && ErrorEntry(task.LastErrorMessage, task.LastErrorCode) is { } error ? [error] : []);

        if (!IsActive)
        {
            stage = null;
            _stageKey = null;
        }

        if (stage is not null && stage.Stage != _stageKey)
        {
            _stageKey = stage.Stage;
            _stageStartedAt = now;
        }

        ProgressValue = ComputeProgress(task, pageProgress, stage, now);
        StageText = BuildStageText(task, pageProgress, stage, now);
        MetaText = BuildMetaText(finishedAt, outcome);
    }

    private static string? Shorten(string? id)
    {
        return id is null ? null : id.Length <= 8 ? id : id[..8];
    }

    private static string BuildScopeText(QueueTaskData task, IReadOnlyDictionary<PageId, string>? pageLabels)
    {
        string Label(PageId pageId)
        {
            return pageLabels is not null && pageLabels.TryGetValue(pageId, out string? label)
                ? label
                : Shorten(pageId.ToString()) ?? pageId.ToString();
        }

        switch (task.TaskKind)
        {
            case "document":
                return UiText.Get("EntireDocument");
            case "pages" when !task.CommitOnCompletion:
                return task.PageIds.Count == 1
                    ? UiText.Format("WorkingPage", Label(task.PageIds[0]))
                    : UiText.Get("WorkingPageLabel");
            case "region":
            {
                string Pct(double v)
                {
                    return (v * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
                }

                string region = task.RegionBBox is { } bounds
                    ? UiText.Format("RegionFormat", Pct(bounds.X), Pct(bounds.Y), Pct(bounds.Width), Pct(bounds.Height))
                    : UiText.Get("RegionLabel");
                return task.PageIds.Count == 1
                    ? UiText.Format("PageWithDetail", Label(task.PageIds[0]), region)
                    : region;
            }
            default:
            {
                if (task.PageIds.Count == 0)
                {
                    return UiText.Get("NoPages");
                }

                if (task.PageIds.Count == 1)
                {
                    return UiText.Format("PageFormat", Label(task.PageIds[0]));
                }

                if (task.PageIds.Count > OcrQueueViewModel.MaxLabelledTaskPages)
                {
                    return UiText.Format("TotalPagesFormat", task.PageIds.Count.ToString(CultureInfo.InvariantCulture));
                }

                string listed = string.Join(UiText.Get("ListSeparator"), task.PageIds.Take(3).Select(Label));
                return task.PageIds.Count <= 3
                    ? UiText.Format("PageFormat", listed)
                    : UiText.Format("PagesStartingAt", listed,
                        task.PageIds.Count.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private double ComputeProgress(QueueTaskData task, QueueProgressData? pageProgress,
        QueueStageData? stage, DateTimeOffset now)
    {
        if (task.State == "succeeded")
        {
            return 100;
        }

        double value;
        if (stage is not null)
        {
            (double floor, double ceiling) = StageBand(stage.Stage);
            if (stage.Fraction is { } fraction)
            {
                value = floor + (ceiling - floor) * Math.Clamp(fraction, 0, 1);
            }
            else
            {
                double elapsedSeconds = Math.Max(0, (now - _stageStartedAt).TotalSeconds);
                double creep = 1 - Math.Exp(-elapsedSeconds / 30.0);
                value = floor + (ceiling - floor) * 0.9 * creep;
            }
        }
        else
        {
            int total = pageProgress?.Total > 0 ? pageProgress.Total : Math.Max(1, task.PageIds.Count);
            int done = pageProgress?.Succeeded ?? task.CompletedPageCount;
            value = 100.0 * done / total;
        }

        return Math.Min(99.0, value);
    }

    private string BuildStageText(QueueTaskData task, QueueProgressData? pageProgress,
        QueueStageData? stage, DateTimeOffset now)
    {
        if (stage is null)
        {
            int total = pageProgress?.Total > 0 ? pageProgress.Total : Math.Max(1, task.PageIds.Count);
            int done = pageProgress?.Succeeded ?? task.CompletedPageCount;
            if (task.State == "queued")
            {
                return done > 0 ? UiText.Format("QueuedPages", done, total) : UiText.Get("QueuedLabel");
            }

            return UiText.Format("PageProgress", done, total);
        }

        string label = StageLabel(stage.Stage);
        string? detail = stage.Stage switch
        {
            "parsing_text_layer" => FormatPageDetail(stage.Detail),
            "recognizing" => FormatPageDetail(stage.Detail),
            "importing" => FormatPageDetail(stage.Detail),
            "adopting" => FormatPageDetail(stage.Detail),
            "uploading" => FormatChunkDetail(stage.Detail),
            "waiting_cloud" => FormatWaitingDetail(stage.Detail, now),
            "downloading" => FormatBytesDetail(stage.Detail),
            _ => null
        };
        return detail is null ? label : $"{label} · {detail}";
    }

    private static string? FormatPageDetail(string? detail)
    {
        if (detail is null)
        {
            return null;
        }

        List<string> labels = [];
        string? phase = null;
        foreach (string part in detail.Split(';'))
        {
            int separator = part.IndexOf(':');
            if (separator < 0)
            {
                continue;
            }

            string key = part[..separator];
            string value = part[(separator + 1)..];
            if (key == "page" && int.TryParse(value, out int page) && page > 0)
            {
                labels.Add(UiText.Format("CurrentPageFormat", page));
            }
            else if (key == "phase")
            {
                phase = value switch
                {
                    "layout-detection" => UiText.Get("LayoutDetection"),
                    "reading-order" => UiText.Get("DetermineReadingOrder"),
                    "region-ocr" => UiText.Get("RegionRecognition"),
                    "direct-ocr" => UiText.Get("ModelRecognition"),
                    _ => null
                };
            }
            else if (key is "pages" or "inputs" or "units")
            {
                string[] counts = value.Split('/');
                if (counts.Length == 2 && int.TryParse(counts[0], out int completed) &&
                    int.TryParse(counts[1], out int total) && completed >= 0 && total > 0 && completed <= total)
                {
                    string? label = key switch
                    {
                        "pages" => UiText.Format("PageProgress", completed, total),
                        "inputs" => UiText.Format("Input", completed, total),
                        "units" when phase is not null => $"{phase} {completed}/{total}",
                        _ => null
                    };
                    if (label is not null)
                    {
                        labels.Add(label);
                    }
                }
            }
        }

        return labels.Count == 0 ? null : string.Join(" · ", labels);
    }

    private string FormatWaitingDetail(string? providerStatus, DateTimeOffset now)
    {
        string status = providerStatus switch
        {
            "waiting_file" => UiText.Get("WaitingForFile"),
            "pending" => UiText.Get("QueuedLabel"),
            "running" => UiText.Get("Recognizing"),
            "converting" => UiText.Get("GeneratingResults"),
            "done" => UiText.Get("Done"),
            "failed" => UiText.Get("FailedLabel"),
            _ => providerStatus ?? UiText.Get("WaitingLabel")
        };
        TimeSpan elapsed = TimeSpan.FromSeconds(Math.Max(0, (now - _stageStartedAt).TotalSeconds));
        string elapsedText = elapsed.TotalMinutes >= 1
            ? UiText.Format("MinS", (int)elapsed.TotalMinutes, elapsed.Seconds)
            : UiText.Format("S", elapsed.Seconds);
        return UiText.Format("Waited", status, elapsedText);
    }

    private static string FormatChunkDetail(string? detail)
    {
        if (detail is not null && detail.StartsWith("chunk:", StringComparison.Ordinal))
        {
            string[] parts = detail["chunk:".Length..].Split('/');
            if (parts.Length == 2)
            {
                return UiText.Format("Chunk", parts[0], parts[1]);
            }
        }

        return UiText.Get("PreparingUpload");
    }

    private static string FormatBytesDetail(string? detail)
    {
        if (detail is not null && detail.StartsWith("bytes:", StringComparison.Ordinal))
        {
            string[] parts = detail["bytes:".Length..].Split('/');
            if (parts.Length == 2 && long.TryParse(parts[0], out long received) &&
                long.TryParse(parts[1], out long total))
            {
                return $"{FormatMegabytes(received)}/{FormatMegabytes(total)} MB";
            }
        }

        return "";
    }

    private static string FormatMegabytes(long bytes)
    {
        return (bytes / (1024.0 * 1024.0)).ToString("F1");
    }

    private string BuildMetaText(DateTimeOffset? finishedAt, QueueOutcomeData? outcome)
    {
        string identity = UiText.Format("Task", ShortTaskId, KindText, ScopeText);
        string provenance = UiText.Format("EngineSourcePriority", EngineId, SourceText, PriorityText);
        List<string> tail = [];
        if (RunIdShort is not null)
        {
            tail.Add(UiText.Format("Run", RunIdShort));
        }

        if (outcome is not null)
        {
            if (outcome.Committed)
            {
                tail.Add(UiText.Format("AcceptedPages", outcome.CommittedPageCount));
            }

            if (outcome.IndexState is { } indexState)
            {
                tail.Add(indexState switch
                {
                    "indexed" => UiText.Get("IndexUpdated"),
                    "superseded" => UiText.Get("IndexSuperseded"),
                    "not_indexed" => UiText.Get("Unindexed"),
                    "failed" => UiText.Get("IndexingFailed"),
                    _ => UiText.Format("Index", indexState)
                });
            }
        }

        if (finishedAt is { } finished)
        {
            tail.Add(UiText.Format("CompletedAt", finished.ToLocalTime()));
        }

        return tail.Count == 0
            ? $"{identity}\n{provenance}"
            : $"{identity}\n{provenance}\n{string.Join(" · ", tail)}";
    }

    private static (double Floor, double Ceiling) StageBand(string stage)
    {
        return stage switch
        {
            "preparing" => (0, 5),
            "parsing_text_layer" => (0, 5),
            "recognizing" => (0, 85),
            "uploading" => (5, 30),
            "waiting_cloud" => (30, 80),
            "downloading" => (80, 90),
            "importing" => (90, 94),
            "adopting" => (94, 97),
            "indexing" => (97, 99.5),
            _ => (0, 5)
        };
    }

    private static string StageLabel(string stage)
    {
        return stage switch
        {
            "preparing" => UiText.Get("Preparing"),
            "parsing_text_layer" => UiText.Get("ParsePDFTextLayer"),
            "recognizing" => UiText.Get("RecognizeEachPage"),
            "uploading" => UiText.Get("Upload"),
            "waiting_cloud" => UiText.Get("WaitingForCloud"),
            "downloading" => UiText.Get("DownloadResults"),
            "importing" => UiText.Get("ImportIntoDatabase"),
            "adopting" => UiText.Get("AcceptResults"),
            "indexing" => UiText.Get("UpdateIndex"),
            _ => stage
        };
    }
}
