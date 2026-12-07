using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Fact]
    public async Task
        Interaction_admission_preserves_authorization_status_and_has_zero_domain_work_or_partial_writes_on_rejection()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        RemoteCatalogSessionTests.TestTime time = new();
        AdmissionCounters counters = new();
        AdmissionSource source = new(peer.Runtime, new AdmissionCases(peer.Session.UseCases, counters));
        await using CatalogPeerHost server = new(source, (_, _, _) => { }, time);
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
        string token = grant.TakeSecret()!;
        LibraryId library = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId;
        string before = await ItemWriteState(_library.ConnectionFactory);
        using HttpClient http = new();
        foreach (string path in new[]
                     { PeerInteractionProtocol.DocumentPageReadPath, PeerInteractionProtocol.ItemWritePath })
        {
            object payload = path == PeerInteractionProtocol.DocumentPageReadPath
                ? new PeerDocumentPages(_library.DocumentA)
                : new PeerItemMetadataWrite(_library.BookA, DateTimeOffset.UtcNow.ToString("O"), "must not write");
            string body = JsonSerializer.Serialize(
                new PeerInteractionRequest(library,
                    path == PeerInteractionProtocol.DocumentPageReadPath ? "pages" : "item",
                    JsonSerializer.SerializeToElement(payload, CatalogPeerProtocol.Json)), CatalogPeerProtocol.Json);
            counters.Reset();
            AssertAdmission(
                await AdmissionSend(http, server.Endpoint!, path, token,
                    new string(' ', PeerInteractionProtocol.MaxRequestBytes + 1)), 413, "REQUEST_TOO_LARGE");
            counters.AssertCalls(0, 0);
            AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, token, "{"), 400,
                CatalogPeerProtocol.InvalidRequest);
            counters.AssertCalls(0, 0);
            string forged = JsonSerializer.Serialize(
                new PeerInteractionRequest(LibraryId.New(), "item",
                    JsonSerializer.SerializeToElement(payload, CatalogPeerProtocol.Json)), CatalogPeerProtocol.Json);
            AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, token, forged), 401,
                CatalogPeerProtocol.Unauthorized);
            counters.AssertCalls(0, 0);
            CatalogPeerCredentialGrant revoked = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
            string revokedToken = revoked.TakeSecret()!;
            server.RevokeCredential(revoked.Handle);
            counters.Reset();
            AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, revokedToken, body), 401,
                CatalogPeerProtocol.Unauthorized);
            counters.AssertCalls(0, 0);
            CatalogPeerCredentialGrant expired = await server.IssueCredentialAsync(TimeSpan.FromMinutes(1));
            string expiredToken = expired.TakeSecret()!;
            time.Advance(TimeSpan.FromMinutes(2));
            counters.Reset();
            AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, expiredToken, body), 401,
                CatalogPeerProtocol.Unauthorized);
            counters.AssertCalls(0, 0);
            source.Absent = true;
            AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, token, body), 503,
                SessionErrorCodes.Unavailable);
            counters.AssertCalls(0, 0);
            source.Absent = false;
            counters.IdentityOverride = LibraryId.New();
            AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, token, body), 401,
                CatalogPeerProtocol.Unauthorized);
            counters.AssertCalls(1,
                0); // Wrong ACTUAL Library necessarily costs one authorization identity read, never data work.
            counters.IdentityOverride = null;
            counters.Reset();
            foreach ((string Code, int Status, string Reply) failure in new[]
                     {
                         (Code: "validation_failed", Status: 400, Reply: CatalogPeerProtocol.InvalidRequest),
                         (Code: "not_found", Status: 503, Reply: SessionErrorCodes.Unavailable),
                         (Code: "database_error", Status: 503, Reply: CatalogPeerProtocol.InternalError)
                     })
            {
                counters.IdentityError = failure.Code;
                counters.Reset();
                AssertAdmission(await AdmissionSend(http, server.Endpoint!, path, token, body), failure.Status,
                    failure.Reply);
                counters.AssertCalls(1, 0);
            }

            counters.IdentityError = null;
            counters.Reset();
            (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
        }
    }

    [Fact]
    public async Task Non_interaction_host_origin_identity_and_size_precedence_is_unchanged()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        AdmissionCounters counters = new();
        AdmissionSource source = new(peer.Runtime, new AdmissionCases(peer.Session.UseCases, counters));
        await using CatalogPeerHost server = new(source, (_, _, _) => { });
        await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
        string token = grant.TakeSecret()!;
        string before = await ItemWriteState(_library.ConnectionFactory);
        using HttpClient http = new();
        string body = new(' ', CatalogPeerProtocol.MaxRequestBytes + 1);
        counters.IdentityOverride = LibraryId.New();
        counters.Reset();
        AssertAdmission(
            await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, "invalid", body, "example.com"),
            403, CatalogPeerProtocol.Unauthorized);
        counters.AssertCalls(0, 0);
        AssertAdmission(
            await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, "invalid", body, origin: true),
            403, CatalogPeerProtocol.Unauthorized);
        counters.AssertCalls(0, 0);
        AssertAdmission(await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, "invalid", body),
            401, CatalogPeerProtocol.Unauthorized);
        counters.AssertCalls(0, 0);
        AssertAdmission(await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, token, body), 401,
            CatalogPeerProtocol.Unauthorized);
        counters.AssertCalls(1, 0);
        counters.IdentityOverride = null;
        counters.Reset();
        AssertAdmission(await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, token, body), 413,
            CatalogPeerProtocol.InvalidRequest);
        counters.AssertCalls(1, 0);
        counters.Reset();
        AssertAdmission(await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, token, "{"), 400,
            CatalogPeerProtocol.InvalidRequest);
        counters.AssertCalls(1, 0);
        counters.Reset();
        source.Absent = true;
        AssertAdmission(await AdmissionSend(http, server.Endpoint!, CatalogPeerProtocol.BrowsePath, token, body), 503,
            SessionErrorCodes.Unavailable);
        counters.AssertCalls(0, 0);
        (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
    }

    private static async Task<(int Status, string Code)> AdmissionSend(HttpClient http, string endpoint, string path,
        string token, string body, string? host = null, bool origin = false)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.ExpectContinue =
            true; // Match the production interaction client: early 401/413 need not drain an unaccepted body.
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        if (origin)
        {
            request.Headers.Add("Origin", "https://untrusted.invalid");
        }

        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.SendAsync(request);
        string reply = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, JsonNode.Parse(reply)!["errorCode"]!.GetValue<string>());
    }

    private static void AssertAdmission((int Status, string Code) result, int status, string code)
    {
        result.Status.Should().Be(status);
        result.Code.Should().Be(code);
    }

    public sealed class AdmissionCounters
    {
        public int Catalog;
        public int Data;
        public LibraryId? IdentityOverride;
        public string? IdentityError;

        public void Reset()
        {
            Catalog = 0;
            Data = 0;
        }

        public void AssertCalls(int catalog, int data)
        {
            Volatile.Read(ref Catalog).Should().Be(catalog);
            Volatile.Read(ref Data).Should().Be(data);
        }
    }

    private sealed class AdmissionSource(ILibraryRequestSource inner, ILibraryUseCases cases) : ILibraryRequestSource
    {
        public bool Absent;
        public long Generation => inner.Generation;
        public bool IsAvailable => !Absent && inner.IsAvailable;

        public ILibraryRequestLease? TryAcquire()
        {
            ILibraryRequestLease? lease = Absent ? null : inner.TryAcquire();
            return lease is null ? null : new AdmissionLease(lease, cases);
        }
    }

    private sealed class AdmissionLease(ILibraryRequestLease inner, ILibraryUseCases cases) : ILibraryRequestLease
    {
        public ILibraryUseCases UseCases => cases;
        public long Generation => inner.Generation;
        public bool IsCurrent => inner.IsCurrent;
        public CancellationToken Invalidation => inner.Invalidation;

        public void Dispose()
        {
            inner.Dispose();
        }
    }

    private sealed class AdmissionCases : ILibraryUseCases
    {
        private readonly ILibraryUseCases _inner;

        public AdmissionCases(ILibraryUseCases inner, AdmissionCounters counters)
        {
            _inner = inner;
            Catalog = AdmissionProxy<ILibraryCatalogUseCases>(inner.Catalog, counters);
            ItemRead = AdmissionProxy<ILibraryItemReadUseCases>(inner.ItemRead, counters);
            DocumentPageRead = AdmissionProxy<IDocumentPageReadUseCases>(inner.DocumentPageRead, counters);
            ItemWrite = AdmissionProxy<ILibraryItemWriteUseCases>(inner.ItemWrite, counters);
        }

        public LibrarySessionKind Kind => _inner.Kind;
        public LibrarySessionCapabilities Capabilities => _inner.Capabilities;
        public ICitationUseCases Citations => _inner.Citations;
        public IWebCaptureService Capture => _inner.Capture;
        public ILibraryCatalogUseCases Catalog { get; }
        public ILibraryItemReadUseCases ItemRead { get; }
        public IDocumentPageReadUseCases DocumentPageRead { get; }
        public ILibraryItemWriteUseCases ItemWrite { get; }
    }

    private static T AdmissionProxy<T>(T target, AdmissionCounters counters) where T : class
    {
        T proxy = DispatchProxy.Create<T, AdmissionGuard>();
        AdmissionGuard guard = (AdmissionGuard)(object)proxy;
        guard.Target = target;
        guard.Counts = counters;
        return proxy;
    }

    public class AdmissionGuard : DispatchProxy
    {
        internal object Target = null!;
        public AdmissionCounters Counts = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(ILibraryCatalogUseCases.GetIdentityAsync))
            {
                Interlocked.Increment(ref Counts.Catalog);
                return Counts.IdentityError is { } code
                    ? Task.FromResult(Result<LibraryCatalogIdentity>.Failure(code, "Identity unavailable"))
                    : Identity((ILibraryCatalogUseCases)Target, Counts.IdentityOverride, (CancellationToken)args![0]!);
            }

            Interlocked.Increment(ref Counts.Data);
            throw new InvalidOperationException("Rejected admission reached a data operation.");
        }

        private static async Task<Result<LibraryCatalogIdentity>> Identity(ILibraryCatalogUseCases target,
            LibraryId? identity, CancellationToken token)
        {
            Result<LibraryCatalogIdentity> value = await target.GetIdentityAsync(token);
            return value.IsSuccess && identity is { } id
                ? Result<LibraryCatalogIdentity>.Success(value.Value with { LibraryId = id })
                : value;
        }
    }
}
