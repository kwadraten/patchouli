using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Patchouli.Core.CitationInterop;
using Patchouli.Host.Import;
using Patchouli.Host.ZoteroConnector;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;
using Patchouli.UI;

namespace Patchouli.Host.CitationInterop;

/// <summary>Lifecycle state of the loopback citation interop service.</summary>
public enum CitationInteropHostStatus
{
    Stopped,
    Starting,
    Running,
    Error
}

/// <summary>Observable status snapshot for the settings UI.</summary>
public sealed record CitationInteropHostStatusSnapshot(
    CitationInteropHostStatus Status,
    string Detail,
    string? Endpoint)
{
    public bool IsRunning => Status == CitationInteropHostStatus.Running;
}

/// <summary>
/// Owns the device-local shared listener (ADR 0058), resolving the admitted Library at
/// request entry. Library switches invalidate interactive waits without stopping Kestrel;
/// only settings changes and application shutdown stop the listener. The standalone
/// constructor retains single-session ownership for existing embedding callers.
/// Disabled by default; a failed bind never takes down MCP or the
/// library — it lands in <see cref="CitationInteropHostStatus.Error"/> with a
/// diagnosable detail the settings page shows verbatim.
/// </summary>
public sealed class CitationInteropHost : IAsyncDisposable
{
    private readonly ILibraryUseCases? _useCases;
    private readonly Composition.LibraryDeviceRuntime? _runtime;

    private readonly
        System.Runtime.CompilerServices.ConditionalWeakTable<Composition.LibrarySession, CaywRequestHandler> _handlers =
            new();

    private readonly ICitationDesktopBridge _bridge;
    private readonly UploadStagingService? _uploads;
    private readonly Action<Exception, string, string?> _reportUnexpectedException;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private CitationInteropHttpServer? _server;
    private CancellationTokenSource? _generationShutdown;
    private bool _disposed;

    public CitationInteropHost(ILibraryUseCases useCases, ICitationDesktopBridge bridge,
        Action<Exception, string, string?> reportUnexpectedException)
        : this(useCases, bridge, reportUnexpectedException, null)
    {
    }

    /// <param name="uploads">Attachment staging (issue #59 M3); null leaves the endpoint 501.</param>
    internal CitationInteropHost(ILibraryUseCases useCases, ICitationDesktopBridge bridge,
        Action<Exception, string, string?> reportUnexpectedException,
        UploadStagingService? uploads)
    {
        _useCases = useCases;
        _bridge = bridge;
        _uploads = uploads;
        _reportUnexpectedException = reportUnexpectedException;
    }

    internal CitationInteropHost(Composition.LibraryDeviceRuntime runtime,
        Action<Exception, string, string?> reportUnexpectedException, UploadStagingService uploads,
        ICitationDesktopBridge? desktopBridge = null)
    {
        _runtime = runtime;
        _bridge = desktopBridge ?? UnavailableCitationDesktopBridge.Instance;
        _uploads = uploads;
        _reportUnexpectedException = reportUnexpectedException;
    }

    internal TranslatorStore? Translators { get; init; }
    public UI.Device.IDeviceTranslatorStore? TranslatorStore => Translators;

    public CitationInteropHostStatusSnapshot Status { get; private set; } =
        new(CitationInteropHostStatus.Stopped, "兼容服务未启动。", null);

    public bool IsRunning => Status.IsRunning;

    /// <summary>The configured endpoint (also shown while stopped/errored so the
    /// settings page can explain what would be contacted).</summary>
    public string? Endpoint => Status.Endpoint;

    public event EventHandler? StatusChanged;

    /// <summary>The same Library interaction instance exposed by the owning session.</summary>
    public ICitationUseCases Citations
    {
        get
        {
            if (_useCases is not null)
            {
                return _useCases.Citations;
            }

            using ILibraryRequestLease? lease = _runtime?.TryAcquire();
            return lease?.UseCases.Citations ?? throw new InvalidOperationException("No Library session is admitted.");
        }
    }

    public async Task StartAsync(CitationInteropAppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (_server is not null)
            {
                return;
            }

            if (!settings.ListenerRequired)
            {
                SetStatus(CitationInteropHostStatus.Stopped,
                    "CAYW / TexPile 与 Zotero Connector 均已在设置中关闭。", null);
                return;
            }

            int port = CitationInteropAppSettings.NormalizePort(settings.Port);
            SetStatus(CitationInteropHostStatus.Starting, "正在启动兼容服务…", settings.Endpoint);

            if (settings.Enabled && _useCases is { Capabilities.CitationInterop: false })
            {
                SetStatus(CitationInteropHostStatus.Error,
                    $"{SessionErrorCodes.CapabilityUnavailable}: citation interop is unavailable in this session.",
                    settings.Endpoint);
                return;
            }

            Action<Exception, string> report = (exception, context) =>
                _reportUnexpectedException(exception, "citation-interop", context);
            CancellationTokenSource generationShutdown = new();
            CancellationToken generationToken = generationShutdown.Token;
            CitationInteropHttpServer server;
            if (_runtime is { } runtime)
            {
                server = new CitationInteropHttpServer(() =>
                {
                    Composition.LibraryDeviceRuntime.RequestLease? lease = runtime.Acquire();
                    if (lease is null)
                    {
                        return null;
                    }

                    try
                    {
                        ICitationUseCases service = lease.UseCases.Citations;
                        CaywRequestHandler cayw = lease.LocalSession is { } local
                            ? _handlers.GetValue(local, session => new CaywRequestHandler(service,
                                session.CitationBridge,
                                reportUnexpected: report))
                            : new CaywRequestHandler(service, _bridge, reportUnexpected: report);
                        ILibraryUseCases requestUseCases = lease.UseCases;
                        ZoteroConnectorRequestHandler? connector =
                            settings.ZoteroConnectorEnabled && requestUseCases.Capabilities.WebCapture
                                ? new ZoteroConnectorRequestHandler(
                                    () => requestUseCases.Capabilities.WebCapture ? requestUseCases.Capture : null,
                                    report, generationToken, _uploads, Translators?.Registry)
                                : null;
                        return new CitationInteropRequestLease(cayw, new JsonRpcHandler(service), connector, lease);
                    }
                    catch
                    {
                        lease.Dispose();
                        throw;
                    }
                }, report, generationShutdown.Token, settings.ZoteroConnectorEnabled, settings.Enabled);
            }
            else
            {
                ICitationUseCases service = _useCases!.Citations;
                ZoteroConnectorRequestHandler? connector = settings.ZoteroConnectorEnabled
                    ? new ZoteroConnectorRequestHandler(
                        () => _useCases.Capabilities.WebCapture ? _useCases.Capture : null,
                        report, generationShutdown.Token, _uploads, Translators?.Registry)
                    : null;
                server = new CitationInteropHttpServer(
                    new CaywRequestHandler(service, _bridge, reportUnexpected: report),
                    new JsonRpcHandler(service), report, generationShutdown.Token, connector, settings.Enabled);
            }

            try
            {
                await server.StartAsync(port, cancellationToken);
            }
            catch (Exception exception)
            {
                await server.DisposeAsync();
                generationShutdown.Dispose();
                SetStatus(CitationInteropHostStatus.Error, DescribeStartFailure(exception, port), settings.Endpoint);
                return;
            }

            _server = server;
            _generationShutdown = generationShutdown;
            string citationDetail = !settings.Enabled
                ? "CAYW / TexPile 已关闭。"
                : _runtime is not null
                    ? "CAYW / TexPile 请求使用当前书库；未打开书库时返回不可用。"
                    : _bridge.IsInteractiveAvailable
                        ? "CAYW 选择器与 TexPile JSON-RPC 均可用。"
                        : "（headless）TexPile JSON-RPC 可用，交互式 CAYW 返回 ui_unavailable。";
            string connectorDetail = settings.ZoteroConnectorEnabled ? "Zotero Connector 题录保存已启用。" : "";
            SetStatus(CitationInteropHostStatus.Running, $"兼容服务运行中：{citationDetail}{connectorDetail}",
                settings.Endpoint);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(string detail = "兼容服务已停止。")
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            CitationInteropHttpServer? server = _server;
            _server = null;
            CancellationTokenSource? generationShutdown = _generationShutdown;
            _generationShutdown = null;

            // Cancel in-flight picks FIRST, while the connections are still
            // up: the handler converges them to the cancelled shape (200,
            // empty body, no clipboard/selection side effects) and releases
            // the interactive gate, so the Kestrel stop below drains
            // immediately instead of waiting out a picker that could still
            // confirm against the old library.
            generationShutdown?.Cancel();
            if (server is not null)
            {
                await server.DisposeAsync();
            }

            generationShutdown?.Dispose();
            SetStatus(CitationInteropHostStatus.Stopped, detail, null);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RestartAsync(CitationInteropAppSettings settings,
        CancellationToken cancellationToken = default)
    {
        await StopAsync("正在重启兼容服务…");
        await StartAsync(settings, cancellationToken);
    }

    public async Task ShutdownAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync("应用正在退出，兼容服务已停止。");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        // Stop before flagging disposal: ShutdownAsync is a no-op once _disposed is set, which
        // previously left the Kestrel listener running after DisposeAsync returned.
        await StopAsync("应用正在退出，兼容服务已停止。");
        _disposed = true;
        _lifecycleGate.Dispose();
    }

    private static string DescribeStartFailure(Exception exception, int port)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } or
                AddressInUseException)
            {
                return $"端口 {port} 已被占用，兼容服务无法启动。常见原因是 Zotero（Better BibTeX）正在使用同一端口：" +
                       "请关闭 Zotero，或在设置中为 Patchouli 改用其他端口（同时更新编辑器/TexPile 的连接配置）。";
            }
        }

        return $"兼容服务启动失败（{exception.GetType().Name}）。请检查端口 {port} 是否可用；详细原因已写入应用诊断日志。";
    }

    private void SetStatus(CitationInteropHostStatus status, string detail, string? endpoint)
    {
        Status = new CitationInteropHostStatusSnapshot(status, detail, endpoint);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
