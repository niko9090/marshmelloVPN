using System.Net;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Client VPN per i PC dei clienti (src\RdpManagerVpn): profilo, impostazioni, avvio automatico, servizio.</summary>
public class VpnClientProfileTests
{
    internal static readonly string Priv = WireGuardKeys.Generate().PrivateKey;
    internal static readonly string Pub = WireGuardKeys.Generate().PublicKey;

    internal static string Conf(string extraPeer = "AllowedIPs = 10.66.0.0/24\nPersistentKeepalive = 25\n") =>
        $"[Interface]\nPrivateKey = {Priv}\nAddress = 10.66.0.7/32\n\n[Peer]\nPublicKey = {Pub}\nEndpoint = 203.0.113.5:51820\n{extraPeer}";

    [Fact]
    public void VpnClient_ProfiloCompleto_EValido()
    {
        var r = ClientProfile.Check(Conf());
        Assert.True(r.Ok, r.ErrorText);
        Assert.Equal("10.66.0.7", r.IpAddress);
        Assert.Equal("10.66.0.0/24", r.Config!.AllowedIPs);
    }

    [Fact]
    public void VpnClient_ProfiloCreatoDalloScriptDelServer_EValido()
    {
        // come crea-profilo-client.sh: commenti, DNS assente, righe con CRLF
        var r = ClientProfile.Check("# profilo di prova\r\n" + Conf().Replace("\n", "\r\n"));
        Assert.True(r.Ok, r.ErrorText);
    }

    [Fact]
    public void VpnClient_SenzaAllowedIpsEKeepalive_UsaIValoriDellaVpn()
    {
        var r = ClientProfile.Check(Conf(extraPeer: ""));
        Assert.True(r.Ok, r.ErrorText);
        Assert.Equal(VpnDefaults.Network, r.Config!.AllowedIPs);
        Assert.Equal(VpnDefaults.Keepalive, r.Config.PersistentKeepalive);
    }

    [Theory]
    [InlineData("PrivateKey")]
    [InlineData("Address")]
    [InlineData("PublicKey")]
    [InlineData("Endpoint")]
    public void VpnClient_CampoMancante_DiceQualeManca(string campo)
    {
        var righe = Conf().Split('\n').Where(l => !l.StartsWith(campo + " ")).ToArray();
        var r = ClientProfile.Check(string.Join('\n', righe));
        Assert.False(r.Ok);
        Assert.Contains(campo, r.ErrorText);
        Assert.Contains("mancano", r.ErrorText);
    }

    [Fact]
    public void VpnClient_SenzaSezionePeer_Errore()
    {
        var r = ClientProfile.Check($"[Interface]\nPrivateKey = {Priv}\nAddress = 10.66.0.7/32\n");
        Assert.False(r.Ok);
        Assert.Contains("[Peer]", r.ErrorText);
    }

    [Fact]
    public void VpnClient_ChiaveNonValida_ErroreDiValidazione()
    {
        var r = ClientProfile.Check(Conf().Replace(Priv, "non-una-chiave"));
        Assert.False(r.Ok);
        Assert.Contains("chiave privata", r.ErrorText);
    }

    [Fact]
    public void VpnClient_TestoSenzaSenso_NonLanciaEccezioni()
    {
        var r = ClientProfile.Check("questo non è un file conf");
        Assert.False(r.Ok);
        Assert.Contains(".conf", r.ErrorText);
    }

    [Fact]
    public void VpnClient_Load_PrendeIlPrimoFileCheEsiste()
    {
        var files = new Dictionary<string, string> { ["B/vpn.conf"] = Conf() };
        var r = ClientProfile.Load(["A/vpn.conf", "B/vpn.conf"], p => files.GetValueOrDefault(p));
        Assert.True(r.Ok);
        Assert.Equal("B/vpn.conf", r.Path);
    }

    [Fact]
    public void VpnClient_Load_AccantoAllExeHaLaPrecedenza()
    {
        var files = new Dictionary<string, string> { ["A/vpn.conf"] = Conf(), ["B/vpn.conf"] = "rotto" };
        var r = ClientProfile.Load(["A/vpn.conf", "B/vpn.conf"], p => files.GetValueOrDefault(p));
        Assert.True(r.Ok);
        Assert.Equal("A/vpn.conf", r.Path);
    }

    [Fact]
    public void VpnClient_Load_NessunFile_DiceDoveHaCercato()
    {
        var r = ClientProfile.Load(["A/vpn.conf", "B/vpn.conf"], _ => null);
        Assert.False(r.Ok);
        Assert.Contains("non trovato", r.ErrorText);
        Assert.Contains("B/vpn.conf", r.ErrorText);
    }

    [Fact]
    public void VpnClient_Load_FileNonLeggibile_Errore()
    {
        var r = ClientProfile.Load(["A/vpn.conf"], _ => throw new UnauthorizedAccessException("negato"));
        Assert.False(r.Ok);
        Assert.Contains("non si riesce a leggere", r.ErrorText);
    }

    [Fact]
    public void VpnClient_PercorsiDelProfilo_ExeEPoiProgramData()
    {
        var c = ClientPaths.ProfileCandidates(@"C:\App", @"C:\PD");
        Assert.Equal(Path.Combine(@"C:\App", "vpn.conf"), c[0]);
        Assert.Equal(Path.Combine(@"C:\PD", "RdpManagerVPN", "vpn.conf"), c[1]);
    }
}

public class VpnClientSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vpnclient-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void VpnClient_Impostazioni_PredefinitePerFileAssente()
    {
        var s = ClientSettings.Load(Path.Combine(_dir, "manca.json"));
        Assert.True(s.AvviaConWindows);
    }

    [Fact]
    public void VpnClient_Impostazioni_SalvaERilegge()
    {
        var path = Path.Combine(_dir, "sotto", "impostazioni.json");
        new ClientSettings { AvviaConWindows = false, UscitaDaCasa = true }.Save(path);
        var s = ClientSettings.Load(path);
        Assert.False(s.AvviaConWindows);
        Assert.True(s.UscitaDaCasa);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void VpnClient_Impostazioni_JsonSemplice()
    {
        var path = Path.Combine(_dir, "impostazioni.json");
        new ClientSettings { AvviaConWindows = false }.Save(path);
        var text = File.ReadAllText(path);
        Assert.Contains("\"AvviaConWindows\": false", text);
        Assert.DoesNotContain("Riconnetti", text); // «Riconnetti da solo» non c'è più (2.10.2)
    }

    [Fact]
    public void VpnClient_Impostazioni_RiconnettiDaSoloVecchio_SiIgnoraESparisceAlSalvataggio()
    {
        // file di una versione di prima, con la spunta tolta: si legge senza errori, il valore non conta più e al primo
        // salvataggio dell'icona sparisce dal file
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "impostazioni.json");
        File.WriteAllText(path, "{ \"AvviaConWindows\": false, \"RiconnettiDaSolo\": false, \"UscitaDaCasa\": true }");
        var s = ClientSettings.Load(path);
        Assert.False(s.AvviaConWindows);
        Assert.True(s.UscitaDaCasa);
        Assert.Equal(new ClientSettings { AvviaConWindows = false, UscitaDaCasa = true }, s);
        (s with { SempreViaHttps = true }).Save(path);
        Assert.DoesNotContain("Riconnetti", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ non json")]
    [InlineData("null")]
    public void VpnClient_Impostazioni_FileRovinato_TornaAiValoriPredefiniti(string contenuto)
    {
        var s = ClientSettings.Load("x.json", _ => contenuto);
        Assert.Equal(new ClientSettings(), s);
    }

    [Fact]
    public void VpnClient_Impostazioni_CampoMancante_HaIlValorePredefinito()
    {
        var s = ClientSettings.Load("x.json", _ => "{ \"UscitaDaCasa\": true }");
        Assert.True(s.AvviaConWindows);
        Assert.True(s.UscitaDaCasa);
    }
}

public class VpnClientAutoStartTests
{
    private sealed class FakeRunKey : IRunKeyStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public string? Get(string name) => Values.GetValueOrDefault(name);
        public void Set(string name, string command) => Values[name] = command;
        public void Remove(string name) => Values.Remove(name);
    }

    [Fact]
    public void VpnClient_AvvioAutomatico_AttivaScriveIlComandoConIPercorsiTraVirgolette()
    {
        var store = new FakeRunKey();
        var m = new AutoStartManager(store, @"C:\Program Files\RdpManager VPN\RdpManagerVpn.exe");
        Assert.False(m.IsEnabled);
        m.Apply(true);
        Assert.True(m.IsEnabled);
        Assert.Equal("\"C:\\Program Files\\RdpManager VPN\\RdpManagerVpn.exe\"", store.Values[AutoStartManager.ValueName]);
    }

    [Fact]
    public void VpnClient_AvvioAutomatico_DisattivaRimuoveLaVoce()
    {
        var store = new FakeRunKey();
        var m = new AutoStartManager(store, @"C:\App\RdpManagerVpn.exe");
        m.Apply(true);
        m.Apply(false);
        Assert.False(m.IsEnabled);
        Assert.Empty(store.Values);
        m.Apply(false); // già tolta: nessun errore
    }

    [Fact]
    public void VpnClient_AvvioAutomatico_ProgrammaSpostato_LaVoceSiCorregge()
    {
        var store = new FakeRunKey();
        new AutoStartManager(store, @"C:\Vecchio\RdpManagerVpn.exe").Apply(true);
        var nuovo = new AutoStartManager(store, @"C:\Nuovo\RdpManagerVpn.exe");
        Assert.True(nuovo.IsStale);
        nuovo.Apply(true);
        Assert.False(nuovo.IsStale);
    }
}

public class VpnClientServiceTests
{
    private sealed class RecordingRunner(Func<string[], int>? respond = null) : ICommandRunner
    {
        public List<string> Calls { get; } = [];
        public int Run(string file, params string[] args)
        {
            Calls.Add(string.Join(' ', args));
            return respond?.Invoke(args) ?? 0;
        }
    }

    [Fact]
    public void VpnClient_Installazione_CreaServizioAutomaticoESystem()
    {
        var runner = new RecordingRunner(a => a[0] == "query" ? 1060 : 0);
        new ClientServiceInstaller(runner).Install(@"C:\App\RdpManagerVpn.exe");
        Assert.StartsWith("create RdpManagerVpnClient binPath= \"C:\\App\\RdpManagerVpn.exe\" --servizio start= auto", runner.Calls[1]);
        Assert.Contains(runner.Calls, c => c.StartsWith("failure RdpManagerVpnClient"));
        // riavvio anche quando il servizio si ferma da sé con un errore (prima la VPN restava spenta fino al riavvio del PC)
        Assert.Contains("failureflag RdpManagerVpnClient 1", runner.Calls);
        Assert.Contains(runner.Calls, c => c.StartsWith("sdset RdpManagerVpnClient"));
        Assert.DoesNotContain(runner.Calls, c => c.Contains("obj="));
    }

    [Fact]
    public void VpnClient_Installazione_GiaPresente_AggiornaConConfig()
    {
        var runner = new RecordingRunner();
        new ClientServiceInstaller(runner).Install(@"C:\App\RdpManagerVpn.exe");
        Assert.StartsWith("config RdpManagerVpnClient", runner.Calls[1]);
    }

    [Fact]
    public void VpnClient_Installazione_ScFallisce_Eccezione()
    {
        var runner = new RecordingRunner(a => a[0] == "query" ? 1060 : 5);
        Assert.Throws<InvalidOperationException>(() => new ClientServiceInstaller(runner).Install(@"C:\App\x.exe"));
    }

    [Fact]
    public void VpnClient_Installazione_UnComandoScFallisce_GliAltriSiFannoLoStesso_EDiceQuali()
    {
        // --installa-servizio dell'installer: un comando che non riesce si scrive nel registro e il servizio si avvia lo stesso
        var runner = new RecordingRunner(a => a[0] == "failure" ? 1072 : 0);
        var failed = new ClientServiceInstaller(runner).TryInstall(@"C:\App\x.exe");
        Assert.Equal(["sc failure non riuscito (codice 1072)."], failed);
        Assert.Contains(runner.Calls, c => c.StartsWith("failureflag ", StringComparison.Ordinal));
        Assert.Contains(runner.Calls, c => c.StartsWith("sdset ", StringComparison.Ordinal));
        Assert.Empty(new ClientServiceInstaller(new RecordingRunner()).TryInstall(@"C:\App\x.exe"));
    }

    [Fact]
    public void VpnClient_Rimozione_FermaECancella()
    {
        var runner = new RecordingRunner();
        new ClientServiceInstaller(runner).Uninstall();
        Assert.Equal(["query RdpManagerVpnClient", "stop RdpManagerVpnClient", "delete RdpManagerVpnClient",
            "advfirewall firewall delete rule name=" + ClientServiceInstaller.FirewallRuleName], runner.Calls);
    }

    [Fact]
    public void VpnClient_Rimozione_ServizioAssente_NonFaNulla()
    {
        var runner = new RecordingRunner(a => 1060);
        new ClientServiceInstaller(runner).Uninstall();
        Assert.Single(runner.Calls);
    }

    [Fact]
    public void VpnClient_Policy_AvvioDiWindows_RispettaLImpostazione()
    {
        Assert.True(ServicePolicy.ShouldConnectAtStart(new ClientSettings { AvviaConWindows = true }, manualStart: false));
        Assert.False(ServicePolicy.ShouldConnectAtStart(new ClientSettings { AvviaConWindows = false }, manualStart: false));
        Assert.True(ServicePolicy.ShouldConnectAtStart(new ClientSettings { AvviaConWindows = false }, manualStart: true));
    }

    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static VpnStatus Status(DateTime? hs) => new(hs, 0, 0, T0);

    [Fact]
    public void VpnClient_Policy_Riconnessione()
    {
        Assert.True(ServicePolicy.NeedsReconnect(null, TimeSpan.Zero, T0));                                   // adattatore sparito
        Assert.False(ServicePolicy.NeedsReconnect(Status(T0), TimeSpan.FromMinutes(4), T0.AddMinutes(4)));     // handshake recente
        Assert.True(ServicePolicy.NeedsReconnect(Status(T0), TimeSpan.FromMinutes(6), T0.AddMinutes(6)));      // handshake vecchio
        Assert.False(ServicePolicy.NeedsReconnect(Status(null), TimeSpan.FromSeconds(60), T0));                // ancora in attesa del primo
        Assert.True(ServicePolicy.NeedsReconnect(Status(null), TimeSpan.FromSeconds(150), T0));                // il server non risponde
    }

    [Fact]
    public void VpnClient_Policy_HandshakeNelFuturo_ValeComeVecchio()
    {
        // l'ora di Windows è tornata indietro di 3 ore dopo l'ultimo handshake: «nel futuro» non vuol dire recente
        var now = T0.AddHours(-3);
        Assert.True(ServicePolicy.NeedsReconnect(Status(T0), TimeSpan.FromMinutes(1), now));
        Assert.Equal(TimeSpan.MaxValue, VpnStatus.HandshakeAge(T0, now));
        Assert.True(Status(T0).ServerUnreachable(now, ServicePolicy.NoContactGrace, ServicePolicy.HandshakeTimeout));
        Assert.Equal("Server non raggiungibile", ClientStatusText.Describe(TunnelState.Acceso, Status(T0), now));
        // qualche secondo di differenza (arrotondamenti) no
        Assert.Equal(TimeSpan.Zero, VpnStatus.HandshakeAge(T0, T0.AddSeconds(-20)));
        Assert.False(ServicePolicy.NeedsReconnect(Status(T0), TimeSpan.FromMinutes(1), T0.AddSeconds(-20)));
        Assert.Equal("Connesso", ClientStatusText.Describe(TunnelState.Acceso, Status(T0), T0.AddSeconds(-20)));
    }

    [Fact]
    public void VpnClient_Testi_StatoInItaliano()
    {
        Assert.Equal("Non connesso", ClientStatusText.Describe(TunnelState.Spento, null, T0));
        Assert.Equal("Connesso", ClientStatusText.Describe(TunnelState.Acceso, Status(T0), T0.AddSeconds(30)));
        Assert.Equal("Server non raggiungibile", ClientStatusText.Describe(TunnelState.Acceso, Status(T0), T0.AddMinutes(10)));
        Assert.Equal("Connessione in corso…", ClientStatusText.Describe(TunnelState.Acceso, null, T0));
        Assert.Equal("Servizio non installato", ClientStatusText.Describe(TunnelState.Spento, null, T0, serviceInstalled: false));
        Assert.Equal("—", ClientStatusText.Address(""));
    }
}

public class VpnClientSupervisorTests
{
    private sealed class FakeAdapter(byte[]? config) : INtAdapter
    {
        public bool Disposed;
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) { }
        public void Up() { }
        public byte[]? GetConfiguration() => config;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeDriver(Func<FakeAdapter> make) : INtDriver
    {
        public int Created;
        public INtAdapter Create(string name, string tunnelType)
        {
            Created++;
            return make();
        }
    }

    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ClientProfileResult Good() => ClientProfile.Check(VpnClientProfileTests.Conf());

    [Fact]
    public void VpnClient_Supervisore_AccendeConIlProfilo()
    {
        var cfg = Good().Config!;
        var block = WireGuardNtStructs.BuildConfiguration(cfg, IPAddress.Parse("203.0.113.5"));
        var driver = new FakeDriver(() => new FakeAdapter(block));
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, () => new ClientSettings(), () => t, _ => { });
        Assert.True(sup.Tick());
        Assert.True(sup.Connected);
        t = t.AddSeconds(2);
        Assert.True(sup.Tick());
        Assert.Equal(1, driver.Created);
    }

    [Fact]
    public void VpnClient_Supervisore_AdattatoreCaduto_RiconnetteSeAttivo()
    {
        var driver = new FakeDriver(() => new FakeAdapter(null)); // GetConfiguration null = adattatore morto
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, () => new ClientSettings(), () => t, _ => { });
        sup.Tick();                // accende
        t = t.AddSeconds(2);
        sup.Tick();                // lo trova morto e lo spegne
        Assert.False(sup.Connected);
        t = t.AddSeconds(2);
        sup.Tick();                // lo riaccende
        Assert.True(sup.Connected);
        Assert.Equal(2, driver.Created);
    }

    /// <summary>Le impostazioni di una versione di prima con «Riconnetti da solo» tolto: il valore si ignora.</summary>
    private static ClientSettings OldNoReconnect() => ClientSettings.Load("impostazioni.json", _ => "{ \"RiconnettiDaSolo\": false }");

    [Fact]
    public void VpnClient_Supervisore_AdattatoreCaduto_RiconnetteAncheColVecchioRiconnettiSpento()
    {
        var driver = new FakeDriver(() => new FakeAdapter(null));
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, OldNoReconnect, () => t, _ => { });
        sup.Tick();                // accende
        t = t.AddSeconds(2);
        sup.Tick();                // lo trova morto e lo spegne
        t = t.AddSeconds(2);
        sup.Tick();                // lo riaccende: «Riconnetti da solo» non c'è più
        Assert.True(sup.Connected);
        Assert.Equal(2, driver.Created);
    }

    [Fact]
    public void VpnClient_Supervisore_ProfiloAssente_RiprovaSempreSenzaFermarsi()
    {
        // prima, con «Riconnetti da solo» spento, il passo restituiva false e il servizio si fermava (codice 1)
        var driver = new FakeDriver(() => new FakeAdapter(null));
        var bad = ClientProfile.Load(["x"], _ => null);
        var log = new List<string>();
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver), () => bad, OldNoReconnect, () => t, log.Add);
        for (int i = 0; i < 20; i++)
        {
            Assert.True(sup.Tick());
            t = t.Add(ServicePolicy.RetryDelay);
        }
        Assert.Equal(20, log.Count(l => l.Contains("non trovato")));
        Assert.Equal(0, driver.Created);
    }

    [Fact]
    public void VpnClient_Supervisore_AccensioneFallita_RiprovaSempreAncheColVecchioRiconnettiSpento()
    {
        int attempts = 0;
        var driver = new FakeDriver(() => { attempts++; throw new InvalidOperationException("adattatore non creato"); });
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, OldNoReconnect, () => t, _ => { });
        for (int i = 0; i < 10; i++)
        {
            Assert.True(sup.Tick()); // mai false: il servizio non si ferma
            t = t.Add(ServicePolicy.RetryDelay);
        }
        Assert.Equal(10, attempts);
    }

    [Fact]
    public void VpnClient_Supervisore_ArrestoChiesto_NonAccendeEDiceDiFermarsi()
    {
        var driver = new FakeDriver(() => new FakeAdapter(null));
        bool stopping = false;
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, () => new ClientSettings(),
            () => t, _ => { }, stopRequested: () => stopping);
        stopping = true;
        Assert.False(sup.Tick()); // l'unico caso in cui il passo dice di fermarsi
        Assert.Equal(0, driver.Created);
    }

    [Fact]
    public void VpnClient_Supervisore_AccensioneFallita_AspettaPrimaDiRiprovare()
    {
        int attempts = 0;
        var driver = new FakeDriver(() => { attempts++; throw new InvalidOperationException("rete non pronta"); });
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, () => new ClientSettings(), () => t, _ => { });
        Assert.True(sup.Tick());
        t = t.AddSeconds(2);
        Assert.True(sup.Tick());            // ancora in attesa: nessun nuovo tentativo
        Assert.Equal(1, attempts);
        t = t.Add(ServicePolicy.RetryDelay);
        sup.Tick();
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void VpnClient_Supervisore_OrologioIndietroDiTreOre_NonBloccaINuoviTentativi()
    {
        // solo l'ora di Windows (le prove): l'orologio dei tempi interni la segue ma ne salta gli spostamenti all'indietro
        int attempts = 0;
        var driver = new FakeDriver(() => { attempts++; throw new InvalidOperationException("rete non pronta"); });
        var t = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, () => new ClientSettings(), () => t, _ => { });
        Assert.True(sup.Tick());   // primo tentativo, fallito
        t = t.AddHours(-3);        // l'ora di Windows torna indietro di 3 ore (sincronizzazione, batteria dell'orologio)
        for (var waited = TimeSpan.Zero; waited <= ServicePolicy.RetryDelay + TimeSpan.FromSeconds(4); waited += TimeSpan.FromSeconds(2))
        {
            t = t.AddSeconds(2);
            Assert.True(sup.Tick());
        }
        Assert.Equal(2, attempts); // riprovato dopo l'attesa normale, non fra 3 ore
    }

    [Fact]
    public void VpnClient_Supervisore_OrologioIndietroDiTreOre_ColContatoreDelSistema()
    {
        // come nel servizio: l'ora di Windows per gli handshake e lo stato, il contatore per le attese
        int attempts = 0;
        var driver = new FakeDriver(() => { attempts++; throw new InvalidOperationException("rete non pronta"); });
        var wall = T0;
        var steady = T0;
        var sup = new ClientSupervisor(new VpnTunnelRunner(driver, _ => IPAddress.Loopback), Good, () => new ClientSettings(),
            () => wall, _ => { }, steadyClock: () => steady);
        sup.Tick();
        wall = wall.AddHours(-3);
        for (int i = 0; i < 3; i++)
        {
            steady += ServicePolicy.RetryDelay;
            wall += ServicePolicy.RetryDelay;
            sup.Tick();
        }
        Assert.Equal(4, attempts);
    }
}

/// <summary>Il profilo finto usato per provare build-vpn-client.ps1 deve essere accettato dal client.</summary>
public class VpnClientFixtureTests
{
    [Fact]
    public void VpnClient_ProfiloDiEsempioDelleFixture_EValido()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "tests", "fixtures", "vpn-esempio.conf")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var r = ClientProfile.Load([Path.Combine(dir!.FullName, "tests", "fixtures", "vpn-esempio.conf")]);
        Assert.True(r.Ok, r.ErrorText);
        Assert.Equal("10.66.0.50", r.IpAddress);
    }
}
