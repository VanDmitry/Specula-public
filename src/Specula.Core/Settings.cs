using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Specula;

public enum MonitorMode { Normal, Research, Incident }

public sealed record HttpsTarget(Uri Url, string ExpectedAddress, string? ConnectAddress = null,
    int? InterfaceIndex = null, string? SourceAddress = null, string? SocksAddress = null, string? TrustRootPem = null);

public sealed record SshTarget(string Host, string User, string KnownHosts, string? IdentityFile = null,
    string? SourceAddress = null, int Port = 22, int? InterfaceIndex = null, string? HostKeyAlias = null)
{
    // This local marker is intentionally not an absolute filename. Older builds reject it.
    internal const string MetricsStore = "dpapi:metrics-v1";
    internal bool Restricted => KnownHosts == MetricsStore;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MetricsSlot { get; init; }
}

public sealed record AgentTarget(string Executable, string SettingsFile, string ExpectedAddress,
    string SourceAddress, int InterfaceIndex, string Destination, int DestinationPort);

public sealed record Settings
{
    public string Network { get; init; } = "local";
    public string Server { get; init; } = "default";
    public string Configuration { get; init; } = "initial";
    public MonitorMode Mode { get; init; }
    public int ControlIntervalSeconds { get; init; } = 180;
    public int FreshIntervalSeconds { get; init; } = 300;
    public int TimeoutSeconds { get; init; } = 15;
    public int Parallelism { get; init; } = 3;
    public int DailyLogBytes { get; init; } = 5_000_000;
    public int DailyFreshLimit { get; init; } // Legacy only.
    public int ArchiveAfterDays { get; init; } = 1;
    public int RetentionDays { get; init; } = 90;
    public string? DnsName { get; init; }
    public HttpsTarget? Direct { get; init; }
    public HttpsTarget? Working { get; init; }
    public SshTarget? Ssh { get; init; }
    public AgentTarget? AmneziaWg { get; init; }
    public AgentTarget? Xray { get; init; }
    // Opaque local generation. A policy cannot supply this or the encrypted material.
    public Guid? AwgBinding { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? XrayBinding { get; init; }

    public ProfileKey Profile
    {
        get
        {
            // Hash only declared measurement parameters. Do not include identity paths or certificates.
            var inputs = new
            {
                Configuration, Direct, Working, Ssh = Ssh is null ? null : new { Ssh.Host, Ssh.Port, Ssh.SourceAddress, Ssh.InterfaceIndex },
                Awg = AgentFingerprint(AmneziaWg), Xray = AgentFingerprint(Xray)
            };
            byte[] fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs, Json.Options));
            if (Ssh?.Restricted == true)
                fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { Base = fingerprint, Method = SshTarget.MetricsStore }, Json.Options));
            if (Ssh?.MetricsSlot is { } slot)
                fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { Base = fingerprint, Slot = slot }, Json.Options));
            if (AwgBinding is { } binding)
                fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { Base = fingerprint, Binding = binding, FreshIntervalSeconds, Revision = "a07-awg-1" }, Json.Options));
            if (XrayBinding is { } xray)
                fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { Base=fingerprint, Binding=xray, FreshIntervalSeconds, Revision="g4-xray-1" }, Json.Options));
            if (DnsName is not null)
                fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { Base = fingerprint, Dns = DnsName.ToLowerInvariant(), ControlIntervalSeconds, Mode, Revision = "d01-dns-1" }, Json.Options));
            return new(Network, Server, Convert.ToHexString(fingerprint).ToLowerInvariant());
        }
    }

    private static object? AgentFingerprint(AgentTarget? target) => target is null ? null : new
    {
        target.ExpectedAddress, target.SourceAddress, target.InterfaceIndex, target.Destination, target.DestinationPort
    };

    public static Settings Load(string path)
    {
        if (!File.Exists(path))
            return new Settings();
        var result = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json.Options)
            ?? throw new InvalidDataException("Пустая конфигурация.");
        result.Validate();
        return result;
    }

    public void Validate()
    {
        if (XrayBinding is { } x && (x==Guid.Empty || x==AwgBinding || Xray!=null ||
            Working is not { ConnectAddress:not null, SocksAddress:null, TrustRootPem:not null } ||
            TimeoutSeconds<15 || ControlIntervalSeconds<180))
            throw new InvalidDataException("Для Xray нужна отдельная привязка и закреплённая контрольная цель.");
        if (AwgBinding is { } binding && (binding==Guid.Empty || Ssh?.Restricted!=true ||
            AmneziaWg!=null || TimeoutSeconds<15 || ControlIntervalSeconds<180))
            throw new InvalidDataException("Для AWG нужна локальная привязка, ограниченные метрики и безопасные интервалы.");
        if (ControlIntervalSeconds is < 15 or > 86_400 || FreshIntervalSeconds is < 300 or > 86_400
            || TimeoutSeconds is < 2 or > 60 || Parallelism is < 1 or > 5
            || DailyLogBytes is < 10_000 or > 250_000_000
            || ArchiveAfterDays < 1 || RetentionDays < ArchiveAfterDays
            || !Enum.IsDefined(Mode))
            throw new InvalidDataException("Проверьте интервалы, режим, параллелизм и лимиты.");
        foreach (string value in new[] { Network, Server, Configuration })
            if (string.IsNullOrWhiteSpace(value) || value.Length > 80 || value.Any(char.IsControl))
                throw new InvalidDataException("Идентификаторы профиля должны содержать от 1 до 80 символов.");
        if (DnsName is not null && Uri.CheckHostName(DnsName) != UriHostNameType.Dns)
            throw new InvalidDataException("Для проверки DNS укажите имя узла.");
        if (Direct is { } direct && (direct.InterfaceIndex is null || direct.SourceAddress is null
            || direct.ConnectAddress is null || direct.SocksAddress is not null))
            throw new InvalidDataException("Для прямого HTTPS укажите физический интерфейс, исходный IP и IP контрольного сервиса.");
        foreach (var target in new[] { Direct, Working }.OfType<HttpsTarget>())
        {
            ValidateUrl(target.Url);
            ValidateAddress(target.ExpectedAddress);
            if (target.ConnectAddress is { } ip) ValidateAddress(ip);
            if (target.SourceAddress is { } source) ValidateAddress(source);
            if (target.TrustRootPem is { } root && !Path.IsPathFullyQualified(root))
                throw new InvalidDataException("Путь к открытому сертификату HTTPS должен быть абсолютным.");
            if (target.InterfaceIndex.HasValue != (target.SourceAddress is not null)
                || target.InterfaceIndex.HasValue && target.ConnectAddress is null)
                throw new InvalidDataException("Привязка HTTPS требует номера интерфейса и обоих IP.");
            if (target.SocksAddress is { } socks && (target.InterfaceIndex.HasValue || target.ConnectAddress is not null
                || !Uri.TryCreate(socks, UriKind.Absolute, out var proxy) || proxy.Scheme != "socks5"
                || !proxy.IsLoopback || proxy.Port is < 1 or > 65_535 || proxy.UserInfo.Length != 0
                || proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0))
                throw new InvalidDataException("Рабочий SOCKS-прокси должен быть отдельным локальным адресом socks5 без параметров.");
        }
        if (Ssh is { } ssh)
        {
            if (ssh.MetricsSlot is { } slot && (!ssh.Restricted || slot==Guid.Empty))
                throw new InvalidDataException("Проверьте локальную привязку метрик.");
            if (ssh.Port is < 1 or > 65_535 || ssh.Host.StartsWith('-')
                || Uri.CheckHostName(ssh.Host) == UriHostNameType.Unknown
                || ssh.HostKeyAlias is { } alias && Uri.CheckHostName(alias) == UriHostNameType.Unknown
                || string.IsNullOrEmpty(ssh.User) || ssh.User.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
                || !ssh.Restricted && !Path.IsPathFullyQualified(ssh.KnownHosts)
                || (ssh.IdentityFile is not null && !Path.IsPathFullyQualified(ssh.IdentityFile)))
                throw new InvalidDataException("Проверьте параметры SSH и абсолютные пути.");
            if (ssh.Restricted && (ssh.User != "specula-metrics" || ssh.Port != 22 ||
                ssh.IdentityFile != null || ssh.SourceAddress != null || ssh.InterfaceIndex != null ||
                ssh.HostKeyAlias != null || !System.Net.IPAddress.TryParse(ssh.Host,out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString()!=ssh.Host ||
                ip.GetAddressBytes()[0] is 0 or 127 or >=224))
                throw new InvalidDataException("Для защищённых метрик нужна проверенная локальная привязка SSH.");
            if (ssh.SourceAddress is { } source) ValidateAddress(source);
            if (ssh.InterfaceIndex.HasValue && (ssh.SourceAddress is null || !System.Net.IPAddress.TryParse(ssh.Host, out _)))
                throw new InvalidDataException("Для физического контроля SSH нужны исходный IP и числовой адрес VPS.");
        }
        foreach (var target in new[] { AmneziaWg, Xray }.OfType<AgentTarget>())
        {
            ValidateAddress(target.ExpectedAddress);
            ValidateAddress(target.SourceAddress);
            ValidateAddress(target.Destination);
            if (target.DestinationPort is < 1 or > 65_535
                || target.InterfaceIndex <= 0 || !Path.IsPathFullyQualified(target.Executable)
                || !Path.IsPathFullyQualified(target.SettingsFile))
                throw new InvalidDataException("Проверьте порт, физический интерфейс и абсолютные пути агента.");
        }
    }

    private static void ValidateUrl(Uri uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != "https" || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Требуется HTTPS URL без учётных данных, параметров и фрагмента.");
    }

    private static void ValidateAddress(string value)
    {
        if (!System.Net.IPAddress.TryParse(value, out _))
            throw new InvalidDataException("Требуется числовой IPv4 или IPv6.");
    }
}

public static class Json
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}
