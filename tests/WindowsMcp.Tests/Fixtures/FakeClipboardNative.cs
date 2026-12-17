using WindowsMcp.Services;

namespace WindowsMcp.Tests.Fixtures;

/// <summary>
/// P4 (WMCP-04): an in-memory clipboard that behaves like the Win32 one where the paste's
/// correctness depends on it, so <see cref="ClipboardService"/>'s two open sessions can be proven
/// without touching the real clipboard. Its sequence-number arithmetic is the MEASURED Windows one
/// (review F1: the first version of this fake moved the number once per text write, which hid a
/// return compare that could never succeed on a real machine):
/// <list type="bullet">
/// <item><c>EmptyClipboard</c> adds 1; each <c>SetClipboardData</c> adds 1 (the three history and
/// cloud exclusion formats are three sets: +3);</item>
/// <item><c>CloseClipboard</c> synthesizes whichever of CF_LOCALE, CF_TEXT and CF_OEMTEXT is missing
/// when CF_UNICODETEXT was set in that session, +1 for each. Measured: a session that sets only
/// CF_UNICODETEXT reads 104 inside and 107 after the close;</item>
/// <item>reading (formats, data, the count, the number itself) never moves it;</item>
/// <item>another application's text copy is Empty + Set + Close: +5.</item>
/// </list>
/// Open sessions: while the server holds the clipboard open, another application's write is
/// refused, as <c>OpenClipboard</c> refuses it on Windows; <see cref="HeldByOther"/> makes the
/// server's own open fail the same way. Formats, data and writes work only inside an open session
/// (outside one the call throws, which is what a Win32 call that fails would surface as).
/// <para>
/// Every call is written to <see cref="Log"/>, tagged with the session it ran in (<c>@1</c>,
/// <c>@2</c> ...) or <c>@-</c> outside one, so a test can say which calls shared a session. The
/// log may be shared with a keyboard recorder to see the paste's Ctrl+V between the sessions.
/// </para>
/// <para>
/// Review F6: <see cref="ExclusionFormats"/> and <see cref="SetExclusionFormats"/> are public
/// members with exactly the shape the implementer adds to <c>IClipboardNative</c>, so this class
/// implements them implicitly once they are on the interface. Review N2 (round 3): the markers carry
/// DATA - ours are 4-byte zero DWORDs - read through <see cref="GetData"/>, the round-3 seam
/// (<c>byte[]? GetData(uint format)</c>), so a clipboard marked by someone else can be told apart.
/// </para>
/// <para>
/// Review N3 (round 3): CF_UNICODETEXT ends at its first NUL, as every reader of it sees it;
/// <see cref="GetText"/> returns the text up to the first NUL. <see cref="Text"/> is the raw data.
/// </para>
/// </summary>
internal sealed class FakeClipboardNative : IClipboardNative
{
    public const uint CF_TEXT = 1;
    public const uint CF_BITMAP = 2;
    public const uint CF_OEMTEXT = 7;
    public const uint CF_DIB = 8;
    public const uint CF_UNICODETEXT = 13;
    public const uint CF_HDROP = 15;
    public const uint CF_LOCALE = 16;
    public const uint HtmlFormat = 0xC0F1;   // a registered format, as "HTML Format" would be

    /// <summary>Registered "ExcludeClipboardContentFromMonitorProcessing" (empty data).</summary>
    public const uint ExcludeFromMonitor = 0xC2A0;

    /// <summary>Registered "CanIncludeInClipboardHistory" (DWORD 0).</summary>
    public const uint CanIncludeInHistory = 0xC2A1;

    /// <summary>Registered "CanUploadToCloudClipboard" (DWORD 0).</summary>
    public const uint CanUploadToCloud = 0xC2A2;

    private static readonly uint[] Synthesized = [CF_LOCALE, CF_TEXT, CF_OEMTEXT];

    private readonly object _gate = new();
    private readonly List<uint> _formats = [];
    private readonly Dictionary<uint, byte[]> _data = [];
    private string? _text;
    private int _session;            // the number of the session that is open now; 0 = closed
    private int _sessions;           // how many sessions the server has opened, ever
    private bool _unicodeSetInSession;

    public FakeClipboardNative(List<string>? log = null) => Log = log ?? [];

    /// <summary>Every call, tagged with its session; shared with the keyboard recorder when given.</summary>
    public List<string> Log { get; }

    /// <summary>Another application holds the clipboard open: the server's <see cref="TryOpen"/> fails.</summary>
    public bool HeldByOther { get; set; }

    /// <summary>Runs after the server's open was refused (<see cref="HeldByOther"/>), with the attempt count so far.</summary>
    public Action<int>? OnOpenRefused { get; set; }

    /// <summary>Runs right after the server opened a session (the session is open while it runs).</summary>
    public Action<int>? OnOpened { get; set; }

    /// <summary>Runs right after the server closed a session (the clipboard is free while it runs).</summary>
    public Action<int>? OnClosed { get; set; }

    /// <summary>When set, the server's <see cref="SetText"/> of this exact text throws it (after nothing was written).</summary>
    public Func<string, Exception?>? SetTextFault { get; set; }

    /// <summary>When it returns an exception, <see cref="SetExclusionFormats"/> throws it (logged <c>exclude-failed</c>) and sets nothing.</summary>
    public Func<Exception?>? ExclusionFault { get; set; }

    /// <summary>When it returns an exception, <see cref="Formats"/> throws it (EnumClipboardFormats failing).</summary>
    public Func<Exception?>? FormatsFault { get; set; }

    /// <summary>When set, the server's <see cref="TryOpen"/> throws it instead of opening (a Win32 failure, not a refusal).</summary>
    public Func<Exception?>? OpenFault { get; set; }

    /// <summary>When set (with the closing session's number), the server's <see cref="Close"/> closes the session and then throws it.</summary>
    public Func<Exception?>? CloseFault { get; set; }

    /// <summary>Like <see cref="CloseFault"/>, but per session: return an exception to throw after closing that session.</summary>
    public Func<int, Exception?>? CloseFaultIn { get; set; }

    public uint Sequence { get; private set; } = 100;

    public bool IsOpen { get { lock (_gate) return _session != 0; } }

    public int SessionsOpened { get { lock (_gate) return _sessions; } }

    public int OpenAttempts { get; private set; }

    public int Closes { get; private set; }

    /// <summary>Writes the server made: <see cref="Empty"/>, <see cref="SetText"/> and <see cref="SetExclusionFormats"/> calls.</summary>
    public int ServerWrites { get; private set; }

    /// <summary>Another application's writes that were refused because the server held the clipboard open.</summary>
    public int RefusedExternalWrites { get; private set; }

    /// <summary>Another application's writes that landed.</summary>
    public int AcceptedExternalWrites { get; private set; }

    /// <summary>The raw CF_UNICODETEXT data, embedded NULs included; null when there is none.</summary>
    public string? Text { get { lock (_gate) return _formats.Contains(CF_UNICODETEXT) ? _text : null; } }

    public IReadOnlyList<uint> CurrentFormats { get { lock (_gate) return _formats.ToArray(); } }

    // ---- review F6: the history and cloud exclusion formats (implicitly the IClipboardNative members) --

    /// <summary>The three registered exclusion format ids, as <c>RegisterClipboardFormat</c> returns them.</summary>
    public IReadOnlyCollection<uint> ExclusionFormats { get; } = [ExcludeFromMonitor, CanIncludeInHistory, CanUploadToCloud];

    /// <summary>
    /// Inside an open session: sets ExcludeClipboardContentFromMonitorProcessing (empty),
    /// CanIncludeInClipboardHistory (DWORD 0) and CanUploadToCloudClipboard (DWORD 0). Three
    /// <c>SetClipboardData</c> calls: +3.
    /// </summary>
    public void SetExclusionFormats()
    {
        lock (_gate)
        {
            RequireOpen("SetClipboardData (exclusion formats)");
            if (ExclusionFault?.Invoke() is { } fault)
            {
                Log.Add($"exclude-failed@{_session}");
                throw fault;
            }
            Log.Add($"exclude@{_session}");
            foreach (var format in ExclusionFormats)
            {
                if (!_formats.Contains(format)) _formats.Add(format);
                _data[format] = new byte[4];   // a zeroed DWORD each
                Sequence++;
            }
            ServerWrites++;
        }
    }

    /// <summary>True when the three exclusion formats are on the clipboard now.</summary>
    public bool CarriesExclusionFormats { get { lock (_gate) return ExclusionFormats.All(_formats.Contains); } }

    // ---- what the test sets up (no session needed: it is the world before the call) -------------

    /// <summary>Another application copied <paramref name="text"/> (NULs kept as given): +5.</summary>
    public FakeClipboardNative WithText(string text)
    {
        lock (_gate) { CopyTextLikeAnApplication(text); }
        return this;
    }

    /// <summary>Text carrying exactly OUR three markers, each a zeroed DWORD (what our own restore leaves).</summary>
    public FakeClipboardNative WithTextAndExclusionMarkers(string text)
        => WithTextAndMarkers(text, ExclusionFormats.Select(f => (f, new byte[4])).ToArray());

    /// <summary>
    /// Text another application copied with these marker formats and data on it (review N2: a
    /// password manager's ExcludeClipboardContentFromMonitorProcessing, a history opt-out of 1...).
    /// </summary>
    public FakeClipboardNative WithTextAndMarkers(string text, params (uint Format, byte[] Data)[] markers)
    {
        lock (_gate)
        {
            CopyTextLikeAnApplication(text);
            foreach (var (format, data) in markers)
            {
                if (!_formats.Contains(format)) _formats.Add(format);
                _data[format] = data;
                Sequence++;
            }
        }
        return this;
    }

    /// <summary>The data of a marker format on the clipboard now; null when absent.</summary>
    public byte[]? DataOf(uint format) { lock (_gate) return _formats.Contains(format) && _data.TryGetValue(format, out var d) ? d : null; }

    public FakeClipboardNative WithImage()
    {
        lock (_gate) { SetImageLikeAnApplication(); }
        return this;
    }

    public FakeClipboardNative WithFormats(params uint[] formats)
    {
        lock (_gate)
        {
            _formats.Clear();
            _data.Clear();
            Sequence++;
            _formats.AddRange(formats);
            Sequence += (uint)formats.Length;
            _text = formats.Contains(CF_UNICODETEXT) ? "text" : null;
        }
        return this;
    }

    // ---- another application ----------------------------------------------------------------------

    /// <summary>Another application copies text: Empty + Set + Close (+5). Refused (false) while the server holds the clipboard open.</summary>
    public bool ExternalCopyText(string text) => External($"external@-:{text}", $"external-refused@{{0}}:{text}", () => CopyTextLikeAnApplication(text));

    /// <summary>Another application only empties the clipboard (+1).</summary>
    public bool ExternalEmpty() => External("external-empty@-", "external-empty-refused@{0}", () => { _formats.Clear(); _data.Clear(); _text = null; Sequence++; });

    /// <summary>Another application copies an image (+3).</summary>
    public bool ExternalSetImage() => External("external-image@-", "external-image-refused@{0}", SetImageLikeAnApplication);

    private bool External(string accepted, string refused, Action write)
    {
        lock (_gate)
        {
            if (_session != 0)
            {
                RefusedExternalWrites++;
                Log.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, refused, _session));
                return false;
            }
            write();
            AcceptedExternalWrites++;
            Log.Add(accepted);
            return true;
        }
    }

    private void CopyTextLikeAnApplication(string text)
    {
        _formats.Clear();
        _data.Clear();
        Sequence++;                                       // EmptyClipboard
        _formats.Add(CF_UNICODETEXT);
        _text = text;
        Sequence++;                                       // SetClipboardData(CF_UNICODETEXT)
        foreach (var format in Synthesized) { _formats.Add(format); Sequence++; }   // CloseClipboard synthesizes three
    }

    private void SetImageLikeAnApplication()
    {
        _formats.Clear();
        _data.Clear();
        Sequence++;
        _formats.Add(CF_DIB);
        Sequence++;
        _formats.Add(CF_BITMAP);
        Sequence++;
        _text = null;
    }

    // ---- IClipboardNative -------------------------------------------------------------------------

    public bool TryOpen()
    {
        if (OpenFault?.Invoke() is { } openFault)
        {
            lock (_gate) { OpenAttempts++; Log.Add("open-failed"); }
            throw openFault;
        }
        int opened = 0, refused = 0;
        lock (_gate)
        {
            OpenAttempts++;
            if (HeldByOther)
            {
                Log.Add("open-refused");
                refused = OpenAttempts;
            }
            else
            {
                if (_session != 0)
                    throw new InvalidOperationException($"fake clipboard: the server opened session {_sessions + 1} while session {_session} was still open");
                opened = _session = ++_sessions;
                _unicodeSetInSession = false;
                Log.Add($"open@{opened}");
            }
        }
        if (refused > 0)
        {
            OnOpenRefused?.Invoke(refused);
            return false;
        }
        OnOpened?.Invoke(opened);
        return true;
    }

    public void Close()
    {
        int closed;
        lock (_gate)
        {
            if (_session == 0) throw new InvalidOperationException("fake clipboard: CloseClipboard without an open session");
            closed = _session;
            if (_unicodeSetInSession)
            {
                foreach (var format in Synthesized)
                {
                    if (_formats.Contains(format)) continue;
                    _formats.Add(format);
                    Sequence++;
                    Log.Add($"synth@{closed}:{format}");
                }
            }
            _unicodeSetInSession = false;
            _session = 0;
            Closes++;
            Log.Add($"close@{closed}");
        }
        OnClosed?.Invoke(closed);
        if (CloseFault?.Invoke() is { } closeFault) throw closeFault;
        if (CloseFaultIn?.Invoke(closed) is { } sessionFault) throw sessionFault;
    }

    public uint SequenceNumber()
    {
        lock (_gate)
        {
            Log.Add($"seq@{Tag()}");
            return Sequence;
        }
    }

    public int CountFormats()
    {
        lock (_gate)
        {
            Log.Add($"count@{Tag()}");
            return _formats.Count;
        }
    }

    public IReadOnlyList<uint> Formats()
    {
        lock (_gate)
        {
            RequireOpen("EnumClipboardFormats");
            if (FormatsFault?.Invoke() is { } fault) throw fault;
            Log.Add($"formats@{_session}");
            return _formats.ToArray();
        }
    }

    /// <summary>Review N3: CF_UNICODETEXT up to its first NUL, as Windows readers see it; null when there is none.</summary>
    public string? GetText()
    {
        lock (_gate)
        {
            RequireOpen("GetClipboardData");
            Log.Add($"get@{_session}");
            if (!_formats.Contains(CF_UNICODETEXT) || _text is null) return null;
            int nul = _text.IndexOf('\0', StringComparison.Ordinal);
            return nul < 0 ? _text : _text[..nul];
        }
    }

    /// <summary>
    /// Review N2 (the round-3 seam, implicitly <c>IClipboardNative.GetData</c>): a copy of the data of
    /// <paramref name="format"/> inside an open session; null when the format is not on the clipboard.
    /// Not logged (a read; exact-log rows elsewhere stay valid whichever way the service reads).
    /// </summary>
    public byte[]? GetData(uint format)
    {
        lock (_gate)
        {
            RequireOpen("GetClipboardData");
            if (!_formats.Contains(format)) return null;
            if (format == CF_UNICODETEXT) return System.Text.Encoding.Unicode.GetBytes((_text ?? "") + "\0");
            return _data.TryGetValue(format, out var data) ? (byte[])data.Clone() : [];
        }
    }

    public void Empty()
    {
        lock (_gate)
        {
            RequireOpen("EmptyClipboard");
            Log.Add($"empty@{_session}");
            _formats.Clear();
            _data.Clear();
            _text = null;
            _unicodeSetInSession = false;   // Windows synthesizes at close from what is ON the clipboard then
            Sequence++;
            ServerWrites++;
        }
    }

    /// <summary>One <c>SetClipboardData(CF_UNICODETEXT)</c>: +1; the close then synthesizes the rest.</summary>
    public void SetText(string text)
    {
        lock (_gate)
        {
            RequireOpen("SetClipboardData");
            if (SetTextFault?.Invoke(text) is { } fault)
            {
                Log.Add($"set-failed@{_session}:{text}");
                throw fault;
            }
            Log.Add($"set@{_session}:{text}");
            if (!_formats.Contains(CF_UNICODETEXT)) _formats.Add(CF_UNICODETEXT);
            _text = text;
            Sequence++;
            _unicodeSetInSession = true;
            ServerWrites++;
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private string Tag() => _session == 0 ? "-" : _session.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void RequireOpen(string call)
    {
        if (_session == 0)
            throw new InvalidOperationException($"fake clipboard: {call} outside an open session fails on Windows");
    }

    /// <summary>The session (1-based) the first log entry matching <paramref name="entry"/> ran in; 0 when outside one or absent.</summary>
    public int SessionOf(string entry)
    {
        lock (_gate)
        {
            foreach (var line in Log)
            {
                int at = line.IndexOf('@');
                if (at < 0) continue;
                int colon = line.IndexOf(':', at);
                string head = line[..at];
                string tag = colon < 0 ? line[(at + 1)..] : line[(at + 1)..colon];
                string tail = colon < 0 ? "" : line[colon..];
                if (head + tail != entry) continue;
                return int.TryParse(tag, out int n) ? n : 0;
            }
            return 0;
        }
    }

    /// <summary>The log entries of one session, in order, without their tags.</summary>
    public string[] EntriesOf(int session)
    {
        lock (_gate)
        {
            string tag = "@" + session.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Log.Where(l => l.Contains(tag + ":", StringComparison.Ordinal) || l.EndsWith(tag, StringComparison.Ordinal))
                .Select(l => l.Replace(tag, "", StringComparison.Ordinal))
                .ToArray();
        }
    }
}
