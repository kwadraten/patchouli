using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Capture;
using Patchouli.Core.CitationInterop;
using Patchouli.Core.Csl;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Browse;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task InteractAsync(HttpContext context, CatalogPeerCredentials.Grant grant,
        ILibraryRequestLease lease)
    {
        CatalogPeerScope required = context.Request.Path.Value switch
        {
            PeerPageContentProtocol.Path => CatalogPeerScope.PageEdit,
            PeerInteractionProtocol.ItemWritePath => CatalogPeerScope.ItemWrite,
            PeerInteractionProtocol.DocumentPageReadPath or PeerInteractionProtocol.ItemReadPath
                or PeerInteractionProtocol.BrowsePath => CatalogPeerScope.Read,
            _ => CatalogPeerScope.None
        };
        if (!await RequireScopeAsync(context, grant, required))
        {
            return;
        }

        if (!string.Equals(context.Request.ContentType?.Split(';', 2)[0], "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            return;
        }

        if (context.Request.ContentLength > PeerInteractionProtocol.MaxRequestBytes)
        {
            await ErrorAsync(context, 413, WebCaptureErrorCodes.RequestTooLarge);
            return;
        }

        if (!_credentials.AdmitInteraction(grant))
        {
            await ErrorAsync(context, 429, SessionErrorCodes.RateLimited);
            return;
        }

        try
        {
            using MemoryStream body = new();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) != 0)
            {
                if (body.Length + count > PeerInteractionProtocol.MaxRequestBytes)
                {
                    await ErrorAsync(context, 413, WebCaptureErrorCodes.RequestTooLarge);
                    return;
                }

                await body.WriteAsync(buffer.AsMemory(0, count), context.RequestAborted);
            }

            PeerInteractionRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<PeerInteractionRequest>(
                    body.GetBuffer().AsSpan(0, (int)body.Length), CatalogPeerProtocol.Json);
            }
            catch (JsonException)
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                return;
            }

            if (request is null || request.Operation is not { Length: > 0 and <= 32 } ||
                !_credentials.Validate(grant, request.LibraryId) || !lease.IsCurrent)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            if (required == CatalogPeerScope.None)
            {
                required = context.Request.Path.Value switch
                {
                    PeerInteractionProtocol.CitationsPath => request.Operation is "preview" or "import-entry"
                        ? CatalogPeerScope.BibliographyImport
                        : CatalogPeerScope.Read,
                    PeerInteractionProtocol.CapturePath =>
                        request.Operation.StartsWith("translation-", StringComparison.Ordinal)
                            ? CatalogPeerScope.TranslationInvocation
                            : CatalogPeerScope.WebCapture,
                    _ => throw new InvalidOperationException("Unknown peer interaction path.")
                };
                if (!await RequireScopeAsync(context, grant, required))
                {
                    return;
                }
            }

            Result<LibraryCatalogIdentity> identity =
                await lease.UseCases.Catalog.GetIdentityAsync(context.RequestAborted);
            if (identity.IsFailure)
            {
                await DomainErrorAsync(context, identity.ErrorCode);
                return;
            }

            // Preserve the outer route's actual-Library grant validation, not just request-record equality.
            if (!_credentials.Validate(grant, identity.Value.LibraryId) ||
                identity.Value.LibraryId != request.LibraryId)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            using CancellationTokenSource invalidation =
                CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lease.Invalidation,
                    grant.Invalidated.Token);
            TimeSpan remaining = grant.Expires - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                await ErrorAsync(context, 401, CatalogPeerProtocol.Unauthorized);
                return;
            }

            invalidation.CancelAfter(remaining);
            try
            {
                if (context.Request.Path == PeerPageContentProtocol.Path)
                {
                    await PageContentInteractionAsync(context, grant, lease, request, invalidation.Token);
                }
                else if (context.Request.Path == PeerInteractionProtocol.DocumentPageReadPath ||
                         context.Request.Path == PeerInteractionProtocol.ItemWritePath)
                {
                    await DataInteractionAsync(context, lease.UseCases, request, invalidation.Token);
                }
                else if (context.Request.Path == PeerInteractionProtocol.ItemReadPath)
                {
                    LibraryItemReadRequest read =
                        Decode<LibraryItemReadRequest>(request.Payload);
                    Result valid = LibraryItemReadValidation.Validate(read);
                    if (request.Operation != "item" || valid.IsFailure)
                    {
                        await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                        return;
                    }

                    if (!lease.UseCases.Capabilities.ItemRead)
                    {
                        await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
                        return;
                    }

                    await InteractionReply(context, await lease.UseCases.ItemRead.ReadAsync(read, invalidation.Token));
                }
                else if (context.Request.Path == PeerInteractionProtocol.BrowsePath)
                {
                    LibraryBrowseRequest browse =
                        Decode<LibraryBrowseRequest>(request.Payload);
                    Result valid = LibraryBrowseValidation.Validate(browse);
                    if (request.Operation != "items" || valid.IsFailure)
                    {
                        await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                        return;
                    }

                    await InteractionReply(context,
                        await lease.UseCases.Browse.BrowseAsync(browse, invalidation.Token));
                }
                else if (context.Request.Path == PeerInteractionProtocol.CitationsPath)
                {
                    await CiteAsync(context, lease.UseCases.Citations, request, invalidation.Token);
                }
                else
                {
                    if (request.Operation.StartsWith("translation-", StringComparison.Ordinal))
                    {
                        await TranslateAsync(context, lease.UseCases.Translation, request, grant, invalidation.Token);
                    }
                    else if (request.Operation == "target")
                    {
                        WebCaptureTargetSelection target = Decode<WebCaptureTargetSelection>(request.Payload);
                        if (target.LibraryId != request.LibraryId)
                        {
                            await ErrorAsync(context, 400, WebCaptureErrorCodes.TargetNotFound);
                            return;
                        }

                        await InteractionReply(context,
                            await lease.UseCases.Capture.ResolveTargetAsync(target, invalidation.Token));
                    }
                    else if (request.Operation == "save")
                    {
                        WebCaptureBatch batch = Decode<WebCaptureBatch>(request.Payload);
                        if (batch.Target is null || batch.Target.LibraryId != request.LibraryId)
                        {
                            await ErrorAsync(context, 400, WebCaptureErrorCodes.TargetNotFound);
                            return;
                        }

                        if (string.IsNullOrWhiteSpace(batch.SessionId) || batch.SessionId.Length > 128)
                        {
                            await ErrorAsync(context, 400, WebCaptureErrorCodes.SessionIdNotProvided);
                            return;
                        }

                        Result<WebCaptureBatchResult> result = await lease.UseCases.Capture.SaveBatchAsync(
                            batch with { SessionId = CaptureSession(grant, batch.SessionId) }, invalidation.Token);
                        await InteractionReply(context, result.IsSuccess
                            ? Result<WebCaptureBatchResult>.Success(result.Value with
                            {
                                SessionId = batch.SessionId,
                                Items = result.Value.Items.Select(item => item with
                                {
                                    Warnings = item.Warnings.Select(warning =>
                                        warning with { Message = "capture_mapping_warning" }).ToArray()
                                }).ToArray()
                            })
                            : result);
                    }
                    else
                    {
                        await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
                    }
                }
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                bool authorized = _credentials.Validate(grant, request.LibraryId);
                await ErrorAsync(context, authorized ? 503 : 401,
                    authorized ? SessionErrorCodes.Unavailable : CatalogPeerProtocol.Unauthorized);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException
                                                  or InvalidOperationException or NullReferenceException)
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            }
        }
        finally
        {
            _credentials.EndInteraction(grant);
        }
    }

    private static T Decode<T>(JsonElement value) where T : class
    {
        return value.Deserialize<T>(CatalogPeerProtocol.Json) ?? throw new JsonException();
    }

    private static string CaptureSession(CatalogPeerCredentials.Grant grant, string original)
    {
        byte[] id = Encoding.UTF8.GetBytes(original);
        byte[] scoped = new byte[grant.Digest.Length + id.Length];
        grant.Digest.CopyTo(scoped, 0);
        id.CopyTo(scoped, grant.Digest.Length);
        return Convert.ToHexStringLower(SHA256.HashData(scoped));
    }

    private async Task CiteAsync(HttpContext context, ICitationUseCases service, PeerInteractionRequest request,
        CancellationToken token)
    {
        switch (request.Operation)
        {
            case "search":
            {
                PeerCitationQuery query = Decode<PeerCitationQuery>(request.Payload);
                if (!ValidQuery(query))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                Result<IReadOnlyList<CitationItemProjection>> result = await service.SearchAsync(query.Query, token);
                await InteractionReply(context, result.IsSuccess
                    ? Result<IReadOnlyList<CitationItemProjection>>.Success(result.Value.Select(SafeProjection)
                        .ToArray())
                    : result);
                break;
            }
            case "picker":
            {
                PeerCitationQuery query = Decode<PeerCitationQuery>(request.Payload);
                if (!ValidQuery(query))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                await InteractionReply(context, await service.QueryPickerAsync(query.Query, query.Limit, token));
                break;
            }
            case "project":
            {
                Result<CitationItemProjection> result =
                    await service.ProjectAsync(Decode<PeerCitationItem>(request.Payload).ItemId, token);
                await InteractionReply(context,
                    result.IsSuccess ? Result<CitationItemProjection>.Success(SafeProjection(result.Value)) : result);
                break;
            }
            case "validate":
            {
                CitationBridgePickEntry[] entries =
                    request.Payload.Deserialize<CitationBridgePickEntry[]>(CatalogPeerProtocol.Json) ??
                    throw new JsonException();
                if (!ValidEntries(entries))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                await InteractionReply(context, await service.ValidatePickAsync(entries, token));
                break;
            }
            case "format":
            {
                PeerCitationFormat input = Decode<PeerCitationFormat>(request.Payload);
                if (input.Pick?.Entries is null || input.Pick.Entries.Count > CitationLimits.MaxPickEntries ||
                    !ValidFormat(input.Format, input.StyleId, input.Locale, input.Options))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                Result<CitationFormattedOutput> result = await service.FormatPickAsync(input.Pick, input.Format,
                    input.Options, input.StyleId, input.Locale, input.PreferHtml, token);
                await InteractionReply(context,
                    result.IsSuccess ? Result<CitationFormattedOutput>.Success(SafeFormatted(result.Value)) : result);
                break;
            }
            case "produce":
            {
                CitationOutputRequest input = Decode<CitationOutputRequest>(request.Payload);
                if (!ValidEntries(input.Entries) ||
                    !ValidFormat(input.Format, input.StyleId, input.Locale, input.Options))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                Result<CitationOutput> result = await service.ProduceCitationAsync(input, token);
                await InteractionReply(context,
                    result.IsSuccess
                        ? Result<CitationOutput>.Success(result.Value with
                        {
                            Formatted = SafeFormatted(result.Value.Formatted)
                        })
                        : result);
                break;
            }
            case "render":
            {
                CslRenderRequest input = Decode<CslRenderRequest>(request.Payload);
                if (input.ItemIds is null || input.ItemIds.Count > 100 || !SafeIdentifier(input.StyleId, 128) ||
                    !SafeIdentifier(input.Locale, 64))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                Result<CslRenderResult> result = await service.RenderBibliographyAsync(input, token);
                await InteractionReply(context, result.IsSuccess
                    ? Result<CslRenderResult>.Success(result.Value with
                    {
                        Warnings = result.Value.Warnings.Select(_ => "render_warning").ToArray(),
                        Errors = result.Value.Errors.Select(_ => "render_error").ToArray()
                    })
                    : result);
                break;
            }
            case "export":
            {
                PeerCitationExport input = Decode<PeerCitationExport>(request.Payload);
                if (input.Keys is null || input.Keys.Count > 100 ||
                    input.Keys.Any(key => key is null || key.Length > 256) || !SafeIdentifier(input.Translator, 128))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                await InteractionReply(context, await service.ExportAsync(input.Keys, input.Translator, token));
                break;
            }
            case "preview":
            {
                PeerCitationText input = Decode<PeerCitationText>(request.Payload);
                if (input.Text is null || input.Text.Length > CitationLimits.MaxImportTextLength)
                {
                    await ErrorAsync(context, 413, WebCaptureErrorCodes.RequestTooLarge);
                    return;
                }

                Result<IReadOnlyList<BibliographyImportCandidate>> result =
                    await service.PreviewImportAsync(input.Text, token);
                await InteractionReply(context, result.IsSuccess
                    ? Result<IReadOnlyList<BibliographyImportCandidate>>.Success(result.Value.Select(candidate =>
                        candidate with
                        {
                            Preview = candidate.Preview with
                            {
                                Warnings = candidate.Preview.Warnings.Select(_ => "bibliography_warning")
                                    .ToArray()
                            }
                        }).ToArray())
                    : result);
                break;
            }
            case "import-entry":
            {
                BiblatexEntryDto input = Decode<BiblatexEntryDto>(request.Payload);
                if (!string.IsNullOrEmpty(input.File) || input.Fields is null || input.Fields.ContainsKey("file"))
                {
                    await ErrorAsync(context, 400, "bibliography_attachment_unavailable");
                    return;
                }

                Result<BiblatexImportApplyResult> result = await service.ImportEntryAsync(input, token);
                await InteractionReply(context, result.IsSuccess
                    ? Result<BiblatexImportApplyResult>.Success(result.Value with
                    {
                        StatusMessage = "imported",
                        FileSkips = result.Value.FileSkips
                            .Select(skip => skip with { Reason = "file_not_imported" }).ToArray()
                    })
                    : result);
                break;
            }
            default: await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest); break;
        }
    }

    private static bool ValidQuery(PeerCitationQuery query)
    {
        return query.Query is null or { Length: <= 1024 } && query.Limit is > 0 and <= 500;
    }

    private static bool SafeIdentifier(string? value, int limit)
    {
        return value is null || (value.Length <= limit && !value.Any(c => char.IsControl(c) || c is '/' or '\\'));
    }

    private static bool ValidFormat(string? format, string? style, string? locale, CitationFormatOptions? options)
    {
        return SafeIdentifier(format, 128) && SafeIdentifier(style, 128) && SafeIdentifier(locale, 64) &&
               options is not null &&
               options.Command is null or { Length: <= 128 } && (options.LocatorLabelOverrides is null ||
                                                                 (options.LocatorLabelOverrides.Count <= 32 &&
                                                                  options.LocatorLabelOverrides.All(p =>
                                                                      p.Key.Length <= 128 && p.Value.Length <= 256)));
    }

    private static bool ValidEntries(IReadOnlyList<CitationBridgePickEntry>? entries)
    {
        return entries is not null && entries.Count <= 100 && entries.All(entry =>
            entry is not null && entry.Locator is null or { Length: <= 2048 } &&
            entry.Label is null or { Length: <= 128 } &&
            entry.Prefix is null or { Length: <= 2048 } && entry.Suffix is null or { Length: <= 2048 });
    }

    private static CitationItemProjection SafeProjection(CitationItemProjection projection)
    {
        return projection with
        {
            CslVariables = projection.CslVariables.Where(pair => pair.Key is not ("file" or "path" or "source-path"))
                .ToDictionary(pair => pair.Key,
                    pair => pair.Key == "extra_csl" ? (object?)new Dictionary<string, object?>() : pair.Value)
        };
    }

    private static CitationFormattedOutput SafeFormatted(CitationFormattedOutput output)
    {
        if (!output.ContentType.StartsWith("application/json", StringComparison.Ordinal))
        {
            return output;
        }

        JsonArray array = JsonNode.Parse(output.Body)?.AsArray() ?? throw new JsonException();
        foreach (JsonObject item in array.OfType<JsonObject>())
        {
            item.Remove("file");
            item.Remove("path");
            item.Remove("source-path");
            if (item.ContainsKey("extra_csl"))
            {
                item["extra_csl"] = new JsonObject();
            }
        }

        return output with { Body = array.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) };
    }

    private Task InteractionReply<T>(HttpContext context, Result<T> result) where T : class
    {
        return result.IsSuccess
            ? ReplyAsync(context, 200, new CatalogPeerReply<T>(result.Value, null))
            : ErrorAsync(context, 400,
                PeerInteractionProtocol.SafeError(result.ErrorCode!)
                    ? result.ErrorCode!
                    : SessionErrorCodes.Unavailable);
    }
}
