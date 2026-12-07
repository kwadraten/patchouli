using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Host.UseCases;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Tests;

public sealed class RemoteCatalogSessionTests
{
    [Fact]
    public async Task
        Real_peer_and_remote_share_identity_pages_watermarks_and_filter_semantics_without_revision_writes()
    {
        await using Peer peer = await Peer.CreateAsync();
        long before = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.UseCases.Kind.Should().Be(LibrarySessionKind.Remote);
        typeof(ILibrarySessionHandle).IsAssignableFrom(typeof(LibrarySession)).Should().BeTrue();
        typeof(RemoteLibrarySession).Assembly.GetReferencedAssemblies()
            .Where(assembly => assembly.Name!.StartsWith("Patchouli.", StringComparison.Ordinal))
            .Select(assembly => assembly.Name).Should().BeEquivalentTo("Patchouli.Core", "Patchouli.UseCases");
        remote.ConnectionGeneration.Should().BeGreaterThan(0);
        peer.Session.UseCases.Capabilities.DocumentExport.Should().BeTrue();
        remote.Capabilities.Should().Be(peer.Session.UseCases.Capabilities with
        {
            DocumentExport = false, DocumentMapRead = false, TranslationRead = false, StyleRead = false,
            LibraryAggregateRead = false, LegacyBibRead = false, Snapshot = false
        });
        remote.Capabilities.Should()
            .Be(new LibrarySessionCapabilities(true, true, true, true, true, true, false, true, true, false, true,
                    true, true) with
                {
                    OcrQueue = true, OcrPresets = true, DocumentMedia = true, Search = true
                });
        Result<LibraryCatalogIdentity> identity = await remote.Catalog.GetIdentityAsync();
        identity.Value.Should().Be((await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value);
        LibraryItemCursor? cursor = null;
        List<ItemId> seen = [];
        do
        {
            LibraryCatalogBrowseRequest request = new(2, cursor);
            Result<LibraryCatalogPage> expected = await peer.Session.UseCases.Catalog.BrowseItemsAsync(request);
            Result<LibraryCatalogPage> actual = await remote.Catalog.BrowseItemsAsync(request);
            actual.IsSuccess.Should().BeTrue(actual.ErrorCode);
            JsonSerializer.Serialize(actual.Value, CatalogPeerProtocol.Json).Should()
                .Be(JsonSerializer.Serialize(expected.Value, CatalogPeerProtocol.Json));
            seen.AddRange(actual.Value.Items.Select(item => item.ItemId));
            cursor = actual.Value.HasMore ? actual.Value.NextCursor : null;
        } while (cursor is not null);

        seen.Should().HaveCount(4).And.OnlyHaveUniqueItems();
        LibraryCatalogBrowseRequest[] filters =
        [
            new(5, RequiredTags: ["red"]), new(5, RequiredTags: ["red", "blue"]),
            new(5, RequiredCollection: peer.Group), new(5, UntaggedOnly: true),
            new(5, Search: new BibliographicItemSearch("Gamma", [])),
            new(5, Search: new BibliographicItemSearch(null, [new BibliographicSearchFilter("item_type", "book")]))
        ];
        foreach (LibraryCatalogBrowseRequest request in filters)
        {
            Result<LibraryCatalogPage> local = await peer.Session.UseCases.Catalog.BrowseItemsAsync(request);
            Result<LibraryCatalogPage> page = await remote.Catalog.BrowseItemsAsync(request);
            page.IsSuccess.Should().BeTrue(page.ErrorCode);
            JsonSerializer.Serialize(page.Value, CatalogPeerProtocol.Json).Should()
                .Be(JsonSerializer.Serialize(local.Value, CatalogPeerProtocol.Json));
            page.Value.Watermark.LibraryRevision.Should().Be(before);
        }

        (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(before);
        (await remote.Citations.SearchAsync("anything")).IsSuccess.Should().BeTrue();
        (await remote.Capture.GetCurrentTargetAsync()).Value.LibraryId.Should().Be(identity.Value.LibraryId);
        remote.Capabilities.TranslationInvocation.Should().BeFalse();
        peer.ScanBodies();
    }

    [Fact]
    public async Task Host_advertises_only_transport_delivered_capabilities_and_remote_keeps_other_bit_drift()
    {
        await using Peer peer = await Peer.CreateAsync();
        LibrarySessionCapabilities live = peer.Session.UseCases.Capabilities;
        live.FileImport.Should().BeTrue();
        live.DocumentExport.Should().BeTrue();
        LibrarySessionCapabilities flipped = live with
        {
            FileImport = false, DocumentExport = false, DocumentMapRead = false, TranslationRead = false,
            StyleRead = false, LibraryAggregateRead = false, LegacyBibRead = false, Snapshot = false, OcrQueue = false,
            OcrPresets = false
        };
        CapabilitySource source = new(peer.Runtime, flipped);
        await using CatalogPeerHost host = new(source, (_, _, _) => { });
        await host.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await host.IssueCredentialAsync(TimeSpan.FromHours(1));
        string token = grant.TakeSecret()!;
        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        CatalogPeerSession descriptor =
            (await http.GetFromJsonAsync<CatalogPeerReply<CatalogPeerSession>>(
                host.Endpoint + CatalogPeerProtocol.SessionPath, CatalogPeerProtocol.Json))!.Value!;
        descriptor.Capabilities.Should().Be(flipped).And.NotBe(live);
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(host.Endpoint!, token));
        connected.IsSuccess.Should().BeTrue(connected.ErrorCode);
        await using RemoteLibrarySession remote = connected.Value;
        remote.Capabilities.Should().Be(flipped);
        remote.Capabilities.FileImport.Should().BeFalse();
        (await remote.Catalog.GetIdentityAsync()).IsSuccess.Should().BeTrue();
        remote.Capabilities.Should().Be(flipped);
        LibraryWatermark watermark = new(remote.Identity.LibraryId, remote.Identity.LibraryRevision);
        JsonSerializer.Serialize(watermark, CatalogPeerProtocol.Json).Should().Be(JsonSerializer.Serialize(
                new { watermark.LibraryId, watermark.LibraryRevision }, CatalogPeerProtocol.Json),
            "the deleted alias had these exact two ordered wire fields");
    }

    [Fact]
    public async Task Descriptor_still_rejects_missing_required_catalog()
    {
        await using Peer peer = await Peer.CreateAsync();
        LibrarySessionCapabilities capabilities = peer.Session.UseCases.Capabilities with { Catalog = false };
        LibraryCatalogIdentity identity = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value;
        StubHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(
                new CatalogPeerReply<CatalogPeerSession>(
                    new CatalogPeerSession(CatalogPeerProtocol.Version, identity, capabilities), null),
                options: CatalogPeerProtocol.Json)
        }));
        Result<RemoteLibrarySession> result =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile("http://127.0.0.1:12345", "test-token"), () => handler);
        result.ErrorCode.Should().Be(SessionErrorCodes.InvalidResponse);
    }

    [Fact]
    public async Task Peer_no_session_window_is_explicitly_unavailable()
    {
        await using Peer peer = await Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        await peer.Runtime.CloseAsync();
        (await remote.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1))).IsSuccess.Should().BeFalse();
        peer.ScanBodies();
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("http://user:secret@127.0.0.1:123")]
    [InlineData("http://127.0.0.1:123/?token=secret")]
    [InlineData("https://127.0.0.1:123")]
    public async Task Invalid_profiles_are_rejected_before_constructing_a_transport(string endpoint)
    {
        int constructed = 0;
        Result<RemoteLibrarySession> result = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(endpoint, "credential-secret"), () =>
            {
                constructed++;
                throw new InvalidOperationException("Transport must not be constructed.");
            });
        result.ErrorCode.Should().Be(CatalogPeerProtocol.InvalidRequest);
        result.ErrorMessage.Should().NotContain("secret");
        constructed.Should().Be(0);
        new RemoteLibraryConnectionProfile(endpoint, "credential-secret").ToString().Should().NotContain("secret");
    }

    [Fact]
    public async Task Peer_revalidates_auth_scope_forged_binding_and_page_limits_without_leaking_details()
    {
        await using Peer peer = await Peer.CreateAsync();
        (await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath, credential: "wrong")).Status.Should()
            .Be(401);
        peer.Session.Services.StartupSettings.Mcp.Token.Should().Be("independent-mcp-device-token");
        (await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath,
            credential: peer.Session.Services.StartupSettings.Mcp.Token!)).Status.Should().Be(401,
            "the local MCP token is not a scoped peer credential");
        LibraryCatalogIdentity identity = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value;
        foreach (int limit in new[] { 0, -1, CatalogLimits.MaxPageSize + 1 })
        {
            Wire reply = await peer.SendAsync(HttpMethod.Post, CatalogPeerProtocol.BrowsePath,
                new CatalogPeerBrowse(identity.LibraryId, new LibraryCatalogBrowseRequest(limit)));
            reply.Status.Should().Be(400);
            reply.Body.Should().Contain(CatalogPeerProtocol.InvalidRequest);
        }

        (await peer.SendAsync(HttpMethod.Post, CatalogPeerProtocol.BrowsePath,
            new CatalogPeerBrowse(LibraryId.New(), new LibraryCatalogBrowseRequest(1)))).Status.Should().Be(401);
        (await peer.SendRawAsync(CatalogPeerProtocol.BrowsePath, "{invalid json")).Status.Should().Be(400);
        (await peer.SendRawAsync(CatalogPeerProtocol.BrowsePath,
            new string('x', CatalogPeerProtocol.MaxRequestBytes + 1))).Status.Should().Be(413);
        (await peer.SendAsync(HttpMethod.Get, "/peer/catalog/v1/unsupported")).Status.Should().Be(404);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        peer.Server.RevokeCredential(peer.Handle);
        (await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1))).ErrorCode.Should()
            .Be(SessionErrorCodes.AuthenticationFailed);
        (await remote.Citations.SearchAsync("x")).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Expired_credentials_and_peer_restart_are_explicit_auth_failures()
    {
        TestTime clock = new();
        await using Peer peer = await Peer.CreateAsync(clock);
        string shortToken = (await peer.Server.IssueCredentialAsync(TimeSpan.FromSeconds(1))).TakeSecret()!;
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, shortToken), peer.Transport);
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession shortSession = connected.Value;
        clock.Advance(TimeSpan.FromSeconds(2));
        (await shortSession.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        await using RemoteLibrarySession old = await peer.ConnectAsync();
        int port = new Uri(peer.Server.Endpoint!).Port;
        await peer.Server.StopAsync();
        await peer.Server.StartAsync(port);
        (await old.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1))).ErrorCode.Should()
            .Be(SessionErrorCodes.AuthenticationFailed);
        (await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            peer.Transport)).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        peer.ScanBodies(shortToken);
    }

    [Fact]
    public async Task Credential_is_bound_to_library_even_when_peer_switches_to_another_local_session()
    {
        await using Peer peer = await Peer.CreateAsync();
        await using TemporarySqliteDatabase other = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        LibrarySessionOpenRequest otherRequest = peer.Request with { DatabasePath = other.Path };
        LibrarySession incoming = (LibrarySession)await peer.Runtime.OpenAsync(otherRequest);
        (await incoming.Services.Library.CreateLibraryAsync("Different Library")).IsSuccess.Should().BeTrue();
        (await remote.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Peer_allows_rapid_burst_requests_and_transport_disconnect_is_not_empty_success()
    {
        await using Peer peer = await Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        List<Task<Result<LibraryCatalogPage>>> burstTasks = new(20);
        for (int index = 0; index < 20; index++)
        {
            burstTasks.Add(remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1)));
        }

        Result<LibraryCatalogPage>[] burst = await Task.WhenAll(burstTasks);
        burst.Should().OnlyContain(result => result.IsSuccess);
        long connection = remote.ConnectionGeneration;
        await peer.Server.StopAsync();
        (await remote.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.Disconnected);
        remote.ConnectionGeneration.Should().BeGreaterThan(connection);
        peer.ScanBodies();
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("invalid-json")]
    [InlineData("oversize")]
    [InlineData("timeout")]
    public async Task Client_bounds_timeout_invalid_responses_and_does_not_follow_redirect_or_retry(string mode)
    {
        int calls = 0;
        StubHandler transport = new(async (request, ct) =>
        {
            calls++;
            if (mode == "timeout")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            if (mode == "redirect")
            {
                return new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("http://127.0.0.1:1/forbidden") } };
            }

            string content = mode == "oversize"
                ? new string('a', CatalogPeerProtocol.MaxResponseBytes + 1)
                : "not-json";
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        });
        Result<RemoteLibrarySession> result = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile("http://127.0.0.1:12345", "token"), () => transport,
            TimeSpan.FromMilliseconds(100));
        result.ErrorCode.Should().Be(mode == "timeout" ? SessionErrorCodes.Timeout : SessionErrorCodes.InvalidResponse);
        result.ErrorMessage.Should().NotContain("not-json").And.NotContain("forbidden");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task Default_client_does_not_follow_a_real_loopback_redirect()
    {
        using TcpListener redirect = new(IPAddress.Loopback, 0);
        redirect.Start();
        int port = ((IPEndPoint)redirect.LocalEndpoint).Port;
        TcpListener listener = redirect;
        Task serve = Task.Run(async () =>
        {
            using TcpClient connection = await listener.AcceptTcpClientAsync();
            await using NetworkStream stream = connection.GetStream();
            using StreamReader reader = new(stream, Encoding.ASCII, false, 1024, true);
            string? line;
            do
            {
                line = await reader.ReadLineAsync();
            } while (line is { Length: > 0 });

            byte[] reply = Encoding.ASCII.GetBytes(
                "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:1/should-not-follow\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(reply);
        });
        Result<RemoteLibrarySession> result =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile($"http://127.0.0.1:{port}", "token"));
        result.ErrorCode.Should().Be(SessionErrorCodes.InvalidResponse,
            "following the redirect would instead produce a connection failure");
        await serve.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Local_remote_local_switch_preserves_listener_instances_and_drains_remote_work()
    {
        await using Peer peer = await Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        LibrarySessionOpenRequest request = new(database.Path, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(settings.Path), settings.Path);
        int constructed = 0;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<HttpMessageHandler> peerTransport = peer.Transport;
        Func<HttpMessageHandler> transport = () =>
        {
            constructed++;
            return new GateHandler(peerTransport(), entered, release);
        };
        await using LibraryDeviceRuntime runtime = new(request, transport);
        LibrarySession local = (LibrarySession)await runtime.OpenAsync(request);
        (await local.Services.Library.CreateLibraryAsync("Local path")).IsSuccess.Should().BeTrue();
        long localRevision = (await local.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        (await local.UseCases.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1))).IsSuccess.Should().BeTrue();
        constructed.Should().Be(0, "local composition never constructs an HTTP transport");
        await runtime.CitationInterop.StartAsync(
            new CitationInteropAppSettings(true, RuntimeHostCoordinator.ReserveEphemeralLoopbackPort())
                { ZoteroConnectorEnabled = true });
        await runtime.Mcp.StartAsync(local.Services.StartupSettings.Mcp with
        {
            Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort(),
            ToolOverrides =
            [
                .. local.Services.StartupSettings.Mcp.ToolOverrides.Where(tool => tool.ToolName != "patchouli.add"),
                new McpToolOverride("patchouli.add", true)
            ]
        });
        McpHttpServer? server = runtime.Mcp.Server;
        string endpoint = runtime.Mcp.Endpoint;
        int citationPort = new Uri(runtime.CitationInterop.Endpoint!).Port;
        int transitions = 0;
        runtime.Mcp.StatusChanged += (_, _) => Interlocked.Increment(ref transitions);
        runtime.CitationInterop.StatusChanged += (_, _) => Interlocked.Increment(ref transitions);
        ILibrarySessionHandle remote =
            (ILibrarySessionHandle)await runtime.OpenRemoteAsync(
                new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
        constructed.Should().Be(1);
        remote.UseCases.Kind.Should().Be(LibrarySessionKind.Remote);
        remote.UseCases.Capabilities.Should()
            .Be(new LibrarySessionCapabilities(true, true, true, true, true, true, false, true, true, false, true,
                    true, true) with
                {
                    OcrQueue = true, OcrPresets = true, DocumentMedia = true, Search = true
                });
        (await remote.UseCases.Citations.SearchAsync("Alpha")).IsSuccess.Should().BeTrue();
        (await remote.UseCases.Capture.GetCurrentTargetAsync()).Value.LibraryId.Should().Be(
            (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId);
        (await runtime.LocateAsync([ItemId.New()])).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        using HttpClient http = new(new SocketsHttpHandler { UseProxy = false });
        using HttpResponseMessage cayw =
            await http.GetAsync($"http://127.0.0.1:{citationPort}/better-bibtex/cayw?probe=1");
        cayw.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        using HttpRequestMessage pingRequest = new(HttpMethod.Post, $"http://127.0.0.1:{citationPort}/connector/ping")
            { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        pingRequest.Headers.Add("X-Zotero-Connector-API-Version", "3");
        using HttpResponseMessage ping = await http.SendAsync(pingRequest);
        ping.StatusCode.Should().Be(HttpStatusCode.OK, "CP8 delivers Connector capture for a remote Library");
        using HttpResponseMessage mcp =
            await http.PostAsJsonAsync(endpoint, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        mcp.StatusCode.Should()
            .Be(HttpStatusCode.OK, "CP9b delivers remote MCP item find and add without a local graph");
        remote.UseCases.Capabilities.ItemWrite.Should().BeTrue();
        LibraryDataDelivery.ItemWrite(remote.UseCases).Should()
            .BeTrue("CP13 earned this capability through the authenticated descriptor, not a synthetic record");
        using JsonDocument remoteTools = JsonDocument.Parse(await mcp.Content.ReadAsStringAsync());
        remoteTools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).Should()
            .Equal("patchouli.find", "patchouli.fetch", "patchouli.put", "patchouli.add");
        ILibraryRequestLease lease = runtime.TryAcquire()!;
        Task<Result<LibraryCatalogPage>> browse =
            lease.UseCases.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<object> switching = runtime.OpenAsync(request);
        try
        {
            lease.IsCurrent.Should().BeFalse();
            runtime.TryAcquire().Should().BeNull();
            switching.IsCompleted.Should().BeFalse();
            using HttpResponseMessage unavailable =
                await http.GetAsync($"http://127.0.0.1:{citationPort}/better-bibtex/cayw?probe=1");
            unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await unavailable.Content.ReadAsStringAsync()).Should().Contain(SessionErrorCodes.Unavailable);
        }
        finally
        {
            release.TrySetResult();
        }

        (await browse).IsSuccess.Should()
            .BeTrue("short remote reads drain to completion rather than being aborted on switch");
        switching.IsCompleted.Should().BeFalse("the caller still owns its request lease");
        lease.Dispose();
        LibrarySession again = (LibrarySession)await switching.WaitAsync(TimeSpan.FromSeconds(30));
        (await again.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(localRevision);
        runtime.Mcp.Server.Should().BeSameAs(server);
        runtime.Mcp.Endpoint.Should().Be(endpoint);
        runtime.CitationInterop.IsRunning.Should().BeTrue();
        transitions.Should().Be(0);
        constructed.Should().Be(1, "returning to the local path must not construct another transport");
        (await remote.UseCases.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1))).ErrorCode.Should()
            .Be(SessionErrorCodes.Unavailable);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Device_sharing_seam_issues_once_revokes_idempotently_and_stops_live_clients()
    {
        await using Peer peer = await Peer.CreateAsync();
        ICatalogPeerControl control = peer.Runtime;
        control.Status.State.Should().Be(CatalogPeerState.Listening);
        CatalogPeerCredentialGrant grant = await control.IssueCredentialAsync(TimeSpan.FromMinutes(5));
        string secret = grant.TakeSecret()!;
        (grant.TakeSecret() is null).Should().BeTrue();
        grant.ToString().Contains(secret, StringComparison.Ordinal).Should().BeFalse();
        JsonSerializer.Serialize(grant).Contains(secret, StringComparison.Ordinal).Should().BeFalse();
        grant.Handle.Length.Should().Be(32);
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(control.Status.Endpoint!, secret), peer.Transport);
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        control.RevokeCredential(Guid.NewGuid().ToString("N")).Should().Be(CatalogPeerRevokeResult.Completed);
        control.RevokeCredential(grant.Handle).Should().Be(CatalogPeerRevokeResult.Completed);
        control.RevokeCredential(grant.Handle).Should().Be(CatalogPeerRevokeResult.Completed);
        (await remote.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        await using RemoteLibrarySession live = await peer.ConnectAsync();
        await control.StopAsync();
        control.Status.State.Should().Be(CatalogPeerState.Stopped);
        control.Status.ActiveRequests.Should().Be(0);
        (await live.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.Disconnected);
        peer.ScanBodies(secret);
    }

    [Fact]
    public async Task Sharing_status_counts_in_flight_requests_not_idle_connections()
    {
        await using Peer peer = await Peer.CreateAsync();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CatalogPeerHost server = new(new DiagnosticSource(peer.Runtime, entered, release),
            (_, _, _) => { });
        ICatalogPeerControl control = server;
        await control.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await control.IssueCredentialAsync(TimeSpan.FromMinutes(5));
        string secret = grant.TakeSecret()!;
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(control.Status.Endpoint!, secret), peer.Transport);
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        Task<Result<LibraryCatalogPage>> pending = remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            control.Status.ActiveRequests.Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
        }

        (await pending).IsSuccess.Should().BeTrue();
        await control.StopAsync();
        control.Status.ActiveRequests.Should().Be(0);
        peer.ScanBodies(secret);
    }

    [Fact]
    public async Task Local_catalog_preserves_raw_OCR_detail_in_desktop_status()
    {
        await using Peer peer = await Peer.CreateAsync();
        ILibraryItemQueryService query = DispatchProxy.Create<ILibraryItemQueryService, QueryProbe>();
        QueryProbe probe = (QueryProbe)query;
        LibraryCatalogIdentity identity = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value;
        LibraryItemRow row = new(ItemId.New(), "Safe summary", "book", "", null, null, null, null,
            "secret.pdf", "asset", "C:\\private\\secret.pdf", "2026-01-01T00:00:00Z", 0, 0, false,
            PrimaryDocumentOcrIndexState.Resolve(true, "failed", "/private/peer.sqlite: C:\\private\\secret.pdf", false,
                false), "unknown");
        probe.Page = new LibraryItemWatermarkedPage(new LibraryItemPage([row], null, false),
            new LibraryWatermark(identity.LibraryId, identity.LibraryRevision));
        LocalCatalogUseCases catalog = new(query, peer.Session.Services.Library);
        Result<LibraryCatalogPage> page = await catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1));
        page.Value.Items.Single().PrimaryDocumentOcrIndexState.Value.Should()
            .Be(PrimaryDocumentOcrIndexState.OcrFailed);
        LibraryCatalogItem item = page.Value.Items.Single();
        using LibraryItemViewModel view = new(item.ItemId.ToString(), item.Title,
            item.ItemType, item.Authors, "", "", null, null, null, "", "", 0, 0, item.IndexStatus,
            _ => Task.CompletedTask, _ => Task.CompletedTask);
        view.ApplyCatalogItem(item);
        view.OcrStatus.Should().Contain("/private/peer.sqlite").And.Contain("secret.pdf");
        view.OcrIndexStateDetail.Should().Be(item.PrimaryDocumentOcrIndexState.Detail);
    }

    [Fact]
    public async Task Remote_catalog_omits_OCR_diagnostics_and_normalizes_index_status()
    {
        await using Peer peer = await Peer.CreateAsync();
        await using CatalogPeerHost server = new(new DiagnosticSource(peer.Runtime), (_, _, _) => { });
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        string token = (await server.IssueCredentialAsync(TimeSpan.FromHours(1))).TakeSecret()!;
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(server.Endpoint!, token),
                peer.Transport);
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        Result<LibraryCatalogPage> result = await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1));
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        PrimaryDocumentOcrIndexState state = result.Value.Items.Single().PrimaryDocumentOcrIndexState;
        state.Value.Should().Be(PrimaryDocumentOcrIndexState.OcrFailed);
        state.ChineseLabel.Should()
            .Be(PrimaryDocumentOcrIndexState.FromValue(PrimaryDocumentOcrIndexState.OcrFailed).ChineseLabel);
        state.Detail.Should().NotContain("private").And.NotContain("diagnostic-secret");
        result.Value.Items.Single().IndexStatus.Should().Be("unavailable");
        peer.ScanBodies(token);
        peer.AssertNoResponseContains("diagnostic-secret");
    }

    private sealed class DiagnosticSource(
        ILibraryRequestSource source,
        TaskCompletionSource? entered = null,
        TaskCompletionSource? release = null) : ILibraryRequestSource
    {
        public long Generation => source.Generation;
        public bool IsAvailable => source.IsAvailable;

        public ILibraryRequestLease? TryAcquire()
        {
            return source.TryAcquire() is { } lease ? new DiagnosticLease(lease, entered, release) : null;
        }
    }

    private sealed class DiagnosticLease(
        ILibraryRequestLease lease,
        TaskCompletionSource? entered,
        TaskCompletionSource? release) : ILibraryRequestLease
    {
        public ILibraryUseCases UseCases { get; } = new DiagnosticUseCases(lease.UseCases, entered, release);
        public long Generation => lease.Generation;
        public bool IsCurrent => lease.IsCurrent;
        public CancellationToken Invalidation => lease.Invalidation;

        public void Dispose()
        {
            lease.Dispose();
        }
    }

    private sealed class DiagnosticUseCases(
        ILibraryUseCases inner,
        TaskCompletionSource? entered,
        TaskCompletionSource? release) : ILibraryUseCases, ILibraryCatalogUseCases
    {
        public LibrarySessionKind Kind => inner.Kind;
        public LibrarySessionCapabilities Capabilities => inner.Capabilities;
        public UseCases.Citations.ICitationUseCases Citations => inner.Citations;
        public Patchouli.Core.Capture.IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => this;

        public Task<Result<LibraryCatalogIdentity>> GetIdentityAsync(CancellationToken cancellationToken = default)
        {
            return inner.Catalog.GetIdentityAsync(cancellationToken);
        }

        public async Task<Result<LibraryCatalogPage>> BrowseItemsAsync(LibraryCatalogBrowseRequest request,
            CancellationToken cancellationToken = default)
        {
            entered?.TrySetResult();
            if (release is not null)
            {
                await release.Task.WaitAsync(cancellationToken);
            }

            Result<LibraryCatalogPage> result = await inner.Catalog.BrowseItemsAsync(request, cancellationToken);
            if (result.IsFailure)
            {
                return result;
            }

            return Result<LibraryCatalogPage>.Success(result.Value with
            {
                Items = result.Value.Items.Select(item => item with
                {
                    PrimaryDocumentOcrIndexState = PrimaryDocumentOcrIndexState.Resolve(true, "failed",
                        "/private/diagnostic-secret.sqlite C:\\private\\diagnostic-secret.pdf", false, false),
                    IndexStatus = "/private/diagnostic-secret-index"
                }).ToArray()
            });
        }
    }

    internal sealed class CapabilitySource(ILibraryRequestSource inner, LibrarySessionCapabilities capabilities)
        : ILibraryRequestSource
    {
        public long Generation => inner.Generation;
        public bool IsAvailable => inner.IsAvailable;

        public ILibraryRequestLease? TryAcquire()
        {
            return inner.TryAcquire() is { } lease ? new CapabilityLease(lease, capabilities) : null;
        }
    }

    private sealed class CapabilityLease(ILibraryRequestLease inner, LibrarySessionCapabilities capabilities)
        : ILibraryRequestLease
    {
        public ILibraryUseCases UseCases { get; } = new CapabilityCases(inner.UseCases, capabilities);
        public long Generation => inner.Generation;
        public bool IsCurrent => inner.IsCurrent;
        public CancellationToken Invalidation => inner.Invalidation;

        public void Dispose()
        {
            inner.Dispose();
        }
    }

    private sealed class CapabilityCases(ILibraryUseCases inner, LibrarySessionCapabilities capabilities)
        : ILibraryUseCases
    {
        public LibrarySessionKind Kind => inner.Kind;
        public LibrarySessionCapabilities Capabilities => capabilities;
        public UseCases.Citations.ICitationUseCases Citations => inner.Citations;
        public Patchouli.Core.Capture.IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public UseCases.Changes.ILibraryChangeUseCases Changes => inner.Changes;
        public UseCases.Import.ILibraryImportUseCases Import => inner.Import;
    }

    private sealed class GateHandler(
        HttpMessageHandler inner,
        TaskCompletionSource entered,
        TaskCompletionSource release) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == CatalogPeerProtocol.BrowsePath)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return handler(request, cancellationToken);
        }
    }

    private class QueryProbe : DispatchProxy
    {
        internal LibraryItemWatermarkedPage Page { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            return method?.Name == nameof(ILibraryItemQueryService.ListRowsWithWatermarkAsync)
                ? Task.FromResult(Result<LibraryItemWatermarkedPage>.Success(Page))
                : throw new NotSupportedException();
        }
    }

    internal sealed class TestTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            return _now;
        }

        internal void Advance(TimeSpan duration)
        {
            _now += duration;
        }
    }

    internal sealed record Wire(int Status, string Body);

    internal sealed class Peer : IAsyncDisposable
    {
        internal TemporarySqliteDatabase Database { get; private init; } = null!;
        private TemporaryAppSettingsFile Settings { get; init; } = null!;
        internal LibrarySessionOpenRequest Request { get; private init; } = null!;
        internal LibraryDeviceRuntime Runtime { get; private init; } = null!;
        internal LibrarySession Session { get; private init; } = null!;
        internal CatalogPeerHost Server { get; private init; } = null!;
        internal string Token { get; private set; } = "";
        internal string Handle { get; private set; } = "";
        internal CollectionId Group { get; private set; }
        private ConcurrentQueue<string> Bodies { get; } = new();
        internal string[] RecordedBodies => Bodies.ToArray();
        internal Func<HttpMessageHandler> Transport => () => new RecordingHandler(Bodies);

        internal static async Task<Peer> CreateAsync(TestTime? clock = null, int rate = 60,
            Host.TranslationServer.TranslationServerOptions? translation = null)
        {
            TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
            TemporaryAppSettingsFile settings = new();
            FixedClock libraryClock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
            PatchouliAppSettings options = PatchouliAppSettings.Load(settings.Path);
            options = options with
            {
                Mcp = options.Mcp with { Token = "independent-mcp-device-token" }, TranslationServer = translation
            };
            LibrarySessionOpenRequest request = new(database.Path, LibrarySessionOwnership.None,
                options, settings.Path, Infrastructure: new HostInfrastructureOptions { Clock = libraryClock });
            LibraryDeviceRuntime runtime = new(request);
            LibrarySession session = (LibrarySession)await runtime.OpenAsync(request);
            (await session.Services.Library.CreateLibraryAsync("Peer Catalog")).IsSuccess.Should().BeTrue();
            CollectionId group = (await session.Services.Collections.CreateCollectionAsync("Group")).Value.CollectionId;
            foreach ((string title, string? tags, CollectionId[]? collections) in new (string, string?, CollectionId[]?)
                         []
                         {
                             ("Alpha", null, null), ("Beta", "[\"red\"]", null),
                             ("Gamma", "[\"red\",\"blue\"]", [group]), ("Delta", null, null)
                         })
            {
                libraryClock.UtcNow += TimeSpan.FromMinutes(1);
                (await session.Services.Items.CreateItemAsync(new CreateItemRequest("book", title, TagsJson: tags,
                    Collections: collections))).IsSuccess.Should().BeTrue();
            }

            CatalogPeerHost server = clock is null && rate == 60
                ? runtime.CatalogPeer
                : new CatalogPeerHost(runtime, (_, _, _) => { }, clock, rate);
            await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
            Peer result = new()
            {
                Database = database, Settings = settings, Request = request, Runtime = runtime, Session = session,
                Server = server, Group = group
            };
            CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
            result.Token = grant.TakeSecret()!;
            result.Handle = grant.Handle;
            return result;
        }

        internal async Task<RemoteLibrarySession> ConnectAsync()
        {
            Result<RemoteLibrarySession> result =
                await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(Server.Endpoint!, Token),
                    Transport);
            result.IsSuccess.Should().BeTrue(result.ErrorCode);
            return result.Value;
        }

        internal async Task<Wire> SendAsync(HttpMethod method, string path, object? body = null,
            string? credential = null)
        {
            using HttpClient http = new(Transport());
            using HttpRequestMessage request = new(method, Server.Endpoint + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential ?? Token);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, body.GetType(), options: CatalogPeerProtocol.Json);
            }

            using HttpResponseMessage response = await http.SendAsync(request);
            return new Wire((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        internal async Task<Wire> SendRawAsync(string path, string body)
        {
            using HttpClient http = new(Transport());
            using HttpRequestMessage request = new(HttpMethod.Post, Server.Endpoint + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.ExpectContinue =
                true; // Production interaction clients wait for admission before sending bounded bodies.
            using HttpResponseMessage response = await http.SendAsync(request);
            return new Wire((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        internal void AssertNoResponseContains(string text)
        {
            foreach (string body in Bodies)
            {
                body.Should().NotContain(text);
            }
        }

        internal void ScanBodies(params string[] extraCredentials)
        {
            foreach (string body in Bodies)
            {
                body.Contains(Token, StringComparison.Ordinal).Should()
                    .BeFalse("a peer response must never echo a credential");
                foreach (string credential in extraCredentials)
                {
                    body.Contains(credential, StringComparison.Ordinal).Should()
                        .BeFalse("issued secrets never cross response bodies");
                }

                body.Should().NotContain(Database.Path).And.NotContain(Path.GetTempPath());
                Regex.IsMatch(body, @"[A-Za-z]:[\\/]").Should().BeFalse();
                Regex.IsMatch(body, "\"/(?!/)[^\"]+\"").Should().BeFalse("no response value is an absolute POSIX path");
                body.Should().NotContain("Data Source").And.NotContain("SQLite Error");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Runtime.DisposeAsync();
            await Database.DisposeAsync();
            Settings.Dispose();
        }

        private sealed class RecordingHandler(ConcurrentQueue<string> bodies) : DelegatingHandler(new SocketsHttpHandler
            { AllowAutoRedirect = false, UseProxy = false })
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
                if (response.Content.Headers.ContentType?.MediaType == "application/x-ndjson")
                {
                    response.Content = PeerStreamRecordingContent.Wrap(response.Content, bodies);
                }
                else
                {
                    bodies.Enqueue(await response.Content.ReadAsStringAsync(cancellationToken));
                }

                return response;
            }
        }
    }
}
