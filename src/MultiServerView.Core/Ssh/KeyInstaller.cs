using System.Text.RegularExpressions;
using Renci.SshNet;

namespace MultiServerView.Core.Ssh;

/// <summary>Adds a public key to ~/.ssh/authorized_keys of a Unix server (like ssh-copy-id).</summary>
public static class KeyInstaller
{
    private const int MaxPublicKeyLineLength = 16_384;

    private static readonly Regex OpenSshPublicKeyPattern = new(
        @"^(ssh-(ed25519|rsa|dss)|ecdsa-sha2-nistp(256|384|521)|sk-ssh-ed25519@openssh\.com|sk-ecdsa-sha2-nistp256@openssh\.com)[ \t]+([A-Za-z0-9+/]+={0,3})(?:[ \t]+[^\r\n'\x00-\x1f\x7f]+)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Validates that a line is a strict single-line OpenSSH public key without options, quotes, or control chars.</summary>
    public static bool IsValidPublicKeyLine(string? publicKeyLine)
    {
        if (string.IsNullOrWhiteSpace(publicKeyLine)) return false;
        var line = publicKeyLine.Trim();
        if (line.Length == 0 || line.Length > MaxPublicKeyLineLength) return false;
        var match = OpenSshPublicKeyPattern.Match(line);
        if (!match.Success) return false;
        var keyBlob = match.Groups[4].Value;
        var buf = new byte[(keyBlob.Length * 3) / 4 + 4];
        return Convert.TryFromBase64String(keyBlob, buf, out var written) && written >= 16;
    }

    public static async Task InstallAsync(ServerEntry server, KeyEntry? loginKey, string publicKeyLine,
        Func<string, int, string, HostKeyTrust> checkHostKey, JumpResolver? jumps, CancellationToken ct = default)
    {
        var line = publicKeyLine.Trim();
        if (!IsValidPublicKeyLine(line))
            throw new SshConnectException("The public key is invalid.");

        var tunnel = await JumpTunnel.OpenAsync(server, jumps, checkHostKey, ct);
        SshClient? client = null;
        Func<string?>? hostKeyError = null;
        try
        {
            var info = SshConnector.BuildConnectionInfo(server, loginKey, tunnel?.Host, tunnel?.Port);
            client = new SshClient(info);
            hostKeyError = SshConnector.HookHostKey(client, server, checkHostKey, null);
            await Task.Run(() => client.Connect(), ct);
            var command =
                "mkdir -p ~/.ssh && chmod 700 ~/.ssh && touch ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys && " +
                $"(grep -qxF -- '{line}' ~/.ssh/authorized_keys || printf '%s\\n' '{line}' >> ~/.ssh/authorized_keys)";
            var result = await Task.Run(() => client.RunCommand(command), ct);
            if (result.ExitStatus != 0)
                throw new SshConnectException("The key could not be installed: " +
                                              (string.IsNullOrWhiteSpace(result.Error) ? "Exit-Code " + result.ExitStatus : result.Error.Trim()));
        }
        catch (SshConnectException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SshConnectException(hostKeyError?.Invoke() ?? SshConnector.Describe(ex), ex);
        }
        finally
        {
            try { client?.Disconnect(); } catch { /* ignore */ }
            client?.Dispose();
            tunnel?.Dispose();
        }
    }
}
