namespace Specula.UiLab;

internal sealed record PrecisionProfile(string Mode)
{
    public bool Charts => Mode!="no-charts";
    public bool Software => Mode=="software";
    public bool DetachedBitmaps => Mode is "detached-bitmaps" or "view-sized-bitmaps";
    public bool ViewSizedBitmaps => Mode=="view-sized-bitmaps";

    public bool Layer(string key)
    {
        if (Mode=="no-raster") return false;
        if (Mode is not ("no-lights" or "no-reflex" or "no-emission" or "no-highlight")) return true;
        bool reflex=key.Contains("spill",StringComparison.Ordinal) || key.Contains("reflection",StringComparison.Ordinal)
            && key!="glass-reflection";
        bool emission=key.Contains("emission",StringComparison.Ordinal) || key=="switch-tip_lit_rgba";
        bool highlight=key.Contains("highlight",StringComparison.Ordinal);
        return Mode switch
        {
            "no-lights" => !(reflex || emission || highlight),
            "no-reflex" => !reflex,
            "no-emission" => !emission,
            "no-highlight" => !highlight,
            _ => true
        };
    }

    public static PrecisionProfile FromCommandLine()
    {
        string[] args=Environment.GetCommandLineArgs();
        int at=Array.IndexOf(args,"--precision-profile");
        return new(at>=0 && at+1<args.Length?args[at+1]:"all");
    }
}
