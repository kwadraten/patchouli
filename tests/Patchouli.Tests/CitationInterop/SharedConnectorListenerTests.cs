using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.ZoteroConnector;

namespace Patchouli.Tests.CitationInterop;

/// <summary>Real shared Kestrel listener: Connector policy cannot weaken or pre-empt CAYW policy.</summary>
public sealed class SharedConnectorListenerTests
{
    [Fact]
    public async Task Connector_and_cayw_are_reachable_on_one_listener_with_separate_origin_policy()
    {
        await using CaywIndependentTestContext context = await CaywIndependentTestContext.CreateAsync();
        await using Listener listener = await StartAsync(context, new CaptureProbe());

        WireResponse ping = await ConnectorPostAsync(listener.Url("/connector/ping"), "{}");
        ping.StatusCode.Should().Be(200);
        ping.Body.Should().Contain("\"saveItems\":true");
        AssertConnectorHeaders(ping);
        (await SendAsync("GET", listener.Url("/better-bibtex/cayw?probe=1")))
            .Body.Should().Be("ready");
        (await SendAsync("GET", listener.Url("/better-bibtex/cayw?probe=1"), null,
                ("Origin", "chrome-extension://test-extension")))
            .StatusCode.Should().Be(403, "allowing an extension on Connector must not change CAYW policy");
    }

    [Fact]
    public async Task Larger_metadata_batch_does_not_raise_the_json_rpc_limit()
    {
        await using CaywIndependentTestContext context = await CaywIndependentTestContext.CreateAsync();
        CaptureProbe capture = new();
        await using Listener listener = await StartAsync(context, capture);
        string batch = JsonSerializer.Serialize(new
        {
            sessionID = "shared-port",
            items = new[]
                { new { id = "one", itemType = "book", title = "Book", abstractNote = new string('a', 70_000) } }
        });

        WireResponse saved = await ConnectorPostAsync(listener.Url("/connector/saveItems"), batch);

        saved.StatusCode.Should().Be(201);
        saved.Body.Should().BeEmpty();
        capture.SaveCalls.Should().Be(1);
        AssertConnectorHeaders(saved);
        WireResponse rpc = await SendAsync("POST", listener.Url("/better-bibtex/json-rpc"),
            new string('a', 70_000), ("Content-Type", "application/json"));
        rpc.StatusCode.Should().Be(413, "the larger Connector cap must not widen the legacy RPC cap");
        WireResponse smallRoute = await ConnectorPostAsync(listener.Url("/connector/ping"), batch);
        smallRoute.StatusCode.Should().Be(413);
        AssertConnectorHeaders(smallRoute);
    }

    [Fact]
    public async Task Connector_host_rejection_keeps_protocol_headers_and_no_cors()
    {
        await using CaywIndependentTestContext context = await CaywIndependentTestContext.CreateAsync();
        await using Listener listener = await StartAsync(context, new CaptureProbe());

        WireResponse response = await SendAsync("GET", listener.Url("/connector/ping"), null,
            ("Host", "evil.example"));

        response.StatusCode.Should().Be(400);
        response.Body.Should().Contain(ZoteroConnectorRequestHandler.ErrorInvalidHost);
        AssertConnectorHeaders(response);
    }

    [Fact]
    public async Task Connector_only_mode_does_not_expose_disabled_cayw_routes()
    {
        await using CaywIndependentTestContext context = await CaywIndependentTestContext.CreateAsync();
        await using Listener listener = await StartAsync(context, new CaptureProbe(), false);

        (await ConnectorPostAsync(listener.Url("/connector/ping"), "{}")).StatusCode.Should().Be(200);
        (await SendAsync("GET", listener.Url("/better-bibtex/cayw?probe=1")))
            .StatusCode.Should().Be(404);
        (await SendAsync("POST", listener.Url("/better-bibtex/json-rpc"), "{}",
            ("Content-Type", "application/json"))).StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task Missing_session_returns_explicit_failure_with_connector_headers()
    {
        await using CaywIndependentTestContext context = await CaywIndependentTestContext.CreateAsync();
        await using Listener listener = await StartAsync(context, null);

        WireResponse response = await ConnectorPostAsync(listener.Url("/connector/getSelectedCollection"), "{}");

        response.StatusCode.Should().Be(503);
        response.Body.Should().Contain(WebCaptureErrorCodes.LibraryNotWritable);
        AssertConnectorHeaders(response);
    }

    private sealed record WireResponse(int StatusCode, string Body, IReadOnlyDictionary<string, string> Headers);

    private static async Task<WireResponse> SendAsync(string method, string url, string? body = null,
        params (string Name, string Value)[] headers)
    {
        using SocketsHttpHandler transport = new() { UseProxy = false, AllowAutoRedirect = false };
        using HttpClient client = new(transport) { Timeout = TimeSpan.FromSeconds(30) };
        using HttpRequestMessage request = new(new HttpMethod(method), url);
        if (body is not null)
        {
            request.Content = new StringContent(body);
        }

        foreach ((string name, string value) in headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                request.Content!.Headers.Remove(name);
                request.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        Dictionary<string, string> responseHeaders = response.Headers.Concat(response.Content.Headers)
            .ToDictionary(static pair => pair.Key, static pair => string.Join(",", pair.Value),
                StringComparer.OrdinalIgnoreCase);
        return new WireResponse((int)response.StatusCode, await response.Content.ReadAsStringAsync(), responseHeaders);
    }

    private static Task<WireResponse> ConnectorPostAsync(string url, string body)
    {
        return SendAsync("POST", url, body, ("Content-Type", "application/json"),
            ("X-Zotero-Connector-API-Version", "3"), ("Origin", "chrome-extension://test-extension"));
    }

    private static void AssertConnectorHeaders(WireResponse response)
    {
        response.Headers["X-Zotero-Version"].Should().Be(ZoteroConnectorRequestHandler.CompatibilityGateVersion);
        response.Headers["X-Zotero-Connector-API-Version"].Should().Be("3");
        response.Headers.Should().NotContainKey("Access-Control-Allow-Origin");
    }

    private static async Task<Listener> StartAsync(CaywIndependentTestContext context, IWebCaptureService? capture,
        bool citationEnabled = true)
    {
        TcpListener reservation = new(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        CitationInteropHttpServer server = new(new CaywRequestHandler(context.Interop, new CountingCitationBridge()),
            new JsonRpcHandler(context.Interop), connector: new ZoteroConnectorRequestHandler(() => capture),
            citationEnabled: citationEnabled);
        try
        {
            await server.StartAsync(port);
            return new Listener(server, port);
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private sealed record Listener(CitationInteropHttpServer Server, int Port) : IAsyncDisposable
    {
        public string Url(string path)
        {
            return $"http://127.0.0.1:{Port}{path}";
        }

        public ValueTask DisposeAsync()
        {
            return Server.DisposeAsync();
        }
    }

    private sealed class CaptureProbe : IWebCaptureService
    {
        private readonly WebCaptureTarget _target = new("L:test", "Test", 0, LibraryId.New(), null);
        public int SaveCalls { get; private set; }

        public Task<Result<WebCaptureTarget>> GetCurrentTargetAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<WebCaptureTarget>.Success(_target));
        }

        public Task<Result<WebCaptureBatchResult>> SaveBatchAsync(WebCaptureBatch batch,
            CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            return Task.FromResult(
                Result<WebCaptureBatchResult>.Success(new WebCaptureBatchResult(batch.SessionId, _target, [])));
        }

        public Task<Result<WebCaptureAttachmentResult>> SaveAttachmentAsync(WebCaptureAttachmentRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<WebCaptureAttachmentResult>.Failure(
                WebCaptureErrorCodes.UnsupportedCapability, "The probe does not save attachments."));
        }
    }
}
