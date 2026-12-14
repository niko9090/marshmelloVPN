using MarshmelloVpn.Core;
using RdpManagerVpn;
using Xunit;

namespace MarshmelloVpn.Tests;

/// <summary>
/// L'aggiornamento senza domande (2.9.0): la versione nuova trovata dal controllo automatico la installa il servizio, con la
/// stessa richiesta dell'aggiornamento chiesto da un altro dispositivo; senza il servizio adatto resta il percorso di prima.
/// </summary>
public sealed class AggiornaDaSoloTests : IDisposable
{
    private static readonly Version V290 = new(2, 9, 0), V281 = new(2, 8, 1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-aggiorna-" + Guid.NewGuid().ToString("N"));

    public AggiornaDaSoloTests() => Directory.CreateDirectory(_dir);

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

    [Fact]
    public void Percorso_ServizioDalla260_AltrimentiQuelloDiPrima()
    {
        Assert.Equal(LocalUpdateRoute.DiPrima, LocalUpdate.Route(serviceInstalled: false, V290));
        Assert.Equal(LocalUpdateRoute.DiPrima, LocalUpdate.Route(serviceInstalled: true, null)); // versione illeggibile
        Assert.Equal(LocalUpdateRoute.DiPrima, LocalUpdate.Route(serviceInstalled: true, new Version(2, 5, 9)));
        Assert.Equal(LocalUpdateRoute.Servizio, LocalUpdate.Route(serviceInstalled: true, new Version(2, 6, 0)));
        Assert.Equal(LocalUpdateRoute.Servizio, LocalUpdate.Route(serviceInstalled: true, V290));
    }

    [Theory]
    [InlineData(LocalUpdateRoute.Servizio, true, false, false, AutoUpdateStep.Chiedi)]
    [InlineData(LocalUpdateRoute.Servizio, true, true, false, AutoUpdateStep.AspettaTrasferimenti)]
    [InlineData(LocalUpdateRoute.Servizio, false, false, false, AutoUpdateStep.AspettaServizio)]
    [InlineData(LocalUpdateRoute.Servizio, true, false, true, AutoUpdateStep.DopoUnGiorno)]
    [InlineData(LocalUpdateRoute.Servizio, true, true, true, AutoUpdateStep.DopoUnGiorno)]
    [InlineData(LocalUpdateRoute.DiPrima, true, false, false, AutoUpdateStep.DiPrima)]
    [InlineData(LocalUpdateRoute.DiPrima, false, true, true, AutoUpdateStep.DiPrima)]
    public void Automatico_MaiConTrasferimentiNeColServizioFermo_UnaVoltaAlGiorno(
        LocalUpdateRoute route, bool serviceRunning, bool transfers, bool recently, AutoUpdateStep expected) =>
        Assert.Equal(expected, LocalUpdate.DecideAuto(route, serviceRunning, transfers, recently));

    [Fact]
    public void Tentativo_ContaUnGiorno_SeLaVersioneNonGiraAncora()
    {
        var now = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        Assert.False(LocalUpdate.AttemptedRecently(_dir, now, V281)); // mai tentato
        LocalUpdate.RecordAttempt(_dir, now, V290);
        Assert.True(LocalUpdate.AttemptedRecently(_dir, now.AddHours(23), V281));
        Assert.False(LocalUpdate.AttemptedRecently(_dir, now.AddHours(25), V281)); // il giorno dopo si riprova
        Assert.False(LocalUpdate.AttemptedRecently(_dir, now.AddHours(1), V290)); // riuscito: non blocca una versione ancora più nuova
        File.WriteAllText(Path.Combine(_dir, LocalUpdate.AttemptFileName), "rovinato");
        Assert.False(LocalUpdate.AttemptedRecently(_dir, now, V281));
    }

    [Fact]
    public void EseguibileDelServizio_DallaRigaDiComando()
    {
        Assert.Equal(@"C:\Program Files\RdpManager VPN\RdpManagerVpn.exe",
            LocalUpdate.ExePathOf(@"""C:\Program Files\RdpManager VPN\RdpManagerVpn.exe"" --servizio"));
        Assert.Equal(@"C:\Programmi\Vpn.exe", LocalUpdate.ExePathOf(@"C:\Programmi\Vpn.exe --servizio"));
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("SystemRoot")!, "vpn.exe"),
            LocalUpdate.ExePathOf(@"%SystemRoot%\vpn.exe"));
        Assert.Null(LocalUpdate.ExePathOf(null));
        Assert.Null(LocalUpdate.ExePathOf("  "));
        Assert.Null(LocalUpdate.ExePathOf(@""""));
        Assert.Null(LocalUpdate.InstalledServiceVersion("ServizioCheNonEsiste-" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void Richiesta_DiceChiLHaChiesta_EUnServizioDiPrimaLaAccetta()
    {
        var now = DateTime.UtcNow;
        Assert.NotNull(ServiceUpdateWatch.Request(_dir, now, V290, automatic: true));
        var text = File.ReadAllText(Path.Combine(_dir, RemoteUpdate.RequestFileName));
        // il servizio (anche quello della 2.6.0) accetta ogni richiesta recente: chi l'ha chiesta va solo nel registro
        Assert.Equal(RemoteUpdate.AutoRequester, RemoteUpdate.ReadStamp(text, now, RemoteUpdate.RequestMaxAge));
        Assert.NotNull(ServiceUpdateWatch.Request(_dir, now, V290, automatic: false));
        text = File.ReadAllText(Path.Combine(_dir, RemoteUpdate.RequestFileName));
        Assert.Equal(RemoteUpdate.LocalRequester, RemoteUpdate.ReadStamp(text, now, RemoteUpdate.RequestMaxAge));
        // cartella che non si può creare (c'è un file con quel nome): niente richiesta, si usa il percorso di prima
        File.WriteAllText(Path.Combine(_dir, "blocco"), "");
        Assert.Null(ServiceUpdateWatch.Request(Path.Combine(_dir, "blocco", "sotto"), now, V290, automatic: true));
    }

    [Fact]
    public void Registro_DelServizio_DiceChiHaChiesto()
    {
        Assert.Equal("aggiornamento automatico", RemoteUpdate.RequesterText(RemoteUpdate.AutoRequester));
        Assert.Equal("aggiornamento chiesto con «Installa adesso»", RemoteUpdate.RequesterText(RemoteUpdate.LocalRequester));
        Assert.Equal("aggiornamento chiesto da PC-AZIENDA", RemoteUpdate.RequesterText("PC-AZIENDA"));
        Assert.Equal("aggiornamento chiesto da un altro dispositivo", RemoteUpdate.RequesterText(""));
    }

    [Fact]
    public void Servizio_PassiNellaPlancia_PoiInstalla()
    {
        var start = DateTime.UtcNow.AddSeconds(-1);
        var w = ServiceUpdateWatch.Request(_dir, start, V290, automatic: true)!;
        Assert.Equal(ServiceUpdateEventKind.Niente, w.Poll(start.AddSeconds(2)).Kind); // il servizio non l'ha ancora letta

        TakeRequest();
        Progress(UpdatePhase.Scarico, 40, "2.9.1"); // il servizio installa sempre l'ultima
        var e = w.Poll(start.AddSeconds(4));
        Assert.Equal(ServiceUpdateEventKind.Passo, e.Kind);
        Assert.Equal(new UpdateStep(UpdateStage.Scaricamento, 0.4, new Version(2, 9, 1)), e.Step);
        Assert.Equal(ServiceUpdateEventKind.Niente, w.Poll(start.AddSeconds(6)).Kind); // stesso passo: niente di nuovo

        Progress(UpdatePhase.Verifica, 100, "2.9.1");
        Assert.Equal(UpdateStage.Verifica, w.Poll(start.AddSeconds(8)).Step?.Stage);
        Progress(UpdatePhase.Installo, 100, "2.9.1");
        e = w.Poll(start.AddSeconds(10));
        Assert.Equal(ServiceUpdateEventKind.Installa, e.Kind);
        Assert.Equal(UpdateStage.Installazione, e.Step?.Stage);
        // durante l'installazione l'icona aspetta di essere chiusa: niente «silenzio»
        Assert.Equal(ServiceUpdateEventKind.Niente, w.Poll(start.AddHours(1)).Kind);
    }

    [Fact]
    public void Servizio_NonRiuscito_OGiaAggiornata()
    {
        var start = DateTime.UtcNow.AddSeconds(-1);
        var w = ServiceUpdateWatch.Request(_dir, start, V290, automatic: false)!;
        TakeRequest();
        Progress(UpdatePhase.GiaAggiornata, 100, "2.9.0");
        Assert.Equal(ServiceUpdateEventKind.GiaAggiornata, w.Poll(start.AddSeconds(3)).Kind);

        File.WriteAllText(Path.Combine(_dir, RemoteUpdate.FailedFileName), RemoteUpdate.Stamp(DateTime.UtcNow, "GitHub non risponde."));
        var e = w.Poll(start.AddSeconds(5));
        Assert.Equal((ServiceUpdateEventKind.NonRiuscito, "GitHub non risponde."), (e.Kind, e.Reason));
    }

    [Fact]
    public void FileDelServizio_DiPrimaDellaRichiesta_NonContano()
    {
        // avanzamento e errore di un aggiornamento chiesto ore prima da un altro dispositivo
        Progress(UpdatePhase.Errore, 100, "2.8.1");
        File.WriteAllText(Path.Combine(_dir, RemoteUpdate.FailedFileName), RemoteUpdate.Stamp(DateTime.UtcNow, "vecchio"));
        var old = DateTime.UtcNow.AddMinutes(-30);
        File.SetLastWriteTimeUtc(Path.Combine(_dir, RemoteUpdate.ProgressFileName), old);
        File.SetLastWriteTimeUtc(Path.Combine(_dir, RemoteUpdate.FailedFileName), old);

        var start = DateTime.UtcNow.AddSeconds(-1);
        var w = ServiceUpdateWatch.Request(_dir, start, V290, automatic: true)!;
        Assert.Equal(ServiceUpdateEventKind.Niente, w.Poll(start.AddSeconds(3)).Kind);
    }

    [Fact]
    public void RichiestaNonLetta_SiTogli_EServizioZitto_SiSmetteDiAspettare()
    {
        var start = DateTime.UtcNow.AddSeconds(-1);
        var w = ServiceUpdateWatch.Request(_dir, start, V290, automatic: true)!;
        Assert.Equal(ServiceUpdateEventKind.Niente, w.Poll(start + LocalUpdate.PickupTimeout - TimeSpan.FromSeconds(1)).Kind);
        Assert.Equal(ServiceUpdateEventKind.NonLetta, w.Poll(start + LocalUpdate.PickupTimeout + TimeSpan.FromSeconds(1)).Kind);
        w.Withdraw();
        Assert.False(File.Exists(Path.Combine(_dir, RemoteUpdate.RequestFileName))); // non parte più tardi

        // letta, ma poi più niente (servizio fermato a metà): dopo dieci minuti l'icona torna come prima
        var w2 = ServiceUpdateWatch.Request(_dir, start, V290, automatic: true)!;
        TakeRequest();
        Assert.Equal(ServiceUpdateEventKind.Niente, w2.Poll(start + LocalUpdate.SilenceTimeout - TimeSpan.FromSeconds(1)).Kind);
        Assert.Equal(ServiceUpdateEventKind.Silenzio, w2.Poll(start + LocalUpdate.SilenceTimeout + TimeSpan.FromSeconds(1)).Kind);
    }

    [Fact]
    public void Passi_DelServizio_ComeQuelliDellaPlancia()
    {
        Assert.Equal(new UpdateStep(UpdateStage.Controllo, 0, V281), LocalUpdate.StepOf(new RemoteUpdateStatus(UpdatePhase.Controllo, 0, "2.8.1"), V290));
        Assert.Equal(V290, LocalUpdate.StepOf(new RemoteUpdateStatus(UpdatePhase.Verifica, 100, "rovinata"), V290)?.Version);
        Assert.Null(LocalUpdate.StepOf(new RemoteUpdateStatus(UpdatePhase.Fatto, 100, "2.9.0"), V290));
        Assert.Equal("Installo la 2.9.0 appena finiscono i trasferimenti di file in corso…",
            PlanciaText.UpdateStepText(new UpdateStep(UpdateStage.Attesa, 0, V290)));
        Assert.Equal("Pippo ha chiesto di aggiornare marshmelloVPN alla 2.9.0: la installo appena finiscono i trasferimenti di file in corso.",
            RemoteUpdate.WaitingNotice("Pippo", V290));
    }

    private void TakeRequest() => File.Delete(Path.Combine(_dir, RemoteUpdate.RequestFileName));

    private void Progress(UpdatePhase phase, int percent, string version) =>
        File.WriteAllText(Path.Combine(_dir, RemoteUpdate.ProgressFileName),
            RemoteUpdate.Stamp(DateTime.UtcNow, RemoteUpdate.StatusBody(phase, percent, version)));
}
