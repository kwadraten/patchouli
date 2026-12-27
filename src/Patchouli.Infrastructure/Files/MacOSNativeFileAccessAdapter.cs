using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Core.Results;

namespace Patchouli.Infrastructure.Files;

/// <summary>
/// macOS-specific file access adapter that resolves Finder aliases and materializes
/// iCloud Drive placeholders before Patchouli reads PDF files.
/// </summary>
public sealed class MacOSNativeFileAccessAdapter : INativeFileAccessAdapter
{
    private const int DefaultNativeCallTimeoutMs = 3000;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(10);
    private readonly IMacOSFileSystemInterop _interop;
    private readonly TimeSpan _nativeCallTimeout;

    public MacOSNativeFileAccessAdapter()
        : this(new PInvokeMacOSFileSystemInterop(), TimeSpan.FromMilliseconds(DefaultNativeCallTimeoutMs))
    {
    }

    internal MacOSNativeFileAccessAdapter(IMacOSFileSystemInterop interop, TimeSpan nativeCallTimeout)
    {
        _interop = interop;
        _nativeCallTimeout = nativeCallTimeout;
    }

    internal static async Task<Result<string>> PrepareImportAsync(string path, CancellationToken cancellationToken,
        FileImportRequest? request = null)
    {
        string logical = FileLocalityClassifier.LogicalPdfPath(path) ?? path;
        if (logical != path && File.Exists(logical))
        {
            if (File.Exists(path) || !FileLocalityClassifier.Assess(logical).IsCloudPath)
            {
                return Result<string>.Failure(FileImportErrorCodes.PathNotFound,
                    $"No matching iCloud placeholder. Retry with '{Path.GetFileName(logical)}'.");
            }
        }

        if (request?.AuthorizeKindAsync is not null)
        {
            FileLocalityAssessment locality = FileLocalityClassifier.Assess(logical);
            if (locality.Readiness != FileLocalityReadiness.CloudUnready)
            {
                return Result<string>.Success(logical);
            }

            if (!locality.IsCloudPath)
            {
                return Result<string>.Failure(File.Exists(logical)
                    ? FileImportErrorCodes.UnreadableFile
                    : FileImportErrorCodes.PathNotFound, "The local file is unavailable.");
            }

            Result permission = await AuthorizeDownloadAsync(logical, request.Kind, request.AuthorizeKindAsync);
            if (permission.IsFailure)
            {
                return Result<string>.Failure(permission.ErrorCode!, permission.ErrorMessage!);
            }
        }

        NativeFileMaterialization result = await new MacOSNativeFileAccessAdapter()
            .MaterializeFileAsync(logical, cancellationToken);
        return result.IsAvailable
            ? Result<string>.Success(logical)
            : Result<string>.Failure(result.FailureCode == "not_found"
                ? FileImportErrorCodes.PathNotFound
                : result.FailureCode!, result.FailureReason!);
    }

    internal static async Task<Result> AuthorizeDownloadAsync(string path, string? kind,
        Func<LocalImportKind, Task<Result>> authorize)
    {
        if (!FileContentSniffer.TryParseKind(kind, out LocalImportKind requested))
        {
            return Result.Failure(AppErrorCodes.InvalidArgument, "kind must be \"pdf\" or \"csl\".");
        }

        LocalImportKind inferred = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pdf" => LocalImportKind.Pdf,
            ".csl" => LocalImportKind.Csl,
            _ => LocalImportKind.Unknown
        };
        if (inferred != LocalImportKind.Unknown && (requested == LocalImportKind.Unknown || requested == inferred))
        {
            return await authorize(inferred);
        }

        Result pdf = await authorize(LocalImportKind.Pdf);
        return pdf.IsFailure ? pdf : await authorize(LocalImportKind.Csl);
    }

    public async ValueTask<NativeDirectoryResolution> ResolveDirectoryAsync(string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            MacOSNativeCallResult result = await RunNativeCall(() => _interop.ResolvePath(path),
                cancellationToken);
            return result.Code == 0
                ? new NativeDirectoryResolution(result.Path ?? path)
                : new NativeDirectoryResolution(null,
                    result.Code == -2 ? "access_denied" : "io_error", result.Error);
        }
        catch (TimeoutException)
        {
            return new NativeDirectoryResolution(null, "resolve_timeout",
                $"Directory resolution timed out after {_nativeCallTimeout.TotalMilliseconds:0} ms: {path}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new NativeDirectoryResolution(null, PortableNativeFileAccessAdapter.Classify(exception),
                exception.Message);
        }
    }

    public async ValueTask<NativeFileMaterialization> MaterializeFileAsync(string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            MacOSNativeCallResult result = await RunNativeCall(() => _interop.MaterializeFile(path),
                cancellationToken);
            if (result.Code == 1)
            {
                using CancellationTokenSource timeout =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(DownloadTimeout);
                try
                {
                    do
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
                        result = await RunNativeCall(() => _interop.FileStatus(path), timeout.Token);
                    } while (result.Code == 1);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return new NativeFileMaterialization(false, FileLocalityCodes.ICloudDownloadPending,
                        $"iCloud download is still pending: {path}");
                }
            }

            return result.Code switch
            {
                0 or 2 => new NativeFileMaterialization(true),
                -2 => new NativeFileMaterialization(false, "access_denied", result.Error),
                -3 => new NativeFileMaterialization(false, "not_found", result.Error),
                -4 => new NativeFileMaterialization(false, "icloud_not_downloaded", result.Error),
                _ => new NativeFileMaterialization(false, "io_error", result.Error)
            };
        }
        catch (TimeoutException)
        {
            return new NativeFileMaterialization(false, "icloud_not_downloaded",
                $"File materialization timed out after {_nativeCallTimeout.TotalMilliseconds:0} ms: {path}");
        }
    }

    private async Task<MacOSNativeCallResult> RunNativeCall(Func<MacOSNativeCallResult> call,
        CancellationToken cancellationToken)
    {
        // Native Foundation calls cannot be cancelled once entered; run them on a background
        // thread and bound the wait instead. On timeout the abandoned task may stay blocked
        // inside the OS call until process exit. That leak is bounded by the number of wedged
        // paths and only occurs when the OS call itself hangs (dead Finder alias, unreachable
        // network volume, pending TCC handling).
        return await Task.Run(call, cancellationToken).WaitAsync(_nativeCallTimeout, cancellationToken);
    }
}
