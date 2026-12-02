using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SillyTavernPC;

internal sealed record LanEndpoint(string Ip, string Name, string Kind, string? Ssid);

/// <summary>局域网地址发现：过滤虚拟网卡，Wi-Fi 附带 SSID。</summary>
internal static class NetInfo
{
    [DllImport("wlanapi.dll")]
    private static extern int WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern int WlanQueryInterface(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        int OpCode,
        IntPtr pReserved,
        out int pdwDataSize,
        out IntPtr ppData,
        out int pWlanOpcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string InterfaceDescription;

        public int IsState;
    }

    private static readonly string[] VirtualHints =
    {
        "clash", "tun", "tap", "wintun", "wireguard", "tailscale", "zerotier",
        "vmware", "virtualbox", "hyper-v", "vethernet", "npcap", "openvpn", "loopback",
    };

    public static bool IsVirtualAddress(string ip)
    {
        return ip.StartsWith("198.18.", StringComparison.Ordinal)
               || ip.StartsWith("198.19.", StringComparison.Ordinal)
               || ip.StartsWith("169.254.", StringComparison.Ordinal);
    }

    public static string? OutboundAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 53);
            if (socket.LocalEndPoint is IPEndPoint endpoint && !IPAddress.IsLoopback(endpoint.Address))
            {
                return endpoint.Address.ToString();
            }
        }
        catch
        {
            // 没有默认路由
        }

        return null;
    }

    public static List<LanEndpoint> RankedEndpoints()
    {
        var results = new List<(int Score, LanEndpoint Endpoint)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var description = (nic.Description + " " + nic.Name).ToLowerInvariant();
            if (VirtualHints.Any(hint => description.Contains(hint)))
            {
                continue;
            }

            IPInterfaceProperties properties;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch
            {
                continue;
            }

            var hasGateway = properties.GatewayAddresses.Any(gateway =>
                gateway.Address.AddressFamily == AddressFamily.InterNetwork
                && !gateway.Address.Equals(IPAddress.Any)
                && !gateway.Address.Equals(IPAddress.None));

            var kind = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "wifi",
                NetworkInterfaceType.Ethernet => "wired",
                _ => "other",
            };
            var ssid = kind == "wifi" ? TryGetSsid(nic.Id) : null;

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address))
                {
                    continue;
                }

                var ip = unicast.Address.ToString();
                if (IsVirtualAddress(ip))
                {
                    continue;
                }

                var score = 0;
                if (hasGateway)
                {
                    score += 10;
                }

                if (kind is "wifi" or "wired")
                {
                    score += 5;
                }

                results.Add((score, new LanEndpoint(ip, nic.Name, kind, ssid)));
            }
        }

        return results
            .OrderByDescending(item => item.Score)
            .Select(item => item.Endpoint)
            .DistinctBy(endpoint => endpoint.Ip)
            .ToList();
    }

    public static List<LanEndpoint> OrderedEndpoints()
    {
        var endpoints = RankedEndpoints();
        var primary = OutboundAddress();
        if (string.IsNullOrEmpty(primary) || IsVirtualAddress(primary))
        {
            return endpoints;
        }

        var match = endpoints.FirstOrDefault(item => item.Ip == primary);
        if (match is null)
        {
            return endpoints;
        }

        endpoints.RemoveAll(item => item.Ip == primary);
        endpoints.Insert(0, match);
        return endpoints;
    }

    private static string? TryGetSsid(string interfaceId)
    {
        if (!Guid.TryParse(interfaceId, out var targetGuid))
        {
            return null;
        }

        IntPtr handle = IntPtr.Zero;
        IntPtr list = IntPtr.Zero;
        IntPtr data = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out handle) != 0 || handle == IntPtr.Zero)
            {
                return null;
            }

            if (WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0 || list == IntPtr.Zero)
            {
                return null;
            }

            var count = Marshal.ReadInt32(list);
            var itemSize = Marshal.SizeOf<WlanInterfaceInfo>();
            var itemBase = IntPtr.Add(list, 8);
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WlanInterfaceInfo>(IntPtr.Add(itemBase, i * itemSize));
                if (info.InterfaceGuid != targetGuid)
                {
                    continue;
                }

                if (WlanQueryInterface(handle, ref info.InterfaceGuid, 7, IntPtr.Zero, out var size, out data, out _) != 0
                    || data == IntPtr.Zero
                    || size < 556)
                {
                    return null;
                }

                var length = Marshal.ReadInt32(data, 520);
                if (length is <= 0 or > 32)
                {
                    return null;
                }

                var bytes = new byte[length];
                Marshal.Copy(IntPtr.Add(data, 524), bytes, 0, length);
                return Encoding.UTF8.GetString(bytes);
            }
        }
        catch
        {
            // WLAN 服务不可用
        }
        finally
        {
            if (data != IntPtr.Zero)
            {
                WlanFreeMemory(data);
            }

            if (list != IntPtr.Zero)
            {
                WlanFreeMemory(list);
            }

            if (handle != IntPtr.Zero)
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        return null;
    }
}
