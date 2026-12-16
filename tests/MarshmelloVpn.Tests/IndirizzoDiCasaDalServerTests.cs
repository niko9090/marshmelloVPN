using System.Net;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Il server trasloca su un'altra macchina della stessa rete (192.168.1.117 → 192.168.1.170): i PC già registrati hanno nel
/// profilo l'indirizzo vecchio. Il server pubblica quello nuovo con l'elenco dei PC, l'icona lo passa al servizio e il
/// tunnel lo segue da solo, senza riscrivere il profilo e senza toccare niente a mano.
/// </summary>
public sealed class IndirizzoDiCasaDalServerTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IPAddress[] OnLan = [IPAddress.Parse("192.168.1.50")];
    private static readonly IPAddress[] Elsewhere = [IPAddress.Parse("10.0.5.8")];
    private const string Old = "192.168.1.117:51820";
    private const string New = "192.168.1.170:51820";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-casa-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private static string ConfWithOldLan() => VpnClientProfileTests.Conf("LanEndpoint = " + Old + "\nAllowedIPs = 10.66.0.0/24\n");

    private sealed class Adapter(Func<byte[]?> config) : INtAdapter
    {
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) { }
        public void Up() { }
        public byte[]? GetConfiguration() => config();
        public void Dispose() { }
    }

    private sealed class Driver(Func<Adapter> make) : INtDriver
    {
        public INtAdapter Create(string name, string tunnelType) => make();
    }

    private sealed class Rig
    {
        public readonly List<string> Hosts = [];
        public readonly List<string> Log = [];
        public DateTime Now = T0;
        public IReadOnlyList<IPAddress> Local;
        public Func<string, bool> Answers = _ => false; // quale indirizzo del server risponde (handshake)
        public string Published = "";                   // quello che il server pubblica adesso (endpoint-lan.txt)
        public bool PublishedThrows;
        public ClientSettings Settings = new();
        public ClientSupervisor Sup;

        public Rig(string conf, IReadOnlyList<IPAddress> local)
        {
            Local = local;
            var cfg = ClientProfile.Check(conf).Config!;
            var block = WireGuardNtStructs.BuildConfiguration(cfg, IPAddress.Loopback);
            var runner = new VpnTunnelRunner(new Driver(() => new Adapter(() =>
            {
                var b = (byte[])block.Clone();
                if (Hosts.Count > 0 && Answers(Hosts[^1])) // ultimo handshake di 5 secondi fa nel primo peer
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(80 + 120), Now.AddSeconds(-5).ToFileTimeUtc());
                return b;
            })), h => { Hosts.Add(h); return IPAddress.Loopback; });
            Sup = new ClientSupervisor(runner, () => ClientProfile.Check(conf), () => Settings, () => Now, Log.Add, () => Local,
                serverLanEndpoint: () => PublishedThrows ? throw new IOException("file in uso") : Published);
        }

        /// <summary>Il ciclo del servizio per <paramref name="seconds"/> secondi, un passo ogni 2.</summary>
        public void Run(int seconds)
        {
            for (int i = 0; i < seconds; i += 2)
            {
                Sup.Tick();
                Now += TimeSpan.FromSeconds(2);
            }
        }
    }

    [Fact]
    public async Task Elenco_PortaLIndirizzoDelServerNellaSuaRete_SeIlServerLoPubblica()
    {
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        var with = new Handler(_ => Json("""{"devices":[{"name":"Casa","address":"10.66.0.2","connected":true,"lastContact":null}],"lanEndpoint":"192.168.1.170:51820"}"""));
        using (var client = new VpnDashboardClient("https://sync.example.com", with))
        {
            var overview = await client.GetOverviewAsync("t");
            Assert.Equal(New, overview.LanEndpoint);
            Assert.Equal("Casa", Assert.Single(overview.Devices).Name);
        }
        // server che non lo pubblica, o che manda un valore che non è IP:porta: vuoto, e l'elenco si legge lo stesso
        foreach (var body in new[]
                 {
                     """{"devices":[]}""", """{"devices":[],"lanEndpoint":""}""", """{"devices":[],"lanEndpoint":"nas.local:51820"}""",
                     """{"devices":[],"lanEndpoint":17}""",
                 })
        {
            using var client = new VpnDashboardClient("https://sync.example.com", new Handler(_ => Json(body)));
            Assert.Equal("", (await client.GetOverviewAsync("t")).LanEndpoint);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData("192.168.1.170:51820", "192.168.1.170:51820")]
    [InlineData(" 192.168.1.170:51820\n", "192.168.1.170:51820")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("192.168.1.170", "")]
    [InlineData("192.168.1.170:0", "")]
    [InlineData("192.168.1.170:70000", "")]
    [InlineData("nas.local:51820", "")]
    [InlineData("127.0.0.1:51820", "")]
    [InlineData("0.0.0.0:51820", "")]
    [InlineData("fe80::1:51820", "")]
    [InlineData("192.168.1.170:51820\nEndpoint = 1.2.3.4:1", "")]
    public void Indirizzo_SoloIpv4ConPorta(string? text, string expected) => Assert.Equal(expected, VpnServerLan.Normalize(text));

    [Fact]
    public void File_ScrittoSoloSeCambia_ToltoSeIlServerNonLoPubblicaPiu_EMaiUnErroreInLettura()
    {
        var path = Path.Combine(_dir, "programdata", VpnServerLan.FileName);
        Assert.Equal("", VpnServerLan.Read(path));                 // non c'è ancora
        Assert.False(VpnServerLan.Write(path, ""));                 // niente da togliere
        Assert.True(VpnServerLan.Write(path, New));
        Assert.Equal(New + "\n", File.ReadAllText(path));
        Assert.Equal(New, VpnServerLan.Read(path));
        Assert.False(VpnServerLan.Write(path, " " + New + " "));    // uguale: non riscritto
        Assert.True(VpnServerLan.Write(path, Old));
        Assert.Equal(Old, VpnServerLan.Read(path));
        File.WriteAllText(path, new string('x', 5000));            // rovinato o troppo grande: come se non ci fosse
        Assert.Equal("", VpnServerLan.Read(path));
        File.WriteAllText(path, "non un indirizzo");
        Assert.Equal("", VpnServerLan.Read(path));
        Assert.True(VpnServerLan.Write(path, New));
        Assert.True(VpnServerLan.Write(path, ""));                  // il server non lo pubblica più
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Icona_PassaAlServizioLIndirizzoPubblicatoDalServer()
    {
        var names = Path.Combine(_dir, "programdata", "nomi.txt");
        var w = new NetworkWatcher(new NetworkBackend(() => "10.66.0.9", Path.Combine(_dir, "lavoro"), Path.Combine(_dir, "appdata")),
            names, Path.Combine(_dir, "utente"), _ => Task.FromResult<PeerInfo?>(null));
        var path = Path.Combine(_dir, "programdata", VpnServerLan.FileName);
        Assert.Equal(ClientPaths.ServerLan(_dir), Path.Combine(_dir, "RdpManagerVPN", VpnServerLan.FileName)); // accanto a nomi.txt
        w.ProcessServerLan(New);
        Assert.Equal(New, VpnServerLan.Read(path));
        w.ProcessServerLan("");
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Servizio_AllAccensione_UsaLIndirizzoPubblicatoAlPostoDiQuelloDelProfilo()
    {
        var rig = new Rig(ConfWithOldLan(), OnLan) { Published = New };
        rig.Sup.Tick();
        Assert.Equal(["192.168.1.170"], rig.Hosts);
        Assert.Contains(rig.Log, l => l.Contains(New) && l.Contains(Old));
        Assert.Equal(New, rig.Sup.ActiveProfile!.LanEndpoint);
    }

    [Fact]
    public void Servizio_ProfiloSenzaIndirizzoDiCasa_LoPrendeDalServer()
    {
        var rig = new Rig(VpnClientProfileTests.Conf(), OnLan) { Published = New };
        rig.Sup.Tick();
        Assert.Equal(["192.168.1.170"], rig.Hosts);
    }

    [Fact]
    public void Trasloco_PcDiCasa_PassaDaSoloAllIndirizzoNuovo_ELiResta()
    {
        // il server vecchio è spento: in casa risponde solo l'indirizzo pubblico (hairpin) e quello nuovo
        var rig = new Rig(ConfWithOldLan(), OnLan) { Answers = h => h != "192.168.1.117" };
        rig.Run(60);
        Assert.Equal(["192.168.1.117", "203.0.113.5"], rig.Hosts); // come oggi: 20 s sul vecchio, poi il giro dal pubblico
        rig.Published = New;                                       // l'icona ha letto l'elenco dal server
        rig.Run(6);
        Assert.Equal(["192.168.1.117", "203.0.113.5", "192.168.1.170"], rig.Hosts);
        Assert.Contains(rig.Log, l => l.Contains("nuovo indirizzo nella sua rete (" + New + ")"));
        rig.Run(600);
        Assert.Equal(3, rig.Hosts.Count);                          // nessun rimbalzo
        Assert.Single(rig.Log, l => l.Contains("nuovo indirizzo nella sua rete"));
    }

    [Fact]
    public void Trasloco_PcFuoriCasa_NonRiaccendeNiente_EAlRientroUsaLIndirizzoNuovo()
    {
        var rig = new Rig(ConfWithOldLan(), Elsewhere) { Answers = h => h != "192.168.1.117" };
        rig.Run(30);
        Assert.Equal(["203.0.113.5"], rig.Hosts);
        rig.Published = New;
        rig.Run(120);
        Assert.Equal(["203.0.113.5"], rig.Hosts);                  // fuori casa il tunnel che funziona non si tocca
        rig.Local = OnLan;                                         // rientra a casa
        rig.Run(12);
        Assert.Equal(["203.0.113.5", "192.168.1.170"], rig.Hosts);
    }

    [Fact]
    public void IndirizzoUgualeAlProfilo_OVuoto_OIllegibile_NonCambiaNiente()
    {
        foreach (var published in new[] { Old, "", "sciocchezze", "nas.local:51820" })
        {
            var rig = new Rig(ConfWithOldLan(), OnLan) { Answers = _ => true, Published = published };
            rig.Run(120);
            Assert.Equal(["192.168.1.117"], rig.Hosts);
            Assert.DoesNotContain(rig.Log, l => l.Contains("nuovo indirizzo"));
        }
        var broken = new Rig(ConfWithOldLan(), OnLan) { Answers = _ => true, PublishedThrows = true };
        broken.Run(120);                                           // la lettura che si rompe non ferma il servizio
        Assert.Equal(["192.168.1.117"], broken.Hosts);
    }

    [Fact]
    public void ColVecchioRiconnettiSpento_SiRiaccendeLoStessoColNuovoIndirizzo()
    {
        // «Riconnetti da solo» non c'è più (2.10.2): il valore vecchio nelle impostazioni si ignora, il tunnel segue il server
        var rig = new Rig(ConfWithOldLan(), OnLan)
        {
            Answers = _ => true,
            Settings = ClientSettings.Load("impostazioni.json", _ => "{ \"RiconnettiDaSolo\": false }"),
        };
        rig.Run(30);
        rig.Published = New;
        rig.Run(60);
        Assert.Equal(["192.168.1.117", "192.168.1.170"], rig.Hosts);
    }

    [Fact]
    public void Contratto_DescriveIlFileDellIndirizzoDelServer()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "marshmelloVPN.sln")))
            dir = dir.Parent;
        var doc = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "contratto-marshmellovpn.md"));
        Assert.Contains($"`{VpnServerLan.FileName}`", doc);
        Assert.Contains("`lanEndpoint`", doc);
    }
}
