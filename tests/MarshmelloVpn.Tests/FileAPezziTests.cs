using System.Net;
using System.Text.Json;
using MarshmelloVpn.Core;

namespace MarshmelloVpn.Tests;

/// <summary>
/// File fra i PC a pezzi in parallelo (rdpm-sync 1.4.0): invio e ricezione col gestore dei trasferimenti contro il server
/// finto in-process, con pausa, ripresa (anche dopo il riavvio dell'icona), file cambiato, server vecchio, Range, impronte
/// sbagliate, server pieno, annulla e guasti. Pezzi da 64 KB invece di 8 MB; le attese fra i tentativi sono finte.
/// </summary>
public sealed class FileAPezziTests : IAsyncLifetime
{
    private const string Account = "utente";
    private const string Sender = "PC-AZIENDA";
    private const string Receiver = "PC-CASA";
    private const int Part = 64 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-pezzi-" + Guid.NewGuid().ToString("N"));
    private FakeSyncServer _server = null!;
    private string _token = "";
    private readonly List<VpnTransferManager> _managers = [];

    public readonly List<string> Notes = [];
    public readonly List<string?> Opens = [];
    public readonly List<TimeSpan> Waits = [];

    private string StateFolder => Path.Combine(_dir, "stato");

    private string LockFolder => Path.Combine(_dir, "ricezioni");
    private string Inbox => Path.Combine(_dir, "arrivo");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _server = await new FakeSyncServer { UploadPartSize = Part }.StartAsync();
        _token = _server.TokenFor(Account);
    }

    public async Task DisposeAsync()
    {
        foreach (var m in _managers)
            m.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Le chiamate come le fa l'icona: un client nuovo per chiamata, token dell'account e nome del PC.</summary>
    private sealed class Session(string url, string token, string device) : IVpnFileSession
    {
        public string AccountKey { get; set; } = "utente@server-di-prova";

        public async Task<T> CallAsync<T>(Func<VpnFileTransferClient, string, CancellationToken, Task<T>> call, CancellationToken ct)
        {
            using var client = new VpnFileTransferClient(url, device, transferTimeout: Timeout.InfiniteTimeSpan);
            return await call(client, token, ct);
        }
    }

    private VpnTransferManager Manager(string device, int parallel = 4, string account = "utente@server-di-prova")
    {
        var m = new VpnTransferManager(new Session(_server.Url, _token, device) { AccountKey = account }, StateFolder, LockFolder, () => parallel,
            (text, open) => { lock (Notes) { Notes.Add(text); Opens.Add(open); } },
            delay: (wait, _) => { lock (Waits) Waits.Add(wait); return Task.CompletedTask; },
            downloadPartSize: Part);
        _managers.Add(m);
        return m;
    }

    private static byte[] Data(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    /// <summary>Un file da inviare: 10 pezzi, l'ultimo più corto.</summary>
    private string Source(out byte[] data, int length = 10 * Part - 1000, string name = "relazione.bin")
    {
        Directory.CreateDirectory(Path.Combine(_dir, "origine"));
        var path = Path.Combine(_dir, "origine", name);
        data = Data(length);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static async Task Wait(VpnTransferManager m, string id) => await m.WaitAsync(id).WaitAsync(Limit);

    /// <summary>Una ricezione che parte: qui nessun'altra app tiene il lucchetto, quindi c'è sempre l'id.</summary>
    private static string Receive(VpnTransferManager m, IncomingFile file, string folder) =>
        m.Receive(file, folder) ?? throw new Xunit.Sdk.XunitException("Lucchetto della ricezione occupato.");

    private IReadOnlyList<string> StateFiles() => Directory.Exists(StateFolder) ? Directory.GetFiles(StateFolder) : [];

    private FakeSyncServer.StoredFile Ready(string name) => Assert.Single(_server.Files, f => f.Ready && f.Name == name);

    private async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Tempo scaduto in attesa della condizione.");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Dopo una pausa, una chiusura o un annullamento: aspetta che il server abbia visto interrompere le richieste trattenute,
    /// poi riapre e aspetta che il registro sia completo (così i conteggi non dipendono dai tempi).
    /// </summary>
    private async Task ReleaseAfterAbortAsync()
    {
        await UntilAsync(() => _server.HeldNow == 0);
        _server.Release();
        await UntilAsync(() => _server.ActiveRequests == 0);
    }

    // ── invio ──

    [Fact]
    public async Task Invio_APezziInParallelo_QuattroAllaVolta_ConLImprontaDiOgniPezzo()
    {
        var path = Source(out var data);
        var m = Manager(Sender);
        _server.HoldPutsAfter(0);

        var id = m.Send(Receiver, "PC di casa", path);
        await _server.WaitHeldAsync(4);
        await Task.Delay(150); // un quinto pezzo non deve partire
        Assert.Equal(4, _server.MaxPutsInFlight);
        Assert.Equal(VpnTransferState.Running, Assert.Single(m.Snapshot()).State);
        _server.Release();
        await Wait(m, id);

        var f = Ready("relazione.bin");
        Assert.Equal(data, f.Data);
        Assert.Equal((Sender, Receiver), (f.From, f.To));
        Assert.All(Enumerable.Range(0, 10), n => Assert.Equal(1, _server.PutsOf(n)));
        Assert.Contains(VpnFileModel.SentText("PC di casa", "relazione.bin"), Notes);
        Assert.Empty(m.Snapshot()); // finito: sparisce dall'elenco col messaggio di oggi
        Assert.Empty(StateFiles());
        var create = Assert.Single(_server.Requests, r => r.Method == "POST" && r.Path == "/v1/vpn/files/uploads");
        var body = JsonDocument.Parse(create.Body).RootElement;
        Assert.Equal((Receiver, "relazione.bin", (long)data.Length),
            (body.GetProperty("to").GetString(), body.GetProperty("name").GetString(), body.GetProperty("size").GetInt64()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task Invio_IPezziAllaVoltaSonoQuelliScelti(int parallel)
    {
        var path = Source(out var data, 12 * Part);
        var m = Manager(Sender, parallel);
        _server.HoldPutsAfter(0);
        var id = m.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(parallel);
        await Task.Delay(150);
        Assert.Equal(parallel, _server.MaxPutsInFlight);
        _server.Release();
        await Wait(m, id);
        Assert.Equal(data, Ready("relazione.bin").Data);
    }

    [Fact]
    public async Task Pausa_InterrompeIPezziInViaggio_Riprendi_MandaSoloQuelliMancanti()
    {
        var path = Source(out var data);
        var m = Manager(Sender);
        _server.HoldPutsAfter(3);
        var id = m.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);

        m.Pause(id);
        await Wait(m, id);
        var paused = Assert.Single(m.Snapshot());
        Assert.Equal(VpnTransferState.Paused, paused.State);
        Assert.StartsWith("In pausa: ", VpnTransferText.Detail(paused));
        Assert.True(JsonSerializer.Deserialize<VpnTransferRecord>(File.ReadAllText(Assert.Single(StateFiles())))!.Paused);
        await ReleaseAfterAbortAsync();
        Assert.Contains(_server.Requests, r => r.Method == "PUT" && r.Status == 499); // i pezzi in viaggio interrotti
        var upload = Assert.Single(_server.Files);
        Assert.InRange(upload.Received.Count, 3, 9);
        var before = _server.Requests.Count(r => r.Method == "PUT");
        await Task.Delay(100);
        Assert.Equal(before, _server.Requests.Count(r => r.Method == "PUT")); // in pausa non parte niente

        m.Resume(id);
        await Wait(m, id);

        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.All(Enumerable.Range(0, 10), n => Assert.Equal(1, _server.PutsOf(n))); // ogni pezzo riuscito una volta sola
        Assert.Contains(_server.Requests, r => r.Method == "GET" && r.Path == "/v1/vpn/files/uploads/" + upload.Id);
        Assert.Empty(StateFiles());
    }

    [Fact]
    public async Task RiavvioDellIcona_LInvioRiparteDaSolo_DaiPezziMancanti()
    {
        var path = Source(out var data);
        var first = Manager(Sender);
        _server.HoldPutsAfter(3);
        var id = first.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);
        first.Dispose(); // l'icona si chiude a metà
        await Wait(first, id);
        await ReleaseAfterAbortAsync();
        Assert.Single(StateFiles());

        var second = Manager(Sender);
        second.Restore();
        Assert.Single(second.Snapshot());
        await Wait(second, id);

        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.All(Enumerable.Range(0, 10), n => Assert.Equal(1, _server.PutsOf(n)));
        Assert.Contains(VpnFileModel.SentText(Receiver, "relazione.bin"), Notes);
    }

    [Fact]
    public async Task RiavvioDellIcona_UnInvioInPausa_RestaInPausa()
    {
        var path = Source(out var data);
        var first = Manager(Sender);
        _server.HoldPutsAfter(2);
        var id = first.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);
        first.Pause(id);
        await Wait(first, id);
        first.Dispose();
        await ReleaseAfterAbortAsync();

        var second = Manager(Sender);
        second.Restore();
        var t = Assert.Single(second.Snapshot());
        Assert.Equal(VpnTransferState.Paused, t.State);
        Assert.True(t.Done > 0);
        var puts = _server.Requests.Count(r => r.Method == "PUT");
        await Task.Delay(100);
        Assert.Equal(puts, _server.Requests.Count(r => r.Method == "PUT"));

        second.Resume(id);
        await Wait(second, id);
        Assert.Equal(data, Ready("relazione.bin").Data);
    }

    [Fact]
    public async Task FileCambiatoSulDisco_NonSiRiprende_SiAnnullaSulServer_ELoSiDice()
    {
        var path = Source(out _);
        var first = Manager(Sender);
        _server.HoldPutsAfter(2);
        var id = first.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);
        first.Dispose();
        await Wait(first, id);
        await ReleaseAfterAbortAsync();
        await File.AppendAllTextAsync(path, "una riga in più");

        var second = Manager(Sender);
        second.Restore();
        await Wait(second, id);

        Assert.Contains(VpnTransferText.ChangedText("relazione.bin"), Notes);
        Assert.Empty(second.Snapshot());
        Assert.Empty(_server.Files); // DELETE: il caricamento a metà non resta sul server
        Assert.Contains(_server.Requests, r => r.Method == "DELETE" && r.Status == 204);
        Assert.Empty(StateFiles());
    }

    [Fact]
    public async Task AccountCambiato_NonSiContinua_ConLAccountNuovo()
    {
        var path = Source(out _);
        var first = Manager(Sender);
        _server.HoldPutsAfter(0);
        var id = first.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);
        first.Dispose();
        await Wait(first, id);
        await ReleaseAfterAbortAsync();
        var puts = _server.Requests.Count(r => r.Method == "PUT");

        var other = Manager(Sender, account: "altro@server-di-prova");
        other.Restore();
        await Wait(other, id);
        var t = Assert.Single(other.Snapshot());
        Assert.Equal(VpnTransferState.Stopped, t.State);
        Assert.Equal(VpnTransferText.OtherAccountText, t.Message);
        Assert.Equal(puts, _server.Requests.Count(r => r.Method == "PUT"));

        await other.CancelAsync(id); // annullato con l'altro account: niente richieste al server, solo lo stato locale
        Assert.DoesNotContain(_server.Requests, r => r.Method == "DELETE");
        Assert.Empty(StateFiles());

        var none = Manager(Sender, account: "");
        var id2 = none.Send(Receiver, Receiver, path);
        await Wait(none, id2);
        Assert.Equal(VpnTransferText.SignedOutText, Assert.Single(none.Snapshot()).Message);
    }

    [Fact]
    public async Task CaricamentoScadutoSulServer_SiRicominciaDaCapoUnaVolta_DicendoLo()
    {
        var path = Source(out var data);
        var m = Manager(Sender);
        _server.HoldPutsAfter(3);
        var id = m.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);
        m.Pause(id);
        await Wait(m, id);
        _server.ExpireUploads();
        await ReleaseAfterAbortAsync();

        m.Resume(id);
        await Wait(m, id);

        Assert.Contains(VpnTransferText.StartOverText("relazione.bin", Receiver), Notes);
        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.Equal(2, _server.Requests.Count(r => r.Method == "POST" && r.Path == "/v1/vpn/files/uploads"));

        // la seconda volta si ferma e lo dice
        var again = Source(out _, 3 * Part, "secondo.bin");
        _server.HoldPutsAfter(0); // tutti i pezzi trattenuti: la pausa arriva sempre a metà
        var id2 = m.Send(Receiver, Receiver, again);
        await _server.WaitHeldAsync(1);
        m.Pause(id2);
        await Wait(m, id2);
        await UntilAsync(() => _server.HeldNow == 0); // i pezzi trattenuti prima della pausa sono stati interrotti
        _server.ExpireUploads();
        m.Resume(id2);
        await UntilAsync(() => { lock (Notes) return Notes.Contains(VpnTransferText.StartOverText("secondo.bin", Receiver)); });
        await _server.WaitHeldAsync(1);
        m.Pause(id2);
        await Wait(m, id2);
        _server.ExpireUploads();
        await ReleaseAfterAbortAsync();
        m.Resume(id2);
        await Wait(m, id2);
        var stopped = Assert.Single(m.Snapshot());
        Assert.Equal(VpnTransferState.Stopped, stopped.State);
        Assert.Equal(VpnTransferText.ExpiredAgainText, stopped.Message);
    }

    [Fact]
    public async Task ServerPieno_507ServerFull_SiFermaColMessaggioDelServer()
    {
        var path = Source(out var data);
        _server.FreeBytes = 100_000;
        var m = Manager(Sender);
        var id = m.Send(Receiver, Receiver, path);
        await Wait(m, id);

        var t = Assert.Single(m.Snapshot());
        Assert.Equal(VpnTransferState.Stopped, t.State);
        Assert.Equal("Sul server ci sono 97,7 KB liberi: il file ne occupa 639,0 KB.", t.Message); // il messaggio del server, così com'è
        Assert.Contains(Notes, n => n.Contains(t.Message, StringComparison.Ordinal) && n.Contains("relazione.bin", StringComparison.Ordinal));
        Assert.Empty(_server.Files);
        Assert.Contains(_server.Requests, r => r.Status == 507);

        // fatto spazio, «Riprendi» lo manda
        _server.FreeBytes = null;
        m.Resume(id);
        await Wait(m, id);
        Assert.Equal(data, Ready("relazione.bin").Data);
    }

    [Fact]
    public async Task GuastiDelServer_SiRiprova_ConAtteseCrescenti_FinoAUnMinuto()
    {
        var path = Source(out var data, 3 * Part);
        _server.FailPutTimes = 4;
        var m = Manager(Sender, parallel: 1);
        var id = m.Send(Receiver, Receiver, path);
        await Wait(m, id);

        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.Equal([1, 2, 4, 8], Waits.Select(w => w.TotalSeconds));
        Assert.Equal(TimeSpan.FromMinutes(1), VpnTransferManager.RetryDelay(6));
        Assert.Equal(TimeSpan.FromMinutes(1), VpnTransferManager.RetryDelay(30));
    }

    [Fact]
    public async Task Annulla_LInvio_CancellaSulServer_ESparisce()
    {
        var path = Source(out _);
        var m = Manager(Sender);
        _server.HoldPutsAfter(2);
        var id = m.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(1);

        await m.CancelAsync(id).WaitAsync(Limit);

        Assert.Empty(m.Snapshot());
        Assert.Empty(_server.Files);
        Assert.Contains(_server.Requests, r => r.Method == "DELETE" && r.Path.StartsWith("/v1/vpn/files/uploads/", StringComparison.Ordinal));
        Assert.Empty(StateFiles());
        Assert.Empty(Notes);
        await ReleaseAfterAbortAsync();
    }

    // ── regole del server vero (VpnFiles.cs di rdpm-sync 1.4.0) ──

    [Fact]
    public async Task Complete_LaRispostaSiPerde_SiRichiama_ERisponde201()
    {
        var path = Source(out var data);
        _server.AbortCompleteTimes = 1;
        var m = Manager(Sender);
        await Wait(m, m.Send(Receiver, Receiver, path));

        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.Equal(2, _server.Requests.Count(r => r.Path.EndsWith("/complete", StringComparison.Ordinal)));
        Assert.Contains(_server.Requests, r => r.Path.EndsWith("/complete", StringComparison.Ordinal) && r.Status == 201);
        Assert.Single(_server.Requests, r => r.Method == "POST" && r.Path == "/v1/vpn/files/uploads");
        Assert.Contains(VpnFileModel.SentText(Receiver, "relazione.bin"), Notes);
    }

    [Fact]
    public async Task DopoComplete_404_IlDestinatarioLHaGiaRitirato_NonSiRicominciaDaCapo()
    {
        var path = Source(out _);
        _server.AbortCompleteTimes = 1;
        _server.TakeWhenCompleteAborted = true;
        var m = Manager(Sender);
        await Wait(m, m.Send(Receiver, "PC di casa", path));

        Assert.Contains(VpnTransferText.ProbablyReceivedText("relazione.bin", "PC di casa"), Notes);
        Assert.DoesNotContain(Notes, n => n.Contains("ricomincio", StringComparison.Ordinal));
        Assert.Single(_server.Requests, r => r.Method == "POST" && r.Path == "/v1/vpn/files/uploads");
        Assert.Empty(m.Snapshot());
        Assert.Empty(StateFiles());
    }

    [Fact]
    public async Task PezzoDopoComplete_409UploadClosed_NienteAltriPezzi_SiChiamaComplete()
    {
        var path = Source(out var data);
        var m = Manager(Sender);
        _server.HoldPutsAfter(0);
        var id = m.Send(Receiver, Receiver, path);
        await _server.WaitHeldAsync(4);
        _server.MarkReady(data); // per esempio un complete di prima riuscito sul server
        _server.Release();
        await Wait(m, id);

        Assert.Contains(_server.Requests, r => r.Method == "PUT" && r.Status == 409);
        Assert.InRange(_server.Requests.Count(r => r.Method == "PUT"), 4, 4); // dopo upload_closed non parte nessun pezzo
        Assert.Contains(_server.Requests, r => r.Path.EndsWith("/complete", StringComparison.Ordinal) && r.Status == 201);
        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.Contains(VpnFileModel.SentText(Receiver, "relazione.bin"), Notes);
    }

    [Fact]
    public async Task AnnullaTroppoTardi_409UploadClosed_SiDiceCheNonSiPuoPiu()
    {
        var path = Source(out var data);
        var m = Manager(Sender);
        _server.HoldPutsAfter(0);
        var id = m.Send(Receiver, "PC di casa", path);
        await _server.WaitHeldAsync(1);
        _server.MarkReady(data);

        await m.CancelAsync(id).WaitAsync(Limit);

        Assert.Contains(_server.Requests, r => r.Method == "DELETE" && r.Status == 409);
        Assert.Contains(VpnTransferText.TooLateToCancelText("relazione.bin", "PC di casa"), Notes);
        Assert.Equal(data, Ready("relazione.bin").Data); // il file resta per il destinatario
        Assert.Empty(m.Snapshot());
        await ReleaseAfterAbortAsync();
    }

    [Fact]
    public async Task CompleteEAnnullaLenti_NonScadonoComeLeAltreChiamate()
    {
        Assert.True(VpnFileTransferClient.CloseTimeout >= TimeSpan.FromMinutes(30));
        _server.CloseDelay = TimeSpan.FromSeconds(1);
        using var client = new VpnFileTransferClient(_server.Url, Sender, timeout: TimeSpan.FromMilliseconds(300));
        var up = await client.CreateUploadAsync(_token, Receiver, "vuoto.bin", 0);
        await client.CompleteUploadAsync(_token, up.Id); // un secondo: più del tempo delle chiamate brevi
        await client.CompleteUploadAsync(_token, up.Id); // ripetuto: di nuovo 201
        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.DeleteUploadAsync(_token, up.Id));
        Assert.Equal((HttpStatusCode.Conflict, "upload_closed"), (ex.Status, ex.Code));
        Assert.True((await client.GetUploadAsync(_token, up.Id)).Ready);
    }

    [Fact]
    public async Task Creazione_404ConIlSuoCodice_NonELaRottaVecchia_SiFermaColMessaggio()
    {
        _server.CreateError = (HttpStatusCode.NotFound, "recipient_not_found", "Il PC destinatario non è nel tuo account.");
        var m = Manager(Sender);
        var id = m.Send(Receiver, Receiver, Source(out _));
        await Wait(m, id);
        var t = Assert.Single(m.Snapshot());
        Assert.Equal((VpnTransferState.Stopped, "Il PC destinatario non è nel tuo account."), (t.State, t.Message));
        Assert.DoesNotContain(_server.Requests, r => r.Path == "/v1/vpn/files");
    }

    [Fact]
    public async Task TroppiFileInAttesa_429_NonSiRiprovaAllInfinito()
    {
        _server.CreateError = (HttpStatusCode.TooManyRequests, "too_many_files", "Ci sono già troppi file in attesa di essere ritirati.");
        var m = Manager(Sender);
        var id = m.Send(Receiver, Receiver, Source(out _));
        await Wait(m, id);
        Assert.Equal(VpnTransferState.Stopped, Assert.Single(m.Snapshot()).State);
        Assert.Empty(Waits);
    }

    [Fact]
    public async Task SenzaXFileSha256_NienteControlloDellImpronta()
    {
        var data = Data(3 * Part);
        var f = _server.AddReadyFile(Account, Sender, Receiver, "vecchio.bin", data, withSha: false);
        _server.CorruptContentTimes = 1; // non si vede: senza impronta non si confronta (e non si dice «rovinato»)
        var m = Manager(Receiver);
        await Wait(m, Receive(m, new IncomingFile(f.Id, Sender, "vecchio.bin", data.Length, DateTimeOffset.UnixEpoch), Inbox));

        Assert.True(File.Exists(Path.Combine(Inbox, "vecchio.bin")));
        Assert.Equal(3, _server.ContentRanges.Count); // nessun secondo giro
        Assert.DoesNotContain(Notes, n => n.Contains("rovinato", StringComparison.Ordinal));
        Assert.Contains(_server.Requests, r => r.Path == $"/v1/vpn/files/{f.Id}/done" && r.Status == 204);
    }

    [Fact]
    public async Task FileVuoto_SiInviaESiRiceve()
    {
        var path = Source(out _, 0, "vuoto.txt");
        var m = Manager(Sender);
        await Wait(m, m.Send(Receiver, Receiver, path));
        var f = Ready("vuoto.txt");
        Assert.Equal(0, f.Size);

        var r = Manager(Receiver);
        await Wait(r, Receive(r, new IncomingFile(f.Id, Sender, "vuoto.txt", 0, DateTimeOffset.UnixEpoch), Inbox));
        Assert.Equal(0, new FileInfo(Path.Combine(Inbox, "vuoto.txt")).Length);
        Assert.Empty(_server.Files);
    }

    // ── ricezione ──

    private (FakeSyncServer.StoredFile File, IncomingFile Incoming, byte[] Data) Incoming(int length = 10 * Part - 1000, string name = "foto.raw")
    {
        var data = Data(length);
        var f = _server.AddReadyFile(Account, Sender, Receiver, name, data);
        return (f, new IncomingFile(f.Id, Sender, name, length, DateTimeOffset.UnixEpoch), data);
    }

    [Fact]
    public async Task Ricezione_APezziConRange_InParallelo_ControllaLImpronta_EChiamaDone()
    {
        var (f, incoming, data) = Incoming();
        var m = Manager(Receiver);
        _server.HoldRangesAfter(0);
        var id = Receive(m, incoming, Inbox);
        await _server.WaitHeldAsync(4);
        await Task.Delay(150);
        Assert.Equal(4, _server.ContentRanges.Count);
        _server.Release();
        await Wait(m, id);

        var saved = Path.Combine(Inbox, "foto.raw");
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.Equal(Enumerable.Range(0, 10).Select(n => ((long)n * Part, (long)Math.Min(Part, data.Length - n * Part))).Order(),
            _server.ContentRanges.Order());
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path == $"/v1/vpn/files/{f.Id}/done" && r.Status == 204);
        Assert.Empty(_server.Files);
        Assert.Equal([saved], Directory.GetFiles(Inbox)); // niente .part né stato rimasti
        Assert.Contains(VpnFileModel.ReceivedText(incoming, saved), Notes);
        Assert.Equal(saved, Opens[^1]);
    }

    [Fact]
    public async Task Ricezione_PausaERipresa_StatoAccanto_SoloIPezziMancanti()
    {
        var (_, incoming, data) = Incoming();
        var m = Manager(Receiver);
        _server.HoldRangesAfter(3);
        var id = Receive(m, incoming, Inbox);
        await _server.WaitHeldAsync(1);
        m.Pause(id);
        await Wait(m, id);

        var part = Path.Combine(Inbox, "foto.raw.part");
        Assert.True(File.Exists(part));
        var parts = JsonSerializer.Deserialize<VpnReceiveParts>(File.ReadAllText(part + VpnTransferManager.PartsSuffix))!;
        Assert.InRange(parts.Received.Count, 3, 9);
        int asked = _server.ContentRanges.Count;
        await ReleaseAfterAbortAsync();

        m.Resume(id);
        await Wait(m, id);

        var after = _server.ContentRanges.Skip(asked).Select(r => (int)(r.Offset / Part)).ToList();
        Assert.Empty(after.Intersect(parts.Received));
        Assert.Equal(Enumerable.Range(0, 10).Except(parts.Received).Order(), after.Order());
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Inbox, "foto.raw")));
        Assert.Single(Directory.GetFiles(Inbox));
    }

    [Fact]
    public async Task Ricezione_DopoIlRiavvioDellIcona_RiparteDaSola()
    {
        var (_, incoming, data) = Incoming();
        var first = Manager(Receiver);
        _server.HoldRangesAfter(3);
        var id = Receive(first, incoming, Inbox);
        await _server.WaitHeldAsync(1);
        first.Dispose();
        await Wait(first, id);
        await ReleaseAfterAbortAsync();

        var second = Manager(Receiver);
        second.Restore();
        Assert.True(second.IsReceiving(incoming.Id)); // il controllo dei file in arrivo non lo richiede
        Assert.Equal(id, Receive(second, incoming, Inbox));
        await Wait(second, id);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Inbox, "foto.raw")));
    }

    [Fact]
    public async Task ImprontaSbagliata_SiRiscaricaTuttoUnaVolta_EVaBene()
    {
        var (_, incoming, data) = Incoming();
        _server.CorruptContentTimes = 1;
        var m = Manager(Receiver);
        await Wait(m, Receive(m, incoming, Inbox));

        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Inbox, "foto.raw")));
        Assert.Equal(20, _server.ContentRanges.Count); // tutti i pezzi due volte
        Assert.Empty(_server.Files);
    }

    [Fact]
    public async Task ImprontaSbagliataDueVolte_FileArrivatoRovinato_NienteDone()
    {
        var (f, incoming, _) = Incoming();
        _server.CorruptContentTimes = 2;
        var m = Manager(Receiver);
        await Wait(m, Receive(m, incoming, Inbox));

        Assert.Contains(Notes, n => n.Contains(VpnTransferText.CorruptText("foto.raw"), StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(Inbox)); // né il file né il .part
        Assert.DoesNotContain(_server.Requests, r => r.Path.EndsWith("/done", StringComparison.Ordinal));
        Assert.Contains(_server.Files, x => x.Id == f.Id); // resta sul server
        Assert.Empty(m.Snapshot());
    }

    [Fact]
    public async Task Annulla_LaRicezione_TogliIlParziale_ERifiutaSulServer()
    {
        var (f, incoming, _) = Incoming();
        var m = Manager(Receiver);
        _server.HoldRangesAfter(2);
        var id = Receive(m, incoming, Inbox);
        await _server.WaitHeldAsync(1);

        await m.CancelAsync(id).WaitAsync(Limit);

        Assert.Empty(Directory.GetFiles(Inbox));
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path == $"/v1/vpn/files/{f.Id}/reject" && r.Status == 204);
        Assert.Empty(_server.Files);
        Assert.Empty(m.Snapshot());
        await ReleaseAfterAbortAsync();
    }

    [Fact]
    public async Task ParzialeConLoStessoNome_NonSiTocca_ENomiDoppiComeOggi()
    {
        Directory.CreateDirectory(Inbox);
        await File.WriteAllTextAsync(Path.Combine(Inbox, "foto.raw"), "c'era già");
        await File.WriteAllTextAsync(Path.Combine(Inbox, "foto.raw.part"), "di qualcun altro");
        var (_, incoming, data) = Incoming();
        var m = Manager(Receiver);
        await Wait(m, Receive(m, incoming, Inbox));

        Assert.Equal("c'era già", File.ReadAllText(Path.Combine(Inbox, "foto.raw")));
        Assert.Equal("di qualcun altro", File.ReadAllText(Path.Combine(Inbox, "foto.raw.part")));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Inbox, "foto (1).raw")));
    }

    // ── server vecchio ──

    [Fact]
    public async Task ServerVecchio_404_InvioERicezioneConLaRottaVecchia()
    {
        _server.PartsSupported = false;
        var path = Source(out var data);
        var s = Manager(Sender);
        var id = s.Send(Receiver, Receiver, path);
        await Wait(s, id);

        var f = Ready("relazione.bin");
        Assert.Equal(data, f.Data);
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path == "/v1/vpn/files/uploads" && r.Status == 404);
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path == "/v1/vpn/files" && r.Status == 201);
        Assert.DoesNotContain(_server.Requests, r => r.Method == "PUT");
        Assert.Contains(VpnFileModel.SentText(Receiver, "relazione.bin"), Notes);

        var r = Manager(Receiver);
        await Wait(r, Receive(r, new IncomingFile(f.Id, Sender, f.Name, f.Size, DateTimeOffset.UnixEpoch), Inbox));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Inbox, "relazione.bin")));
        Assert.Contains(_server.Requests, x => x.Path == $"/v1/vpn/files/{f.Id}/content" && x.Status == 404);
        Assert.Contains(_server.Requests, x => x.Path == $"/v1/vpn/files/{f.Id}/accept" && x.Status == 200);
        Assert.Single(Directory.GetFiles(Inbox));
    }

    [Fact]
    public async Task ServerVecchio_SenzaPausa()
    {
        _server.PartsSupported = false;
        var path = Source(out _);
        var m = Manager(Sender);
        var id = m.Send(Receiver, Receiver, path);
        await Wait(m, id);
        Assert.Contains(Notes, n => n == VpnFileModel.SentText(Receiver, "relazione.bin"));
        // durante l'invio con la rotta vecchia la pausa non c'è (CanPause falso): lo dice la riga dell'elenco
        var info = new VpnTransferInfo("x", VpnTransferKind.Send, "a.bin", "PC", 100, 10, VpnTransferState.Running, 0, "", CanPause: false);
        Assert.Contains("senza pausa", VpnTransferText.Detail(info));
    }

    // ── l'elenco «Trasferimenti» ──

    private static IEnumerable<System.Windows.Forms.Control> All(System.Windows.Forms.Control root) =>
        root.Controls.Cast<System.Windows.Forms.Control>().SelectMany(c => new[] { c }.Concat(All(c)));

    /// <summary>Un clic senza mostrare la finestra (PerformClick non fa niente su un pulsante non visibile).</summary>
    private static void Click(System.Windows.Forms.Button b) =>
        typeof(System.Windows.Forms.Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(b, [EventArgs.Empty]);

    /// <summary>
    /// La finestra su un thread STA a parte, come nel programma: sul thread della prova installerebbe il contesto di
    /// WinForms e gli await dopo resterebbero senza nessuno che li esegue.
    /// </summary>
    private static T OnSta<T>(Func<T> action)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            throw new Xunit.Sdk.XunitException(error.ToString());
        return result;
    }

    /// <summary>I testi della finestra appena aperta; poi un clic sul pulsante <paramref name="click"/> (se c'è) e il suo testo dopo.</summary>
    private static (List<(string Type, string Text)> Before, string After) Window(VpnTransferManager m, string? click = null) => OnSta(() =>
    {
        using var form = new RdpManagerVpn.TransfersForm(m);
        var all = All(form).ToList();
        var before = all.Select(c => (c.GetType().Name, c.Text)).ToList();
        if (click is null)
            return (before, "");
        var button = Assert.Single(all.OfType<System.Windows.Forms.Button>(), b => b.Text == click);
        Click(button);
        return (before, button.Text);
    });

    [Fact]
    public async Task ElencoTrasferimenti_NomePcBarraEPulsanti_PausaERiprendi()
    {
        var m = Manager(Sender);
        Assert.Contains(("Label", VpnTransferText.EmptyText), Window(m).Before);

        var path = Source(out var data);
        _server.HoldPutsAfter(0);
        var id = m.Send(Receiver, "PC di casa", path);
        await _server.WaitHeldAsync(1);
        var (running, afterPause) = Window(m, click: "Pausa");
        Assert.Single(running, c => c.Type == "ProgressBar");
        Assert.Contains(("Label", "relazione.bin"), running);
        Assert.Contains(("Label", "a PC di casa"), running);
        Assert.Contains(("Button", "Annulla"), running);
        Assert.Equal("Riprendi", afterPause); // dopo il clic su «Pausa» la riga si aggiorna subito
        await Wait(m, id);
        Assert.Equal(VpnTransferState.Paused, Assert.Single(m.Snapshot()).State);
        await ReleaseAfterAbortAsync();

        var (paused, afterResume) = Window(m, click: "Riprendi");
        Assert.Contains(paused, c => c.Text.StartsWith("In pausa: ", StringComparison.Ordinal));
        Assert.Equal("Pausa", afterResume);
        await Wait(m, id);
        Assert.Equal(data, Ready("relazione.bin").Data);
        Assert.Empty(m.Snapshot());
    }

    // ── testi, impostazioni e coordinatore ──

    [Fact]
    public void Testi_DellElenco()
    {
        var running = new VpnTransferInfo("x", VpnTransferKind.Send, "a.bin", "PC-CASA", 100L * 1024 * 1024, 25L * 1024 * 1024,
            VpnTransferState.Running, 5 * 1024 * 1024, "", true);
        Assert.Equal("a PC-CASA", VpnTransferText.PeerText(running));
        Assert.Equal("25 MB di 100 MB (25 %) · 5 MB/s · manca meno di un minuto", VpnTransferText.Detail(running));
        Assert.Equal("mancano 15 min", VpnTransferText.RemainingText(running with { BytesPerSecond = 75.0 * 1024 * 1024 / 900 }));
        Assert.Equal("mancano 2 h 30 min", VpnTransferText.RemainingText(running with { BytesPerSecond = 75.0 * 1024 * 1024 / 9000 }));
        Assert.Equal("mancano 3 h 0 min", VpnTransferText.RemainingText(running with { BytesPerSecond = 75.0 * 1024 * 1024 / 10_790 }));
        Assert.Equal("da PC-CASA", VpnTransferText.PeerText(running with { Kind = VpnTransferKind.Receive }));
        Assert.Equal("Fermo: perché sì", VpnTransferText.Detail(running with { State = VpnTransferState.Stopped, Message = "perché sì" }));
        Assert.Equal("25 MB di 100 MB (25 %) · il server non risponde: riprovo fra 4 s",
            VpnTransferText.Detail(running with { Message = VpnTransferText.RetryText(new SyncUnreachableException("x"), TimeSpan.FromSeconds(4)) }));
        Assert.Equal("25 MB di 100 MB (25 %)", VpnTransferText.Detail(running with { BytesPerSecond = 0 }));
    }

    [Fact]
    public void Impostazioni_PezziInParallelo_QuattroSeManca()
    {
        Assert.Equal(4, RdpManagerVpn.ClientSettings.Load("x", _ => "{}").PezziInParallelo);
        Assert.Equal(6, RdpManagerVpn.ClientSettings.Load("x", _ => "{\"PezziInParallelo\": 6}").PezziInParallelo);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(-3, 4)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(8, 8)]
    [InlineData(20, 8)]
    public void PezziInParallelo_DaUnoAOtto(int chosen, int used) => Assert.Equal(used, VpnTransferManager.ClampParallel(chosen));

    [Fact]
    public void RiprovaSolo_PerRete_5xx_PezzoRovinato_NonPerServerPieno()
    {
        Assert.True(VpnTransferManager.Retriable(new SyncUnreachableException("giù")));
        Assert.True(VpnTransferManager.Retriable(new SyncServerException(HttpStatusCode.ServiceUnavailable, "x", "x")));
        Assert.True(VpnTransferManager.Retriable(new SyncServerException(HttpStatusCode.UnprocessableEntity, "part_corrupt", "x")));
        Assert.False(VpnTransferManager.Retriable(new SyncServerException(HttpStatusCode.InsufficientStorage, "server_full", "x")));
        Assert.False(VpnTransferManager.Retriable(new SyncServerException(HttpStatusCode.BadRequest, "part_size", "x")));
        Assert.False(VpnTransferManager.Retriable(new SyncServerException(HttpStatusCode.NotFound, "not_found", "x")));
    }

    [Fact]
    public async Task Coordinatore_FileGiaNeiTrasferimenti_NonSiRiscarica_ENonSiAnnuncia()
    {
        var a = new IncomingFile("a", "PC-CASA", "a.bin", 10, DateTimeOffset.UnixEpoch);
        var b = new IncomingFile("b", "PC-CASA", "b.bin", 10, DateTimeOffset.UnixEpoch);
        var received = new List<string>();
        var notes = new List<string>();
        var c = new IncomingFilesCoordinator(() => true, _ => Task.FromResult<IReadOnlyList<IncomingFile>>([a, b]),
            () => Inbox, (f, folder) => { received.Add(f.Id + "@" + folder); return true; }, notes.Add,
            busy: f => f.Id == "a");
        await c.CheckAsync();
        Assert.Equal(["b@" + Inbox], received);
        Assert.Empty(notes); // l'avviso lo dà il trasferimento, alla fine
    }
}
