using System.Net;
using System.Text.Json;
using MarshmelloVpn.Core;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Collegamento di riserva via HTTPS (docs/superpowers/specs/2026-12-09-vpn-via-https-design.md nel repository di
/// RdpManager): la chiave <c>Relay</c> del profilo, le tre regole per l'indirizzo, i tempi e l'ordine dei tentativi.
/// </summary>
public sealed class ViaHttpsIndirizzoTests
{
    private static string ConfConRelay(string relay) => VpnClientProfileTests.Conf($"Relay = {relay}\nAllowedIPs = 10.66.0.0/24\n");

    [Fact]
    public void Profilo_ChiaveRelay_SiLeggeSiControllaESiRiscrive()
    {
        var r = ClientProfile.Check(ConfConRelay("wss://relay.example.com:9443/v1/vpn/relay"));
        Assert.True(r.Ok, r.ErrorText);
        Assert.Equal("wss://relay.example.com:9443/v1/vpn/relay", r.Config!.Relay);
        Assert.Contains("Relay = wss://relay.example.com:9443/v1/vpn/relay", r.Config.ToConf());
        Assert.Equal("wss://relay.example.com:9443/v1/vpn/relay", WireGuardConfig.Parse(r.Config.ToConf()).Relay);

        var senza = ClientProfile.Check(VpnClientProfileTests.Conf());
        Assert.True(senza.Ok, senza.ErrorText);
        Assert.Equal("", senza.Config!.Relay);
        Assert.DoesNotContain("Relay", senza.Config.ToConf()); // i profili di oggi restano uguali
    }

    [Theory]
    [InlineData("https://relay.example.com/v1/vpn/relay")]
    [InlineData("relay.example.com:8443")]
    [InlineData("wss://")]
    public void Profilo_RelayNonValido_NonLoRendeInvalido_SiIgnoraEValeLaRegola3(string relay)
    {
        var r = ClientProfile.Check(ConfConRelay(relay));
        Assert.True(r.Ok, r.ErrorText);            // il tunnel deve partire lo stesso, almeno in UDP
        Assert.Empty(r.Config!.Validate());
        Assert.Equal(new Uri("wss://203.0.113.5:8443/v1/vpn/relay"), VpnRelay.AddressFor(r.Config));
    }

    [Fact]
    public void Regola1_LaChiaveDelProfiloVinceSulResto()
    {
        var cfg = ClientProfile.Check(ConfConRelay("wss://altro.example.com:9443/relay")).Config!;
        Assert.Equal(new Uri("wss://altro.example.com:9443/relay"), VpnRelay.AddressFor(cfg));
    }

    [Theory]
    [InlineData("server.example.com:51820", "wss://server.example.com:8443/v1/vpn/relay")]
    [InlineData("203.0.113.5:51820", "wss://203.0.113.5:8443/v1/vpn/relay")]
    public void Regola3_DalNomeDellEndpointPubblico_SullaPorta8443(string endpoint, string expected)
    {
        var cfg = new WireGuardConfig { Endpoint = endpoint };
        Assert.Equal(new Uri(expected), VpnRelay.AddressFor(cfg));
        Assert.Equal(new Uri(expected), VpnRelay.FromEndpoint(endpoint));
        Assert.Null(VpnRelay.FromEndpoint("senza-porta"));
    }

    [Theory]
    [InlineData("https://server.example.com:8443/", "wss://server.example.com:8443/v1/vpn/relay")]
    [InlineData("https://server.example.com:8443/api/", "wss://server.example.com:8443/v1/vpn/relay")]
    [InlineData("https://sync.example.com/", "wss://sync.example.com/v1/vpn/relay")]
    [InlineData("https://sync.example.com:443/qualcosa/v1", "wss://sync.example.com/v1/vpn/relay")]
    [InlineData("http://192.168.1.117:8787/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("non un indirizzo", null)]
    public void Regola2_DallIndirizzoHttpsDelServer_PercorsoSostituito(string? serverUrl, string? expected)
        => Assert.Equal(expected is null ? null : new Uri(expected), VpnRelay.FromServerUrl(serverUrl));

    private static VpnGrant Grant() => VpnGrant.Parse(JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        name = "Ufficio", address = "10.66.0.5/32", serverPublicKey = RdpmConfigFileTests.ServerKey, endpoint = "vpn.example.com:51820",
        allowedIPs = "10.66.0.0/24", dns = "", persistentKeepalive = 25,
    })).RootElement);

    [Fact]
    public void Provisioning_ScriveRelayDallIndirizzoHttpsDelServer_ConHttpLoLasciaVuoto()
    {
        var profile = new VpnProfile();
        profile.GenerateKeys();
        VpnProvisioning.Apply(profile, Grant(), "https://server.example.com:8443/");
        Assert.Equal("wss://server.example.com:8443/v1/vpn/relay", profile.Relay);
        Assert.Contains("Relay = wss://server.example.com:8443/v1/vpn/relay", profile.ToConfig().ToConf());

        // server raggiunto in http (rete interna): niente chiave, il servizio usa la regola 3
        VpnProvisioning.Apply(profile, Grant(), "http://10.66.0.1:8787/");
        Assert.Equal("", profile.Relay);
        Assert.DoesNotContain("Relay", profile.ToConfig().ToConf());
    }

    [Fact]
    public void ProfiloSalvato_VecchioSenzaRelay_SiLeggeVuoto_ENuovoSiRilegge()
    {
        var path = Path.Combine(Path.GetTempPath(), "mvpn-relay-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"Address\":\"10.66.0.5/32\",\"Endpoint\":\"vpn.example.com:51820\"}");
            Assert.Equal("", VpnProfile.Load(path).Relay);
            new VpnProfile { Relay = "wss://server.example.com:8443/v1/vpn/relay" }.Save(path);
            Assert.Equal("wss://server.example.com:8443/v1/vpn/relay", VpnProfile.Load(path).Relay);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FileDiConfigurazione_ConUnAltroServer_TogliIlRelayDelServerDiPrima()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mvpn-relay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var profilePath = Path.Combine(dir, "vpn.json");
            var old = new VpnProfile
            {
                Address = "10.66.0.5/32", Endpoint = "vecchio.example.com:51820", ServerPublicKey = WireGuardKeys.Generate().PublicKey,
                Relay = "wss://vecchio.example.com:8443/v1/vpn/relay",
            };
            old.GenerateKeys();
            old.Save(profilePath);
            var file = Path.Combine(dir, "nuovo.rdpmconfig");
            File.WriteAllText(file, RdpmConfigFileTests.Sample());
            using var sync = new SyncService(Path.Combine(dir, "account.sync"), 1000);
            await ConfigFileImporter.ImportAsync(RdpmConfigFile.Load(file), sync, null,
                new ConfigImportOptions { ProfilePath = profilePath, DataFolder = Path.Combine(dir, "dati"), DeleteSource = false });
            var now = VpnProfile.Load(profilePath);
            Assert.Equal("vpn.example.com:51820", now.Endpoint);
            Assert.Equal("", now.Relay);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Riconnessione_Dopo1_2_5_PoiSempre15Secondi()
    {
        Assert.Equal([1, 2, 5, 15, 15, 15], Enumerable.Range(1, 6).Select(n => (int)VpnRelay.ReconnectDelay(n).TotalSeconds));
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(400, true)]
    [InlineData(426, true)]
    [InlineData(503, false)] // VPN spenta sul server: un tentativo fallito come gli altri
    [InlineData(429, false)] // troppe connessioni
    [InlineData(null, false)] // errore di rete o TLS
    public void ServerSenzaRelay_SiRiconosceDallaRisposta(int? status, bool missing)
        => Assert.Equal(missing, VpnRelay.IsMissingOnServer((HttpStatusCode?)status));

    [Theory]
    [InlineData(new byte[] { 1, 0, 0, 0 }, 148, true)]  // inizio dell'handshake
    [InlineData(new byte[] { 2, 0, 0, 0 }, 92, true)]   // risposta
    [InlineData(new byte[] { 3, 0, 0, 0 }, 64, true)]   // cookie
    [InlineData(new byte[] { 4, 0, 0, 0 }, 32, true)]   // dati (keepalive: 32 byte)
    [InlineData(new byte[] { 4, 0, 0, 0 }, 31, false)]  // troppo corto
    [InlineData(new byte[] { 0, 0, 0, 0 }, 64, false)]
    [InlineData(new byte[] { 5, 0, 0, 0 }, 64, false)]
    [InlineData(new byte[] { 4, 0, 1, 0 }, 64, false)]  // i tre byte riservati devono essere zero
    [InlineData(new byte[] { 4, 0, 0, 9 }, 64, false)]
    public void DatagrammaDiWireGuard_SiRiconosceDallIntestazione(byte[] head, int length, bool expected)
    {
        var datagram = new byte[length];
        head.CopyTo(datagram, 0);
        Assert.Equal(expected, VpnRelay.LooksLikeWireGuard(datagram));
    }

    [Fact]
    public void Tempi_UdpVentiSecondi_RelayTrenta()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), VpnEndpointChoice.AttemptTimeout(VpnPath.Pubblico));
        Assert.Equal(TimeSpan.FromSeconds(20), VpnEndpointChoice.AttemptTimeout(VpnPath.Lan));
        Assert.Equal(TimeSpan.FromSeconds(30), VpnEndpointChoice.AttemptTimeout(VpnPath.Relay));
        Assert.Equal("marshmellovpn-relay.1", VpnRelay.SubProtocol);
    }

    [Fact]
    public void OrdineDeiTentativi()
    {
        // fuori dalla rete del server: pubblico → relay → LAN
        Assert.Equal([VpnPath.Pubblico, VpnPath.Relay, VpnPath.Lan], VpnEndpointChoice.Order(onServerLan: false, hasLan: true, hasRelay: true, alwaysRelay: false));
        // dentro: LAN → pubblico → relay
        Assert.Equal([VpnPath.Lan, VpnPath.Pubblico, VpnPath.Relay], VpnEndpointChoice.Order(onServerLan: true, hasLan: true, hasRelay: true, alwaysRelay: false));
        Assert.Equal([VpnPath.Pubblico, VpnPath.Relay], VpnEndpointChoice.Order(onServerLan: false, hasLan: false, hasRelay: true, alwaysRelay: false));
        // senza relay: come prima
        Assert.Equal([VpnPath.Pubblico, VpnPath.Lan], VpnEndpointChoice.Order(onServerLan: false, hasLan: true, hasRelay: false, alwaysRelay: false));
        Assert.Equal([VpnPath.Lan, VpnPath.Pubblico], VpnEndpointChoice.Order(onServerLan: true, hasLan: true, hasRelay: false, alwaysRelay: false));
        Assert.Equal([VpnPath.Pubblico], VpnEndpointChoice.Order(onServerLan: false, hasLan: false, hasRelay: false, alwaysRelay: false));
        // «sempre via HTTPS»: solo il relay (se il server non ce l'ha, come prima)
        Assert.Equal([VpnPath.Relay], VpnEndpointChoice.Order(onServerLan: true, hasLan: true, hasRelay: true, alwaysRelay: true));
        Assert.Equal([VpnPath.Pubblico, VpnPath.Lan], VpnEndpointChoice.Order(onServerLan: false, hasLan: true, hasRelay: false, alwaysRelay: true));

        var order = VpnEndpointChoice.Order(onServerLan: false, hasLan: true, hasRelay: true, alwaysRelay: false);
        Assert.Equal(VpnPath.Relay, VpnEndpointChoice.Next(order, VpnPath.Pubblico));
        Assert.Equal(VpnPath.Lan, VpnEndpointChoice.Next(order, VpnPath.Relay));
        Assert.Equal(VpnPath.Pubblico, VpnEndpointChoice.Next(order, VpnPath.Lan)); // di nuovo dall'inizio
    }

    [Fact]
    public void ConfigurazioneDelTunnel_ColRelayLEndpointEIlPonteLocale()
    {
        var cfg = ClientProfile.Check(VpnClientProfileTests.Conf("LanEndpoint = 192.168.1.117:51820\nAllowedIPs = 10.66.0.0/24\n")).Config!;
        Assert.Equal("127.0.0.1:50123", VpnEndpointChoice.Apply(cfg, VpnPath.Relay, 50123).Endpoint);
        Assert.Equal("192.168.1.117:51820", VpnEndpointChoice.Apply(cfg, VpnPath.Lan).Endpoint);
        Assert.Equal("203.0.113.5:51820", VpnEndpointChoice.Apply(cfg, VpnPath.Pubblico).Endpoint);
        Assert.True(VpnEndpointChoice.Apply(cfg, VpnPath.Relay, 50123).IsValid);
    }
}

/// <summary>Dove va la connessione del relay: al server (nome risolto) o a un proxy di sistema, che allora risolve lui il nome.</summary>
public sealed class ViaHttpsPercorsoTests
{
    private static readonly Uri Relay = new("wss://relay.example.com:8443/v1/vpn/relay");
    private readonly List<string> _resolved = [];

    private Func<string, CancellationToken, Task<IPAddress[]>> Dns(params (string Host, string Ip)[] known) => (host, _) =>
    {
        lock (_resolved)
            _resolved.Add(host);
        var found = known.Where(k => k.Host == host).Select(k => IPAddress.Parse(k.Ip)).ToArray();
        return found.Length > 0 ? Task.FromResult(found) : throw new System.Net.Sockets.SocketException(11001); // host sconosciuto
    };

    [Fact]
    public async Task SenzaProxy_SiRisolveIlNomeDelServer_EDaLuiSiTieneFuoriDalTunnel()
    {
        var route = await VpnRelayRoute.FindAsync(Relay, proxy: null, Dns(("relay.example.com", "198.51.100.7")));
        Assert.Equal(IPAddress.Parse("198.51.100.7"), route.ServerIp);
        Assert.Null(route.Proxy);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), route.OutsideTunnel);

        var literal = await VpnRelayRoute.FindAsync(new Uri("wss://203.0.113.5:8443/v1/vpn/relay"), null, Dns());
        Assert.Equal(IPAddress.Parse("203.0.113.5"), literal.ServerIp);
        Assert.Equal(["relay.example.com"], _resolved); // un indirizzo non si risolve
    }

    [Fact]
    public async Task ConProxy_IlNomeDelServerNonSiRisolve_SiTieneFuoriDalTunnelIlProxy()
    {
        var proxy = new WebProxy("http://proxy.azienda.example:3128");
        var route = await VpnRelayRoute.FindAsync(Relay, proxy, Dns(("proxy.azienda.example", "192.0.2.10")));
        Assert.Null(route.ServerIp);
        Assert.Equal(new Uri("http://proxy.azienda.example:3128"), route.Proxy);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), route.OutsideTunnel);
        Assert.Equal(["proxy.azienda.example"], _resolved);

        var unknownProxy = await VpnRelayRoute.FindAsync(Relay, new WebProxy("http://sconosciuto.example:8080"), Dns());
        Assert.NotNull(unknownProxy.Proxy);
        Assert.Null(unknownProxy.OutsideTunnel); // non si sa cosa tenere fuori
    }

    [Fact]
    public async Task ProxyCheEscludeIlServer_ConnessioneDiretta()
    {
        var proxy = new WebProxy("http://proxy.azienda.example:3128", false, [@"relay\.example\.com"]);
        var route = await VpnRelayRoute.FindAsync(Relay, proxy, Dns(("relay.example.com", "198.51.100.7")));
        Assert.Null(route.Proxy);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), route.ServerIp);
    }

    [Fact]
    public async Task NomeCheNonSiRisolve_NessunIndirizzo_SenzaEccezioni()
    {
        var route = await VpnRelayRoute.FindAsync(Relay, null, Dns());
        Assert.Null(route.ServerIp);
        Assert.Null(route.OutsideTunnel);
        Assert.Null((await VpnRelayRoute.FindAsync(new Uri("wss://[2001:db8::7]:8443/v1/vpn/relay"), null, Dns())).ServerIp); // solo IPv4
    }

    [Fact]
    public void ProxyChiestoPerLIndirizzoHttps_EUnProxyCheSiRompeValeNessunProxy()
    {
        var seen = new List<Uri>();
        Assert.Equal(new Uri("http://p.example:3128"), VpnRelayRoute.ProxyFor(Relay, new RecordingProxy(seen, new Uri("http://p.example:3128"))));
        Assert.Equal(new Uri("https://relay.example.com:8443/v1/vpn/relay"), seen[0]); // come la richiesta di ClientWebSocket
        Assert.Null(VpnRelayRoute.ProxyFor(Relay, new RecordingProxy(seen, null, broken: true)));
        Assert.Null(VpnRelayRoute.ProxyFor(Relay, null));
    }

    private sealed class RecordingProxy(List<Uri> seen, Uri? answer, bool broken = false) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination)
        {
            seen.Add(destination);
            return broken ? throw new InvalidOperationException("PAC rotto") : answer;
        }
        public bool IsBypassed(Uri host) => false;
    }
}

/// <summary>Uscita da casa col relay: l'IPv4 del server del relay esce dalle rotte del tunnel (se no il WebSocket entrerebbe nel tunnel stesso).</summary>
public sealed class ViaHttpsRotteTests
{
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.5");

    private static bool Contains((IPAddress Network, int Prefix) route, IPAddress ip)
    {
        uint Bits(IPAddress a) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());
        uint mask = route.Prefix == 0 ? 0 : uint.MaxValue << (32 - route.Prefix);
        return (Bits(route.Network) & mask) == (Bits(ip) & mask);
    }

    [Fact]
    public void TuttoIlTraffico_IlServerDelRelayEsceComeSlash32_IlRestoResta()
    {
        var routes = VpnExit.Routes("10.66.0.0/24, 0.0.0.0/0", Server);
        var text = routes.Select(r => $"{r.Network}/{r.Prefix}").ToList();
        Assert.Contains("10.66.0.0/24", text);
        Assert.Contains("0.0.0.0/1", text);          // la metà senza il server resta intera
        Assert.DoesNotContain("128.0.0.0/1", text);  // quella col server diventa il suo complemento
        Assert.Contains("203.0.113.4/32", text);
        Assert.Equal(1 + 1 + 31, routes.Count);
        Assert.DoesNotContain(routes, r => Contains(r, Server));
        // ogni altro indirizzo resta nel tunnel, una volta sola
        foreach (var ip in new[] { "8.8.8.8", "128.0.0.0", "203.0.113.4", "203.0.113.6", "203.0.112.255", "255.255.255.255", "1.2.3.4", "192.168.1.10" })
            Assert.Single(routes, r => r.Prefix > 0 && Contains(r, IPAddress.Parse(ip)) && !(r.Network.ToString() == "10.66.0.0"));
    }

    [Fact]
    public void SenzaRelay_OServerFuoriDalleRotte_RotteComePrima()
    {
        Assert.Equal(VpnExit.Routes("10.66.0.0/24, 0.0.0.0/0"), VpnExit.Routes("10.66.0.0/24, 0.0.0.0/0", null));
        Assert.Equal(["10.66.0.0/24"], VpnExit.Routes("10.66.0.0/24", Server).Select(r => $"{r.Network}/{r.Prefix}"));
        Assert.Equal(VpnExit.Routes("0.0.0.0/0"), VpnExit.Routes("0.0.0.0/0", IPAddress.IPv6Loopback)); // il tunnel è solo IPv4
    }

    private sealed class Adapter : MarshmelloVpn.Tunnel.INtAdapter
    {
        public readonly List<string> Routes = [];
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) => Routes.Add($"{network}/{prefix}");
        public void Up() { }
        public byte[]? GetConfiguration() => null;
        public void Dispose() { }
    }

    private sealed class Driver(Adapter adapter) : MarshmelloVpn.Tunnel.INtDriver
    {
        public MarshmelloVpn.Tunnel.INtAdapter Create(string name, string tunnelType) => adapter;
    }

    [Fact]
    public void Runner_CambiaSoloLeRotteDellAdattatore()
    {
        var adapter = new Adapter();
        using var runner = new MarshmelloVpn.Tunnel.VpnTunnelRunner(new Driver(adapter), _ => IPAddress.Loopback);
        var cfg = ClientProfile.Check(VpnClientProfileTests.Conf("AllowedIPs = 10.66.0.0/24, 0.0.0.0/0\n")).Config!;
        runner.Start(VpnEndpointChoice.Apply(cfg, VpnPath.Relay, 50123), "prova", routeBypass: Server);
        Assert.DoesNotContain("128.0.0.0/1", adapter.Routes);
        Assert.Contains("0.0.0.0/1", adapter.Routes);
        Assert.Contains("203.0.113.4/32", adapter.Routes);
        Assert.Equal(33, adapter.Routes.Count);
    }
}
