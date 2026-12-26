using System.Buffers;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Results;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

public sealed partial class PluginViewSession : ViewModelBase
{
    public const string RequiredVerb = "view";

    internal const int MaxRequestBodyChars = 12 * 1024 * 1024;

    internal const int MaxPendingRequests = 16;

    private int _loadGeneration;
    private CancellationTokenSource? _loadCancellation;
    private IDevicePluginViews? _plugins;
    private CancellationTokenSource? _requestCancellation;
    private readonly SemaphoreSlim _requestSlots = new(MaxPendingRequests, MaxPendingRequests);
    private bool _live;

    public PluginViewSession(string pluginId, DevicePluginViewInfo view)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(view);
        PluginId = pluginId;
        View = view;
    }

    internal Func<string, CancellationToken, Task<Result<PluginManagedFilesView>>>? ManagedFileStatusAsync { get; set; }

    internal Func<string, CancellationToken, Task<Result<PluginManagedFilesView>>>? ConfirmManagedFilesAsync
    {
        get;
        set;
    }

    public string PluginId { get; }
    public DevicePluginViewInfo View { get; }
    [ExcludeFromDerivedGeneration] public string Title => View.Title;

    [ObservableProperty] public partial bool IsLoading { get; private set; }

    [ObservableProperty] public partial string? Html { get; private set; }

    [ObservableProperty] public partial string? ErrorText { get; private set; }

    [ObservableProperty] public partial string? PageUri { get; internal set; }

    public async Task<bool> LoadAsync(IDevicePluginViews plugins,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        int generation = ++_loadGeneration;
        CancellationTokenSource load = ReplaceLoadCancellation(cancellationToken);
        IsLoading = true;
        ErrorText = null;
        try
        {
            if (!plugins.AllowsVerb(PluginId, RequiredVerb))
            {
                ErrorText = UiText.Get("PluginViewPermissionMissing");
                return false;
            }

            Result<DevicePluginViewContent> result =
                await plugins.FetchAsync(PluginId, View.SourcePath, load.Token);
            if (generation != _loadGeneration)
            {
                return false;
            }

            if (result.IsFailure)
            {
                ErrorText = UiText.Format("PluginViewLoadFailed", result.ErrorCode, result.ErrorMessage);
                return false;
            }

            Html = result.Value.Content;
            _plugins = plugins;
            _requestCancellation = new CancellationTokenSource();
            _live = true;
            return true;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsLoading = false;
            }
        }
    }

    internal void ReportError(string message)
    {
        IsLoading = false;
        ErrorText = message;
    }

    public async Task<string?> HandleRequestAsync(string body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out JsonElement type) ||
                type.ValueKind != JsonValueKind.String ||
                !string.Equals(type.GetString(), PluginViewContextScript.PluginRequestMessageType,
                    StringComparison.Ordinal))
            {
                return null;
            }

            string? id = ReadRequestId(root);
            if (body.Length > MaxRequestBodyChars)
            {
                return WriteErrorReply(id, "request_too_large",
                    $"Request exceeds the {MaxRequestBodyChars}-character limit.");
            }

            if (id is null)
            {
                return WriteErrorReply(null, "invalid_request",
                    "Request 'id' must be a string of at most 128 characters.");
            }

            if (!TryReadString(root, "operation", out string? operation) ||
                operation is not ("fetch" or "send" or "files"))
            {
                return WriteErrorReply(id, "invalid_request",
                    "Request 'operation' must be \"fetch\", \"send\" or \"files\".");
            }

            string? path = null;
            if (operation is "fetch" or "send" &&
                (!TryReadString(root, "path", out path) || !IsValidPluginPath(path)))
            {
                return WriteErrorReply(id, "invalid_path",
                    "Request 'path' must be a declared plugin-relative path.");
            }

            string? action = null;
            if (root.TryGetProperty("action", out JsonElement actionElement))
            {
                if (actionElement.ValueKind != JsonValueKind.String)
                {
                    return WriteErrorReply(id, "invalid_request",
                        "Request 'action' must be a string when present.");
                }

                action = actionElement.GetString();
            }

            JsonElement args = default;
            if (root.TryGetProperty("args", out JsonElement argsElement))
            {
                if (argsElement.ValueKind != JsonValueKind.Object)
                {
                    return WriteErrorReply(id, "invalid_request",
                        "Request 'args' must be an object when present.");
                }

                args = argsElement.Clone();
            }

            string? requestId = null;
            if (root.TryGetProperty("request_id", out JsonElement requestIdElement))
            {
                if (requestIdElement.ValueKind != JsonValueKind.String)
                {
                    return WriteErrorReply(id, "invalid_request",
                        "Request 'request_id' must be a string when present.");
                }

                requestId = requestIdElement.GetString();
            }

            if (operation == "send" && string.IsNullOrEmpty(action))
            {
                return WriteErrorReply(id, "invalid_request",
                    "Request 'action' is required for the send operation.");
            }

            if (operation == "files" && action is not ("status" or "ensure"))
            {
                return WriteErrorReply(id, "invalid_request",
                    "Request 'action' for the files operation must be \"status\" or \"ensure\".");
            }

            IDevicePluginViews? plugins = Volatile.Read(ref _plugins);
            if (!_live || plugins is null)
            {
                return WriteErrorReply(id, "session_unavailable",
                    "The plugin view session is not loaded or was released.");
            }

            if (!plugins.AllowsVerb(PluginId, RequiredVerb))
            {
                return WriteErrorReply(id, "permission_denied",
                    "The 'view' grant for this plugin is not allowed.");
            }

            if (operation != "files" && !plugins.AllowsVerb(PluginId, operation!))
            {
                return WriteErrorReply(id, "permission_denied",
                    $"The '{operation}' grant is not allowed for this plugin.");
            }

            if (!_requestSlots.Wait(0))
            {
                return WriteErrorReply(id, "busy",
                    $"More than {MaxPendingRequests} plugin requests are already in flight.");
            }

            try
            {
                CancellationTokenSource? sessionCancellation = Volatile.Read(ref _requestCancellation);
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                    sessionCancellation?.Token ?? CancellationToken.None, cancellationToken);

                if (operation == "files")
                {
                    return await HandleFilesRequestAsync(id, action!, linked.Token)
                        .ConfigureAwait(false);
                }

                if (operation == "fetch")
                {
                    Result<DevicePluginViewContent> fetched = await plugins
                        .FetchAsync(PluginId, path!, linked.Token)
                        .ConfigureAwait(false);
                    if (fetched.IsFailure)
                    {
                        return WriteErrorReply(id, fetched.ErrorCode ?? "error",
                            fetched.ErrorMessage ?? "The fetch failed.");
                    }

                    return WriteOkReply(id, writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteString("content_type", fetched.Value.ContentType);
                        writer.WriteString("content", fetched.Value.Content);
                        writer.WriteEndObject();
                    });
                }

                Result<DevicePluginViewSendOutcome> sent = await plugins
                    .SendAsync(PluginId, path!, action!, args, requestId, linked.Token)
                    .ConfigureAwait(false);
                if (sent.IsFailure)
                {
                    return WriteErrorReply(id, sent.ErrorCode ?? "error",
                        sent.ErrorMessage ?? "The send failed.");
                }

                return WriteOkReply(id, writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("state", sent.Value.State);
                    writer.WritePropertyName("result");
                    JsonSerializer.Serialize(writer, sent.Value.Result);
                    writer.WriteEndObject();
                });
            }
            catch (OperationCanceledException)
            {
                return WriteErrorReply(id, "cancelled", "The plugin request was cancelled.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return WriteErrorReply(id, "internal_error", exception.Message);
            }
            finally
            {
                _requestSlots.Release();
            }
        }
    }

    internal static bool IsValidPluginPath(string path)
    {
        if (path.Length == 0)
        {
            return true;
        }

        if (path[0] == '/' || path.IndexOfAny('\\', ':', '\0') >= 0)
        {
            return false;
        }

        string trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return false;
        }

        foreach (string segment in trimmed.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private async Task<string> HandleFilesRequestAsync(string id, string action,
        CancellationToken cancellationToken)
    {
        Func<string, CancellationToken, Task<Result<PluginManagedFilesView>>>? handler =
            action == "status" ? ManagedFileStatusAsync : ConfirmManagedFilesAsync;
        if (handler is null)
        {
            return WriteErrorReply(id, "unsupported",
                "This host does not offer a managed-files capability to plugin views.");
        }

        Result<PluginManagedFilesView> managed = await handler(PluginId, cancellationToken)
            .ConfigureAwait(false);
        if (managed.IsFailure)
        {
            return WriteErrorReply(id, managed.ErrorCode ?? "error",
                managed.ErrorMessage ?? "The managed-files request failed.");
        }

        return WriteOkReply(id, writer => WriteManagedFilesReply(writer, managed.Value));
    }

    private static void WriteManagedFilesReply(Utf8JsonWriter writer, PluginManagedFilesView view)
    {
        writer.WriteStartObject();
        writer.WriteString("state", view.State);
        writer.WritePropertyName("files");
        writer.WriteStartArray();
        foreach (PluginManagedFileView file in view.Files)
        {
            writer.WriteStartObject();
            writer.WriteString("path", file.Path);
            writer.WriteString("state", file.State);
            if (file.ExpectedBytes is { } bytes)
            {
                writer.WriteNumber("expected_bytes", bytes);
            }

            if (file.Sha256 is { } sha256)
            {
                writer.WriteString("sha256", sha256);
            }

            if (file.Version is { } version)
            {
                writer.WriteString("version", version);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static string? ReadRequestId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out JsonElement element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? id = element.GetString();
        return id is { Length: <= 128 } ? id : null;
    }

    private static bool TryReadString(JsonElement root, string name,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)]
        out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return value is not null;
    }

    private static string WriteOkReply(string id, Action<Utf8JsonWriter> writeValue)
    {
        return WriteReply(id, true, writer =>
        {
            writer.WritePropertyName("value");
            writeValue(writer);
        });
    }

    private static string WriteErrorReply(string? id, string code, string message)
    {
        return WriteReply(id, false, writer =>
        {
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteString("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        });
    }

    private static string WriteReply(string? id, bool ok, Action<Utf8JsonWriter> writeBody)
    {
        ArrayBufferWriter<byte> buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            if (id is null)
            {
                writer.WriteNull("id");
            }
            else
            {
                writer.WriteString("id", id);
            }

            writer.WriteBoolean("ok", ok);
            writeBody(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public void Release()
    {
        _loadGeneration++;
        _live = false;
        Volatile.Write(ref _plugins, null);
        if (_loadCancellation is not null)
        {
            _loadCancellation.Cancel();
            _loadCancellation.Dispose();
            _loadCancellation = null;
        }

        CancellationTokenSource? requestCancellation = Volatile.Read(ref _requestCancellation);
        if (requestCancellation is not null)
        {
            Volatile.Write(ref _requestCancellation, null);
            requestCancellation.Cancel();
            requestCancellation.Dispose();
        }

        IsLoading = false;
        Html = null;
        PageUri = null;
    }

    private CancellationTokenSource ReplaceLoadCancellation(CancellationToken linked)
    {
        if (_loadCancellation is not null)
        {
            _loadCancellation.Cancel();
            _loadCancellation.Dispose();
        }

        _loadCancellation = linked.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(linked)
            : new CancellationTokenSource();
        return _loadCancellation;
    }
}
