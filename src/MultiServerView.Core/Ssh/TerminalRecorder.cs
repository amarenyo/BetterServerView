using System.Text;

namespace MultiServerView.Core.Ssh;

/// <summary>
/// Writes what a terminal session shows into a plain text file: colours, cursor movements and other control sequences
/// are left out, so the file can be read with any editor. Only the output is recorded (a typed password is not shown by
/// the server, so it is not in the file either). Thread-safe; sequences and UTF-8 characters that are split between two
/// chunks are handled.
/// </summary>
public sealed class TerminalRecorder : IDisposable
{
    private enum State { Text, Esc, Csi, Osc, OscEsc, Charset }

    private readonly object _gate = new();
    private readonly StreamWriter _writer;
    private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
    private readonly StringBuilder _line = new();
    private State _state;
    private bool _disposed;

    public string FilePath { get; }

    private TerminalRecorder(string path, StreamWriter writer)
    {
        FilePath = path;
        _writer = writer;
    }

    /// <summary>Default folder: Documents/MultiServerView/Recordings.</summary>
    public static string DefaultFolder()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MultiServerView", "Recordings");

    /// <summary>Starts a new file "2026-12-04_17-30-05_web01.log" in <paramref name="folder"/> (empty = default folder).</summary>
    public static TerminalRecorder Start(string folder, string hostName, DateTime now)
    {
        var dir = string.IsNullOrWhiteSpace(folder) ? DefaultFolder() : folder;
        Directory.CreateDirectory(dir);
        var baseName = now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + SafeName(hostName);
        var path = Path.Combine(dir, baseName + ".log");
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{baseName}-{n}.log");

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
        // a recording can contain secrets that were printed: only the owner may read it
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var writer = new StreamWriter(new FileStream(path, options), new UTF8Encoding(false)) { AutoFlush = false, NewLine = "\n" };
        writer.WriteLine($"# MultiServerView session recording: {hostName}, started {now:yyyy-MM-dd HH:mm:ss}");
        writer.WriteLine();
        writer.Flush();
        return new TerminalRecorder(path, writer);
    }

    /// <summary>File names stay readable, but never contain path separators or characters Windows refuses.</summary>
    public static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        var s = sb.ToString().Trim('.', '_');
        if (s.Length > 60) s = s[..60];
        return s.Length == 0 ? "session" : s;
    }

    public void Write(byte[] data) => Write(data, 0, data.Length);

    public void Write(byte[] data, int offset, int count)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var chars = new char[_decoder.GetCharCount(data, offset, count)];
            var n = _decoder.GetChars(data, offset, count, chars, 0);
            for (var i = 0; i < n; i++) Feed(chars[i]);
            try { _writer.Flush(); }
            catch (IOException) { /* disk full etc.: the session must go on */ }
        }
    }

    /// <summary>For tests and for callers that already have text.</summary>
    public static string Clean(string raw)
    {
        var sb = new StringBuilder();
        var state = State.Text;
        var line = new StringBuilder();
        foreach (var c in raw) Step(c, ref state, line, sb);
        sb.Append(line);
        return sb.ToString();
    }

    private void Feed(char c)
    {
        var done = new StringBuilder();
        Step(c, ref _state, _line, done);
        if (done.Length > 0)
            try { _writer.Write(done.ToString()); }
            catch (IOException) { /* see above */ }
    }

    /// <summary>One character through the filter. Finished lines are appended to <paramref name="output"/>.</summary>
    private static void Step(char c, ref State state, StringBuilder line, StringBuilder output)
    {
        switch (state)
        {
            case State.Text:
                if (c == '\x1b') state = State.Esc;
                else if (c == '\n')
                {
                    output.Append(line.ToString().TrimEnd()).Append('\n');
                    line.Clear();
                }
                else if (c == '\b') { if (line.Length > 0) line.Length--; }
                else if (c == '\t' || c >= ' ') line.Append(c);
                // \r, bell and other control characters are dropped (a lone \r would only overwrite the line on screen)
                break;
            case State.Esc:
                state = c switch
                {
                    '[' => State.Csi,
                    ']' or 'P' or '_' or '^' or 'X' => State.Osc,
                    '(' or ')' or '*' or '+' or '#' or '%' => State.Charset,
                    _ => State.Text, // two-character sequence like ESC 7, ESC =, ESC M
                };
                break;
            case State.Csi:
                if (c >= '@' && c <= '~') state = State.Text; // final byte
                break;
            case State.Osc:
                if (c == '\x07') state = State.Text;
                else if (c == '\x1b') state = State.OscEsc;
                break;
            case State.OscEsc:
                state = c == '\\' ? State.Text : State.Osc;
                break;
            case State.Charset:
                state = State.Text;
                break;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_line.Length > 0) _writer.WriteLine(_line.ToString().TrimEnd());
                _writer.WriteLine();
                _writer.WriteLine($"# Recording ended {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                _writer.Dispose();
            }
            catch (IOException) { /* nothing more to do */ }
        }
    }
}
