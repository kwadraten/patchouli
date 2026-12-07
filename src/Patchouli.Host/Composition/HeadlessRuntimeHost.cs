using Patchouli.Core.Diagnostics;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Mcp;
using Patchouli.Host.Remote;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.UI.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Patchouli.Host.Composition;

public sealed record HeadlessPeerOptions(
    bool Enabled = false,
    int? PortOverride = null,
    string? ExplicitToken = null,
    bool IssueSessionToken = false,
    int? TtlMinutes = null,
    bool? ReadOnly = null,
    bool PrintReadyJson = false)
{
    public override string ToString()
    {
        return "Headless peer options";
    }
}

/// <summary>Runs the UI executable as the persistent, UI-less owner of one Library.</summary>
public static class HeadlessRuntimeHost
{
    public static Task<int> RunAsync(
        string databasePath,
        int? portOverride = null,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(databasePath, portOverride, null, cancellationToken);
    }

    public static Task<int> RunAsync(string? databasePath, int? mcpPortOverride, HeadlessPeerOptions? peerOptions,
        CancellationToken cancellationToken = default)
    {
        UI.PlatformAppPaths appPaths = new();
        UnexpectedExceptions.Configure(appPaths);
        UnexpectedExceptionReporter.Configure(ReportUnexpected);
        return RunAsync(databasePath, mcpPortOverride, peerOptions, appPaths, Console.Out, cancellationToken);
    }

    public static Task<int> RunAsync(string? databasePath, int? mcpPortOverride, bool peerEnabled, int? peerPort,
        string? peerToken, int? peerTtlMinutes, bool? peerReadOnly, bool peerPrintReady)
    {
        return RunAsync(databasePath, mcpPortOverride, new HeadlessPeerOptions(peerEnabled, peerPort, peerToken,
            peerTtlMinutes.HasValue, peerTtlMinutes, peerReadOnly,
            peerPrintReady));
    }

    internal static async Task<int> RunAsync(string? databasePath, int? mcpPortOverride,
        HeadlessPeerOptions? peerOptions, UI.IAppPaths appPaths, TextWriter readyOutput,
        CancellationToken cancellationToken)
    {
        using PosixSignalRegistration? hangup = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true);
        using HostActivityTracker activityTracker = new();
        LibrarySession? session = null;
        LibraryDeviceRuntime? deviceRuntime = null;
        try
        {
            UI.AppStorageLocations paths = appPaths.Resolve();
            UI.PatchouliAppSettings appSettings = UI.PatchouliAppSettings.Load(appPaths);
            LibrarySessionOpenRequest request = new(
                string.IsNullOrWhiteSpace(databasePath) ? appSettings.Runtime.RuntimeDatabasePath : databasePath,
                LibrarySessionOwnership.Headless,
                appSettings,
                paths.UserSettingsPath,
                ReportUnexpected: ReportUnexpected,
                ActivityTracker: activityTracker,
                AppPaths: appPaths,
                CitationBridgeFactory: _ => new UnavailableCitationDesktopBridge(),
                CreateWatcherAndOrchestrator: false,
                LeaseDirectory: Path.Combine(paths.DataDirectory, "runtime-hosts"));
            deviceRuntime = new LibraryDeviceRuntime(request);
            session = (LibrarySession)await deviceRuntime.OpenAsync(request, cancellationToken);

            HostServices services = session.Services;
            Result<LibraryMetadata> library = await services.Library.GetCurrentLibraryAsync(cancellationToken);
            if (library.IsFailure)
            {
                Console.Error.WriteLine("[headless-host] the database does not contain an initialized Library");
                return 1;
            }

            McpServerSettings settings = services.StartupSettings.Mcp;
            if (mcpPortOverride is not null)
            {
                settings = settings with { Port = mcpPortOverride.Value };
            }

            McpServerHost host = session.Mcp;
            await host.StartAsync(settings, cancellationToken);
            if (!host.IsRunning && mcpPortOverride is null)
            {
                settings = settings with { Port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort() };
                await host.StartAsync(settings, cancellationToken);
            }

            if (!host.IsRunning)
            {
                return 1;
            }

            UI.RemotePeerAppSettings peerSettings = appSettings.RemotePeer ?? new UI.RemotePeerAppSettings();
            if (peerOptions?.Enabled == true || peerSettings.Enabled)
            {
                await StartPeerAsync(deviceRuntime.CatalogPeer, peerSettings, peerOptions, readyOutput,
                    cancellationToken);
            }

            // Citation interop (issue #14): headless hosts expose the TexPile
            // JSON-RPC subset only; interactive CAYW fails fast with
            // ui_unavailable. A failed interop bind never takes down MCP.
            await session.CitationInterop.StartAsync(services.StartupSettings.CitationInterop, cancellationToken);
            Console.Error.WriteLine($"[headless-host] citation interop: {session.CitationInterop.Status.Detail}");

            // Expose the lease InstanceId via /health for cross-namespace discovery.
            // A CLI in a different PID namespace (e.g., another `flatpak run` instance)
            // cannot verify the host via PID, but the network namespace is shared
            // (--share=network), so it can verify via the health endpoint. PublishAsync
            // stamps host identity first, then writes the discovery record.
            await session.PublishAsync(cancellationToken);
            Console.Error.WriteLine($"[headless-host] listening at {host.Endpoint}");

            using CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                Task takeover = session.WaitForTakeoverRequestAsync(shutdown.Token);
                Task stopped = host.WaitForShutdownAsync(shutdown.Token);
                Task completed = await Task.WhenAny(takeover, stopped);
                if (completed == takeover)
                {
                    await takeover;
                    Console.Error.WriteLine("[headless-host] desktop takeover accepted");
                }

                shutdown.Cancel();
                await session.CitationInterop.ShutdownAsync();
                await host.StopAsync("Runtime host is shutting down.", CancellationToken.None);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                await session.CitationInterop.ShutdownAsync();
                await host.StopAsync("Runtime host is shutting down.", CancellationToken.None);
            }

            return 0;
        }
        catch (LibrarySessionAlreadyOwnedException)
        {
            Console.Error.WriteLine("[headless-host] the Library is already owned by another runtime host");
            return 8;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception) when (exception is LibraryRequiresNewerHostException
                                              or UnsupportedLibrarySchemaException or InvalidDataException)
        {
            Console.Error.WriteLine($"[headless-host] {exception.Message}");
            return 1;
        }
        catch (Exception exception)
        {
            ReportUnexpected(exception, "headless-host", "run");
            return 1;
        }
        finally
        {
            if (deviceRuntime is not null)
            {
                await deviceRuntime.DisposeAsync();
            }
            else if (session is not null)
            {
                await session.DisposeAsync();
            }
        }
    }

    private static void ReportUnexpected(Exception exception, string boundary, string? operation)
    {
        string context = operation is null ? boundary : $"{boundary}/{operation}";
        string errorId = UnexpectedExceptions.Sink.Report(exception, boundary, operation);
        Console.Error.WriteLine(McpOutputSanitizer.Sanitize(
            $"Unexpected error in {context} (error id {errorId}); review the Patchouli host log."));
    }

    private static async Task StartPeerAsync(CatalogPeerHost peer, UI.RemotePeerAppSettings settings,
        HeadlessPeerOptions? options, TextWriter readyOutput, CancellationToken cancellationToken)
    {
        int port = options?.PortOverride ?? settings.Port;
        if (port == 0)
        {
            port = RuntimeHostCoordinator.ReserveEphemeralLoopbackPort();
        }

        string? explicitToken = options?.ExplicitToken;
        string? token = string.IsNullOrWhiteSpace(explicitToken) ? settings.PersistentToken : explicitToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            bool readOnly = options?.ReadOnly ??
                            (string.IsNullOrWhiteSpace(explicitToken) && settings.PersistentScope == "read");
            await peer.SetPersistentCredentialAsync(token, readOnly, cancellationToken);
        }
        else
        {
            token = null;
        }

        if (options is not null && (options.IssueSessionToken || (options.Enabled && token is null)))
        {
            CatalogPeerCredentialGrant grant = await peer.IssueCredentialAsync(
                TimeSpan.FromMinutes(options.TtlMinutes ?? 60), options.ReadOnly == true, cancellationToken);
            token = grant.TakeSecret();
        }

        await peer.StartAsync(port, cancellationToken);
        if (options?.PrintReadyJson == true)
        {
            string json = JsonSerializer.Serialize(new { endpoint = peer.Endpoint, port, token = token ?? "" });
            readyOutput.WriteLine($"PATCHOULI_PEER_READY {json}");
            readyOutput.Flush();
        }
    }
}
