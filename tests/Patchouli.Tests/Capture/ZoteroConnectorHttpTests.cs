using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.ZoteroConnector;

namespace Patchouli.Tests.Capture;

/// <summary>
/// Real Kestrel + curl transport tests for the Zotero Connector M1 adapter (issue #59). The
/// handler is mounted the way the shared loopback interop listener will mount it: matched by
/// path prefix before any other route policy, with the global body limit at least
/// <see cref="ZoteroConnectorRequestHandler.MaxRequestBodyBytes"/>.
/// </summary>
public sealed class ZoteroConnectorHttpTests
{
    private static readonly (string, string)[] Api =
    [
        ("Content-Type", "application/json"), ("X-Zotero-Version", "5.0.0"),
        ("X-Zotero-Connector-API-Version", "3")
    ];

    [Fact]
    public async Task Browser_refreshes_the_merged_catalog_and_loads_only_installed_scripts()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        TranslatorRegistry registry = new(context.SearchRoot);
        using TranslatorFeed feed = new();
        TranslatorStore store = new(registry, feed.CreateClient);
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture, store: store);
        await store.InstallAsync((await store.RefreshAsync(default)).Single(item => item.FileName == "CNKI.js"),
            default);
        HttpReply ping = await server.SendAsync("POST", "/connector/ping", "{}", Api);
        using JsonDocument response = JsonDocument.Parse(ping.Body);
        JsonElement prefs = response.RootElement.GetProperty("prefs");
        prefs.GetProperty("sortedTranslatorHash").GetString().Should().Be(registry.Current.Hash);
        prefs.GetProperty("translatorsHash").GetString().Should().NotBeNullOrEmpty();
        HttpReply catalog = await server.SendAsync("POST", "/connector/getTranslators", "{}", Api);
        catalog.Status.Should().Be(200);
        catalog.Body.Should().Contain("Official").And.Contain("CNKI").And.NotContain("Original");
        string request = JsonSerializer.Serialize(new { translatorID = TranslatorFeed.WebId });
        HttpReply code = await server.SendAsync("POST", "/connector/getTranslatorCode", request, Api);
        code.ContentType.Should().StartWith("text/plain");
        code.Body.Should().Contain("translator.setTranslator");
        string path = Path.Combine(context.SearchRoot, "zotero-translators.json");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        feed.FailOfficial = true;
        (await server.SendAsync("POST", "/connector/getTranslators", "{}", Api)).Body.Should().Be(catalog.Body);
        feed.FailOfficial = false;
        feed.OfficialLabel = "Updated official";
        (await server.SendAsync("POST", "/connector/getTranslators", "{}", Api)).Body.Should()
            .Contain("Updated official").And.Contain("CNKI");
        await store.RemoveAsync("CNKI.js", default);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        feed.OfficialLabel = "Updated again";
        (await server.SendAsync("POST", "/connector/getTranslators", "{}", Api)).Body.Should().Contain("Updated again");
        (await server.SendAsync("POST", "/connector/getTranslatorCode", request, Api)).Status.Should().Be(404);
        (await server.SendAsync("POST", "/connector/getTranslators", "{}", Api)).Body.Should().Contain("Original");
    }

    [Fact]
    public async Task Ping_get_is_html_and_post_disables_downloads_without_upload_staging()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);

        HttpReply get = await server.SendAsync("GET", "/connector/ping");
        get.Status.Should().Be(200);
        get.ContentType.Should().StartWith("text/html");
        get.Header("X-Zotero-Version").Should().Be("0.4");
        get.Header("X-Zotero-Connector-API-Version").Should().Be("3");

        HttpReply post = await server.SendAsync("POST", "/connector/ping", "{}", Api);
        post.Status.Should().Be(200);
        using JsonDocument body = JsonDocument.Parse(post.Body);
        JsonElement prefs = body.RootElement.GetProperty("prefs");
        prefs.GetProperty("downloadAssociatedFiles").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("patchouli").GetProperty("capabilities")
            .GetProperty("attachments").GetBoolean().Should().BeFalse();
        prefs.GetProperty("supportsAttachmentUpload").GetBoolean().Should().BeFalse();
        prefs.GetProperty("automaticSnapshots").GetBoolean().Should().BeFalse();
        prefs.TryGetProperty("translatorsHash", out _).Should().BeFalse();
        body.RootElement.GetProperty("patchouli").GetProperty("stage").GetString().Should().Be("M3");
        post.Header("Access-Control-Allow-Origin").Should().BeNull();
    }

    [Fact]
    public async Task Get_selected_collection_returns_the_current_target_and_disables_files()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        Collection inbox = (await context.Collections.CreateCollectionAsync("Inbox")).Value;
        context.Targets.Selected = inbox.CollectionId;
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);

        HttpReply reply = await server.SendAsync("POST", "/connector/getSelectedCollection",
            """{"switchToReadableLibrary":true}""", Api);

        reply.Status.Should().Be(200, reply.Body);
        using JsonDocument body = JsonDocument.Parse(reply.Body);
        JsonElement root = body.RootElement;
        root.GetProperty("id").GetString().Should().Be("C:" + inbox.CollectionId);
        root.GetProperty("filesEditable").GetBoolean().Should().BeFalse();
        root.GetProperty("libraryEditable").GetBoolean().Should().BeTrue();
        root.GetProperty("editable").GetBoolean().Should().BeTrue();
        root.GetProperty("tags").ValueKind.Should().Be(JsonValueKind.Object);
        JsonElement target = root.GetProperty("targets").EnumerateArray().Single();
        target.GetProperty("name").GetString().Should().Be("Inbox");
        target.GetProperty("level").GetInt32().Should().Be(1);
        target.GetProperty("filesEditable").GetBoolean().Should().BeFalse();

        (await server.SendAsync("GET", "/connector/getSelectedCollection")).Status
            .Should().Be(400, "getSelectedCollection is POST-only upstream");
    }

    [Fact]
    public async Task Save_items_creates_items_returns_empty_201_and_a_retry_is_409()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);
        const string payload =
            """{"sessionID":"abc","uri":"https://example.org/p","items":[{"id":"x1","itemType":"journalArticle","title":"Wire","DOI":"10.9/w","attachments":[],"notes":[]}]}""";

        HttpReply created = await server.SendAsync("POST", "/connector/saveItems", payload, Api);
        created.Status.Should().Be(201, created.Body);
        created.Body.Should().BeEmpty();
        (await context.CountAsync("items")).Should().Be(1);

        HttpReply retry = await server.SendAsync("POST", "/connector/saveItems", payload, Api);
        retry.Status.Should().Be(409);
        retry.Body.Should().Contain("SESSION_EXISTS");
        retry.Header("X-Zotero-Version").Should().Be("0.4", "error responses must keep the protocol headers");
        (await context.CountAsync("items")).Should().Be(1);
    }

    [Theory]
    [InlineData("""{"sessionID":"s","items":[{"itemType":"book","title":"A","attachments":[{"url":"https://x"}]}]}""",
        400, "UNSUPPORTED_PAYLOAD")]
    [InlineData("""{"sessionID":"s","items":[{"itemType":"note","note":"x"}]}""", 400, "UNSUPPORTED_PAYLOAD")]
    [InlineData("""{"sessionID":"s","items":[{"itemType":"book"}]}""", 400, "TITLE_REQUIRED")]
    [InlineData("""{"items":[{"itemType":"book","title":"A"}]}""", 400, "SESSION_ID_NOT_PROVIDED")]
    [InlineData("""{"sessionID":"s","items":{}}""", 400, "INVALID_ITEM")]
    [InlineData(
        """{"sessionID":"s","items":[{"id":"d","itemType":"book","title":"A"},{"id":"d","itemType":"book","title":"B"}]}""",
        400, "INVALID_ITEM")]
    [InlineData("{ not json", 400, "INVALID_JSON")]
    public async Task Invalid_save_items_payloads_have_stable_errors_and_no_writes(string payload, int status,
        string code)
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);

        HttpReply reply = await server.SendAsync("POST", "/connector/saveItems", payload, Api);

        reply.Status.Should().Be(status, reply.Body);
        reply.Body.Should().Contain(code);
        reply.Header("X-Zotero-Version").Should().NotBeNull();
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task Overlong_session_id_is_rejected()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);
        string payload = $$"""{"sessionID":"{{new string('s', 200)}}","items":[{"itemType":"book","title":"A"}]}""";

        HttpReply reply = await server.SendAsync("POST", "/connector/saveItems", payload, Api);

        reply.Status.Should().Be(400);
        reply.Body.Should().Contain("INVALID_ITEM");
        (await context.CountAsync("items")).Should().Be(0);
    }

    [Fact]
    public async Task Request_policy_rejects_bad_host_web_origins_missing_api_header_and_wrong_media_type()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);
        const string payload = """{"sessionID":"s","items":[{"itemType":"book","title":"A"}]}""";

        HttpReply host =
            await server.SendAsync("POST", "/connector/saveItems", payload, [.. Api, ("Host", "evil.example")]);
        host.Status.Should().Be(400);
        host.Body.Should().Contain("INVALID_HOST");

        HttpReply web = await server.SendAsync("POST", "/connector/saveItems", payload,
            [.. Api, ("Origin", "https://evil.example")]);
        web.Status.Should().Be(403);

        HttpReply extensionWithoutApi = await server.SendAsync("POST", "/connector/ping", "{}",
            ("Content-Type", "application/json"), ("Origin", "chrome-extension://abcdef"));
        extensionWithoutApi.Status.Should().Be(403);

        HttpReply noApi = await server.SendAsync("POST", "/connector/saveItems", payload,
            ("Content-Type", "application/json"));
        noApi.Status.Should().Be(403);
        noApi.Body.Should().Contain("CONNECTOR_API_VERSION_REQUIRED");

        HttpReply outdated = await server.SendAsync("POST", "/connector/saveItems", payload,
            ("Content-Type", "application/json"), ("X-Zotero-Connector-API-Version", "2"));
        outdated.Status.Should().Be(400);
        outdated.Body.Should().Contain("CONNECTOR_VERSION_OUTDATED");

        HttpReply textPlain = await server.SendAsync("POST", "/connector/saveItems", payload,
            ("Content-Type", "text/plain"), ("X-Zotero-Connector-API-Version", "3"));
        textPlain.Status.Should().Be(400);
        textPlain.Body.Should().Contain("UNSUPPORTED_MEDIA_TYPE");

        (await context.CountAsync("items")).Should().Be(0);

        HttpReply extension = await server.SendAsync("POST", "/connector/saveItems", payload,
            [.. Api, ("Origin", "moz-extension://1234")]);
        extension.Status.Should().Be(201, "extension origins with the Connector API header are local clients");
        extension.Header("Access-Control-Allow-Origin").Should().BeNull();
    }

    [Fact]
    public async Task Options_is_200_without_cors_and_oversized_bodies_are_413()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);

        HttpReply options = await server.SendAsync("OPTIONS", "/connector/saveItems", null,
            ("Origin", "chrome-extension://abc"), ("X-Zotero-Connector-API-Version", "3"),
            ("Access-Control-Request-Method", "POST"));
        options.Status.Should().Be(200);
        options.Header("Access-Control-Allow-Origin").Should().BeNull();

        string big = "{\"pad\":\"" + new string('a', 70 * 1024) + "\"}";
        HttpReply ping = await server.SendAsync("POST", "/connector/ping", big, Api);
        ping.Status.Should().Be(413);
        ping.Body.Should().Contain("REQUEST_TOO_LARGE");
        ping.Header("X-Zotero-Version").Should().NotBeNull();
    }

    [Fact]
    public async Task Unimplemented_endpoints_are_501_and_unknown_paths_404_never_empty_success()
    {
        await using CaptureTestContext context = await CaptureTestContext.CreateAsync();
        await using ConnectorServer server = await ConnectorServer.StartAsync(context.Capture);

        // saveAttachment is implemented in M3 (see ZoteroConnectorAttachmentTests); the rest of
        // this list stays honestly unimplemented.
        foreach (string endpoint in new[]
                     { "saveStandaloneAttachment", "saveSnapshot", "updateSession", "getTranslators" })
        {
            HttpReply reply = await server.SendAsync("POST", "/connector/" + endpoint, "{}", Api);
            reply.Status.Should().Be(501, endpoint);
            reply.Body.Should().Contain("UNSUPPORTED_CAPABILITY").And.Contain(endpoint);
            reply.Header("X-Zotero-Version").Should().NotBeNull();
        }

        HttpReply delay = await server.SendAsync("POST", "/connector/delaySync", "{}", Api);
        delay.Status.Should().Be(501);
        delay.Body.Should().Contain("NO_SYNC_RUNNER");

        HttpReply unknown = await server.SendAsync("POST", "/connector/nope", "{}", Api);
        unknown.Status.Should().Be(404);
        unknown.Header("X-Zotero-Version").Should().NotBeNull();
    }

    [Fact]
    public async Task No_library_session_is_503_with_protocol_headers()
    {
        await using ConnectorServer server = await ConnectorServer.StartAsync(null);

        HttpReply reply = await server.SendAsync("POST", "/connector/saveItems",
            """{"sessionID":"s","items":[{"itemType":"book","title":"A"}]}""", Api);

        reply.Status.Should().Be(503);
        reply.Body.Should().Contain("LIBRARY_NOT_WRITABLE");
        reply.Header("X-Zotero-Version").Should().Be("0.4");
    }

    [Fact]
    public async Task Unexpected_service_exceptions_are_sanitized_500_with_protocol_headers_and_reported()
    {
        List<(Exception Exception, string Operation)> reports = [];
        await using ConnectorServer server =
            await ConnectorServer.StartAsync(new ThrowingCapture(),
                reportUnexpected: (exception, operation) => reports.Add((exception, operation)));

        HttpReply save = await server.SendAsync("POST", "/connector/saveItems",
            """{"sessionID":"s","items":[{"itemType":"book","title":"A"}]}""", Api);
        save.Status.Should().Be(500);
        save.Body.Should().Contain("INTERNAL_ERROR").And.NotContain("secret host path");
        save.Header("X-Zotero-Version").Should().Be("0.4");
        save.Header("X-Zotero-Connector-API-Version").Should().Be("3");
        reports.Should().ContainSingle(report => report.Operation == "zotero-connector-saveItems");

        HttpReply target = await server.SendAsync("POST", "/connector/getSelectedCollection", "{}", Api);
        target.Status.Should().Be(500);
        target.Body.Should().Contain("INTERNAL_ERROR").And.NotContain("secret host path");
        target.Header("X-Zotero-Version").Should().NotBeNull();
        reports.Should().ContainSingle(report => report.Operation == "zotero-connector-getSelectedCollection");
    }

    [Fact]
    public async Task Library_shutdown_cancellation_is_503_not_an_empty_200()
    {
        using CancellationTokenSource shutdown = new();
        await using ConnectorServer server =
            await ConnectorServer.StartAsync(new ThrowingCapture(), shutdown.Token);
        await shutdown.CancelAsync();

        HttpReply reply = await server.SendAsync("POST", "/connector/saveItems",
            """{"sessionID":"s","items":[{"itemType":"book","title":"A"}]}""", Api);

        reply.Status.Should().Be(503);
        reply.Body.Should().Contain("LIBRARY_NOT_WRITABLE");
        reply.Header("X-Zotero-Version").Should().Be("0.4");
    }

    private sealed class ThrowingCapture : IWebCaptureService
    {
        public Task<Result<WebCaptureTarget>> GetCurrentTargetAsync(CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("secret host path /home/user/library.db");
        }

        public Task<Result<WebCaptureBatchResult>> SaveBatchAsync(WebCaptureBatch batch,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("secret host path /home/user/library.db");
        }

        public Task<Result<WebCaptureAttachmentResult>> SaveAttachmentAsync(WebCaptureAttachmentRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("secret host path /home/user/library.db");
        }
    }

    private sealed record HttpReply(
        int Status,
        string Body,
        string? ContentType,
        IReadOnlyDictionary<string, string> Headers)
    {
        public string? Header(string name)
        {
            return Headers.TryGetValue(name.ToLowerInvariant(), out string? value) ? value : null;
        }
    }

    /// <summary>Minimal stand-in for the shared interop listener: connector paths go to the handler.</summary>
    private sealed class ConnectorServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly int _port;

        private ConnectorServer(WebApplication app, int port)
        {
            _app = app;
            _port = port;
        }

        public static async Task<ConnectorServer> StartAsync(IWebCaptureService? capture,
            CancellationToken shutdownToken = default, Action<Exception, string>? reportUnexpected = null,
            TranslatorStore? store = null)
        {
            TcpListener probe = new(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, port);
                options.Limits.MaxRequestBodySize = ZoteroConnectorRequestHandler.MaxRequestBodyBytes;
            });
            WebApplication app = builder.Build();
            ZoteroConnectorRequestHandler handler = new(() => capture, reportUnexpected, shutdownToken, null, store);
            app.Use(async (http, next) =>
            {
                if (ZoteroConnectorRequestHandler.Matches(http.Request))
                {
                    await handler.HandleAsync(http);
                    return;
                }

                await next(http);
            });
            await app.StartAsync();
            return new ConnectorServer(app, port);
        }

        /// <summary>
        /// One curl request (see <c>LoopbackHttp</c> for why curl rather than HttpClient) that
        /// also dumps the response headers, so every request is sent exactly once.
        /// </summary>
        public async Task<HttpReply> SendAsync(string method, string path, string? body = null,
            params (string Name, string Value)[] headers)
        {
            string bodyFile = Path.GetTempFileName();
            string headerFile = Path.GetTempFileName();
            ProcessStartInfo startInfo = new("curl")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string argument in new[]
                     {
                         "-sS", "-X", method, "-o", bodyFile, "-D", headerFile, "-w", "%{http_code} %{content_type}"
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            if (body is not null)
            {
                startInfo.ArgumentList.Add("--data-binary");
                startInfo.ArgumentList.Add("@-");
            }

            foreach ((string name, string value) in headers)
            {
                startInfo.ArgumentList.Add("-H");
                startInfo.ArgumentList.Add($"{name}: {value}");
            }

            startInfo.ArgumentList.Add($"http://127.0.0.1:{_port}{path}");
            using Process process = Process.Start(startInfo)!;
            if (body is not null)
            {
                try
                {
                    await process.StandardInput.WriteAsync(body);
                }
                catch (IOException)
                {
                    // The server may reject an oversized body before curl finishes sending it.
                }
            }

            process.StandardInput.Close();
            string meta = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            string[] parts = meta.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            Dictionary<string, string> responseHeaders = new(StringComparer.Ordinal);
            foreach (string line in await File.ReadAllLinesAsync(headerFile))
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    responseHeaders[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
                }
            }

            string responseBody = await File.ReadAllTextAsync(bodyFile);
            File.Delete(bodyFile);
            File.Delete(headerFile);
            return new HttpReply(
                parts.Length > 0 && int.TryParse(parts[0], out int status) ? status : 0,
                responseBody,
                parts.Length > 1 ? parts[1] : null,
                responseHeaders);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
