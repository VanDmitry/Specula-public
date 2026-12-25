using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Specula.Setup;

internal static class WindowsInstaller
{
    const string Family = "{CCFC0F7B-B969-5F79-B47D-FCE872CD69E4}";
    const string Safe = "SPECULA_BOOTSTRAP=1 REBOOT=ReallySuppress MSIRESTARTMANAGERCONTROL=DisableShutdown MSIDISABLERMRESTART=1";
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumRelatedProductsW(string family, uint reserved, uint index, StringBuilder product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoExW(string product, string? sid, uint context, string attribute, StringBuilder data, ref uint count);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiSetInternalUI(uint level, IntPtr owner);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiInstallProductW(string path, string options);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiConfigureProductExW(string product, int level, int state, string options);

    public static Registration? Read()
    {
        using var entry = Registry.CurrentUser.OpenSubKey(@"Software\Specula-Partner\Setup");
        var code = new StringBuilder(39);
        var status = MsiEnumRelatedProductsW(Family, 0, 0, code);
        if (status == 259 && entry == null) return null;
        if (status != 0 || entry == null || MsiEnumRelatedProductsW(Family, 0, 1, new(39)) != 259)
            throw new InvalidDataException("Ambiguous MSI");
        string product = code.ToString();
        string Get(string name) => entry.GetValue(name) as string ?? throw new InvalidDataException();
        var v = new StringBuilder(64);
        uint count = 64;
        // MSIINSTALLCONTEXT_USERUNMANAGED, current SID only.
        if (MsiGetProductInfoExW(product, null, 2, "VersionString", v, ref count) != 0 ||
            product != Get("ProductCode") || v.ToString() != Get("Version") || !Guid.TryParseExact(product, "B", out _))
            throw new InvalidDataException("Unverified product");
        return new(product, Version.Parse(v.ToString()), Get("ManifestHash"));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int Handler(IntPtr context, uint message, uint record);
    [DllImport("msi.dll", ExactSpelling = true)]
    static extern uint MsiSetExternalUIRecord(IntPtr handler, uint filter, IntPtr context, out IntPtr previous);
    [DllImport("msi.dll", ExactSpelling = true)]
    static extern int MsiRecordGetInteger(uint record, uint field);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordGetStringW(uint record, uint field, StringBuilder value, ref uint capacity);

    // Check the invariant action identifier only. Never inspect ActionData,
    // localized descriptions or file paths. Reverse ticks alone prove nothing.
    internal static bool IsRollback(uint record)
    {
        var value = new StringBuilder(16);
        uint capacity=16;
        if(MsiRecordGetStringW(record,1,value,ref capacity)!=0)return false;
        string first=value.ToString();
        if(first=="Rollback")return true;
        if(!TimeSpan.TryParseExact(first, new[]{@"h\:mm\:ss",@"hh\:mm\:ss"},
            System.Globalization.CultureInfo.InvariantCulture,out _))return false;
        capacity=16;
        return MsiRecordGetStringW(record,2,value.Clear(),ref capacity)==0 && value.ToString()=="Rollback";
    }

    // A single, process-wide MSI transaction is serialized by Engine's mutex.
    // Root the native callback for the process lifetime even if restoration fails.
    static readonly Handler Callback = Observe;
    static volatile MsiProgress? current;
    const int ActionStart = 8, ActionData = 9, Progress = 10;
    const uint Filter = (1u << ActionStart) | (1u << ActionData) | (1u << Progress);

    static int Observe(IntPtr context, uint message, uint record)
    {
        try
        {
            if (current is not { } meter) return 0;
            // MSI owns this record for the duration of the callback.
            switch (message >> 24)
            {
                case ActionStart: meter.ActionStart(IsRollback(record)); break;
                case ActionData: meter.ActionData(); break;
                case Progress:
                    int kind = MsiRecordGetInteger(record, 1);
                    meter.Record(kind, MsiRecordGetInteger(record, 2),
                        kind is 0 or 1 ? MsiRecordGetInteger(record, 3) : int.MinValue,
                        kind == 0 ? MsiRecordGetInteger(record, 4) : int.MinValue);
                    break;
            }
        }
        catch (Exception)
        {
            // Never unwind managed exceptions through MSI or decide its outcome.
            current = null;
        }
        return 0;
    }

    public static uint Execute(string file, string product, SetupMode mode, bool remove, MsiProgress meter)
    {
        uint previous = MsiSetInternalUI(2, IntPtr.Zero);
        if (previous == 0) throw new InvalidOperationException("MSI UI");
        try
        {
            if (MsiSetExternalUIRecord(Marshal.GetFunctionPointerForDelegate(Callback), Filter,
                    IntPtr.Zero, out var saved) != 0)
                throw new InvalidOperationException("MSI progress");
            try
            {
                current = meter;
                if (remove) return MsiConfigureProductExW(product, 0, 2, Safe);
                return MsiInstallProductW(file, mode == SetupMode.Repair ?
                    Safe + " REINSTALL=ALL REINSTALLMODE=vamus" : Safe);
            }
            finally
            {
                current = null;
                if (MsiSetExternalUIRecord(saved, 0, IntPtr.Zero, out _) != 0)
                    throw new InvalidOperationException("MSI UI restore");
            }
        }
        finally { MsiSetInternalUI(previous, IntPtr.Zero); }
    }
}
