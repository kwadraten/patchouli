using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Patchouli.Core.Capture;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Capture;
using Patchouli.Host.Import;
using Patchouli.Host.ZoteroConnector;
using Patchouli.Infrastructure.Files;

namespace Patchouli.Tests.Capture;

/// <summary>
/// Issue #59 M3: <c>/connector/saveAttachment</c> end to end —real Kestrel, the real capture
/// use case, the real staging port and the real single import chain (managed placement, dedupe,
/// atomic attach commit). No route answers an empty success, and every failed path must leave
/// neither a FileAsset row nor a staging file behind.
/// </summary>
public sealed class ZoteroConnectorAttachmentTests
{
    private static readonly (string, string)[] Api =
    [
        ("Content-Type", "application/pdf"), ("X-Zotero-Version", "5.0.0"),
        ("X-Zotero-Connector-API-Version", "3")
    ];

    [Fact]
    public void Legacy_peer_targets_allow_uploads_unless_explicitly_disabled()
    {
        var legacy = new
        {
            Id = "L:1", Name = "Library", Level = 0, LibraryId = default(LibraryId), CollectionId = (CollectionId?)null
        };
        string json = JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web);
        WebCaptureTarget target = JsonSerializer.Deserialize<WebCaptureTarget>(json, JsonSerializerOptions.Web)!;
        target.FilesEditable.Should().BeTrue();

        string disabled = JsonSerializer.Serialize(target with { FilesEditable = false }, JsonSerializerOptions.Web);
        JsonSerializer.Deserialize<WebCaptureTarget>(disabled, JsonSerializerOptions.Web)!.FilesEditable.Should()
            .BeFalse();
    }

    [Fact]
    public async Task Browser_can_upload_a_pdf_after_saving_metadata_and_checking_the_target()
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        (string, string)[] headers =
        [
            ("Content-Type", "application/json"), ("X-Zotero-Connector-API-Version", "3"),
            ("Origin", "chrome-extension://ekhagklcjbdpajgpjgmbionohlpdbjgc")
        ];
        HttpReply save = await context.Server.SendAsync("POST", "/connector/saveItems",
            """{"sessionID":"attach-x1","items":[{"id":"x1","itemType":"journalArticle","title":"Attachment Paper","notes":[{"note":"Comment: 15 pages"}],"attachments":[]}]}"""u8
                .ToArray(),
            headers);
        save.Status.Should().Be(201, save.Body);
        save.Header("X-Patchouli-Warning").Should().Be(ZoteroItemMapper.WarningChildNotes);
        HttpReply selected = await context.Server.SendAsync("POST", "/connector/getSelectedCollection",
            "{}"u8.ToArray(), headers);
        selected.Status.Should().Be(200, selected.Body);
        using JsonDocument selection = JsonDocument.Parse(selected.Body);
        selection.RootElement.GetProperty("filesEditable").GetBoolean().Should().BeTrue();
        selection.RootElement.GetProperty("targets")[0].GetProperty("filesEditable").GetBoolean().Should().BeTrue();
        byte[] bytes = await File.ReadAllBytesAsync(TestFixtures.RealThreePagePdf);
        HttpReply upload = await context.SendAttachmentAsync("x1", bytes, "Full Text PDF");
        upload.Status.Should().Be(201, upload.Body);
        (await context.Context.CountAsync("file_assets")).Should().Be(1);
        Directory.GetFiles(context.Context.SearchRoot, "Full Text PDF.pdf", SearchOption.AllDirectories)
            .Should().ContainSingle();
    }

    [Fact]
    public async Task Library_without_a_managed_destination_only_offers_metadata_saves()
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        FileResolutionService files = context.Context.FileResolution;
        FileSearchRoot root = (await files.ListSearchRootsAsync()).Value.Single();
        (await files.DeleteSearchRootAsync(root.RootId)).IsSuccess.Should().BeTrue();

        HttpReply response = await context.Server.SendAsync("POST", "/connector/getSelectedCollection",
            "{}"u8.ToArray(), ("Content-Type", "application/json"), ("X-Zotero-Connector-API-Version", "3"));
        response.Status.Should().Be(200);
        using JsonDocument selection = JsonDocument.Parse(response.Body);
        selection.RootElement.GetProperty("editable").GetBoolean().Should().BeTrue();
        selection.RootElement.GetProperty("filesEditable").GetBoolean().Should().BeFalse();
        selection.RootElement.GetProperty("targets")[0].GetProperty("filesEditable").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData("application/pdf Attachment", "attachment.pdf")]
    [InlineData("=?UTF-8?Q?=E8=AE=BA=E6=96=87_PDF?=", "论文 PDF.pdf")]
    [InlineData("=?utf-8?B?6K665paHLnBkZg==?=", "论文.pdf")]
    public async Task Save_attachment_decodes_the_connector_title_and_creates_the_primary_document(
        string encodedTitle, string expectedFileName)
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        ItemId parent = await context.SaveConnectorItemAsync("x1", "Attachment Paper");
        byte[] pdf = await File.ReadAllBytesAsync(TestFixtures.RealThreePagePdf);
        string metadata =
            "{\"id\":\"a1\",\"parentItemID\":\"x1\",\"contentType\":\"application/pdf\",\"title\":\"" +
            encodedTitle + "\"}";

        HttpReply reply = await context.Server.SendAsync("POST",
            "/connector/saveAttachment?sessionID=attach-x1",
            pdf,
            [.. Api, ("X-Metadata", metadata)]);

        reply.Status.Should().Be(201, reply.Body);
        reply.Body.Should().BeEmpty("upstream expects an empty 201 for saveAttachment");
        reply.Header("X-Zotero-Version").Should().Be(ZoteroConnectorRequestHandler.CompatibilityGateVersion);
        reply.Header("Access-Control-Allow-Origin").Should().BeNull();

        // The session's parent item now owns exactly one document —its primary document —        // with the full page set of the uploaded PDF.
        IReadOnlyList<(string DocumentInstanceId, bool IsPrimary)> documents =
            await context.Context.DocumentsAsync(parent);
        documents.Should().ContainSingle().Which.IsPrimary.Should().BeTrue(
            "the first document of an item becomes its primary document");
        string documentId = documents.Single().DocumentInstanceId;
        (await context.Context.CountAsync("pages")).Should().Be(3);
        (await context.Context.CountAsync("file_assets")).Should().Be(1);

        // The verified bytes were placed durably in the managed library folder under the
        // RFC 2047-decoded attachment title, and the staging root holds no leftover file.
        IReadOnlyList<string> locations = await context.Context.KnownLocationsAsync(documentId);
        locations.Should().ContainSingle().Which.Should().StartWith(context.Context.SearchRoot);
        string placed = locations.Single();
        File.Exists(placed).Should().BeTrue("the attachment's file must survive the request");
        (await File.ReadAllBytesAsync(placed)).Should().Equal(pdf);
        Path.GetFileName(placed).Should().Be(expectedFileName);
        StagingFiles(context.Context.StagingDirectory).Should().BeEmpty(
            "the staged temporary is always consumed or cleaned up");
    }

    [Fact]
    public async Task Duplicate_content_is_idempotent_per_parent_and_conflicts_across_parents()
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        ItemId first = await context.SaveConnectorItemAsync("x1", "First Paper");
        ItemId second = await context.SaveConnectorItemAsync("x2", "Second Paper");
        byte[] pdf = await File.ReadAllBytesAsync(TestFixtures.RealThreePagePdf);

        HttpReply firstSave = await context.SendAttachmentAsync("x1", pdf, "first.pdf");
        firstSave.Status.Should().Be(201, firstSave.Body);

        // Same parent, same content: idempotent. The capture result reports saved-not-OCR'd
        // ("ingested") on both the fresh and the idempotent save.
        Result<WebCaptureAttachmentResult> direct = await context.SaveDirectlyAsync("x1", pdf, "first.pdf");
        direct.IsSuccess.Should().BeTrue(direct.ErrorMessage);
        direct.Value.AlreadyPresent.Should().BeTrue();
        direct.Value.SaveStatus.Should().Be("ingested",
            "an attachment save is never reported as OCR'd or indexed");
        (await context.Context.DocumentsAsync(first)).Should().ContainSingle(
            "the idempotent save attaches nothing new");
        (await context.Context.CountAsync("file_assets")).Should().Be(1);

        // Different parent, same content: an explicit conflict, never a second owner.
        HttpReply conflict = await context.SendAttachmentAsync("x2", pdf, "second.pdf");
        conflict.Status.Should().Be(409, conflict.Body);
        conflict.Body.Should().Contain("FILE_ALREADY_OWNED");
        (await context.Context.DocumentsAsync(second)).Should().BeEmpty(
            "a conflicting attachment never writes to the second item");
        (await context.Context.CountAsync("file_assets")).Should().Be(1);
        StagingFiles(context.Context.StagingDirectory).Should().BeEmpty();
    }

    [Fact]
    public async Task Unknown_session_unknown_parent_and_missing_metadata_are_explicit_rejections()
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        await context.SaveConnectorItemAsync("x1", "Metadata Paper");
        byte[] pdf = await File.ReadAllBytesAsync(TestFixtures.RealThreePagePdf);

        HttpReply unknownSession = await context.Server.SendAsync("POST",
            "/connector/saveAttachment?sessionID=no-such-session", pdf,
            [.. Api, ("X-Metadata", context.Metadata("x1", "a.pdf"))]);
        unknownSession.Status.Should().Be(400);
        unknownSession.Body.Should().Contain("SESSION_NOT_FOUND");

        HttpReply unknownParent = await context.Server.SendAsync("POST",
            "/connector/saveAttachment?sessionID=attach-x1", pdf,
            [.. Api, ("X-Metadata", context.Metadata("zz", "a.pdf"))]);
        unknownParent.Status.Should().Be(400);
        unknownParent.Body.Should().Contain("PARENT_NOT_FOUND");

        HttpReply missingParent = await context.SendAttachmentWithoutParentAsync("attach-x1", pdf, "a.pdf");
        missingParent.Status.Should().Be(400);
        missingParent.Body.Should().Contain("PARENT_NOT_FOUND");

        HttpReply missingSession = await context.Server.SendAsync("POST", "/connector/saveAttachment", pdf,
            [.. Api, ("X-Metadata", context.Metadata("x1", "a.pdf"))]);
        missingSession.Status.Should().Be(400);
        missingSession.Body.Should().Contain("SESSION_ID_NOT_PROVIDED");

        HttpReply missingMetadata = await context.Server.SendAsync("POST",
            "/connector/saveAttachment?sessionID=attach-x1", pdf, [.. Api]);
        missingMetadata.Status.Should().Be(400);
        missingMetadata.Body.Should().Contain("INVALID_METADATA");

        foreach (HttpReply reply in new[]
                     { unknownSession, unknownParent, missingParent, missingSession, missingMetadata })
        {
            reply.Header("X-Zotero-Version").Should().NotBeNull("errors keep the protocol headers");
        }

        (await context.Context.CountAsync("file_assets")).Should().Be(0);
        (await context.Context.CountAsync("document_instances")).Should().Be(0);
        StagingFiles(context.Context.StagingDirectory).Should().BeEmpty();
    }

    [Theory]
    [InlineData("this is not a PDF at all", "MIME_MISMATCH", 400)]
    [InlineData("PK\u0003\u0004epub-forged-as-pdf", "UNSUPPORTED_ATTACHMENT", 415)]
    public async Task Non_pdf_bytes_are_rejected_by_sniffing_with_no_attachment_rows(
        string content, string code, int status)
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        await context.SaveConnectorItemAsync("x1", "Sniff Paper");

        HttpReply reply = await context.SendAttachmentAsync("x1", Encoding.UTF8.GetBytes(content), "forged.pdf");

        reply.Status.Should().Be(status, reply.Body);
        reply.Body.Should().Contain(code);
        reply.Header("X-Zotero-Version").Should().NotBeNull();
        (await context.Context.CountAsync("file_assets")).Should().Be(0,
            "a rejected upload never registers a FileAsset");
        StagingFiles(context.Context.StagingDirectory).Should().BeEmpty();
    }

    [Fact]
    public async Task Oversize_body_is_rejected_with_stable_413_and_no_partial_rows()
    {
        await using AttachmentTestContext context =
            await AttachmentTestContext.CreateAsync(1024);
        await context.SaveConnectorItemAsync("x1", "Big Paper");
        byte[] pdf = await File.ReadAllBytesAsync(TestFixtures.RealThreePagePdf);

        HttpReply reply = await context.SendAttachmentAsync("x1", pdf, "big.pdf");

        reply.Status.Should().Be(413, reply.Body);
        reply.Body.Should().Contain("REQUEST_TOO_LARGE");
        reply.Header("X-Zotero-Version").Should().NotBeNull();
        (await context.Context.CountAsync("file_assets")).Should().Be(0);
        (await context.Context.CountAsync("document_instances")).Should().Be(0);
        StagingFiles(context.Context.StagingDirectory).Should().BeEmpty();
    }

    [Fact]
    public async Task Aborted_upload_cleans_the_staging_file_and_writes_nothing()
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();
        await context.SaveConnectorItemAsync("x1", "Abort Paper");
        byte[] pdf = await File.ReadAllBytesAsync(TestFixtures.RealThreePagePdf);

        await AbortMidBodyAsync(context.Server.Port, "attach-x1", "x1", pdf, context.Context.StagingDirectory);

        // Two phases, so the cleanup assertion cannot pass before staging even started: first
        // wait for the staging root to appear (the server created it when the upload began),
        // then wait for it to hold no leftover file.
        await WaitUntilAsync(() => Directory.Exists(context.Context.StagingDirectory),
            "the aborted upload must have started staging before it was aborted");
        await WaitUntilAsync(() => StagingFiles(context.Context.StagingDirectory).Length == 0,
            "the aborted upload's staging file must be cleaned up");
        (await context.Context.CountAsync("document_instances")).Should().Be(0,
            "an aborted upload attaches nothing");
        (await context.Context.CountAsync("file_assets")).Should().Be(0);
    }

    [Fact]
    public async Task Ping_reports_m3_attachment_capability_and_standalone_stays_unsupported()
    {
        await using AttachmentTestContext context = await AttachmentTestContext.CreateAsync();

        HttpReply ping = await context.Server.SendAsync("POST", "/connector/ping",
            "{}"u8.ToArray(),
            ("Content-Type", "application/json"), ("X-Zotero-Connector-API-Version", "3"));

        ping.Status.Should().Be(200);
        using JsonDocument body = JsonDocument.Parse(ping.Body);
        JsonElement prefs = body.RootElement.GetProperty("prefs");
        prefs.GetProperty("downloadAssociatedFiles").GetBoolean().Should().BeTrue(
            "attachments are delivered end to end, so the Connector downloads associated PDFs");
        prefs.GetProperty("automaticSnapshots").GetBoolean().Should().BeFalse();
        JsonElement capabilities = body.RootElement.GetProperty("patchouli").GetProperty("capabilities");
        capabilities.GetProperty("attachments").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("snapshots").GetBoolean().Should().BeFalse();
        capabilities.GetProperty("sessionUpdate").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("patchouli").GetProperty("stage").GetString().Should().Be("M3");

        HttpReply resolvers = await context.Server.SendAsync("POST", "/connector/hasAttachmentResolvers",
            """{"sessionID":"abc","itemID":"x1"}"""u8.ToArray(),
            ("Content-Type", "application/json"), ("X-Zotero-Connector-API-Version", "3"));
        resolvers.Status.Should().Be(200);
        resolvers.Body.Should().Be("false");

        // The standalone attachment needs its own item-creation decision and stays honestly 501.
        HttpReply standalone = await context.Server.SendAsync("POST",
            "/connector/saveStandaloneAttachment?sessionID=attach-x1", "{}"u8.ToArray(),
            ("Content-Type", "application/json"), ("X-Zotero-Connector-API-Version", "3"));
        standalone.Status.Should().Be(501);
        standalone.Body.Should().Contain("UNSUPPORTED_CAPABILITY").And.Contain("saveStandaloneAttachment");
        standalone.Header("X-Zotero-Version").Should().NotBeNull();
    }

    /// <summary>
    /// Sends a partial attachment body with a declared length far larger than the sent bytes,
    /// then closes the connection mid-upload. Kestrel aborts the request; the staging read fails
    /// and the staging service deletes its temporary file.
    /// </summary>
    private static async Task AbortMidBodyAsync(int port, string sessionId, string parentKey, byte[] pdf,
        string stagingDirectory)
    {
        string metadata = "{\"parentItemID\":\"" + parentKey +
                          "\",\"contentType\":\"application/pdf\",\"title\":\"abort.pdf\"}";
        string headers =
            "POST /connector/saveAttachment?sessionID=" + sessionId + " HTTP/1.1\r\n" +
            "Host: 127.0.0.1\r\n" +
            "Content-Type: application/pdf\r\n" +
            "X-Zotero-Connector-API-Version: 3\r\n" +
            "X-Metadata: " + metadata + "\r\n" +
            "Content-Length: " + pdf.Length * 100 + "\r\n" +
            "Connection: close\r\n\r\n";
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
        await stream.WriteAsync(pdf.AsMemory(0, Math.Min(64, pdf.Length)));
        await stream.FlushAsync();

        // Give the server a bounded moment to dispatch and reach staging before the connection is
        // reset. Tearing the socket down immediately races request dispatch, so "staging had
        // started" would be unprovable: the abort must interrupt an upload that is really in
        // flight for this test to say anything about cancellation cleanup.
        for (int attempt = 0; attempt < 250; attempt++)
        {
            if (Directory.Exists(stagingDirectory) &&
                Directory.EnumerateFileSystemEntries(stagingDirectory).Any())
            {
                break;
            }

            await Task.Delay(20);
        }

        stream.Close();
        client.Close();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (int attempt = 0; attempt < 250; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        condition().Should().BeTrue(because);
    }

    /// <summary>
    /// The staging root only exists once a staging attempt reached it; an absent directory is
    /// the clean state, never a leftover.
    /// </summary>
    private static string[] StagingFiles(string directory)
    {
        return Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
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

    /// <summary>
    /// Real capture context (with the real import chain) plus the connector mounted on a real
    /// Kestrel listener with the real staging port, exactly the way the interop host mounts it.
    /// </summary>
    private sealed class AttachmentTestContext : IAsyncDisposable
    {
        private AttachmentTestContext(CaptureTestContext context, ConnectorServer server)
        {
            Context = context;
            Server = server;
        }

        public CaptureTestContext Context { get; }
        public ConnectorServer Server { get; }

        public static async Task<AttachmentTestContext> CreateAsync(long? stagingMaxBytes = null)
        {
            CaptureTestContext context = await CaptureTestContext.CreateAsync();
            UploadStagingService uploads = new(context.StagingDirectory,
                stagingMaxBytes ?? ZoteroConnectorRequestHandler.MaxAttachmentBodyBytes);
            ConnectorServer server = await ConnectorServer.StartAsync(context.Capture, uploads);
            return new AttachmentTestContext(context, server);
        }

        /// <summary>Saves one Connector metadata item and commits the session map entry for it.</summary>
        public async Task<ItemId> SaveConnectorItemAsync(string sourceKey, string title)
        {
            string payload =
                $$"""{"id":"{{sourceKey}}","itemType":"journalArticle","title":"{{title}}","DOI":"10.9/{{sourceKey}}"}""";
            Result<WebCaptureBatchResult> saved = await Context.Capture.SaveBatchAsync(
                CaptureTestContext.Batch("attach-" + sourceKey, payload));
            saved.IsSuccess.Should().BeTrue(saved.ErrorMessage);
            return saved.Value.Items.Single(item => item.SourceKey == sourceKey).ItemId;
        }

        /// <summary>The X-Metadata JSON for one attachment save.</summary>
        public string Metadata(string parentKey, string title)
        {
            return "{\"parentItemID\":\"" + parentKey +
                   "\",\"contentType\":\"application/pdf\",\"title\":\"" + title + "\"}";
        }

        /// <summary>Saves an attachment through HTTP; the session is the parent item's capture session.</summary>
        public Task<HttpReply> SendAttachmentAsync(string parentKey, byte[] body, string title)
        {
            string metadata =
                "{\"parentItemID\":\"" + parentKey + "\",\"contentType\":\"application/pdf\",\"title\":\"" +
                title + "\"}";
            return Server.SendAsync("POST", "/connector/saveAttachment?sessionID=attach-" + parentKey, body,
                [.. Api, ("X-Metadata", metadata)]);
        }

        /// <summary>
        /// Sends a saveAttachment request whose X-Metadata omits the parent item entirely; used
        /// to assert the explicit parent-required rejection.
        /// </summary>
        public Task<HttpReply> SendAttachmentWithoutParentAsync(string sessionId, byte[] body, string title)
        {
            return Server.SendAsync("POST", "/connector/saveAttachment?sessionID=" + sessionId, body,
            [
                .. Api,
                ("X-Metadata", "{\"contentType\":\"application/pdf\",\"title\":\"" + title + "\"}")
            ]);
        }

        /// <summary>Saves an attachment at the use-case level, staging the bytes by hand.</summary>
        public async Task<Result<WebCaptureAttachmentResult>> SaveDirectlyAsync(
            string parentKey, byte[] body, string fileName)
        {
            string staged = Path.Combine(Path.GetTempPath(), "direct-attachment-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllBytesAsync(staged, body);
            try
            {
                return await Context.Capture.SaveAttachmentAsync(new WebCaptureAttachmentRequest(
                    "attach-" + parentKey,
                    parentKey,
                    new WebCaptureStagedFile(staged, fileName, "application/pdf", body.Length, "")));
            }
            finally
            {
                File.Delete(staged);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Context.DisposeAsync();
        }
    }

    private sealed class ConnectorServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly int _port;

        private ConnectorServer(WebApplication app, int port)
        {
            _app = app;
            _port = port;
        }

        public int Port => _port;

        public static async Task<ConnectorServer> StartAsync(IWebCaptureService capture,
            UploadStagingService uploads)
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
            ZoteroConnectorRequestHandler handler = new(() => capture, null, default, uploads);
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
        /// One curl request per assertion (see <c>LoopbackHttp</c>); binary bodies stream from a
        /// temporary file via <c>--data-binary @file</c> so every byte reaches the listener.
        /// </summary>
        public async Task<HttpReply> SendAsync(string method, string path, byte[]? body,
            params (string Name, string Value)[] headers)
        {
            string bodyFile = Path.Combine(Path.GetTempPath(), "connector-body-" + Guid.NewGuid().ToString("N"));
            string headerFile = Path.GetTempFileName();
            ProcessStartInfo startInfo = new("curl")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string argument in new[]
                     {
                         "-sS", "-X", method, "-o", headerFile, "-D", headerFile + ".heads",
                         "-w", "%{http_code} %{content_type}"
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            if (body is not null)
            {
                await File.WriteAllBytesAsync(bodyFile, body);
                startInfo.ArgumentList.Add("--data-binary");
                startInfo.ArgumentList.Add("@" + bodyFile);
            }

            foreach ((string name, string value) in headers)
            {
                startInfo.ArgumentList.Add("-H");
                startInfo.ArgumentList.Add($"{name}: {value}");
            }

            startInfo.ArgumentList.Add($"http://127.0.0.1:{_port}{path}");
            using Process process = Process.Start(startInfo)!;
            string meta = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            string[] parts = meta.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            Dictionary<string, string> responseHeaders = new(StringComparer.Ordinal);
            foreach (string line in await File.ReadAllLinesAsync(headerFile + ".heads"))
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    responseHeaders[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
                }
            }

            string responseBody = await File.ReadAllTextAsync(headerFile);
            File.Delete(headerFile);
            File.Delete(headerFile + ".heads");
            File.Delete(bodyFile);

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
