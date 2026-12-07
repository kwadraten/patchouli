using System.Reflection;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Pagination;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Documents;
using Patchouli.Mcp;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("map-empty")]
    [InlineData("map-present")]
    [InlineData("none")]
    [InlineData("partial")]
    [InlineData("complete")]
    [InlineData("unknown")]
    [InlineData("document-rejection")]
    public async Task
        Auxiliary_fetch_local_migration_preserves_exact_envelopes_and_does_not_edit_render_touch_media_or_bump_revision(
            string scenario)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        McpCommandService legacy = new(s.Mcp, null, null, null, null);
        if (scenario is "partial" or "complete")
        {
            PageEditSession edit = (await s.DocumentTrees.BeginPageEditAsync(_library.DocumentA, _library.PageA1))
                .Value;
            (await s.DocumentTreeEditor.DrawAndInsertLeafAsync(edit.SessionId,
                new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(.1, .4, .7, .1),
                    new TextBoxPayload("second source")))).IsSuccess.Should().BeTrue();
            DocumentTreeRevision commit = (await s.DocumentTrees.CommitPageEditAsync(edit.SessionId)).Value;
            IReadOnlyList<DocumentBox> boxes = (await s.DocumentTrees.ListBoxesAsync(commit.TreeRevisionId)).Value;
            Dictionary<DocumentBoxId, DocumentBoxPayload> replacements = boxes
                .Take(scenario == "partial" ? 1 : boxes.Count).ToDictionary(box => box.BoxId,
                    _ => (DocumentBoxPayload)new TextBoxPayload("翻译文本"));
            (await s.PageTranslations.PutBoxPayloadsAsync(_library.DocumentA, _library.PageA1, commit.TreeRevisionId, 0,
                replacements)).IsSuccess.Should().BeTrue();
        }

        if (scenario == "map-present")
        {
            DocumentPageMap map = new(_library.DocumentA, [], [], [],
                [ChapterNode.Leaf("ch1", "第一章", new NavigationPosition(1))]);
            // Setup uses the original writer; no writer is installed in the migrated reader below.
            McpCommandService setup = new(s.Mcp, s.McpWrites, null, null, null);
            (await setup.PutAsync(new McpPutRequest(McpResourceUris.MapUri(_library.DocumentA),
                DocumentPageMapYamlCodec.Encode(map, true)))).IsSuccess.Should().BeTrue();
        }

        IMcpReadApi projection = DispatchProxy.Create<IMcpReadApi, AuxiliaryReadSpy>();
        AuxiliaryReadSpy projectionSpy = (AuxiliaryReadSpy)(object)projection;
        projectionSpy.Target = s.Mcp;
        projectionSpy.Allowed =
        [
            nameof(IMcpReadApi.GetDocumentOutlineAsync), nameof(IMcpReadApi.GetDocumentMapYamlAsync),
            nameof(IMcpReadApi.GetTranslationOutlineAsync),
            nameof(IMcpReadApi.GetTranslationXmlReadOnlyAsync), nameof(IMcpReadApi.GetTranslationMarkdownReadOnlyAsync)
        ];
        IMcpReadApi staleLegacy = DispatchProxy.Create<IMcpReadApi, AuxiliaryReadSpy>();
        AuxiliaryReadSpy legacySpy = (AuxiliaryReadSpy)(object)staleLegacy;
        legacySpy.Target = s.Mcp;
        legacySpy.Allowed = [nameof(IMcpReadApi.GetCurrentLibraryStateAsync)];
        IPageContentUseCases noPageWork = DispatchProxy.Create<IPageContentUseCases, NoAuxiliaryPageWork>();
        NoAuxiliaryPageWork pageSpy = (NoAuxiliaryPageWork)(object)noPageWork;
        LocalDocumentPageReadUseCases navigation = new((McpReadApi)s.Mcp, noPageWork);
        LocalDocumentMapReadUseCases maps = new(projection);
        LocalTranslationReadUseCases translations = new(projection);
        McpCommandService migrated = new(staleLegacy, null, null, null, null, documentPageRead: navigation,
            documentMapRead: maps, translationRead: translations);
        McpCommandService owned = new(peer.Session.UseCases);
        string before = await AuxiliaryReadState();
        long revisionBefore = await ItemRevision(_library.ConnectionFactory);
        string doc = _library.DocumentA.ToString();
        string[] uris = scenario switch
        {
            "map-empty" or "map-present" => [McpResourceUris.MapUri(_library.DocumentA)],
            "unknown" =>
            [
                McpResourceUris.MapUri(DocumentInstanceId.New()),
                McpResourceUris.TranslationPageUri(DocumentInstanceId.New(), 1),
                McpResourceUris.TranslationPageUri(_library.DocumentA, 999)
            ],
            "document-rejection" => [McpResourceUris.TranslationDocumentUri(_library.DocumentA)],
            _ =>
            [
                McpResourceUris.TranslationPageUri(_library.DocumentA, 1), $"patchouli://translations/{doc}/page-1.md"
            ]
        };
        foreach (string uri in uris)
        {
            McpFetchRequest request = new([uri], null, null);
            McpCommandResult<McpFetchMeta, McpFetchResult> expected = await legacy.FetchAsync(request);
            McpCommandResult<McpFetchMeta, McpFetchResult> actual = await migrated.FetchAsync(request);
            McpCommandResult<McpFetchMeta, McpFetchResult> sessionOwned = await owned.FetchAsync(request);
            JsonSerializer.Serialize(actual).Should().Be(JsonSerializer.Serialize(expected),
                scenario + " keeps every envelope field, order and error unchanged");
            JsonSerializer.Serialize(sessionOwned).Should().Be(JsonSerializer.Serialize(expected),
                "session-only local path is actually wired");
            if (scenario == "document-rejection")
            {
                actual.Envelope!.Entries.Single().Error.Should()
                    .Contain("Scopes cannot be fetched; use find to browse a scope.");
            }

            if (scenario == "map-present")
            {
                actual.Envelope!.Entries.Single().Content.Should().Contain("第一章");
            }
        }

        Result<TranslationDocumentReadResult> status = await translations.GetStatusAsync(_library.DocumentA);
        Result<McpTranslationOutlineResponse> reference = await s.Mcp.GetTranslationOutlineAsync(_library.DocumentA);
        status.Value.DocumentId.Should().Be(reference.Value.DocumentInstanceId);
        status.Value.Title.Should().Be(reference.Value.Title);
        status.Value.ItemId.Should().Be(reference.Value.ItemId);
        status.Value.Pages.Select(page => (page.PageId, page.Label, page.Index, page.TranslatedBoxCount,
                page.TotalBoxCount, page.Status, page.Uri))
            .Should().Equal(reference.Value.Pages.Select(page => (page.PageId, page.PageLabel, page.PageIndex,
                page.TranslatedBoxCount, page.TotalBoxCount, page.Status, page.Uri)));
        (await translations.GetStatusAsync(DocumentInstanceId.New())).ErrorCode.Should()
            .Be(AppErrorCodes.NotFound);
        (await AuxiliaryReadState()).Should().Be(before);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revisionBefore);
        pageSpy.Calls.Should().Be(0,
            "map/translation reads never enter PageContent, open a draft or call its renderer/media-related pipeline");
        projectionSpy.Calls.Should().OnlyContain(name => projectionSpy.Allowed.Contains(name),
            "no edit/render/media API is admitted");
        legacySpy.Calls.Should().OnlyContain(name => name == nameof(IMcpReadApi.GetCurrentLibraryStateAsync),
            "the migrated scopes cannot fall back to legacy extraction");
        await maps.StopAsync();
        await translations.StopAsync();
        await navigation.StopAsync();
    }

    private async Task<string> AuxiliaryReadState()
    {
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        IEnumerable<string> tables = await db.QueryAsync<string>(
            "select name from sqlite_master where type='table' and name in ('document_tree_revisions','document_boxes','page_translations','translation_boxes','document_page_maps') order by name");
        List<string> states = new();
        foreach (string table in tables)
        {
            states.Add(table +
                       JsonSerializer.Serialize(await db.QueryAsync("select * from " + table + " order by rowid")));
        }

        (await db.ExecuteScalarAsync<int>(
                "select count(*) from document_tree_revisions where edit_session_id is not null")).Should()
            .Be(0, "a read must never create an edit session");
        return string.Join("\n", states);
    }

    public class AuxiliaryReadSpy : DispatchProxy
    {
        public IMcpReadApi Target = null!;
        public HashSet<string> Allowed = [];
        public List<string> Calls = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            if (!Allowed.Contains(method.Name))
            {
                throw new InvalidOperationException("Forbidden legacy/edit/render/media path: " + method.Name);
            }

            return method.Invoke(Target, args);
        }
    }

    public class NoAuxiliaryPageWork : DispatchProxy
    {
        public int Calls;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("Read entered edit/render/media path: " + method!.Name);
        }
    }
}
