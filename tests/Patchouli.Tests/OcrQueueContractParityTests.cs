using System.Reflection;
using Dapper;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Ocr;
using Patchouli.Ocr;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("empty")]
    [InlineData("running")]
    [InlineData("failed")]
    [InlineData("retrying")]
    public async Task OCR_queue_contract_reuses_exact_native_rows_and_status_and_read_NEVER_mutates_or_starts_work(
        string scenario)
    {
        QueueContractExecutor executor = new();
        await using OcrQueueScheduler scheduler = new(LibraryId.New(),
            new FixedClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z")), executor, new NeverRetry());
        if (scenario != "empty")
        {
            OcrQueueTask task = (await scheduler.EnqueueTestPagesAsync(_library.DocumentA, OcrPresetId.New(),
                [_library.PageA1], OcrQueuePriority.UserStartedDocument)).Value;
            TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Changed += (_, e) =>
            {
                if (e.Task?.State == OcrQueueTaskState.Failed)
                {
                    settled.TrySetResult();
                }
            };
            await scheduler.RunOneSchedulingTickAsync();
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (scenario != "running")
            {
                executor.Finish.TrySetResult(new OcrQueueExecutionResult(false, false, "invalid_content",
                    "existing worker failure"));
                await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (scenario == "retrying")
                {
                    (await scheduler.RetryTaskAsync(task.TaskId)).IsSuccess.Should().BeTrue();
                }
            }
        }

        IOcrQueueScheduler proxy = DispatchProxy.Create<IOcrQueueScheduler, QueueReadOnlySpy>();
        QueueReadOnlySpy spy = (QueueReadOnlySpy)(object)proxy;
        spy.Target = scheduler;
        OcrQueueRowService rows = new(proxy, _library.ConnectionFactory);
        LocalLibraryOcrQueueUseCases port = new(proxy, _ => Task.FromResult(Result<IOcrQueueRowService>.Success(rows)));
        string taskBefore = JsonSerializer.Serialize((await scheduler.ListTasksAsync(new OcrQueueTaskFilter())).Value);
        string durableBefore = await AuxiliaryReadState() + await ItemWriteState(_library.ConnectionFactory) +
                               await QueueDurableState();
        int executions = executor.Executions;
        for (int index = 0; index < 3; index++)
        {
            Result<IReadOnlyList<OcrQueueRow>> nativeRows = await rows.ListRowsAsync(true);
            OcrQueueStatus nativeStatus = (await scheduler.GetQueueStatusAsync()).Value;
            Result<QueueReadData> actual = await port.ReadAsync();
            actual.IsSuccess.Should().BeTrue(actual.ErrorMessage);
            JsonSerializer.Serialize(actual.Value.Rows).Should().Be(JsonSerializer.Serialize(nativeRows.Value),
                "DTO mapping copies the existing projection, never derives another status");
            JsonObject expectedStatus = JsonSerializer.SerializeToNode(nativeStatus)!.AsObject();
            expectedStatus.Remove("Limits");
            expectedStatus.Remove("RunningByEngine");
            expectedStatus.Remove("RunningByProvider");
            JsonSerializer.Serialize(actual.Value.Status).Should()
                .Be(expectedStatus.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }

        spy.Calls.Should().OnlyContain(method => method == nameof(IOcrQueueScheduler.GetQueueStatusAsync)
                                                 || method == nameof(IOcrQueueScheduler.ListTasksAsync) ||
                                                 method == nameof(IOcrQueueScheduler.GetTaskProgress)
                                                 || method == nameof(IOcrQueueScheduler.GetTaskFinishedAt));
        JsonSerializer.Serialize((await scheduler.ListTasksAsync(new OcrQueueTaskFilter())).Value).Should()
            .Be(taskBefore);
        (await AuxiliaryReadState() + await ItemWriteState(_library.ConnectionFactory) + await QueueDurableState())
            .Should().Be(durableBefore);
        executor.Executions.Should().Be(executions, "read cannot start/resume scheduler or materialise any work");
        await port.StopAdmissionAsync();
        (await port.ReadAsync()).ErrorCode.Should().Be(UseCases.SessionErrorCodes.Unavailable);
    }

    [Fact]
    public async Task OCR_queue_contract_commands_invoke_existing_scheduler_effects_and_error_shapes_only()
    {
        QueueContractExecutor executor = new();
        await using OcrQueueScheduler scheduler = new(LibraryId.New(),
            new FixedClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z")), executor, new NeverRetry());
        OcrQueueRowService rows = new(scheduler, _library.ConnectionFactory);
        LocalLibraryOcrQueueUseCases port = new(scheduler,
            _ => Task.FromResult(Result<IOcrQueueRowService>.Success(rows)));
        Result<QueueTaskData> enqueued = await port.EnqueueTestPagesAsync(_library.DocumentA, OcrPresetId.New(),
            [_library.PageA1], OcrQueuePriority.UserStartedDocument);
        enqueued.IsSuccess.Should().BeTrue();
        (await scheduler.GetTaskAsync(enqueued.Value.TaskId)).Value.State.Should().Be(OcrQueueTaskState.Queued);
        (await port.PauseAsync(OcrPauseScope.Global)).IsSuccess.Should().BeTrue();
        (await port.StartAsync()).IsSuccess.Should().BeTrue();
        (await scheduler.GetQueueStatusAsync()).Value.IsRunning.Should().BeTrue();
        (await port.StopAsync()).IsSuccess.Should().BeTrue();
        (await scheduler.GetQueueStatusAsync()).Value.IsRunning.Should().BeFalse();
        (await port.ResumeAsync(OcrPauseScope.Global)).IsSuccess.Should().BeTrue();
        OcrQueueTaskId missing = OcrQueueTaskId.New();
        Result oldCancel = await scheduler.CancelTaskAsync(missing);
        Result newCancel = await port.CancelTaskAsync(missing);
        newCancel.ErrorCode.Should().Be(oldCancel.ErrorCode);
        newCancel.ErrorMessage.Should().Be(oldCancel.ErrorMessage);
        Result<OcrQueueTask> oldRetry = await scheduler.RetryTaskAsync(missing);
        Result<QueueTaskData> newRetry = await port.RetryTaskAsync(missing);
        newRetry.ErrorCode.Should().Be(oldRetry.ErrorCode);
        newRetry.ErrorMessage.Should().Be(oldRetry.ErrorMessage);
        Result oldPause = await scheduler.PauseAsync("invalid-scope");
        Result newPause = await port.PauseAsync("invalid-scope");
        newPause.ErrorCode.Should().Be(oldPause.ErrorCode);
        newPause.ErrorMessage.Should().Be(oldPause.ErrorMessage);
        (await port.CancelTaskAsync(enqueued.Value.TaskId)).IsSuccess.Should().BeTrue();
        (await scheduler.GetTaskAsync(enqueued.Value.TaskId)).Value.State.Should().Be(OcrQueueTaskState.Cancelled);
        (await port.ClearFinishedAsync()).IsSuccess.Should().BeTrue();
        (await port.ListTasksAsync()).Value.Should().BeEmpty();
        QueueTaskData failed = (await port.EnqueueTestPagesAsync(_library.DocumentA, OcrPresetId.New(),
            [_library.PageA1], OcrQueuePriority.UserStartedDocument)).Value;
        TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Changed += (_, e) =>
        {
            if (e.Task?.State == OcrQueueTaskState.Failed)
            {
                settled.TrySetResult();
            }
        };
        await scheduler.RunOneSchedulingTickAsync();
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        executor.Finish.TrySetResult(new OcrQueueExecutionResult(false, false, "invalid_content",
            "existing worker failure"));
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Result<QueueTaskData> retry = await port.RetryTaskAsync(failed.TaskId);
        retry.IsSuccess.Should().BeTrue(retry.ErrorMessage);
        retry.Value.RetryOfTaskId.Should().Be(failed.TaskId);
        retry.Value.State.Should().Be(OcrQueueTaskState.Queued);
        await port.CancelTaskAsync(retry.Value.TaskId);
        await port.StopAdmissionAsync();
    }

    [Fact]
    public async Task OCR_queue_read_does_not_resolve_or_materialise_deferred_queue_library_identity()
    {
        int resolutions = 0;
        QueueContractExecutor executor = new();
        await using OcrQueueScheduler scheduler = new(_ =>
        {
            Interlocked.Increment(ref resolutions);
            return Task.FromResult(Result<LibraryId>.Success(LibraryId.New()));
        }, new FixedClock(DateTimeOffset.UnixEpoch), executor);
        OcrQueueRowService rows = new(scheduler, _library.ConnectionFactory);
        LocalLibraryOcrQueueUseCases port = new(scheduler,
            _ => Task.FromResult(Result<IOcrQueueRowService>.Success(rows)));
        (await port.ReadAsync()).IsSuccess.Should().BeTrue();
        (await port.ListTasksAsync()).Value.Should().BeEmpty();
        resolutions.Should().Be(0);
        executor.Executions.Should().Be(0);
        (await port.EnqueueTestPagesAsync(_library.DocumentA, OcrPresetId.New(), [_library.PageA1],
            OcrQueuePriority.UserStartedDocument)).IsSuccess.Should().BeTrue();
        resolutions.Should().Be(1, "only the explicit command materialises queue identity");
        await port.StopAdmissionAsync();
    }

    private async Task<string> QueueDurableState()
    {
        await using SqliteConnection db = _library.ConnectionFactory.CreateReadConnection();
        await db.OpenAsync();
        string[] names =
            (await db.QueryAsync<string>(
                "select name from sqlite_master where type='table' and name glob 'ocr_*' order by name")).ToArray();
        List<string> values = new();
        foreach (string name in names)
        {
            values.Add(name +
                       JsonSerializer.Serialize(await db.QueryAsync("select * from \"" + name + "\" order by rowid")));
        }

        return string.Join("\n", values);
    }

    public class QueueReadOnlySpy : DispatchProxy
    {
        public IOcrQueueScheduler Target = null!;
        public List<string> Calls = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is "add_Changed" or "remove_Changed")
            {
                return method.Invoke(Target, args);
            }

            Calls.Add(method.Name);
            if (method.Name is not (nameof(IOcrQueueScheduler.GetQueueStatusAsync)
                or nameof(IOcrQueueScheduler.ListTasksAsync) or nameof(IOcrQueueScheduler.GetTaskProgress)
                or nameof(IOcrQueueScheduler.GetTaskFinishedAt)))
            {
                throw new InvalidOperationException("Mutating queue call on read: " + method.Name);
            }

            return method.Invoke(Target, args);
        }
    }

    private sealed class QueueContractExecutor : IOcrQueueTaskExecutor
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public readonly TaskCompletionSource<OcrQueueExecutionResult> Finish =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Executions;

        public async Task<OcrQueueExecutionResult> ExecuteAsync(OcrQueueTask task, CancellationToken cancellationToken,
            IProgress<OcrTaskProgressReport>? progress = null)
        {
            Interlocked.Increment(ref Executions);
            progress?.Report(new OcrTaskProgressReport(task.TaskId, OcrTaskStage.Recognizing, 0.25, "native progress"));
            Started.TrySetResult();
            return await Finish.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class NeverRetry : IOcrRetryPolicy
    {
        public string Classify(string? errorCode)
        {
            return OcrRetryClassification.NonRetryable;
        }

        public bool ShouldRetry(OcrQueueTask task, string? errorCode)
        {
            return false;
        }

        public TimeSpan GetNextDelay(int attemptCount)
        {
            return TimeSpan.Zero;
        }
    }
}
