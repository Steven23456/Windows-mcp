using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Abstractions;

public interface IClipboardService
{
    Task<string?> GetTextAsync(CancellationToken ct = default);
    Task SetTextAsync(string text, CancellationToken ct = default);

    /// <summary>P4 (WMCP-04): <c>GetClipboardSequenceNumber</c>; changes whenever anyone writes the clipboard.</summary>
    uint SequenceNumber();

    /// <summary>
    /// P4 (WMCP-04): true when the clipboard is empty, or when every format on it is one of
    /// <c>CF_TEXT</c>, <c>CF_UNICODETEXT</c>, <c>CF_OEMTEXT</c> or <c>CF_LOCALE</c>. Read inside one
    /// open session through <c>EnumClipboardFormats</c>.
    /// </summary>
    bool HoldsOnlyText();

    /// <summary>P4 (WMCP-04): true when the clipboard holds no format at all.</summary>
    bool IsEmpty();

    /// <summary>
    /// P4 (WMCP-04), the first of the paste's two clipboard-open sessions: when the clipboard holds
    /// only text (or nothing), save it, empty it, set <paramref name="text"/> and read the sequence
    /// number, all under one <c>OpenClipboard</c>. Null when the clipboard holds anything that is not
    /// text: then nothing was written. Throws when the clipboard cannot be opened.
    /// </summary>
    ClipboardLease? BorrowForPaste(string text);

    /// <summary>
    /// P4 (WMCP-04), the second session: under one <c>OpenClipboard</c>, compare the sequence number
    /// with <see cref="ClipboardLease.Sequence"/>; when someone else wrote in between leave the
    /// clipboard as is, otherwise empty it again or put <see cref="ClipboardLease.Previous"/> back.
    /// Never throws for a clipboard it could not open or restore: that is <c>Restored:false</c> with
    /// the reason in <see cref="ClipboardReturn.Note"/>.
    /// </summary>
    ClipboardReturn ReturnAfterPaste(ClipboardLease lease);
}
