using System.Reflection;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task
        Page_put_begin_checks_expected_committed_head_INSIDE_writer_transaction_and_never_creates_stale_draft()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        DocumentTreeRevision source =
            (await s.DocumentTrees.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBox box = (await s.DocumentTrees.ListBoxesAsync(source.TreeRevisionId)).Value.Single();
        IDocumentTreeService trees = DispatchProxy.Create<IDocumentTreeService, BeginCasObserver>();
        BeginCasObserver observed = (BeginCasObserver)(object)trees;
        observed.Target = s.DocumentTrees;
        LocalPageContentUseCases group = new(trees, s.DocumentTreeEditor, (IPageEditExpectationProvider)s.DocumentTrees,
            s.DocumentMarkdown, s.Markdown, s.Overlaps, s.Mcp, s.Items);
        Task<Result<DocumentTreeRevision>> advance;
        Task<Result<UseCases.Documents.PageEditStart>> begin;
        using (await s.ConnectionFactory.EnterWriteAsync())
        {
            advance = s.DocumentTrees.ReplaceBoxPayloadsAsync(_library.DocumentA, _library.PageA1,
                source.TreeRevisionId,
                new Dictionary<DocumentBoxId, DocumentBoxPayload>
                    { [box.BoxId] = new TextBoxPayload("head advanced before begin transaction") });
            begin = group.BeginPageEditAtRevisionAsync(_library.DocumentA, _library.PageA1, source.TreeRevisionId);
            await observed.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            advance.IsCompleted.Should().BeFalse();
            begin.IsCompleted.Should().BeFalse();
        }

        (await advance).IsSuccess.Should().BeTrue();
        (await begin).ErrorCode.Should().Be(AppErrorCodes.Conflict);
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>(
            "select count(*) from document_tree_revisions where edit_session_id is not null")).Should().Be(0);
        await group.StopAsync();
    }

    [Fact]
    public async Task Preowned_manual_draft_is_untouched_when_page_put_cannot_begin()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        IPageContentUseCases group = peer.Session.UseCases.PageContent;
        PageEditStart start = (await group.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        group.AdoptPageEdit(start.Session.SessionId).IsSuccess.Should().BeTrue();
        DocumentBox first = start.Baseline.Boxes.Single();
        (await group.UpdateLeafAsync(start.Session.SessionId,
            new UpdateLeafCommand(first.BoxId, DocumentBoxType.Text,
                new TextBoxPayload("existing UI draft must survive")))).IsSuccess.Should().BeTrue();
        IReadOnlyList<DocumentBox> expected =
            (await peer.Session.Services.DocumentTrees.ListBoxesAsync(start.Session.DraftRevisionId)).Value;
        DocumentTreeRevision current = (await group.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1)).Value;
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        McpCommandService commands = new(remote);
        McpCommandResult<McpPutMeta, McpPutResult> denied = await commands.PutAsync(
            new McpPutRequest(Mcp.McpResourceUris.PageUri(_library.DocumentA, 1),
                SourceRevision: current.TreeRevisionId.ToString(),
                Boxes: [new McpBoxReplacement(first.BoxId.ToString(), "<bad/>")]));
        denied.Error!.Code.Should().Be((int)Mcp.McpErrorCode.RevisionConflict);
        denied.Error.Detail.Should().Contain(PageEditConcurrencyErrors.StaleDraft);
        (await peer.Session.Services.DocumentTrees.ListBoxesAsync(start.Session.DraftRevisionId)).Value.Should()
            .Equal(expected);
        group.IsSessionActive(start.Session.SessionId).Should().BeTrue();
        (await group.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
    }

    public class BeginCasObserver : DispatchProxy
    {
        public IDocumentTreeService Target = null!;
        public readonly TaskCompletionSource Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? result = method!.Invoke(Target, args);
            if (method.Name == nameof(IDocumentTreeService.BeginPageEditAtRevisionAsync))
            {
                Queued.TrySetResult();
            }

            return result;
        }
    }
}
