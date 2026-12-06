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

    /// <summary>
    /// Test seam: wraps the freshly resolved row service before a snapshot reads it. Production
    /// never sets it; tests use it to slow or count row projections deterministically.
    /// </summary>
    internal Func<ILibraryOcrQueueUseCases, ILibraryOcrQueueUseCases>? OcrQueueRowsDecorator { get; set; }

    internal void AddOcrRowForTesting(OcrQueueTaskViewModel row)
    {
        (row.IsActive ? _ocrActive : _ocrFinished).Add(row);
        ApplyTaskFilter();
    }

    [ObservableProperty] public partial int SelectedTaskTabIndex { get; set; }

    private string? _focusedTaskId;

    /// <summary>
    /// The task row to highlight. Setting it re-applies the filter so the highlight is
    /// immediate; it may promote the row inside the non-running active lane, but never
    /// ahead of running tasks and never rewrites finished ordering (newest-first only).
    /// </summary>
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

    public IReadOnlyList<string> TaskTypes { get; } = ["全部任务", "OCR", "翻译", "元数据", "下载"];
    [ObservableProperty] public partial string SelectedTaskType { get; set; } = "全部任务";

    partial void OnSelectedTaskTypeChanged(string value)
    {
        ApplyTaskFilter();
    }

    /// <summary>
    /// Marks the queue page usable: the pump is armed and a catch-up refresh is requested.
    /// A disposed queue never restarts polls — a closed retained tab cannot resurrect the VM.
    /// </summary>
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

    /// <summary>
    /// Marks the queue page hidden: demand collapses to the dirty mark, the pending tick and
    /// the in-flight load (if any) are cancelled under the refresh gate so cancellation and
    /// the load-owner's dispose can never interleave into ObjectDisposedException. Bumping
    /// <see cref="_visibilityEpoch"/> guarantees a cancellation-ignoring load can never apply
    /// after a hide→show cycle either.
    /// </summary>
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

        OcrQueueTaskViewModel[] visible = all.Where(row =>
            SelectedTaskType switch
            {
                "全部任务" => true,
                "OCR" => !row.IsTranslation && !row.IsMetadata && !row.IsDownload,
                "翻译" => row.IsTranslation,
                "元数据" => row.IsMetadata,
                "下载" => row.IsDownload,
                _ => true
            }).ToArray();
        // Running work always leads the active tab; a focused row is highlighted and promoted
        // inside the non-running lane instead of burying running tasks beneath it. Finished
        // rows sort purely by actual finish/update time, newest first — focus is a visual
        // highlight there, never a promotion over newer rows.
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
                            _owner.ReportError($"取消翻译失败：{result.ErrorMessage}");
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
            _owner.ReportError($"操作翻译任务失败：{result.ErrorMessage}");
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
            _owner.ReportError($"重试翻译任务失败：{result.ErrorMessage}");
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
                        ?? $"元数据获取 · {run.Items[0].ItemId}";
            }
            else
            {
                title = $"批量元数据获取 ({run.Total} 项)";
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
                            _owner.ReportError($"取消元数据任务失败：{result.ErrorMessage}");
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
            _owner.ReportError($"重试元数据任务失败：{result.ErrorMessage}");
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
                _owner.ReportError($"操作翻译任务失败：{result.ErrorMessage}");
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

    /// <summary>
    /// Minimal <see cref="IScheduler"/> bound to the real <see cref="Dispatcher.UIThread"/>,
    /// used when no synchronization context is ambient so UI-marshalled work still lands on
    /// the dispatcher instead of an arbitrary pool thread. Timed work uses
    /// <see cref="DispatcherTimer"/> so it also stays dispatcher-owned.
    /// </summary>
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
            .Select(_ => $"进行中 ({ActiveTaskRows.Count})")
            .BindOutput(this, header => ActiveTabHeader = header, ImmediateScheduler.Instance, null, true,
                $"进行中 ({ActiveTaskRows.Count})");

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
            .Select(_ => $"已完成 ({FinishedTaskRows.Count})")
            .BindOutput(this, header => FinishedTabHeader = header, ImmediateScheduler.Instance, null, true,
                $"已完成 ({FinishedTaskRows.Count})");

        finishedRowsChanged
            .Select(_ => FinishedTaskRows.Count == 0)
            .BindOutput(this, no => NoFinishedTasks = no, ImmediateScheduler.Instance, null, true,
                FinishedTaskRows.Count == 0);

        // These cover rows mutated directly on the collection (e.g. projections without a full
        // snapshot pass); inside ApplyTaskFilter the unfiltered write follows SyncVisible and
        // always wins, keeping the clear/retry commands global across hidden task types.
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

    [ObservableProperty] public partial string ActiveTabHeader { get; private set; } = "进行中 (0)";

    [ObservableProperty] public partial string FinishedTabHeader { get; private set; } = "已完成 (0)";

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
            _owner.Report("已加入模拟 OCR 任务。");
        }
        else
        {
            ReportQueueFailure("加入模拟 OCR 任务失败", result.ErrorCode, result.ErrorMessage);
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

            _owner.Report(running ? "任务队列已启动。" : "任务队列已停止。");
        }
        else
        {
            ReportQueueFailure(running ? "启动任务队列失败" : "停止任务队列失败",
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
                ReportQueueFailure("读取失败 OCR 任务失败", tasks.ErrorCode, tasks.ErrorMessage);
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
            ? $"已重新加入 {retried} 个失败或阻塞的任务。"
            : $"重新加入失败或阻塞的任务：成功 {retried}，失败 {failed}。");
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
                _owner.Report("已重新加入 OCR 任务。");
            }
            else
            {
                ReportQueueFailure("重试 OCR 任务失败", result.ErrorCode, result.ErrorMessage);
            }
        }
        catch (Exception exception)
        {
            _owner.ReportError($"重试 OCR 任务失败：{exception.Message}");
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
                ReportQueueFailure("清空已完成的 OCR 任务失败", result.ErrorCode, result.ErrorMessage);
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
        _owner.Report("已清空完成的任务。");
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
            _owner.Report($"已暂停：{DescribePauseScope(scope)}。");
        }
        else
        {
            ReportQueueFailure("暂停失败", result.ErrorCode, result.ErrorMessage);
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
            _owner.Report($"已恢复：{DescribePauseScope(scope)}。");
        }
        else
        {
            ReportQueueFailure("恢复失败", result.ErrorCode, result.ErrorMessage);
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
                _owner.Report("已请求取消任务。");
            }
            else
            {
                ReportQueueFailure("取消任务失败", result.ErrorCode, result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            _owner.ReportError($"取消任务失败：{ex.Message}");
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

    /// <summary>
    /// One snapshot cycle = capture immutable context on the UI surface, one in-flight background
    /// <see cref="LoadSnapshotAsync"/>, then a guarded apply. Callers that arrive while a cycle
    /// is in flight collapse into a single dirty mark and at most one trailing reload; no
    /// equivalent full refreshes queue up behind each other.
    /// </summary>
    public async Task RefreshAsync()
    {
        lock (_refreshGate)
        {
            // Hidden pages never reach the service layer — manual refresh while suspended is
            // a dirty mark only, exactly like poll/event ingress. Callers that intentionally
            // drive the queue arm it with StartObserving first.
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

    /// <summary>
    /// Synchronized event/poll ingress: every caller collapses into the dirty mark; at most one
    /// throttle tick (retained in <see cref="_scheduledRefresh"/>) and at most one in-flight
    /// snapshot exist at any moment. A hidden or disposed page records dirty only.
    /// </summary>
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
            // A queued UI tick can run after the page hid or the VM was disposed — the tick's
            // flag check alone is not enough. Detached is deliberately NOT a gate here: only a
            // real cycle can re-arm after a library switch.
            if (_refreshSuspended || _queueDisposed)
            {
                _snapshotInFlight = false;
                return;
            }
        }

        // Poll/event-driven cycles must never open the runtime database implicitly; demand stays
        // marked until a real context exists.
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

    /// <summary>
    /// Runs one snapshot cycle explicitly on the provided UI scheduler surface and completes when
    /// the cycle (capture → background load → UI apply) has finished there. Callers may invoke
    /// this from any thread — no synchronization context is ever inherited from the caller.
    /// </summary>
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

    /// <summary>
    /// Executes <paramref name="action"/> explicitly on the provided UI scheduler surface and
    /// completes with its result — the only way UI-sensitive reads/writes happen, regardless of
    /// which thread the surrounding async pipeline happens to resume on.
    /// </summary>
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

    /// <summary>
    /// The sole snapshot pipeline. UI-sensitive phases — immutable context capture, the
    /// <see cref="_activeLoad"/> lease registration and the apply — are marshalled through
    /// <see cref="OnUiAsync"/>; everything else may run on any thread, so callers never need a
    /// synchronization context. The background <see cref="LoadSnapshotAsync"/> touches neither
    /// the view model nor Avalonia.
    /// </summary>
    private async Task RunSnapshotCycleCoreAsync()
    {
        CancellationTokenSource? load = new();
        try
        {
            // Phase one runs on the UI surface BEFORE any service work: suspended/disposed is
            // decided and the load lease + visibility epoch are captured inside one gate hold,
            // so a concurrent StopObserving either wins outright or cancels this exact lease.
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
                    // A hide→show or dispose during ServicesAsync invalidates the epoch; a stop
                    // that already cancelled us cleared the lease under this same gate.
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
                _owner.ReportError($"刷新 OCR 队列失败：{exception.Message}");
                return true;
            }).ConfigureAwait(false);
        }
        finally
        {
            CompleteSnapshotCycle(load);
        }
    }

    /// <summary>
    /// Releases the single in-flight slot and the load token — both under the refresh gate so a
    /// concurrent <see cref="_activeLoad"/> cancellation can never hit a disposed source — then
    /// schedules at most one trailing load when demand was marked during this cycle.
    /// </summary>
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

    /// <summary>
    /// Background half of the refresh: every host read happens here with the caller token, and
    /// nothing below touches view-model state or Avalonia. Title and page-label lookups are
    /// bounded to ids not already cached by the view model and batched through the shared query
    /// services where a batch API exists.
    /// </summary>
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

    /// <summary>
    /// Resolves item titles for translation runs and single-item metadata runs in two bounded
    /// host calls: ONE <see cref="ILibraryItemQueryService.GetDocumentItemIdsAsync"/> for every
    /// stale translation document (the returned dictionary keeps the explicit document→item
    /// pairing, so a non-primary document maps to its own item rather than borrowing the
    /// primary document's row), then ONE <see cref="ILibraryItemQueryService.GetRowsByIdsAsync"/>
    /// for the union — no N+1, and entries re-resolve after <see cref="TitleCacheTtl"/> so live
    /// title edits surface.
    /// </summary>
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

    /// <summary>
    /// Resolves physical page labels once per stale document so same-titled scoped tasks
    /// (pages / working-draft page / region) can show their real page
    /// scope; entries re-resolve after <see cref="TitleCacheTtl"/> so live label edits
    /// surface.
    /// </summary>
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
        // A load that completed despite cancellation (hidden page, library switch, dispose,
        // or a hide→show that rolled the visibility epoch forward) is discarded here — hidden
        // demand stays a dirty mark and never touches collections.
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
                _owner.ReportError($"读取翻译任务失败：{snapshot.TranslationsError}");
            }

            if (snapshot.MetadataRuns is not null)
            {
                UpdateMetadataRuns(snapshot.MetadataRuns, services.MetadataRuns);
            }
            else if (snapshot.MetadataError is not null)
            {
                _owner.ReportError($"读取元数据任务失败：{snapshot.MetadataError}");
            }
        }

        if (snapshot.Queue is not null && snapshot.QueueErrorCode != SessionErrorCodes.CapabilityUnavailable)
        {
            SubscribeQueue(snapshot.Queue);
        }

        if (snapshot.QueueError is not null)
        {
            ReportQueueFailure("OCR 队列不可用", snapshot.QueueErrorCode, snapshot.QueueError);
            return;
        }

        if (snapshot.RowsError is not null || snapshot.Status is null ||
            snapshot.ActiveRows is null || snapshot.FinishedRows is null)
        {
            if (IsCurrentQueueContext(context.UseCases, context.Services, context.LibraryGeneration))
            {
                _owner.ReportError($"读取队列状态失败：{snapshot.RowsError ?? "未知错误"}");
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
            $"OCR {(status.IsRunning ? "运行中" : "已停止")}；排队 {status.Queued}，运行 {status.Running}，成功 {status.Succeeded}，失败 {status.Failed}，已取消 {status.Cancelled}，阻塞 {status.Blocked}{FormatPausedScopes(status.PausedScopes)}";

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
            _owner.ReportError($"{operation}：{message}");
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

        string message = $"OCR 队列不可用：{SessionErrorCodes.CapabilityUnavailable}: {details}";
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
            "global" => "全部任务",
            "task" => "当前任务",
            "local" => "本地 OCR",
            "cloud" => "云端 OCR",
            "provider" => "提供程序",
            _ => scope
        };
    }

    private static string FormatPausedScopes(IReadOnlyList<string> scopes)
    {
        return scopes.Count == 0
            ? ""
            : $"；已暂停：{string.Join("，", scopes.Select(scope => DescribePauseScope(scope.Split(':', 2)[0])))}";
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
        // The scheduler raises Changed from several worker threads; serialize ingress so status
        // posts keep event order and the refresh request lands as one dirty mark.
        lock (_ingressGate)
        {
            if (sender is not null && !ReferenceEquals(sender, _subscribedQueue))
            {
                return;
            }

            int libraryGeneration = _owner.LibraryGeneration;
            if (e.Task?.State == "succeeded")
            {
                PostStatus(libraryGeneration, () => _owner.Report("OCR 完成，搜索索引已更新。"));
                RefreshAffectedItemsAsync(e.Task, libraryGeneration)
                    .Observe("ocr-queue-ui", "refresh-items-after-success");
            }
            else if (e.Task?.State is "failed" or "blocked")
            {
                string message = e.Task.LastErrorMessage ?? "OCR 任务失败。";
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
        StatusSummary = "等待运行数据库打开。";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_refreshGate)
            {
                // Disposal cancels under the same gate that hands out _activeLoad, so a
                // concurrent load-owner dispose can never produce ObjectDisposedException.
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

    /// <summary>
    /// Immutable context captured on the UI surface; the background load reads only this. The
    /// resolved-UTC maps tell the load which title/label entries are stale instead of caching
    /// forever.
    /// </summary>
    private sealed record QueueSnapshotContext(
        IDeviceQueueContext? Services,
        ILibraryUseCases UseCases,
        int LibraryGeneration,
        long VisibilityEpoch,
        IReadOnlyDictionary<string, DateTimeOffset> TitleResolvedUtc,
        IReadOnlyDictionary<string, DateTimeOffset> ItemTitleResolvedUtc,
        IReadOnlyDictionary<string, DateTimeOffset> PageLabelsResolvedUtc,
        Func<ILibraryOcrQueueUseCases, ILibraryOcrQueueUseCases>? RowServiceDecorator);

    /// <summary>
    /// One background load's result: every list/error resolved off the UI thread, plus the
    /// scheduler's volatile stage/finish reads, newly resolved titles/page labels, and the
    /// document keys whose lookups succeeded so the apply step can stamp their cache ages.
    /// </summary>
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

    /// <summary>True while this row is the deliberately focused task; used for highlight only.</summary>
    [ObservableProperty]
    public partial bool IsFocused { get; internal set; }

    /// <summary>Actual finish time when known, else the task's last update — the finished-list sort key.</summary>
    public DateTimeOffset SortTimestamp { get; private set; }

    partial void OnRetryStartedChanged(bool value)
    {
        RetryCommand?.NotifyCanExecuteChanged();
    }

    public bool SupportsPause => !IsDownload && !IsMetadata && (!IsTranslation || TranslationControls);

    public bool CanRetry => IsFailed && !IsActive && !RetryStarted &&
                            (!IsTranslation || TranslationControls) &&
                            (!IsDownload || DownloadRetryable);

    public string TaskTypeText => IsDownload ? "下载" : IsTranslation ? "翻译" : IsMetadata ? "元数据" : "OCR";

    internal OcrQueueTaskViewModel(OcrQueueViewModel.DownloadQueueRowData status, Func<Task> cancel, Func<Task> retry)
    {
        IsDownload = true;
        TaskId = status.TaskId.ToString();
        ShortTaskId = TaskId[..8];
        Kind = "下载";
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
        MetaText = $"任务 {ShortTaskId} · 下载 · 创建于 {status.CreatedAt.ToLocalTime():g}";
        if (status.FinishedAt is { } finished)
        {
            MetaText += $" · 完成于 {finished.ToLocalTime():g}";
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
        Kind = "翻译";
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
        Kind = "元数据";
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
        StageText = $"{run.Completed}/{run.Total} 项 · 成功 {run.Succeeded} · 失败 {run.Failed} · 待处理 {PendingCount}";

        List<string> errors = new();
        if (ErrorEntry(run.ErrorMessage, run.ErrorCode) is { } error)
        {
            errors.Add(error);
        }

        foreach (MetadataBatchItemResult item in run.Items.Where(item => !item.IsSuccess))
        {
            if (ErrorEntry(item.ErrorMessage, item.ErrorCode) is { } itemError)
            {
                errors.Add($"题录 {item.ItemId}：{itemError}");
            }
        }

        SetErrors(errors);
        MetaText = $"任务 {ShortTaskId} · 批量元数据获取 · {run.Total} 项";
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
            $"{run.CompletedPages}/{run.TotalPages} 页 · 成功 {run.Succeeded} · 部分 {run.Partial} · 失败 {run.Failed} · 跳过 {run.Skipped} · 取消 {run.CancelledPages}";
        if (IsActive && run.CurrentStep is { } step)
        {
            string count = step.Total > 0 ? $" {step.Completed}/{step.Total}" : "";
            StageText += $" · 第 {step.PageIndex} 页 {DescribeTranslationPhase(step.Phase)}{count}";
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
                errors.Add($"第 {page.PageIndex} 页：{pageError}");
            }
        }

        SetErrors(errors);
        MetaText = $"任务 {ShortTaskId} · 全文翻译";
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private static string DescribeTranslationPhase(string phase)
    {
        return phase switch
        {
            "request-wait" => "等待请求许可（排队/限流等待）",
            "prepare" => "准备页面",
            "protect" => "保护结构",
            "pack" => "打包片段",
            "request" => "发送请求",
            "parse" => "解析响应",
            "restore" => "恢复结构",
            "validate" => "校验结果",
            "commit" => "提交页面",
            "page-translation" => "处理页面",
            _ => phase
        };
    }

    public string TaskId { get; }
    public string ShortTaskId { get; }
    public string Kind { get; }

    /// <summary>The actual engine the task was accepted with — never inferred from the preset.</summary>
    public string EngineId { get; }

    /// <summary>The recorded task source (ui pages/document/region/working, mcp, batch, retry, test).</summary>
    public string Source { get; }

    /// <summary>Physical scope: concrete page labels, region geometry or whole-document marker.</summary>
    public string ScopeText { get; }

    /// <summary>Short form of the bound run once the task owns one; null before binding.</summary>
    [ObservableProperty]
    public partial string? RunIdShort { get; private set; }

    [ObservableProperty] public partial int PageCount { get; private set; }
    [ObservableProperty] public partial int ProcessedCount { get; private set; }
    [ObservableProperty] public partial int SucceededCount { get; private set; }
    [ObservableProperty] public partial int FailedCount { get; private set; }
    [ObservableProperty] public partial int PendingCount { get; private set; }
    [ObservableProperty] public partial int TotalItemCount { get; private set; }

    public string KindText => Kind switch
    {
        "pages" => "页面 OCR",
        "document" => "文档 OCR",
        "region" => "区域 OCR",
        _ => Kind
    };

    public string Priority { get; }

    /// <summary>Scheduling lane only — the displayed priority never stands in for task origin.</summary>
    public string PriorityText => Priority switch
    {
        "interactive_current_page" => "当前页",
        "interactive_selected_pages" => "选中页",
        "user_started_document" => "手动提交",
        "background_retry" => "后台重试",
        "batch_collection" => "批量任务",
        "maintenance" => "维护",
        _ => Priority
    };

    public string SourceText => Source switch
    {
        "ui-document" => "界面·文档",
        "ui-pages" => "界面·页面",
        "ui-region" => "界面·区域",
        "ui-working" => "界面·工作页",
        "mcp" => "MCP",
        "batch" => "批量",
        "retry" => "重试",
        "test" => "测试",
        _ => "未知来源"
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
        "queued" => "排队中",
        "running" => "运行中",
        "succeeded" => "已完成",
        "failed" => "失败",
        "cancelled" => "已取消",
        "blocked" => "阻塞",
        "paused" => "已暂停",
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
    [ExcludeFromDerivedGeneration] public string ErrorCountText => $"错误 {ErrorCount}";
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
                return "整篇文档";
            case "pages" when !task.CommitOnCompletion:
                return task.PageIds.Count == 1 ? $"工作页 {Label(task.PageIds[0])}" : "工作页";
            case "region":
            {
                string Pct(double v)
                {
                    return (v * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
                }

                string region = task.RegionBBox is { } bounds
                    ? $"区域 ({Pct(bounds.X)},{Pct(bounds.Y)} {Pct(bounds.Width)}×{Pct(bounds.Height)})"
                    : "区域";
                return task.PageIds.Count == 1 ? $"第 {Label(task.PageIds[0])} 页 · {region}" : region;
            }
            default:
            {
                if (task.PageIds.Count == 0)
                {
                    return "无页面";
                }

                if (task.PageIds.Count == 1)
                {
                    return $"第 {Label(task.PageIds[0])} 页";
                }

                // Over MaxLabelledTaskPages no label map is loaded: listing shortened ids would
                // imply a physical-page range that id order does not guarantee — show the count.
                if (task.PageIds.Count > OcrQueueViewModel.MaxLabelledTaskPages)
                {
                    return $"共 {task.PageIds.Count.ToString(CultureInfo.InvariantCulture)} 页";
                }

                string listed = string.Join("、", task.PageIds.Take(3).Select(Label));
                return task.PageIds.Count <= 3
                    ? $"第 {listed} 页"
                    : $"第 {listed} 等 {task.PageIds.Count.ToString(CultureInfo.InvariantCulture)} 页";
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
                // Unmeasurable stage: ease toward the band ceiling with elapsed time.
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

        // Before Succeeded, progress must never show 100.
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
                // A queued row reports queue truth, not a zeroed progress read; a retained-run
                // adoption/index retry still shows the bound run's real counters.
                return done > 0 ? $"排队中 · {done}/{total} 页" : "排队中";
            }

            return $"{done}/{total} 页";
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
                labels.Add($"当前第 {page} 页");
            }
            else if (key == "phase")
            {
                phase = value switch
                {
                    "layout-detection" => "版面检测",
                    "reading-order" => "确定阅读顺序",
                    "region-ocr" => "分区识别",
                    "direct-ocr" => "模型识别",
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
                        "pages" => $"{completed}/{total} 页",
                        "inputs" => $"输入 {completed}/{total}",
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
            "waiting_file" => "等待文件",
            "pending" => "排队中",
            "running" => "识别中",
            "converting" => "生成结果中",
            "done" => "完成",
            "failed" => "失败",
            _ => providerStatus ?? "等待中"
        };
        TimeSpan elapsed = TimeSpan.FromSeconds(Math.Max(0, (now - _stageStartedAt).TotalSeconds));
        string elapsedText = elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒"
            : $"{elapsed.Seconds} 秒";
        return $"{status}（已等待 {elapsedText}）";
    }

    private static string FormatChunkDetail(string? detail)
    {
        if (detail is not null && detail.StartsWith("chunk:", StringComparison.Ordinal))
        {
            string[] parts = detail["chunk:".Length..].Split('/');
            if (parts.Length == 2)
            {
                return $"分片 {parts[0]}/{parts[1]}";
            }
        }

        return "准备上传";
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

    /// <summary>
    /// Meta line: task identity + physical scope on the first line; the actual engine, recorded
    /// source and the scheduling lane (priority) as three separate fields on the second; the
    /// bound run and its durable outcome (adoption/index truth) plus finish time on the third.
    /// </summary>
    private string BuildMetaText(DateTimeOffset? finishedAt, QueueOutcomeData? outcome)
    {
        string identity = $"任务 {ShortTaskId} · {KindText} · {ScopeText}";
        string provenance = $"引擎 {EngineId} · 来源 {SourceText} · 优先级 {PriorityText}";
        List<string> tail = [];
        if (RunIdShort is not null)
        {
            tail.Add($"运行 {RunIdShort}");
        }

        if (outcome is not null)
        {
            if (outcome.Committed)
            {
                tail.Add($"已采纳 {outcome.CommittedPageCount} 页");
            }

            if (outcome.IndexState is { } indexState)
            {
                tail.Add(indexState switch
                {
                    "indexed" => "索引已更新",
                    "superseded" => "索引已被取代",
                    "not_indexed" => "未建索引",
                    "failed" => "索引失败",
                    _ => $"索引 {indexState}"
                });
            }
        }

        if (finishedAt is { } finished)
        {
            tail.Add($"完成于 {finished.ToLocalTime():g}");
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
            "preparing" => "准备中",
            "parsing_text_layer" => "解析 PDF 文本层",
            "recognizing" => "逐页识别",
            "uploading" => "上传",
            "waiting_cloud" => "等待云端",
            "downloading" => "下载结果",
            "importing" => "导入数据库",
            "adopting" => "采纳结果",
            "indexing" => "更新索引",
            _ => stage
        };
    }
}
