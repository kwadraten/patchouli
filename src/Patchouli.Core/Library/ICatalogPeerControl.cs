namespace Patchouli.Core.Library;

public enum CatalogPeerState
{
    Stopped,
    Listening,
    Error
}

public sealed record CatalogPeerStatus(
    CatalogPeerState State,
    string? Endpoint,
    int ActiveRequests,
    string? ErrorCode = null);

public enum CatalogPeerRevokeResult
{
    Completed
}

/// <summary>Local delivery only. The secret can be consumed once and is never a serializable property.</summary>
public sealed class CatalogPeerCredentialGrant(string handle, string secret, DateTimeOffset expiresAt)
{
    private string? _secret = secret;
    public string Handle { get; } = handle;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public string? TakeSecret()
    {
        return Interlocked.Exchange(ref _secret, null);
    }

    public override string ToString()
    {
        return "Catalog peer credential grant (redacted)";
    }
}

/// <summary>Controls this device's own loopback sharing listener, never a peer's settings.</summary>
public interface ICatalogPeerControl
{
    CatalogPeerStatus Status { get; }
    string? PersistentToken { get; }
    bool PersistentReadOnly { get; }
    Task StartAsync(int port, CancellationToken cancellationToken = default);
    Task StopAsync();

    Task<CatalogPeerCredentialGrant> IssueCredentialAsync(TimeSpan lifetime,
        CancellationToken cancellationToken = default);

    Task<CatalogPeerCredentialGrant> IssueCredentialAsync(TimeSpan lifetime, bool readOnly,
        CancellationToken cancellationToken = default);

    Task SetPersistentCredentialAsync(string? token, bool readOnly = false,
        CancellationToken cancellationToken = default);

    CatalogPeerRevokeResult RevokeCredential(string handle);
}
