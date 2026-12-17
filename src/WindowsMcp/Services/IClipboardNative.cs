namespace WindowsMcp.Services;

/// <summary>
/// P4 (WMCP-04): the Win32 clipboard calls <see cref="ClipboardService"/> builds the paste's two
/// open sessions from. Production is <c>OpenClipboard</c> / <c>CloseClipboard</c> /
/// <c>GetClipboardSequenceNumber</c> / <c>CountClipboardFormats</c> / <c>EnumClipboardFormats</c> /
/// <c>GetClipboardData</c> / <c>EmptyClipboard</c> / <c>SetClipboardData</c>; the unit tests pass a
/// fake that models sessions the way Windows does (while this process holds the clipboard open,
/// another application's write fails), so nothing touches the real clipboard.
/// </summary>
internal interface IClipboardNative
{
    /// <summary><c>OpenClipboard(NULL)</c>: false when another window holds the clipboard open.</summary>
    bool TryOpen();

    /// <summary><c>CloseClipboard</c>.</summary>
    void Close();

    /// <summary><c>GetClipboardSequenceNumber</c>; needs no open session.</summary>
    uint SequenceNumber();

    /// <summary><c>CountClipboardFormats</c>; needs no open session.</summary>
    int CountFormats();

    /// <summary>Every format on the clipboard, through <c>EnumClipboardFormats</c>; only inside an open session.</summary>
    IReadOnlyList<uint> Formats();

    /// <summary>
    /// <c>GetClipboardData(CF_UNICODETEXT)</c> as a string up to its first NUL (where every reader
    /// ends it), null when there is none; only inside an open session.
    /// </summary>
    string? GetText();

    /// <summary>
    /// Review N2: a copy of the data of <paramref name="format"/> (<c>GetClipboardData</c>, then
    /// <c>GlobalLock</c> / <c>GlobalSize</c> / copy / <c>GlobalUnlock</c>); null when the format is
    /// not on the clipboard. Only inside an open session.
    /// </summary>
    byte[]? GetData(uint format);

    /// <summary><c>EmptyClipboard</c>; only inside an open session.</summary>
    void Empty();

    /// <summary><c>SetClipboardData(CF_UNICODETEXT)</c>; only inside an open session, after <see cref="Empty"/>.</summary>
    void SetText(string text);

    /// <summary>
    /// Review F6: the <c>RegisterClipboardFormat</c> ids of ExcludeClipboardContentFromMonitorProcessing,
    /// CanIncludeInClipboardHistory and CanUploadToCloudClipboard. They mark content, they are not
    /// content: a clipboard holding text plus these is still text only.
    /// </summary>
    IReadOnlyCollection<uint> ExclusionFormats { get; }

    /// <summary>
    /// Review F6: sets the three <see cref="ExclusionFormats"/> (ExcludeClipboardContentFromMonitorProcessing,
    /// and DWORD 0 for CanIncludeInClipboardHistory and CanUploadToCloudClipboard), so the text just
    /// set stays out of clipboard history, the cloud clipboard and clipboard monitors. Only inside an
    /// open session, right after <see cref="SetText"/>.
    /// </summary>
    void SetExclusionFormats();
}
