using System.Reflection;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Documents;
using Patchouli.Remote;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task
        Forced_owner_shutdown_or_Library_invalidation_cancels_pending_begin_discards_once_then_releases_lease(
            bool invalidateLibrary)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        await CreateRemoteCleanupAudit();
        PendingPageCompiler compiler = new(s.DocumentMarkdown);
        LocalPageContentUseCases group = new(s.DocumentTrees, s.DocumentTreeEditor,
            (IPageEditExpectationProvider)s.DocumentTrees, compiler, s.Markdown, s.Overlaps);
        PageLeaseCounts leases = new();
        await using CatalogPeerHost server =
            new(
                new AdmissionSource(new PageLeaseSource(peer.Runtime, leases),
                    new PageOnlyCases(peer.Session.UseCases, group)), (_, _, _) => { });
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
        Result<RemoteLibrarySession> result =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(server.Endpoint!, grant.TakeSecret()!));
        await using RemoteLibrarySession remote = result.Value;
        Task<Result<UseCases.Documents.PageEditStart>> begin =
            remote.PageContent.BeginPageEditAsync(_library.DocumentA, _library.PageA1);
        await compiler.Entered.Task.WaitAsync(
            TimeSpan.FromSeconds(10)); // Core created the draft; baseline is blocked before publication/adoption.
        Task close = invalidateLibrary ? peer.Runtime.DisposeAsync().AsTask() : server.StopAsync();
        await close.WaitAsync(TimeSpan.FromSeconds(10));
        (await begin.WaitAsync(TimeSpan.FromSeconds(10))).IsFailure.Should().BeTrue();
        await leases.Drained.WaitAsync(TimeSpan.FromSeconds(5));
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>("select count(*) from remote_cleanup_audit")).Should().Be(1);
        (await db.ExecuteScalarAsync<int>(
            "select count(*) from document_tree_revisions where edit_session_id is not null")).Should().Be(0);
        leases.Active.Should().Be(0);
        leases.Duplicates.Should().Be(0);
        leases.Acquired.Should().Be(leases.Released);
        await group.StopAsync();
    }

    [Fact]
    public async Task
        Forced_shutdown_cancels_an_admitted_remote_mutation_before_discard_and_releases_only_after_cleanup()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        await CreateRemoteCleanupAudit();
        IDocumentTreeEditor editor = DispatchProxy.Create<IDocumentTreeEditor, CancelObservedPageEditor>();
        CancelObservedPageEditor observation = (CancelObservedPageEditor)(object)editor;
        observation.Target = s.DocumentTreeEditor;
        LocalPageContentUseCases group = new(s.DocumentTrees, editor, (IPageEditExpectationProvider)s.DocumentTrees,
            s.DocumentMarkdown, s.Markdown, s.Overlaps);
        PageLeaseCounts leases = new();
        await using CatalogPeerHost server =
            new(
                new AdmissionSource(new PageLeaseSource(peer.Runtime, leases),
                    new PageOnlyCases(peer.Session.UseCases, group)), (_, _, _) => { });
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
        Result<RemoteLibrarySession> connection =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(server.Endpoint!, grant.TakeSecret()!));
        await using RemoteLibrarySession remote = connection.Value;
        PageEditStart start = (await remote.PageContent.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBox box = start.Baseline.Boxes.Single();
        long revision = await ItemRevision(_library.ConnectionFactory);
        Task<Result> mutation;
        Task close;
        using (await s.ConnectionFactory.EnterWriteAsync())
        {
            mutation = remote.PageContent.UpdateLeafAsync(start.Session.SessionId,
                new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text, new TextBoxPayload("must not half commit")));
            await observation.Queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            close = server.StopAsync();
            await observation.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            close.IsCompleted.Should()
                .BeFalse(
                    "force discard is ordered AFTER cancellation/drain and still needs the serialized writer gate");
        }

        await close.WaitAsync(TimeSpan.FromSeconds(10));
        (await mutation.WaitAsync(TimeSpan.FromSeconds(10))).IsFailure.Should().BeTrue();
        await leases.Drained.WaitAsync(TimeSpan.FromSeconds(5));
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision);
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>("select count(*) from remote_cleanup_audit where revision = @Id",
            new { Id = start.Session.DraftRevisionId.ToString() })).Should().Be(1);
        (await db.ExecuteScalarAsync<int>("select count(*) from document_tree_revisions where edit_session_id = @Id",
            new { Id = start.Session.SessionId.ToString() })).Should().Be(0);
        leases.Active.Should().Be(0);
        leases.Duplicates.Should().Be(0);
        leases.Acquired.Should().Be(leases.Released);
        await group.StopAsync();
    }

    private async Task CreateRemoteCleanupAudit()
    {
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        await db.ExecuteAsync(
            "create table remote_cleanup_audit(revision text); create trigger remote_cleanup_deleted after delete on document_tree_revisions when old.edit_session_id is not null begin insert into remote_cleanup_audit values(old.tree_revision_id); end;");
    }

    private sealed class PendingPageCompiler(IDocumentMarkdownCompiler target) : IDocumentMarkdownCompiler
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Result<CompiledMarkdown>> CompilePageMarkdownAsync(Core.Ids.DocumentTreeRevisionId revision,
            bool suppressed = false, CancellationToken cancellationToken = default, bool complex = false)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return await target.CompilePageMarkdownAsync(revision, suppressed, cancellationToken, complex);
        }
    }

    public class CancelObservedPageEditor : DispatchProxy
    {
        public IDocumentTreeEditor Target = null!;
        public readonly TaskCompletionSource Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? result = method!.Invoke(Target, args);
            if (method.Name == nameof(IDocumentTreeEditor.UpdateLeafAsync))
            {
                CancellationToken token = (CancellationToken)args![^1]!;
                token.Register(static value => ((TaskCompletionSource)value!).TrySetResult(), Cancelled);
                Queued.TrySetResult();
            }

            return result;
        }
    }
}
