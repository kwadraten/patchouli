using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Browse;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Import;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed class McpItemWriteAdvertisementTests
{
    [Theory]
    [InlineData("local_supported", true)]
    [InlineData("local_absent", false)]
    [InlineData("remote_negotiated", true)]
    [InlineData("remote_misleading", false)]
    public async Task Item_put_advertisement_and_direct_calls_require_actual_local_delivery_for_every_find_add_state(
        string state, bool put)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        StrongBox<int> attempts = new(0);
        Func<HttpMessageHandler> transport = peer.Transport;
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new CountAttempts(transport(), () => Interlocked.Increment(ref attempts.Value)));
        connected.IsSuccess.Should().BeTrue(connected.ErrorMessage);
        await using RemoteLibrarySession remote = connected.Value;
        ILibraryUseCases inner = state.StartsWith("remote", StringComparison.Ordinal) ? remote : peer.Session.UseCases;
        LibrarySessionCapabilities caps = state switch
        {
            // Old/absent capability state: the new optional field really is omitted, not merely an unrelated tool switch.
            "local_absent" => new LibrarySessionCapabilities(inner.Capabilities.CitationInterop,
                inner.Capabilities.BibliographyImport,
                inner.Capabilities.WebCapture, inner.Capabilities.Catalog, inner.Capabilities.Changes,
                inner.Capabilities.FileImport, inner.Capabilities.TranslationInvocation,
                inner.Capabilities.ItemBrowse, inner.Capabilities.ItemRead),
            "remote_misleading" => inner.Capabilities with { ItemWrite = true },
            _ => inner.Capabilities
        };
        ILibraryUseCases supplied = state == "remote_negotiated" ? inner : new Cases(inner, caps);
        supplied.Capabilities.ItemWrite.Should()
            .Be(state is "local_supported" or "remote_negotiated" or "remote_misleading");
        int before = Volatile.Read(ref attempts.Value);
        foreach (bool find in new[] { false, true })
        foreach (bool add in new[] { false, true })
        {
            McpServerSettings settings =
                Infrastructure.Mcp.McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
                {
                    ToolOverrides =
                    [new McpToolOverride("patchouli.find", find), new McpToolOverride("patchouli.add", add)]
                };
            McpProtocolHandler handler = new(supplied, settings);
            using JsonDocument listed =
                JsonDocument.Parse(await handler.HandleAsync(JsonSerializer.Serialize(new
                    { jsonrpc = "2.0", id = 1, method = "tools/list" })));
            listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString())
                .Should().Equal(new[]
                {
                    (Name: "patchouli.find", Enabled: find), (Name: "patchouli.fetch", Enabled: true),
                    (Name: "patchouli.put", Enabled: put), (Name: "patchouli.add", Enabled: add)
                }.Where(value => value.Enabled).Select(value => value.Name));
            if (!put)
            {
                string refused = await handler.HandleAsync(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id = 2, method = "tools/call", @params = new
                    {
                        name = "patchouli.put",
                        arguments = new
                        {
                            uri = McpResourceUris.ItemUri(ItemId.New()), content = "must never be parsed or written",
                            format = "json"
                        }
                    }
                }));
                string text = JsonNode.Parse(refused)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
                McpToolError
                    .TryGetCode(JsonNode.Parse(text)!["message"]!["error"]!.GetValue<string>(), out McpErrorCode code)
                    .Should().BeTrue();
                code.Should().Be(McpErrorCode.Unavailable);
                text.Should().Contain(SessionErrorCodes.CapabilityUnavailable);
                Volatile.Read(ref attempts.Value).Should().Be(before,
                    "an absent/remote capability cannot cause a catalog, descriptor or transport attempt, even when the remote bit misleadingly says true");
                McpCommandResult<McpPutMeta, McpPutResult> command =
                    await new McpCommandService(supplied).PutAsync(
                        new McpPutRequest(McpResourceUris.ItemUri(ItemId.New()), "must not write"));
                command.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
                command.Error.Detail.Should().Contain(SessionErrorCodes.CapabilityUnavailable);
                Volatile.Read(ref attempts.Value).Should().Be(before);
            }
        }

        Volatile.Read(ref attempts.Value).Should().Be(before);
    }

    private sealed class Cases(ILibraryUseCases inner, LibrarySessionCapabilities capabilities) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => inner.Kind;
        public LibrarySessionCapabilities Capabilities => capabilities;
        public ICitationUseCases Citations => inner.Citations;
        public IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public ILibraryBrowseUseCases Browse => inner.Browse;
        public ILibraryItemReadUseCases ItemRead => inner.ItemRead;
        public ILibraryImportUseCases Import => inner.Import;
        public ILibraryItemWriteUseCases ItemWrite => inner.ItemWrite;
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
