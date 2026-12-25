using System;
using System.Buffers.Binary;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

namespace Specula.Desktop;

internal static class IrisIcon
{
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(byte[] data, uint length, bool icon,
        uint version, int width, int height, uint flags);

    internal static byte[] Resource(Iris color)
    {
        string name = "Specula.Iris.iris-" + color.ToString().ToLowerInvariant() + ".ico";
        using var source = typeof(IrisIcon).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        return bytes.ToArray();
    }

    // ICO uses a zero dimension byte for 256. Select exact, otherwise the smallest larger frame.
    public static (byte[] Png, int Size) Frame(Iris color, int size)
    {
        var data = Resource(color);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
        int best = 0, index = 0;
        for (int i = 0; i < count; i++)
        {
            int p = 6 + 16 * i;
            int width = data[p] == 0 ? 256 : data[p];
            if (best < size ? width > best : width >= size && width < best)
                (best, index) = (width, p);
        }
        int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(index + 8));
        int offset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(index + 12));
        return (data.AsSpan(offset, length).ToArray(), best);
    }

    internal sealed class Owned : IDisposable
    {
        private IntPtr _handle;
        public Icon Value { get; }

        internal Owned(IntPtr handle)
        {
            _handle = handle;
            try { Value = Icon.FromHandle(handle); }
            catch { DestroyIcon(handle); throw; }
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            Value.Dispose();
            DestroyIcon(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public static Owned Load(Iris color, int size)
    {
        var (png, width) = Frame(color, size);
        var handle = CreateIconFromResourceEx(png, (uint)png.Length, true, 0x30000, width, width, 0);
        if (handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new Owned(handle);
    }
}
