using System.Security.Cryptography;
using System.Text;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;

namespace Patchouli.Host.Remote;

internal sealed class CatalogPeerCredentials(TimeProvider clock, int requestsPerMinute)
{
    private readonly object _gate = new();
    private readonly List<Grant> _grants = [];

    internal CatalogPeerCredentialGrant Issue(LibraryId library, TimeSpan lifetime)
    {
        if (lifetime < TimeSpan.FromSeconds(1) || lifetime > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        lock (_gate)
        {
            DateTimeOffset now = clock.GetUtcNow();
            _grants.RemoveAll(grant => grant.Revoked || grant.Expires <= now);
            if (_grants.Count >= 256)
            {
                throw new InvalidOperationException("Credential capacity reached.");
            }

            string token = "pc1." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
            DateTimeOffset expiry = now.Add(lifetime);
            string handle = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            _grants.Add(new Grant(handle, SHA256.HashData(Encoding.UTF8.GetBytes(token)), library, expiry, now));
            return new CatalogPeerCredentialGrant(handle, token, expiry);
        }
    }

    internal Grant? Authenticate(string token)
    {
        if (token.Length is < 1 or > 128)
        {
            return null;
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        lock (_gate)
        {
            Grant? match = null;
            foreach (Grant grant in _grants)
            {
                if (CryptographicOperations.FixedTimeEquals(digest, grant.Digest))
                {
                    match = grant;
                }
            }

            return match is not null && !match.Revoked && match.Expires > clock.GetUtcNow() ? match : null;
        }
    }

    internal bool Validate(Grant grant, LibraryId library)
    {
        lock (_gate)
        {
            return !grant.Revoked && grant.Expires > clock.GetUtcNow() && grant.Library == library;
        }
    }

    internal bool Admit(Grant grant)
    {
        lock (_gate)
        {
            DateTimeOffset now = clock.GetUtcNow();
            if (now - grant.Window >= TimeSpan.FromMinutes(1))
            {
                grant.Window = now;
                grant.Requests = 0;
            }

            return ++grant.Requests <= requestsPerMinute;
        }
    }

    internal CatalogPeerRevokeResult Revoke(string handle)
    {
        Grant[] revoked;
        lock (_gate)
        {
            revoked = _grants.Where(grant => string.Equals(grant.Handle, handle, StringComparison.Ordinal)).ToArray();
            foreach (Grant grant in revoked)
            {
                grant.Revoked = true;
            }
        }

        foreach (Grant grant in revoked)
        {
            grant.Invalidated.Cancel();
        }

        // Deliberately indistinguishable for unknown, expired and already-revoked handles.
        return CatalogPeerRevokeResult.Completed;
    }

    internal void Clear()
    {
        Grant[] outgoing;
        lock (_gate)
        {
            outgoing = _grants.ToArray();
            _grants.Clear();
            foreach (Grant grant in outgoing)
            {
                grant.Revoked = true;
            }
        }

        foreach (Grant grant in outgoing)
        {
            grant.Invalidated.Cancel();
        }
    }

    internal bool AdmitUpload(Grant grant, long length)
    {
        lock (_gate)
        {
            DateTimeOffset now = clock.GetUtcNow();
            if (now - grant.UploadWindow >= TimeSpan.FromHours(1))
            {
                grant.UploadWindow = now;
                grant.UploadBytes = 0;
            }

            if (grant.UploadActive ||
                length > Patchouli.Remote.PeerPdfUploadProtocol.CredentialQuota - grant.UploadBytes)
            {
                return false;
            }

            grant.UploadBytes += length;
            grant.UploadActive = true;
            return true;
        }
    }

    internal void EndUpload(Grant grant)
    {
        lock (_gate)
        {
            grant.UploadActive = false;
        }
    }

    internal bool AdmitInteraction(Grant grant)
    {
        lock (_gate)
        {
            if (grant.Interactions >= 2)
            {
                return false;
            }

            grant.Interactions++;
            return true;
        }
    }

    internal void EndInteraction(Grant grant)
    {
        lock (_gate)
        {
            grant.Interactions--;
        }
    }

    internal sealed class Grant(
        string handle,
        byte[] digest,
        LibraryId library,
        DateTimeOffset expires,
        DateTimeOffset window)
    {
        internal CancellationTokenSource Invalidated { get; } = new();
        internal string Handle { get; } = handle;
        internal byte[] Digest { get; } = digest;
        internal LibraryId Library { get; } = library;
        internal DateTimeOffset Expires { get; } = expires;
        internal bool Revoked { get; set; }
        internal DateTimeOffset Window { get; set; } = window;
        internal int Requests { get; set; }
        internal DateTimeOffset UploadWindow { get; set; } = window;
        internal long UploadBytes { get; set; }
        internal bool UploadActive { get; set; }
        internal int Interactions { get; set; }
    }
}
