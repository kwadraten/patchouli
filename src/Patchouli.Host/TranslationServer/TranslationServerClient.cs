using System.Net;
using System.Text;
using System.Text.Json;
using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Core.Time;
using Patchouli.Host.Network;

namespace Patchouli.Host.TranslationServer;

/// <summary>HTTP/JSON adapter only. No Translator execution, mapping, writes, redirects or fallback sources.</summary>
public sealed class TranslationServerClient : IDisposable
{
    public const int MaxResponseBytes = 8 * 1024 * 1024;
    public const int MaxSelections = 64;
    public const int MaxInputLength = 8192;
    public static readonly TimeSpan SelectionTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly Result<Uri> _baseUri;
    private readonly IClock _clock;
    private readonly HttpClient _http;
    private readonly TimeSpan _requestTimeout;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingSelection> _selections = new(StringComparer.Ordinal);

    public TranslationServerClient(TranslationServerOptions options, IClock clock,
        IHttpTransportPolicy? transportPolicy = null) : this(options, clock, RequestTimeout, transportPolicy)
    {
    }

    internal TranslationServerClient(TranslationServerOptions options, IClock clock, TimeSpan requestTimeout,
        IHttpTransportPolicy? transportPolicy = null)
    {
        if (requestTimeout <= TimeSpan.Zero || requestTimeout > RequestTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        }

        _baseUri = options.Validate();
        _clock = clock;
        _requestTimeout = requestTimeout;
        // A redirect must not bypass the explicit remote opt-in/HTTPS policy or forward metadata elsewhere.
        SocketsHttpHandler transport = new() { AllowAutoRedirect = false };
        if (_baseUri.IsSuccess && _baseUri.Value.IsLoopback)
        {
            // Local interoperability must never be sent through an external proxy.
            transport.UseProxy = false;
        }
        else
        {
            // An explicitly enabled external service follows the same device HTTP policy as other
            // outbound services. Without a composition policy, retain the system proxy default.
            transportPolicy?.ConfigureHandler(transport);
        }

        _http = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public Task<Result<TranslationServerResponse>> WebAsync(string url, CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        if (!ValidWebUrl(url))
        {
            return Task.FromResult(Failure(TranslationCaptureErrorCodes.InvalidInput,
                "An HTTP(S) page URL is required."));
        }

        return SendAsync("web", url, "text/plain", url, null, cancellationToken, target);
    }

    public Task<Result<TranslationServerResponse>> SearchAsync(string identifier,
        CancellationToken cancellationToken = default, WebCaptureTargetSelection? target = null)
    {
        if (!ValidInput(identifier))
        {
            return Task.FromResult(Failure(TranslationCaptureErrorCodes.InvalidInput,
                "A bounded identifier or search query is required."));
        }

        return SendAsync("search", identifier, "text/plain", null, null, cancellationToken, target);
    }

    public Task<Result<TranslationServerResponse>> SelectWebAsync(string selectionId, IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        PendingSelection? pending;
        Dictionary<string, string> selected = new(StringComparer.Ordinal);
        lock (_gate)
        {
            Prune();
            if (!_selections.TryGetValue(selectionId, out pending))
            {
                return Task.FromResult(Expired());
            }

            if (pending.Selection.Kind != TranslationSelectionKind.Web || keys.Count == 0 ||
                keys.Count > pending.Selection.Choices.Count)
            {
                return Task.FromResult(InvalidSelection());
            }

            foreach (string key in keys)
            {
                TranslationChoice? choice = pending.Selection.Choices.FirstOrDefault(c => c.Key == key);
                if (choice is null || !selected.TryAdd(key, choice.Title))
                {
                    return Task.FromResult(InvalidSelection());
                }
            }

            _selections.Remove(
                selectionId); // One-shot: even an uncertain transport outcome cannot replay a server session.
        }

        string receipt = JsonSerializer.Serialize(new
            { url = pending.Url, session = pending.ServerSession, items = selected });
        return SendAsync("web", receipt, "application/json", pending.Url, pending.Selection.ExpiresAt,
            cancellationToken, pending.Target);
    }

    public Task<Result<TranslationServerResponse>> SelectSearchAsync(string selectionId, string identifier,
        CancellationToken cancellationToken = default)
    {
        PendingSelection? pending;
        lock (_gate)
        {
            Prune();
            if (!_selections.TryGetValue(selectionId, out pending))
            {
                return Task.FromResult(Expired());
            }

            if (pending.Selection.Kind != TranslationSelectionKind.Search ||
                !pending.Selection.Choices.Any(c => c.Key == identifier))
            {
                return Task.FromResult(InvalidSelection());
            }

            _selections.Remove(selectionId);
        }

        // Search's 300 is an identifier map, not a web session. Resolve only the explicitly selected identifier.
        return SendAsync("search", identifier, "text/plain", null, pending.Selection.ExpiresAt, cancellationToken,
            pending.Target);
    }

    private async Task<Result<TranslationServerResponse>> SendAsync(string endpoint, string body, string contentType,
        string? sourceUri, DateTimeOffset? deadline, CancellationToken cancellationToken,
        WebCaptureTargetSelection? target = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_baseUri.IsFailure)
        {
            return Failure(_baseUri.ErrorCode!, _baseUri.ErrorMessage!);
        }

        DateTimeOffset started = _clock.UtcNow;
        TimeSpan remaining = deadline is { } expires ? expires - started : _requestTimeout;
        if (remaining <= TimeSpan.Zero)
        {
            return Expired();
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(remaining < _requestTimeout ? remaining : _requestTimeout);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, new Uri(_baseUri.Value, endpoint));
            request.Content = new StringContent(body, Encoding.UTF8, contentType);
            using HttpResponseMessage response =
                await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            int status = (int)response.StatusCode;
            if (status is not (200 or 300))
            {
                // Do not echo untrusted error bodies, URLs, credentials, filesystem paths or stack traces.
                return Failure(TranslationCaptureErrorCodes.HttpFailure,
                    $"Translation Server /{endpoint} failed with HTTP {status}; no metadata was imported.", status);
            }

            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            {
                return Failure(TranslationCaptureErrorCodes.ResponseTooLarge,
                    "Translation Server response exceeds the metadata limit.");
            }

            if (response.Content.Headers.ContentType?.MediaType != "application/json")
            {
                return InvalidResponse();
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using MemoryStream buffer = new();
            byte[] chunk = new byte[16384];
            while (true)
            {
                int count = await stream.ReadAsync(chunk, timeout.Token);
                if (count == 0)
                {
                    break;
                }

                if (buffer.Length + count > MaxResponseBytes)
                {
                    return Failure(TranslationCaptureErrorCodes.ResponseTooLarge,
                        "Translation Server response exceeds the metadata limit.");
                }

                buffer.Write(chunk, 0, count);
            }

            if (deadline is { } end && _clock.UtcNow >= end)
            {
                return Expired();
            }

            using JsonDocument document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
            JsonElement root = document.RootElement;
            if (status == 200)
            {
                if (root.ValueKind != JsonValueKind.Array ||
                    root.GetArrayLength() > Capture.WebCaptureService.MaxItemsPerBatch)
                {
                    return InvalidResponse();
                }

                return root.GetArrayLength() == 0
                    ? Failure(TranslationCaptureErrorCodes.NoResults,
                        "Translation Server returned no bibliographic items.")
                    : Result<TranslationServerResponse>.Success(new TranslationServerResponse(
                        root.EnumerateArray().Select(static item => item.Clone()).ToArray(), null, sourceUri, target));
            }

            // A receipt cannot restart the web selection clock or silently open another selection.
            if (deadline is not null)
            {
                return InvalidResponse();
            }

            return endpoint == "web"
                ? ParseWebSelection(root, started + SelectionTtl, target)
                : ParseSearchSelection(root, started + SelectionTtl, target);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return deadline is not null && remaining <= _requestTimeout
                ? Expired()
                : Failure(TranslationCaptureErrorCodes.Timeout,
                    "Translation Server request timed out; no metadata was imported.");
        }
        catch (HttpRequestException)
        {
            return Failure(TranslationCaptureErrorCodes.Unavailable,
                "Translation Server is unavailable; no alternative source was used.");
        }
        catch (IOException)
        {
            return Failure(TranslationCaptureErrorCodes.Unavailable,
                "Translation Server response was interrupted; no metadata was imported.");
        }
        catch (JsonException)
        {
            return InvalidResponse();
        }
    }

    private Result<TranslationServerResponse> ParseWebSelection(JsonElement root, DateTimeOffset expiresAt,
        WebCaptureTargetSelection? target)
    {
        if (root.ValueKind != JsonValueKind.Object || !TryString(root, "url", out string? url) || !ValidWebUrl(url!) ||
            !TryString(root, "session", out string? session) || session!.Length > 128 ||
            !root.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Object)
        {
            return InvalidResponse();
        }

        List<TranslationChoice> choices = new();
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (JsonProperty item in items.EnumerateObject())
        {
            if (!ValidInput(item.Name) || !keys.Add(item.Name) || item.Value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(item.Value.GetString()))
            {
                return InvalidResponse();
            }

            choices.Add(new TranslationChoice(item.Name, item.Value.GetString()!));
        }

        return StoreSelection(TranslationSelectionKind.Web, choices, url, session, expiresAt, target);
    }

    private Result<TranslationServerResponse> ParseSearchSelection(JsonElement root, DateTimeOffset expiresAt,
        WebCaptureTargetSelection? target)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return InvalidResponse();
        }

        List<TranslationChoice> choices = new();
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (JsonProperty item in root.EnumerateObject())
        {
            if (!ValidInput(item.Name) || !keys.Add(item.Name) || item.Value.ValueKind != JsonValueKind.Object ||
                !TryString(item.Value, "title", out string? title) ||
                !TryString(item.Value, "itemType", out string? type))
            {
                return InvalidResponse();
            }

            string? description = null;
            if (item.Value.TryGetProperty("description", out JsonElement desc))
            {
                if (desc.ValueKind != JsonValueKind.String)
                {
                    return InvalidResponse();
                }

                description = desc.GetString();
            }

            choices.Add(new TranslationChoice(item.Name, title!, type, description));
        }

        return StoreSelection(TranslationSelectionKind.Search, choices, null, null, expiresAt, target);
    }

    private Result<TranslationServerResponse> StoreSelection(TranslationSelectionKind kind,
        List<TranslationChoice> choices,
        string? url, string? serverSession, DateTimeOffset expiresAt, WebCaptureTargetSelection? target)
    {
        if (choices.Count is 0 or > Capture.WebCaptureService.MaxItemsPerBatch)
        {
            return InvalidResponse();
        }

        lock (_gate)
        {
            Prune();
            if (_clock.UtcNow >= expiresAt)
            {
                return Expired();
            }

            if (_selections.Count >= MaxSelections)
            {
                return Failure(TranslationCaptureErrorCodes.SelectionCapacity,
                    "Too many pending Translation Server selections.");
            }

            TranslationSelection selection = new(Guid.NewGuid().ToString("N"), kind, expiresAt, choices.ToArray());
            _selections.Add(selection.Id, new PendingSelection(selection, url, serverSession, target));
            return Result<TranslationServerResponse>.Success(
                new TranslationServerResponse(null, selection, url, target));
        }
    }

    private void Prune()
    {
        foreach (string key in _selections.Where(p => p.Value.Selection.ExpiresAt <= _clock.UtcNow).Select(p => p.Key)
                     .ToArray())
        {
            _selections.Remove(key);
        }
    }

    private static bool ValidInput(string text)
    {
        return !string.IsNullOrWhiteSpace(text) && text.Length <= MaxInputLength && !text.Contains('\0');
    }

    private static bool ValidWebUrl(string url)
    {
        return ValidInput(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
               uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static bool TryString(JsonElement item, string name, out string? value)
    {
        value = item.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return !string.IsNullOrWhiteSpace(value);
    }

    private static Result<TranslationServerResponse> Failure(string code, string message, int? status = null)
    {
        return Result<TranslationServerResponse>.Failure(code, message,
            details: new TranslationServerFailureDetails(status));
    }

    private static Result<TranslationServerResponse> InvalidResponse()
    {
        return Failure(TranslationCaptureErrorCodes.InvalidResponse,
            "Translation Server returned an unsupported protocol response; no metadata was imported.");
    }

    private static Result<TranslationServerResponse> Expired()
    {
        return Failure(TranslationCaptureErrorCodes.SelectionExpired,
            "Translation selection expired or was already used; start a new request.");
    }

    private static Result<TranslationServerResponse> InvalidSelection()
    {
        return Failure(TranslationCaptureErrorCodes.InvalidSelection,
            "Select only choices offered by this Translation Server request.");
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    internal WebCaptureTargetSelection? GetSelectionTarget(string id)
    {
        lock (_gate)
        {
            Prune();
            return _selections.TryGetValue(id, out PendingSelection? pending) ? pending.Target : null;
        }
    }

    private sealed record PendingSelection(
        TranslationSelection Selection,
        string? Url,
        string? ServerSession,
        WebCaptureTargetSelection? Target);
}

/// <summary>Detached protocol payload. Only WebCaptureService maps and validates its API items.</summary>
public sealed record TranslationServerResponse(
    IReadOnlyList<JsonElement>? Items,
    TranslationSelection? Selection,
    string? SourceUri,
    WebCaptureTargetSelection? Target = null);
