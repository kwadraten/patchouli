using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Patchouli.Core.Results;

namespace Patchouli.Host.Import;

/// <summary>
/// Host-internal upload port shared by remote imports and Connector attachments. It never registers
/// a FileAsset: callers must finish domain validation before consuming the verified file. Neither a
/// client-supplied filename nor a peer path is used as a filesystem path.
/// </summary>
internal sealed class UploadStagingService
{
    public const long DefaultMaxBytes = 2L * 1024 * 1024 * 1024;
    private const int HeaderLength = 1024;
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly SemaphoreSlim _slots;
    private readonly Action<Exception>? _reportCleanupFailure;

    public UploadStagingService(string directory, long maxBytes = DefaultMaxBytes, int maxConcurrent = 4,
        Action<Exception>? reportCleanupFailure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrent);
        _directory = Path.GetFullPath(directory);
        _maxBytes = maxBytes;
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _reportCleanupFailure = reportCleanupFailure;
    }

    public async Task<Result<StagedUpload>> StageAsync(Stream source, UploadDescription description,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(description);
        cancellationToken.ThrowIfCancellationRequested();
        string? validation = ValidateDescription(description);
        if (validation is not null)
        {
            return Failure(validation);
        }

        if (!_slots.Wait(0, cancellationToken))
        {
            return Failure(UploadErrors.Busy);
        }

        StagedUpload? staged = null;
        bool transferred = false;
        try
        {
            Directory.CreateDirectory(_directory);
            // A configured staging root must not itself redirect writes to another location.
            if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
            {
                return Failure(UploadErrors.StorageUnavailable);
            }

            string id = Guid.NewGuid().ToString("N");
            string path = Path.Combine(_directory, id + ".upload");
            await using (FileStream destination = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                staged = new StagedUpload(path, description, _slots, _reportCleanupFailure);
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                byte[] header = new byte[HeaderLength];
                int headerCount = 0;
                long length = 0;
                try
                {
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
                    {
                        // Both the configured bound and the declared size are enforced while reading,
                        // including non-seekable streams. No unbounded CopyTo/ReadToEnd is used.
                        if (read > _maxBytes - length)
                        {
                            return Failure(UploadErrors.TooLarge);
                        }

                        if (read > description.Length - length)
                        {
                            return Failure(UploadErrors.LengthMismatch);
                        }

                        int prefix = Math.Min(read, HeaderLength - headerCount);
                        buffer.AsSpan(0, prefix).CopyTo(header.AsSpan(headerCount));
                        headerCount += prefix;
                        hash.AppendData(buffer, 0, read);
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        length += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (length != description.Length)
                {
                    return Failure(UploadErrors.LengthMismatch);
                }

                string? contentError = ValidateContent(header.AsSpan(0, headerCount), description.MediaType);
                if (contentError is not null)
                {
                    return Failure(contentError);
                }

                byte[] digest = hash.GetHashAndReset();
                if (description.Sha256 is { } expected &&
                    !CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(expected)))
                {
                    return Failure(UploadErrors.HashMismatch);
                }

                staged.Sha256 = Convert.ToHexStringLower(digest);
                await destination.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
            return Result<StagedUpload>.Success(staged);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // No filesystem paths or native error messages cross this port's result boundary.
            return Failure(UploadErrors.StorageUnavailable);
        }
        finally
        {
            if (!transferred)
            {
                if (staged is not null)
                {
                    // A cleanup failure is not a successful upload. Dispose reports it separately and
                    // throws a sanitized exception rather than hiding a leftover staging file.
                    await staged.DisposeAsync();
                }
                else
                {
                    _slots.Release();
                }
            }
        }
    }

    private string? ValidateDescription(UploadDescription description)
    {
        string name = description.FileName;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." ||
            name.EndsWith('.') || name.EndsWith(' ') || name.Any(static c => char.IsControl(c) ||
                                                                             c is '/' or '\\' or ':' or '<' or '>'
                                                                                 or '"' or '|' or '?' or '*'))
        {
            return UploadErrors.InvalidFileName;
        }

        if (description.MediaType is not ("application/pdf" or "text/html") ||
            name.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
        {
            return UploadErrors.UnsupportedAttachment;
        }

        if (description.Length <= 0)
        {
            return UploadErrors.LengthMismatch;
        }

        if (description.Length > _maxBytes)
        {
            return UploadErrors.TooLarge;
        }

        if (description.Sha256 is { } sha && (sha.Length != 64 || sha.Any(static c => !Uri.IsHexDigit(c))))
        {
            return UploadErrors.InvalidHash;
        }

        return null;
    }

    private static string? ValidateContent(ReadOnlySpan<byte> header, string mediaType)
    {
        // EPUB/ZIP is never treated as an opaque attachment, even with a forged PDF/HTML MIME.
        if (header.Length >= 4 && header[0] == 'P' && header[1] == 'K' &&
            header[2] is 3 or 5 or 7 && header[3] is 4 or 6 or 8)
        {
            return UploadErrors.UnsupportedAttachment;
        }

        if (mediaType == "application/pdf")
        {
            return header.StartsWith("%PDF-"u8) ? null : UploadErrors.MimeMismatch;
        }

        ReadOnlySpan<char> text = Encoding.UTF8.GetString(header).AsSpan().TrimStart('\uFEFF').TrimStart();
        return text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            ? null
            : UploadErrors.MimeMismatch;
    }

    private static Result<StagedUpload> Failure(string code)
    {
        return Result<StagedUpload>.Failure(code, code switch
        {
            UploadErrors.Busy => "Too many uploads are in progress; retry after one completes.",
            UploadErrors.TooLarge => "The upload exceeds the supported size limit.",
            UploadErrors.LengthMismatch => "The upload length does not match its declared length.",
            UploadErrors.HashMismatch => "The upload does not match its declared SHA-256 digest.",
            UploadErrors.InvalidHash => "A SHA-256 digest must contain exactly 64 hexadecimal characters.",
            UploadErrors.InvalidFileName => "A safe filename without directory components is required.",
            UploadErrors.UnsupportedAttachment => "This attachment format is not supported.",
            UploadErrors.MimeMismatch => "The attachment bytes do not match the declared media type.",
            _ => "Upload staging storage is unavailable."
        });
    }
}

internal sealed record UploadDescription(string FileName, string MediaType, long Length, string? Sha256 = null);

/// <summary>
/// Host-only verified file lease, not a serialized application result. Disposing always deletes the
/// temporary file; a consumer must copy it into managed storage before releasing this lease.
/// </summary>
internal sealed class StagedUpload : IAsyncDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly Action<Exception>? _reportCleanupFailure;
    private int _disposed;

    public StagedUpload(string localPath, UploadDescription description, SemaphoreSlim slots,
        Action<Exception>? reportCleanupFailure)
    {
        LocalPath = localPath;
        Description = description;
        _slots = slots;
        _reportCleanupFailure = reportCleanupFailure;
    }

    public string LocalPath { get; }
    public UploadDescription Description { get; }
    public string Sha256 { get; internal set; } = string.Empty;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            File.Delete(LocalPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _reportCleanupFailure?.Invoke(exception);
            throw new IOException("STAGING_CLEANUP_FAILED: the temporary upload could not be removed.");
        }
        finally
        {
            _slots.Release();
        }

        return ValueTask.CompletedTask;
    }
}

internal static class UploadErrors
{
    public const string Busy = "UPLOAD_BUSY";
    public const string TooLarge = "REQUEST_TOO_LARGE";
    public const string LengthMismatch = "CONTENT_LENGTH_MISMATCH";
    public const string HashMismatch = "CONTENT_HASH_MISMATCH";
    public const string InvalidHash = "INVALID_CONTENT_HASH";
    public const string InvalidFileName = "INVALID_FILE_NAME";
    public const string UnsupportedAttachment = "UNSUPPORTED_ATTACHMENT";
    public const string MimeMismatch = "MIME_MISMATCH";
    public const string StorageUnavailable = "STAGING_UNAVAILABLE";
}
