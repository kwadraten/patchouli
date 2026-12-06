using System.Security.Cryptography;
using System.Text;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;

namespace Patchouli.Host.Remote;

[Flags]
public enum CatalogPeerScope
{
    None = 0,
    Read = 1 << 0,
    ItemWrite = 1 << 1,
    PageEdit = 1 << 2,
    FileImport = 1 << 3,
    BibliographyImport = 1 << 4,
    WebCapture = 1 << 5,
    TranslationInvocation = 1 << 6,
    All = Read | ItemWrite | PageEdit | FileImport | BibliographyImport | WebCapture | TranslationInvocation
}

internal sealed class CatalogPeerCredentials(TimeProvider clock, int requestsPerMinute)
{
    private readonly object _gate = new();
    private readonly List<Grant> _grants = [];
    private (Grant Grant, string Token)? _persistent;

    internal string? PersistentToken
    {
        get
        {
            lock (_gate)
            {
                return _persistent?.Token;
            }
        }
    }

    internal bool PersistentReadOnly
    {
        get
        {
            lock (_gate)
            {
                return _persistent?.Grant.Scope == CatalogPeerScope.Read;
            }
        }
    }

    internal CatalogPeerCredentialGrant Issue(LibraryId library, TimeSpan lifetime)
    {
        return Issue(library, lifetime, CatalogPeerScope.All);
    }

    internal CatalogPeerCredentialGrant Issue(LibraryId library, TimeSpan lifetime, CatalogPeerScope scope)
    {
        if (lifetime < TimeSpan.FromSeconds(1) || lifetime > TimeSpan.FromDays(365))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        if ((scope & ~CatalogPeerScope.All) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scope));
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
            _grants.Add(new Grant(handle, SHA256.HashData(Encoding.UTF8.GetBytes(token)), library, expiry, now, scope));
            return new CatalogPeerCredentialGrant(handle, token, expiry);
        }
    }

    internal static void ValidatePersistentToken(string? token)
    {
        if (!string.IsNullOrWhiteSpace(token) && token.Length > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(token),
                "A persistent token can contain at most 128 characters.");
        }
    }

    internal void SetPersistent(LibraryId library, string? token, CatalogPeerScope scope)
    {
        ValidatePersistentToken(token);
        if ((scope & ~CatalogPeerScope.All) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scope));
        }

        Grant? outgoing;
        Grant[] superseded = [];
        lock (_gate)
        {
            outgoing = _persistent?.Grant;
            if (string.IsNullOrWhiteSpace(token))
            {
                _persistent = null;
            }
            else
            {
                if (outgoing is not null && outgoing.Library == library && outgoing.Scope == scope &&
                    string.Equals(_persistent?.Token, token, StringComparison.Ordinal))
                {
                    return;
                }

                byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
                _persistent = (new Grant("", digest, library, DateTimeOffset.MaxValue, clock.GetUtcNow(), scope),
                    token);
                // A token promoted to persistent must lose its old scope when it is rotated or cleared.
                superseded = _grants.Where(grant => !grant.Revoked &&
                                                    CryptographicOperations.FixedTimeEquals(digest, grant.Digest))
                    .ToArray();
                foreach (Grant grant in superseded)
                {
                    grant.Revoked = true;
                }
            }

            if (outgoing is not null)
            {
                outgoing.Revoked = true;
            }
        }

        outgoing?.Invalidated.Cancel();
        foreach (Grant grant in superseded)
        {
            grant.Invalidated.Cancel();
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

            if (_persistent is { Grant: var persistent } &&
                CryptographicOperations.FixedTimeEquals(digest, persistent.Digest))
            {
                match = persistent;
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
            outgoing = _persistent is { Grant: var persistent } ? [.. _grants, persistent] : _grants.ToArray();
            _persistent = null;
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
        internal Grant(string handle, byte[] digest, LibraryId library, DateTimeOffset expires, DateTimeOffset window,
            CatalogPeerScope scope)
            : this(handle, digest, library, expires, window)
        {
            Scope = scope;
        }

        internal CancellationTokenSource Invalidated { get; } = new();
        internal string Handle { get; } = handle;
        internal byte[] Digest { get; } = digest;
        internal LibraryId Library { get; } = library;
        internal DateTimeOffset Expires { get; } = expires;
        internal CatalogPeerScope Scope { get; } = CatalogPeerScope.All;

        internal bool Allows(CatalogPeerScope scope)
        {
            return (Scope & scope) == scope;
        }

        internal bool Revoked { get; set; }
        internal DateTimeOffset Window { get; set; } = window;
        internal int Requests { get; set; }
        internal DateTimeOffset UploadWindow { get; set; } = window;
        internal long UploadBytes { get; set; }
        internal bool UploadActive { get; set; }
        internal int Interactions { get; set; }
    }
}
