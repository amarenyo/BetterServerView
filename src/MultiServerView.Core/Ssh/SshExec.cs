using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace MultiServerView.Core.Ssh;

public sealed record ExecResult(string StdOut, string StdErr, int ExitCode, bool TimedOut);

/// <summary>Runs commands on a host over SSH (no terminal), through jump hosts if configured.</summary>
public static class SshExec
{
    public const int MaxOutputChars = 200_000;
    private const int MaxOutputBytes = MaxOutputChars * 4;

    public static async Task<ExecResult> RunAsync(ServerEntry server, KeyEntry? key, Func<string, int, string, HostKeyTrust> check, JumpResolver? jumps,
        string command, TimeSpan timeout, CancellationToken ct = default)
    {
        using var session = await SshExecSession.ConnectAsync(server, key, check, jumps, ct);
        return await session.RunAsync(command, timeout, ct);
    }

    public static async Task<ExecResult> RunOnClientAsync(SshClient client, string command, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = timeout;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var execTask = cmd.ExecuteAsync(ct);
        var stdoutTask = ReadCappedAsync(cmd.OutputStream, MaxOutputBytes, readCts.Token);
        var stderrTask = ReadCappedAsync(cmd.ExtendedOutputStream, MaxOutputBytes, readCts.Token);

        try
        {
            await execTask;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            readCts.Cancel();
            throw;
        }
        catch (SshOperationTimeoutException)
        {
            readCts.Cancel();
            var (outText, outTrunc) = await stdoutTask;
            var (errText, errTrunc) = await stderrTask;
            return new ExecResult(Trim(outText, outTrunc), Trim(errText, errTrunc), -1, true);
        }

        // Command finished; allow a short drain window for any remaining pipe bytes before cancelling readers.
        readCts.CancelAfter(500);
        var (stdout, stdoutTrunc) = await stdoutTask;
        var (stderr, stderrTrunc) = await stderrTask;
        return new ExecResult(Trim(stdout, stdoutTrunc), Trim(stderr, stderrTrunc), cmd.ExitStatus ?? 0, false);
    }

    private static async Task<(string Text, bool Truncated)> ReadCappedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        var truncated = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                if (n <= 0) break;
                if (ms.Length < maxBytes)
                {
                    var take = (int)Math.Min(n, maxBytes - ms.Length);
                    ms.Write(buf, 0, take);
                    if (take < n) truncated = true;
                }
                else
                {
                    truncated = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SshException)
        {
            // command cancelled or stream closed; return any output captured so far
        }
        return (System.Text.Encoding.UTF8.GetString(ms.ToArray()), truncated);
    }

    /// <summary>True when an exception indicates a broken transport/connection that may succeed on a fresh reconnect.</summary>
    public static bool IsConnectionError(Exception ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            switch (cur)
            {
                case SshAuthenticationException:
                case SshOperationTimeoutException:
                case SshPassPhraseNullOrEmptyException:
                case SftpPathNotFoundException:
                case SftpPermissionDeniedException:
                    return false;
                case SshConnectionException:
                case SocketException:
                case ObjectDisposedException:
                case IOException:
                case SshException:
                    return true;
            }
        }
        return false;
    }

    private static string Trim(string? s, bool alreadyTruncated = false)
    {
        if (string.IsNullOrEmpty(s)) return alreadyTruncated ? "\n[output truncated]" : "";
        if (s.Length > MaxOutputChars) return s[..MaxOutputChars] + "\n[output truncated]";
        return alreadyTruncated ? s + "\n[output truncated]" : s;
    }
}

/// <summary>A reusable SSH command execution connection (including its jump tunnel, if any).</summary>
public sealed class SshExecSession : IDisposable
{
    private SshClient? _client;
    private JumpTunnel? _tunnel;

    private SshExecSession(SshClient client, JumpTunnel? tunnel)
    {
        _client = client;
        _tunnel = tunnel;
    }

    public bool IsConnected => _client?.IsConnected == true && (_tunnel == null || _tunnel.IsConnected);

    public static async Task<SshExecSession> ConnectAsync(ServerEntry server, KeyEntry? key, Func<string, int, string, HostKeyTrust> check,
        JumpResolver? jumps, CancellationToken ct = default)
    {
        var tunnel = await JumpTunnel.OpenAsync(server, jumps, check, ct);
        SshClient? client = null;
        try
        {
            client = new SshClient(SshConnector.BuildConnectionInfo(server, key, tunnel?.Host, tunnel?.Port)) { KeepAliveInterval = SshConnector.KeepAlive };
            var hostKeyError = SshConnector.HookHostKey(client, server, check, null);
            try
            {
                await Task.Run(() => client.Connect(), ct);
            }
            catch (Exception ex)
            {
                throw new SshConnectException(hostKeyError() ?? SshConnector.Describe(ex), ex);
            }
            return new SshExecSession(client, tunnel);
        }
        catch
        {
            try { client?.Dispose(); } catch { /* does not matter during cleanup */ }
            try { tunnel?.Dispose(); } catch { /* does not matter during cleanup */ }
            throw;
        }
    }

    public Task<ExecResult> RunAsync(string command, TimeSpan timeout, CancellationToken ct = default)
    {
        var client = _client ?? throw new InvalidOperationException("The SSH connection is not open.");
        return SshExec.RunOnClientAsync(client, command, timeout, ct);
    }

    public void Disconnect()
    {
        try { _client?.Disconnect(); } catch { /* does not matter during cleanup */ }
    }

    public void Dispose()
    {
        try { _client?.Dispose(); } catch { /* does not matter during cleanup */ }
        try { _tunnel?.Dispose(); } catch { /* does not matter during cleanup */ }
        _client = null;
        _tunnel = null;
    }
}
