using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using AiroSharePlay.Core;

namespace AiroSharePlay.App;

/// <summary>
/// Thread-safe STA helpers for reading and writing text, links, RTF, images, and
/// files on the Windows clipboard with retry handling for transient clipboard locks.
/// </summary>
static class PcClipboard
{
    public sealed record CapturedPcClipboard(string Kind, string Text, string? Rtf, string? FileName, string ContentType, byte[] Data);

    static bool TryClipboardOp(Func<bool> op)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                return op();
            }
            catch (COMException)
            {
                Thread.Sleep(25);
            }
            catch (ExternalException)
            {
                Thread.Sleep(25);
            }
        }
        return false;
    }

    public static bool IsConcealed()
    {
        try
        {
            if (Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing"))
                return true;
            if (Clipboard.ContainsData("CanIncludeInClipboardHistory") &&
                Clipboard.GetData("CanIncludeInClipboardHistory") is MemoryStream ms &&
                ms.Length >= 4)
            {
                Span<byte> buf = stackalloc byte[4];
                ms.Position = 0;
                if (ms.Read(buf) == 4 && BitConverter.ToInt32(buf) == 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    public static CapturedPcClipboard? TryRead()
    {
        CapturedPcClipboard? result = null;
        TryClipboardOp(() =>
        {
            if (IsConcealed()) return true;

            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrEmpty(text))
                {
                    var rtf = Clipboard.ContainsText(TextDataFormat.Rtf)
                        ? Clipboard.GetText(TextDataFormat.Rtf)
                        : null;
                    var (kind, normalized) = ClipboardHistoryStore.ClassifyText(text, !string.IsNullOrWhiteSpace(rtf));
                    result = new CapturedPcClipboard(
                        kind,
                        normalized,
                        rtf,
                        null,
                        kind == "RichText" ? "text/rtf" : "text/plain; charset=utf-8",
                        System.Text.Encoding.UTF8.GetBytes(normalized));
                }
                return true;
            }

            if (Clipboard.ContainsImage())
            {
                var src = Clipboard.GetImage();
                if (src is not null)
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(src));
                    using var ms = new MemoryStream();
                    enc.Save(ms);
                    var bytes = ms.ToArray();
                    if (bytes.Length is > 0 and <= ClipboardServer.MaxPayloadBytes)
                    {
                        result = new CapturedPcClipboard("Image", "clipboard.png", null, "clipboard.png", "image/png", bytes);
                    }
                }
                return true;
            }

            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files is { Count: > 0 })
                {
                    var first = files[0];
                    if (!string.IsNullOrWhiteSpace(first) && File.Exists(first))
                    {
                        var fi = new FileInfo(first);
                        if (fi.Length is > 0 and <= ClipboardServer.MaxPayloadBytes)
                        {
                            var bytes = File.ReadAllBytes(first);
                            var (_, mime, _) = ClipboardHistoryStore.SniffPayload(bytes, null, fi.Name);
                            var kind = mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "Image" : "File";
                            result = new CapturedPcClipboard(kind, fi.Name, null, fi.Name, mime, bytes);
                        }
                    }
                }
                return true;
            }
            return true;
        });
        return result;
    }

    public static bool TryWriteText(string text, string? rtf = null)
    {
        return TryClipboardOp(() =>
        {
            if (!string.IsNullOrWhiteSpace(rtf))
            {
                var obj = new DataObject();
                obj.SetData(DataFormats.UnicodeText, text ?? "");
                obj.SetData(DataFormats.Rtf, rtf);
                Clipboard.SetDataObject(obj, copy: true);
            }
            else
            {
                Clipboard.SetDataObject(text ?? "", copy: true);
            }
            return true;
        });
    }

    public static bool TryWriteImageOrFile(byte[] data, string savedPath, bool isImage)
    {
        return TryClipboardOp(() =>
        {
            if (isImage)
            {
                try
                {
                    using var ms = new MemoryStream(data, writable: false);
                    var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count > 0)
                    {
                        var bmp = decoder.Frames[0];
                        bmp.Freeze();
                        Clipboard.SetImage(bmp);
                        return true;
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath))
            {
                var list = new StringCollection { savedPath };
                Clipboard.SetFileDropList(list);
                return true;
            }
            return false;
        });
    }
}
