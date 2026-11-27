using System.Reflection;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Time;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Rendering;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("document_with_pages")]
    [InlineData("page_without_text")]
    [InlineData("page_mid_ocr")]
    [InlineData("unknown_document")]
    [InlineData("unknown_page")]
    [InlineData("trashed_owner")]
    [InlineData("merged_owner")]
    public async Task Delivered_texts_and_pages_are_byte_compatible_and_read_only(string scenario)
    {
        MarkdigMarkdownEngine engine = new();
        DocumentTreeService tree = new(_library.ConnectionFactory, new SystemClock(), engine);
        DocumentInstanceId document = _library.DocumentA;
        int pageNumber = 1;
        if (scenario == "page_without_text")
        {
            Result<DocumentTreeRevision> empty =
                await tree.BeginWorkingRevisionAsync(document, _library.PageA1, [], DocumentTreeRevisionSource.Import);
            empty.IsSuccess.Should().BeTrue(empty.ErrorMessage);
            (await tree.CommitWorkingRevisionAsync(empty.Value.TreeRevisionId)).IsSuccess.Should().BeTrue();
            // Both no-text states: an empty committed page AND a physical page that has never acquired a text revision.
            Result<Page> unrecognized =
                await new Infrastructure.Layout.PageService(_library.ConnectionFactory, new SystemClock())
                    .CreatePageAsync(
                        document, 2, "3", null, null, 0, CoordinateBasis.NormalizedPage, null, null, "test", null);
            unrecognized.IsSuccess.Should().BeTrue(unrecognized.ErrorMessage);
        }

        if (scenario == "page_mid_ocr")
        {
            DocumentTreeRevision current = (await tree.GetCurrentRevisionAsync(document, _library.PageA1)).Value;
            Result<DocumentTreeRevision> working = await tree.BeginWorkingRevisionAsync(document, _library.PageA1,
                [
                    new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .5, .1),
                        new TextBoxPayload("UNPUBLISHED OCR MUST NOT LEAK"))
                ],
                DocumentTreeRevisionSource.OcrAdopted, current.TreeRevisionId);
            working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        }

        if (scenario is "trashed_owner" or "merged_owner")
        {
            await using SqliteConnection connection = _library.ConnectionFactory.CreateConnection();
            await connection.OpenAsync();
            if (scenario == "trashed_owner")
            {
                await connection.ExecuteAsync("update items set deleted_at = @Now where item_id = @Id;",
                    new { Now = DateTimeOffset.UtcNow.ToString("O"), Id = _library.BookA.ToString() });
            }
            else
            {
                await connection.ExecuteAsync("update items set merged_into_item_id = @Target where item_id = @Id;",
                    new { Target = _library.BookB.ToString(), Id = _library.BookA.ToString() });
            }
        }

        if (scenario == "unknown_document")
        {
            document = DocumentInstanceId.New();
        }

        if (scenario == "unknown_page")
        {
            pageNumber = 99999;
        }

        LocalPageContentUseCases actualContent = new(tree, tree, tree, new DocumentMarkdownCompiler(tree, engine),
            engine, new OverlapProjectionService());
        IPageContentUseCases guardedContent = DispatchProxy.Create<IPageContentUseCases, PageReadBoundaryProxy>();
        PageReadBoundaryProxy contentGuard = (PageReadBoundaryProxy)(object)guardedContent;
        contentGuard.Target = actualContent;
        contentGuard.Allowed =
        [
            nameof(IPageContentUseCases.ReadAsync),
            nameof(IPageContentUseCases.GetCurrentRevisionAsync), nameof(IPageContentUseCases.ListRevisionsAsync)
        ];
        LocalDocumentPageReadUseCases delivered = new((McpReadApi)_library.Api, guardedContent);
        IMcpReadApi legacyGuardApi = DispatchProxy.Create<IMcpReadApi, PageReadBoundaryProxy>();
        PageReadBoundaryProxy legacyGuard = (PageReadBoundaryProxy)(object)legacyGuardApi;
        legacyGuard.Target = _library.Api;
        legacyGuard.Forbidden = [nameof(IMcpReadApi.GetDocumentOutlineAsync), nameof(IMcpReadApi.GetPageXmlAsync)];
        McpCommandService commands = new(legacyGuardApi, _library.Writes, _library.Biblatex, _library.Items,
            _library.EvidenceReader, documentPageRead: delivered);
        string before = await ReadStateAsync();
        List<string> uris = [McpResourceUris.DocumentUri(document), McpResourceUris.PageUri(document, pageNumber)];
        if (scenario == "page_without_text")
        {
            uris.Add(McpResourceUris.PageUri(document, 3));
        }

        McpFetchRequest request = new(uris, null, null);
        McpCommandResult<McpFetchMeta, McpFetchResult> expected = await _library.Commands.FetchAsync(request);
        McpCommandResult<McpFetchMeta, McpFetchResult> result = await commands.FetchAsync(request);
        JsonSerializer.Serialize(result).Should().Be(JsonSerializer.Serialize(expected),
            scenario + " retains field names/order/envelopes/error mapping");
        McpCommandService.RenderText(result, "json").Should().Be(McpCommandService.RenderText(expected, "json"));
        McpCommandService.RenderText(result, "toon").Should().Be(McpCommandService.RenderText(expected, "toon"));
        if (scenario == "page_mid_ocr")
        {
            JsonSerializer.Serialize(result).Should().Contain("Consensus requires a quorum").And
                .NotContain("UNPUBLISHED OCR MUST NOT LEAK");
        }

        if (scenario is "trashed_owner" or "merged_owner")
        {
            // Deliberate parity debt: existing outline ignores owner lifecycle. Do not silently change access semantics in this slice.
            Result<DocumentPageNavigation> outline = await delivered.GetPagesAsync(_library.DocumentA);
            outline.IsSuccess.Should()
                .BeTrue("existing trashed/merged outlines are knowingly retained as lifecycle debt");
            outline.Value.ItemId.Should().Be(_library.BookA);
            outline.Value.Pages.Should().HaveCount(2);
        }

        (await ReadStateAsync()).Should().Be(before,
            "a fetch never begins an edit, advances a revision, consumes the OCR draft or changes boxes");
        contentGuard.Calls.Should().NotContain(name =>
            name.Contains("Edit") || name.Contains("Snapshot") || name.Contains("Render") || name.Contains("Media"));
        legacyGuard.Calls.Should().NotContain(nameof(IMcpReadApi.GetDocumentOutlineAsync)).And
            .NotContain(nameof(IMcpReadApi.GetPageXmlAsync));
        typeof(LocalDocumentPageReadUseCases)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single()
            .GetParameters()
            .Select(parameter => parameter.ParameterType).Should()
            .Equal(typeof(McpReadApi), typeof(IPageContentUseCases));
        await delivered.StopAsync();
        await actualContent.StopAsync();
    }

    [Fact]
    public async Task Delivered_box_historical_and_range_fetches_keep_exact_existing_envelopes()
    {
        DocumentTreeService tree = new(_library.ConnectionFactory, new SystemClock(), new MarkdigMarkdownEngine());
        DocumentTreeRevision revision = (await tree.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBox box = (await tree.ListBoxesAsync(revision.TreeRevisionId)).Value.First();
        MarkdigMarkdownEngine engine = new();
        LocalPageContentUseCases content = new(tree, tree, tree, new DocumentMarkdownCompiler(tree, engine), engine,
            new OverlapProjectionService());
        LocalDocumentPageReadUseCases pages = new((McpReadApi)_library.Api, content);
        McpCommandService commands = new(_library.Api, _library.Writes, _library.Biblatex, _library.Items,
            _library.EvidenceReader, documentPageRead: pages);
        foreach (McpFetchRequest request in new[]
                 {
                     new McpFetchRequest(
                         [McpResourceUris.EvidencePageUri(_library.DocumentA, 1, revision.TreeRevisionId, box.BoxId)],
                         null, null),
                     new McpFetchRequest([McpResourceUris.PageUri(_library.DocumentA, 1)], "boxes:1-1", null),
                     new McpFetchRequest([McpResourceUris.DocumentUri(_library.DocumentA)], "pages:2-2", null),
                     new McpFetchRequest(
                         [McpResourceUris.EvidencePageUri(_library.DocumentA, 1, DocumentTreeRevisionId.New())], null,
                         null)
                 })
        {
            JsonSerializer.Serialize(await commands.FetchAsync(request)).Should()
                .Be(JsonSerializer.Serialize(await _library.Commands.FetchAsync(request)));
        }

        await pages.StopAsync();
        await content.StopAsync();
    }

    [Fact]
    public async Task Other_fetch_scopes_keep_their_existing_local_read_path_and_envelopes()
    {
        MarkdigMarkdownEngine engine = new();
        DocumentTreeService tree = new(_library.ConnectionFactory, new SystemClock(), engine);
        LocalPageContentUseCases content = new(tree, tree, tree, new DocumentMarkdownCompiler(tree, engine), engine,
            new OverlapProjectionService());
        LocalDocumentPageReadUseCases pages = new((McpReadApi)_library.Api, content);
        McpCommandService commands = new(_library.Api, _library.Writes, _library.Biblatex, _library.Items,
            _library.EvidenceReader, documentPageRead: pages);
        foreach (string uri in new[]
                 {
                     McpResourceUris.ItemUri(_library.BookA), McpResourceUris.MapUri(_library.DocumentA),
                     McpResourceUris.TranslationPageUri(_library.DocumentA, 1), "patchouli://library/",
                     LegacyItemUri(_library.BookA)
                 })
        {
            McpFetchRequest request = new([uri], null, null);
            JsonSerializer.Serialize(await commands.FetchAsync(request)).Should()
                .Be(JsonSerializer.Serialize(await _library.Commands.FetchAsync(request)));
        }

        await pages.StopAsync();
        await content.StopAsync();
    }

    [Fact]
    public async Task Production_local_handler_uses_the_delivered_page_read_and_opens_no_render_sessions()
    {
        using TemporaryAppSettingsFile settings = new();
        await using LibrarySession host = await LibrarySession.OpenAsync(new LibrarySessionOpenRequest(
            _databasePath,
            LibrarySessionOwnership.None, UI.PatchouliAppSettings.Load(settings.Path), settings.Path));
        IDocumentPageReadUseCases proxy = DispatchProxy.Create<IDocumentPageReadUseCases, PageReadBoundaryProxy>();
        PageReadBoundaryProxy guard = (PageReadBoundaryProxy)(object)proxy;
        guard.Target = host.UseCases.DocumentPageRead;
        guard.Allowed =
            [nameof(IDocumentPageReadUseCases.GetPagesAsync), nameof(IDocumentPageReadUseCases.ReadTextAsync)];
        PageRenderService? renders = host.Services.PageRenders.Should()
            .BeOfType<PageRenderService>().Which;
        int sessions = renders.OpenDocumentSessions;
        string before = await ReadStateAsync();
        List<Exception> errors = [];
        McpProtocolHandler handler = HostServicesMcpServerInstanceFactory.CreateHandler(host.Services,
            McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow), (error, _) => errors.Add(error),
            host.UseCases.Citations, host.UseCases.Import, host.UseCases.Catalog, host.UseCases.Browse,
            host.UseCases.ItemRead, proxy);
        string response = await handler.HandleAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new
            {
                name = "patchouli.fetch",
                arguments = new
                {
                    uris = new[]
                    {
                        McpResourceUris.DocumentUri(_library.DocumentA), McpResourceUris.PageUri(_library.DocumentA, 1)
                    },
                    format = "json"
                }
            }
        }));
        errors.Should().BeEmpty();
        guard.Calls.Should().Equal(nameof(IDocumentPageReadUseCases.GetPagesAsync),
            nameof(IDocumentPageReadUseCases.GetPagesAsync), nameof(IDocumentPageReadUseCases.ReadTextAsync));
        renders.OpenDocumentSessions.Should().Be(sessions).And.Be(0,
            "plain texts/navigation cannot acquire snapshots, render or read page media");
        response.Should().Contain("Consensus requires a quorum");
        (await ReadStateAsync()).Should().Be(before);
    }

    [Fact]
    public void Committed_text_projection_is_shared_and_has_no_edit_snapshot_render_or_media_access()
    {
        string source =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.Infrastructure", "Mcp", "McpReadApi.cs"));
        int start = source.IndexOf("public async Task<Result<McpPageXmlResponse>> ProjectCommittedPageXmlAsync",
            StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        int end = source.IndexOf("private async Task<Result<string>> AddTranslationContinuationPagesAsync", start,
            StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        string projection = source[start..end];
        projection.Should().Contain("PageXmlCodec.EncodePage").And.Contain("ResolveContinuationSourcePagesAsync");
        foreach (string forbidden in new[]
                 {
                     "Snapshot", "Render", "Media", "_coordinates", "_pageTranslations", "BeginPageEdit",
                     "BeginWorkingRevision", "CommitWorking", "GetFile", "OpenDocument"
                 })
        {
            projection.Should().NotContain(forbidden);
        }

        source[..start].Should().Contain("return await ProjectCommittedPageXmlAsync(request,");
        // Positive prohibition: neither adapter may reference the UI live-publication cursor at all.
        File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.Host", "UseCases",
                "LocalDocumentPageReadUseCases.cs"))
            .Should().NotContain("IsCurrent");
        File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.Mcp", "McpDocumentPageReadAdapter.cs"))
            .Should().NotContain("IsCurrent");
        string server =
            File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.Host", "Mcp", "McpHttpServer.cs"));
        server.IndexOf("using McpHttpRequestLease? lease", StringComparison.Ordinal).Should().BeLessThan(
            server.IndexOf("await result.ExecuteAsync(context)", StringComparison.Ordinal));
    }

    private async Task<string> ReadStateAsync()
    {
        await using SqliteConnection connection = _library.ConnectionFactory.CreateReadConnection();
        await connection.OpenAsync();
        IEnumerable<dynamic> revisions = await connection.QueryAsync(
            "select tree_revision_id, status, is_current, edit_session_id, committed_at from document_tree_revisions order by tree_revision_id;");
        IEnumerable<dynamic> boxes = await connection.QueryAsync(
            "select tree_revision_id, box_id, parent_box_id, next_sibling_box_id, payload_json from document_boxes order by tree_revision_id, box_id;");
        long revision =
            await connection.ExecuteScalarAsync<long>("select library_revision from library_metadata limit 1;");
        return JsonSerializer.Serialize(new { revision, revisions, boxes });
    }

    public class PageReadBoundaryProxy : DispatchProxy
    {
        public object Target = null!;
        public HashSet<string>? Allowed;
        public HashSet<string> Forbidden = [];
        public List<string> Calls = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            if ((Allowed is not null && !Allowed.Contains(method.Name)) || Forbidden.Contains(method.Name))
            {
                throw new InvalidOperationException(
                    "Read path attempted edit/native/legacy text access: " + method.Name);
            }

            return method.Invoke(Target, args);
        }
    }
}
