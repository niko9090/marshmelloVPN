using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// L'indirizzo del server quando il DNS non risponde (al lavoro il DNS aziendale può filtrare il nome). Fino alla 2.10.0
/// il servizio risolveva il nome solo col DNS di Windows: se falliva riprovava ogni 15 s sempre in UDP, senza mai passare
/// al relay, e senza «Riconnetti da solo» si fermava (VPN spenta). La regola, uguale ad Android:
/// <list type="number">
/// <item>il nome si risolve sulla rete vera, col tunnel spento, e a WireGuard va l'endpoint con l'IP;</item>
/// <item>se la rete non risolve: DNS-over-HTTPS, 1.1.1.1 e 8.8.8.8 insieme, 3 s al massimo, solo record A;</item>
/// <item>se no: l'ultimo IP buono salvato per quel nome;</item>
/// <item>se no: col relay si passa al relay; senza, la VPN non si spegne, aspetta e riprova ogni 30 s e a ogni cambio di rete.</item>
/// </list>
/// Nessuna richiesta vera: DNS e DNS-over-HTTPS finti.
/// </summary>
public sealed class IndirizzoDelServerTests : IDisposable
{
    private const string Name = "server.example.com";
    private static readonly IPAddress ServerIp = IPAddress.Parse("203.0.113.5");
    private static readonly IPAddress OtherIp = IPAddress.Parse("203.0.113.9");
    private static readonly DateTime T0 = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-dns-" + Guid.NewGuid().ToString("N"));

    private string SavedFile => Path.Combine(_dir, "indirizzi-server.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (DirectoryNotFoundException) { }
    }

    // ── il risolutore: rete, DNS-over-HTTPS, IP salvato ──

    private sealed class FakeDoh(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        private readonly List<HttpRequestMessage> _requests = [];

        public IReadOnlyList<HttpRequestMessage> Requests
        {
            get { lock (_requests) return _requests.ToList(); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_requests)
                _requests.Add(request);
            return answer(request, ct);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>La risposta JSON di Cloudflare e Google: un CNAME (da saltare) e i record A dati.</summary>
    private static string Answer(params string[] ips) =>
        "{\"Status\":0,\"Answer\":[{\"name\":\"server.example.com.\",\"type\":5,\"TTL\":60,\"data\":\"alias.example.com.\"}"
        + string.Concat(ips.Select(ip => $",{{\"name\":\"alias.example.com.\",\"type\":1,\"TTL\":60,\"data\":\"{ip}\"}}")) + "]}";

    private static bool IsCloudflare(HttpRequestMessage r) => r.RequestUri!.Host == "1.1.1.1";

    private static async Task<HttpResponseMessage> Never(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException();
    }

    private static Func<string, CancellationToken, Task<IPAddress[]>> NetworkFails =>
        (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

    private static readonly FakeDoh DohFails = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

    [Fact]
    public async Task Rete_PrimaDiTutto_EIlNomeSiSalva()
    {
        var doh = new FakeDoh((_, _) => Task.FromResult(Json(Answer("203.0.113.99"))));
        var asked = new List<string>();
        var r = new VpnServerResolver(SavedFile, (h, _) => { asked.Add(h); return Task.FromResult(new[] { ServerIp }); }, doh);

        Assert.Equal(new VpnServerIp(ServerIp, VpnAddressSource.Rete), await r.ResolveAsync(Name, false, default));
        Assert.Equal([Name], asked);
        Assert.Empty(doh.Requests); // la rete ha risolto: niente DNS-over-HTTPS
        Assert.Equal(ServerIp, new VpnServerResolver(SavedFile).Saved(Name));
        Assert.Equal("rete", new VpnServerIp(ServerIp, VpnAddressSource.Rete).SourceText);
    }

    [Fact]
    public async Task ReteCheNonRisolve_DnsOverHttps_CloudflareEGoogleInsieme_SoloRecordA()
    {
        // le due richieste devono essere partite tutte e due prima che una risponda: in fila non arriverebbero mai qui
        var bothAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var doh = new FakeDoh(async (r, ct) =>
        {
            if (Interlocked.Increment(ref count) == 2)
                bothAsked.SetResult();
            await bothAsked.Task.WaitAsync(ct);
            return IsCloudflare(r) ? Json(Answer("203.0.113.7")) : await Never(ct);
        });
        var r = new VpnServerResolver(SavedFile, NetworkFails, doh);

        var found = await r.ResolveAsync(Name, false, default);
        Assert.Equal(new VpnServerIp(IPAddress.Parse("203.0.113.7"), VpnAddressSource.DnsOverHttps), found);
        Assert.Equal("DNS-over-HTTPS", found!.SourceText);
        var uris = doh.Requests.Select(q => q.RequestUri!.AbsoluteUri).Order().ToList();
        Assert.Equal(["https://1.1.1.1/dns-query?name=server.example.com&type=A", "https://8.8.8.8/resolve?name=server.example.com&type=A"], uris);
        Assert.All(doh.Requests, q => Assert.Contains("application/dns-json", q.Headers.Accept.ToString()));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), r.Saved(Name)); // anche questo si salva
    }

    [Fact]
    public async Task DnsOverHttps_CloudflareMuto_RispondeGoogle_SenzaAspettare()
    {
        var doh = new FakeDoh(async (r, ct) => IsCloudflare(r) ? await Never(ct) : Json(Answer("203.0.113.8")));
        var r = new VpnServerResolver(SavedFile, NetworkFails, doh);
        var clock = Stopwatch.StartNew();
        Assert.Equal(new VpnServerIp(IPAddress.Parse("203.0.113.8"), VpnAddressSource.DnsOverHttps), await r.ResolveAsync(Name, false, default));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Ha aspettato Cloudflare: {clock.Elapsed}.");
    }

    [Fact]
    public async Task DnsOverHttps_TreSecondiAlMassimo_PoiLIpSalvato()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), VpnServerResolver.DnsOverHttpsTimeout);
        new VpnServerResolver(SavedFile).Remember(Name, ServerIp); // una volta il nome si era risolto
        var doh = new FakeDoh((_, ct) => Never(ct)); // tutti e due muti
        var r = new VpnServerResolver(SavedFile, NetworkFails, doh);

        var clock = Stopwatch.StartNew();
        var found = await r.ResolveAsync(Name, false, default);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.9), TimeSpan.FromSeconds(4.5));
        Assert.Equal(new VpnServerIp(ServerIp, VpnAddressSource.IpSalvato), found);
        Assert.Equal("IP salvato", found!.SourceText);
        Assert.Equal(2, doh.Requests.Count);
    }

    [Fact]
    public async Task ReteCheNonRispondeMai_SiPassaOltre()
    {
        // il resolver di Windows può non ascoltare la cancellazione: conta il tempo massimo
        var doh = new FakeDoh((_, _) => Task.FromResult(Json(Answer("203.0.113.7"))));
        var r = new VpnServerResolver(SavedFile, (_, _) => new TaskCompletionSource<IPAddress[]>().Task, doh, networkTimeout: TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();
        Assert.Equal(VpnAddressSource.DnsOverHttps, (await r.ResolveAsync(Name, false, default))!.Source);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Troppo lento: {clock.Elapsed}.");
        Assert.Equal(TimeSpan.FromSeconds(3), VpnServerResolver.NetworkTimeout);
    }

    [Fact]
    public async Task UnDnsCheFiltraCon0000_ValeComeNonRisolto()
    {
        var doh = new FakeDoh((_, _) => Task.FromResult(Json(Answer("203.0.113.7"))));
        var r = new VpnServerResolver(SavedFile, (_, _) => Task.FromResult(new[] { IPAddress.Any }), doh);
        Assert.Equal(new VpnServerIp(IPAddress.Parse("203.0.113.7"), VpnAddressSource.DnsOverHttps), await r.ResolveAsync(Name, false, default));
    }

    [Theory]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":28,\"data\":\"2001:db8::1\"}]}")] // solo AAAA
    [InlineData("{\"Status\":3,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.7\"}]}")] // NXDOMAIN
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"0.0.0.0\"}]}")] // filtrato
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":5,\"data\":\"alias.example.com.\"}]}")] // solo CNAME
    [InlineData("{\"Status\":0}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"10.20.30.40\"}]}")] // privato: dal DoH no
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"192.168.77.1\"}]}")]
    [InlineData("{\"Status\":1.5,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.7\"}]}")] // numeri strani: mai un'eccezione
    [InlineData("{\"Status\":1e20,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.7\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1e20,\"data\":\"203.0.113.7\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1.5,\"data\":\"203.0.113.7\"}]}")]
    public void RispostaSenzaRecordAUsabili_Null(string json) => Assert.Null(VpnServerResolver.ParseAnswer(json));

    [Fact]
    public void Risposta_IlPrimoRecordAPubblico()
        => Assert.Equal(IPAddress.Parse("203.0.113.7"), VpnServerResolver.ParseAnswer(Answer("10.20.30.40", "203.0.113.7")));

    [Theory]
    [InlineData("203.0.113.7", true, true)]
    [InlineData("198.51.100.7", true, true)]
    [InlineData("100.63.255.255", true, true)]
    [InlineData("100.128.0.1", true, true)]
    [InlineData("172.15.255.254", true, true)]
    [InlineData("172.32.0.1", true, true)]
    [InlineData("169.253.0.1", true, true)]
    [InlineData("223.255.255.254", true, true)]
    [InlineData("10.20.30.40", true, false)]    // privati: dal DNS della rete valgono (DNS interni), ma non si salvano
    [InlineData("100.64.0.1", true, false)]
    [InlineData("100.127.255.254", true, false)]
    [InlineData("169.254.1.1", true, false)]
    [InlineData("172.16.0.9", true, false)]
    [InlineData("172.31.255.254", true, false)]
    [InlineData("192.168.77.1", true, false)]
    [InlineData("0.0.0.0", false, false)]       // non portano da nessuna parte: come nome non risolto
    [InlineData("0.1.2.3", false, false)]
    [InlineData("127.0.0.1", false, false)]
    [InlineData("127.5.5.5", false, false)]
    [InlineData("224.0.0.1", false, false)]
    [InlineData("239.255.255.250", false, false)]
    [InlineData("240.0.0.1", false, false)]
    [InlineData("255.255.255.255", false, false)]
    [InlineData("2001:db8::1", false, false)]
    public void IndirizziUsabiliEPubblici(string ip, bool usable, bool isPublic)
    {
        Assert.Equal(usable, VpnServerResolver.Usable(IPAddress.Parse(ip)));
        Assert.Equal(isPublic, VpnServerResolver.IsPublic(IPAddress.Parse(ip)));
    }

    [Fact]
    public async Task ReteConUnIpPrivato_ValePerQuellaVolta_MaNonSiSalva()
    {
        new VpnServerResolver(SavedFile).Remember(Name, ServerIp);
        var r = new VpnServerResolver(SavedFile, (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.20.30.40") }), DohFails);
        Assert.Equal(new VpnServerIp(IPAddress.Parse("10.20.30.40"), VpnAddressSource.Rete), await r.ResolveAsync(Name, false, default));
        Assert.Equal(ServerIp, r.Saved(Name)); // il portale di un albergo non sostituisce l'indirizzo buono
        r.Remember(Name, IPAddress.Parse("192.168.77.1"));
        r.Remember(Name, IPAddress.Parse("100.64.0.1"));
        Assert.Equal(ServerIp, r.Saved(Name));
    }

    [Fact]
    public void FileConUnIpPrivato_NonVale()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SavedFile, "{\"server.example.com\":\"10.20.30.40\",\"altro.example.com\":\"0.0.0.0\"}");
        Assert.Null(new VpnServerResolver(SavedFile).Saved(Name));
        Assert.Null(new VpnServerResolver(SavedFile).Saved("altro.example.com"));
    }

    [Fact]
    public async Task NumeriStraniNelDoH_SiProvaLoStessoLIpSalvato()
    {
        new VpnServerResolver(SavedFile).Remember(Name, ServerIp);
        var doh = new FakeDoh((_, _) => Task.FromResult(Json("{\"Status\":1e20,\"Answer\":[{\"type\":1e20,\"data\":\"203.0.113.7\"}]}")));
        var found = await new VpnServerResolver(SavedFile, NetworkFails, doh).ResolveAsync(Name, false, default);
        Assert.Equal(new VpnServerIp(ServerIp, VpnAddressSource.IpSalvato), found);
    }

    [Fact]
    public async Task NomeCheNonStaInUnIndirizzo_NessunaEccezione()
    {
        var host = new string('a', 70_000) + ".example.com"; // l'indirizzo della richiesta DoH sarebbe troppo lungo
        var doh = new FakeDoh((_, _) => Task.FromResult(Json(Answer("203.0.113.7"))));
        Assert.Null(await new VpnServerResolver(SavedFile, NetworkFails, doh).ResolveAsync(host, false, default));
        Assert.Empty(doh.Requests);
    }

    [Fact]
    public async Task RispostaDoHTroppoGrande_NonSiLegge()
    {
        new VpnServerResolver(SavedFile).Remember(Name, ServerIp);
        var big = Answer("203.0.113.7")[..^2] + "," + string.Join(",", Enumerable.Repeat("{\"type\":5,\"data\":\"x\"}", 5000)) + "]}";
        Assert.True(big.Length > VpnServerResolver.MaxResponseBytes);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), VpnServerResolver.ParseAnswer(big)); // valida, ma troppo grande
        var doh = new FakeDoh((_, _) => Task.FromResult(Json(big)));
        var found = await new VpnServerResolver(SavedFile, NetworkFails, doh).ResolveAsync(Name, false, default);
        Assert.Equal(new VpnServerIp(ServerIp, VpnAddressSource.IpSalvato), found);
    }

    [Fact]
    public void Risposta_IlPrimoRecordA_SaltandoICname()
        => Assert.Equal(IPAddress.Parse("203.0.113.7"), VpnServerResolver.ParseAnswer(Answer("203.0.113.7", "203.0.113.8")));

    [Fact]
    public async Task RispostaRovinata_NienteEccezioni_ENienteDiNiente_Null()
    {
        var doh = new FakeDoh((r, _) => Task.FromResult(IsCloudflare(r) ? Json("non è json") : new HttpResponseMessage(HttpStatusCode.BadGateway)));
        Assert.Null(await new VpnServerResolver(SavedFile, NetworkFails, doh).ResolveAsync(Name, false, default));
        Assert.Null(await new VpnServerResolver(null, NetworkFails, DohFails).ResolveAsync(Name, false, default));
    }

    [Fact]
    public async Task IpSalvato_SiAggiornaAOgniRisoluzioneRiuscita_EUnFileRovinatoNonFerma()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SavedFile, "{rovinato");
        Assert.Null(new VpnServerResolver(SavedFile).Saved(Name));

        await new VpnServerResolver(SavedFile, (_, _) => Task.FromResult(new[] { ServerIp }), DohFails).ResolveAsync(Name, false, default);
        Assert.Equal(ServerIp, new VpnServerResolver(SavedFile).Saved(Name));
        await new VpnServerResolver(SavedFile, (_, _) => Task.FromResult(new[] { OtherIp }), DohFails).ResolveAsync(Name, false, default);
        Assert.Equal(OtherIp, new VpnServerResolver(SavedFile).Saved("SERVER.example.com.")); // il server ha cambiato IP

        var found = await new VpnServerResolver(SavedFile, NetworkFails, DohFails).ResolveAsync(Name, false, default);
        Assert.Equal(new VpnServerIp(OtherIp, VpnAddressSource.IpSalvato), found);
        Assert.Null(new VpnServerResolver(SavedFile).Saved("altro.example.com"));
    }

    [Fact]
    public async Task SenzaRete_SoloDoHEIpSalvato()
    {
        int asked = 0;
        var r = new VpnServerResolver(SavedFile, (_, _) => { asked++; return Task.FromResult(new[] { ServerIp }); },
            new FakeDoh((_, _) => Task.FromResult(Json(Answer("203.0.113.7")))));
        Assert.Equal(VpnAddressSource.DnsOverHttps, (await r.ResolveAsync(Name, skipNetwork: true, default))!.Source);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void DnsOverHttps_CertificatoControllatoComeSempre()
    {
        using var handler = VpnServerResolver.DefaultHandler();
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.True(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect); // la risposta deve venire da 1.1.1.1 o da 8.8.8.8
    }

    [Fact]
    public async Task FileSalvatoDalServizio_GliUtentiNonLoPossonoScrivere_EUnFileDiUnUtenteNonVale()
    {
        Directory.CreateDirectory(_dir);
        ClientServiceInstaller.PrepareDataDirectory(_dir); // come %ProgramData%\RdpManagerVPN: gli utenti modificano nella cartella

        ClientServiceHost.ServerResolver(SavedFile).Remember(Name, ServerIp);
        var security = new FileInfo(SavedFile).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected); // niente permessi ereditati dalla cartella
        using var me = WindowsIdentity.GetCurrent();
        var allowed = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), me.User!,
        };
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.NotEmpty(rules);
        Assert.All(rules, r => Assert.Contains((SecurityIdentifier)r.IdentityReference, allowed)); // Users nemmeno in lettura
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Contains("203.0.113.5", File.ReadAllText(SavedFile));

        // un file creato da un utente (con i permessi della cartella): il servizio non se ne fida
        var planted = Path.Combine(_dir, "piantato.json");
        File.WriteAllText(planted, "{\"server.example.com\":\"203.0.113.66\"}");
        var resolver = ClientServiceHost.ServerResolver(planted);
        Assert.Null(resolver.Saved(Name));
        var r = new VpnServerResolver(planted, NetworkFails, DohFails,
            read: p => ProtectedFile.ReadTrusted(p, VpnServerResolver.MaxSavedFileBytes));
        Assert.Null(await r.ResolveAsync(Name, false, default));
    }

    // ── il servizio ──

    private sealed class FakeResolver(Rig rig) : IVpnServerResolver
    {
        public Task<VpnServerIp?> ResolveAsync(string host, bool skipNetwork, CancellationToken ct)
        {
            lock (rig.Lookups)
                rig.Lookups.Add((host, skipNetwork, rig.Runner.IsRunning, rig.Now));
            return rig.NeverAnswers(host) ? new TaskCompletionSource<VpnServerIp?>().Task : Task.FromResult(rig.Answer(host, skipNetwork));
        }

        public void Remember(string host, IPAddress address)
        {
            lock (rig.Remembered)
                rig.Remembered.Add((host, address));
        }
    }

    private sealed class Adapter(Rig rig, string endpoint) : INtAdapter
    {
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) { }
        public void Up() { }

        public byte[]? GetConfiguration()
        {
            var buf = new byte[80 + 136];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(72), 1);
            if (rig.AnswersOn(endpoint))
                BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(80 + 120), rig.Now.AddSeconds(-5).ToFileTimeUtc());
            return buf;
        }

        public void Dispose() { }
    }

    private sealed class Driver(Rig rig) : INtDriver
    {
        public INtAdapter Create(string name, string tunnelType) => new Adapter(rig, rig.Endpoints[^1]);
    }

    private sealed class Bridge(Rig rig) : IVpnRelayBridge
    {
        public Uri? Address;
        public IPAddress? Ip;

        public IPEndPoint Start(Uri address, IPAddress? serverIp)
        {
            Address = address;
            Ip = serverIp;
            rig.Bridges.Add(this);
            return new IPEndPoint(IPAddress.Loopback, 40000);
        }

        public HttpStatusCode? RelayMissingStatus => null;
        public bool Connected => true;
        public void Dispose() { }
    }

    private sealed class Rig
    {
        public DateTime Now = T0;
        public readonly List<string> Log = [];
        public readonly List<string> Endpoints = [];   // l'endpoint dato a WireGuard a ogni accensione
        public readonly List<(string Host, bool SkipNetwork, bool TunnelUp, DateTime At)> Lookups = [];
        public readonly List<(string Host, IPAddress Ip)> Remembered = [];
        public readonly List<Bridge> Bridges = [];
        public readonly List<bool> Ticks = [];
        public ClientSettings Settings = new();
        public IReadOnlyList<IPAddress> Local = [IPAddress.Parse("10.0.5.8")];
        public Func<string, bool, VpnServerIp?> Answer = (_, _) => null;  // il risolutore finto: niente di niente
        public VpnRelayRoute Route = VpnRelayRoute.Unknown;               // la ricerca del relay sulla rete: niente
        public Func<string, bool> NeverAnswers = _ => false;              // nomi per cui il risolutore non risponde mai
        public bool RouteNeverAnswers;                                    // la ricerca del relay non risponde mai
        public Func<string, bool> AnswersOn = _ => false;                 // su quale endpoint il server risponde
        public Func<ClientProfileResult> Profile;
        public readonly VpnTunnelRunner Runner;
        public readonly ClientSupervisor Sup;

        public Rig(bool withRelay, string endpoint = Name + ":51820", string? lan = null)
        {
            var conf = (lan is null ? VpnClientProfileTests.Conf() : VpnClientProfileTests.Conf($"LanEndpoint = {lan}\nAllowedIPs = 10.66.0.0/24\n"))
                .Replace("Endpoint = 203.0.113.5:51820", "Endpoint = " + endpoint);
            Runner = new VpnTunnelRunner(new Driver(this), h =>
            {
                Endpoints.Add(h);
                return IPAddress.Parse(h); // un nome qui farebbe fallire la prova: a WireGuard va solo un IP
            });
            Profile = () => ClientProfile.Check(conf);
            Sup = new ClientSupervisor(Runner, () => Profile(), () => Settings, () => Now, Log.Add,
                () => Local, internetCheck: _ => Task.FromResult(true),
                relayBridge: withRelay ? () => new Bridge(this) : null,
                relayRoute: (_, _) => RouteNeverAnswers ? new TaskCompletionSource<VpnRelayRoute>().Task : Task.FromResult(Route),
                localGateways: () => [],
                serverResolver: new FakeResolver(this));
        }

        public void Run(int seconds)
        {
            for (int i = 0; i < seconds; i += 2)
            {
                Ticks.Add(Sup.Tick());
                Now = Now.AddSeconds(2);
            }
        }
    }

    private static VpnServerIp Found(IPAddress ip, VpnAddressSource source) => new(ip, source);

    [Fact]
    public void Caso1_Rete_SiRisolveColTunnelSpento_AncheConLUscita_EAWireGuardVaLIp()
    {
        var rig = new Rig(withRelay: true)
        {
            Settings = new ClientSettings { UscitaDaCasa = true },
            Answer = (h, skip) => h == Name && !skip ? Found(ServerIp, VpnAddressSource.Rete) : null,
            AnswersOn = e => e == "203.0.113.5",
        };
        rig.Run(20);
        Assert.Equal(["203.0.113.5"], rig.Endpoints);
        Assert.True(rig.Sup.Connected);

        rig.Local = [IPAddress.Parse("172.16.4.20")]; // un'altra rete: si riaccende, e il nome si cerca di nuovo
        rig.Run(20);
        Assert.Equal(["203.0.113.5", "203.0.113.5"], rig.Endpoints);
        Assert.Equal(2, rig.Lookups.Count);
        Assert.All(rig.Lookups, l => Assert.False(l.TunnelUp)); // mai col tunnel acceso: la richiesta esce dalla rete vera
        Assert.All(rig.Lookups, l => Assert.False(l.SkipNetwork));
        Assert.Single(rig.Log, l => l == "Indirizzo del server server.example.com: 203.0.113.5 (fonte: rete).");
        Assert.Empty(rig.Bridges);
    }

    [Theory]
    [InlineData(VpnAddressSource.DnsOverHttps, "DNS-over-HTTPS")]
    [InlineData(VpnAddressSource.IpSalvato, "IP salvato")]
    public void Casi2e3_ReteCheNonRisolve_DnsOverHttpsOIpSalvato_UnaRigaConLaFonte(VpnAddressSource source, string text)
    {
        var rig = new Rig(withRelay: true) { Answer = (_, _) => Found(OtherIp, source), AnswersOn = e => e == "203.0.113.9" };
        rig.Run(60);
        Assert.Equal(["203.0.113.9"], rig.Endpoints); // l'UDP va all'IP trovato, il relay non serve
        Assert.Single(rig.Log, l => l == $"Indirizzo del server server.example.com: 203.0.113.9 (fonte: {text}).");
        Assert.Empty(rig.Bridges);
        Assert.False(rig.Sup.LastStatus!.ServerNotFound);
    }

    [Fact]
    public void Caso4_NienteDiNiente_SenzaRelay_LaVpnNonSiSpegne_RiprovaOgni30sEACambioDiRete()
    {
        // anche con il vecchio «Riconnetti da solo» spento nelle impostazioni (dalla 2.10.2 si ignora)
        var rig = new Rig(withRelay: false) { Settings = ClientSettings.Load("impostazioni.json", _ => "{ \"RiconnettiDaSolo\": false }") };
        rig.Run(100);

        Assert.All(rig.Ticks, Assert.True); // il servizio non si ferma
        Assert.Empty(rig.Endpoints);        // tunnel non acceso
        Assert.Equal([T0, T0.AddSeconds(30), T0.AddSeconds(60), T0.AddSeconds(90)], rig.Lookups.Select(l => l.At));
        Assert.True(rig.Sup.LastStatus!.ServerNotFound);
        Assert.Equal("Non trovo il server, riprovo…", ClientStatusText.Describe(TunnelState.Acceso, rig.Sup.LastStatus, rig.Now));
        Assert.Single(rig.Log, l => l == "Non trovo il server server.example.com: la rete non lo risolve, il DNS-over-HTTPS nemmeno e "
                                         + "non c'è un indirizzo salvato. Riprovo ogni 30 secondi e a ogni cambio di rete.");

        rig.Local = [IPAddress.Parse("172.16.4.20")]; // cambia la rete: si riprova subito
        rig.Run(2);
        Assert.Equal(T0.AddSeconds(100), rig.Lookups[^1].At);
        Assert.Contains("La rete è cambiata: riprovo a cercare il server.", rig.Log);

        rig.Answer = (_, _) => Found(ServerIp, VpnAddressSource.DnsOverHttps); // il nome si trova: la VPN si accende
        rig.AnswersOn = e => e == "203.0.113.5";
        rig.Run(40);
        Assert.Equal(["203.0.113.5"], rig.Endpoints);
        Assert.False(rig.Sup.LastStatus!.ServerNotFound);
        Assert.Equal("Connesso", ClientStatusText.Describe(TunnelState.Acceso, rig.Sup.LastStatus, rig.Now));
        Assert.Contains("Indirizzo del server server.example.com: 203.0.113.5 (fonte: DNS-over-HTTPS).", rig.Log);
    }

    [Fact]
    public void Caso4_NienteDiNiente_ConRelay_SiPassaSubitoAlRelay()
    {
        var rig = new Rig(withRelay: true) { AnswersOn = e => e == "127.0.0.1" }; // il relay passa (per esempio da un proxy)
        rig.Run(2);
        Assert.Equal(["127.0.0.1"], rig.Endpoints); // niente tentativo in UDP con un nome che non si trova
        var bridge = Assert.Single(rig.Bridges);
        Assert.Equal(new Uri("wss://server.example.com:8443/v1/vpn/relay"), bridge.Address);
        Assert.Null(bridge.Ip);                     // va al nome, come un browser
        Assert.Equal([(Name, false)], rig.Lookups.Select(l => (l.Host, l.SkipNetwork))); // lo stesso nome non si cerca due volte
        Assert.Contains("Non trovo l'indirizzo del server server.example.com (né dalla rete, né col DNS-over-HTTPS, né salvato): provo il collegamento via HTTPS.", rig.Log);

        rig.Run(60);
        Assert.True(rig.Sup.LastStatus!.ViaHttps);
        Assert.NotNull(rig.Sup.LastStatus.LastHandshakeUtc);
        Assert.Single(rig.Endpoints);
    }

    [Fact]
    public void Caso4_NienteDiNiente_ConRelayCheNonPassa_LaVpnNonSiSpegneMai()
    {
        // niente DNS e niente proxy: anche il relay non arriva al server. La VPN resta comunque accesa e continua a provare,
        // anche con il vecchio «Riconnetti da solo» spento nelle impostazioni
        var rig = new Rig(withRelay: true) { Settings = ClientSettings.Load("impostazioni.json", _ => "{ \"RiconnettiDaSolo\": false }") };
        rig.Run(600);
        Assert.All(rig.Ticks, Assert.True);
        Assert.NotEmpty(rig.Endpoints);
        Assert.All(rig.Endpoints, e => Assert.Equal("127.0.0.1", e)); // mai l'UDP verso un nome che non si trova
        Assert.Single(rig.Log, l => l.StartsWith("Non trovo l'indirizzo del server", StringComparison.Ordinal));
    }

    [Fact]
    public void Relay_LaReteNonRisolveIlNome_DnsOverHttpsOIpSalvato()
    {
        var rig = new Rig(withRelay: true)
        {
            Settings = new ClientSettings { SempreViaHttps = true },
            Answer = (h, skip) => h == Name && skip ? Found(OtherIp, VpnAddressSource.IpSalvato) : null,
        };
        rig.Run(2);
        Assert.Equal(OtherIp, Assert.Single(rig.Bridges).Ip); // il ponte va all'IP salvato
        Assert.Equal([(Name, true)], rig.Lookups.Select(l => (l.Host, l.SkipNetwork)));
        Assert.Contains("Indirizzo del server server.example.com: 203.0.113.9 (fonte: IP salvato).", rig.Log);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    public void Relay_UnDnsCheFiltra_NonDaLIndirizzo_SiProvanoDoHEIpSalvato(string filtered)
    {
        var rig = new Rig(withRelay: true)
        {
            Settings = new ClientSettings { SempreViaHttps = true },
            Route = new VpnRelayRoute(IPAddress.Parse(filtered)),
            Answer = (h, skip) => h == Name && skip ? Found(OtherIp, VpnAddressSource.IpSalvato) : null,
        };
        rig.Run(2);
        Assert.Equal(OtherIp, Assert.Single(rig.Bridges).Ip); // non a 0.0.0.0: all'IP salvato
        Assert.Empty(rig.Remembered);
        Assert.DoesNotContain(rig.Log, l => l.Contains("(fonte: rete)", StringComparison.Ordinal));
        Assert.Contains("Indirizzo del server server.example.com: 203.0.113.9 (fonte: IP salvato).", rig.Log);
    }

    [Fact]
    public async Task TuttoLento_IlCicloSiFermaAlPiuSetteSecondi()
    {
        // due nomi (pubblico e LAN) e la ricerca del relay che non rispondono mai: prima si sommavano (7 s per nome, più 3 s
        // per il relay e 3 per il suo DNS-over-HTTPS) e intanto il servizio non sentiva la richiesta di arresto
        var twoNames = new Rig(withRelay: false, lan: "lan.example.com:51820") { NeverAnswers = _ => true };
        var relay = new Rig(withRelay: true) { NeverAnswers = _ => true, RouteNeverAnswers = true };
        // il nome pubblico non risponde, quello della LAN sì: cercato insieme, è già pronto quando il primo si arrende
        var lanAnswers = new Rig(withRelay: false, lan: "lan.example.com:51820")
        {
            NeverAnswers = h => h == Name,
            Answer = (h, _) => h == "lan.example.com" ? Found(IPAddress.Parse("203.0.113.20"), VpnAddressSource.Rete) : null,
        };
        static TimeSpan OneTick(Rig rig)
        {
            var clock = Stopwatch.StartNew();
            rig.Run(2);
            return clock.Elapsed;
        }
        var times = await Task.WhenAll(Task.Run(() => OneTick(twoNames)), Task.Run(() => OneTick(relay)), Task.Run(() => OneTick(lanAnswers)));

        Assert.Equal(TimeSpan.FromSeconds(7), ClientSupervisor.ServerLookupTimeout);
        Assert.All(times, e => Assert.InRange(e, TimeSpan.FromSeconds(6.5), TimeSpan.FromSeconds(8.5)));
        Assert.Equal(["lan.example.com", "server.example.com"], twoNames.Lookups.Select(l => l.Host).Order()); // insieme
        Assert.True(twoNames.Sup.LastStatus!.ServerNotFound);
        Assert.Equal(["127.0.0.1"], relay.Endpoints); // il relay, al nome
        Assert.Null(Assert.Single(relay.Bridges).Ip);
        Assert.Equal(["203.0.113.20"], lanAnswers.Endpoints);
    }

    [Fact]
    public void Relay_LaReteRisolveIlNome_LIndirizzoSiSalva()
    {
        var rig = new Rig(withRelay: true) { Settings = new ClientSettings { SempreViaHttps = true }, Route = new VpnRelayRoute(ServerIp) };
        rig.Run(2);
        Assert.Equal(ServerIp, Assert.Single(rig.Bridges).Ip);
        Assert.Equal([(Name, ServerIp)], rig.Remembered);
        Assert.Empty(rig.Lookups);
        Assert.Contains("Indirizzo del server server.example.com: 203.0.113.5 (fonte: rete).", rig.Log);
    }

    [Fact]
    public void EndpointGiaIp_NessunaRicerca()
    {
        var rig = new Rig(withRelay: true, endpoint: "203.0.113.5:51820") { AnswersOn = e => e == "203.0.113.5" };
        rig.Run(10);
        Assert.Equal(["203.0.113.5"], rig.Endpoints);
        Assert.Empty(rig.Lookups);
        Assert.DoesNotContain(rig.Log, l => l.StartsWith("Indirizzo del server", StringComparison.Ordinal));
    }

    [Fact]
    public void StatoServerNonTrovato_NelFileDiStato_ENellaPlancia()
    {
        var status = new VpnStatus(null, 0, 0, T0) { ServerNotFound = true };
        Assert.Contains("servernontrovato=1", status.Format());
        Assert.True(VpnStatus.Parse(status.Format())!.ServerNotFound);
        Assert.False(VpnStatus.Parse(new VpnStatus(null, 0, 0, T0).Format())!.ServerNotFound);
        Assert.Equal(MarshmallowMood.Triste, MarshmallowIcon.MoodFor(ClientStatusText.ServerNotFound));
        Assert.StartsWith("Il nome del server non si risolve", PlanciaText.Details(ClientStatusText.ServerNotFound, "", status, T0));

        // un file rimasto da prima (il servizio non lo riscrive più) non dice più «non trovo il server»
        Assert.Equal(ClientStatusText.ServerNotFound, ClientStatusText.Describe(TunnelState.Acceso, status, T0.AddSeconds(30)));
        Assert.NotEqual(ClientStatusText.ServerNotFound, ClientStatusText.Describe(TunnelState.Acceso, status, T0.AddMinutes(2)));
    }

    [Fact]
    public void InAttesa_UnAltroProblema_LoStatoNonDicePiuNonTrovoIlServer()
    {
        var rig = new Rig(withRelay: false);
        rig.Run(2);
        Assert.True(rig.Sup.LastStatus!.ServerNotFound);

        rig.Profile = () => ClientProfile.Check("non è un profilo"); // il profilo si rovina mentre aspetta
        rig.Local = [IPAddress.Parse("172.16.4.20")];
        rig.Run(2);
        Assert.Null(rig.Sup.LastStatus);
        rig.Run(20);
        Assert.Null(rig.Sup.LastStatus);
    }
}
