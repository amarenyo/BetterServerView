using MultiServerView.Core.Ssh;
using Xunit;

namespace MultiServerView.Core.Tests;

public class KnownHostsImportTests
{
    // Real keys of a test server; the fingerprints are what "ssh-keygen -lf" printed for them.
    private const string Ed25519 = "AAAAC3NzaC1lZDI1NTE5AAAAIGeK95Omd/D0CD+RMtMWfYxo5on/1fW38Au54aEJzkSw";
    private const string Ed25519Fp = "SHA256:8jcNnmKqnENjt0PKlz2mU+eDFZoHDIWuwrRN9ILH+P0";
    private const string Ecdsa = "AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBMzjwmnBt8ycUVyFiscG2nLKMea0ZZ2UfMlLr4Fe1u7XeNtzQAGlzXN3Y5AplzQqk4y793J0JRBbo+M5+Cre9cs=";
    private const string EcdsaFp = "SHA256:EZyBAAjj8ARI2UiRn05+X10/lxfwSgJM227vLU0am4w";
    // "web01 ssh-ed25519 <key>" after "ssh-keygen -H"
    private const string HashedWeb01 = "|1|lUGECKKeGrs9+0c5wx2+ggzvA3Y=|g+A+C/WeQ5SGVoG/6Vpswv3d7uQ=";

    [Fact]
    public void Fingerprints_match_openssh()
    {
        Assert.Equal(Ed25519Fp, KnownHostsImporter.Fingerprint(Ed25519));
        Assert.Equal(EcdsaFp, KnownHostsImporter.Fingerprint(Ecdsa));
        Assert.Null(KnownHostsImporter.Fingerprint("not base64!"));
    }

    [Fact]
    public void Plain_names_ports_and_several_keys_per_host_are_read()
    {
        var text = $"""
            # comment
            fw.lan,10.0.0.1 ssh-ed25519 {Ed25519}
            fw.lan ecdsa-sha2-nistp256 {Ecdsa} user@pc
            [nas.lan]:2222 ssh-ed25519 {Ed25519}

            """;
        var r = KnownHostsImporter.Parse(text, []);
        Assert.Equal(new[] { Ed25519Fp, EcdsaFp }, r.Hosts["fw.lan:22"]);
        Assert.Equal(new[] { Ed25519Fp }, r.Hosts["10.0.0.1:22"]);
        Assert.Equal(new[] { Ed25519Fp }, r.Hosts["nas.lan:2222"]);
        Assert.Equal(0, r.Skipped);
    }

    [Fact]
    public void Hashed_names_are_recognized_for_hosts_of_the_vault()
    {
        var text = $"{HashedWeb01} ssh-ed25519 {Ed25519}\n";
        var r = KnownHostsImporter.Parse(text, [("web01", 22), ("other", 22)]);
        Assert.Equal(new[] { Ed25519Fp }, r.Hosts["web01:22"]);
        Assert.Single(r.Hosts);
        Assert.Equal(1, r.HashedMatched);

        var unknown = KnownHostsImporter.Parse(text, [("other", 22)]);
        Assert.Empty(unknown.Hosts);
        Assert.Equal(1, unknown.Skipped);
    }

    [Fact]
    public void Patterns_markers_and_broken_lines_are_skipped()
    {
        var text = $"""
            *.lan ssh-ed25519 {Ed25519}
            @cert-authority *.corp ssh-ed25519 {Ed25519}
            @revoked bad.lan ssh-ed25519 {Ed25519}
            broken.lan ssh-ed25519
            bad.lan ssh-ed25519 ###
            """;
        var r = KnownHostsImporter.Parse(text, []);
        Assert.Empty(r.Hosts);
        Assert.Equal(5, r.Skipped);
    }

    [Fact]
    public void Import_adds_new_hosts_extends_confirmed_ones_and_never_overwrites_a_different_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "msv-kh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var vault = new VaultStore(Path.Combine(dir, "vault.msv"));
            vault.Create("known-hosts-test-1");
            vault.CheckHostKey("confirmed.lan", 22, Ed25519Fp);       // known with the same key the file has
            vault.CheckHostKey("changed.lan", 22, "SHA256:something"); // known with another key

            var parsed = KnownHostsImporter.Parse($"""
                new.lan ssh-ed25519 {Ed25519}
                new.lan ecdsa-sha2-nistp256 {Ecdsa}
                confirmed.lan ecdsa-sha2-nistp256 {Ecdsa}
                confirmed.lan ssh-ed25519 {Ed25519}
                changed.lan ssh-ed25519 {Ed25519}
                """, []);
            var (added, known, conflicts) = vault.ImportKnownHosts(parsed.Hosts);
            Assert.Equal((1, 1, 1), (added, known, conflicts));

            // the server may show either of its keys
            Assert.Equal(HostKeyTrust.Trusted, vault.CheckHostKey("new.lan", 22, Ed25519Fp));
            Assert.Equal(HostKeyTrust.Trusted, vault.CheckHostKey("new.lan", 22, EcdsaFp));
            Assert.Equal(HostKeyTrust.Trusted, vault.CheckHostKey("confirmed.lan", 22, EcdsaFp));
            Assert.Equal(HostKeyTrust.Mismatch, vault.CheckHostKey("changed.lan", 22, Ed25519Fp));
            Assert.Equal(HostKeyTrust.Mismatch, vault.CheckHostKey("new.lan", 22, "SHA256:attacker"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
