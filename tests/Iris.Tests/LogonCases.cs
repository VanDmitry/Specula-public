using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace Specula.Desktop.Tests;

internal static partial class Program
{
    private sealed class FakeTasks : ILogonTasks
    {
        public List<LogonEntry> Entries = [];
        public int Writes;
        public Action? OnRead;
        public IReadOnlyList<LogonEntry> Read()
        {
            var snapshot = Entries.ToArray();
            OnRead?.Invoke();
            OnRead = null;
            return snapshot;
        }
        public void Apply(LogonEntry? expected, string name, string? definition)
        {
            Check(Entries.SingleOrDefault() == expected, "expected entry");
            if (expected != null) Check(expected.Name == name, "same name");
            Writes++;
            Entries = definition == null ? [] : [new(name, definition, false)];
        }
    }

    private static void LogonCases(RuntimeState home, Guid id)
    {
        const string user = "S-1-5-21-1-2-3-1001";
        const string exe = @"C:\Fixture\Desktop\Specula.exe";
        var backend = new FakeTasks();
        var logon = new Logon(backend, user, @"Fixture\User", exe);
        Refuses(() => logon.Change(home, LogonChange.FirstConsent));
        Check(backend.Writes == 0, "no consent");
        home.Decide(id, "accepted");
        Check(logon.Change(home, LogonChange.FirstConsent) == LogonState.Enabled, "first consent");
        var entry = backend.Entries.Single();
        var ns = Logon.Ns;
        var xml = XElement.Parse(entry.Xml);
        string Field(string name) => xml.Descendants(ns + name).Single().Value;
        Check(Field("Command") == exe && Field("Arguments") == "--tray" && Field("ExecutionTimeLimit") == "PT0S" &&
            Field("RunLevel") == "LeastPrivilege" && Field("LogonType") == "InteractiveToken" &&
            Field("MultipleInstancesPolicy") == "IgnoreNew" && xml.Descendants(ns + "LogonTrigger").Count() == 1 &&
            xml.Descendants(ns + "UserId").All(e => e.Value == user), "single interactive trigger");
        Check(logon.Change(home, LogonChange.Enable) == LogonState.Enabled && backend.Writes == 1, "idempotent");
        foreach (var (key, value) in new[]
        {
            ("Enabled","false"), ("ExecutionTimeLimit","PT1H"), ("DisallowStartIfOnBatteries","true"),
            ("StopIfGoingOnBatteries","true"), ("StartWhenAvailable","false"), ("RunLevel","HighestAvailable"),
            ("LogonType","Password"), ("Command",@"C:\Elsewhere\Specula.exe"), ("Arguments","--watch"),
            ("UserId","other"), ("WorkingDirectory",@"C:\Other"), ("Source","foreign"),
            ("MultipleInstancesPolicy","Parallel"), ("Count","1"), ("Interval","PT5M")
        })
        {
            var changed = new XElement(xml);
            changed.Descendants(ns + key).First().Value = value;
            Block(entry with { Xml = changed.ToString() });
        }
        foreach (var (parent, key) in new[]
        {
            ("Settings","RunOnlyIfIdle"), ("Settings","RunOnlyIfNetworkAvailable"), ("LogonTrigger","EndBoundary"),
            ("Actions","Exec"), ("Triggers","LogonTrigger"), ("Triggers","BootTrigger")
        })
        {
            var changed = new XElement(xml);
            changed.Element(ns + parent)?.Add(new XElement(ns + key, true));
            if (parent == "LogonTrigger") changed.Descendants(ns + parent).Single().Add(new XElement(ns + key, "2030"));
            Block(entry with { Xml = changed.ToString() });
        }
        Block(entry with { Name = "Specula NodeA Collector" });
        Block(entry, entry);
        backend.Entries = [entry];
        var foreign = entry with { Name = "Specula NodeA Collector" };
        backend.OnRead = () => backend.Entries = [foreign];
        Refuses(() => logon.Change(home, LogonChange.Disable));
        Check(backend.Entries.Single() == foreign && backend.Writes == 1, "task changed during disable");
        backend.Entries = [];
        backend.OnRead = () => backend.Entries = [foreign];
        Refuses(() => logon.Change(home, LogonChange.Enable));
        Check(backend.Entries.Single() == foreign && backend.Writes == 1, "another task during registration");
        void Block(params LogonEntry[] list)
        {
            var writes = backend.Writes;
            backend.Entries = [..list];
            Check(logon.Change(home, LogonChange.FirstConsent) == LogonState.Blocked, "block conflicting task");
            Refuses(() => logon.Change(home, LogonChange.Disable));
            Refuses(() => logon.Change(home, LogonChange.Enable));
            Check(backend.Writes == writes, "no changes");
        }
        xml.Descendants(ns + "Source").Single().Remove();
        xml.Descendants(ns + "Arguments").Single().Value = "--watch";
        xml.Element(ns + "Triggers")!.Add(new XElement(ns + "TimeTrigger",
            new XElement(ns + "Repetition", new XElement(ns + "Interval", "PT15M"))));
        var old = entry with { Xml = xml.ToString() };
        Block(old with { Active = true });
        backend.Entries = [old];
        Check(logon.Change(home, LogonChange.FirstConsent) == LogonState.Legacy && backend.Writes == 1, "no silent upgrade");
        Refuses(() => logon.Change(home, LogonChange.ReplaceLegacy));
        home.SetMode("paused");
        Check(logon.Change(home, LogonChange.ReplaceLegacy) == LogonState.Enabled && backend.Writes == 2 &&
            backend.Entries.Single().Name == old.Name && home.Mode == "paused", "same slot");
        Check(logon.Change(home, LogonChange.Disable) == LogonState.Missing && backend.Writes == 3, "disable");
        Check(new Logon(backend, user, "fixture", exe).Read() == LogonState.Missing && backend.Writes == 3, "no re-enable");
        const string system = @"C:\Windows\System32", profile = @"C:\Synthetic";
        const string directory = @"C:\Local\Specula-Receiver\Logon-0000001";
        const string receiverName = Logon.ReceiverTask.Name;
        var receiver = new Logon.ReceiverTask(@"C:\Local", @"C:\Programs", user, @"Fixture\User",
            path => path == directory + @"\Start-Receiver.ps1"
                ? "1BBCAD29320F20847A515CC854063CDA0DDAEA20CDCFF45EB6B5E0E9EE15FBD4" : "", new System.Collections.Generic.HashSet<string> { "1BBCAD29320F20847A515CC854063CDA0DDAEA20CDCFF45EB6B5E0E9EE15FBD4", "042896DC1966B8A6214E5383ABA5B8B931CFA049D17AAFA37EB8A77C859B95DA", "DBA0082EC68E72D47FA926DCC91FB9B00961CEB4342554A0C2AA567144A5A6D3" });
        var task = $"""
            <Task xmlns="{ns}">
              <Triggers><LogonTrigger><UserId>Fixture\User</UserId></LogonTrigger></Triggers>
              <Principals><Principal><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy></Settings>
              <Actions><Exec><Command>C:\Programs\PowerShell\7\pwsh.exe</Command>
              <Arguments>-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{directory}\Start-Receiver.ps1"</Arguments>
              <WorkingDirectory>{directory}</WorkingDirectory></Exec></Actions>
            </Task>
            """;
        bool Conflict(string input, Logon.ReceiverTask known, string name = receiverName)
            => Logon.Relevant(name, input, system, profile, known);
        Check(Conflict(task, receiver with { ApprovedDigests = null }), "no approved receiver");
        Check(!Conflict(task, receiver), "independent receiver");
        Check(!Conflict(task.Replace("<RunLevel>LeastPrivilege</RunLevel>", ""), receiver), "COM default run level");
        Check(Conflict(task.Replace("</Principal>", "<RunLevel>HighestAvailable</RunLevel></Principal>"), receiver),
            "duplicate run level");
        Check(Conflict(task.Replace("LeastPrivilege", ""), receiver), "empty run level");
        Check(!Conflict(task, receiver with { Digest = _ => "042896DC1966B8A6214E5383ABA5B8B931CFA049D17AAFA37EB8A77C859B95DA" }), "updated receiver");
        Check(!Conflict(task, receiver with { Digest = _ => "DBA0082EC68E72D47FA926DCC91FB9B00961CEB4342554A0C2AA567144A5A6D3" }), "receiver 0.1.31");
        Check(Conflict(task, receiver with { Digest = _ => "" }), "unknown receiver binary");
        Check(Conflict(task, receiver, "other"), "foreign receiver task");
        foreach (var bad in new[] { task.Replace("pwsh.exe","Specula.exe"), task.Replace("pwsh.exe","cmd.exe"),
            task.Replace("Hidden","Hidden -Command x"), task.Replace("LeastPrivilege","HighestAvailable"),
            task.Replace(user,"foreign"), task.Replace(@"Fixture\User", "other"), task.Replace("IgnoreNew","Parallel"),
            task.Replace("</Actions>", "<Exec/></Actions>"), task.Replace("</Triggers>", "<BootTrigger/></Triggers>"),
            task.Replace("Start-Receiver","Other"), task.Replace("</Exec>", "<Arguments>extra</Arguments></Exec>") })
            Check(Conflict(bad, receiver), "unknown receiver wrapper or owner");
        foreach (var direction in new[] { "To-StationB", "From-StationB" })
        {
            string name = "Specula Exchange - Robocopy - " + direction;
            string relay = $"""
                <Task xmlns="{ns}">
                  <Triggers><TimeTrigger/><LogonTrigger/></Triggers>
                  <Actions><Exec><Command>{system}\wscript.exe</Command>
                  <Arguments>//B //NoLogo "{profile}\Specula-Exchange\Startup\{direction}.vbs"</Arguments></Exec></Actions>
                </Task>
                """;
            Check(Logon.Relevant(name, relay, system, profile), "unrecognized exchange");
            Check(Logon.Relevant(name+"x", relay, system, profile), "renamed exchange");
            foreach (var bad in new[] { relay.Replace(".vbs", ".vbs /run"), relay.Replace(profile, @"C:\Other"),
                relay.Replace("wscript", "cmd"), relay.Replace("wscript", "Specula"), relay.Replace("wscript", "Specula.Cli"),
                relay.Replace("</Actions>", "<Exec/></Actions>"), relay.Replace("TimeTrigger", "BootTrigger"),
                relay.Replace("Startup", "Watch-SpeculaCollector") })
                Check(Logon.Relevant(name, bad, system, profile), "unknown wrapper");
        }
        Check(Logon.Relevant("P5", "Watch-SpeculaCollector", system, profile), "P5");
        Check(Logon.Relevant("other", "Specula.Cli.exe", system, profile), "renamed CLI");
        Console.WriteLine("PASS fake scheduler, first consent, settings, foreign and duplicate tasks, migration, P5, Exchange");
    }
}
