using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.System.JobObjects;

namespace WindowsMcp.Services;

/// <summary>
/// P1 (WMCP-03, WMCP-10): one Win32 job object per <c>powershell</c> call or background job.
/// Every process assigned to it — and every descendant it starts afterwards, even after its own
/// parent has exited — is a member, so <see cref="Terminate"/> reaches the orphans that
/// <c>Process.Kill(entireProcessTree:true)</c> misses (experiment P1-X2). The job is created with
/// <c>KILL_ON_JOB_CLOSE</c> and the server holds the only handle, so if the server dies at any
/// point, Windows closes the handle and kills the members (P1-X5). <see cref="Detach"/> clears the
/// flag first, which is the only way to let a member outlive the handle.
/// </summary>
/// <remarks>
/// The ownership boundary (plan step 2): only processes IN the job are owned. A descendant
/// started in the moment between <c>Process.Start</c> and <see cref="Assign"/> escapes it.
/// </remarks>
internal sealed class ProcessJob : IDisposable
{
    private readonly object _gate = new();
    private SafeFileHandle? _handle;

    private ProcessJob(SafeFileHandle handle) => _handle = handle;

    /// <summary>CreateJobObject + KILL_ON_JOB_CLOSE; throws <see cref="Win32Exception"/> on failure.</summary>
    public static ProcessJob Create()
    {
        var handle = PInvoke.CreateJobObject(null, null);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error, "CreateJobObject failed");
        }

        var job = new ProcessJob(handle);
        try
        {
            // BREAKAWAY_OK (review F3): a script's explicit CreateProcess(CREATE_BREAKAWAY_FROM_JOB)
            // still succeeds, as before P1. Only an explicit request leaves the job; plain
            // Start-Process children stay in it (SILENT_BREAKAWAY_OK is deliberately not set).
            job.SetLimitFlags(
                JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_BREAKAWAY_OK);
        }
        catch
        {
            job.Dispose();
            throw;
        }
        return job;
    }

    /// <summary>0 on success, else the Win32 error code. Never throws for a Win32 failure.</summary>
    public int Assign(Process process)
    {
        lock (_gate)
        {
            if (_handle is null) return 6; // ERROR_INVALID_HANDLE
            try
            {
                return PInvoke.AssignProcessToJobObject(_handle, process.SafeHandle)
                    ? 0
                    : Marshal.GetLastPInvokeError();
            }
            catch (InvalidOperationException)
            {
                return 6; // the Process has no handle (never started, or disposed)
            }
        }
    }

    /// <summary>TerminateJobObject: kills every member. A no-op after <see cref="Dispose"/> or <see cref="Detach"/>.</summary>
    public void Terminate(uint exitCode = 1)
    {
        lock (_gate)
        {
            if (_handle is null) return;
            PInvoke.TerminateJobObject(_handle, exitCode);
        }
    }

    /// <summary>JobObjectBasicAccountingInformation.ActiveProcesses; 0 after Dispose/Detach.</summary>
    public int ActiveProcesses
    {
        get
        {
            lock (_gate)
            {
                if (_handle is null) return 0;
                Span<byte> buffer = stackalloc byte[Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>()];
                if (!PInvoke.QueryInformationJobObject(_handle, JOBOBJECTINFOCLASS.JobObjectBasicAccountingInformation, buffer, out _))
                    return 0;
                return (int)MemoryMarshal.Read<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(buffer).ActiveProcesses;
            }
        }
    }

    /// <summary>
    /// The live members that are not console hosts. A member started with a new console brings a
    /// <c>conhost.exe</c> into the job, and the script's own conhost can still be shutting down
    /// just after the script exits; counting those would report (and detach) a child that is not
    /// there. This count is what <c>childrenLeftRunning</c> reports.
    /// </summary>
    public int LiveChildProcesses()
    {
        int[] pids;
        lock (_gate)
        {
            if (_handle is null) return 0;
            pids = MemberPids(_handle);
        }

        int count = 0;
        foreach (var pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) continue;
                if (string.Equals(p.ProcessName, "conhost", StringComparison.OrdinalIgnoreCase)) continue;
                count++;
            }
            catch (ArgumentException) { /* exited between the query and the lookup */ }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { count++; /* alive but unreadable: still a member */ }
        }
        return count;
    }

    private static int[] MemberPids(SafeFileHandle handle)
    {
        // JOBOBJECT_BASIC_PROCESS_ID_LIST: two DWORDs, then ULONG_PTR[NumberOfProcessIdsInList]
        // at pointer alignment. Grow until the list fits (ERROR_MORE_DATA).
        int capacity = 32;
        for (int attempt = 0; attempt < 6; attempt++, capacity *= 4)
        {
            const int header = 8; // two DWORDs; the ULONG_PTR list starts at offset 8 on x86 and x64 alike
            var buffer = new byte[header + capacity * IntPtr.Size];
            if (PInvoke.QueryInformationJobObject(handle, JOBOBJECTINFOCLASS.JobObjectBasicProcessIdList, buffer, out _))
            {
                int listed = (int)BitConverter.ToUInt32(buffer, 4);
                var pids = new int[listed];
                for (int i = 0; i < listed; i++)
                {
                    pids[i] = IntPtr.Size == 8
                        ? (int)BitConverter.ToUInt64(buffer, header + i * 8)
                        : (int)BitConverter.ToUInt32(buffer, header + i * 4);
                }
                return pids;
            }
            if (Marshal.GetLastPInvokeError() != 234) break; // not ERROR_MORE_DATA
        }
        return [];
    }

    /// <summary>
    /// Clear KILL_ON_JOB_CLOSE, then close the handle. The members keep running and a later
    /// server exit does not touch them; Windows cannot remove a process from a job, so this is
    /// the only way to let one outlive the handle.
    /// </summary>
    /// <returns>
    /// True when the flag was cleared and the handle closed (or there was nothing to detach).
    /// False when the flag could not be cleared: the handle is then still open, because closing
    /// it would kill the members, and the caller must keep this job alive.
    /// </returns>
    public bool Detach()
    {
        lock (_gate)
        {
            if (_handle is null) return true;
            try { SetLimitFlags(0); }
            catch (Win32Exception) { return false; }
            _handle.Dispose();
            _handle = null;
            return true;
        }
    }

    /// <summary>Close the handle. With KILL_ON_JOB_CLOSE still set, any remaining member is killed.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _handle?.Dispose();
            _handle = null;
        }
    }

    private void SetLimitFlags(JOB_OBJECT_LIMIT flags)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = flags;
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(in info));
        if (!PInvoke.SetInformationJobObject(_handle!, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation, bytes))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetInformationJobObject failed");
    }
}
