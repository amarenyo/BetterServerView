#if DEBUG
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MultiServerView.Core;
using MultiServerView.Host;

namespace MultiServerView.Linux;

/// <summary>
/// Debug-only test helper (excluded from Release builds): `multiserverview --testbridge &lt;port&gt; &lt;dataDir&gt;` exposes the bridge
/// over loopback HTTP with a per-run bearer token.
/// </summary>
internal static class TestBridge
{
    private const int MaxBodyBytes = 5 * 1024 * 1024;

    public static int Run(int port, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var events = new List<string>();
        var platform = new LinuxPlatform(dataDir, _ => Task.FromResult<string?>(null), _ => Task.FromResult<string?>(null), _ => false);
        using var bridge = HostBootstrap.Create(dataDir, platform, e => { lock (events) events.Add(JsonSerializer.Serialize(e, Json.Options)); }, _ => new NoEmbeddedRdp());

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Console.WriteLine($"test bridge on {port} (Bearer {token})");
        while (true)
        {
            var ctx = listener.GetContext();
            _ = Task.Run(async () =>
            {
                try
                {
                    var host = ctx.Request.Headers["Host"];
                    if (host == null || (!host.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase) && !host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase)) || ctx.Request.Headers["Origin"] != null)
                    {
                        ctx.Response.StatusCode = 403;
                        return;
                    }
                    var auth = ctx.Request.Headers["Authorization"];
                    const string prefix = "Bearer ";
                    var given = auth != null && auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? auth[prefix.Length..].Trim() : "";
                    if (given.Length != token.Length || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(token)))
                    {
                        ctx.Response.StatusCode = 401;
                        return;
                    }

                    byte[] body;
                    if (ctx.Request.Url!.AbsolutePath == "/call")
                    {
                        if (ctx.Request.ContentLength64 > MaxBodyBytes) { ctx.Response.StatusCode = 413; return; }
                        using var ms = new MemoryStream();
                        var buf = new byte[16 * 1024];
                        int n;
                        while ((n = await ctx.Request.InputStream.ReadAsync(buf)) > 0)
                        {
                            if (ms.Length + n > MaxBodyBytes) { ctx.Response.StatusCode = 413; return; }
                            ms.Write(buf, 0, n);
                        }
                        body = Encoding.UTF8.GetBytes(await bridge.HandleAsync(Encoding.UTF8.GetString(ms.ToArray())));
                    }
                    else
                    {
                        string json;
                        lock (events) { json = "[" + string.Join(",", events) + "]"; events.Clear(); }
                        body = Encoding.UTF8.GetBytes(json);
                    }
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body);
                }
                catch (Exception) { /* ignore */ }
                finally { try { ctx.Response.Close(); } catch (Exception) { /* ignore */ } }
            });
        }
    }
}
#endif
