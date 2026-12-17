using System.Runtime.InteropServices;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class ClipboardService : IClipboardService
{
    /// <summary>What <c>ReturnAfterPaste</c> reports when someone else wrote the clipboard between the sessions.</summary>
    internal const string ChangedDuringPaste = "the clipboard changed during the paste; left as is";

    /// <summary>Review F8: text formats whose CF_UNICODETEXT cannot be read; nothing could be put back.</summary>
    internal const string TextUnreadable = "clipboard text could not be read; typed instead of pasting";

    /// <summary>
    /// Review N2: text carrying history, cloud or monitor markers that are not exactly ours (a
    /// password manager's secret). Borrowing it would put it back with our markers, or none.
    /// </summary>
    internal const string ProtectedContent = "clipboard holds protected content; typed instead of pasting";

    /// <summary>
    /// Review F1: how far the sequence number may move after the lease's read with nobody else
    /// writing. It is the number of formats Windows synthesizes at our <c>CloseClipboard</c>:
    /// CF_LOCALE, CF_TEXT and CF_OEMTEXT, +1 each (measured), because we set only CF_UNICODETEXT.
    /// Setting any of those three ourselves would change this number.
    /// </summary>
    internal const uint SynthesizedAtClose = 3;

    private const uint CF_TEXT = 1;
    private const uint CF_OEMTEXT = 7;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_LOCALE = 16;

    private readonly IClipboardNative _native;
    private readonly int _openAttempts;
    private readonly TimeSpan _openRetryDelay;

    public ClipboardService() : this(new Win32ClipboardNative())
    {
    }

    /// <summary>
    /// P4 (WMCP-04) test seam: the two paste sessions over <paramref name="native"/> instead of the
    /// Win32 clipboard. <paramref name="openAttempts"/> and <paramref name="openRetryDelay"/> bound
    /// the retry when another application holds the clipboard open.
    /// </summary>
    internal ClipboardService(IClipboardNative native, int openAttempts = 10, TimeSpan? openRetryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentOutOfRangeException.ThrowIfLessThan(openAttempts, 1);
        _native = native;
        _openAttempts = openAttempts;
        _openRetryDelay = openRetryDelay ?? TimeSpan.FromMilliseconds(50);
    }

    public Task<string?> GetTextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return TextCopy.ClipboardService.GetTextAsync();
    }

    public Task SetTextAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return TextCopy.ClipboardService.SetTextAsync(text);
    }

    public uint SequenceNumber() => _native.SequenceNumber();

    public bool HoldsOnlyText()
    {
        OpenOrThrow();
        bool answer;
        try
        {
            answer = OnlyText(_native.Formats());
        }
        catch
        {
            CloseQuietly();
            throw;
        }
        // Review F8: the formats were read; a failing close does not change the answer, and a raw
        // Win32 fault from it would reach the caller masked.
        CloseQuietly();
        return answer;
    }

    public bool IsEmpty() => _native.CountFormats() == 0;

    public ClipboardLease? BorrowForPaste(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        OpenOrThrow();
        try
        {
            var formats = _native.Formats();
            if (!OnlyText(formats)) return null;   // an image, a file list, HTML: text cannot put it back

            bool wasEmpty = formats.Count == 0;
            string? previous = null;
            if (!wasEmpty)
            {
                // Review N2: someone else's protection markers are not ours to rewrite.
                if (!MarkersAreOursOrAbsent(formats)) throw new ClipboardTextNotSavedException(ProtectedContent);
                // Review F8: text we cannot read is not borrowed: nothing could be put back. The
                // decline's message is the note the caller reports. (Review N3: text is read up to
                // its first NUL, where every reader ends it, so that is what is put back.)
                previous = _native.GetText() ?? throw new ClipboardTextNotSavedException(TextUnreadable);
            }

            _native.Empty();
            try
            {
                _native.SetText(text);
                _native.SetExclusionFormats();   // review F6: our text stays out of history and the cloud clipboard
            }
            catch
            {
                // EmptyClipboard already ran: put back what was there (the user's text, or nothing)
                // before the session closes, so a failed write does not lose it or leave half of ours.
                // Best effort; the write's own failure is what is reported.
                try
                {
                    _native.Empty();
                    if (previous is not null)
                    {
                        _native.SetText(previous);
                        _native.SetExclusionFormats();
                    }
                }
                catch (Exception) { /* the original failure wins */ }
                throw;
            }

            // Under the same open as the last write: nobody can write between them, so this number
            // is ours; only what our close synthesizes follows it.
            return new ClipboardLease(_native.SequenceNumber(), wasEmpty, previous) { Ours = text };
        }
        finally
        {
            // Review F8: a close that fails after the set must not lose the lease (our text IS on the
            // clipboard, and a throw would make the caller type it a second time); on every other
            // path the outcome is already decided and the close's failure adds nothing.
            CloseQuietly();
        }
    }

    public ClipboardReturn ReturnAfterPaste(ClipboardLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        bool opened;
        try
        {
            opened = TryOpenWithRetry();
        }
        catch (Exception ex)
        {
            return new ClipboardReturn(false, $"the clipboard could not be opened to put the previous content back: {ex.Message}");
        }
        if (!opened)
            return new ClipboardReturn(false,
                $"another application held the clipboard open ({_openAttempts} attempts), so the previous content was not put back; the pasted text is still on it");

        try
        {
            // The compare and the restore share this open: nothing can land between them. Review F1:
            // unchanged = only our close's synthesis moved the number AND our text is still there.
            if (unchecked(_native.SequenceNumber() - lease.Sequence) > SynthesizedAtClose
                || !string.Equals(_native.GetText(), lease.Ours, StringComparison.Ordinal))
                return new ClipboardReturn(false, ChangedDuringPaste);

            if (!lease.WasEmpty && lease.Previous is null)
                return new ClipboardReturn(false, "there was no previous text to put back; the pasted text is still on the clipboard");
            _native.Empty();
            if (lease.Previous is not null)
            {
                _native.SetText(lease.Previous);
                _native.SetExclusionFormats();   // review F6: the user's text is not added to history by our restore
            }
            return new ClipboardReturn(true);
        }
        catch (Exception ex)
        {
            return new ClipboardReturn(false, $"the previous clipboard content could not be put back: {ex.Message}");
        }
        finally
        {
            CloseQuietly();   // nothing more can be done; the result already says what happened
        }
    }

    /// <summary>
    /// Review N2: no exclusion marker at all, or exactly ours: all three, each a 4-byte zero DWORD
    /// (what <see cref="IClipboardNative.SetExclusionFormats"/> writes). Anything else (one or two
    /// of them, other data, other sizes) was written by someone protecting what they copied.
    /// </summary>
    private bool MarkersAreOursOrAbsent(IReadOnlyList<uint> formats)
    {
        var markers = _native.ExclusionFormats;
        int present = markers.Count(formats.Contains);
        if (present == 0) return true;
        if (present != markers.Count) return false;
        foreach (var marker in markers)
        {
            var data = _native.GetData(marker);
            if (data is not { Length: 4 } || data.Any(b => b != 0)) return false;
        }
        return true;
    }

    private void CloseQuietly()
    {
        try { _native.Close(); }
        catch (Exception) { /* see the callers: the outcome is already decided */ }
    }

    /// <summary>
    /// Empty, or only <c>CF_TEXT</c>, <c>CF_UNICODETEXT</c>, <c>CF_OEMTEXT</c> and <c>CF_LOCALE</c>
    /// (what Windows synthesizes alongside text) plus the history and cloud exclusion markers
    /// (review F6: they mark content, they are not content): what a text save and restore puts back.
    /// </summary>
    private bool OnlyText(IReadOnlyList<uint> formats)
    {
        var markers = _native.ExclusionFormats;
        foreach (var format in formats)
        {
            if (format is CF_TEXT or CF_UNICODETEXT or CF_OEMTEXT or CF_LOCALE) continue;
            if (markers.Contains(format)) continue;
            return false;
        }
        return true;
    }

    private void OpenOrThrow()
    {
        if (!TryOpenWithRetry())
            throw new IOException($"The clipboard is held open by another application ({_openAttempts} attempts to open it failed).");
    }

    /// <summary>Another application holding the clipboard open is common and brief: retry, as TextCopy does.</summary>
    private bool TryOpenWithRetry()
    {
        for (int attempt = 1; attempt <= _openAttempts; attempt++)
        {
            if (_native.TryOpen()) return true;
            if (attempt < _openAttempts && _openRetryDelay > TimeSpan.Zero) Thread.Sleep(_openRetryDelay);
        }
        return false;
    }
}

/// <summary>
/// P4 (WMCP-04): <see cref="IClipboardNative"/> over user32 and kernel32. Every call but
/// <see cref="SequenceNumber"/> and <see cref="CountFormats"/> runs inside a session this process
/// opened; a failing Win32 call throws an <see cref="IOException"/> naming the call and its Win32 error.
/// </summary>
/// <remarks>
/// Opened with no owner window, as TextCopy does: the paste needs no delayed rendering or
/// clipboard-viewer messages, only the open/empty/set/close sequence.
/// </remarks>
internal sealed class Win32ClipboardNative : IClipboardNative
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    private const string ExcludeFromMonitor = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistory = "CanIncludeInClipboardHistory";
    private const string CanUploadToCloud = "CanUploadToCloudClipboard";

    private readonly Func<string, uint> _registerFormat;
    private readonly object _registerGate = new();
    private uint[]? _registered;

    public Win32ClipboardNative() : this(RegisterClipboardFormatW)
    {
    }

    /// <summary>Review N6 test seam: <c>RegisterClipboardFormat</c> replaced, so a failed registration can be exercised.</summary>
    internal Win32ClipboardNative(Func<string, uint> registerFormat)
    {
        ArgumentNullException.ThrowIfNull(registerFormat);
        _registerFormat = registerFormat;
    }

    /// <summary>
    /// Registered on first use; review N6: only a success is kept, so a registration that failed
    /// once is tried again on the next use instead of failing every paste for the life of the process.
    /// </summary>
    public IReadOnlyCollection<uint> ExclusionFormats
    {
        get
        {
            lock (_registerGate)
            {
                return _registered ??= [Register(ExcludeFromMonitor), Register(CanIncludeInHistory), Register(CanUploadToCloud)];
            }
        }
    }

    private uint Register(string name)
    {
        uint id = _registerFormat(name);
        return id != 0 ? id : throw Failed($"RegisterClipboardFormat failed for {name}");
    }

    /// <summary>
    /// Review F6: the three markers, each a zeroed DWORD (the content of ExcludeClipboardContentFromMonitorProcessing
    /// is not read, only its presence; the other two read 0 as "no").
    /// </summary>
    public void SetExclusionFormats()
    {
        foreach (var format in ExclusionFormats)
            SetData(format, new byte[sizeof(uint)]);
    }

    /// <summary>A Win32 clipboard call that failed, with its error; caught by <see cref="ClipboardService"/>, which reports it.</summary>
    private static IOException Failed(string what, int? error = null)
    {
        int code = error ?? Marshal.GetLastPInvokeError();
        return new IOException($"{what} (Win32 error {code}: {Marshal.GetPInvokeErrorMessage(code)}).");
    }

    public bool TryOpen() => OpenClipboard(IntPtr.Zero);

    public void Close()
    {
        if (!CloseClipboard()) throw Failed("CloseClipboard failed");
    }

    public uint SequenceNumber() => GetClipboardSequenceNumber();

    public int CountFormats() => CountClipboardFormats();

    public IReadOnlyList<uint> Formats()
    {
        var formats = new List<uint>();
        uint format = 0;
        while ((format = EnumClipboardFormats(format)) != 0)
            formats.Add(format);
        int error = Marshal.GetLastPInvokeError();
        if (error != 0) throw Failed("EnumClipboardFormats failed", error);
        return formats;
    }

    public string? GetText()
    {
        IntPtr handle = GetClipboardData(CF_UNICODETEXT);
        if (handle == IntPtr.Zero) return null;
        IntPtr data = GlobalLock(handle);
        if (data == IntPtr.Zero) throw Failed("GlobalLock failed on the clipboard text");
        try
        {
            // Review N3: up to the first NUL, where every reader of CF_UNICODETEXT ends it, and
            // never past the block (GlobalSize), so a block with no terminator is not overread.
            int chars = checked((int)((ulong)GlobalSize(handle) / sizeof(char)));
            string text = Marshal.PtrToStringUni(data, chars);
            int end = text.IndexOf('\0', StringComparison.Ordinal);
            return end < 0 ? text : text[..end];
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    public byte[]? GetData(uint format)
    {
        IntPtr handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        IntPtr data = GlobalLock(handle);
        if (data == IntPtr.Zero)
        {
            // A zero-byte block cannot be locked: it is present with no data.
            return GlobalSize(handle) == 0 ? [] : throw Failed($"GlobalLock failed on clipboard format {format}");
        }
        try
        {
            var bytes = new byte[checked((int)GlobalSize(handle))];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    public void Empty()
    {
        if (!EmptyClipboard()) throw Failed("EmptyClipboard failed");
    }

    public void SetText(string text)
    {
        var bytes = new byte[(text.Length + 1) * sizeof(char)];   // the terminator is the zeroed tail
        System.Text.Encoding.Unicode.GetBytes(text, 0, text.Length, bytes, 0);
        SetData(CF_UNICODETEXT, bytes);
    }

    private static void SetData(uint format, byte[] bytes)
    {
        IntPtr memory = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
        if (memory == IntPtr.Zero) throw Failed("GlobalAlloc failed for the clipboard data");
        try
        {
            IntPtr target = GlobalLock(memory);
            if (target == IntPtr.Zero) throw Failed("GlobalLock failed for the clipboard data");
            try
            {
                Marshal.Copy(bytes, 0, target, bytes.Length);
            }
            finally
            {
                GlobalUnlock(memory);
            }

            if (SetClipboardData(format, memory) == IntPtr.Zero)
                throw Failed($"SetClipboardData failed for format {format}");
            memory = IntPtr.Zero;   // the clipboard owns it now
        }
        finally
        {
            if (memory != IntPtr.Zero) GlobalFree(memory);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int CountClipboardFormats();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);
}

/// <summary>
/// Review F8: <see cref="ClipboardService.BorrowForPaste"/> declined text it could not put back
/// exactly. The message is the note the paste reports, verbatim.
/// </summary>
internal sealed class ClipboardTextNotSavedException(string note) : IOException(note);
