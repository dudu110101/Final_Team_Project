// Reachable addresses of this PC (dual network). Same output shape as the Python netinfo.describe().
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GearServer;

public static class NetInfo
{
    sealed record Item(string Address, string Interface, int Prefix);

    static readonly object Lock = new();
    static DateTime _at = DateTime.MinValue;
    static List<Item> _items = new();

    static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    static string FromUInt(uint v) => $"{v >> 24}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}";

    static uint Mask(int prefix) => prefix <= 0 ? 0u : prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);

    static bool Usable(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) return false;
        var b = ip.GetAddressBytes();
        return !(b[0] == 169 && b[1] == 254); // placeholder address Windows uses when DHCP failed
    }

    static List<Item> Scan()
    {
        var found = new List<Item>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || !Usable(ua.Address)) continue;
                found.Add(new Item(ua.Address.ToString(), nic.Name, ua.PrefixLength > 0 ? ua.PrefixLength : 24));
            }
        }
        return found;
    }

    static List<Item> Local()
    {
        lock (Lock)
        {
            if ((DateTime.UtcNow - _at).TotalSeconds > 10)
            {
                _items = Scan();
                _at = DateTime.UtcNow;
            }
            return new List<Item>(_items);
        }
    }

    static uint Network(Item i) => ToUInt(IPAddress.Parse(i.Address)) & Mask(i.Prefix);

    public static Dictionary<string, object?> Describe(int port, string advertisedUrl)
    {
        var advertisedHost = "";
        if (!string.IsNullOrEmpty(advertisedUrl))
        {
            var s = advertisedUrl;
            var k = s.IndexOf("://", StringComparison.Ordinal);
            if (k >= 0) s = s[(k + 3)..];
            s = s.Split('/')[0];
            var c = s.LastIndexOf(':');
            advertisedHost = c >= 0 ? s[..c] : s;
        }
        var interfaces = Local().OrderBy(i => ToUInt(IPAddress.Parse(i.Address))).ToList();
        var items = interfaces.Select(i => (object)new Dictionary<string, object?>
        {
            ["address"] = i.Address,
            ["interface"] = i.Interface,
            ["network"] = FromUInt(Network(i)) + "/" + i.Prefix,
            ["url"] = $"http://{i.Address}:{port}",
            ["advertised"] = i.Address == advertisedHost,
        }).ToList();
        var warnings = new List<object>();
        if (interfaces.Count < 2)
            warnings.Add("Only one network address was found. Connect the second network (Wi-Fi) to use dual-network access.");
        var overlapping = new SortedSet<int>();
        for (int a = 0; a < interfaces.Count; a++)
            for (int b = a + 1; b < interfaces.Count; b++)
            {
                var p = Math.Min(interfaces[a].Prefix, interfaces[b].Prefix);
                var m = Mask(p);
                if ((ToUInt(IPAddress.Parse(interfaces[a].Address)) & m) == (ToUInt(IPAddress.Parse(interfaces[b].Address)) & m))
                { overlapping.Add(a); overlapping.Add(b); }
            }
        if (overlapping.Count > 0)
        {
            var names = string.Join(", ", overlapping.Select(i => interfaces[i].Address));
            warnings.Add($"{names} are in the same network. Use different networks for Ethernet and Wi-Fi.");
        }
        return new()
        {
            ["port"] = port,
            ["addresses"] = items,
            ["dual_network"] = interfaces.Count >= 2 && overlapping.Count == 0,
            ["warnings"] = warnings,
        };
    }
}
