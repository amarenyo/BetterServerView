using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using MultiServerView.Core;
using MultiServerView.Core.Mcp;
using MultiServerView.Core.Update;
using MultiServerView.Core.Import;
using MultiServerView.Core.Local;
using MultiServerView.Core.Net;
using MultiServerView.Core.Proxmox;
using MultiServerView.Core.Vmware;
using MultiServerView.Core.Sftp;
using MultiServerView.Core.Ssh;
using MultiServerView.Core.Sync;
using MultiServerView.Core.Vnc;
using MultiServerView.Core.Web;

namespace MultiServerView.Host;

/// <summary>
/// Receives messages from the UI ({ id, method, params }) and answers with { id, result } or { id, error }.
/// In addition the bridge sends events to the UI ({ event, ... }): ssh.data, ssh.closed, rdp.status, sync.status, vault.changed.
/// The method names are identical to ui/src/bridge.ts.
/// </summary>
public sealed class Bridge : IDisposable
{
    private readonly VaultStore _vault;
    private readonly SourceService _source;
    private readonly AutoSync _auto;
    private readonly IRdpController _rdp;
    private readonly Action<object> _emit;
    /// <summary>Web tabs that are being opened right now (session id -> this attempt).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _webOpening = new();
    private readonly HistoryStore _history;
    private readonly AppSettingsStore _settings;
    private readonly IHostPlatform _platform;
    private readonly ConcurrentDictionary<string, JumpTunnel> _tunnels = new();
    private RdpWebProxy? _rdpWeb;
    private readonly ConcurrentDictionary<string, SshPump> _ssh = new();
    private readonly ConcurrentDictionary<string, SftpSession> _sftp = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _transfers = new();
    private readonly ConcurrentDictionary<string, string> _historyIds = new();
    private readonly ConcurrentDictionary<string, string> _sshHistory = new(); // SSH session id -> history entry
    private readonly PortForwardManager _forwards = new();
    private readonly WebSocketTcpProxy _vncProxy = new();
    private readonly WebProxyHub _web;
    private readonly ConcurrentDictionary<string, string> _webExternal = new();
    private readonly McpService _mcp;
    private readonly List<Action<object>> _eventTaps = new();
    private readonly ScreenHub _screens;
    private (UpdateInfo Info, DateTimeOffset At)? _cachedUpdate;

    public Bridge(VaultStore vault, SourceService source, HistoryStore history, AppSettingsStore settings, IRdpController rdp, Action<object> emit, IHostPlatform platform)
    {
        _platform = platform;
        _vault = vault;
        _history = history;
        _settings = settings;
        _forwards.StatusChanged += (id, running, error) =>
            emit(new { @event = "forward.status", ruleId = id, running, error });
        _source = source;
        _rdp = rdp;
        // Events go to the UI and to the MCP tools (terminal output).
        _emit = e =>
        {
            Action<object>[] taps;
            lock (_eventTaps) taps = _eventTaps.ToArray();
            foreach (var tap in taps) { try { tap(e); } catch (Exception) { /* a tap must never break the UI */ } }
            emit(e);
        };
        _web = new WebProxyHub(CheckHost);
        _auto = new AutoSync(vault, source, emit, CloseEverythingForReplacedVault);
        _screens = new ScreenHub(emit);
        // Changes made by AI tools must show up in the window right away.
        async Task<object?> ForMcp(string method, JsonElement p)
        {
            var result = await DispatchAsync(method, p);
            if (!method.EndsWith(".list", StringComparison.Ordinal) && method.Split('.')[0] is "servers" or "keys" or "snippets" or "identities" or "forwards" or "knownhosts" or "history" or "groups")
                _emit(new { @event = "vault.changed" });
            return result;
        }
        var tools = new McpAppTools(vault, ForMcp, tap => { lock (_eventTaps) _eventTaps.Add(tap); }, _screens,
            () => _mcp!.IsReadOnly, ws => _mcp!.IsWorkspaceAllowed(ws), () => _mcp!.IsWorkspaceLimited);
        _mcp = new McpService(vault, CheckHost, Jumps, tools, history, () => emit(new { @event = "mcp.activity" }), tools.CloseAllTerminals);
        _mcp.Apply(settings.Current);
    }

    /// <summary>Resolves jump hosts (including credentials from identities and keys) for connection chains.</summary>
    private (ServerEntry Server, KeyEntry? Key)? Jumps(string id)
    {
        var s = _vault.FindResolved(id);
        return s == null ? null : (s, s.Auth == AuthMethod.Key ? _vault.FindKey(s.KeyId) : null);
    }

    private HostKeyTrust CheckHost(string host, int port, string fp) => _vault.CheckHostKey(host, port, fp);

    /// <summary>Opens a jump tunnel for RDP/VNC if needed and returns the target that is actually to be connected.</summary>
    private async Task<ServerEntry> TunnelFor(string sessionId, ServerEntry server)
    {
        var tunnel = await JumpTunnel.OpenAsync(server, Jumps, CheckHost);
        if (tunnel == null) return server;
        if (_tunnels.TryRemove(sessionId, out var old)) old.Dispose();
        _tunnels[sessionId] = tunnel;
        var effective = server.Clone();
        effective.Host = tunnel.Host;
        effective.Port = tunnel.Port;
        return effective;
    }

    private void CloseTunnel(string sessionId)
    {
        if (_tunnels.TryRemove(sessionId, out var t)) t.Dispose();
    }

    public async Task<string> HandleAsync(string requestJson)
    {
        var id = 0;
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            var method = root.GetProperty("method").GetString() ?? "";
            var p = root.TryGetProperty("params", out var pp) ? pp : default;

            var result = await DispatchAsync(method, p);
            return JsonSerializer.Serialize(new { id, result }, Json.Options);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { id, error = Friendly(ex) }, Json.Options);
        }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement p)
    {
        switch (method)
        {
            // ---------------------------------------------------------- Vault
            case "vault.status":
                return new { exists = _vault.Exists, unlocked = _vault.IsUnlocked };
            case "vault.create":
                _vault.Create(Str(p, "password"));
                return null;
            case "vault.unlock":
            {
                // First look at the source: a newer vault from another device is taken over before it is opened.
                if (_source.Settings.IsConfigured)
                {
                    try { await _auto.RefreshNowAsync(); }
                    catch (Exception) { /* no connection: the copy on this PC is opened and saved later */ }
                }
                _vault.Unlock(Str(p, "password"));
                _ = _auto.RefreshNowAsync().ContinueWith(_ => { }); // saves waiting changes / reports a conflict
                return null;
            }
            case "vault.summary":
                return _vault.Summary();
            case "vault.clear":
            {
                // Check the password first, then disconnect everything and clear.
                _vault.VerifyPassword(Str(p, "password"));
                CloseAllVaultSessions();
                return _vault.Clear(Str(p, "password"));
            }
            case "vault.lock":
                CloseAllVaultSessions();
                _vault.Lock();
                return null;

            // ---------------------------------------------------------- Server
            case "servers.list":
                return _vault.List();
            case "servers.save":
            {
                var saved = _vault.Upsert(p.Deserialize<ServerEntry>(Json.Options)
                                          ?? throw new ArgumentException("Invalid server."));
                _mcp.InvalidateConnections();
                return saved;
            }
            case "servers.delete":
                _vault.Delete(Str(p, "id"));
                _mcp.InvalidateConnections();
                return null;
            case "hosts.reachability":
            {
                var ids = Strings(p, "ids").ToHashSet();
                return await Reachability.CheckAsync(_vault.List().Where(s => ids.Contains(s.Id)), TimeSpan.FromSeconds(3));
            }
            case "hosts.wake":
            {
                var sleeper = _vault.Find(Str(p, "id")) ?? throw new KeyNotFoundException("Server not found.");
                await WakeOnLan.SendAsync(sleeper.MacAddress);
                return null;
            }
            case "servers.reorder":
                return _vault.Reorder(Strings(p, "ids").ToList(), Bool(p, "reset"));
            case "groups.list":
                return _vault.ListGroupOrder();
            case "groups.reorder":
                _vault.SetGroupOrder(Strings(p, "keys"));
                return null;
            case "servers.place":
            {
                var order = Strings(p, "order").ToList();
                var count = _vault.Place(Strings(p, "ids").ToList(), Bool(p, "setWorkspace") ? Opt(p, "workspace") : null, Opt(p, "group"),
                    order.Count > 0 ? order : null);
                _mcp.InvalidateConnections(); // the MCP server may be limited to workspaces
                return count;
            }
            case "servers.bulkLogin":
            {
                var login = new BulkLogin(Str(p, "mode"), Opt(p, "identityId"), Opt(p, "keyId"), Opt(p, "username").Trim(), Opt(p, "password"));
                var (changed, skipped) = _vault.ApplyLogin(Strings(p, "ids").ToList(), login);
                _mcp.InvalidateConnections();
                return new { changed, skipped };
            }
            case "servers.deleteMany":
            {
                var removed = _vault.DeleteMany(Strings(p, "ids").ToList());
                _mcp.InvalidateConnections();
                return removed;
            }
            case "servers.touch":
                return _vault.Touch(Str(p, "id"));
            case "serial.ports":
                return SerialTerminalSession.PortNames();
            case "hosts.detectOs":
            {
                // Looks at the system of a host without opening a tab (for the logo). Several ids: one after the other.
                var ids = Strings(p, "ids");
                var found = new List<object>();
                foreach (var hostId in ids)
                {
                    var target = _vault.FindResolved(hostId);
                    if (target == null || target.Protocol != Protocol.Ssh) continue;
                    var login = target.Auth == AuthMethod.Key ? _vault.FindKey(target.KeyId) : null;
                    string detected;
                    try
                    {
                        var run = await SshExec.RunAsync(target, login, CheckHost, Jumps, OsDetector.ProbeCommand, TimeSpan.FromSeconds(8), CancellationToken.None);
                        detected = OsDetector.Parse(run.StdOut + "\n" + run.StdErr);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        found.Add(new { id = hostId, os = "", error = Friendly(ex) });
                        continue;
                    }
                    if (detected.Length > 0) _vault.SetOs(hostId, detected);
                    found.Add(new { id = hostId, os = detected, error = detected.Length == 0 ? "The system could not be recognized." : "" });
                }
                _emit(new { @event = "vault.changed" });
                return found;
            }
            case "hosts.forget":
            {
                var server = _vault.Find(Str(p, "id")) ?? throw new KeyNotFoundException("Server not found.");
                _vault.ForgetHostKey(server.Host, server.Port);
                _mcp.InvalidateConnections();
                return null;
            }
            case "import.mremoteng":
            {
                var mpw = Opt(p, "masterPassword");
                return ImportResult(MRemoteNgImporter.Parse(Str(p, "xml"), mpw.Length > 0 ? mpw : MRemoteNgCrypto.DefaultMasterPassword), Opt(p, "workspace"));
            }

            // ---------------------------------------------------------- Keys (private keys never leave the host towards the UI)
            case "keys.list":
                return _vault.ListKeys().Select(KeyDto).ToList();
            case "keys.save":
            {
                var key = p.Deserialize<KeyEntry>(Json.Options) ?? throw new ArgumentException("Invalid key.");
                if (string.IsNullOrWhiteSpace(key.Name)) throw new ArgumentException("Please give the key a name.");

                var existing = string.IsNullOrWhiteSpace(key.Id) ? null : _vault.FindKey(key.Id);
                if (existing != null && string.IsNullOrWhiteSpace(key.PrivateKey))
                {
                    // Only renamed: the key material stays as it is.
                    existing.Name = key.Name;
                    var renamed = KeyDto(_vault.UpsertKey(existing));
                    _mcp.InvalidateConnections();
                    return renamed;
                }

                key.Kind = KeyTools.Inspect(key.PrivateKey, key.Passphrase);
                var savedKey = KeyDto(_vault.UpsertKey(key));
                _mcp.InvalidateConnections();
                return savedKey;
            }
            case "keys.delete":
                _vault.DeleteKey(Str(p, "id"));
                _mcp.InvalidateConnections();
                return null;
            case "keys.generate":
            {
                var name = Str(p, "name").Trim();
                if (name.Length == 0) throw new ArgumentException("Please give the key a name.");
                var generated = KeyTools.Generate(Opt(p, "type"), Int(p, "bits", 3072), Opt(p, "comment"));
                return KeyDto(_vault.UpsertKey(new KeyEntry { Name = name, PrivateKey = generated.PrivateKey, Kind = generated.Kind }));
            }
            case "keys.install":
            {
                var key = _vault.FindKey(Str(p, "keyId")) ?? throw new KeyNotFoundException("Key not found.");
                var original = _vault.Find(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                var server = WithTypedCredentials(_vault.FindResolved(original.Id)!, p, out var saveCredentials);
                var login = server.Auth == AuthMethod.Key ? _vault.FindKey(server.KeyId) : null;
                await KeyInstaller.InstallAsync(server, login, KeyTools.PublicKeyLine(key, "MultiServerView"), CheckHost, Jumps);
                saveCredentials?.Invoke();
                if (Bool(p, "switchHost") && string.IsNullOrEmpty(original.IdentityId))
                {
                    var updated = original.Clone();
                    updated.Auth = AuthMethod.Key;
                    updated.KeyId = key.Id;
                    _vault.Upsert(updated);
                    _mcp.InvalidateConnections();
                }
                return null;
            }

            // ---------------------------------------------------------- SSH
            case "ssh.open":
                await OpenSshAsync(Str(p, "sessionId"), Str(p, "serverId"), (uint)Int(p, "cols", 80), (uint)Int(p, "rows", 24), p);
                return null;
            // A shell of this PC in the same kind of terminal. Deliberately its own method: only the window uses it (the AI
            // tools never call it), and only a shell from the fixed list can be named.
            case "shell.list":
                return LocalShells.Available().Select(s => new { id = s.Id, name = s.Name }).ToList();
            case "shell.open":
                await OpenShellAsync(Str(p, "sessionId"), Str(p, "shell"), (uint)Int(p, "cols", 80), (uint)Int(p, "rows", 24));
                return null;
            case "ssh.input":
                if (_ssh.TryGetValue(Str(p, "sessionId"), out var inputTarget))
                    inputTarget.Session.Write(Convert.FromBase64String(Str(p, "data")));
                return null;
            case "ssh.resize":
                if (_ssh.TryGetValue(Str(p, "sessionId"), out var resizeTarget))
                    resizeTarget.Session.Resize((uint)Int(p, "cols", 80), (uint)Int(p, "rows", 24));
                return null;
            case "ssh.close":
                CloseSsh(Str(p, "sessionId"));
                return null;
            case "ssh.record":
            {
                // start or stop writing this terminal into a text file
                var sessionId = Str(p, "sessionId");
                if (!_ssh.TryGetValue(sessionId, out var pump)) throw new InvalidOperationException("The terminal is not connected.");
                if (Bool(p, "on")) return new { path = StartRecording(sessionId, pump) };
                var path = pump.StopRecording();
                _emit(new { @event = "ssh.recording", sessionId, path = (string?)null, saved = path });
                return new { path = (string?)null };
            }
            case "ssh.showRecordFolder":
            {
                var folder = string.IsNullOrWhiteSpace(_settings.Current.RecordFolder) ? TerminalRecorder.DefaultFolder() : _settings.Current.RecordFolder;
                Directory.CreateDirectory(folder);
                _platform.RevealInFileManager(folder);
                return null;
            }
            case "ssh.recordFolder":
                return new { path = string.IsNullOrWhiteSpace(_settings.Current.RecordFolder) ? TerminalRecorder.DefaultFolder() : _settings.Current.RecordFolder };
            case "ssh.ping":
            {
                // Does the connection still answer? A tiny command on a second channel of the same connection.
                if (!_ssh.TryGetValue(Str(p, "sessionId"), out var pingTarget)) return false;
                // only SSH can be asked; Telnet and serial lines have no second channel: they count as alive while they are open
                if (pingTarget.Session is not SshTerminalSession) return true;
                var answer = await pingTarget.Session.RunCommandAsync("echo", TimeSpan.FromSeconds(4));
                return answer != null;
            }

            // ---------------------------------------------------------- VNC
            case "vnc.open":
            {
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                var hid = _history.Begin(server, "vnc");
                ServerEntry target;
                try
                {
                    target = await TunnelFor(Opt(p, "sessionId").Length > 0 ? Opt(p, "sessionId") : server.Id, server);
                    _history.End(hid, true);
                }
                catch (Exception ex)
                {
                    _history.End(hid, false, Friendly(ex));
                    throw;
                }
                var url = _vncProxy.Register(target.Host, target.Port > 0 ? target.Port : 5900);
                return new { url, username = server.Username, password = server.Password };
            }

            case "vnc.close":
                CloseTunnel(Str(p, "sessionId"));
                return null;

            // ---------------------------------------------------------- Web (integrated browser)
            case "web.open":
            {
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                var sessionId = Opt(p, "sessionId").Length > 0 ? Opt(p, "sessionId") : server.Id;
                // Trying the address takes a moment. If the tab is closed or reloaded meanwhile, this attempt must not open anything.
                var attempt = new object();
                _webOpening[sessionId] = attempt;
                var correction = await CorrectWebAddress(server);
                if (!_webOpening.TryGetValue(sessionId, out var current) || current != attempt) return new { native = false, url = "", correction };
                var target = WebTarget.Parse(server);
                var hid = _history.Begin(server, "web");
                try
                {
                    var effective = await TunnelFor(sessionId, server);
                    if (_platform.Browser is { } browser)
                    {
                        // A real browser: the page is opened as it is. Behind a jump host its address is the local end of the tunnel.
                        var place = effective == server ? target : target with { Host = effective.Host, Port = effective.Port };
                        var page = new BrowserPage(place.Origin + place.StartPath, place.Origin, server.Id, server.Username, server.Password,
                            fingerprint => CheckHost("web/" + target.Host, target.Port, fingerprint),
                            $"The certificate of {target.Host} is different from the one saved earlier. This can mean that someone sits between you and the device. If you changed the certificate on purpose, remove the entry \"web/{target.Host}:{target.Port}\" on the Known hosts page and open the page again.");
                        browser.Open(sessionId, page, Bounds(p));
                        _history.End(hid, true);
                        return new { native = true, url = page.Url, correction };
                    }
                    // behind a jump host the tunnel's local port replaces the real port
                    var (frameUrl, externalUrl) = _web.Open(sessionId, target, effective == server ? target.Host : effective.Host, effective == server ? target.Port : effective.Port, server.Username, server.Password);
                    _webExternal[sessionId] = externalUrl;
                    _history.End(hid, true);
                    return new { native = false, url = frameUrl, correction };
                }
                catch (Exception ex)
                {
                    _history.End(hid, false, Friendly(ex));
                    throw;
                }
            }
            case "web.layout":
                _platform.Browser?.Layout(Str(p, "sessionId"), Bounds(p), Bool(p, "visible"));
                return null;
            case "web.command":
            {
                var command = Str(p, "command");
                var url = Opt(p, "url");
                if (command == "go") url = await UrlResolver.FindAsync(url) ?? url;
                _platform.Browser?.Command(Str(p, "sessionId"), command, url);
                return null;
            }
            case "web.openExternal":
            {
                // Issue a fresh, short-lived, single-use entry URL for this tab (never reuse a static token or pass a remote URL directly).
                var external = _web.IssueExternalUrl(Str(p, "sessionId"))
                               ?? throw new KeyNotFoundException("The web page is not open.");
                using var launched = Process.Start(new ProcessStartInfo(external) { UseShellExecute = true });
                return null;
            }
            case "web.close":
                _webOpening.TryRemove(Str(p, "sessionId"), out _);
                _platform.Browser?.Close(Str(p, "sessionId"));
                _web.Close(Str(p, "sessionId"));
                _webExternal.TryRemove(Str(p, "sessionId"), out _);
                CloseTunnel(Str(p, "sessionId"));
                return null;

            // ---------------------------------------------------------- RDP
            case "rdp.open":
            {
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                var sessionId = Str(p, "sessionId");
                var hid = _history.Begin(server, "rdp");
                try
                {
                    var effective = await TunnelFor(sessionId, server);
                    _rdp.Open(sessionId, effective, Bounds(p));
                    _history.End(hid, true);
                }
                catch (Exception ex)
                {
                    CloseTunnel(sessionId);
                    _history.End(hid, false, Friendly(ex));
                    throw;
                }
                return null;
            }
            case "rdp.web":
            {
                // RDP drawn by the UI itself (IronRDP in a canvas): the UI gets a one-time WebSocket address of the local proxy.
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                var sessionId = Str(p, "sessionId");
                var hid = _history.Begin(server, "rdp");
                try
                {
                    var effective = await TunnelFor(sessionId, server);
                    var proxy = _rdpWeb ??= new RdpWebProxy(CheckHost);
                    var rdpPort = server.Port > 0 ? server.Port : 3389;
                    var url = proxy.Register(effective.Host, effective.Port > 0 ? effective.Port : 3389, server.Host, rdpPort);
                    var user = server.Username ?? "";
                    var domain = "";
                    var slash = user.IndexOf((char)92);
                    if (slash > 0) { domain = user[..slash]; user = user[(slash + 1)..]; }
                    _history.End(hid, true);
                    return new { url, host = server.Host, username = user, domain, password = server.Password ?? "" };
                }
                catch (Exception ex)
                {
                    CloseTunnel(sessionId);
                    _history.End(hid, false, Friendly(ex));
                    throw;
                }
            }
            case "rdp.layout":
                _rdp.Layout(Str(p, "sessionId"), Bounds(p), Bool(p, "visible"));
                return null;
            case "rdp.close":
                _rdp.Close(Str(p, "sessionId"));
                CloseTunnel(Str(p, "sessionId"));
                return null;
            case "rdp.suspend":
                _rdp.SetSuspended(Bool(p, "suspended"));
                _platform.Browser?.SetSuspended(Bool(p, "suspended"));
                return null;
            case "rdp.external":
            {
                // Fallback: the RDP client of the system (mstsc, xfreerdp, ...). You enter the credentials there yourself.
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                _platform.OpenExternalRdp(server);
                return null;
            }

            case "update.check":
            {
                var current = AppVersion;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var info = await UpdateChecker.CheckAsync(_http, current, cts.Token);
                _cachedUpdate = info != null ? (info, DateTimeOffset.UtcNow) : null;
                return new { current, available = info != null, version = info?.Version ?? "", notes = info?.Notes ?? "", pageUrl = info?.PageUrl ?? "", canInstall = info?.SetupUrl != null && _platform.CanSelfUpdate };
            }
            case "update.install":
            {
                var cached = _cachedUpdate;
                UpdateInfo? info;
                if (cached is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromMinutes(10))
                {
                    info = c.Info;
                }
                else
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    info = await UpdateChecker.CheckAsync(_http, AppVersion, cts.Token);
                    _cachedUpdate = info != null ? (info, DateTimeOffset.UtcNow) : null;
                }
                if (info?.SetupUrl == null || !UpdateChecker.IsGitHubUrl(info.SetupUrl, UpdateChecker.Repository)) throw new InvalidOperationException("No installer found for the new version. Download it from the releases page.");
                if (!_platform.CanSelfUpdate) throw new InvalidOperationException("This copy cannot update itself. Download the new version from the releases page.");
                if (info.ChecksumsUrl == null || info.SetupName == null)
                    throw new InvalidOperationException("This release does not publish SHA256SUMS.txt. Please download and verify the installer manually from the releases page.");
                var expectedSha256 = await UpdateChecker.FetchExpectedSha256Async(_http, info.ChecksumsUrl, info.SetupName);
                await _platform.InstallUpdateAsync(info.SetupUrl, info.Version, expectedSha256);
                return null;
            }
            case "teamviewer.open":
            {
                // Hands the ID and password to the installed TeamViewer client (no embedded session).
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                var id = new string(server.Host.Where(char.IsDigit).ToArray());
                if (id.Length < 8) throw new ArgumentException("Please enter the TeamViewer ID of the partner (digits only).");
                _platform.StartTeamViewer(id, server.Password);
                return null;
            }

            // ---------------------------------------------------------- Identities
            case "identities.list":
                return _vault.ListIdentities().Select(IdentityDto).ToList();
            case "identities.save":
            {
                var identity = p.Deserialize<IdentityEntry>(Json.Options) ?? throw new ArgumentException("Invalid identity.");
                if (string.IsNullOrWhiteSpace(identity.Name)) throw new ArgumentException("Please give the identity a name.");
                var existing = string.IsNullOrWhiteSpace(identity.Id) ? null : _vault.FindIdentity(identity.Id);
                // Empty password field = unchanged (saved passwords never go to the UI).
                if (existing != null && identity.Password.Length == 0 && identity.Auth == AuthMethod.Password) identity.Password = existing.Password;
                var saved = IdentityDto(_vault.UpsertIdentity(identity));
                _mcp.InvalidateConnections();
                return saved;
            }
            case "identities.delete":
                _vault.DeleteIdentity(Str(p, "id"));
                _mcp.InvalidateConnections();
                return null;

            // ---------------------------------------------------------- Snippets
            case "snippets.list":
                return _vault.ListSnippets();
            case "snippets.save":
            {
                var snippet = p.Deserialize<SnippetEntry>(Json.Options) ?? throw new ArgumentException("Invalid snippet.");
                if (string.IsNullOrWhiteSpace(snippet.Name) || string.IsNullOrWhiteSpace(snippet.Command))
                    throw new ArgumentException("Name and command are required.");
                return _vault.UpsertSnippet(snippet);
            }
            case "snippets.delete":
                _vault.DeleteSnippet(Str(p, "id"));
                return null;

            // ---------------------------------------------------------- Port forwards
            case "forwards.list":
            {
                var running = _forwards.RunningIds.ToHashSet();
                return _vault.ListForwards().Select(f => new { rule = f, running = running.Contains(f.Id) }).ToList();
            }
            case "forwards.save":
            {
                var rule = p.Deserialize<PortForwardEntry>(Json.Options) ?? throw new ArgumentException("Invalid rule.");
                if (_vault.Find(rule.ServerId) == null) throw new ArgumentException("Please choose an SSH host.");
                if (rule.BindPort is < 1 or > 65535) throw new ArgumentException("The port must be between 1 and 65535.");
                if (rule.Type != ForwardType.Dynamic && (string.IsNullOrWhiteSpace(rule.DestHost) || rule.DestPort is < 1 or > 65535))
                    throw new ArgumentException("Target address and target port are missing.");
                if (string.IsNullOrWhiteSpace(rule.Name)) rule.Name = $"{rule.Type} {rule.BindPort}";
                _forwards.Stop(rule.Id); // a changed rule does not keep running with the old state
                return _vault.UpsertForward(rule);
            }
            case "forwards.delete":
                _forwards.Stop(Str(p, "id"));
                _vault.DeleteForward(Str(p, "id"));
                return null;
            case "forwards.start":
            {
                var rule = _vault.FindForward(Str(p, "id")) ?? throw new KeyNotFoundException("Rule not found.");
                var server = _vault.FindResolved(rule.ServerId) ?? throw new KeyNotFoundException("The SSH host of this rule no longer exists.");
                var key = server.Auth == AuthMethod.Key ? _vault.FindKey(server.KeyId) : null;
                var hid = _history.Begin(server, "forward");
                try
                {
                    await _forwards.StartAsync(rule, server, key, CheckHost, Jumps);
                    _history.End(hid, true, $"{rule.Type} {rule.BindPort}");
                }
                catch (Exception ex)
                {
                    _history.End(hid, false, Friendly(ex));
                    throw;
                }
                return null;
            }
            case "forwards.stop":
                _forwards.Stop(Str(p, "id"));
                return null;

            // ---------------------------------------------------------- Known hosts, history
            case "knownhosts.list":
                return _vault.ListKnownHosts().Select(kv => new { id = kv.Key, fingerprint = kv.Value }).ToList();
            case "knownhosts.import":
            {
                // the text of a chosen file, or nothing = ~/.ssh/known_hosts of this user
                var text = Opt(p, "text");
                if (text.Length == 0)
                {
                    var path = KnownHostsImporter.DefaultPath();
                    if (!File.Exists(path)) throw new FileNotFoundException($"There is no known_hosts file at {path}.");
                    if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidOperationException("The known_hosts file is too large.");
                    text = await File.ReadAllTextAsync(path);
                }
                var hosts = _vault.List().Where(s => s.Protocol == Protocol.Ssh).Select(s => (s.Host, s.Port > 0 ? s.Port : 22));
                var parsed = KnownHostsImporter.Parse(text, hosts);
                var (added, alreadyKnown, conflicts) = _vault.ImportKnownHosts(parsed.Hosts);
                return new { added, alreadyKnown, conflicts, skipped = parsed.Skipped, hashed = parsed.HashedMatched };
            }
            case "knownhosts.clear":
                return new { removed = _vault.ClearKnownHosts() };
            case "knownhosts.remove":
                _vault.RemoveKnownHost(Str(p, "id"));
                _mcp.InvalidateConnections();
                return null;
            case "history.list":
                return _history.List();
            case "history.clear":
                _history.Clear();
                return null;

            // ---------------------------------------------------------- SFTP
            case "sftp.open":
            {
                var sessionId = Str(p, "sessionId");
                CloseSftp(sessionId);
                var server = _vault.FindResolved(Str(p, "serverId")) ?? throw new KeyNotFoundException("Server not found.");
                server = WithTypedCredentials(server, p, out var saveCredentials);
                var key = server.Auth == AuthMethod.Key ? _vault.FindKey(server.KeyId) : null;
                var hid = _history.Begin(server, "sftp");
                var session = new SftpSession(server, key, CheckHost, Jumps);
                try
                {
                    var home = await session.ConnectAsync();
                    saveCredentials?.Invoke();
                    _sftp[sessionId] = session;
                    _historyIds[sessionId] = hid;
                    return new { home };
                }
                catch (Exception ex)
                {
                    session.Dispose();
                    _history.End(hid, false, Friendly(ex));
                    throw;
                }
            }
            case "sftp.readText":
            {
                var file = await Sftp(p).ReadTextAsync(Str(p, "path"));
                return new { content = file.Content, lineEnding = file.LineEnding, bom = file.Bom, size = file.Size, modified = file.Modified };
            }
            case "sftp.writeText":
            {
                var saved = await Sftp(p).WriteTextAsync(Str(p, "path"), Str(p, "content"), Str(p, "lineEnding"), Bool(p, "bom"),
                    Long(p, "expectedModified"), Long(p, "expectedSize"), Bool(p, "force"));
                return new { modified = saved.Modified, size = saved.Size };
            }
            case "sftp.list":
                return await Sftp(p).ListAsync(Opt(p, "path"));
            case "sftp.mkdir":
                await Sftp(p).MakeDirAsync(Str(p, "path"));
                return null;
            case "sftp.rename":
                await Sftp(p).RenameAsync(Str(p, "from"), Str(p, "to"));
                return null;
            case "sftp.delete":
                await Sftp(p).DeleteAsync(Str(p, "path"));
                return null;
            case "sftp.upload":
            case "sftp.download":
            {
                var sessionId = Str(p, "sessionId");
                var session = Sftp(p);
                var transferId = Str(p, "transferId");
                var cts = new CancellationTokenSource();
                _transfers[transferId] = cts;
                try
                {
                    var upload = method == "sftp.upload";
                    var skipped = 0;
                    foreach (var path in Strings(p, upload ? "localPaths" : "remotePaths"))
                    {
                        void Report(TransferProgress tp) => _emit(new { @event = "sftp.progress", sessionId, transferId, name = tp.Name, done = tp.Done, total = tp.Total, finished = tp.Finished });
                        if (upload) await session.UploadAsync(path, Str(p, "remoteDir"), Report, cts.Token);
                        else skipped += await session.DownloadAsync(path, Str(p, "localDir"), Report, cts.Token);
                    }
                    return new { skipped };
                }
                finally
                {
                    _transfers.TryRemove(transferId, out _);
                    cts.Dispose();
                }
            }
            case "sftp.copyBetween":
            {
                // From one SFTP connection of a tab straight to another one (two servers side by side).
                var sessionId = Str(p, "sessionId"); // the tab that shows the progress
                var from = _sftp.TryGetValue(Str(p, "fromSessionId"), out var f) ? f : throw new InvalidOperationException("The SFTP connection is not open.");
                var to = _sftp.TryGetValue(Str(p, "toSessionId"), out var t) ? t : throw new InvalidOperationException("The SFTP connection is not open.");
                var transferId = Str(p, "transferId");
                var cts = new CancellationTokenSource();
                _transfers[transferId] = cts;
                try
                {
                    var skipped = 0;
                    foreach (var path in Strings(p, "paths"))
                        skipped += await from.CopyToAsync(to, path, Str(p, "targetDir"),
                            tp => _emit(new { @event = "sftp.progress", sessionId, transferId, name = tp.Name, done = tp.Done, total = tp.Total, finished = tp.Finished }), cts.Token);
                    return new { skipped };
                }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException("Cancelled.");
                }
                finally
                {
                    _transfers.TryRemove(transferId, out _);
                    cts.Dispose();
                }
            }
            case "sftp.cancel":
                if (_transfers.TryGetValue(Str(p, "transferId"), out var toCancel))
                    try { toCancel.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
                return null;
            case "sftp.close":
                CloseSftp(Str(p, "sessionId"));
                return null;
            case "sftp.createFile":
                await Sftp(p).CreateFileAsync(Str(p, "path"));
                return null;
            case "sftp.stat":
                return await Sftp(p).StatAsync(Str(p, "path"));
            case "sftp.chmod":
            {
                var session = Sftp(p);
                foreach (var path in Strings(p, "paths")) await session.ChmodAsync(path, Int(p, "mode", 0), Bool(p, "recursive"));
                return null;
            }
            case "sftp.checksum":
                return new { sha256 = await Sftp(p).ChecksumAsync(Str(p, "path")) };
            case "sftp.dragOut":
            {
                // Server files dragged out of the window: downloaded into a temporary folder the moment a program takes them.
                var session = Sftp(p);
                var paths = Strings(p, "paths");
                var drag = _platform.StartFileDragAsync(() =>
                {
                    var dir = DragFolder();
                    Task.Run(async () =>
                    {
                        foreach (var path in paths) await session.DownloadAsync(path, dir, _ => { }, CancellationToken.None);
                    }).GetAwaiter().GetResult();
                    return Directory.EnumerateFileSystemEntries(dir).ToList();
                });
                if (drag == null) throw new InvalidOperationException("Dragging files out of the window is not supported on this system.");
                var result = await drag;
                return new { delivered = result.Delivered, error = result.Error, inside = result.Inside, x = result.X, y = result.Y };
            }
            case "sftp.openExternal":
                await OpenExternalAsync(Str(p, "sessionId"), Sftp(p), Str(p, "path"));
                return null;
            case "local.stat":
                return await LocalFs.StatAsync(Str(p, "path"));
            case "local.checksum":
                return new { sha256 = await LocalFs.ChecksumAsync(Str(p, "path")) };
            case "local.createFile":
                LocalFs.CreateFile(Str(p, "path"));
                return null;
            case "local.rename":
                LocalFs.Rename(Str(p, "from"), Str(p, "to"));
                return null;
            case "local.delete":
                // Recycle bin / trash, so a wrong click can be undone.
                _platform.MoveToTrash(Strings(p, "paths"));
                return null;
            case "local.open":
                _platform.OpenFile(Str(p, "path"));
                return null;
            case "local.reveal":
                _platform.RevealInFileManager(Str(p, "path"));
                return null;
            case "local.browse":
                return LocalFs.Browse(Opt(p, "path").Length == 0 ? LocalFs.Home() : Opt(p, "path"));
            case "local.roots":
                return LocalFs.Browse("");
            case "local.mkdir":
                LocalFs.MakeDir(Str(p, "path"));
                return null;

            // ---------------------------------------------------------- Settings, password, backup
            case "settings.get":
                return _settings.Current;
            case "settings.save":
            {
                var saved = _settings.Save(p.Deserialize<AppSettings>(Json.Options) ?? throw new ArgumentException("Invalid settings."));
                _mcp.Apply(saved);
                _emit(new { @event = "mcp.status", running = _mcp.Running, error = _mcp.Error });
                return saved;
            }
            case "app.info":
                return new { platform = _platform.Name, customTitleBar = _platform.CustomTitleBar, canSelfUpdate = _platform.CanSelfUpdate };
            case "mcp.screenReply":
                _screens.Reply(p);
                return null;
            case "mcp.status":
                return new { running = _mcp.Running, error = _mcp.Error };
            case "mcp.configure":
            {
                var client = Str(p, "client");
                var action = Str(p, "action");
                var workspace = Opt(p, "workspace");
                string? ws = workspace.Length > 0 ? workspace : null;
                var s = _settings.Current;
                var url = $"http://127.0.0.1:{s.McpPort}/mcp";
                return action switch
                {
                    "status" => McpClientConfig.Status(client, url, s.McpToken, workspaceDir: ws),
                    "statusAll" => McpClientConfig.StatusAll(url, s.McpToken),
                    "add" => s.McpEnabled && s.McpToken.Length > 0
                        ? McpClientConfig.Add(client, url, s.McpToken, workspaceDir: ws)
                        : throw new InvalidOperationException("Enable the MCP server first."),
                    "remove" => McpClientConfig.Remove(client, workspaceDir: ws),
                    _ => throw new ArgumentException("Unknown action: " + action)
                };
            }
            case "vault.changePassword":
            {
                _vault.ChangePassword(Str(p, "oldPassword"), Str(p, "newPassword"));
                if (!_source.Settings.IsConfigured) return new { cloud = "none" };
                try
                {
                    _source.MarkDirty();
                    var outcome = await _source.PushAsync();
                    return outcome == RefreshOutcome.NoChange
                        ? new { cloud = "updated", message = "" }
                        : new { cloud = "failed", message = _source.Status.Message };
                }
                catch (Exception ex)
                {
                    return new { cloud = "failed", message = Friendly(ex) };
                }
            }
            case "vault.export":
            {
                var path = await _platform.PickSavePathAsync($"MultiServerView-Backup-{DateTime.Now:yyyy-MM-dd}.msv");
                if (path == null) return new { saved = false };
                _vault.ExportTo(path);
                return new { saved = true, path };
            }
            case "vault.info":
                return new { path = _vault.FilePath, version = typeof(Bridge).Assembly.GetName().Version?.ToString(3) ?? "" };
            case "vault.reveal":
                _platform.RevealInFileManager(_vault.FilePath);
                return null;

            // ---------------------------------------------------------- Further imports
            case "import.sshconfig":
                return ImportResult(SshConfigImporter.Parse(Str(p, "text")), Opt(p, "workspace"));
            case "import.putty":
            {
                if (Opt(p, "text").Length > 0) return ImportResult(PuttyImporter.ParseReg(Str(p, "text")), Opt(p, "workspace"));
                var sessions = _platform.ReadPuttySessions() ?? throw new InvalidOperationException("Reading PuTTY sessions directly is only possible on Windows. Export them as a .reg file instead.");
                if (sessions.Count == 0) throw new InvalidOperationException("No saved PuTTY sessions were found on this PC.");
                return ImportResult(PuttyImporter.FromSessions(sessions), Opt(p, "workspace"));
            }
            case "import.csv":
                return ImportResult(CsvImporter.Parse(Str(p, "text")), Opt(p, "workspace"));

            // ---------------------------------------------------------- VMware Workstation
            case "vmware.scan":
            {
                var folders = new List<string> { VmwareLibrary.DefaultVmFolder };
                if (Opt(p, "folder").Length > 0) folders.Add(Opt(p, "folder"));
                var vmrun = Vmrun.Find();
                var have = _vault.List().Select(s => s.VmwareRef).Where(r => r.Length > 0).ToHashSet();
                var vms = (await ReadVmwareVmsAsync(VmwareLibrary.FindVmx(VmwareLibrary.DefaultInventoryPath, folders), vmrun)).Select(vm =>
                {
                    var (protocol, os) = VmwareLibrary.MapGuest(vm.GuestOs);
                    return new
                    {
                        vmx = vm.VmxPath, name = vm.Name, guestOs = vm.GuestOs, os, protocol = protocol.ToString().ToLowerInvariant(),
                        connection = vm.ConnectionType, running = vm.Running, ip = vm.Ip,
                        imported = have.Contains(VmwareImporter.Ref(vm.VmxPath))
                    };
                }).ToList();
                return new { vmrun = vmrun != null, vms };
            }
            case "vmware.import":
            {
                var paths = p.TryGetProperty("vms", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(x => x.Length > 0).ToList()
                    : new List<string>();
                if (paths.Count == 0) throw new ArgumentException("Please choose at least one VM.");

                var vmrun = Vmrun.Find();
                var vms = await ReadVmwareVmsAsync(paths, vmrun);
                var have = _vault.List().Select(s => s.VmwareRef).Where(r => r.Length > 0).ToHashSet();
                var result = await VmwareImporter.BuildAsync(vms, new VmwareImportOptions(Opt(p, "workspace"), Opt(p, "identityId")), have, vmrun);
                return new { imported = _vault.UpsertMany(result.Servers), noIp = result.NoIp, skipped = result.Skipped };
            }
            case "vmware.removeImported":
            {
                var ids = _vault.List().Where(s => s.VmwareRef.Length > 0).Select(s => s.Id).ToList();
                var removed = _vault.DeleteMany(ids);
                _mcp.InvalidateConnections();
                return new { removed };
            }

            // ---------------------------------------------------------- Proxmox
            case "proxmox.list":
                return _vault.ListProxmox().Select(ProxmoxDto).ToList();
            case "proxmox.probe":
            {
                var address = await ProxmoxClient.FindAddressAsync(Str(p, "url"));
                var cert = await ProxmoxClient.ProbeAsync(address);
                return new { url = address, fingerprint = cert.Fingerprint, subject = cert.Subject, notAfter = cert.NotAfter, trusted = cert.TrustedBySystem };
            }
            case "proxmox.test":
            {
                using var client = ProxmoxClient.Create(ProxmoxFromParams(p));
                var version = await client.VersionAsync();
                var vms = await client.ListVmsAsync();
                return new { version, vms = vms.Count };
            }
            case "proxmox.save":
            {
                var entry = ProxmoxFromParams(p);
                if (string.IsNullOrWhiteSpace(entry.Name)) entry.Name = new Uri(ProxmoxClient.NormalizeUrl(entry.Url)).Host;
                return ProxmoxDto(_vault.UpsertProxmox(entry));
            }
            case "proxmox.delete":
                _vault.DeleteProxmox(Str(p, "id"));
                return null;
            case "proxmox.vms":
            {
                var entry = _vault.FindProxmox(Str(p, "id")) ?? throw new KeyNotFoundException("Connection not found.");
                using var client = ProxmoxClient.Create(entry);
                var have = ImportedRefs();
                return (await client.ListVmsAsync()).Select(v => new
                {
                    node = v.Node, vmid = v.VmId, type = v.Type, name = v.Name, status = v.Status, pool = v.Pool, tags = v.Tags, template = v.Template,
                    imported = have.Contains(ProxmoxImporter.Ref(entry.Id, v.Node, v.VmId))
                }).ToList();
            }
            case "vms.status":
            {
                // Power state of all hosts that were imported from Proxmox or VMware: host id -> running | stopped | paused | unknown
                var states = new Dictionary<string, string>();
                var all = _vault.List();
                foreach (var group in all.Where(h => VmPower.TryParseProxmoxRef(h.ProxmoxRef, out _, out _, out _)).GroupBy(h => h.ProxmoxRef.Split(':')[0]))
                {
                    var connection = _vault.FindProxmox(group.Key);
                    if (connection == null) continue;
                    IReadOnlyList<ProxmoxVm>? vms = null;
                    try
                    {
                        using var client = ProxmoxClient.Create(connection);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        vms = await client.ListVmsAsync(cts.Token);
                    }
                    catch (Exception ex) when (ex is ProxmoxException or OperationCanceledException or HttpRequestException) { /* not reachable: unknown */ }
                    foreach (var h in group)
                    {
                        var vm = vms != null && VmPower.TryParseProxmoxRef(h.ProxmoxRef, out _, out var vmNode, out var vmId)
                            ? vms.FirstOrDefault(v => v.Node == vmNode && v.VmId == vmId)
                            : null;
                        states[h.Id] = vm == null ? VmPower.Unknown : VmPower.FromProxmox(vm.Status);
                    }
                }
                var vmwareHosts = all.Where(h => h.VmwareRef.Length > 0).ToList();
                if (vmwareHosts.Count > 0)
                {
                    var vmrun = Vmrun.Find();
                    var running = vmrun == null ? null : (await vmrun.ListRunningAsync()).Select(x => x.ToLowerInvariant()).ToHashSet();
                    foreach (var h in vmwareHosts)
                        states[h.Id] = running == null ? VmPower.Unknown : running.Contains(h.VmwareRef.ToLowerInvariant()) ? VmPower.Running : VmPower.Stopped;
                }
                return states;
            }
            case "vms.power":
            {
                var target = _vault.Find(Str(p, "hostId")) ?? throw new KeyNotFoundException("Host not found.");
                var action = Str(p, "action");
                if (target.ProxmoxRef.Length > 0)
                {
                    if (!VmPower.TryParseProxmoxRef(target.ProxmoxRef, out var connectionId, out var node, out var vmId))
                        throw new InvalidOperationException("The Proxmox reference of this host is damaged. Import the VM again.");
                    var connection = _vault.FindProxmox(connectionId) ?? throw new KeyNotFoundException("The Proxmox connection of this host no longer exists.");
                    using var client = ProxmoxClient.Create(connection);
                    var vm = (await client.ListVmsAsync()).FirstOrDefault(v => v.Node == node && v.VmId == vmId)
                             ?? throw new KeyNotFoundException("This VM does not exist on the Proxmox server any more.");
                    await client.PowerAsync(vm.Node, vm.Type, vm.VmId, action);
                    return new { ok = true };
                }
                if (target.VmwareRef.Length > 0)
                {
                    var vmrun = Vmrun.Find() ?? throw new InvalidOperationException("VMware Workstation (vmrun) was not found on this PC.");
                    var error = await vmrun.PowerAsync(target.VmwareRef, action);
                    if (error != null) throw new InvalidOperationException(error);
                    return new { ok = true };
                }
                throw new InvalidOperationException("This host was not imported from Proxmox or VMware.");
            }
            case "proxmox.removeImported":
            {
                var id = Str(p, "id");
                var ids = _vault.List().Where(s => s.ProxmoxRef.StartsWith(id + ":", StringComparison.Ordinal)).Select(s => s.Id).ToList();
                var removed = _vault.DeleteMany(ids);
                _mcp.InvalidateConnections();
                return new { removed };
            }
            case "proxmox.import":
            {
                var entry = _vault.FindProxmox(Str(p, "id")) ?? throw new KeyNotFoundException("Connection not found.");
                var picked = p.TryGetProperty("vms", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Select(e => (Node: Str(e, "node"), VmId: Long(e, "vmid"))).ToHashSet()
                    : new HashSet<(string, long)>();
                var wantsWeb = Bool(p, "addWeb");
                if (picked.Count == 0 && !wantsWeb) throw new ArgumentException("Please choose at least one VM.");
                var keyId = Opt(p, "keyId");
                if (keyId.Length > 0 && _vault.ListKeys().All(k => k.Id != keyId)) throw new KeyNotFoundException("The SSH key does not exist anymore.");

                using var client = ProxmoxClient.Create(entry);
                var vms = (await client.ListVmsAsync()).Where(v => picked.Contains((v.Node, v.VmId))).ToList();
                var groupBy = Opt(p, "groupBy") switch { "pool" => ProxmoxGroupBy.Pool, "node" => ProxmoxGroupBy.Node, _ => ProxmoxGroupBy.None };
                var options = new ProxmoxImportOptions(Opt(p, "workspace"), Bool(p, "workspaceFromPool"), keyId.Length > 0 ? "" : Opt(p, "identityId"), groupBy,
                    keyId, Opt(p, "username"));
                var existing = ImportedRefs();
                var result = await ProxmoxImporter.BuildAsync(client, entry.Id, vms, options, existing);
                var hosts = result.Servers.ToList();
                if (wantsWeb && !existing.Contains(ProxmoxImporter.WebRef(entry.Id))) hosts.Add(ProxmoxImporter.WebInterface(entry, options.Workspace));
                var imported = _vault.UpsertMany(hosts);
                return new { imported, noIp = result.NoIp, skipped = result.Skipped };
            }

            // ---------------------------------------------------------- Source of the vault
            case "source.get":
                return new { info = SourceDto(_source.Settings), status = AutoSync.StatusDto(_source.Status) };
            case "source.probe":
            {
                var r = await _source.ProbeAsync(ReadSourceConfig(p));
                return new { kind = r.Kind.ToString().ToLowerInvariant(), sameVault = r.SameVault };
            }
            case "source.moveHere":
                await _source.MoveHereAsync(ReadSourceConfig(p), Bool(p, "overwrite"));
                return new { info = SourceDto(_source.Settings), status = AutoSync.StatusDto(_source.Status) };
            case "source.useExisting":
            {
                var backup = await _source.UseExistingAsync(ReadSourceConfig(p, keepStoredPassword: false));
                CloseEverythingForReplacedVault();
                return new { backup };
            }
            case "source.resolve":
            {
                var choice = Str(p, "choice");
                var backup = await _source.ResolveAsync(choice);
                if (choice == "source") CloseEverythingForReplacedVault();
                return new { backup };
            }
            case "source.retry":
            {
                await _auto.RefreshNowAsync();
                return new { status = AutoSync.StatusDto(_source.Status) };
            }
            case "source.disconnect":
                _source.Disconnect();
                return new { info = SourceDto(_source.Settings), status = AutoSync.StatusDto(_source.Status) };
            case "source.signUp":
                return new { signedIn = await _source.SignUpAsync(ReadSourceConfig(p)) };
            case "source.pickFolder":
                return new { path = await _platform.PickFolderAsync("Choose the folder for your vault (e.g. a folder in OneDrive or iCloud Drive)") };
            case "dialog.pickFolder":
                return new { path = await _platform.PickFolderAsync(Opt(p, "title").Length > 0 ? Opt(p, "title") : "Choose folder") };
            case "window.command":
                return new { maximized = _platform.WindowCommand(Str(p, "command")) };

            default:
                throw new InvalidOperationException($"Unknown method: {method}");
        }
    }

    // ================================================================== SSH

    private async Task OpenSshAsync(string sessionId, string serverId, uint cols, uint rows, JsonElement p)
    {
        CloseSsh(sessionId); // reconnect with the same id

        var server = _vault.FindResolved(serverId) ?? throw new KeyNotFoundException("Server not found.");
        Action? saveCredentials = null;
        if (server.Protocol == Protocol.Ssh) server = WithTypedCredentials(server, p, out saveCredentials);
        var key = server.Protocol == Protocol.Ssh && server.Auth == AuthMethod.Key ? _vault.FindKey(server.KeyId) : null;
        var hid = _history.Begin(server, server.Protocol.ToString().ToLowerInvariant());
        _sshHistory[sessionId] = hid;

        // SSH, Telnet (network devices) and serial consoles all end up in the same terminal of the UI
        ITerminalSession session = server.Protocol switch
        {
            Protocol.Telnet => new TelnetTerminalSession(server.Host, server.Port),
            Protocol.Serial => new SerialTerminalSession(server.Host, server.Port),
            Protocol.Winrm => server.Password.Length == 0 || server.Username.Length == 0
                ? throw new InvalidOperationException("WinRM needs a user name and a saved password for this host (edit the host).")
                : new MultiServerView.Core.Windows.WinRmTerminalSession(server.Host, server.Port, server.Username, server.Password, CheckHost),
            _ => new SshTerminalSession(server, key, CheckHost, Jumps)
        };
        var pump = new SshPump(session, chunk => _emit(new { @event = "ssh.data", sessionId, data = Convert.ToBase64String(chunk) }));
        pump.Name = server.Name;
        session.Info += message => _emit(new { @event = "ssh.info", sessionId, message });
        session.Closed += reason =>
        {
            pump.Flush();
            // Tell the UI first: disposing the connection from inside its own event can block (SSH.NET waits for the
            // thread that raised it), and then the tab would never learn that it is disconnected.
            var mine = _ssh.TryGetValue(sessionId, out var current) && ReferenceEquals(current, pump);
            if (mine) _ssh.TryRemove(new KeyValuePair<string, SshPump>(sessionId, pump));
            _history.End(hid, reason == null, reason ?? "");
            _sshHistory.TryRemove(new KeyValuePair<string, string>(sessionId, hid));
            _emit(new { @event = "ssh.closed", sessionId, reason });
            if (mine) _ = Task.Run(pump.Dispose);
        };

        if (_ssh.TryGetValue(sessionId, out var prev) && !ReferenceEquals(prev, pump)) prev.Dispose();
        _ssh[sessionId] = pump;
        try
        {
            await session.ConnectAsync(cols, rows);
            saveCredentials?.Invoke();
            if (_settings.Current.RecordSessions) TryStartRecording(sessionId, pump, server.Name);
        }
        catch (Exception ex)
        {
            if (_ssh.TryGetValue(sessionId, out var cur) && ReferenceEquals(cur, pump)) _ssh.TryRemove(sessionId, out _);
            pump.Dispose();
            _history.End(hid, false, Friendly(ex));
            _sshHistory.TryRemove(new KeyValuePair<string, string>(sessionId, hid));
            throw;
        }

        // Detect the operating system in the background (for the icon); errors do not matter.
        _ = Task.Run(async () =>
        {
            var os = await session.DetectOsAsync();
            if (os.Length > 0)
            {
                _vault.SetOs(server.Id, os);
                _emit(new { @event = "vault.changed" }); // the host list shows the new logo right away
            }
        });
    }

    private async Task OpenShellAsync(string sessionId, string shellId, uint cols, uint rows)
    {
        CloseSsh(sessionId); // reconnect with the same id
        var session = new LocalTerminalSession(LocalShells.Find(shellId));
        var pump = new SshPump(session, chunk => _emit(new { @event = "ssh.data", sessionId, data = Convert.ToBase64String(chunk) }));
        pump.Name = LocalShells.Find(shellId).Name;
        session.Closed += reason =>
        {
            pump.Flush();
            var mine = _ssh.TryRemove(new KeyValuePair<string, SshPump>(sessionId, pump));
            _emit(new { @event = "ssh.closed", sessionId, reason });
            if (mine) _ = Task.Run(pump.Dispose);
        };
        _ssh[sessionId] = pump;
        try
        {
            await session.ConnectAsync(cols, rows);
            if (_settings.Current.RecordSessions) TryStartRecording(sessionId, pump, LocalShells.Find(shellId).Name);
        }
        catch
        {
            _ssh.TryRemove(new KeyValuePair<string, SshPump>(sessionId, pump));
            pump.Dispose();
            throw;
        }
    }

    /// <summary>Starts writing the terminal into a file and tells the tab. Returns the path.</summary>
    private string StartRecording(string sessionId, SshPump pump, string? name = null)
    {
        var path = pump.StartRecording(_settings.Current.RecordFolder, name ?? pump.Name);
        _emit(new { @event = "ssh.recording", sessionId, path, saved = (string?)null });
        return path;
    }

    /// <summary>The automatic recording must never stop a connection: a problem with the folder is only shown in the terminal.</summary>
    private void TryStartRecording(string sessionId, SshPump pump, string name)
    {
        pump.Name = name;
        try { StartRecording(sessionId, pump, name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _emit(new { @event = "ssh.info", sessionId, message = "The session could not be recorded: " + ex.Message });
        }
    }

    private void CloseSsh(string sessionId)
    {
        if (_ssh.TryRemove(sessionId, out var pump)) pump.Dispose();
        // Closing the tab does not raise the "closed" event of the session: end the log entry here, otherwise it stays "running" forever.
        if (_sshHistory.TryRemove(sessionId, out var hid)) _history.End(hid, true, "Closed.");
    }

    private void CloseAllSessions()
    {
        foreach (var id in _ssh.Keys.ToList()) CloseSsh(id);
    }

    /// <summary>Bundles many small SSH outputs into a few messages (every ~6 ms) so the UI is not overwhelmed.</summary>
    private sealed class SshPump : IDisposable
    {
        private readonly Action<byte[]> _send;
        private readonly MemoryStream _buffer = new();
        private readonly object _gate = new();
        private bool _scheduled;
        private bool _disposed;

        public ITerminalSession Session { get; }

        /// <summary>Name of the host or shell (for the file name of a recording).</summary>
        public string Name { get; set; } = "session";

        private TerminalRecorder? _recorder;

        public string StartRecording(string folder, string name)
        {
            lock (_gate)
            {
                if (_disposed) throw new InvalidOperationException("The terminal is closed.");
                if (_recorder != null) return _recorder.FilePath;
                _recorder = TerminalRecorder.Start(folder, name, DateTime.Now);
                return _recorder.FilePath;
            }
        }

        /// <summary>Stops the recording; returns the path of the finished file (or null).</summary>
        public string? StopRecording()
        {
            TerminalRecorder? rec;
            lock (_gate)
            {
                rec = _recorder;
                _recorder = null;
            }
            rec?.Dispose();
            return rec?.FilePath;
        }

        public SshPump(ITerminalSession session, Action<byte[]> send)
        {
            Session = session;
            _send = send;
            session.Data += OnData;
        }

        private void OnData(byte[] data)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _recorder?.Write(data);
                _buffer.Write(data, 0, data.Length);
                if (_scheduled) return;
                _scheduled = true;
            }
            _ = Task.Delay(6).ContinueWith(_ => Flush());
        }

        public void Flush()
        {
            byte[] chunk;
            lock (_gate)
            {
                chunk = _buffer.ToArray();
                _buffer.SetLength(0);
                _scheduled = false;
            }
            if (chunk.Length > 0) _send(chunk);
        }

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            StopRecording();
            Session.Dispose();
        }
    }

    // ================================================================== Helpers

    /// <summary>Takes over imported hosts, skips duplicates (same name, host, port, protocol) and redirects jump host references.</summary>
    private object ImportResult(Core.Import.ImportResult result, string workspace = "")
    {
        var existing = _vault.List();
        var remap = new Dictionary<string, string>();
        var fresh = new List<ServerEntry>();
        foreach (var s in result.Servers)
        {
            var dup = existing.FirstOrDefault(e => e.Name == s.Name && e.Host == s.Host && e.Port == s.Port && e.Protocol == s.Protocol);
            if (dup != null) remap[s.Id] = dup.Id;
            else fresh.Add(s);
        }
        // If a workspace is selected in the UI, hosts without a workspace of their own end up there.
        foreach (var s in fresh)
            if (s.Workspace.Length == 0) s.Workspace = workspace.Trim();
        foreach (var s in fresh)
            if (s.JumpHostId.Length > 0 && remap.TryGetValue(s.JumpHostId, out var mapped)) s.JumpHostId = mapped;

        var keysImported = 0;
        var keysSkipped = 0;
        if (result.KeyFiles != null)
        {
            const long maxKeyBytes = 64 * 1024;
            var byFile = new Dictionary<string, KeyEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in fresh)
            {
                if (!result.KeyFiles.TryGetValue(s.Id, out var file)) continue;
                try
                {
                    var raw = (file ?? "").Trim();
                    if (raw.Length == 0
                        || raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal)
                        || raw.StartsWith(@"\/", StringComparison.Ordinal) || raw.StartsWith(@"/\", StringComparison.Ordinal)
                        || raw.StartsWith(@"\\?\", StringComparison.Ordinal) || raw.StartsWith(@"\\.\", StringComparison.Ordinal))
                    {
                        keysSkipped++;
                        continue;
                    }
                    var expanded = raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith(@"~\", StringComparison.Ordinal)
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw[2..])
                        : raw;
                    if (Uri.TryCreate(expanded, UriKind.Absolute, out var uri) && uri.IsUnc)
                    {
                        keysSkipped++;
                        continue;
                    }
                    var path = Path.GetFullPath(expanded);
                    if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                    {
                        keysSkipped++;
                        continue;
                    }
                    var fi = new FileInfo(path);
                    var canonical = PathSafety.Canonicalize(path);
                    if (!fi.Exists || fi.LinkTarget != null || (fi.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0
                        || (!OperatingSystem.IsWindows() && (path.StartsWith("/dev/", StringComparison.Ordinal) || canonical.StartsWith("/dev/", StringComparison.Ordinal)
                            || path.StartsWith("/proc/", StringComparison.Ordinal) || canonical.StartsWith("/proc/", StringComparison.Ordinal)))
                        || fi.Length > maxKeyBytes)
                    {
                        keysSkipped++;
                        continue;
                    }
                    if (!byFile.TryGetValue(path, out var key))
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (!fs.CanSeek || fs.Length > maxKeyBytes)
                        {
                            keysSkipped++;
                            continue;
                        }
                        var buf = new byte[maxKeyBytes + 1];
                        var total = 0;
                        int read;
                        while (total < buf.Length && (read = fs.Read(buf, total, buf.Length - total)) > 0)
                            total += read;
                        if (total > maxKeyBytes)
                        {
                            keysSkipped++;
                            continue;
                        }
                        var text = System.Text.Encoding.UTF8.GetString(buf, 0, total);
                        var kind = KeyTools.Inspect(text, "");
                        key = _vault.UpsertKey(new KeyEntry { Name = Path.GetFileName(path), PrivateKey = text, Kind = kind });
                        byFile[path] = key;
                        keysImported++;
                    }
                    s.Auth = AuthMethod.Key;
                    s.KeyId = key.Id;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SshConnectException or ArgumentException)
                {
                    keysSkipped++; // missing file, protected by a passphrase or not an OpenSSH key: the host just keeps password login
                }
            }
        }

        var imported = _vault.UpsertMany(fresh);
        var passwordsFailed = result.PasswordsFailed;
        return new { imported, skipped = result.Skipped, duplicates = result.Servers.Count - fresh.Count, keysImported, keysSkipped, passwordsFailed };
    }

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private static string AppVersion => typeof(Bridge).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private SftpSession Sftp(JsonElement p) =>
        _sftp.TryGetValue(Str(p, "sessionId"), out var s) ? s : throw new InvalidOperationException("The SFTP connection is not open.");

    // ---------------------------------------------------------------- Edit remote files with a local program (like WinSCP)

    private sealed class ExternalEdit : IDisposable
    {
        public required FileSystemWatcher Watcher { get; init; }
        public required string Dir { get; init; }
        public CancellationTokenSource? Pending;

        public void Dispose()
        {
            Watcher.Dispose();
            Pending?.Cancel();
            try { Directory.Delete(Dir, true); } catch (Exception) { /* the editor may still hold the file */ }
        }
    }

    private readonly ConcurrentDictionary<string, List<ExternalEdit>> _external = new();

    private static string PrivateTempRoot()
    {
        string root;
        if (OperatingSystem.IsWindows())
        {
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiServerView", "tmp");
        }
        else
        {
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            root = !string.IsNullOrWhiteSpace(runtime) && Directory.Exists(runtime)
                ? Path.Combine(runtime, "MultiServerView")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "MultiServerView", "tmp");
        }
        EnsurePrivateDir(root);
        return root;
    }

    private static void EnsurePrivateDir(string dir)
    {
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (IOException) { /* best effort */ }
    }

    private static void CleanupDragFolders()
    {
        try
        {
            var root = Path.Combine(PrivateTempRoot(), "drag");
            if (Directory.Exists(root))
                foreach (var old in Directory.EnumerateDirectories(root))
                    try { Directory.Delete(old, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still in use */ }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    /// <summary>A new, empty private temporary folder for files dragged out of the window; folders of earlier drags older than a day are removed.</summary>
    private static string DragFolder()
    {
        var root = Path.Combine(PrivateTempRoot(), "drag");
        EnsurePrivateDir(root);
        try
        {
            foreach (var old in Directory.EnumerateDirectories(root))
                if (Directory.GetCreationTimeUtc(old) < DateTime.UtcNow.AddDays(-1))
                    try { Directory.Delete(old, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still in use */ }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* cleaning up is optional */ }
        var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        EnsurePrivateDir(dir);
        return dir;
    }

    /// <summary>
    /// Downloads the file to a private temp folder, opens it with the program associated with it and uploads it again
    /// every time it is saved. The session event "sftp.externalSaved" tells the UI.
    /// </summary>
    private async Task OpenExternalAsync(string sessionId, SftpSession session, string remotePath)
    {
        var name = remotePath.TrimEnd('/').Split('/').Last();
        var editRoot = Path.Combine(PrivateTempRoot(), "edit");
        EnsurePrivateDir(editRoot);
        var dir = Path.Combine(editRoot, Guid.NewGuid().ToString("N"));
        var local = SftpSession.SafeLocalChildPath(dir, name);
        // Check extension against the post-normalization local path so trailing dots/spaces cannot bypass the denylist.
        if (SftpSession.IsBlockedExternalExtension(Path.GetFileName(local)) || SftpSession.IsBlockedExternalExtension(name))
            throw new InvalidOperationException($"For security reasons, \"{Path.GetExtension(local)}\" files cannot be opened with a local program. Use the built-in editor or download the file instead.");
        EnsurePrivateDir(dir);
        await session.DownloadAsync(remotePath, dir, _ => { }, CancellationToken.None);
        if (!File.Exists(local)) throw new InvalidOperationException("Only files can be opened with a local program.");
        var remoteDir = SftpSession.ParentOf(remotePath);

        var edit = new ExternalEdit
        {
            Dir = dir,
            Watcher = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName, EnableRaisingEvents = true }
        };

        void Changed(string changedName)
        {
            if (!changedName.Equals(name, StringComparison.OrdinalIgnoreCase)) return;
            edit.Pending?.Cancel();
            var cts = edit.Pending = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(800, cts.Token); // editors write in several steps
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            await session.UploadAsync(local, remoteDir, _ => { }, CancellationToken.None);
                            break;
                        }
                        catch (IOException) when (attempt < 5) { await Task.Delay(500, cts.Token); } // the editor still holds the file
                    }
                    _emit(new { @event = "sftp.externalSaved", sessionId, name, error = (string?)null });
                }
                catch (OperationCanceledException) { /* a newer save replaces this one */ }
                catch (Exception ex)
                {
                    _emit(new { @event = "sftp.externalSaved", sessionId, name, error = Friendly(ex) });
                }
            });
        }

        edit.Watcher.Changed += (_, e) => Changed(e.Name ?? "");
        edit.Watcher.Created += (_, e) => Changed(e.Name ?? "");
        edit.Watcher.Renamed += (_, e) => Changed(e.Name ?? "");
        _external.AddOrUpdate(sessionId, _ => new List<ExternalEdit> { edit }, (_, list) => { lock (list) list.Add(edit); return list; });

        _platform.OpenFile(local);
    }

    private void CloseSftp(string sessionId)
    {
        if (_external.TryRemove(sessionId, out var edits)) lock (edits) foreach (var e in edits) e.Dispose();
        if (_sftp.TryRemove(sessionId, out var s)) s.Dispose();
        if (_historyIds.TryRemove(sessionId, out var hid)) _history.End(hid, true);
    }

    private static List<string> Strings(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList()
            : throw new ArgumentException($"Missing parameter: {name}");

    private static object IdentityDto(IdentityEntry i) => new
    {
        id = i.Id,
        name = i.Name,
        username = i.Username,
        hasPassword = i.Password.Length > 0,
        auth = i.Auth,
        keyId = i.KeyId,
        updatedAt = i.UpdatedAt
    };

    /// <summary>
    /// After a failed sign-in the UI asks again (like PuTTY) and sends user/password along.
    /// Only applies to this connection; with "save" it is stored in the host after a successful connection.
    /// </summary>
    private ServerEntry WithTypedCredentials(ServerEntry server, JsonElement p, out Action? saveAfterSuccess)
    {
        saveAfterSuccess = null;
        var password = Opt(p, "password");
        var user = Opt(p, "username").Trim();
        var keyId = Opt(p, "keyId");
        if (password.Length == 0 && user.Length == 0 && keyId.Length == 0) return server;

        var typed = server.Clone();
        if (user.Length > 0) typed.Username = user;
        if (keyId.Length > 0)
        {
            if (_vault.FindKey(keyId) == null) throw new KeyNotFoundException("The SSH key does not exist anymore.");
            typed.Auth = AuthMethod.Key;
            typed.KeyId = keyId;
        }
        else if (password.Length > 0)
        {
            typed.Password = password;
            typed.Auth = AuthMethod.Password;
        }

        if (Bool(p, "save"))
        {
            var id = server.Id;
            saveAfterSuccess = () =>
            {
                var stored = _vault.Find(id);
                if (stored == null || !string.IsNullOrEmpty(stored.IdentityId)) return;
                var updated = stored.Clone();
                if (user.Length > 0) updated.Username = user;
                if (keyId.Length > 0)
                {
                    updated.Auth = AuthMethod.Key;
                    updated.KeyId = keyId;
                }
                else if (password.Length > 0 && stored.Auth == AuthMethod.Password) updated.Password = password;
                _vault.Upsert(updated);
            };
        }
        return typed;
    }

    private static string? PublicKeyOf(KeyEntry k)
    {
        try { return KeyTools.PublicKeyLine(k); }
        catch (Exception) { return null; }
    }

    /// <summary>Reads the .vmx files: settings, whether the VM is running (vmrun, otherwise the lock file) and its address from the DHCP entry.</summary>
    private static async Task<List<VmwareVm>> ReadVmwareVmsAsync(IEnumerable<string> paths, IVmrun? vmrun)
    {
        var running = vmrun != null ? (await vmrun.ListRunningAsync()).Select(VmwareImporter.Ref).ToHashSet() : new HashSet<string>();
        var leases = VmwareLibrary.ReadLeases();
        var list = new List<VmwareVm>();
        foreach (var path in paths)
        {
            try
            {
                var safe = Vmrun.ValidateVmxPath(path);
                var isRunning = vmrun != null ? running.Contains(VmwareImporter.Ref(safe)) : Directory.Exists(safe + ".lck");
                list.Add(VmwareLibrary.FromVmx(safe, File.ReadAllText(safe), isRunning, leases));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // skip unreadable or invalid VM path
            }
        }
        return list;
    }

    /// <summary>
    /// The address of a web host does not need to be exact: the app tries which scheme and port really answer, and saves that.
    /// Hosts behind a jump host cannot be tried from here. Changes <paramref name="server"/> and returns the new address for a
    /// message, or "" when nothing was changed.
    /// </summary>
    private async Task<string> CorrectWebAddress(ServerEntry server)
    {
        if (server.JumpHostId.Length > 0) return "";
        // the usual port in the port field means "nothing chosen"
        var chosenPort = server.Port == ServerEntry.DefaultPort(Protocol.Web) ? 0 : server.Port;
        var found = await UrlResolver.FindAsync(server.Host, chosenPort);
        if (found == null) return "";
        var target = WebTarget.Parse(found, 0);
        string before;
        try
        {
            var old = WebTarget.Parse(server);
            before = old.Origin + old.StartPath;
        }
        catch (ArgumentException) { before = ""; }

        var changed = before != target.Origin + target.StartPath;
        // Also a right guess is saved, always with scheme AND port: from then on only the scheme on that port can be corrected,
        // so a device that is down for a moment never makes the host jump to another port (and https never becomes http).
        var exact = UrlResolver.Exact(found);
        if (exact != server.Host)
        {
            var stored = _vault.Find(server.Id);
            if (stored != null)
            {
                stored.Host = exact;
                stored.Port = target.Port;
                _vault.Upsert(stored);
                _emit(new { @event = "vault.changed" });
            }
            server.Host = exact;
            server.Port = target.Port;
        }
        return changed ? target.Origin : "";
    }

    private static object ProxmoxDto(ProxmoxEntry e) => new
    {
        id = e.Id,
        name = e.Name,
        url = e.Url,
        tokenId = e.TokenId,
        hasSecret = e.TokenSecret.Length > 0,
        certFingerprint = e.CertFingerprint.Length > 0 ? ProxmoxClient.Group(ProxmoxClient.Clean(e.CertFingerprint)) : "",
        updatedAt = e.UpdatedAt
    };

    /// <summary>Which Proxmox VMs already exist as hosts (origin "connection:node:VM number").</summary>
    private HashSet<string> ImportedRefs() =>
        _vault.List().Select(s => s.ProxmoxRef).Where(r => r.Length > 0).ToHashSet();

    /// <summary>
    /// Reads a connection from the parameters. With "id" missing values (above all the secret, which never goes to the UI)
    /// are filled in from the saved connection.
    /// </summary>
    private ProxmoxEntry ProxmoxFromParams(JsonElement p)
    {
        var stored = Opt(p, "id").Length > 0 ? _vault.FindProxmox(Opt(p, "id")) : null;
        var secret = Opt(p, "tokenSecret");
        return new ProxmoxEntry
        {
            Id = stored?.Id ?? "",
            Name = Opt(p, "name").Trim(),
            Url = Str(p, "url").Trim(),
            TokenId = Str(p, "tokenId").Trim(),
            TokenSecret = secret.Length > 0 ? secret.Trim() : stored?.TokenSecret ?? "",
            CertFingerprint = ProxmoxClient.Clean(Opt(p, "certFingerprint"))
        };
    }

    private static object KeyDto(KeyEntry k) => new
    {
        id = k.Id,
        name = k.Name,
        kind = k.Kind,
        publicKey = PublicKeyOf(k) ?? "",
        fingerprint = PublicKeyOf(k) is { } pk ? KeyTools.Fingerprint(pk) : "",
        hasPassphrase = k.Passphrase.Length > 0,
        updatedAt = k.UpdatedAt
    };

    private static object SourceDto(SyncSettings s) => new
    {
        configured = s.IsConfigured,
        mode = s.IsConfigured ? s.Mode : "local",
        folder = s.Folder,
        url = s.Url,
        anonKey = s.AnonKey,
        email = s.Email,
        hasPassword = s.Password.Length > 0,
        lastSaved = s.LastSync
    };

    private SyncSettings ReadSourceConfig(JsonElement p, bool keepStoredPassword = true)
    {
        var stored = _source.Settings;
        var password = Opt(p, "password");
        var mode = Opt(p, "mode");
        return new SyncSettings
        {
            Mode = mode is SyncSettings.ModeFolder or SyncSettings.ModeGist ? mode : SyncSettings.ModeSupabase,
            Folder = Opt(p, "folder").Trim(),
            Url = Opt(p, "url").Trim(),
            AnonKey = Opt(p, "anonKey").Trim(),
            Email = Opt(p, "email").Trim(),
            // Empty password field = "unchanged" (the saved one is never sent to the UI).
            Password = password.Length > 0 ? password : keepStoredPassword && stored.Mode == mode ? stored.Password : ""
        };
    }

    /// <summary>Closes every active session, proxy, tunnel, browser tab, RDP control, forward, transfer, MCP connection, and drag temp folder.</summary>
    private void CloseAllVaultSessions()
    {
        foreach (var t in _transfers.Values)
            try { t.Cancel(); } catch (ObjectDisposedException) { /* already completed */ }
        CloseAllSessions();
        foreach (var sid in _sftp.Keys.ToList()) CloseSftp(sid);
        _webOpening.Clear();
        _platform.Browser?.CloseAll();
        _web.CloseAll();
        _webExternal.Clear();
        _rdp.CloseAll();
        _rdpWeb?.CloseAll();
        _vncProxy.CloseAll();
        foreach (var tid in _tunnels.Keys.ToList()) CloseTunnel(tid);
        _forwards.StopAll();
        _mcp.InvalidateConnections();
        CleanupDragFolders();
    }

    /// <summary>The vault file was replaced (and is locked): close everything that used the old content.</summary>
    private void CloseEverythingForReplacedVault() => CloseAllVaultSessions();

    private static Rectangle Bounds(JsonElement p) =>
        new(Int(p, "x", 0), Int(p, "y", 0), Math.Max(Int(p, "w", 640), 1), Math.Max(Int(p, "h", 480), 1));

    private static string Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : throw new ArgumentException($"Missing parameter: {name}");

    private static string Opt(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static int Int(JsonElement p, string name, int fallback) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? (int)Math.Round(v.GetDouble())
            : fallback;

    private static long Long(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static bool Bool(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    internal static string Friendly(Exception ex) => ex switch
    {
        WrongPasswordException => "Wrong password.",
        SshConnectException or SyncException => ex.Message,
        Renci.SshNet.Common.SftpPathNotFoundException => "Path not found.",
        Renci.SshNet.Common.SftpPermissionDeniedException => "Permission denied.",
        OperationCanceledException => "Cancelled.",
        Renci.SshNet.Common.SshException or IOException or UnauthorizedAccessException => ex.Message,
        ArgumentException or InvalidOperationException or KeyNotFoundException => ex.Message,
        System.Security.Cryptography.CryptographicException => "The vault file is invalid or damaged.",
        _ => "Unexpected error: " + ex.Message
    };

    public void Dispose()
    {
        _auto.Dispose();
        _mcp.Dispose();
        _forwards.Dispose();
        CloseAllVaultSessions();
        _vncProxy.Dispose();
        _web.Dispose();
        _rdpWeb?.Dispose();
    }
}
