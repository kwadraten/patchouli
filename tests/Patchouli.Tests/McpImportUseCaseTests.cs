using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Import;

namespace Patchouli.Tests;

public sealed class McpImportUseCaseTests
{
    [Theory]
    [InlineData("pdf")]
    [InlineData("csl")]
    public async Task Local_MCP_add_contract_matches_legacy_result_and_UI_uses_same_PDF_owner(string kind)
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        string path = kind == "pdf" ? f.Source : await WriteStyle(f.Root);
        McpCommandService legacy = Commands(f.Peer.Session, false);
        McpCommandService migrated = Commands(f.Peer.Session, true);
        McpCommandResult<McpAddMeta, McpAddResult> first = await legacy.AddAsync(new McpAddRequest(path, kind));
        first.IsSuccess.Should().BeTrue(first.Error?.Detail);
        McpCommandResult<McpAddMeta, McpAddResult> expected = await legacy.AddAsync(new McpAddRequest(path, kind));
        McpCommandResult<McpAddMeta, McpAddResult> actual = await migrated.AddAsync(new McpAddRequest(path, kind));
        actual.IsSuccess.Should().BeTrue(actual.Error?.Detail);
        JsonSerializer.Serialize(actual.Envelope).Should().Be(JsonSerializer.Serialize(expected.Envelope),
            "the post-migration kind/status/body/issues/URIs/revision envelope must match existing local add");
        if (kind == "pdf")
        {
            Result<LibraryFileImportOutcome> ui =
                await f.Peer.Session.UseCases.Import.ImportFileAsync(
                    new LibraryFileImportRequest(path, Guid.CreateVersion7()));
            ui.IsSuccess.Should().BeTrue(ui.ErrorCode);
            McpAddResult entry = actual.Envelope!.Entries.Single();
            entry.ItemUri.Should().Be($"patchouli://items/{ui.Value.ItemId}.yml");
            entry.TextUri.Should().Be($"patchouli://texts/{ui.Value.DocumentInstanceId}/");
            entry.PageCount.Should().Be(ui.Value.PageCount);
            entry.ImportStatus.Should().Be(ui.Value.ImportStatus);
            await f.AssertCounts(5, 1, 0);
        }
        else
        {
            actual.Envelope!.Entries.Single().StyleUri.Should().Be(first.Envelope!.Entries.Single().StyleUri);
        }

        File.Exists(path).Should().BeTrue();
        JsonSerializer.Serialize(actual.Envelope).Should().NotContain(f.Root);
    }

    [Fact]
    public async Task MCP_origin_keeps_its_placement_and_move_diagnostic_distinct_from_UI_drag_drop()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        (await f.Peer.Session.Services.FileHandlingBehaviorSettings.SaveSettingsAsync(
            new FileHandlingBehaviorSettings(FileHandlingBehavior.MoveToFirstSearchRoot,
                FileHandlingBehavior.KeepInPlace))).IsSuccess.Should().BeTrue();
        string other = Path.Combine(f.Root, "mcp-source.pdf");
        File.Copy(f.Source, other);
        Result<LibraryFileImportOutcome> ui =
            await f.Peer.Session.UseCases.Import.ImportFileAsync(
                new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()));
        ui.IsSuccess.Should().BeTrue();
        ui.Value.SourceDisposition.Should().Be(LocalSourceDisposition.Unchanged);
        McpCommandResult<McpAddMeta, McpAddResult> imported =
            await Commands(f.Peer.Session, true).AddAsync(new McpAddRequest(other, "pdf"));
        imported.IsSuccess.Should().BeTrue(imported.Error?.Detail);
        McpAddResult entry = imported.Envelope!.Entries.Single();
        entry.Moved.Should().BeTrue();
        entry.Issues.Should().ContainSingle(issue => issue.Code == "moved_to_search_root");
        entry.ItemUri.Should().Be($"patchouli://items/{ui.Value.ItemId}.yml");
        entry.TextUri.Should().Be($"patchouli://texts/{ui.Value.DocumentInstanceId}/");
        File.Exists(f.Source).Should().BeTrue();
        File.Exists(other).Should().BeFalse();
        Directory.GetFiles(f.Managed).Should().ContainSingle();
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("csl")]
    public async Task Absent_empty_or_wrong_authorization_snapshot_denies_after_sniff_before_any_mutation(string kind)
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        string path = kind == "pdf" ? f.Source : await WriteStyle(f.Root);
        (await f.Peer.Session.Services.FileHandlingBehaviorSettings.SaveSettingsAsync(
            new FileHandlingBehaviorSettings(FileHandlingBehavior.MoveToFirstSearchRoot,
                FileHandlingBehavior.MoveToFirstSearchRoot))).IsSuccess.Should().BeTrue();
        long revision = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        await using SqliteConnection db = f.Peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await db.OpenAsync();
        int styles = await db.ExecuteScalarAsync<int>("select count(*) from csl_styles;");
        Result<FileImportResult> absent =
            await f.Peer.Session.UseCases.Import.AddFileAsync(new LibraryAddRequest(path, Guid.CreateVersion7(), kind));
        absent.ErrorCode.Should().Be(AppErrorCodes.UnsupportedOperation);
        (await f.Peer.Session.UseCases.Import.AddFileAsync(new LibraryAddRequest(path, Guid.CreateVersion7(), kind,
            AllowedKinds: LibraryImportKinds.None))).ErrorCode.Should().Be(AppErrorCodes.UnsupportedOperation);
        LibraryImportKinds wrong = kind == "pdf" ? LibraryImportKinds.Csl : LibraryImportKinds.Pdf;
        (await f.Peer.Session.UseCases.Import.AddFileAsync(new LibraryAddRequest(path, Guid.CreateVersion7(), kind,
            AllowedKinds: wrong))).ErrorCode.Should().Be(AppErrorCodes.UnsupportedOperation);
        (await f.Peer.Session.UseCases.Import.AddFileAsync(new LibraryAddRequest(path, Guid.CreateVersion7(),
            kind == "pdf" ? "csl" : "pdf"))).ErrorCode.Should().Be(FileImportErrorCodes.KindMismatch,
            "kind sniffing/validation runs before authorization");
        File.Exists(path).Should().BeTrue();
        Directory.GetFiles(f.Managed).Should().BeEmpty();
        await f.AssertCounts(4, 0, 0);
        (await db.ExecuteScalarAsync<int>("select count(*) from csl_styles;")).Should().Be(styles);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(revision);
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("csl")]
    public async Task MCP_per_kind_permissions_still_deny_without_calling_a_legacy_fallback(string kind)
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        string path = kind == "pdf" ? f.Source : await WriteStyle(f.Root);
        McpServerSettings settings = Permissions() with
        {
            DomainPermissions =
            [
                new McpDomainPermission("items", "add", false), new McpDomainPermission("texts", "add", false),
                new McpDomainPermission("csl-styles", "add", false)
            ]
        };
        McpCommandResult<McpAddMeta, McpAddResult> result =
            await Commands(f.Peer.Session, true, settings).AddAsync(new McpAddRequest(path, kind));
        result.Error!.Code.Should().Be((int)McpErrorCode.PermissionDenied);
        File.Exists(path).Should().BeTrue();
        await f.AssertCounts(4, 0, 0);
    }

    [Fact]
    public async Task Supplied_contract_is_authoritative_and_preserves_diagnostics_without_fallback()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        CountingLegacy fallback = new();
        FailingImports supplied = new();
        HostServices services = f.Peer.Session.Services;
        McpCommandService disabled = new(services.Mcp, services.McpWrites, services.BiblatexImport, services.Items,
            services.VersionedEvidenceReader, fileImport: fallback, imports: supplied, addEnabled: false);
        (await disabled.AddAsync(new McpAddRequest(f.Source, "pdf"))).Error!.Code.Should()
            .Be((int)McpErrorCode.PermissionDenied);
        supplied.Calls.Should().Be(0);
        fallback.Calls.Should().Be(0);
        McpCommandService command = new(services.Mcp, services.McpWrites, services.BiblatexImport, services.Items,
            services.VersionedEvidenceReader, fileImport: fallback, imports: supplied,
            catalog: f.Peer.Session.UseCases.Catalog);
        (await command.AddAsync(new McpAddRequest(f.Source, "pdf"))).Error!.Code.Should()
            .Be((int)McpErrorCode.Unavailable);
        fallback.Calls.Should().Be(0);
        supplied.Calls.Should().Be(1);
        FileImportResult successful = new(true, LocalImportKind.Pdf, false, true, "patchouli://items/i.yml",
            "patchouli://texts/d/", null,
            3, "imported_with_page_failures", "ingested",
            [
                new FileImportIssue("moved_to_search_root", "moved"),
                new FileImportIssue("page_failure", "Page 2: page info unavailable")
            ], null);
        supplied.Outcome = Result<FileImportResult>.Success(successful);
        McpCommandResult<McpAddMeta, McpAddResult> actual = await command.AddAsync(new McpAddRequest(f.Source, "pdf"));
        actual.IsSuccess.Should().BeTrue();
        McpAddResult mapped = actual.Envelope!.Entries.Single();
        mapped.Issues!.Select(issue => (issue.Code, issue.Message)).Should()
            .Equal(successful.Issues.Select(issue => (issue.Code, issue.Message)));
        mapped.ImportStatus.Should().Be(successful.ImportStatus);
        mapped.BodyStatus.Should().Be(successful.BodyStatus);
        fallback.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Remote_device_MCP_add_streams_PDF_keeps_caller_source_and_advertises_only_delivered_tool()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        using TemporaryAppSettingsFile configuration = new();
        string unusedDatabase = Path.Combine(f.Root, "client-never-opened.sqlite");
        LibrarySessionOpenRequest request = new(unusedDatabase, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(configuration.Path), configuration.Path);
        await using LibraryDeviceRuntime runtime = new(request, f.Peer.Transport);
        ILibrarySessionHandle remote =
            (ILibrarySessionHandle)await runtime.OpenRemoteAsync(
                new RemoteLibraryConnectionProfile(f.Server.Endpoint!, f.Token));
        remote.UseCases.Capabilities.ItemWrite.Should().BeTrue();
        LibraryDataDelivery.ItemWrite(remote.UseCases).Should()
            .BeTrue("CP13 adds put only for this genuinely negotiated peer, not an arbitrary capability record");
        await runtime.Mcp.StartAsync(
            Permissions() with { Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort() });
        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false });
        JsonElement tools = await Rpc(http, runtime.Mcp.Endpoint, "tools/list", new { });
        tools.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).Should()
            .Equal("patchouli.find", "patchouli.fetch", "patchouli.put", "patchouli.add");
        string description =
            tools.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == "patchouli.add").GetProperty("description")
                .GetString()!;
        description.Should().Contain("PDF").And.Contain("CSL upload is unavailable");
        JsonElement discovered = await Tool(http, runtime.Mcp.Endpoint, "patchouli.find", new { format = "json" });
        discovered.GetProperty("entries").EnumerateArray().Select(value => value.GetProperty("uri").GetString())
            .Should().Equal("patchouli://items/");
        JsonElement found = await Tool(http, runtime.Mcp.Endpoint, "patchouli.find",
            new { @in = "items/", limit = 2, format = "json" });
        found.GetProperty("meta").GetProperty("outcome").GetString().Should().Be("success");
        found.GetProperty("meta").GetProperty("filtered_total").GetInt32().Should().Be(4);
        found.GetProperty("continuation").GetString().Should().StartWith("ib2.");
        byte[] before = await File.ReadAllBytesAsync(f.Source);
        JsonElement added = await Tool(http, runtime.Mcp.Endpoint, "patchouli.add",
            new { path = f.Source, kind = "pdf", format = "json" });
        added.GetProperty("meta").GetProperty("outcome").GetString().Should().Be("success");
        JsonElement entry = added.GetProperty("entries")[0];
        entry.GetProperty("moved").GetBoolean().Should().BeFalse();
        entry.GetProperty("page_count").GetInt32().Should().Be(3);
        (await File.ReadAllBytesAsync(f.Source)).Should().Equal(before);
        await f.AssertCounts(5, 1, 1);
        string style = await WriteStyle(f.Root);
        JsonElement unavailable = await Tool(http, runtime.Mcp.Endpoint, "patchouli.add",
            new { path = style, kind = "csl", format = "json" });
        unavailable.GetProperty("meta").GetProperty("outcome").GetString().Should().Be("error");
        unavailable.GetProperty("message").GetProperty("error").GetString().Should().Contain("UNAVAILABLE");
        File.Exists(style).Should().BeTrue();
        foreach (string tool in new[]
                     { "patchouli.find", "patchouli.fetch", "patchouli.put", "patchouli.send", "patchouli.cite" })
        {
            Dictionary<string, object> arguments = new() { ["format"] = "json" };
            if (tool == "patchouli.cite")
            {
                arguments["refs"] = new[] { entry.GetProperty("item_uri").GetString()! };
            }

            if (tool == "patchouli.find")
            {
                arguments["in"] = "texts/";
            }

            if (tool == "patchouli.fetch")
            {
                arguments["uris"] = new[] { "patchouli://library.yml" };
            }

            if (tool == "patchouli.put")
            {
                arguments["uri"] = "patchouli://library.yml";
                arguments["content"] = "display_name: changed";
            }

            if (tool == "patchouli.send")
            {
                arguments["endpoint"] = "patchouli://runs/ocr/control";
                arguments["action"] = "start";
                arguments["target"] = entry.GetProperty("text_uri").GetString()!;
            }

            JsonElement unsupported = await Tool(http, runtime.Mcp.Endpoint, tool, arguments);
            unsupported.GetProperty("meta").GetProperty("outcome").GetString().Should().Be("error");
            unsupported.GetProperty("message").GetProperty("error").GetString().Should().Contain("UNAVAILABLE");
        }

        await runtime.Mcp.StopAsync();
        await runtime.Mcp.StartAsync(Permissions() with
        {
            Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort(),
            ToolOverrides = [new McpToolOverride("patchouli.add", false)]
        });
        LibraryDataDelivery.ItemWrite(remote.UseCases).Should()
            .BeTrue("disabling PDF add does not revoke the independently negotiated item writer");
        JsonElement disabledTools = await Rpc(http, runtime.Mcp.Endpoint, "tools/list", new { });
        disabledTools.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).Should()
            .Equal("patchouli.find", "patchouli.fetch", "patchouli.put");
        JsonElement disabled = await Tool(http, runtime.Mcp.Endpoint, "patchouli.add",
            new { path = f.Source, kind = "pdf", format = "json" });
        disabled.GetProperty("meta").GetProperty("outcome").GetString().Should().Be("error");
        disabled.GetProperty("message").GetProperty("error").GetString().Should().Contain("disabled");
        await f.AssertCounts(5, 1, 1);
        (await File.ReadAllBytesAsync(f.Source)).Should().Equal(before);
        File.Exists(unusedDatabase).Should().BeFalse("remote MCP never builds a local Library graph");
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public void General_add_result_is_Core_data_without_recovery_or_host_path_fields()
    {
        ReferenceEquals(typeof(FileImportResult).Assembly, typeof(LocalImportKind).Assembly).Should().BeTrue();
        typeof(FileImportResult).GetProperties().Select(property => property.Name).Should().NotContain(name =>
            name.Contains("path", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("recovery", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("handle", StringComparison.OrdinalIgnoreCase));
        JsonSerializer.Serialize(new LibraryAddRequest("C:\\caller-private\\paper.pdf", Guid.CreateVersion7())).Should()
            .NotContain("caller-private");
    }

    private static McpCommandService Commands(LibrarySession session, bool migrated,
        McpServerSettings? permissions = null)
    {
        HostServices s = session.Services;
        permissions ??= Permissions();
        return new McpCommandService(s.Mcp, s.McpWrites, s.BiblatexImport, s.Items, s.VersionedEvidenceReader,
            permissionSettings: _ => Task.FromResult(permissions), fileImport: s.FileImport,
            imports: migrated ? session.UseCases.Import : null, catalog: migrated ? session.UseCases.Catalog : null);
    }

    private static McpServerSettings Permissions()
    {
        return McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
        {
            AuthRequired = false,
            DomainPermissions =
            [
                new McpDomainPermission("items", "find", true), new McpDomainPermission("items", "add", true),
                new McpDomainPermission("texts", "add", true),
                new McpDomainPermission("csl-styles", "add", true)
            ],
            ToolOverrides =
            new[]
            {
                "patchouli.add", "patchouli.find", "patchouli.fetch", "patchouli.put", "patchouli.send",
                "patchouli.cite"
            }.Select(name => new McpToolOverride(name, true)).ToArray()
        };
    }

    private static async Task<string> WriteStyle(string root)
    {
        string id = "cp9b-" + Guid.NewGuid().ToString("N");
        string path = Path.Combine(root, id + ".csl");
        await File.WriteAllTextAsync(path,
            $"""<style xmlns="http://purl.org/net/xbiblio/csl" version="1.0" class="in-text"><info><title>{id}</title><id>http://www.zotero.org/styles/{id}</id><updated>2026-01-01T00:00:00Z</updated></info><citation><layout><text variable="title"/></layout></citation></style>""");
        return path;
    }

    private static async Task<JsonElement> Rpc(HttpClient http, string endpoint, string method, object parameters)
    {
        using HttpResponseMessage reply =
            await http.PostAsJsonAsync(endpoint, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        reply.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> Tool(HttpClient http, string endpoint, string name, object arguments)
    {
        JsonElement response = await Rpc(http, endpoint, "tools/call", new { name, arguments });
        using JsonDocument document = JsonDocument.Parse(response.GetProperty("result").GetProperty("content")[0]
            .GetProperty("text").GetString()!);
        return document.RootElement.Clone();
    }

    private sealed class CountingLegacy : IFileImportService
    {
        internal int Calls { get; private set; }

        public Task<Result<FileImportResult>> ImportAsync(FileImportRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Forbidden fallback");
        }
    }

    private sealed class FailingImports : ILibraryImportUseCases
    {
        internal int Calls { get; private set; }

        internal Result<FileImportResult> Outcome { get; set; } =
            Result<FileImportResult>.Failure(SessionErrorCodes.CapabilityUnavailable, "Unavailable supplied contract");

        public Task<Result<FileImportResult>> AddFileAsync(LibraryAddRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Outcome);
        }

        public Task<Result<LibraryFileImportOutcome>> ImportFileAsync(LibraryFileImportRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                Result<LibraryFileImportOutcome>.Failure(SessionErrorCodes.CapabilityUnavailable, "Not used"));
        }
    }
}
