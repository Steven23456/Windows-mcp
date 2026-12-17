using System.Reflection;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.System.JobObjects;
using WindowsMcp.Services;

namespace WindowsMcp.Tests.Fixtures;

/// <summary>
/// P1-R1 (review F3): reads a job object's limit flags through
/// <c>QueryInformationJobObject(JobObjectExtendedLimitInformation)</c>, so a test can pin the flags
/// <see cref="ProcessJob.Create"/> sets without depending on whether the test runner's own job
/// allows a breakaway end to end. Read-only: it never sets a flag or assigns a process.
/// </summary>
internal static class JobObjectProbe
{
    public const uint KillOnJobClose = 0x2000;     // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    public const uint BreakawayOk = 0x800;         // JOB_OBJECT_LIMIT_BREAKAWAY_OK
    public const uint SilentBreakawayOk = 0x1000;  // JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK

    /// <summary>
    /// The limit flags of <paramref name="job"/>'s open handle. The handle is private to
    /// <see cref="ProcessJob"/>, so it is read by reflection; if the field is renamed this fails
    /// with a message saying so rather than passing vacuously.
    /// </summary>
    public static uint LimitFlagsOf(ProcessJob job)
    {
        var field = typeof(ProcessJob).GetField("_handle", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("ProcessJob keeps its job handle in a private '_handle' field (update this probe if it moved)");
        var handle = field!.GetValue(job) as SafeFileHandle;
        handle.Should().NotBeNull("the job is still open (not disposed or detached)");
        TryQuery(handle!, out var flags).Should().BeTrue(
            "QueryInformationJobObject(ExtendedLimitInformation) succeeds on a handle we created (Win32 error {0})",
            Marshal.GetLastPInvokeError());
        return flags;
    }

    /// <summary>
    /// The limit flags of the job the test runner itself is in (QueryInformationJobObject with a
    /// NULL handle), or null when the runner is in no job (the query fails).
    /// </summary>
    public static uint? LimitFlagsOfCurrentProcessJob() =>
        TryQuery(null, out var flags) ? flags : null;

    private static bool TryQuery(SafeHandle? handle, out uint flags)
    {
        Span<byte> buffer = stackalloc byte[Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()];
        if (!PInvoke.QueryInformationJobObject(handle!, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation, buffer, out _))
        {
            flags = 0;
            return false;
        }
        flags = (uint)MemoryMarshal.Read<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(buffer).BasicLimitInformation.LimitFlags;
        return true;
    }
}
