using System.Reflection;
using System.Xml.Linq;
using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.Mcp;
using Patchouli.Remote;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queued_remote_page_put_and_native_OCR_have_exactly_one_in_transaction_winner_without_interleaving(
        bool ocrFirst)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        IDocumentTreeEditor proxy = DispatchProxy.Create<IDocumentTreeEditor, QueuedPutEditor>();
        QueuedPutEditor observation = (QueuedPutEditor)(object)proxy;
        observation.Target = s.DocumentTreeEditor;
        LocalPageContentUseCases group = new(s.DocumentTrees, proxy, (IPageEditExpectationProvider)s.DocumentTrees,
            s.DocumentMarkdown, s.Markdown, s.Overlaps, s.Mcp, s.Items);
        PageLeaseCounts counts = new();
        await using CatalogPeerHost server =
            new(
                new AdmissionSource(new PageLeaseSource(peer.Runtime, counts),
                    new PageOnlyCases(peer.Session.UseCases, group)), (_, _, _) => { });
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(server.Endpoint!, grant.TakeSecret()!));
        await using RemoteLibrarySession remote = connected.Value;
        McpCommandService commands = new(remote);
        Result<McpPageXmlResponse> xml =
            await s.Mcp.GetPageXmlAsync(new McpPageXmlRequest(_library.DocumentA, _library.PageA1, 1));
        XElement box = XElement.Parse(xml.Value.Xml).Descendants("box").First();
        string id = (string)box.Attribute("id")!;
        box.Element("payload")!.Value = "MCP manual winner";
        long before = await ItemRevision(_library.ConnectionFactory);
        Task<McpCommandResult<McpPutMeta, McpPutResult>> put = commands.PutAsync(
            new McpPutRequest(McpResourceUris.PageUri(_library.DocumentA, 1), SourceRevision: xml.Value.SourceRevision,
                Boxes: [new McpBoxReplacement(id, box.ToString())]));
        await observation.BeforeBatch.Task.WaitAsync(TimeSpan.FromSeconds(10));
        PageEditSession session = (await s.DocumentTrees.GetPageEditAsync(observation.Session)).Value;
        IReadOnlyList<DocumentBox> baseline = (await s.DocumentTrees.ListBoxesAsync(session.DraftRevisionId)).Value;
        DocumentBox[] nativeBoxes = baseline
            .Select(row => row with { Payload = new TextBoxPayload("native queued winner") }).ToArray();
        Task<Result> native;
        using (await s.ConnectionFactory.EnterWriteAsync())
        {
            if (ocrFirst)
            {
                native = s.DocumentTreeEditor.ApplyPageOcrAsync(session, baseline, nativeBoxes);
                observation.Release.TrySetResult();
                await observation.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                observation.Release.TrySetResult();
                await observation.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
                native = s.DocumentTreeEditor.ApplyPageOcrAsync(session, baseline, nativeBoxes);
            }

            native.IsCompleted.Should().BeFalse();
            put.IsCompleted.Should().BeFalse("both writers are actually queued on the SAME database gate");
        }

        Result ocr = await native.WaitAsync(TimeSpan.FromSeconds(10));
        McpCommandResult<McpPutMeta, McpPutResult> result = await put.WaitAsync(TimeSpan.FromSeconds(10));
        await counts.Drained.WaitAsync(TimeSpan.FromSeconds(10));
        counts.Duplicates.Should().Be(0);
        counts.Acquired.Should().Be(counts.Released);
        if (ocrFirst)
        {
            ocr.IsSuccess.Should().BeTrue();
            result.IsSuccess.Should().BeFalse();
            result.Error!.Code.Should().Be((int)McpErrorCode.RevisionConflict);
            result.Error.Detail.Should().Contain(PageEditConcurrencyErrors.SupersededDraft).And.Contain("preserved");
            (await s.DocumentTrees.ListBoxesAsync(session.DraftRevisionId)).Value.Should().Equal(nativeBoxes);
            (await s.DocumentTrees.GetPageEditAsync(session.SessionId)).IsSuccess.Should().BeTrue();
            group.IsSessionActive(session.SessionId).Should().BeFalse();
            (await ItemRevision(_library.ConnectionFactory)).Should().Be(before);
        }
        else
        {
            result.IsSuccess.Should().BeTrue(result.Error?.Detail);
            ocr.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
            result.Envelope!.Entries.Single().SourceRevision.Should().Be(session.DraftRevisionId.ToString());
            ((TextBoxPayload)(await s.DocumentTrees.ListBoxesAsync(session.DraftRevisionId)).Value.Single().Payload!)
                .Markdown.Should().Be("MCP manual winner");
            (await ItemRevision(_library.ConnectionFactory)).Should().Be(before + 1);
        }

        await group.StopAsync(true); // Preserve the explicitly superseded native draft in this isolated test.
    }

    public class QueuedPutEditor : DispatchProxy
    {
        public IDocumentTreeEditor Target = null!;
        public PageEditSessionId Session;
        public readonly TaskCompletionSource BeforeBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            return method!.Name == nameof(IDocumentTreeEditor.ReplaceWorkingBoxPayloadsAsync)
                ? InvokeBatch(method, args!)
                : method.Invoke(Target, args);
        }

        private async Task<Result<IReadOnlyList<DocumentBox>>> InvokeBatch(MethodInfo method, object?[] args)
        {
            Session = (PageEditSessionId)args[0]!;
            BeforeBatch.TrySetResult();
            await Release.Task;
            Task<Result<IReadOnlyList<DocumentBox>>> pending =
                (Task<Result<IReadOnlyList<DocumentBox>>>)method.Invoke(Target, args)!;
            Queued.TrySetResult();
            return await pending;
        }
    }
}
