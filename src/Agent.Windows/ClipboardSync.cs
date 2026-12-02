using System.Runtime.InteropServices;
using AvantRD.Agent.Core;

namespace AvantRD.Agent.Windows;

// The remote PC's clipboard (text and images). Must be created and used on the UI (STA) thread.
// - Changed: the user (or the technician through the viewer) copied something on this PC -> send it to the viewer.
// - Set: content from the technician's PC -> this PC's clipboard (not sent back).
// - FilesCopied / SetFiles: copied files (Explorer). The files themselves go over FileTransfer.
// Works in limited and full control mode (the helper runs in the user's session, so it shares the clipboard).
internal sealed class ClipboardSync : NativeWindow, IClipboardBridge
{
    private const int WmClipboardUpdate = 0x031D;
    private static readonly IntPtr MessageOnlyParent = new(-3); // HWND_MESSAGE

    private string? _lastHash; // content last received or sent - never echoed back

    public event Action<ClipboardItem>? Changed;
    public event Action<IReadOnlyList<string>>? FilesCopied;
    public event Action<string>? Log;

    public ClipboardSync()
    {
        CreateHandle(new CreateParams { Parent = MessageOnlyParent });
        if (!AddClipboardFormatListener(Handle))
            AgentLog.Write("Clipboard: listener failed (error " + Marshal.GetLastWin32Error() + ").");
    }

    public void Set(ClipboardItem item)
    {
        _lastHash = item.Hash;
        try
        {
            var data = new DataObject();
            if (item.Kind == ClipboardItem.Text)
            {
                data.SetData(DataFormats.UnicodeText, System.Text.Encoding.UTF8.GetString(item.Data));
            }
            else
            {
                using var stream = new MemoryStream(item.Data);
                using var image = Image.FromStream(stream);
                data.SetImage(image);
            }

            // copy = true: stays on the clipboard after this app closes. Retries if another app holds it.
            Clipboard.SetDataObject(data, true, 10, 100);
            Log?.Invoke($"Clipboard: received {Describe(item)} from the technician.");
        }
        catch (Exception ex)
        {
            Log?.Invoke("Clipboard: could not set it: " + ex.Message);
        }
    }

    // Files received from the technician -> clipboard, so right-click Paste copies them (not sent back).
    public void SetFiles(IReadOnlyList<string> paths)
    {
        _lastHash = FilesHash(paths);
        try
        {
            var list = new System.Collections.Specialized.StringCollection();
            list.AddRange([.. paths]);
            var data = new DataObject();
            data.SetFileDropList(list);
            Clipboard.SetDataObject(data, true, 10, 100);
        }
        catch (Exception ex)
        {
            Log?.Invoke("Clipboard: could not put the files on it: " + ex.Message);
        }
    }

    private static string FilesHash(IEnumerable<string> paths) =>
        new ClipboardItem("files", System.Text.Encoding.UTF8.GetBytes(string.Join("|", paths))).Hash;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate)
            OnClipboardUpdate();

        base.WndProc(ref m);
    }

    private bool _retryPending;

    private void OnClipboardUpdate(bool isRetry = false)
    {
        AgentLog.Write(isRetry ? "Clipboard: reading again." : "Clipboard: changed on this PC.");
        ClipboardItem? item = null;
        List<string>? files = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                item = Read(out files);
                break;
            }
            catch (ExternalException ex)
            {
                AgentLog.Write("Clipboard: busy (" + ex.Message + "), retrying.");
                Thread.Sleep(50); // another app still has the clipboard open
            }
            catch (Exception ex)
            {
                AgentLog.Write("Clipboard: read failed: " + ex.Message);
                return;
            }
        }

        if (files is { Count: > 0 })
        {
            var filesHash = FilesHash(files);
            AgentLog.Write($"Clipboard: {files.Count} file(s), same as last: {filesHash == _lastHash}.");
            if (filesHash != _lastHash)
            {
                _lastHash = filesHash;
                FilesCopied?.Invoke(files);
            }
            return;
        }

        if (item is null)
        {
            AgentLog.Write("Clipboard: no files, image or text in it. Formats: " + FormatList());

            // Some apps (Explorer) may add their formats a moment later: read once more.
            if (!isRetry && !_retryPending)
            {
                _retryPending = true;
                var timer = new System.Windows.Forms.Timer { Interval = 300 };
                timer.Tick += (_, _) =>
                {
                    timer.Dispose();
                    _retryPending = false;
                    OnClipboardUpdate(isRetry: true);
                };
                timer.Start();
            }
            return;
        }

        var hash = item.Hash;
        if (hash == _lastHash)
            return;
        _lastHash = hash;

        if (item.Data.Length > ClipboardMessages.MaxBytes)
        {
            Log?.Invoke($"Clipboard: {Describe(item)} is too big to send (max {ClipboardMessages.MaxBytes / 1024 / 1024} MB).");
            return;
        }

        Changed?.Invoke(item);
    }

    // 1. .NET's clipboard (OLE) - needed for Explorer files, works when running as the user (limited mode / relay).
    // 2. Plain Windows clipboard functions - fallback.
    // Order in each: files, then image (sent as PNG), then text.
    private ClipboardItem? Read(out List<string>? files)
    {
        try
        {
            var item = ReadOle(out files);
            if (item is not null || files is { Count: > 0 })
                return item;
        }
        catch (ExternalException)
        {
            throw; // busy - the caller retries
        }
        catch (Exception ex)
        {
            AgentLog.Write("Clipboard: OLE read failed: " + ex.Message);
        }

        return ReadWin32(out files);
    }

    private static ClipboardItem? ReadOle(out List<string>? files)
    {
        files = null;
        if (Clipboard.ContainsFileDropList())
        {
            files = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (files.Count > 0)
                return null;
        }

        if (Clipboard.ContainsImage())
        {
            using var image = Clipboard.GetImage();
            if (image is not null)
            {
                using var stream = new MemoryStream();
                image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                return new ClipboardItem(ClipboardItem.Image, stream.ToArray());
            }
        }

        if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
        {
            var text = Clipboard.GetText(TextDataFormat.UnicodeText);
            if (text.Length > 0)
                return new ClipboardItem(ClipboardItem.Text, System.Text.Encoding.UTF8.GetBytes(text));
        }

        return null;
    }

    private ClipboardItem? ReadWin32(out List<string>? files)
    {
        files = null;
        var hasFiles = IsClipboardFormatAvailable(CfHdrop);
        var hasImage = IsClipboardFormatAvailable(CfDib);
        var hasText = IsClipboardFormatAvailable(CfUnicodeText);
        if (!hasFiles && !hasImage && !hasText)
            return null;

        if (!OpenClipboard(Handle))
            throw new ExternalException("clipboard is open in another app", Marshal.GetLastWin32Error());

        try
        {
            if (hasFiles)
            {
                files = ReadFiles();
                if (files.Count > 0)
                    return null;
            }

            if (hasImage && ReadImageAsPng() is { } png)
                return new ClipboardItem(ClipboardItem.Image, png);

            if (hasText && ReadText() is { Length: > 0 } text)
                return new ClipboardItem(ClipboardItem.Text, System.Text.Encoding.UTF8.GetBytes(text));

            return null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    // Diagnostics: names of all formats on the clipboard now.
    private string FormatList()
    {
        if (!OpenClipboard(Handle))
            return "(clipboard busy)";

        try
        {
            var names = new List<string>();
            uint format = 0;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                var buffer = new char[128];
                var length = GetClipboardFormatName(format, buffer, buffer.Length);
                names.Add(length > 0 ? new string(buffer, 0, length) + "(" + format + ")" : format.ToString());
            }
            return names.Count == 0 ? "(none, error " + Marshal.GetLastWin32Error() + ")" : string.Join(", ", names);
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static List<string> ReadFiles()
    {
        var list = new List<string>();
        var drop = GetClipboardData(CfHdrop);
        if (drop == IntPtr.Zero)
            return list;

        var count = DragQueryFile(drop, 0xFFFFFFFF, null, 0);
        for (uint i = 0; i < count; i++)
        {
            var length = DragQueryFile(drop, i, null, 0);
            var buffer = new char[length + 1];
            DragQueryFile(drop, i, buffer, (uint)buffer.Length);
            list.Add(new string(buffer, 0, (int)length));
        }
        return list;
    }

    private static string? ReadText()
    {
        var handle = GetClipboardData(CfUnicodeText);
        if (handle == IntPtr.Zero)
            return null;

        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    // CF_DIB (Windows makes it from any copied picture) -> .bmp in memory -> PNG.
    private static byte[]? ReadImageAsPng()
    {
        var handle = GetClipboardData(CfDib);
        if (handle == IntPtr.Zero)
            return null;

        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero)
            return null;

        byte[] dib;
        try
        {
            dib = new byte[(int)GlobalSize(handle)];
            Marshal.Copy(pointer, dib, 0, dib.Length);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        if (dib.Length < 40)
            return null;

        // BITMAPINFOHEADER fields needed to find where the pixels start.
        var headerSize = BitConverter.ToInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        var colorsUsed = BitConverter.ToInt32(dib, 32);
        var colors = colorsUsed != 0 ? colorsUsed : bitCount <= 8 ? 1 << bitCount : 0;
        var masks = headerSize == 40 && compression == 3 ? 12 : 0; // BI_BITFIELDS
        var pixelOffset = 14 + headerSize + masks + colors * 4;

        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        dib.CopyTo(bmp, 14);

        using var input = new MemoryStream(bmp);
        using var image = Image.FromStream(input);
        using var output = new MemoryStream();
        image.Save(output, System.Drawing.Imaging.ImageFormat.Png);
        return output.ToArray();
    }

    public static string Describe(ClipboardItem item) =>
        (item.Kind == ClipboardItem.Image ? "an image" : "text") + $" ({Math.Max(1, item.Data.Length / 1024)} KB)";

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(Handle);
            DestroyHandle();
        }
    }

    private const uint CfDib = 8;
    private const uint CfUnicodeText = 13;
    private const uint CfHdrop = 15;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", EntryPoint = "GetClipboardFormatNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatName(uint format, [Out] char[] name, int maxCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr memory);

    [DllImport("shell32.dll", EntryPoint = "DragQueryFileW", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr drop, uint index, [Out] char[]? file, uint length);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
