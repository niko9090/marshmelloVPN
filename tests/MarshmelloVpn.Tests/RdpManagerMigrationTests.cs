using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// <c>--importa-rdpmanager</c>: ordine delle operazioni sui servizi, mai due tunnel accesi insieme, ritorno allo stato di prima
/// se non riesce. Servizi finti (registrano ogni chiamata), file in una cartella temporanea al posto di %ProgramData%.
/// </summary>
public sealed class RdpManagerMigrationTests : IDisposable
{
    private const string Old = MigrationPaths.OldServiceName;
    private const string New = ClientPaths.ServiceName;
    private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Servizi finti: stato in memoria e registro delle chiamate («stop RdpManagerVpn», «start RdpManagerVpnClient manuale»...).</summary>
    private sealed class FakeServices : IServiceOps
    {
        public readonly Dictionary<string, TunnelState> State = [];
        public readonly List<string> Calls = [];
        public Action<string>? OnStart { get; set; }
        public HashSet<string> FailStop { get; } = [];
        public HashSet<string> FailStart { get; } = [];
        public bool BothRunningSeen { get; private set; }

        public bool Exists(string name) => State.ContainsKey(name);

        public TunnelState Query(string name) => State.GetValueOrDefault(name, TunnelState.Spento);

        public void Start(string name, bool manual = false)
        {
            Calls.Add($"start {name}" + (manual ? " manuale" : ""));
            if (FailStart.Contains(name))
                throw new InvalidOperationException("avvio rifiutato");
            State[name] = TunnelState.Acceso;
            BothRunningSeen |= Query(Old) == TunnelState.Acceso && Query(New) == TunnelState.Acceso;
            OnStart?.Invoke(name);
        }

        public void Stop(string name)
        {
            Calls.Add($"stop {name}");
            if (FailStop.Contains(name))
                throw new InvalidOperationException("non si ferma");
            if (State.ContainsKey(name))
                State[name] = TunnelState.Spento;
        }

        public void Delete(string name)
        {
            Calls.Add($"delete {name}");
            State.Remove(name);
        }
    }

    private readonly string _pd = Path.Combine(Path.GetTempPath(), "mvpn-migra-" + Guid.NewGuid().ToString("N"));
    private readonly MigrationPaths _paths;
    private readonly FakeServices _svc = new();
    private DateTime _now = T0;

    public RdpManagerMigrationTests()
    {
        _paths = new MigrationPaths(_pd);
        Directory.CreateDirectory(_paths.OldDirectory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_pd, true); } catch (IOException) { }
    }

    private static string OldConfText() => VpnClientProfileTests.Conf("LanEndpoint = 192.168.1.117:51820\nAllowedIPs = 10.66.0.0/24\n");

    /// <summary>Tunnel A acceso (RdpManager), servizio B installato e fermo (installer con /MIGRA=1), file di A presenti.</summary>
    private void StateA(bool oldRunning = true)
    {
        File.WriteAllText(_paths.OldConf, OldConfText());
        File.WriteAllText(_paths.OldHash, "abc");
        File.WriteAllText(_paths.OldStatus, "handshake=0\n");
        _svc.State[Old] = oldRunning ? TunnelState.Acceso : TunnelState.Spento;
        _svc.State[New] = TunnelState.Spento;
    }

    /// <summary>Il servizio B, appena avviato, scrive uno stato con un handshake (o senza, se il server non risponde).</summary>
    private void NewServiceHandshakes(bool handshake)
        => _svc.OnStart = name =>
        {
            if (name == New)
                File.WriteAllText(_paths.NewStatus, new VpnStatus(handshake ? _now : null, 1, 1, _now) { StartedUtc = _now }.Format());
        };

    private RdpManagerMigration Migration() => new(_paths, _svc, () => _now, d => _now += d)
    {
        WriteProfile = File.WriteAllText,      // niente permessi veri nelle prove
        PrepareDirectory = d => Directory.CreateDirectory(d),
    };

    [Fact]
    public void Riuscita_ferma_prima_il_vecchio_poi_avvia_il_nuovo_e_solo_dopo_l_handshake_cancella_il_vecchio()
    {
        StateA();
        NewServiceHandshakes(true);

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.Migrated, result.Outcome);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal([$"stop {Old}", $"start {New} manuale", $"delete {Old}"], _svc.Calls);
        Assert.False(_svc.BothRunningSeen);
        Assert.False(_svc.Exists(Old));
        Assert.Equal(TunnelState.Acceso, _svc.Query(New));
    }

    [Fact]
    public void Riuscita_copia_il_profilo_com_e_con_l_endpoint_LAN_e_toglie_i_vecchi_file()
    {
        StateA();
        NewServiceHandshakes(true);

        Migration().Run();

        Assert.Equal(OldConfText(), File.ReadAllText(_paths.NewConf));
        Assert.Contains("LanEndpoint = 192.168.1.117:51820", File.ReadAllText(_paths.NewConf));
        Assert.False(File.Exists(_paths.OldConf));
        Assert.False(File.Exists(_paths.OldHash));
        Assert.False(File.Exists(_paths.OldStatus));
        var done = File.ReadAllText(_paths.Done);
        Assert.Contains("esito=riuscita", done);
        Assert.Contains("quando=2026-12-01T09:00:", done);
        Assert.False(File.Exists(_paths.Failed));
    }

    [Fact]
    public void Senza_handshake_entro_30_secondi_torna_indietro_ferma_il_nuovo_e_riaccende_il_vecchio()
    {
        StateA();
        NewServiceHandshakes(false);

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.RolledBack, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal([$"stop {Old}", $"start {New} manuale", $"stop {New}", $"start {Old}"], _svc.Calls);
        Assert.False(_svc.BothRunningSeen);
        Assert.Equal(TunnelState.Acceso, _svc.Query(Old));
        Assert.Equal(TunnelState.Spento, _svc.Query(New));
        Assert.True(_now - T0 >= TimeSpan.FromSeconds(30)); // ha aspettato davvero tutto il tempo
        // tutto com'era: vecchi file al loro posto, nessun profilo copiato (non ripartirebbe da solo al riavvio)
        Assert.True(File.Exists(_paths.OldConf));
        Assert.True(File.Exists(_paths.OldHash));
        Assert.False(File.Exists(_paths.NewConf));
        var failed = File.ReadAllText(_paths.Failed);
        Assert.Contains("esito=non riuscita", failed);
        Assert.Contains("handshake", failed);
        Assert.Contains("quando=", failed);
        Assert.False(File.Exists(_paths.Done));
    }

    [Fact]
    public void Se_il_nuovo_servizio_non_parte_si_riaccende_il_vecchio()
    {
        StateA();
        _svc.FailStart.Add(New);

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.RolledBack, result.Outcome);
        Assert.Equal([$"stop {Old}", $"start {New} manuale", $"stop {New}", $"start {Old}"], _svc.Calls);
        Assert.Equal(TunnelState.Acceso, _svc.Query(Old));
        Assert.Contains("non parte", File.ReadAllText(_paths.Failed));
    }

    [Fact]
    public void Se_il_vecchio_non_si_ferma_il_nuovo_non_parte_mai()
    {
        StateA();
        _svc.FailStop.Add(Old);

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.RolledBack, result.Outcome);
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith($"start {New}"));
        Assert.False(File.Exists(_paths.NewConf));
        Assert.True(File.Exists(_paths.OldConf));
    }

    [Fact]
    public void Se_il_nuovo_non_si_ferma_il_vecchio_non_si_riaccende()
    {
        StateA();
        NewServiceHandshakes(false);
        _svc.FailStop.Add(New);

        Migration().Run();

        Assert.DoesNotContain($"start {Old}", _svc.Calls);
        Assert.False(_svc.BothRunningSeen);
        Assert.Contains("non si ferma", File.ReadAllText(_paths.Failed));
    }

    [Fact]
    public void Vecchio_tunnel_spento_non_si_riaccende_dopo_un_errore()
    {
        StateA(oldRunning: false);
        NewServiceHandshakes(false);

        Migration().Run();

        Assert.DoesNotContain($"start {Old}", _svc.Calls);
        Assert.Equal(TunnelState.Spento, _svc.Query(Old));
    }

    [Fact]
    public void Profilo_di_RdpManager_non_valido_non_tocca_nessun_servizio()
    {
        StateA();
        File.WriteAllText(_paths.OldConf, "[Interface]\nPrivateKey = no\n");

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.RolledBack, result.Outcome);
        Assert.Empty(_svc.Calls);
        Assert.Equal(TunnelState.Acceso, _svc.Query(Old));
        Assert.False(File.Exists(_paths.NewConf));
        Assert.Contains("non è valido", File.ReadAllText(_paths.Failed));
    }

    [Fact]
    public void Con_marshmelloVPN_gia_configurata_toglie_solo_il_vecchio_servizio_e_i_vecchi_file()
    {
        StateA();
        Directory.CreateDirectory(_paths.NewDirectory);
        var own = VpnClientProfileTests.Conf();
        File.WriteAllText(_paths.NewConf, own);

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.AlreadyConfigured, result.Outcome);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal([$"stop {Old}", $"delete {Old}", $"start {New}"], _svc.Calls);
        Assert.False(_svc.BothRunningSeen);
        Assert.Equal(own, File.ReadAllText(_paths.NewConf)); // il profilo di marshmelloVPN non si tocca
        Assert.False(File.Exists(_paths.OldConf));
        Assert.False(File.Exists(_paths.OldHash));
        Assert.True(File.Exists(_paths.Done));
    }

    [Fact]
    public void Senza_tunnel_di_RdpManager_non_c_e_niente_da_importare()
    {
        _svc.State[New] = TunnelState.Spento;

        var result = Migration().Run();

        Assert.Equal(MigrationOutcome.NothingToImport, result.Outcome);
        Assert.Equal(3, result.ExitCode);
        Assert.Empty(_svc.Calls);
        Assert.False(File.Exists(_paths.Done));
        Assert.False(File.Exists(_paths.Failed));
    }

    [Fact]
    public void Un_esito_vecchio_si_toglie_a_ogni_nuovo_tentativo()
    {
        StateA();
        NewServiceHandshakes(false);
        Migration().Run();
        Assert.True(File.Exists(_paths.Failed));

        NewServiceHandshakes(true);
        Migration().Run();

        Assert.True(File.Exists(_paths.Done));
        Assert.False(File.Exists(_paths.Failed));
    }

    [Fact]
    public void Percorsi_sono_quelli_di_RdpManager_e_di_marshmelloVPN()
    {
        var p = new MigrationPaths(@"C:\ProgramData");
        Assert.Equal(@"C:\ProgramData\RdpManager\vpn\RdpManager.conf", p.OldConf);
        Assert.Equal(@"C:\ProgramData\RdpManager\vpn\installato.sha256", p.OldHash);
        Assert.Equal(@"C:\ProgramData\RdpManagerVPN\vpn.conf", p.NewConf);
        Assert.Equal(@"C:\ProgramData\RdpManagerVPN\stato.txt", p.NewStatus);
        Assert.Equal(@"C:\ProgramData\RdpManagerVPN\migrato.txt", p.Done);
        Assert.Equal(@"C:\ProgramData\RdpManagerVPN\migrazione-fallita.txt", p.Failed);
        Assert.Equal("RdpManagerVpn", MigrationPaths.OldServiceName);
    }
}
