using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;

namespace Patchouli.Remote;

public sealed record PeerPdfUploadMetadata(
    LibraryId LibraryId,
    Guid OperationId,
    string FileName,
    long Length,
    string Sha256,
    PeerCaptureAttachment? Attachment = null);

public static class PeerPdfUploadProtocol
{
    public const string Path = "/peer/catalog/v1/import/pdf";
    public const string Header = "X-Patchouli-Upload";
    public const long MaxBytes = 64L * 1024 * 1024;
    public const long CredentialQuota = 256L * 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public static string SafeName(string name)
    {
        string basename = name.Replace('\\', '/').Split('/').Last();
        string safe = new(basename.Where(c =>
                !char.IsControl(c) &&
                c is not ':' and not '<' and not '>' and not '"' and not '|' and not '?' and not '*')
            .Take(180).ToArray());
        safe = safe.Trim(' ', '.');
        if (safe.Length == 0)
        {
            safe = "upload";
        }

        return safe.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? safe : safe + ".pdf";
    }

    public static PeerImportOperation Operation(PeerPdfUploadMetadata metadata)
    {
        string canonical = JsonSerializer.Serialize(new
        {
            Version = 1, metadata.LibraryId, FileName = SafeName(metadata.FileName),
            metadata.Length, Sha256 = metadata.Sha256.ToLowerInvariant()
        });
        return new PeerImportOperation(metadata.OperationId,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
    }
}
