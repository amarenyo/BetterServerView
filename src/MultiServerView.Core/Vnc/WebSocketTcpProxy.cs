using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace MultiServerView.Core.Vnc;

/// <summary>
/// Local bridge for noVNC: accepts a WebSocket connection from the interface
/// and passes the bytes 1:1 to a TCP server (VNC) and back.
/// Listens on 127.0.0.1 only; every entry is protected by a one-time token so that no
/// foreign web page or other process can abuse the bridge.
/// </summary>
public sealed class WebSocketTcpProxy : IDisposable
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, (string host, int port, DateTime expires)> _tokens = new();
    private readonly ConcurrentDictionary<Guid, WebSocket> _activeSockets = new();
    private Task? _acceptLoop;

    public WebSocketTcpProxy()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    public int Port { get; private set; }

    private readonly object _startLock = new();

    public void Start()
    {
        lock (_startLock)
        {
            if (_acceptLoop != null) return;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoop);
        }
    }

    /// <summary>Registers a target and returns the WebSocket URL (usable once, valid for 30 s).</summary>
    public string Register(string host, int port)
    {
        Start();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _tokens[token] = (host, port, DateTime.UtcNow.AddSeconds(30));
        foreach (var (key, value) in _tokens)
            if (value.expires < DateTime.UtcNow) _tokens.TryRemove(key, out _);
        return $"ws://127.0.0.1:{Port}/{token}";
    }

    /// <summary>Invalidates all pending tokens and closes all active VNC WebSocket tunnels (e.g. on vault lock).</summary>
    public void CloseAll()
    {
        _tokens.Clear();
        foreach (var kv in _activeSockets.ToArray())
        {
            if (_activeSockets.TryRemove(kv.Key, out var ws))
                try { ws.Abort(); ws.Dispose(); } catch (Exception) { /* already closed */ }
        }
    }

    private async Task AcceptLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private bool IsAllowedHost(string? host) =>
        host != null && (
            host.Equals($"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase) ||
            host.Equals($"localhost:{Port}", StringComparison.OrdinalIgnoreCase) ||
            host.Equals($"[::1]:{Port}", StringComparison.OrdinalIgnoreCase));

    private static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return (uri.Scheme == "https" && uri.Host.Equals("app.msv", StringComparison.OrdinalIgnoreCase))
               || (uri.Scheme is "http" or "https" && uri.IsLoopback);
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        try
        {
            var stream = client.GetStream();
            var handshake = await ReadHandshakeAsync(stream, _cts.Token);
            if (handshake == null) return;

            var (token, wsKey, wantsBinary, hostHeader, originHeader) = handshake.Value;
            if (!IsAllowedHost(hostHeader) || !IsAllowedOrigin(originHeader)
                || !_tokens.TryRemove(token, out var target) || target.expires < DateTime.UtcNow)
            {
                await WriteAsync(stream, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                return;
            }

            using var remote = new TcpClient { NoDelay = true };
            try
            {
                await remote.ConnectAsync(target.host, target.port, _cts.Token);
            }
            catch (Exception)
            {
                await WriteAsync(stream, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                return;
            }

            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsGuid)));
            var response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                           $"Sec-WebSocket-Accept: {accept}\r\n" +
                           (wantsBinary ? "Sec-WebSocket-Protocol: binary\r\n" : "") + "\r\n";
            await WriteAsync(stream, response);

            using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                SubProtocol = wantsBinary ? "binary" : null,
                KeepAliveInterval = TimeSpan.FromSeconds(30)
            });

            var sockId = Guid.NewGuid();
            _activeSockets[sockId] = ws;
            try
            {
                await Pump(ws, remote.GetStream(), _cts.Token);
            }
            finally
            {
                _activeSockets.TryRemove(sockId, out var _removed);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // connection gone - nothing to do
        }
    }

    private static async Task Pump(WebSocket ws, NetworkStream tcp, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var wsToTcp = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            while (!linked.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buffer, linked.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (r.Count > 0) await tcp.WriteAsync(buffer.AsMemory(0, r.Count), linked.Token);
            }
        }, linked.Token);

        var tcpToWs = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            while (!linked.IsCancellationRequested)
            {
                var n = await tcp.ReadAsync(buffer, linked.Token);
                if (n == 0) break;
                await ws.SendAsync(buffer.AsMemory(0, n), WebSocketMessageType.Binary, true, linked.Token);
            }
        }, linked.Token);

        try
        {
            await Task.WhenAny(wsToTcp, tcpToWs);
        }
        finally
        {
            linked.Cancel();
            try { await Task.WhenAll(wsToTcp, tcpToWs); } catch { /* both sides are at their end anyway */ }
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            }
            catch { /* does not matter */ }
        }
    }

    /// <summary>Reads the HTTP upgrade request. Returns: token (from the path), Sec-WebSocket-Key, binary flag, Host and Origin headers.</summary>
    private static async Task<(string token, string key, bool binary, string? host, string? origin)?> ReadHandshakeAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var terminated = false;

        while (sb.Length < 8192)
        {
            var n = await stream.ReadAsync(buf, timeout.Token);
            if (n == 0) return null;
            sb.Append((char)buf[0]);
            if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n' && sb[^2] == '\r' && sb[^1] == '\n')
            {
                terminated = true;
                break;
            }
        }
        if (!terminated) return null;

        var lines = sb.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var request = lines[0].Split(' ');
        if (request.Length < 2 || request[0] != "GET") return null;
        var token = request[1].Trim('/').Split('?')[0];

        string? key = null;
        string? host = null;
        string? origin = null;
        var binary = false;
        foreach (var line in lines.Skip(1))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var name = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim();
            if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = value;
            else if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) host = value;
            else if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) origin = value;
            else if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
                binary = value.Split(',').Any(p => p.Trim().Equals("binary", StringComparison.OrdinalIgnoreCase));
        }

        return key == null ? null : (token, key, binary, host, origin);
    }

    private static async Task WriteAsync(NetworkStream stream, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    public void Dispose()
    {
        CloseAll();
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* does not matter */ }
        _cts.Dispose();
    }
}
