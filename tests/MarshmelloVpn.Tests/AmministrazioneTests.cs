using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;
using Xunit;

namespace MarshmelloVpn.Tests;

/// <summary>
/// «Amministrazione» nella plancia (server 1.5.0): codice monouso da <c>POST /v1/web/link</c>, poi il browser sulla plancia
/// web con l'accesso già fatto. Server finto in-process; il browser è finto (<see cref="Browser"/>).
/// </summary>
public sealed class AmministrazioneTests : IAsyncLifetime
{
    private const int Iterations = 1000;
    private const string User = "utente";
    private const string Password = "frase segreta di prova";
    private const string Pc = "PC-AZIENDA";
    private const string MyAddress = "10.66.0.7";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-admin-" + Guid.NewGuid().ToString("N"));
    private readonly Browser _browser = new();
    private readonly List<string> _log = [];
    private FakeSyncServer _server = null!;
    private NetworkBackend _net = null!;

    private string Work => Path.Combine(_dir, "lavoro");

    /// <summary>Al posto del browser: ricorda gli indirizzi aperti (o non si apre).</summary>
    private sealed class Browser : IUrlOpener
    {
        public readonly List<Uri> Opened = [];
        public Exception? Fails;

        public void Open(Uri url)
        {
            if (Fails is { } ex)
                throw ex;
            Opened.Add(url);
        }
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Work);
        _server = await new FakeSyncServer().StartAsync();
        _server.AddPeer(new FakeSyncServer.Peer(User, Pc, WireGuardKeys.Generate().PublicKey, MyAddress + "/32"));
        using (var sync = new SyncService(VpnAccount.OwnStatePath(Work), Iterations))
        {
            await sync.RegisterAsync(_server.Url, User, Password, null);
            await sync.SignInAsync(_server.Url, User, Password);
        }
        _net = new NetworkBackend(() => MyAddress, Work, Path.Combine(_dir, "appdata"), login: Login);
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<string> Login(SyncState state, string password, CancellationToken ct)
    {
        var (auth, _) = SyncCrypto.Derive(state.Username, password, Iterations);
        using var http = new SyncHttp(state.ServerUrl);
        return (await http.LoginAsync(state.Username, auth, Pc, ct)).Token;
    }

    /// <summary>«Amministrazione» con la VPN collegata: il codice dall'indirizzo dell'account, il browser su quello interno.</summary>
    private Task<WebAdminResult> OpenAsync() => WebAdmin.OpenAsync(_net.Account, vpnOn: true, _net.CreateWebLinkAsync, _browser, _log.Add);

    private string ServerRoot => SyncHttp.NormalizeUrl(_server.Url).TrimEnd('/');

    /// <summary>Il server visto da dentro la VPN: lì si apre la plancia web (rdpm-sync 1.6.0 la dà solo a chi arriva dalla VPN).</summary>
    private const string InsideRoot = "http://10.66.0.1:8787";

    private IReadOnlyList<FakeSyncServer.Request> LinkRequests => _server.Requests.Where(r => r.Path == "/v1/web/link").ToList();

    [Fact]
    public void Url_IndirizzoDellAccount_PiuIlPercorsoDelServer()
    {
        Assert.Equal("https://server.example.com:8443/vpn/entra?c=AbC-_9",
            WebAdmin.Compose("https://server.example.com:8443", "/vpn/entra?c=AbC-_9")?.AbsoluteUri);
        // l'indirizzo dell'account com'è salvato: senza schema, con /v1 in fondo
        Assert.Equal("https://server.example.com:8443/vpn/entra?c=x", WebAdmin.Compose("server.example.com:8443/v1/", "/vpn/entra?c=x")?.AbsoluteUri);
        // dietro il proxy con un percorso: il percorso del server resta davanti
        Assert.Equal("https://server.example.com/sync/vpn/entra?c=x", WebAdmin.Compose("https://server.example.com/sync", "/vpn/entra?c=x")?.AbsoluteUri);
        Assert.Equal("http://192.0.2.10:5080/vpn", WebAdmin.Compose("http://192.0.2.10:5080", "/vpn")?.AbsoluteUri);
        Assert.Equal("https://server.example.com:8443/vpn", WebAdmin.LoginPage("https://server.example.com:8443")?.AbsoluteUri);
        // mai un altro sito, né percorsi strani
        foreach (var bad in new[] { "https://altro.example.com/vpn", "//altro.example.com/vpn", "vpn/entra?c=x", "", "/\\altro.example.com",
                     "/vpn entra", "/vpn\r\nSet-Cookie: x", "@altro.example.com/vpn" })
            Assert.Null(WebAdmin.Compose("https://server.example.com:8443", bad));
        Assert.Null(WebAdmin.Compose("", "/vpn"));
    }

    [Fact]
    public async Task Amministrazione_CodiceDallIndirizzoDellAccount_BrowserSullIndirizzoInterno()
    {
        var result = await OpenAsync();

        Assert.Equal((WebAdminOutcome.Aperta, WebAdmin.OpenedText), (result.Outcome, result.Message));
        var link = Assert.Single(_server.WebLinks);
        Assert.Equal((User, Pc), (link.Account, link.Device)); // token dell'account e nome di questo PC
        Assert.Equal(43, link.Code.Length); // 32 byte in base64url
        var opened = Assert.Single(_browser.Opened);
        Assert.Equal(InsideRoot + "/vpn/entra?c=" + link.Code, opened.AbsoluteUri); // dalla 2.10.2: dentro la VPN
        var request = Assert.Single(LinkRequests); // il codice invece dall'indirizzo dell'account, che risponde da dove vuoi
        Assert.Equal(("POST", 200, ""), (request.Method, request.Status, request.Body)); // senza corpo
    }

    [Fact]
    public async Task VpnSpenta_NienteCodice_NienteBrowser_ColSuggerimento()
    {
        int before = _server.Requests.Count;

        var result = await WebAdmin.OpenAsync(_net.Account, vpnOn: false, _net.CreateWebLinkAsync, _browser, _log.Add);

        Assert.Equal((WebAdminOutcome.VpnSpenta, "Si apre solo con la VPN accesa"), (result.Outcome, result.Message));
        Assert.Equal(before, _server.Requests.Count);
        Assert.Empty(_browser.Opened);
    }

    [Fact]
    public void Pulsante_AttivoSoloConAccountEVpnCollegata()
    {
        Assert.Equal((false, WebAdmin.SignInHint), WebAdmin.ButtonState(signedIn: false, vpnOn: true));
        Assert.Equal((false, WebAdmin.SignInHint), WebAdmin.ButtonState(signedIn: false, vpnOn: false));
        Assert.Equal((false, "Si apre solo con la VPN accesa"), WebAdmin.ButtonState(signedIn: true, vpnOn: false));
        Assert.Equal((true, WebAdmin.ButtonTip), WebAdmin.ButtonState(signedIn: true, vpnOn: true));
    }

    [Fact]
    public async Task TokenScaduto_UnSoloNuovoAccesso_PoiApre()
    {
        await _net.MyDeviceNameAsync(); // token preso, nome di questo PC noto (dai PC dell'account)
        int logins = _server.Logins;
        _server.ExpireTokens();

        var result = await OpenAsync();

        Assert.Equal(WebAdminOutcome.Aperta, result.Outcome);
        Assert.Equal(logins + 1, _server.Logins);
        Assert.Equal([401, 200], LinkRequests.Select(r => r.Status).ToArray());
        Assert.Single(_browser.Opened);
    }

    [Theory]
    [InlineData(false, null)] // rotta sconosciuta: 404 senza corpo
    [InlineData(true, HttpStatusCode.MethodNotAllowed)]
    public async Task ServerVecchio_404o405_ApreLaPaginaDiAccesso_ConIlMessaggio(bool supported, HttpStatusCode? status)
    {
        _server.WebLinkSupported = supported;
        _server.WebLinkStatus = status;

        var result = await OpenAsync();

        Assert.Equal((WebAdminOutcome.ServerVecchio, "Il server è vecchio: accedi con utente e password"), (result.Outcome, result.Message));
        Assert.Equal(InsideRoot + "/vpn", Assert.Single(_browser.Opened).AbsoluteUri);
    }

    [Fact]
    public async Task ReteGiu_SoloIlMessaggio_NessunBrowser()
    {
        _server.Down = true;

        var result = await OpenAsync();

        Assert.Equal((WebAdminOutcome.NonRaggiungibile, "Non riesco a raggiungere il server: riprova fra poco"), (result.Outcome, result.Message));
        Assert.Empty(_browser.Opened);
    }

    [Fact]
    public async Task ServerCon5xx_ComeLaReteGiu()
    {
        await _net.MyDeviceNameAsync();
        _server.WebLinkStatus = HttpStatusCode.ServiceUnavailable;

        var result = await OpenAsync();

        Assert.Equal((WebAdminOutcome.NonRaggiungibile, WebAdmin.UnreachableText), (result.Outcome, result.Message));
        Assert.Empty(_browser.Opened);
    }

    [Fact]
    public async Task SenzaAccount_NienteChiamate_NienteBrowser()
    {
        var net = new NetworkBackend(() => MyAddress, Path.Combine(_dir, "vuoto"), Path.Combine(_dir, "appdata-vuota"), login: Login);
        int before = _server.Requests.Count;

        var result = await WebAdmin.OpenAsync(net.Account, vpnOn: true, net.CreateWebLinkAsync, _browser, _log.Add);

        Assert.Equal((WebAdminOutcome.SenzaAccount, "Accedi all'account per aprire l'amministrazione"), (result.Outcome, result.Message));
        Assert.Equal(before, _server.Requests.Count);
        Assert.Empty(_browser.Opened);
    }

    [Fact]
    public async Task PercorsoDiUnAltroSito_NonSiApre()
    {
        _server.WebLinkPath = "https://altro.example.com/vpn/entra?c=finto";

        var result = await OpenAsync();

        Assert.Equal((WebAdminOutcome.NonRiuscita, WebAdmin.InvalidAnswerText), (result.Outcome, result.Message));
        Assert.Empty(_browser.Opened);
    }

    [Fact]
    public async Task BrowserCheNonSiApre_LoDice()
    {
        _browser.Fails = new Win32Exception(2, "Nessun programma associato.");

        var result = await OpenAsync();

        Assert.Equal((WebAdminOutcome.NonRiuscita, "Il browser non si apre: Nessun programma associato."), (result.Outcome, result.Message));
    }

    [Fact]
    public async Task IlCodice_NonCompareMaiNelRegistro_NeNeiMessaggi()
    {
        var messages = new List<string> { (await OpenAsync()).Message };
        _browser.Fails = new Win32Exception(2, "Nessun programma associato.");
        messages.Add((await OpenAsync()).Message);
        _browser.Fails = null;
        _server.WebLinkPath = "/vpn/entra c=" + new string('A', 43); // percorso non valido: non si scrive neanche quello
        messages.Add((await OpenAsync()).Message);
        _server.WebLinkPath = null;
        _server.WebLinkSupported = false;
        messages.Add((await OpenAsync()).Message);

        Assert.Equal(4, _log.Count); // ogni volta una riga
        Assert.Equal(3, _server.WebLinks.Count); // l'ultimo, server vecchio, non ne dà
        foreach (var code in _server.WebLinks.Select(l => l.Code).Append(new string('A', 43)))
            Assert.All(_log.Concat(messages), line => Assert.DoesNotContain(code, line, StringComparison.Ordinal));
        Assert.All(_log, line => Assert.DoesNotContain("c=", line, StringComparison.Ordinal));
        // l'indirizzo del server, senza percorso: quello dell'account per il codice, quello interno per il browser
        Assert.All(_log, line => Assert.True(line.Contains(ServerRoot.Replace("http://", "").Split('/')[0], StringComparison.Ordinal)
                                             || line.Contains("10.66.0.1:8787", StringComparison.Ordinal), line));
    }

    [Fact]
    public void Browser_ConLaShell_EMaiDalServizio()
    {
        ProcessStartInfo? started = null;
        var url = new Uri("https://server.example.com:8443/vpn/entra?c=AbC");
        new ShellUrlOpener(isSystem: () => false, start: i => started = i).Open(url);
        Assert.NotNull(started);
        Assert.True(started.UseShellExecute); // il browser predefinito dell'utente
        Assert.Equal(url.AbsoluteUri, started.FileName);

        // come SYSTEM (il servizio) non si apre niente
        started = null;
        var asService = new ShellUrlOpener(isSystem: () => true, start: i => started = i);
        Assert.Equal(ShellUrlOpener.SystemText, Assert.Throws<InvalidOperationException>(() => asService.Open(url)).Message);
        Assert.Null(started);
        // solo indirizzi web
        Assert.Throws<InvalidOperationException>(() => new ShellUrlOpener(() => false, i => started = i).Open(new Uri(@"C:\Windows\notepad.exe")));
        Assert.Null(started);
    }
}
