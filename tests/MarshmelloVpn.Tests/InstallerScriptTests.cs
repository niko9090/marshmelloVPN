using System.Text.RegularExpressions;

namespace MarshmelloVpn.Tests;

/// <summary>
/// installer\RdpManagerVpn.iss e installer\servizio.iss: servizio fermato e riavviato, installazione non conclusa, avvio per
/// tutti gli utenti, /MIGRA=1.
/// </summary>
public class InstallerScriptTests
{
    private static readonly string Iss = File.ReadAllText(RepoFile("installer", "RdpManagerVpn.iss"));
    private static readonly string Service = File.ReadAllText(RepoFile("installer", "servizio.iss"));

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "marshmelloVPN.sln")))
            dir = dir.Parent;
        return Path.Combine([dir?.FullName ?? throw new InvalidOperationException("marshmelloVPN.sln non trovato"), .. parts]);
    }

    private static string Section(string name)
    {
        int start = Iss.IndexOf("[" + name + "]", StringComparison.Ordinal);
        Assert.True(start >= 0, $"manca la sezione [{name}]");
        int end = Iss.IndexOf("\n[", start + 1, StringComparison.Ordinal);
        return Iss[start..(end < 0 ? Iss.Length : end)];
    }

    private static string Function(string text, string name)
    {
        int start = text.IndexOf(name, StringComparison.Ordinal);
        Assert.True(start >= 0, "manca " + name);
        return text[start..text.IndexOf("\nend;", start, StringComparison.Ordinal)];
    }

    private static string PrepareToInstall() => Function(Iss, "function PrepareToInstall");

    [Fact]
    public void Prima_di_installare_ferma_solo_il_proprio_servizio()
    {
        Assert.Contains("#include \"servizio.iss\"", Section("Code"));
        Assert.Contains("Result := PrepareService;", PrepareToInstall());
        Assert.Contains("#define ServiceName \"RdpManagerVpnClient\"", Service);
        var prepare = Function(Service, "function PrepareService");
        Assert.Contains("RunSc('stop {#ServiceName}')", prepare);
        // il servizio del tunnel integrato di RdpManager non si tocca qui (lo ferma solo --importa-rdpmanager)
        Assert.DoesNotMatch(new Regex(@"stop RdpManagerVpn['\s]"), Service + PrepareToInstall());
    }

    [Fact]
    public void Prima_di_installare_aspetta_il_servizio_fermo_davvero_e_chiude_solo_le_icone()
    {
        var prepare = Function(Service, "function PrepareService");
        // si aspetta STOPPED (prima bastava che non fosse più STOP_PENDING, e un servizio ancora acceso finiva ucciso)
        Assert.Contains("while not ServiceStateIs('STOPPED') do", prepare);
        Assert.Contains("#define StopWaitSeconds \"90\"", Service);
        // se non si ferma, l'installazione si annulla senza toccare i file: il servizio non si uccide mai
        Assert.Contains("Result := 'Il servizio di marshmelloVPN non si ferma", prepare);
        Assert.Contains("RunHidden('{#TaskkillExe}', '/F /FI \"SESSION ne 0\" /IM {#AppExe}')", prepare);
        Assert.Single(Regex.Matches(Service, Regex.Escape("RunHidden('{#TaskkillExe}'")));
        Assert.DoesNotContain("SERVICES eq", Service);
        Assert.DoesNotMatch(new Regex(@"/F /IM"), Service + PrepareToInstall());
        // acceso o no prima di fermarlo: alla fine riparte con --manuale se lo era
        Assert.Contains("ServiceWasRunning := ServiceStateIs('RUNNING') or ServiceStateIs('START_PENDING');", prepare);
        Assert.Contains("Result := ' --manuale'", Function(Service, "function ServiceStartArgs"));
    }

    [Fact]
    public void Installazione_non_conclusa_rimette_il_servizio_come_era_e_riapre_le_icone()
    {
        Assert.Contains("RestoreServiceIfUnfinished;", Function(Iss, "procedure DeinitializeSetup"));
        Assert.Contains("if CurStep = ssDone then", Function(Iss, "procedure CurStepChanged"));
        var restore = Function(Service, "procedure RestoreServiceIfUnfinished");
        Assert.Contains("if InstallDone or not (ServiceStopAsked or TraysClosed) then", restore);
        Assert.Contains("RunSc('start {#ServiceName} --manuale')", restore);
        Assert.Contains("WriteReopenRequest", restore);  // il servizio riapre le icone in tutte le sessioni
        Assert.Contains("'--riapri'", restore);          // e l'installer in quella di chi installa
        Assert.Contains("'ripristino'", Function(Service, "procedure WriteReopenRequest"));
        Assert.Equal("ripristino", RdpManagerVpn.ServiceUpdater.RestoreText);
        Assert.Contains("riapri-icone.txt", Service);
        Assert.Equal("riapri-icone.txt", MarshmelloVpn.Core.RemoteUpdate.ReopenFileName);
        Assert.Equal("--riapri", RdpManagerVpn.Program.ReopenArg);
    }

    [Fact]
    public void La_richiesta_di_riaprire_le_icone_scritta_dall_installer_la_legge_il_servizio()
    {
        // il formato di WriteReopenRequest (ora UTC dal sistema, «\n», «ripristino»): lo stesso letto da ReopenTraysIfUpdated
        Assert.Contains("Format('%.4d-%.2d-%.2dT%.2d:%.2d:%.2dZ', [T.Year, T.Month, T.Day, T.Hour, T.Minute, T.Second])", Service);
        Assert.Contains("Stamp + #10 + 'ripristino'", Service);
        var written = "2026-12-16T16:49:26Z\nripristino"; // com'è uscito dall'installer di prova
        var now = new DateTime(2026, 12, 16, 16, 50, 0, DateTimeKind.Utc);
        Assert.Equal(RdpManagerVpn.ServiceUpdater.RestoreText,
            MarshmelloVpn.Core.RemoteUpdate.ReadStamp(written, now, MarshmelloVpn.Core.RemoteUpdate.ReopenMaxAge));
    }

    [Fact]
    public void Dopo_l_installazione_il_servizio_si_riavvia_tranne_con_MIGRA()
    {
        var run = Section("Run");
        Assert.Contains("Parameters: \"--installa-servizio{code:ServiceStartArgs}\"; Check: not IsMigration;", run);
        Assert.Contains("Parameters: \"--installa-servizio --senza-avvio\"; Check: IsMigration;", run);
        Assert.Contains("Result := ExpandConstant('{param:MIGRA|0}') = '1';", Iss);
    }

    [Fact]
    public void Con_MIGRA_l_importazione_viene_dopo_il_servizio_fermo_e_aspetta_la_fine()
    {
        var run = Section("Run");
        int install = run.IndexOf("--installa-servizio --senza-avvio", StringComparison.Ordinal);
        int import = run.IndexOf("Parameters: \"--importa-rdpmanager\"; Check: IsMigration;", StringComparison.Ordinal);
        Assert.True(install >= 0 && import > install, "l'importazione deve venire dopo l'installazione del servizio senza avvio");
        var line = run[import..run.IndexOf('\n', import)];
        Assert.Contains("waituntilterminated", line);
        Assert.Contains("--configura", run);
        Assert.Contains("Check: HasConfigFile and not IsMigration;", run);
    }

    [Fact]
    public void L_icona_parte_all_accesso_di_tutti_gli_utenti_anche_con_installazione_silenziosa()
    {
        var reg = Section("Registry");
        Assert.Contains("Root: HKLM; Subkey: \"Software\\Microsoft\\Windows\\CurrentVersion\\Run\"; ValueType: string; ValueName: \"RdpManagerVPN\"; ValueData: \"\"\"{app}\\{#AppExe}\"\" --avvio-automatico\"; Flags: uninsdeletevalue", reg);
        Assert.Contains("Root: HKCU; Subkey: \"Software\\Microsoft\\Windows\\CurrentVersion\\Run\"; ValueType: none; ValueName: \"RdpManagerVPN\"; Flags: deletevalue", reg);
        var run = Section("Run");
        var trays = run.Split('\n').Where(l => l.Contains("postinstall")).ToList();
        Assert.Equal(2, trays.Count);
        Assert.All(trays, t => Assert.Contains("Check: not IsSystemAccount", t));
        Assert.All(trays, t => Assert.DoesNotContain("skipifsilent", t)); // dopo l'aggiornamento silenzioso l'icona si riapre
        // a mano: si apre la plancia (nessun parametro); silenzioso: solo il fumetto con la versione nuova
        Assert.Contains(trays, t => t.Contains("and not WizardSilent") && !t.Contains("Parameters:"));
        Assert.Contains(trays, t => t.Contains("and WizardSilent") && t.Contains("Parameters: \"--dopo-aggiornamento\""));
    }

    [Fact]
    public void Nomi_fissi_per_aggiornare_le_installazioni_esistenti()
    {
        Assert.Contains("AppId={{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}", Iss);
        Assert.Contains("DefaultDirName={autopf}\\RdpManager VPN", Iss);
        Assert.Contains("#define AppExe \"RdpManagerVpn.exe\"", Iss);
        Assert.Contains("OutputBaseFilename=RdpManagerVPN-Setup", Iss);
        Assert.Contains("AppUpdatesURL=https://github.com/niko9090/marshmelloVPN/releases", Iss);
    }
}
