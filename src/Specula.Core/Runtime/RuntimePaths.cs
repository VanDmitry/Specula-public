namespace Specula;

public static class RuntimePaths
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Specula-Partner");
    public static string Config => Path.Combine(Root, "settings.local.json");
    public static string Logs => Path.Combine(Root, "journal");

    public static IReadOnlyList<IProbe> CreateProbes(Settings settings, bool passive = false) =>
        CreateProbes(settings,passive,null);

    internal static IReadOnlyList<IProbe> CreateProbes(Settings settings,bool passive,Func<Guid,IProbe>? xray,
        string? directDenialFile = null)
    {
        if (!passive) LocalObservation.ValidateTargets(settings);
        // Keep six explicit journal slots, including the unavailable channels.
        // A configured HTTPS target is never a request to create a VPN connection.
        return [
            new WindowsProbe(passive ? null : settings.DnsName, (name, token) =>
                LocalObservation.ResolveAsync(RuntimeState.Local, settings, name, token, System.Net.Dns.GetHostAddressesAsync)),
            !passive && settings.Direct is { } direct ? new HttpsProbe(Channel.Internet, direct)
                { DenialFile = directDenialFile } : new UnconfiguredProbe(Channel.Internet),
            !passive && settings.Working is { } working ? new HttpsProbe(Channel.Working, working) : new UnconfiguredProbe(Channel.Working),
            !passive && settings.Ssh is { } ssh ? new SshProbe(ssh) : new UnconfiguredProbe(Channel.Server),
            new UnconfiguredProbe(Channel.Awg),
            !passive && settings.XrayBinding is { } slot && xray!=null
                ? xray(slot) : new UnconfiguredProbe(Channel.Xray)
        ];
    }
}
