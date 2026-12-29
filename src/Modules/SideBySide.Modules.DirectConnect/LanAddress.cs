using System.Net;
using System.Net.NetworkInformation;

namespace SideBySide.Modules.DirectConnect;

/// <summary>휴대폰이 이 PC로 접속할 수 있는 주소 하나.</summary>
internal sealed record LanAddress(IPAddress Address, string Adapter, bool HasGateway)
{
    public string Label => $"{Address} — {Adapter}";

    public static IReadOnlyList<LanAddress> List()
    {
        try
        {
            return Rank(NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n =>
                {
                    var properties = n.GetIPProperties();
                    var gateway = properties.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any));
                    return properties.UnicastAddresses.Select(a => new LanAddress(a.Address, n.Name, gateway));
                }));
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    /// <summary>공유기에 연결된 어댑터 → 이 PC의 모바일 핫스팟 → 나머지(가상 어댑터 등). 자동 할당 주소(169.254)는 그것뿐일 때만.</summary>
    public static IReadOnlyList<LanAddress> Rank(IEnumerable<LanAddress> addresses)
    {
        var usable = addresses.Where(a => Protocol.IsLocalNetwork(a.Address, allowLoopback: false)).ToList();
        var real = usable.Where(a => !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)).ToList();
        return (real.Count > 0 ? real : usable)
            .OrderBy(a => a.HasGateway ? 0 : a.Address.ToString().StartsWith("192.168.137.", StringComparison.Ordinal) ? 1 : 2)
            .ToList();
    }
}
