using System.Net;
using System.Text;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.McpServer;
using Patchouli.Tests.CitationInterop;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;

namespace Patchouli.Tests;

public sealed class LibraryDeviceRuntimeTests
{
    [Fact]
    public async Task Listeners_survive_switch_and_no_session_window_is_explicitly_unavailable()
    {
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase first = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using TemporarySqliteDatabase second = await TemporarySqliteDatabase.CreateMigratedAsync();
        LibrarySessionOpenRequest configuration = Request(first, settings);
        await using LibraryDeviceRuntime runtime = new(configuration);
        using HttpClient client = Client();
        int citationPort = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort();
        await runtime.CitationInterop.StartAsync(new CitationInteropAppSettings(true, citationPort)
            { ZoteroConnectorEnabled = true });
        await runtime.Mcp.StartAsync(PatchouliAppSettings.Load(settings.Path).Mcp with
        {
            Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort()
        });
        runtime.Mcp.IsRunning.Should().BeTrue();
        McpHttpServer? listener = runtime.Mcp.Server;
        int citationTransitions = 0;
        int mcpTransitions = 0;
        runtime.CitationInterop.StatusChanged += (_, _) => Interlocked.Increment(ref citationTransitions);
        runtime.Mcp.StatusChanged += (_, _) => Interlocked.Increment(ref mcpTransitions);
        string endpoint = runtime.Mcp.Endpoint;
        await AssertUnavailableAsync(client, endpoint, citationPort);

        LibrarySession old = (LibrarySession)await runtime.OpenAsync(configuration);
        (await old.Services.Library.CreateLibraryAsync("First Library")).IsSuccess.Should().BeTrue();
        (await old.Services.Items.CreateItemAsync(new CreateItemRequest("book", "First Item"))).IsSuccess.Should()
            .BeTrue();
        ILibraryRequestLease lease = runtime.TryAcquire()!;
        long generation = lease.Generation;
        lease.IsCurrent.Should().BeTrue();
        lease.Dispose();
        (await RpcAsync(client, citationPort, "First Item")).Body.Should().Contain("First Item");
        (await McpFetchAsync(client, endpoint)).Body.Should().Contain("First Library");

        LibrarySession current = (LibrarySession)await runtime.OpenAsync(Request(second, settings));
        runtime.Generation.Should().BeGreaterThan(generation);
        lease.IsCurrent.Should().BeFalse();
        (await current.Services.Library.CreateLibraryAsync("Second Library")).IsSuccess.Should().BeTrue();
        (await current.Services.Items.CreateItemAsync(new CreateItemRequest("book", "Second Item"))).IsSuccess.Should()
            .BeTrue();
        runtime.Mcp.Server.Should().BeSameAs(listener);
        runtime.Mcp.Endpoint.Should().Be(endpoint);
        runtime.CitationInterop.IsRunning.Should().BeTrue();
        (await RpcAsync(client, citationPort, "Second Item")).Body.Should().Contain("Second Item");
        (await RpcAsync(client, citationPort, "First Item")).Body.Should().NotContain("First Item");
        (await McpFetchAsync(client, endpoint)).Body.Should().Contain("Second Library").And.NotContain("First Library");
        // The device path must retain attachment staging, not silently fall back to the 501 port.
        (await ConnectorAsync(client, citationPort, "saveItems",
                """{"sessionID":"device-staging","items":[{"id":"parent","itemType":"book","title":"Attachment parent"}]}"""))
            .Status.Should().Be(201);
        using (HttpRequestMessage attachment = new(HttpMethod.Post,
                   $"http://127.0.0.1:{citationPort}/connector/saveAttachment?sessionID=device-staging"))
        {
            attachment.Content = new StringContent("not a PDF", Encoding.UTF8, "application/pdf");
            attachment.Headers.Add("X-Zotero-Connector-API-Version", "3");
            attachment.Headers.Add("X-Metadata",
                """{"id":"attachment","parentItemID":"parent","contentType":"application/pdf","title":"probe.pdf"}""");
            using HttpResponseMessage rejected = await client.SendAsync(attachment);
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await rejected.Content.ReadAsStringAsync()).Should().Contain("MIME_MISMATCH");
        }

        (await old.UseCases.Citations.SearchAsync("")).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await old.UseCases.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(10))).ErrorCode.Should()
            .Be(SessionErrorCodes.Unavailable);
        await runtime.CloseAsync();
        await AssertUnavailableAsync(client, endpoint, citationPort);
        runtime.Mcp.Server.Should().BeSameAs(listener);
        citationTransitions.Should().Be(0, "opening, switching and closing Libraries must never restart the listener");
        mcpTransitions.Should().Be(0, "the device MCP listener must not change lifecycle state on a Library switch");
    }

    [Fact]
    public async Task Switch_drains_capture_on_old_library_and_rejects_new_requests_until_install()
    {
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase first = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using TemporarySqliteDatabase second = await TemporarySqliteDatabase.CreateMigratedAsync();
        CaptureBridge bridge = new();
        LibrarySessionOpenRequest configuration = Request(first, settings) with { CitationBridgeFactory = _ => bridge };
        await using LibraryDeviceRuntime runtime = new(configuration);
        LibrarySession old = (LibrarySession)await runtime.OpenAsync(configuration);
        (await old.Services.Library.CreateLibraryAsync("First")).IsSuccess.Should().BeTrue();
        int port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort();
        await runtime.CitationInterop.StartAsync(new CitationInteropAppSettings(true, port)
            { ZoteroConnectorEnabled = true });
        using HttpClient client = Client();
        Task<Wire> save = ConnectorAsync(client, port, "saveItems",
            """{"sessionID":"old-generation","items":[{"id":"one","itemType":"book","title":"Drained capture"}]}""");
        await bridge.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ILibraryRequestLease lease = runtime.TryAcquire()!;
        Task<object> switching = runtime.OpenAsync(Request(second, settings));
        try
        {
            runtime.IsAvailable.Should().BeFalse();
            lease.IsCurrent.Should().BeFalse();
            lease.Invalidation.IsCancellationRequested.Should().BeTrue();
            runtime.TryAcquire().Should().BeNull();
            switching.IsCompleted.Should().BeFalse();
            (await ConnectorAsync(client, port, "getSelectedCollection", "{}")).Status.Should().Be(503);
            bridge.Cancelled.Should().BeFalse("short capture work must drain, not be cancelled by a switch");
        }
        finally
        {
            lease.Dispose();
            bridge.Release.TrySetResult();
        }

        (await save.WaitAsync(TimeSpan.FromSeconds(15))).Status.Should().Be(201);
        LibrarySession incoming = (LibrarySession)await switching.WaitAsync(TimeSpan.FromSeconds(30));
        incoming.Should().NotBeSameAs(old);
        (await incoming.Services.Library.CreateLibraryAsync("Second")).IsSuccess.Should().BeTrue();
        (await ConnectorAsync(client, port, "getSelectedCollection", "{}")).Body.Should().Contain("Second");
        await using SqliteConnection connection = first.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        (await connection.ExecuteScalarAsync<int>("select count(*) from items where title = @Title",
            new { Title = "Drained capture" })).Should().Be(1);
        (await old.UseCases.Capture.GetCurrentTargetAsync()).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
    }

    [Fact]
    public async Task Switch_cancels_open_picker_without_waiting_for_human_and_ignores_late_confirmation()
    {
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase first = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using TemporarySqliteDatabase second = await TemporarySqliteDatabase.CreateMigratedAsync();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CountingCitationBridge bridge = new();
        bridge.OnPick = async token =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Simulate a picker racing its close: a late confirmation must still be ignored.
                return new CitationPickBridgeResult(CitationPickOutcome.Confirmed,
                    [new CitationBridgePickEntry(ItemId.New())]);
            }

            return CitationPickBridgeResult.CancelledResult;
        };
        LibrarySessionOpenRequest configuration = Request(first, settings) with { CitationBridgeFactory = _ => bridge };
        await using LibraryDeviceRuntime runtime = new(configuration);
        LibrarySession session = (LibrarySession)await runtime.OpenAsync(configuration);
        (await session.Services.Library.CreateLibraryAsync("First")).IsSuccess.Should().BeTrue();
        int port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort();
        await runtime.CitationInterop.StartAsync(new CitationInteropAppSettings(true, port));
        using HttpClient client = Client();
        Task<Wire> pick = SendAsync(client, HttpMethod.Get,
            $"http://127.0.0.1:{port}/better-bibtex/cayw?format=latex&clipboard=1&select=1&minimize=1");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runtime.OpenAsync(Request(second, settings)).WaitAsync(TimeSpan.FromSeconds(30));
        Wire cancelled = await pick.WaitAsync(TimeSpan.FromSeconds(10));
        cancelled.Status.Should().Be(200);
        cancelled.Body.Should().BeEmpty();
        bridge.ClipboardCalls.Should().Be(0);
        bridge.SelectCalls.Should().Be(0);
        bridge.MinimizeCalls.Should().Be(0);
        runtime.CitationInterop.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task Headless_device_composition_starts_publishes_and_releases_library_lease()
    {
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        string leaseRoot = Path.Combine(Path.GetTempPath(), $"device-headless-{Guid.NewGuid():N}");
        try
        {
            LibrarySessionOpenRequest configuration = Request(database, settings) with
            {
                Ownership = LibrarySessionOwnership.Headless,
                LeaseDirectory = leaseRoot
            };
            await using (LibraryDeviceRuntime runtime = new(configuration))
            {
                LibrarySession session = (LibrarySession)await runtime.OpenAsync(configuration);
                (await session.Services.Library.CreateLibraryAsync("Headless device")).IsSuccess.Should().BeTrue();
                (await session.StartMcpFromPersistedSettingsAsync(true)).Should().BeTrue();
                await session.PublishAsync();
                RuntimeHostDiscoveryRecord?
                    discovery = await RuntimeHostCoordinator.ReadAsync(database.Path, leaseRoot);
                discovery.Should().NotBeNull();
                discovery!.Endpoint.Should().Be(runtime.Mcp.Endpoint);
                runtime.Mcp.Server!.HostLibraryId.Should().Be(discovery.LibraryId);
                RuntimeHostCoordinator.TryAcquire(database.Path, RuntimeHostKind.Desktop, leaseRoot).Should().BeNull();
                using HttpClient client = Client();
                (await McpFetchAsync(client, runtime.Mcp.Endpoint)).Body.Should().Contain("Headless device");
            }

            await using RuntimeHostLease? released =
                RuntimeHostCoordinator.TryAcquire(database.Path, RuntimeHostKind.Headless, leaseRoot);
            released.Should().NotBeNull();
        }
        finally
        {
            TestTempFileCleanup.DeleteDirectoryWithRetry(leaseRoot);
        }
    }

    private static LibrarySessionOpenRequest Request(TemporarySqliteDatabase database,
        TemporaryAppSettingsFile settings)
    {
        return new LibrarySessionOpenRequest(database.Path, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(settings.Path),
            settings.Path);
    }

    private static HttpClient Client()
    {
        return new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(40) };
    }

    private sealed record Wire(int Status, string Body);

    private static async Task<Wire> SendAsync(HttpClient client, HttpMethod method, string url, string? body = null,
        bool connector = false)
    {
        using HttpRequestMessage request = new(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (connector)
        {
            request.Headers.Add("X-Zotero-Connector-API-Version", "3");
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return new Wire((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Task<Wire> ConnectorAsync(HttpClient client, int port, string method, string body)
    {
        return SendAsync(client, HttpMethod.Post, $"http://127.0.0.1:{port}/connector/{method}", body, true);
    }

    private static Task<Wire> RpcAsync(HttpClient client, int port, string query)
    {
        return SendAsync(client, HttpMethod.Post, $"http://127.0.0.1:{port}/better-bibtex/json-rpc",
            System.Text.Json.JsonSerializer.Serialize(new { method = "item.search", @params = new[] { query } }));
    }

    private static Task<Wire> McpFetchAsync(HttpClient client, string endpoint)
    {
        return SendAsync(client, HttpMethod.Post, endpoint,
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"patchouli.fetch","arguments":{"uris":["patchouli://library.yml"],"format":"json"}}}""");
    }

    private static async Task AssertUnavailableAsync(HttpClient client, string endpoint, int port)
    {
        Wire cayw = await SendAsync(client, HttpMethod.Get, $"http://127.0.0.1:{port}/better-bibtex/cayw?probe=1");
        cayw.Status.Should().Be(503);
        cayw.Body.Should().Contain(SessionErrorCodes.Unavailable);
        Wire rpc = await RpcAsync(client, port, "anything");
        rpc.Status.Should().Be(503);
        rpc.Body.Should().Contain(SessionErrorCodes.Unavailable);
        foreach (string method in new[] { "ping", "getSelectedCollection", "saveItems", "saveAttachment" })
        {
            Wire connector = await ConnectorAsync(client, port, method, "{}");
            connector.Status.Should().Be(503);
            connector.Body.Should().Contain(WebCaptureErrorCodes.LibraryNotWritable);
        }

        Wire mcp = await McpFetchAsync(client, endpoint);
        mcp.Status.Should().Be(503);
        mcp.Body.Should().Contain("UNAVAILABLE");
    }

    private sealed class CaptureBridge : ICitationDesktopBridge, IWebCaptureTargetProvider
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled { get; private set; }

        public async Task<CollectionId?> GetSelectedCollectionAsync(CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return null;
        }

        public bool IsInteractiveAvailable => true;

        public Task<CitationPickBridgeResult> PickCitationsAsync(ICitationUseCases citations,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(CitationPickBridgeResult.CancelledResult);
        }

        public Task<IReadOnlyList<ItemId>> GetSelectedItemIdsAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ItemId>>([]);
        }

        public Task SetClipboardTextAsync(string text, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task SelectItemsAsync(IReadOnlyList<ItemId> itemIds, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task MinimizeMainWindowAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task ActivateMainWindowAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}
