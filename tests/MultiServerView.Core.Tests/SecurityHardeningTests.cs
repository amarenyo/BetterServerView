using System.Security.Cryptography;
using System.Text;
using MultiServerView.Core.Import;
using MultiServerView.Core.Mcp;
using MultiServerView.Core.Proxmox;
using MultiServerView.Core.Sftp;
using MultiServerView.Core.Ssh;
using MultiServerView.Core.Sync;
using MultiServerView.Core.Update;
using MultiServerView.Core.Vmware;
using MultiServerView.Core.Web;
using MultiServerView.Core.Windows;
using Xunit;

namespace MultiServerView.Core.Tests;

public class SecurityHardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "msv-sec-" + Guid.NewGuid().ToString("N"));

    public SecurityHardeningTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    // ---------------- Paket 1: WebRewriter CSP & Auto-Login

    [Fact]
    public void RewriteCsp_strips_only_frame_ancestors_and_upgrade_insecure_requests_and_adds_script_hashes()
    {
        const string input = "default-src 'self'; script-src 'self'; frame-ancestors 'none'; upgrade-insecure-requests; img-src https:";
        var hash = WebRewriter.ScriptSha256("console.log(1);");
        var rewritten = WebRewriter.RewriteCsp(input, new[] { hash });

        Assert.DoesNotContain("frame-ancestors", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("upgrade-insecure-requests", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default-src 'self'", rewritten);
        Assert.Contains("img-src https:", rewritten);
        Assert.Contains($"script-src 'self' {hash}", rewritten);
    }

    [Fact]
    public void BuildAutoLoginScript_checks_same_origin_base_uri_formaction_and_removes_current_script()
    {
        var script = WebRewriter.BuildAutoLoginScript("alice", "s3cr3t");
        Assert.Contains("document.currentScript.remove()", script);
        Assert.Contains("document.baseURI", script);
        Assert.Contains("formaction", script);
        Assert.Contains("sameActionOrigin", script);
    }

    // ---------------- Paket 3: SFTP external extensions & SafeLocalChildPath

    [Theory]
    [InlineData("evil.exe.")]
    [InlineData("evil.bat ")]
    [InlineData("evil.url")]
    [InlineData("evil.chm")]
    [InlineData("evil.pyw")]
    [InlineData("evil.sh")]
    [InlineData("evil.docm")]
    [InlineData("evil.rdp")]
    [InlineData("evil.iso")]
    public void Blocked_external_extensions_cover_trailing_dots_spaces_and_handlers(string fileName)
    {
        Assert.True(SftpSession.IsBlockedExternalExtension(fileName));
    }

    [Theory]
    [InlineData("nginx.conf")]
    [InlineData("docker-compose.yaml")]
    [InlineData("Dockerfile")]
    [InlineData("README.md")]
    public void Normal_text_and_config_files_remain_allowed_for_external_open(string fileName)
    {
        Assert.False(SftpSession.IsBlockedExternalExtension(fileName));
    }

    [Theory]
    [InlineData("file.exe.")]
    [InlineData("file.bat ")]
    [InlineData(" leading.txt")]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("COM1.log")]
    [InlineData("LPT9")]
    public void SafeLocalChildPath_rejects_windows_normalization_tricks_and_reserved_names(string badName)
    {
        Assert.Throws<InvalidOperationException>(() => SftpSession.SafeLocalChildPath(_dir, badName));
    }

    // ---------------- Paket 4/6: McpClientConfig token redaction on Remove

    [Fact]
    public void McpClientConfig_remove_redacts_bearer_token_from_backup()
    {
        var home = Path.Combine(_dir, "home");
        var appData = Path.Combine(_dir, "appdata");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(appData);
        McpClientConfig.Add("antigravity", "http://127.0.0.1:45678/mcp", "super-secret-token-123", home, appData);
        var removed = McpClientConfig.Remove("antigravity", home, appData);
        Assert.False(removed.Configured);
        Assert.NotNull(removed.BackupPath);
        var backupText = File.ReadAllText(removed.BackupPath!);
        Assert.DoesNotContain("super-secret-token-123", backupText);
        Assert.Contains("Bearer <redacted>", backupText);
    }

    // ---------------- Paket 5: WinRM, Proxmox, VMware

    [Theory]
    [InlineData("evil.com/path")]
    [InlineData("user@evil.com")]
    [InlineData("evil.com?x=1")]
    [InlineData("evil.com#frag")]
    [InlineData("bad host")]
    public void WinRmClient_EndpointFor_rejects_malformed_hosts(string badHost)
    {
        Assert.Throws<ArgumentException>(() => WinRmClient.EndpointFor(badHost, 5986));
    }

    [Fact]
    public void WinRmClient_EndpointFor_brackets_ipv6_hosts()
    {
        Assert.Equal("https://[fe80::1]:5986/wsman", WinRmClient.EndpointFor("fe80::1", 5986));
    }

    [Theory]
    [InlineData("../etc")]
    [InlineData("node/sub")]
    [InlineData("node%2fsub")]
    [InlineData("..")]
    [InlineData("")]
    public void ProxmoxClient_ValidateNodeName_rejects_traversal_and_invalid_names(string badNode)
    {
        Assert.Throws<ArgumentException>(() => ProxmoxClient.ValidateNodeName(badNode));
    }

    [Theory]
    [InlineData("pve")]
    [InlineData("pve-01.lab")]
    public void ProxmoxClient_ValidateNodeName_accepts_valid_nodes(string goodNode)
    {
        Assert.Equal(goodNode, ProxmoxClient.ValidateNodeName(goodNode));
    }

    [Theory]
    [InlineData("-T")]
    [InlineData(@"\\attacker\share\vm.vmx")]
    [InlineData("//attacker/share/vm.vmx")]
    [InlineData(@"\/attacker\share\vm.vmx")]
    [InlineData("relative/vm.vmx")]
    [InlineData("/tmp/not-a-vm.txt")]
    public void Vmrun_ValidateVmxPath_rejects_flags_unc_and_non_vmx(string badPath)
    {
        Assert.Throws<ArgumentException>(() => Vmrun.ValidateVmxPath(badPath));
    }

    // ---------------- Paket 6: Updater URL validation & Sync tampering protection

    [Theory]
    [InlineData("https://github.com/jxhnch/MultiServerView/releases/download/v1.12.2/setup.exe", true)]
    [InlineData("https://github.com/evil/repo/releases/download/v1.0.0/setup.exe", false)]
    [InlineData("https://raw.githubusercontent.com/evil/repo/main/setup.exe", false)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/123", false)]
    [InlineData("http://github.com/jxhnch/MultiServerView/releases/download/v1.12.2/setup.exe", false)]
    public void UpdateChecker_IsGitHubUrl_requires_repository_releases_path(string url, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsGitHubUrl(url));
    }

    [Theory]
    [InlineData("https://github.com/jxhnch/MultiServerView/releases/download/v1.12.2/setup.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/123", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset-2e65be/123", true)]
    [InlineData("https://raw.githubusercontent.com/evil/repo/main/setup.exe", false)]
    public void UpdateChecker_IsGitHubDownloadUrl_allows_only_expected_release_hosts(string url, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsGitHubDownloadUrl(url));
    }

    [Fact]
    public async Task SourceService_does_not_replace_local_vault_when_remote_blob_is_tampered()
    {
        var cloud = new FakeSupabase();
        using var main = new Device(cloud);
        main.Store.Create("main-password");
        main.Store.Upsert(new ServerEntry { Name = "keep-me", Host = "10.0.0.1" });
        await main.Source.MoveHereAsync(Device.Config(cloud), overwrite: false);

        var localBefore = File.ReadAllBytes(main.Store.FilePath);
        var blob = Convert.FromBase64String(cloud.Blob!);
        // Flip a ciphertext byte (keeps header/salt intact so GCM tag fails with AuthenticationTagMismatchException)
        blob[^1] ^= 0xFF;
        cloud.Blob = Convert.ToBase64String(blob);
        cloud.Version += 1;

        var outcome = await main.Source.RefreshAsync();
        Assert.Equal(RefreshOutcome.Empty, outcome);
        Assert.Equal(SourceState.Error, main.Source.Status.State);
        Assert.True(main.Store.IsUnlocked);
        Assert.Equal(localBefore, File.ReadAllBytes(main.Store.FilePath));
        Assert.Single(main.Store.List());
    }

    // ---------------- Paket 8: KeyInstaller & MRemoteNgImporter

    [Fact]
    public void KeyInstaller_accepts_valid_openssh_keys_and_rejects_options_or_injection()
    {
        var validBlob = Convert.ToBase64String(new byte[32]);
        Assert.True(KeyInstaller.IsValidPublicKeyLine($"ssh-ed25519 {validBlob} user@host"));
        Assert.True(KeyInstaller.IsValidPublicKeyLine($"ssh-rsa {validBlob}"));

        Assert.False(KeyInstaller.IsValidPublicKeyLine($"command=\"id\" ssh-ed25519 {validBlob}"));
        Assert.False(KeyInstaller.IsValidPublicKeyLine($"ssh-ed25519 {validBlob} user'quote"));
        Assert.False(KeyInstaller.IsValidPublicKeyLine($"ssh-ed25519 not!base64"));
        Assert.False(KeyInstaller.IsValidPublicKeyLine($"ssh-ed25519 {validBlob}\nssh-ed25519 {validBlob}"));
    }

    [Fact]
    public void MRemoteNgImporter_rejects_dtd_and_excessive_nesting()
    {
        const string dtdXml = "<!DOCTYPE foo [<!ENTITY xxe \"boom\">]><Connections><Node Name=\"a\" Type=\"Connection\" Protocol=\"SSH2\" Hostname=\"&xxe;\"/></Connections>";
        Assert.Throws<ArgumentException>(() => MRemoteNgImporter.Parse(dtdXml));

        var sb = new StringBuilder("<Connections>");
        for (var i = 0; i < 70; i++) sb.Append("<Node Name=\"c\" Type=\"Container\">");
        for (var i = 0; i < 70; i++) sb.Append("</Node>");
        sb.Append("</Connections>");
        Assert.Throws<ArgumentException>(() => MRemoteNgImporter.Parse(sb.ToString()));
    }

    [Fact]
    public void SafeLocalChildPath_rejects_reserved_name_with_spaces_before_extension()
    {
        Assert.Throws<InvalidOperationException>(() => SftpSession.SafeLocalChildPath(_dir, "CON .txt"));
    }

    [Fact]
    public void PathSafety_Canonicalize_resolves_intermediate_and_dangling_symlinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var secretDir = Path.Combine(_dir, "secret");
        Directory.CreateDirectory(secretDir);
        var secretFile = Path.Combine(secretDir, "vault.msv");
        File.WriteAllText(secretFile, "top-secret");

        var dirLink = Path.Combine(_dir, "link-dir");
        Directory.CreateSymbolicLink(dirLink, secretDir);
        Assert.Equal(PathSafety.Canonicalize(secretFile), PathSafety.Canonicalize(Path.Combine(dirLink, "vault.msv")));

        var danglingTarget = Path.Combine(secretDir, "not-yet-created.json");
        var danglingLink = Path.Combine(_dir, "dangling.json");
        File.CreateSymbolicLink(danglingLink, danglingTarget);
        Assert.Equal(PathSafety.Canonicalize(danglingTarget), PathSafety.Canonicalize(danglingLink));
    }
}
