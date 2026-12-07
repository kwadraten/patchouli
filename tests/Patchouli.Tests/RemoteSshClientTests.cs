using Patchouli.UI.Services;

namespace Patchouli.Tests;

public sealed class RemoteSshClientTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    public void Headless_command_defaults_to_patchouli_and_the_remote_default_library(string? executable,
        string? database)
    {
        RemoteSshConnectRequest request = new("reader@host", executable, database);

        Assert.Equal(
            "Patchouli.UI --headless --peer --peer-port 0 --peer-ttl-minutes 60 --peer-scope full --peer-print-ready",
            RemoteSshTunnelSession.BuildRemoteHeadlessCommand(request));
    }

    [Fact]
    public void Headless_command_quotes_custom_paths_and_sets_scope_and_ttl()
    {
        RemoteSshConnectRequest request = new("library-host", "/opt/Patchouli App/Patchouli.UI",
            "/srv/My Library.sqlite",
            20, true);

        Assert.Equal(
            "'/opt/Patchouli App/Patchouli.UI' --headless --peer --peer-port 0 --peer-ttl-minutes 20 --peer-scope read --peer-print-ready --db '/srv/My Library.sqlite'",
            RemoteSshTunnelSession.BuildRemoteHeadlessCommand(request));
    }

    [Fact]
    public void Headless_command_escapes_embedded_single_quotes_and_keeps_shell_metacharacters_literal()
    {
        RemoteSshConnectRequest request = new("library-host", "/opt/reader's/Patchouli.UI",
            "/srv/it's $(library).sqlite");

        Assert.Equal(
            "'/opt/reader'\\''s/Patchouli.UI' --headless --peer --peer-port 0 --peer-ttl-minutes 60 --peer-scope full --peer-print-ready --db '/srv/it'\\''s $(library).sqlite'",
            RemoteSshTunnelSession.BuildRemoteHeadlessCommand(request));
    }

    [Theory]
    [InlineData("/opt/bad\npath", null, "RemoteExecutablePath")]
    [InlineData("\t", null, "RemoteExecutablePath")]
    [InlineData(null, "/srv/bad\rpath", "RemoteDatabasePath")]
    [InlineData(null, "/srv/bad\0path", "RemoteDatabasePath")]
    [InlineData(null, "/srv/bad\u2028path", "RemoteDatabasePath")]
    public void Headless_command_rejects_line_breaks_and_control_characters(
        string? executable, string? database, string parameterName)
    {
        RemoteSshConnectRequest request = new("reader@host", executable, database);

        Assert.Throws<ArgumentException>(parameterName,
            () => RemoteSshTunnelSession.BuildRemoteHeadlessCommand(request));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4537)]
    [InlineData(65535)]
    public void Ready_line_returns_the_port_and_token(int port)
    {
        string line = FormattableString.Invariant(
            $"PATCHOULI_PEER_READY {{\"endpoint\":\"http://127.0.0.1:{port}\",\"port\":{port},\"token\":\"access-token\"}}");

        Assert.True(RemoteSshTunnelSession.TryParseReadyLine(line, out int remotePort, out string token));
        Assert.Equal(port, remotePort);
        Assert.Equal("access-token", token);
    }

    [Theory]
    [InlineData("An SSH login banner")]
    [InlineData("PATCHOULI_PEER_READY {broken json")]
    [InlineData("PATCHOULI_PEER_READY []")]
    [InlineData("PATCHOULI_PEER_READY {\"token\":\"access-token\"}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":0,\"token\":\"access-token\"}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":65536,\"token\":\"access-token\"}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":\"4537\",\"token\":\"access-token\"}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":4537}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":4537,\"token\":null}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":4537,\"token\":\"\"}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":4537,\"token\":\"  \"}")]
    [InlineData("PATCHOULI_PEER_READY {\"port\":4537,\"token\":\"\\uD800\"}")]
    public void Invalid_ready_line_returns_no_port_or_token(string line)
    {
        Assert.False(RemoteSshTunnelSession.TryParseReadyLine(line, out int remotePort, out string token));
        Assert.Equal(0, remotePort);
        Assert.Empty(token);
    }
}
