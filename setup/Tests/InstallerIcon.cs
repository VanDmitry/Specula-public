using System.Runtime.InteropServices;
using System.IO;
using Specula.Setup;

internal static class InstallerIcon
{
    [DllImport("kernel32", CharSet=CharSet.Unicode)]
    static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
    [DllImport("kernel32", CharSet=CharSet.Unicode)]
    static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32")] static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32")] static extern IntPtr LockResource(IntPtr memory);
    [DllImport("kernel32")] static extern int SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr module);

    // Data file only. Compare the PE icon group and each RT_ICON to the pinned ICO.
    internal static void Verify(string path)
    {
        using var ico = new BinaryReader(Art.Open("SPECULA-INITIUM.ico"));
        var module = LoadLibraryEx(Path.GetFullPath(path), IntPtr.Zero, 2);
        if (module == IntPtr.Zero) throw new InvalidDataException("PE");
        byte[] Resource(int type, int name)
        {
            var handle = FindResource(module, name, type);
            int size = SizeofResource(module, handle);
            if (size <= 0 || size > 1_000_000) throw new InvalidDataException($"resource {type}/{name}");
            byte[] data = new byte[size];
            Marshal.Copy(LockResource(LoadResource(module, handle)),data,0,size);
            return data;
        }
        try
        {
            using var group = new BinaryReader(new MemoryStream(Resource(14,32512)));
            if (!group.ReadBytes(6).SequenceEqual(ico.ReadBytes(6))) throw new InvalidDataException("ICO header");
            var sizes = new List<int>();
            for (int i=0; i<10; i++)
            {
                ico.BaseStream.Position = 6+16*i;
                var entry = ico.ReadBytes(12);
                if (!group.ReadBytes(12).SequenceEqual(entry) || entry[0]!=entry[1])
                    throw new InvalidDataException("ICO entry " + i);
                sizes.Add(entry[0]==0 ? 256 : entry[0]);
                ico.BaseStream.Position = ico.ReadUInt32();
                if (!Resource(3,group.ReadUInt16()).SequenceEqual(ico.ReadBytes(BitConverter.ToInt32(entry,8))))
                    throw new InvalidDataException("ICO image " + i);
            }
            if (!sizes.Order().SequenceEqual(new[]{16,20,24,32,40,48,64,96,128,256}))
                throw new InvalidDataException("ICO sizes");
            Console.WriteLine("PE icon identical to approved ICO, 10 sizes");
        }
        finally { FreeLibrary(module); }
    }
}
