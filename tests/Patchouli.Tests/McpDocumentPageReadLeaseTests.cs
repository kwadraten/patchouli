using System.Text;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Time;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.UI;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task Mcp_committed_text_response_lease_blocks_B_admission_until_A_publication_finishes()
    {
        using TemporaryAppSettingsFile settings = new();
        await using TemporarySqliteDatabase second = await TemporarySqliteDatabase.CreateMigratedAsync();
        TestLibrary b = await TestLibrary.SeedAsync(second.Path);
        await BoxTreeTestData.CommitTextAsync(b.ConnectionFactory, new SystemClock(), b.DocumentA, b.PageA1,
            "LIBRARY B ONLY PAYLOAD");
        LibrarySessionOpenRequest requestA = new(_databasePath, LibrarySessionOwnership.None,
            PatchouliAppSettings.Load(settings.Path), settings.Path);
        await using LibraryDeviceRuntime runtime = new(requestA);
        await runtime.OpenAsync(requestA);
        using ManualResetEventSlim releasePublication = new(false);
        LibraryDeviceRuntime admittedRuntime = runtime;
        ManualResetEventSlim publicationGate = releasePublication;
        TaskCompletionSource computed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int admittedRequests = 0;
        System.Runtime.CompilerServices.StrongBox<int> switchStarted = new(0);
        string? computedEnvelopeA = null;
        List<Exception> errors = [];
        McpServerSettings serverSettings = McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
        {
            Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort(), BindAddress = "127.0.0.1",
            AuthRequired = false
        };
        await using McpHttpServer server = new(serverSettings, () =>
        {
            LibraryDeviceRuntime.RequestLease? lease = admittedRuntime.Acquire();
            if (lease is null)
            {
                return null;
            }

            bool first = Interlocked.Increment(ref admittedRequests) == 1;
            HostServices services = lease.LocalSession!.Services;
            McpProtocolHandler handler = new(services.Mcp, services.McpWrites, services.BiblatexImport, services.Items,
                services.VersionedEvidenceReader, services.ConnectionFactory, serverSettings,
                (error, _) => errors.Add(error),
                envelope =>
                {
                    if (first)
                    {
                        // This is AFTER fetch's database/capability work: pause at encoding/publication, NOT inside the read.
                        computedEnvelopeA = JsonSerializer.Serialize(envelope);
                        computedEnvelopeA.Should().Contain("Consensus requires a quorum");
                        computed.TrySetResult();
                        publicationGate.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                        admittedRuntime.IsAvailable.Should()
                            .BeFalse("B cannot be admitted while A is still being encoded/published");
                    }

                    return McpCommandService.DefaultToonEncoder(envelope);
                }, catalog: lease.UseCases.Catalog, browse: lease.UseCases.Browse, itemRead: lease.UseCases.ItemRead,
                documentPageRead: lease.UseCases.DocumentPageRead);
            return new McpHttpRequestLease(handler, new PublicationLease(lease, () =>
            {
                if (first && Volatile.Read(ref switchStarted.Value) == 1)
                {
                    // McpHttpServer releases this only AFTER result.ExecuteAsync (the actual response publication).
                    admittedRuntime.IsAvailable.Should().BeFalse();
                    published.TrySetResult();
                }
            }));
        }, (error, _) => errors.Add(error));
        await server.StartAsync();
        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(40) };

        static async Task<(int Status, string Body)> Fetch(HttpClient requestClient, string endpoint, string uri,
            string format)
        {
            using HttpResponseMessage response = await requestClient.PostAsync(endpoint, new StringContent(
                JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id = 1, method = "tools/call", @params = new
                        { name = "patchouli.fetch", arguments = new { uris = new[] { uri }, format } }
                }), Encoding.UTF8, "application/json"));
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        Task<(int Status, string Body)> outgoing = Fetch(client, server.Endpoint,
            McpResourceUris.PageUri(_library.DocumentA, 1), "toon");
        await computed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        computedEnvelopeA.Should().Contain("Consensus requires a quorum");
        Interlocked.Exchange(ref switchStarted.Value, 1);
        Task<object> switching = runtime.OpenAsync(new LibrarySessionOpenRequest(second.Path,
            LibrarySessionOwnership.None, PatchouliAppSettings.Load(settings.Path), settings.Path));
        try
        {
            admittedRuntime.IsAvailable.Should().BeFalse();
            runtime.TryAcquire().Should().BeNull();
            switching.IsCompleted.Should()
                .BeFalse("A's computed response still owns its request lease through publication");
            (int Status, string Body) unavailable =
                await Fetch(client, server.Endpoint, McpResourceUris.PageUri(b.DocumentA, 1), "json");
            unavailable.Status.Should().Be(503);
            unavailable.Body.Should().Contain("UNAVAILABLE");
            admittedRequests.Should().Be(1);
        }
        finally
        {
            releasePublication.Set();
        }

        (int Status, string Body) a = await outgoing.WaitAsync(TimeSpan.FromSeconds(20));
        a.Status.Should().Be(200);
        a.Body.Should().Contain("Consensus requires a quorum").And.NotContain("LIBRARY B ONLY PAYLOAD");
        await switching.WaitAsync(TimeSpan.FromSeconds(30));
        published.Task.IsCompleted.Should()
            .BeTrue("B admission follows completion of A's response publication and lease release");
        (int Status, string Body) aUnderB =
            await Fetch(client, server.Endpoint, McpResourceUris.PageUri(_library.DocumentA, 1), "json");
        aUnderB.Status.Should().Be(200);
        using JsonDocument wire = JsonDocument.Parse(aUnderB.Body);
        string text = wire.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        using JsonDocument envelope = JsonDocument.Parse(text);
        string? terminal = envelope.RootElement.GetProperty("entries")[0].GetProperty("error").GetString();
        ErrorCode(terminal).Should().Be((int)McpErrorCode.NotFound,
            "A URI under B has the ONE documented NOT_FOUND shape, not a capability error or A fallback");
        aUnderB.Body.Should().NotContain("Consensus requires a quorum").And.NotContain("capability_unavailable");
        (int Status, string Body) ownB = await Fetch(client, server.Endpoint, McpResourceUris.PageUri(b.DocumentA, 1),
            "json");
        ownB.Status.Should().Be(200);
        ownB.Body.Should().Contain("LIBRARY B ONLY PAYLOAD").And.NotContain("Consensus requires a quorum");
        errors.Should().BeEmpty();
    }

    private sealed class PublicationLease(IDisposable inner, Action beforeRelease) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                beforeRelease();
            }
            finally
            {
                inner.Dispose();
            }
        }
    }
}
