using System.Net;
using System.Text.Json;
using System.Reflection;
using System.Windows.Forms;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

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

    /// <summary>
    /// Server finto: accesso del «nuovo» (token «tok-nuovo»), elenco della plancia con questo PC (STUDIO, 10.66.0.5) del
    /// proprietario dato e ALTRO (10.66.0.9) del nuovo. I PC di un account (<c>GET v1/vpn/devices</c>, pubblico): col token
    /// del nuovo quelli di <paramref name="newUser"/>, con ogni altro token (quello salvato del vecchio) quelli di
    /// <paramref name="oldUser"/> (predefinito: il proprietario).
    /// </summary>
    private static FakeHandler Server(string owner, string moveAnswer = """{"name":"STUDIO","address":"10.66.0.5/32"}""",
        HttpStatusCode moveStatus = HttpStatusCode.OK, bool mustChange = false, string? oldUser = null, string newUser = "nuovo") => new((req, _) =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/v1/login"))
            return Json(HttpStatusCode.OK, $$"""{"token":"tok-nuovo","mustChangePassword":{{(mustChange ? "true" : "false")}},"generation":1}""");
        if (path.EndsWith("/v1/vpn/overview"))
            return Json(HttpStatusCode.OK, $$"""{"devices":[{"name":"STUDIO","address":"10.66.0.5","connected":true,"owner":"{{owner}}"},{"name":"ALTRO","address":"10.66.0.9","connected":false,"owner":"nuovo"}]}""");
        if (path.EndsWith("/v1/vpn/devices") && req.Method == HttpMethod.Get)
        {
            var account = req.Headers.Authorization?.Parameter == "tok-nuovo" ? newUser : oldUser ?? owner;
            var all = new[] { ("STUDIO", "10.66.0.5", owner), ("ALTRO", "10.66.0.9", "nuovo") };
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(all
                .Where(d => string.Equals(d.Item3, account, StringComparison.OrdinalIgnoreCase))
                .Select(d => new { name = d.Item1, address = d.Item2 + "/32", publicKey = "chiave-" + d.Item1 })));
        }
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
    public async Task Cambio_utente_trova_il_PC_fra_quelli_del_vecchio_account_anche_con_la_VPN_spenta()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("vecchio");
        var net = NewBackend(handler, tunnelUp: false);

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.Equal(new AccountSwitchResult(true, "STUDIO", false), result);
        // non dall'elenco di tutta la rete (solo dentro la VPN), ma dai PC del vecchio account, col suo token salvato
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/v1/vpn/overview"));
        var mine = Assert.Single(handler.Requests, r => r.Path.EndsWith("/v1/vpn/devices") && r.Method == HttpMethod.Get);
        Assert.Equal("Bearer token-salvato", mine.Auth);
    }

    [Fact]
    public async Task Cambio_utente_col_token_del_vecchio_scaduto_rifa_l_accesso_del_vecchio_per_trovare_il_PC()
    {
        State("vecchio").Save(OwnPath);
        var handler = new FakeHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var token = req.Headers.Authorization?.Parameter;
            if (path.EndsWith("/v1/login"))
                return Json(HttpStatusCode.OK, body!.Contains("\"vecchio\"", StringComparison.Ordinal)
                    ? """{"token":"tok-vecchio","mustChangePassword":false,"generation":1}"""
                    : """{"token":"tok-nuovo","mustChangePassword":false,"generation":1}""");
            if (path.EndsWith("/v1/vpn/devices") && req.Method == HttpMethod.Get)
                return token switch
                {
                    "token-salvato" => Json(HttpStatusCode.Unauthorized, """{"error":"unauthorized","message":"scaduto"}"""),
                    "tok-vecchio" => Json(HttpStatusCode.OK, """[{"name":"STUDIO","address":"10.66.0.5/32","publicKey":"chiave"}]"""),
                    _ => Json(HttpStatusCode.OK, "[]"),
                };
            if (path.EndsWith("/sposta"))
                return Json(HttpStatusCode.OK, """{"name":"STUDIO","address":"10.66.0.5/32"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler);

        Assert.Equal(new AccountSwitchResult(true, "STUDIO", false), result);
        var oldLogin = Assert.Single(handler.Requests, r => r.Path.EndsWith("/v1/login") && r.Body!.Contains("\"vecchio\""));
        using (var login = JsonDocument.Parse(oldLogin.Body!))
            Assert.Equal(AuthOf("vecchio", "password-di-vecchio"), login.RootElement.GetProperty("password").GetString());
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("/v1/vpn/devices") && r.Auth == "Bearer tok-vecchio");
        Assert.Equal("nuovo", SyncState.Load(OwnPath).Username);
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
        var handler = Server("nuovo", oldUser: "vecchio"); // il PC risulta già del nuovo account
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
        var handler = Server("nuovo", mustChange: true, oldUser: "vecchio");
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
    public async Task Otto_chiamate_insieme_con_401_fanno_un_solo_accesso()
    {
        // come 8 pezzi di un file in parallelo quando la sessione scade: tutti col token vecchio, tutti 401 nello stesso momento
        const int Parallel = 8;
        State("utente").Save(OwnPath);
        int logins = 0;
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, async (_, _, ct) =>
        {
            Interlocked.Increment(ref logins);
            await Task.Delay(50, ct); // l'accesso vero dura (PBKDF2 e rete): gli altri devono aspettarlo, non rifarlo
            return "token-nuovo";
        });
        // barriera: nessuna chiamata riceve il 401 finché non sono arrivate tutte e 8 col token vecchio
        int arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new System.Collections.Concurrent.ConcurrentBag<string>();
        async Task<string> Part(string token, CancellationToken ct)
        {
            tokens.Add(token);
            if (token == "token-nuovo")
                return "pezzo caricato";
            if (Interlocked.Increment(ref arrived) == Parallel)
                allArrived.TrySetResult();
            await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            throw new SyncServerException(HttpStatusCode.Unauthorized, "unauthorized", "Token scaduto.");
        }

        var results = await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => Task.Run(() => s.CallAsync(Part))))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, logins);
        Assert.All(results, r => Assert.Equal("pezzo caricato", r));
        Assert.Equal(Parallel, tokens.Count(t => t == "token-salvato")); // tutte e 8 hanno davvero ricevuto il 401
        Assert.Equal(Parallel, tokens.Count(t => t == "token-nuovo")); // e tutte hanno riprovato col token dell'unico accesso
        Assert.Equal("token-nuovo", PasswordProtector.TryUnprotect(SyncState.Load(OwnPath).ProtectedToken, out var saved) ? saved : null);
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

    // ───────────── plancia (2.3.0): accesso, menu dell'account, password cambiata ─────────────

    /// <param name="tunnelUp">La VPN di questo PC è collegata (l'elenco dei PC si legge solo così, dall'indirizzo interno).</param>
    private NetworkBackend NewBackend(FakeHandler? handler = null, Func<SyncState, string, CancellationToken, Task<string>>? login = null,
        string profileAddress = "10.66.0.5", bool tunnelUp = true) =>
        new(() => "", Path.Combine(_dir, "RdpManagerVPN"), Path.Combine(_dir, "Roaming"), () => profileAddress, handler, login,
            tunnelUp: () => tunnelUp);

    private sealed class FakeHost(NetworkBackend net, string folder) : IPlanciaHost
    {
        public string StatusText => "Non connesso";
        public MarshmallowMood Mood => MarshmallowMood.Triste;
        public VpnStatus? Details => null;
        public string MyAddress => "";
        public bool IsOn => false;
        public bool CanToggle => false;
        public void ToggleConnection() { }
        public ReleaseInfo? AvailableUpdate => null;
        public bool UpdateInProgress => false;
        public UpdateStep? UpdateProgress => null;
        public bool JustUpdated => false;
        public void DismissJustUpdated() { }
        public void InstallUpdate() { }
        public void CheckForUpdatesIfStale() { }
        public string ServerGuess => "https://sync.example.com:8443";
        public NetworkWatcher Watcher { get; } = new(net, Path.Combine(folder, "nomi.txt"), folder);
        public bool ExitWanted => false;
        public VpnExitState ExitState => VpnExitState.Spenta;
        public void SetExit(bool on) { }
        public int SendFiles(VpnDashboardRow row, IReadOnlyList<string> files) => files.Count;
        public event EventHandler? Changed { add { } remove { } }
    }

    private PlanciaForm NewPlancia(NetworkBackend net) => new(new FakeHost(net, _dir), net) { Size = new Size(1000, 660) };

    private static IEnumerable<Control> All(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(All(c)));

    private static readonly MethodInfo GetState = typeof(Control).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(m => m.Name == "GetState" && m.GetParameters() is [{ ParameterType.IsEnum: true }]);

    /// <summary>Visibile per scelta del programma (Control.Visible è falso finché la finestra non è mostrata).</summary>
    private static bool Wanted(Control c) => (bool)GetState.Invoke(c, [Enum.ToObject(GetState.GetParameters()[0].ParameterType, 0x2)])!;

    private static bool ReallyVisible(Control c)
    {
        for (Control? x = c; x is not null; x = x.Parent)
            if (!Wanted(x) && x is not Form)
                return false;
        return true;
    }

    private static void AssertDrawsWithoutOverlap(Control root)
    {
        _ = root.Handle;
        foreach (var c in All(root).Reverse()) // senza il ciclo dei messaggi i ricalcoli rimandati si fanno a mano, dal basso
            c.PerformLayout();
        root.PerformLayout();
        if (root is Form { AutoSize: true } form) // la finestra si adatta da sola quando gira il ciclo dei messaggi: qui si fa a mano
            form.ClientSize = new Size(form.Controls.Cast<Control>().Max(c => c.Left + c.PreferredSize.Width),
                form.Controls.Cast<Control>().Max(c => c.Top + c.PreferredSize.Height));
        root.PerformLayout();
        foreach (var parent in new[] { root }.Concat(All(root)).Where(c => c.Controls.Count > 0))
        {
            var kids = parent.Controls.Cast<Control>().Where(ReallyVisible).ToList();
            for (int i = 0; i < kids.Count; i++)
            {
                var inside = new Rectangle(Point.Empty, parent.ClientSize);
                Assert.True(inside.Contains(kids[i].Bounds), $"«{kids[i].Text}» ({kids[i].GetType().Name}) esce da «{parent.GetType().Name}»: {kids[i].Bounds} in {inside}");
                for (int j = i + 1; j < kids.Count; j++)
                    Assert.False(kids[i].Bounds.IntersectsWith(kids[j].Bounds),
                        $"«{kids[i].Text}» ({kids[i].Bounds}) si sovrappone a «{kids[j].Text}» ({kids[j].Bounds}) in {parent.GetType().Name}");
            }
        }
    }

    [Fact]
    public void Senza_account_la_plancia_mostra_l_accesso()
    {
        using var form = NewPlancia(NewBackend());

        Assert.True(Wanted(form.AccountPanel));
        Assert.False(Wanted(form.AccountButton));
        var texts = All(form.AccountPanel).Select(c => c.Text).ToList();
        Assert.Contains("Server", texts);
        Assert.Contains("Utente", texts);
        Assert.Contains("Password", texts);
        Assert.Contains("Accedi", texts);
        Assert.Contains("Registrati…", texts);
        Assert.Equal(3, All(form.AccountPanel).OfType<TextBox>().Count());
        Assert.Equal("https://sync.example.com:8443", form.AccountPanel.Server);
        var view = PlanciaText.AccountView(new VpnAccount(VpnAccountSource.None, new SyncState()), passwordChanged: false);
        Assert.True(view.ShowSignIn);
        Assert.Empty(view.MenuItems);
    }

    [Fact]
    public void Amministrazione_senza_account_e_disattivata_col_suggerimento()
    {
        using var form = NewPlancia(NewBackend());

        Assert.Equal("Amministrazione", form.AdminButton.Text);
        Assert.True(Wanted(form.AdminButton)); // c'è, ma non si preme
        Assert.False(form.AdminButton.Enabled);
        Assert.Equal("Accedi all'account per aprire l'amministrazione", form.AdminHint);
        Assert.Equal(form.AdminHint, form.AdminButton.AccessibleDescription);
    }

    [Fact]
    public void Amministrazione_con_l_account_si_preme()
    {
        State("utente").Save(OwnPath);
        using var form = NewPlancia(NewBackend());

        Assert.True(form.AdminButton.Enabled);
        Assert.Equal(WebAdmin.ButtonTip, form.AdminHint);
    }

    [Fact]
    public void Amministrazione_con_la_VPN_spenta_e_disattivata_col_suggerimento()
    {
        State("utente").Save(OwnPath);
        using var form = NewPlancia(NewBackend(tunnelUp: false));

        Assert.False(form.AdminButton.Enabled);
        Assert.Equal("Si apre solo con la VPN accesa", form.AdminHint);
        Assert.Equal(form.AdminHint, form.AdminButton.AccessibleDescription);
    }

    [Fact]
    public async Task Plancia_con_la_VPN_spenta_niente_elenco_e_niente_riepilogo_poi_con_la_VPN_l_elenco()
    {
        State("utente").Save(OwnPath);
        bool up = false;
        // due PC spenti: l'occhiata dell'icona non prova a chiedere «info» a nessuno
        var handler = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("/v1/vpn/overview")
            ? Json(HttpStatusCode.OK, """{"devices":[{"name":"STUDIO","address":"10.66.0.5","connected":false},{"name":"ALTRO","address":"10.66.0.9","connected":false}]}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var net = new NetworkBackend(() => "", Path.Combine(_dir, "RdpManagerVPN"), Path.Combine(_dir, "Roaming"), () => "10.66.0.5",
            handler, tunnelUp: () => up);
        using var form = NewPlancia(net);

        await form.LoadDevicesAsync(userAsked: false);

        Assert.Equal("L'elenco dei PC si vede solo con la VPN accesa: premi «Connetti».", form.ListMessage);
        Assert.Equal("", form.SummaryText);
        Assert.Equal(0, form.RowCount);

        up = true; // «Connetti»: il tunnel si collega
        await form.LoadDevicesAsync(userAsked: false);

        Assert.Equal(2, form.RowCount);
        Assert.Equal("0 di 2 PC in linea", form.SummaryText);
    }

    [Fact]
    public void Il_menu_dell_account_non_ha_Esci()
    {
        State("mario").Save(OwnPath);
        using var form = NewPlancia(NewBackend());

        Assert.False(Wanted(form.AccountPanel));
        Assert.True(Wanted(form.AccountButton));
        Assert.Equal(["Cambia utente…", "Cambia password…"], form.AccountMenu.Items.Cast<ToolStripItem>().Select(i => i.Text).ToArray());
        Assert.DoesNotContain(form.AccountMenu.Items.Cast<ToolStripItem>(), i => i.Text.Contains("Esci", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("mario", form.AccountButton.Text);
        Assert.Equal(["Cambia utente…", "Cambia password…"], PlanciaText.AccountView(VpnAccount.Resolve(OwnPath, RdpPath), false).MenuItems);
    }

    [Fact]
    public async Task Password_cambiata_mostra_l_accesso_con_il_messaggio()
    {
        var st = State("mario", token: null);
        st.PasswordChanged = true;
        st.Save(OwnPath);
        using var form = NewPlancia(NewBackend());

        await form.LoadDevicesAsync(userAsked: false); // la sessione ferma risponde subito, senza rete

        Assert.True(Wanted(form.AccountPanel));
        Assert.Contains("La password è cambiata: accedi con quella nuova", form.AccountPanel.Notice);
        Assert.Equal("mario", form.AccountPanel.User);
        Assert.False(Wanted(form.AccountButton));
    }

    [Fact]
    public void Il_messaggio_di_password_cambiata_nomina_RdpManager_se_l_account_e_il_suo()
    {
        State("niko").Save(RdpPath);
        var view = PlanciaText.AccountView(VpnAccount.Resolve(OwnPath, RdpPath), passwordChanged: true);
        Assert.True(view.ShowSignIn);
        Assert.StartsWith("La password è cambiata: accedi con quella nuova", view.Notice);
        Assert.Contains("RdpManager", view.Notice);
    }

    [Fact]
    public async Task Il_fumetto_della_password_cambiata_parte_una_volta_sola()
    {
        var st = State("niko", token: null);
        st.PasswordChanged = true;
        st.Save(RdpPath);
        var net = NewBackend();
        var messages = new List<string>();
        net.PasswordStopped += messages.Add;

        for (int i = 0; i < 3; i++)
            await Assert.ThrowsAsync<PasswordChangedException>(() => net.GetDevicesAsync());

        Assert.Single(messages);
        Assert.Equal(PasswordChangedException.RdpManagerMessage, messages[0]);
    }

    [Fact]
    public async Task Sessione_ferma_riparte_quando_RdpManager_rifa_l_accesso()
    {
        var st = State("niko", token: null);
        st.PasswordChanged = true;
        st.Save(RdpPath);
        int logins = 0;
        var handler = Server("niko");
        var net = NewBackend(handler, (_, _, _) => { logins++; return Task.FromResult("tok-rdp"); });
        await Assert.ThrowsAsync<PasswordChangedException>(() => net.GetDevicesAsync());
        net.Reload(); // il file di RdpManager non è cambiato: resta ferma, senza nuovi tentativi
        await Assert.ThrowsAsync<PasswordChangedException>(() => net.GetDevicesAsync());
        Assert.Equal(0, logins);

        State("niko", token: null).Save(RdpPath); // l'utente ha rifatto l'accesso in RdpManager: segni a posto
        net.Reload();
        var devices = await net.GetDevicesAsync();

        Assert.NotNull(devices);
        Assert.NotEmpty(devices);
        Assert.Equal(1, logins);
        await net.GetDevicesAsync();
        Assert.Equal(1, logins);
    }

    [Fact]
    public async Task Sessione_ferma_riparte_dopo_l_accesso_con_lo_stesso_utente()
    {
        var st = State("mario", token: null);
        st.PasswordChanged = true;
        st.Save(OwnPath);
        int logins = 0;
        var handler = Server("mario");
        var net = NewBackend(handler, (_, _, _) => { logins++; return Task.FromResult("tok-auto"); });
        await Assert.ThrowsAsync<PasswordChangedException>(() => net.GetDevicesAsync());

        var result = await net.SwitchUserAsync(Url, "mario", "password-nuova");
        Assert.False(result.Moved);
        await net.GetDevicesAsync();

        Assert.Equal(0, logins); // il token dell'accesso appena fatto basta
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        var saved = SyncState.Load(OwnPath);
        Assert.False(saved.PasswordChanged);
        Assert.False(saved.CredentialsRejected);
    }

    [Fact]
    public async Task Cambio_utente_con_la_password_salvata_cambiata_non_sposta_e_lo_dice()
    {
        var st = State("vecchio");
        st.PasswordChanged = true;
        st.Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var handler = Server("vecchio");
        var net = NewBackend(handler);

        var ex = await Assert.ThrowsAsync<PasswordChangedException>(() => net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo"));

        Assert.Equal("La password di vecchio è cambiata: accedi prima con quella nuova (stesso utente), poi potrai passare a un altro account.", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));
    }

    [Fact]
    public async Task Cambio_utente_usa_l_indirizzo_del_profilo_anche_con_la_VPN_spenta()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("vecchio");
        var net = NewBackend(handler, profileAddress: "10.66.0.5/32"); // l'interfaccia viva non c'è: myAddress è vuoto

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.True(result.Moved);
        Assert.Equal("nuovo", net.Account.Username);
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("/sposta"));
    }

    [Fact]
    public async Task Cambio_utente_senza_profilo_non_ha_niente_da_spostare()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("vecchio");
        var net = NewBackend(handler, profileAddress: "");

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.False(result.Moved);
        Assert.Equal("nuovo", SyncState.Load(OwnPath).Username);
    }

    [Fact]
    public async Task Cambio_password_con_account_di_RdpManager_non_chiama_il_server()
    {
        State("niko").Save(RdpPath);
        var handler = Server("niko");
        var net = NewBackend(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => net.ChangePasswordAsync("password-di-niko", "password-nuova-lunga"));

        Assert.Contains("RdpManager", ex.Message);
        Assert.Contains("Account e sincronizzazione", ex.Message);
        Assert.Empty(handler.Requests);
        Assert.Contains("RdpManager", PlanciaText.ChangePasswordFromRdpManager);
    }

    [Fact]
    public async Task Cambio_password_dalla_plancia_riapre_la_sessione_con_la_password_nuova()
    {
        State("mario").Save(OwnPath);
        var handler = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/v1/login") => Json(HttpStatusCode.OK, """{"token":"tok-login","mustChangePassword":true}"""),
            var p when p.EndsWith("/v1/account/password") => Json(HttpStatusCode.OK, """{"etag":null,"generation":2}"""),
            var p when p.EndsWith("/v1/vpn/overview") => Json(HttpStatusCode.OK, """{"devices":[{"name":"STUDIO","address":"10.66.0.5","connected":true,"owner":"mario"}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var net = NewBackend(handler);

        await net.ChangePasswordAsync(null, "password-nuova-lunga"); // «Scegli la tua password»: l'attuale è quella salvata
        await net.GetDevicesAsync();

        var saved = SyncState.Load(OwnPath);
        Assert.False(saved.MustChangePassword);
        Assert.True(PasswordProtector.TryUnprotect(saved.ProtectedPassword, out var pw));
        Assert.Equal("password-nuova-lunga", pw);
    }

    [Fact]
    public void I_dialoghi_nuovi_si_disegnano_senza_sovrapposizioni()
    {
        Task Noop(string a, string b, string c, string? d, CancellationToken e) => Task.CompletedTask;
        Task NoopPw(string? a, string b, CancellationToken c) => Task.CompletedTask;
        foreach (var mode in Enum.GetValues<AccountDialogMode>())
        {
            using var form = new SignInForm(mode, "https://sync.example.com:8443", "mario", Noop);
            AssertDrawsWithoutOverlap(form);
            form.ShowRegister(true);
            AssertDrawsWithoutOverlap(form);
        }
        foreach (var mustChoose in new[] { false, true })
        {
            using var form = new ChangePasswordForm(mustChoose, NoopPw);
            AssertDrawsWithoutOverlap(form);
        }
        using var panel = new SignInPanel { Size = new Size(900, 420), Notice = PlanciaText.SignInNotice }; // misure fisse: vale su ogni schermo
        AssertDrawsWithoutOverlap(panel);
    }

    [Fact]
    public void Scegli_la_tua_password_non_chiede_quella_attuale()
    {
        using var choose = new ChangePasswordForm(true, (_, _, _) => Task.CompletedTask);
        using var change = new ChangePasswordForm(false, (_, _, _) => Task.CompletedTask);

        Assert.Equal("Scegli la tua password", choose.Text);
        Assert.Equal(2, All(choose).OfType<TextBox>().Count());
        Assert.Equal("Cambia password", change.Text);
        Assert.Equal(3, All(change).OfType<TextBox>().Count());
    }

    // ───────────── correzioni del controllo: riconoscere il PC, messaggio onesto, segui RdpManager ─────────────

    private static FakeHandler ServerWith(string deviceName, string address, string owner) => new((req, _) =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/v1/login"))
            return Json(HttpStatusCode.OK, """{"token":"tok-nuovo","mustChangePassword":false,"generation":1}""");
        if (path.EndsWith("/v1/vpn/overview"))
            return Json(HttpStatusCode.OK, $$"""{"devices":[{"name":"{{deviceName}}","address":"{{address}}","connected":true,"owner":"{{owner}}"}]}""");
        // i PC di un account: col token del nuovo nessuno (il PC è del proprietario dato), col token salvato del vecchio questo
        if (path.EndsWith("/v1/vpn/devices") && req.Method == HttpMethod.Get)
            return Json(HttpStatusCode.OK, req.Headers.Authorization?.Parameter == "tok-nuovo"
                ? "[]"
                : $$"""[{"name":"{{deviceName}}","address":"{{address}}/32","publicKey":"chiave"}]""");
        if (path.EndsWith("/sposta"))
            return Json(HttpStatusCode.OK, $$"""{"name":"{{deviceName}}","address":"{{address}}/32"}""");
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    [Fact]
    public async Task Cambio_utente_con_profilo_illeggibile_usa_l_ultimo_indirizzo_ricordato()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("vecchio");
        var net = NewBackend(handler, profileAddress: "");
        net.RememberAddress("10.66.0.5"); // visto sulla scheda in una sessione di prima

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.True(result.Moved);
        Assert.Equal("STUDIO", result.DeviceName);
    }

    [Fact]
    public async Task Cambio_utente_senza_indirizzi_trova_il_PC_per_nome()
    {
        State("vecchio").Save(OwnPath);
        var name = VpnProvisioning.SafeName(Environment.MachineName);
        var handler = ServerWith(name, "10.66.0.99", "vecchio");
        var net = NewBackend(handler, profileAddress: "");

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.True(result.Moved);
        Assert.False(result.PcNotFound);
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("/v1/vpn/devices/" + Uri.EscapeDataString(name) + "/sposta"));
    }

    [Fact]
    public async Task Cambio_utente_l_indirizzo_del_profilo_vale_piu_di_quello_ricordato()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("vecchio"); // STUDIO 10.66.0.5 è del vecchio; ALTRO 10.66.0.9 è già del nuovo
        var net = NewBackend(handler, profileAddress: "10.66.0.5");
        net.RememberAddress("10.66.0.9");

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.Equal("STUDIO", result.DeviceName);
    }

    [Fact]
    public async Task Cambio_utente_con_PC_non_riconosciuto_lo_dice_senza_dire_Fatto()
    {
        State("vecchio").Save(OwnPath);
        var handler = ServerWith("ALTRO-PC-NOME", "10.66.0.50", "vecchio");
        var net = NewBackend(handler, profileAddress: "10.66.0.77");

        var result = await net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo");

        Assert.False(result.Moved);
        Assert.True(result.PcNotFound);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        var text = PlanciaText.SwitchDoneText(result, "nuovo", "vecchio");
        Assert.Equal("Ora usi l'account «nuovo». Questo PC non l'ho trovato nella rete di vecchio: se c'era, toglilo da lì.", text);
        Assert.DoesNotContain("Fatto", text);
        Assert.StartsWith("Fatto", PlanciaText.SwitchDoneText(new AccountSwitchResult(true, "STUDIO", false), "nuovo", "vecchio"));
    }

    [Fact]
    public async Task Password_salvata_rifiutata_si_rifiuta_prima_di_ogni_chiamata_e_a_prescindere_dal_PC()
    {
        var st = State("vecchio");
        st.CredentialsRejected = true;
        st.Save(OwnPath);
        var handler = ServerWith("ALTRO", "10.66.0.50", "vecchio"); // il PC non si riconoscerebbe nemmeno
        var net = NewBackend(handler, profileAddress: "");

        await Assert.ThrowsAsync<PasswordChangedException>(() => net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo"));

        Assert.Empty(handler.Requests); // nemmeno l'accesso al nuovo account
        Assert.Equal("vecchio", SyncState.Load(OwnPath).Username);
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_sposta_il_PC_e_poi_toglie_quello_proprio()
    {
        State("niko").Save(RdpPath);
        State("mario").Save(OwnPath);
        var rdpBefore = File.ReadAllBytes(RdpPath);
        var handler = Server("mario"); // STUDIO (10.66.0.5, questo PC) è ancora dell'account proprio «mario»
        var net = NewBackend(handler);

        Assert.True(net.CanFollowRdpManager);
        Assert.Contains(PlanciaText.FollowRdpManagerItem, PlanciaText.AccountView(net.Account, false, canFollowRdpManager: true).MenuItems);
        Assert.DoesNotContain(PlanciaText.FollowRdpManagerItem, PlanciaText.AccountView(net.Account, false).MenuItems);
        var result = await net.FollowRdpManagerAsync();

        // Accesso all'account di RdpManager con la sua password salvata, poi lo spostamento col segreto dell'account lasciato.
        var login = Assert.Single(handler.Requests, r => r.Path.EndsWith("/v1/login"));
        using (var body = JsonDocument.Parse(login.Body!))
        {
            Assert.Equal("niko", body.RootElement.GetProperty("username").GetString());
            Assert.Equal(AuthOf("niko", "password-di-niko"), body.RootElement.GetProperty("password").GetString());
        }
        var move = Assert.Single(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.Equal("Bearer tok-nuovo", move.Auth);
        Assert.EndsWith("/v1/vpn/devices/STUDIO/sposta", move.Path);
        using (var body = JsonDocument.Parse(move.Body!))
        {
            Assert.Equal("mario", body.RootElement.GetProperty("fromUsername").GetString());
            Assert.Equal(AuthOf("mario", "password-di-mario"), body.RootElement.GetProperty("fromSecret").GetString());
        }
        Assert.Equal(new AccountSwitchResult(true, "STUDIO", false), result);

        // Solo dopo lo spostamento: account.sync messo da parte, da qui vale l'account di RdpManager (il suo file non si scrive).
        Assert.Equal(VpnAccountSource.RdpManager, net.Account.Source);
        Assert.Equal("niko", net.Account.Username);
        Assert.False(File.Exists(OwnPath));
        Assert.Equal("mario", SyncState.Load(PreviousPath).Username);
        Assert.Equal(rdpBefore, File.ReadAllBytes(RdpPath));
        Assert.False(net.CanFollowRdpManager);
        Assert.Equal("Fatto: ora segui l'account di RdpManager («niko») e questo PC è passato lì (il PC «STUDIO», con tutto l'indirizzo).",
            PlanciaText.FollowDoneText(result, "niko", "mario"));
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_con_lo_spostamento_rifiutato_non_cambia_niente()
    {
        State("niko").Save(RdpPath);
        State("mario").Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var net = NewBackend(Server("mario", """{"error":"name_taken","message":"Nell'account c'è già un PC con questo nome."}""", HttpStatusCode.Conflict));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => net.FollowRdpManagerAsync());

        Assert.Equal("name_taken", ex.Code);
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));
        Assert.Equal(VpnAccountSource.Own, net.Account.Source);
        Assert.Equal("mario", net.Account.Username);
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_con_la_password_di_RdpManager_rifiutata_non_cambia_niente()
    {
        State("niko").Save(RdpPath);
        State("mario").Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.Unauthorized, """{"error":"invalid_credentials","message":"no"}"""));
        var net = NewBackend(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => net.FollowRdpManagerAsync());

        Assert.Equal(AccountSwitch.RdpManagerPasswordRefusedMessage, ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));

        // Già segnata come cambiata da RdpManager: non si prova nemmeno (conterebbe nei limiti del server).
        var rdp = State("niko");
        rdp.PasswordChanged = true;
        rdp.Save(RdpPath);
        handler.Requests.Clear();
        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => net.FollowRdpManagerAsync());
        Assert.Equal(AccountSwitch.RdpManagerPasswordRefusedMessage, ex.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_con_la_password_dell_account_lasciato_rifiutata_lo_dice()
    {
        State("niko").Save(RdpPath);
        State("mario").Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var net = NewBackend(Server("mario", """{"error":"invalid_credentials","message":"Utente o password sbagliati."}""", HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<PasswordChangedException>(() => net.FollowRdpManagerAsync());

        Assert.Equal(PlanciaText.CannotSwitchMessage("mario"), ex.Message);
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_con_PC_non_riconosciuto_lo_dice_senza_dire_Fatto()
    {
        State("niko").Save(RdpPath);
        State("mario").Save(OwnPath);
        var handler = ServerWith("ALTRO-PC-NOME", "10.66.0.50", "mario");
        var net = NewBackend(handler, profileAddress: "10.66.0.77");

        var result = await net.FollowRdpManagerAsync();

        Assert.False(result.Moved);
        Assert.True(result.PcNotFound);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/sposta"));
        Assert.Equal(VpnAccountSource.RdpManager, net.Account.Source);
        var text = PlanciaText.FollowDoneText(result, "niko", "mario");
        Assert.Equal("Ora segui l'account di RdpManager («niko»). Questo PC non l'ho trovato nella rete di mario: se c'era, toglilo da lì.", text);
        Assert.DoesNotContain("Fatto", text);
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_dello_stesso_utente_non_chiama_il_server()
    {
        State("niko").Save(RdpPath);
        State("niko").Save(OwnPath);
        var handler = Server("niko");
        var net = NewBackend(handler);

        var result = await net.FollowRdpManagerAsync();

        Assert.Empty(handler.Requests);
        Assert.False(result.Moved);
        Assert.Equal(VpnAccountSource.RdpManager, net.Account.Source);
        Assert.Equal("Fatto: ora segui l'account di RdpManager («niko»).", PlanciaText.FollowDoneText(result, "niko", "niko"));
    }

    [Fact]
    public async Task Segui_l_account_di_RdpManager_con_il_file_bloccato_dopo_lo_spostamento_dice_di_rifarlo()
    {
        State("niko").Save(RdpPath);
        State("mario").Save(OwnPath);
        var net = NewBackend(Server("mario"));

        InvalidOperationException ex;
        using (new FileStream(OwnPath, FileMode.Open, FileAccess.Read, FileShare.Read)) // account.sync non si può spostare
            ex = await Assert.ThrowsAsync<InvalidOperationException>(() => net.FollowRdpManagerAsync());

        Assert.Contains("Il PC «STUDIO» è già passato all'account «niko»", ex.Message);
        Assert.Contains("Rifai «Segui l'account di RdpManager»", ex.Message);
        Assert.Equal("mario", SyncState.Load(OwnPath).Username);
        Assert.Equal(VpnAccountSource.Own, net.Account.Source);
    }

    [Fact]
    public async Task Cambio_utente_con_not_found_non_dice_Fatto()
    {
        State("vecchio").Save(OwnPath);
        var handler = Server("terzo", """{"error":"not_found","message":"PC non trovato nel vecchio account."}""", HttpStatusCode.NotFound,
            oldUser: "vecchio"); // il PC è di un terzo account: né fra i PC del vecchio né fra quelli del nuovo

        var result = await AccountSwitch.RunAsync(
            VpnAccount.Resolve(OwnPath, RdpPath), Url, "nuovo", "password-di-nuovo", "10.66.0.5", OwnPath, handler);

        Assert.False(result.Moved);
        Assert.True(result.PcNotFound);
        Assert.DoesNotContain("Fatto", PlanciaText.SwitchDoneText(result, "nuovo", "vecchio"));
        Assert.Equal("nuovo", SyncState.Load(OwnPath).Username);
    }

    [Fact]
    public async Task Cambio_utente_con_il_segreto_vecchio_rifiutato_dallo_spostamento_non_cambia_niente_e_lo_dice()
    {
        State("vecchio").Save(OwnPath);
        var before = File.ReadAllBytes(OwnPath);
        var net = NewBackend(Server("vecchio", """{"error":"invalid_credentials","message":"Utente o password sbagliati."}""", HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<PasswordChangedException>(() => net.SwitchUserAsync(Url, "nuovo", "password-di-nuovo"));

        Assert.Equal(PlanciaText.CannotSwitchMessage("vecchio"), ex.Message);
        Assert.Equal(before, File.ReadAllBytes(OwnPath));
        Assert.False(File.Exists(PreviousPath));
    }

    [Fact]
    public void Senza_account_di_RdpManager_non_si_offre_di_seguirlo()
    {
        State("mario").Save(OwnPath);
        Assert.False(NewBackend().CanFollowRdpManager);
    }

    [Fact]
    public void L_accesso_con_l_account_di_RdpManager_avverte_che_crea_un_account_a_parte()
    {
        var st = State("niko");
        st.PasswordChanged = true;
        st.Save(RdpPath);
        var view = PlanciaText.AccountView(VpnAccount.Resolve(OwnPath, RdpPath), passwordChanged: true);
        Assert.Contains("account di marshmelloVPN a parte", view.Notice);
        Assert.Contains(PlanciaText.FollowRdpManagerItem, view.Notice);
    }
}
