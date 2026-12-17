using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FluentAssertions;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// Review F1 (P4): the REAL <see cref="Win32ClipboardNative"/> borrow and return, end to end, without
/// touching the user's clipboard. A clipboard belongs to a window station, so the work runs in a
/// CHILD process that moves itself off WinSta0 (<c>CreateWindowStation(NULL)</c> +
/// <c>SetProcessWindowStation</c>: the logon session's non-interactive <c>Service-0x0-&lt;luid&gt;$</c>
/// station; a standard user may not create a named one), creates a uniquely named desktop there,
/// and does the clipboard work on a NEW thread bound to that desktop (a thread already connected to
/// a WinSta0 desktop keeps WinSta0's clipboard whatever the process station says). Before it opens
/// anything it checks the station is not WinSta0 and the thread is on its own desktop.
/// <para>
/// The service station can be shared with this logon's background processes, so text found there
/// is saved and put back exactly, an empty one is emptied again, and non-text content makes the
/// run inconclusive (skipped) with nothing changed.
/// </para>
/// <para>
/// The child is this test assembly's own executable (xunit.v3 builds the test project as an exe),
/// running only <see cref="Child_borrow_and_return_in_a_private_window_station"/>, which is
/// <c>Explicit</c>: a normal run never executes it in the test host, where it would be on the
/// interactive station. The parent never calls a clipboard API. The child writes what it saw, one
/// <c>key:value</c> per line, to the file named by <see cref="ResultVariable"/>.
/// </para>
/// </summary>
public sealed class ClipboardStationTests : IDisposable
{
    internal const string ResultVariable = "WMCP_CLIPSTATION_RESULT";

    private const string ChildMethod = "WindowsMcp.Tests.Services.ClipboardStationTests.Child_borrow_and_return_in_a_private_window_station";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wmcp-clipstation-" + Guid.NewGuid().ToString("N"));

    public ClipboardStationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task The_real_clipboard_borrow_and_return_restores_in_a_private_window_station()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "WindowsMcp.Tests.exe");
        File.Exists(exe).Should().BeTrue("xunit.v3 builds the test project as an executable at {0}", exe);
        string result = Path.Combine(_dir, "result.txt");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var arg in new[] { "-method", ChildMethod, "-explicit", "only", "-noLogo" }) start.ArgumentList.Add(arg);
        start.Environment[ResultVariable] = result;

        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { child.Kill(entireProcessTree: true); throw; }
        string output = await stdout + await stderr;

        File.Exists(result).Should().BeTrue("the child ran the explicit test and wrote its findings; child output:\n{0}", output);
        var seen = File.ReadAllLines(result)
            .Select(l => l.Split(':', 2))
            .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "");
        string all = string.Join("\n", File.ReadAllLines(result)) + "\n--- child output ---\n" + output;

        if (seen.TryGetValue("inconclusive", out var why))
            Assert.Skip($"The logon session's service window station could not be used safely: {why}");
        seen.Should().NotContainKey("error", all);
        seen["left-as-found"].Should().Be("True", "the child puts the service station's clipboard back as it found it: " + all);
        seen.Should().ContainKey("done", all);
        seen["station"].Should().NotBeNullOrEmpty().And.NotBeEquivalentTo("WinSta0", "the child left the interactive station before touching anything");
        seen["during"].Should().Be("OURS", "Ctrl+V would have found our text: " + all);
        seen["excluded"].Should().Be("True", "review F6: our text carries the history and cloud exclusion formats: " + all);
        seen["restored"].Should().Be("True", "review F1: with no external write the real return restores: " + all);
        seen["after"].Should().Be("PREV", all);
        seen["kept-restored"].Should().Be("False", "an external copy of the same text between the sessions is someone else's: " + all);
        seen["kept-after"].Should().Be("OURS", all);
        // Implementer decisions (P4 round 2), pinned on the real native:
        seen["markers"].Should().Be("4=0,4=0,4=0",
            "each exclusion marker is a zeroed DWORD (ExcludeClipboardContentFromMonitorProcessing too: its presence is what counts): " + all);
        // Review N3 (round 3): the text ends at its first NUL; borrowed, and that text put back.
        seen["nul-get"].Should().Be("A", "CF_UNICODETEXT ends at its first NUL: " + all);
        seen["nul-borrow"].Should().Be("borrowed", all);
        seen["nul-restored"].Should().Be("True", all);
        seen["nul-left"].Should().Be("A", all);
        seen["trail-get"].Should().Be("TRAIL", all);
        // Review N2 (round 3): our own markers are borrowable; someone else's are protected content.
        seen["own-reborrow"].Should().Be("borrowed", all);
        seen["own-restored"].Should().Be("True", all);
        seen["foreign-borrow"].Should().Be("clipboard holds protected content; typed instead of pasting", all);
        seen["foreign-untouched"].Should().Be("True", "a declined borrow writes nothing: " + all);
    }

    /// <summary>The child half. Explicit: only the parent above starts it, in its own process.</summary>
    [Fact(Explicit = true)]
    [Trait("Category", "Integration")]
    public void Child_borrow_and_return_in_a_private_window_station()
    {
        string? path = Environment.GetEnvironmentVariable(ResultVariable);
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException($"This test only runs as the child of {nameof(The_real_clipboard_borrow_and_return_restores_in_a_private_window_station)} ({ResultVariable} is not set).");

        var lines = new List<string>();
        try
        {
            Run(lines);
        }
        catch (Exception ex)
        {
            lines.Add($"error:{ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}");
        }
        File.WriteAllLines(path, lines);
    }

    private static void Run(List<string> lines)
    {
        string before = ObjectName(GetProcessWindowStation());
        // A NULL name gives the logon session's non-interactive Service-0x0-<luid>$ station (a standard
        // user may not create a NAMED station: access denied). It is not WinSta0, never the user's.
        IntPtr station = CreateWindowStationW(null, 0, WinstaAllAccess, IntPtr.Zero);
        if (station == IntPtr.Zero) { lines.Add($"error:CreateWindowStation failed ({Marshal.GetLastPInvokeError()})"); return; }
        if (!SetProcessWindowStation(station)) { lines.Add($"error:SetProcessWindowStation failed ({Marshal.GetLastPInvokeError()})"); return; }
        string now = ObjectName(GetProcessWindowStation());
        lines.Add($"station:{now}");
        if (now.Length == 0 || now.Equals("WinSta0", StringComparison.OrdinalIgnoreCase) || now.Equals(before, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"error:not isolated (before '{before}', now '{now}'); nothing was touched");
            return;
        }
        // The process station alone is not enough: a thread already connected to a WinSta0 desktop
        // keeps WinSta0's clipboard. So the work runs on a NEW thread put on a uniquely named desktop
        // created in the service station, and checks that before it touches anything.
        string desktopName = "wmcp-clipdesk-" + Guid.NewGuid().ToString("N");
        IntPtr desktop = CreateDesktopW(desktopName, null, IntPtr.Zero, 0, GenericAll, IntPtr.Zero);
        if (desktop == IntPtr.Zero) { lines.Add($"error:CreateDesktop failed ({Marshal.GetLastPInvokeError()})"); return; }
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                if (!SetThreadDesktop(desktop)) { lines.Add($"error:SetThreadDesktop failed ({Marshal.GetLastPInvokeError()})"); return; }
                string onDesktop = ObjectName(GetThreadDesktop(GetCurrentThreadId()));
                lines.Add($"desktop:{onDesktop}");
                if (!onDesktop.Equals(desktopName, StringComparison.Ordinal)) { lines.Add("error:the worker is not on the private desktop; nothing was touched"); return; }
                // The session's service station can be shared with background processes of this
                // logon. Text there is saved and put back exactly; anything else is not ours to risk.
                // Text, alone or with the three exclusion markers as zeroed DWORDs (what this product's
                // own restore leaves), is saved and put back exactly, markers included.
                string? found = null;
                string[] foundMarkers = [];
                if (CountClipboardFormats() != 0)
                {
                    var formats = Formats();
                    var markerIds = ExclusionNames.ToDictionary(n => RegisterClipboardFormatW(n), n => n);
                    if (formats is null || formats.Any(f => f is not (CfText or CfOemText or CfUnicodeText or CfLocale) && !markerIds.ContainsKey(f)))
                    {
                        lines.Add($"inconclusive:the service station's clipboard holds non-text content (formats {(formats is null ? "unreadable" : string.Join(",", formats))}); nothing was changed");
                        return;
                    }
                    foundMarkers = formats.Where(markerIds.ContainsKey).Select(f => markerIds[f]).ToArray();
                    if (foundMarkers.Length > 0 && Markers() is var data && data.Split(',').Any(m => m is not ("4=0" or "absent")))
                    {
                        lines.Add($"inconclusive:the service station's markers are not zeroed DWORDs ({data}); nothing was changed");
                        return;
                    }
                    found = ReadText();
                    if (found is null) { lines.Add("inconclusive:the service station's text could not be read; nothing was changed"); return; }
                }
                try
                {
                    Work(lines);
                }
                finally
                {
                    if (found is null) EmptyStation();
                    else SeedTextWithMarkers(found, foundMarkers);
                    bool same = found is null
                        ? CountClipboardFormats() == 0
                        : ReadText() == found && ExclusionNames.All(n => IsClipboardFormatAvailable(RegisterClipboardFormatW(n)) == foundMarkers.Contains(n));
                    lines.Add($"left-as-found:{same}");
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(60))) { lines.Add("error:the worker did not finish in 60 s"); return; }
        if (failure is not null) lines.Add($"error:{failure.GetType().Name}: {failure.Message.ReplaceLineEndings(" ")}");
    }

    private static void Work(List<string> lines)
    {
        var native = new Win32ClipboardNative();
        var service = new ClipboardService(native, openAttempts: 10, openRetryDelay: TimeSpan.FromMilliseconds(20));

        // 1. No external write: borrow, (the paste), return.
        SeedText("PREV");
        var lease = service.BorrowForPaste("OURS");
        lines.Add($"borrowed:{lease is not null}");
        if (lease is null) return;
        lines.Add($"during:{ReadText()}");
        lines.Add($"excluded:{ExclusionNames.All(n => IsClipboardFormatAvailable(RegisterClipboardFormatW(n)))}");
        lines.Add($"markers:{Markers()}");
        var returned = service.ReturnAfterPaste(lease);
        lines.Add($"restored:{returned.Restored}");
        lines.Add($"note:{returned.Note}");
        lines.Add($"after:{ReadText()}");

        // 2. Another application copies the same text as ours between the sessions: kept.
        SeedText("PREV");
        var second = service.BorrowForPaste("OURS");
        if (second is null) { lines.Add("error:second borrow declined"); return; }
        SeedText("OURS");
        var kept = service.ReturnAfterPaste(second);
        lines.Add($"kept-restored:{kept.Restored}");
        lines.Add($"kept-after:{ReadText()}");

        // 3. Review N3 (round 3): CF_UNICODETEXT ends at its first NUL; GetText returns the text up to
        //    it, and that text is borrowed and put back.
        SeedUnicode("A\0B\0\0\0");
        lines.Add($"nul-get:{Visible(ReadThrough(native))}");
        try
        {
            var nul = service.BorrowForPaste("OURS");
            lines.Add($"nul-borrow:{(nul is null ? "null" : "borrowed")}");
            if (nul is not null) lines.Add($"nul-restored:{service.ReturnAfterPaste(nul).Restored}");
        }
        catch (IOException ex)
        {
            lines.Add($"nul-borrow:{ex.Message}");
        }
        lines.Add($"nul-left:{Visible(ReadThrough(native))}");
        SeedUnicode("TRAIL\0\0\0\0\0");
        lines.Add($"trail-get:{Visible(ReadThrough(native))}");

        // 4. Review N2 (round 3): what our own restore leaves (text + our three zeroed markers) is
        //    borrowable again; text another application marked (Exclude alone, as a password manager
        //    sets it) is protected - declined, nothing written.
        SeedText("PREV");
        var own = service.BorrowForPaste("ONE");
        if (own is null) { lines.Add("error:own borrow declined"); return; }
        service.ReturnAfterPaste(own);
        var again = service.BorrowForPaste("TWO");
        lines.Add($"own-reborrow:{(again is null ? "null" : "borrowed")}");
        if (again is not null) lines.Add($"own-restored:{service.ReturnAfterPaste(again).Restored}");

        SeedTextWithMarker("s3cret", "ExcludeClipboardContentFromMonitorProcessing");
        uint before = GetClipboardSequenceNumber();
        try
        {
            var foreign = service.BorrowForPaste("OURS");
            lines.Add($"foreign-borrow:{(foreign is null ? "null" : "borrowed")}");
            if (foreign is not null) service.ReturnAfterPaste(foreign);
        }
        catch (IOException ex)
        {
            lines.Add($"foreign-borrow:{ex.Message}");
        }
        lines.Add($"foreign-untouched:{GetClipboardSequenceNumber() == before && ReadText() == "s3cret"}");

        lines.Add("done:");
    }

    private static readonly string[] ExclusionNames =
        ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    private const uint WinstaAllAccess = 0x37F;
    private const uint CfText = 1;
    private const uint CfOemText = 7;
    private const uint CfUnicodeText = 13;
    private const uint CfLocale = 16;
    private const uint GmemMoveable = 0x0002;

    /// <summary>What another application's copy does: open, empty, set CF_UNICODETEXT, close.</summary>
    private static void SeedText(string text)
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new IOException($"seed: OpenClipboard failed ({Marshal.GetLastPInvokeError()})");
        try
        {
            if (!EmptyClipboard()) throw new IOException($"seed: EmptyClipboard failed ({Marshal.GetLastPInvokeError()})");
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            IntPtr memory = GlobalAlloc(GmemMoveable, (nuint)bytes.Length);
            IntPtr target = GlobalLock(memory);
            Marshal.Copy(bytes, 0, target, bytes.Length);
            GlobalUnlock(memory);
            if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero) throw new IOException($"seed: SetClipboardData failed ({Marshal.GetLastPInvokeError()})");
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Another application's copy of text with one registered marker (a zeroed DWORD) on it.</summary>
    private static void SeedTextWithMarker(string text, string marker) => SeedTextWithMarkers(text, [marker]);

    /// <summary>Text, then each named registered marker as a zeroed DWORD.</summary>
    private static void SeedTextWithMarkers(string text, string[] markers)
    {
        SeedText(text);
        if (markers.Length == 0) return;
        if (!OpenClipboard(IntPtr.Zero)) throw new IOException($"seed: OpenClipboard failed ({Marshal.GetLastPInvokeError()})");
        try
        {
            foreach (var marker in markers)
            {
                IntPtr memory = GlobalAlloc(GmemMoveable | GmemZeroInit, 4);
                if (SetClipboardData(RegisterClipboardFormatW(marker), memory) == IntPtr.Zero)
                    throw new IOException($"seed: SetClipboardData({marker}) failed ({Marshal.GetLastPInvokeError()})");
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private const uint GmemZeroInit = 0x0040;

    /// <summary>The product's own read, under its own open: what a borrow would save.</summary>
    private static string? ReadThrough(Win32ClipboardNative native)
    {
        if (!native.TryOpen()) throw new IOException("read-through: OpenClipboard failed");
        try { return native.GetText(); }
        finally { native.Close(); }
    }

    private static string Visible(string? text) => text is null ? "<null>" : text.Replace("\0", "\\0", StringComparison.Ordinal);

    /// <summary>CF_UNICODETEXT with exactly these characters (no terminator added): embedded and extra trailing NULs.</summary>
    private static void SeedUnicode(string chars)
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new IOException($"seed: OpenClipboard failed ({Marshal.GetLastPInvokeError()})");
        try
        {
            if (!EmptyClipboard()) throw new IOException($"seed: EmptyClipboard failed ({Marshal.GetLastPInvokeError()})");
            byte[] bytes = Encoding.Unicode.GetBytes(chars);
            IntPtr memory = GlobalAlloc(GmemMoveable, (nuint)bytes.Length);
            IntPtr target = GlobalLock(memory);
            Marshal.Copy(bytes, 0, target, bytes.Length);
            GlobalUnlock(memory);
            if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero) throw new IOException($"seed: SetClipboardData failed ({Marshal.GetLastPInvokeError()})");
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Each exclusion marker as size=first-DWORD, in <see cref="ExclusionNames"/> order; "absent" when not on the clipboard.</summary>
    private static string Markers()
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new IOException($"markers: OpenClipboard failed ({Marshal.GetLastPInvokeError()})");
        try
        {
            return string.Join(",", ExclusionNames.Select(name =>
            {
                IntPtr handle = GetClipboardData(RegisterClipboardFormatW(name));
                if (handle == IntPtr.Zero) return "absent";
                ulong size = GlobalSize(handle);
                IntPtr data = GlobalLock(handle);
                try { return size >= 4 ? $"{size}={Marshal.ReadInt32(data)}" : $"{size}=short"; }
                finally { GlobalUnlock(handle); }
            }));
        }
        finally
        {
            CloseClipboard();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(IntPtr memory);

    private static string? ReadText()
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new IOException($"read: OpenClipboard failed ({Marshal.GetLastPInvokeError()})");
        try
        {
            IntPtr handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero) return null;
            IntPtr data = GlobalLock(handle);
            try { return Marshal.PtrToStringUni(data); }
            finally { GlobalUnlock(handle); }
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>The format ids on the (service-station) clipboard, read under a brief open; null if it cannot be opened.</summary>
    private static List<uint>? Formats()
    {
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var ids = new List<uint>();
            for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f)) ids.Add(f);
            return ids;
        }
        finally { CloseClipboard(); }
    }

    private static void EmptyStation()
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new IOException($"empty: OpenClipboard failed ({Marshal.GetLastPInvokeError()})");
        try { EmptyClipboard(); }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")]
    private static extern uint EnumClipboardFormats(uint format);

    private static string ObjectName(IntPtr station)
    {
        var name = new StringBuilder(256);
        return GetUserObjectInformationW(station, 2 /* UOI_NAME */, name, name.Capacity * 2, out _) ? name.ToString() : "";
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowStationW(string? name, uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWindowStation(IntPtr station);

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(IntPtr handle, int index, StringBuilder? info, int length, out int needed);

    [DllImport("user32.dll")]
    private static extern int CountClipboardFormats();

    private const uint GenericAll = 0x10000000;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDesktopW(string name, string? device, IntPtr mode, uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);
}
