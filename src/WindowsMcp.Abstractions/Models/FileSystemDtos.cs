namespace WindowsMcp.Abstractions.Models;

/// <summary>An NTFS alternate data stream (e.g. <c>:Zone.Identifier:$DATA</c>).</summary>
public record AlternateStreamInfo(string Name, long Size);

/// <summary>
/// NTFS forensic view of a path: alternate data streams (hidden payloads / Zone.Identifier) and
/// the reparse target if the path is a symlink/junction. <see cref="LinkTarget"/> is null for a
/// normal file/dir.
/// </summary>
public record FileStreamsDto(string Path, string? LinkTarget, AlternateStreamInfo[] AlternateStreams);

public record FileInfoDto(
    string Path,
    long Size,
    DateTime Created,
    DateTime Modified,
    DateTime Accessed,
    string Attributes,
    bool IsDirectory);

public record FileSearchHit(string Path, long Size, DateTime Modified);

/// <summary>
/// P2 (WMCP-09): what a search walk passed over and counted - folders it could not list (and
/// files that vanished or could not be read), directory and file links it did not follow, and
/// cloud-only files it did not open.
/// </summary>
public record SearchSkips(int Inaccessible, int Links, int CloudOnly);

/// <summary>
/// P2-B: why a <c>file_search</c> stopped short and how far it got. <see cref="Reason"/> is
/// <c>candidateBudget</c> | <c>hashBudget</c> | <c>maxResults</c>.
/// </summary>
public record SearchCoverage(string Reason, int CandidatesExamined, long BytesHashed);

/// <summary>
/// P2 decision 1: a name-mode <c>file_search</c>. <see cref="Truncated"/> is true whenever any
/// bound was hit; <see cref="Incomplete"/> is null when the pass was complete.
/// </summary>
public record FileSearchResult(FileSearchHit[] Hits, bool Truncated, int MaxResults, SearchSkips Skipped, SearchCoverage? Incomplete);

public record RegistryValueDto(string Path, string Name, object? Data, string Kind);

public record ServiceDto(string Name, string DisplayName, string Status, string StartType);

public record EventLogEntryDto(int Id, string Source, string Message, string Level, DateTime Time);

public record ScheduledTaskDto(string Name, string Path, string State, DateTime? LastRun, DateTime? NextRun);

/// <summary>
/// Richer scheduled-task projection used by persistence reporting: includes the primary
/// exec action (path + arguments) and the distinct trigger types, across all task folders.
/// P7 SR-1 (additive, trailing, defaulted): <c>ActionKind</c> is "exec", "comHandler", "other" or
/// null (no action); a COM-handler task carries its braced <c>ComClassId</c> and <c>ComData</c>; the
/// principal is <c>PrincipalSid</c> (null when it does not translate), <c>PrincipalIsGroup</c>
/// (GroupId set or a Group logon) and <c>RunsElevated</c> (RunLevel Highest).
/// </summary>
public record ScheduledTaskDetailDto(
    string Name,
    string Path,
    string State,
    string? ActionPath,
    string? ActionArguments,
    string[] Triggers,
    string? ActionKind = null,
    string? ComClassId = null,
    string? ComData = null,
    string? PrincipalSid = null,
    bool PrincipalIsGroup = false,
    bool RunsElevated = false);

/// <summary>
/// One registry key as <c>registry_get</c> returns it without a value name: the key's own values
/// and the names of its immediate sub-keys.
/// </summary>
public record RegistryKeyDto(string Path, RegistryValueDto[] Values, string[] SubKeys);

/// <summary>
/// The outcome of a key delete: whether the key was there at all, and how many descendant keys
/// went with it (counted before the delete; the key itself is not counted).
/// </summary>
public record RegistryKeyDeleteResult(bool Existed, int SubKeysRemoved);

/// <summary>
/// One entry of a <c>file_manage(list)</c> listing (C-1 R3): the full path plus the type, size and
/// hidden flag a caller would otherwise need a <c>file_info</c> round-trip per entry to learn.
/// <see cref="Size"/> is 0 for a directory. <see cref="IsLink"/> (C-1 R4b-6) marks a junction or
/// symlink: it is listed, never descended into, so a self-referencing junction cannot run the walk
/// into the path limit.
/// </summary>
public record FileEntry(string Path, string Name, bool IsDirectory, long Size, DateTime Modified, bool Hidden, bool IsLink = false);

/// <summary>
/// C-1 R4-5: a bounded <c>file_manage(list)</c> listing. <see cref="Truncated"/> is true when the
/// walk stopped at <see cref="MaxEntries"/> with entries left behind, so a caller can tell a
/// complete listing from a capped one.
/// </summary>
public record FileListing(FileEntry[] Entries, bool Truncated, int MaxEntries);

/// <summary>
/// A line window of a text file (C-1): <see cref="Offset"/> is 1-based like upstream,
/// <see cref="Returned"/> is how many lines <see cref="Content"/> holds (joined with <c>\n</c>),
/// and <see cref="Truncated"/> says lines remain past the window.
/// </summary>
public record TextWindow(int TotalLines, int Offset, int Returned, bool Truncated, string Content);

/// <summary>
/// E-9: the outcome of <c>file_edit</c>. <see cref="FirstLine"/> is the 1-based line of the first
/// replacement; <see cref="Encoding"/> is utf-8|utf-16|utf-16-be|utf-32|ascii|latin1;
/// <see cref="LineEndings"/> is crlf|lf|mixed|none as found before the edit.
/// </summary>
public record FileEditResult(
    string Path,
    int Replacements,
    int FirstLine,
    string Encoding,
    bool Bom,
    string LineEndings,
    long BytesBefore,
    long BytesAfter,
    string? RetainedBackup = null);

/// <summary>E-9: <c>file_search</c> with <c>content</c>. <see cref="Content"/> is a .NET regex matched per line.</summary>
public record ContentSearchRequest(
    string Root,
    string Content,
    string? Pattern = null,
    long? MinSize = null,
    DateTime? ModifiedSince = null,
    int MaxMatches = 100,
    int ContextLines = 0);

/// <summary>
/// E-9: one matching line. <see cref="Line"/> is 1-based; <see cref="Before"/> / <see cref="After"/>
/// are null when <c>context_lines</c> is 0.
/// </summary>
public record ContentMatch(string Path, int Line, string Text, string[]? Before = null, string[]? After = null);

/// <summary>E-9: a content search's matches and its counters.</summary>
public record ContentSearchResult(
    ContentMatch[] Matches,
    int FilesSearched,
    int FilesSkipped,
    bool Truncated,
    int MaxMatches);
