using System.Reflection;
using System.Xml.Linq;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task
        Failed_remote_page_put_then_native_write_BEFORE_cleanup_preserves_superseded_draft_and_nonforcing_owner_close()
    {
        PageLeaseCounts counts = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath,
            source: inner => new PageLeaseSource(inner, counts));
        await CreateRemoteCleanupAudit();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        IPageContentUseCases wrapper = DispatchProxy.Create<IPageContentUseCases, PutCleanupRaceProxy>();
        PutCleanupRaceProxy race = (PutCleanupRaceProxy)(object)wrapper;
        race.Target = remote.PageContent;
        IDocumentTreeEditor editor = peer.Session.Services.DocumentTreeEditor;
        race.BeforeCleanup = async start =>
        {
            DocumentBox[] native = start.Baseline.Boxes.Select(box =>
                box with { Payload = new TextBoxPayload("native winner in cleanup TOCTOU window") }).ToArray();
            (await editor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes, native)).IsSuccess.Should().BeTrue();
        };
        McpCommandService commands = new(null, null, null, null, null, catalog: remote.Catalog, pageContent: wrapper);
        Result<McpPageXmlResponse> initial =
            await peer.Session.Services.Mcp.GetPageXmlAsync(new McpPageXmlRequest(_library.DocumentA, _library.PageA1,
                1));
        XElement page = XElement.Parse(initial.Value.Xml);
        XElement first = page.Descendants("box").First();
        string id = (string)first.Attribute("id")!;
        long revision = await ItemRevision(_library.ConnectionFactory);
        McpCommandResult<McpPutMeta, McpPutResult> put = await commands.PutAsync(new McpPutRequest(
            McpResourceUris.PageUri(_library.DocumentA, 1), SourceRevision: initial.Value.SourceRevision,
            Boxes:
            [
                new McpBoxReplacement(id, first.ToString()), new McpBoxReplacement(Guid.NewGuid().ToString(), "<bad/>")
            ]));
        put.IsSuccess.Should().BeFalse();
        put.Error!.Code.Should().Be((int)McpErrorCode.RevisionConflict);
        put.Error.Detail.Should().Contain(PageEditConcurrencyErrors.SupersededDraft).And.Contain("preserved").And
            .Contain("NOT abandoned");
        race.Cleanup!.ErrorCode.Should().Be(PageEditConcurrencyErrors.SupersededDraft,
            "cleanup is a distinct callable failure, not a silent success");
        await counts.Drained.WaitAsync(TimeSpan.FromSeconds(10));
        counts.Active.Should().Be(0);
        counts.Duplicates.Should().Be(0);
        counts.Acquired.Should().Be(counts.Released);
        PageEditSession session = race.Start!.Session;
        (await peer.Session.Services.DocumentTrees.GetPageEditAsync(session.SessionId)).Value.Should().Be(session);
        IReadOnlyList<DocumentBox> boxes =
            (await peer.Session.Services.DocumentTrees.ListBoxesAsync(session.DraftRevisionId)).Value;
        boxes.Should().OnlyContain(box =>
            ((TextBoxPayload)box.Payload!).Markdown == "native winner in cleanup TOCTOU window");
        (await peer.Session.Services.DocumentTrees.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1)).Value
            .TreeRevisionId.ToString().Should().Be(initial.Value.SourceRevision);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision);
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>("select count(*) from remote_cleanup_audit where revision=@Id",
                new { Id = session.DraftRevisionId.ToString() })).Should()
            .Be(0, "seal-owner must NOT force-discard the winner");
        peer.Session.UseCases.PageContent.IsSessionActive(session.SessionId).Should().BeFalse();
    }

    public class PutCleanupRaceProxy : DispatchProxy
    {
        public IPageContentUseCases Target = null!;
        public PageEditStart? Start;
        public Result? Cleanup;
        public Func<PageEditStart, Task> BeforeCleanup = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPageContentUseCases.BeginPageEditAtRevisionAsync))
            {
                return Capture((Task<Result<PageEditStart>>)method.Invoke(Target, args)!);
            }

            if (method.Name == nameof(IPageContentUseCases.AbandonPagePutAsync))
            {
                return Clean(method, args);
            }

            return method.Invoke(Target, args);
        }

        private async Task<Result<PageEditStart>> Capture(Task<Result<PageEditStart>> pending)
        {
            Result<PageEditStart> result = await pending;
            if (result.IsSuccess)
            {
                Start = result.Value;
            }

            return result;
        }

        private async Task<Result> Clean(MethodInfo method, object?[]? args)
        {
            await BeforeCleanup(Start!);
            Cleanup = await (Task<Result>)method.Invoke(Target, args)!;
            return Cleanup;
        }
    }
}
