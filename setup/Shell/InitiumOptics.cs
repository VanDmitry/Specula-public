using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.Setup;

// Key layers and frozen signal poses. Motion uses the same optical stack.
internal static class InitiumOptics
{
    private const string Lens = "SPECULA-P6.2-L6-art/";
    private const string Keys = "SPECULA-P6.2-K5-art/";
    private static readonly JsonElement Styles = Read(Keys, "states");
    private static readonly Dictionary<(string State, int Level, bool Focus), BitmapSource> Frames = new();

    internal static BitmapSource Lamp(string state, int level)
    {
        if (level is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(level));
        return Frame(state, level, false);
    }

    internal static BitmapSource Key(string state, bool focus, bool secondary = false) =>
        Frame(state, secondary ? -2 : -1, focus);

    private static BitmapSource Frame(string state, int level, bool focus)
    {
        var id = (state, level, focus);
        lock (Frames)
        {
            if (Frames.TryGetValue(id, out var cached)) return cached;
            bool lamp = level >= 0;
            int width = lamp ? 384 : 960, height = lamp ? 384 : 400;
            byte[] pixels = lamp ? ComposeLamp(state, level) : ComposeKey(state, focus, level == -2);
            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            result.Freeze();
            return Frames[id] = result;
        }
    }

    private static JsonElement Read(string folder, string name)
    {
        using var stream = Art.Open(folder + "manifest.json");
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty(name).Clone();
    }

    private static byte[] Load(string folder, string name)
    {
        using var stream = Art.Open(folder + "layers/" + name + ".png");
        var source = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat |
            BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        int width = folder == Lens ? 384 : 960, height = folder == Lens ? 384 : 400;
        if (source.PixelWidth != width || source.PixelHeight != height)
            throw new InvalidDataException(name);
        var straight = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[width * height * 4];
        straight.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    private static byte[] Channels(JsonElement hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex.GetString()!);
        return [color.B, color.G, color.R];
    }

    private static byte Code(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private static void Over(byte[] dst, int i, int b, int g, int r, int a)
    {
        if (a == 0) return;
        int remain = dst[i + 3] * (255 - a), weight = a * 255, sum = remain + weight;
        dst[i] = (byte)((b * weight + dst[i] * remain + sum / 2) / sum);
        dst[i + 1] = (byte)((g * weight + dst[i + 1] * remain + sum / 2) / sum);
        dst[i + 2] = (byte)((r * weight + dst[i + 2] * remain + sum / 2) / sum);
        dst[i + 3] = (byte)((sum + 127) / 255);
    }

    private static byte[] Background(string folder, byte[] color, double strength)
    {
        var dst = Load(folder, "shadow");
        if (strength == 0) return dst;
        var spill = Load(folder, "spill-mask");
        for (int i = 0; i < dst.Length; i += 4)
        {
            int a = spill[i + 3];
            // P6.2 K5 normalizes before scaling, including at half codes.
            if (a > 0) Over(dst, i, color[0], color[1], color[2],
                Code(folder == Lens ? a * strength : a / 255d * strength * 255));
        }
        return dst;
    }

    internal static readonly byte[] Cyan = [253, 251, 2];
    internal static Instruments.LampOptics NewLens() =>
        new(Load(Lens,"L6-0-base"),Load(Lens,"L6-6-reflection"));

    internal static byte[] Housing(byte[] color, double power) => Background(Lens,color,power);

    private static byte[] ComposeLamp(string state, int level)
    {
        // Sampled opal colours of the approved R4 references in B,G,R order.
        byte[] color = state switch
        {
            "amber" => [0, 164, 255],
            "cyan" => Cyan,
            "lime" => [5, 251, 212],
            "error" => [26, 10, 248],
            "stopped" => [0,0,0],
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        double power = state=="stopped" ? 0 : 1;
        double area=level/6d;
        var pixels=Housing(color,power*(.18+.82*area));
        NewLens().Render(pixels,color,power,area);
        return pixels;
    }

    private static byte[] ComposeKey(string state, bool focus, bool secondary)
    {
        var style = Styles.GetProperty(state switch
        {
            "normal" => "selected",
            "hover" or "pressed" or "disabled" => state,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        });
        // Both ranks share the mechanical stack. Hover cannot change the rank.
        var color = Channels(Styles.GetProperty(secondary ? "hover" : "selected").GetProperty("color"));
        double strength = state switch
        {
            "disabled" => 0,
            "pressed" => secondary ? .18 : .85,
            "hover" => secondary ? .25 : 1.08,
            _ => secondary ? .22 : 1
        };
        var dst = Background(Keys, color, strength);
        Apply("well", "fixed-reflection", .90, 0);
        Apply("cap-unlit", "cap-emission", 1.10, style.GetProperty("offset_px")[1].GetInt32());
        if (focus)
        {
            var outline = Load(Keys, "focus-mask");
            var cyan = Channels(Styles.GetProperty("focus").GetProperty("color"));
            for (int i = 0; i < dst.Length; i += 4)
                Over(dst, i, cyan[0], cyan[1], cyan[2], outline[i + 3]);
        }
        return dst;

        void Apply(string baseName, string maskName, double gain, int dy)
        {
            var basis = Load(Keys, baseName);
            var mask = Load(Keys, maskName);
            int shift = dy * 960 * 4;
            Span<double> lookup = stackalloc double[256 * 3];
            for (int index = 0; index < 256; index++)
            {
                double a = index / 255d, h = Math.Clamp((a - .74) / .26, 0, 1) * .32;
                for (int j = 0; j < 3; j++)
                    lookup[3 * index + j] = a * ((1 - h) * color[j] + h * 255) * strength * gain;
            }
            for (int i = 0; i < dst.Length - shift; i += 4)
            {
                if (basis[i + 3] == 0) continue;
                int k = 3 * mask[i + 3];
                Over(dst, i + shift, Code(basis[i] + lookup[k]), Code(basis[i + 1] + lookup[k + 1]),
                    Code(basis[i + 2] + lookup[k + 2]), basis[i + 3]);
            }
        }
    }
}
