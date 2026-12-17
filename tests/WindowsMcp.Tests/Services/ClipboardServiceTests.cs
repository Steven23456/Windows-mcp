using System.Runtime.InteropServices;
using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;
using static WindowsMcp.Tests.Fixtures.FakeClipboardNative;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P4 (WMCP-04): the clipboard the paste borrows. The Unit rows drive <see cref="ClipboardService"/>
/// over <see cref="FakeClipboardNative"/>, which models open sessions the way Windows does, so the
/// format rule and both paste sessions are pinned without touching the real clipboard. The rows
/// that touch the REAL clipboard are <c>UIAutomation</c> (attended): they overwrite whatever the
/// person at the machine copied, so no unattended run may execute them. The class carries no
/// class-level category and no constructor that reads the clipboard for the same reason.
/// </summary>
public class ClipboardServiceTests
{
    private static ClipboardService Over(FakeClipboardNative fake, int openAttempts = 3)
        => new(fake, openAttempts, TimeSpan.Zero);

    // ---- the format rule ---------------------------------------------------------------------------

    public static TheoryData<uint[]> OnlyText => new()
    {
        Array.Empty<uint>(),
        new[] { CF_UNICODETEXT },
        new[] { CF_TEXT },
        new[] { CF_UNICODETEXT, CF_LOCALE, CF_TEXT, CF_OEMTEXT },
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(OnlyText))]
    public void HoldsOnlyText_is_true_for_an_empty_clipboard_and_for_text_with_the_formats_Windows_synthesizes(uint[] formats)
    {
        var fake = new FakeClipboardNative().WithFormats(formats);

        Over(fake).HoldsOnlyText().Should().BeTrue("empty, or CF_TEXT/CF_UNICODETEXT/CF_OEMTEXT/CF_LOCALE only, is a clipboard we can put back exactly");
    }

    public static TheoryData<uint[]> NotOnlyText => new()
    {
        new[] { CF_DIB, CF_BITMAP },
        new[] { CF_HDROP },
        new[] { CF_UNICODETEXT, CF_LOCALE, CF_TEXT, CF_OEMTEXT, HtmlFormat },   // text from a browser carries HTML too
        new[] { CF_TEXT, CF_BITMAP },
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(NotOnlyText))]
    public void HoldsOnlyText_is_false_when_any_other_format_is_there(uint[] formats)
    {
        var fake = new FakeClipboardNative().WithFormats(formats);

        Over(fake).HoldsOnlyText().Should().BeFalse("saving and restoring only the text would destroy the rest");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HoldsOnlyText_enumerates_the_formats_inside_one_open_session_and_closes_it()
    {
        var fake = new FakeClipboardNative().WithText("user");

        Over(fake).HoldsOnlyText();

        fake.SessionsOpened.Should().Be(1);
        fake.Closes.Should().Be(1, "every session that was opened is closed");
        fake.EntriesOf(1).Should().Contain("formats", "EnumClipboardFormats needs the clipboard open");
        fake.IsOpen.Should().BeFalse();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true)]
    [InlineData(false)]
    public void IsEmpty_says_whether_any_format_is_there(bool empty)
    {
        var fake = new FakeClipboardNative();
        if (!empty) fake.WithText("x");

        Over(fake).IsEmpty().Should().Be(empty);
        fake.IsOpen.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SequenceNumber_is_the_clipboards_and_moves_with_every_write()
    {
        var fake = new FakeClipboardNative().WithText("a");
        var service = Over(fake);

        var before = service.SequenceNumber();
        fake.ExternalCopyText("b");

        before.Should().Be(fake.Sequence - 5, "another application's copy is Empty + Set + three formats synthesized at Close");
        service.SequenceNumber().Should().Be(fake.Sequence).And.NotBe(before);
    }

    // ---- the borrow session ------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_saves_the_text_sets_ours_and_reads_the_sequence_in_the_same_session()
    {
        var fake = new FakeClipboardNative().WithText("the user's own text");

        var lease = Over(fake).BorrowForPaste("ours");

        lease.Should().NotBeNull();
        lease!.Previous.Should().Be("the user's own text");
        lease.WasEmpty.Should().BeFalse();
        fake.Text.Should().Be("ours", "Ctrl+V must find our text");
        lease.Sequence.Should().Be(fake.Sequence - 3, "the sequence is read inside the session, after our last set; the close then synthesizes CF_LOCALE, CF_TEXT and CF_OEMTEXT (+3)");
        fake.IsOpen.Should().BeFalse("the target application reads the clipboard for Ctrl+V, so it must be released");

        int session = fake.SessionOf("set:ours");
        session.Should().BeGreaterThan(0, "our text is set inside an open session");
        var entries = fake.EntriesOf(session);
        Array.IndexOf(entries, "seq", Array.IndexOf(entries, "set:ours")).Should().BeGreaterThan(0,
            "the sequence number is read AFTER the set and under the same open, so no one can write between them; the session was: {0}",
            string.Join(", ", entries));
        fake.SessionOf("get").Should().Be(session, "the saved text is read in the same session as the set");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_of_an_empty_clipboard_remembers_that_it_was_empty()
    {
        var fake = new FakeClipboardNative();

        var lease = Over(fake).BorrowForPaste("ours");

        lease.Should().NotBeNull("an empty clipboard holds nothing that could be lost");
        lease!.WasEmpty.Should().BeTrue();
        lease.Previous.Should().BeNull();
        fake.Text.Should().Be("ours");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_does_not_borrow_a_clipboard_holding_non_text()
    {
        var fake = new FakeClipboardNative().WithImage();
        var sequence = fake.Sequence;
        var formats = fake.CurrentFormats;

        var lease = Over(fake).BorrowForPaste("ours");

        lease.Should().BeNull("an image cannot be saved and put back through text, so it is not borrowed");
        fake.ServerWrites.Should().Be(0, "nothing is written to a clipboard we did not borrow");
        fake.Sequence.Should().Be(sequence);
        fake.CurrentFormats.Should().Equal(formats, "the image is untouched");
        fake.IsOpen.Should().BeFalse("the session that looked at the formats is closed");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_that_cannot_open_the_clipboard_throws_and_writes_nothing()
    {
        var fake = new FakeClipboardNative().WithText("user");
        fake.HeldByOther = true;

        var service = Over(fake, openAttempts: 3);   // built outside the act: a constructor fault is not the refusal under test

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<Exception>("the caller (PasteAsync) types the text instead");
        fake.ServerWrites.Should().Be(0);
        fake.Text.Should().Be("user");
        fake.OpenAttempts.Should().BeGreaterThan(1, "a held clipboard is retried briefly before giving up");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_closes_its_session_when_setting_our_text_fails()
    {
        var fake = new FakeClipboardNative().WithText("user");
        fake.SetTextFault = text => text == "ours" ? new ExternalException("SetClipboardData failed") : null;

        var service = Over(fake);   // built outside the act: a constructor fault is not the refusal under test

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<Exception>();
        fake.IsOpen.Should().BeFalse("a session left open would lock every other application out of the clipboard");
        fake.Closes.Should().Be(fake.SessionsOpened);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_puts_the_users_text_back_when_setting_ours_fails()
    {
        // EmptyClipboard has already run when SetClipboardData fails: without a put-back in the same
        // session the user's text would be gone, and no lease exists to return it later.
        var fake = new FakeClipboardNative().WithText("user");
        fake.SetTextFault = text => text == "ours" ? new ExternalException("SetClipboardData failed") : null;
        var service = Over(fake);

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<ExternalException>().WithMessage("SetClipboardData failed", "the set's own failure is what is reported");
        fake.Text.Should().Be("user", "the user's text survives a failed borrow");
        fake.SessionsOpened.Should().Be(1, "the put-back happens inside the borrow's own session");
        fake.EntriesOf(1).Should().ContainInOrder("empty", "set-failed:ours", "empty", "set:user", "exclude");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_whose_markers_fail_after_our_text_was_set_puts_the_users_text_back_not_ours()
    {
        // Implementer decision (P4 round 2): a failed borrow write EMPTIES first, then puts the user's
        // text back. Here our text is already on the clipboard when the markers fail: without the
        // second empty, ours would stay there (unmarked, so it would land in clipboard history).
        var fake = new FakeClipboardNative().WithText("user");
        int faults = 0;
        fake.ExclusionFault = () => faults++ == 0 ? new ExternalException("SetClipboardData failed (marker)") : null;
        var service = Over(fake);

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<ExternalException>().WithMessage("*marker*", "the write's own failure is what is reported");
        fake.Text.Should().Be("user");
        fake.SessionsOpened.Should().Be(1);
        fake.EntriesOf(1).Should().ContainInOrder("empty", "set:ours", "exclude-failed", "empty", "set:user", "exclude");
        fake.CarriesExclusionFormats.Should().BeTrue("the put-back is a restore: marked out of history like any other");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_of_an_empty_clipboard_whose_write_fails_leaves_it_empty()
    {
        var fake = new FakeClipboardNative();
        fake.ExclusionFault = () => new ExternalException("SetClipboardData failed (marker)");
        var service = Over(fake);

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<ExternalException>();
        fake.CurrentFormats.Should().BeEmpty("it was empty before; half of our write must not stay behind");
        fake.EntriesOf(1).Should().ContainInOrder("empty", "set:ours", "exclude-failed", "empty");
        fake.EntriesOf(1).Count(e => e.StartsWith("set:", StringComparison.Ordinal)).Should().Be(1, "nothing is put back on an empty clipboard");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_whose_put_back_also_fails_reports_the_first_failure()
    {
        var fake = new FakeClipboardNative().WithText("user");
        fake.SetTextFault = text => new ExternalException($"SetClipboardData failed for {text}");
        var service = Over(fake);

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<ExternalException>().WithMessage("SetClipboardData failed for ours");
        fake.IsOpen.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_of_a_lease_with_no_text_to_put_back_leaves_the_clipboard()
    {
        // ClipboardLease is a public record: a lease altered by hand to say "not empty" with no text
        // has nothing to restore, so the pasted text is left rather than emptied. Built with
        // `with` from a real borrow, so it carries whatever the record adds (review F1's text of ours).
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")! with { Previous = null };
        int writes = fake.ServerWrites;

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeFalse();
        returned.Note.Should().Contain("no previous text");
        fake.Text.Should().Be("ours");
        fake.ServerWrites.Should().Be(writes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_does_not_borrow_text_it_cannot_read()
    {
        // Review F8: text formats only, but no readable CF_UNICODETEXT. There is nothing to put back,
        // so emptying it would lose what the user copied: not borrowed, and the reason is not
        // "non-text" (it IS text). Seam: the decline is an IOException whose message is the note.
        var fake = new FakeClipboardNative().WithFormats(CF_TEXT, CF_LOCALE);
        var sequence = fake.Sequence;
        var service = Over(fake);

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<IOException>().WithMessage("clipboard text could not be read; typed instead of pasting");
        fake.ServerWrites.Should().Be(0);
        fake.Sequence.Should().Be(sequence);
        fake.CurrentFormats.Should().Equal(CF_TEXT, CF_LOCALE);
        fake.IsOpen.Should().BeFalse();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("PREV\0ZZZZ", "PREV")]
    [InlineData("AB\0CD\0EF", "AB")]
    [InlineData("\0hidden", "")]
    public void BorrowForPaste_saves_the_text_up_to_its_first_NUL_and_the_return_restores_that(string data, string text)
    {
        // Review N3 (round 3, replaces round 2's embedded-NUL decline): CF_UNICODETEXT ends at its
        // first NUL for every reader, so that IS the user's text; it is borrowed and put back.
        var fake = new FakeClipboardNative().WithText(data);
        var service = Over(fake);

        var lease = service.BorrowForPaste("ours");

        lease.Should().NotBeNull("text up to the first NUL is ordinary text");
        lease!.Previous.Should().Be(text);
        service.ReturnAfterPaste(lease).Should().Be(new ClipboardReturn(true));
        fake.Text.Should().Be(text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_whose_close_fails_after_the_set_still_returns_the_lease()
    {
        // Review F8: our text IS on the clipboard. Throwing here would make the caller type the text
        // a second time; the lease lets it paste and then return the clipboard.
        var fake = new FakeClipboardNative().WithText("user");
        fake.CloseFaultIn = session => session == 1 ? new IOException("CloseClipboard failed (Win32 error 1418)") : null;
        var service = Over(fake);

        ClipboardLease? lease = null;
        var act = () => { lease = service.BorrowForPaste("ours"); };

        act.Should().NotThrow();
        lease.Should().NotBeNull();
        lease!.Previous.Should().Be("user");
        service.ReturnAfterPaste(lease).Should().Be(new ClipboardReturn(true));
        fake.Text.Should().Be("user");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HoldsOnlyText_whose_close_fails_stays_caller_safe()
    {
        // Review F8: a raw fault from CloseClipboard must not reach the caller as a masked fault.
        // Implementer decision (round 2), pinned: the formats were read, so the answer stands.
        var fake = new FakeClipboardNative().WithText("user");
        fake.CloseFault = () => new ExternalException("CloseClipboard exploded");
        var service = Over(fake);

        service.HoldsOnlyText().Should().BeTrue();
        fake.IsOpen.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HoldsOnlyText_whose_format_read_fails_closes_and_reports_it()
    {
        var fake = new FakeClipboardNative().WithText("user");
        fake.FormatsFault = () => new IOException("EnumClipboardFormats failed (Win32 error 5)");
        var service = Over(fake);

        var act = () => service.HoldsOnlyText();

        act.Should().Throw<IOException>().WithMessage("EnumClipboardFormats failed*");
        fake.IsOpen.Should().BeFalse("a failed read must not leave the clipboard locked open");
        fake.Closes.Should().Be(fake.SessionsOpened);
    }

    // ---- review F1: what counts as "unchanged" between the sessions --------------------------------

    public static TheoryData<string> ExternalWrites => new()
    {
        "a different text", "an EmptyClipboard only", "an image", "the same text as ours",
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(ExternalWrites))]
    public void ReturnAfterPaste_keeps_any_external_write_made_between_the_sessions(string write)
    {
        // Unchanged = (sequence now - lease.Sequence) <= 3 (the three formats Windows synthesizes at
        // our Close) AND the CF_UNICODETEXT now is the text we set. Anything else is someone else's.
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;
        var landed = write switch
        {
            "a different text" => fake.ExternalCopyText("copied by the user"),
            "an EmptyClipboard only" => fake.ExternalEmpty(),
            "an image" => fake.ExternalSetImage(),
            _ => fake.ExternalCopyText("ours"),
        };
        landed.Should().BeTrue("precondition: the write landed between the sessions");
        var formats = fake.CurrentFormats;
        var text = fake.Text;
        int writes = fake.ServerWrites;

        var returned = service.ReturnAfterPaste(lease);

        returned.Should().Be(new ClipboardReturn(false, "the clipboard changed during the paste; left as is"));
        fake.ServerWrites.Should().Be(writes, "a clipboard someone else wrote is left exactly as they left it");
        fake.CurrentFormats.Should().Equal(formats);
        fake.Text.Should().Be(text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_with_no_external_write_restores_despite_the_formats_close_synthesized()
    {
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;
        (fake.Sequence - lease.Sequence).Should().Be(3u, "precondition: our own Close synthesized three formats");

        service.ReturnAfterPaste(lease).Should().Be(new ClipboardReturn(true));
        fake.Text.Should().Be("user");
    }

    // ---- review F6: clipboard history and cloud exclusion --------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void BorrowForPaste_marks_our_text_out_of_history_and_cloud_before_reading_the_sequence()
    {
        var fake = new FakeClipboardNative().WithText("user");

        var lease = Over(fake).BorrowForPaste("ours");

        lease.Should().NotBeNull();
        fake.CarriesExclusionFormats.Should().BeTrue("our text must not land in clipboard history or the cloud clipboard");
        var entries = fake.EntriesOf(fake.SessionOf("set:ours"));
        int set = Array.IndexOf(entries, "set:ours"), exclude = Array.IndexOf(entries, "exclude"), seq = Array.LastIndexOf(entries, "seq");
        exclude.Should().BeGreaterThan(set, "the markers go with our set, in its session: {0}", string.Join(", ", entries));
        seq.Should().BeGreaterThan(exclude, "the lease's sequence is read after the LAST set, so only Close's synthesis follows it");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_restores_the_users_text_with_the_exclusion_markers()
    {
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;

        service.ReturnAfterPaste(lease).Restored.Should().BeTrue();

        var entries = fake.EntriesOf(fake.SessionOf("set:user"));
        Array.IndexOf(entries, "exclude").Should().BeGreaterThan(Array.IndexOf(entries, "set:user"),
            "the restore's set carries the markers too: {0}", string.Join(", ", entries));
        fake.Text.Should().Be("user");
        fake.CarriesExclusionFormats.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Text_carrying_the_exclusion_markers_counts_as_text_and_is_borrowable()
    {
        // Exactly our three markers, each a zeroed DWORD: what our own restore leaves (review N2).
        var fake = new FakeClipboardNative().WithTextAndExclusionMarkers("text our last restore put back");
        var service = Over(fake);

        service.HoldsOnlyText().Should().BeTrue("the three markers are not content");
        var lease = service.BorrowForPaste("ours");

        lease.Should().NotBeNull();
        lease!.Previous.Should().Be("text our last restore put back");
        service.ReturnAfterPaste(lease).Restored.Should().BeTrue();
        fake.Text.Should().Be("text our last restore put back");
    }

    // ---- review N2 (round 3): markers someone else wrote mean protected content ----------------------

    private static readonly byte[] Zero = new byte[4];

    public static TheoryData<string> ForeignMarkers => new()
    {
        "exclude only, no data (a password manager)", "exclude only, a zeroed DWORD", "cloud opt-out only",
        "history and cloud, no exclude", "all three, history allowed (1)", "all three, exclude with no data",
        "all three, cloud marker 8 bytes", "all three, exclude 2 bytes",
    };

    private static (uint, byte[])[] Markers(string how) => how switch
    {
        "exclude only, no data (a password manager)" => [(ExcludeFromMonitor, [])],
        "exclude only, a zeroed DWORD" => [(ExcludeFromMonitor, Zero)],
        "cloud opt-out only" => [(CanUploadToCloud, Zero)],
        "history and cloud, no exclude" => [(CanIncludeInHistory, Zero), (CanUploadToCloud, Zero)],
        "all three, history allowed (1)" => [(ExcludeFromMonitor, Zero), (CanIncludeInHistory, [1, 0, 0, 0]), (CanUploadToCloud, Zero)],
        "all three, exclude with no data" => [(ExcludeFromMonitor, []), (CanIncludeInHistory, Zero), (CanUploadToCloud, Zero)],
        "all three, cloud marker 8 bytes" => [(ExcludeFromMonitor, Zero), (CanIncludeInHistory, Zero), (CanUploadToCloud, new byte[8])],
        "all three, exclude 2 bytes" => [(ExcludeFromMonitor, new byte[2]), (CanIncludeInHistory, Zero), (CanUploadToCloud, Zero)],
        _ => throw new ArgumentOutOfRangeException(nameof(how), how, "no such case"),
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(ForeignMarkers))]
    public void BorrowForPaste_declines_text_carrying_markers_it_did_not_write(string how)
    {
        // A password manager marks a secret it copied; borrowing it would put the secret back with
        // OUR markers (history allowed again, or the cloud) or not at all. Anything other than exactly
        // our three zeroed DWORDs is someone else's protection: not borrowed, nothing written.
        var fake = new FakeClipboardNative().WithTextAndMarkers("s3cret", Markers(how));
        var sequence = fake.Sequence;
        var formats = fake.CurrentFormats.ToArray();
        var service = Over(fake);

        var act = () => service.BorrowForPaste("ours");

        act.Should().Throw<IOException>().WithMessage("clipboard holds protected content; typed instead of pasting");
        fake.ServerWrites.Should().Be(0);
        fake.Sequence.Should().Be(sequence, "nothing was written, so the number did not move");
        fake.CurrentFormats.Should().Equal(formats);
        fake.Text.Should().Be("s3cret");
        fake.IsOpen.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void What_our_own_restore_leaves_is_borrowable_again()
    {
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var first = service.BorrowForPaste("one")!;
        service.ReturnAfterPaste(first).Restored.Should().BeTrue();
        fake.CarriesExclusionFormats.Should().BeTrue();
        fake.DataOf(ExcludeFromMonitor).Should().Equal(Zero, "our markers are zeroed DWORDs, Exclude included");

        var second = service.BorrowForPaste("two");

        second.Should().NotBeNull("our own markers are not someone else's protection");
        service.ReturnAfterPaste(second!).Restored.Should().BeTrue();
        fake.Text.Should().Be("user");
    }

    // ---- review N6 (round 3): a failed format registration is not cached for the process ---------------

    /// <summary>
    /// The round-3 seam: <c>internal Win32ClipboardNative(Func&lt;string, uint&gt; registerFormat)</c>
    /// (the public constructor passes <c>RegisterClipboardFormatW</c>). Found by reflection, so this
    /// file compiles before it exists. Only <see cref="IClipboardNative.ExclusionFormats"/> is read:
    /// no clipboard call is made.
    /// </summary>
    private static Win32ClipboardNative NativeRegisteringWith(Func<string, uint> register)
    {
        var ctor = typeof(Win32ClipboardNative).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
            [typeof(Func<string, uint>)]);
        ctor.Should().NotBeNull("review N6 seam: internal Win32ClipboardNative(Func<string, uint> registerFormat)");
        return (Win32ClipboardNative)ctor!.Invoke([register]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_failed_format_registration_is_tried_again_on_the_next_use()
    {
        var calls = new List<string>();
        bool fail = true;
        var native = NativeRegisteringWith(name =>
        {
            calls.Add(name);
            return fail && name == "CanIncludeInClipboardHistory" ? 0u : 0xC000u + (uint)calls.Count;
        });

        var first = () => native.ExclusionFormats.Count;
        first.Should().Throw<IOException>().WithMessage("*CanIncludeInClipboardHistory*");

        fail = false;
        calls.Clear();
        native.ExclusionFormats.Should().HaveCount(3, "the next borrow registers again instead of replaying the old failure");
        calls.Should().Contain("CanIncludeInClipboardHistory");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void A_successful_format_registration_is_kept()
    {
        int calls = 0;
        var native = NativeRegisteringWith(name => 0xC100u + (uint)Interlocked.Increment(ref calls));

        var once = native.ExclusionFormats.ToArray();
        var again = native.ExclusionFormats.ToArray();

        again.Should().Equal(once);
        calls.Should().Be(3, "three names, registered once each");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HoldsOnlyText_on_a_held_clipboard_is_an_IOException_after_the_retries()
    {
        var fake = new FakeClipboardNative().WithText("user");
        fake.HeldByOther = true;
        var service = Over(fake, openAttempts: 4);

        var act = () => service.HoldsOnlyText();

        act.Should().Throw<IOException>().WithMessage("*held open by another application*4 attempts*");
        fake.OpenAttempts.Should().Be(4);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0)]
    [InlineData(-1)]
    public void The_seam_refuses_fewer_than_one_open_attempt(int attempts)
    {
        var act = () => new ClipboardService(new FakeClipboardNative(), attempts, TimeSpan.Zero);

        act.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*openAttempts*");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_reports_an_open_that_fails_instead_of_throwing()
    {
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;
        fake.OpenFault = () => new IOException("OpenClipboard failed (Win32 error 5)");

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeFalse();
        returned.Note.Should().Contain("could not be opened").And.Contain("Win32 error 5");
        fake.Text.Should().Be("ours", "nothing was written: the pasted text is still there");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_whose_close_fails_still_reports_the_restore()
    {
        var fake = new FakeClipboardNative().WithText("user");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;
        fake.CloseFault = () => new IOException("CloseClipboard failed");

        var act = () => service.ReturnAfterPaste(lease);

        act.Should().NotThrow("ReturnAfterPaste never throws")
            .Which.Should().Be(new ClipboardReturn(true), "the restore itself happened before the close");
        fake.Text.Should().Be("user");
    }

    // ---- the return session ------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_puts_the_previous_text_back_comparing_and_restoring_under_one_open()
    {
        var fake = new FakeClipboardNative().WithText("the user's own text");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;

        var returned = service.ReturnAfterPaste(lease);

        returned.Should().Be(new ClipboardReturn(true, null));
        fake.Text.Should().Be("the user's own text");
        fake.IsOpen.Should().BeFalse();

        int session = fake.SessionOf("set:the user's own text");
        session.Should().BeGreaterThan(0);
        var entries = fake.EntriesOf(session);
        int restore = Array.IndexOf(entries, "set:the user's own text");
        Array.IndexOf(entries, "seq").Should().BeInRange(0, restore - 1,
            "the sequence compare happens in the SAME session, before the restore; the session was: {0}", string.Join(", ", entries));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_empties_a_clipboard_that_was_empty()
    {
        var fake = new FakeClipboardNative();
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeTrue("an empty clipboard put back empty is restored");
        fake.CurrentFormats.Should().BeEmpty();
        fake.Text.Should().BeNull();

        int session = fake.Log.Count(l => l.StartsWith("open@", StringComparison.Ordinal));
        var entries = fake.EntriesOf(session);
        Array.IndexOf(entries, "seq").Should().BeInRange(0, Array.IndexOf(entries, "empty") - 1,
            "the compare and the EmptyClipboard share the return session; it was: {0}", string.Join(", ", entries));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_leaves_a_value_someone_else_copied_after_the_borrow()
    {
        var fake = new FakeClipboardNative().WithText("the user's own text");
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;
        fake.ExternalCopyText("copied by the user").Should().BeTrue("precondition: the clipboard is free between the sessions");
        int writes = fake.ServerWrites;

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeFalse();
        returned.Note.Should().Be("the clipboard changed during the paste; left as is");
        fake.Text.Should().Be("copied by the user", "a newer value is never overwritten");
        fake.ServerWrites.Should().Be(writes, "the return wrote nothing");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_reports_a_restore_that_failed_with_the_error()
    {
        var fake = new FakeClipboardNative().WithText("the user's own text");
        fake.SetTextFault = text => text == "the user's own text" ? new ExternalException("SetClipboardData failed: out of memory") : null;
        var service = Over(fake);
        var lease = service.BorrowForPaste("ours")!;

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeFalse();
        returned.Note.Should().Contain("SetClipboardData failed: out of memory", "the note carries the error");
        fake.IsOpen.Should().BeFalse("the return session is closed even when the restore throws");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_retries_a_held_clipboard_then_reports_it_without_writing()
    {
        var fake = new FakeClipboardNative().WithText("the user's own text");
        var service = Over(fake, openAttempts: 3);
        var lease = service.BorrowForPaste("ours")!;
        fake.HeldByOther = true;
        int attempts = fake.OpenAttempts, writes = fake.ServerWrites;

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeFalse();
        returned.Note.Should().NotBeNullOrWhiteSpace("the reason is reported");
        (fake.OpenAttempts - attempts).Should().Be(3, "the open is retried up to the configured attempts");
        fake.ServerWrites.Should().Be(writes, "nothing is ever restored outside an open session");
        fake.Text.Should().Be("ours");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReturnAfterPaste_succeeds_when_the_other_holder_lets_go_during_the_retry()
    {
        var fake = new FakeClipboardNative().WithText("the user's own text");
        var service = Over(fake, openAttempts: 5);
        var lease = service.BorrowForPaste("ours")!;
        fake.HeldByOther = true;
        int refusals = 0;
        fake.OnOpenRefused = _ => { if (++refusals == 2) fake.HeldByOther = false; };

        var returned = service.ReturnAfterPaste(lease);

        returned.Restored.Should().BeTrue();
        fake.Text.Should().Be("the user's own text");
    }

    // ---- the real clipboard (attended) -------------------------------------------------------------

    [Fact]
    [Trait("Category", "UIAutomation")]
    public async Task Formats_and_sequence_on_the_real_clipboard()
    {
        // Attended only: this overwrites the real clipboard. Text on it is put back at the end; an
        // image or file list the person had copied is lost.
        var service = new ClipboardService();
        var saved = await service.GetTextAsync();
        try
        {
            await service.SetTextAsync("windows-mcp P4 text");
            var afterText = service.SequenceNumber();
            service.HoldsOnlyText().Should().BeTrue("Unicode text plus what Windows synthesizes is text only");
            service.IsEmpty().Should().BeFalse();

            SetBitmap();
            var afterBitmap = service.SequenceNumber();
            service.HoldsOnlyText().Should().BeFalse("a bitmap is not text");
            afterBitmap.Should().NotBe(afterText, "the sequence number moves on each set");

            await service.SetTextAsync("windows-mcp P4 text again");
            service.SequenceNumber().Should().NotBe(afterBitmap);

            // The design reads the sequence number INSIDE the borrow session and compares it in the
            // return session. Review F1, measured: CloseClipboard synthesizes CF_LOCALE, CF_TEXT and
            // CF_OEMTEXT after a CF_UNICODETEXT set, +1 each, so the number moves by up to 3.
            var lease = service.BorrowForPaste("windows-mcp P4 borrowed");
            lease.Should().NotBeNull();
            (service.SequenceNumber() - lease!.Sequence).Should().BeLessThanOrEqualTo(3u, "only the formats Close synthesizes follow the lease's read");
            service.ReturnAfterPaste(lease).Should().Be(new ClipboardReturn(true, null));
            (await service.GetTextAsync()).Should().Be("windows-mcp P4 text again");
        }
        finally
        {
            if (saved is not null) await service.SetTextAsync(saved);
        }
    }

    [Fact]
    [Trait("Category", "UIAutomation")]
    public async Task SetTextAsync_then_GetTextAsync_roundtrips()
    {
        // Was Integration; P4 moved it here: it overwrites the real clipboard, which no unattended
        // run may do (and it was the suite's known clipboard flake).
        var service = new ClipboardService();
        var saved = await service.GetTextAsync();
        try
        {
            await service.SetTextAsync("hello windows-mcp test");
            (await service.GetTextAsync()).Should().Be("hello windows-mcp test");
        }
        finally
        {
            if (saved is not null) await service.SetTextAsync(saved);
        }
    }

    private const uint CfBitmap = 2;

    private static void SetBitmap()
    {
        var bitmap = CreateBitmap(1, 1, 1, 32, IntPtr.Zero);
        bitmap.Should().NotBe(IntPtr.Zero);
        OpenClipboard(IntPtr.Zero).Should().BeTrue("the attended run owns the clipboard");
        try
        {
            EmptyClipboard().Should().BeTrue();
            SetClipboardData(CfBitmap, bitmap).Should().NotBe(IntPtr.Zero, "the clipboard takes ownership of the bitmap");
        }
        finally
        {
            CloseClipboard();
        }
    }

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

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, IntPtr bits);
}
