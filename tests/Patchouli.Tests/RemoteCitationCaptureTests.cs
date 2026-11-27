using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Capture;
using Patchouli.Core.CitationInterop;
using Patchouli.Core.Csl;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;

namespace Patchouli.Tests;

public sealed class RemoteCitationCaptureTests
{
    [Fact]
    public async Task Citation_search_pick_format_produce_export_and_render_match_the_local_owner()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        ItemMetadata item = (await f.Peer.Session.Services.Items.CreateItemAsync(new CreateItemRequest("book",
            "Remote Citation",
            Creators: [new ItemCreatorInput(ItemCreatorRoles.Author, "Austen", "Jane")],
            Dates: [new ItemDateInput(ItemDateRoles.Issued, "[[1813]]")]))).Value;
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        ICitationUseCases local = f.Peer.Session.UseCases.Citations;
        Result<IReadOnlyList<CitationItemProjection>> search = await remote.Citations.SearchAsync("Remote Citation");
        search.IsSuccess.Should().BeTrue(search.ErrorCode);
        search.Value.Should().ContainSingle(result => result.ItemId == item.ItemId);
        CitationItemProjection localProjection = (await local.ProjectAsync(item.ItemId)).Value;
        CslJsonProjection.ToJsonObject(search.Value.Single()).ToJsonString().Should()
            .Be(CslJsonProjection.ToJsonObject(localProjection).ToJsonString());
        (await remote.Citations.QueryPickerAsync("Remote Citation", 5)).Value.Single().ItemId.Should().Be(item.ItemId);
        (await remote.Citations.ProjectAsync(item.ItemId)).Value.CitationKey.Should().Be(item.CitationKey);
        CitationBridgePickEntry[] entries = [new(item.ItemId, "12", "page", "see")];
        Result<CitationPick> pick = await remote.Citations.ValidatePickAsync(entries);
        pick.IsSuccess.Should().BeTrue(pick.ErrorCode);
        foreach (string format in new[] { "latex", "pandoc", "json" })
        {
            Result<CitationFormattedOutput> expected =
                await local.FormatPickAsync(pick.Value, format, new CitationFormatOptions());
            Result<CitationFormattedOutput> actual =
                await remote.Citations.FormatPickAsync(pick.Value, format, new CitationFormatOptions());
            actual.IsSuccess.Should().BeTrue(actual.ErrorCode);
            actual.Value.Should().Be(expected.Value);
            Result<CitationOutput> produced =
                await remote.Citations.ProduceCitationAsync(new CitationOutputRequest(entries, format,
                    new CitationFormatOptions()));
            produced.Value.Formatted.Should().Be(expected.Value);
        }

        foreach (string translator in new[]
                     { CaywCompatibility.TranslatorBetterBiblatex, CaywCompatibility.TranslatorBetterBibtex })
        {
            Result<string> expected = await local.ExportAsync([item.CitationKey], translator);
            Result<string> actual = await remote.Citations.ExportAsync([item.CitationKey], translator);
            actual.IsSuccess.Should().BeTrue(actual.ErrorCode);
            actual.Value.Should().Be(expected.Value);
        }

        Result<CslRenderResult> rendered =
            await remote.Citations.RenderBibliographyAsync(new CslRenderRequest([item.ItemId]));
        Result<CslRenderResult> localRendered =
            await local.RenderBibliographyAsync(new CslRenderRequest([item.ItemId]));
        rendered.IsSuccess.Should().Be(localRendered.IsSuccess);
        if (rendered.IsSuccess)
        {
            rendered.Value.RenderedText.Should().Be(localRendered.Value.RenderedText);
            rendered.Value.RenderedHtml.Should().Be(localRendered.Value.RenderedHtml);
        }

        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Bibliography_preview_and_single_entry_import_run_on_the_peer_with_no_file_import()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        Result<IReadOnlyList<BibliographyImportCandidate>> preview =
            await remote.Citations.PreviewImportAsync(
                "@book{remotePreview,title={Peer bibliography},author={Doe, Jane},year={2024}}");
        preview.IsSuccess.Should().BeTrue(preview.ErrorCode);
        preview.Value.Should().ContainSingle();
        Result<BiblatexImportApplyResult> imported = await remote.Citations.ImportEntryAsync(preview.Value[0].Entry);
        imported.IsSuccess.Should().BeTrue(imported.ErrorCode);
        imported.Value.CreatedItemIds.Should().ContainSingle();
        Result<IReadOnlyList<CitationItemProjection>> found =
            await f.Peer.Session.UseCases.Citations.SearchAsync("Peer bibliography");
        found.Value.Should().ContainSingle();
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Device_CAYW_picker_uses_local_desktop_bridge_but_remote_citation_owner()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        ItemMetadata item =
            (await f.Peer.Session.Services.Items.CreateItemAsync(new CreateItemRequest("book",
                "Picked on local desktop"))).Value;
        Desktop bridge = new(item.ItemId);
        await using LibraryDeviceRuntime device = new(f.Peer.Request with { DeviceCitationBridge = bridge });
        await device.OpenRemoteAsync(new RemoteLibraryConnectionProfile(f.Server.Endpoint!, f.Token));
        await device.CitationInterop.StartAsync(new CitationInteropAppSettings(true,
            RuntimeHostCoordinator.ReserveEphemeralLoopbackPort()));
        using HttpClient http = new();
        string result = await http.GetStringAsync(
            new Uri(device.CitationInterop.Endpoint!).GetLeftPart(UriPartial.Authority) + CaywCompatibility.CaywPath +
            "?format=latex");
        result.Should().Contain(item.CitationKey);
        bridge.Picks.Should().Be(1);
        bridge.PeerSearchWorked.Should().BeTrue();
    }

    [Theory]
    [InlineData(WebCaptureItemFormat.ZoteroConnectorItem)]
    [InlineData(WebCaptureItemFormat.ZoteroApiItem)]
    public async Task Capture_honours_local_selection_and_preserves_duplicate_and_session_semantics(
        WebCaptureItemFormat format)
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        Selection selected = new(f.Peer.Group);
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(f.Server.Endpoint!, f.Token), f.Peer.Transport,
            captureTargets: selected);
        await using RemoteLibrarySession remote = connected.Value;
        WebCaptureBatch batch = Batch("session-one", format);
        Result<WebCaptureBatchResult> saved = await remote.Capture.SaveBatchAsync(batch);
        saved.IsSuccess.Should().BeTrue(saved.ErrorCode);
        saved.Value.Target.CollectionId.Should().Be(f.Peer.Group);
        selected.Reads.Should().Be(1);
        (await remote.Capture.SaveBatchAsync(batch)).ErrorCode.Should().Be(WebCaptureErrorCodes.SessionExists);
        Result<WebCaptureBatchResult> duplicate = await remote.Capture.SaveBatchAsync(Batch("session-two", format));
        duplicate.IsSuccess.Should().BeTrue(duplicate.ErrorCode);
        duplicate.Value.Items[0].DuplicateCandidates.Should().Contain(saved.Value.Items[0].ItemId);
        await using SqliteConnection db = f.Peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await db.OpenAsync();
        (await db.ExecuteScalarAsync<int>(
            "select count(*) from item_collections where item_id=@Id and collection_id=@Collection;",
            new { Id = saved.Value.Items[0].ItemId.ToString(), Collection = f.Peer.Group.ToString() })).Should().Be(1);
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Explicit_root_needs_no_peer_selection_and_absent_foreign_deleted_targets_fail()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        LibraryId library = remote.Identity.LibraryId;
        Result<WebCaptureBatchResult> root =
            await remote.Capture.SaveBatchAsync(Batch("root") with { Target = new WebCaptureTargetSelection(library) });
        root.IsSuccess.Should().BeTrue(root.ErrorCode);
        root.Value.Target.CollectionId.Should().BeNull();
        Result<WebCaptureBatchResult> forged = await remote.Capture.SaveBatchAsync(Batch("forged") with
        {
            Target = new WebCaptureTargetSelection(LibraryId.New(), f.Peer.Group)
        });
        forged.ErrorCode.Should().Be(WebCaptureErrorCodes.TargetNotFound);
        CollectionId deleted = (await f.Peer.Session.Services.Collections.CreateCollectionAsync("Deleted")).Value
            .CollectionId;
        (await f.Peer.Session.Services.Collections.DissolveCollectionAsync(deleted)).IsSuccess.Should().BeTrue();
        (await remote.Capture.SaveBatchAsync(Batch("deleted") with
        {
            Target = new WebCaptureTargetSelection(library, deleted)
        })).ErrorCode.Should().Be(WebCaptureErrorCodes.TargetNotFound);
        string missing = await Rpc(f, "save", Batch("absent"));
        missing.Should().Contain(WebCaptureErrorCodes.TargetNotFound);
        remote.Capabilities.TranslationInvocation.Should().BeFalse();
        (await remote.Translation.CaptureWebAsync("https://example.test")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidConfiguration);
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Shared_CP7_attachment_upload_is_credential_scoped_and_releases_rejected_staging()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession a = await f.ConnectAsync();
        CatalogPeerCredentialGrant grant = await f.Server.IssueCredentialAsync(TimeSpan.FromHours(1));
        string secondToken = grant.TakeSecret()!;
        Result<RemoteLibrarySession> connection =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(f.Server.Endpoint!, secondToken),
                f.Peer.Transport);
        await using RemoteLibrarySession b = connection.Value;
        Result<WebCaptureBatchResult> saved = await a.Capture.SaveBatchAsync(Batch("shared-session"));
        saved.IsSuccess.Should().BeTrue(saved.ErrorCode);
        WebCaptureAttachmentRequest attachment = new("shared-session", "k1",
            new WebCaptureStagedFile(f.Source, "caller.pdf", "application/pdf", new FileInfo(f.Source).Length, ""));
        (await b.Capture.SaveAttachmentAsync(attachment)).ErrorCode.Should().Be(WebCaptureErrorCodes.SessionNotFound);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        Result<WebCaptureAttachmentResult> attached = await a.Capture.SaveAttachmentAsync(attachment);
        attached.IsSuccess.Should().BeTrue(attached.ErrorCode);
        attached.Value.ItemId.Should().Be(saved.Value.Items[0].ItemId);
        attached.Value.SaveStatus.Should().Be("ingested");
        long revisionBeforeReplay = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        await using SqliteConnection inspected = f.Peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await inspected.OpenAsync();
        string[] locationsBeforeReplay =
            (await inspected.QueryAsync<string>(
                "select path || ':' || status from known_file_locations order by path;")).ToArray();
        int itemsBeforeReplay = await inspected.ExecuteScalarAsync<int>("select count(*) from items;");
        int documentsBeforeReplay = await inspected.ExecuteScalarAsync<int>("select count(*) from document_instances;");
        // Fixture is idle; install an observer before admitting the second upload.
        {
            await using SqliteConnection observer = f.Peer.Session.Services.ConnectionFactory.CreateWriteConnection();
            await observer.OpenAsync();
            await observer.ExecuteAsync(
                "create table cp8_asset_writes(n integer); insert into cp8_asset_writes values(0); create trigger cp8_asset_update after update on file_assets begin update cp8_asset_writes set n=n+1; end; create table cp8_location_writes(n integer); insert into cp8_location_writes values(0); create trigger cp8_location_update after update on known_file_locations begin update cp8_location_writes set n=n+1; end;");
        }

        ((FixedClock)f.Peer.Session.Services.Clock).UtcNow += TimeSpan.FromSeconds(1);
        Result<WebCaptureAttachmentResult> repeated = await a.Capture.SaveAttachmentAsync(attachment);
        repeated.IsSuccess.Should().BeTrue(repeated.ErrorCode);
        repeated.Value.AlreadyPresent.Should().BeTrue();
        repeated.Value.DocumentInstanceId.Should().Be(attached.Value.DocumentInstanceId);
        (await inspected.ExecuteScalarAsync<int>("select count(*) from items;")).Should().Be(itemsBeforeReplay);
        (await inspected.ExecuteScalarAsync<int>("select count(*) from document_instances;")).Should()
            .Be(documentsBeforeReplay);
        (await inspected.ExecuteScalarAsync<int>("select n from cp8_asset_writes;")).Should().Be(0);
        (await inspected.ExecuteScalarAsync<int>("select n from cp8_location_writes;")).Should().Be(0);
        (await inspected.QueryAsync<string>("select path || ':' || status from known_file_locations order by path;"))
            .Should().Equal(locationsBeforeReplay);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should()
            .Be(revisionBeforeReplay);
        Result<WebCaptureBatchResult> other = await b.Capture.SaveBatchAsync(Batch("shared-session"));
        other.IsSuccess.Should().BeTrue(other.ErrorCode);
        other.Value.Items[0].ItemId.Should().NotBe(saved.Value.Items[0].ItemId);
        (await b.Capture.SaveAttachmentAsync(attachment)).ErrorCode.Should().Be(WebCaptureErrorCodes.FileAlreadyOwned);
        (await a.Capture.SaveAttachmentAsync(attachment with { SessionId = "expired-or-unknown" })).ErrorCode.Should()
            .Be(WebCaptureErrorCodes.SessionNotFound);
        ((FixedClock)f.Peer.Session.Services.Clock).UtcNow += TimeSpan.FromMinutes(11);
        (await a.Capture.SaveAttachmentAsync(attachment)).ErrorCode.Should().Be(WebCaptureErrorCodes.SessionNotFound);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        File.Exists(f.Source).Should().BeTrue();
        f.Peer.ScanBodies(f.Token, secondToken);
    }

    [Fact]
    public async Task Local_staged_attachment_repeat_keeps_only_managed_location_and_writes_nothing()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        IWebCaptureService capture = f.Peer.Session.UseCases.Capture;
        Result<WebCaptureBatchResult> saved = await capture.SaveBatchAsync(Batch("local-repeat"));
        saved.IsSuccess.Should().BeTrue(saved.ErrorCode);
        string firstPath = Path.Combine(f.Root, "first-stage.pdf"),
            secondPath = Path.Combine(f.Root, "second-stage.pdf");
        File.Copy(f.Source, firstPath);
        File.Copy(f.Source, secondPath);
        WebCaptureAttachmentRequest request = new("local-repeat", "k1",
            new WebCaptureStagedFile(firstPath, "local.pdf", "application/pdf", new FileInfo(firstPath).Length, ""));
        Result<WebCaptureAttachmentResult> first = await capture.SaveAttachmentAsync(request);
        first.IsSuccess.Should().BeTrue(first.ErrorCode);
        await using SqliteConnection db = f.Peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await db.OpenAsync();
        string[] before =
            (await db.QueryAsync<string>(
                "select path || ':' || status || ':' || last_seen_at from known_file_locations order by path;"))
            .ToArray();
        string managedRoot = f.Managed;
        before.Should().ContainSingle(path => path.StartsWith(managedRoot));
        int documents = await db.ExecuteScalarAsync<int>("select count(*) from document_instances;");
        long revision = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        ((FixedClock)f.Peer.Session.Services.Clock).UtcNow += TimeSpan.FromMinutes(1);
        Result<WebCaptureAttachmentResult> second =
            await capture.SaveAttachmentAsync(request with { File = request.File with { LocalPath = secondPath } });
        second.IsSuccess.Should().BeTrue(second.ErrorCode);
        second.Value.AlreadyPresent.Should().BeTrue();
        second.Value.DocumentInstanceId.Should().Be(first.Value.DocumentInstanceId);
        (await db.ExecuteScalarAsync<int>("select count(*) from document_instances;")).Should().Be(documents);
        (await db.QueryAsync<string>(
                "select path || ':' || status || ':' || last_seen_at from known_file_locations order by path;"))
            .Should()
            .Equal(before);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(revision);
        (await capture.SaveBatchAsync(Batch("local-other"))).IsSuccess.Should().BeTrue();
        long conflictRevision = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        (await capture.SaveAttachmentAsync(request with
        {
            SessionId = "local-other", File = request.File with { LocalPath = secondPath }
        })).ErrorCode.Should().Be(WebCaptureErrorCodes.FileAlreadyOwned);
        (await db.ExecuteScalarAsync<int>("select count(*) from document_instances;")).Should().Be(documents);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(conflictRevision);
        (await db.QueryAsync<string>(
                "select path || ':' || status || ':' || last_seen_at from known_file_locations order by path;"))
            .Should()
            .Equal(before);
        f.Peer.RecordedBodies.Should().BeEmpty("local attachment and capture paths construct no peer transport");
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("missing-location")]
    [InlineData("changed-content")]
    public async Task Local_attachment_nonidentical_or_recovery_observations_are_not_hidden_by_noop_probe(string change)
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        IWebCaptureService capture = f.Peer.Session.UseCases.Capture;
        (await capture.SaveBatchAsync(Batch("local-recovery"))).IsSuccess.Should().BeTrue();
        string firstPath = Path.Combine(f.Root, "first.pdf"), nextPath = Path.Combine(f.Root, "next.pdf");
        File.Copy(f.Source, firstPath);
        File.Copy(f.Source, nextPath);
        WebCaptureAttachmentRequest request = new("local-recovery", "k1",
            new WebCaptureStagedFile(firstPath, "recover.pdf", "application/pdf", new FileInfo(firstPath).Length, ""));
        Result<WebCaptureAttachmentResult> first = await capture.SaveAttachmentAsync(request);
        first.IsSuccess.Should().BeTrue(first.ErrorCode);
        if (change == "moved")
        {
            File.Move(Path.Combine(f.Managed, "recover.pdf"), Path.Combine(f.Root, "moved-away.pdf"));
            request = request with { File = request.File with { FileName = "recovered.pdf" } };
        }
        else if (change == "missing-location")
        {
            await using SqliteConnection write = f.Peer.Session.Services.ConnectionFactory.CreateWriteConnection();
            await write.OpenAsync();
            await write.ExecuteAsync("delete from known_file_locations where path=@Path;",
                new { Path = Path.Combine(f.Managed, "recover.pdf") });
        }
        else
        {
            await File.AppendAllTextAsync(nextPath, "\n% distinct verified content\n");
        }

        long revision = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        Result<WebCaptureAttachmentResult> result =
            await capture.SaveAttachmentAsync(request with { File = request.File with { LocalPath = nextPath } });
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should()
            .BeGreaterThan(revision);
        result.Value.AlreadyPresent.Should().Be(change != "changed-content");
        if (change == "changed-content")
        {
            result.Value.DocumentInstanceId.Should().NotBe(first.Value.DocumentInstanceId);
        }

        await using SqliteConnection read = f.Peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await read.OpenAsync();
        (await read.ExecuteScalarAsync<int>(
            "select count(*) from known_file_locations where path=@Path and status='available';",
            new
            {
                Path = Path.Combine(f.Managed,
                    change == "moved" ? "recovered.pdf" : change == "changed-content" ? "recover-2.pdf" : "recover.pdf")
            })).Should().Be(1);
        f.Peer.RecordedBodies.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Capture_attachment_rejects_oversized_or_invalid_bytes_without_domain_writes(bool oversized)
    {
        await using RemotePdfImportTests.Fixture f =
            await RemotePdfImportTests.Fixture.CreateAsync(oversized ? 100 : PeerPdfUploadProtocol.MaxBytes);
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        (await remote.Capture.SaveBatchAsync(Batch("rejected-upload"))).IsSuccess.Should().BeTrue();
        long revision = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        string source = f.Source;
        if (!oversized)
        {
            source = Path.Combine(f.Root, "invalid.pdf");
            await File.WriteAllTextAsync(source, "not a PDF");
        }

        Result<WebCaptureAttachmentResult> result = await remote.Capture.SaveAttachmentAsync(
            new WebCaptureAttachmentRequest("rejected-upload", "k1",
                new WebCaptureStagedFile(source, "upload.pdf", "application/pdf", new FileInfo(source).Length, "")));
        result.ErrorCode.Should().Be(oversized
            ? UseCases.Import.LibraryImportErrors.TooLarge
            : UseCases.Import.LibraryImportErrors.Unsupported);
        await f.AssertCounts(5, 0, 0);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(revision);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        Directory.GetFiles(f.Managed).Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_attachment_with_zero_pages_is_rejected_even_when_the_peer_committed()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        ZeroPageResponse fault = new(f.Peer.Transport());
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(f.Server.Endpoint!, f.Token),
                () => fault);
        await using RemoteLibrarySession remote = connected.Value;
        (await remote.Capture.SaveBatchAsync(Batch("zero-pages"))).IsSuccess.Should().BeTrue();
        Result<WebCaptureAttachmentResult> result = await remote.Capture.SaveAttachmentAsync(
            new WebCaptureAttachmentRequest("zero-pages", "k1",
                new WebCaptureStagedFile(f.Source, "caller.pdf", "application/pdf", new FileInfo(f.Source).Length,
                    "")));
        result.ErrorCode.Should().Be(SessionErrorCodes.InvalidResponse);
        fault.Uploads.Should().Be(1, "an uncertain result never triggers an automatic retry");
        Directory.GetFiles(f.Staging).Should().BeEmpty();
    }

    [Fact]
    public async Task Revocation_disconnect_bounds_and_local_zero_transport_are_explicit()
    {
        await using RemotePdfImportTests.Fixture f = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        (await remote.Citations.QueryPickerAsync(new string('x', 1025), 1)).ErrorCode.Should().Be("validation_failed");
        (await remote.Citations.PreviewImportAsync(new string('x', 3 * 1024 * 1024))).ErrorCode.Should()
            .Be(WebCaptureErrorCodes.RequestTooLarge);
        f.Server.RevokeCredential(f.Handle);
        (await remote.Citations.SearchAsync("Alpha")).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        await f.Server.StopAsync();
        RemoteLibrarySession fresh = await f.Peer.ConnectAsync();
        await using (fresh)
        {
            await f.Peer.Server.StopAsync();
            (await fresh.Capture.SaveBatchAsync(Batch("disconnected"))).ErrorCode.Should()
                .Be(SessionErrorCodes.Disconnected);
        }

        int transports = 0;
        await using LibraryDeviceRuntime local = new(f.Peer.Request, () =>
        {
            transports++;
            throw new InvalidOperationException();
        });
        LibrarySession session = (LibrarySession)await local.OpenAsync(f.Peer.Request);
        (await session.UseCases.Citations.SearchAsync("Alpha")).IsSuccess.Should().BeTrue();
        (await session.UseCases.Capture.SaveBatchAsync(Batch("local"))).IsSuccess.Should().BeTrue();
        transports.Should().Be(0);
    }

    [Fact]
    public void Interaction_capacity_is_per_credential_and_released_without_eviction()
    {
        CatalogPeerCredentials credentials = new(TimeProvider.System, 60);
        CatalogPeerCredentialGrant first = credentials.Issue(LibraryId.New(), TimeSpan.FromHours(1));
        CatalogPeerCredentialGrant second = credentials.Issue(LibraryId.New(), TimeSpan.FromHours(1));
        CatalogPeerCredentials.Grant a = credentials.Authenticate(first.TakeSecret()!)!;
        CatalogPeerCredentials.Grant b = credentials.Authenticate(second.TakeSecret()!)!;
        credentials.AdmitInteraction(a).Should().BeTrue();
        credentials.AdmitInteraction(a).Should().BeTrue();
        credentials.AdmitInteraction(a).Should().BeFalse();
        credentials.AdmitInteraction(b).Should().BeTrue();
        credentials.EndInteraction(a);
        credentials.AdmitInteraction(a).Should().BeTrue();
        credentials.EndInteraction(a);
        credentials.EndInteraction(a);
        credentials.EndInteraction(b);
    }

    private static WebCaptureBatch Batch(string id,
        WebCaptureItemFormat format = WebCaptureItemFormat.ZoteroConnectorItem)
    {
        string json = format == WebCaptureItemFormat.ZoteroConnectorItem
            ? """{"id":"k1","itemType":"book","title":"Captured over peer","ISBN":"9780000000002"}"""
            : """{"key":"k1","version":1,"itemType":"book","title":"Captured over peer","ISBN":"9780000000002"}""";
        using JsonDocument document = JsonDocument.Parse(json);
        return new WebCaptureBatch("remote-test", format, id, null, [document.RootElement.Clone()]);
    }

    private static async Task<string> Rpc(RemotePdfImportTests.Fixture f, string operation, object payload)
    {
        using HttpClient http = new(f.Peer.Transport());
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", f.Token);
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            f.Server.Endpoint + PeerInteractionProtocol.CapturePath,
            new PeerInteractionRequest((await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId,
                operation,
                JsonSerializer.SerializeToElement(payload, CatalogPeerProtocol.Json)), CatalogPeerProtocol.Json);
        return await response.Content.ReadAsStringAsync();
    }

    private sealed class ZeroPageResponse(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal int Uploads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath == PeerPdfUploadProtocol.Path && response.IsSuccessStatusCode)
            {
                Uploads++;
                JsonNode body =
                    JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))!;
                body["value"]!["pageCount"] = 0;
                body["value"]!["alreadyPresent"] = false;
                response.Content.Dispose();
                response.Content =
                    new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            }

            return response;
        }
    }

    private sealed class Selection(CollectionId? selected) : IWebCaptureTargetProvider
    {
        internal int Reads { get; private set; }

        public Task<CollectionId?> GetSelectedCollectionAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(selected);
        }
    }

    private sealed class Desktop(ItemId item) : ICitationDesktopBridge
    {
        public bool IsInteractiveAvailable => true;
        internal int Picks { get; private set; }
        internal bool PeerSearchWorked { get; private set; }

        public async Task<CitationPickBridgeResult> PickCitationsAsync(ICitationUseCases citations,
            CancellationToken cancellationToken)
        {
            Picks++;
            PeerSearchWorked =
                (await citations.QueryPickerAsync("Picked on local desktop", 10, cancellationToken)).Value.Any(row =>
                    row.ItemId == item);
            return new CitationPickBridgeResult(CitationPickOutcome.Confirmed, [new CitationBridgePickEntry(item)]);
        }

        public Task<IReadOnlyList<ItemId>> GetSelectedItemIdsAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ItemId>>([item]);
        }

        public Task SetClipboardTextAsync(string text, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task SelectItemsAsync(IReadOnlyList<ItemId> itemIds, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task MinimizeMainWindowAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task ActivateMainWindowAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}
