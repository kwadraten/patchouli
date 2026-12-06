using System.Reactive.Concurrency;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Headless;
using FluentAssertions;
using Microsoft.Reactive.Testing;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

[Collection("Avalonia")]
public sealed class OcrQueueRemoteContractTests
{
    [Fact]
    public async Task Old_peer_without_queue_capability_rejects_queue_page_and_port_without_transport()
    {
        // Own/dispose peer resources INSIDE the live dispatcher, as the existing UI fixtures do.
        // Disposing the headless dispatcher before asynchronous host/session cleanup can strand its captured continuations.
        using HeadlessUnitTestSession session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestApp));
        await At(session.Dispatch(async () =>
        {
            RemoteCatalogSessionTests.Peer peer = await At(RemoteCatalogSessionTests.Peer.CreateAsync(), "create peer");
            try
            {
                StrongBox<int> attempts = new(0);
                Func<HttpMessageHandler> transport = peer.Transport;
                Result<RemoteLibrarySession> connected =
                    await At(
                        RemoteLibrarySession.ConnectAsync(
                            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
                            () => new Attempts(new PeerCapabilityOmissionHandler(transport(), "ocrQueue"), attempts)),
                        "connect remote");
                connected.IsSuccess.Should().BeTrue(connected.ErrorCode);
                RemoteLibrarySession remote = connected.Value;
                try
                {
                    peer.Session.UseCases.Capabilities.OcrQueue.Should().BeTrue();
                    remote.Capabilities.OcrQueue.Should().BeFalse();
                    remote.Capabilities.OcrPresets.Should().BeTrue();
                    using (HttpClient http = new())
                    {
                        using HttpRequestMessage request = new(HttpMethod.Get,
                            peer.Server.Endpoint + CatalogPeerProtocol.SessionPath);
                        request.Headers.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", peer.Token);
                        using HttpResponseMessage response = await At(http.SendAsync(request), "descriptor send");
                        JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                            await At(response.Content.ReadAsStringAsync(), "descriptor body"),
                            CatalogPeerProtocol.Json)!.Value!.Capabilities.OcrQueue.Should().BeTrue();
                    }

                    int before = Volatile.Read(ref attempts.Value);
                    ILibraryUseCases cases = (ILibraryUseCases)remote;
                    using OcrQueuePageContractTests.FakeOwner owner = new();
                    using OcrQueueViewModel page = new(() => Task.FromResult(cases), owner, new TestScheduler(),
                        ImmediateScheduler.Instance);
                    page.StartObserving();
                    await At(page.RefreshAsync(), "page refresh");
                    await At(page.EnqueueTestCommand.ExecuteAsync(), "page enqueue test");
                    await At(page.StartCommand.ExecuteAsync(), "page start");
                    page.IsQueueRunning = true;
                    await At(page.StopCommand.ExecuteAsync(), "page stop");
                    await At(page.PauseGlobalCommand.ExecuteAsync(), "page pause");
                    page.IsGloballyPaused = true;
                    await At(page.ResumeGlobalCommand.ExecuteAsync(), "page resume");
                    OcrQueueTaskViewModel failed = new(OcrQueuePageContractTests.MemoryQueue.MakeTask("failed"),
                        "failed row", page, null, null, null, DateTimeOffset.UnixEpoch);
                    page.AddOcrRowForTesting(failed);
                    await At(page.RetryFailedCommand.ExecuteAsync(), "page bulk retry");
                    await At(page.ClearFinishedCommand.ExecuteAsync(), "page clear");
                    await At(page.CancelAsync(OcrQueueTaskId.New().ToString()), "page cancel");
                    await At(page.RetryAsync(OcrQueueTaskId.New().ToString()), "page retry");
                    owner.DeviceAcquires.Should().Be(0);
                    owner.Errors.Should().NotBeEmpty().And
                        .OnlyContain(error => error.Contains(SessionErrorCodes.CapabilityUnavailable));
                    ILibraryOcrQueueUseCases port = remote.OcrQueue;
                    port.Should().BeSameAs(UnavailableOcrQueue.Instance);
                    (await port.ReadAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.ListTasksAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(DocumentInstanceId.New())))
                        .ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.EnqueueTestPagesAsync(DocumentInstanceId.New(), OcrPresetId.New(), [PageId.New()],
                        "test")).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.StartAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.StopAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.PauseAsync("global")).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.ResumeAsync("global")).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.CancelTaskAsync(OcrQueueTaskId.New())).ErrorCode.Should()
                        .Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.RetryTaskAsync(OcrQueueTaskId.New())).ErrorCode.Should()
                        .Be(SessionErrorCodes.CapabilityUnavailable);
                    (await port.ClearFinishedAsync()).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
                    Volatile.Read(ref attempts.Value).Should().Be(before,
                        "the descriptor omits the OCR queue capability");
                }
                finally
                {
                    await At(remote.DisposeAsync().AsTask(), "remote disposal");
                }
            }
            finally
            {
                await At(peer.DisposeAsync().AsTask(), "peer disposal");
            }

            return true;
        }, CancellationToken.None), "headless dispatch", TimeSpan.FromSeconds(90));
    }

    private static async Task At(Task task, string step, TimeSpan? timeout = null)
    {
        try
        {
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException("OCR queue test stalled at: " + step, exception);
        }
    }

    private static async Task<T> At<T>(Task<T> task, string step)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException("OCR queue test stalled at: " + step, exception);
        }
    }

    private sealed class Attempts(HttpMessageHandler inner, StrongBox<int> calls) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Value);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
