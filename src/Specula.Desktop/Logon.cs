using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Xml.Linq;

namespace Specula.Desktop;

internal enum LogonState { Missing, Enabled, Legacy, Blocked, Unavailable }
internal enum LogonChange { FirstConsent, Enable, ReplaceLegacy, Disable }

internal sealed record LogonEntry(string Name, string Xml, bool Active);
internal interface ILogonTasks
{
    IReadOnlyList<LogonEntry> Read();
    void Apply(LogonEntry? expected, string name, string? definition);
}

// Keep the original root task name. No CREATE_OR_UPDATE, wildcard deletion or automatic migration.
internal sealed class Logon(ILogonTasks tasks, string sid, string account, string executable)
{
    internal static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private string Name => "Specula Partner " + sid;
    private const string Source = "Specula.Partner.Iris/1";
    private string Package => Path.GetDirectoryName(Path.GetDirectoryName(executable))!;
    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private bool Mine(string? user) => Same(user, sid) || Same(user, account);

    internal static Logon? ForInstalledDesktop()
    {
#if DEBUG || IRIS_TEST
        return null;
#else
        if (Environment.GetEnvironmentVariable("SPECULA_D01_HOME") != null ||
            Environment.GetEnvironmentVariable("SPECULA_HOME") != null) return null;
        string folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string exe = Path.Combine(folder, "Specula.exe");
        if (!Same(Path.GetFileName(folder), "Desktop") || !Same(Environment.ProcessPath, exe) ||
            !File.Exists(Path.Combine(folder, "..", "CLI", "Specula.Cli.exe"))) return null;
        using var identity = WindowsIdentity.GetCurrent();
        return new(new WindowsLogonTasks(), identity.User!.Value, identity.Name, exe);
#endif
    }

    internal sealed record ReceiverTask(string Local, string Programs, string Sid, string Account,
        Func<string, string> Digest, IReadOnlySet<string>? ApprovedDigests = null)
    {
        internal const string Name = "Specula-Receiver-0000001-Logon";
        internal bool Matches(XElement task)
        {
            bool Owner(string? user) => Same(user, Sid) || Same(user, Account);
            var dir = Path.Combine(Local, "Specula-Receiver", "Logon-0000001");
            var script = Path.Combine(dir, "Start-Receiver.ps1");
            var exe = Path.Combine(Programs, "PowerShell", "7", "pwsh.exe");
            if (task.Name != Ns + "Task" || task.Elements(Ns + "Actions").Count() != 1 ||
                task.Elements(Ns + "Triggers").Count() != 1 || task.Elements(Ns + "Principals").Count() != 1 ||
                task.Element(Ns + "Actions")!.Elements().ToArray() is not [var action] ||
                action.Name != Ns + "Exec" ||
                !action.Elements().Select(e => e.Name).SequenceEqual(new[] { Ns+"Command", Ns+"Arguments", Ns+"WorkingDirectory" }) ||
                action.Elements().Any(e => e.HasElements) ||
                !Same(action.Element(Ns+"Command")!.Value, exe) ||
                !Same(action.Element(Ns+"Arguments")!.Value, $"-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File \"{script}\"") ||
                !Same(action.Element(Ns+"WorkingDirectory")!.Value, dir) ||
                task.Element(Ns+"Triggers")!.Elements().ToArray() is not [var trigger] ||
                trigger.Name != Ns+"LogonTrigger" || !Owner(trigger.Element(Ns+"UserId")?.Value) ||
                trigger.Element(Ns+"Repetition") != null ||
                task.Element(Ns+"Principals")!.Elements().ToArray() is not [var principal] ||
                principal.Name != Ns+"Principal" || !Owner(principal.Element(Ns+"UserId")?.Value) ||
                // Scheduler COM omits the default least-privilege level.
                principal.Elements(Ns+"RunLevel").Skip(1).Any() ||
                principal.Element(Ns+"RunLevel")?.Value is not (null or "LeastPrivilege") ||
                principal.Element(Ns+"LogonType")?.Value != "InteractiveToken" ||
                task.Element(Ns+"Settings")?.Element(Ns+"MultipleInstancesPolicy")?.Value != "IgnoreNew")
                return false;
            return ApprovedDigests?.Contains(Digest(script)) == true;
        }
    }

    // Unknown scripts, wrappers and extra actions still block observer task changes.
    internal static bool Relevant(string name, string xml, string system, string profile, ReceiverTask? receiver = null)
    {
        if (xml.Contains("Specula.exe", StringComparison.OrdinalIgnoreCase) ||
            xml.Contains("Specula.Cli.exe", StringComparison.OrdinalIgnoreCase) ||
            xml.Contains("Watch-SpeculaCollector", StringComparison.OrdinalIgnoreCase)) return true;
        if (!name.Contains("Specula", StringComparison.OrdinalIgnoreCase) &&
            !xml.Contains("Specula", StringComparison.OrdinalIgnoreCase)) return false;
        if (name == ReceiverTask.Name && receiver != null)
            return !receiver.Matches(XElement.Parse(xml));
        return true;
    }

    private string Definition()
    {
        XElement E(string key, params object[] content) => new(Ns + key, content);
        return new XElement(Ns + "Task", new XAttribute("version", "1.3"),
            E("RegistrationInfo", E("Source", Source)),
            E("Triggers", E("LogonTrigger", E("Enabled", true), E("UserId", sid))),
            E("Principals", E("Principal", new XAttribute("id", "Owner"), E("UserId", sid),
                E("LogonType", "InteractiveToken"), E("RunLevel", "LeastPrivilege"))),
            E("Settings", E("MultipleInstancesPolicy", "IgnoreNew"),
                E("DisallowStartIfOnBatteries", false), E("StopIfGoingOnBatteries", false),
                E("StartWhenAvailable", true), E("Enabled", true), E("ExecutionTimeLimit", "PT0S"),
                E("RestartOnFailure", E("Interval", "PT1M"), E("Count", 3))),
            E("Actions", new XAttribute("Context", "Owner"), E("Exec", E("Command", executable),
                E("Arguments", "--tray"), E("WorkingDirectory", Package)))).ToString();
    }

    private LogonState Inspect(out LogonEntry? entry)
    {
        var entries = tasks.Read();
        entry = null;
        if (entries.Count == 0) return LogonState.Missing;
        if (entries.Count != 1 || !Same(entries[0].Name, Name)) return LogonState.Blocked;
        entry = entries[0];
        var doc = XElement.Parse(entry.Xml);
        var actions = doc.Element(Ns + "Actions")?.Elements().ToArray();
        var owners = doc.Element(Ns + "Principals")?.Elements().ToArray();
        var triggers = doc.Element(Ns + "Triggers")?.Elements().ToArray();
        if (doc.Name != Ns + "Task" || actions?.Length != 1 || actions[0].Name != Ns + "Exec" ||
            owners?.Length != 1 || owners[0].Name != Ns + "Principal" || triggers is null) return LogonState.Blocked;
        var owner = owners[0];
        var action = actions[0];
        var logons = triggers.Where(t => t.Name == Ns + "LogonTrigger").ToArray();
        string? Value(XElement? element, string key) => element?.Element(Ns + key)?.Value;
        var settings = doc.Element(Ns + "Settings");
        if (!Mine(Value(owner, "UserId")) || Value(owner, "LogonType") != "InteractiveToken" ||
            Value(owner, "RunLevel") is not (null or "LeastPrivilege") ||
            !Same(Value(action, "Command"), executable) ||
            !Same(Path.TrimEndingDirectorySeparator(Value(action, "WorkingDirectory") ?? ""), Package) ||
            logons.Length != 1 || !Mine(Value(logons[0], "UserId")) ||
            Value(logons[0], "Enabled") is not (null or "true") ||
            logons[0].Elements().Any(t => t.Name != Ns + "Enabled" && t.Name != Ns + "UserId") ||
            Value(settings, "Enabled") is not (null or "true") ||
            Value(settings, "ExecutionTimeLimit") != "PT0S" ||
            Value(settings, "StartWhenAvailable") != "true" ||
            Value(settings, "DisallowStartIfOnBatteries") != "false" ||
            Value(settings, "StopIfGoingOnBatteries") != "false" ||
            Value(settings, "RunOnlyIfIdle") is not (null or "false") ||
            Value(settings, "RunOnlyIfNetworkAvailable") is not (null or "false") ||
            Value(settings, "DisallowStartOnRemoteAppSession") is not (null or "false") ||
            Value(settings, "AllowStartOnDemand") is not (null or "true") ||
            Value(settings, "WakeToRun") is not (null or "false") ||
            Value(settings, "Hidden") is not (null or "false") ||
            Value(settings?.Element(Ns + "RestartOnFailure"), "Count") != "3" ||
            Value(settings?.Element(Ns + "RestartOnFailure"), "Interval") != "PT1M" ||
            Value(settings, "MultipleInstancesPolicy") is not (null or "IgnoreNew"))
            return LogonState.Blocked;
        var source = Value(doc.Element(Ns + "RegistrationInfo"), "Source");
        var args = Value(action, "Arguments");
        if (source == Source && args == "--tray" && triggers.Length == 1)
            return LogonState.Enabled;
        if (string.IsNullOrEmpty(source) && args == "--watch" && !entry.Active && triggers.Length == 2 &&
            triggers.Any(t => t.Name == Ns + "TimeTrigger" && Value(t, "Enabled") is null or "true" &&
                t.Element(Ns + "EndBoundary") == null && t.Element(Ns + "ExecutionTimeLimit") == null &&
                Value(t.Element(Ns + "Repetition"), "Interval") == "PT15M"))
            return LogonState.Legacy;
        return LogonState.Blocked;
    }

    public LogonState Read() => Inspect(out _);

    public LogonState Change(RuntimeState home, LogonChange change)
    {
        if (change == LogonChange.ReplaceLegacy && (home.Mode == "running" ||
            ObservationControl.HasLease(home)))
            throw new InvalidOperationException("Сначала завершите прежний сбор.");
        var before = Inspect(out var entry);
        bool remove = change == LogonChange.Disable;
        if (remove && before == LogonState.Missing) return before;
        if (!remove && !RuntimeState.Permitted(home.Consent, home.Identity?.NodeId ?? Guid.Empty, DateTimeOffset.UtcNow))
            throw new InvalidOperationException("Сначала подтвердите участие.");
        if (!remove && before == LogonState.Enabled) return before;
        if (change == LogonChange.FirstConsent && before != LogonState.Missing) return before;
        if (before != (change switch
            {
                LogonChange.Disable => LogonState.Enabled,
                LogonChange.ReplaceLegacy => LogonState.Legacy,
                _ => LogonState.Missing
            })) throw new InvalidOperationException("Задание изменилось или принадлежит другой установке.");
        var definition = remove ? null : Definition();
        if (tasks.Read().SingleOrDefault() != entry)
            throw new InvalidOperationException("Список заданий изменился.");
        tasks.Apply(entry, Name, definition);
        var after = Read();
        if (after != (remove ? LogonState.Missing : LogonState.Enabled))
            throw new InvalidOperationException("Не удалось подтвердить автозапуск.");
        return after;
    }
}

#if !DEBUG && !IRIS_TEST
internal sealed class WindowsLogonTasks : ILogonTasks
{
    private static dynamic Connect()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service.GetFolder(@"\");
    }

    public IReadOnlyList<LogonEntry> Read()
    {
        var entries = new List<LogonEntry>();
        using var owner = WindowsIdentity.GetCurrent();
        Scan(Connect(), entries, new Logon.ReceiverTask(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            owner.User!.Value, owner.Name, ReceiverDigest));
        return entries;
    }

    private static string ReceiverDigest(string script)
    {
        try
        {
            foreach (var path in new[] { script, Path.GetDirectoryName(script)!, Path.GetDirectoryName(Path.GetDirectoryName(script))! })
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return "";
            using var stream = File.OpenRead(script);
            return stream.Length is > 0 and <= 65536
                ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static void Scan(dynamic folder, List<LogonEntry> entries, Logon.ReceiverTask receiver)
    {
        foreach (dynamic task in folder.GetTasks(1)) // include hidden tasks
        {
            string name = task.Name;
            string xml = task.Xml;
            string key = (string)folder.Path == @"\" ? name : (string)task.Path;
            if (Logon.Relevant(key, xml, Environment.SystemDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), receiver))
                entries.Add(new(key, xml, (int)task.State is 2 or 4));
        }
        foreach (dynamic child in folder.GetFolders(0))
            if (!string.Equals((string)child.Path, @"\Microsoft", StringComparison.OrdinalIgnoreCase))
                Scan(child, entries, receiver);
    }

    public void Apply(LogonEntry? expected, string name, string? definition)
    {
        dynamic folder = Connect();
        if (expected != null && !string.Equals((string)folder.GetTask(name).Xml, expected.Xml, StringComparison.Ordinal))
            throw new InvalidOperationException("Задание изменилось.");
        if (definition == null)
        {
            if (expected == null) throw new InvalidOperationException();
            folder.DeleteTask(name, 0);
            return;
        }
        // TASK_CREATE or TASK_UPDATE only. Interactive token of current user, no stored password.
        folder.RegisterTask(name, definition, expected == null ? 2 : 4, null, null, 3, null);
    }
}
#endif
