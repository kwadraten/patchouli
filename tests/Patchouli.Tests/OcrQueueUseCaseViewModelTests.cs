using System.Reactive.Concurrency;
using Avalonia.Headless;
using FluentAssertions;
using Microsoft.Reactive.Testing;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class OcrQueueUseCaseViewModelTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Queue_loads_use_case_rows_and_routes_pause_resume_and_cancel()
    {
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            FakeQueue queue = new();
            using OcrQueuePageContractTests.FakeOwner owner = new();
            using OcrQueueViewModel page = CreatePage(queue, owner);
            page.StartObserving();
            await page.RefreshAsync().WaitAsync(Deadline);

            OcrQueueTaskViewModel row = page.ActiveTaskRows.Should().ContainSingle().Subject;
            row.TaskId.Should().Be(queue.TaskId.ToString());
            row.DocumentTitle.Should().Be("Queue DTO title");
            row.StageText.Should().Be("逐页识别");
            row.ProgressValue.Should().Be(42.5);
            page.IsQueueRunning.Should().BeTrue();
            queue.Commands.Should().BeEmpty();

            await page.PauseGlobalCommand.ExecuteAsync().WaitAsync(Deadline);
            page.IsGloballyPaused.Should().BeTrue();
            page.ResumeGlobalCommand.CanExecute(null).Should().BeTrue();

            await page.ResumeGlobalCommand.ExecuteAsync().WaitAsync(Deadline);
            page.IsGloballyPaused.Should().BeFalse();
            page.PauseGlobalCommand.CanExecute(null).Should().BeTrue();

            await row.PauseCommand.ExecuteAsync().WaitAsync(Deadline);
            row.IsPaused.Should().BeTrue();
            await row.ResumeCommand.ExecuteAsync().WaitAsync(Deadline);
            row.IsPaused.Should().BeFalse();

            await row.CancelCommand.ExecuteAsync().WaitAsync(Deadline);
            queue.Commands.Should().Equal(("pause", "global", null), ("resume", "global", null),
                ("pause", "task", row.TaskId), ("resume", "task", row.TaskId), ("cancel", "task", row.TaskId));
            page.ActiveTaskRows.Should().BeEmpty();
            page.FinishedTaskRows.Should()
                .ContainSingle(task => task.TaskId == row.TaskId && task.State == "cancelled");
            owner.Errors.Should().BeEmpty();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CapabilityUnavailable_clears_stale_ocr_state_and_recovers_on_a_successful_read()
    {
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await session.Dispatch(async () =>
        {
            FakeQueue queue = new();
            using OcrQueuePageContractTests.FakeOwner owner = new();
            using OcrQueueViewModel page = CreatePage(queue, owner);
            page.StartObserving();
            await page.RefreshAsync().WaitAsync(Deadline);
            page.ActiveTaskRows.Should().ContainSingle();

            queue.IsAvailable = false;
            await page.RefreshAsync().WaitAsync(Deadline);
            page.ActiveTaskRows.Should().BeEmpty();
            page.FinishedTaskRows.Should().BeEmpty();
            page.IsQueueRunning.Should().BeFalse();
            page.StartCommand.CanExecute(null).Should().BeFalse();
            page.PauseGlobalCommand.CanExecute(null).Should().BeFalse();
            page.StatusSummary.Should().Contain(SessionErrorCodes.CapabilityUnavailable);
            owner.Errors.Should().ContainSingle(error => error.Contains(SessionErrorCodes.CapabilityUnavailable));

            await page.StartCommand.ExecuteAsync().WaitAsync(Deadline);
            owner.Reports.Should().BeEmpty();

            queue.IsAvailable = true;
            await page.RefreshAsync().WaitAsync(Deadline);
            page.ActiveTaskRows.Should().ContainSingle();
            page.IsQueueRunning.Should().BeTrue();
            page.PauseGlobalCommand.CanExecute(null).Should().BeTrue();
            page.StatusSummary.Should().NotContain(SessionErrorCodes.CapabilityUnavailable);
            return true;
        }, CancellationToken.None);
    }

    private static OcrQueueViewModel CreatePage(ILibraryOcrQueueUseCases queue,
        OcrQueuePageContractTests.FakeOwner owner)
    {
        OcrQueuePageContractTests.QueueCases cases = new(queue);
        return new OcrQueueViewModel(() => Task.FromResult<ILibraryUseCases>(cases), owner, new TestScheduler(),
            ImmediateScheduler.Instance);
    }

    private sealed class FakeQueue : ILibraryOcrQueueUseCases
    {
        private const string UnavailableMessage = "The fake session lost its OCR queue capability.";

        private QueueTaskData _task = new(OcrQueueTaskId.New(), LibraryId.New(), DocumentInstanceId.New(),
            OcrPresetId.New(), [PageId.New()], "document", "fake-engine", "local", null, "user_started_document",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "running", 1, 3, null, null, null, null, null, 0, 0,
            null, true, null, "ui-document", null);

        private readonly HashSet<string> _pausedScopes = new(StringComparer.Ordinal);

        public List<(string Operation, string Scope, string? Target)> Commands { get; } = [];
        public OcrQueueTaskId TaskId => _task.TaskId;
        public bool IsAvailable { get; set; } = true;

        public event EventHandler<QueueChangedData>? Changed
        {
            add { }
            remove { }
        }

        public Task<Result<QueueReadData>> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (!IsAvailable)
            {
                return Task.FromResult(Result<QueueReadData>.Failure(SessionErrorCodes.CapabilityUnavailable,
                    UnavailableMessage));
            }

            bool cancelled = _task.State == "cancelled";
            QueueStatusData status = new(true, 0, cancelled ? 0 : 1, 0, 0, cancelled ? 1 : 0, 0,
                _pausedScopes.ToArray());
            QueueRowData row = new(TaskId, "Queue DTO title", _task.TaskKind, _task.State, _task.Priority,
                _task.EngineId, _task.PageIds.Count, _task.LastErrorCode, _task, new QueueProgressData(0, 0, 1, 1),
                null);
            Dictionary<OcrQueueTaskId, QueueStageData> stages = new();
            if (!cancelled)
            {
                stages.Add(TaskId, new QueueStageData(TaskId, "recognizing", 0.5, null, 1));
            }

            return Task.FromResult(Result<QueueReadData>.Success(new QueueReadData(status, null, [row], null, stages,
                new Dictionary<OcrQueueTaskId, DateTimeOffset>())));
        }

        public Task<Result> PauseAsync(string scope, string? target = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(("pause", scope, target));
            _pausedScopes.Add($"{scope}:{target}");
            return Task.FromResult(Result.Success());
        }

        public Task<Result> ResumeAsync(string scope, string? target = null,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(("resume", scope, target));
            _pausedScopes.Remove($"{scope}:{target}");
            return Task.FromResult(Result.Success());
        }

        public Task<Result> CancelTaskAsync(OcrQueueTaskId taskId, CancellationToken cancellationToken = default)
        {
            Commands.Add(("cancel", "task", taskId.ToString()));
            _task = _task with { State = "cancelled" };
            return Task.FromResult(Result.Success());
        }

        public Task<Result> StartAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(IsAvailable
                ? Result.Success()
                : Result.Failure(SessionErrorCodes.CapabilityUnavailable, UnavailableMessage));
        }

        public Task<Result<IReadOnlyList<QueueTaskData>>> ListTasksAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<QueueTaskData>> EnqueueTestPagesAsync(DocumentInstanceId documentId, OcrPresetId presetId,
            IReadOnlyList<PageId> pageIds, string priority, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> StopAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<QueueTaskData>> RetryTaskAsync(OcrQueueTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result> ClearFinishedAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
