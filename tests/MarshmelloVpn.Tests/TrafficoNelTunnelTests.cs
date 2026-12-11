using System.Buffers.Binary;
using System.Net;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Il controllo del traffico dopo il primo handshake: una rete che lascia passare solo il primo scambio di WireGuard in UDP
/// (la risposta del server arriva, poi più niente) non deve più sembrare «collegata». Driver e ponte finti, nessuna rete.
/// </summary>
public sealed class TrafficoNelTunnelTests
{
    private static readonly DateTime T0 = new(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc);
    private static readonly IPAddress[] Elsewhere = [IPAddress.Parse("10.0.5.8")];
    private static readonly IPAddress RelayIp = IPAddress.Parse("198.51.100.7");

    private const string Public = "203.0.113.5", Lan = "192.168.1.117", Bridge = "127.0.0.1";
    private const string Muto = "dal tunnel non torna niente";

    private static string ConfWithLan() => VpnClientProfileTests.Conf("LanEndpoint = 192.168.1.117:51820\nAllowedIPs = 10.66.0.0/24\n");

    private sealed class FakeBridge(int port) : IVpnRelayBridge
    {
        public bool Disposed;
        public HttpStatusCode? RelayMissingStatus => null;
        public bool Connected => !Disposed;
        public IPEndPoint Start(Uri address, IPAddress? serverIp) => new(IPAddress.Loopback, port);
        public void Dispose() => Disposed = true;
    }

    private sealed class Adapter(Rig rig, string host) : INtAdapter
    {
        public readonly string Host = host;
        public ulong Tx, Rx;
        public DateTime? FirstProbe;
        private DateTime? _lastHandshake;
        private bool _keepaliveBack;
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) { }
        public void Up() { }

        public byte[]? GetConfiguration()
        {
            if (_lastHandshake is null && rig.HandshakeOn(Host))
            {
                _lastHandshake = rig.Now.AddSeconds(-1);
                Tx += 148 + 32; // l'inizio dell'handshake e il primo pacchetto vuoto
                Rx += 92;       // la risposta del server
            }
            else if (_lastHandshake is not null && (rig.TrafficOn(Host) || rig.KeepaliveBackOn(Host)))
                _lastHandshake = rig.Now.AddSeconds(-1); // un tunnel che funziona rinnova l'handshake; uno muto no
            // il server non risponde al ping, ma WireGuard rimanda un pacchetto vuoto entro 10 s dal primo dato ricevuto
            if (!_keepaliveBack && rig.KeepaliveBackOn(Host) && FirstProbe is { } first && rig.Now - first >= TimeSpan.FromSeconds(10))
            {
                _keepaliveBack = true;
                Rx += 32;
            }
            var buf = new byte[80 + 136];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(72), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(80 + 104), Tx);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(80 + 112), Rx);
            if (_lastHandshake is { } hs)
                BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(80 + 120), hs.ToFileTimeUtc());
            return buf;
        }

        public void Dispose() { }
    }

    private sealed class Driver(Rig rig) : INtDriver
    {
        public INtAdapter Create(string name, string tunnelType)
        {
            var a = new Adapter(rig, rig.Hosts[^1]);
            rig.Adapters.Add(a);
            return a;
        }
    }

    private sealed class Rig
    {
        public readonly List<string> Hosts = [];
        public readonly List<DateTime> Starts = [];
        public readonly List<string> Log = [];
        public readonly List<Adapter> Adapters = [];
        public readonly List<(string Host, IPAddress Target)> Probes = [];
        public DateTime Now = T0;
        public ClientSettings Settings = new();
        public Func<string, bool> HandshakeOn = _ => true;       // su quale strada arriva la risposta del server all'handshake
        public Func<string, bool> TrafficOn = _ => false;        // su quale strada il ping torna indietro
        public Func<string, bool> KeepaliveBackOn = _ => false;  // su quale strada torna almeno il pacchetto vuoto di WireGuard
        public bool ProbesLeave = true;                          // i pacchetti di prova partono davvero (contano nei byte inviati)
        public bool ProbeThrows;
        public int InternetChecks;
        public readonly ClientSupervisor Sup;

        public Rig(string conf, bool withRelay = true, bool withProbe = true)
        {
            int bridges = 0;
            var runner = new VpnTunnelRunner(new Driver(this), h => { Hosts.Add(h); Starts.Add(Now); return IPAddress.Loopback; });
            Sup = new ClientSupervisor(runner, () => ClientProfile.Check(conf), () => Settings, () => Now, Log.Add,
                () => Elsewhere,
                internetCheck: _ => { InternetChecks++; return Task.FromResult(true); },
                relayBridge: withRelay ? () => new FakeBridge(40000 + bridges++) : null,
                relayRoute: (_, _) => Task.FromResult(new VpnRelayRoute(RelayIp)),
                localGateways: () => [],
                tunnelProbe: withProbe ? Probe : null);
        }

        private void Probe(IPAddress target)
        {
            var a = Adapters[^1];
            Probes.Add((a.Host, target));
            if (ProbeThrows)
                throw new InvalidOperationException("guasto di prova");
            a.FirstProbe ??= Now;
            if (!ProbesLeave)
                return;
            a.Tx += 96;
            if (TrafficOn(a.Host))
                a.Rx += 96;
        }

        public void Run(int seconds)
        {
            for (int i = 0; i < seconds; i += 2)
            {
                Sup.Tick();
                Now = Now.AddSeconds(2);
            }
        }

        public TimeSpan Lasted(int attempt) => Starts[attempt + 1] - Starts[attempt];
    }

    [Fact]
    public void HandshakeMaNienteTraffico_DopoVentiSecondiIlRelay_ELiResta()
    {
        // il caso visto dal vero: in UDP passa solo il primo scambio, via HTTPS passa tutto
        var rig = new Rig(ConfWithLan()) { TrafficOn = h => h == Bridge };
        rig.Run(60);
        Assert.Equal([Public, Bridge], rig.Hosts);
        Assert.InRange(rig.Lasted(0), ClientSupervisor.TrafficCheckTimeout, ClientSupervisor.TrafficCheckTimeout + TimeSpan.FromSeconds(8));
        Assert.Contains(rig.Log, l => l.Contains(Muto) && l.Contains("provo il collegamento via HTTPS"));
        Assert.Contains(rig.Log, l => l.Contains("Tunnel acceso (via HTTPS: la rete blocca WireGuard)"));
        Assert.Contains(rig.Log, l => l.Contains("Server raggiunto via HTTPS."));
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.All(rig.Probes, p => Assert.Equal(IPAddress.Parse("10.66.0.1"), p.Target));

        int probes = rig.Probes.Count;
        rig.Run(600);                              // conosciuto: si resta lì, senza altri pacchetti di prova
        Assert.Equal(2, rig.Hosts.Count);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.Equal(probes, rig.Probes.Count);
    }

    [Fact]
    public void DopoQuindiciMinutiDiRelay_RiprovaLUdpUnaVoltaSola_ETornaAlRelay()
    {
        var rig = new Rig(ConfWithLan()) { TrafficOn = h => h == Bridge };
        rig.Run(60);
        Assert.Equal([Public, Bridge], rig.Hosts);
        rig.Run(1000);                             // dopo 15 minuti una riprova in UDP: ancora muto, 20 s e di nuovo il relay
        Assert.Equal([Public, Bridge, Public, Bridge], rig.Hosts);
        Assert.InRange(rig.Lasted(2), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(28));
        rig.Run(3600);                             // poi basta: niente altalena
        Assert.Equal(4, rig.Hosts.Count);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
    }

    [Fact]
    public void TrafficoCheTorna_IlModoRestaQuello_EIlControlloDuraPoco()
    {
        var rig = new Rig(ConfWithLan()) { TrafficOn = _ => true };
        rig.Run(600);
        Assert.Equal([Public], rig.Hosts);
        Assert.InRange(rig.Probes.Count, 1, 2);
        Assert.DoesNotContain(rig.Log, l => l.Contains(Muto));
        Assert.False(rig.Sup.LastStatus!.ViaHttps);
    }

    [Fact]
    public void ServerCheNonRispondeAlPing_BastaIlPacchettoVuotoDiWireGuard()
    {
        var rig = new Rig(ConfWithLan()) { KeepaliveBackOn = _ => true };
        rig.Run(600);
        Assert.Equal([Public], rig.Hosts);
        Assert.DoesNotContain(rig.Log, l => l.Contains(Muto));
    }

    [Fact]
    public void PacchettiDiProvaCheNonPartono_NonSiPuoGiudicare_ValeLHandshake()
    {
        var rig = new Rig(ConfWithLan()) { ProbesLeave = false };
        rig.Run(280);
        Assert.Equal([Public], rig.Hosts);
        Assert.DoesNotContain(rig.Log, l => l.Contains(Muto));

        var broken = new Rig(ConfWithLan()) { ProbeThrows = true }; // la sonda si rompe: stesso esito, il servizio non si ferma
        broken.Run(280);
        Assert.Equal([Public], broken.Hosts);
        Assert.DoesNotContain(broken.Log, l => l.Contains(Muto));
    }

    [Fact]
    public void SenzaSonda_AlModoBastaLHandshake_ComePrima()
    {
        var rig = new Rig(ConfWithLan(), withProbe: false);
        rig.Run(280);
        Assert.Equal([Public], rig.Hosts);
        Assert.Empty(rig.Probes);
    }

    [Fact]
    public void UnSoloModo_NessunControllo()
    {
        // senza relay e senza endpoint LAN non c'è un altro modo da provare: niente pacchetti di prova, niente giro
        var rig = new Rig(VpnClientProfileTests.Conf(), withRelay: false);
        rig.Run(280);
        Assert.Equal([Public], rig.Hosts);
        Assert.Empty(rig.Probes);
    }

    [Fact]
    public void RiconnettiDaSoloSpento_NessunControllo()
    {
        var rig = new Rig(ConfWithLan()) { Settings = new ClientSettings { RiconnettiDaSolo = false } };
        rig.Run(120);
        Assert.Equal([Public], rig.Hosts);
        Assert.Empty(rig.Probes);
    }

    [Fact]
    public void TuttiIModiMuti_DopoUnGiroIlTentativoDuraDueMinutiInPiu()
    {
        var rig = new Rig(ConfWithLan());
        rig.Run(400);
        Assert.Equal([Public, Bridge, Lan, Public], rig.Hosts.Take(4));
        Assert.InRange(rig.Lasted(0), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(28));
        Assert.InRange(rig.Lasted(1), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(28));
        Assert.InRange(rig.Lasted(2), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(28));
        // il quarto tentativo viene dopo un giro completo a vuoto: resta acceso 2 minuti in più
        Assert.True(rig.Hosts.Count < 5 || rig.Lasted(3) >= ClientSupervisor.FullCyclePause + ClientSupervisor.TrafficCheckTimeout);
        Assert.Contains(rig.Log, l => l.Contains(Muto) && l.Contains("in nessun modo") && l.Contains("aspetto 2 minuti"));
    }

    [Fact]
    public void ModoMutoPoiHandshakeAssente_IlGiroContinua()
    {
        // in UDP pubblico solo il primo scambio, via HTTPS niente del tutto, in LAN niente: il giro non si ferma sul primo
        var rig = new Rig(ConfWithLan()) { HandshakeOn = h => h == Public };
        rig.Run(120);
        Assert.Equal([Public, Bridge, Lan, Public], rig.Hosts.Take(4));
        Assert.Contains(rig.Log, l => l.Contains("Nessun contatto col server"));
    }

    [Fact]
    public void UscitaDaCasa_LaProvaDiInternetAspettaIlControlloDelTraffico()
    {
        var rig = new Rig(ConfWithLan()) { TrafficOn = h => h == Bridge, Settings = new ClientSettings { UscitaDaCasa = true } };
        rig.Run(20);                               // primo tentativo: handshake in UDP, niente traffico
        Assert.Equal([Public], rig.Hosts);
        Assert.Equal(0, rig.InternetChecks);       // non si giudica il server finché il modo non è verificato
        rig.Run(60);
        Assert.Equal([Public, Bridge], rig.Hosts);
        Assert.DoesNotContain(rig.Log, l => l.Contains("Uscita da casa non disponibile"));
        Assert.True(rig.InternetChecks > 0);
    }

    [Theory]
    [InlineData("10.66.0.7/32", "10.66.0.0/24", "10.66.0.1")]
    [InlineData("10.66.0.1/32", "10.66.0.0/24", "10.66.0.2")]              // il PC ha l'indirizzo del server: il successivo
    [InlineData("172.20.5.9/32", "172.20.5.0/24", "172.20.5.1")]            // un'altra rete VPN
    [InlineData("10.66.0.7/32", "192.168.50.0/24, 10.66.0.0/24", "10.66.0.1")]
    [InlineData("10.66.0.7/32", "0.0.0.0/0", "10.66.0.1")]
    [InlineData("10.66.0.7/32", "192.168.50.0/24", null)]                  // la rete della VPN non passa dal tunnel: niente controllo
    public void IndirizzoDeiPacchettiDiProva(string address, string allowed, string? expected)
    {
        var cfg = new WireGuardConfig { Address = address, AllowedIPs = allowed };
        Assert.Equal(expected, TunnelTraffic.ProbeTarget(cfg)?.ToString());
    }
}
