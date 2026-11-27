using System.Reflection;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Ocr;
using Patchouli.UseCases;

namespace Patchouli.Tests;

public sealed class OcrQueueContractDrainTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OCR_queue_void_and_result_controls_are_counted_refused_after_stop_and_drained_before_disposal(
        bool voidControl)
    {
        IOcrQueueScheduler scheduler = DispatchProxy.Create<IOcrQueueScheduler, HeldQueueControl>();
        HeldQueueControl held = (HeldQueueControl)(object)scheduler;
        LocalLibraryOcrQueueUseCases port = new(scheduler,
            _ => throw new InvalidOperationException("Control must not borrow a row read"));
        Task pending = voidControl ? port.StartAsync() : port.RetryTaskAsync(OcrQueueTaskId.New());
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task drain = port.StopAdmissionAsync();
        drain.IsCompleted.Should()
            .BeFalse("BOTH void and Result controls own the same admission lease while in flight");
        (await port.StartAsync()).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await port.RetryTaskAsync(OcrQueueTaskId.New())).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await port.ReadAsync()).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        held.Calls.Should().Be(1);
        held.Release.TrySetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        await drain.WaitAsync(TimeSpan.FromSeconds(10));
        held.Calls.Should().Be(1);
        if (voidControl)
        {
            (await (Task<Result>)pending).IsSuccess.Should().BeTrue();
        }
        else
        {
            (await (Task<Result<Patchouli.UseCases.Ocr.QueueTaskData>>)pending).ErrorMessage.Should()
                .Be("Original native error remains intact.");
        }
    }

    public class HeldQueueControl : DispatchProxy
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is "add_Changed" or "remove_Changed")
            {
                return null;
            }

            Calls++;
            Entered.TrySetResult();
            return method.Name == nameof(IOcrQueueScheduler.StartAsync) ? Release.Task : CompleteRetry();
        }

        private async Task<Result<OcrQueueTask>> CompleteRetry()
        {
            await Release.Task;
            return Result<OcrQueueTask>.Failure(AppErrorCodes.NotFound, "Original native error remains intact.");
        }
    }
}
