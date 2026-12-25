using System.Globalization;
using System.Reflection;

namespace Specula.Setup;

internal static class Release
{
    static readonly Assembly Assembly = typeof(Release).Assembly;
    static string Field(string key) => Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(x => x.Key == key).Value ?? "";
    internal static readonly string Version = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    internal static readonly string Commit = Field("Commit");
    internal static readonly DateTimeOffset Built = DateTimeOffset.Parse(Field("BuiltUtc"), CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal);
    internal static string Label => FormattableString.Invariant($"v{Version} · {TimeZoneInfo.ConvertTime(Built, TimeZoneInfo.FindSystemTimeZoneById("Russian Standard Time")):dd.MM.yyyy}");
    internal static string Identity => FormattableString.Invariant($"INITIUM {Version} · {Built:O} · {Commit}");
}
