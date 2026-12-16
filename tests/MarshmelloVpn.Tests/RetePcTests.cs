using System.Buffers.Binary;
using System.Net;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Uscita da casa: profilo, rotte, servizio che prova Internet e torna indietro da solo.</summary>
public sealed class UscitaDaCasaTests
{
    [Fact]
    public void Profilo_ConUscita_AggiungeTuttoIlTraffico_SenzaTogliereLeReti()
    {
        var cfg = new WireGuardConfig { AllowedIPs = "10.66.0.0/24, 192.168.1.0/24" };
        Assert.Equal("10.66.0.0/24, 192.168.1.0/24, 0.0.0.0/0", VpnExit.Apply(cfg, true).AllowedIPs);
        Assert.Same(cfg, VpnExit.Apply(cfg, false));
        var already = cfg with { AllowedIPs = "0.0.0.0/0" };
        Assert.Same(already, VpnExit.Apply(already, true));
        Assert.True(VpnExit.HasAllTraffic("10.66.0.0/24, 0.0.0.0/0"));
        Assert.False(VpnExit.HasAllTraffic("10.66.0.0/24"));
    }

    [Fact]
    public void Rotte_TuttoIlTraffico_DiventaDueMeta_LaRottaPredefinitaNonSiTocca()
    {
        var routes = VpnExit.Routes("10.66.0.0/24, 0.0.0.0/0").Select(r => $"{r.Network}/{r.Prefix}").ToList();
        Assert.Equal(["10.66.0.0/24", "0.0.0.0/1", "128.0.0.0/1"], routes);
        Assert.DoesNotContain("0.0.0.0/0", routes);
        Assert.Equal(["10.66.0.0/24"], VpnExit.Routes("10.66.0.0/24, rotta-sbagliata").Select(r => $"{r.Network}/{r.Prefix}"));
    }

    [Fact]
    public void FileDiStato_UscitaSiScriveESiRilegge_EIFileVecchiRestanoLeggibili()
    {
        var t = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var st = new VpnStatus(t, 1, 2, t) { StartedUtc = t.AddMinutes(-1), Exit = VpnExitState.Attiva };
        Assert.Contains("uscita=1", st.Format());
        Assert.Equal(VpnExitState.Attiva, VpnStatus.Parse(st.Format())!.Exit);
        var off = st with { Exit = VpnExitState.Spenta, StartedUtc = null };
        Assert.DoesNotContain("uscita", off.Format());
        Assert.DoesNotContain("\n\n", off.Format());
        Assert.Equal(VpnExitState.Spenta, VpnStatus.Parse("handshake=0\ntx=1\nrx=2\naggiornato=" + t.ToFileTimeUtc())!.Exit);
        Assert.Equal(VpnExitState.Spenta, VpnStatus.Parse("handshake=0\ntx=1\nrx=2\naggiornato=" + t.ToFileTimeUtc() + "\nuscita=77")!.Exit);
    }

    [Fact]
    public void Impostazioni_UscitaSpentaDiPartenza_ESiSalva()
    {
        Assert.False(new ClientSettings().UscitaDaCasa);
        var path = Path.Combine(Path.GetTempPath(), "mvpn-imp-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new ClientSettings { UscitaDaCasa = true }.Save(path);
            Assert.True(ClientSettings.Load(path).UscitaDaCasa);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── il servizio ──

    private sealed class Adapter(Func<byte[]?> config) : INtAdapter
    {
        public readonly List<string> Routes = [];
        public void SetConfiguration(byte[] block) { }
        public void AddAddress(IPAddress ip, int prefix) { }
        public void AddRoute(IPAddress network, int prefix) => Routes.Add($"{network}/{prefix}");
        public void Up() { }
        public byte[]? GetConfiguration() => config();
        public void Dispose() { }
    }

    private sealed class Driver(Func<byte[]?> config) : INtDriver
    {
        public readonly List<Adapter> Created = [];
        public INtAdapter Create(string name, string tunnelType)
        {
            var a = new Adapter(config);
            Created.Add(a);
            return a;
        }
    }

    /// <summary>Blocco di stato di wireguard-nt con un handshake (un peer).</summary>
    private static byte[] WithHandshake(DateTime hs)
    {
        var buf = new byte[80 + 136];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(72), 1);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(80 + 120), hs.ToFileTimeUtc());
        return buf;
    }

    private static readonly DateTime T0 = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Rig
    {
        public DateTime Now = T0;
        public ClientSettings Settings = new() { UscitaDaCasa = true };
        public readonly Queue<bool> Answers = new();
        public int Probes;
        public readonly List<string> Log = [];
        public readonly Driver Driver;
        public readonly ClientSupervisor Sup;

        public bool ServerAnswers = true;
        public IReadOnlyList<IPAddress> Local = [IPAddress.Parse("192.0.2.50")]; // gli indirizzi del PC: cambiano = un'altra rete

        public Rig()
        {
            Driver = new Driver(() => ServerAnswers ? WithHandshake(Now.AddSeconds(-5)) : new byte[80 + 136] is var b && BinaryPrimitives.TryWriteUInt32LittleEndian(b.AsSpan(72), 1) ? b : null);
            Sup = new ClientSupervisor(new VpnTunnelRunner(Driver, _ => IPAddress.Loopback), () => ClientProfile.Check(VpnClientProfileTests.Conf()),
                () => Settings, () => Now, Log.Add, () => Local,
                internetCheck: _ => { Probes++; return Task.FromResult(Answers.Count > 0 && Answers.Dequeue()); });
        }

        public void Tick(int seconds = 2)
        {
            Sup.Tick();
            Now = Now.AddSeconds(seconds);
        }
    }

    [Fact]
    public void Servizio_UscitaAccesa_RotteATuttoIlTraffico_InternetRisponde_Attiva()
    {
        var rig = new Rig();
        rig.Answers.Enqueue(true);
        rig.Tick();                       // accende con l'uscita
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[0].Routes);
        Assert.Contains("128.0.0.0/1", rig.Driver.Created[0].Routes);
        Assert.Contains("10.66.0.0/24", rig.Driver.Created[0].Routes);
        rig.Tick();                       // handshake: parte la prova
        rig.Tick();                       // prova finita: attiva
        Assert.Equal(VpnExitState.Attiva, rig.Sup.LastStatus!.Exit);
        Assert.Equal(VpnExitState.Attiva, rig.Sup.ExitState(rig.Settings));
        Assert.Single(rig.Driver.Created);
        rig.Tick();
        Assert.Equal(1, rig.Probes);      // provata una volta sola
    }

    [Fact]
    public void Servizio_ServerCheNonFaUscire_DopoTreProve_SiSpegneDaSola_ETunnelComePrima()
    {
        var rig = new Rig();
        rig.Tick();                                   // acceso con l'uscita
        for (int i = 0; i < 12 && rig.Driver.Created.Count == 1; i++)
            rig.Tick(3);
        Assert.Equal(ClientSupervisor.ExitProbeAttempts, rig.Probes);
        Assert.Contains(rig.Log, l => l.Contains("non disponibile"));
        rig.Tick();                                   // riacceso senza uscita
        Assert.Equal(2, rig.Driver.Created.Count);
        Assert.DoesNotContain("0.0.0.0/1", rig.Driver.Created[1].Routes);
        rig.Tick();
        Assert.Equal(VpnExitState.NonDisponibile, rig.Sup.LastStatus!.Exit);
        // la spunta tolta e rimessa: si riprova
        rig.Settings = new ClientSettings();
        rig.Tick();
        Assert.Equal(VpnExitState.Spenta, rig.Sup.LastStatus!.Exit);
        rig.Settings = new ClientSettings { UscitaDaCasa = true };
        rig.Tick();                                   // spegne per riaccendere con l'uscita
        rig.Tick();
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[^1].Routes);
    }

    /// <summary>Il server non fa uscire il traffico: tre prove e l'uscita si spegne. Restituisce quando.</summary>
    private static DateTime UntilExitUnavailable(Rig rig)
    {
        rig.Tick();                                   // acceso con l'uscita
        for (int i = 0; i < 12 && rig.Driver.Created.Count == 1; i++)
            rig.Tick(3);
        Assert.Contains("Uscita da casa non disponibile: passando dal server Internet non risponde (il server non fa uscire il traffico). "
                        + "La spengo e riprovo fra 30 minuti, o subito se cambia la rete.", rig.Log);
        var at = rig.Now;
        rig.Tick();                                   // riacceso senza uscita
        Assert.DoesNotContain("0.0.0.0/1", rig.Driver.Created[^1].Routes);
        return at;
    }

    [Fact]
    public void Servizio_ServerCheNonFaUscire_SiRiprovaDopoTrentaMinuti()
    {
        // fino alla 2.10.1 restava spenta finché non si toglieva e rimetteva la spunta (o cambiava la rete)
        var rig = new Rig();
        var off = UntilExitUnavailable(rig);
        int created = rig.Driver.Created.Count;
        while (rig.Now - off < ClientSupervisor.ExitUnavailableRetry - TimeSpan.FromMinutes(1))
            rig.Tick();
        Assert.Equal(created, rig.Driver.Created.Count); // per 29 minuti niente
        Assert.Equal(VpnExitState.NonDisponibile, rig.Sup.ExitState(rig.Settings));

        rig.Answers.Enqueue(true);                       // il server ora fa uscire il traffico
        while (rig.Now - off < ClientSupervisor.ExitUnavailableRetry + TimeSpan.FromSeconds(30))
            rig.Tick();
        Assert.Equal(created + 1, rig.Driver.Created.Count);
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[^1].Routes);
        Assert.Equal(VpnExitState.Attiva, rig.Sup.ExitState(rig.Settings));
    }

    [Fact]
    public void Servizio_ServerCheNonFaUscire_UnCambioDiReteRiprovaSubito()
    {
        var rig = new Rig();
        UntilExitUnavailable(rig);
        rig.Tick(60);
        int created = rig.Driver.Created.Count;
        rig.Local = [IPAddress.Parse("198.51.100.20")];  // il portatile su un'altra rete
        for (int i = 0; i < 15 && rig.Driver.Created.Count == created; i++)
            rig.Tick();                                  // la rete nuova dura qualche secondo: spegne e riaccende
        Assert.Equal(created + 1, rig.Driver.Created.Count);
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[^1].Routes); // con l'uscita, senza aspettare i 30 minuti
        Assert.Contains(rig.Log, l => l.StartsWith("La rete è cambiata", StringComparison.Ordinal));
    }

    [Fact]
    public void Servizio_ServerCheNonFaUscire_OrologioIndietro_LaRiprovaArrivaLoStesso()
    {
        var rig = new Rig();
        UntilExitUnavailable(rig);
        rig.Answers.Enqueue(true);                       // alla riprova il server fa uscire il traffico
        rig.Now = rig.Now.AddHours(-3);                  // l'ora di Windows torna indietro di 3 ore
        int created = rig.Driver.Created.Count;
        var back = rig.Now;
        while (rig.Now - back < ClientSupervisor.ExitUnavailableRetry + TimeSpan.FromSeconds(30))
            rig.Tick();
        Assert.Equal(created + 1, rig.Driver.Created.Count); // dopo 30 minuti, non dopo 3 ore e mezza
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[^1].Routes);
    }

    [Fact]
    public void Servizio_ConTuttoNelTunnelIlServerNonRisponde_SiTornaComePrima_ESiRiprovaDopo()
    {
        var rig = new Rig { ServerAnswers = false };
        rig.Tick();                                              // acceso con l'uscita, nessun handshake
        for (int i = 0; i < 30 && rig.Driver.Created.Count == 1; i++)
            rig.Tick(2);
        Assert.InRange(rig.Now - T0, ClientSupervisor.ExitHandshakeTimeout, ClientSupervisor.ExitHandshakeTimeout + TimeSpan.FromSeconds(6));
        Assert.Contains(rig.Log, l => l.Contains("riprovo tra 5 minuti"));
        Assert.Equal(0, rig.Probes);
        Assert.DoesNotContain("0.0.0.0/1", rig.Driver.Created[1].Routes); // riacceso senza uscita: Internet torna
        rig.ServerAnswers = true;
        rig.Now += ClientSupervisor.ExitPause;
        rig.Tick();                                              // finita la pausa: si spegne per riprovare con l'uscita
        rig.Tick();
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[^1].Routes);
    }

    [Fact]
    public void Servizio_CambioDellaSpunta_RiaccendeIlTunnel()
    {
        var rig = new Rig { Settings = new ClientSettings() };
        rig.Tick();
        Assert.DoesNotContain("0.0.0.0/1", rig.Driver.Created[0].Routes);
        Assert.Equal(VpnExitState.Spenta, rig.Sup.ExitState(rig.Settings));
        rig.Settings = new ClientSettings { UscitaDaCasa = true };
        rig.Tick();                                   // spento
        Assert.False(rig.Sup.Connected);
        Assert.Equal(VpnExitState.InVerifica, rig.Sup.ExitState(rig.Settings));
        rig.Tick();                                   // riacceso con l'uscita
        Assert.Equal(2, rig.Driver.Created.Count);
        Assert.Contains("0.0.0.0/1", rig.Driver.Created[1].Routes);
        Assert.Equal("10.66.0.7/32", rig.Sup.ActiveProfile!.Address);
        Assert.Equal("10.66.0.0/24", rig.Sup.ActiveProfile.AllowedIPs); // il profilo vero, senza l'uscita
    }

    [Theory]
    [InlineData(VpnExitState.Spenta, true, "")]
    [InlineData(VpnExitState.InVerifica, false, "quando la VPN è collegata")]
    [InlineData(VpnExitState.InVerifica, true, "Sto provando")]
    [InlineData(VpnExitState.Attiva, true, "Attiva")]
    [InlineData(VpnExitState.NonDisponibile, true, "il server non fa uscire")]
    public void Plancia_ScrittaDellUscita(VpnExitState state, bool on, string expected)
    {
        var text = PlanciaText.ExitText(state, on);
        if (expected.Length == 0)
            Assert.Equal("", text);
        else
            Assert.Contains(expected, text);
    }
}

/// <summary>Nomi al posto dei numeri: nomi.txt → sezione del file hosts.</summary>
public sealed class NomiDeiPcTests
{
    [Theory]
    [InlineData("PC-FISSO", "pc-fisso.vpn")]
    [InlineData("asuswhite-VivoBook-14-ASUS-Laptop X1404ZA", "asuswhite-vivobook-14-asus-laptop-x1404za.vpn")]
    [InlineData("Ufficio di Niccolò", "ufficio-di-niccolo.vpn")]
    [InlineData("  --pc__2--  ", "pc-2.vpn")]
    [InlineData("google.com", "google-com.vpn")]
    [InlineData("!!!", "")]
    [InlineData(null, "")]
    public void NomeDiRete_RipulitoConPuntoVpn(string? device, string expected) => Assert.Equal(expected, VpnHostNames.HostNameFor(device));

    [Fact]
    public void NomeDiRete_AlMassimo63CaratteriPrimaDelPunto()
    {
        var host = VpnHostNames.HostNameFor(new string('a', 100));
        Assert.Equal(63 + VpnHostNames.Suffix.Length, host.Length);
    }

    [Fact]
    public void ElencoDellIcona_InOrdineDiIndirizzo_SenzaRigheStrane()
    {
        var text = VpnHostNames.FormatList([("Z2", "10.66.0.10"), ("PC-FISSO", "10.66.0.3"), ("senza", ""), ("rotto", "boh"), ("A\nB", "10.66.0.4")]);
        Assert.Equal("10.66.0.3 PC-FISSO\n10.66.0.4 A B\n10.66.0.10 Z2\n", text);
    }

    [Fact]
    public void ElencoLettoDalServizio_SoloIndirizziDellaVpn_NomiPuliti_DoppioniNumerati()
    {
        var list = VpnHostNames.ParseList(
            "10.66.0.3 PC-FISSO\n" +
            "8.8.8.8 google\n" +             // fuori dalla VPN: no
            "10.66.0.4 pc fisso\n" +         // stesso nome ripulito: pc-fisso-2
            "10.66.0.3 doppio\n" +           // indirizzo già usato: no
            "10.66.1.5 altra-rete\n" +       // fuori da 10.66.0.0/24
            "10.66.0.6 \n" +                 // senza nome
            "10.66.0.07 zeri\n" +            // forma strana dell'indirizzo: accettata come 10.66.0.7
            "nonumeri PC\n",
            "10.66.0.0/24, 0.0.0.0/0");
        Assert.Equal(["10.66.0.3 pc-fisso.vpn", "10.66.0.4 pc-fisso-2.vpn", "10.66.0.7 zeri.vpn"],
            list.Select(e => e.Address + " " + e.HostName));
        Assert.Empty(VpnHostNames.ParseList("10.66.0.3 PC", "0.0.0.0/0")); // senza le reti della VPN niente nomi
        Assert.Empty(VpnHostNames.ParseList(null, "10.66.0.0/24"));
    }

    private static readonly IReadOnlyList<VpnHostName> Two = [new("pc-fisso.vpn", "10.66.0.3"), new("z2.vpn", "10.66.0.4")];

    [Fact]
    public void Hosts_SezioneAggiuntaInFondo_IlRestoIdentico()
    {
        const string original = "# Copyright (c) Microsoft\r\n127.0.0.1 locale # è mio\r\n";
        var merged = HostsFile.Merge(original, Two);
        Assert.StartsWith(original, merged);
        Assert.Equal(original + HostsFile.Begin + "\r\n10.66.0.3 pc-fisso.vpn\r\n10.66.0.4 z2.vpn\r\n" + HostsFile.End + "\r\n", merged);
        Assert.Equal(original, HostsFile.Merge(merged, []));              // tolta: il file torna com'era
        Assert.Equal(merged, HostsFile.Merge(merged, Two));               // uguale: nessun cambiamento
    }

    [Fact]
    public void Hosts_SezioneSostituitaAlSuoPosto_EFileSenzaACapoFinale()
    {
        var withSection = "a\n" + HostsFile.Begin + "\n10.66.0.9 vecchio.vpn\n" + HostsFile.End + "\nb";
        var merged = HostsFile.Merge(withSection, [new("nuovo.vpn", "10.66.0.5")]);
        Assert.Equal("a\n" + HostsFile.Begin + "\n10.66.0.5 nuovo.vpn\n" + HostsFile.End + "\nb", merged);
        Assert.Equal("a\nb", HostsFile.Merge(withSection, []));
        Assert.Equal("127.0.0.1 x\n" + HostsFile.Begin + "\n10.66.0.5 n.vpn\n" + HostsFile.End + "\n", HostsFile.Merge("127.0.0.1 x", [new("n.vpn", "10.66.0.5")]));
        Assert.Equal("", HostsFile.Merge("", []));
        Assert.Equal(HostsFile.Begin + "\r\n10.66.0.5 n.vpn\r\n" + HostsFile.End + "\r\n", HostsFile.Merge(null, [new("n.vpn", "10.66.0.5")]));
    }

    [Fact]
    public void Hosts_SezioneSenzaFine_SiTogliePerIntero()
    {
        var broken = "a\n" + HostsFile.Begin + "\n10.66.0.9 x.vpn\n";
        Assert.Equal("a\n", HostsFile.Merge(broken, []));
    }

    [Fact]
    public void Hosts_LettoEScrittoByteperByte()
    {
        var path = Path.Combine(Path.GetTempPath(), "mvpn-hosts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'#', 0xE8, (byte)' ', 0xC3, 0xA8, (byte)'\r', (byte)'\n' }; // BOM, ANSI «è», UTF-8 «è»
            File.WriteAllBytes(path, bytes);
            HostsFile.Write(path, HostsFile.Merge(HostsFile.Read(path), Two));
            HostsFile.Write(path, HostsFile.Merge(HostsFile.Read(path), []));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Servizio_ScriveSoloQuandoServe_ETogliеANomiSpenti()
    {
        var files = new Dictionary<string, string?> { ["nomi"] = "10.66.0.3 PC-FISSO\n", ["hosts"] = "127.0.0.1 x\r\n" };
        int writes = 0;
        var log = new List<string>();
        var sync = new HostNamesSync("nomi", "hosts", log.Add, p => files[p], (p, t) => { writes++; files[p] = t; });
        var t = T(0);
        sync.Sync(true, "10.66.0.0/24", t);
        Assert.Contains("10.66.0.3 pc-fisso.vpn", files["hosts"]);
        Assert.Equal(1, writes);
        sync.Sync(true, "10.66.0.0/24", t.AddSeconds(2));           // niente di nuovo
        Assert.Equal(1, writes);
        files["hosts"] = "127.0.0.1 x\r\n";                          // qualcuno ha tolto la sezione
        sync.Sync(true, "10.66.0.0/24", t.AddMinutes(2));           // al controllo del minuto si rimette
        Assert.Equal(2, writes);
        Assert.Contains("pc-fisso.vpn", files["hosts"]);
        sync.Sync(false, null, t.AddMinutes(2).AddSeconds(2));      // VPN spenta: via
        Assert.Equal("127.0.0.1 x\r\n", files["hosts"]);
        Assert.Contains(log, l => l.Contains("tolti"));
    }

    [Fact]
    public void Servizio_FileHostsBloccato_NonSiFerma()
    {
        var log = new List<string>();
        var sync = new HostNamesSync("nomi", "hosts", log.Add, p => p == "nomi" ? "10.66.0.3 PC\n" : "", (_, _) => throw new UnauthorizedAccessException("negato"));
        sync.Sync(true, "10.66.0.0/24", T(0));
        sync.Sync(true, "10.66.0.0/24", T(2));
        Assert.Single(log, l => l.Contains("negato"));
    }

    private static DateTime T(int s) => new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc).AddSeconds(s);
}

/// <summary>Messaggi fra i PC, Wake-on-LAN, chi accende chi, ciò che si ricorda.</summary>
public sealed class AccendiPcTests
{
    [Fact]
    public void Messaggi_AndataERitorno_EPacchettiStraniScartati()
    {
        var m = new PeerMessage { Op = PeerProtocol.OpWake, Id = "abc", Macs = ["AA-BB-CC-DD-EE-01"] };
        var back = PeerProtocol.Decode(PeerProtocol.Encode(m))!;
        Assert.Equal("abc", back.Id);
        Assert.Equal(["AA-BB-CC-DD-EE-01"], back.Macs);
        Assert.Null(PeerProtocol.Decode("non json"u8));
        Assert.Null(PeerProtocol.Decode("""{"v":2,"op":"info","id":"x"}"""u8));
        Assert.Null(PeerProtocol.Decode("""{"v":1,"op":"cancella","id":"x"}"""u8));
        Assert.Null(PeerProtocol.Decode("""{"v":1,"op":"info","id":""}"""u8));
        Assert.Null(PeerProtocol.Decode(new byte[PeerProtocol.MaxDatagram + 1]));
    }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:01", "AA-BB-CC-DD-EE-01")]
    [InlineData("AABBCCDDEE01", "AA-BB-CC-DD-EE-01")]
    [InlineData("aa-bb-cc-dd-ee-01", "AA-BB-CC-DD-EE-01")]
    [InlineData("00-00-00-00-00-00", null)]
    [InlineData("FF-FF-FF-FF-FF-FF", null)]
    [InlineData("01-00-5E-00-00-01", null)] // multicast
    [InlineData("AA-BB-CC-DD-EE", null)]
    [InlineData("AA;BB;CC;DD;EE;01", null)]
    [InlineData("", null)]
    public void IndirizzoFisico_Normalizzato(string text, string? expected) => Assert.Equal(expected, PeerProtocol.NormalizeMac(text));

    [Fact]
    public void PacchettoMagico_SeiFFESediciVolteLIndirizzo()
    {
        var p = PeerProtocol.MagicPacket("AA-BB-CC-DD-EE-01");
        Assert.Equal(102, p.Length);
        Assert.All(p[..6], b => Assert.Equal(0xFF, b));
        for (int i = 0; i < 16; i++)
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x01 }, p[(6 + i * 6)..(12 + i * 6)]);
        Assert.Throws<ArgumentException>(() => PeerProtocol.MagicPacket("rotto"));
    }

    [Fact]
    public void Broadcast_EReteRiconosciutaDalRouter()
    {
        Assert.Equal("192.168.1.255", PeerProtocol.Broadcast(IPAddress.Parse("192.168.1.37"), 24).ToString());
        Assert.Equal("10.0.255.255", PeerProtocol.Broadcast(IPAddress.Parse("10.0.3.4"), 16).ToString());
        Assert.Equal("router:AA-BB-CC-DD-EE-01", PeerProtocol.NetworkId("192.168.1.0/24", "192.168.1.1", "aa:bb:cc:dd:ee:01"));
        Assert.Equal("rete:192.168.1.0/24@192.168.1.1", PeerProtocol.NetworkId("192.168.1.0/24", "192.168.1.1", null));
    }

    private static PeerInfo Info(string name, params string[] networks) => new()
    {
        Name = name, Macs = ["AA-BB-CC-DD-EE-0" + name.Length % 10],
        Networks = networks.Select(n => new PeerNetwork { Id = n }).ToList(),
    };

    [Fact]
    public void ChiAccende_UnPcAccesoNellaStessaRete_PrimaQuelliRiconosciutiDalRouter()
    {
        var target = Info("SPENTO", "router:AA-AA-AA-AA-AA-AA", "rete:192.168.1.0/24@192.168.1.1");
        var relays = WakePlanner.Relays(target, [
            new("ALTRA-CASA", "10.66.0.2", Info("ALTRA-CASA", "router:BB-BB-BB-BB-BB-BB")),
            new("ZETA", "10.66.0.3", Info("ZETA", "rete:192.168.1.0/24@192.168.1.1")),
            new("ALFA", "10.66.0.4", Info("ALFA", "router:AA-AA-AA-AA-AA-AA")),
            new("MUTO", "10.66.0.5", null),
            new("SPENTO", "10.66.0.6", Info("SPENTO", "router:AA-AA-AA-AA-AA-AA")),
        ]);
        Assert.Equal(["ALFA", "ZETA"], relays.Select(r => r.Name));
        Assert.False(WakePlanner.CanWake(null));
        Assert.False(WakePlanner.CanWake(new PeerInfo()));
        Assert.True(WakePlanner.CanWake(target));
    }

    [Fact]
    public void PcConosciuti_SiRicordanoFraUnAvvioELAltro()
    {
        var path = Path.Combine(Path.GetTempPath(), "mvpn-conosciuti-" + Guid.NewGuid().ToString("N"), "pc.json");
        try
        {
            var known = new KnownPeers(path);
            var now = DateTimeOffset.UtcNow;
            Assert.True(known.Remember("PC-FISSO", "10.66.0.3", new PeerInfo { Macs = ["aa:bb:cc:dd:ee:01", "rotto"], Networks = [new() { Id = "router:X" }] }, now));
            Assert.False(known.Remember("PC-FISSO", "10.66.0.3", new PeerInfo { Macs = ["AA-BB-CC-DD-EE-01"], Networks = [new() { Id = "router:X" }] }, now));
            known.Save();
            var again = new KnownPeers(path);
            Assert.Equal(["AA-BB-CC-DD-EE-01"], again.Find("pc-fisso")!.Macs);
            Assert.Equal("router:X", again.Find("PC-FISSO")!.Networks[0].Id);
            Assert.Null(again.Find("altro"));
            File.WriteAllText(path, "{ rotto");
            Assert.Null(new KnownPeers(path).Find("PC-FISSO")); // file rovinato: si ricomincia
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void Servizio_RispondeAInfoEAccendi_ConUnPoDiPazienza()
    {
        var woken = new List<string>();
        var agent = new PeerAgent(_ => { }, () => new PeerInfo { Name = "IO", Macs = ["AA-BB-CC-DD-EE-01"] }, macs => { woken.AddRange(macs); return 12; });
        var t = DateTime.UtcNow;
        var info = agent.Handle(PeerProtocol.Encode(new PeerMessage { Op = "info", Id = "1" }), t)!;
        Assert.Equal("IO", info.Info!.Name);
        Assert.Equal("1", info.Id);
        var wake = agent.Handle(PeerProtocol.Encode(new PeerMessage { Op = "accendi", Id = "2", Macs = ["aa:bb:cc:dd:ee:02", "boh"] }), t)!;
        Assert.Equal("", wake.Error);
        Assert.Equal(12, wake.Sent);
        Assert.Equal(["AA-BB-CC-DD-EE-02"], woken);
        var tooSoon = agent.Handle(PeerProtocol.Encode(new PeerMessage { Op = "accendi", Id = "3", Macs = ["AA-BB-CC-DD-EE-02"] }), t.AddSeconds(1))!;
        Assert.Contains("riprova", tooSoon.Error);
        var none = agent.Handle(PeerProtocol.Encode(new PeerMessage { Op = "accendi", Id = "4", Macs = ["rotto"] }), t.AddSeconds(10))!;
        Assert.NotEmpty(none.Error);
        Assert.Null(agent.Handle("spazzatura"u8.ToArray(), t));
    }

    [Fact]
    public async Task Servizio_EIcona_SiParlanoDavvero_InUdp()
    {
        // Porta libera scelta da Windows: una porta a caso (52000-54000) cadeva a volte nei tratti riservati da Hyper-V/WSL.
        int port;
        using (var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        using var agent = new PeerAgent(_ => { }, () => new PeerInfo { Name = "PROVA", Macs = ["AA-BB-CC-DD-EE-01"] }, _ => 3);
        agent.Listen(IPAddress.Loopback, port);
        Assert.Equal(IPAddress.Loopback, agent.BoundTo);
        var reply = await PeerClient.AskAsync("127.0.0.1", new PeerMessage { Op = "info", Id = PeerProtocol.NewId() }, TimeSpan.FromSeconds(2), port);
        Assert.Equal("PROVA", reply!.Info!.Name);
        var wake = await PeerClient.AskAsync("127.0.0.1", new PeerMessage { Op = "accendi", Id = PeerProtocol.NewId(), Macs = ["AA-BB-CC-DD-EE-01"] }, TimeSpan.FromSeconds(2), port);
        Assert.Equal(3, wake!.Sent);
        agent.Stop();
        Assert.Null(await PeerClient.AskAsync("127.0.0.1", new PeerMessage { Op = "info", Id = PeerProtocol.NewId() }, TimeSpan.FromMilliseconds(300), port));
        Assert.Null(await PeerClient.AskAsync("non-un-ip", new PeerMessage { Op = "info", Id = "x" }));
    }

    [Fact]
    public void QuestoPc_SiDescrive_SenzaErrori()
    {
        var info = LocalNetworks.Collect("PROVA");
        Assert.Equal("PROVA", info.Name);
        Assert.All(info.Macs, m => Assert.Equal(m, PeerProtocol.NormalizeMac(m)));
        Assert.All(info.Networks, n => Assert.Matches(@"^(router:|rete:)", n.Id));
    }
}

/// <summary>L'occhiata dell'icona alla rete: avvisi, nomi per il servizio, accensione.</summary>
public sealed class OcchiataAllaReteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-occhiata-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private static VpnDashboardDevice Dev(string name, string ip, bool on) => new(name, ip, on, DateTimeOffset.UtcNow.AddMinutes(on ? 0 : -60), Owner: "giovanni");

    private NetworkWatcher NewWatcher(Func<string, Task<PeerInfo?>>? ask = null) =>
        new(new NetworkBackend(() => "10.66.0.9", Path.Combine(_dir, "lavoro"), Path.Combine(_dir, "appdata")),
            Path.Combine(_dir, "programdata", "nomi.txt"), Path.Combine(_dir, "utente"), ask ?? (_ => Task.FromResult<PeerInfo?>(null)));

    [Fact]
    public void Avvisi_SoloPerIPcSeguiti_ENonAllaPrimaOcchiata()
    {
        var w = NewWatcher();
        var seen = new List<PresenceChange>();
        w.PresenceChanged += seen.AddRange;
        w.Follow.Set("PC-FISSO", true);
        w.Process([Dev("PC-FISSO", "10.66.0.3", false), Dev("Z2", "10.66.0.4", false)]);
        Assert.Empty(seen);
        w.Process([Dev("PC-FISSO", "10.66.0.3", true), Dev("Z2", "10.66.0.4", true)]);
        Assert.Equal([new PresenceChange("PC-FISSO", true)], seen);
        w.Process([Dev("PC-FISSO", "10.66.0.3", true)]);
        Assert.Single(seen);
        w.Process([Dev("PC-FISSO", "10.66.0.3", false)]);
        Assert.Equal(new PresenceChange("PC-FISSO", false), seen[^1]);
        Assert.True(new FollowList(Path.Combine(_dir, "utente", FollowList.FileName)).Contains("pc-fisso")); // salvato
    }

    [Fact]
    public void Fumetto_UnoOPiuPc()
    {
        Assert.Equal("PC-FISSO è in linea", PresenceWatcher.Balloon([new("PC-FISSO", true)]).Title);
        Assert.Equal("PC-FISSO non è più in linea", PresenceWatcher.Balloon([new("PC-FISSO", false)]).Title);
        var many = PresenceWatcher.Balloon([new("A", true), new("B", false), new("C", true)]);
        Assert.Equal("3 PC sono cambiati", many.Title);
        Assert.Contains("In linea: A, C", many.Text);
        Assert.Contains("Non più in linea: B", many.Text);
    }

    [Fact]
    public void NomiPerIlServizio_ScrittiSoloSeCambiano()
    {
        var w = NewWatcher();
        var path = Path.Combine(_dir, "programdata", "nomi.txt");
        w.Process([Dev("Z2", "10.66.0.4", false), Dev("PC-FISSO", "10.66.0.3", true)]);
        Assert.Equal("10.66.0.3 PC-FISSO\n10.66.0.4 Z2\n", File.ReadAllText(path));
        var written = File.GetLastWriteTimeUtc(path);
        File.SetLastWriteTimeUtc(path, written.AddHours(-1));
        w.Process([Dev("PC-FISSO", "10.66.0.3", false), Dev("Z2", "10.66.0.4", true)]);
        Assert.Equal(written.AddHours(-1), File.GetLastWriteTimeUtc(path)); // stesso contenuto: non riscritto
    }

    private static PeerInfo Lan(string name, string router) => new()
    {
        Name = name, Macs = ["AA-BB-CC-DD-EE-" + (name.Length + 10)], Networks = [new PeerNetwork { Id = "router:" + router }],
    };

    [Fact]
    public async Task Accendi_ChiedeAUnPcAccesoNellaStessaRete()
    {
        var w = NewWatcher(ip => Task.FromResult<PeerInfo?>(ip == "10.66.0.4" ? Lan("UFFICIO", "11-11-11-11-11-11") : null));
        w.Known.Remember("SPENTO", "10.66.0.3", Lan("SPENTO", "11-11-11-11-11-11"), DateTimeOffset.UtcNow);
        w.Process([Dev("SPENTO", "10.66.0.3", false), Dev("UFFICIO", "10.66.0.4", true), Dev("pc", "10.66.0.9", true)]);
        var row = w.Rows.Single(r => r.Device == "SPENTO");
        Assert.True(w.CanWake(row));
        Assert.False(w.CanWake(w.Rows.Single(r => r.Device == "UFFICIO"))); // acceso: niente da accendere
        var asked = new List<(string Address, IReadOnlyList<string> Macs)>();
        var text = await w.WakeAsync(row, localInfo: () => Lan("QUI", "99-99-99-99-99-99"), sendLocal: _ => throw new Exception("non doveva"),
            askWake: (address, macs) => { asked.Add((address, macs)); return Task.FromResult<PeerMessage?>(new PeerMessage { Op = "accendi", Id = "x", Sent = 12 }); });
        Assert.Equal(WakePlanner.SentText("SPENTO", "UFFICIO"), text);
        Assert.Equal("10.66.0.4", Assert.Single(asked).Address);
        Assert.Equal(["AA-BB-CC-DD-EE-16"], asked[0].Macs);
    }

    [Fact]
    public async Task Accendi_DaQuestoPc_SeSiamoNellaStessaRete()
    {
        var w = NewWatcher();
        w.Known.Remember("SPENTO", "10.66.0.3", Lan("SPENTO", "22-22-22-22-22-22"), DateTimeOffset.UtcNow);
        w.Process([Dev("SPENTO", "10.66.0.3", false)]);
        var sent = new List<string>();
        var text = await w.WakeAsync(w.Rows[0], localInfo: () => Lan("QUI", "22-22-22-22-22-22"), sendLocal: m => { sent.AddRange(m); return 6; });
        Assert.Equal(WakePlanner.SentLocallyText("SPENTO"), text);
        Assert.Single(sent);
    }

    [Fact]
    public async Task Accendi_NessunoNellaRete_OPcMaiVisto_LoDice()
    {
        var w = NewWatcher(_ => Task.FromResult<PeerInfo?>(Lan("ALTROVE", "33-33-33-33-33-33")));
        w.Process([Dev("MAI-VISTO", "10.66.0.3", false), Dev("SPENTO", "10.66.0.5", false), Dev("ALTROVE", "10.66.0.4", true)]);
        Assert.False(w.CanWake(w.Rows.Single(r => r.Device == "MAI-VISTO")));
        Assert.Equal(WakePlanner.UnknownText("MAI-VISTO"), await w.WakeAsync(w.Rows.Single(r => r.Device == "MAI-VISTO")));
        w.Known.Remember("SPENTO", "10.66.0.5", Lan("SPENTO", "44-44-44-44-44-44"), DateTimeOffset.UtcNow);
        var text = await w.WakeAsync(w.Rows.Single(r => r.Device == "SPENTO"), localInfo: () => new PeerInfo { Name = "QUI" });
        Assert.Equal(WakePlanner.NoRelayText("SPENTO"), text);
    }

    [Fact]
    public async Task Occhiata_ImparaDaiPcAccesi()
    {
        var w = NewWatcher(ip => Task.FromResult<PeerInfo?>(ip == "10.66.0.4" ? Lan("UFFICIO", "55-55-55-55-55-55") : null));
        w.Process([Dev("UFFICIO", "10.66.0.4", true), Dev("pc", "10.66.0.9", true)]);
        for (int i = 0; i < 50 && w.Known.Find("UFFICIO") is null; i++)
            await Task.Delay(20);
        Assert.Equal("router:55-55-55-55-55-55", w.Known.Find("UFFICIO")!.Networks[0].Id);
        Assert.Null(w.Known.Find("pc")); // questo PC non si interroga
        Assert.True(File.Exists(Path.Combine(_dir, "utente", "pc-conosciuti.json")));
    }
}

/// <summary>Testi fra PC e desktop remoto in RdpManager.</summary>
public sealed class TestiEDesktopRemotoTests
{
    private static IncomingFile File(string name, long size) => new("id1", "PC-FISSO", name, size, DateTimeOffset.UtcNow);

    [Fact]
    public void Testo_RiconosciutoDalNome_EDallaDimensione()
    {
        Assert.True(VpnTextMessage.IsTextMessage(File("messaggio.mvpn.txt", 10)));
        Assert.True(VpnTextMessage.IsTextMessage(File("Appunti.MVPN.TXT", 10)));
        Assert.False(VpnTextMessage.IsTextMessage(File("note.txt", 10)));
        Assert.False(VpnTextMessage.IsTextMessage(File("messaggio.mvpn.txt", VpnTextMessage.MaxBytes + 1)));
        Assert.Equal("Testo da PC-FISSO", VpnTextMessage.Title(File("messaggio.mvpn.txt", 1)));
    }

    [Fact]
    public void Testo_VuotoOTroppoLungo_NonSiManda_EIlBomSparisce()
    {
        Assert.Throws<ArgumentException>(() => VpnTextMessage.Encode("   "));
        Assert.Throws<ArgumentException>(() => VpnTextMessage.Encode(new string('x', VpnTextMessage.MaxBytes + 1)));
        Assert.Equal("ciao è", VpnTextMessage.Decode(VpnTextMessage.Encode("ciao è")));
        Assert.Equal("ciao", VpnTextMessage.Decode([0xEF, 0xBB, 0xBF, (byte)'c', (byte)'i', (byte)'a', (byte)'o']));
    }

    [Fact]
    public async Task FileInArrivo_IlTestoSiMostraSenzaDomande_GliAltriFileSiScaricano()
    {
        var received = new List<string>();
        var shown = new List<string>();
        var c = new IncomingFilesCoordinator(() => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>([File("messaggio.mvpn.txt", 5), File("foto.jpg", 5) with { Id = "id2" }]),
            () => "ricevuti", (f, _) => { received.Add(f.FileName); return true; }, _ => { },
            (f, _) => { shown.Add(f.FileName); return Task.CompletedTask; });
        await c.CheckAsync();
        Assert.Equal(["messaggio.mvpn.txt"], shown);
        Assert.Equal(["foto.jpg"], received);
    }

    [Fact]
    public async Task Testo_404_SparisceInSilenzio_GliAltriErroriSiDicono()
    {
        // 404: l'ha già ritirato l'altra app (RdpManager aperto con lo stesso account), i testi non hanno il lucchetto
        var notes = new List<string>();
        var c = new IncomingFilesCoordinator(() => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>(
                [File("messaggio.mvpn.txt", 5), File("altro.mvpn.txt", 5) with { Id = "id2" }, File("terzo.mvpn.txt", 5) with { Id = "id3" }]),
            () => "ricevuti", (_, _) => true, notes.Add,
            (f, _) => throw (f.Id switch
            {
                "id1" => new SyncServerException(HttpStatusCode.NotFound, "not_found", "File non trovato."),
                "id2" => new SyncServerException(HttpStatusCode.NotFound, "", "Not Found"), // un 404 senza codice (proxy)
                _ => new SyncServerException(HttpStatusCode.InternalServerError, "internal", "Errore del server."),
            }));
        await c.CheckAsync();
        Assert.Equal(["Errore del server."], notes);
        Assert.True(VpnFileModel.IsGone(new SyncServerException(HttpStatusCode.NotFound, "", "")));
        Assert.True(VpnFileModel.IsGone(new SyncServerException(HttpStatusCode.Gone, "not_found", "")));
        Assert.False(VpnFileModel.IsGone(new SyncServerException(HttpStatusCode.Forbidden, "forbidden", "")));
        Assert.False(VpnFileModel.IsGone(new IOException("disco pieno")));
    }

    [Fact]
    public void DesktopRemoto_InRdpManager_ConNomeEIndirizzo_SoloSeAbbastanzaNuovo()
    {
        Assert.Equal(["--apri-pc", "PC FISSO", "10.66.0.3"], RdpManagerLauncher.Arguments("PC FISSO", "10.66.0.3"));
        Assert.False(RdpManagerLauncher.IsUsable(@"C:\non\esiste\RdpManager.exe"));
        Assert.Equal(new Version(1, 22, 0), RdpManagerLauncher.MinimumVersion);
    }

    [Fact]
    public void Installazione_RegolaDelFirewallPerIPcDellaRete()
    {
        var calls = new List<string>();
        var runner = new Recorder(calls);
        new ClientServiceInstaller(runner).Install(@"C:\Program Files\RdpManager VPN\RdpManagerVpn.exe");
        Assert.Contains("advfirewall firewall delete rule name=marshmelloVPN-PC-della-rete", calls);
        Assert.Contains(calls, c => c.StartsWith("advfirewall firewall add rule name=marshmelloVPN-PC-della-rete dir=in action=allow program=C:\\Program Files\\RdpManager VPN\\RdpManagerVpn.exe protocol=UDP localport=51830"));
        calls.Clear();
        new ClientServiceInstaller(runner).Uninstall();
        Assert.Contains("advfirewall firewall delete rule name=marshmelloVPN-PC-della-rete", calls);
    }

    private sealed class Recorder(List<string> calls) : ICommandRunner
    {
        public int Run(string file, params string[] args)
        {
            calls.Add(string.Join(' ', args));
            return 0;
        }
    }
}

/// <summary>Le finestre nuove si costruiscono e si disegnano senza errori (senza mostrarle).</summary>
public sealed class FinestreNuoveTests
{
    private static void OnSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); } catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null)
            throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void TestoInArrivo_EInviaTesto_SiDisegnano()
    {
        OnSta(() =>
        {
            var nowhere = Path.Combine(Path.GetTempPath(), "mvpn-prova-" + Guid.NewGuid().ToString("N"), "messaggi.dat");
            using (var f = new MessagesForm(new MarshmelloVpn.Core.ReceivedMessages(nowhere)))
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.Fill([new MarshmelloVpn.Core.ReceivedMessage(DateTimeOffset.Now, "PC-FISSO", "riga 1\nriga 2")]);
                f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.Size));
            }
            using var s = new SendTextForm("PC-FISSO", "dagli appunti");
            using var bmp2 = new Bitmap(s.Width, s.Height);
            s.DrawToBitmap(bmp2, new Rectangle(Point.Empty, s.Size));
            Assert.Equal("dagli appunti", s.Message);
        });
    }
}
