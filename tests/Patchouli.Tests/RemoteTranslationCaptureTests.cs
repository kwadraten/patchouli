using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Host.TranslationServer;
using Patchouli.Remote;
using Patchouli.Tests.Capture;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;

namespace Patchouli.Tests;

public sealed class RemoteTranslationCaptureTests
{
    private const string Book =
        """[{"key":"BOOKKEY1","version":0,"itemType":"book","title":"Peer translated book","ISBN":"9780000000002"}]""";

    private const string WebChoices =
        """{"url":"https://example.org/canonical","session":"private-upstream-session","items":{"a":"Alpha","b":"Beta"}}""";

    private const string SearchChoices =
        """{"9780000000002":{"itemType":"book","title":"Book","description":"Choice"}}""";

    [Fact]
    public async Task Web_receipt_select_imports_on_peer_and_retains_initial_local_target()
    {
        await using FakeTranslationServer upstream =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, WebChoices),
                new TranslationReply(200, Book));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        Selection target = new() { Value = peer.Group };
        Result<RemoteLibrarySession> connection = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token), peer.Transport,
            captureTargets: target);
        await using RemoteLibrarySession remote = connection.Value;
        peer.Session.UseCases.Capabilities.DocumentExport.Should().BeTrue();
        remote.Capabilities.Should().Be(new LibrarySessionCapabilities(
                true, true, true, true,
                true, true, true, true,
                true, false, true, true, true) with
            {
                OcrQueue = true, OcrPresets = true, DocumentMedia = true, Search = true
            });
        remote.Capabilities.TranslationInvocation.Should().BeTrue();
        remote.Capabilities.DocumentExport.Should().BeFalse("document export has no remote transport");
        remote.Capabilities.PageContent.Should()
            .BeTrue("CP14 delivers the negotiated manual page lifecycle, not native export");
        Result<TranslationCaptureResult> offered = await remote.Translation.CaptureWebAsync("https://example.org/list");
        offered.IsSuccess.Should().BeTrue(offered.ErrorCode);
        TranslationSelection receipt = offered.Value.Selection!;
        receipt.Id.Should().HaveLength(100).And.StartWith("t1.");
        ScanReceipt(receipt.Id, upstream.BaseUrl, peer.Token);
        target.Value = null;
        Result<TranslationCaptureResult> imported = await remote.Translation.SelectWebAsync(receipt.Id, ["b"]);
        imported.IsSuccess.Should().BeTrue(imported.ErrorCode);
        imported.Value.Imported!.Target.CollectionId.Should().Be(peer.Group);
        ItemId item = imported.Value.Imported.Items.Single().ItemId;
        (await peer.Session.Services.Collections.GetCollectionItemIdsAsync(peer.Group)).Value.Should().Contain(item);
        (await peer.Session.Services.Items.GetItemAsync(item)).Value.Title.Should().Be("Peer translated book");
        target.Reads.Should().Be(1, "select uses the target stored with the receipt, not current UI selection");
        using JsonDocument posted = JsonDocument.Parse(upstream.Requests.Last().Body);
        posted.RootElement.GetProperty("session").GetString().Should().Be("private-upstream-session");
        (await remote.Translation.SelectWebAsync(receipt.Id, ["b"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        upstream.Requests.Should().HaveCount(2);
        peer.ScanBodies(peer.Token, upstream.BaseUrl, "private-upstream-session");
    }

    [Fact]
    public async Task Search_identifier_and_search_selection_use_peer_external_server()
    {
        await using FakeTranslationServer upstream = await FakeTranslationServer.StartAsync(
            new TranslationReply(200, Book), new TranslationReply(300, SearchChoices), new TranslationReply(200, Book));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        (await remote.Translation.SearchAsync("9780000000002")).IsSuccess.Should().BeTrue();
        Result<TranslationCaptureResult> offered = await remote.Translation.SearchAsync("find book");
        offered.IsSuccess.Should().BeTrue(offered.ErrorCode);
        Result<TranslationCaptureResult> result =
            await remote.Translation.SelectSearchAsync(offered.Value.Selection!.Id, "9780000000002");
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        upstream.Requests.Select(request => (request.Path, request.Body)).Should().Equal(
            ("/search", "9780000000002"), ("/search", "find book"), ("/search", "9780000000002"));
        peer.ScanBodies(peer.Token, upstream.BaseUrl);
    }

    [Fact]
    public async Task Receipts_are_credential_bound_tamper_resistant_and_expire_on_existing_clock()
    {
        await using FakeTranslationServer upstream = await FakeTranslationServer.StartAsync(
            new TranslationReply(300, WebChoices), new TranslationReply(300, WebChoices),
            new TranslationReply(200, Book), new TranslationReply(200, Book), new TranslationReply(300, WebChoices));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession owner = await peer.ConnectAsync();
        string otherToken = (await peer.Server.IssueCredentialAsync(TimeSpan.FromHours(1))).TakeSecret()!;
        Result<RemoteLibrarySession> otherConnection =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, otherToken), peer.Transport);
        await using RemoteLibrarySession other = otherConnection.Value;
        TranslationSelection receipt =
            (await owner.Translation.CaptureWebAsync("https://example.org/list")).Value.Selection!;
        (await other.Translation.SelectWebAsync(receipt.Id, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        string tampered = receipt.Id[..^1] + (receipt.Id[^1] == 'a' ? 'b' : 'a');
        (await owner.Translation.SelectWebAsync(tampered, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        TranslationSelection unrelated =
            (await owner.Translation.CaptureWebAsync("https://example.org/other")).Value.Selection!;
        string[] originalParts = receipt.Id.Split('.'), otherParts = unrelated.Id.Split('.');
        Guid.TryParseExact(otherParts[1], "N", out _).Should().BeTrue();
        string alteredPayload = "t1." + otherParts[1] + "." + originalParts[2];
        (await owner.Translation.SelectWebAsync(alteredPayload, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        upstream.Requests.Should().HaveCount(2,
            "a different well-formed LIVE id under the old MAC must fail verification, not consume its lookup");
        (await owner.Translation.SelectWebAsync(unrelated.Id, ["a"])).IsSuccess.Should().BeTrue();
        (await owner.Translation.SelectWebAsync(receipt.Id, ["a"])).IsSuccess.Should()
            .BeTrue("another credential must not consume the owner receipt");
        TranslationSelection expired =
            (await owner.Translation.CaptureWebAsync("https://example.org/list")).Value.Selection!;
        ((FixedClock)peer.Session.Services.Clock).UtcNow += TimeSpan.FromSeconds(60);
        (await owner.Translation.SelectWebAsync(expired.Id, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        upstream.Requests.Should().HaveCount(5);
        peer.ScanBodies(peer.Token, otherToken, upstream.BaseUrl, "private-upstream-session");
    }

    [Fact]
    public async Task Deleted_target_between_web_and_select_fails_before_network_without_root_fallback()
    {
        await using FakeTranslationServer upstream =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, WebChoices),
                new TranslationReply(300, WebChoices), new TranslationReply(200, Book));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        LibraryId id = remote.Identity.LibraryId;
        Result<TranslationCaptureResult> offered = await remote.Translation.CaptureWebAsync("https://example.org/list",
            target: new WebCaptureTargetSelection(id, peer.Group));
        offered.IsSuccess.Should().BeTrue(offered.ErrorCode);
        Result<TranslationCaptureResult> unrelated =
            await remote.Translation.CaptureWebAsync("https://example.org/root",
                target: new WebCaptureTargetSelection(id));
        unrelated.IsSuccess.Should().BeTrue(unrelated.ErrorCode);
        (await peer.Session.Services.Collections.DissolveCollectionAsync(peer.Group)).IsSuccess.Should().BeTrue();
        (await remote.Translation.SelectWebAsync(offered.Value.Selection!.Id, ["a"])).ErrorCode.Should()
            .Be(WebCaptureErrorCodes.TargetNotFound);
        upstream.Requests.Should().HaveCount(2);
        (await peer.Session.UseCases.Citations.SearchAsync("Peer translated book")).Value.Should()
            .BeEmpty("the deleted collection never falls back to root");
        Result<TranslationCaptureResult> imported =
            await remote.Translation.SelectWebAsync(unrelated.Value.Selection!.Id, ["a"]);
        imported.IsSuccess.Should().BeTrue(imported.ErrorCode);
        imported.Value.Imported!.Target.CollectionId.Should().BeNull();
        upstream.Requests.Should()
            .HaveCount(3, "failure on the deleted target cannot consume an unrelated root receipt");
    }

    [Fact]
    public async Task Selection_is_consumed_before_failed_network_attempt_and_never_rearmed()
    {
        await using FakeTranslationServer upstream =
            await FakeTranslationServer.StartAsync(new TranslationReply(300, WebChoices),
                new TranslationReply(500, "C:\\private\\secret"));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        TranslationSelection receipt =
            (await remote.Translation.CaptureWebAsync("https://example.org/list")).Value.Selection!;
        (await remote.Translation.SelectWebAsync(receipt.Id, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.HttpFailure);
        (await remote.Translation.SelectWebAsync(receipt.Id, ["a"])).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionExpired);
        upstream.Requests.Should().HaveCount(2);
        (await peer.Session.UseCases.Citations.SearchAsync("Peer translated book")).Value.Should().BeEmpty();
        peer.ScanBodies(peer.Token, upstream.BaseUrl, "C:\\private\\secret");
    }

    [Fact]
    public async Task Revocation_during_selection_cancels_peer_call_and_session_close_drains_it()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using FakeTranslationServer upstream = await FakeTranslationServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            if (context.Request.ContentType?.StartsWith("text/plain", StringComparison.Ordinal) == true)
            {
                context.Response.StatusCode = 300;
                await context.Response.WriteAsync(WebChoices);
            }
            else
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
            }
        });
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        TranslationSelection receipt =
            (await remote.Translation.CaptureWebAsync("https://example.org/list")).Value.Selection!;
        Task<Result<TranslationCaptureResult>> selecting = remote.Translation.SelectWebAsync(receipt.Id, ["a"]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        peer.Server.RevokeCredential(peer.Handle);
        (await selecting.WaitAsync(TimeSpan.FromSeconds(10))).ErrorCode.Should()
            .Be(SessionErrorCodes.AuthenticationFailed);
        (await remote.Translation.SelectWebAsync(receipt.Id, ["a"])).ErrorCode.Should()
            .Be(SessionErrorCodes.AuthenticationFailed);
        await peer.Runtime.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        upstream.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("http://user:password@127.0.0.1:1969", false)]
    [InlineData("http://remote.example:1969", false)]
    [InlineData("https://remote.example", false)]
    public async Task Missing_or_invalid_peer_configuration_advertises_false_and_fails_explicitly(string? endpoint,
        bool optIn)
    {
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: endpoint is null ? null : new TranslationServerOptions(endpoint, optIn));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.TranslationInvocation.Should().BeFalse();
        (await remote.Translation.CaptureWebAsync("https://example.org/book")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.InvalidConfiguration);
    }

    [Fact]
    public async Task Input_bounds_and_selection_capacity_are_explicit_without_writes()
    {
        await using FakeTranslationServer upstream = await FakeTranslationServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = 300;
            await context.Response.WriteAsync(WebChoices);
        });
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(rate: 240,
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        (await remote.Translation.SearchAsync(new string('x', TranslationServerClient.MaxInputLength + 1))).ErrorCode
            .Should().Be(TranslationCaptureErrorCodes.InvalidInput);
        upstream.Requests.Should().BeEmpty();
        for (int index = 0; index < TranslationServerClient.MaxSelections; index++)
        {
            (await remote.Translation.CaptureWebAsync("https://example.org/list")).IsSuccess.Should().BeTrue();
        }

        (await remote.Translation.CaptureWebAsync("https://example.org/list")).ErrorCode.Should()
            .Be(TranslationCaptureErrorCodes.SelectionCapacity);
        ((FixedClock)peer.Session.Services.Clock).UtcNow += TimeSpan.FromSeconds(60);
        (await remote.Translation.CaptureWebAsync("https://example.org/list")).IsSuccess.Should()
            .BeTrue("expired receipts are pruned on access");
        (await peer.Session.UseCases.Citations.SearchAsync("Peer translated book")).Value.Should().BeEmpty();
    }

    [Fact]
    public async Task
        Local_translation_uses_same_service_and_constructs_no_peer_transport_and_configuration_roundtrips_locally()
    {
        await using FakeTranslationServer upstream =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, Book));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        PatchouliAppSettings settings = (PatchouliAppSettings)peer.Request.Settings!;
        settings.Save(peer.Request.SettingsPath!).IsSuccess.Should().BeTrue();
        PatchouliAppSettings.Load(peer.Request.SettingsPath!).TranslationServer.Should().Be(settings.TranslationServer);
        int transports = 0;
        await using LibraryDeviceRuntime device = new(peer.Request, () =>
        {
            transports++;
            throw new InvalidOperationException();
        });
        LibrarySession local = (LibrarySession)await device.OpenAsync(peer.Request);
        Result<TranslationCaptureResult> result =
            await local.UseCases.Translation.CaptureWebAsync("https://example.org/book");
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        transports.Should().Be(0);
        peer.RecordedBodies.Should().BeEmpty();
    }

    [Fact]
    public async Task Peer_without_translation_group_keeps_false_and_returns_capability_error_without_fallback()
    {
        await using FakeTranslationServer upstream =
            await FakeTranslationServer.StartAsync(new TranslationReply(200, Book));
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        RemoteCatalogSessionTests.CapabilitySource source = new(peer.Runtime,
            peer.Session.UseCases.Capabilities with { TranslationInvocation = false });
        await using CatalogPeerHost host = new(source, (_, _, _) => { });
        await host.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        string credential = (await host.IssueCredentialAsync(TimeSpan.FromHours(1))).TakeSecret()!;
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(host.Endpoint!, credential));
        await using RemoteLibrarySession remote = connected.Value;
        remote.Capabilities.TranslationInvocation.Should().BeFalse();
        (await remote.Translation.CaptureWebAsync("https://example.org/book")).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Concurrent_translation_requests_are_not_rejected_by_peer_rate_limit()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously),
            release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        await using FakeTranslationServer upstream = await FakeTranslationServer.StartAsync(async context =>
        {
            if (Interlocked.Increment(ref requests) == 3)
            {
                entered.TrySetResult();
            }

            await release.Task.WaitAsync(context.RequestAborted);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(Book);
        });
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        Task<Result<TranslationCaptureResult>> first = remote.Translation.SearchAsync("first");
        Task<Result<TranslationCaptureResult>> second = remote.Translation.SearchAsync("second");
        Task<Result<TranslationCaptureResult>> third = remote.Translation.SearchAsync("third");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
        }

        (await first).IsSuccess.Should().BeTrue();
        (await second).IsSuccess.Should().BeTrue();
        (await third).IsSuccess.Should().BeTrue();
        upstream.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task Local_session_close_waits_for_admitted_translation_then_disposes_admission()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using FakeTranslationServer upstream = await FakeTranslationServer.StartAsync(async context =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
        });
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions(upstream.BaseUrl));
        using CancellationTokenSource cancellation = new();
        Task<Result<TranslationCaptureResult>> operation =
            peer.Session.UseCases.Translation.SearchAsync("inflight", cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task close = peer.Runtime.CloseAsync();
        close.IsCompleted.Should().BeFalse();
        cancellation.Cancel();
        Func<Task> cancelled = async () => await operation;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        await close.WaitAsync(TimeSpan.FromSeconds(10));
        (await peer.Session.UseCases.Translation.SearchAsync("after-close")).ErrorCode.Should()
            .Be(SessionErrorCodes.Unavailable);
        upstream.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task Explicit_https_nonloopback_opt_in_advertises_valid_configuration_without_contacting_it()
    {
        await using RemoteCatalogSessionTests.Peer peer =
            await RemoteCatalogSessionTests.Peer.CreateAsync(
                translation: new TranslationServerOptions("https://example.invalid", true));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.TranslationInvocation.Should().BeTrue();
    }

    private static void ScanReceipt(string receipt, params string[] forbidden)
    {
        foreach (string value in forbidden)
        {
            receipt.Should().NotContain(value);
        }

        receipt.Should().NotContain("private-upstream-session").And.NotContain(":").And.NotContain("/").And
            .NotContain("\\");
    }

    private sealed class Selection : IWebCaptureTargetProvider
    {
        internal CollectionId? Value { get; set; }
        internal int Reads { get; private set; }

        public Task<CollectionId?> GetSelectedCollectionAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(Value);
        }
    }
}
