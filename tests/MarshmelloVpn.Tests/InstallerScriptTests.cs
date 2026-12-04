using System.Text.RegularExpressions;

namespace MarshmelloVpn.Tests;

/// <summary>installer\RdpManagerVpn.iss: servizio fermato e riavviato, avvio per tutti gli utenti, /MIGRA=1.</summary>
public class InstallerScriptTests
{
    private static readonly string Iss = File.ReadAllText(RepoFile("installer", "RdpManagerVpn.iss"));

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

    private static string PrepareToInstall()
    {
        int start = Iss.IndexOf("function PrepareToInstall", StringComparison.Ordinal);
        Assert.True(start >= 0);
        return Iss[start..Iss.IndexOf("\nend;", start, StringComparison.Ordinal)];
    }

    [Fact]
    public void Prima_di_installare_ferma_solo_il_proprio_servizio()
    {
        var prepare = PrepareToInstall();
        Assert.Contains("'stop RdpManagerVpnClient'", prepare);
        // il servizio del tunnel integrato di RdpManager non si tocca qui (lo ferma solo --importa-rdpmanager)
        Assert.DoesNotMatch(new Regex(@"stop RdpManagerVpn['\s]"), prepare);
        Assert.Contains("taskkill", prepare);
    }

    [Fact]
    public void Dopo_l_installazione_il_servizio_si_riavvia_tranne_con_MIGRA()
    {
        var run = Section("Run");
        Assert.Contains("Parameters: \"--installa-servizio\"; Check: not IsMigration;", run);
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
