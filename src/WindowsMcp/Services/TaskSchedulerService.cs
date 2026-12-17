using WinTask = Microsoft.Win32.TaskScheduler.Task;
using Microsoft.Win32.TaskScheduler;
using WindowsMcp.Abstractions;
using WindowsMcp.Abstractions.Models;

// Suppress ambiguous-reference: TaskScheduler library exports 'Task' which clashes with
// System.Threading.Tasks.Task. We alias the library type above and use System.Threading.Tasks
// explicitly via 'return System.Threading.Tasks.Task.FromResult(...)' patterns.
using SystemTask = System.Threading.Tasks.Task;

namespace WindowsMcp.Services;

public sealed class TaskSchedulerService : ITaskSchedulerService
{
    public System.Threading.Tasks.Task<ScheduledTaskDto[]> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var ts = new TaskService();
        var tasks = ts.RootFolder.AllTasks
            .Select(t => new ScheduledTaskDto(t.Name, t.Path, t.State.ToString(), t.LastRunTime, t.NextRunTime))
            .ToArray();
        return System.Threading.Tasks.Task.FromResult(tasks);
    }

    public System.Threading.Tasks.Task<ScheduledTaskDetailDto[]> ListDetailedAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var ts = new TaskService();
        var list = new List<ScheduledTaskDetailDto>();
        // One account lookup per distinct principal: Translate can go to a domain controller.
        var sids = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? CachedSid(string account) =>
            sids.TryGetValue(account, out var s) ? s : sids[account] = ToSid(account);
        foreach (var t in ts.AllTasks)
        {
            ct.ThrowIfCancellationRequested();
            string? actionPath = null;
            string? actionArgs = null;
            string? actionKind = null, classId = null, comData = null, principalSid = null;
            bool isGroup = false, elevated = false;
            string[] triggers = Array.Empty<string>();
            try
            {
                var def = t.Definition;
                var exec = def.Actions.OfType<ExecAction>().FirstOrDefault();
                if (exec is not null)
                {
                    actionKind = "exec";
                    actionPath = exec.Path;
                    actionArgs = string.IsNullOrEmpty(exec.Arguments) ? null : exec.Arguments;
                }
                else if (def.Actions.OfType<ComHandlerAction>().FirstOrDefault() is { } com)
                {
                    // P7 SR-1: the handler is a CLSID, resolved by the startup report in the task's context.
                    actionKind = "comHandler";
                    classId = com.ClassId.ToString("B").ToUpperInvariant();
                    comData = string.IsNullOrEmpty(com.Data) ? null : com.Data;
                }
                else if (def.Actions.Count > 0)
                {
                    actionKind = "other";
                }
                triggers = def.Triggers.Select(tr => tr.TriggerType.ToString()).Distinct().ToArray();
                (principalSid, isGroup, elevated) = ReadPrincipal(
                    def.Principal.UserId, def.Principal.GroupId,
                    def.Principal.LogonType == TaskLogonType.Group, def.Principal.RunLevel == TaskRunLevel.Highest, CachedSid);
            }
            catch
            {
                // Protected/corrupt task definition: emit name/path/state only.
            }
            list.Add(new ScheduledTaskDetailDto(t.Name, t.Path, t.State.ToString(), actionPath, actionArgs, triggers,
                actionKind, classId, comData, principalSid, isGroup, elevated));
        }
        return System.Threading.Tasks.Task.FromResult(list.ToArray());
    }

    /// <summary>
    /// P7 SR-1: the task's principal as a SID. A group principal (GroupId set, or a Group logon type)
    /// runs as whoever is logged on; RunLevel Highest runs elevated. <paramref name="translate"/> maps
    /// an account name to its SID, or null when it does not translate.
    /// </summary>
    internal static (string? Sid, bool IsGroup, bool RunsElevated) ReadPrincipal(
        string? userId, string? groupId, bool groupLogon, bool highest, Func<string, string?> translate)
    {
        bool isGroup = !string.IsNullOrWhiteSpace(groupId) || groupLogon;
        string? account = isGroup && !string.IsNullOrWhiteSpace(groupId) ? groupId : userId;
        string? sid = string.IsNullOrWhiteSpace(account) ? null : translate(account.Trim());
        return (sid, isGroup, highest);
    }

    // Service-account names the Task Scheduler accepts that NTAccount.Translate does not map.
    private static readonly Dictionary<string, string> ServiceAccounts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LocalSystem"] = "S-1-5-18", ["LocalService"] = "S-1-5-19", ["NetworkService"] = "S-1-5-20",
        [@"NT AUTHORITY\LocalSystem"] = "S-1-5-18", [@"NT AUTHORITY\LocalService"] = "S-1-5-19",
        [@"NT AUTHORITY\NetworkService"] = "S-1-5-20",
    };

    private static string? ToSid(string account)
    {
        if (ServiceAccounts.TryGetValue(account, out var known)) return known;
        if (account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            try { return new System.Security.Principal.SecurityIdentifier(account).Value; }
            catch (ArgumentException) { return null; }
        }
        try
        {
            return new System.Security.Principal.NTAccount(account)
                .Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value;
        }
        catch (Exception ex) when (ex is System.Security.Principal.IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }

    public System.Threading.Tasks.Task<ScheduledTaskDto> GetAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var ts = new TaskService();
        var t = ts.GetTask(name)
            ?? throw new KeyNotFoundException($"Scheduled task '{name}' not found");
        return System.Threading.Tasks.Task.FromResult(
            new ScheduledTaskDto(t.Name, t.Path, t.State.ToString(), t.LastRunTime, t.NextRunTime));
    }

    public SystemTask RunAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var ts = new TaskService();
        var t = ts.GetTask(name) ?? throw new KeyNotFoundException(name);
        t.Run();
        return SystemTask.CompletedTask;
    }

    /// <summary>
    /// D-10 R13: the one trigger form <c>create</c> accepts — a date and time, parsed with the
    /// invariant culture — or an <see cref="ArgumentException"/> naming <c>trigger</c> and the
    /// accepted form, thrown before anything is registered.
    /// </summary>
    internal static DateTime ParseTrigger(string trigger)
    {
        // InvariantCulture: MCP tool args arrive as locale-neutral JSON strings;
        // thread culture could otherwise parse "05/06/2026" differently on en-US vs en-GB.
        if (!string.IsNullOrWhiteSpace(trigger)
            && DateTime.TryParse(trigger, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var when))
            return when;
        throw new ArgumentException(
            $"trigger '{trigger}' is not a date and time. The only trigger create accepts is a one-time start, " +
            "e.g. 2026-05-06T09:00:00; recurring triggers (daily, at logon) are not supported.", nameof(trigger));
    }

    public SystemTask CreateAsync(string name, string command, string trigger, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var start = ParseTrigger(trigger);   // D-10 R13: refused before the scheduler is touched
        using var ts = new TaskService();
        var td = ts.NewTask();
        td.Actions.Add(new ExecAction(command));
        td.Triggers.Add(new TimeTrigger(start));
        ts.RootFolder.RegisterTaskDefinition(name, td);
        return SystemTask.CompletedTask;
    }

    public SystemTask DeleteAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var ts = new TaskService();
        ts.RootFolder.DeleteTask(name);
        return SystemTask.CompletedTask;
    }
}
