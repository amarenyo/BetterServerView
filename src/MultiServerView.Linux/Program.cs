using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MultiServerView.Core;
using MultiServerView.Host;
using Photino.NET;

namespace MultiServerView.Linux;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest")
        {
            var testDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "msv-selftest");
            Environment.Exit(SelfTest.RunAsync(testDir).GetAwaiter().GetResult());
        }

#if DEBUG
        if (args.Length >= 3 && args[0] == "--testbridge")
            Environment.Exit(TestBridge.Run(int.Parse(args[1]), args[2]));

        if (args.Length >= 7 && args[0] == "--seed-rdp")
        {
            // test helper: --seed-rdp <dataDir> <vaultPassword> <host> <port> <user> <password>
            Environment.Exit(SelfTest.SeedRdpAsync(args[1], args[2], args[3], int.Parse(args[4]), args[5], args.Length > 6 ? args[6] : "").GetAwaiter().GetResult());
        }
#endif

        // MSV_DATA_DIR: own data folder (for tests); otherwise ~/.config/MultiServerView
        var dataDir = Environment.GetEnvironmentVariable("MSV_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiServerView");
        EnsurePrivateDirectory(dataDir);

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!File.Exists(Path.Combine(wwwroot, "index.html")))
        {
            Console.Error.WriteLine("The user interface was not found next to the program (wwwroot). Please reinstall.");
            Environment.Exit(1);
        }

        Uri? devUrl = null;
#if DEBUG
        var rawDev = Environment.GetEnvironmentVariable("MSV_DEV_URL");
        if (!string.IsNullOrWhiteSpace(rawDev)
            && Uri.TryCreate(rawDev.Trim(), UriKind.Absolute, out var parsedDev)
            && parsedDev.Scheme is "http" or "https"
            && parsedDev.IsLoopback)
            devUrl = parsedDev;
#endif
        var ipcToken = devUrl == null ? Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant() : null;

        // The UI is served from a local web server that only listens on 127.0.0.1 (module scripts do not load from file://).
        using var files = new StaticFileServer(wwwroot, ipcToken);
        var url = devUrl?.AbsoluteUri ?? files.Url;

        PhotinoWindow? window = null;
        var maximized = false;
        void OnUi(Action action)
        {
            try { window?.Invoke(action); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { /* window is closing */ }
        }

        Task<string?> Pick(Func<PhotinoWindow, string?> dialog)
        {
            var tcs = new TaskCompletionSource<string?>();
            OnUi(() =>
            {
                try { tcs.SetResult(dialog(window!)); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        var platform = new LinuxPlatform(
            dataDir,
            suggested => Pick(w => w.ShowSaveFile("Save vault backup", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), suggested))),
            title => Pick(w => w.ShowOpenFolder(title, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))?.FirstOrDefault()),
            command =>
            {
                switch (command)
                {
                    case "minimize": OnUi(() => window!.SetMinimized(true)); break;
                    case "maximize": maximized = !maximized; OnUi(() => window!.SetMaximized(maximized)); break;
                    case "close": OnUi(() => window!.Close()); break;
                }
                return maximized;
            });

        Bridge? bridge = null;
        void Emit(object payload)
        {
            var json = JsonSerializer.Serialize(payload, Json.Options);
            OnUi(() => window!.SendWebMessage(json));
        }

        bridge = HostBootstrap.Create(dataDir, platform, Emit, _ => new NoEmbeddedRdp());

        window = new PhotinoWindow()
            .SetLogVerbosity(0) // Photino would print every message, including host passwords, to the console
            .SetTitle("MultiServerView")
            .SetUseOsDefaultSize(false)
            .SetSize(1360, 860)
            .SetMinSize(960, 600)
            .Center()
            .SetContextMenuEnabled(false)
            .SetDevToolsEnabled(devUrl != null)
            .RegisterWebMessageReceivedHandler((sender, message) =>
            {
                if (!VerifyIpcToken(message, ipcToken)) return;
                // everything except receiving the message runs in the background (PBKDF2, SSH connect, HTTP, ...)
                _ = Task.Run(async () =>
                {
                    var reply = await bridge!.HandleAsync(message);
                    OnUi(() => window!.SendWebMessage(reply));
                });
            })
            .Load(new Uri(url));

        window.WaitForClose();
        bridge.Dispose();
        Environment.Exit(0); // do not wait for background connections
    }

    private static bool VerifyIpcToken(string message, string? expectedToken)
    {
        if (string.IsNullOrEmpty(expectedToken)) return true; // DEBUG MSV_DEV_URL mode only
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("ipcToken", out var prop) || prop.ValueKind != JsonValueKind.String) return false;
            var given = prop.GetString() ?? "";
            return given.Length == expectedToken.Length
                   && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(expectedToken));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (IOException) { /* best effort on non-POSIX filesystems */ }
    }
}
