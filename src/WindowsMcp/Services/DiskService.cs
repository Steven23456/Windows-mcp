using System.Text.Json;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

namespace WindowsMcp.Services;

public sealed class DiskService : IDiskService
{
    private const int TopN = 10;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly IFileSystemService _fs;
    private readonly IPowerShellService _ps;

    /// <summary>The most files a stale report returns: the oldest ones. A seam for tests.</summary>
    internal int MaxStaleEntries { get; set; } = 1000;

    public DiskService(IFileSystemService fs, IPowerShellService ps)
    {
        _fs = fs;
        _ps = ps;
    }

    // P2: the file reports aggregate over EVERY file, so they stream through EnumerateAsync (the
    // search's walk, with no cap and no hit list held) and never call the bounded SearchAsync.
    public async Task<DiskUsageEntry[]> GetUsageAsync(string root, CancellationToken ct = default)
    {
        var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await foreach (var hit in _fs.EnumerateAsync(root, "*", ct).WithCancellation(ct))
        {
            var key = GetTopLevelDir(root, hit.Path);
            totals[key] = totals.GetValueOrDefault(key) + hit.Size;
        }
        return totals
            .Select(t => new DiskUsageEntry(t.Key, t.Value, FormatBytes(t.Value)))
            .OrderByDescending(e => e.SizeBytes)
            .Take(TopN)
            .ToArray();
    }

    public async Task<FileTypeEntry[]> GetFileTypesAsync(string root, CancellationToken ct = default)
    {
        var totals = new Dictionary<string, (int Count, long Bytes)>(StringComparer.Ordinal);
        await foreach (var hit in _fs.EnumerateAsync(root, "*", ct).WithCancellation(ct))
        {
            var key = Path.GetExtension(hit.Path).ToLowerInvariant();
            var (count, bytes) = totals.GetValueOrDefault(key);
            totals[key] = (count + 1, bytes + hit.Size);
        }
        return totals
            .Select(t => new FileTypeEntry(string.IsNullOrEmpty(t.Key) ? "(none)" : t.Key, t.Value.Count, t.Value.Bytes, FormatBytes(t.Value.Bytes)))
            .OrderByDescending(e => e.SizeBytes)
            .Take(TopN)
            .ToArray();
    }

    public async Task<StaleFileEntry[]> GetStaleAsync(string root, int olderThanDays = 365, CancellationToken ct = default)
    {
        var threshold = DateTime.UtcNow.AddDays(-olderThanDays);
        int cap = MaxStaleEntries;
        // The newest kept file on top: a max-heap of at most cap entries, so a walk of C:\ holds
        // the oldest cap files, never every stale one (the response grew without bound before).
        // Ties on the time break by path, so which files survive the cut - and their order - is
        // the same on every run, whatever order the walk met them in.
        var oldest = new PriorityQueue<FileSearchHit, FileSearchHit>(Comparer<FileSearchHit>.Create((a, b) => StaleOrder(b, a)));
        await foreach (var hit in _fs.EnumerateAsync(root, "*", ct).WithCancellation(ct))
        {
            if (hit.Modified >= threshold) continue;
            if (oldest.Count < cap) oldest.Enqueue(hit, hit);
            else if (cap > 0 && oldest.TryPeek(out var newestKept, out _) && StaleOrder(hit, newestKept) < 0)
                oldest.EnqueueDequeue(hit, hit);
        }
        return oldest.UnorderedItems
            .Select(e => e.Element)
            .Order(Comparer<FileSearchHit>.Create(StaleOrder))
            .Select(h => new StaleFileEntry(h.Path, h.Size, FormatBytes(h.Size), h.Modified))
            .ToArray();
    }

    /// <summary>Oldest first; equal times by path, case ignored (ordinal), then case: a total order.</summary>
    private static int StaleOrder(FileSearchHit a, FileSearchHit b)
    {
        int byTime = a.Modified.CompareTo(b.Modified);
        if (byTime != 0) return byTime;
        int byPath = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        // Names that differ only in case (a case-sensitive folder) still get one fixed order.
        return byPath != 0 ? byPath : StringComparer.Ordinal.Compare(a.Path, b.Path);
    }

    public async Task<ReclaimableSpace> GetReclaimableAsync(CancellationToken ct = default)
    {
        var result = await _ps.RunAsync(ReclaimableScript, ct);

        // Guard against the silent empty-output failure mode (see storage_health): surface it
        // instead of returning a zeroed/blank result that reads as "nothing reclaimable".
        if (string.IsNullOrWhiteSpace(result.Stdout))
            throw new InvalidOperationException(
                $"reclaimable-space query returned no output (exit {result.ExitCode}). Stderr: {result.Stderr}");

        return JsonSerializer.Deserialize<ReclaimableSpace>(result.Stdout, JsonOpts)
            ?? throw new InvalidOperationException("reclaimable-space query returned unparseable output.");
    }

    internal static string GetTopLevelDir(string root, string filePath)
    {
        var rel = Path.GetRelativePath(root, filePath);
        var parts = rel.Split(Path.DirectorySeparatorChar, 2);
        return parts.Length > 1 ? Path.Combine(root, parts[0]) : root;
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes >= 1_073_741_824L) return $"{bytes / 1_073_741_824.0:F1} GB";
        if (bytes >= 1_048_576L)     return $"{bytes / 1_048_576.0:F1} MB";
        if (bytes >= 1_024L)         return $"{bytes / 1_024.0:F1} KB";
        return $"{bytes} B";
    }

    // PowerShell 5.1-safe: no `??` (PS7-only). [long]$null evaluates to 0, and $null is treated
    // as 0 in arithmetic, so empty/missing folders contribute 0 without null-coalescing.
    private const string ReclaimableScript = @"
$tempSize = (Get-ChildItem -Path $env:TEMP -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
$inetCacheSize = (Get-ChildItem -Path ""$env:LOCALAPPDATA\Microsoft\Windows\INetCache"" -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
$shell = New-Object -ComObject Shell.Application
$recycleBin = $shell.Namespace(0xA)
$recycleBinSize = ($recycleBin.Items() | Measure-Object -Property Size -Sum).Sum
[PSCustomObject]@{
    TempBytes       = [long]$tempSize
    InetCacheBytes  = [long]$inetCacheSize
    RecycleBinBytes = [long]$recycleBinSize
    TotalBytes      = [long]$tempSize + [long]$inetCacheSize + [long]$recycleBinSize
} | ConvertTo-Json";
}
