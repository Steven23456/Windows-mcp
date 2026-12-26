using System.Reflection;
using System.Runtime.InteropServices;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using Xunit.Sdk;

namespace WindowsMcp.Tests.Services;

/// <summary>
/// P5 review round (F1, F5): the members the review's fixes add, reached by name so the test project
/// compiles against the tree before and after they land. A RED row that needs a member which does not
/// exist yet fails with a message naming it, not with a compile error that would take the whole test
/// project down. Once src has landed these can become direct calls.
/// </summary>
internal static class P5Seams
{
    /// <summary>The shape the F1 registry seam yields: one row per Services subkey.</summary>
    internal static readonly Type RegistryDriverRowsType =
        typeof(Func<IEnumerable<(string Name, string? DisplayName, int? Type, int? Start)>>);

    /// <summary>
    /// Builds a <see cref="ServiceControlService"/> through its internal seam constructor, matching
    /// <paramref name="args"/> to parameters by name; every other parameter takes its default.
    /// <paramref name="strict"/>: a name the constructor does not have fails the test (a RED row that
    /// needs the seam); otherwise it is dropped (an existing row that only wants to pin the seam when
    /// it exists, so the default never reads the live registry).
    /// </summary>
    internal static ServiceControlService NewService(bool strict, params (string Name, object? Value)[] args)
    {
        var ctor = typeof(ServiceControlService)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var parameters = ctor.GetParameters();

        foreach (var (name, _) in args)
        {
            if (strict && parameters.All(p => p.Name != name))
                throw new XunitException(
                    $"P5: ServiceControlService's internal constructor has no '{name}' parameter yet " +
                    $"(has: {string.Join(", ", parameters.Select(p => p.Name))}).");
        }

        var values = parameters.Select(p =>
        {
            foreach (var (name, value) in args)
            {
                if (name == p.Name) return value;
            }
            if (p.HasDefaultValue) return p.DefaultValue;
            throw new XunitException($"P5: no value for the required constructor parameter '{p.Name}'.");
        }).ToArray();

        return (ServiceControlService)ctor.Invoke(values);
    }

    /// <summary>True when <see cref="StartupDriverEntry"/> has the F5 <c>ImageUnreadable</c> member.</summary>
    internal static PropertyInfo? ImageUnreadableProperty =>
        typeof(StartupDriverEntry).GetProperty("ImageUnreadable", BindingFlags.Instance | BindingFlags.Public);

    /// <summary>F5: the entry's <c>ImageUnreadable</c>, or a test failure naming the missing member.</summary>
    internal static bool ImageUnreadable(StartupDriverEntry entry)
    {
        var property = ImageUnreadableProperty
            ?? throw new XunitException("F5: StartupDriverEntry has no ImageUnreadable member yet.");
        return (bool)property.GetValue(entry)!;
    }

    /// <summary>F5: a <see cref="StartupDriverEntry"/> built with <c>ImageUnreadable</c> (its last positional parameter).</summary>
    internal static StartupDriverEntry DriverEntry(
        string name, string displayName, string status, string startType,
        string? imagePath, bool targetExists, bool trusted, string? signer, bool imageUnreadable)
    {
        var ctor = typeof(StartupDriverEntry).GetConstructors()
            .FirstOrDefault(c =>
            {
                var p = c.GetParameters();
                return p.Length == 9 && p[8].Name == "ImageUnreadable" && p[8].ParameterType == typeof(bool);
            })
            ?? throw new XunitException("F5: StartupDriverEntry has no ImageUnreadable (last positional) parameter yet.");
        return (StartupDriverEntry)ctor.Invoke(new object?[]
        {
            name, displayName, status, startType, imagePath, targetExists, trusted, signer, imageUnreadable,
        });
    }

    // ---- F5: the NT device name of a drive, so \Device\HarddiskVolumeN paths can be built ----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string lpDeviceName, char[] lpTargetPath, uint ucchMax);

    /// <summary>
    /// The NT device a drive letter maps to (<c>C:</c> → <c>\Device\HarddiskVolume3</c>), the first
    /// target QueryDosDevice reports.
    /// </summary>
    internal static string DeviceOf(string driveLetterColon)
    {
        var buffer = new char[4096];
        var n = QueryDosDevice(driveLetterColon, buffer, (uint)buffer.Length);
        if (n == 0)
            throw new XunitException($"QueryDosDevice({driveLetterColon}) failed: {Marshal.GetLastPInvokeError()}");
        var all = new string(buffer, 0, (int)n);
        return all.Split('\0', StringSplitOptions.RemoveEmptyEntries)[0];
    }

    // ---- F1: an independent oracle over HKLM\SYSTEM\CurrentControlSet\Services --------------

    /// <summary>
    /// Every Services subkey whose <c>Type</c> is 1 (kernel) or 2 (file system), with its raw
    /// <c>Start</c> (null when absent, not a DWORD, or unreadable). Read-only.
    /// </summary>
    internal static IReadOnlyList<(string Name, int Type, int? Start)> RegistryKernelAndFsDrivers()
    {
        var list = new List<(string, int, int?)>();
        using var services = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services")!;
        foreach (var name in services.GetSubKeyNames())
        {
            try
            {
                using var key = services.OpenSubKey(name);
                if (key?.GetValue("Type") is not int type || type is not (1 or 2)) continue;
                list.Add((name, type, key.GetValue("Start") as int?));
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }
        return list;
    }

    /// <summary>The registry Start value as the start-type name (0 Boot … 4 Disabled).</summary>
    internal static string StartName(int start) => start switch
    {
        0 => "Boot",
        1 => "System",
        2 => "Automatic",
        3 => "Manual",
        4 => "Disabled",
        _ => "Unknown",
    };

    /// <summary>The Windows directory's drive, as <c>C:</c>.</summary>
    internal static string SystemDrive =>
        Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!.TrimEnd('\\');
}
