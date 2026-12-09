using System.Net;
using System.Net.Sockets;

namespace MarshmelloVpn.Core;

/// <summary>
/// Quale endpoint usare per il server: il nome pubblico, oppure l'indirizzo LAN del server quando il PC sta nella sua rete
/// (il FRITZ!Box e molti router non fanno l'hairpin NAT in UDP: dalla LAN il nome pubblico non risponde mai).
/// </summary>
public static class VpnEndpointChoice
{
    /// <summary>Senza handshake dopo questo tempo dall'accensione si prova l'altro endpoint (pubblico ↔ LAN).</summary>
    public static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Indirizzi delle schede attive che escono davvero in rete (hanno un gateway IPv4): il Wi-Fi o il cavo. Le schede
    /// virtuali (Hyper-V, VirtualBox, WSL), gli altri tunnel e quello della VPN stessa non hanno gateway e non contano:
    /// con il Wi-Fi giù l'elenco è vuoto. Una scheda che non si lascia leggere (sparita a metà) si salta; se non si legge
    /// l'elenco delle schede l'eccezione arriva a chi chiama, che tiene l'ultima rete letta (un errore non è un cambio di rete).
    /// </summary>
    public static IReadOnlyList<IPAddress> LocalAddresses()
        => ActiveInterfaces()
            .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .SelectMany(p => p.UnicastAddresses.Select(u => u.Address))
            .ToList();

    /// <summary>
    /// I gateway IPv4 delle schede di rete attive (senza 0.0.0.0): con gli indirizzi di <see cref="LocalAddresses"/> dicono
    /// su che rete è il PC. Errori come in <see cref="LocalAddresses"/>.
    /// </summary>
    public static IReadOnlyList<IPAddress> LocalGateways()
        => ActiveInterfaces()
            .SelectMany(p => p.GatewayAddresses.Select(g => g.Address))
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any))
            .ToList();

    /// <summary>Le proprietà IP delle schede attive (senza loopback), lette subito; quelle che non si lasciano leggere si saltano.</summary>
    private static List<System.Net.NetworkInformation.IPInterfaceProperties> ActiveInterfaces()
    {
        var list = new List<System.Net.NetworkInformation.IPInterfaceProperties>();
        foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up
                    || n.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                    continue;
                var p = n.GetIPProperties();
                _ = p.GatewayAddresses.Count; // letti qui: un errore su questa scheda non deve far perdere le altre
                _ = p.UnicastAddresses.Count;
                list.Add(p);
            }
            catch (Exception)
            {
            }
        }
        return list;
    }

    /// <summary>Vero se uno degli indirizzi locali sta nella stessa /24 dell'IP del server (endpoint LAN come IP:porta).</summary>
    public static bool OnServerLan(string? lanEndpoint, IEnumerable<IPAddress> localAddresses)
    {
        if (!WireGuardConfig.TryParseEndpoint(lanEndpoint, out var host, out _) || !IPAddress.TryParse(host, out var server)
            || server.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var s = server.GetAddressBytes();
        return localAddresses.Any(a => a.AddressFamily == AddressFamily.InterNetwork
            && a.GetAddressBytes() is { } b && b[0] == s[0] && b[1] == s[1] && b[2] == s[2] && !IPAddress.IsLoopback(a));
    }

    /// <summary>La configurazione con l'endpoint scelto (se non c'è un endpoint LAN resta il pubblico).</summary>
    public static WireGuardConfig Apply(WireGuardConfig config, bool useLan)
        => useLan && config.LanEndpoint.Length > 0 ? config with { Endpoint = config.LanEndpoint } : config;

    /// <summary>
    /// La configurazione per il modo scelto: endpoint pubblico, endpoint LAN (se il profilo ce l'ha) o, col relay, il ponte
    /// locale <c>127.0.0.1:&lt;porta&gt;</c> che porta i pacchetti nel WebSocket (<see cref="VpnRelayBridge"/>).
    /// </summary>
    public static WireGuardConfig Apply(WireGuardConfig config, VpnPath path, int relayPort = 0) => path switch
    {
        VpnPath.Lan => Apply(config, useLan: true),
        VpnPath.Relay => config with { Endpoint = "127.0.0.1:" + relayPort.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        _ => config,
    };

    /// <summary>Quanto dura un tentativo senza handshake prima di passare al modo dopo: 20 s in UDP, 30 s col relay.</summary>
    public static TimeSpan AttemptTimeout(VpnPath path) => path == VpnPath.Relay ? VpnRelay.AttemptTimeout : SwitchTimeout;

    /// <summary>
    /// L'ordine dei tentativi. PC fuori dalla rete del server: pubblico → relay → LAN (se il profilo ce l'ha); dentro: LAN →
    /// pubblico → relay. Senza relay (server vecchio) l'ordine resta quello di prima. «Sempre via HTTPS»: solo il relay.
    /// </summary>
    public static IReadOnlyList<VpnPath> Order(bool onServerLan, bool hasLan, bool hasRelay, bool alwaysRelay)
    {
        if (alwaysRelay && hasRelay)
            return [VpnPath.Relay];
        var order = new List<VpnPath>();
        if (hasLan && onServerLan)
        {
            order.Add(VpnPath.Lan);
            order.Add(VpnPath.Pubblico);
            if (hasRelay)
                order.Add(VpnPath.Relay);
        }
        else
        {
            order.Add(VpnPath.Pubblico);
            if (hasRelay)
                order.Add(VpnPath.Relay);
            if (hasLan)
                order.Add(VpnPath.Lan);
        }
        return order;
    }

    /// <summary>Il modo dopo <paramref name="current"/>; dopo l'ultimo si ricomincia dall'inizio (anche se non è nell'elenco).</summary>
    public static VpnPath Next(IReadOnlyList<VpnPath> order, VpnPath current)
    {
        for (int i = 0; i < order.Count; i++)
            if (order[i] == current)
                return order[(i + 1) % order.Count];
        return order[0];
    }
}

/// <summary>Come il tunnel raggiunge il server.</summary>
public enum VpnPath
{
    /// <summary>WireGuard in UDP verso l'endpoint pubblico (il nome del server).</summary>
    Pubblico,
    /// <summary>WireGuard in UDP verso l'endpoint LAN del server (il PC sta nella sua rete).</summary>
    Lan,
    /// <summary>Gli stessi pacchetti dentro un WebSocket su HTTPS («via HTTPS»), per le reti che bloccano WireGuard.</summary>
    Relay,
}
