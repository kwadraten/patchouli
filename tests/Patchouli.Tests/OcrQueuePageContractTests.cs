using System.Reactive.Concurrency;
using System.Reflection;
using Avalonia.Headless;
using FluentAssertions;
using Microsoft.Reactive.Testing;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Diagnostics;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.Host.Downloads;
using Patchouli.Host.UseCases;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;
using Patchouli.Core.Capture;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class OcrQueuePageContractTests
{
    [Fact]
    public async Task
        OCR_queue_page_constructs_against_typed_contract_and_fakes_NO_MainWindow_HostServices_or_database()
    {
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            MemoryQueue queue = new();
            QueueCases cases = new(queue);
            using FakeOwner owner = new();
            using OcrQueueViewModel page = new(() => Task.FromResult<ILibraryUseCases>(cases), owner,
                new TestScheduler(), ImmediateScheduler.Instance);
            page.StartObserving();
            await page.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
            page.ActiveTaskRows.Should().BeEmpty();
            page.FinishedTaskRows.Should().ContainSingle();
            OcrQueueTaskViewModel row = page.FinishedTaskRows.Single();
            row.DocumentTitle.Should().Be("Fake queue book");
            row.State.Should().Be(OcrQueueTaskState.Failed);
            row.CanRetry.Should().BeTrue();
            page.StatusSummary.Should().Be("OCR 已停止；排队 0，运行 0，成功 0，失败 1，已取消 0，阻塞 0");
            queue.Commands.Should().BeEmpty("a visible page read cannot enqueue/cancel/start/materialise work");
            await row.RetryCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().ContainSingle(command => command == "retry");
            page.ActiveTaskRows.Should().ContainSingle();
            page.FinishedTaskRows.Should().ContainSingle();
            await page.ActiveTaskRows.Single().CancelCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("cancel");
            await page.ClearFinishedCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("clear");
            page.ActiveTaskRows.Should().BeEmpty();
            page.FinishedTaskRows.Should().BeEmpty();
            await page.EnqueueTestCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("enqueue-test");
            await page.StartCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("start");
            await page.PauseGlobalCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("pause:global");
            await page.ResumeGlobalCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("resume:global");
            await page.StopCommand.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Commands.Should().Contain("stop");
            owner.Errors.Should().BeEmpty();
            page.StopObserving();
            int reads = queue.Reads;
            await page.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
            queue.Reads.Should().Be(reads, "hidden-page dirty-only rule is unchanged");
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OCR_queue_reader_decoration_NEVER_replaces_subscribed_control_port_or_drops_native_events()
    {
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            MemoryQueue queue = new();
            QueueCases cases = new(queue);
            using FakeOwner owner = new();
            using OcrQueueViewModel page = new(() => Task.FromResult<ILibraryUseCases>(cases), owner,
                new TestScheduler(), ImmediateScheduler.Instance);
            ILibraryOcrQueueUseCases? decorated = null;
            page.OcrQueueRowsDecorator = inner =>
            {
                ILibraryOcrQueueUseCases proxy = DispatchProxy.Create<ILibraryOcrQueueUseCases, ForwardReader>();
                ((ForwardReader)(object)proxy).Target = inner;
                decorated = proxy;
                return proxy;
            };
            page.StartObserving();
            await page.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
            decorated.Should().NotBeNull().And.NotBeSameAs(queue);
            typeof(OcrQueueViewModel).GetField("_subscribedQueue", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(page).Should()
                .BeSameAs(queue, "only the reader is wrapped, not the subscription/control identity");
            owner.Reports.Clear();
            queue.Raise(new QueueChangedData(MemoryQueue.MakeTask("succeeded"), "updated"));
            owner.Reports.Should().Contain("OCR 完成，搜索索引已更新。",
                "the original control-port sender must still be accepted after a decorated read");
            page.StopObserving();
            return true;
        }, CancellationToken.None);
    }

    public class ForwardReader : DispatchProxy
    {
        public ILibraryOcrQueueUseCases Target = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            return method!.Invoke(Target, args);
        }
    }

    public sealed class QueueCases(ILibraryOcrQueueUseCases queue) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Local;
        public LibrarySessionCapabilities Capabilities => new(true, true, OcrQueue: true);
        public ILibraryOcrQueueUseCases OcrQueue => queue;
        public ICitationUseCases Citations => throw new NotSupportedException();
        public IWebCaptureService Capture => throw new NotSupportedException();

        public UseCases.Catalog.ILibraryCatalogUseCases Catalog =>
            throw new InvalidOperationException("Queue page must not query catalog.");
    }

    public sealed class MemoryQueue : ILibraryOcrQueueUseCases
    {
        public List<string> Commands = [];
        public int Reads;
        private bool _running;
        private bool _paused;
        private readonly List<QueueTaskData> _tasks = [MakeTask(OcrQueueTaskState.Failed)];

        public event EventHandler<QueueChangedData>? Changed;

        public void Raise(QueueChangedData change)
        {
            Changed?.Invoke(this, change);
        }

        internal static QueueTaskData MakeTask(string state)
        {
            return LocalLibraryOcrQueueUseCases.Map(new OcrQueueTask(OcrQueueTaskId.New(), LibraryId.New(),
                DocumentInstanceId.New(), OcrPresetId.New(), [PageId.New()], OcrQueueTaskKind.Document,
                "fake-engine", "local", null, OcrQueuePriority.UserStartedDocument, DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch, state, 1, 3, null,
                state == OcrQueueTaskState.Failed ? "invalid_content" : null,
                state == OcrQueueTaskState.Failed ? "existing failure" : null, null));
        }

        public Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            QueueRowData[] rows = _tasks.Select(task => new QueueRowData(task.TaskId, "Fake queue book", task.TaskKind,
                    task.State, task.Priority, task.EngineId, task.PageIds.Count, task.LastErrorCode, task, null, null))
                .ToArray();
            return Task.FromResult(Result<QueueReadData>.Success(new QueueReadData(
                new QueueStatusData(_running, _tasks.Count(task => task.State == "queued"), 0, 0,
                    _tasks.Count(task => task.State == "failed"), _tasks.Count(task => task.State == "cancelled"), 0,
                    _paused ? ["global:"] : []), null, rows, null, new Dictionary<OcrQueueTaskId, QueueStageData>(),
                new Dictionary<OcrQueueTaskId, DateTimeOffset>())));
        }

        public Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<IReadOnlyList<QueueTaskData>>.Success(_tasks.ToArray()));
        }

        public Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
            IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default)
        {
            Commands.Add("enqueue-test");
            QueueTaskData task = MakeTask("queued") with
            {
                DocumentInstanceId = documentId, PresetId = presetId, PageIds = pageIds, Priority = priority
            };
            _tasks.Add(task);
            return Task.FromResult(Result<QueueTaskData>.Success(task));
        }

        public Task<Result> StartAsync(CancellationToken cancellationToken = default)
        {
            Commands.Add("start");
            _running = true;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> StopAsync(CancellationToken cancellationToken = default)
        {
            Commands.Add("stop");
            _running = false;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> PauseAsync(string scope, string? target = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add("pause:" + scope);
            _paused = true;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> ResumeAsync(string scope, string? target = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add("resume:" + scope);
            _paused = false;
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default)
        {
            Commands.Add("cancel");
            int index = _tasks.FindIndex(task => task.TaskId == taskId);
            if (index >= 0)
            {
                _tasks[index] = _tasks[index] with { State = "cancelled" };
            }

            return Task.FromResult(Result.Success());
        }

        public Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            Commands.Add("retry");
            QueueTaskData task = MakeTask("queued") with { RetryOfTaskId = taskId };
            _tasks.Add(task);
            return Task.FromResult(Result<QueueTaskData>.Success(task));
        }

        public Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default)
        {
            Commands.Add("clear");
            _tasks.RemoveAll(task => task.State is "failed" or "succeeded" or "cancelled");
            return Task.FromResult(Result.Success());
        }
    }

    public sealed class FakeOwner : OcrQueueViewModel.IQueuePageOwner, IDisposable
    {
        private readonly HostActivityTracker _tracker = new(TimeSpan.Zero);
        private readonly DeviceContext _context = new();
        public List<string> Reports = [];
        public List<string> Errors = [];
        public int DeviceAcquires;
        public IHostActivityTracker ActivityTracker => _tracker;
        public IDialogService Dialogs => throw new NotSupportedException("No dialog requested by OCR lane contracts");
        public int LibraryGeneration => 1;
        public bool HasOpenRuntimeDatabase => true;

        public Task<OcrQueueViewModel.IDeviceQueueContext> ServicesAsync()
        {
            DeviceAcquires++;
            return Task.FromResult<OcrQueueViewModel.IDeviceQueueContext>(_context);
        }

        public bool IsCurrentLibraryContext(OcrQueueViewModel.IDeviceQueueContext context, int generation)
        {
            return generation == 1;
        }

        public bool IsCurrentLibraryContext(ILibraryUseCases useCases, int generation)
        {
            return generation == 1;
        }

        public void Report(string message)
        {
            Reports.Add(message);
        }

        public void ReportError(string message)
        {
            Errors.Add(message);
        }

        public string? DocumentTitle(string documentId)
        {
            return null;
        }

        public string? ItemTitle(string itemId)
        {
            return null;
        }

        public void ApplyOcrQueueTerminalState(QueueTaskData task)
        {
        }

        public void ApplyOcrQueueRunningState(QueueTaskData task)
        {
        }

        public Task ApplyDocumentChangeSetAsync(IReadOnlyList<DocumentInstanceId> documentIds)
        {
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _tracker.Dispose();
        }

        private sealed class DeviceContext : OcrQueueViewModel.IDeviceQueueContext
        {
            public DownloadTaskService? DownloadTasks => null;

            public IReadOnlyList<DownloadTaskStatus> ListDownloads()
            {
                return [];
            }

            public ITranslationRunService TranslationRuns { get; } =
                DispatchProxy.Create<ITranslationRunService, EmptyLanes>();

            public IMetadataRunService MetadataRuns { get; } = DispatchProxy.Create<IMetadataRunService, EmptyLanes>();

            public ILibraryItemQueryService LibraryItems =>
                throw new InvalidOperationException("No title lookup for empty non-OCR lanes");

            public IPageService Pages => throw new InvalidOperationException("Document task has no page-label lookup");
        }
    }

    public class EmptyLanes : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "ListAsync")
            {
                throw new InvalidOperationException("Blocked non-OCR command was invoked: " + method.Name);
            }

            return method.DeclaringType == typeof(ITranslationRunService)
                ? Task.FromResult(Result<IReadOnlyList<TranslationRunStatus>>.Success([]))
                : Task.FromResult(Result<IReadOnlyList<MetadataBatchRunStatus>>.Success([]));
        }
    }
}
