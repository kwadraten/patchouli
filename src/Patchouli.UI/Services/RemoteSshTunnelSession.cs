using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Patchouli.UI.Services;

public sealed record RemoteSshConnectRequest(
    string SshTarget,
    string? RemoteExecutablePath,
    string? RemoteDatabasePath,
    int TtlMinutes = 60,
    bool ReadOnly = false);

public sealed class RemoteSshTunnelSession : IAsyncDisposable
{
    private const string ReadyPrefix = "PATCHOULI_PEER_READY ";
    private readonly Process _remote;
    private readonly Process _forward;
    private int _disposed;

    private RemoteSshTunnelSession(Process remote, Process forward, int localPort, string token)
    {
        _remote = remote;
        _forward = forward;
        Endpoint = FormattableString.Invariant($"http://127.0.0.1:{localPort}");
        Token = token;
    }

    public string Endpoint { get; }
    public string Token { get; }

    public static string BuildRemoteHeadlessCommand(RemoteSshConnectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.TtlMinutes);

        string executable = string.IsNullOrEmpty(request.RemoteExecutablePath)
            ? "Patchouli.UI"
            : QuoteRemoteArgument(request.RemoteExecutablePath, nameof(request.RemoteExecutablePath));
        string scope = request.ReadOnly ? "read" : "full";
        string command = FormattableString.Invariant(
            $"{executable} --headless --peer --peer-port 0 --peer-ttl-minutes {request.TtlMinutes} --peer-scope {scope} --peer-print-ready");
        if (!string.IsNullOrEmpty(request.RemoteDatabasePath))
        {
            command += " --db " + QuoteRemoteArgument(request.RemoteDatabasePath, nameof(request.RemoteDatabasePath));
        }

        return command;
    }

    public static bool TryParseReadyLine(string line, out int remotePort, out string token)
    {
        remotePort = 0;
        token = "";
        if (!line.StartsWith(ReadyPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(line.AsMemory(ReadyPrefix.Length));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("port", out JsonElement portValue) ||
                portValue.ValueKind != JsonValueKind.Number ||
                !portValue.TryGetInt32(out int port) || port is < 1 or > 65535 ||
                !root.TryGetProperty("token", out JsonElement tokenValue) ||
                tokenValue.ValueKind != JsonValueKind.String ||
                tokenValue.GetString() is not { } parsedToken || string.IsNullOrWhiteSpace(parsedToken))
            {
                return false;
            }

            remotePort = port;
            token = parsedToken;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public static async Task<RemoteSshTunnelSession> ConnectAsync(
        RemoteSshConnectRequest request, CancellationToken cancellationToken)
    {
        string command = BuildRemoteHeadlessCommand(request);
        if (string.IsNullOrWhiteSpace(request.SshTarget) || request.SshTarget[0] == '-' ||
            request.SshTarget.Any(char.IsWhiteSpace) || request.SshTarget.Any(char.IsControl))
        {
            throw new ArgumentException("请输入有效的 SSH 主机或别名。", nameof(request.SshTarget));
        }

        cancellationToken.ThrowIfCancellationRequested();
        using TcpListener reservation = new(IPAddress.Loopback, 0);
        reservation.Start();
        int localPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        Process? remote = null;
        Process? forward = null;
        try
        {
            TaskCompletionSource<(int Port, string Token)?> ready =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            remote = StartSsh("-T", "-o", "ClearAllForwardings=yes", request.SshTarget, command);
            remote.OutputDataReceived += (_, args) =>
            {
                if (args.Data is null)
                {
                    ready.TrySetResult(null);
                }
                else if (!ready.Task.IsCompleted && TryParseReadyLine(args.Data, out int port, out string token))
                {
                    ready.TrySetResult((port, token));
                }
            };
            remote.BeginOutputReadLine();
            remote.BeginErrorReadLine();

            (int Port, string Token)? announcement = await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (announcement is not { } peer || remote.HasExited)
            {
                throw new IOException("SSH 会话在远端书库就绪前已退出。");
            }

            timeout.Token.ThrowIfCancellationRequested();
            string forwarding = FormattableString.Invariant($"127.0.0.1:{localPort}:127.0.0.1:{peer.Port}");
            reservation.Stop();
            forward = StartSsh("-o", "ExitOnForwardFailure=yes", "-N", "-L", forwarding, request.SshTarget);
            forward.BeginOutputReadLine();
            forward.BeginErrorReadLine();
            await WaitForForwardAsync(remote, forward, localPort, timeout.Token).ConfigureAwait(false);

            RemoteSshTunnelSession session = new(remote, forward, localPort, peer.Token);
            remote = null;
            forward = null;
            return session;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                 timeout.IsCancellationRequested)
        {
            throw new TimeoutException("SSH 连接超时。");
        }
        finally
        {
            await Task.WhenAll(StopAsync(forward), StopAsync(remote)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await Task.WhenAll(StopAsync(_forward), StopAsync(_remote)).ConfigureAwait(false);
        }
    }

    private static string QuoteRemoteArgument(string value, string parameterName)
    {
        if (value.Any(character => char.IsControl(character) || character is '\u2028' or '\u2029'))
        {
            throw new ArgumentException("远端路径不能包含换行或控制字符。", parameterName);
        }

        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static Process StartSsh(params string[] arguments)
    {
        ProcessStartInfo startInfo = new("ssh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // Keep both connections owned by their respective processes even for aliases that use SSH multiplexing.
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add("BatchMode=yes");
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add("ControlPath=none");
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(startInfo) ?? throw new IOException("无法启动 SSH 客户端。");
        }
        catch (Win32Exception exception)
        {
            throw new IOException("无法启动 SSH 客户端。", exception);
        }
    }

    private static async Task WaitForForwardAsync(
        Process remote, Process forward, int localPort, CancellationToken cancellationToken)
    {
        while (!remote.HasExited && !forward.HasExited)
        {
            using TcpClient client = new(AddressFamily.InterNetwork);
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, localPort, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!remote.HasExited && !forward.HasExited)
                {
                    return;
                }
            }
            catch (SocketException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new IOException("SSH 端口转发未能建立。");
    }

    private static async Task StopAsync(Process? process)
    {
        if (process is null)
        {
            return;
        }

        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception &&
                                              process.HasExited)
            {
                // SSH exited between the check and the kill request.
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }
}
