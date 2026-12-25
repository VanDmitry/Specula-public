using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Specula.Setup;

internal sealed record LocalReport(bool Allowed, string Summary, string Details);

// No child processes, network calls, test writes or collection of addresses/identifiers.
// The host must verify MSI ownership separately and recheck immediately before the transaction.
internal static class Preflight
{
    private const StringComparison Ord = StringComparison.OrdinalIgnoreCase;
    private const string InstallerPolicy = @"SOFTWARE\Policies\Microsoft\Windows\Installer";
    private const string WindowsVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const ushort Amd64 = 0x8664;
    private const uint FixedDrive = 3;

    internal static LocalReport Inspect(bool russian, string installationBase, long requiredBytes, bool managedInstall)
    {
        string L(string ru, string en) => russian ? ru : en;
        var info = new List<string>();
        LocalReport Stop(string ru, string en) => new(false, L(ru, en), string.Join(Environment.NewLine, info));
        string stage = "OS";
        try
        {
            Version version = Environment.OSVersion.Version;
            if (!OperatingSystem.IsWindows() ||
                !IsWow64Process2(new IntPtr(-1), out _, out ushort native))
                return Stop("Не удалось определить платформу Windows.", "Could not identify Windows.");
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var os = machine.OpenSubKey(WindowsVersion);
            string edition = os?.GetValue("EditionID") as string ?? "?";
            bool desktop = string.Equals(os?.GetValue("InstallationType") as string, "Client", Ord);
            info.Add($"Windows NT {version} · {edition} · {RuntimeInformation.OSArchitecture}");
            if (!Supported(version, native, RuntimeInformation.ProcessArchitecture, desktop))
                return Stop("Для этой сборки нужна Windows 11 на компьютере x64.",
                    "This build requires Windows 11 on an x64 computer.");

            stage = "account";
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User == null || identity.IsSystem || !Environment.UserInteractive ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return Stop("Запустите установщик в своём сеансе без повышения прав.",
                    "Start Setup from your own desktop without elevation.");
            stage = "policy";
            using var systemPolicy = machine.OpenSubKey(InstallerPolicy);
            using var userPolicy = Registry.CurrentUser.OpenSubKey(InstallerPolicy);
            if (PolicyBlocks(ReadPolicy(systemPolicy, "DisableMSI"), ReadPolicy(systemPolicy, "DisableUserInstalls"),
                ReadPolicy(systemPolicy, "AlwaysInstallElevated"), ReadPolicy(userPolicy, "AlwaysInstallElevated")))
                return Stop("Политика Windows не позволяет безопасную установку для этого пользователя. Обратитесь к администратору.",
                    "Windows policy prevents safe per-user installation. Contact your administrator.");
            using var msi = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\msiserver");
            if (msi?.GetValue("Start") is not int start || start == 4 ||
                !File.Exists(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) ||
                !File.Exists(Path.Combine(Environment.SystemDirectory, "msi.dll")))
                return Stop("Установщик Windows недоступен. Обратитесь к администратору.",
                    "Windows Installer is unavailable. Contact your administrator.");
            info.Add(L("Установка для текущего пользователя без повышения прав.",
                       "Per-user installation without elevation."));

            stage = "folders";
            string local = Folder(Environment.SpecialFolder.LocalApplicationData);
            string profile = Folder(Environment.SpecialFolder.UserProfile);
            if (!SafeBase(local, installationBase) || !LocalPath(profile) ||
                GetDriveTypeW(Path.GetPathRoot(local)!) != FixedDrive || GetDriveTypeW(Path.GetPathRoot(profile)!) != FixedDrive)
                return Stop("Нужна локальная папка программ текущего пользователя. Проверьте перенаправление профиля.",
                    "A local per-user Programs folder is required. Check profile redirection.");
            string data = Path.Combine(local, "Specula-Partner");
            string previous = Path.Combine(local, "Specula");
            if (!CheckDirectory(installationBase, out string parent) ||
                !CheckDirectory(data, out string dataParent) || !CheckDirectory(previous, out _) ||
                !CheckDirectory(profile, out _) || !CheckDirectory(local, out string localParent) ||
                !Same(localParent, local) || !UserLocal(local, profile, identity.User))
                return Stop("Путь содержит ссылку или занят файлом. Проверьте папки SPECULA.",
                    "A path contains a link or conflicts with a file. Check the SPECULA folders.");
            if (!managedInstall && Same(parent, installationBase) &&
                Directory.EnumerateFileSystemEntries(installationBase).Any())
                return Stop("Папка установки уже занята. Проверьте происхождение предыдущей копии.",
                    "The destination already contains files. Verify the previous copy first.");
            if (Same(parent, installationBase) && !TreeWithoutLinks(installationBase))
                return Stop("В папке программы найдена ссылка. Проверьте прежнюю установку.",
                    "The program directory contains a link. Verify the previous installation.");
            if (!CanCreate(parent, Same(parent, installationBase)) ||
                (requiredBytes > 0 && !CanCreate(dataParent, Same(dataParent, data))))
                return Stop("Нет прав на папки программы или данных. Проверьте доступ в своём профиле.",
                    "Cannot write to the program or data folder. Check access in your profile.");
            stage = "resources";
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref memory))
                info.Add(L($"Доступно памяти · {memory.AvailablePhysical >> 20:N0} МиБ",
                           $"Available memory · {memory.AvailablePhysical >> 20:N0} MiB"));
            else info.Add(L("Оценка доступной памяти недоступна.", "Memory estimate unavailable."));
            if (!GetDiskFreeSpaceExW(parent, out ulong free, out _, out _))
                return Stop("Не удалось проверить свободное место.", "Could not check free disk space.");
            info.Add(L($"Свободно · {free >> 20:N0} МиБ", $"Free space · {free >> 20:N0} MiB"));
            if (!EnoughSpace(free, requiredBytes))
                return Stop("Недостаточно места. Освободите место на диске и повторите проверку.",
                    "Insufficient disk space. Free some space and check again.");

            stage = "processes";
            if (Running("Specula") || Running("Specula.Cli"))
                return Stop("SPECULA уже работает. Отключите автозапуск в настройках, выберите «Остановить наблюдение и выйти» в трее и дождитесь завершения сбора.",
                    "SPECULA is running. Disable startup in Settings, choose Stop observation and exit in the tray, then wait for collection to stop.");
            stage = "startup";
            if (Scheduled() || NamedStartup(Registry.CurrentUser) || NamedStartup(machine))
                return Stop("Обнаружен автозапуск SPECULA. Отключите его в настройках приложения и завершите сбор перед продолжением.",
                    "SPECULA startup was detected. Disable startup in app settings and stop collection before continuing.");

            stage = "state";
            if (Environment.GetEnvironmentVariable("SPECULA_HOME") != null ||
                Environment.GetEnvironmentVariable("SPECULA_D01_HOME") != null)
                return Stop("Обнаружен отдельный профиль SPECULA. Необходимо проверить его принадлежность.",
                    "A custom SPECULA profile is configured. Verify profile ownership first.");
            if (PriorState(data, managedInstall, russian, info) || PriorState(previous, false, russian, info) ||
                PortableSibling(installationBase) || KnownPortable(local, profile))
                return Stop("Найдена другая копия или данные SPECULA без подтверждённой привязки. Сначала согласуйте перенос.",
                    "Another copy or unverified SPECULA data was found. Arrange migration first.");
            info.Add(L("Проверены известные расположения. Если есть другая переносимая копия, отмените установку.",
                "Known locations checked. Cancel if you have another portable copy elsewhere."));
            info.Add(L("Для местных наблюдений не нужны VPN и WSL. Дополнительные каналы требуют отдельной настройки.",
                "Local observations require neither VPN nor WSL. Additional channels require separate configuration."));
            return new(true, L("Предварительная проверка пройдена.", "Preflight checks passed."),
                string.Join(Environment.NewLine, info));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            info.Add($"{stage} · {ex.GetType().Name} · 0x{ex.HResult:X8}");
            return Stop("Не удалось завершить проверку. Убедитесь, что SPECULA остановлена и локальные папки доступны.",
                "Check incomplete. Make sure SPECULA is stopped and local folders are accessible.");
        }
    }

    internal static bool Supported(Version version, ushort native, Architecture process, bool desktop) =>
        desktop && version.Major == 10 && version.Minor == 0 && version.Build >= 22000 &&
        native == Amd64 && process == Architecture.X64;

    internal static bool PolicyBlocks(int disable, int perUser, int elevateMachine, int elevateUser) =>
        disable is 1 or 2 || perUser == 1 || elevateMachine == 1 && elevateUser == 1;

    internal static bool EnoughSpace(ulong free, long required) => required >= 0 && free >= (ulong)required;

    private static int ReadPolicy(RegistryKey? key, string name) =>
        key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        { null => 0, int value => value, _ => throw new InvalidDataException() };

    private static string Folder(Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    private static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), Ord);

    private static bool LocalPath(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        !path.AsSpan(2).Contains(':') && Same(path, Path.GetFullPath(path)) &&
        !path.Split('\\').Any(part => part.EndsWith(' ') || part.EndsWith('.'));

    internal static bool SafeBase(string local, string target) =>
        LocalPath(local) && LocalPath(target) && Same(Path.Combine(local, "Programs", "Specula-Partner"), target);

    // Check components in order, never following a reparse point to inspect its children.
    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool CheckDirectory(string path, out string existing)
    {
        existing = Path.GetPathRoot(path)!;
        foreach (string part in path[existing.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = Path.Combine(existing, part);
            var flags = Attributes(next);
            if (flags == null) return true;
            if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
            existing = next;
        }
        return true;
    }

    // A redirected local folder outside the normal profile must still belong to this account.
    private static bool UserLocal(string local, string profile, SecurityIdentifier sid)
    {
        if (local.StartsWith(Path.TrimEndingDirectorySeparator(profile) + "\\", Ord)) return true;
        var owner = new DirectoryInfo(local).GetAccessControl(AccessControlSections.Owner)
            .GetOwner(typeof(SecurityIdentifier));
        return sid.Equals(owner);
    }

    // Only the managed application tree. Do not follow links or inspect arbitrary volumes.
    internal static bool TreeWithoutLinks(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out string? current))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(current))
            {
                var flags = File.GetAttributes(entry);
                if ((flags & FileAttributes.ReparsePoint) != 0) return false;
                if ((flags & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
        return true;
    }

    private static bool CanCreate(string path, bool isDestination)
    {
        const uint addFile = 2, addSubdirectory = 4;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(path, addSubdirectory | (isDestination ? addFile : 0), 7,
            IntPtr.Zero, 3, backupSemantics | openReparsePoint, IntPtr.Zero);
        return !handle.IsInvalid;
    }

    internal static bool PriorState(string path, bool managed, bool russian, List<string> info)
    {
        if (!CheckDirectory(path, out string existing)) return true;
        if (!Same(existing, path)) return false;
        foreach (string sub in new[] { "state", "operations", "journal" })
            if (!CheckDirectory(Path.Combine(path, sub), out _)) return true;
        foreach (string rel in new[] { @"operations\watchdog.lock", @"journal\collector.lock" })
        {
            string file = Path.Combine(path, rel);
            if (Attributes(file) is not { } attr) continue;
            if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return true;
            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        foreach (var (rel, ru, en) in new[]
        {
            (@"state\node.json", "узел", "node"),
            (@"state\consent.json", "решение участника", "participation choice"),
            ("settings.local.json", "настройки", "settings"),
            ("journal", "папка измерений", "journal folder")
        })
        {
            if (Attributes(Path.Combine(path, rel)) is not { } flags) continue;
            if ((flags & FileAttributes.ReparsePoint) != 0) return true;
            info.Add(russian ? $"Обнаружено · {ru}" : $"Found · {en}");
        }
        return !managed && Directory.EnumerateFileSystemEntries(path).Any();
    }

    private static bool KnownPortable(string local, string profile)
    {
        foreach (string root in new[] { Path.Combine(local, "Specula-P5"), Path.Combine(profile, "Specula"),
                                       Path.Combine(local, "Specula-Partner"), Path.Combine(local, "Specula") })
            if (PortableAt(root)) return true;
        return false;
    }

    private static bool PortableSibling(string destination)
    {
        string? folder = Path.GetDirectoryName(Environment.ProcessPath);
        if (folder == null || !LocalPath(folder) || GetDriveTypeW(Path.GetPathRoot(folder)!) != FixedDrive)
            return false; // Never probe removable or network launch locations.
        return !Same(folder, destination) && PortableAt(folder);
    }

    private static bool PortableAt(string folder)
    {
        foreach (string sub in new[] { "", "Desktop", "CLI", "runtime" })
        {
            string target = Path.Combine(folder, sub);
            if (!CheckDirectory(target, out string parent)) return true;
            if (Same(parent, target) && (Attributes(Path.Combine(target, "Specula.exe")) != null ||
                Attributes(Path.Combine(target, "Specula.Cli.exe")) != null)) return true;
        }
        return false;
    }

    private static bool Running(string name)
    {
        Process[] matches = Process.GetProcessesByName(name);
        foreach (Process item in matches) item.Dispose();
        return matches.Length != 0;
    }

    private static bool NamedStartup(RegistryKey root)
    {
        foreach (string kind in new[] { "Run", "RunOnce" })
        {
            using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\" + kind);
            if (key?.GetValueNames().Any(name => name.StartsWith("Specula", Ord)) == true) return true;
        }
        return false;
    }

    // Same non-Microsoft task scope as Desktop/Logon.cs. Never persist task definitions.
    private static bool Scheduled()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return Scan(service.GetFolder(@"\"));
    }

    private static bool Scan(dynamic folder)
    {
        foreach (dynamic task in folder.GetTasks(1))
        {
            string name = task.Name;
            if (name.StartsWith("Specula Partner ", Ord) || name.Equals("Specula NodeA Collector", Ord)) return true;
            foreach (dynamic action in task.Definition.Actions)
            {
                if ((int)action.Type != 0) continue;
                string file = Path.GetFileName((string?)action.Path) ?? "";
                if (TaskConflict(file, file.Equals("powershell.exe", Ord) || file.Equals("pwsh.exe", Ord) ||
                    file.Equals("dotnet.exe", Ord) || file.Equals("cmd.exe", Ord) ? (string?)action.Arguments : null))
                    return true;
            }
        }
        foreach (dynamic child in folder.GetFolders(0))
            if (!string.Equals((string)child.Path, @"\Microsoft", Ord) && Scan(child)) return true;
        return false;
    }

    internal static bool TaskConflict(string file, string? arguments) =>
        file.Equals("Specula.exe", Ord) || file.Equals("Specula.Cli.exe", Ord) ||
        arguments?.Contains("Watch-SpeculaCollector", Ord) == true ||
        arguments?.Contains("Specula.Cli.dll", Ord) == true ||
        arguments?.Contains("Specula.exe", Ord) == true ||
        arguments?.Contains("Specula.Cli.exe", Ord) == true;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
        public ulong TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
    [DllImport("kernel32.dll")]
    private static extern bool IsWow64Process2(IntPtr process, out ushort architecture, out ushort native);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, out ulong total, out ulong free);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
