namespace WindowsMcp.Abstractions.Models;

/// <summary>
/// P4 (WMCP-04): what <c>IClipboardService.BorrowForPaste</c> took, and what
/// <c>ReturnAfterPaste</c> needs to give it back.
/// </summary>
/// <param name="Sequence">The clipboard sequence number read right after our last write (our text and its exclusion markers), in the same open session.</param>
/// <param name="WasEmpty">The clipboard held no format before the borrow; the return empties it again.</param>
/// <param name="Previous">The text the clipboard held before the borrow; null when it was empty.</param>
public record ClipboardLease(uint Sequence, bool WasEmpty, string? Previous)
{
    /// <summary>
    /// The text the borrow put on the clipboard. The return treats the clipboard as unchanged only
    /// while it still holds exactly this text (review F1: the sequence number alone moves when
    /// Windows synthesizes CF_LOCALE, CF_TEXT and CF_OEMTEXT at our close).
    /// </summary>
    public string Ours { get; init; } = "";
}

/// <summary>P4 (WMCP-04): the outcome of <c>IClipboardService.ReturnAfterPaste</c>.</summary>
/// <param name="Restored">The clipboard holds what it held before the borrow (or is empty again).</param>
/// <param name="Note">Why not, when <paramref name="Restored"/> is false; null otherwise.</param>
public record ClipboardReturn(bool Restored, string? Note = null);
