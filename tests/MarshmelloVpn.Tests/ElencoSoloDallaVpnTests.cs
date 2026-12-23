using System.Net;
using System.Text;
using MarshmelloVpn.Core;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Dalla 2.10.2 l'elenco dei PC della rete si legge solo dentro la VPN: dall'indirizzo interno (http://10.66.0.1:8787), con
/// lo stesso token, e solo con il tunnel di questo PC collegato. rdpm-sync 1.6.0 da Internet risponde <c>"devices": []</c>
/// e <c>"vpnRequired": true</c>; il client funziona già col server di prima (1.5.0, senza <c>vpnRequired</c>). L'indirizzo
/// del server nella sua rete invece arriva anche col tunnel giù, e il nome di questo PC non dipende dall'elenco.
/// </summary>
public sealed class ElencoSoloDallaVpnTests : IDisposable
{
    private const string PublicUrl = "https://server.example.com:8443";
    private const string InsideHost = "10.66.0.1:8787";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-elenco-" + Guid.NewGuid().ToString("N"));
    private readonly Server _server = new();
    private readonly List<string> _log = [];
    private bool _tunnelUp;

    public ElencoSoloDallaVpnTests()
    {
        var work = Path.Combine(_dir, "lavoro");
        Directory.CreateDirectory(work);
        new SyncState
        {
            ServerUrl = PublicUrl,
            Username = "utente",
            ProtectedPassword = PasswordProtector.Protect("password-di-prova"),
            ProtectedToken = PasswordProtector.Protect("token-salvato"),
        }.Save(VpnAccount.OwnStatePath(work));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Server finto: l'indirizzo pubblico e quello interno, ognuno con la sua risposta all'elenco; registra ogni richiesta.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Host, string Scheme, string Path, string? Auth)> Requests = [];

        /// <summary>Da Internet, come rdpm-sync 1.6.0: nessun PC, l'indirizzo di casa sì.</summary>
        public string PublicOverview = """{"network":"10.66.0.0/24","lanEndpoint":"192.0.2.20:51820","devices":[],"vpnRequired":true}""";

        /// <summary>Dalla VPN: tutti i PC (come la 1.5.0, che non dice vpnRequired).</summary>
        public string InsideOverview = """
            {"network":"10.66.0.0/24","lanEndpoint":"192.0.2.20:51820","devices":[
              {"name":"FISSO","address":"10.66.0.3","connected":true,"lastContact":null,"deviceId":"dev-1","owner":"utente"},
              {"name":"PORTATILE","address":"10.66.0.5","connected":true,"lastContact":null,"deviceId":"dev-2","owner":"utente"}]}
            """;

        public bool InsideDown;
        public bool InsideUnauthorized;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Add((uri.Authority, uri.Scheme, uri.AbsolutePath, request.Headers.Authorization?.ToString()));
            bool inside = uri.Authority == InsideHost;
            if (inside && InsideDown)
                throw new HttpRequestException("Nessuna risposta dall'indirizzo interno.");
            if (inside && InsideUnauthorized)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"error":"unauthorized"}""", Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(uri.AbsolutePath switch
            {
                "/v1/vpn/overview" => Json(inside ? InsideOverview : PublicOverview),
                "/v1/vpn/devices" => Json("""[{"name":"PORTATILE","address":"10.66.0.5/32","publicKey":"chiave-portatile"}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private NetworkBackend Net(string profileAddress = "10.66.0.5") =>
        new(() => "", Path.Combine(_dir, "lavoro"), Path.Combine(_dir, "appdata"), () => profileAddress, _server,
            tunnelUp: () => _tunnelUp, log: _log.Add);

    private IEnumerable<(string Host, string Scheme, string Path, string? Auth)> Overviews(bool inside) =>
        _server.Requests.Where(r => r.Path == "/v1/vpn/overview" && (r.Host == InsideHost) == inside);

    [Fact]
    public async Task VpnSpenta_NienteElenco_MaLIndirizzoDiCasaArrivaDaQuelloPubblico()
    {
        var net = Net();
        var lan = new List<string>();
        int loaded = 0;
        net.ServerLanLoaded += lan.Add;
        net.DevicesLoaded += _ => loaded++;

        Assert.Null(await net.GetDevicesAsync());

        Assert.Empty(Overviews(inside: true)); // col tunnel giù l'indirizzo interno non si prova nemmeno
        Assert.Single(Overviews(inside: false));
        Assert.Equal(["192.0.2.20:51820"], lan);
        Assert.Equal(0, loaded); // nessun elenco a chi lo segue (avvisi, riconferma)
        Assert.False(net.TunnelUp);
    }

    [Fact]
    public async Task VpnSpenta_ConUnServerVecchioCheDaAncoraTuttiIPc_LElencoNonSiUsa()
    {
        _server.PublicOverview = _server.InsideOverview; // rdpm-sync 1.5.0: da Internet dà ancora tutta la rete
        var net = Net();
        int loaded = 0;
        net.DevicesLoaded += _ => loaded++;

        Assert.Null(await net.GetDevicesAsync());
        Assert.Equal(0, loaded);
    }

    [Fact]
    public async Task VpnCollegata_ElencoDallIndirizzoInterno_ConLoStessoToken()
    {
        _tunnelUp = true;
        var net = Net();
        var lan = new List<string>();
        IReadOnlyList<VpnDashboardDevice>? loaded = null;
        net.ServerLanLoaded += lan.Add;
        net.DevicesLoaded += d => loaded = d;

        var devices = await net.GetDevicesAsync();

        Assert.Equal(["FISSO", "PORTATILE"], devices!.Select(d => d.Name));
        Assert.Same(devices, loaded);
        var request = Assert.Single(Overviews(inside: true));
        Assert.Equal(("http", "Bearer token-salvato"), (request.Scheme, request.Auth)); // dentro il tunnel, lo stesso token
        Assert.Empty(Overviews(inside: false)); // mai dall'indirizzo pubblico
        Assert.Equal(["192.0.2.20:51820"], lan);
        Assert.Equal("http://10.66.0.1:8787", net.InsideUrl);
    }

    [Fact]
    public async Task VpnCollegata_ServerNuovoCheRiconosceLaVpn_ElencoComeSempre()
    {
        _tunnelUp = true;
        _server.InsideOverview = _server.InsideOverview.Replace("\"devices\":[", "\"vpnRequired\":false,\"devices\":[");

        var devices = await Net().GetDevicesAsync();

        Assert.Equal(2, devices!.Count);
    }

    [Fact]
    public async Task VpnCollegata_MaIlServerNonLaRiconosce_NienteElenco_UnaRigaNelRegistro()
    {
        _tunnelUp = true;
        _server.InsideOverview = _server.PublicOverview; // vpnRequired anche dall'indirizzo interno
        var net = Net();
        var lan = new List<string>();
        int loaded = 0;
        net.ServerLanLoaded += lan.Add;
        net.DevicesLoaded += _ => loaded++;

        Assert.Null(await net.GetDevicesAsync());
        Assert.Null(await net.GetDevicesAsync());

        Assert.Equal(0, loaded);
        Assert.Empty(Overviews(inside: false)); // mai dall'indirizzo pubblico
        Assert.Equal(["192.0.2.20:51820", "192.0.2.20:51820"], lan); // l'indirizzo di casa c'è lo stesso
        var line = Assert.Single(_log); // una volta, non a ogni giro
        Assert.Contains("il server non riconosce la VPN", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VpnCollegata_IndirizzoInternoMuto_NienteElenco_MaiDaQuelloPubblico()
    {
        _tunnelUp = true;
        _server.InsideDown = true;
        _server.PublicOverview = _server.InsideOverview; // anche se da Internet un server vecchio lo darebbe
        var net = Net();
        var lan = new List<string>();
        int loaded = 0;
        net.ServerLanLoaded += lan.Add;
        net.DevicesLoaded += _ => loaded++;

        Assert.Null(await net.GetDevicesAsync());

        Assert.Equal(0, loaded);
        Assert.Single(Overviews(inside: true));
        Assert.Equal(["192.0.2.20:51820"], lan); // dall'indirizzo pubblico, solo questo
    }

    [Fact]
    public void LIndirizzoInterno_NonUsaIlProxyDiSistema()
    {
        using var handler = NetworkBackend.CreateInsideHandler();

        Assert.False(handler.UseProxy); // il proxy di Windows non arriva a 10.66.0.1 e vedrebbe il token in chiaro
    }

    [Fact]
    public async Task IndirizzoInterno_401_NonFaRifareLAccesso_EValeComeVpnNonRiconosciuta()
    {
        _tunnelUp = true;
        _server.InsideUnauthorized = true;
        int logins = 0;
        var net = new NetworkBackend(() => "", Path.Combine(_dir, "lavoro"), Path.Combine(_dir, "appdata"), () => "10.66.0.5", _server,
            login: (_, _, _) => { logins++; return Task.FromResult("token-nuovo"); }, tunnelUp: () => _tunnelUp, log: _log.Add);
        int loaded = 0;
        net.DevicesLoaded += _ => loaded++;

        Assert.Null(await net.GetDevicesAsync());
        Assert.Null(await net.GetDevicesAsync());

        Assert.Equal(0, logins); // chi risponde dall'indirizzo interno non ottiene un token nuovo
        Assert.Equal(0, loaded);
        Assert.Equal(2, Overviews(inside: true).Count()); // una sola richiesta per giro, senza secondo tentativo
        Assert.All(Overviews(inside: true), r => Assert.Equal("Bearer token-salvato", r.Auth));
        Assert.Contains("non riconosce la VPN", Assert.Single(_log), StringComparison.Ordinal);
    }

    [Fact]
    public void IlTempoMassimoDellIndirizzoInternoEBreve()
    {
        Assert.InRange(NetworkBackend.InsideTimeout, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        Assert.Equal("http://10.66.0.1:8787", VpnDefaults.InsideServerUrl);
    }

    [Fact]
    public async Task NomeDiQuestoPC_DaiPcDellAccount_AncheConLaVpnSpenta()
    {
        var net = Net(profileAddress: "10.66.0.5/32");

        Assert.Equal("PORTATILE", await net.MyDeviceNameAsync());

        Assert.DoesNotContain(_server.Requests, r => r.Path == "/v1/vpn/overview"); // non dall'elenco della rete
        var request = Assert.Single(_server.Requests, r => r.Path == "/v1/vpn/devices");
        Assert.Equal("server.example.com:8443", request.Host); // l'indirizzo pubblico: solo i PC dell'account
    }

    [Fact]
    public async Task NomeDiQuestoPC_NonTraIPcDellAccount_IlNomeDelComputer()
    {
        var net = Net(profileAddress: "10.66.0.77");

        Assert.Equal(VpnProvisioning.SafeName(Environment.MachineName), await net.MyDeviceNameAsync());
    }

    [Fact]
    public async Task AvvisiDeiPcSeguiti_SenzaElenco_NessunFalsoNonPiuInLinea()
    {
        _tunnelUp = true;
        var net = Net();
        var user = Path.Combine(_dir, "utente");
        Directory.CreateDirectory(user);
        var watcher = new NetworkWatcher(net, Path.Combine(_dir, "dati", "nomi.txt"), user, askInfo: _ => Task.FromResult<PeerInfo?>(null));
        watcher.Follow.Set("FISSO", true);
        var changes = new List<PresenceChange>();
        watcher.PresenceChanged += changes.AddRange;
        await watcher.TickAsync(); // elenco dalla VPN: FISSO in linea

        _tunnelUp = false; // la VPN cade: niente elenco
        await net.GetDevicesAsync();
        _tunnelUp = true;
        _server.InsideOverview = _server.PublicOverview; // e un server che non la riconosce: neanche
        await net.GetDevicesAsync();

        Assert.Empty(changes); // FISSO non è «non più in linea»: semplicemente non si sa
        Assert.Equal(["FISSO", "PORTATILE"], watcher.Rows.Select(r => r.Device).Order());
    }

    [Fact]
    public void Riepilogo_SenzaElenco_VuotoEIlMessaggioPerConnettersi()
    {
        var view = VpnDashboardModel.VpnOff();

        Assert.Equal(VpnDashboardStatus.VpnOff, view.Status);
        Assert.Equal("L'elenco dei PC si vede solo con la VPN accesa: premi «Connetti».", view.Message);
        Assert.Empty(view.Rows);
        Assert.Equal("", VpnDashboardModel.Summary(view));
    }

    [Fact]
    public async Task Risposta_vpnRequired_SiLegge_EManca_ConUnServerVecchio()
    {
        using var client = new VpnDashboardClient(PublicUrl, _server);

        var outside = await client.GetOverviewAsync("t");
        Assert.True(outside.VpnRequired);
        Assert.Empty(outside.Devices);
        Assert.Equal("192.0.2.20:51820", outside.LanEndpoint);

        using var inside = new VpnDashboardClient(VpnDefaults.InsideServerUrl, _server);
        Assert.False((await inside.GetOverviewAsync("t")).VpnRequired);
    }

    [Fact]
    public async Task PcDellAccount_NomeIndirizzoSenzaMascheraEChiave()
    {
        using var client = new VpnDashboardClient(PublicUrl, _server);

        var mine = await client.GetAccountDevicesAsync("t");

        Assert.Equal([new VpnAccountDevice("PORTATILE", "10.66.0.5", "chiave-portatile")], mine);
        Assert.Equal(["chiave-portatile"], await client.GetAccountKeysAsync("t"));
    }
}
