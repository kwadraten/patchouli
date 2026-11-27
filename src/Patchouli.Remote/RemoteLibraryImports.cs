using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Import;

namespace Patchouli.Remote;

/// <summary>One bounded upload mechanism shared by PDF import and capture attachments.</summary>
internal sealed class RemoteLibraryImports(
    HttpClient client,
    Func<LibraryId> library,
    Func<string?> unavailable) : ILibraryImportUseCases
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private int _active;
    private TaskCompletionSource? _drained;

    public async Task<Result<FileImportResult>> AddFileAsync(LibraryAddRequest request,
        CancellationToken cancellationToken = default)
    {
        string? kind = request.Kind?.Trim().ToLowerInvariant();
        if (kind is not (null or "pdf" or "csl"))
        {
            return Result<FileImportResult>.Failure(FileImportErrorCodes.UnsupportedFormat,
                "Supported add kinds are pdf and csl.");
        }

        bool csl = kind == "csl" || (kind is null && string.Equals(Path.GetExtension(request.LocalPath), ".csl",
            StringComparison.OrdinalIgnoreCase));
        LibraryImportKinds required = csl ? LibraryImportKinds.Csl : LibraryImportKinds.Pdf;
        if ((request.AllowedKinds & required) == 0)
        {
            return Result<FileImportResult>.Failure(AppErrorCodes.UnsupportedOperation,
                "add is disabled for this domain by the host's MCP permissions.");
        }

        if (csl)
        {
            return Result<FileImportResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "Remote CSL file upload is unavailable.");
        }

        Result<LibraryFileImportOutcome> result =
            await ImportFileAsync(new LibraryFileImportRequest(request.LocalPath, request.OperationId),
                cancellationToken);
        if (result.IsFailure)
        {
            return Result<FileImportResult>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        LibraryFileImportOutcome value = result.Value;
        return Result<FileImportResult>.Success(new FileImportResult(true, LocalImportKind.Pdf, value.Reused,
            value.SourceDisposition == LocalSourceDisposition.Moved, $"patchouli://items/{value.ItemId}.yml",
            $"patchouli://texts/{value.DocumentInstanceId}/", null, value.PageCount, value.ImportStatus, "ingested", [],
            null));
    }

    public Task<Result<LibraryFileImportOutcome>> ImportFileAsync(LibraryFileImportRequest request,
        CancellationToken cancellationToken = default)
    {
        return UploadAsync<LibraryFileImportOutcome>(request.LocalPath, null, request.OperationId, null, value =>
            value.ItemId.Value != Guid.Empty && value.DocumentInstanceId.Value != Guid.Empty &&
            value.Watermark.LibraryId == library() && value.Watermark.LibraryRevision >= 0 && value.PageCount > 0 &&
            value.SourceDisposition == LocalSourceDisposition.Unchanged && value.PlacedInManagedRoot &&
            value.ImportStatus is "imported" or "imported_with_page_failures" or "already_imported"
                or "already_imported_deleted", cancellationToken);
    }

    internal Task<Result<WebCaptureAttachmentResult>> UploadCaptureAttachmentAsync(WebCaptureAttachmentRequest request,
        CancellationToken token)
    {
        return UploadAsync<WebCaptureAttachmentResult>(request.File.LocalPath, request.File.FileName,
            Guid.CreateVersion7(),
            new PeerCaptureAttachment(request.SessionId, request.ParentSourceKey), value =>
                value.ItemId.Value != Guid.Empty &&
                value.DocumentInstanceId.Value != Guid.Empty &&
                value.PageCount >= 0 && (value.AlreadyPresent || value.PageCount > 0) &&
                value.SaveStatus == "ingested", token);
    }

    private async Task<Result<T>> UploadAsync<T>(string localPath, string? fileName, Guid operation,
        PeerCaptureAttachment? attachment, Func<T, bool> valid, CancellationToken cancellationToken) where T : class
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested)
            {
                return Failure<T>(SessionErrorCodes.Unavailable);
            }

            _active++;
        }

        bool sending = false;
        try
        {
            if (unavailable() is { } error)
            {
                return Failure<T>(error);
            }

            if (client.DefaultRequestHeaders.Authorization is null)
            {
                return Failure<T>(SessionErrorCodes.AuthenticationFailed);
            }

            using CancellationTokenSource stop =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            stop.CancelAfter(PeerPdfUploadProtocol.Timeout);
            await using FileStream file = new(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = file.Length;
            if (length > PeerPdfUploadProtocol.MaxBytes)
            {
                return Failure<T>(LibraryImportErrors.TooLarge);
            }

            if (length <= 0)
            {
                return Failure<T>(LibraryImportErrors.LengthMismatch);
            }

            // Both passes stream one read-only locked handle; neither loads the file whole nor changes its source.
            string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, stop.Token));
            file.Position = 0;
            PeerPdfUploadMetadata metadata = new(library(), operation, fileName ?? Path.GetFileName(localPath), length,
                hash, attachment);
            if (PeerImportReplayPolicy.Validate(PeerPdfUploadProtocol.Operation(metadata), DateTimeOffset.UtcNow) is
                { } invalid)
            {
                return Failure<T>(invalid);
            }

            using HttpRequestMessage message = new(HttpMethod.Post, PeerPdfUploadProtocol.Path);
            message.Headers.ExpectContinue = true;
            message.Headers.Add(PeerPdfUploadProtocol.Header,
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(metadata, CatalogPeerProtocol.Json)));
            message.Content = new StreamContent(file, 64 * 1024);
            message.Content.Headers.ContentLength = length;
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            sending = true;
            using HttpResponseMessage response =
                await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, stop.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Failure<T>(SessionErrorCodes.AuthenticationFailed);
            }

            await using Stream body = await response.Content.ReadAsStreamAsync(stop.Token);
            using MemoryStream bounded = new();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await body.ReadAsync(buffer, stop.Token)) != 0)
            {
                if (bounded.Length + count > CatalogPeerProtocol.MaxResponseBytes)
                {
                    return Failure<T>(SessionErrorCodes.InvalidResponse);
                }

                await bounded.WriteAsync(buffer.AsMemory(0, count), stop.Token);
            }

            CatalogPeerReply<T>? reply =
                JsonSerializer.Deserialize<CatalogPeerReply<T>>(bounded.GetBuffer().AsSpan(0, (int)bounded.Length),
                    CatalogPeerProtocol.Json);
            if (reply is { Value: null, ErrorCode: { } code })
            {
                return Failure<T>(IsSafeError(code) ? code : SessionErrorCodes.InvalidResponse);
            }

            if (!response.IsSuccessStatusCode || reply is not { Value: { } value, ErrorCode: null } || !valid(value))
            {
                return Failure<T>(SessionErrorCodes.InvalidResponse);
            }

            return Result<T>.Success(value);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure<T>(_shutdown.IsCancellationRequested
                ? SessionErrorCodes.Unavailable
                : SessionErrorCodes.Timeout);
        }
        catch (HttpRequestException)
        {
            return Failure<T>(SessionErrorCodes.Disconnected);
        }
        catch (IOException) when (sending)
        {
            return Failure<T>(SessionErrorCodes.Disconnected);
        }
        catch (JsonException)
        {
            return Failure<T>(SessionErrorCodes.InvalidResponse);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            return Failure<T>(LibraryImportErrors.InvalidFile);
        }
        finally
        {
            lock (_gate)
            {
                if (--_active == 0)
                {
                    _drained?.TrySetResult();
                }
            }
        }
    }

    internal Task StopAsync()
    {
        _shutdown.Cancel();
        lock (_gate)
        {
            return _active == 0
                ? Task.CompletedTask
                : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private static bool IsSafeError(string code)
    {
        return PeerInteractionProtocol.SafeError(code) || code is
            PeerImportErrors.Capacity or PeerImportErrors.Conflict or PeerImportErrors.Expired
            or PeerImportErrors.InvalidOperation or PeerImportErrors.InvalidatedByRestore or
            LibraryImportErrors.TooLarge or LibraryImportErrors.LengthMismatch or LibraryImportErrors.HashMismatch
            or LibraryImportErrors.Unsupported or
            LibraryImportErrors.Quota or FileImportErrorCodes.ImportFailed or FileImportErrorCodes.NoSearchRoot
            or FileImportErrorCodes.SearchRootUnavailable or
            SessionErrorCodes.Unavailable or SessionErrorCodes.RateLimited;
    }

    private static Result<T> Failure<T>(string code) where T : class
    {
        return Result<T>.Failure(code,
            code == PeerImportErrors.Capacity
                ? "Import capacity reached; retry later within the operation window."
                : "File upload failed.");
    }
}
