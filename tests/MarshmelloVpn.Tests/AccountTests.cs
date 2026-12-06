using System.Net;
using System.Text.Json;
using MarshmelloVpn.Core;

namespace MarshmelloVpn.Tests;

/// <summary>
/// 2.3.0: cambio password, spostamento del PC tra account e cambio utente (il lato cliente delle novità del server 1.2.x).
/// HTTP finto come in <see cref="AggiornamentoERinominaTests"/>.
/// </summary>
public sealed class AccountTests : IDisposable
{
    private const string Url = "https://sync.example.com:8443";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-acc-" + Guid.NewGuid().ToString("N"));
    private string OwnPath => Path.Combine(_dir, "RdpManagerVPN", VpnAccount.OwnFileName);
    private string PreviousPath => Path.Combine(_dir, "RdpManagerVPN", "account-precedente.sync");
    private string RdpPath => VpnAccount.RdpManagerStatePath(Path.Combine(_dir, "Roaming"));

    public AccountTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString()));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static SyncState State(string user, string? token = "token-salvato") => new()
    {
        ServerUrl = Url,
        Username = user,
        ProtectedPassword = PasswordProtector.Protect("password-di-" + user),
        ProtectedToken = token is null ? null : PasswordProtector.Protect(token),
    };

    private static string AuthOf(string user, string password) => SyncCrypto.Derive(user, password).AuthSecret;

    /// <summary>Server finto: accesso del «nuovo», elenco della plancia con questo PC (10.66.0.5) del proprietario dato.</summary>
    private static FakeHandler Server(string owner, string moveAnswer = """{"name":"STUDIO","address":"10.66.0.5/32"}""",
        HttpStatusCode moveStatus = HttpStatusCode.OK, bool mustChange = false) => new((req, _) =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/v1/login"))
            return Json(HttpStatusCode.OK, $$"""{"token":"tok-nuovo","mustChangePassword":{{(mustChange ? "true" : "false")}},"generation":1}""");
        if (path.EndsWith("/v1/vpn/overview"))
            return Json(HttpStatusCode.OK, $$"""{"devices":[{"name":"STUDIO","address":"10.66.0.5","connected":true,"owner":"{{owner}}"},{"name":"ALTRO","address":"10.66.0.9","connected":false,"owner":"nuovo"}]}""");
        if (path.EndsWith("/sposta"))
            return Json(moveStatus, moveAnswer);
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    [Fact]
    public async Task Cambio_utente_sposta_il_PC_e_poi_salva_l_account()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("vecchio");
        var current = VpnAccount.Resolve(OwnPath, RdpPath);

        var result = await AccountSwitch.RunAsync(current, Url, "Nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler);

        Assert.Equal(new AccountSwitchResult(true, "STUDIO", false), result);
        var move = Assert.Single(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.Equal("Bearer tok-nuovo", move.Auth);
        Assert.EndsWith("/v1/vpn/devices/STUDIO/sposta", move.Path);
        using var body = JsonDocument.Parse(move.Body!);
        Assert.Equal("vecchio", body.RootElement.GetProperty("fromUsername").GetString());
        Assert.Equal(AuthOf("vecchio", "password-di-vecchio"), body.RootElement.GetProperty("fromSecret").GetString());
        Assert.DoesNotContain("password-di-vecchio", move.Body); // mai la password, solo il segreto derivato
        var saved = SyncState.Load(OwnPath);
        Assert.Equal("Nuovo", saved.Username);
        Assert.True(PasswordProtector.TryUnprotect(saved.ProtectedPassword, out var pw));
        Assert.Equal("password-di-nuovo", pw);
        Assert.Equal("vecchio", SyncState.Load(PreviousPath).Username);
    }

    [Fact]
    public async Task Cambio_utente_con_nome_preso_non_cambia_niente()
    {
        State("vecchio").Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var handler = Server("vecchio", """{"error":"name_taken","message":"Nome già preso"}""", HttpStatusCode.Conflict);

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler));

        Assert.Equal("name_taken", ex.Code);
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));
    }

    [Fact]
    public async Task Cambio_utente_da_account_di_RdpManager_non_scrive_il_suo_file()
    {
        State("niko").Save(RdpPath);
        var before = File.ReadAllBytes(RdpPath);
        var handler = Server("niko");

        var result = await AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler);

        Assert.True(result.Moved);
        Assert.Equal(before, File.ReadAllBytes(RdpPath));
        Assert.Equal("nuovo", SyncState.Load(OwnPath).Username);
        Assert.False(File.Exists(PreviousPath)); // niente account proprio di prima da conservare
    }

    [Fact]
    public async Task Cambio_utente_da_RdpManager_con_password_cambiata_non_prova_il_vecchio_segreto()
    {
        var s = State("niko");
        s.PasswordChanged = true;
        s.Save(RdpPath);
        var handler = Server("niko");

        await Assert.ThrowsAsync<PasswordChangedException>(() => AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler));

        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.False(File.Exists(OwnPath));
    }

    [Fact]
    public async Task Se_il_PC_non_e_del_vecchio_account_si_cambia_e_basta()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("nuovo"); // il PC risulta già del nuovo account
        var result = await AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler);

        Assert.False(result.Moved);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.Equal("nuovo", SyncState.Load(OwnPath).Username);
        Assert.Equal("vecchio", SyncState.Load(PreviousPath).Username);
    }

    [Fact]
    public async Task Cambio_utente_con_password_provvisoria_lo_segnala()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("nuovo", mustChange: true);
        var result = await AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler);
        Assert.True(result.MustChangePassword);
        Assert.True(SyncState.Load(OwnPath).MustChangePassword);
    }

    [Fact]
    public async Task Cambio_utente_con_password_sbagliata_non_cambia_niente()
    {
        State("vecchio").Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.Unauthorized, """{"error":"invalid_credentials","message":"no"}"""));
        await Assert.ThrowsAsync<SyncServerException>(() => AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "sbagliata", "10.66.0.5", OwnPath, handler));
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));
    }

    [Fact]
    public async Task Password_cambiata_ferma_i_riaccessi()
    {
        State("niko", token: null).Save(OwnPath);
        int logins = 0;
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, (_, _, _) =>
        {
            logins++;
            throw new SyncServerException(HttpStatusCode.Unauthorized, "password_changed", "cambiata");
        });

        await Assert.ThrowsAsync<PasswordChangedException>(() => s.CallAsync((t, _) => Task.FromResult(t)));
        await Assert.ThrowsAsync<PasswordChangedException>(() => s.CallAsync((t, _) => Task.FromResult(t)));

        Assert.Equal(1, logins);
    }

    [Fact]
    public async Task Credenziali_rifiutate_al_riaccesso_automatico_fermano_i_riaccessi()
    {
        State("niko", token: null).Save(OwnPath);
        int logins = 0;
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, (_, _, _) =>
        {
            logins++;
            throw new SyncServerException(HttpStatusCode.Unauthorized, "invalid_credentials", "no");
        });

        for (int i = 0; i < 5; i++)
            await Assert.ThrowsAsync<PasswordChangedException>(() => s.CallAsync((t, _) => Task.FromResult(t)));

        Assert.Equal(1, logins);
    }

    [Fact]
    public async Task Token_scaduto_poi_password_cambiata_ferma_i_riaccessi()
    {
        State("niko").Save(OwnPath);
        int logins = 0;
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, (_, _, _) =>
        {
            logins++;
            throw new SyncServerException(HttpStatusCode.Unauthorized, "password_changed", "cambiata");
        });
        Task<string> Expired(string t, CancellationToken _) =>
            throw new SyncServerException(HttpStatusCode.Unauthorized, "unauthorized", "scaduto");

        await Assert.ThrowsAsync<PasswordChangedException>(() => s.CallAsync(Expired));
        await Assert.ThrowsAsync<PasswordChangedException>(() => s.CallAsync(Expired));
        Assert.Equal(1, logins);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Account_di_RdpManager_con_password_cambiata_o_rifiutata_non_fa_accessi(bool changed, bool rejected)
    {
        var st = State("niko", token: null);
        st.PasswordChanged = changed;
        st.CredentialsRejected = rejected;
        st.Save(RdpPath);
        var before = File.ReadAllBytes(RdpPath);
        int logins = 0;
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, (_, _, _) => { logins++; return Task.FromResult("t"); });

        await Assert.ThrowsAsync<PasswordChangedException>(() => s.CallAsync((t, _) => Task.FromResult(t)));

        Assert.Equal(0, logins);
        Assert.Equal(before, File.ReadAllBytes(RdpPath));
    }

    [Fact]
    public async Task File_vecchio_di_RdpManager_senza_i_campi_si_comporta_come_prima()
    {
        State("niko", token: null).Save(RdpPath);
        int logins = 0;
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, (_, _, _) => { logins++; return Task.FromResult("t"); });
        Assert.Equal("t", await s.CallAsync((t, _) => Task.FromResult(t)));
        Assert.Equal(1, logins);
    }

    [Fact]
    public async Task Cambio_password_con_le_connessioni_di_RdpManager_rimanda_a_RdpManager()
    {
        var handler = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("/v1/login")
            ? Json(HttpStatusCode.OK, """{"token":"tok","mustChangePassword":false}""")
            : Json(HttpStatusCode.Conflict, """{"error":"document_required","message":"serve il documento"}"""));
        using var http = new SyncHttp(Url, handler: handler);

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => http.ChangePasswordAsync("tok", "vecchio", "nuovo", default));

        Assert.Equal("document_required", ex.Code);
        Assert.Equal("Questo account ha le connessioni di RdpManager: cambia la password da RdpManager (Account e sincronizzazione), così si cifrano di nuovo anche quelle.", ex.Message);
    }

    [Fact]
    public async Task Cambio_password_aggiorna_la_password_salvata_e_il_token()
    {
        State("niko").Save(OwnPath);
        var handler = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/v1/login") => Json(HttpStatusCode.OK, """{"token":"tok-login","mustChangePassword":true}"""),
            var p when p.EndsWith("/v1/account/password") => Json(HttpStatusCode.OK, """{"etag":null,"generation":2}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var sync = new SyncService(OwnPath, 1000, handler);

        await sync.ChangePasswordAsync("password-di-niko", "password-nuova-lunga");

        var change = Assert.Single(handler.Requests, r => r.Path.EndsWith("/v1/account/password"));
        Assert.Equal("Bearer tok-login", change.Auth);
        using var body = JsonDocument.Parse(change.Body!);
        Assert.Equal(SyncCrypto.Derive("niko", "password-di-niko", 1000).AuthSecret, body.RootElement.GetProperty("currentSecret").GetString());
        Assert.Equal(SyncCrypto.Derive("niko", "password-nuova-lunga", 1000).AuthSecret, body.RootElement.GetProperty("newSecret").GetString());
        var saved = SyncState.Load(OwnPath);
        Assert.True(PasswordProtector.TryUnprotect(saved.ProtectedPassword, out var pw));
        Assert.Equal("password-nuova-lunga", pw);
        Assert.False(saved.MustChangePassword);
        Assert.False(saved.PasswordChanged);
    }
}
