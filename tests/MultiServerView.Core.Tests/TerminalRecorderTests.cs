using System.Text;
using MultiServerView.Core.Ssh;
using Xunit;

namespace MultiServerView.Core.Tests;

public class TerminalRecorderTests
{
    [Fact]
    public void Colours_cursor_moves_and_titles_are_left_out()
    {
        var raw = "\x1b]0;user@host: ~\x07\x1b[01;32muser@host\x1b[00m:\x1b[01;34m~\x1b[00m$ ls\r\n\x1b[?2004l\x1b[0mfile.txt\x1b[K\r\n";
        Assert.Equal("user@host:~$ ls\nfile.txt\n", TerminalRecorder.Clean(raw));
    }

    [Fact]
    public void Backspace_removes_the_character_and_carriage_returns_vanish()
    {
        Assert.Equal("abd\n", TerminalRecorder.Clean("abc\bd\r\n"));
        Assert.Equal("100%\n", TerminalRecorder.Clean("\r100%\n"));
    }

    [Fact]
    public void Sequences_and_characters_split_between_chunks_are_handled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "msv-rec-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path;
            using (var rec = TerminalRecorder.Start(dir, "web/01:prod", new DateTime(2026, 12, 4, 17, 30, 5)))
            {
                path = rec.FilePath;
                var bytes = Encoding.UTF8.GetBytes("Grüsse \x1b[1;31mrot\x1b[0m!\r\n");
                // byte by byte: the escape sequence and the two bytes of "ü" arrive in pieces
                foreach (var b in bytes) rec.Write(new[] { b });
            }
            Assert.Equal("2026-12-04_17-30-05_web_01_prod.log", Path.GetFileName(path));
            var text = File.ReadAllText(path);
            Assert.Contains("\nGrüsse rot!\n", text);
            Assert.Contains("# Recording ended", text);
            Assert.False(text.Contains('\u001b'));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_second_recording_in_the_same_second_gets_its_own_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "msv-rec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTime(2026, 12, 4, 17, 30, 5);
            using var a = TerminalRecorder.Start(dir, "h", now);
            using var b = TerminalRecorder.Start(dir, "h", now);
            Assert.NotEqual(a.FilePath, b.FilePath);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("../../etc/passwd", "etc_passwd")]
    [InlineData("  ", "session")]
    [InlineData("CON", "CON")]
    public void File_names_are_safe(string name, string expected)
        => Assert.Equal(expected, TerminalRecorder.SafeName(name));
}
