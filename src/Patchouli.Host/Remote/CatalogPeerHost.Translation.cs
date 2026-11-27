using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.TranslationServer;
using Patchouli.Remote;
using Patchouli.UseCases;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task TranslateAsync(HttpContext context, ITranslationCaptureService service,
        PeerInteractionRequest request,
        CatalogPeerCredentials.Grant grant, CancellationToken token)
    {
        Result<TranslationCaptureResult> result;
        if (request.Operation is "translation-web" or "translation-search")
        {
            PeerTranslationInput input = Decode<PeerTranslationInput>(request.Payload);
            if (input.Target is null || input.Target.LibraryId != request.LibraryId)
            {
                await ErrorAsync(context, 400, WebCaptureErrorCodes.TargetNotFound);
                return;
            }

            if (string.IsNullOrWhiteSpace(input.Input) || input.Input.Length > TranslationServerClient.MaxInputLength)
            {
                await ErrorAsync(context, 400, TranslationCaptureErrorCodes.InvalidInput);
                return;
            }

            result = request.Operation == "translation-web"
                ? await service.CaptureWebAsync(input.Input, token, input.Target)
                : await service.SearchAsync(input.Input, token, input.Target);
        }
        else if (request.Operation is "translation-select-web" or "translation-select-search")
        {
            PeerTranslationSelect input = Decode<PeerTranslationSelect>(request.Payload);
            string? id = VerifyTranslationReceipt(grant, input.Receipt);
            if (id is null)
            {
                await ErrorAsync(context, 400, TranslationCaptureErrorCodes.SelectionExpired);
                return;
            }

            if (request.Operation == "translation-select-web")
            {
                if (input.Keys is null || input.Keys.Count is 0 or > 200 || input.Keys.Any(key =>
                        string.IsNullOrWhiteSpace(key) || key.Length > TranslationServerClient.MaxInputLength))
                {
                    await ErrorAsync(context, 400, TranslationCaptureErrorCodes.InvalidSelection);
                    return;
                }

                result = await service.SelectWebAsync(id, input.Keys, token);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(input.Identifier) ||
                    input.Identifier.Length > TranslationServerClient.MaxInputLength)
                {
                    await ErrorAsync(context, 400, TranslationCaptureErrorCodes.InvalidSelection);
                    return;
                }

                result = await service.SelectSearchAsync(id, input.Identifier, token);
            }
        }
        else
        {
            await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
            return;
        }

        if (result.IsSuccess)
        {
            TranslationCaptureResult value = result.Value;
            if (value.Selection is { } selection)
            {
                value = value with
                {
                    Selection = selection with { Id = ProtectTranslationReceipt(grant, selection.Id) }
                };
            }

            if (value.Imported is { } imported)
            {
                value = value with
                {
                    Imported = imported with
                    {
                        Items = imported.Items.Select(item => item with
                        {
                            Warnings = item.Warnings
                                .Select(warning => warning with { Message = "capture_mapping_warning" }).ToArray()
                        }).ToArray()
                    }
                };
            }

            result = Result<TranslationCaptureResult>.Success(value);
        }

        await InteractionReply(context, result);
    }

    private static string ProtectTranslationReceipt(CatalogPeerCredentials.Grant grant, string id)
    {
        return "t1." + id + "." +
               Convert.ToHexStringLower(HMACSHA256.HashData(grant.Digest, Encoding.UTF8.GetBytes(id)));
    }

    private static string? VerifyTranslationReceipt(CatalogPeerCredentials.Grant grant, string? receipt)
    {
        if (receipt is not { Length: 100 })
        {
            return null;
        }

        string[] parts = receipt.Split('.');
        if (parts.Length != 3 || parts[0] != "t1" || !Guid.TryParseExact(parts[1], "N", out _) || parts[2].Length != 64)
        {
            return null;
        }

        try
        {
            byte[] expected = HMACSHA256.HashData(grant.Digest, Encoding.UTF8.GetBytes(parts[1]));
            return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(parts[2])) ? parts[1] : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
