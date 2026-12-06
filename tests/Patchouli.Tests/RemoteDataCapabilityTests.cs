using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed class RemoteDataCapabilityTests
{
    [Fact]
    public void
        Negotiation_evidence_is_internal_friended_only_to_transport_and_implemented_only_by_real_remote_session()
    {
        Assembly contracts = typeof(ILibraryUseCases).Assembly;
        Type evidence = contracts.GetType("Patchouli.UseCases.IAuthenticatedPeerDataNegotiation")!;
        evidence.IsNotPublic.Should().BeTrue();
        contracts.GetCustomAttributes<InternalsVisibleToAttribute>().Select(attribute => attribute.AssemblyName)
            .Should().Equal("Patchouli.Remote");
        IEnumerable<Type> implementations = new[]
            {
                contracts, typeof(RemoteLibrarySession).Assembly, typeof(LocalLibraryUseCases).Assembly,
                typeof(RemoteDataCapabilityTests).Assembly
            }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.IsInterface && evidence.IsAssignableFrom(type));
        implementations.Should().Equal(typeof(RemoteLibrarySession));
        typeof(RemoteLibrarySession).IsSealed.Should().BeTrue();
    }

    [Theory]
    [InlineData("itemRead")]
    [InlineData("documentPageRead")]
    [InlineData("itemWrite")]
    public async Task Missing_negotiated_flag_rejects_its_port_command_and_full_protocol_before_any_request(string flag)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        StrongBox<int> attempts = new(0);
        Func<HttpMessageHandler> transport = peer.Transport;
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new CountAttempts(new PeerCapabilityOmissionHandler(transport(), flag),
                () => Interlocked.Increment(ref attempts.Value)));
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        int before = Volatile.Read(ref attempts.Value);
        McpCommandService commands = new(remote);
        McpProtocolHandler handler = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        string uri;
        if (flag == "itemRead")
        {
            remote.Capabilities.ItemRead.Should().BeFalse();
            (await remote.ItemRead.ReadAsync(new LibraryItemReadRequest(ItemId.New()))).ErrorCode.Should()
                .Be(SessionErrorCodes.CapabilityUnavailable);
            uri = McpResourceUris.ItemUri(ItemId.New());
        }
        else if (flag == "documentPageRead")
        {
            remote.Capabilities.DocumentPageRead.Should().BeFalse();
            (await remote.DocumentPageRead.GetPagesAsync(DocumentInstanceId.New())).ErrorCode.Should()
                .Be(SessionErrorCodes.CapabilityUnavailable);
            (await remote.DocumentPageRead.ReadTextAsync(new CommittedPageTextRequest(DocumentInstanceId.New(),
                PageId.New(), 1))).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
            uri = McpResourceUris.PageUri(DocumentInstanceId.New(), 1);
        }
        else
        {
            remote.Capabilities.ItemWrite.Should().BeFalse();
            (await remote.ItemWrite.WriteAsync(new LibraryItemWriteRequest(ItemId.New(), DateTimeOffset.UtcNow,
                "not YAML"))).ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
            uri = McpResourceUris.ItemUri(ItemId.New());
        }

        Volatile.Read(ref attempts.Value).Should().Be(before);
        if (flag == "itemWrite")
        {
            (await commands.PutAsync(new McpPutRequest(uri, "not YAML"))).Error!.Code.Should().Be(8);
            (await Tool(handler, "patchouli.put", new { uri, content = "not YAML", format = "json" })).ToJsonString()
                .Should().Contain("capability_unavailable");
        }
        else
        {
            (await commands.FetchAsync(new McpFetchRequest([uri], null, null))).Error!.Code.Should().Be(8);
            (await Tool(handler, "patchouli.fetch", new { uris = new[] { uri }, format = "json" })).ToJsonString()
                .Should().Contain("capability_unavailable");
        }

        Volatile.Read(ref attempts.Value).Should()
            .Be(before, "error serialization must not issue even a Catalog revision request");
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    public async Task Authenticated_descriptor_negotiates_exact_fetch_scopes_and_put_for_all_four_flag_states(
        bool item, bool page, bool write, bool pageWrite)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        Func<HttpMessageHandler> transport = peer.Transport;
        string[] missing = new[]
                { ("itemRead", item), ("documentPageRead", page), ("itemWrite", write), ("pageContent", pageWrite) }
            .Where(value => !value.Item2).Select(value => value.Item1).ToArray();
        Result<RemoteLibrarySession> result = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new PeerCapabilityOmissionHandler(transport(), missing));
        result.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = result.Value;
        McpProtocolHandler handler = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        using JsonDocument listed =
            JsonDocument.Parse(await handler.HandleAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}"));
        JsonElement[] tools = listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        tools.Select(tool => tool.GetProperty("name").GetString()).Should().Equal(
            new[]
            {
                ("patchouli.find", true), ("patchouli.fetch", item || page), ("patchouli.put", write || pageWrite),
                ("patchouli.add", true)
            }.Where(value => value.Item2).Select(value => value.Item1));
        if (item || page)
        {
            string description = tools.Single(tool => tool.GetProperty("name").GetString() == "patchouli.fetch")
                .GetProperty("description").GetString()!;
            if (page)
            {
                description.Should().Contain("texts/{document}");
            }

            if (item)
            {
                description.Should().Contain("items/{guid}.yml");
            }
        }

        remote.Capabilities.Should().Be(new LibrarySessionCapabilities(true, true, true, true, true, true,
                false, true, item, false, pageWrite, page, write,
                false, false, false, false, false) with
            {
                OcrQueue = true, OcrPresets = true, DocumentMedia = true, Search = true
            });
        if (write || pageWrite)
        {
            string putDescription = tools.Single(tool => tool.GetProperty("name").GetString() == "patchouli.put")
                .GetProperty("description").GetString()!;
            putDescription.Should().Be(PagePutAdvertisementExpectations.Description(write, pageWrite));
            if (pageWrite)
            {
                putDescription.Should().Contain("source-page box batches").And.Contain("source_revision");
                if (write)
                {
                    putDescription.Should().Contain("canonical item metadata").And.Contain("expected_updated_at");
                }
                else
                {
                    putDescription.Should().Contain("Item metadata and other put scopes are capability_unavailable");
                }
            }
            else
            {
                putDescription.Should().Contain("Only negotiated item metadata");
            }
        }

        peer.ScanBodies();
    }

    [Fact]
    public async Task New_data_paths_reuse_credential_library_scope_and_bounded_request_admission()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        foreach (string path in new[]
                     { PeerInteractionProtocol.DocumentPageReadPath, PeerInteractionProtocol.ItemWritePath })
        {
            PeerInteractionRequest scoped = new(LibraryId.New(), "item", JsonSerializer.SerializeToElement(new { }));
            (await peer.SendAsync(HttpMethod.Post, path, scoped)).Status.Should().Be(401);
            (await peer.SendAsync(HttpMethod.Post, path, scoped, "invalid-credential")).Status.Should().Be(401);
            (await peer.SendRawAsync(path, new string(' ', PeerInteractionProtocol.MaxRequestBytes + 1))).Status
                .Should().Be(413);
        }

        peer.ScanBodies();
    }

    private static async Task<JsonNode> Tool(McpProtocolHandler handler, string name, object arguments)
    {
        using JsonDocument reply = JsonDocument.Parse(await handler.HandleAsync(JsonSerializer.Serialize(new
            { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments } })));
        return JsonNode.Parse(reply.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text")
            .GetString()!)!;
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
