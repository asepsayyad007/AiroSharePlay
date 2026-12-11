using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AiroSharePlay.App;

/// <summary>
/// Zero-polling Windows clipboard change monitor using WM_CLIPBOARDUPDATE on a
/// hidden message-only NativeWindow (fires on text, images, files &amp; links).
/// </summary>
sealed class ClipWatch : NativeWindow
{
    const int WmClipboardUpdate = 0x031D;
    static readonly IntPtr HwndMessage = new(-3);

    readonly Action<uint> _changed;

    public ClipWatch(Action<uint> changed)
    {
        _changed = changed;
        CreateHandle(new CreateParams { Parent = HwndMessage });
        AddClipboardFormatListener(Handle);
    }

    public static uint SequenceNumber() => GetClipboardSequenceNumber();

    public void Stop()
    {
        if (Handle == IntPtr.Zero) return;
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate)
            _changed(GetClipboardSequenceNumber());
        base.WndProc(ref m);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();
}
