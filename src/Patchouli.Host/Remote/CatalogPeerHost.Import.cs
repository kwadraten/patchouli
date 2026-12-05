using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Patchouli.Core.Capture;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Import;
using Patchouli.Host.UseCases;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Import;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private readonly SemaphoreSlim _uploadSlots = new(2, 2);
    private readonly UploadStagingService _uploads;
    private readonly long _maxUploadBytes;

    private async Task UploadPdfAsync(HttpContext context, CatalogPeerCredentials.Grant grant)
    {
        if (!await RequireScopeAsync(context, grant, CatalogPeerScope.FileImport))
        {
            return;
        }

        PeerPdfUploadMetadata? metadata;
        try
        {
            string header = context.Request.Headers[PeerPdfUploadProtocol.Header].ToString();
            if (header.Length is 0 or > 4096)
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                return;
            }

            metadata = JsonSerializer.Deserialize<PeerPdfUploadMetadata>(Convert.FromBase64String(header),
                CatalogPeerProtocol.Json);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (metadata is null || metadata.FileName is not { Length: > 0 and <= 1024 } ||
            metadata.Sha256 is not { Length: 64 } || metadata.Sha256.Any(c => !Uri.IsHexDigit(c)))
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (metadata.Length <= 0)
        {
            await ErrorAsync(context, 400, LibraryImportErrors.LengthMismatch);
            return;
        }

        if (metadata.Length > _maxUploadBytes || context.Request.ContentLength > _maxUploadBytes)
        {
            await ErrorAsync(context, 413, LibraryImportErrors.TooLarge);
            return;
        }

        PeerImportOperation operation = PeerPdfUploadProtocol.Operation(metadata);
        if (PeerImportReplayPolicy.Validate(operation, _clock.GetUtcNow()) is { } operationError)
        {
            await ErrorAsync(context, 400, operationError);
            return;
        }

        if (metadata.Attachment is not null && !await RequireScopeAsync(context, grant, CatalogPeerScope.WebCapture))
        {
            return;
        }

        CancellationToken invalidation;
        using (ILibraryRequestLease? lease = _requests.TryAcquire())
        {
            if (lease is null || lease.UseCases.Kind != LibrarySessionKind.Local ||
                lease.UseCases.Import is not LocalLibraryImports local)
            {
                await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
                return;
            }

            Result<LibraryCatalogIdentity> identity =
                await lease.UseCases.Catalog.GetIdentityAsync(context.RequestAborted);
            if (identity.IsFailure || identity.Value.LibraryId != metadata.LibraryId || !lease.IsCurrent ||
                !_credentials.Validate(grant, metadata.LibraryId))
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            if (metadata.Attachment is { } attachment && (string.IsNullOrWhiteSpace(attachment.SessionId) ||
                                                          attachment.SessionId.Length > 128 ||
                                                          string.IsNullOrWhiteSpace(attachment.ParentSourceKey) ||
                                                          attachment.ParentSourceKey.Length > 128))
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                return;
            }

            Result<PeerImportReceipt?> saved = metadata.Attachment is null
                ? await local.Receipts.GetAsync(metadata.LibraryId, operation, context.RequestAborted)
                : Result<PeerImportReceipt?>.Success(null);
            if (saved.IsFailure)
            {
                await ErrorAsync(context, 409, saved.ErrorCode!);
                return;
            }

            if (saved.Value is { } receipt)
            {
                await ReplyAsync(context, 200,
                    new CatalogPeerReply<LibraryFileImportOutcome>(LocalLibraryImports.FromReceipt(receipt), null));
                return;
            }

            invalidation = lease.Invalidation;
        }

        if (!_credentials.AdmitUpload(grant, metadata.Length))
        {
            await ErrorAsync(context, 429, LibraryImportErrors.Quota);
            return;
        }

        try
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
                invalidation, grant.Invalidated.Token, _streamShutdown.Token);
            TimeSpan remaining = grant.Expires - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            stop.CancelAfter(remaining > TimeSpan.Zero && remaining < PeerPdfUploadProtocol.Timeout
                ? remaining
                : PeerPdfUploadProtocol.Timeout);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            {
                feature.MaxRequestBodySize = _maxUploadBytes;
            }

            string name = PeerPdfUploadProtocol.SafeName(metadata.FileName);
            Result<StagedUpload> staged = await _uploads.StageAsync(context.Request.Body,
                new UploadDescription(name, "application/pdf", metadata.Length, metadata.Sha256), stop.Token);
            if (staged.IsFailure)
            {
                string error = staged.ErrorCode is UploadErrors.MimeMismatch or UploadErrors.UnsupportedAttachment
                    ? LibraryImportErrors.Unsupported
                    : staged.ErrorCode!;
                await ErrorAsync(context, error == LibraryImportErrors.TooLarge ? 413 : 400, error);
                return;
            }

            await using StagedUpload upload = staged.Value;
            stop.Token.ThrowIfCancellationRequested();
            using ILibraryRequestLease? lease = _requests.TryAcquire();
            if (lease is null || lease.UseCases.Import is not LocalLibraryImports imports || !lease.IsCurrent ||
                !_credentials.Validate(grant, metadata.LibraryId))
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            Result<LibraryCatalogIdentity> identity = await lease.UseCases.Catalog.GetIdentityAsync(stop.Token);
            if (identity.IsFailure || identity.Value.LibraryId != metadata.LibraryId)
            {
                await ErrorAsync(context, 503, SessionErrorCodes.Unavailable);
                return;
            }

            if (metadata.Attachment is { } capture)
            {
                Result<WebCaptureAttachmentResult> attached = await lease.UseCases.Capture.SaveAttachmentAsync(
                    new WebCaptureAttachmentRequest(
                        CaptureSession(grant, capture.SessionId), capture.ParentSourceKey,
                        new WebCaptureStagedFile(upload.LocalPath, name, "application/pdf",
                            metadata.Length, upload.Sha256)), stop.Token);
                await InteractionReply(context, attached);
                return;
            }

            Result<LibraryFileImportOutcome> result =
                await imports.ImportStagedAsync(upload.LocalPath, name, operation, stop.Token);
            if (result.IsFailure)
            {
                string code = SafeImportError(result.ErrorCode);
                if (code == PeerImportErrors.Capacity)
                {
                    context.Response.Headers.RetryAfter = "60";
                }

                await ErrorAsync(context, code == PeerImportErrors.Capacity ? 429 : 409, code);
                return;
            }

            await ReplyAsync(context, 200, new CatalogPeerReply<LibraryFileImportOutcome>(result.Value, null));
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            bool authorized = _credentials.Validate(grant, metadata.LibraryId);
            await ErrorAsync(context, authorized ? 503 : 401,
                authorized ? SessionErrorCodes.Unavailable : CatalogPeerProtocol.Unauthorized);
        }
        finally
        {
            _credentials.EndUpload(grant);
        }
    }

    private static string SafeImportError(string? code)
    {
        return code switch
        {
            PeerImportErrors.Capacity or PeerImportErrors.Conflict or PeerImportErrors.Expired
                or PeerImportErrors.InvalidOperation or PeerImportErrors.InvalidatedByRestore => code,
            FileImportErrorCodes.NoSearchRoot or FileImportErrorCodes.SearchRootUnavailable => code,
            _ => FileImportErrorCodes.ImportFailed
        };
    }
}
