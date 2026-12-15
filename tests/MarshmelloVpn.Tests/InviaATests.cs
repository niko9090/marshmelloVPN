using MarshmelloVpn.Core;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>«Invia a → marshmelloVPN» di Esplora file e cartella dei file ricevuti (2.5.0).</summary>
public class InviaATests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-inviaa-" + Guid.NewGuid().ToString("N"));

    public InviaATests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ── il comando «--invia» ──

    [Fact]
    public void Comando_SoloSeIlPrimoArgomentoEInvia()
    {
        Assert.Null(SendToRequest.Parse([]));
        Assert.Null(SendToRequest.Parse(["--avvio-automatico"]));
        Assert.Null(SendToRequest.Parse([@"C:\a.txt", "--invia"]));
    }

    [Fact]
    public void Comando_PercorsiPulitiESenzaDoppioni()
    {
        var files = SendToRequest.Parse(["--INVIA", @"C:\a b.txt", "\"C:\\c.txt\"", "  ", @"c:\A B.TXT"]);
        Assert.Equal([@"C:\a b.txt", @"C:\c.txt"], files);
    }

    [Fact]
    public void Comando_SenzaFile_ElencoVuotoNonNullo()
    {
        var files = SendToRequest.Parse(["--invia"]);
        Assert.NotNull(files);
        Assert.Empty(files);
    }

    [Fact]
    public void Comando_UnFileDiConfigurazioneSiInviaComeGliAltri()
    {
        // Program guarda «--invia» prima del file di configurazione: qui si controlla che il percorso resti fra i file
        Assert.Equal([@"C:\casa.rdpmconfig"], SendToRequest.Parse(["--invia", @"C:\casa.rdpmconfig"]));
    }

    [Fact]
    public void FileECartelle_SiDividono()
    {
        var file = Path.Combine(_dir, "a.txt");
        File.WriteAllText(file, "x");
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "cartella")).FullName;
        var (files, skipped) = SendToRequest.Split([file, folder, Path.Combine(_dir, "non-esiste.txt")]);
        Assert.Equal([file], files);
        Assert.Equal(2, skipped.Count);
    }

    // ── le richieste lasciate all'icona ──

    [Fact]
    public void Richieste_SiPrendonoInOrdineUnaVoltaSola()
    {
        var inbox = SendToRequest.InboxFolder(_dir);
        var t = new DateTime(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);
        SendToRequest.Write(inbox, [@"C:\uno.txt", @"C:\due.txt"], t);
        SendToRequest.Write(inbox, [@"C:\tre.txt", @"c:\UNO.txt"], t.AddSeconds(1));

        Assert.Equal([@"C:\uno.txt", @"C:\due.txt", @"C:\tre.txt"], SendToRequest.TakeAll(inbox, DateTime.UtcNow));
        Assert.Empty(Directory.GetFiles(inbox));
        Assert.Empty(SendToRequest.TakeAll(inbox, DateTime.UtcNow));
    }

    [Fact]
    public void Richieste_ConservanoINomiConAccentiESpazi()
    {
        var inbox = SendToRequest.InboxFolder(_dir);
        SendToRequest.Write(inbox, [@"C:\Users\nikò\Documenti miei\città è.pdf"]);
        Assert.Equal([@"C:\Users\nikò\Documenti miei\città è.pdf"], SendToRequest.TakeAll(inbox, DateTime.UtcNow));
    }

    [Fact]
    public void Richieste_Vecchie_SiButtanoSenzaAprireNiente()
    {
        var inbox = SendToRequest.InboxFolder(_dir);
        SendToRequest.Write(inbox, [@"C:\uno.txt"]);
        var now = DateTime.UtcNow;
        Assert.Empty(SendToRequest.TakeAll(inbox, now, _ => now - SendToRequest.MaxAge - TimeSpan.FromSeconds(1)));
        Assert.Empty(Directory.GetFiles(inbox));
    }

    [Fact]
    public void Richieste_AMetaOSenzaCartella_NonSiLeggono()
    {
        Assert.Empty(SendToRequest.TakeAll(Path.Combine(_dir, "mai-creata"), DateTime.UtcNow));
        var inbox = Directory.CreateDirectory(SendToRequest.InboxFolder(_dir)).FullName;
        File.WriteAllText(Path.Combine(inbox, "20261212200000000-abcdef12.tmp"), @"C:\uno.txt");
        Assert.Empty(SendToRequest.TakeAll(inbox, DateTime.UtcNow));
        Assert.Single(Directory.GetFiles(inbox)); // il file temporaneo di un altro avvio non si tocca
    }

    [Fact]
    public void Segnale_ArrivaSoloSeLIconaAscolta()
    {
        var name = @"Local\RdpManagerVPN.InviaA.prova-" + Guid.NewGuid().ToString("N");
        Assert.False(SendToSignal.TrySignal(name));
        using var signal = SendToSignal.Create(name);
        Assert.True(SendToSignal.TrySignal(name));
        Assert.True(signal.WaitOne(0));
    }

    // ── a chi si può inviare ──

    [Fact]
    public void Destinatari_SoloIPcDelProprioAccount_PrimaQuelliAccesi()
    {
        VpnDashboardRow Row(string name, string address, bool on, string? owner) => new(name, address, on, on ? "Collegato" : "Non collegato", "", name, "", owner);
        var rows = new[]
        {
            Row("PC-FISSO", "10.66.0.3", true, "nicholas"),      // questo PC
            Row("Zeta spento", "10.66.0.9", false, "nicholas"),
            Row("PC di un altro", "10.66.0.20", true, "altro"),
            Row("Aiutante", "10.66.0.10", true, null),            // server vecchio: senza proprietario vale come proprio
            Row("Bravo spento", "10.66.0.4", false, "NICHOLAS"),
        };
        var targets = SendToRequest.Targets(rows, "10.66.0.3", "nicholas");
        Assert.Equal(["Aiutante", "Bravo spento", "Zeta spento"], targets.Select(r => r.Name));
    }

    [Fact]
    public void Testi()
    {
        Assert.Equal("Invia «foto.jpg» a…", SendToRequest.Heading([@"C:\x\foto.jpg"]));
        Assert.Equal("Invia 3 file a…", SendToRequest.Heading(["a", "b", "c"]));
        Assert.Equal("File inviato a Aiutante.", SendToRequest.DoneText(1, "Aiutante"));
        Assert.Equal("2 file inviati a Aiutante.", SendToRequest.DoneText(2, "Aiutante"));
        Assert.Equal("Invio di «a.txt» a Aiutante…", SendToRequest.ProgressText("a.txt", 1, 1, "Aiutante"));
        Assert.Equal("Invio di «b.txt» a Aiutante (2 di 3)…", SendToRequest.ProgressText("b.txt", 2, 3, "Aiutante"));
        Assert.Equal("Aiutante", SendToRequest.TargetText(new VpnDashboardRow("Aiutante", "10.66.0.10", true, "", "")));
        Assert.StartsWith("Portatile  (non collegato", SendToRequest.TargetText(new VpnDashboardRow("Portatile", "10.66.0.9", false, "", "")));
    }

    // ── la voce nel menu «Invia a» ──

    [Fact]
    public void Voce_SiCreaUnaVoltaESiCorreggeSeIlProgrammaSiSposta()
    {
        var sendTo = Directory.CreateDirectory(Path.Combine(_dir, "SendTo")).FullName;
        var exe = Path.Combine(_dir, "RdpManagerVpn.exe");
        var moved = Path.Combine(_dir, "altrove", "RdpManagerVpn.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.WriteAllText(exe, "");
        File.WriteAllText(moved, "");
        var link = SendToShortcut.PathIn(sendTo);
        Assert.Equal("marshmelloVPN.lnk", Path.GetFileName(link));

        Assert.True(SendToShortcut.TryEnsure(exe, sendTo));
        Assert.True(File.Exists(link));
        var written = File.GetLastWriteTimeUtc(link);
        File.SetLastWriteTimeUtc(link, written.AddDays(-1));

        Assert.True(SendToShortcut.TryEnsure(exe, sendTo)); // già a posto: non si riscrive
        Assert.Equal(written.AddDays(-1), File.GetLastWriteTimeUtc(link));

        Assert.True(SendToShortcut.TryEnsure(moved, sendTo)); // programma spostato: si corregge
        Assert.NotEqual(written.AddDays(-1), File.GetLastWriteTimeUtc(link));

        SendToShortcut.TryRemove(sendTo);
        Assert.False(File.Exists(link));
        SendToShortcut.TryRemove(sendTo); // due volte: nessun errore
    }

    [Fact]
    public void Voce_SenzaCartella_NessunErrore()
    {
        Assert.False(SendToShortcut.TryEnsure(Path.Combine(_dir, "RdpManagerVpn.exe"), Path.Combine(_dir, "non-esiste")));
        SendToShortcut.TryRemove(Path.Combine(_dir, "non-esiste"));
    }

    // ── la cartella dei file ricevuti ──

    [Fact]
    public void Download_ValeLaCartellaCheDiceWindows_AncheSuUnAltroDisco()
    {
        // «Download» spostata su E: (profilo su C:): prima si finiva in C:\Users\nome, perché C:\Users\nome\Downloads non esiste
        Assert.Equal(@"E:\Users\nome\Downloads", VpnFileModel.DefaultFolder(@"E:\Users\nome\Downloads", @"C:\Users\nome", _ => false));
    }

    [Fact]
    public void Download_SeWindowsNonLaDice_ComePrima()
    {
        Assert.Equal(@"C:\Users\nome\Downloads", VpnFileModel.DefaultFolder(null, @"C:\Users\nome", _ => true));
        Assert.Equal(@"C:\Users\nome", VpnFileModel.DefaultFolder(" ", @"C:\Users\nome", _ => false));
        Assert.Equal("Downloads", VpnFileModel.DefaultFolder(null, "", _ => false));
    }

    [Fact]
    public void Download_SuQuestoPc_EUnPercorsoCompleto()
    {
        var known = KnownDownloads.Find();
        Assert.False(string.IsNullOrWhiteSpace(known));
        Assert.True(Path.IsPathFullyQualified(known!));
        Assert.Equal(known, VpnFileModel.DefaultFolder());
    }

    [Fact]
    public void CartellaScelta_ValeSeIlDiscoCE_AltrimentiDownload()
    {
        const string download = @"C:\Users\nome\Downloads";
        Assert.Equal(download, VpnFileModel.ReceiveFolder(null, download, _ => true));
        Assert.Equal(download, VpnFileModel.ReceiveFolder("  ", download, _ => true));
        Assert.Equal(@"D:\Ricevuti", VpnFileModel.ReceiveFolder(@" D:\Ricevuti ", download, _ => true));
        Assert.Equal(@"D:\Ricevuti\vpn", VpnFileModel.ReceiveFolder(@"D:\Ricevuti\altro\..\vpn", download, _ => true));
        Assert.Equal(download, VpnFileModel.ReceiveFolder(@"Ricevuti\vpn", download, _ => true));   // non completo
        Assert.Equal(download, VpnFileModel.ReceiveFolder(@"D:\Ricevuti", download, _ => false));   // disco tolto
        Assert.Equal(download, VpnFileModel.ReceiveFolder("D:\\Rice\0vuti", download, _ => true));  // percorso non valido
    }

    [Fact]
    public void CartellaScelta_RisceglierDownloadRimetteIlPredefinito()
    {
        const string download = @"E:\Users\nome\Downloads";
        Assert.Equal("", VpnFileModel.ReceiveChoice(@"e:\users\nome\downloads\", download));
        Assert.Equal(@"D:\Ricevuti", VpnFileModel.ReceiveChoice(@" D:\Ricevuti ", download));
    }

    [Fact]
    public void Impostazioni_LaCartellaSiSalva_ELeVecchieRestanoValide()
    {
        var path = Path.Combine(_dir, "impostazioni.json");
        Assert.Equal("", new ClientSettings().CartellaFileRicevuti);

        File.WriteAllText(path, """{ "AvviaConWindows": false, "SempreViaHttps": true }"""); // file della 2.4.2
        var old = ClientSettings.Load(path);
        Assert.False(old.AvviaConWindows);
        Assert.True(old.SempreViaHttps);
        Assert.Equal("", old.CartellaFileRicevuti);

        (old with { CartellaFileRicevuti = @"D:\Ricevuti" }).Save(path);
        var saved = ClientSettings.Load(path);
        Assert.Equal(@"D:\Ricevuti", saved.CartellaFileRicevuti);
        Assert.True(saved.SempreViaHttps);
    }

    [Fact]
    public void Impostazioni_LaVecchiaVoceChiediPrimaSiIgnora()
    {
        // file della 2.5–2.9 con «Chiedi prima di salvare i file in arrivo» acceso: si legge lo stesso, e la voce sparisce
        var path = Path.Combine(_dir, "impostazioni.json");
        File.WriteAllText(path, """{ "CartellaFileRicevuti": "D:\\Ricevuti", "ChiediPrimaDiSalvare": true }""");

        var old = ClientSettings.Load(path);
        Assert.Equal(@"D:\Ricevuti", old.CartellaFileRicevuti);

        old.Save(path);
        Assert.DoesNotContain("ChiediPrima", File.ReadAllText(path));
    }
}
