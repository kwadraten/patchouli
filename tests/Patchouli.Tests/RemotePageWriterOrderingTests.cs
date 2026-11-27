using System.Reflection;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Documents;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task
        Remote_manual_and_local_OCR_are_actually_queued_on_the_same_SQL_writer_and_guard_inside_transaction(
            bool ocrFirst)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        IDocumentTreeEditor proxy = DispatchProxy.Create<IDocumentTreeEditor, QueueObservingEditor>();
        QueueObservingEditor observation = (QueueObservingEditor)(object)proxy;
        observation.Target = s.DocumentTreeEditor;
        LocalPageContentUseCases group = new(s.DocumentTrees, proxy, (IPageEditExpectationProvider)s.DocumentTrees,
            s.DocumentMarkdown, s.Markdown, s.Overlaps);
        await using CatalogPeerHost server =
            new(new AdmissionSource(peer.Runtime, new PageOnlyCases(peer.Session.UseCases, group)), (_, _, _) => { });
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(server.Endpoint!, grant.TakeSecret()!));
        await using RemoteLibrarySession remote = connected.Value;
        PageEditStart start = (await remote.PageContent.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBox first = start.Baseline.Boxes.Single();
        DocumentBox[] changed = start.Baseline.Boxes
            .Select(box => box with { Payload = new TextBoxPayload("native transaction winner") }).ToArray();
        Task<Result> manual;
        Task<Result> native;
        using (await s.ConnectionFactory.EnterWriteAsync())
        {
            if (ocrFirst)
            {
                native = s.DocumentTreeEditor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes, changed);
                manual = remote.PageContent.UpdateLeafAsync(start.Session.SessionId,
                    new UpdateLeafCommand(first.BoxId, DocumentBoxType.Text,
                        new TextBoxPayload("manual transaction winner")));
                await observation.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                manual = remote.PageContent.UpdateLeafAsync(start.Session.SessionId,
                    new UpdateLeafCommand(first.BoxId, DocumentBoxType.Text,
                        new TextBoxPayload("manual transaction winner")));
                await observation.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
                native = s.DocumentTreeEditor.ApplyPageOcrAsync(start.Session, start.Baseline.Boxes, changed);
            }

            manual.IsCompleted.Should().BeFalse();
            native.IsCompleted.Should()
                .BeFalse("both writers are genuinely admitted and waiting on the same process-wide DB gate");
        }

        Result[] results = await Task.WhenAll(manual, native).WaitAsync(TimeSpan.FromSeconds(10));
        if (ocrFirst)
        {
            results[1].IsSuccess.Should().BeTrue();
            results[0].ErrorCode.Should().Be(PageEditConcurrencyErrors.StaleDraft);
        }
        else
        {
            results[0].IsSuccess.Should().BeTrue();
            results[1].ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        }

        IReadOnlyList<DocumentBox> boxes = (await s.DocumentTrees.ListBoxesAsync(start.Session.DraftRevisionId)).Value;
        ((TextBoxPayload)boxes.Single().Payload!).Markdown.Should()
            .Be(ocrFirst ? "native transaction winner" : "manual transaction winner");
        (await remote.PageContent.DiscardPageEditAsync(start.Session.SessionId)).IsSuccess.Should().BeTrue();
        await group.StopAsync();
    }

    private sealed class PageOnlyCases(ILibraryUseCases inner, IPageContentUseCases pages) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => inner.Kind;
        public LibrarySessionCapabilities Capabilities => inner.Capabilities;
        public ICitationUseCases Citations => inner.Citations;
        public IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public IPageContentUseCases PageContent => pages;
    }

    public class QueueObservingEditor : DispatchProxy
    {
        public IDocumentTreeEditor Target = null!;
        public readonly TaskCompletionSource Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object?
                result = method!.Invoke(Target,
                    args); // Core has synchronously reached its first await: the held writer gate.
            if (method.Name == nameof(IDocumentTreeEditor.UpdateLeafAsync))
            {
                Queued.TrySetResult();
            }

            return result;
        }
    }
}
