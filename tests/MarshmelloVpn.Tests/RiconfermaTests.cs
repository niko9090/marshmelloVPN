using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// La riconferma (rdpm-sync 1.4.0): l'icona richiede al server il profilo di questo PC un minuto dopo l'avvio e poi ogni 15
/// minuti. Se il server dà un altro indirizzo (spostato dalla plancia, o tolto per inattività e tornato) il servizio riscrive
/// la sola riga Address di vpn.conf e riaccende il tunnel; se cambia solo il nome si salva senza riaccendere; gli errori non
/// cambiano niente e la stessa riga di registro non si ripete. Server finto in-process, orologio finto, nessuna attesa vera.
/// </summary>
public sealed class RiconfermaTests : IAsyncLifetime
{
    private const int Iterations = 1000;
    private const string User = "utente";
    private const string Password = "frase segreta di prova";
    private const string Pc = "PC-AZIENDA";
    private static readonly DateTime T0 = new(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);
    private static readonly string ServerKey = WireGuardKeys.Generate().PublicKey;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-riconferma-" + Guid.NewGuid().ToString("N"));
    private readonly (string PrivateKey, string PublicKey) _keys = WireGuardKeys.Generate();
    private FakeSyncServer _server = null!;

    private string Work => Path.Combine(_dir, "lavoro");
    private string DataDir => Path.Combine(_dir, "programdata", "RdpManagerVPN");
    private string ConfPath => Path.Combine(DataDir, "vpn.conf");
    private string PublicPath => Path.Combine(DataDir, VpnPcIdentity.FileName);
    private string ChangePath => Path.Combine(DataDir, VpnAddressChange.FileName);
    private string StatePath => Path.Combine(Work, VpnReconfirmer.StateFileName);
    private string VpnJsonPath => Path.Combine(Work, "vpn.json");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(Work);
        _server = await new FakeSyncServer { ServerPublicKey = ServerKey, Endpoint = "vpn.example.com:51820" }.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string Conf(string address) =>
        "# profilo di prova\r\n[Interface]\r\nPrivateKey = " + _keys.PrivateKey + "\r\nAddress = " + address
        + " # dato dal server\r\nDNS = 10.66.0.1\r\nMTU = 1380\r\n\r\n[Peer]\r\nPublicKey = " + ServerKey
        + "\r\nEndpoint = 203.0.113.5:51820\r\nAllowedIPs = 10.66.0.0/24\r\nPersistentKeepalive = 25\r\n";

    private static async Task<string> Login(SyncState state, string password, CancellationToken ct)
    {
        var (auth, _) = SyncCrypto.Derive(state.Username, password, Iterations);
        using var http = new SyncHttp(state.ServerUrl);
        return (await http.LoginAsync(state.Username, auth, Pc, ct)).Token;
    }

    /// <summary>L'account del PC, salvato come lo salva «Accedi…» (password e token cifrati).</summary>
    private async Task SignInAsync()
    {
        using var sync = new SyncService(VpnAccount.OwnStatePath(Work), Iterations);
        await sync.RegisterAsync(_server.Url, User, Password, null);
        await sync.SignInAsync(_server.Url, User, Password);
    }

    /// <summary>Il profilo dell'utente (vpn.json) nato dalla registrazione, con la stessa chiave di vpn.conf.</summary>
    private void SaveVpnJson(string address, string name = Pc, bool fromServer = true)
    {
        new VpnProfile
        {
            PrivateKeyProtected = PasswordProtector.Protect(_keys.PrivateKey), Address = address, PcName = name,
            ServerPublicKey = ServerKey, Endpoint = "vpn.example.com:51820", LanEndpointAsked = fromServer,
        }.Save(VpnJsonPath);
    }

    private sealed class Adapter(List<string> addresses, byte[] block, Func<DateTime> now, Func<bool>? serverAnswers = null) : INtAdapter
    {
        public void SetConfiguration(byte[] b) { }
        public void AddAddress(IPAddress ip, int prefix) => addresses.Add(ip + "/" + prefix);
        public void AddRoute(IPAddress network, int prefix) { }
        public void Up() { }

        public byte[]? GetConfiguration()
        {
            var b = (byte[])block.Clone(); // handshake di 5 secondi fa: il tunnel funziona; se il server non risponde, nessuno
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(80 + 120),
                serverAnswers?.Invoke() == false ? 0 : now().AddSeconds(-5).ToFileTimeUtc());
            return b;
        }

        public void Dispose() { }
    }

    private sealed class Driver(Func<INtAdapter> make) : INtDriver
    {
        public INtAdapter Create(string name, string tunnelType) => make();
    }

    /// <summary>Il servizio (supervisore e file del servizio) e l'icona (riconferma con l'account vero sul server finto).</summary>
    private sealed class Rig
    {
        public DateTime Now = T0;
        public readonly List<string> TunnelAddresses = [];
        public readonly List<string> ServiceLog = [];
        public readonly List<string> TrayLog = [];
        public bool TunnelUp = true;
        public bool ServerAnswers = true;  // il server riconosce la chiave: handshake
        public bool DriverWorks = true;    // il tunnel si accende
        public bool Refused;               // lo stato del servizio: il relay passa ma il server non accetta il PC (nonaccettato=1)
        public int Told;                   // quante volte l'icona ha mostrato «Questo PC non è più nella rete»
        public ClientSupervisor Service = null!;
        public ProfileAddressUpdater Files = null!;
        public NetworkBackend Net = null!;
        public VpnReconfirmer Tray = null!;

        /// <summary>Un passo del servizio (ogni 2 secondi), come in ClientServiceHost.</summary>
        public void ServiceTick()
        {
            Service.Tick();
            Files.Publish(Service.ActiveProfile, Now);
        }

        /// <summary>Il tempo passa: il servizio fa i suoi passi, l'icona guarda se è ora della riconferma.</summary>
        public async Task RunAsync(TimeSpan time)
        {
            var end = Now + time;
            while (Now < end)
            {
                ServiceTick();
                await Tray.TickAsync();
                Now += TimeSpan.FromSeconds(2);
            }
        }
    }

    private async Task<Rig> StartAsync(string address = "10.66.0.2/32", bool signIn = true, bool vpnJson = true, bool check = false)
    {
        _server.AddPeer(new FakeSyncServer.Peer(User, Pc, _keys.PublicKey, address));
        if (signIn)
            await SignInAsync();
        if (vpnJson)
            SaveVpnJson(address);
        File.WriteAllText(ConfPath, Conf(address));
        var rig = new Rig();
        var cfg = ClientProfile.Check(Conf(address)).Config!;
        var block = WireGuardNtStructs.BuildConfiguration(cfg, IPAddress.Loopback);
        var runner = new VpnTunnelRunner(new Driver(() => rig.DriverWorks
            ? new Adapter(rig.TunnelAddresses, block, () => rig.Now, () => rig.ServerAnswers)
            : throw new VpnException("Il driver di WireGuard non risponde.")), _ => IPAddress.Loopback);
        rig.Files = new ProfileAddressUpdater(ChangePath, PublicPath, () => ClientProfile.Load([ConfPath]), rig.ServiceLog.Add,
            writeProfile: File.WriteAllText, writePublic: File.WriteAllText);
        rig.Service = new ClientSupervisor(runner, () => ClientProfile.Load([ConfPath]), () => new ClientSettings(), () => rig.Now,
            rig.ServiceLog.Add, () => [IPAddress.Parse("192.0.2.50")], profileChanged: rig.Files.ApplyPending);
        // l'elenco dei PC si legge dall'indirizzo interno con la VPN collegata: qui è lo stesso server finto
        rig.Net = new NetworkBackend(() => "", Work, Path.Combine(_dir, "appdata"), login: Login,
            tunnelUp: () => rig.TunnelUp, insideUrl: _server.Url);
        NewTray(rig, check);
        rig.ServiceTick(); // il servizio accende il tunnel e pubblica la parte pubblica del profilo
        if (signIn)
            await rig.Net.GetDevicesAsync(); // l'occhiata dell'icona all'elenco dei PC
        return rig;
    }

    /// <summary>L'icona (di nuovo, come dopo un riavvio): la riconferma, che guarda l'elenco dei PC quando arriva.</summary>
    private void NewTray(Rig rig, bool check)
    {
        if (rig.Tray is not null)
            rig.Net.DevicesLoaded -= rig.Tray.ObserveDevices;
        rig.Tray = new VpnReconfirmer(() => rig.Now,
            () => File.Exists(PublicPath) ? VpnPcIdentity.Parse(File.ReadAllText(PublicPath)) : null,
            () => rig.Net.Account.SignedIn && !rig.Net.IsStopped ? rig.Net.Account : null,
            () => rig.TunnelUp, rig.Net.RequestDeviceAsync, Work, ChangePath, rig.TrayLog.Add,
            accountKeys: check ? rig.Net.AccountKeysAsync : null, notAccepted: () => rig.Refused, notInNetwork: () => rig.Told++);
        rig.Net.DevicesLoaded += rig.Tray.ObserveDevices;
    }

    private static JsonElement Body(FakeSyncServer.Request r) => JsonDocument.Parse(r.Body).RootElement;

    // ── esiti ──

    [Fact]
    public async Task IndirizzoCambiatoDallaPlancia_IlServizioRiscriveSoloAddress_ERiaccendeIlTunnelConQuelloNuovo()
    {
        var rig = await StartAsync();
        Assert.Equal(["10.66.0.2/32"], rig.TunnelAddresses);
        Assert.Equal(new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32"), VpnPcIdentity.Parse(File.ReadAllText(PublicPath)));
        var before = File.ReadAllText(ConfPath);

        _server.SetAddress(Pc, "10.66.0.9/32");
        await rig.RunAsync(TimeSpan.FromSeconds(66)); // la riconferma 1 minuto dopo l'avvio, poi il servizio la applica

        var sent = Body(Assert.Single(_server.DeviceRequests));
        Assert.Equal(Pc, sent.GetProperty("name").GetString());
        Assert.Equal(_keys.PublicKey, sent.GetProperty("publicKey").GetString());
        Assert.Equal("10.66.0.2", sent.GetProperty("address").GetString()); // senza /32
        Assert.Equal(["10.66.0.2/32", "10.66.0.9/32"], rig.TunnelAddresses); // riacceso una volta, con l'indirizzo nuovo
        Assert.Equal("10.66.0.9/32", rig.Service.ActiveProfile!.Address);
        Assert.Contains(rig.ServiceLog, l => l.Contains("10.66.0.9") && l.Contains("riaccendo"));
        Assert.Contains(rig.TrayLog, l => l.Contains("10.66.0.9"));

        // in vpn.conf cambia solo la riga Address (la chiave privata non è mai uscita: il file l'ha riscritto il servizio)
        var after = File.ReadAllText(ConfPath);
        Assert.Equal(before.Replace("Address = 10.66.0.2/32 # dato dal server", "Address = 10.66.0.9/32 # dato dal server"), after);
        Assert.False(File.Exists(ChangePath)); // richiesta consumata
        Assert.Equal("10.66.0.9/32", VpnPcIdentity.Parse(File.ReadAllText(PublicPath))!.Address);
        Assert.Equal("10.66.0.9/32", VpnProfile.Load(VpnJsonPath).Address); // anche il profilo dell'utente
        Assert.DoesNotContain(_keys.PrivateKey, File.ReadAllText(PublicPath));
        Assert.DoesNotContain(_keys.PrivateKey, File.ReadAllText(StatePath));

        // 15 minuti dopo: tutto uguale, niente da fare
        await rig.RunAsync(TimeSpan.FromMinutes(15));
        Assert.Equal(2, _server.DeviceRequests.Count);
        Assert.Equal("10.66.0.9", Body(_server.DeviceRequests[^1]).GetProperty("address").GetString());
        Assert.Equal(2, rig.TunnelAddresses.Count);
        Assert.False(File.Exists(ChangePath));
    }

    [Fact]
    public async Task SoloIlNomeCambiato_SiSalvaSenzaRiaccendere()
    {
        var rig = await StartAsync();
        var conf = File.ReadAllText(ConfPath);
        _server.Rename(Pc, "PC-UFFICIO");

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        Assert.Single(_server.DeviceRequests);
        Assert.Equal(["10.66.0.2/32"], rig.TunnelAddresses); // il tunnel non si tocca
        Assert.False(File.Exists(ChangePath));
        Assert.Equal(conf, File.ReadAllText(ConfPath));
        Assert.Equal("PC-UFFICIO", VpnProfile.Load(VpnJsonPath).PcName);
        Assert.Equal("10.66.0.2/32", VpnProfile.Load(VpnJsonPath).Address);
        Assert.Single(rig.TrayLog, l => l.Contains("PC-UFFICIO"));

        // la volta dopo si manda il nome nuovo, e non c'è più niente da dire
        await rig.RunAsync(TimeSpan.FromMinutes(15));
        Assert.Equal("PC-UFFICIO", Body(_server.DeviceRequests[^1]).GetProperty("name").GetString());
        Assert.Single(rig.TrayLog);
        Assert.Single(rig.TunnelAddresses);
    }

    [Fact]
    public async Task NessunCambio_NonFaNiente()
    {
        var rig = await StartAsync();
        await rig.RunAsync(TimeSpan.FromSeconds(62)); // la prima riconferma salva il segno «PC dell'account»
        var json = File.ReadAllText(VpnJsonPath);
        var state = File.ReadAllText(StatePath);
        var conf = File.ReadAllText(ConfPath);

        await rig.RunAsync(TimeSpan.FromMinutes(31));

        Assert.Equal(3, _server.DeviceRequests.Count);
        Assert.All(_server.DeviceRequests, r => Assert.Equal(200, r.Status));
        Assert.Equal(["10.66.0.2/32"], rig.TunnelAddresses);
        Assert.False(File.Exists(ChangePath));
        Assert.Equal(json, File.ReadAllText(VpnJsonPath));
        Assert.Equal(state, File.ReadAllText(StatePath));
        Assert.Equal(conf, File.ReadAllText(ConfPath));
        Assert.Empty(rig.TrayLog);
    }

    [Theory]
    [InlineData("key_in_use")]
    [InlineData("503")]
    [InlineData("rete")]
    public async Task ErroriDelServer_NonCambianoNiente_ELaRigaNonSiRipete(string failure)
    {
        var rig = await StartAsync();
        switch (failure)
        {
            case "key_in_use": // il PC è stato spostato in un altro account
                _server.Remove(Pc);
                _server.AddPeer(new FakeSyncServer.Peer("altro-account", "PC-ALTRO", _keys.PublicKey, "10.66.0.7/32"));
                break;
            case "503":
                _server.DevicesFailure = (HttpStatusCode.ServiceUnavailable, "vpn_unavailable");
                break;
            default:
                _server.Down = true;
                break;
        }
        var json = File.ReadAllText(VpnJsonPath);
        var conf = File.ReadAllText(ConfPath);

        await rig.RunAsync(TimeSpan.FromMinutes(32)); // tre giri: dopo 1, 16 e 31 minuti

        if (failure != "rete")
            Assert.Equal(3, _server.DeviceRequests.Count);
        Assert.Single(rig.TrayLog); // una riga sola per tre giri uguali
        Assert.Contains(failure == "rete" ? "raggiungibile" : failure == "503" ? "503" : "key_in_use", rig.TrayLog[0]);
        Assert.False(File.Exists(ChangePath));
        Assert.Equal(json, File.ReadAllText(VpnJsonPath));
        Assert.Equal(conf, File.ReadAllText(ConfPath));
        Assert.Equal(["10.66.0.2/32"], rig.TunnelAddresses);

        // il server torna: si riprende da soli, e un nuovo guasto si scrive di nuovo
        _server.Down = false;
        _server.DevicesFailure = null;
        if (failure == "key_in_use")
        {
            _server.Remove("PC-ALTRO");
            _server.AddPeer(new FakeSyncServer.Peer(User, Pc, _keys.PublicKey, "10.66.0.2/32"));
        }
        await rig.RunAsync(TimeSpan.FromMinutes(15));
        Assert.Equal(200, _server.DeviceRequests[^1].Status);
        _server.DevicesFailure = (HttpStatusCode.ServiceUnavailable, "vpn_unavailable");
        await rig.RunAsync(TimeSpan.FromMinutes(15));
        Assert.Equal(2, rig.TrayLog.Count);
    }

    [Fact]
    public async Task TokenScaduto_UnNuovoAccesso_EUnSoloNuovoTentativo()
    {
        var rig = await StartAsync();
        int logins = _server.Logins;
        _server.ExpireTokens();

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        Assert.Equal([401, 200], _server.DeviceRequests.Select(r => r.Status));
        Assert.Equal(logins + 1, _server.Logins);
        Assert.Empty(rig.TrayLog);

        // rifiutato anche col token nuovo: un solo nuovo accesso e un solo nuovo tentativo, poi si aspetta il giro dopo
        _server.DevicesAlwaysUnauthorized = true;
        _server.ExpireTokens();
        await rig.RunAsync(TimeSpan.FromMinutes(15));
        Assert.Equal([401, 200, 401, 401], _server.DeviceRequests.Select(r => r.Status));
        Assert.Equal(logins + 2, _server.Logins);
        Assert.Single(rig.TrayLog);
        Assert.Single(rig.TunnelAddresses);
    }

    [Fact]
    public async Task SenzaAccount_NonRiconferma()
    {
        var rig = await StartAsync(signIn: false);
        await rig.RunAsync(TimeSpan.FromHours(1));
        Assert.Empty(_server.DeviceRequests);
        Assert.Empty(rig.TrayLog);
        Assert.False(File.Exists(ChangePath));
    }

    [Fact]
    public async Task ProfiloMessoAManoNelServer_NonRiconferma_AncheConLAccount()
    {
        // profilo importato da un file .conf: il peer è in wg0.conf fuori dal blocco gestito, non in un account
        _server.AddManualPeer("PC-A-MANO", _keys.PublicKey, "10.66.0.40/32");
        var rig = await StartAsync(address: "10.66.0.40/32");
        _server.Remove(Pc);
        await rig.Net.GetDevicesAsync();
        await rig.RunAsync(TimeSpan.FromHours(1));
        Assert.Empty(_server.DeviceRequests);
        Assert.Equal(["10.66.0.40/32"], rig.TunnelAddresses);
    }

    [Fact]
    public async Task PcMaiVistoNellAccount_ESenzaProfiloDellaRegistrazione_NonRiconferma()
    {
        var rig = await StartAsync(vpnJson: false);
        _server.Remove(Pc); // non è (più) nell'elenco dell'account e l'icona non l'ha mai visto lì
        File.Delete(StatePath);
        await rig.Net.GetDevicesAsync();
        await rig.RunAsync(TimeSpan.FromHours(1));
        Assert.Empty(_server.DeviceRequests);
    }

    [Fact]
    public async Task PcToltoPerInattivita_TornaDaSolo_ConLoStessoIndirizzo()
    {
        var rig = await StartAsync();
        _server.Remove(Pc);
        await rig.Net.GetDevicesAsync();
        var conf = File.ReadAllText(ConfPath);

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        var back = Assert.Single(_server.Peers);
        Assert.Equal((User, Pc, _keys.PublicKey, "10.66.0.2/32"), (back.Account, back.Name, back.PublicKey, back.Address));
        Assert.Equal(201, _server.DeviceRequests[^1].Status);
        Assert.Equal(conf, File.ReadAllText(ConfPath));
        Assert.Single(rig.TunnelAddresses);
    }

    [Fact]
    public async Task PcToltoPerInattivita_IlSuoIndirizzoEOccupato_TornaConUnAltro()
    {
        var rig = await StartAsync();
        _server.Remove(Pc);
        _server.AddPeer(new FakeSyncServer.Peer(User, "PC-NUOVO", WireGuardKeys.Generate().PublicKey, "10.66.0.2/32"));

        await rig.RunAsync(TimeSpan.FromSeconds(66));

        Assert.Equal("10.66.0.3/32", _server.Peers.Single(p => p.Name == Pc).Address);
        Assert.Equal(["10.66.0.2/32", "10.66.0.3/32"], rig.TunnelAddresses);
        Assert.Equal(_keys.PublicKey, _server.Peers.Single(p => p.Name == Pc).PublicKey);
        Assert.NotEqual(_keys.PublicKey, _server.Peers.Single(p => p.Name == "PC-NUOVO").PublicKey); // l'altro PC non si tocca
    }

    [Fact]
    public async Task PcToltoDalServer_IlTunnelNonHaPiuHandshake_LaRiconfermaParteComunque()
    {
        // il caso dei 30 giorni: il server ha tolto il PC, non conosce più la sua chiave e nessun modo (UDP, LAN, relay) risponde
        var rig = await StartAsync();
        _server.Remove(Pc);
        rig.ServerAnswers = false;
        rig.TunnelUp = false;
        await rig.Net.GetDevicesAsync();

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        Assert.Equal(201, Assert.Single(_server.DeviceRequests).Status);
        Assert.Equal("10.66.0.2", Body(_server.DeviceRequests[0]).GetProperty("address").GetString());
        Assert.Equal("10.66.0.2/32", Assert.Single(_server.Peers).Address); // di nuovo nella rete, con lo stesso indirizzo
        Assert.All(rig.TunnelAddresses, a => Assert.Equal("10.66.0.2/32", a));
        Assert.False(File.Exists(ChangePath));

        await rig.RunAsync(TimeSpan.FromMinutes(15)); // e poi ogni 15 minuti, sempre senza handshake
        Assert.Equal(2, _server.DeviceRequests.Count);
        Assert.Empty(rig.TrayLog);
    }

    // ── il controllo dell'elenco (2.10.2) ──

    private const string Missing = "Questo PC non è più nell'elenco dei PC dell'account (tolto dal server): lo rimetto subito con la riconferma.";

    private int KeyChecks => _server.Requests.Count(r => r.Method == "GET" && r.Path == "/v1/vpn/devices");

    [Fact]
    public async Task Controllo_AllAvvio_LaChiaveMancaDallElenco_LoDiceELoRimette()
    {
        var rig = await StartAsync(check: true);
        _server.Remove(Pc);

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        Assert.Equal(1, KeyChecks);
        Assert.Contains(Missing, rig.TrayLog);
        Assert.Equal(201, Assert.Single(_server.DeviceRequests).Status);
        Assert.Equal("10.66.0.2/32", Assert.Single(_server.Peers).Address);
        Assert.Equal(0, rig.Told);
    }

    [Fact]
    public async Task Controllo_IlServizioDiceCheIlServerNonAccetta_SiGuardaSubito_ELaRiconfermaParteSubito()
    {
        var rig = await StartAsync(check: true);
        await rig.RunAsync(TimeSpan.FromSeconds(62)); // il primo giro: la chiave c'è
        Assert.Equal(1, KeyChecks);
        Assert.Single(_server.DeviceRequests);
        Assert.Empty(rig.TrayLog);

        await rig.RunAsync(TimeSpan.FromMinutes(4));
        _server.Remove(Pc);                            // tolto dalla plancia fra due giri
        rig.ServerAnswers = false;
        rig.TunnelUp = false;
        rig.Refused = true;                            // il servizio: il relay passa ma il server non accetta il PC
        await rig.RunAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(2, KeyChecks);                    // subito, non fra 10 minuti
        Assert.Equal(2, _server.DeviceRequests.Count);
        Assert.Equal(201, _server.DeviceRequests[^1].Status);
        Assert.Equal("10.66.0.2/32", Assert.Single(_server.Peers).Address);
        Assert.Contains(Missing, rig.TrayLog);
        Assert.Equal(0, rig.Told);

        await rig.RunAsync(TimeSpan.FromMinutes(5));   // lo stato resta lo stesso: niente altri controlli fuori tempo
        Assert.Equal(2, KeyChecks);
    }

    [Fact]
    public async Task Controllo_LaChiaveC_e_NonCambiaNiente_EPoiOgniQuindiciMinuti()
    {
        var rig = await StartAsync(check: true);
        await rig.RunAsync(TimeSpan.FromMinutes(32));
        Assert.Equal(3, KeyChecks); // 1, 16 e 31 minuti
        Assert.Empty(rig.TrayLog);
        Assert.Equal(0, rig.Told);
    }

    [Fact]
    public async Task Controllo_SenzaAccount_ColServerCheNonAccetta_UnAvvisoSolo_ESenzaRichieste()
    {
        var rig = await StartAsync(signIn: false, check: true); // vpn.json dalla registrazione: il PC viene da un account
        _server.Remove(Pc);
        rig.ServerAnswers = false;
        rig.TunnelUp = false;
        await rig.RunAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(0, rig.Told); // la VPN che non va da sola non basta: può essere la rete

        rig.Refused = true;
        await rig.RunAsync(TimeSpan.FromMinutes(40));
        Assert.Equal(1, rig.Told); // una volta sola
        Assert.Single(rig.TrayLog, l => l == "Il server non accetta più questo PC e senza account non posso rimetterlo con la riconferma. Chiedo di accedere di nuovo.");
        Assert.DoesNotContain(_server.Requests, r => r.Path.StartsWith("/v1/vpn", StringComparison.Ordinal));

        rig.Refused = false;       // la VPN torna (per esempio il PC rimesso da un altro PC dell'account)…
        rig.TunnelUp = true;
        await rig.RunAsync(TimeSpan.FromSeconds(4));
        rig.TunnelUp = false;      // …e poi il server non lo accetta di nuovo: l'avviso torna
        rig.Refused = true;
        await rig.RunAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2, rig.Told);
    }

    [Fact]
    public async Task Controllo_PasswordCambiata_ColServerCheNonAccetta_UnAvvisoSolo()
    {
        var now = T0;
        var told = 0;
        var refused = false;
        var log = new List<string>();
        var identity = new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32");
        var account = new VpnAccount(VpnAccountSource.Own, new SyncState { ServerUrl = "https://server.example.com:8443", Username = User });
        var r = new VpnReconfirmer(() => now, () => identity, () => account, () => false,
            (_, _, _, _) => throw new PasswordChangedException(PasswordChangedException.OwnMessage), Work, ChangePath, log.Add,
            accountKeys: _ => throw new PasswordChangedException(PasswordChangedException.OwnMessage),
            notAccepted: () => refused, notInNetwork: () => told++);
        r.ObserveDevices([new VpnDashboardDevice("PC-ALTRO", "10.66.0.9", true, null, "dev-1", User)]);

        for (; now - T0 < TimeSpan.FromMinutes(2); now += TimeSpan.FromSeconds(2))
            await r.TickAsync();
        Assert.Equal(0, told); // la password non vale più, ma niente dice che il PC sia fuori
        Assert.Contains("Controllo dell'elenco dei PC sospeso: " + PasswordChangedException.OwnMessage, log);

        refused = true;
        for (; now - T0 < TimeSpan.FromMinutes(40); now += TimeSpan.FromSeconds(2))
            await r.TickAsync();
        Assert.Equal(1, told);
        Assert.Single(log, l => l.EndsWith("Chiedo di accedere di nuovo.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Controllo_PcMessoAManoNelServer_NonSiControlla_ENessunAvviso()
    {
        var rig = await StartAsync(check: true);
        _server.Remove(Pc);
        _server.AddManualPeer(Pc, _keys.PublicKey, "10.66.0.2/32");
        await rig.Net.GetDevicesAsync();
        rig.Refused = true;
        await rig.RunAsync(TimeSpan.FromMinutes(20));
        Assert.Empty(_server.DeviceRequests);
        Assert.DoesNotContain(Missing, rig.TrayLog);
        Assert.Equal(0, rig.Told);
    }

    [Fact]
    public async Task Controllo_SenzaElenco_EPcMaiVistoInUnAccount_NessunaRichiestaOgniDieciSecondi()
    {
        // senza l'elenco di tutti i PC, e senza niente che dica che il PC viene da un account, non si sa se è messo a mano:
        // il controllo aspetta, senza chiedere al server
        var rig = await StartAsync(signIn: false, vpnJson: false, check: true);
        await SignInAsync();
        rig.Net.Reload(); // «Accedi…» fatto, ma l'occhiata all'elenco dei PC non ancora
        await rig.RunAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, KeyChecks);
    }

    [Fact]
    public async Task Controllo_ConLaVpnGiu_SenzaElenco_IlPcNatoDaUnAccountSiControllaESiRimette()
    {
        // dalla 2.10.2 l'elenco arriva solo con la VPN collegata, e un PC tolto dal server non si collega più: il profilo
        // nato dalla registrazione basta a dire che non è messo a mano
        var rig = await StartAsync(signIn: false, check: true);
        await SignInAsync();
        rig.Net.Reload();
        _server.Remove(Pc);
        rig.ServerAnswers = false;
        rig.TunnelUp = false;
        Assert.Null(await rig.Net.GetDevicesAsync()); // niente elenco

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        Assert.Equal(1, KeyChecks);
        Assert.Contains(Missing, rig.TrayLog);
        Assert.Equal(201, Assert.Single(_server.DeviceRequests).Status);
        Assert.Equal("10.66.0.2/32", Assert.Single(_server.Peers).Address);
    }

    [Fact]
    public async Task MessoAMano_DopoUnRiavvioConLaVpnGiu_SiRicordaDallUltimoElenco_NienteRiconferma()
    {
        _server.AddManualPeer("PC-A-MANO", _keys.PublicKey, "10.66.0.40/32");
        var rig = await StartAsync(address: "10.66.0.40/32", check: true); // anche con vpn.json di una registrazione vecchia
        _server.Remove(Pc);
        await rig.Net.GetDevicesAsync(); // l'elenco dalla VPN: messo a mano
        Assert.Equal(_keys.PublicKey, File.ReadAllText(Path.Combine(Work, VpnReconfirmer.ManualFileName)));

        rig.TunnelUp = false; // riavvio con la VPN giù: l'elenco non arriva più
        NewTray(rig, check: true);
        Assert.Null(await rig.Net.GetDevicesAsync());
        rig.Refused = true;
        await rig.RunAsync(TimeSpan.FromMinutes(40));

        Assert.Empty(_server.DeviceRequests);
        Assert.DoesNotContain(Missing, rig.TrayLog);
        Assert.Equal(0, rig.Told);
    }

    [Fact]
    public async Task MessoAMano_SeLElencoLoDaDiNuovoDiUnAccount_IlSegnoSiToglie()
    {
        _server.AddManualPeer("PC-A-MANO", _keys.PublicKey, "10.66.0.40/32");
        var rig = await StartAsync(address: "10.66.0.40/32");
        _server.Remove(Pc);
        await rig.Net.GetDevicesAsync();
        var mark = Path.Combine(Work, VpnReconfirmer.ManualFileName);
        Assert.True(File.Exists(mark));

        _server.RemoveManual("PC-A-MANO");
        _server.AddPeer(new FakeSyncServer.Peer(User, Pc, _keys.PublicKey, "10.66.0.40/32"));
        await rig.Net.GetDevicesAsync();

        Assert.False(File.Exists(mark));
    }

    [Fact]
    public async Task IlTunnelNonParteProprio_LaParteePubblicaVieneDalProfiloSuDisco_ELaRiconfermaParte()
    {
        // il servizio si riavvia senza riuscire ad accendere il tunnel e senza la parte pubblica di prima
        var rig = await StartAsync();
        _server.Remove(Pc);
        rig.TunnelUp = false;
        await rig.Net.GetDevicesAsync();
        File.Delete(PublicPath);
        rig.DriverWorks = false;
        rig.Files = new ProfileAddressUpdater(ChangePath, PublicPath, () => ClientProfile.Load([ConfPath]), rig.ServiceLog.Add,
            writeProfile: File.WriteAllText, writePublic: File.WriteAllText);
        var cfg = ClientProfile.Check(Conf("10.66.0.2/32")).Config!;
        var runner = new VpnTunnelRunner(new Driver(() => throw new VpnException("Il driver di WireGuard non risponde.")), _ => IPAddress.Loopback);
        rig.Service = new ClientSupervisor(runner, () => ClientProfile.Load([ConfPath]), () => new ClientSettings(), () => rig.Now,
            rig.ServiceLog.Add, () => [IPAddress.Parse("192.0.2.50")], profileChanged: rig.Files.ApplyPending);
        rig.Tray.ServiceStarted();

        await rig.RunAsync(TimeSpan.FromSeconds(62));

        Assert.Null(rig.Service.ActiveProfile);
        Assert.Equal(new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32"), VpnPcIdentity.Parse(File.ReadAllText(PublicPath)));
        Assert.Equal(201, Assert.Single(_server.DeviceRequests).Status);
        Assert.Equal(cfg.Address, Assert.Single(_server.Peers).Address);
    }

    // ── la strada della richiesta: fuori dal tunnel anche con l'uscita da casa ──

    private sealed class RouteAdapter(List<string> routes) : INtAdapter
    {
        public void SetConfiguration(byte[] b) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) => routes.Add(network + "/" + prefix);
        public void Up() { }
        public byte[]? GetConfiguration() => null;
        public void Dispose() { }
    }

    private static bool Covers(string route, IPAddress ip)
    {
        WireGuardConfig.TryParseCidr(route, out var net, out var len);
        uint mask = len == 0 ? 0 : uint.MaxValue << (32 - len);
        uint a = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(net).GetAddressBytes());
        uint b = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
        return (a & mask) == (b & mask);
    }

    [Fact]
    public void UscitaDaCasa_InUdpEInLan_LIndirizzoDelServerRestaFuoriDalTunnel()
    {
        var server = IPAddress.Parse("203.0.113.5");
        var cfg = ClientProfile.Check(Conf("10.66.0.2/32")).Config!;
        List<string> RoutesFor(WireGuardConfig config, IPAddress resolved, IPAddress? relay = null)
        {
            var routes = new List<string>();
            new VpnTunnelRunner(new Driver(() => new RouteAdapter(routes)), _ => resolved).Start(config, "prova", relay);
            return routes;
        }

        // uscita da casa: tutto nel tunnel tranne il server (le chiamate HTTPS della riconferma gli arrivano anche a tunnel muto)
        var exit = RoutesFor(VpnExit.Apply(cfg, true), server);
        Assert.Contains("10.66.0.0/24", exit);
        Assert.Contains("0.0.0.0/1", exit);
        Assert.Contains("203.0.113.4/32", exit);
        Assert.DoesNotContain(exit, r => Covers(r, server));
        foreach (var other in new[] { "1.1.1.1", "8.8.8.8", "203.0.113.6", "198.51.100.7" })
            Assert.Contains(exit, r => Covers(r, IPAddress.Parse(other)));

        // senza uscita le rotte sono quelle del profilo; col relay vale il suo indirizzo; il ponte locale non conta
        Assert.Equal(["10.66.0.0/24"], RoutesFor(cfg, server));
        var relay = RoutesFor(VpnExit.Apply(cfg, true), server, IPAddress.Parse("198.51.100.7"));
        Assert.DoesNotContain(relay, r => Covers(r, IPAddress.Parse("198.51.100.7")));
        Assert.Contains(relay, r => Covers(r, server));
        Assert.Equal(["10.66.0.0/24", "0.0.0.0/1", "128.0.0.0/1"], RoutesFor(VpnExit.Apply(cfg, true), IPAddress.Loopback));
    }

    // ── tempi ──

    [Fact]
    public async Task Tempi_UnMinutoDopoLAvvio_PoiOgni15_EUnMinutoDopoOgniAccensioneDelServizio()
    {
        var now = T0;
        var calls = new List<TimeSpan>();
        var identity = new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32");
        var account = new VpnAccount(VpnAccountSource.Own, new SyncState { ServerUrl = "https://server.example.com:8443", Username = User });
        var grant = new VpnGrant(Pc, "10.66.0.2/32", ServerKey, "vpn.example.com:51820", "10.66.0.0/24", "", 25);
        var r = new VpnReconfirmer(() => now, () => identity, () => account, () => true,
            (_, _, _, _) => { calls.Add(now - T0); return Task.FromResult(grant); }, Work, ChangePath, _ => { });
        r.ObserveDevices([new VpnDashboardDevice(Pc, "10.66.0.2", true, null, "dev-1", User)]);

        async Task Until(TimeSpan at) // passi di 2 secondi, come il timer dell'icona; si ferma esattamente a «at»
        {
            for (; now - T0 < at; now += TimeSpan.FromSeconds(2))
                await r.TickAsync();
        }

        await Until(TimeSpan.FromMinutes(50));
        Assert.Equal([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(16), TimeSpan.FromMinutes(31), TimeSpan.FromMinutes(46)], calls);

        r.ServiceStarted(); // il servizio si riaccende a 50 minuti: la prossima fra 1 minuto, poi di nuovo ogni 15
        await Until(TimeSpan.FromMinutes(70));
        Assert.Equal([TimeSpan.FromMinutes(51), TimeSpan.FromMinutes(66)], calls.Skip(4));
    }

    [Fact]
    public async Task Tempi_LElencoArrivaDopoIlMinuto_SiRiconfermaSubitoDopo_NonUnMinutoDopo()
    {
        var now = T0;
        var calls = new List<TimeSpan>();
        var identity = new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32");
        var account = new VpnAccount(VpnAccountSource.Own, new SyncState { ServerUrl = "https://server.example.com:8443", Username = User });
        var grant = new VpnGrant(Pc, "10.66.0.2/32", ServerKey, "vpn.example.com:51820", "10.66.0.0/24", "", 25);
        var r = new VpnReconfirmer(() => now, () => identity, () => account, () => true,
            (_, _, _, _) => { calls.Add(now - T0); return Task.FromResult(grant); }, Work, ChangePath, _ => { });
        for (; now - T0 < TimeSpan.FromSeconds(70); now += TimeSpan.FromSeconds(2))
            await r.TickAsync();
        Assert.Empty(calls); // l'elenco dei PC non è ancora arrivato: non si sa se il PC è dell'account
        r.ObserveDevices([new VpnDashboardDevice(Pc, "10.66.0.2", true, null, "dev-1", User)]);
        for (; now - T0 < TimeSpan.FromSeconds(90); now += TimeSpan.FromSeconds(2))
            await r.TickAsync();
        var first = Assert.Single(calls);
        Assert.InRange(first, TimeSpan.FromSeconds(70), TimeSpan.FromSeconds(70) + VpnReconfirmer.NotReadyRetry);
    }

    // ── il servizio ──

    [Fact]
    public void Servizio_RichiesteNonValide_NonToccanoIlProfilo_EUnaRigaPerRichiesta()
    {
        File.WriteAllText(ConfPath, Conf("10.66.0.2/32"));
        var conf = File.ReadAllText(ConfPath);
        var log = new List<string>();
        var files = new ProfileAddressUpdater(ChangePath, PublicPath, () => ClientProfile.Load([ConfPath]), log.Add,
            writeProfile: File.WriteAllText, writePublic: File.WriteAllText);
        var other = WireGuardKeys.Generate().PublicKey;
        var requests = new[]
        {
            new VpnAddressChange(other, "10.66.0.2/32", "10.66.0.9/32").Format(),          // un'altra chiave
            new VpnAddressChange(_keys.PublicKey, "10.66.0.5/32", "10.66.0.9/32").Format(), // non parte da questo indirizzo
            new VpnAddressChange(_keys.PublicKey, "10.66.0.2/32", "10.66.1.9/32").Format(), // un'altra rete
            new VpnAddressChange(_keys.PublicKey, "10.66.0.2/32", "10.66.0.1/32").Format(), // l'indirizzo del server
            new VpnAddressChange(_keys.PublicKey, "10.66.0.2/32", "10.66.0.255/32").Format(),
            new VpnAddressChange(_keys.PublicKey, "10.66.0.2/32", "10.66.0.0/24").Format(),
            "chiave=" + _keys.PublicKey + "\nda=10.66.0.2/32\na=10.66.0.9/32\nEndpoint=198.51.100.1:51820\n",
            "sciocchezze",
        };
        foreach (var text in requests)
        {
            for (int i = 0; i < 3; i++) // la stessa richiesta tre volte: una riga sola nel registro
            {
                File.WriteAllText(ChangePath, text);
                Assert.Null(files.ApplyPending());
                Assert.False(File.Exists(ChangePath));
            }
        }
        Assert.Equal(conf, File.ReadAllText(ConfPath));
        Assert.Equal(requests.Length, log.Count);

        // lo stesso indirizzo: niente da fare, niente da dire
        new VpnAddressChange(_keys.PublicKey, "10.66.0.2/32", "10.66.0.2/32").Write(ChangePath);
        Assert.Null(files.ApplyPending());
        Assert.Equal(requests.Length, log.Count);
        Assert.Null(files.ApplyPending()); // nessuna richiesta
    }

    [Fact]
    public void Servizio_UnErroreNelControlloDelProfilo_NonFermaIlServizio()
    {
        var rig = new List<string>();
        File.WriteAllText(ConfPath, Conf("10.66.0.2/32"));
        var cfg = ClientProfile.Check(Conf("10.66.0.2/32")).Config!;
        var block = WireGuardNtStructs.BuildConfiguration(cfg, IPAddress.Loopback);
        var now = T0;
        var runner = new VpnTunnelRunner(new Driver(() => new Adapter(rig, block, () => now)), _ => IPAddress.Loopback);
        var log = new List<string>();
        var sup = new ClientSupervisor(runner, () => ClientProfile.Load([ConfPath]), () => new ClientSettings(), () => now, log.Add,
            () => [IPAddress.Parse("192.0.2.50")], profileChanged: () => throw new IOException("file in uso"));
        for (int i = 0; i < 30; i++, now += TimeSpan.FromSeconds(2))
            Assert.True(sup.Tick());
        Assert.Equal(["10.66.0.2/32"], rig);
    }

    [Fact]
    public void ReplaceAddress_CambiaSoloLaRigaAddress()
    {
        var conf = "[Interface]\n  address=10.66.0.2/32   # commento\nPrivateKey = x\n[Peer]\nAddress = non questa\n";
        Assert.Equal("[Interface]\n  address = 10.66.0.9/32 # commento\nPrivateKey = x\n[Peer]\nAddress = non questa\n",
            VpnReconfirm.ReplaceAddress(conf, "10.66.0.9/32"));
        Assert.Equal("[Interface]\r\nAddress = 10.66.0.9/32\r\n", VpnReconfirm.ReplaceAddress("[Interface]\r\nAddress = 10.66.0.2/32\r\n", "10.66.0.9/32"));
        Assert.Null(VpnReconfirm.ReplaceAddress("[Interface]\nPrivateKey = x\n", "10.66.0.9/32"));
        Assert.Null(VpnReconfirm.ReplaceAddress("[Interface]\nAddress = 10.66.0.2/32\nAddress = 10.66.0.3/32\n", "10.66.0.9/32"));
    }

    [Theory]
    [InlineData("10.66.0.2/32", "10.66.0.9/32", true)]
    [InlineData("10.66.0.2/32", "10.66.0.254/32", true)]
    [InlineData("10.66.0.2/32", "10.66.0.9", false)]
    [InlineData("10.66.0.2/32", "10.66.0.1/32", false)]
    [InlineData("10.66.0.2/32", "10.66.0.255/32", false)]
    [InlineData("10.66.0.2/32", "10.66.0.0/32", false)]
    [InlineData("10.66.0.2/32", "10.66.2.9/32", false)]
    [InlineData("10.66.0.2/32", "192.0.2.9/32", false)]
    [InlineData("10.66.0.2/32", "10.66.0.9/24", false)]
    public void IndirizzoNuovo_SoloNellaReteDellaVpn(string from, string to, bool ok)
        => Assert.Equal(ok, VpnAddressChange.IsAcceptable(from, to));

    // ── la parte pubblica del profilo: scritta solo da SYSTEM e amministratori ──

    private static FileSecurity Security(WellKnownSidType owner, params (WellKnownSidType Who, FileSystemRights Rights)[] rules)
    {
        var s = new FileSecurity();
        s.SetAccessRuleProtection(true, false);
        s.SetOwner(new SecurityIdentifier(owner, null));
        foreach (var (who, rights) in rules)
            s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), rights, AccessControlType.Allow));
        return s;
    }

    [Fact]
    public void ParteePubblica_ValeSoloSeLaScrivonoSoloSystemEAmministratori()
    {
        var sys = (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
        var admins = (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        Assert.True(ProtectedFile.IsAdminOnly(Security(WellKnownSidType.LocalSystemSid, sys, admins,
            (WellKnownSidType.BuiltinUsersSid, FileSystemRights.Read))));
        Assert.True(ProtectedFile.IsAdminOnly(Security(WellKnownSidType.BuiltinAdministratorsSid, sys, admins)));
        // un utente qualunque che può scrivere, cancellare o cambiare i permessi: non vale
        foreach (var rights in new[] { FileSystemRights.Write, FileSystemRights.Modify, FileSystemRights.Delete,
                     FileSystemRights.ChangePermissions, FileSystemRights.TakeOwnership, FileSystemRights.AppendData })
            Assert.False(ProtectedFile.IsAdminOnly(Security(WellKnownSidType.LocalSystemSid, sys, (WellKnownSidType.BuiltinUsersSid, rights))));
        // creato da un utente (proprietario): può cambiare i permessi quando vuole
        Assert.False(ProtectedFile.IsAdminOnly(Security(WellKnownSidType.BuiltinUsersSid, sys, admins)));
        Assert.False(ProtectedFile.IsAdminOnly(Security(WellKnownSidType.WorldSid, sys)));
    }

    [Fact]
    public void ParteePubblica_ScrittaProtetta_LeggibileDagliUtenti_EUnFileDiUnUtenteNonVale()
    {
        var path = Path.Combine(DataDir, "protetto.txt");
        ProtectedFile.WriteAtomic(path, "chiave=x\n", usersCanRead: true);
        ProtectedFile.WriteAtomic(path, "chiave=y\n", usersCanRead: true); // si sostituisce
        Assert.Equal("chiave=y\n", File.ReadAllText(path));
        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected); // niente permessi ereditati dalla cartella (dove gli utenti modificano)
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var forUsers = Assert.Single(rules, r => r.IdentityReference.Equals(users));
        Assert.Equal(FileSystemRights.Read, forUsers.FileSystemRights & ~FileSystemRights.Synchronize);
        Assert.Empty(Directory.GetFiles(DataDir, "*.tmp"));

        // questo file l'ha scritto un utente (la prova), non il servizio: l'icona non se ne fida
        Assert.Null(ProtectedFile.ReadTrusted(path, 512));
        File.WriteAllText(PublicPath, new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32").Format());
        Assert.Null(ProtectedFile.ReadTrusted(PublicPath, 512));
        Assert.Null(ProtectedFile.ReadTrusted(Path.Combine(DataDir, "non-esiste.txt"), 512));
    }

    [Fact]
    public void ParteePubblica_FormatoEControlli()
    {
        var id = new VpnPcIdentity(_keys.PublicKey, "10.66.0.2/32");
        Assert.Equal(id, VpnPcIdentity.Parse(id.Format()));
        Assert.Equal("10.66.0.2", id.Ip);
        Assert.Equal(id, VpnPcIdentity.From(ClientProfile.Check(Conf("10.66.0.2/32")).Config!));
        Assert.Null(VpnPcIdentity.Parse("chiave=corta\nindirizzo=10.66.0.2/32\n"));
        Assert.Null(VpnPcIdentity.Parse("chiave=" + _keys.PublicKey + "\nindirizzo=non\n"));
        Assert.Null(VpnPcIdentity.Parse("chiave=" + _keys.PublicKey + "\n"));
        Assert.Null(VpnPcIdentity.Parse(""));
        Assert.Equal("wg-", VpnReconfirm.ManualDeviceId(_keys.PublicKey)[..3]);
        Assert.Equal(19, VpnReconfirm.ManualDeviceId(_keys.PublicKey).Length);
    }

    // ── il campo address della richiesta ──

    private sealed class Capture : HttpMessageHandler
    {
        public string Body = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            var json = JsonSerializer.Serialize(new
            {
                name = Pc, address = "10.66.0.2/32", serverPublicKey = ServerKey, endpoint = "vpn.example.com:51820",
                allowedIPs = "10.66.0.0/24", dns = "", persistentKeepalive = 25,
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Richiesta_AddressFacoltativo_ChiLaChiamaComePrimaNonLoManda()
    {
        var capture = new Capture();
        using var http = new SyncHttp("https://server.example.com:8443", handler: capture);
        await http.RequestVpnDeviceAsync("t", Pc, _keys.PublicKey);
        Assert.False(JsonDocument.Parse(capture.Body).RootElement.TryGetProperty("address", out _));
        await http.RequestVpnDeviceAsync("t", Pc, _keys.PublicKey, "10.66.0.2");
        Assert.Equal("10.66.0.2", JsonDocument.Parse(capture.Body).RootElement.GetProperty("address").GetString());
        await http.RequestVpnDeviceAsync("t", Pc, _keys.PublicKey, "");
        Assert.False(JsonDocument.Parse(capture.Body).RootElement.TryGetProperty("address", out _));
    }

    [Fact]
    public void Contratto_DescriveLaRiconfermaEIFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "marshmelloVPN.sln")))
            dir = dir.Parent;
        var doc = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "contratto-marshmellovpn.md"));
        Assert.Contains($"`{VpnPcIdentity.FileName}`", doc);
        Assert.Contains($"`{VpnAddressChange.FileName}`", doc);
        Assert.Contains("`address`", doc);
        Assert.Contains("riconferma", doc, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(_dir, "RdpManagerVPN", VpnPcIdentity.FileName), ClientPaths.PublicProfile(_dir));
        Assert.Equal(Path.Combine(_dir, "RdpManagerVPN", VpnAddressChange.FileName), ClientPaths.AddressChange(_dir));
    }
}
