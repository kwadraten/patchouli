using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.UseCases;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;
using Patchouli.Host.Composition;
using Patchouli.UI;

namespace Patchouli.Tests.CitationInterop;

/// <summary>
/// Independent verification of the interop host lifecycle (issue #14 §5,
/// checklist items 1/7): a disabled service binds nothing, an occupied port
/// is a diagnosable error state rather than a silent rebind, and a running
/// host serves exactly its own library over real HTTP.
/// </summary>
public sealed class CaywIndependentHostTests
{
    private sealed class HostFixture : IAsyncDisposable
    {
        public required string TempRoot { get; init; }

        public required HostServices Services { get; init; }
        public required ILibraryUseCases UseCases { get; init; }

        public static async Task<HostFixture> CreateAsync()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"patchouli-cayw-host-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            string databasePath = Path.Combine(tempRoot, "runtime.sqlite");
            PatchouliAppSettings defaults = PatchouliAppSettings.Default();
            PatchouliAppSettings settings = defaults with
            {
                Runtime = defaults.Runtime with
                {
                    RuntimeDatabasePath = databasePath,
                    DefaultSyncRoot = Path.Combine(tempRoot, "sync"),
                    DefaultStagingRoot = Path.Combine(tempRoot, "staging"),
                    LogDirectory = Path.Combine(tempRoot, "logs")
                }
            };
            HostServices services = await HostServices.CreateAsync(
                databasePath, settings, Path.Combine(tempRoot, "appsettings.json"));
            Result<LibraryMetadata> create = await services.Library.CreateLibraryAsync("CAYW Host Test");
            create.IsSuccess.Should().BeTrue(create.ErrorMessage);
            return new HostFixture
                { TempRoot = tempRoot, Services = services, UseCases = new LocalLibraryUseCases(services) };
        }

        public ValueTask DisposeAsync()
        {
            SqliteTestCleanup.ReleasePoolsInDirectory(TempRoot);
            try
            {
                Directory.Delete(TempRoot, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return ValueTask.CompletedTask;
        }
    }

    private static int GetFreeTcpPort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Connector_only_host_saves_through_the_session_use_case_into_the_selected_collection()
    {
        await using HostFixture fixture = await HostFixture.CreateAsync();
        Result<Collection> inbox = await fixture.Services.Collections.CreateCollectionAsync("Inbox");
        inbox.IsSuccess.Should().BeTrue(inbox.ErrorMessage);
        SelectedCollectionBridge bridge = new(inbox.Value.CollectionId);
        await using CitationInteropHost host = new(new LocalLibraryUseCases(fixture.Services, bridge), bridge,
            (_, _, _) => { });
        int port = GetFreeTcpPort();

        await host.StartAsync(new CitationInteropAppSettings(false, port) { ZoteroConnectorEnabled = true });

        host.IsRunning.Should().BeTrue(host.Status.Detail);
        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false });

        HttpRequestMessage Post(string path, string json)
        {
            HttpRequestMessage message = new(HttpMethod.Post, $"http://127.0.0.1:{port}{path}")
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            message.Headers.Add("X-Zotero-Connector-API-Version", "3");
            return message;
        }

        using HttpResponseMessage target = await client.SendAsync(Post("/connector/getSelectedCollection", "{}"));
        target.StatusCode.Should().Be(HttpStatusCode.OK);
        (await target.Content.ReadAsStringAsync()).Should().Contain("Inbox");
        using HttpResponseMessage saved = await client.SendAsync(Post("/connector/saveItems",
            """{"sessionID":"e2e","uri":"https://example.org/a","items":[{"id":"k","itemType":"book","title":"Connector E2E"}]}"""));
        saved.StatusCode.Should().Be(HttpStatusCode.Created);
        using HttpResponseMessage repeated = await client.SendAsync(Post("/connector/saveItems",
            """{"sessionID":"e2e","items":[{"id":"k","itemType":"book","title":"Connector E2E"}]}"""));
        repeated.StatusCode.Should().Be(HttpStatusCode.Conflict, "a retried session must not write twice");

        Result<IReadOnlyList<Core.Ids.ItemId>> members =
            await fixture.Services.Collections.GetCollectionItemIdsAsync(inbox.Value.CollectionId);
        members.Value.Should().ContainSingle();
        (await fixture.Services.Items.GetItemAsync(members.Value[0])).Value.Title.Should().Be("Connector E2E");
        (await client.GetAsync($"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "CAYW stays disabled when only the Connector is enabled");
    }

    private sealed class SelectedCollectionBridge(Core.Ids.CollectionId selected)
        : ICitationDesktopBridge, Patchouli.Core.Capture.IWebCaptureTargetProvider
    {
        private readonly UnavailableCitationDesktopBridge _inner = UnavailableCitationDesktopBridge.Instance;
        public bool IsInteractiveAvailable => false;

        public Task<CitationPickBridgeResult> PickCitationsAsync(ICitationUseCases citations,
            CancellationToken cancellationToken)
        {
            return _inner.PickCitationsAsync(citations, cancellationToken);
        }

        public Task<IReadOnlyList<Core.Ids.ItemId>> GetSelectedItemIdsAsync(
            CancellationToken cancellationToken)
        {
            return _inner.GetSelectedItemIdsAsync(cancellationToken);
        }

        public Task SetClipboardTextAsync(string text, CancellationToken cancellationToken)
        {
            return _inner.SetClipboardTextAsync(text, cancellationToken);
        }

        public Task SelectItemsAsync(IReadOnlyList<Core.Ids.ItemId> itemIds,
            CancellationToken cancellationToken)
        {
            return _inner.SelectItemsAsync(itemIds, cancellationToken);
        }

        public Task MinimizeMainWindowAsync(CancellationToken cancellationToken)
        {
            return _inner.MinimizeMainWindowAsync(cancellationToken);
        }

        public Task ActivateMainWindowAsync(CancellationToken cancellationToken)
        {
            return _inner.ActivateMainWindowAsync(cancellationToken);
        }

        public Task<Core.Ids.CollectionId?> GetSelectedCollectionAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<Core.Ids.CollectionId?>(selected);
        }
    }

    [Fact]
    public async Task Disabled_service_binds_nothing()
    {
        await using HostFixture fixture = await HostFixture.CreateAsync();
        int port = GetFreeTcpPort();
        await using CitationInteropHost host = new(
            fixture.UseCases, UnavailableCitationDesktopBridge.Instance, (_, _, _) => { });

        await host.StartAsync(new CitationInteropAppSettings(false, port));

        host.Status.Status.Should().Be(CitationInteropHostStatus.Stopped);
        host.IsRunning.Should().BeFalse();

        // Nothing may listen on the configured port while disabled (curl
        // reports a refused connection: non-zero exit code, no HTTP status).
        LoopbackHttpResponse probe = await LoopbackHttp.SendAsync(
            "GET", $"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1");
        probe.StatusCode.Should().Be(0);
        probe.ExitCode.Should().NotBe(0);
    }

    [Fact]
    public async Task Occupied_port_is_an_error_state_and_the_host_recovers_on_a_free_port()
    {
        await using HostFixture fixture = await HostFixture.CreateAsync();
        int port = GetFreeTcpPort();
        TcpListener squatter = new(IPAddress.Loopback, port);
        squatter.Start();
        await using CitationInteropHost host = new(
            fixture.UseCases, UnavailableCitationDesktopBridge.Instance, (_, _, _) => { });
        try
        {
            await host.StartAsync(new CitationInteropAppSettings(true, port));

            host.Status.Status.Should().Be(CitationInteropHostStatus.Error);
            host.IsRunning.Should().BeFalse();
            host.Status.Detail.Should().Contain(port.ToString(),
                "the settings page must be able to explain the bind conflict");
        }
        finally
        {
            squatter.Stop();
        }

        // After the conflict clears, the same host starts cleanly — and did
        // not silently move to another port in the meantime.
        await host.StartAsync(new CitationInteropAppSettings(true, port));
        host.Status.Status.Should().Be(CitationInteropHostStatus.Running);
        host.Endpoint.Should().Be($"http://127.0.0.1:{port}");

        LoopbackHttpResponse probe = await LoopbackHttp.SendAsync(
            "GET", $"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1");
        // Headless bridge: probe must report the non-interactive state.
        probe.StatusCode.Should().Be(503);

        await host.StopAsync();
        host.Status.Status.Should().Be(CitationInteropHostStatus.Stopped);
    }

    [Fact]
    public async Task Running_host_serves_its_own_library_and_interactive_probe_is_ready()
    {
        await using HostFixture fixture = await HostFixture.CreateAsync();
        Result<ItemMetadata> created = await fixture.Services.Items.CreateItemAsync(
            new CreateItemRequest("book", "Hosted Library Book"));
        created.IsSuccess.Should().BeTrue(created.ErrorMessage);

        int port = GetFreeTcpPort();
        CountingCitationBridge bridge = new();
        await using CitationInteropHost host = new(fixture.UseCases, bridge, (_, _, _) => { });
        await host.StartAsync(new CitationInteropAppSettings(true, port));
        host.IsRunning.Should().BeTrue();

        LoopbackHttpResponse probe = await LoopbackHttp.SendAsync(
            "GET", $"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1");
        probe.StatusCode.Should().Be(200);
        probe.Body.Should().Be("ready");
        bridge.AssertNoBridgeCalls();

        LoopbackHttpResponse rpc = await LoopbackHttp.SendAsync(
            "POST", $"http://127.0.0.1:{port}/better-bibtex/json-rpc",
            """{"jsonrpc":"2.0","method":"item.search","params":["Hosted"]}""",
            ("Content-Type", "application/json"));
        rpc.StatusCode.Should().Be(200);
        JsonObject envelope = JsonNode.Parse(rpc.Body)!.AsObject();
        envelope["result"]!.AsArray().Single()!.AsObject()["citekey"]!.GetValue<string>()
            .Should().Be(created.Value.CitationKey);
    }

    [Fact]
    public async Task Disposing_a_running_host_stops_the_listener_before_returning()
    {
        await using HostFixture fixture = await HostFixture.CreateAsync();
        int port = GetFreeTcpPort();
        CitationInteropHost host = new(
            fixture.UseCases, UnavailableCitationDesktopBridge.Instance, (_, _, _) => { });
        await host.StartAsync(new CitationInteropAppSettings(true, port));
        host.IsRunning.Should().BeTrue();

        await host.DisposeAsync();

        host.IsRunning.Should().BeFalse();
        host.Status.Status.Should().Be(CitationInteropHostStatus.Stopped);
        LoopbackHttpResponse probe = await LoopbackHttp.SendAsync(
            "GET", $"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1");
        probe.StatusCode.Should().Be(0, "DisposeAsync must not leave the listener bound");
    }

    [Fact]
    public async Task Stopping_the_host_cancels_an_in_flight_pick_and_frees_the_port_immediately()
    {
        await using HostFixture fixture = await HostFixture.CreateAsync();
        Result<ItemMetadata> created = await fixture.Services.Items.CreateItemAsync(
            new CreateItemRequest("book", "Stop Race Book"));
        created.IsSuccess.Should().BeTrue(created.ErrorMessage);

        TaskCompletionSource pickEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releasePick = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CountingCitationBridge bridge = new()
        {
            OnPick = async cancellationToken =>
            {
                pickEntered.TrySetResult();
                try
                {
                    await releasePick.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Model the real race at the picker window: the user
                    // confirmed in the same instant the window was closed by
                    // cancellation, so the bridge hands back a CONFIRMED
                    // result whose request is already cancelled. Only the
                    // handler's completion guard can keep it inert.
                    return new CitationPickBridgeResult(
                        CitationPickOutcome.Confirmed, [new CitationBridgePickEntry(created.Value.ItemId)]);
                }

                return CitationPickBridgeResult.CancelledResult;
            }
        };
        int port = GetFreeTcpPort();
        await using CitationInteropHost host = new(fixture.UseCases, bridge, (_, _, _) => { });
        await host.StartAsync(new CitationInteropAppSettings(true, port));
        host.IsRunning.Should().BeTrue();

        using Process client = LoopbackHttp.StartRequest(
            "GET", $"http://127.0.0.1:{port}/better-bibtex/cayw?format=latex&clipboard=1&select=1",
            out string bodyFile);
        try
        {
            await pickEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Stopping must cancel the pick explicitly and finish promptly —
            // not wait for a Kestrel drain behind a still-open picker.
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
            host.Status.Status.Should().Be(CitationInteropHostStatus.Stopped);

            // The in-flight request converges to the cancelled shape.
            await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            LoopbackHttpResponse response = LoopbackHttp.ReadResult(client, bodyFile);
            response.StatusCode.Should().Be(200);
            response.Body.Should().BeEmpty();
        }
        finally
        {
            if (!client.HasExited)
            {
                client.Kill(true);
            }

            releasePick.TrySetResult();
        }

        // The racing confirmation produced no side effects on the old
        // library (the request asked for clipboard + select).
        bridge.ClipboardCalls.Should().Be(0);
        bridge.SelectCalls.Should().Be(0);

        // The port was released as part of the stop: a new host generation
        // binds it immediately and serves.
        CountingCitationBridge nextBridge = new();
        await using CitationInteropHost nextHost = new(fixture.UseCases, nextBridge, (_, _, _) => { });
        await nextHost.StartAsync(new CitationInteropAppSettings(true, port));
        nextHost.IsRunning.Should().BeTrue();
        LoopbackHttpResponse probe = await LoopbackHttp.SendAsync(
            "GET", $"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1");
        probe.StatusCode.Should().Be(200);
        probe.Body.Should().Be("ready");
        await nextHost.StopAsync();
    }
}
