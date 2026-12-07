using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Time;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task Remote_fetch_put_wire_token_is_exact_and_domain_5_and_14_are_not_transport_failures()
    {
        ItemMetadata original = (await _library.Items.GetItemAsync(_library.BookA)).Value;
        FixedClock clock = new(original.UpdatedAt.AddHours(1));
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath, clock);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        McpCommandService commands = new(remote);
        string uri = McpResourceUris.ItemUri(_library.BookA);
        McpCommandResult<McpFetchMeta, McpFetchResult> fetch =
            await commands.FetchAsync(new McpFetchRequest([uri], null, null));
        fetch.IsSuccess.Should().BeTrue(fetch.Error?.Detail);
        JsonNode root = McpYamlCodec.Decode(fetch.Envelope!.Entries.Single().Content!);
        string token = root["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>();
        token.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}\+00:00$");
        DateTimeOffset parsed =
            DateTimeOffset.ParseExact(token, "O", CultureInfo.InvariantCulture, DateTimeStyles.None);
        parsed.Should().Be(original.UpdatedAt);
        parsed.Offset.Should().Be(TimeSpan.Zero);
        parsed.ToString("O", CultureInfo.InvariantCulture).Should().Be(token);
        root["csl"]!["title"] = "Exact wire token";
        string yaml = McpYamlCodec.Encode(root);
        string before = await ItemWriteState(_library.ConnectionFactory);
        (await commands.PutAsync(new McpPutRequest(uri, yaml))).Error!.Code.Should().Be(14);
        (await commands.PutAsync(new McpPutRequest(uri, yaml, ExpectedUpdatedAt: "malformed"))).Error!.Code.Should()
            .Be(14);
        (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
        foreach (string? missing in new string?[] { null, "malformed" })
        {
            string code = await RawDataError(peer, new { itemId = _library.BookA, expectedUpdatedAt = missing, yaml });
            code.Should().Be(ItemWritePreconditions.MissingPrecondition);
            ((int)McpErrorMappings.ToWriteError(code)).Should().Be(14);
        }

        clock.UtcNow += TimeSpan.FromMinutes(1);
        McpCommandResult<McpPutMeta, McpPutResult> put =
            await commands.PutAsync(new McpPutRequest(uri, yaml, ExpectedUpdatedAt: token));
        put.IsSuccess.Should().BeTrue(put.Error?.Detail);
        JsonNode writeRequest = peer.Bodies.Select(text => JsonNode.Parse(text))
            .First(node => node?["payload"]?["expectedUpdatedAt"]?.GetValue<string>() == token)!;
        writeRequest["payload"]!["expectedUpdatedAt"]!.GetValue<string>().Should().Be(token);
        ItemMetadata current = (await peer.Session.Services.Items.GetItemAsync(_library.BookA)).Value;
        clock.UtcNow += TimeSpan.FromMinutes(1);
        (await peer.Session.Services.Items.UpdateItemAsync(_library.BookA,
                new UpdateItemRequest("book", "Concurrent peer writer", ExpectedUpdatedAt: current.UpdatedAt)))
            .IsSuccess
            .Should().BeTrue();
        before = await ItemWriteState(_library.ConnectionFactory);
        McpCommandResult<McpPutMeta, McpPutResult> stale =
            await commands.PutAsync(new McpPutRequest(uri, yaml, ExpectedUpdatedAt: token));
        stale.Error!.Code.Should().Be(5);
        string conflict = await RawDataError(peer, new { itemId = _library.BookA, expectedUpdatedAt = token, yaml });
        conflict.Should().Be("conflict");
        ((int)McpErrorMappings.ToWriteError(conflict)).Should().Be(5);
        (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
        remote.ConnectionError.Should()
            .BeNull("domain failures must not poison the peer connection as transport errors");
        peer.AssertSafe();
    }

    [Fact]
    public async Task
        Credential_revoked_inside_item_transaction_leaves_every_row_and_revision_before_or_fully_committed_never_half_state()
    {
        ItemMetadata original = (await _library.Items.GetItemAsync(_library.BookA)).Value;
        using WriteGateClock clock = new(original.UpdatedAt.AddHours(1));
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath, clock);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        JsonNode root = McpYamlCodec.Decode((await _library.Api.GetItemYamlAsync(_library.BookA, true)).Value);
        root["csl"]!["title"] = "Atomic revoked write";
        root["csl"]!["note"] = "All metadata fields must commit together";
        long revision = await ItemRevision(_library.ConnectionFactory);
        string before = await ItemWriteState(_library.ConnectionFactory);
        clock.Arm();
        Task<Core.Results.Result<LibraryItemWriteResult>> pending =
            remote.ItemWrite.WriteAsync(new LibraryItemWriteRequest(_library.BookA, original.UpdatedAt,
                McpYamlCodec.Encode(root)));
        try
        {
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            peer.Server.RevokeCredential(peer.Handle);
        }
        finally
        {
            clock.Release();
        }

        Result<LibraryItemWriteResult> result = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        long after = await ItemRevision(_library.ConnectionFactory);
        if (after == revision)
        {
            (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
            result.IsFailure.Should().BeTrue();
        }
        else
        {
            after.Should().Be(revision + 1);
            ItemMetadata item = (await peer.Session.Services.Items.GetItemAsync(_library.BookA)).Value;
            item.Title.Should().Be("Atomic revoked write");
            item.Note.Should().Be("All metadata fields must commit together");
            item.ItemId.Should().Be(original.ItemId);
            item.LibraryId.Should().Be(original.LibraryId);
            item.CitationKey.Should().Be(original.CitationKey);
            item.UpdatedAt.Should().Be(clock.Now);
        }

        peer.AssertSafe();
    }

    private static async Task<string> RawDataError(DataPeer peer, object input)
    {
        LibraryId library = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId;
        string body = JsonSerializer.Serialize(
            new PeerInteractionRequest(library, "item",
                JsonSerializer.SerializeToElement(input, CatalogPeerProtocol.Json)), CatalogPeerProtocol.Json);
        using HttpClient http = new();
        using HttpRequestMessage request = new(HttpMethod.Post,
            peer.Server.Endpoint + PeerInteractionProtocol.ItemWritePath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Token);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.SendAsync(request);
        string reply = await response.Content.ReadAsStringAsync();
        peer.Bodies.Enqueue(body);
        peer.Bodies.Enqueue(reply);
        return JsonNode.Parse(reply)!["errorCode"]!.GetValue<string>();
    }

    private sealed class WriteGateClock(DateTimeOffset now) : IClock, IDisposable
    {
        private readonly ManualResetEventSlim _released = new(false);
        private int _armed;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset Now => now;

        public DateTimeOffset UtcNow
        {
            get
            {
                if (Interlocked.Exchange(ref _armed, 0) == 1)
                {
                    Entered.TrySetResult();
                    if (!_released.Wait(TimeSpan.FromSeconds(30)))
                    {
                        throw new TimeoutException("Item transaction clock gate timed out.");
                    }
                }

                return now;
            }
        }

        public void Arm()
        {
            Interlocked.Exchange(ref _armed, 1);
        }

        public void Release()
        {
            _released.Set();
        }

        public void Dispose()
        {
            _released.Dispose();
        }
    }
}
