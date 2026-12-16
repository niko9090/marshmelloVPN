using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>Le schede di rete di questo PC viste come servono per il Wake-on-LAN: indirizzi fisici e reti locali.</summary>
internal static class LocalNetworks
{
    private static readonly string[] VirtualWords =
        ["virtual", "hyper-v", "vmware", "virtualbox", "wireguard", "tap-", "tunnel", "bluetooth", "loopback", "wan miniport", "vpn"];

    private static bool IsPhysical(NetworkInterface n) =>
        n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.Wireless80211
        && !string.Equals(n.Name, ClientPaths.AdapterName, StringComparison.OrdinalIgnoreCase)
        && !VirtualWords.Any(w => n.Description.Contains(w, StringComparison.OrdinalIgnoreCase) || n.Name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ciò che questo PC dice di sé: gli indirizzi fisici delle schede vere (via cavo prima, anche se staccate: a PC spento
    /// è quella che si sveglia) e le reti in cui è collegato, riconosciute dal router.
    /// </summary>
    public static PeerInfo Collect(string name)
    {
        var nics = NetworkInterface.GetAllNetworkInterfaces().Where(IsPhysical).ToList();
        var macs = nics
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 || n.OperationalStatus == OperationalStatus.Up)
            .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .Select(n => PeerProtocol.NormalizeMac(n.GetPhysicalAddress().GetAddressBytes()))
            .OfType<string>().Distinct().Take(PeerProtocol.MaxMacs).ToList();
        var networks = new List<PeerNetwork>();
        foreach (var n in nics.Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            var props = n.GetIPProperties();
            var gateway = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            foreach (var u in props.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and < 32))
            {
                var subnet = $"{Network(u.Address, u.PrefixLength)}/{u.PrefixLength}";
                var gw = gateway?.ToString() ?? "";
                var id = PeerProtocol.NetworkId(subnet, gw, gateway is null ? null : GatewayMac(gateway, u.Address));
                if (networks.All(x => x.Id != id))
                    networks.Add(new PeerNetwork { Id = id, Subnet = subnet, Gateway = gw });
            }
        }
        return new PeerInfo { Name = name, Macs = macs, Networks = networks };
    }

    /// <summary>Indirizzi locali con il loro broadcast, per mandare il pacchetto magico in ogni rete locale.</summary>
    public static IEnumerable<(IPAddress Local, IPAddress Broadcast)> BroadcastTargets() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && IsPhysical(n))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and < 31)
            .Select(u => (u.Address, PeerProtocol.Broadcast(u.Address, u.PrefixLength)));

    private static IPAddress Network(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        for (int i = 0; i < 4; i++)
            b[i] &= (byte)(0xFF << (8 - Math.Clamp(prefix - i * 8, 0, 8)));
        return new IPAddress(b);
    }

    private static string? GatewayMac(IPAddress gateway, IPAddress source)
    {
        try
        {
            var mac = new byte[6];
            uint len = 6;
            int rc = SendARP(BitConverter.ToInt32(gateway.GetAddressBytes(), 0), BitConverter.ToInt32(source.GetAddressBytes(), 0), mac, ref len);
            return rc == 0 && len == 6 ? PeerProtocol.NormalizeMac(mac) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(int destIp, int srcIp, byte[] macAddr, ref uint physAddrLen);
}

/// <summary>Manda il pacchetto magico del Wake-on-LAN in tutte le reti locali di questo PC (porte 9 e 7, tre volte).</summary>
internal static class MagicPacketSender
{
    public static int Send(IEnumerable<string> macs)
    {
        var packets = macs.Select(PeerProtocol.NormalizeMac).OfType<string>().Distinct().Take(PeerProtocol.MaxMacs)
            .Select(PeerProtocol.MagicPacket).ToList();
        int sent = 0;
        foreach (var (local, broadcast) in LocalNetworks.BroadcastTargets().ToList())
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                for (int round = 0; round < 3; round++)
                    foreach (var packet in packets)
                        foreach (var target in new[] { broadcast, IPAddress.Broadcast })
                            foreach (var port in new[] { 9, 7 })
                            {
                                udp.Send(packet, packet.Length, new IPEndPoint(target, port));
                                sent++;
                            }
            }
            catch (SocketException)
            {
                // scheda appena scollegata o rete che rifiuta il broadcast: si prova con le altre
            }
        }
        return sent;
    }
}

/// <summary>
/// Il servizio di marshmelloVPN risponde agli altri PC della VPN (UDP <see cref="PeerProtocol.Port"/>, solo
/// sull'indirizzo VPN di questo PC): «info» e «accendi». Gira finché il tunnel è acceso.
/// </summary>
internal sealed class PeerAgent : IDisposable
{
    private static readonly TimeSpan WakeInterval = TimeSpan.FromSeconds(3);
    private readonly Action<string> _log;
    private readonly Func<PeerInfo> _info;
    private readonly Func<IEnumerable<string>, int> _wake;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateTime _lastWakeUtc = DateTime.MinValue;
    private IPAddress? _lastFailed;

    public PeerAgent(Action<string> log, Func<PeerInfo>? info = null, Func<IEnumerable<string>, int>? wake = null)
    {
        _log = log;
        _info = info ?? (() => LocalNetworks.Collect(Environment.MachineName));
        _wake = wake ?? MagicPacketSender.Send;
    }

    public IPAddress? BoundTo { get; private set; }

    /// <summary>Ascolta su questo indirizzo (quello VPN); se è già così non fa nulla, se è cambiato si risposta.</summary>
    public void Listen(IPAddress address, int port = PeerProtocol.Port)
    {
        if (address.Equals(BoundTo))
            return;
        Stop();
        try
        {
            _udp = new UdpClient(new IPEndPoint(address, port));
        }
        catch (SocketException ex)
        {
            // appena acceso l'indirizzo può non essere ancora pronto: si riprova al giro dopo, scrivendolo una volta sola
            if (!address.Equals(_lastFailed))
                _log($"PC della rete: non riesco ancora ad ascoltare su {address}:{port} ({ex.SocketErrorCode}).");
            _lastFailed = address;
            return;
        }
        _lastFailed = null;
        try
        {
            // niente WSAECONNRESET quando una risposta torna indietro con «porta irraggiungibile»
            _udp.Client.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        }
        catch (SocketException)
        {
        }
        BoundTo = address;
        _cts = new CancellationTokenSource();
        var udp = _udp;
        var ct = _cts.Token;
        _loop = Task.Run(() => LoopAsync(udp, ct));
    }

    private async Task LoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue; // ICMP «porta irraggiungibile» di una risposta precedente
            }
            catch (SocketException ex)
            {
                // indirizzo sparito (scheda della VPN rifatta): il prossimo giro del servizio rimette l'ascolto
                _log($"PC della rete: ascolto interrotto ({ex.SocketErrorCode}).");
                BoundTo = null;
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            var reply = Handle(received.Buffer, SteadyClock.UtcNow); // il limite delle accensioni non dipende dall'ora di Windows
            if (reply is null)
                continue;
            try
            {
                await udp.SendAsync(PeerProtocol.Encode(reply), received.RemoteEndPoint, ct);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }

    /// <summary>La risposta a un pacchetto ricevuto (null = da ignorare).</summary>
    internal PeerMessage? Handle(byte[] data, DateTime nowUtc)
    {
        var m = PeerProtocol.Decode(data);
        if (m is null)
            return null;
        try
        {
            switch (m.Op)
            {
                case PeerProtocol.OpInfo:
                    return new PeerMessage { Op = m.Op, Id = m.Id, Info = _info() };
                case PeerProtocol.OpWake:
                    var macs = (m.Macs ?? []).Select(PeerProtocol.NormalizeMac).OfType<string>().Distinct().Take(PeerProtocol.MaxMacs).ToList();
                    if (macs.Count == 0)
                        return new PeerMessage { Op = m.Op, Id = m.Id, Error = "Nessun indirizzo fisico valido." };
                    if (nowUtc - _lastWakeUtc < WakeInterval)
                        return new PeerMessage { Op = m.Op, Id = m.Id, Error = "Ho appena mandato un pacchetto di accensione: riprova tra qualche secondo." };
                    _lastWakeUtc = nowUtc;
                    int sent = _wake(macs);
                    _log($"PC della rete: pacchetto di accensione per {string.Join(", ", macs)} ({sent} invii).");
                    return new PeerMessage { Op = m.Op, Id = m.Id, Sent = sent, Error = sent == 0 ? "Questo PC non ha reti locali attive da cui mandarlo." : "" };
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException or InvalidOperationException)
        {
            return new PeerMessage { Op = m.Op, Id = m.Id, Error = ex.Message };
        }
        return null;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _udp?.Dispose();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
        _cts?.Dispose();
        _cts = null;
        _udp = null;
        _loop = null;
        BoundTo = null;
    }

    public void Dispose() => Stop();
}

/// <summary>Le domande dell'icona al servizio di un altro PC della VPN.</summary>
internal static class PeerClient
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Manda la domanda e aspetta la risposta con lo stesso numero (due tentativi); null se non risponde.</summary>
    public static async Task<PeerMessage?> AskAsync(string address, PeerMessage request, TimeSpan? timeout = null,
        int port = PeerProtocol.Port, CancellationToken ct = default)
    {
        if (!IPAddress.TryParse(address, out var ip))
            return null;
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var data = PeerProtocol.Encode(request);
        var limit = timeout ?? DefaultTimeout;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await udp.SendAsync(data, new IPEndPoint(ip, port), ct);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(limit);
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    if (PeerProtocol.Decode(r.Buffer) is { } reply && reply.Id == request.Id && reply.Op == request.Op)
                        return reply;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch (SocketException)
            {
                // ICMP «porta irraggiungibile»: il servizio di quel PC non ascolta (versione vecchia o spento)
                return null;
            }
        }
        return null;
    }

    public static Task<PeerMessage?> InfoAsync(string address, CancellationToken ct = default) =>
        AskAsync(address, new PeerMessage { Op = PeerProtocol.OpInfo, Id = PeerProtocol.NewId() }, ct: ct);

    public static Task<PeerMessage?> WakeAsync(string relayAddress, IReadOnlyList<string> macs, CancellationToken ct = default) =>
        AskAsync(relayAddress, new PeerMessage { Op = PeerProtocol.OpWake, Id = PeerProtocol.NewId(), Macs = macs }, TimeSpan.FromSeconds(3), ct: ct);
}

/// <summary>
/// Nel servizio: tiene la sezione dei nomi (<c>nome.vpn</c>) nel file hosts al passo con nomi.txt scritto dall'icona,
/// solo mentre la VPN è collegata; a VPN spenta la toglie.
/// </summary>
internal sealed class HostNamesSync(string namesPath, string hostsPath, Action<string> log,
    Func<string, string?>? read = null, Action<string, string>? write = null)
{
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
    private readonly Func<string, string?> _read = read ?? (p => p == hostsPath ? HostsFile.Read(p) : File.Exists(p) ? File.ReadAllText(p) : null);
    private readonly Action<string, string> _write = write ?? HostsFile.Write;
    private string? _applied;
    private DateTime _nextCheckUtc;

    /// <summary>Un passo (ogni 2 secondi dal servizio): rilegge nomi.txt e, se serve, riscrive il file hosts.</summary>
    public void Sync(bool active, string? vpnNetworks, DateTime nowUtc)
    {
        IReadOnlyList<VpnHostName> entries;
        try
        {
            entries = active ? VpnHostNames.ParseList(_read(namesPath), vpnNetworks) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var key = string.Join("\n", entries.Select(e => e.Address + " " + e.HostName));
        if (key == _applied && nowUtc < _nextCheckUtc)
            return;
        _nextCheckUtc = nowUtc + RecheckEvery; // ogni tanto si ricontrolla: qualcuno può aver toccato il file hosts
        try
        {
            var hosts = _read(hostsPath);
            if (hosts is null && entries.Count == 0)
            {
                _applied = key;
                return;
            }
            var merged = HostsFile.Merge(hosts, entries);
            if (merged != (hosts ?? ""))
            {
                _write(hostsPath, merged);
                if (key != _applied)
                    log(entries.Count > 0 ? $"Nomi dei PC nel file hosts: {entries.Count} (per esempio {entries[0].HostName})." : "Nomi dei PC tolti dal file hosts.");
            }
            _applied = key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (key != _applied)
                log("Non riesco a scrivere i nomi dei PC nel file hosts: " + ex.Message);
            _applied = key; // si riprova al prossimo controllo (tra un minuto), senza riempire il registro
        }
    }
}
