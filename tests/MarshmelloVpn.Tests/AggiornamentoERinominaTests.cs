using System.Net;
using System.Security.Cryptography;
using System.Text;
using MarshmelloVpn.Core;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// 2.2.2: l'aggiornamento installa sempre l'ultima versione e si vede passo per passo nella plancia; i PC si rinominano
/// (per tutto l'account) e un PC vecchio si toglie dalla rete; questo PC si vede in linea, senza azioni verso sé stesso.
/// </summary>
public sealed class AggiornamentoERinominaTests : IDisposable
{
    private static readonly byte[] OldBytes = "installer 2.0.1"u8.ToArray();
    private static readonly byte[] NewBytes = "installer 2.0.3, il più nuovo"u8.ToArray();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-222-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class FakeLauncher : IInstallerLauncher
    {
        public List<(string Path, string Args)> Launched { get; } = [];

        public bool Launch(string path, string arguments)
        {
            Launched.Add((path, arguments));
            return true;
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Headers.Authorization?.ToString()));
            return respond(request);
        }
    }

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static ReleaseInfo Release(string version) => new("v" + version, Version.Parse(version), $"https://github.com/niko9090/marshmelloVPN/releases/tag/v{version}", "marshmelloVPN " + version)
    {
        Assets =
        [
            new ReleaseAsset("RdpManagerVPN-Setup.exe", $"https://github.com/niko9090/marshmelloVPN/releases/download/v{version}/RdpManagerVPN-Setup.exe", 10),
            new ReleaseAsset("SHA256SUMS.txt", $"https://github.com/niko9090/marshmelloVPN/releases/download/v{version}/SHA256SUMS.txt", 100),
        ],
    };

    private static string LatestJson(string version) => $$"""
        {"tag_name":"v{{version}}","html_url":"https://github.com/niko9090/marshmelloVPN/releases/tag/v{{version}}","name":"marshmelloVPN {{version}}","draft":false,"prerelease":false,
         "assets":[{"name":"RdpManagerVPN-Setup.exe","browser_download_url":"https://github.com/niko9090/marshmelloVPN/releases/download/v{{version}}/RdpManagerVPN-Setup.exe","size":10},
                   {"name":"SHA256SUMS.txt","browser_download_url":"https://github.com/niko9090/marshmelloVPN/releases/download/v{{version}}/SHA256SUMS.txt","size":100}]}
        """;

    /// <summary>GitHub con due release: la 2.0.1 (vecchia, quella che l'icona aveva trovato) e la 2.0.3 (l'ultima).</summary>
    private static FakeHandler GitHub(string latest = "2.0.3") => new(req =>
    {
        var url = req.RequestUri!.AbsoluteUri;
        if (url.EndsWith("/releases/latest"))
            return latest.Length == 0
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LatestJson(latest)) };
        bool newer = url.Contains("/v2.0.3/");
        var bytes = newer ? NewBytes : OldBytes;
        if (url.EndsWith("/SHA256SUMS.txt"))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Hex(bytes)}  RdpManagerVPN-Setup.exe\n") };
        if (url.EndsWith("/RdpManagerVPN-Setup.exe"))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    private sealed class ListProgress : IProgress<UpdateStep>
    {
        public List<UpdateStep> Steps { get; } = [];
        public void Report(UpdateStep value) => Steps.Add(value);
    }

    [Fact]
    public async Task Installa_l_ultima_versione_anche_se_quella_trovata_prima_e_superata()
    {
        // il caso del 04/12/2026: l'icona aveva trovato la 2.1.0 ore prima e la installava con la 2.2.1 già pubblicata
        var launcher = new FakeLauncher();
        using var http = new HttpClient(GitHub());
        var updater = new SelfUpdater(http, new Version(2, 0, 0), _dir, launcher);

        var result = await updater.DownloadAndInstallAsync(Release("2.0.1"));

        Assert.Equal(SelfUpdateStatus.Started, result.Status);
        Assert.Equal(new Version(2, 0, 3), result.Version);
        Assert.Contains("2.0.3", result.Message);
        var (path, args) = Assert.Single(launcher.Launched);
        Assert.Equal(NewBytes, File.ReadAllBytes(path));
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", args);
    }

    [Fact]
    public async Task Se_GitHub_non_risponde_al_ricontrollo_si_installa_quella_trovata()
    {
        var launcher = new FakeLauncher();
        using var http = new HttpClient(GitHub(latest: ""));
        var result = await new SelfUpdater(http, new Version(2, 0, 0), _dir, launcher).DownloadAndInstallAsync(Release("2.0.1"));

        Assert.Equal(SelfUpdateStatus.Started, result.Status);
        Assert.Equal(new Version(2, 0, 1), result.Version);
        Assert.Equal(OldBytes, File.ReadAllBytes(Assert.Single(launcher.Launched).Path));
    }

    [Fact]
    public async Task L_avanzamento_passa_per_tutti_i_passi_in_ordine_con_la_percentuale()
    {
        var progress = new ListProgress();
        using var http = new HttpClient(GitHub());
        await new SelfUpdater(http, new Version(2, 0, 0), _dir, new FakeLauncher()).DownloadAndInstallAsync(Release("2.0.1"), progress);

        var stages = progress.Steps.Select(s => s.Stage).Distinct().ToList();
        Assert.Equal([UpdateStage.Controllo, UpdateStage.Scaricamento, UpdateStage.Verifica, UpdateStage.Autorizzazione, UpdateStage.Installazione], stages);
        Assert.Contains(progress.Steps, s => s.Stage == UpdateStage.Scaricamento && s.Fraction == 1.0);
        Assert.All(progress.Steps.SkipWhile(s => s.Stage == UpdateStage.Controllo), s => Assert.Equal(new Version(2, 0, 3), s.Version));
        Assert.Equal("Scarico marshmelloVPN 2.0.3… 45%", PlanciaText.UpdateStepText(new UpdateStep(UpdateStage.Scaricamento, 0.456, new Version(2, 0, 3))));
        Assert.Contains("si riapre da sola", PlanciaText.UpdateStepText(new UpdateStep(UpdateStage.Installazione, 1, new Version(2, 0, 3))));
    }

    [Fact]
    public void Il_segno_per_riaprire_la_plancia_vale_una_volta_sola_e_per_poco()
    {
        var now = new DateTime(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc);
        Assert.False(UpdateReopenMarker.Take(_dir, now)); // nessun segno, nessuna cartella

        UpdateReopenMarker.Write(_dir, now);
        Assert.True(UpdateReopenMarker.Take(_dir, now.AddSeconds(40)));
        Assert.False(UpdateReopenMarker.Take(_dir, now.AddSeconds(41))); // già preso

        UpdateReopenMarker.Write(_dir, now);
        Assert.False(UpdateReopenMarker.Take(_dir, now.AddMinutes(11))); // aggiornamento finito male giorni prima: niente plancia
        Assert.False(File.Exists(Path.Combine(_dir, UpdateReopenMarker.FileName)));
    }

    [Fact]
    public void Nella_barra_del_titolo_c_e_la_versione()
    {
        Assert.Equal("marshmelloVPN " + AppInfo.VersionText, PlanciaText.WindowTitle());
        Assert.Matches(@"^marshmelloVPN \d+\.\d+\.\d+$", PlanciaText.WindowTitle());
        Assert.StartsWith("Fatto! marshmelloVPN è aggiornata alla ", PlanciaText.JustUpdatedText());
    }

    // ── questo PC ──

    private static VpnDashboardRow Row(string name, string address, bool connected, string? owner = "mario") =>
        new(name, address, connected, connected ? "In linea" : "Non in linea", "", name, "", owner);

    [Fact]
    public void Questo_PC_si_vede_in_linea_quando_la_sua_VPN_e_accesa_anche_se_il_server_non_lo_sa_ancora()
    {
        var rows = new[] { Row("pc", "10.66.0.9", connected: false), Row("PC-FISSO", "10.66.0.3", connected: false) };

        var on = PlanciaModel.WithThisPc(rows, "10.66.0.9", tunnelOn: true);
        Assert.True(on[0].Connected);
        Assert.Equal("In linea · sei qui", on[0].StateText);
        Assert.False(on[1].Connected); // gli altri come dice il server
        Assert.Equal("1 di 2 PC in linea", VpnDashboardModel.Summary(new VpnDashboardView(VpnDashboardStatus.Ok, "", on)));

        var off = PlanciaModel.WithThisPc(rows, "10.66.0.9", tunnelOn: false);
        Assert.False(off[0].Connected);
        Assert.Equal("VPN spenta", off[0].StateText);
        // senza indirizzo (VPN mai configurata) nessuna riga è «questo PC»
        Assert.Equal(rows, PlanciaModel.WithThisPc(rows, "", tunnelOn: true));

        var connecting = PlanciaModel.WithThisPc(rows, "10.66.0.9", tunnelOn: false, notHereText: "Mi collego…");
        Assert.False(connecting[0].Connected);
        Assert.Equal("Mi collego…", connecting[0].StateText);
    }

    [Theory]
    [InlineData("Non connesso", "VPN spenta")]
    [InlineData("Servizio non installato", "VPN spenta")]
    [InlineData("Connessione in corso…", "Mi collego…")]
    [InlineData("Non collegato: il server non risponde", "Non collegato: il server non risponde")]
    [InlineData("Server non raggiungibile", "Non collegato: il server non risponde")]
    [InlineData(ClientStatusText.ServerNotFound, "Non collegato: il server non risponde")]
    [InlineData("Disconnessione in corso…", "Mi scollego…")]
    [InlineData("Errore del servizio", "Non collegato: errore della VPN")]
    public void Questo_PC_non_collegato_dice_perche_con_le_parole_di_Android(string status, string expected) =>
        Assert.Equal(expected, PlanciaText.ThisPcNotHere(status));

    [Fact]
    public void Si_rinominano_solo_i_PC_del_proprio_account_e_si_tolgono_solo_quelli_spenti()
    {
        var mine = Row("LAPTOP-VECCHIO", "10.66.0.2", connected: false);
        var mineOn = Row("PC-FISSO", "10.66.0.3", connected: true);
        var other = Row("UFFICIO", "10.66.0.7", connected: false, owner: "luigi");
        var oldServer = Row("X", "10.66.0.8", connected: false, owner: null);
        var me = Row("pc", "10.66.0.9", connected: false);

        Assert.True(PlanciaModel.IsMine(mine, "Mario"));
        Assert.False(PlanciaModel.IsMine(other, "mario"));
        Assert.False(PlanciaModel.IsMine(oldServer, "mario"));
        Assert.False(PlanciaModel.IsMine(mine, ""));

        Assert.True(PlanciaModel.CanRemove(mine, "10.66.0.9", "mario"));
        Assert.False(PlanciaModel.CanRemove(mineOn, "10.66.0.9", "mario")); // acceso: si staccherebbe
        Assert.False(PlanciaModel.CanRemove(other, "10.66.0.9", "mario"));
        Assert.False(PlanciaModel.CanRemove(me, "10.66.0.9", "mario")); // questo PC: mai
    }

    [Theory]
    [InlineData("PC-FISSO", true)]
    [InlineData("Portatile di Mario", true)]
    [InlineData("a.b_c-d 1", true)]
    [InlineData("", false)]
    [InlineData(" spazio", false)]
    [InlineData("perché", false)]
    [InlineData("a/b", false)]
    public void Il_nome_segue_le_regole_del_server(string name, bool valid)
    {
        Assert.Equal(valid, PlanciaModel.ValidDeviceName(name));
        Assert.False(PlanciaModel.ValidDeviceName(new string('a', 65)));
        Assert.True(PlanciaModel.ValidDeviceName(new string('a', 64)));
    }

    [Fact]
    public void Con_il_nome_gia_usato_si_spiega_come_togliere_il_PC_vecchio()
    {
        Assert.Contains("Togli dalla rete", PlanciaModel.RenameError("name_taken", "", "LAPTOP-PROVA001"));
        Assert.Contains("LAPTOP-PROVA001", PlanciaModel.RenameError("name_taken", "", "LAPTOP-PROVA001"));
        Assert.Contains("aggiorna l'elenco", PlanciaModel.RenameError("not_found", "", "x"));
        Assert.EndsWith("server giù", PlanciaModel.RenameError("error", "server giù", "x"));
    }

    // ── chiamate al server ──

    [Fact]
    public async Task Rinomina_chiama_il_server_con_il_nome_nuovo_e_il_token()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"name":"Studio","address":"10.66.0.3/32"}""") });
        using var client = new VpnDashboardClient("https://vpn.esempio.it", handler);

        await client.RenameDeviceAsync("tok", "PC FISSO", "Studio");

        var (method, url, body, auth) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("https://vpn.esempio.it/v1/vpn/devices/PC%20FISSO/rename", url);
        Assert.Equal("""{"name":"Studio"}""", body);
        Assert.Equal("Bearer tok", auth);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "name_taken")]
    [InlineData(HttpStatusCode.NotFound, "not_found")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_name")]
    public async Task Gli_errori_del_rinomina_arrivano_col_codice_del_server(HttpStatusCode status, string code)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent($$"""{"error":"{{code}}","message":"messaggio del server"}""", Encoding.UTF8, "application/json"),
        });
        using var client = new VpnDashboardClient("https://vpn.esempio.it", handler);

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.RenameDeviceAsync("tok", "a", "b"));
        Assert.Equal(code, ex.Code);
        Assert.Equal("messaggio del server", ex.Message);
    }

    [Fact]
    public async Task Togli_dalla_rete_chiama_DELETE_sul_PC()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = new VpnDashboardClient("https://vpn.esempio.it/", handler);

        await client.RemoveDeviceAsync("tok", "LAPTOP-PROVA001");

        var (method, url, _, auth) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, method);
        Assert.Equal("https://vpn.esempio.it/v1/vpn/devices/LAPTOP-PROVA001", url);
        Assert.Equal("Bearer tok", auth);
    }

    [Fact]
    public async Task Server_spento_durante_il_rinomina_e_non_raggiungibile()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        using var client = new VpnDashboardClient("https://vpn.esempio.it", handler);
        await Assert.ThrowsAsync<SyncUnreachableException>(() => client.RenameDeviceAsync("tok", "a", "b"));
    }
}
