using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using WindowsMcp.Services;
using WindowsMcp.Tests.Fixtures;
using Xunit;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// E-9: <see cref="FileSystemService.EditTextAsync"/> against real files in a fresh temp directory
/// (docs/design/E-9-file-edit-content-search.md, "Refused after looking at the file", "Encoding and
/// BOM", "The write"). The pure rules are pinned in <see cref="TextEditTests"/>; what is proved here
/// is what only a disk can show - the bytes on disk, the BOM, the attributes and streams a replace
/// keeps, and that every refusal, cancel and failure leaves the original byte-for-byte with no temp
/// file beside it. Nothing outside <c>_tmp</c> is touched.
/// </summary>
[Trait("Category", "Integration")]
public class FileSystemServiceEditTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "wmcp-edit-" + Guid.NewGuid().ToString("N"));

    public FileSystemServiceEditTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try
        {
            // Top level only: every file these tests make is directly under _tmp. A read-only file
            // would stop the recursive delete, and so would a junction left in the tree.
            foreach (var entry in new DirectoryInfo(_tmp).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                if (entry is DirectoryInfo { Attributes: var a } link && (a & FileAttributes.ReparsePoint) != 0)
                    link.Delete();
            }
            Directory.Delete(_tmp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort: Dispose must not throw; a leftover under the temp folder is all it costs
        }
        GC.SuppressFinalize(this);
    }

    private static FileSystemService Svc() => new();

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_tmp, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Write(string name, string text) => Write(name, new UTF8Encoding(false).GetBytes(text));

    private static byte[] Bytes(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>Every entry in the temp directory: a stray temp or backup (<c>~wmcp-&lt;hex&gt;.tmp</c> / <c>.bak</c>) beside the target shows up here.</summary>
    private string[] Entries() =>
        Directory.EnumerateFileSystemEntries(_tmp).Select(e => Path.GetFileName(e)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private void OnlyTheseEntries(params string[] names) =>
        Entries().Should().BeEquivalentTo(names, "a refused, cancelled or failed edit leaves no temp file beside the target");

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // ==== the edit itself ============================================================================

    /// <summary>
    /// "Bytes outside the replaced spans are never touched." The file mixes CRLF, a bare LF, a lone
    /// CR, trailing spaces, non-ASCII and an astral character, and has no final newline; the expected
    /// result is built from the original's own bytes either side of the span, so any normalisation
    /// anywhere else in the file fails the comparison.
    /// </summary>
    [Fact]
    public async Task EditTextAsync_changes_only_the_replaced_span()
    {
        const string Before = "# café \U0001F600  \r\n[server]\r\nport = 8080\nhost = a\rb  \r\nend";
        var original = new UTF8Encoding(false).GetBytes(Before);
        var path = Write("app.ini", original);

        var result = await Svc().EditTextAsync(path, "port = 8080", "port = 9090", replaceAll: false, "auto");

        var at = Before.IndexOf("port = 8080", StringComparison.Ordinal);
        var expected = Bytes(
            new UTF8Encoding(false).GetBytes(Before[..at]),
            "port = 9090"u8.ToArray(),
            new UTF8Encoding(false).GetBytes(Before[(at + "port = 8080".Length)..]));
        File.ReadAllBytes(path).Should().Equal(expected);

        result.Path.Should().Be(path);
        result.Replacements.Should().Be(1);
        result.FirstLine.Should().Be(3);
        result.Encoding.Should().Be("utf-8");
        result.Bom.Should().BeFalse();
        result.LineEndings.Should().Be("mixed");
        result.BytesBefore.Should().Be(original.Length);
        result.BytesAfter.Should().Be(expected.Length);
        OnlyTheseEntries("app.ini");
    }

    [Fact]
    public async Task EditTextAsync_with_replace_all_replaces_every_occurrence()
    {
        var path = Write("hosts.txt", "10.0.0.1 a\n10.0.0.1 b\n10.0.0.2 c\n");

        var result = await Svc().EditTextAsync(path, "10.0.0.1", "10.0.0.9", replaceAll: true, "auto");

        File.ReadAllText(path).Should().Be("10.0.0.9 a\n10.0.0.9 b\n10.0.0.2 c\n");
        result.Replacements.Should().Be(2);
        result.FirstLine.Should().Be(1);
        result.LineEndings.Should().Be("lf");
    }

    /// <summary>
    /// The case the note opens with: the model sends LF, the Windows config file has CRLF. The
    /// edit lands and the file is still CRLF throughout.
    /// </summary>
    [Fact]
    public async Task EditTextAsync_keeps_a_crlf_file_crlf_when_the_strings_use_lf()
    {
        var path = Write("web.config", "<a>\r\n  <b x=\"1\" />\r\n  <c />\r\n</a>\r\n");

        var result = await Svc().EditTextAsync(path, "  <b x=\"1\" />\n  <c />", "  <b x=\"2\" />\n  <c y=\"3\" />", false, "auto");

        File.ReadAllText(path).Should().Be("<a>\r\n  <b x=\"2\" />\r\n  <c y=\"3\" />\r\n</a>\r\n");
        result.LineEndings.Should().Be("crlf");
        result.FirstLine.Should().Be(2);
    }

    /// <summary>A name with spaces and non-ASCII characters is just a path.</summary>
    [Fact]
    public async Task EditTextAsync_edits_a_file_whose_name_has_spaces_and_unicode()
    {
        var path = Write("my conf ü 文件.ini", "a=1\n");

        await Svc().EditTextAsync(path, "a=1", "a=2", false, "auto");

        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("my conf ü 文件.ini");
    }

    // ==== encoding and BOM preserved =================================================================

    /// <summary>"The result is encoded with the same encoding, and has a BOM exactly when the original had one."</summary>
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16-be")]
    [InlineData("utf-32")]
    public async Task EditTextAsync_keeps_the_bom_and_the_encoding(string name)
    {
        Encoding enc = name switch
        {
            "utf-8" => new UTF8Encoding(true),
            "utf-16" => new UnicodeEncoding(false, true),
            "utf-16-be" => new UnicodeEncoding(true, true),
            _ => new UTF32Encoding(false, true),
        };
        var preamble = enc.GetPreamble();
        var path = Write("bom.txt", Bytes(preamble, enc.GetBytes("alpha\r\nbeta é\r\n")));

        // "ascii" contradicts every one of these BOMs: the BOM decides.
        var result = await Svc().EditTextAsync(path, "beta", "gamma", false, "ascii");

        File.ReadAllBytes(path).Should().Equal(Bytes(preamble, enc.GetBytes("alpha\r\ngamma é\r\n")));
        result.Encoding.Should().Be(name);
        result.Bom.Should().BeTrue();
        OnlyTheseEntries("bom.txt");
    }

    [Theory]
    [InlineData("auto", "utf-8")]
    [InlineData("utf-8", "utf-8")]
    [InlineData("utf-16", "utf-16")]
    [InlineData("ascii", "ascii")]
    [InlineData("latin1", "latin1")]
    public async Task EditTextAsync_writes_no_bom_where_there_was_none(string encoding, string expectedName)
    {
        Encoding enc = expectedName switch
        {
            "utf-16" => new UnicodeEncoding(false, false),
            "ascii" => Encoding.ASCII,
            "latin1" => Encoding.Latin1,
            _ => new UTF8Encoding(false),
        };
        var path = Write("nobom.txt", enc.GetBytes("key=old\n"));

        var result = await Svc().EditTextAsync(path, "old", "new", false, encoding);

        File.ReadAllBytes(path).Should().Equal(enc.GetBytes("key=new\n"));
        result.Bom.Should().BeFalse();
        result.Encoding.Should().Be(expectedName);
    }

    /// <summary>
    /// "latin1 → every byte is a character, so any single-byte legacy file can be edited without
    /// loss": E9 and FF are not valid UTF-8 on their own and must come back exactly.
    /// </summary>
    [Fact]
    public async Task EditTextAsync_as_latin1_keeps_every_high_byte()
    {
        var original = Bytes("name=caf"u8.ToArray(), [0xE9], "\r\nflag=1 "u8.ToArray(), [0xFF, 0xA0], "\r\n"u8.ToArray());
        var path = Write("legacy.ini", original);

        await Svc().EditTextAsync(path, "flag=1", "flag=0", false, "latin1");

        File.ReadAllBytes(path).Should().Equal(
            Bytes("name=caf"u8.ToArray(), [0xE9], "\r\nflag=0 "u8.ToArray(), [0xFF, 0xA0], "\r\n"u8.ToArray()));
    }

    /// <summary>
    /// "The bytes are not valid in the encoding → InvalidOperationException naming the encoding and
    /// saying which encoding values exist." The same legacy file read as auto (UTF-8) is refused,
    /// and nothing is rewritten with replacement characters.
    /// </summary>
    [Fact]
    public async Task EditTextAsync_refuses_bytes_that_are_not_valid_in_the_encoding_and_writes_nothing()
    {
        var original = Bytes("name=caf"u8.ToArray(), [0xE9], "\nflag=1\n"u8.ToArray());
        var path = Write("legacy.ini", original);

        var act = () => Svc().EditTextAsync(path, "flag=1", "flag=0", false, "auto");

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("utf-8").And.Contain("latin1");
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("legacy.ini");
    }

    /// <summary>"A new_string the encoding cannot represent ... is refused with nothing written."</summary>
    [Theory]
    [InlineData("ascii", "café")]
    [InlineData("latin1", "€")]
    public async Task EditTextAsync_refuses_a_new_string_the_encoding_cannot_represent(string encoding, string newString)
    {
        var original = "price=10\n"u8.ToArray();
        var path = Write("price.txt", original);

        var act = () => Svc().EditTextAsync(path, "10", newString, false, encoding);

        await act.Should().ThrowAsync<InvalidOperationException>();
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("price.txt");
    }

    /// <summary>
    /// The lone-surrogate half of the rule above, through the service. The code unit is an int and
    /// the string is built here: an attribute string is stored as UTF-8, so a lone surrogate in
    /// <c>[InlineData]</c> arrives as U+FFFD and the row would test nothing.
    /// </summary>
    [Theory]
    [InlineData("auto", 0xD800)]
    [InlineData("utf-16", 0xDC00)]
    public async Task EditTextAsync_refuses_a_new_string_with_a_lone_surrogate(string encoding, int codeUnit)
    {
        var enc = encoding == "utf-16" ? (Encoding)new UnicodeEncoding(false, false) : new UTF8Encoding(false);
        var original = enc.GetBytes("price=10\n");
        var path = Write("price.txt", original);
        var newString = "1" + (char)codeUnit;

        var act = () => Svc().EditTextAsync(path, "10", newString, false, encoding);

        await act.Should().ThrowAsync<InvalidOperationException>();
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("price.txt");
    }

    // ==== refused after looking at the file =========================================================

    [Fact]
    public async Task EditTextAsync_refuses_a_missing_file_naming_it_and_creates_nothing()
    {
        var path = Path.Combine(_tmp, "absent.ini");

        var act = () => Svc().EditTextAsync(path, "a", "b", false, "auto");

        (await act.Should().ThrowAsync<FileNotFoundException>()).Which.Message.Should().Contain(path);
        OnlyTheseEntries();
    }

    [Fact]
    public async Task EditTextAsync_refuses_a_directory()
    {
        var dir = Path.Combine(_tmp, "conf.d");
        Directory.CreateDirectory(dir);

        var act = () => Svc().EditTextAsync(dir, "a", "b", false, "auto");

        await act.Should().ThrowAsync<InvalidOperationException>();
        Directory.Exists(dir).Should().BeTrue();
        OnlyTheseEntries("conf.d");
    }

    /// <summary>
    /// "A symlink or other reparse point → InvalidOperationException saying to edit its target
    /// (replacing the file would replace the link)." File.Replace on the link swaps the link itself
    /// for a regular file: the target never changes and the link is gone.
    /// </summary>
    [FileSymlinkFact]
    public async Task EditTextAsync_refuses_a_file_symlink_saying_to_edit_its_target()
    {
        var target = Write("real.ini", "a=1\n");
        var link = Path.Combine(_tmp, "link.ini");
        File.CreateSymbolicLink(link, target);

        var act = () => Svc().EditTextAsync(link, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().ContainEquivalentOf("target");
        File.ReadAllText(target).Should().Be("a=1\n");
        (File.GetAttributes(link) & FileAttributes.ReparsePoint).Should().NotBe(0, "the link is still a link");
        OnlyTheseEntries("link.ini", "real.ini");
    }

    [JunctionFact]
    public async Task EditTextAsync_refuses_a_junction()
    {
        var target = Path.Combine(_tmp, "target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(_tmp, "junction");
        JunctionFactAttribute.TryCreateJunction(link, target, out var error).Should().BeTrue(error);

        var act = () => Svc().EditTextAsync(link, "a", "b", false, "auto");

        await act.Should().ThrowAsync<InvalidOperationException>();
        Directory.Exists(target).Should().BeTrue();
        OnlyTheseEntries("junction", "target");
    }

    /// <summary>"Larger than 16 MiB (TextEdit.MaxFileBytes) → InvalidOperationException naming the size and the cap."</summary>
    [Fact]
    public async Task EditTextAsync_refuses_a_file_over_16_MiB_naming_the_size_and_the_cap()
    {
        var path = Path.Combine(_tmp, "big.log");
        using (var fs = File.Create(path))
            fs.SetLength(TextEdit.MaxFileBytes + 1);
        var before = Sha(path);

        var act = () => Svc().EditTextAsync(path, "a", "b", false, "auto");

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain((TextEdit.MaxFileBytes + 1).ToString(), "the refusal names the file's size");
        (message.Contains("16 MiB", StringComparison.OrdinalIgnoreCase) || message.Contains(TextEdit.MaxFileBytes.ToString()))
            .Should().BeTrue($"the refusal names the cap; it said: {message}");
        Sha(path).Should().Be(before);
        OnlyTheseEntries("big.log");
    }

    [Fact]
    public void The_edit_size_cap_is_16_MiB()
    {
        TextEdit.MaxFileBytes.Should().Be(16L * 1024 * 1024);
    }

    /// <summary>"Larger than" 16 MiB: a file of exactly 16 MiB is edited.</summary>
    [Fact]
    public async Task EditTextAsync_edits_a_file_of_exactly_16_MiB()
    {
        var bytes = new byte[TextEdit.MaxFileBytes];
        Array.Fill(bytes, (byte)'x');
        "needle\n"u8.CopyTo(bytes);
        var path = Write("exact.log", bytes);

        var result = await Svc().EditTextAsync(path, "needle", "NEEDLE", false, "auto");

        result.Replacements.Should().Be(1);
        result.BytesBefore.Should().Be(TextEdit.MaxFileBytes);
        new FileInfo(path).Length.Should().Be(TextEdit.MaxFileBytes);
    }

    [Fact]
    public async Task EditTextAsync_refuses_zero_matches_naming_the_path_and_writes_nothing()
    {
        var original = "a=1\nb=2\n"u8.ToArray();
        var path = Write("ab.ini", original);
        var stages = new List<FileSystemService.Stage>();
        var svc = new FileSystemService { StageHook = (stage, _) => stages.Add(stage) };

        var act = () => svc.EditTextAsync(path, "c=3", "c=4", false, "auto");

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().ContainEquivalentOf("not found").And.Contain(path);
        File.ReadAllBytes(path).Should().Equal(original);
        stages.Where(s => s is FileSystemService.Stage.EditRead or FileSystemService.Stage.EditTempWritten)
            .Should().BeEmpty("a content refusal comes before anything is written - no temp file is ever started");
        OnlyTheseEntries("ab.ini");
    }

    [Fact]
    public async Task EditTextAsync_refuses_an_ambiguous_match_saying_how_many_and_writes_nothing()
    {
        var original = "x=1\nx=1\n"u8.ToArray();
        var path = Write("dup.ini", original);

        var act = () => Svc().EditTextAsync(path, "x=1", "x=2", false, "auto");

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("2").And.Contain("replace_all");
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("dup.ini");
    }

    [Fact]
    public async Task EditTextAsync_on_an_empty_file_finds_nothing_and_leaves_it_empty()
    {
        var path = Write("empty.txt", Array.Empty<byte>());

        var act = () => Svc().EditTextAsync(path, "a", "b", false, "auto");

        await act.Should().ThrowAsync<InvalidOperationException>();
        new FileInfo(path).Length.Should().Be(0);
        OnlyTheseEntries("empty.txt");
    }

    // ==== the write: refusals, cancellation, concurrent change =======================================

    /// <summary>"A read-only target is refused by Windows (UnauthorizedAccessException); it is not made writable."</summary>
    [Fact]
    public async Task EditTextAsync_refuses_a_read_only_file_and_leaves_it_read_only_and_unchanged()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("ro.ini", original);
        File.SetAttributes(path, FileAttributes.ReadOnly);

        var act = () => Svc().EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        (File.GetAttributes(path) & FileAttributes.ReadOnly).Should().NotBe(0, "the read-only bit is not cleared");
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("ro.ini");
    }

    [Fact]
    public async Task EditTextAsync_with_a_cancelled_token_does_nothing()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("c.ini", original);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => Svc().EditTextAsync(path, "a=1", "a=2", false, "auto", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("c.ini");
    }

    /// <summary>"Cancellation is honoured ... before the temp write."</summary>
    [Fact]
    public async Task A_cancel_after_the_read_writes_no_temp_file_and_leaves_the_original()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("c.ini", original);
        using var cts = new CancellationTokenSource();
        var stages = new List<FileSystemService.Stage>();
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                stages.Add(stage);
                if (stage == FileSystemService.Stage.EditRead) cts.Cancel();
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        stages.Where(s => s != FileSystemService.Stage.EditOpen)
            .Should().Equal([FileSystemService.Stage.EditRead], "the temp file is never written after the cancel");
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("c.ini");
    }

    /// <summary>
    /// "Cancellation is honoured ... before the replace. A cancel ... deletes the temp file." The hook
    /// also pins where the temp file is: beside the target, named <c>&lt;path&gt;.tmp.&lt;guid&gt;</c>,
    /// complete with the edited bytes.
    /// </summary>
    [Fact]
    public async Task A_cancel_before_the_replace_deletes_the_temp_file_and_leaves_the_original()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("c.ini", original);
        using var cts = new CancellationTokenSource();
        string? temp = null;
        byte[]? tempBytes = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten) return;
                temp = arg;
                tempBytes = File.ReadAllBytes(arg);
                cts.Cancel();
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        temp.Should().NotBeNull("the temp file was written before the replace");
        Path.GetDirectoryName(temp).Should().Be(_tmp, "the temp file is beside the target, so File.Replace stays on one volume");
        Path.GetFileName(temp).Should().MatchRegex(TempName, "PR #47 finding G: the temp name no longer grows with the target's name");
        tempBytes.Should().Equal("a=2\n"u8.ToArray());
        File.Exists(temp).Should().BeFalse("a cancel deletes the temp file");
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("c.ini");
    }

    /// <summary>
    /// "Immediately before the replace the target's length and last-write time are compared with
    /// what was read; if they changed, the edit is abandoned with an IOException ("changed while it
    /// was being edited"), nothing written." Another writer's content wins; the edit does not
    /// overwrite it.
    /// </summary>
    [Fact]
    public async Task A_file_that_grows_between_read_and_replace_is_refused_and_the_other_writer_wins()
    {
        var path = Write("race.ini", "a=1\n");
        var wroteConcurrently = false;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten) return;
                File.WriteAllText(path, "a=1\nb=2 from someone else\n");
                wroteConcurrently = true;
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=9", false, "auto");

        (await act.Should().ThrowAsync<IOException>()).Which.Message.Should().ContainEquivalentOf("changed while it was being edited");
        wroteConcurrently.Should().BeTrue("the service must not hold the target open in a way that blocks other writers - the scenario has to be real");
        File.ReadAllText(path).Should().Be("a=1\nb=2 from someone else\n");
        OnlyTheseEntries("race.ini");
    }

    /// <summary>The time half of the check: the same length, a different last-write time.</summary>
    [Fact]
    public async Task A_same_length_change_with_a_new_write_time_is_refused()
    {
        var path = Write("race.ini", "a=1\n");
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten) return;
                File.WriteAllText(path, "z=7\n");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=9", false, "auto");

        await act.Should().ThrowAsync<IOException>();
        File.ReadAllText(path).Should().Be("z=7\n");
        OnlyTheseEntries("race.ini");
    }

    /// <summary>The length half of the check: a longer file with its last-write time put back.</summary>
    [Fact]
    public async Task A_length_change_with_the_write_time_put_back_is_refused()
    {
        var path = Write("race.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten) return;
                File.WriteAllText(path, "a=1\nmore\n");
                File.SetLastWriteTimeUtc(path, stamp);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=9", false, "auto");

        await act.Should().ThrowAsync<IOException>();
        File.ReadAllText(path).Should().Be("a=1\nmore\n");
        OnlyTheseEntries("race.ini");
    }

    /// <summary>
    /// "A sharing violation is retried twice (50 ms, 100 ms) as file_write does." Another process
    /// (an editor, an indexer) holds the target open without delete sharing (FileShare.ReadWrite: the
    /// change check, which shares everything, can still read it; File.Replace cannot rename it). The
    /// holder is let go ~20 ms after the FIRST replace attempt - well inside the first retry delay -
    /// so that attempt meets the violation for certain, and the edit still lands on a retry.
    /// P2 review (lying test 1): the release used to be timed from EditTempWritten, so the holder
    /// could be gone before the first replace and the row passed without any retry; the replace
    /// attempts are now counted. The FileShare.None holder, which the check itself cannot open, is
    /// <see cref="An_exclusive_holder_that_lets_go_within_the_retries_does_not_fail_the_edit"/>.
    /// </summary>
    [Fact]
    public async Task A_sharing_violation_that_clears_is_retried_and_the_edit_lands()
    {
        var path = Write("busy.ini", "a=1\n");
        FileStream? holder = null;
        Task? release = null;
        var replaceAttempts = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditTempWritten && holder is null)
                    holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);   // no FileShare.Delete: File.Replace fails
                if (stage == FileSystemService.Stage.BeforeReplace && ++replaceAttempts == 1)
                    release = Task.Delay(20).ContinueWith(_ => holder!.Dispose(), TaskScheduler.Default);
            },
        };
        try
        {
            var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            release.Should().NotBeNull("the BeforeReplace stage is reached");
            await release!;
            replaceAttempts.Should().BeGreaterThanOrEqualTo(2, "the first replace met the sharing violation and was retried");
            result.Replacements.Should().Be(1);
            File.ReadAllText(path).Should().Be("a=2\n");
            OnlyTheseEntries("busy.ini");
        }
        finally
        {
            holder?.Dispose();
        }
    }

    /// <summary>
    /// "any failure deletes the temp file and leaves the original byte-for-byte": a target held for
    /// the whole call fails the replace on every attempt; the caller gets the IOException, the
    /// original is untouched and no temp file is left behind.
    /// </summary>
    [Fact]
    public async Task A_sharing_violation_that_never_clears_fails_with_the_original_intact_and_no_temp_file()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("busy.ini", original);
        FileStream? holder = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditTempWritten)
                    holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            },
        };
        try
        {
            var edit = svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            // "retried twice (50 ms, 100 ms)": a lasting violation gives up in well under a second.
            (await Task.WhenAny(edit, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(edit,
                "a sharing violation is retried twice, not until the other process lets go");
            var act = () => edit;
            await act.Should().ThrowAsync<IOException>();
        }
        finally
        {
            holder?.Dispose();
        }
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("busy.ini");
    }

    // ==== R2 decision 1: a failed replace never loses the file ======================================

    /// <summary>An IOException with the Win32 code in its HResult, as File.Replace throws one.</summary>
    private static IOException Win32Io(int code, string message) => new(message, unchecked((int)0x80070000) | code);

    private static async Task<Exception?> Record(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception ex) { return ex; }
    }

    // PR #47 finding G: sibling names independent of the target's name, so a near-255-character
    // file name can still be edited: <dir>\~wmcp-<16 hex>.tmp and <dir>\~wmcp-<16 hex>.bak.
    private const string TempName = @"^~wmcp-[0-9a-f]{16}\.tmp$";
    private const string BackupName = @"^~wmcp-[0-9a-f]{16}\.bak$";

    /// <summary>
    /// (a) Second review pass, decision A - REVERSES the round-2 row that expected the temp to be
    /// moved into place and the call to succeed. With a backup name every documented ReplaceFile
    /// failure leaves the target or the backup, so "no file at the path and no backup" means someone
    /// else deleted the target, and their deletion wins: the call throws an IOException saying the
    /// file was removed while it was being edited, naming the temp, which keeps the edited content;
    /// path stays absent; no retry (path is gone) and no backup litter.
    /// </summary>
    [Fact]
    public async Task A_target_removed_during_the_replace_is_not_recreated_and_the_error_names_the_temp()
    {
        var path = Write("r.ini", "a=1\n");
        var calls = 0;
        string? temp = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                temp = source;
                File.Delete(destination);
                throw Win32Io(1176, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowAsync<IOException>()).Which.Message;
        message.Should().MatchRegex("(?i)removed|deleted", "the error says the file was removed while it was being edited");
        message.Should().Contain(temp!, "and names the file that holds the edited content");
        calls.Should().Be(1, "path was gone after the first attempt, so there is no retry");
        File.Exists(path).Should().BeFalse("the recovery never recreates a file someone else deleted");
        File.ReadAllText(temp!).Should().Be("a=2\n", "the temp is left holding the edited content");
        OnlyTheseEntries(Path.GetFileName(temp!));
    }

    /// <summary>
    /// (b) The 1177 shape: the original was moved to the backup name, then the replace failed.
    /// "the backup is moved back to path when it exists". The backup name is &lt;path&gt;.bak.&lt;guid&gt;
    /// beside the target.
    /// </summary>
    [Fact]
    public async Task A_replace_that_moved_the_original_to_the_backup_and_failed_puts_the_original_back()
    {
        var path = Write("r.ini", "a=1\n");
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen ??= backup;
                File.Move(destination, backup ?? destination + ".lost");
                throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowAsync<IOException>();
        backupSeen.Should().NotBeNull("the replace is given a backup name, so the original always survives under some name");
        Path.GetDirectoryName(backupSeen).Should().Be(_tmp, "the backup is beside the target");
        Path.GetFileName(backupSeen).Should().MatchRegex(BackupName);
        File.ReadAllText(path).Should().Be("a=1\n", "the original is restored from the backup");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>(c) "on success the backup is deleted (best effort)".</summary>
    [Fact]
    public async Task A_successful_replace_uses_a_backup_beside_the_target_and_leaves_none()
    {
        var path = Write("r.ini", "a=1\n");
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen = backup;
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        File.ReadAllText(path).Should().Be("a=2\n");
        backupSeen.Should().NotBeNull();
        Path.GetFileName(backupSeen).Should().MatchRegex(BackupName);
        File.Exists(backupSeen!).Should().BeFalse("the backup is deleted once the replace has succeeded");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>(d) A sharing violation leaves path in place, so it is retried - through the seam.</summary>
    [Fact]
    public async Task A_sharing_violation_with_the_target_in_place_is_retried_through_the_replace_seam()
    {
        var path = Write("r.ini", "a=1\n");
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                if (++calls == 1)
                    throw Win32Io(32, "The process cannot access the file because it is being used by another process.");
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        calls.Should().Be(2);
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// (e) Decision A with a cancel requested in the same failure - REVERSES the round-2 row
    /// (success). Pinned as IOException, not OperationCanceledException: the exception being handled
    /// is the replace's own IOException; the token is observed only in the retry delay, which is not
    /// reached because path is gone; and the caller has to be told where the edited content is,
    /// which a bare cancel would hide.
    /// </summary>
    [Fact]
    public async Task A_cancel_with_a_replace_that_removed_the_target_still_reports_where_the_content_is()
    {
        var path = Write("r.ini", "a=1\n");
        using var cts = new CancellationTokenSource();
        var calls = 0;
        string? temp = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                temp = source;
                File.Delete(destination);
                cts.Cancel();
                throw Win32Io(1176, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto", cts.Token);

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().Contain(temp!);
        calls.Should().Be(1);
        File.Exists(path).Should().BeFalse();
        File.ReadAllText(temp!).Should().Be("a=2\n");
        OnlyTheseEntries(Path.GetFileName(temp!));
    }

    /// <summary>(e) A cancel during the retry delay after a sharing violation: the original stays, no temp, no backup.</summary>
    [Fact]
    public async Task A_cancel_during_the_retry_delay_leaves_the_original_and_no_litter()
    {
        var path = Write("r.ini", "a=1\n");
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                cts.Cancel();
                throw Win32Io(32, "The process cannot access the file because it is being used by another process.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1, "the cancel is honoured in the retry delay");
        File.ReadAllText(path).Should().Be("a=1\n");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// (f) Re-read against decision A: the temp is no longer moved, so a lock on it changes nothing -
    /// the IOException names the temp either way, and the temp (held here by another process) keeps
    /// the edited content. Kept as the "another process holds the temp" variant of row (a).
    /// </summary>
    [Fact]
    public async Task When_nothing_can_be_put_back_the_error_names_the_file_holding_the_content()
    {
        var path = Write("r.ini", "a=1\n");
        FileStream? held = null;
        string? temp = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                temp = source;
                File.Delete(destination);
                held ??= new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
                throw Win32Io(1176, "Unable to move the replacement file to the file to be replaced.");
            },
        };
        try
        {
            var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            var message = (await act.Should().ThrowAsync<IOException>()).Which.Message;
            temp.Should().NotBeNull("the replace seam was called");
            message.Should().Contain(temp!, "the content survives only in the temp file, and the caller is told where");
        }
        finally
        {
            held?.Dispose();
        }
        File.ReadAllText(temp!).Should().Be("a=2\n", "the temp is not deleted while path is missing");
    }

    /// <summary>
    /// The other restore that can fail: the original went to the backup name (1177 shape) and the
    /// backup cannot be moved back. The message names the backup - the file holding the content.
    /// </summary>
    [Fact]
    public async Task When_the_backup_cannot_be_put_back_the_error_names_the_backup()
    {
        var path = Write("r.ini", "a=1\n");
        FileStream? held = null;
        string? backupSeen = null;
        string? temp = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen = backup;
                temp = source;
                File.Move(destination, backup!);
                held ??= new FileStream(backup!, FileMode.Open, FileAccess.Read, FileShare.None);
                throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
            },
        };
        try
        {
            var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            var message = (await act.Should().ThrowAsync<IOException>()).Which.Message;
            message.Should().Contain(backupSeen!, "the original survives only under the backup name, and the caller is told where");
        }
        finally
        {
            held?.Dispose();
        }
        File.ReadAllText(backupSeen!).Should().Be("a=1\n", "nothing is deleted while path is missing");
        File.ReadAllText(temp!).Should().Be("a=2\n", "the temp is deleted only once path exists - the edit survives too");
    }

    /// <summary>
    /// A replace that loses both files (path removed and the temp gone with it) cannot be recovered;
    /// the call must still fail - never report an edit that is nowhere.
    /// </summary>
    [Fact]
    public async Task A_replace_that_loses_both_files_is_reported_as_a_failure()
    {
        var path = Write("r.ini", "a=1\n");
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                File.Delete(destination);
                File.Delete(source);
                throw Win32Io(1176, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowAsync<IOException>();
    }

    /// <summary>
    /// GREEN round 2 finding. "if they changed, the edit is abandoned with an IOException, nothing
    /// written". When the change is that someone DELETED the target, path is missing, the replace
    /// never started, and the cleanup ("nothing is deleted unless a file is at the path") keeps the
    /// temp: a &lt;path&gt;.tmp.&lt;guid&gt; with the edited content is left where the deleted file was.
    /// The keep-the-temp rule is for a replace that removed the original; here nothing of ours
    /// touched it.
    /// </summary>
    [Fact]
    public async Task A_target_deleted_while_being_edited_is_refused_and_leaves_no_temp_file()
    {
        var path = Write("gone.ini", "a=1\n");
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditTempWritten) File.Delete(path);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowAsync<IOException>()).Which.Message.Should().ContainEquivalentOf("changed while it was being edited");
        File.Exists(path).Should().BeFalse("the other party's delete wins, as any other concurrent change does");
        OnlyTheseEntries();
    }

    /// <summary>
    /// A file another process holds with no sharing: the link count cannot be read (it is null, and
    /// the edit proceeds), and the read then fails - an IOException about access, not a hard-link
    /// refusal, with nothing written.
    /// </summary>
    [Fact]
    public async Task A_file_held_without_sharing_is_refused_by_the_read_not_as_a_hard_link()
    {
        var path = Write("locked.ini", "a=1\n");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var act = () => Svc().EditTextAsync(path, "a=1", "a=2", false, "auto");

            (await act.Should().ThrowAsync<IOException>()).Which.Message.Should().NotMatchRegex("(?i)hard[- ]?link");
        }
        File.ReadAllText(path).Should().Be("a=1\n");
        OnlyTheseEntries("locked.ini");
    }

    // ==== PR #47 finding 1: every retry re-checks the target ==========================================

    private static string ChangedMessage(string path) =>
        $"File '{path}' changed while it was being edited; nothing was written. Read it again and retry the edit.";

    private static IOException SharingViolation() =>
        Win32Io(32, "The process cannot access the file because it is being used by another process.");

    /// <summary>
    /// R1/R2: the length + last-write check ran once, before the retry loop. A sharing violation on
    /// attempt 1, another writer during the delay, and the retry replaced their newer content with
    /// the stale edit. Now the target is re-checked before every attempt: a change is the existing
    /// "changed while it was being edited" refusal, ReplaceFile is not called again, the other
    /// writer's bytes stay, and no temp or backup is left. This row: the new content is LONGER.
    /// </summary>
    [Fact]
    public async Task A_target_rewritten_during_the_retry_delay_is_not_overwritten_by_the_stale_edit()
    {
        var path = Write("r.ini", "a=1\n");
        var theirs = "a=1\nb=2 written during the retry delay\n"u8.ToArray();
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                if (++calls == 1)
                {
                    File.WriteAllBytes(destination, theirs);
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        calls.Should().Be(1, "a changed target is refused before ReplaceFile is called again");
        File.ReadAllBytes(path).Should().Equal(theirs, "the other writer's content is kept byte for byte");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>R1/R2, the time half: the same LENGTH, a later last-write time.</summary>
    [Fact]
    public async Task A_same_length_rewrite_during_the_retry_delay_is_not_overwritten_by_the_stale_edit()
    {
        var path = Write("r.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                if (++calls == 1)
                {
                    File.WriteAllBytes(destination, theirs);
                    File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddHours(1));
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        calls.Should().Be(1);
        File.ReadAllBytes(path).Should().Equal(theirs);
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// R3: the re-check runs before EVERY retry: attempt 1 fails with the target untouched, attempt
    /// 2 fails and the target changes - refused, no third call.
    /// </summary>
    [Fact]
    public async Task A_target_rewritten_before_the_second_retry_is_refused_without_a_third_call()
    {
        var path = Write("r.ini", "a=1\n");
        var theirs = "a=1\nb=2 written before the second retry\n"u8.ToArray();
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                if (calls == 1) throw SharingViolation();
                if (calls == 2)
                {
                    File.WriteAllBytes(destination, theirs);
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        calls.Should().Be(2, "the change after attempt 2 is caught before attempt 3");
        File.ReadAllBytes(path).Should().Equal(theirs);
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// R1, the length half on its own: during the delay the target grows but its last-write time is
    /// put back, so only the length says it changed. (Every other "rewrite" row also moves the time,
    /// so without this row the re-check could drop its length test and stay green.)
    /// </summary>
    [Fact]
    public async Task A_longer_rewrite_with_the_write_time_put_back_during_the_retry_delay_is_refused()
    {
        var path = Write("r.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var theirs = "a=1\nmore\n"u8.ToArray();
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                if (++calls == 1)
                {
                    File.WriteAllBytes(destination, theirs);
                    File.SetLastWriteTimeUtc(destination, stamp);
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        calls.Should().Be(1);
        File.ReadAllBytes(path).Should().Equal(theirs);
        OnlyTheseEntries("r.ini");
    }

    /// <summary>R4 (unchanged): three sharing violations with the target untouched still surface the IOException, original intact.</summary>
    [Fact]
    public async Task Three_sharing_violations_with_the_target_untouched_still_surface_the_ioexception()
    {
        var path = Write("r.ini", "a=1\n");
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                throw SharingViolation();
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().Contain("being used by another process");
        calls.Should().Be(3, "the first attempt and two retries");
        File.ReadAllText(path).Should().Be("a=1\n");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// R4 (unchanged): a target that vanishes DURING the retry delay is not retried and not recreated
    /// (decision A). The deletion comes from another thread 5 ms into the 50 ms delay - the catch
    /// filter has already seen the file - so only a re-check after the delay can notice it. The call
    /// fails naming the temp, which keeps the edited content; path stays absent.
    /// </summary>
    [Fact]
    public async Task A_target_that_vanishes_during_the_retry_delay_is_not_retried_or_recreated()
    {
        var path = Write("r.ini", "a=1\n");
        var calls = 0;
        string? temp = null;
        Thread? deleter = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                temp = source;
                if (calls == 1)
                {
                    deleter = new Thread(() => { Thread.Sleep(5); File.Delete(destination); }) { IsBackground = true };
                    deleter.Start();
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowAsync<IOException>()).Which.Message;
        deleter!.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
        calls.Should().Be(1, "a target that is gone after the delay is not replaced again");
        File.Exists(path).Should().BeFalse("the recovery never recreates a file someone else deleted");
        message.Should().Contain(temp!, "the caller is told where the edited content is");
        File.ReadAllText(temp!).Should().Be("a=2\n");
    }

    // ==== PR #47 finding 2: the edited size is bounded, in 64 bits ======================================

    /// <summary>
    /// R7: the cap is also on the ENCODED result. A UTF-16 file of about 2 MiB whose edit makes
    /// 9,437,185 characters - under the 16 MiB character cap - encodes to 18,874,372 bytes (BOM
    /// included): refused naming the path, the byte count and the limit; file unchanged, no litter.
    /// </summary>
    [Fact]
    public async Task An_edit_whose_encoded_result_exceeds_16_MiB_is_refused_and_nothing_is_written()
    {
        var enc = new UnicodeEncoding(false, true);
        var original = enc.GetPreamble().Concat(enc.GetBytes("n" + new string('a', 1 << 20))).ToArray();
        var path = Write("big16.txt", original);
        var before = Sha(path);

        var act = () => Svc().EditTextAsync(path, "a", new string('a', 9), replaceAll: true, "auto");

        var message = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain(path);
        var compact = System.Text.RegularExpressions.Regex.Replace(message, @"(?<=\d)[,.\u00a0\u202f ](?=\d{3}\b)", "");
        (compact.Contains("18874372") || compact.Contains("18874370")).Should().BeTrue($"the refusal names the encoded size; it said: {message}");
        (compact.Contains("16777216") || message.Contains("16 MiB", StringComparison.OrdinalIgnoreCase)).Should().BeTrue($"and the limit; it said: {message}");
        Sha(path).Should().Be(before);
        OnlyTheseEntries("big16.txt");
    }

    /// <summary>
    /// R7 at the byte boundary. A file of exactly 16 MiB of ASCII where the edit swaps one ASCII
    /// character for "é" (two bytes in UTF-8): the character count stays at the cap, so only the
    /// encoded-size check can refuse it - one byte over, refused, file unchanged. (The exactly-16-MiB
    /// edit row is the other side of the boundary: allowed.)
    /// </summary>
    [Fact]
    public async Task An_edit_that_encodes_one_byte_over_16_MiB_is_refused()
    {
        var bytes = new byte[TextEdit.MaxFileBytes];
        Array.Fill(bytes, (byte)'x');
        "needle\n"u8.CopyTo(bytes);
        var path = Write("edge.log", bytes);
        var before = Sha(path);

        var act = () => Svc().EditTextAsync(path, "needle", "needl\u00e9", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain(path).And.Contain((TextEdit.MaxFileBytes + 1).ToString());
        Sha(path).Should().Be(before);
        OnlyTheseEntries("edge.log");
    }

    // ==== PR #47 finding A: the size cap holds for the file that is actually opened ===================

    /// <summary>"a=1\n" followed by 'x' padding to exactly <paramref name="length"/> bytes.</summary>
    private static byte[] Padded(long length)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)'x');
        "a=1\n"u8.CopyTo(bytes);
        return bytes;
    }

    /// <summary>
    /// A1: the 16 MiB check ran on a FileInfo, then File.ReadAllBytesAsync read whatever was there
    /// when it opened. A file that grows past the cap in between was read whole. Grown inside the
    /// EditOpen hook (the moment before the open) to 16 MiB + 1: the existing size refusal, naming the
    /// actual byte count; the grown content stays byte for byte; nothing left beside it. The edit
    /// shrinks the file, so today's code - which reads it - lands the edit instead of refusing.
    /// </summary>
    [Fact]
    public async Task A_file_grown_past_16_MiB_just_before_the_open_is_refused_with_the_size_refusal()
    {
        var path = Write("grow.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var grown = Padded(TextEdit.MaxFileBytes + 1);
        var grownSha = Convert.ToHexString(SHA256.HashData(grown));
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.EditOpen) return;
                File.WriteAllBytes(arg, grown);
                File.SetLastWriteTimeUtc(arg, stamp);   // only the size says it changed
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1\n", "", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain($"File '{path}' is {TextEdit.MaxFileBytes + 1} bytes",
            "the size refusal names the size of the file that was opened, not the one checked earlier");
        message.Should().Contain("16 MiB");
        Sha(path).Should().Be(grownSha, "the grown file is not touched");
        OnlyTheseEntries("grow.ini");
    }

    /// <summary>
    /// A2 (guard, the last-write time put back): a file changed just before the open but still under
    /// the cap is edited from the content that was read, and bytesBefore is that content's length.
    /// </summary>
    [Fact]
    public async Task A_file_changed_under_the_cap_just_before_the_open_is_edited_from_what_was_read()
    {
        var path = Write("chg.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.EditOpen) return;
                File.WriteAllText(arg, "a=1\nb=2\n");
                File.SetLastWriteTimeUtc(arg, stamp);
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        File.ReadAllText(path).Should().Be("a=2\nb=2\n");
        result.BytesBefore.Should().Be(8, "bytesBefore is the length of what was read");
        OnlyTheseEntries("chg.ini");
    }

    /// <summary>
    /// A2 (the ordinary case: the change moves the last-write time). "the read and the size come from
    /// one handle": what was read IS the file as it was opened, so it is edited from that content.
    /// RED TODAY for a different reason than A1: the change check's baseline (length and last-write
    /// time) is taken from a FileInfo BEFORE the open, so a change before the open - which the read
    /// already includes - is refused as "changed while it was being edited". This row passes only if
    /// the baseline is taken from the opened handle too. (If refusing here is preferred, say so and
    /// this row flips to expecting the IOException.)
    /// </summary>
    [Fact]
    public async Task A_file_changed_just_before_the_open_with_a_new_write_time_is_edited_from_what_was_read()
    {
        var path = Write("chg.ini", "a=1\n");
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.EditOpen) return;
                File.WriteAllText(arg, "a=1\nb=2\n");
                File.SetLastWriteTimeUtc(arg, DateTime.UtcNow.AddMinutes(5));
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        File.ReadAllText(path).Should().Be("a=2\nb=2\n");
        result.BytesBefore.Should().Be(8);
        OnlyTheseEntries("chg.ini");
    }

    /// <summary>
    /// A3 (guard): grown just before the open to EXACTLY 16 MiB, last-write time put back - not over
    /// the cap, so it is still edited.
    /// </summary>
    [Fact]
    public async Task A_file_grown_to_exactly_16_MiB_just_before_the_open_is_still_edited()
    {
        var path = Write("edge.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.EditOpen) return;
                File.WriteAllBytes(arg, Padded(TextEdit.MaxFileBytes));
                File.SetLastWriteTimeUtc(arg, stamp);
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        result.BytesBefore.Should().Be(TextEdit.MaxFileBytes);
        new FileInfo(path).Length.Should().Be(TextEdit.MaxFileBytes);
        OnlyTheseEntries("edge.ini");
    }

    // ==== PR #47 finding D: a hard link added during the edit ==========================================

    private static string HardLinkRefusal(string path) => $"File '{path}' has 2 hard links";

    /// <summary>
    /// D1: the link count was checked once, before the read. A second name created while the temp
    /// is written (the EditTempWritten hook) must still be refused - the replace would split the two
    /// names - with the existing refusal, nothing written, ReplaceFile never called, no litter.
    /// </summary>
    [Fact]
    public async Task A_hard_link_added_while_the_temp_is_written_is_refused_before_the_replace()
    {
        var first = Write("first.ini", "x=1\n");
        var second = Path.Combine(_tmp, "second.ini");
        var calls = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditTempWritten) HardLink(second, first);
            },
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(first, "x=1", "x=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Contain(HardLinkRefusal(first));
        calls.Should().Be(0, "the replace is never attempted on a file that now has two names");
        File.ReadAllText(first).Should().Be("x=1\n");
        File.ReadAllText(second).Should().Be("x=1\n");
        OnlyTheseEntries("first.ini", "second.ini");
    }

    /// <summary>
    /// D2: a link created during a sharing violation (attempt 1 adds it, then fails): after the wait
    /// the same refusal, no second ReplaceFile call. A new link does not move the length or the
    /// last-write time, so the existing re-check after the delay does not see it.
    /// </summary>
    [Fact]
    public async Task A_hard_link_added_during_a_sharing_violation_is_refused_without_a_second_attempt()
    {
        var first = Write("first.ini", "x=1\n");
        var second = Path.Combine(_tmp, "second.ini");
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                if (++calls == 1)
                {
                    HardLink(second, destination);
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(first, "x=1", "x=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Contain(HardLinkRefusal(first));
        calls.Should().Be(1);
        File.ReadAllText(first).Should().Be("x=1\n");
        File.ReadAllText(second).Should().Be("x=1\n");
        OnlyTheseEntries("first.ini", "second.ini");
    }

    /// <summary>D3 (guard): no link added - the edit lands through one replace.</summary>
    [Fact]
    public async Task Without_a_new_link_the_edit_lands_through_one_replace()
    {
        var path = Write("one.ini", "x=1\n");
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        await svc.EditTextAsync(path, "x=1", "x=2", false, "auto");

        calls.Should().Be(1);
        File.ReadAllText(path).Should().Be("x=2\n");
        OnlyTheseEntries("one.ini");
    }

    // ==== PR #47 finding E: the recovery never deletes the only copy of the original ====================

    /// <summary>
    /// E1: the replace moved the original to the backup name, someone else wrote a NEW file at the
    /// path, and the replace failed. The re-check sees a changed file; the old cleanup then saw "a
    /// file is at the path" and deleted the backup - the only copy of the original. Now the backup is
    /// kept, the IOException names it and says the original is there, the other writer's file stays,
    /// and the temp goes.
    /// </summary>
    [Fact]
    public async Task A_new_file_at_the_path_after_the_original_went_to_the_backup_keeps_the_backup()
    {
        var path = Write("r.ini", "a=1\n");
        var theirs = "a different, longer file\n"u8.ToArray();
        string? backupSeen = null, temp = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen ??= backup;
                temp = source;
                File.Move(destination, backup!);
                File.WriteAllBytes(destination, theirs);
                throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
        message.Should().Contain(backupSeen!, "the caller is told where the original is");
        message.Should().MatchRegex("(?i)original");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n", "the backup is the only copy of the original: it is not deleted");
        File.ReadAllBytes(path).Should().Equal(theirs, "the other writer's file stays");
        File.Exists(temp!).Should().BeFalse("the temp is ours alone and goes");
        OnlyTheseEntries("r.ini", Path.GetFileName(backupSeen!));
    }

    /// <summary>E2: the new file has the SAME length as the original and a later last-write time - the backup is kept all the same.</summary>
    [Fact]
    public async Task A_same_length_new_file_at_the_path_after_the_original_went_to_the_backup_keeps_the_backup()
    {
        var path = Write("r.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        string? backupSeen = null, temp = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen ??= backup;
                temp = source;
                File.Move(destination, backup!);
                File.WriteAllBytes(destination, theirs);
                File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddHours(1));
                throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().Contain(backupSeen!);
        File.ReadAllText(backupSeen!).Should().Be("a=1\n");
        File.ReadAllBytes(path).Should().Equal(theirs);
        File.Exists(temp!).Should().BeFalse();
        OnlyTheseEntries("r.ini", Path.GetFileName(backupSeen!));
    }

    /// <summary>
    /// E1b: the new file at the path has a different LENGTH but carries the original's last-write
    /// time. "The original" is length AND last-write time; a matching time alone is not enough to
    /// delete the backup.
    /// </summary>
    [Fact]
    public async Task A_longer_new_file_with_the_original_write_time_after_the_original_went_to_the_backup_keeps_the_backup()
    {
        var path = Write("r.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var theirs = "a=1\nand more\n"u8.ToArray();
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen ??= backup;
                File.Move(destination, backup!);
                File.WriteAllBytes(destination, theirs);
                File.SetLastWriteTimeUtc(destination, stamp);
                throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().Contain(backupSeen!);
        File.ReadAllText(backupSeen!).Should().Be("a=1\n");
        File.ReadAllBytes(path).Should().Equal(theirs);
        OnlyTheseEntries("r.ini", Path.GetFileName(backupSeen!));
    }

    /// <summary>
    /// PR #47 finding H, H1: a DIFFERENT file with the original's length AND last-write time (a
    /// timestamp-preserving copy) at the path. Length + last-write time said "this is the original"
    /// and the backup - the only copy of the original - was deleted. The backup is deleted only when
    /// the file at the path has exactly the original bytes. (Attempt 1 moves the original aside and
    /// fails; the other writer's file passes the re-check, so attempts 2 and 3 run and fail too.)
    /// </summary>
    [Fact]
    public async Task A_same_length_same_time_different_file_at_the_path_keeps_the_backup()
    {
        var path = Write("r.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var theirs = "z=9\n"u8.ToArray();
        string? backupSeen = null, temp = null;
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                temp = source;
                if (++calls == 1)
                {
                    backupSeen = backup;
                    File.Move(destination, backup!);
                    File.WriteAllBytes(destination, theirs);
                    File.SetLastWriteTimeUtc(destination, stamp);
                    throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
                }
                throw SharingViolation();
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
        message.Should().Contain(backupSeen!).And.MatchRegex("(?i)original");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n", "same length and same time is not the same file");
        File.ReadAllBytes(path).Should().Equal(theirs);
        File.Exists(temp!).Should().BeFalse();
        OnlyTheseEntries("r.ini", Path.GetFileName(backupSeen!));
    }

    /// <summary>
    /// H2: the content rule in the other direction - the original never left the path, only its
    /// last-write time moved (the seam touches it and leaves a stray backup COPY). Content identical,
    /// so the copy is litter and is deleted; the surfaced error is the re-check's "changed while it
    /// was being edited". Red under the metadata rule, which keeps the copy and reports it.
    /// </summary>
    [Fact]
    public async Task A_stray_backup_copy_beside_the_original_with_a_moved_write_time_is_deleted()
    {
        var path = Write("r.ini", "a=1\n");
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                backupSeen = backup;
                File.Copy(destination, backup!, overwrite: true);
                File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddHours(1));
                throw SharingViolation();
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        File.ReadAllText(path).Should().Be("a=1\n");
        File.Exists(backupSeen!).Should().BeFalse("the file at the path has exactly the original bytes, so the copy is litter");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// H3: the file at the path cannot be read during the recovery (another process holds it with no
    /// sharing until after the call): "any failure to read the file at the path -> the backup is kept
    /// and reported". Deterministic: the handle is held by the test for the whole call. The other
    /// file has the original's length and time, so the metadata rule deletes the backup today.
    /// </summary>
    [Fact]
    public async Task An_unreadable_file_at_the_path_keeps_the_backup()
    {
        var path = Write("r.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var theirs = "z=9\n"u8.ToArray();
        string? backupSeen = null, temp = null;
        FileStream? held = null;
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                temp = source;
                if (++calls == 1)
                {
                    backupSeen = backup;
                    File.Move(destination, backup!);
                    File.WriteAllBytes(destination, theirs);
                    File.SetLastWriteTimeUtc(destination, stamp);
                    held = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None);
                    throw Win32Io(1177, "Unable to move the replacement file to the file to be replaced.");
                }
                throw SharingViolation();
            },
        };
        string message;
        try
        {
            var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
        }
        finally
        {
            held?.Dispose();
        }
        message.Should().Contain(backupSeen!, "a file that cannot be compared is not assumed to be the original");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n");
        File.ReadAllBytes(path).Should().Equal(theirs);
        File.Exists(temp!).Should().BeFalse();
        OnlyTheseEntries("r.ini", Path.GetFileName(backupSeen!));
    }

    /// <summary>
    /// E3 (guard): a stray backup COPY while the original never left the path (same length, same
    /// last-write time) is just litter: three sharing violations surface the IOException, the
    /// original is intact, and the copy is deleted.
    /// </summary>
    [Fact]
    public async Task A_stray_backup_copy_beside_an_untouched_original_is_deleted()
    {
        var path = Write("r.ini", "a=1\n");
        var calls = 0;
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                calls++;
                backupSeen = backup;
                File.Copy(destination, backup!, overwrite: true);
                throw SharingViolation();
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().Contain("being used by another process");
        calls.Should().Be(3);
        File.ReadAllText(path).Should().Be("a=1\n");
        File.Exists(backupSeen!).Should().BeFalse("a copy beside an untouched original is litter");
        OnlyTheseEntries("r.ini");
    }

    // ==== PR #47 finding G: sibling names do not grow with the target's name ===========================

    /// <summary>
    /// G1/G2: "&lt;name&gt;.tmp.&lt;32 hex&gt;" made a 250-character file name 287 characters - over
    /// the 255 a file name may have - so the temp could not be created and the file could not be
    /// edited. With "~wmcp-&lt;16 hex&gt;.tmp" any name the file system accepts can be edited.
    /// </summary>
    [Theory]
    [InlineData(250)]
    [InlineData(255)]
    public async Task A_file_whose_name_is_near_the_255_character_limit_can_be_edited(int length)
    {
        var name = new string('n', length - 4) + ".ini";
        var path = Write(name, "a=1\n");

        await Svc().EditTextAsync(path, "a=1", "a=2", false, "auto");

        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries(name);
    }

    /// <summary>G3: the temp and the backup are siblings of the target named ~wmcp-&lt;16 hex&gt; with the same hex.</summary>
    [Fact]
    public async Task The_temp_and_backup_are_named_wmcp_with_the_same_hex_beside_the_target()
    {
        var path = Write("r.ini", "a=1\n");
        string? tempSeen = null, sourceSeen = null, backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage == FileSystemService.Stage.EditTempWritten) tempSeen = arg;
            },
            ReplaceFile = (source, destination, backup) =>
            {
                sourceSeen = source;
                backupSeen = backup;
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        Path.GetDirectoryName(tempSeen).Should().Be(_tmp);
        Path.GetFileName(tempSeen).Should().MatchRegex(TempName);
        sourceSeen.Should().Be(tempSeen);
        Path.GetDirectoryName(backupSeen).Should().Be(_tmp);
        Path.GetFileName(backupSeen).Should().MatchRegex(BackupName);
        Path.GetFileNameWithoutExtension(backupSeen).Should().Be(Path.GetFileNameWithoutExtension(tempSeen), "the same 16 hex in both");
        OnlyTheseEntries("r.ini");
    }

    // ==== R2 decision 2: no stray \r on disk ===========================================================

    [Fact]
    public async Task Deleting_an_lf_led_line_from_a_crlf_file_leaves_no_stray_cr_on_disk()
    {
        var path = Write("crlf.ini", "a\r\nfoo\r\nb");

        await Svc().EditTextAsync(path, "\nfoo", "", false, "auto");

        File.ReadAllBytes(path).Should().Equal("a\r\nb"u8.ToArray());
    }

    // ==== R2 decision 3: the temp file is as private as the target ===================================

    private static (bool Protected, string[] Rules) Dacl(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        return (security.AreAccessRulesProtected,
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Select(r => $"{r.IdentityReference}|{r.FileSystemRights}|{r.AccessControlType}|inherited={r.IsInherited}")
                .OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// "The temp is created with the target's DACL ... so the edited content of a file with a
    /// restrictive explicit ACL is never briefly readable through the folder's inherited ACL." The
    /// target allows only the current user, protected from inheritance; the temp folder's inherited
    /// ACL is broader. Compared as rule sets plus the protection flag (SDDL flag bits such as AI can
    /// differ between a DACL set afterwards and one given at creation).
    /// </summary>
    [Fact]
    public async Task The_temp_file_has_the_targets_dacl_and_the_target_keeps_it()
    {
        var path = Write("secret.ini", "token=1\n");
        var restrictive = new FileSecurity();
        restrictive.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        restrictive.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(restrictive);
        try
        {
            var target = Dacl(path);
            target.Protected.Should().BeTrue("precondition");
            target.Rules.Should().ContainSingle("precondition: only the current user");
            (bool Protected, string[] Rules)? atTemp = null;
            var svc = new FileSystemService
            {
                StageHook = (stage, arg) =>
                {
                    if (stage == FileSystemService.Stage.EditTempWritten) atTemp = Dacl(arg);
                },
            };

            await svc.EditTextAsync(path, "token=1", "token=2", false, "auto");

            atTemp.Should().NotBeNull("the hook saw the temp file");
            atTemp!.Value.Protected.Should().BeTrue("the temp does not inherit the folder's ACL");
            atTemp.Value.Rules.Should().Equal(target.Rules, "the edited content is never readable through the folder's ACL");
            var after = Dacl(path);
            after.Protected.Should().BeTrue();
            after.Rules.Should().Equal(target.Rules, "the target keeps its DACL");
            File.ReadAllText(path).Should().Be("token=2\n");
        }
        finally
        {
            if (File.Exists(path))
            {
                var open = new FileSecurity();
                open.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                new FileInfo(path).SetAccessControl(open);
            }
        }
    }

    // ==== R2 decision 5: auto does not guess UTF-16 ====================================================

    /// <summary>A one-character old_string WOULD match ("a" is in "a\0=\01\0..."): the refusal comes first.</summary>
    [Fact]
    public async Task Bomless_utf16_under_auto_is_refused_even_when_old_string_would_match()
    {
        var original = new UnicodeEncoding(false, false).GetBytes("a=1\n");
        var path = Write("u16.ini", original);

        var act = () => Svc().EditTextAsync(path, "a", "b", false, "auto");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("utf-16");
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("u16.ini");
    }

    [Fact]
    public async Task An_explicit_utf8_edits_a_file_with_a_nul_in_it()
    {
        var path = Write("nul.ini", "a=1\0x\n"u8.ToArray());

        await Svc().EditTextAsync(path, "a=1", "a=2", false, "utf-8");

        File.ReadAllBytes(path).Should().Equal("a=2\0x\n"u8.ToArray());
    }

    [Fact]
    public async Task An_explicit_utf16_edits_bomless_utf16()
    {
        var enc = new UnicodeEncoding(false, false);
        var path = Write("u16.ini", enc.GetBytes("a=1\n"));

        await Svc().EditTextAsync(path, "a=1", "a=2", false, "utf-16");

        File.ReadAllBytes(path).Should().Equal(enc.GetBytes("a=2\n"));
    }

    // ==== identity kept by File.Replace ==============================================================

    /// <summary>
    /// R2 decision 8 (from the GREEN finding): File.Replace gives the path a new file record, so a
    /// hard-linked file's other names would keep the old content. "A target with more than one hard
    /// link is refused with InvalidOperationException naming the link count, nothing written." Three
    /// names, so the count in the message is distinctive. A single-link file is every other row here.
    /// </summary>
    [Fact]
    public async Task A_hard_linked_file_is_refused_naming_the_link_count_and_nothing_is_written()
    {
        var first = Write("first.ini", "x=1\n");
        var second = Path.Combine(_tmp, "second.ini");
        var third = Path.Combine(_tmp, "third.ini");
        HardLink(second, first);
        HardLink(third, first);

        var act = () => Svc().EditTextAsync(first, "x=1", "x=2", false, "auto");

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().MatchRegex(@"(?i)hard[- ]?link", "the refusal says why");
        message.Should().MatchRegex(@"\b3\b", "and names the link count");
        File.ReadAllText(first).Should().Be("x=1\n");
        File.ReadAllText(second).Should().Be("x=1\n");
        File.ReadAllText(third).Should().Be("x=1\n");
        OnlyTheseEntries("first.ini", "second.ini", "third.ini");
    }

    /// <summary>
    /// A file that already has a second name is refused before it is opened: no read, no temp
    /// written (the later re-checks catch a link added DURING the edit; this one never starts it).
    /// </summary>
    [Fact]
    public async Task A_hard_linked_file_is_refused_before_it_is_read()
    {
        var first = Write("first.ini", "x=1\n");
        HardLink(Path.Combine(_tmp, "second.ini"), first);
        var stages = new List<FileSystemService.Stage>();
        var svc = new FileSystemService { StageHook = (stage, _) => stages.Add(stage) };

        var act = () => svc.EditTextAsync(first, "x=1", "x=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Contain($"File '{first}' has 2 hard links");
        stages.Should().BeEmpty("the refusal comes before the open, the read and the temp");
        OnlyTheseEntries("first.ini", "second.ini");
    }

    private static void HardLink(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "/c", "mklink", "/H", link, target }) psi.ArgumentList.Add(arg);
        using var mklink = System.Diagnostics.Process.Start(psi)!;
        mklink.WaitForExit(30_000);
        mklink.ExitCode.Should().Be(0, "a hard link needs no privilege on NTFS - the link is what this test is about");
    }

    /// <summary>
    /// "Unlike the move file_write uses, a replace keeps the target's identity: its ACL, attributes,
    /// creation time and alternate data streams." A move-into-place would give the file the temp's
    /// creation time, drop the hidden bit and lose the stream.
    /// </summary>
    [Fact]
    public async Task The_edit_keeps_the_hidden_attribute_the_creation_time_and_an_alternate_data_stream()
    {
        var path = Write("identity.ini", "a=1\n");
        File.WriteAllText(path + ":wmcp-ads", "stream payload");
        var created = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetCreationTimeUtc(path, created);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);

        await Svc().EditTextAsync(path, "a=1", "a=2", false, "auto");

        File.ReadAllText(path).Should().Be("a=2\n");
        (File.GetAttributes(path) & FileAttributes.Hidden).Should().NotBe(0, "the hidden bit survives the edit");
        File.GetCreationTimeUtc(path).Should().Be(created, "the file keeps its identity, so its creation time");
        File.ReadAllText(path + ":wmcp-ads").Should().Be("stream payload", "the alternate data stream survives");
        OnlyTheseEntries("identity.ini");
    }

    // ==== P2 step 3 (WMCP-02): an edit cannot lose another writer's change ===========================
    //
    // docs/plans/P2-file-search-and-edit.md, step 3. Seams: StageHook at EditRead (after the read
    // handle closed), BeforeReplace (after the change and identity checks, before File.Replace),
    // BeforeBackupDelete (after the backup's exclusive open and hash, before its delete) and
    // ConflictMovedAside (conflict recovery: our edit moved aside, the restore next);
    // ConflictRestoreMove (the restoring non-overwriting move); EditLockCount.

    /// <summary>P2 step 3.4: our edit moved aside is a short sibling name, independent of the target's.</summary>
    private const string EditAsideName = @"^~wmcp-[0-9a-f]{16}\.edit$";

    /// <summary>The one entry in the temp directory whose name matches <paramref name="pattern"/>, as a full path.</summary>
    private string Only(string pattern)
    {
        var matches = Entries().Where(n => Regex.IsMatch(n, pattern)).ToArray();
        matches.Should().ContainSingle($"exactly one entry named like {pattern} (entries: {string.Join(", ", Entries())})");
        return Path.Combine(_tmp, matches[0]);
    }

    /// <summary>
    /// Astra's repro: at EditRead another writer puts same-length content in the file and restores
    /// its last-write time. Length and mtime agree, so today's check passes and the stale edit
    /// overwrites them. The content hash catches it.
    /// </summary>
    [Fact]
    public async Task Same_length_change_with_mtime_restored_is_refused()
    {
        var path = Write("race.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var theirs = "z=9\n"u8.ToArray();
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead) return;
                File.WriteAllBytes(path, theirs);
                File.SetLastWriteTimeUtc(path, stamp);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        File.ReadAllBytes(path).Should().Equal(theirs, "the other writer's content survives");
        OnlyTheseEntries("race.ini");
    }

    /// <summary>The same change made during a sharing-violation retry is refused on the retry's check.</summary>
    [Fact]
    public async Task Same_length_change_during_retry_is_refused()
    {
        var path = Write("r.ini", "a=1\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var theirs = "z=9\n"u8.ToArray();
        var calls = 0;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                if (++calls == 1)
                {
                    File.WriteAllBytes(destination, theirs);
                    File.SetLastWriteTimeUtc(destination, stamp);
                    throw SharingViolation();
                }
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        calls.Should().Be(1, "the retry's check refuses before ReplaceFile is called again");
        File.ReadAllBytes(path).Should().Equal(theirs);
        OnlyTheseEntries("r.ini");
    }

    /// <summary>
    /// A rename-over: a different file with the same length, mtime and content (so the same hash)
    /// takes the target's name. Only the file ID tells them apart; the edit is refused and the
    /// replacement stays.
    /// </summary>
    [Fact]
    public async Task Replaced_file_is_refused_by_identity()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("r.ini", original);
        var stamp = File.GetLastWriteTimeUtc(path);
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead) return;
                var other = Path.Combine(_tmp, "other.ini");
                File.WriteAllBytes(other, original);
                File.SetLastWriteTimeUtc(other, stamp);
                File.Move(other, path, overwrite: true);
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        File.ReadAllBytes(path).Should().Equal(original, "the replacement file is left as it is, not edited");
        OnlyTheseEntries("r.ini");
    }

    /// <summary>A same-length write in the gap between the checks and File.Replace (the new BeforeReplace stage).</summary>
    private FileSystemService GapWriter(string path, byte[] theirs, Action<string>? duringRecovery = null, Action<string, string>? restoreMove = null)
    {
        var wrote = false;
        Action<FileSystemService.Stage, string> hook = (stage, arg) =>
        {
            if (stage == FileSystemService.Stage.BeforeReplace && !wrote)
            {
                wrote = true;
                File.WriteAllBytes(path, theirs);
            }
            if (stage == FileSystemService.Stage.ConflictMovedAside) duringRecovery?.Invoke(arg);
        };
        // Without a restoreMove the PRODUCTION restoring move runs, so the rows that rely on it not
        // overwriting a recreated target test the real one, not a copy of it.
        return restoreMove is null
            ? new FileSystemService { StageHook = hook }
            : new FileSystemService { StageHook = hook, ConflictRestoreMove = restoreMove };
    }

    /// <summary>
    /// "The gap after the check": the replace has already displaced the other writer's content to
    /// the backup when the backup hash shows it. Their content goes back at the path, ours is kept
    /// as ~wmcp-&lt;hex&gt;.edit, and the caller-facing IOException names both.
    /// </summary>
    [Fact]
    public async Task Write_in_the_check_replace_gap_is_recovered()
    {
        var path = Write("gap.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        var svc = GapWriter(path, theirs);

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
        var aside = Only(EditAsideName);
        File.ReadAllBytes(path).Should().Equal(theirs, "the other writer's content is put back at the path");
        File.ReadAllText(aside).Should().Be("a=2\n", "our edit is kept, not discarded");
        message.Should().Contain(path).And.MatchRegex("(?i)changed by another program");
        message.Should().Contain(aside, "the caller is told where the edit went");
        OnlyTheseEntries("gap.ini", Path.GetFileName(aside));
    }

    /// <summary>
    /// "The restore fails (seam: the restoring move throws): both files are kept and both paths
    /// named." Nothing is deleted or overwritten; the target path is empty because our edit was
    /// moved aside before the restore was attempted.
    /// </summary>
    [Fact]
    public async Task Failed_conflict_restore_keeps_both_files()
    {
        var path = Write("gap.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        string? backupSeen = null;
        var svc = GapWriter(path, theirs, restoreMove: (backup, _) =>
        {
            backupSeen = backup;
            throw new IOException("simulated: the restoring move failed");
        });

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowAsync<IOException>()).Which.Message;
        backupSeen.Should().NotBeNull("the restore was attempted through the seam");
        var aside = Only(EditAsideName);
        var backup = Only(BackupName);
        backup.Should().Be(backupSeen);
        File.ReadAllText(aside).Should().Be("a=2\n");
        File.ReadAllBytes(backup).Should().Equal(theirs);
        message.Should().Contain(aside).And.Contain(backup);
        OnlyTheseEntries(Path.GetFileName(aside), Path.GetFileName(backup));
    }

    /// <summary>
    /// A third writer recreates the target between our edit being moved aside and the restore. The
    /// non-overwriting move fails; nothing is overwritten: the new target, our edit and the earlier
    /// version all remain, and the message names both recovery files.
    /// </summary>
    [Fact]
    public async Task Recreated_target_during_restore_is_not_overwritten()
    {
        var path = Write("gap.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        var third = "third writer\n"u8.ToArray();
        var svc = GapWriter(path, theirs, duringRecovery: target => File.WriteAllBytes(target, third));

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
        var aside = Only(EditAsideName);
        var backup = Only(BackupName);
        File.ReadAllBytes(path).Should().Equal(third, "the recreated target is not overwritten");
        File.ReadAllText(aside).Should().Be("a=2\n");
        File.ReadAllBytes(backup).Should().Equal(theirs, "the earlier version is kept as a second recovery file");
        message.Should().Contain(aside).And.Contain(backup);
        message.Should().MatchRegex("(?i)earlier version");
        OnlyTheseEntries("gap.ini", Path.GetFileName(aside), Path.GetFileName(backup));
    }

    /// <summary>
    /// The case RecoverFromFailedEdit would get wrong: the third writer puts the ORIGINALLY READ
    /// bytes back at the path. The backup is then the only copy of the intervening writer's change,
    /// so it is kept and named, and nothing is deleted.
    /// </summary>
    [Fact]
    public async Task Original_bytes_recreated_during_recovery_keep_the_backup()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("gap.ini", original);
        var theirs = "z=9\n"u8.ToArray();
        var svc = GapWriter(path, theirs, duringRecovery: target => File.WriteAllBytes(target, original));

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
        var aside = Only(EditAsideName);
        var backup = Only(BackupName);
        File.ReadAllBytes(path).Should().Equal(original);
        File.ReadAllBytes(backup).Should().Equal(theirs, "the intervening writer's change exists only here");
        File.ReadAllText(aside).Should().Be("a=2\n");
        message.Should().Contain(backup);
        OnlyTheseEntries("gap.ini", Path.GetFileName(aside), Path.GetFileName(backup));
    }

    /// <summary>A 250-character target name still gets a valid recovery file name (not built from the target's).</summary>
    [Fact]
    public async Task Recovery_name_fits_a_long_target_name()
    {
        var name = new string('n', 246) + ".ini";
        var path = Write(name, "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        var svc = GapWriter(path, theirs);

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().MatchRegex("(?i)changed by another program",
            "the conflict is reported, not a path-too-long failure of the recovery");
        var aside = Only(EditAsideName);
        File.ReadAllText(aside).Should().Be("a=2\n");
        File.ReadAllBytes(path).Should().Equal(theirs);
    }

    /// <summary>
    /// P2-A: a writer opened the target for write with FILE_SHARE_DELETE after the edit's read
    /// handle closed (EditRead) and holds it across the replace. File.Replace succeeds and moves
    /// that open file to the backup (P2-X3), so the writer's next write lands there. The backup is
    /// kept, retainedBackup names it, and the bytes written afterwards are in that file.
    /// </summary>
    [Fact]
    public async Task Writer_holding_the_displaced_file_keeps_the_backup()
    {
        var path = Write("held.ini", "a=1\n");
        FileStream? writer = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditRead && writer is null)
                    writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            },
        };
        try
        {
            var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            writer.Should().NotBeNull("the stage hook opened the writer");
            File.ReadAllText(path).Should().Be("a=2\n", "the edit landed");
            result.RetainedBackup.Should().NotBeNull("a writer still had the previous version open for writing");
            Path.GetDirectoryName(result.RetainedBackup).Should().Be(_tmp);
            Path.GetFileName(result.RetainedBackup).Should().MatchRegex(BackupName);
            File.Exists(result.RetainedBackup).Should().BeTrue();

            writer!.Position = 0;
            writer.Write("LATE"u8);
            writer.Flush();

            using var read = new FileStream(result.RetainedBackup!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[4];
            read.ReadExactly(head);
            head.Should().Equal("LATE"u8.ToArray(), "what the writer writes now goes to the retained backup");
        }
        finally
        {
            writer?.Dispose();
        }
    }

    /// <summary>
    /// P2-A: at BeforeBackupDelete the backup is held open GENERIC_READ|DELETE with FILE_SHARE_READ,
    /// so a writer that tries to open it now gets a sharing violation (32); the delete completes.
    /// </summary>
    [Fact]
    public async Task Write_during_backup_cleanup_is_excluded()
    {
        var path = Write("clean.ini", "a=1\n");
        int? error = null;
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupDelete) return;
                backupSeen = arg;
                try
                {
                    using var late = new FileStream(arg, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    error = 0;
                }
                catch (IOException ex)
                {
                    error = ex.HResult & 0xFFFF;
                }
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        backupSeen.Should().NotBeNull("the BeforeBackupDelete stage is reached on the matching-hash path");
        Path.GetFileName(backupSeen).Should().MatchRegex(BackupName);
        error.Should().Be(32, "the exclusive open shuts out a new writer until the delete");
        result.RetainedBackup.Should().BeNull();
        File.Exists(backupSeen).Should().BeFalse("the delete then completes");
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("clean.ini");
    }

    /// <summary>With no other handle open, the matching-hash path deletes the backup as today and adds no retainedBackup.</summary>
    [Fact]
    public async Task Uncontended_edit_still_deletes_its_backup()
    {
        var path = Write("plain.ini", "a=1\n");
        var stages = new List<FileSystemService.Stage>();
        var svc = new FileSystemService { StageHook = (stage, _) => stages.Add(stage) };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        result.RetainedBackup.Should().BeNull();
        File.ReadAllText(path).Should().Be("a=2\n");
        stages.Should().ContainInOrder(
            [FileSystemService.Stage.BeforeReplace, FileSystemService.Stage.BeforeBackupDelete],
            "the backup goes through the exclusive open and hash before it is deleted");
        OnlyTheseEntries("plain.ini");
    }

    /// <summary>The same file under another spelling: a lower-case drive letter, an upper-case folder, a lower-case name.</summary>
    private static string Respell(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        return char.ToLowerInvariant(dir[0]) + dir[1..].ToUpperInvariant() + Path.DirectorySeparatorChar + Path.GetFileName(path).ToLowerInvariant();
    }

    /// <summary>
    /// Two edits of one file through different spellings serialize on the canonical path: the
    /// second does not read until the first has landed, so it finds "v=1" and both land in order.
    /// Without the lock the second reads "v=0", finds no "v=1" and is refused.
    /// </summary>
    [Fact]
    public async Task Concurrent_edits_of_one_file_serialize()
    {
        var path = Write("A.txt", "v=0\n");
        var other = Respell(path);
        other.Should().NotBe(path, "the second spelling differs as a string");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead || Interlocked.Increment(ref first) != 1) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };

        var one = Task.Run(() => svc.EditTextAsync(path, "v=0", "v=1", false, "auto"));
        held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first edit reached EditRead");
        var two = Task.Run(() => svc.EditTextAsync(other, "v=1", "v=2", false, "auto"));
        await Task.Delay(300);
        two.IsCompleted.Should().BeFalse("the second edit of the same file waits for the first");
        release.Set();

        var results = await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(20));

        results.Should().OnlyContain(r => r.Replacements == 1);
        File.ReadAllText(path).Should().Be("v=2\n", "both edits landed, in order");
        OnlyTheseEntries("A.txt");
    }

    /// <summary>The lock is per file: an edit of another file is not blocked by one held at EditRead.</summary>
    [Fact]
    public async Task Edits_of_different_files_do_not_block()
    {
        var a = Write("a.ini", "a=1\n");
        var b = Write("b.ini", "b=1\n");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.EditRead || arg != a) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        try
        {
            var one = Task.Run(() => svc.EditTextAsync(a, "a=1", "a=2", false, "auto"));
            held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first edit reached EditRead");

            var two = Task.Run(() => svc.EditTextAsync(b, "b=1", "b=2", false, "auto"));
            (await Task.WhenAny(two, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(two,
                "an edit of a different file does not wait for the held one");
            File.ReadAllText(b).Should().Be("b=2\n");

            release.Set();
            await one.WaitAsync(TimeSpan.FromSeconds(20));
            File.ReadAllText(a).Should().Be("a=2\n");
        }
        finally
        {
            release.Set();
        }
    }

    /// <summary>
    /// "Entries are reference-counted and removed at zero, so the dictionary does not grow": one
    /// entry while an edit is held, none after 100 sequential edits of distinct files.
    /// </summary>
    [Fact]
    public async Task Edit_locks_are_released()
    {
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = true;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead || !hold) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        var first = Write("first.ini", "a=1\n");
        var running = Task.Run(() => svc.EditTextAsync(first, "a=1", "a=2", false, "auto"));
        held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        try
        {
            svc.EditLockCount.Should().Be(1, "the held edit owns one lock entry");
        }
        finally
        {
            hold = false;
            release.Set();
        }
        await running.WaitAsync(TimeSpan.FromSeconds(20));

        for (int i = 0; i < 100; i++)
        {
            var path = Write($"f{i:D3}.ini", "a=1\n");
            await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }

        svc.EditLockCount.Should().Be(0, "every entry is removed when its last holder releases it");
    }

    // ==== P2 GREEN: the edit's own spelling, the lock's edges, SettleBackup's other exits ==========

    /// <summary>
    /// P2 implementation note 8: File.Replace gives the result the DESTINATION's spelling, so an
    /// edit through a different-case spelling used to rename the file. The replace now targets the
    /// name as the folder stores it: editing <c>a.TXT</c> when the file is <c>A.txt</c> leaves
    /// exactly <c>A.txt</c> (the entry list is compared case-sensitively).
    /// </summary>
    [Fact]
    public async Task Edit_through_another_case_keeps_the_stored_name()
    {
        Write("A.txt", "v=0\n");
        var other = Path.Combine(_tmp, "a.TXT");

        var result = await Svc().EditTextAsync(other, "v=0", "v=1", false, "auto");

        result.Replacements.Should().Be(1);
        Entries().Should().Equal(["A.txt"], "the file keeps the name its folder stores, not the caller's spelling");
        File.ReadAllText(Path.Combine(_tmp, "A.txt")).Should().Be("v=1\n");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetShortPathNameW")]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint size);

    /// <summary>The 8.3 alias of an existing file, or null when the volume did not make one.</summary>
    private static string? ShortNameOf(string path)
    {
        var buffer = new StringBuilder(260);
        var length = GetShortPathName(path, buffer, (uint)buffer.Capacity);
        if (length == 0 || length >= buffer.Capacity) return null;
        var shortPath = buffer.ToString();
        return string.Equals(Path.GetFileName(shortPath), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ? null : shortPath;
    }

    /// <summary>
    /// The same rule through the 8.3 alias: an edit addressed to <c>LONGNA~1.INI</c> leaves the file
    /// under its long name. Skipped on a volume with short-name creation turned off.
    /// </summary>
    [Fact]
    public async Task Edit_through_the_short_name_keeps_the_long_name()
    {
        const string Long = "LongConfigurationName.ini";
        var path = Write(Long, "v=0\n");
        var alias = ShortNameOf(path);
        if (alias is null) Assert.Skip("The temp volume made no 8.3 short name for a long file name (8dot3 name creation is off).");
        alias = Path.Combine(_tmp, Path.GetFileName(alias));

        await Svc().EditTextAsync(alias, "v=0", "v=1", false, "auto");

        Entries().Should().Equal([Long], "the file keeps its long name when it is edited through its short one");
        File.ReadAllText(path).Should().Be("v=1\n");
    }

    /// <summary>
    /// "Entries are reference-counted": a second edit of the same file cancelled while it waits for
    /// the lock releases its share of the entry (EditTextAsync's catch around gate.WaitAsync). The
    /// held edit still owns one entry, it then lands, the count drops to zero, and the gate was not
    /// disposed under it: a third edit of the same file still runs.
    /// </summary>
    [Fact]
    public async Task Cancelled_wait_for_the_edit_lock_releases_its_entry()
    {
        var path = Write("w.ini", "v=0\n");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead || Interlocked.Increment(ref first) != 1) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        try
        {
            var one = Task.Run(() => svc.EditTextAsync(path, "v=0", "v=1", false, "auto"));
            held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first edit reached EditRead");

            using var cts = new CancellationTokenSource();
            var waiting = Task.Run(() => svc.EditTextAsync(path, "v=0", "v=9", false, "auto", cts.Token));
            await Task.Delay(200);
            waiting.IsCompleted.Should().BeFalse("the second edit is queued on the lock");
            svc.EditLockCount.Should().Be(1, "both edits share the file's one entry");
            cts.Cancel();

            await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
            svc.EditLockCount.Should().Be(1, "the cancelled waiter gave back its share; the held edit still owns the entry");

            release.Set();
            (await one.WaitAsync(TimeSpan.FromSeconds(20))).Replacements.Should().Be(1);
            svc.EditLockCount.Should().Be(0);

            (await svc.EditTextAsync(path, "v=1", "v=2", false, "auto").WaitAsync(TimeSpan.FromSeconds(20)))
                .Replacements.Should().Be(1, "the gate is usable again: it was neither leaked nor disposed while held");
            File.ReadAllText(path).Should().Be("v=2\n", "the cancelled edit wrote nothing");
            svc.EditLockCount.Should().Be(0);
        }
        finally
        {
            release.Set();
        }
    }

    /// <summary>
    /// The lock key resolves the folder through the volume: the same file reached through a
    /// directory junction (<c>alias\f.ini</c>, <c>real\f.ini</c>) is ONE lock, so the second edit
    /// waits, reads the first's result, and both land in order.
    /// </summary>
    [JunctionFact]
    public async Task Edits_through_a_junctioned_folder_share_the_lock()
    {
        var real = Path.Combine(_tmp, "real");
        Directory.CreateDirectory(real);
        var path = Path.Combine(real, "f.ini");
        File.WriteAllText(path, "v=0\n");
        var alias = Path.Combine(_tmp, "alias");
        JunctionFactAttribute.TryCreateJunction(alias, real, out var error).Should().BeTrue(error);
        var aliased = Path.Combine(alias, "f.ini");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead || Interlocked.Increment(ref first) != 1) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        try
        {
            var one = Task.Run(() => svc.EditTextAsync(path, "v=0", "v=1", false, "auto"));
            held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first edit reached EditRead");
            var two = Task.Run(() => svc.EditTextAsync(aliased, "v=1", "v=2", false, "auto"));
            await Task.Delay(300);
            two.IsCompleted.Should().BeFalse("the edit through the junction waits for the edit of the same file");
            svc.EditLockCount.Should().Be(1, "two spellings of one file are one entry");
            release.Set();

            var results = await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(20));

            results.Should().OnlyContain(r => r.Replacements == 1);
            File.ReadAllText(path).Should().Be("v=2\n");
            Directory.EnumerateFileSystemEntries(real).Select(Path.GetFileName).Should().Equal(["f.ini"]);
        }
        finally
        {
            release.Set();
        }
    }

    /// <summary>IFinalPathNative that cannot resolve anything (a folder whose handle cannot be opened).</summary>
    private sealed class NoFinalPath : IFinalPathNative
    {
        public int Calls;
        public string? FinalPathOf(string existingDirectory)
        {
            Interlocked.Increment(ref Calls);
            return null;
        }
    }

    /// <summary>
    /// "A caller that gets null must fall back to the path as written": with the volume unable to
    /// resolve the folder, the key is the folder as written, still compared case-insensitively, so
    /// two case spellings of one file still serialize and both land.
    /// </summary>
    [Fact]
    public async Task Lock_key_falls_back_to_the_folder_as_written()
    {
        var path = Write("k.ini", "v=0\n");
        var other = Path.Combine(_tmp.ToUpperInvariant(), "K.INI");
        var finalPath = new NoFinalPath();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 0;
        var svc = new FileSystemService(finalPath)
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditRead || Interlocked.Increment(ref first) != 1) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            },
        };
        try
        {
            var one = Task.Run(() => svc.EditTextAsync(path, "v=0", "v=1", false, "auto"));
            held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            var two = Task.Run(() => svc.EditTextAsync(other, "v=1", "v=2", false, "auto"));
            await Task.Delay(300);
            two.IsCompleted.Should().BeFalse("the case-insensitive key still matches without the volume's help");
            release.Set();

            await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(20));

            finalPath.Calls.Should().BeGreaterThanOrEqualTo(2, "the key asked the volume for each edit");
            File.ReadAllText(path).Should().Be("v=2\n");
            Entries().Should().Equal(["k.ini"]);
            svc.EditLockCount.Should().Be(0);
        }
        finally
        {
            release.Set();
        }
    }

    /// <summary>
    /// A path with no folder part (a drive root) gets a lock key too, is refused as a directory
    /// with nothing written, and its lock entry is released.
    /// </summary>
    [Fact]
    public async Task A_drive_root_is_refused_and_its_lock_released()
    {
        var root = Path.GetPathRoot(_tmp)!;
        var svc = Svc();

        var act = () => svc.EditTextAsync(root, "a", "b", false, "auto");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("directory");
        svc.EditLockCount.Should().Be(0);
    }

    /// <summary>
    /// The file is deleted after it was read (EditRead), so the stored-spelling lookup finds
    /// nothing and the change check refuses: the same "changed while it was being edited" error,
    /// the file is NOT recreated, and no temp is left.
    /// </summary>
    [Fact]
    public async Task File_removed_after_the_read_is_refused_and_not_recreated()
    {
        var path = Write("gone.ini", "a=1\n");
        var svc = new FileSystemService
        {
            StageHook = (stage, _) => { if (stage == FileSystemService.Stage.EditRead) File.Delete(path); },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        await act.Should().ThrowExactlyAsync<IOException>().WithMessage(ChangedMessage(path));
        File.Exists(path).Should().BeFalse("a file removed during the edit is not recreated");
        OnlyTheseEntries();
    }

    /// <summary>
    /// SettleBackup, "nothing was displaced, or it is already gone": the replace succeeds and the
    /// backup has vanished before it is looked at. The edit has landed; there is no retainedBackup,
    /// no conflict, and nothing left beside the target.
    /// </summary>
    [Fact]
    public async Task A_backup_already_gone_after_the_replace_is_not_an_error()
    {
        var path = Write("b.ini", "a=1\n");
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
                File.Delete(backup!);
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        result.RetainedBackup.Should().BeNull();
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("b.ini");
    }

    /// <summary>
    /// Conflict recovery whose FIRST step fails: another writer changed the file in the
    /// check-replace gap, and our edited file cannot be moved aside (a handle without
    /// FILE_SHARE_DELETE is open on it). Nothing is moved or deleted: our edit stays at the path,
    /// the other writer's version stays in the backup, and the IOException names both.
    /// </summary>
    [Fact]
    public async Task Move_aside_failure_keeps_both_files_and_names_them()
    {
        var path = Write("m.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        FileStream? pin = null;
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) => { if (stage == FileSystemService.Stage.BeforeReplace && backupSeen is null) File.WriteAllBytes(path, theirs); },
            ReplaceFile = (source, destination, backup) =>
            {
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
                backupSeen = backup;
                pin = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);   // no FILE_SHARE_DELETE: it cannot be renamed
            },
        };
        try
        {
            var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            var message = (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message;
            pin.Should().NotBeNull("the replace ran and pinned the edited file");
            pin!.Dispose();
            File.ReadAllText(path).Should().Be("a=2\n", "our edit was not moved: it is still at the path");
            File.ReadAllBytes(backupSeen!).Should().Equal(theirs, "the other writer's version is kept in the backup");
            message.Should().Contain(path).And.Contain(backupSeen!).And.MatchRegex("(?i)changed by another program");
            message.Should().MatchRegex("(?i)nothing was deleted");
            Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("no aside file was made");
            OnlyTheseEntries("m.ini", Path.GetFileName(backupSeen!));
        }
        finally
        {
            pin?.Dispose();
        }
    }

    /// <summary>
    /// A writer that opened the file after the read (EditRead) with write access and
    /// FILE_SHARE_DELETE but NOT FILE_SHARE_READ: the change check cannot open the file to compare
    /// it, so the edit is refused - an IOException naming the file, the file untouched, no temp.
    /// </summary>
    [Fact]
    public async Task Writer_denying_read_before_the_check_refuses_the_edit()
    {
        var path = Write("deny.ini", "a=1\n");
        FileStream? writer = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditRead && writer is null)
                    writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Delete);
            },
        };
        try
        {
            var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            (await act.Should().ThrowExactlyAsync<IOException>()).Which.Message.Should().Contain(path);
            writer.Should().NotBeNull();
            writer!.Dispose();
            File.ReadAllText(path).Should().Be("a=1\n", "nothing was written");
            OnlyTheseEntries("deny.ini");
        }
        finally
        {
            writer?.Dispose();
        }
    }

    /// <summary>
    /// The same writer opened AFTER the checks (BeforeReplace): File.Replace moves its open file to
    /// the backup, which then cannot be read to compare. Nothing says another program changed the
    /// content, and that program still holds the previous version open for writing - the P2-A
    /// retained-backup case, not a conflict ("any step fails: leave every file where it is and
    /// name every path"). The edit stands at the path, the backup is kept and named, and no
    /// .edit aside file is made.
    /// </summary>
    [Fact]
    public async Task Writer_denying_read_on_the_displaced_file_keeps_the_backup()
    {
        var path = Write("deny.ini", "a=1\n");
        FileStream? writer = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.BeforeReplace && writer is null)
                    writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Delete);
            },
        };
        try
        {
            var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            writer.Should().NotBeNull();
            File.ReadAllText(path).Should().Be("a=2\n", "the edit landed and was not moved aside");
            result.RetainedBackup.Should().NotBeNull("a writer still had the previous version open for writing");
            Path.GetFileName(result.RetainedBackup).Should().MatchRegex(BackupName);
            Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        }
        finally
        {
            writer?.Dispose();
        }
    }

    // ==== P2 review F5: the pre-replace check is retried like the replace ============================

    /// <summary>
    /// F5: a program that holds the target with FileShare.None when the change check opens it is a
    /// sharing violation, and the check is retried like the replace: wait 50 ms, then 100 ms, then
    /// check again. Held for ~40 ms from the moment the temp file is written - inside the first wait
    /// - the edit lands. Today the check's open throws the sharing violation at once and a short
    /// exclusive lock (an indexer, a virus scanner) fails the edit.
    /// </summary>
    [Fact]
    public async Task An_exclusive_holder_that_lets_go_within_the_retries_does_not_fail_the_edit()
    {
        var path = Write("excl.ini", "a=1\n");
        Task? release = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten || release is not null) return;
                var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                release = Task.Delay(40).ContinueWith(_ => holder.Dispose(), TaskScheduler.Default);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            // A failed edit must not leave the holder open past Dispose, or _tmp is left behind in %TEMP%.
            if (release is not null) await release;
        }

        release.Should().NotBeNull("the EditTempWritten stage is reached");
        result.Replacements.Should().Be(1);
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("excl.ini");
    }

    /// <summary>
    /// F5: an exclusive holder that never lets go fails the edit after the retries (50 ms + 100 ms,
    /// so not at once) with an IOException naming the file and saying nothing was written; the file
    /// is untouched and nothing is left beside it. Today the runtime's bare sharing violation goes
    /// out at once.
    /// </summary>
    [Fact]
    public async Task An_exclusive_holder_that_never_lets_go_fails_the_edit_saying_nothing_was_written()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("excl.ini", original);
        FileStream? holder = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage == FileSystemService.Stage.EditTempWritten && holder is null)
                    holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            },
        };
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var edit = svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

            (await Task.WhenAny(edit, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(edit,
                "the check is retried twice, not until the other program lets go");
            var elapsed = clock.Elapsed;
            var message = (await FluentActions.Awaiting(() => edit).Should().ThrowExactlyAsync<IOException>()).Which.Message;
            message.Should().Contain(path).And.MatchRegex("(?i)nothing was written");
            elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(120),
                "the check waited 50 ms and then 100 ms before giving up");
        }
        finally
        {
            holder?.Dispose();
        }
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("excl.ini");
    }

    /// <summary>
    /// F5, the family: the re-check inside the replace's retry loop opens the file the same way, so
    /// it gets the same patience. The first replace meets a holder with FileShare.None (opened at
    /// BeforeReplace, let go ~80 ms later); the re-check after the 50 ms wait meets it too, and must
    /// wait rather than fail. Today that re-check's sharing violation escapes the loop at once.
    /// </summary>
    [Fact]
    public async Task An_exclusive_holder_during_the_replace_retry_is_waited_for_too()
    {
        var path = Write("excl.ini", "a=1\n");
        Task? release = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || release is not null) return;
                var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                release = Task.Delay(80).ContinueWith(_ => holder.Dispose(), TaskScheduler.Default);
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        release.Should().NotBeNull("the BeforeReplace stage is reached");
        await release!;
        result.Replacements.Should().Be(1);
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("excl.ini");
    }

    // ==== P2 review F2: the exclusive backup open uses the extended-length form ======================

    /// <summary>
    /// F2: DeleteBackupExclusively's raw CreateFileW must take the extended-length form
    /// (<c>\\?\</c> / <c>\\?\UNC\</c>): a backup path over 260 characters otherwise fails to open in
    /// a process that is not long-path aware, and an uncontended edit then reports a retained
    /// backup and leaves <c>~wmcp-*.bak</c> behind. The folder name makes the backup path ~330
    /// characters. The test host is not long-path aware, so this row is red until the prefix is
    /// used. (The <c>\\?\UNC\</c> half needs a share to edit on and has no row here.)
    /// </summary>
    [Fact]
    public async Task Uncontended_edit_with_a_backup_path_over_260_characters_deletes_its_backup()
    {
        var dir = Path.Combine(_tmp, new string('d', 240));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "long.ini");
        File.WriteAllText(path, "a=1\n");
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) => { if (stage == FileSystemService.Stage.BeforeBackupOpen) backupSeen = arg; },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        backupSeen.Should().NotBeNull("the exclusive backup open is reached");
        backupSeen!.Length.Should().BeGreaterThan(260, "the scenario needs a backup path past MAX_PATH");
        File.ReadAllText(path).Should().Be("a=2\n");
        result.RetainedBackup.Should().BeNull("nothing else had the file open");
        Directory.EnumerateFileSystemEntries(dir).Select(e => Path.GetFileName(e)!)
            .Should().Equal(["long.ini"], "the backup was deleted and no ~wmcp-* file is left");
    }

    // ==== P2 review F9: what a retained backup is, and when there is none ============================

    /// <summary>
    /// F9: the backup vanishes before the exclusive re-hash (deleted at BeforeBackupOpen). There is
    /// nothing to retain: the result has no RetainedBackup, the edit stands, nothing is left beside
    /// it. Today the failed exclusive open is read as "a writer holds it" and the result names a
    /// file that does not exist.
    /// </summary>
    [Fact]
    public async Task A_backup_that_vanishes_before_the_exclusive_hash_is_not_reported_as_retained()
    {
        var path = Write("v.ini", "a=1\n");
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen) return;
                backupSeen = arg;
                File.Delete(arg);
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        File.Exists(backupSeen).Should().BeFalse("the hook removed it");
        result.RetainedBackup.Should().BeNull("a backup that is gone is not kept anywhere");
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("v.ini");
    }

    /// <summary>
    /// F9, the first hash: the backup is already being deleted (marked delete-pending through
    /// another handle) when SettleBackup hashes it. Its name is still listed, but it cannot be
    /// opened and it is gone as soon as that handle closes - it has vanished, and must not be
    /// reported as retained. (The deterministic stand-in for "deleted between the existence check
    /// and the shared hash", which no stage reaches. A program that only denies reading - sharing
    /// violation, not delete-pending - still keeps the backup:
    /// <see cref="Writer_denying_read_on_the_displaced_file_keeps_the_backup"/>.)
    /// </summary>
    [Fact]
    public async Task A_backup_already_being_deleted_at_the_first_hash_is_not_reported_as_retained()
    {
        var path = Write("dp.ini", "a=1\n");
        FileStream? deleter = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
                deleter = new FileStream(backup!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
                byte pending = 1;
                SetFileInformationByHandle(deleter.SafeFileHandle, 4 /* FileDispositionInfo */, ref pending, 1)
                    .Should().BeTrue($"the backup must be marked delete-pending (error {Marshal.GetLastPInvokeError()})");
            },
        };
        WindowsMcp.Abstractions.Models.FileEditResult? result = null;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            deleter?.Dispose();
        }

        deleter.Should().NotBeNull("the replace ran");
        result!.RetainedBackup.Should().BeNull("a backup that is being deleted is not kept anywhere");
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("dp.ini");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, ref byte info, uint size);

    /// <summary>
    /// F9, pinning the plan's existing behaviour: another program writes to the backup between
    /// BeforeBackupOpen and the exclusive re-hash (and closes its handle, so the exclusive open
    /// succeeds). The re-hash no longer matches what was read, so the backup is kept as
    /// RetainedBackup with that program's bytes in it; the edit stands, and this is not a conflict
    /// (no exception, no .edit aside).
    /// </summary>
    [Fact]
    public async Task A_write_to_the_backup_before_the_exclusive_hash_keeps_it_and_the_edit_stands()
    {
        var path = Write("w.ini", "a=1\n");
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen) return;
                backupSeen = arg;
                using var late = new FileStream(arg, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                late.Write("LATE"u8);
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        result.RetainedBackup.Should().Be(backupSeen, "the backup no longer holds what was read: it is kept");
        File.ReadAllBytes(backupSeen!).Take(4).Should().Equal("LATE"u8.ToArray());
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        OnlyTheseEntries("w.ini", Path.GetFileName(backupSeen!));
    }

    // ==== P2 review GREEN: the rows the F1-F9 matrix left open =======================================

    /// <summary>
    /// F9, the exclusive open's half: the backup is marked delete-pending (through another handle,
    /// FileDispositionInfo) at BeforeBackupOpen, after the shared hash matched. The exclusive
    /// CreateFileW then fails; the file is gone as soon as that handle closes, so it is not a backup
    /// anyone can use and must not be reported as retained. (The first-hash half is
    /// <see cref="A_backup_already_being_deleted_at_the_first_hash_is_not_reported_as_retained"/>.)
    /// </summary>
    [Fact]
    public async Task A_backup_marked_delete_pending_before_the_exclusive_open_is_not_reported_as_retained()
    {
        var path = Write("dx.ini", "a=1\n");
        FileStream? deleter = null;
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen || deleter is not null) return;
                backupSeen = arg;
                deleter = new FileStream(arg, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
                byte pending = 1;
                SetFileInformationByHandle(deleter.SafeFileHandle, 4 /* FileDispositionInfo */, ref pending, 1)
                    .Should().BeTrue($"the backup must be marked delete-pending (error {Marshal.GetLastPInvokeError()})");
            },
        };
        WindowsMcp.Abstractions.Models.FileEditResult? result = null;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            deleter?.Dispose();
        }

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        File.Exists(backupSeen).Should().BeFalse("the delete-pending backup went when its last handle closed");
        result!.RetainedBackup.Should().BeNull("a backup that is being deleted is not kept anywhere");
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("dx.ini");
    }

    /// <summary>
    /// F5, the lock-violation half (ERROR_LOCK_VIOLATION, 33): another program holds a byte-range
    /// lock on the target for ~40 ms from EditTempWritten - the window where the change check reads
    /// the content. A lock is a momentary hold like an exclusive open, and the check retries on 32
    /// and 33 alike, so the edit waits and lands rather than reporting the file as changed.
    /// </summary>
    [Fact]
    public async Task A_byte_range_lock_that_lets_go_within_the_retries_does_not_fail_the_edit()
    {
        var path = Write("lock.ini", "a=1\n");
        Task? release = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten || release is not null) return;
                var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                holder.Lock(0, 4);
                release = Task.Delay(40).ContinueWith(_ =>
                {
                    holder.Unlock(0, 4);
                    holder.Dispose();
                }, TaskScheduler.Default);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            // A failed edit must not leave the holder open past Dispose, or _tmp is left behind in %TEMP%.
            if (release is not null) await release;
        }

        release.Should().NotBeNull("the EditTempWritten stage is reached");
        result.Replacements.Should().Be(1);
        File.ReadAllText(path).Should().Be("a=2\n");
        OnlyTheseEntries("lock.ini");
    }

    /// <summary>
    /// F5's boundary: only a sharing or lock violation is waited for. A file that really changed is
    /// the change check's own refusal, at once - not retried, and not re-worded as "in use" (whose
    /// message would still quote the "changed" text as its cause).
    /// </summary>
    [Fact]
    public async Task A_changed_file_is_refused_as_changed_and_not_retried_as_in_use()
    {
        var path = Write("chg.ini", "a=1\n");
        var wrote = false;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten || wrote) return;
                File.WriteAllText(path, "a=1\nb=2\n");
                wrote = true;
            },
        };

        var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        var ex = (await act.Should().ThrowExactlyAsync<IOException>()).Which;
        wrote.Should().BeTrue();
        ex.Message.Should().StartWith($"File '{path}' changed while it was being edited; nothing was written.");
        ex.Message.Should().NotContainEquivalentOf("in use");
        ex.InnerException.Should().BeNull("the check's own refusal, not a wrapped sharing violation");
        File.ReadAllText(path).Should().Be("a=1\nb=2\n");
        OnlyTheseEntries("chg.ini");
    }

    /// <summary>
    /// F5 and cancellation: a cancel that arrives while the change check waits for an exclusive
    /// holder ends the edit with OperationCanceledException during the wait - not after the retries
    /// as an "in use" IOException - and nothing is written or left beside the file.
    /// </summary>
    [Fact]
    public async Task A_cancel_during_the_checks_wait_for_an_exclusive_holder_writes_nothing()
    {
        var original = "a=1\n"u8.ToArray();
        var path = Write("cx.ini", original);
        using var cts = new CancellationTokenSource();
        FileStream? holder = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.EditTempWritten || holder is not null) return;
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                cts.CancelAfter(20);
            },
        };
        try
        {
            var act = () => svc.EditTextAsync(path, "a=1", "a=2", false, "auto", cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            holder.Should().NotBeNull("the EditTempWritten stage is reached");
        }
        finally
        {
            holder?.Dispose();
        }
        File.ReadAllBytes(path).Should().Equal(original);
        OnlyTheseEntries("cx.ini");
    }

    // ==== P2 round 2, decision A (R2-1, R2-2): a displaced backup that cannot be hashed ================
    //
    // When the shared-read hash of the backup is unavailable for any reason (an ACL denying ReadData,
    // a writer denying read, a byte-range lock), SettleBackup opens it FILE_READ_ATTRIBUTES only:
    // not-found / access denied there -> gone or delete-pending, no RetainedBackup; file ID, size and
    // last-write time all equal to what the edit read -> the previous version, kept as RetainedBackup;
    // any of the three different -> the conflict path (ours to ~wmcp-*.edit, theirs restored, the
    // IOException naming both). DeleteBackupExclusively's error 5 gets the same READ_ATTRIBUTES open.
    // Invariant: never a RetainedBackup of null with a ~wmcp-*.bak left beside the target.

    private static readonly SecurityIdentifier CurrentUser = WindowsIdentity.GetCurrent().User!;

    /// <summary>
    /// Adds an ACE denying the current user FILE_READ_DATA only. The folder's inherited allow stays,
    /// so FILE_READ_ATTRIBUTES, DELETE and a rename are still allowed.
    /// </summary>
    private static void DenyReadData(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.ReadData, AccessControlType.Deny));
        info.SetAccessControl(security);
    }

    /// <summary>True when a shared read open of <paramref name="path"/> is refused as access denied (the ACE took effect).</summary>
    private static bool ReadIsDenied(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Removes every deny ACE for the current user from every file in _tmp. File.Replace copies the
    /// replaced file's DACL to the replacement, so our edit can carry the deny too; the test lifts it
    /// before reading what is on disk.
    /// </summary>
    private void AllowReadAgain()
    {
        foreach (var file in Directory.EnumerateFiles(_tmp))
        {
            try
            {
                var info = new FileInfo(file);
                var security = info.GetAccessControl();
                security.RemoveAccessRuleAll(new FileSystemAccessRule(CurrentUser, FileSystemRights.ReadData, AccessControlType.Deny));
                info.SetAccessControl(security);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort: a file that is gone or being deleted has nothing to read
            }
        }
    }

    /// <summary>Decision A's invariant: a ~wmcp-*.bak left beside the target is exactly the one the result names.</summary>
    private void EveryBackupIsReported(string? retained)
    {
        var backups = Entries().Where(n => Regex.IsMatch(n, BackupName)).Select(n => Path.Combine(_tmp, n)).ToArray();
        if (retained is null)
            backups.Should().BeEmpty("RetainedBackup is null, so no backup may be left beside the target");
        else
            backups.Should().Equal([retained], "the backup left beside the target is the one the result names");
    }

    /// <summary>
    /// R2-1: at BeforeReplace another program renames a DIFFERENT file over the target - other bytes,
    /// other length, a DACL denying the current user ReadData. File.Replace displaces it to the
    /// backup, whose shared hash is then access denied. Today that is read as "delete-pending": the
    /// call succeeds, RetainedBackup is null, and their content is a stray ~wmcp-*.bak. Decided: the
    /// READ_ATTRIBUTES open succeeds (a ReadData deny still allows it), the file ID and size differ,
    /// so it is a conflict - their bytes back at the path, ours in ~wmcp-*.edit, no stray .bak, an
    /// IOException naming the path and the aside. (The restoring rename needs only DELETE, which the
    /// ACE leaves, so on this host the restore succeeds and that is the outcome pinned.)
    /// </summary>
    [Fact]
    public async Task An_unreadable_different_file_renamed_over_the_target_is_a_conflict_not_a_success()
    {
        var path = Write("acl.ini", "a=1\n");
        var theirs = "z=99\n"u8.ToArray();
        bool? denied = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || denied is not null) return;
                var other = Path.Combine(_tmp, "other.tmp");
                File.WriteAllBytes(other, theirs);
                DenyReadData(other);
                denied = ReadIsDenied(other);
                File.Move(other, path, overwrite: true);
            },
        };

        Exception? failure;
        try
        {
            failure = await Record(() => svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            AllowReadAgain();
        }

        denied.Should().BeTrue("precondition: the file renamed over the target denies the current user ReadData");
        failure.Should().BeOfType<IOException>("another program's content was displaced and could not be read: never a success");
        var aside = Only(EditAsideName);
        failure!.Message.Should().Contain(path).And.Contain(aside).And.MatchRegex("(?i)changed by another program");
        File.ReadAllBytes(path).Should().Equal(theirs, "their content is put back at the path");
        File.ReadAllText(aside).Should().Be("a=2\n", "our edit is kept aside, not discarded");
        OnlyTheseEntries("acl.ini", Path.GetFileName(aside));
    }

    /// <summary>
    /// R2-1, the family: each of the three READ_ATTRIBUTES comparisons on its own decides "changed".
    /// The displaced file denies ReadData (so no hash), and differs from what the edit read in
    /// exactly one of: the file ID (a same-length file with the original write time renamed over
    /// the target), the size (rewritten in place, write time put back), the last-write time
    /// (rewritten in place with the same length and a new time). Each is the conflict, never a
    /// success with their content left as a stray backup.
    /// </summary>
    [Theory]
    [InlineData("id")]
    [InlineData("size")]
    [InlineData("time")]
    public async Task An_unreadable_backup_differing_in_one_attribute_is_a_conflict(string differs)
    {
        var path = Write("one.ini", "a=1\n");
        byte[] theirs = differs == "size" ? "z=99\n"u8.ToArray() : "z=9\n"u8.ToArray();
        bool? denied = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || denied is not null) return;
                var stamp = File.GetLastWriteTimeUtc(path);
                switch (differs)
                {
                    case "id":
                        var other = Path.Combine(_tmp, "other.tmp");
                        File.WriteAllBytes(other, theirs);
                        File.SetLastWriteTimeUtc(other, stamp);
                        DenyReadData(other);
                        denied = ReadIsDenied(other);
                        File.Move(other, path, overwrite: true);
                        break;
                    case "size":
                        File.WriteAllBytes(path, theirs);
                        File.SetLastWriteTimeUtc(path, stamp);
                        DenyReadData(path);
                        denied = ReadIsDenied(path);
                        break;
                    default:
                        File.WriteAllBytes(path, theirs);
                        File.SetLastWriteTimeUtc(path, stamp.AddHours(1));
                        DenyReadData(path);
                        denied = ReadIsDenied(path);
                        break;
                }
            },
        };

        Exception? failure;
        try
        {
            failure = await Record(() => svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            AllowReadAgain();
        }

        denied.Should().BeTrue("precondition: the displaced file denies the current user ReadData");
        failure.Should().BeOfType<IOException>($"the displaced file's {differs} differs from what was read: a conflict, not a success");
        var aside = Only(EditAsideName);
        failure!.Message.Should().Contain(aside).And.MatchRegex("(?i)changed by another program");
        File.ReadAllBytes(path).Should().Equal(theirs, "their content is put back at the path");
        File.ReadAllText(aside).Should().Be("a=2\n");
        OnlyTheseEntries("one.ini", Path.GetFileName(aside));
    }

    /// <summary>
    /// Decision A, "If the move or the restore fails, the existing 'nothing was deleted, here are
    /// both paths' error applies": the R2-1 conflict with the restoring move failing (seam). Our
    /// edit is aside, their unreadable version stays in the backup, and the IOException names both.
    /// </summary>
    [Fact]
    public async Task An_unreadable_changed_backup_whose_restore_fails_names_both_files()
    {
        var path = Write("rf.ini", "a=1\n");
        var theirs = "z=99\n"u8.ToArray();
        bool? denied = null;
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || denied is not null) return;
                var other = Path.Combine(_tmp, "other.tmp");
                File.WriteAllBytes(other, theirs);
                DenyReadData(other);
                denied = ReadIsDenied(other);
                File.Move(other, path, overwrite: true);
            },
            ConflictRestoreMove = (backup, _) =>
            {
                backupSeen = backup;
                throw new IOException("simulated: the restoring move failed");
            },
        };

        Exception? failure;
        try
        {
            failure = await Record(() => svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            AllowReadAgain();
        }

        denied.Should().BeTrue("precondition");
        failure.Should().BeOfType<IOException>("never a success");
        backupSeen.Should().NotBeNull("the conflict path ran and attempted the restore");
        var aside = Only(EditAsideName);
        var backup = Only(BackupName);
        failure!.Message.Should().Contain(aside).And.Contain(backup).And.MatchRegex("(?i)nothing was deleted");
        File.ReadAllBytes(backup).Should().Equal(theirs);
        File.ReadAllText(aside).Should().Be("a=2\n");
        OnlyTheseEntries(Path.GetFileName(aside), Path.GetFileName(backup));
    }

    /// <summary>
    /// Decision A, DeleteBackupExclusively: at BeforeBackupOpen (the shared hash already matched)
    /// the unchanged backup is made to deny ReadData. The exclusive GENERIC_READ|DELETE open fails
    /// with 5, which today means "delete-pending": RetainedBackup is null and the .bak is left as
    /// litter. Decided: the READ_ATTRIBUTES open succeeds, so it is the original - RetainedBackup
    /// names it.
    /// </summary>
    [Fact]
    public async Task A_backup_denying_read_data_at_the_exclusive_open_is_retained_and_named()
    {
        var path = Write("xd.ini", "a=1\n");
        string? backupSeen = null;
        bool? denied = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen || backupSeen is not null) return;
                backupSeen = arg;
                DenyReadData(arg);
                denied = ReadIsDenied(arg);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult? result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            AllowReadAgain();
        }

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        denied.Should().BeTrue("precondition: the backup denies the current user ReadData");
        File.Exists(backupSeen).Should().BeTrue("nothing deleted it");
        result.RetainedBackup.Should().Be(backupSeen, "a backup that still exists is named, never left as unreported litter");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n", "it is the original");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        EveryBackupIsReported(result.RetainedBackup);
    }

    /// <summary>
    /// Decision A, the first hash: right after the replace (the ReplaceFile seam, before
    /// SettleBackup looks at the backup) the unchanged backup is made to deny ReadData. The shared
    /// hash is access denied, which today returns null - success with a stray .bak. Decided: the
    /// READ_ATTRIBUTES open succeeds and ID, size and write time equal what was read, so it is the
    /// previous version: RetainedBackup names it.
    /// </summary>
    [Fact]
    public async Task A_backup_denying_read_data_at_the_first_hash_with_its_content_unchanged_is_retained()
    {
        var path = Write("fd.ini", "a=1\n");
        string? backupSeen = null;
        bool? denied = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
                backupSeen = backup;
                DenyReadData(backup!);
                denied = ReadIsDenied(backup!);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult? result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            AllowReadAgain();
        }

        backupSeen.Should().NotBeNull("the replace ran");
        denied.Should().BeTrue("precondition: the backup denies the current user ReadData");
        result.RetainedBackup.Should().Be(backupSeen, "an unreadable backup that is still the previous version is kept and named");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        EveryBackupIsReported(result.RetainedBackup);
    }

    /// <summary>
    /// R2-2: at BeforeReplace a writer opens the target ReadWrite without FILE_SHARE_READ, writes
    /// different bytes (another length) and stays open. File.Replace moves its file to the backup,
    /// whose shared hash is a sharing violation - today read as "a writer holds the previous
    /// version": success, their content parked in RetainedBackup. Decided: the READ_ATTRIBUTES open
    /// (not subject to sharing) shows the size and write time changed - the conflict. The restore
    /// rename is allowed by the writer's FILE_SHARE_DELETE, so their bytes go back at the path.
    /// </summary>
    [Theory]
    [InlineData(FileShare.Delete)]
    [InlineData(FileShare.Write | FileShare.Delete)]
    public async Task A_writer_that_rewrote_the_file_and_still_holds_it_denying_read_is_a_conflict(FileShare share)
    {
        var path = Write("live.ini", "a=1\n");
        var theirs = "z=99\n"u8.ToArray();
        FileStream? writer = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || writer is not null) return;
                writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, share);
                writer.Write(theirs);
                writer.Flush();
            },
        };

        Exception? failure;
        try
        {
            failure = await Record(() => svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            writer?.Dispose();
        }

        writer.Should().NotBeNull("the BeforeReplace stage is reached");
        failure.Should().BeOfType<IOException>("the writer changed the content: the conflict error, not a success");
        var aside = Only(EditAsideName);
        failure!.Message.Should().Contain(path).And.Contain(aside).And.MatchRegex("(?i)changed by another program");
        File.ReadAllBytes(path).Should().Equal(theirs, "their content is put back at the path");
        File.ReadAllText(aside).Should().Be("a=2\n");
        OnlyTheseEntries("live.ini", Path.GetFileName(aside));
    }

    /// <summary>
    /// Decision A, "Restore under a live writer": the R2-2 writer still holds the backup when the
    /// restore runs, and the restore fails (seam). That is never a success: the IOException names
    /// our aside file and the backup holding their content, and nothing is deleted.
    /// </summary>
    [Fact]
    public async Task A_failed_restore_under_a_live_writer_names_both_files()
    {
        var path = Write("lw.ini", "a=1\n");
        var theirs = "z=99\n"u8.ToArray();
        FileStream? writer = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || writer is not null) return;
                writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
                writer.Write(theirs);
                writer.Flush();
            },
            ConflictRestoreMove = (_, _) => throw new IOException("simulated: the backup is held, the rename failed"),
        };

        Exception? failure;
        try
        {
            failure = await Record(() => svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            writer?.Dispose();
        }

        writer.Should().NotBeNull("the BeforeReplace stage is reached");
        failure.Should().BeOfType<IOException>("never a success");
        var aside = Only(EditAsideName);
        var backup = Only(BackupName);
        failure!.Message.Should().Contain(aside).And.Contain(backup).And.MatchRegex("(?i)nothing was deleted");
        File.ReadAllBytes(backup).Should().Equal(theirs);
        File.ReadAllText(aside).Should().Be("a=2\n");
        OnlyTheseEntries(Path.GetFileName(aside), Path.GetFileName(backup));
    }

    /// <summary>
    /// Decision A, row 5: at BeforeReplace a writer (sharing read, write and delete) rewrites the
    /// target with the same length, gives it a new write time, and holds a byte-range lock over it.
    /// The shared open of the backup succeeds but the hash read hits the lock (33), which today
    /// means "unreadable mid-way: keep it" - success, their content in RetainedBackup. Decided: the
    /// hash is unavailable, so the READ_ATTRIBUTES comparison runs; the write time differs - the
    /// conflict, not a retained backup.
    /// </summary>
    [Fact]
    public async Task A_byte_range_lock_on_a_backup_rewritten_with_a_new_write_time_is_a_conflict()
    {
        var path = Write("lk.ini", "a=1\n");
        var theirs = "z=9\n"u8.ToArray();
        FileStream? writer = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || writer is not null) return;
                var stamp = File.GetLastWriteTimeUtc(path);
                writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                writer.Write(theirs);
                writer.Flush();
                File.SetLastWriteTimeUtc(writer.SafeFileHandle, stamp.AddHours(1));
                writer.Lock(0, theirs.Length);
            },
        };

        Exception? failure;
        try
        {
            failure = await Record(() => svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            if (writer is not null)
            {
                writer.Unlock(0, theirs.Length);
                writer.Dispose();
            }
        }

        writer.Should().NotBeNull("the BeforeReplace stage is reached");
        failure.Should().BeOfType<IOException>("a same-length write with a new time is a change: the conflict, not a retained backup");
        var aside = Only(EditAsideName);
        failure!.Message.Should().Contain(aside).And.MatchRegex("(?i)changed by another program");
        File.ReadAllBytes(path).Should().Equal(theirs, "their content is put back at the path");
        File.ReadAllText(aside).Should().Be("a=2\n");
        OnlyTheseEntries("lk.ini", Path.GetFileName(aside));
    }

    /// <summary>
    /// Row 5's guard: the same byte-range lock with NOTHING written. The hash is unavailable, the
    /// READ_ATTRIBUTES comparison finds ID, size and write time unchanged: the previous version is
    /// held by someone, so it is kept as RetainedBackup and the edit stands (P2-A).
    /// </summary>
    [Fact]
    public async Task A_byte_range_lock_on_an_unchanged_backup_keeps_it_retained()
    {
        var path = Write("lu.ini", "a=1\n");
        FileStream? holder = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || holder is not null) return;
                holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                holder.Lock(0, 4);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult? result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
            holder.Should().NotBeNull("the BeforeReplace stage is reached");
            result.RetainedBackup.Should().NotBeNull("the previous version is still held by another program");
            Path.GetFileName(result.RetainedBackup).Should().MatchRegex(BackupName);
            EveryBackupIsReported(result.RetainedBackup);
        }
        finally
        {
            if (holder is not null)
            {
                holder.Unlock(0, 4);
                holder.Dispose();
            }
        }

        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        File.ReadAllText(result.RetainedBackup!).Should().Be("a=1\n");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
    }

    // ==== P2 round 2 GREEN: DeleteBackupExclusively's two keep-it exits after a successful open ======

    /// <summary>
    /// GREEN A7: the exclusive open succeeds (a READER may stay - the open shares read), but that
    /// reader holds a byte-range lock, so the re-hash through the exclusive handle cannot read the
    /// content. Unverified content is never deleted: the backup is kept, named as RetainedBackup,
    /// and the edit stands (no conflict - the shared hash already matched).
    /// </summary>
    [Fact]
    public async Task A_backup_locked_by_a_reader_at_the_exclusive_rehash_is_retained_and_named()
    {
        var path = Write("rl.ini", "a=1\n");
        FileStream? reader = null;
        string? backupSeen = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen || reader is not null) return;
                backupSeen = arg;
                reader = new FileStream(arg, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                reader.Lock(0, 4);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult? result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            if (reader is not null)
            {
                reader.Unlock(0, 4);
                reader.Dispose();
            }
        }

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        result.RetainedBackup.Should().Be(backupSeen, "content the exclusive handle could not re-read is kept, never deleted");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        EveryBackupIsReported(result.RetainedBackup);
    }

    /// <summary>
    /// GREEN A8: the re-hash matched, but the delete through the exclusive handle is refused - the
    /// backup was made read-only at BeforeBackupDelete (FILE_WRITE_ATTRIBUTES is not subject to the
    /// handle's sharing), and FileDispositionInfo fails on a read-only file. The backup is still
    /// there, so it is named as RetainedBackup, never left as unreported litter.
    /// </summary>
    [Fact]
    public async Task A_backup_whose_delete_is_refused_is_retained_and_named()
    {
        var path = Write("ro.ini", "a=1\n");
        string? backupSeen = null;
        bool? readOnly = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupDelete || backupSeen is not null) return;
                backupSeen = arg;
                File.SetAttributes(arg, File.GetAttributes(arg) | FileAttributes.ReadOnly);
                readOnly = (File.GetAttributes(arg) & FileAttributes.ReadOnly) != 0;
            },
        };

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        backupSeen.Should().NotBeNull("the BeforeBackupDelete stage is reached");
        readOnly.Should().BeTrue("precondition: the backup was made read-only while the exclusive handle was open");
        File.Exists(backupSeen).Should().BeTrue("the delete was refused");
        result.RetainedBackup.Should().Be(backupSeen, "a backup the delete could not remove is named");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        EveryBackupIsReported(result.RetainedBackup);
    }

    // ==== P2 round 3 (R3-1, R3-2): what a failed attributes-only open means, and when file IDs count ====
    //
    // R3-1: a displaced backup is GONE only when the attributes-only open fails with Win32 error 2 or
    // 3, or with 5 whose NT status is STATUS_DELETE_PENDING (0xC0000056). Every other failure - 5 with
    // STATUS_ACCESS_DENIED (0xC0000022), 21 (device not ready), 53/59/64 (network), 1920 (file cannot be
    // accessed) - keeps the backup and names it as RetainedBackup. One rule for SettleBackup's
    // existence pre-check (formerly File.Exists), Compare, and DeleteBackupExclusively's error-5 check
    // (IsGone). R3-2: file IDs are compared only when the volume keeps them across a rename
    // (FILE_SUPPORTS_OPEN_BY_FILE_ID), as PersistentFileIds reports for the backup's handle.
    //
    // Both seams are internal settable properties the implementation adds (AttributesOpen,
    // PersistentFileIds). They are reached by reflection so this file compiles before they exist;
    // until then every row below fails at SetSeam, naming the missing property.

    private const uint StatusAccessDenied = 0xC0000022;
    private const uint StatusDeletePending = 0xC0000056;

    private static void SetSeam(FileSystemService svc, string name, object value)
    {
        var property = typeof(FileSystemService).GetProperty(name,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        property.Should().NotBeNull($"the R3 seam FileSystemService.{name} must exist (internal, settable)");
        property!.SetValue(svc, value);
    }

    private static void SetAttributesOpen(FileSystemService svc,
        Func<string, (Microsoft.Win32.SafeHandles.SafeFileHandle Handle, int Error, uint NtStatus)> open) =>
        SetSeam(svc, "AttributesOpen", open);

    private static void SetPersistentFileIds(FileSystemService svc, Func<Microsoft.Win32.SafeHandles.SafeFileHandle, bool> persistent) =>
        SetSeam(svc, "PersistentFileIds", persistent);

    /// <summary>What production does, done by the test: FILE_READ_ATTRIBUTES, every share mode, OPEN_EXISTING, the \\?\ form.</summary>
    private static (Microsoft.Win32.SafeHandles.SafeFileHandle Handle, int Error, uint NtStatus) RealAttributesOpen(string path)
    {
        var handle = CreateFileForAttributes(FileSystemService.ExtendedLengthPath(path), 0x80, 0x7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return (handle, handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0, 0);
    }

    /// <summary>An attributes-only open that failed with this Win32 error and NT status.</summary>
    private static (Microsoft.Win32.SafeHandles.SafeFileHandle Handle, int Error, uint NtStatus) FailedOpen(int error, uint status) =>
        (new Microsoft.Win32.SafeHandles.SafeFileHandle(new IntPtr(-1), ownsHandle: true), error, status);

    private static bool IsBackup(string path) => Regex.IsMatch(Path.GetFileName(path), BackupName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileForAttributes(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    /// <summary>
    /// R3-1, Compare: a holder that shares DELETE only (no read share, no write access) opens the
    /// target at BeforeReplace, so after the replace the backup's shared hash is a sharing violation
    /// and Compare decides. The existence pre-check sees the real file (the backup's first attributes
    /// open passes through); every later attributes open of the backup fails with the row's error
    /// and NT status. Only 2, 3 and 5 + DELETE_PENDING say gone (no RetainedBackup); 5 +
    /// ACCESS_DENIED, 21, 53, 59, 64 and 1920 keep the backup and name it. Never a conflict, and the
    /// edit stands either way. Before R3-1, Compare read every failed open as gone.
    /// </summary>
    [Theory]
    [InlineData(5, StatusAccessDenied, false)]
    [InlineData(21, 0u, false)]
    [InlineData(64, 0u, false)]
    [InlineData(53, 0u, false)]
    [InlineData(59, 0u, false)]
    [InlineData(1920, 0u, false)]
    [InlineData(5, StatusDeletePending, true)]
    [InlineData(2, 0u, true)]
    [InlineData(3, 0u, true)]
    public async Task An_unreadable_backup_whose_attributes_open_fails_is_kept_unless_the_failure_says_gone(int error, uint status, bool gone)
    {
        var path = Write("r31c.ini", "a=1\n");
        FileStream? holder = null;
        var opens = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || holder is not null) return;
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            },
        };
        SetAttributesOpen(svc, p =>
            !IsBackup(p) ? RealAttributesOpen(p)
            : Interlocked.Increment(ref opens) == 1 ? RealAttributesOpen(p)
            : FailedOpen(error, status));

        WindowsMcp.Abstractions.Models.FileEditResult? result = null;
        Exception? failure;
        try
        {
            failure = await Record(async () => result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            holder?.Dispose();
        }

        holder.Should().NotBeNull("the BeforeReplace stage is reached");
        failure.Should().BeNull("a backup whose attributes cannot be read is never a conflict");
        opens.Should().BeGreaterThanOrEqualTo(2, "the pre-check and Compare each open the backup for its attributes");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        var backup = Only(BackupName);   // the seam only reports a failure; the file is still there
        if (gone)
        {
            result!.RetainedBackup.Should().BeNull($"error {error} with NT status 0x{status:X8} says the backup is gone");
        }
        else
        {
            result!.RetainedBackup.Should().Be(backup, $"error {error} with NT status 0x{status:X8} does not say the backup is gone: it is kept and named");
            File.ReadAllText(backup).Should().Be("a=1\n", "it is the previous version");
        }
    }

    /// <summary>
    /// R3-1, the existence pre-check (formerly File.Exists) with the shared hash failing too (the
    /// same delete-only holder): EVERY attributes open of the backup fails with the row's error. The
    /// gone set ends the settle with no RetainedBackup; the rest keep the backup and name it - so a
    /// pre-check that reads 5 + ACCESS_DENIED (or 21, 64, ...) as "not there" fails here.
    /// </summary>
    [Theory]
    [InlineData(5, StatusAccessDenied, false)]
    [InlineData(21, 0u, false)]
    [InlineData(64, 0u, false)]
    [InlineData(1920, 0u, false)]
    [InlineData(5, StatusDeletePending, true)]
    [InlineData(2, 0u, true)]
    [InlineData(3, 0u, true)]
    public async Task A_backup_no_attributes_open_can_reach_is_kept_unless_the_failure_says_gone(int error, uint status, bool gone)
    {
        var path = Write("r31a.ini", "a=1\n");
        FileStream? holder = null;
        var opens = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || holder is not null) return;
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            },
        };
        SetAttributesOpen(svc, p =>
        {
            if (!IsBackup(p)) return RealAttributesOpen(p);
            Interlocked.Increment(ref opens);
            return FailedOpen(error, status);
        });

        WindowsMcp.Abstractions.Models.FileEditResult? result = null;
        Exception? failure;
        try
        {
            failure = await Record(async () => result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            holder?.Dispose();
        }

        holder.Should().NotBeNull("the BeforeReplace stage is reached");
        failure.Should().BeNull("a backup whose attributes cannot be read is never a conflict");
        opens.Should().BeGreaterThan(0, "the pre-check opens the backup for its attributes");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        var backup = Only(BackupName);
        if (gone)
            result!.RetainedBackup.Should().BeNull($"error {error} with NT status 0x{status:X8} says the backup is gone");
        else
            result!.RetainedBackup.Should().Be(backup, $"error {error} with NT status 0x{status:X8} does not say the backup is gone: it is kept and named");
    }

    /// <summary>
    /// R3-1, the pre-check on its own: nothing holds the backup, so its shared hash would match and
    /// it would be opened exclusively and deleted - but every attributes open of it fails. A
    /// gone-set failure ends the settle at the pre-check: BeforeBackupOpen is never reached (File.Exists
    /// reached it). Any other failure must not lose track of the backup: it is either cleaned up
    /// (deleted through the exclusive handle) or kept and named - never left unreported. Decision 1
    /// (round-3 GREEN) picks the first: a not-gone pre-check failure continues the normal settle, so
    /// here the exclusive open is reached and deletes it.
    /// </summary>
    [Theory]
    [InlineData(5, StatusAccessDenied, false)]
    [InlineData(21, 0u, false)]
    [InlineData(64, 0u, false)]
    [InlineData(5, StatusDeletePending, true)]
    [InlineData(2, 0u, true)]
    [InlineData(3, 0u, true)]
    public async Task The_existence_pre_check_reads_a_failed_attributes_open_by_the_same_rule(int error, uint status, bool gone)
    {
        var path = Write("r31p.ini", "a=1\n");
        string? exclusive = null;
        var opens = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage == FileSystemService.Stage.BeforeBackupOpen) exclusive = arg;
            },
        };
        SetAttributesOpen(svc, p =>
        {
            if (!IsBackup(p)) return RealAttributesOpen(p);
            Interlocked.Increment(ref opens);
            return FailedOpen(error, status);
        });

        var result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");

        opens.Should().BeGreaterThan(0, "the pre-check opens the backup for its attributes, not File.Exists");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        if (gone)
        {
            exclusive.Should().BeNull($"error {error} with NT status 0x{status:X8} at the pre-check says gone: the backup is not opened again");
            result.RetainedBackup.Should().BeNull("a backup the pre-check finds gone is not kept");
        }
        else
        {
            // Decision 1 (round-3 GREEN): a pre-check failure that does not say gone continues the
            // normal settle - the shared hash matches, the exclusive open deletes it - so the backup
            // is cleaned up, not kept merely because its attributes could not be read.
            exclusive.Should().NotBeNull($"error {error} with NT status 0x{status:X8} at the pre-check does not say gone: the settle goes on to the exclusive open");
            result.RetainedBackup.Should().BeNull("the shared hash matched and the exclusive open deleted it");
            EveryBackupIsReported(result.RetainedBackup);
        }
    }

    /// <summary>
    /// R3-1, IsGone: at BeforeBackupOpen (the shared hash matched) the backup is made to deny the
    /// current user ReadData, so the exclusive GENERIC_READ|DELETE open fails with 5 and
    /// DeleteBackupExclusively asks the attributes open. From that point every attributes open of
    /// the backup fails with the row's error. Only the gone set drops the backup; 5 + ACCESS_DENIED,
    /// 21, 64 and the rest keep it and name it. Before R3-1 any failed attributes open there meant
    /// gone. (The real delete-pending file through this path is
    /// <see cref="A_backup_marked_delete_pending_before_the_exclusive_open_is_not_reported_as_retained"/>.)
    /// </summary>
    [Theory]
    [InlineData(5, StatusAccessDenied, false)]
    [InlineData(21, 0u, false)]
    [InlineData(64, 0u, false)]
    [InlineData(53, 0u, false)]
    [InlineData(1920, 0u, false)]
    [InlineData(5, StatusDeletePending, true)]
    [InlineData(2, 0u, true)]
    [InlineData(3, 0u, true)]
    public async Task A_backup_whose_exclusive_open_is_denied_is_kept_unless_its_attributes_open_says_gone(int error, uint status, bool gone)
    {
        var path = Write("r31x.ini", "a=1\n");
        string? backupSeen = null;
        bool? denied = null;
        var opensAfter = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen || backupSeen is not null) return;
                DenyReadData(arg);
                denied = ReadIsDenied(arg);
                backupSeen = arg;
            },
        };
        SetAttributesOpen(svc, p =>
        {
            if (!IsBackup(p) || backupSeen is null) return RealAttributesOpen(p);
            Interlocked.Increment(ref opensAfter);
            return FailedOpen(error, status);
        });

        WindowsMcp.Abstractions.Models.FileEditResult? result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            AllowReadAgain();
        }

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        denied.Should().BeTrue("precondition: the backup denies the current user ReadData, so the exclusive open fails with 5");
        opensAfter.Should().BeGreaterThan(0, "DeleteBackupExclusively's error 5 asks the attributes open");
        File.Exists(backupSeen).Should().BeTrue("nothing deleted it; the seam only reports a failure");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        if (gone)
        {
            result.RetainedBackup.Should().BeNull($"error {error} with NT status 0x{status:X8} says the backup is gone");
        }
        else
        {
            result.RetainedBackup.Should().Be(backupSeen, $"error {error} with NT status 0x{status:X8} does not say the backup is gone: it is kept and named");
            File.ReadAllText(backupSeen!).Should().Be("a=1\n", "it is the previous version");
            EveryBackupIsReported(result.RetainedBackup);
        }
    }

    /// <summary>
    /// R3-2: at BeforeReplace another program renames a byte-identical copy of the file, stamped
    /// with the original write time, over the target - same size, same time, a different file ID -
    /// and a delete-only holder (no read share, no write) keeps it open, so the backup cannot be
    /// hashed and Compare decides. Where the volume does not keep file IDs across a rename
    /// (PersistentFileIds false) the ID proves nothing: size and time match, so it is the previous
    /// version, kept and named - not a conflict. Where it does (true, NTFS), the new ID is a
    /// different file: the conflict, our edit aside and theirs put back.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unreadable_backup_with_only_a_new_file_id_is_a_conflict_only_where_ids_persist(bool persistent)
    {
        var path = Write("r32.ini", "a=1\n");
        var original = "a=1\n"u8.ToArray();
        FileStream? holder = null;
        var asked = 0;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || holder is not null) return;
                var stamp = File.GetLastWriteTimeUtc(path);
                var other = Path.Combine(_tmp, "other.tmp");
                File.WriteAllBytes(other, original);
                File.SetLastWriteTimeUtc(other, stamp);
                File.Move(other, path, overwrite: true);
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            },
        };
        SetPersistentFileIds(svc, _ =>
        {
            Interlocked.Increment(ref asked);
            return persistent;
        });

        WindowsMcp.Abstractions.Models.FileEditResult? result = null;
        Exception? failure;
        try
        {
            failure = await Record(async () => result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            holder?.Dispose();
        }

        holder.Should().NotBeNull("the BeforeReplace stage is reached");
        asked.Should().BeGreaterThan(0, "whether IDs persist is asked of the backup's volume before the IDs are compared");
        if (persistent)
        {
            failure.Should().BeOfType<IOException>("a persistent file ID that changed is a different file: the conflict");
            var aside = Only(EditAsideName);
            failure!.Message.Should().Contain(aside).And.MatchRegex("(?i)changed by another program");
            File.ReadAllBytes(path).Should().Equal(original, "their (byte-identical) file is put back at the path");
            File.ReadAllText(aside).Should().Be("a=2\n", "our edit is kept aside");
            OnlyTheseEntries("r32.ini", Path.GetFileName(aside));
        }
        else
        {
            failure.Should().BeNull("an ID that need not survive a rename proves nothing; size and time match");
            File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
            var backup = Only(BackupName);
            result!.RetainedBackup.Should().Be(backup, "the unreadable previous version is kept and named");
            File.ReadAllBytes(backup).Should().Equal(original);
            Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
            EveryBackupIsReported(result.RetainedBackup);
        }
    }

    // ==== P2 round 3 GREEN: the real attributes open, the real NT status, the real volume query ======
    //
    // The R3 rows above drive the AttributesOpen / PersistentFileIds seams. These drive the real
    // CreateFileW + RtlGetLastNtStatus and GetVolumeInformationByHandleW: a backup the current user
    // may not even read the attributes of (an ACE denying ReadData|ReadAttributes on it AND
    // ListDirectory on the folder - the folder's list right alone would grant FILE_READ_ATTRIBUTES)
    // fails the attributes open with 5 and STATUS_ACCESS_DENIED, which must not read as gone; the
    // real delete-pending half (5 + STATUS_DELETE_PENDING) is the F9 pair.

    private const FileSystemRights NoAttributes = FileSystemRights.ReadData | FileSystemRights.ReadAttributes;

    /// <summary>Denies the current user ReadData|ReadAttributes on the backup and ListDirectory on _tmp.</summary>
    private void DenyEvenAttributes(string backup)
    {
        var file = new FileInfo(backup);
        var fileSecurity = file.GetAccessControl();
        fileSecurity.AddAccessRule(new FileSystemAccessRule(CurrentUser, NoAttributes, AccessControlType.Deny));
        file.SetAccessControl(fileSecurity);
        var folder = new DirectoryInfo(_tmp);
        var folderSecurity = folder.GetAccessControl();
        folderSecurity.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.ListDirectory, AccessControlType.Deny));
        folder.SetAccessControl(folderSecurity);
    }

    /// <summary>Lifts the folder deny first (the file ACLs cannot be read without it), then every file deny.</summary>
    private void AllowEverythingAgain()
    {
        var folder = new DirectoryInfo(_tmp);
        var folderSecurity = folder.GetAccessControl();
        folderSecurity.RemoveAccessRuleAll(new FileSystemAccessRule(CurrentUser, FileSystemRights.ListDirectory, AccessControlType.Deny));
        folder.SetAccessControl(folderSecurity);
        AllowReadAgain();
    }

    [DllImport("ntdll.dll")]
    private static extern uint RtlGetLastNtStatus();

    /// <summary>The real attributes-only open, with the NT status read straight after it - the precondition probe.</summary>
    private static (int Error, uint NtStatus) ProbeAttributesOpen(string path)
    {
        using var handle = CreateFileForAttributes(FileSystemService.ExtendedLengthPath(path), 0x80, 0x7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return handle.IsInvalid ? (Marshal.GetLastPInvokeError(), RtlGetLastNtStatus()) : (0, 0);
    }

    /// <summary>
    /// R3-1 through the real open, the existence pre-check and Compare: the replace displaces the
    /// file, then its backup is made unreadable down to its attributes. The real attributes open
    /// fails with 5 and STATUS_ACCESS_DENIED - not gone - so the pre-check goes on, the shared hash
    /// is denied, Compare's open fails the same way, and the backup is kept and named. A pre-check
    /// or Compare that read every error 5 as gone (or a status read that said DELETE_PENDING) drops it.
    /// </summary>
    [Fact]
    public async Task A_backup_denied_even_its_attributes_after_the_replace_is_kept_through_the_real_open()
    {
        var path = Write("r31real.ini", "a=1\n");
        string? displaced = null;
        (int Error, uint NtStatus)? probe = null;
        var svc = new FileSystemService
        {
            ReplaceFile = (source, destination, backup) =>
            {
                File.Replace(source, destination, backup, ignoreMetadataErrors: true);
                displaced = backup;
                DenyEvenAttributes(backup!);
                probe = ProbeAttributesOpen(backup!);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult? result = null;
        Exception? failure;
        try
        {
            failure = await Record(async () => result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            AllowEverythingAgain();
        }

        displaced.Should().NotBeNull("the replace ran");
        probe.Should().Be((5, StatusAccessDenied), "precondition: the real attributes open of the backup fails as access denied, not delete-pending");
        failure.Should().BeNull("a backup whose attributes cannot be read is never a conflict");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        result!.RetainedBackup.Should().Be(displaced, "5 + STATUS_ACCESS_DENIED does not say gone: the backup is kept and named");
        File.ReadAllText(displaced!).Should().Be("a=1\n", "it is the previous version");
        Entries().Where(n => Regex.IsMatch(n, EditAsideName)).Should().BeEmpty("this is not a conflict");
        EveryBackupIsReported(result.RetainedBackup);
    }

    /// <summary>
    /// R3-1 through the real open, IsGone: the shared hash matched, then at BeforeBackupOpen the
    /// backup is made unreadable down to its attributes. The exclusive open fails with 5, and the
    /// real attributes open says 5 + STATUS_ACCESS_DENIED - not gone - so the backup is kept and named.
    /// </summary>
    [Fact]
    public async Task A_backup_denied_even_its_attributes_before_the_exclusive_open_is_kept_through_the_real_open()
    {
        var path = Write("r31realx.ini", "a=1\n");
        string? backupSeen = null;
        (int Error, uint NtStatus)? probe = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, arg) =>
            {
                if (stage != FileSystemService.Stage.BeforeBackupOpen || backupSeen is not null) return;
                backupSeen = arg;
                DenyEvenAttributes(arg);
                probe = ProbeAttributesOpen(arg);
            },
        };

        WindowsMcp.Abstractions.Models.FileEditResult? result;
        try
        {
            result = await svc.EditTextAsync(path, "a=1", "a=2", false, "auto");
        }
        finally
        {
            AllowEverythingAgain();
        }

        backupSeen.Should().NotBeNull("the BeforeBackupOpen stage is reached");
        probe.Should().Be((5, StatusAccessDenied), "precondition: the real attributes open of the backup fails as access denied, not delete-pending");
        File.ReadAllText(path).Should().Be("a=2\n", "the edit stands");
        result.RetainedBackup.Should().Be(backupSeen, "5 + STATUS_ACCESS_DENIED does not say gone: the backup is kept and named");
        File.ReadAllText(backupSeen!).Should().Be("a=1\n", "it is the previous version");
        EveryBackupIsReported(result.RetainedBackup);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetVolumeInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeFlags(string root, IntPtr name, uint nameSize, IntPtr serial, IntPtr maxComponent, out uint flags, IntPtr fsName, uint fsNameSize);

    /// <summary>
    /// R3-2 through the real volume query: the R3-2 scenario (a byte-identical copy with the original
    /// write time renamed over the target, held delete-only so the backup cannot be hashed) with no
    /// PersistentFileIds seam, on the temp volume, which keeps file IDs across a rename (NTFS:
    /// FILE_SUPPORTS_OPEN_BY_FILE_ID). GetVolumeInformationByHandleW on the backup's attributes-only
    /// handle must say so, or the new ID is ignored and their file is taken for the previous version.
    /// </summary>
    [Fact]
    public async Task On_a_volume_whose_ids_persist_the_real_query_makes_a_new_file_id_a_conflict()
    {
        GetVolumeFlags(Path.GetPathRoot(_tmp)!, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var flags, IntPtr.Zero, 0)
            .Should().BeTrue($"the temp volume's flags are readable (error {Marshal.GetLastPInvokeError()})");
        (flags & 0x01000000).Should().NotBe(0u, "precondition: the temp volume keeps file IDs across a rename (NTFS)");

        var path = Write("r32real.ini", "a=1\n");
        var original = "a=1\n"u8.ToArray();
        FileStream? holder = null;
        var svc = new FileSystemService
        {
            StageHook = (stage, _) =>
            {
                if (stage != FileSystemService.Stage.BeforeReplace || holder is not null) return;
                var stamp = File.GetLastWriteTimeUtc(path);
                var other = Path.Combine(_tmp, "other.tmp");
                File.WriteAllBytes(other, original);
                File.SetLastWriteTimeUtc(other, stamp);
                File.Move(other, path, overwrite: true);
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            },
        };

        Exception? failure;
        try
        {
            failure = await Record(async () => await svc.EditTextAsync(path, "a=1", "a=2", false, "auto"));
        }
        finally
        {
            holder?.Dispose();
        }

        holder.Should().NotBeNull("the BeforeReplace stage is reached");
        failure.Should().BeOfType<IOException>("the real query says IDs persist, and the ID changed: the conflict");
        var aside = Only(EditAsideName);
        failure!.Message.Should().Contain(aside).And.MatchRegex("(?i)changed by another program");
        File.ReadAllBytes(path).Should().Equal(original, "their file is put back at the path");
        File.ReadAllText(aside).Should().Be("a=2\n", "our edit is kept aside");
        OnlyTheseEntries("r32real.ini", Path.GetFileName(aside));
    }
}

/// <summary>
/// F2: <see cref="FileSystemService.ExtendedLengthPath"/>, the path the raw CreateFileW in
/// DeleteBackupExclusively opens. The <c>\\?\</c> form turns off Win32 normalisation, so the path
/// must be made full (dots resolved, '/' turned into '\') before the prefix goes on; a UNC path
/// takes <c>\\?\UNC\</c>; a path already in device form is left alone. Pure string work: no file
/// is touched.
/// </summary>
[Trait("Category", "Unit")]
public class FileSystemServiceExtendedLengthPathTests
{
    [Theory]
    [InlineData(@"C:\cfg\~wmcp-0123456789abcdef.bak", @"\\?\C:\cfg\~wmcp-0123456789abcdef.bak")]
    [InlineData(@"C:/cfg/a.bak", @"\\?\C:\cfg\a.bak")]
    [InlineData(@"C:\cfg\sub\..\.\a.bak", @"\\?\C:\cfg\a.bak")]
    [InlineData(@"\\server\share\cfg\a.bak", @"\\?\UNC\server\share\cfg\a.bak")]
    [InlineData(@"//server/share/cfg/a.bak", @"\\?\UNC\server\share\cfg\a.bak")]
    [InlineData(@"\\server\share\cfg\..\a.bak", @"\\?\UNC\server\share\a.bak")]
    public void A_full_path_gets_the_extended_length_prefix(string input, string expected)
    {
        FileSystemService.ExtendedLengthPath(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"\\?\C:\cfg\a.bak")]
    [InlineData(@"\\?\UNC\server\share\cfg\a.bak")]
    [InlineData(@"\\.\C:\cfg\a.bak")]
    [InlineData(@"\\?\C:\cfg\..\a.bak")]   // device form is taken literally: not re-normalised, not double-prefixed
    public void A_path_already_in_device_form_is_returned_unchanged(string input)
    {
        FileSystemService.ExtendedLengthPath(input).Should().Be(input);
    }

    [Fact]
    public void A_path_over_MAX_PATH_keeps_every_character_after_the_prefix()
    {
        var path = @"C:\" + new string('d', 240) + @"\" + new string('e', 40) + @"\~wmcp-0123456789abcdef.bak";
        path.Length.Should().BeGreaterThan(260);

        FileSystemService.ExtendedLengthPath(path).Should().Be(@"\\?\" + path);
    }

    [Fact]
    public void A_relative_path_is_made_full_first()
    {
        FileSystemService.ExtendedLengthPath("rel.bak").Should().Be(@"\\?\" + Path.GetFullPath("rel.bak"));
    }
}
