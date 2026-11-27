using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Ocr;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

public sealed class OcrQueueContractEventTests
{
    [Theory]
    [InlineData(OcrQueueTaskState.Failed)]
    [InlineData(OcrQueueTaskState.Succeeded)]
    public async Task
        Native_queue_producer_is_translated_EXACTLY_ONCE_before_typed_consumer_with_original_control_port_identity(
            string state)
    {
        await using OcrQueueScheduler native = new(LibraryId.New(), new FixedClock(DateTimeOffset.UnixEpoch),
            new NoopExecutor());
        OcrQueueTask queued = (await native.EnqueueTestPagesAsync(DocumentInstanceId.New(), OcrPresetId.New(),
            [PageId.New()], OcrQueuePriority.UserStartedDocument)).Value;
        OcrQueueTask task = queued with
        {
            State = state, LastErrorCode = state == OcrQueueTaskState.Failed ? "upload_url_failed" : null,
            LastErrorMessage = state == OcrQueueTaskState.Failed ? "MinerU rejected model_version" : null
        };
        LocalLibraryOcrQueueUseCases port = new(native,
            _ => throw new InvalidOperationException("An event must not run a row read"));
        int nativeDeliveries = 0;
        int typedDeliveries = 0;
        object? actualSender = null;
        QueueChangedData? delivered = null;
        native.Changed += (_, _) => nativeDeliveries++;
        EventHandler<QueueChangedData> typedConsumer = (sender, change) =>
        {
            typedDeliveries++;
            actualSender = sender;
            delivered = change;
        };
        port.Changed += typedConsumer;
        MethodInfo producer =
            typeof(OcrQueueScheduler).GetMethod("OnChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        // Reflection emits at the NATIVE producer only. Passing native args directly to a typed UI handler bypasses the type checker and is invalid.
        producer.Invoke(native, [task, OcrQueueChangeKind.Updated]);
        nativeDeliveries.Should().Be(1);
        typedDeliveries.Should().Be(1, "each native event must cross the translation boundary exactly once");
        actualSender.Should().BeSameAs(port, "reader decoration cannot substitute the subscribed control identity");
        delivered.Should().BeOfType<QueueChangedData>();
        delivered!.ChangeKind.Should().Be(OcrQueueChangeKind.Updated);
        JsonSerializer.Serialize(delivered.Task).Should().Be(JsonSerializer.Serialize(task),
            "all task fields survive the one-way native→typed projection");
        typeof(OcrQueueViewModel).GetMethod("OnQueueChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetParameters()[1].ParameterType.Should()
            .Be(typeof(QueueChangedData), "never revert the typed consumer to native args");
        await port.StopAdmissionAsync();
        producer.Invoke(native, [task, OcrQueueChangeKind.Updated]);
        nativeDeliveries.Should().Be(2);
        typedDeliveries.Should().Be(1, "the disposed session adapter must unsubscribe from the native producer");
    }

    private sealed class NoopExecutor : IOcrQueueTaskExecutor
    {
        public Task<OcrQueueExecutionResult> ExecuteAsync(OcrQueueTask task, CancellationToken cancellationToken,
            IProgress<OcrTaskProgressReport>? progress = null)
        {
            return Task.FromResult(new OcrQueueExecutionResult(true, false));
        }
    }
}
