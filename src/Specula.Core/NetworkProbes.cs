using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Specula;

public sealed class WindowsProbe(string? dnsName,
    Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null) : IProbe
{
    public string Id => Channel.Network;

    public async Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
    {
        var metrics = new Dictionary<string, double>();
        var evidence = new Dictionary<string, string>();
        FaultTrace? fault=null;
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();
        int up = 0;
        bool hasIpStack = false;
        foreach (var adapter in interfaces.Where(i => i.OperationalStatus == OperationalStatus.Up))
        {
            up++;
            string key = $"if_{up}";
            evidence[key] = adapter.NetworkInterfaceType.ToString();
            try
            {
                // Windows filter interfaces can report Up without either IP stack.
                // Keep their type and counters. Asking for an absent IPv6 index gives WSAEPROTONOSUPPORT.
                bool v4 = adapter.Supports(NetworkInterfaceComponent.IPv4);
                bool v6 = adapter.Supports(NetworkInterfaceComponent.IPv6);
                var properties = adapter.GetIPProperties();
                if (v4 || v6)
                {
                    var index = v4 ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index;
                    evidence[key] = $"{index}/{adapter.NetworkInterfaceType}";
                    hasIpStack = true;
                }
                metrics[$"{key}_gateway_count"] = properties.GatewayAddresses.Count;
                metrics[$"{key}_dns_count"] = properties.DnsAddresses.Count;
                metrics[$"{key}_ipv4_count"] = properties.UnicastAddresses.Count(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                metrics[$"{key}_ipv6_count"] = properties.UnicastAddresses.Count(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6);
            }
            catch (NetworkInformationException ex) { fault??=FaultTrace.Capture("interfaces",ex); evidence[$"{key}_address_status"] = "unavailable"; }
            try
            {
                var counters = adapter.GetIPStatistics();
                metrics[$"{key}_rx_bytes"] = counters.BytesReceived;
                metrics[$"{key}_tx_bytes"] = counters.BytesSent;
                metrics[$"{key}_rx_errors"] = counters.IncomingPacketsWithErrors;
                metrics[$"{key}_tx_errors"] = counters.OutgoingPacketsWithErrors;
            }
            catch (NetworkInformationException ex) { fault??=FaultTrace.Capture("interfaces",ex); evidence[$"{key}_counter_status"] = "unavailable"; }
        }
        metrics["interfaces_total"] = interfaces.Length;
        metrics["interfaces_up"] = up;
        if (dnsName is not null)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                var addresses = await (resolver ?? Dns.GetHostAddressesAsync)(dnsName, token);
                metrics["dns_ipv4"] = addresses.Count(a => a.AddressFamily == AddressFamily.InterNetwork);
                metrics["dns_ipv6"] = addresses.Count(a => a.AddressFamily == AddressFamily.InterNetworkV6);
                evidence["dns_status"] = addresses.Length == 0 ? "empty" : "answered";
                evidence["dns_answers"] = string.Join(",", addresses.Take(64).Select(a => a.ToString()));
                if (addresses.Length > 64) evidence["dns_truncated"] = "true";
            }
            catch (SocketException ex) { fault=FaultTrace.Capture("dns",ex); evidence["dns_status"] = "resolver_error"; }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException
                or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                fault=FaultTrace.Capture("dns",ex);
                evidence["dns_status"] = "blocked";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                evidence["dns_status"] = "cancelled";
            }
            metrics["dns_ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        bool incomplete = !hasIpStack || evidence.Keys.Any(key => key.EndsWith("_status", StringComparison.Ordinal) && evidence[key] == "unavailable");
        return new(up > 0 ? ProbeState.Healthy : ProbeState.Failed,
            up == 0 ? "no_up_interfaces" : incomplete ? "interfaces_partial" : "interfaces_up",
            metrics, evidence) {LocalFault=fault};
    }
}

internal static class BoundNetwork
{
    public static bool IsAvailable(int index, IPAddress source) =>
        NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
        {
            if (adapter.OperationalStatus != OperationalStatus.Up
                || adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                    or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT))
                return false;
            try
            {
                if (!adapter.Supports(source.AddressFamily == AddressFamily.InterNetwork
                    ? NetworkInterfaceComponent.IPv4 : NetworkInterfaceComponent.IPv6))
                    return false;
                var properties = adapter.GetIPProperties();
                int? actual = source.AddressFamily == AddressFamily.InterNetwork
                    ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index;
                return actual == index && properties.UnicastAddresses.Any(entry => entry.Address.Equals(source));
            }
            catch (NetworkInformationException) { return false; }
        });

    public static async Task<Socket> ConnectAsync(IPAddress address, int port, int? index, IPAddress? source,
        CancellationToken token, Action<Socket>? beforeConnect = null)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (index.HasValue)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows interface binding");
                bool v4 = address.AddressFamily == AddressFamily.InterNetwork;
                socket.SetSocketOption(v4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6,
                    (SocketOptionName)31, v4 ? IPAddress.HostToNetworkOrder(index.Value) : index.Value);
            }
            if (source is not null) socket.Bind(new IPEndPoint(source, 0));
            var endpoint = new IPEndPoint(address, port);
            beforeConnect?.Invoke(socket);
            await socket.ConnectAsync(endpoint, token);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }
}

internal static class SmallBody
{
    public static async Task<string> ReadAsync(Stream stream, int maximum, CancellationToken token)
    {
        byte[] buffer = new byte[maximum + 1];
        int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (read > maximum) throw new InvalidDataException("Слишком большой ответ диагностического источника.");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
    }
}
