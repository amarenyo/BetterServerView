using System.Security.Cryptography;
using System.Text;

namespace MultiServerView.Core.Ssh;

/// <summary>What an OpenSSH known_hosts file contains, as the app stores it: "host:port" -> SHA256 fingerprints.</summary>
public sealed record KnownHostsParse(Dictionary<string, List<string>> Hosts, int Skipped, int HashedMatched);

/// <summary>
/// Reads an OpenSSH known_hosts file (~/.ssh/known_hosts). Plain names, several names per line and "[host]:port" are
/// supported. Hashed names ("|1|salt|hash") cannot be read back; they are matched against the hosts of the vault instead.
/// Wildcard patterns, negations and @cert-authority / @revoked lines are skipped.
/// </summary>
public static class KnownHostsImporter
{
    public static string DefaultPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");

    /// <param name="vaultHosts">Hosts of the vault (address and SSH port), to recognize hashed entries.</param>
    public static KnownHostsParse Parse(string text, IEnumerable<(string Host, int Port)> vaultHosts)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var candidates = vaultHosts.Where(h => h.Host.Trim().Length > 0).Distinct().ToList();
        var skipped = 0;
        var hashed = 0;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('@')) { skipped++; continue; } // @cert-authority, @revoked

            var fields = line.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3) { skipped++; continue; }
            var fingerprint = Fingerprint(fields[2]);
            if (fingerprint == null) { skipped++; continue; }

            var any = false;
            foreach (var name in fields[0].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name.StartsWith("|1|", StringComparison.Ordinal))
                {
                    foreach (var (host, port) in candidates)
                        if (HashedMatches(name, host, port))
                        {
                            Add(result, host, port, fingerprint);
                            hashed++;
                            any = true;
                        }
                    continue;
                }
                if (name.IndexOfAny(new[] { '*', '?', '!' }) >= 0) continue; // patterns are not single hosts
                var (h, p) = SplitName(name);
                if (h.Length == 0) continue;
                Add(result, h, p, fingerprint);
                any = true;
            }
            if (!any) skipped++;
        }
        return new KnownHostsParse(result, skipped, hashed);
    }

    /// <summary>"SHA256:..." like OpenSSH prints it (and like SSH.NET reports the host key), or null for a broken key.</summary>
    public static string? Fingerprint(string base64Key)
    {
        try
        {
            var blob = Convert.FromBase64String(base64Key);
            if (blob.Length < 16) return null;
            return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>"[host]:2222" -> (host, 2222); "host" -> (host, 22).</summary>
    public static (string Host, int Port) SplitName(string name)
    {
        if (name.StartsWith('['))
        {
            var close = name.IndexOf("]:", StringComparison.Ordinal);
            if (close > 1 && int.TryParse(name[(close + 2)..], out var port) && port is > 0 and <= 65535)
                return (name[1..close], port);
            return (name.Trim('[', ']'), 22);
        }
        return (name, 22);
    }

    /// <summary>OpenSSH HashKnownHosts: "|1|" + base64(salt) + "|" + base64(HMAC-SHA1(salt, name)).</summary>
    public static bool HashedMatches(string entry, string host, int port)
    {
        var parts = entry.Split('|');
        if (parts.Length != 4 || parts[1] != "1") return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var name = port == 22 ? host.Trim().ToLowerInvariant() : $"[{host.Trim().ToLowerInvariant()}]:{port}";
            var actual = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(name));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void Add(Dictionary<string, List<string>> result, string host, int port, string fingerprint)
    {
        var id = VaultStore.HostKeyId(host, port);
        if (!result.TryGetValue(id, out var list)) result[id] = list = new List<string>();
        if (!list.Contains(fingerprint)) list.Add(fingerprint);
    }
}
