using System.Runtime.InteropServices;
using WindowsMcp.Abstractions;

namespace WindowsMcp.Services;

public sealed class PowerService : IPowerService
{
    private readonly IPowerNative _native;

    public PowerService() : this(new Win32PowerNative()) { }

    /// <summary>D-10 R15: the native calls are behind a seam so the refusal path is testable without a power action.</summary>
    internal PowerService(IPowerNative native) => _native = native;

    /// <summary>
    /// What each power action does, in the order refusals list them. Review N5: <see cref="Actions"/>
    /// and <see cref="ExecuteAsync"/> both come from this one table, so the pre-lease check and the
    /// dispatch cannot drift apart.
    /// </summary>
    private static readonly (string Name, Func<IPowerNative, (bool Ok, int Error)> Run)[] Table =
    [
        ("shutdown", native => { native.EnableShutdownPrivilege(); return (native.ExitWindows(PowerExitKind.Shutdown, out int e), e); }),
        ("reboot", native => { native.EnableShutdownPrivilege(); return (native.ExitWindows(PowerExitKind.Reboot, out int e), e); }),
        // Logoff needs no special privilege, but the call is still checked.
        ("logoff", native => (native.ExitWindows(PowerExitKind.Logoff, out int e), e)),
        ("lock", native => (native.LockWorkStation(out int e), e)),
        ("sleep", native => (native.SetSuspendState(hibernate: false, out int e), e)),
        ("hibernate", native => (native.SetSuspendState(hibernate: true, out int e), e)),
    ];

    /// <summary>The power actions <see cref="ExecuteAsync"/> knows, lower case.</summary>
    internal static readonly string[] Actions = Table.Select(t => t.Name).ToArray();

    /// <summary>Review F7: the unknown-action refusal alone, so <c>power_action</c> can run it before it waits for the desktop.</summary>
    internal static void CheckAction(string action)
    {
        if (Array.IndexOf(Actions, (action ?? "").ToLowerInvariant()) < 0)
            throw UnknownAction(action ?? "");
    }

    private static ArgumentException UnknownAction(string action)
        => new($"Unknown power action '{action}'; expected {string.Join('|', Actions)}");

    public Task ExecuteAsync(string action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var name = action.ToLowerInvariant();
        int at = Array.FindIndex(Table, t => t.Name == name);
        if (at < 0) throw UnknownAction(action);
        var (ok, error) = Table[at].Run(_native);

        if (!ok) throw Refused(name, error);
        return Task.CompletedTask;
    }

    /// <summary>
    /// D-10 R15: the OS said no. That is an answer the caller has to read (hibernation switched
    /// off, no interactive desktop to lock, a shutdown already under way), so it is a caller-facing
    /// type carrying the action and Windows' own reason — as a Win32Exception it was masked.
    /// </summary>
    private static InvalidOperationException Refused(string action, int error)
    {
        // Marshal.GetPInvokeErrorMessage is the text Win32Exception(error).Message carries.
        var reason = error != 0
            ? $"{Marshal.GetPInvokeErrorMessage(error)} (Win32 error {error})"
            : "the call failed and Windows reported no error code";
        var hint = action switch
        {
            "sleep" => " Suspend may be disabled on this machine.",
            "hibernate" => " Hibernation may be disabled on this machine (powercfg /h).",
            "lock" => " Locking needs an interactive desktop session.",
            _ => "",
        };
        return new InvalidOperationException($"Windows refused the power action '{action}': {reason}.{hint}");
    }
}
