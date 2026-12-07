using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Cli;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed class McpItemWriteContractTests
{
    [Fact]
    public async Task Production_fetch_token_to_CLI_put_round_trips_exactly_and_stale_missing_or_malformed_never_write()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibrarySession session = peer.Session;
        FixedClock clock = (FixedClock)session.Services.Clock;
        ItemMetadata item = (await session.Services.Items.CreateItemAsync("book", "Token round trip")).Value;
        ILibraryUseCases useCases = session.UseCases;
        McpProtocolHandler handler = HostServicesMcpServerInstanceFactory.CreateHandler(session.Services,
            McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow), (_, _) => { },
            useCases.Citations, useCases.Import, useCases.Catalog, useCases.Browse, useCases.ItemRead,
            useCases.DocumentPageRead, useCases.ItemWrite);
        string uri = McpResourceUris.ItemUri(item.ItemId);
        JsonNode fetched = await Tool(handler, "patchouli.fetch", new { uris = new[] { uri }, format = "json" });
        string yaml = fetched["entries"]![0]!["content"]!.GetValue<string>();
        string token = McpYamlCodec.Decode(yaml)["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>();
        Result<DateTimeOffset> timestamp = ItemWritePreconditions.Parse(token);
        timestamp.IsSuccess.Should().BeTrue();
        timestamp.Value.Should().Be(item.UpdatedAt);
        timestamp.Value.Offset.Should().Be(TimeSpan.Zero);
        token.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}\+00:00$");
        timestamp.Value.ToString("O", CultureInfo.InvariantCulture).Should().Be(token,
            "fetch and put preserve the exact instant, fraction digits and offset kind");
        string before = await State(session, item.ItemId);
        CliToolCall missingCall = CliArguments.BuildToolCall("put", [uri, "--stdin"], true);
        missingCall.Arguments.Should().NotContainKey("expected_updated_at");
        Dictionary<string, object?> missingArgs =
            missingCall.Arguments.ToDictionary(pair => pair.Key, pair => pair.Value);
        missingArgs["content"] = yaml;
        Code(await Tool(handler, missingCall.Tool, missingArgs)).Should().Be(McpErrorCode.MissingPrecondition);
        Code(await Tool(handler, "patchouli.put",
                new { uri, content = yaml, expected_updated_at = "not-an-O-timestamp", format = "json" })).Should()
            .Be(McpErrorCode.MissingPrecondition);
        (await State(session, item.ItemId)).Should().Be(before);
        JsonNode root = McpYamlCodec.Decode(yaml);
        root["csl"]!["title"] = "Caller supplied version";
        string replacement = McpYamlCodec.Encode(root);
        CliToolCall cli = CliArguments.BuildToolCall("put", [uri, "--stdin", "--expected-updated-at", token], true);
        cli.Arguments["expected_updated_at"].Should().Be(token);
        Dictionary<string, object?> args = cli.Arguments.ToDictionary(pair => pair.Key, pair => pair.Value);
        args["content"] = replacement;
        clock.UtcNow += TimeSpan.FromMinutes(1);
        JsonNode written = await Tool(handler, cli.Tool, args);
        written["meta"]!["outcome"]!.GetValue<string>().Should().Be("success");
        ItemMetadata current = (await session.Services.Items.GetItemAsync(item.ItemId)).Value;
        current.Title.Should().Be("Caller supplied version");
        current.ItemId.Should().Be(item.ItemId);
        current.CitationKey.Should().Be(item.CitationKey);
        JsonNode next = await Tool(handler, "patchouli.fetch", new { uris = new[] { uri }, format = "json" });
        string nextYaml = next["entries"]![0]!["content"]!.GetValue<string>();
        string oldToken = McpYamlCodec.Decode(nextYaml)["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>();
        clock.UtcNow += TimeSpan.FromMinutes(1);
        (await session.Services.Items.UpdateItemAsync(item.ItemId,
                new UpdateItemRequest("book", "Concurrent writer won", ExpectedUpdatedAt: current.UpdatedAt))).IsSuccess
            .Should().BeTrue();
        before = await State(session, item.ItemId);
        Code(await Tool(handler, "patchouli.put",
                new { uri, content = nextYaml, expected_updated_at = oldToken, format = "json" })).Should()
            .Be(McpErrorCode.RevisionConflict);
        (await State(session, item.ItemId)).Should().Be(before);
        (await session.Services.Items.GetItemAsync(item.ItemId)).Value.Title.Should().Be("Concurrent writer won");
    }

    [Fact]
    public async Task
        Old_peer_missing_item_write_flag_rejects_command_protocol_and_port_with_zero_requests()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        peer.Session.UseCases.Capabilities.ItemWrite.Should().BeTrue();
        RemoteCatalogSessionTests.Wire wire = await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath);
        CatalogPeerReply<CatalogPeerSession>? descriptor =
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(wire.Body, CatalogPeerProtocol.Json)!;
        descriptor.Value!.Capabilities.ItemWrite.Should().BeTrue(
            "CP13 supersedes the old false descriptor; the client below sees an authenticated older descriptor with the optional flag omitted");
        StrongBox<int> attempts = new(0);
        Func<HttpMessageHandler> transport = peer.Transport;
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new CountAttempts(new PeerCapabilityOmissionHandler(transport(), "itemWrite"),
                () => Interlocked.Increment(ref attempts.Value)));
        connected.IsSuccess.Should().BeTrue(connected.ErrorMessage);
        await using RemoteLibrarySession remote = connected.Value;
        remote.Capabilities.ItemWrite.Should().BeFalse();
        int before = Volatile.Read(ref attempts.Value);
        McpCommandService commands = new(remote);
        McpProtocolHandler handler = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        string uri = McpResourceUris.ItemUri(ItemId.New());
        McpCommandResult<McpPutMeta, McpPutResult> rejected =
            await commands.PutAsync(new McpPutRequest(uri, "not even YAML", ExpectedUpdatedAt: "malformed"));
        rejected.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
        rejected.Error.Detail.Should().Contain(SessionErrorCodes.CapabilityUnavailable);
        Volatile.Read(ref attempts.Value).Should().Be(before, "the command layer attempts ZERO requests");
        JsonNode envelope = await Tool(handler, "patchouli.put", new { uri, content = "not YAML", format = "json" });
        Code(envelope).Should().Be(McpErrorCode.Unavailable);
        Volatile.Read(ref attempts.Value).Should().Be(before,
            "the protocol handler including error serialization attempts ZERO requests");
        envelope.ToJsonString().Should().Contain(SessionErrorCodes.CapabilityUnavailable);
        (await remote.ItemWrite.WriteAsync(new LibraryItemWriteRequest(ItemId.New(), DateTimeOffset.UtcNow,
            "not YAML"))).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        Volatile.Read(ref attempts.Value).Should().Be(before,
            "the direct port also attempts ZERO requests; no layer can query catalog/descriptor or fall back to a local writer");
        peer.ScanBodies();
    }

    private static async Task<JsonNode> Tool(McpProtocolHandler handler, string name, object arguments)
    {
        string result = await handler.HandleAsync(JsonSerializer.Serialize(new
            { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } }));
        using JsonDocument wire = JsonDocument.Parse(result);
        return JsonNode.Parse(wire.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text")
            .GetString()!)!;
    }

    private static McpErrorCode Code(JsonNode envelope)
    {
        McpToolError.TryGetCode(envelope["message"]!["error"]!.GetValue<string>(), out McpErrorCode code).Should()
            .BeTrue();
        return code;
    }

    private static async Task<string> State(LibrarySession session, ItemId id)
    {
        return JsonSerializer.Serialize(new
        {
            item = (await session.Services.Items.GetItemAsync(id)).Value,
            revision = (await session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision
        });
    }

    private sealed class CountAttempts(HttpMessageHandler inner, Action attempted) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            attempted();
            return base.SendAsync(request, cancellationToken);
        }
    }
}
