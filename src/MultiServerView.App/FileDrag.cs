using System.Runtime.InteropServices;
using MultiServerView.Host;

namespace MultiServerView.App;

public sealed partial class MainForm
{
    /// <summary>
    /// Runs a drag of Windows with server files (see <see cref="LazyFileDrop"/>). Called while the mouse button is still down
    /// from the drag start in the page; if it was released already, nothing happens.
    /// </summary>
    private Task<FileDragResult> StartFileDrag(Func<IReadOnlyList<string>> materialize)
    {
        var tcs = new TaskCompletionSource<FileDragResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            try
            {
                if ((MouseButtons & MouseButtons.Left) == 0)
                {
                    tcs.SetResult(new FileDragResult(false, null));
                    return;
                }
                var data = new LazyFileDrop(this, materialize);
                var cancelled = false;
                void OnQuery(object? sender, QueryContinueDragEventArgs e)
                {
                    if (e.EscapePressed) cancelled = true;
                }
                QueryContinueDrag += OnQuery;
                try
                {
                    DoDragDrop(data, DragDropEffects.Copy);
                }
                finally
                {
                    QueryContinueDrag -= OnQuery;
                }
                // Released over this window: the page does the transfer (to the other pane, into a folder)
                if (!data.Delivered && data.Error == null && !cancelled && LazyFileDrop.IsOver(this))
                {
                    var point = _web.PointToClient(Cursor.Position);
                    var scale = DeviceDpi / 96.0 * _web.ZoomFactor;
                    tcs.SetResult(new FileDragResult(false, null, true, point.X / scale, point.Y / scale));
                    return;
                }
                tcs.SetResult(new FileDragResult(data.Delivered, data.Error));
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(new FileDragResult(false, ex.Message));
            }
        });
        return tcs.Task;
    }
}

/// <summary>
/// Offers "files" without having them yet: only when a program outside this window asks for them (Explorer, the desktop, a
/// mail program) are they downloaded into a temporary folder and handed over. Over this window itself (the other pane) the
/// page handles the drop as a normal transfer, so nothing is downloaded.
/// </summary>
internal sealed class LazyFileDrop : DataObject
{
    private readonly Form _owner;
    private readonly Func<IReadOnlyList<string>> _materialize;
    private string[]? _files;

    public LazyFileDrop(Form owner, Func<IReadOnlyList<string>> materialize)
    {
        _owner = owner;
        _materialize = materialize;
        // announce the format only; the content is produced in GetData
        SetData(DataFormats.FileDrop, false, Array.Empty<string>());
    }

    public bool Delivered => _files is { Length: > 0 };
    public string? Error { get; private set; }

    public override object? GetData(string format, bool autoConvert)
    {
        if (format != DataFormats.FileDrop) return base.GetData(format, autoConvert);
        if (_files != null) return _files;
        if (IsOver(_owner)) return Array.Empty<string>();
        Cursor.Current = Cursors.WaitCursor;
        try
        {
            _files = _materialize().ToArray();
        }
        catch (Exception ex)
        {
            Error = (ex as AggregateException)?.InnerException?.Message ?? ex.Message;
            _files = Array.Empty<string>();
        }
        return _files;
    }

    /// <summary>true = the mouse is over this window (and not over a window on top of it).</summary>
    public static bool IsOver(Form form)
    {
        var hwnd = WindowFromPoint(Cursor.Position);
        return hwnd != IntPtr.Zero && GetAncestor(hwnd, GaRoot) == form.Handle;
    }

    private const uint GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
