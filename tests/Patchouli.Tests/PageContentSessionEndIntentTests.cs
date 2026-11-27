using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class DocumentTreeServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_session_first_close_intent_deterministically_wins_for_switch_and_shutdown(bool shutdownFirst)
    {
        await using Context context = await Context.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await using LibrarySession host = await LibrarySession.OpenAsync(new LibrarySessionOpenRequest(
            context.DatabaseConnectionFactory.DatabasePath,
            LibrarySessionOwnership.None, PatchouliAppSettings.Load(settings.Path), settings.Path));
        IPageContentUseCases group = host.UseCases.PageContent;
        PageEditStart start = (await group.BeginPageEditAsync(context.DocumentId, context.PageId)).Value;
        group.AdoptPageEdit(start.Session.SessionId).IsSuccess.Should().BeTrue();
        Result<DocumentBox> inserted = await group.DrawAndInsertLeafAsync(start.Session.SessionId,
            new InsertLeafCommand(null, null, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .4, .1),
                new TextBoxPayload("first intent payload")));
        inserted.IsSuccess.Should().BeTrue(inserted.ErrorMessage);
        PageContentSnapshot snapshot = (await group.ReadAsync(Draft(start.Session))).Value;
        Task first = (shutdownFirst ? host.ShutdownPreservingManualDraftsAsync() : host.DisposeAsync()).AsTask();
        Task second = (shutdownFirst ? host.DisposeAsync() : host.ShutdownPreservingManualDraftsAsync()).AsTask();
        await Task.WhenAll(first, second);
        // Repeat the OPPOSITE intent after teardown has completed, not merely while it is in flight.
        await (shutdownFirst ? host.DisposeAsync() : host.ShutdownPreservingManualDraftsAsync());
        first.Should().BeSameAs(second,
            "the first intent fixes the one teardown task; a later caller cannot invert preservation");
        await using SqliteConnection fresh = context.DatabaseConnectionFactory.CreateConnection();
        await fresh.OpenAsync();
        string? payload = await fresh.QuerySingleOrDefaultAsync<string>(
            "select payload_json from document_boxes where tree_revision_id = @Revision and box_id = @Box;",
            new { Revision = start.Session.DraftRevisionId.ToString(), Box = inserted.Value.BoxId.ToString() });
        if (shutdownFirst)
        {
            payload.Should().Contain("first intent payload");
        }
        else
        {
            payload.Should().BeNull();
        }

        group.IsCurrent(snapshot).Should().BeFalse();
        (await group.ReadAsync(Draft(start.Session))).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
    }

    [Fact]
    public async Task Core_shutdown_default_for_session_without_manual_drafts_is_exactly_ordinary_disposal()
    {
        NoDraftSession implementation = new();
        ILibrarySession<object, object, object, object, object> session = implementation;
        await session.ShutdownPreservingManualDraftsAsync();
        implementation.Disposals.Should().Be(1,
            "the Core default delegates to DisposeAsync and cannot invent draft preservation");
    }

    private sealed class NoDraftSession : ILibrarySession<object, object, object, object, object>
    {
        public int Disposals;
        public object Services => this;
        public object McpHost => this;
        public object CitationInteropHost => this;
        public object? FileSearchRootWatcher => null;
        public object? ImportOrchestrator => null;
        public (long Active, long Total) McpConnectionCounts => (0, 0);

        public Task<bool> StartMcpFromPersistedSettingsAsync(bool allowEphemeralFallback,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(false);
        }

        public Task PublishAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }
}
