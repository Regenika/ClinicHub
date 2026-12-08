using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ClinicHub.Web.Admin;

/// <summary>
/// IPv4-адреса этого компьютера в локальной сети (Ethernet и Wi-Fi, без VPN и виртуальных адаптеров).
/// Сайт и сервер стоят на одном компьютере: по этим адресам до них достучится телефон в сети клиники.
/// </summary>
public static class LanAddresses
{
    public static List<string> Get()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                            && !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                            && !n.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase)
                            && !n.Description.Contains("TAP", StringComparison.OrdinalIgnoreCase)
                            && !n.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)
                            && !a.ToString().StartsWith("169.254."))
                .Select(a => a.ToString()).Distinct().ToList();
        }
        catch (NetworkInformationException)
        {
            return new();
        }
    }
}
