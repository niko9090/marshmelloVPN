using System.Buffers.Binary;
using System.Net;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Il servizio col collegamento via HTTPS: ordine dei tentativi, 20 s in UDP e 30 s col relay, modo «conosciuto», rete che
/// cambia, server senza relay, «sempre via HTTPS», uscita da casa. Ponte finto: nessun WebSocket, nessuna rete.
/// </summary>
public sealed class ViaHttpsSupervisoreTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);
    private static readonly IPAddress[] OnLan = [IPAddress.Parse("192.168.1.50")];
    private static readonly IPAddress[] Elsewhere = [IPAddress.Parse("10.0.5.8")];
    private static readonly IPAddress[] OtherNetwork = [IPAddress.Parse("172.16.4.20")];
    private static readonly IPAddress RelayIp = IPAddress.Parse("198.51.100.7");

    private const string Public = "203.0.113.5", Lan = "192.168.1.117", Bridge = "127.0.0.1";

    private static string ConfWithLan(string extra = "") => VpnClientProfileTests.Conf($"LanEndpoint = 192.168.1.117:51820\n{extra}AllowedIPs = 10.66.0.0/24\n");

    private sealed class FakeBridge(int port, HttpStatusCode? missing) : IVpnRelayBridge
    {
        public Uri? Address;
        public IPAddress? ServerIp;
        public bool Disposed;
        public HttpStatusCode? RelayMissingStatus { get; set; } = missing;
        public bool Connected => !Disposed;

        public IPEndPoint Start(Uri address, IPAddress? serverIp)
        {
            Address = address;
            ServerIp = serverIp;
            return new IPEndPoint(IPAddress.Loopback, port);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class Adapter(Rig rig, string host) : INtAdapter
    {
        public readonly List<string> Routes = [];
        private DateTime? _lastHandshake;
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) => Routes.Add($"{network}/{prefix}");
        public void Up() { }

        public byte[]? GetConfiguration()
        {
            if (rig.AnswersOn(host))
                _lastHandshake = rig.Now.AddSeconds(-5);
            var buf = new byte[80 + 136];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(72), 1);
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
        public readonly List<string> Hosts = [];          // a chi va WireGuard, in ordine: pubblico, LAN o il ponte
        public readonly List<DateTime> Starts = [];
        public readonly List<string> Log = [];
        public readonly List<FakeBridge> Bridges = [];
        public readonly List<string> Resolved = [];        // i nomi del relay cercati all'accensione
        public readonly List<Adapter> Adapters = [];
        public DateTime Now = T0;
        public IReadOnlyList<IPAddress> Local;
        public IReadOnlyList<IPAddress> Gateways = [];    // i gateway IPv4 del PC
        public bool NetworkBroken;                        // la lettura di indirizzi e gateway si rompe
        public ClientSettings Settings = new();
        public Func<string, bool> AnswersOn = _ => false;  // su quale strada il server risponde
        public HttpStatusCode? RelayMissing;               // il server (o un proxy) risponde 404/400/426 all'upgrade
        public Func<Uri, VpnRelayRoute> Route = _ => new VpnRelayRoute(RelayIp); // dove va il relay (diretto, proxy, non si sa)
        public Func<Uri, CancellationToken, Task<VpnRelayRoute>>? RouteAsync;      // per una ricerca lenta
        public readonly ClientSupervisor Sup;

        public Rig(string conf, IReadOnlyList<IPAddress> local, bool withRelay = true)
        {
            Local = local;
            var runner = new VpnTunnelRunner(new Driver(this), h => { Hosts.Add(h); Starts.Add(Now); return IPAddress.Loopback; });
            Sup = new ClientSupervisor(runner, () => ClientProfile.Check(conf), () => Settings, () => Now, Log.Add,
                () => NetworkBroken ? throw new InvalidOperationException("guasto di prova") : Local,
                internetCheck: _ => Task.FromResult(true),
                relayBridge: withRelay ? () => { var b = new FakeBridge(40000 + Bridges.Count, RelayMissing); Bridges.Add(b); return b; } : null,
                relayRoute: (uri, ct) =>
                {
                    lock (Resolved)
                        Resolved.Add(uri.DnsSafeHost);
                    return RouteAsync?.Invoke(uri, ct) ?? Task.FromResult(Route(uri));
                },
                localGateways: () => NetworkBroken ? throw new InvalidOperationException("guasto di prova") : Gateways);
        }

        /// <summary>Aspetta (tempo vero) che la ricerca della rotta in sottofondo sia finita: il passo dopo ne vede il risultato.</summary>
        public void WaitRouteSearch() => Assert.True(Sup.PendingRouteSearch?.Wait(5000) ?? true);

        /// <summary>Il ciclo del servizio per <paramref name="seconds"/> secondi, un passo ogni 2.</summary>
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
    public void FuoriCasa_UdpBloccato_DopoVentiSecondiIlRelay_ELiResta()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge }; // il firewall blocca WireGuard in UDP
        rig.Run(40);
        Assert.Equal([Public, Bridge], rig.Hosts);
        Assert.InRange(rig.Lasted(0), VpnEndpointChoice.SwitchTimeout, VpnEndpointChoice.SwitchTimeout + TimeSpan.FromSeconds(6));
        var bridge = Assert.Single(rig.Bridges);
        Assert.Equal(new Uri("wss://203.0.113.5:8443/v1/vpn/relay"), bridge.Address); // regola 3: dal nome dell'endpoint
        Assert.Equal(RelayIp, bridge.ServerIp);
        Assert.Equal([Public], rig.Resolved);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.Contains(rig.Log, l => l.Contains("Tunnel acceso (via HTTPS: la rete blocca WireGuard)"));

        rig.Run(600);                              // conosciuto: si resta lì
        Assert.Equal(2, rig.Hosts.Count);
        Assert.False(bridge.Disposed);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
    }

    [Fact]
    public void FuoriCasa_PubblicoPoiRelayPerTrentaSecondiPoiLan_EDaCapo()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere);
        rig.Run(110);
        Assert.Equal([Public, Bridge, Lan, Public], rig.Hosts.Take(4));
        Assert.InRange(rig.Lasted(0), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(26));
        Assert.InRange(rig.Lasted(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(36)); // col relay 30 s
        Assert.InRange(rig.Lasted(2), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(26));
        Assert.True(rig.Bridges[0].Disposed);      // lasciato il relay, il ponte si chiude
        Assert.Contains(rig.Log, l => l.Contains("provo il collegamento via HTTPS"));
    }

    [Fact]
    public void DentroCasa_LanPoiPubblicoPoiRelay_EDaCapo()
    {
        var rig = new Rig(ConfWithLan(), OnLan);
        rig.Run(110);
        Assert.Equal([Lan, Public, Bridge, Lan], rig.Hosts.Take(4));
    }

    [Fact]
    public void SenzaEndpointLan_PubblicoERelayAlternati()
    {
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere);
        rig.Run(80);
        Assert.Equal([Public, Bridge, Public], rig.Hosts.Take(3));
    }

    [Fact]
    public void SenzaPonte_OrdineDiPrima()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere, withRelay: false);
        rig.Run(70);
        Assert.Equal([Public, Lan, Public], rig.Hosts.Take(3));
        Assert.Empty(rig.Resolved);
    }

    [Fact]
    public void UdpCheFunziona_IlRelayNonSiTocca()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Public };
        rig.Run(600);
        Assert.Equal([Public], rig.Hosts);
        Assert.Empty(rig.Bridges);
        Assert.False(rig.Sup.LastStatus!.ViaHttps);
    }

    [Fact]
    public void ServerSenzaRelay_UnaRigaColCodice_ENonSiRiprovaSenzaMotivo()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { RelayMissing = HttpStatusCode.NotFound };
        rig.Run(140);                              // meno dei 2 minuti dopo il rifiuto: poi il relay si riprova
        Assert.Equal([Public, Bridge, Lan, Public], rig.Hosts); // il giro continua senza il relay
        Assert.Single(rig.Hosts, h => h == Bridge);
        Assert.Single(rig.Log, l => l == VpnRelay.MissingOnServerLog(HttpStatusCode.NotFound));
        Assert.Equal("Il server non ha risposto al collegamento via HTTPS (HTTP 404): se il server non è aggiornato va aggiornato.",
            VpnRelay.MissingOnServerLog(HttpStatusCode.NotFound));
        Assert.True(Assert.Single(rig.Bridges).Disposed);
    }

    [Fact]
    public void ServerSenzaRelay_CambiaLaRete_SiRiprova()
    {
        // 400/404/426 possono venire da un proxy aziendale: su un'altra rete il relay può funzionare
        var rig = new Rig(ConfWithLan(), Elsewhere) { RelayMissing = HttpStatusCode.UpgradeRequired };
        rig.Run(120);
        Assert.Single(rig.Bridges);
        rig.RelayMissing = null;
        rig.Local = OtherNetwork;
        rig.Run(120);
        Assert.Equal(2, rig.Bridges.Count);
        Assert.Contains(rig.Log, l => l.Contains("Riprovo anche il collegamento via HTTPS") && l.Contains("rete"));
    }

    [Fact]
    public void ServerSenzaRelay_UnaSchedaInPiu_NonSiRiprova()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { RelayMissing = HttpStatusCode.NotFound };
        rig.Run(60);
        Assert.Single(rig.Bridges);
        rig.Local = [Elsewhere[0], OtherNetwork[0]]; // un Wi-Fi accanto al cavo: la rete è la stessa
        rig.Run(60);                               // entro i 2 minuti dal rifiuto
        Assert.Single(rig.Bridges);
        Assert.DoesNotContain(rig.Log, l => l.Contains("Riprovo anche il collegamento via HTTPS"));
    }

    /// <summary>
    /// Il tunnel per <paramref name="seconds"/> secondi al più, finché il relay risponde «senza relay» (400, 404, 426): il
    /// momento del passo che l'ha visto, o null.
    /// </summary>
    private static DateTime? RunUntilRefused(Rig rig, HttpStatusCode status, int seconds)
    {
        for (int i = 0; i < seconds; i += 2)
        {
            rig.Sup.Tick();
            if (rig.Log.Contains(VpnRelay.MissingOnServerLog(status)))
                return rig.Now;
            rig.Now = rig.Now.AddSeconds(2);
        }
        return null;
    }

    [Fact]
    public void Automatico_RelayRifiutato_SoloUdpPubblicoMuto_RiprovaViaHttpsDopoDueMinuti()
    {
        // al lavoro: WireGuard in UDP bloccato e un 400 di passaggio dal relay (un proxy, il server che si riavvia). Prima
        // la VPN restava giù un'ora, e «Scollega»/«Collega» non la sbloccava perché la rete non cambia
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { RelayMissing = HttpStatusCode.BadRequest };
        var refused = RunUntilRefused(rig, HttpStatusCode.BadRequest, 120);
        Assert.NotNull(refused);
        Assert.Equal([Public, Bridge], rig.Hosts);
        rig.RelayMissing = null;                   // il rifiuto era di passaggio
        rig.AnswersOn = h => h == Bridge;          // dal relay il server risponde, l'UDP resta bloccato
        rig.Run(200);

        Assert.Equal(2, rig.Bridges.Count);
        int second = rig.Hosts.LastIndexOf(Bridge);
        Assert.All(rig.Hosts.Skip(2).Take(second - 2), h => Assert.Equal(Public, h)); // nel frattempo solo l'UDP pubblico
        Assert.InRange(rig.Starts[second] - refused!.Value, VpnRelay.MissingRetryShort, VpnRelay.MissingRetryShort + TimeSpan.FromSeconds(6));
        Assert.Contains(rig.Log, l => l == "Riprovo anche il collegamento via HTTPS (sono passati 2 minuti).");
        Assert.Equal(second + 1, rig.Hosts.Count); // collegato via HTTPS: lì resta
        Assert.False(rig.Bridges[1].Disposed);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.Equal(TimeSpan.FromMinutes(2), VpnRelay.MissingRetryAfter(alwaysViaHttps: false, udpAnswers: false));
        Assert.Equal(TimeSpan.FromMinutes(2), VpnRelay.MissingRetryAfter(alwaysViaHttps: false, udpAnswers: true));
        Assert.Equal(TimeSpan.FromMinutes(2), VpnRelay.MissingRetryAfter(alwaysViaHttps: true, udpAnswers: false));
        Assert.Equal(TimeSpan.FromHours(1), VpnRelay.MissingRetryAfter(alwaysViaHttps: true, udpAnswers: true));
    }

    [Fact]
    public void SempreViaHttps_RelayRifiutato_UdpCheRisponde_NessunTentativoPrimaDellOra()
    {
        // l'UDP va: resta l'ora, e il tunnel non si interrompe nemmeno dopo (il relay torna alla prossima accensione)
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere)
        {
            Settings = new ClientSettings { SempreViaHttps = true }, RelayMissing = HttpStatusCode.BadRequest, AnswersOn = h => h == Public,
        };
        var refused = RunUntilRefused(rig, HttpStatusCode.BadRequest, 60);
        Assert.NotNull(refused);
        rig.RelayMissing = null;                   // il relay passerebbe di nuovo: senza un motivo non si prova
        rig.Now = rig.Now.AddSeconds(2);
        rig.Run(3590);                             // fino a pochi secondi prima dell'ora dal rifiuto
        Assert.True(rig.Now - refused!.Value < VpnRelay.MissingRetryLong);
        Assert.Equal([Bridge, Public], rig.Hosts);
        Assert.Single(rig.Bridges);
        Assert.DoesNotContain(rig.Log, l => l.Contains("Riprovo anche il collegamento via HTTPS"));
        Assert.NotNull(rig.Sup.LastStatus!.LastHandshakeUtc);
        Assert.False(rig.Sup.LastStatus.ViaHttps);

        rig.Run(120);                              // passata l'ora
        Assert.Single(rig.Log, l => l == "Riprovo anche il collegamento via HTTPS (è passata un'ora).");
        Assert.Equal([Bridge, Public], rig.Hosts); // il tunnel che va resta su
        Assert.NotNull(rig.Sup.LastStatus!.LastHandshakeUtc);
    }

    [Fact]
    public void SempreViaHttps_RelayRifiutato_UdpMuto_RiprovaViaHttpsDopoDueMinuti()
    {
        // al lavoro con «sempre via HTTPS»: dopo il rifiuto il client passa all'UDP, che è bloccato. La VPN è giù: come in
        // automatico si riprova il relay dopo 2 minuti, non dopo un'ora
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { Settings = new ClientSettings { SempreViaHttps = true }, RelayMissing = HttpStatusCode.BadRequest };
        var refused = RunUntilRefused(rig, HttpStatusCode.BadRequest, 60);
        Assert.NotNull(refused);
        Assert.Equal([Bridge], rig.Hosts);
        rig.RelayMissing = null;                   // il rifiuto era di passaggio
        rig.AnswersOn = h => h == Bridge;          // dal relay il server risponde, l'UDP resta bloccato
        rig.Now = rig.Now.AddSeconds(2);
        rig.Run(200);

        Assert.Equal(2, rig.Bridges.Count);
        int second = rig.Hosts.LastIndexOf(Bridge);
        Assert.All(rig.Hosts.Skip(1).Take(second - 1), h => Assert.Equal(Public, h)); // nel frattempo solo l'UDP pubblico
        Assert.InRange(rig.Starts[second] - refused!.Value, VpnRelay.MissingRetryShort, VpnRelay.MissingRetryShort + TimeSpan.FromSeconds(6));
        Assert.Contains(rig.Log, l => l == "Riprovo anche il collegamento via HTTPS (sono passati 2 minuti e WireGuard in UDP non risponde).");
        Assert.Contains(rig.Log, l => l.Contains("Tunnel acceso (via HTTPS: impostazione «sempre via HTTPS»)"));
        Assert.Equal(second + 1, rig.Hosts.Count); // collegato via HTTPS: lì resta
        Assert.False(rig.Bridges[1].Disposed);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
    }

    [Fact]
    public void SempreViaHttps_RelayRifiutato_UdpCheSmetteDiRispondere_SiTornaAlRelay()
    {
        // l'UDP andava (si aspettava l'ora), poi smette: alla riconnessione la VPN è giù e si riprova subito il relay
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere)
        {
            Settings = new ClientSettings { SempreViaHttps = true }, RelayMissing = HttpStatusCode.NotFound, AnswersOn = h => h == Public,
        };
        rig.Run(600);
        Assert.Equal([Bridge, Public], rig.Hosts);
        rig.RelayMissing = null;
        rig.AnswersOn = h => h == Bridge;          // l'UDP smette di rispondere (il PC è arrivato al lavoro, stessa rete)
        var stopped = rig.Now;
        rig.Run(600);

        Assert.Equal(2, rig.Bridges.Count);
        int second = rig.Hosts.LastIndexOf(Bridge);
        Assert.InRange(rig.Starts[second] - stopped, TimeSpan.Zero, ServicePolicy.HandshakeTimeout + TimeSpan.FromSeconds(10));
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.Contains(rig.Log, l => l == "Riprovo anche il collegamento via HTTPS (sono passati 2 minuti e WireGuard in UDP non risponde).");
    }

    [Fact]
    public void Automatico_RelaySempreRifiutato_UnTentativoOgniDueMinuti()
    {
        // un proxy che lo rifiuta sempre: un tentativo via HTTPS ogni 2 minuti circa, non di più
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { RelayMissing = HttpStatusCode.BadRequest };
        rig.Run(20 * 60);
        Assert.InRange(rig.Bridges.Count, 8, 11);
        Assert.All(rig.Bridges, b => Assert.True(b.Disposed));
    }

    [Fact]
    public void Automatico_RelayRifiutato_UdpCheRisponde_NonSiSpegne()
    {
        // dopo i 2 minuti il relay torna nel giro, ma un tunnel in UDP che funziona non si spegne per provarlo
        var rig = new Rig(ConfWithLan(), Elsewhere) { RelayMissing = HttpStatusCode.NotFound, AnswersOn = h => h == Lan };
        rig.Run(600);
        Assert.Equal([Public, Bridge, Lan], rig.Hosts);
        Assert.Single(rig.Log, l => l == "Riprovo anche il collegamento via HTTPS (sono passati 2 minuti).");
        Assert.False(rig.Sup.LastStatus!.ViaHttps);
    }

    [Fact]
    public void RelayInUso_LaReteCambiaPerSeiSecondi_SiRicominciaDallUdp()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge };
        rig.Run(60);
        Assert.Equal([Public, Bridge], rig.Hosts);
        rig.Local = OtherNetwork;                  // un'altra rete (che magari lascia passare l'UDP)
        rig.Run(4);
        Assert.Equal(2, rig.Hosts.Count);          // non ancora: deve restare diversa per 6 s
        rig.Run(6);
        Assert.Equal([Public, Bridge, Public], rig.Hosts);
        Assert.True(rig.Bridges[0].Disposed);
        Assert.Contains(rig.Log, l => l.Contains("rete è cambiata"));
    }

    [Fact]
    public void RelayInUso_ReteCheSparisceUnAttimo_NonRicomincia()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge };
        rig.Run(60);
        rig.Local = [];                            // Wi-Fi giù: si aspetta
        rig.Run(30);
        rig.Local = OtherNetwork;                  // un indirizzo diverso per un solo giro
        rig.Run(2);
        rig.Local = Elsewhere;
        rig.Run(60);
        Assert.Equal([Public, Bridge], rig.Hosts);
    }

    [Fact]
    public void RelayConosciuto_SenzaRispostaPerCinqueMinuti_SiSceglieDiNuovoDallInizio()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge };
        rig.Run(60);
        rig.AnswersOn = _ => false;
        rig.Run((int)ServicePolicy.HandshakeTimeout.TotalSeconds + 10);
        Assert.Equal([Public, Bridge, Public], rig.Hosts.Take(3));
        Assert.Contains(rig.Log, l => l.Contains("non risponde"));
    }

    [Fact]
    public void SempreViaHttps_SubitoIlRelay_ENonPassaAllUdp()
    {
        var rig = new Rig(ConfWithLan(), OnLan) { Settings = new ClientSettings { SempreViaHttps = true } };
        rig.Run(110);
        Assert.Equal([Bridge], rig.Hosts);
        Assert.Contains(rig.Log, l => l.Contains("sempre via HTTPS"));
        rig.AnswersOn = h => h == Bridge;
        rig.Run(60);
        Assert.All(rig.Hosts, h => Assert.Equal(Bridge, h));
        int before = rig.Hosts.Count;
        rig.Local = OtherNetwork;                  // la rete cambia: si riaccende, sempre col relay
        rig.Run(10);
        Assert.Equal(before + 1, rig.Hosts.Count);
        Assert.All(rig.Hosts, h => Assert.Equal(Bridge, h));
        rig.Run(60);
        Assert.Equal(before + 1, rig.Hosts.Count);
    }

    [Fact]
    public void UdpConosciuto_LaReteCambiaPerSeiSecondi_SiRicominciaDalPrimoModo_ESeBloccaWireGuardInVentiSecondiIlRelay()
    {
        // il portatile arriva dal 5G sul Wi-Fi aziendale che blocca WireGuard: senza riaccendere si aspetterebbero 5 minuti
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { AnswersOn = h => h == Public };
        rig.Run(60);
        Assert.Equal([Public], rig.Hosts);
        rig.Local = OtherNetwork;
        rig.AnswersOn = h => h == Bridge;
        rig.Run(4);
        Assert.Single(rig.Hosts);                  // non ancora: deve restare diversa per 6 s
        rig.Run(6);
        Assert.Equal([Public, Public], rig.Hosts); // di nuovo dal primo modo, anche se era lo stesso UDP
        Assert.Single(rig.Log, l => l.Contains("rete è cambiata"));
        rig.Run(30);
        Assert.Equal([Public, Public, Bridge], rig.Hosts);
        Assert.InRange(rig.Starts[2] - rig.Starts[1], VpnEndpointChoice.SwitchTimeout, VpnEndpointChoice.SwitchTimeout + TimeSpan.FromSeconds(6));
    }

    [Fact]
    public void UdpInUso_WiFiCheCadeETornaConGliStessiIndirizzi_NonRiaccende()
    {
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { AnswersOn = h => h == Public };
        rig.Run(30);
        rig.Local = [];                            // indirizzi spariti: si aspetta che tornino
        rig.Run(40);
        rig.Local = OtherNetwork;                  // un indirizzo diverso per un solo giro
        rig.Run(2);
        rig.Local = Elsewhere;                     // di nuovo gli stessi
        rig.Run(60);
        Assert.Equal([Public], rig.Hosts);
    }

    [Fact]
    public void LaReteCambiaEsceAncheDallaReteDelServer_UnaSolaRiaccensione()
    {
        var rig = new Rig(ConfWithLan(), OnLan) { AnswersOn = _ => true };
        rig.Run(30);
        Assert.Equal([Lan], rig.Hosts);
        rig.Local = Elsewhere;                     // cambiano gli indirizzi e insieme si esce dalla rete del server
        rig.Run(20);
        Assert.Equal([Lan, Public], rig.Hosts);
        Assert.Single(rig.Log, l => l.Contains("rete è cambiata"));
        Assert.Contains(rig.Log, l => l.Contains("fuori la rete del server"));
    }

    [Fact]
    public void SempreViaHttps_RelayAssente_DopoUnCambioDiReteSiRiaccendeDavveroColRelay()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Settings = new ClientSettings { SempreViaHttps = true }, RelayMissing = HttpStatusCode.NotFound, AnswersOn = _ => true,
        };
        rig.Run(30);
        Assert.Equal([Bridge, Public], rig.Hosts); // relay assente: automatico, l'UDP funziona
        rig.RelayMissing = null;                   // sull'altra rete il relay passa
        rig.Local = OtherNetwork;
        rig.Run(20);
        Assert.Equal([Bridge, Public, Bridge], rig.Hosts);
        Assert.False(rig.Bridges[^1].Disposed);
        rig.Run(60);
        Assert.Equal(3, rig.Hosts.Count);          // una sola riaccensione
    }

    [Fact]
    public void ServerSenzaRelay_SiConfrontaConGliIndirizziDellAccensione()
    {
        // la rete è cambiata fra l'accensione e la risposta 404: quella risposta era dell'altra rete, il relay si riprova
        var rig = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { SempreViaHttps = true } };
        rig.Run(2);
        rig.Local = OtherNetwork;
        rig.Bridges[0].RelayMissingStatus = HttpStatusCode.NotFound;
        rig.Run(4);
        Assert.Contains(rig.Log, l => l.Contains("Riprovo anche il collegamento via HTTPS (la rete è cambiata)"));
        Assert.Equal(2, rig.Bridges.Count);
    }

    [Fact]
    public void SempreViaHttps_CambiataColTunnelAcceso_LoRiaccende()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = _ => true };
        rig.Run(10);
        Assert.Equal([Public], rig.Hosts);
        rig.Settings = new ClientSettings { SempreViaHttps = true };
        rig.Run(4);
        Assert.Equal([Public, Bridge], rig.Hosts);
        rig.Settings = new ClientSettings();
        rig.Run(4);
        Assert.Equal([Public, Bridge, Public], rig.Hosts); // di nuovo automatico: prima l'UDP
        Assert.True(rig.Bridges[0].Disposed);
        rig.Run(60);
        Assert.Equal(3, rig.Hosts.Count);
    }

    [Fact]
    public void SempreViaHttps_ServerSenzaRelay_TornaAutomatico()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { SempreViaHttps = true }, RelayMissing = HttpStatusCode.NotFound, AnswersOn = h => h != Bridge };
        rig.Run(60);
        Assert.Equal([Bridge, Public], rig.Hosts);
        Assert.Single(rig.Log, l => l == VpnRelay.MissingOnServerLog(HttpStatusCode.NotFound));
    }

    [Fact]
    public void UscitaDaCasa_ColRelay_IlServerDelRelayEsceDalleRotte()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true },
            AnswersOn = h => h == Bridge,
        };
        rig.Run(2);
        var routes = rig.Adapters[0].Routes;
        Assert.Contains("0.0.0.0/1", routes);
        Assert.DoesNotContain("128.0.0.0/1", routes);
        Assert.Contains("198.51.100.6/32", routes);
        Assert.Equal(RelayIp, rig.Bridges[0].ServerIp);

        // in UDP il relay non conta: le due metà, meno l'endpoint (qui si risolve in 127.0.0.1, che non si toglie; con un
        // indirizzo vero vedi RiconfermaTests.UscitaDaCasa_InUdpEInLan_LIndirizzoDelServerRestaFuoriDalTunnel)
        var udp = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { UscitaDaCasa = true }, AnswersOn = _ => true };
        udp.Run(2);
        Assert.Contains("128.0.0.0/1", udp.Adapters[0].Routes);
    }

    [Fact]
    public void Regola1_IndirizzoDelProfilo_SiUsaEDaLuiSiRisolveIlNome()
    {
        var rig = new Rig(ConfWithLan("Relay = wss://relay.example.com:9443/relay\n"), Elsewhere) { Settings = new ClientSettings { SempreViaHttps = true } };
        rig.Run(2);
        Assert.Equal(new Uri("wss://relay.example.com:9443/relay"), rig.Bridges[0].Address);
        Assert.Equal(["relay.example.com"], rig.Resolved);
    }

    [Fact]
    public void RelayNonValidoNelProfilo_TunnelAccesoLoStesso_UnAvvisoUnaVolta_EValeLaRegola3()
    {
        var rig = new Rig(ConfWithLan("Relay = https://sbagliato.example.com/relay\n"), Elsewhere);
        rig.Run(110);                              // pubblico, relay, LAN, di nuovo pubblico…
        Assert.Equal([Public, Bridge, Lan, Public], rig.Hosts.Take(4));
        Assert.Equal(new Uri("wss://203.0.113.5:8443/v1/vpn/relay"), rig.Bridges[0].Address);
        Assert.Single(rig.Log, l => l.Contains("Relay") && l.Contains("ignoro"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NomeDelRelayCheNonSiRisolve_SiProvaColNome_ELAccensioneNonFallisce(bool lookupThrows)
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Route = _ => lookupThrows ? throw new InvalidOperationException("guasto di prova") : VpnRelayRoute.Unknown,
            AnswersOn = h => h == Bridge,
        };
        rig.Run(26);                               // pubblico: nessuna risposta; il relay parte anche senza indirizzo
        Assert.Equal([Public, Bridge], rig.Hosts);
        Assert.Null(rig.Bridges[0].ServerIp);      // il ponte va al nome
        Assert.DoesNotContain(rig.Log, l => l.Contains("Accensione non riuscita"));
    }

    [Fact]
    public void ConUnProxy_IlPonteVaAlProxy_EConLUscitaDaCasaEsceDalleRotteIlProxy()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Route = _ => new VpnRelayRoute(null, new Uri("http://proxy.azienda.example:3128"), IPAddress.Parse("192.0.2.10")),
            Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true },
            AnswersOn = h => h == Bridge,
        };
        rig.Run(2);
        Assert.Null(rig.Bridges[0].ServerIp);      // il nome del server lo risolve il proxy
        var routes = rig.Adapters[0].Routes;
        Assert.Contains("0.0.0.0/1", routes);      // l'uscita è accesa…
        Assert.DoesNotContain("128.0.0.0/1", routes);
        Assert.Contains("192.0.2.11/32", routes);  // …ma il proxy (192.0.2.10) resta fuori dal tunnel
        Assert.Contains(rig.Log, l => l.Contains("proxy.azienda.example:3128"));
    }

    [Fact]
    public void UscitaDaCasa_SenzaIndirizzoDaTenereFuori_AccendeSenzaUscita_ENonSpegneIlTunnelOgniCinqueMinuti()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Route = _ => VpnRelayRoute.Unknown,    // server solo IPv6, DNS oltre 3 s, proxy senza nome risolvibile…
            Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true },
            AnswersOn = h => h == Bridge,
        };
        rig.Run(2);
        Assert.Equal([Bridge], rig.Hosts);
        Assert.DoesNotContain("0.0.0.0/1", rig.Adapters[0].Routes); // senza uscita: la connessione del relay non entra nel tunnel
        Assert.Single(rig.Log, l => l.Contains("Uscita da casa sospesa: col collegamento via HTTPS non trovo l'indirizzo del server da tenere fuori dal tunnel"));
        Assert.Equal(VpnExitState.NonDisponibile, rig.Sup.ExitState(rig.Settings));
        for (int i = 0; i < 3; i++)
        {
            // le ricerche partono con Task.Run: con la macchina carica (tutta la suite insieme) la precedente può non essere
            // ancora finita quando il ciclo finto arriva ai 5 minuti dopo; si aspetta (tempo vero) che finisca
            rig.WaitRouteSearch();
            rig.Run((int)ClientSupervisor.ExitPause.TotalSeconds);
        }
        Assert.Single(rig.Hosts);                  // il tunnel che funziona resta acceso: la ricerca si rifà in sottofondo
        Assert.Single(rig.Log, l => l.Contains("Uscita da casa sospesa"));
        Assert.InRange(rig.Resolved.Count, 3, 4);  // all'accensione e poi ogni 5 minuti
        Assert.Equal(VpnExitState.NonDisponibile, rig.Sup.ExitState(rig.Settings));
        rig.WaitRouteSearch();

        rig.Route = _ => new VpnRelayRoute(RelayIp); // il nome ora si risolve; la rete cambia: accensione vera
        rig.Local = OtherNetwork;
        rig.Run(10);
        Assert.Equal([Bridge, Bridge], rig.Hosts);
        Assert.Contains("0.0.0.0/1", rig.Adapters[^1].Routes);
        Assert.Contains("198.51.100.6/32", rig.Adapters[^1].Routes);
    }

    [Fact]
    public void UscitaTrattenuta_IndirizzoTrovatoInSottofondo_SiRiaccendeConLUscita()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Route = _ => VpnRelayRoute.Unknown,
            Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true },
            AnswersOn = h => h == Bridge,
        };
        rig.Run(2);
        rig.Route = _ => new VpnRelayRoute(RelayIp); // per esempio il DNS ora risponde
        rig.Run((int)ClientSupervisor.ExitPause.TotalSeconds - 10);
        Assert.Single(rig.Resolved);               // prima dei 5 minuti non si cerca
        rig.Run(12);
        rig.WaitRouteSearch();
        rig.Run(4);                                // un passo vede il risultato e spegne, quello dopo riaccende
        Assert.Equal([Bridge, Bridge], rig.Hosts);
        Assert.Contains("0.0.0.0/1", rig.Adapters[^1].Routes);
        Assert.Contains("198.51.100.6/32", rig.Adapters[^1].Routes);
        Assert.Equal(2, rig.Resolved.Count);       // l'accensione usa l'indirizzo appena trovato, senza cercarlo di nuovo
        Assert.Contains(rig.Log, l => l.Contains("Uscita da casa: trovato l'indirizzo"));
        Assert.NotEqual(VpnExitState.NonDisponibile, rig.Sup.ExitState(rig.Settings));
    }

    [Fact]
    public void UscitaTrattenuta_RicercaInSottofondoCheNonRisponde_NonBloccaIlCiclo_ENonSpegneIlTunnel()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Route = _ => VpnRelayRoute.Unknown,
            Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true },
            AnswersOn = h => h == Bridge,
        };
        rig.Run(2);
        rig.RouteAsync = (_, _) => new TaskCompletionSource<VpnRelayRoute>().Task; // non risponde mai
        var clock = System.Diagnostics.Stopwatch.StartNew();
        rig.Run(4 * (int)ClientSupervisor.ExitPause.TotalSeconds);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"Il ciclo si è fermato: {clock.Elapsed}.");
        Assert.Single(rig.Hosts);
        // Tentativi abbandonati e rifatti. Le ricerche partono con Task.Run: su una macchina lenta (GitHub Actions) le ultime
        // possono non essere ancora partite quando il ciclo finto è già finito, quindi si aspetta (tempo vero) che partano.
        Assert.True(SpinWait.SpinUntil(() => { lock (rig.Resolved) return rig.Resolved.Count >= 3; }, 5000),
            $"Ricerche partite: {rig.Resolved.Count}.");
    }

    [Fact]
    public void LaReteCambiaDiNuovoPrimaDeiSeiSecondi_IlTempoRiparte()
    {
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { AnswersOn = _ => true };
        rig.Run(30);
        rig.Local = OtherNetwork;
        rig.Run(4);
        rig.Local = [IPAddress.Parse("172.20.9.9")]; // cambia ancora: la nuova rete deve restare uguale per 6 s
        rig.Run(6);                                // a 6 s dal primo cambio non si spegne (e non si riaccende al passo dopo)
        Assert.Single(rig.Hosts);
        rig.Run(4);                                // 6 s dopo l'ultimo cambio si spegne, al passo dopo si riaccende
        Assert.Equal(2, rig.Hosts.Count);
    }

    [Fact]
    public void IndirizziCheCambianoDiContinuo_AlPiuUnaRiaccensioneAlMinuto()
    {
        // DHCP instabile, hotspot, un altro VPN con gateway che si riconnette: senza freno il tunnel non arriverebbe mai all'handshake
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { AnswersOn = _ => true };
        rig.Run(30);
        for (int i = 1; i <= 30; i++)
        {
            rig.Local = [IPAddress.Parse($"10.0.{i}.8")]; // ogni 8 s un altro indirizzo, stabile 8 s
            rig.Run(8);
        }
        var restarts = rig.Starts.Skip(1).ToList();
        Assert.InRange(restarts.Count, 2, 5);      // 240 s: al più una al minuto
        for (int i = 1; i < restarts.Count; i++)
            Assert.True(restarts[i] - restarts[i - 1] >= ClientSupervisor.NetworkRestartMinInterval);
    }

    [Fact]
    public void IndirizzoOGatewayInComune_NonContaComeCambioDiRete_NienteInComuneSi()
    {
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { AnswersOn = _ => true, Gateways = [IPAddress.Parse("10.0.5.1")] };
        rig.Run(30);
        rig.Gateways = [IPAddress.Parse("10.0.5.254")]; // lo stesso indirizzo per il PC, un altro gateway
        rig.Run(20);
        rig.Local = [IPAddress.Parse("10.0.5.77")];     // un indirizzo nuovo dallo stesso router
        rig.Gateways = [IPAddress.Parse("10.0.5.1")];
        rig.Run(20);
        Assert.Single(rig.Hosts);
        rig.Local = OtherNetwork;                       // niente in comune con la rete dell'accensione
        rig.Gateways = [IPAddress.Parse("172.16.4.1")];
        rig.Run(10);
        Assert.Equal(2, rig.Hosts.Count);
        Assert.Single(rig.Log, l => l.Contains("rete è cambiata"));
    }

    [Fact]
    public void UnaSchedaInPiuOInMeno_NonRiaccende()
    {
        // cavo e Wi-Fi insieme col Wi-Fi che va e viene, dock, hotspot USB: resta qualcosa in comune con la rete
        // dell'accensione e WireGuard cambia strada da solo
        IPAddress cable = IPAddress.Parse("10.0.5.8"), cableGw = IPAddress.Parse("10.0.5.1");
        IPAddress wifi = IPAddress.Parse("172.16.4.20"), wifiGw = IPAddress.Parse("172.16.4.1");
        var rig = new Rig(ConfWithLan(), [cable]) { AnswersOn = _ => true, Gateways = [cableGw] };
        rig.Run(30);
        for (int i = 0; i < 10; i++)
        {
            rig.Local = [cable, wifi];
            rig.Gateways = [cableGw, wifiGw];
            rig.Run(30);
            rig.Local = [cable];
            rig.Gateways = [cableGw];
            rig.Run(30);
        }
        Assert.Equal([Public], rig.Hosts);
        Assert.DoesNotContain(rig.Log, l => l.Contains("rete è cambiata"));
    }

    [Fact]
    public void SchedaInPiuNellaReteDelServer_RiaccendeConLEndpointLan()
    {
        // qualcosa in comune resta (il cavo), ma il PC ora è anche nella rete del server: come la 2.3.0, endpoint LAN
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = _ => true };
        rig.Run(30);
        rig.Local = [Elsewhere[0], OnLan[0]];
        rig.Run(10);
        Assert.Equal([Public, Lan], rig.Hosts);
        Assert.Single(rig.Log, l => l.Contains("rete è cambiata (dentro la rete del server)"));
    }

    [Fact]
    public void LetturaDelleSchedeCheSiRompe_NonContaComeCambioDiRete()
    {
        var rig = new Rig(VpnClientProfileTests.Conf(), Elsewhere) { AnswersOn = _ => true, Gateways = [IPAddress.Parse("10.0.5.1")] };
        rig.Run(30);
        rig.NetworkBroken = true;                  // il sistema non risponde: vale l'ultima rete letta
        rig.Run(30);
        rig.NetworkBroken = false;
        rig.Run(30);
        Assert.Single(rig.Hosts);
        Assert.DoesNotContain(rig.Log, l => l.Contains("rete è cambiata"));
    }

    [Fact]
    public void UscitaDaCasa_SospesaPerLIndirizzo_SiRiprovaTogliendoERimettendoLaSpunta()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            Route = _ => VpnRelayRoute.Unknown,
            Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true },
            AnswersOn = h => h == Bridge,
        };
        rig.Run(10);
        rig.Settings = new ClientSettings { SempreViaHttps = true };
        rig.Run(4);
        Assert.Single(rig.Hosts);                  // già senza uscita: niente da riaccendere
        rig.Route = _ => new VpnRelayRoute(RelayIp);
        rig.Settings = new ClientSettings { SempreViaHttps = true, UscitaDaCasa = true };
        rig.Run(4);
        Assert.Equal([Bridge, Bridge], rig.Hosts);
        Assert.Contains("0.0.0.0/1", rig.Adapters[^1].Routes);
    }

    [Fact]
    public void RicercaDelRelayLenta_IlCicloSiFermaAlPiuTreSecondi_EIlPonteVaAlNome()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            RouteAsync = (_, _) => new TaskCompletionSource<VpnRelayRoute>().Task, // non risponde mai
            Settings = new ClientSettings { SempreViaHttps = true },
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        rig.Run(2);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(6));
        Assert.Equal([Bridge], rig.Hosts);
        Assert.Null(rig.Bridges[0].ServerIp);
    }

    [Fact]
    public void ColVecchioRiconnettiSpento_IlGiroDeiModiArrivaLoStessoAlRelay()
    {
        // al lavoro con l'UDP bloccato: fino alla 2.10.1, con «Riconnetti da solo» spento, il tunnel restava sul primo modo
        // per sempre. Dalla 2.10.2 il valore vecchio nelle impostazioni si ignora (senza errori)
        var rig = new Rig(ConfWithLan(), Elsewhere)
        {
            AnswersOn = h => h == Bridge,
            Settings = ClientSettings.Load("impostazioni.json", _ => "{ \"RiconnettiDaSolo\": false }"),
        };
        rig.Run(120);
        Assert.Equal([Public, Bridge], rig.Hosts);
        Assert.Single(rig.Bridges);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.NotNull(rig.Sup.LastStatus.LastHandshakeUtc);
    }

    private const string NotAcceptedLine = "Il server risponde via HTTPS ma non accetta il collegamento di questo PC: forse il PC è stato "
                                           + "tolto dalla rete. Lo rimette la riconferma dell'icona, con l'account; intanto continuo a riprovare.";

    [Fact]
    public void RelayCollegatoSenzaHandshake_IlServerNonAccettaIlPc_UnaRigaSolaENelloStato()
    {
        // il PC tolto dal server: il relay arriva al server (HTTPS), ma WireGuard non risponde a una chiave che non conosce più
        var rig = new Rig(ConfWithLan(), Elsewhere);
        rig.Run(600);
        Assert.Contains(Bridge, rig.Hosts);
        Assert.True(rig.Hosts.Count(h => h == Bridge) >= 2); // il giro dei modi continua
        Assert.Single(rig.Log, l => l == NotAcceptedLine);
        Assert.True(rig.Sup.LastStatus!.NotAccepted);
        Assert.Contains("nonaccettato=1", rig.Sup.LastStatus.Format());
        Assert.True(VpnStatus.Parse(rig.Sup.LastStatus.Format())!.NotAccepted);

        rig.AnswersOn = h => h == Bridge;                    // la riconferma lo rimette: il server risponde di nuovo
        rig.Run(300);
        Assert.NotNull(rig.Sup.LastStatus!.LastHandshakeUtc);
        Assert.False(rig.Sup.LastStatus.NotAccepted);
        Assert.DoesNotContain("nonaccettato", rig.Sup.LastStatus.Format());
    }

    [Fact]
    public void RelayCheNonSiCollega_NonVuolDireServerCheNonAccetta()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { RelayMissing = HttpStatusCode.NotFound };
        rig.Run(600);
        Assert.DoesNotContain(rig.Log, l => l == NotAcceptedLine);
        Assert.False(rig.Sup.LastStatus?.NotAccepted ?? false);
    }

    [Fact]
    public void Spegnimento_ChiudeIlPonte()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { SempreViaHttps = true } };
        rig.Run(2);
        rig.Sup.Shutdown();
        Assert.True(rig.Bridges[0].Disposed);
        Assert.False(rig.Sup.Connected);
    }

    [Fact]
    public void RelayConosciuto_UscitaAccesaDopo_SiRiaccendeAncoraViaHttps()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge };
        rig.Run(40);
        rig.Settings = new ClientSettings { UscitaDaCasa = true };
        rig.Run(4);
        Assert.Equal([Public, Bridge, Bridge], rig.Hosts);
        Assert.DoesNotContain("128.0.0.0/1", rig.Adapters[^1].Routes);
    }

    [Fact]
    public void UscitaDaCasa_ServerIrraggiungibile_ColGiroDeiModi_SiSospendeDopoQuarantacinqueSecondi()
    {
        // col relay nel giro ogni tentativo dura al più 30 s: i 45 s si contano dall'accensione dell'uscita, non da ogni
        // tentativo, se no il PC resterebbe senza Internet per sempre
        var rig = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { UscitaDaCasa = true } };
        rig.Run(70);
        Assert.Single(rig.Log, l => l.Contains("Uscita da casa: il server non risponde"));
        Assert.Contains("0.0.0.0/1", rig.Adapters[0].Routes);
        int free = rig.Adapters.FindIndex(a => !a.Routes.Contains("0.0.0.0/1"));
        Assert.True(free > 0, "L'uscita non si è sospesa.");
        Assert.InRange(rig.Starts[free] - T0, ClientSupervisor.ExitHandshakeTimeout, ClientSupervisor.ExitHandshakeTimeout + TimeSpan.FromSeconds(6));
        Assert.All(rig.Adapters.Skip(free), a => Assert.DoesNotContain("0.0.0.0/1", a.Routes));
        Assert.Equal(VpnExitState.InVerifica, rig.Sup.ExitState(rig.Settings));
    }

    [Fact]
    public void UscitaDaCasa_DopoUnHandshake_IQuarantacinqueSecondiRipartonoDallaRiaccensione()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { UscitaDaCasa = true }, AnswersOn = h => h == Bridge };
        rig.Run(60);
        Assert.Equal([Public, Bridge], rig.Hosts);
        Assert.Equal(VpnExitState.Attiva, rig.Sup.ExitState(rig.Settings));
        rig.AnswersOn = _ => false;                // il server si spegne: dopo 5 minuti senza handshake si riaccende
        rig.Run((int)ServicePolicy.HandshakeTimeout.TotalSeconds + 10);
        Assert.Equal(3, rig.Hosts.Count);
        Assert.Contains("0.0.0.0/1", rig.Adapters[2].Routes); // con l'uscita: non si sospende subito
        rig.Run(60);
        int free = rig.Adapters.FindIndex(a => !a.Routes.Contains("0.0.0.0/1"));
        Assert.True(free > 2, "L'uscita non si è sospesa.");
        Assert.InRange(rig.Starts[free] - rig.Starts[2], ClientSupervisor.ExitHandshakeTimeout, ClientSupervisor.ExitHandshakeTimeout + TimeSpan.FromSeconds(6));
    }

    [Fact]
    public void RelayDiventatoConosciuto_DopoQuindiciMinutiUnaSolaRiprovaDallUdp()
    {
        // il server è tornato proprio durante il tentativo relay: il relay è «conosciuto» per caso
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge };
        rig.Run(40);
        Assert.Equal([Public, Bridge], rig.Hosts);
        rig.Run(14 * 60);
        Assert.Equal(2, rig.Hosts.Count);          // prima dei 15 minuti si resta sul relay
        rig.Run(2 * 60);
        Assert.Equal([Public, Bridge, Public, Bridge], rig.Hosts); // la riprova: l'UDP ancora non risponde, di nuovo il relay
        Assert.InRange(rig.Starts[2] - rig.Starts[1], ClientSupervisor.RelayUdpRetryAfter, ClientSupervisor.RelayUdpRetryAfter + TimeSpan.FromSeconds(6));
        Assert.Single(rig.Log, l => l.Contains("riprovo una volta WireGuard in UDP"));
        rig.Run(60 * 60);
        Assert.Equal(4, rig.Hosts.Count);          // una sola riprova
        rig.Local = OtherNetwork;                  // al prossimo cambio di rete torna possibile
        rig.Run(60);
        Assert.Equal([Public, Bridge, Public, Bridge, Public, Bridge], rig.Hosts);
        rig.Run(16 * 60);
        Assert.Equal(8, rig.Hosts.Count);
        Assert.Equal(2, rig.Log.Count(l => l.Contains("riprovo una volta WireGuard in UDP")));
    }

    [Fact]
    public void RelayConosciutoPerCaso_LaRiprovaTrovaLUdp_ESiResta()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { AnswersOn = h => h == Bridge };
        rig.Run(40);
        rig.AnswersOn = _ => true;                 // il server risponde di nuovo anche in UDP
        rig.Run(16 * 60);
        Assert.Equal([Public, Bridge, Public], rig.Hosts);
        Assert.False(rig.Sup.LastStatus!.ViaHttps);
        Assert.True(rig.Bridges[0].Disposed);
        rig.Run(60 * 60);
        Assert.Equal(3, rig.Hosts.Count);
    }

    [Fact]
    public void SempreViaHttps_NessunaRiprovaDallUdp()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere) { Settings = new ClientSettings { SempreViaHttps = true }, AnswersOn = h => h == Bridge };
        rig.Run(60 * 60);
        Assert.Equal([Bridge], rig.Hosts);
        Assert.DoesNotContain(rig.Log, l => l.Contains("riprovo una volta WireGuard in UDP"));
    }

    [Fact]
    public void ServerIrraggiungibile_DopoUnGiroCompletoAspettaDueMinutiPrimaDelGiroDopo()
    {
        // server spento o Internet assente: senza pausa l'adattatore si ricreerebbe ogni 20-30 s per sempre
        var rig = new Rig(ConfWithLan(), Elsewhere);
        rig.Run(15 * 60);
        Assert.Equal([Public, Bridge, Lan, Public, Bridge, Lan, Public], rig.Hosts.Take(7));
        Assert.InRange(rig.Lasted(2), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(26)); // il primo giro è quello di sempre
        var pause = VpnEndpointChoice.SwitchTimeout + ClientSupervisor.FullCyclePause;
        Assert.InRange(rig.Lasted(3), pause, pause + TimeSpan.FromSeconds(6)); // poi il primo modo resta 2 minuti in più
        Assert.InRange(rig.Lasted(4), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(36));
        Assert.InRange(rig.Lasted(6), pause, pause + TimeSpan.FromSeconds(6));
        Assert.InRange(rig.Hosts.Count, 13, 17);   // senza pausa sarebbero più di 30
        Assert.InRange(rig.Log.Count(l => l.Contains("aspetto 2 minuti")), 3, 6);
    }

    [Fact]
    public void ServerCheTornaDuranteLaPausa_SiCollegaSubito()
    {
        var rig = new Rig(ConfWithLan(), Elsewhere);
        rig.Run(100);                              // un giro completo, poi il primo modo in pausa
        Assert.Equal([Public, Bridge, Lan, Public], rig.Hosts);
        rig.AnswersOn = h => h == Public;
        rig.Run(4);
        rig.Run(10 * 60);
        Assert.Equal(4, rig.Hosts.Count);          // conosciuto: si resta lì
        Assert.False(rig.Sup.LastStatus!.ViaHttps);
        rig.AnswersOn = _ => false;                // più avanti il server si spegne di nuovo: il primo giro è di nuovo veloce
        rig.Run((int)ServicePolicy.HandshakeTimeout.TotalSeconds + 80);
        Assert.Equal([Public, Bridge, Lan, Public, Public, Bridge, Lan], rig.Hosts.Take(7));
        Assert.InRange(rig.Lasted(4), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(26));
    }
}

/// <summary>Lo stato «via HTTPS»: file di stato, testi per l'utente, impostazione.</summary>
public sealed class ViaHttpsStatoTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FileDiStato_ViaHttpsSiScriveESiRilegge_EIFileVecchiRestanoLeggibili()
    {
        var st = new VpnStatus(T0, 1, 2, T0) { StartedUtc = T0.AddMinutes(-1), ViaHttps = true };
        Assert.Contains("viahttps=1", st.Format());
        Assert.True(VpnStatus.Parse(st.Format())!.ViaHttps);
        Assert.DoesNotContain("viahttps", (st with { ViaHttps = false }).Format());
        Assert.False(VpnStatus.Parse("handshake=0\ntx=1\nrx=2\naggiornato=" + T0.ToFileTimeUtc())!.ViaHttps);
    }

    [Fact]
    public void TestoMostrato_AggiungeViaHttps_SoloColRelayInUso()
    {
        var relay = new VpnStatus(T0, 1, 2, T0) { ViaHttps = true };
        var udp = new VpnStatus(T0, 1, 2, T0);
        Assert.Equal("Connesso via HTTPS", ClientStatusText.Shown("Connesso", relay));
        Assert.Equal("Connessione via HTTPS in corso…", ClientStatusText.Shown("Connessione in corso…", relay));
        Assert.Equal("Connesso", ClientStatusText.Shown("Connesso", udp));
        Assert.Equal("Connesso", ClientStatusText.Shown("Connesso", null));
        Assert.Equal("Non connesso", ClientStatusText.Shown("Non connesso", relay));
        // la faccia del marshmallow segue il testo di base
        Assert.Equal(MarshmallowMood.Felice, MarshmallowIcon.MoodFor(ClientStatusText.Describe(TunnelState.Acceso, relay, T0.AddSeconds(30))));
    }

    [Fact]
    public void Impostazione_AutomaticoDiPartenza_SempreViaHttpsSiSalva()
    {
        Assert.False(new ClientSettings().SempreViaHttps);
        var path = Path.Combine(Path.GetTempPath(), "mvpn-imp-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new ClientSettings { SempreViaHttps = true }.Save(path);
            Assert.True(ClientSettings.Load(path).SempreViaHttps);
            File.WriteAllText(path, "{\"AvviaConWindows\":true}"); // impostazioni di una versione vecchia
            Assert.False(ClientSettings.Load(path).SempreViaHttps);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
