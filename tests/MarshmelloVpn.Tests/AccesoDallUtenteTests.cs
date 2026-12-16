using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Il segno «acceso dall'utente» (2.10.2): «Connetti» lo scrive, «Disconnetti» lo toglie, e all'avvio del servizio vale
/// come «--manuale» finché il PC resta acceso (aggiornamento, riavvio del servizio dopo un errore).
/// </summary>
public sealed class AccesoDallUtenteTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-acceso-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];

    // il PC: avvio di Windows numero 180, acceso da 2 ore alle 8
    private uint? _bootId = 180;
    private DateTime _now = T0;
    private long _uptimeMs = (long)TimeSpan.FromHours(2).TotalMilliseconds;

    public AccesoDallUtenteTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string MarkPath => Path.Combine(_dir, UserStartMark.FileName);

    /// <summary>Il file del segno come lo usa il servizio, ma con file normali e l'avvio di Windows di prova.</summary>
    private UserStartMarkFile Service() => new(MarkPath, p => File.Exists(p) ? File.ReadAllText(p) : null, File.WriteAllText,
        () => UserStartMark.At(_bootId, _now, _uptimeMs), _log.Add);

    /// <summary>Il tempo passa senza riavviare il PC.</summary>
    private void Wait(TimeSpan time)
    {
        _now += time;
        _uptimeMs += (long)time.TotalMilliseconds;
    }

    /// <summary>Il PC si riavvia: nuovo numero di avvio e tempo dall'avvio che riparte.</summary>
    private void RebootPc(TimeSpan after)
    {
        _now += after;
        _bootId = _bootId + 1;
        _uptimeMs = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
    }

    private static readonly ClientSettings SenzaAvvioConWindows = new() { AvviaConWindows = false };

    [Fact]
    public void ServizioRiavviatoDopoUnAggiornamento_ColSegno_RiaccendeIlTunnel()
    {
        Assert.True(Service().StartedByUser(manualArgument: true)); // «Connetti»: il servizio parte con --manuale
        Assert.True(File.Exists(MarkPath));
        Wait(TimeSpan.FromHours(3));

        // l'aggiornamento (o Windows dopo un errore) fa ripartire il servizio senza --manuale: un processo nuovo
        bool manual = Service().StartedByUser(manualArgument: false);
        Assert.True(manual);
        Assert.True(ServicePolicy.ShouldConnectAtStart(SenzaAvvioConWindows, manual)); // il tunnel si riaccende
        Assert.Contains(_log, l => l.StartsWith("Acceso dall'utente prima di questo avvio del servizio", StringComparison.Ordinal));
        Assert.True(File.Exists(MarkPath)); // e resta per il prossimo
    }

    [Fact]
    public void DopoIlRiavvioDelPc_IlSegnoNonVale_ContaAvviaConWindows()
    {
        Service().StartedByUser(manualArgument: true);
        RebootPc(after: TimeSpan.FromMinutes(5));

        bool manual = Service().StartedByUser(manualArgument: false);
        Assert.False(manual);
        Assert.False(ServicePolicy.ShouldConnectAtStart(SenzaAvvioConWindows, manual)); // come prima della 2.10.2
        Assert.True(ServicePolicy.ShouldConnectAtStart(new ClientSettings(), manual));
        Assert.False(File.Exists(MarkPath)); // il segno di un avvio di prima si cancella
        Assert.Empty(_log);
    }

    [Fact]
    public void DopoIlRiavvioDelPc_AncheSenzaNumeroDiAvvio_IlSegnoNonVale()
    {
        _bootId = null; // il numero dell'avvio non si legge: decide l'ora di partenza di Windows
        Service().StartedByUser(manualArgument: true);
        Wait(TimeSpan.FromHours(1));
        Assert.True(Service().IsSet());

        _now += TimeSpan.FromMinutes(10);
        _uptimeMs = (long)TimeSpan.FromHours(5).TotalMilliseconds; // acceso da più tempo, ma partito un'altra volta
        Assert.False(Service().IsSet());
    }

    [Fact]
    public void Disconnetti_TogliIlSegno()
    {
        var service = Service();
        service.StartedByUser(manualArgument: true);
        service.Clear(); // STOP («Disconnetti», installazione) o spegnimento di Windows
        Assert.False(File.Exists(MarkPath));
        Assert.False(Service().StartedByUser(manualArgument: false));
    }

    [Theory]
    [InlineData(180u, 200_000L, 180u, 100_000L, false)]  // tempo dall'avvio più basso: un altro avvio
    [InlineData(180u, 100_000L, 181u, 900_000L, false)]  // numero dell'avvio diverso
    [InlineData(180u, 100_000L, 180u, 900_000L, true)]
    public void StessoAvvio_ConIlNumeroDellAvvio(uint before, long upBefore, uint now, long upNow, bool same)
    {
        var mark = UserStartMark.At(before, T0, upBefore);
        var current = UserStartMark.At(now, T0 + TimeSpan.FromMilliseconds(upNow - upBefore), upNow);
        Assert.Equal(same, mark.SameBoot(current));
    }

    [Fact]
    public void StessoAvvio_SenzaNumero_L_oraDiPartenzaConTrentaSecondiDiMargine()
    {
        var mark = UserStartMark.At(null, T0, 100_000);
        Assert.True(mark.SameBoot(UserStartMark.At(null, T0.AddHours(1).AddSeconds(20), 100_000 + 3_600_000)));  // orologio spostato di 20 s
        Assert.False(mark.SameBoot(UserStartMark.At(null, T0.AddHours(1).AddMinutes(2), 100_000 + 3_600_000))); // di 2 minuti: non vale
        Assert.True(mark.SameBoot(UserStartMark.At(181, T0.AddHours(1), 100_000 + 3_600_000)));                // un numero solo: l'ora
    }

    [Fact]
    public void Formato_AndataERitorno()
    {
        var mark = UserStartMark.At(180, T0, 7_200_000);
        var text = mark.Format();
        Assert.Equal("avvio-windows=2026-12-16T06:00:00.0000000Z\nda-avvio-ms=7200000\nnumero-avvio=180\n", text);
        Assert.Equal(mark, UserStartMark.Parse(text));
        var noId = UserStartMark.At(null, T0, 5);
        Assert.Equal(noId, UserStartMark.Parse(noId.Format()));
        Assert.Equal(mark, UserStartMark.Parse(text.Replace("\n", "\r\n")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rovinato")]
    [InlineData("avvio-windows=2026-12-16T06:00:00\nda-avvio-ms=5\n")]        // senza «Z»: non è UTC
    [InlineData("avvio-windows=2026-12-16T06:00:00Z\nda-avvio-ms=-5\n")]
    [InlineData("da-avvio-ms=5\n")]
    public void Formato_RovinatoNonVale(string? text) => Assert.Null(UserStartMark.Parse(text));

    [Fact]
    public void FileCheNonSiLeggeONonSiScrive_NessunErrore_ContaAvviaConWindows()
    {
        var broken = new UserStartMarkFile(MarkPath, _ => throw new IOException("disco"), (_, _) => throw new UnauthorizedAccessException("negato"),
            () => UserStartMark.At(_bootId, _now, _uptimeMs), _log.Add);
        Assert.True(broken.StartedByUser(manualArgument: true)); // «Connetti» vale lo stesso, il segno non si salva
        Assert.Contains(_log, l => l.StartsWith("Segno «acceso dall'utente» non salvato", StringComparison.Ordinal));
        Assert.False(broken.StartedByUser(manualArgument: false));
    }

    [Fact]
    public void SegnoScrittoDaUnUtente_NonVale()
    {
        // il file vero si legge solo se lo possono scrivere solo SYSTEM e gli amministratori: uno messo da un utente no
        var programData = Path.Combine(_dir, "programdata");
        var path = Path.Combine(ClientPaths.DataDirectory(programData), UserStartMark.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, UserStartMark.Current().Format());
        Assert.False(UserStartMarkFile.ForService(programData, _log.Add).IsSet());
        Assert.True(File.Exists(path)); // non si tocca
    }
}
