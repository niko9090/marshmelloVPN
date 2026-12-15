using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;
using Xunit;

namespace MarshmelloVpn.Tests;

/// <summary>
/// File ricevuti senza nessuna domanda. Un file pronto sul server si scarica da solo al primo giro del controllo
/// dell'icona, senza plancia e senza che l'utente faccia niente. Va nella cartella delle impostazioni, altrimenti in
/// «Download», e alla fine c'è un solo avviso «Ricevuto … da …».
/// Server finto in-process e gestore dei trasferimenti vero; «Download» è una cartella provvisoria.
/// </summary>
public sealed class RiceviSenzaDomandeTests : IAsyncLifetime
{
    private const int Iterations = 1000;
    private const string User = "utente";
    private const string Password = "frase segreta di prova";
    private const string Pc = "PC-AZIENDA";
    private const string Phone = "Telefono";
    private const string MyAddress = "10.66.0.7";
    private const int Part = 64 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-ricevi-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string Text, string? Open)> _notes = []; // i fumetti dei trasferimenti
    private readonly List<string> _otherNotes = []; // i fumetti del ricevitore (problemi fuori dai trasferimenti)
    private readonly object _clockLock = new();
    private DateTime _clock = new(2026, 12, 15, 16, 46, 0, DateTimeKind.Utc);
    private FakeSyncServer _server = null!;
    private NetworkBackend _net = null!;
    private VpnTransferManager _transfers = null!;

    private string Work => Path.Combine(_dir, "lavoro");
    private string Downloads => Path.Combine(_dir, "Download");
    private string SettingsPath => Path.Combine(_dir, "impostazioni.json");
    private string LockFolder => Path.Combine(_dir, "ricezioni");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(Downloads);
        _server = await new FakeSyncServer().StartAsync();
        _server.AddPeer(new FakeSyncServer.Peer(User, Pc, WireGuardKeys.Generate().PublicKey, MyAddress + "/32"));
        using (var sync = new SyncService(VpnAccount.OwnStatePath(Work), Iterations))
        {
            await sync.RegisterAsync(_server.Url, User, Password, null);
            await sync.SignInAsync(_server.Url, User, Password);
        }
        _net = new NetworkBackend(() => MyAddress, Work, Path.Combine(_dir, "appdata"), login: Login);
        _transfers = new VpnTransferManager(_net, Path.Combine(_dir, "trasferimenti"), LockFolder, () => 4,
            (text, open) => { lock (_notes) _notes.Add((text, open)); },
            delay: (_, ct) => Task.Delay(5, ct), now: Now, downloadPartSize: Part);
    }

    public async Task DisposeAsync()
    {
        _transfers.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<string> Login(SyncState state, string password, CancellationToken ct)
    {
        var (auth, _) = SyncCrypto.Derive(state.Username, password, Iterations);
        using var http = new SyncHttp(state.ServerUrl);
        return (await http.LoginAsync(state.Username, auth, Pc, ct)).Token;
    }

    private DateTime Now()
    {
        lock (_clockLock)
            return _clock;
    }

    private void Later(TimeSpan by)
    {
        lock (_clockLock)
            _clock += by;
    }

    /// <summary>Il ricevitore come lo crea l'icona, con «Download» provvisoria.</summary>
    private FileReceiver Receiver(bool system = false) =>
        new(_net, _transfers, SettingsPath, text => { lock (_otherNotes) _otherNotes.Add(text); },
            downloads: () => Downloads, isSystem: () => system);

    private void Settings(string folder) => new ClientSettings { CartellaFileRicevuti = folder }.Save(SettingsPath);

    private static byte[] Data(int length)
    {
        var data = new byte[length];
        new Random(length).NextBytes(data);
        return data;
    }

    private int ContentCalls() => _server.Requests.Count(r => r.Path.EndsWith("/content", StringComparison.Ordinal));

    private List<(string Text, string? Open)> Notes()
    {
        lock (_notes)
            return _notes.ToList();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Tempo scaduto in attesa della condizione.");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Giri del controllo dell'icona finché <paramref name="condition"/> è vera. Una ricezione ferma riparte solo quando
    /// il suo lavoro è finito del tutto, e il giro subito dopo lo stato «fermo» può arrivare un attimo prima: con un solo
    /// giro la prova dipenderebbe da chi arriva primo.
    /// </summary>
    private static async Task CheckUntilAsync(FileReceiver receiver, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (true)
        {
            await receiver.CheckAsync();
            if (condition())
                return;
            Assert.True(DateTime.UtcNow < deadline, "Tempo scaduto in attesa della condizione.");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Un giro del controllo dell'icona (ogni 5 secondi), l'unica cosa che fa partire la ricezione. Poi si aspetta la
    /// fine: l'elenco vuoto e il fumetto.
    /// </summary>
    private async Task<(string Text, string? Open)> ReceiveAsync(FileReceiver receiver)
    {
        await receiver.CheckAsync();
        await UntilAsync(() => Notes().Count > 0 && _transfers.Snapshot().Count == 0);
        return Assert.Single(Notes());
    }

    // ── senza domande ──

    [Fact]
    public async Task FilePronto_SiScaricaDaSolo_NellaCartellaDelleImpostazioni_ConUnSoloAvviso()
    {
        var chosen = Path.Combine(_dir, "Ricevuti");
        Directory.CreateDirectory(chosen);
        Settings(chosen);
        var data = Data(3 * Part + 123); // quattro pezzi, l'ultimo corto
        _server.AddReadyFile(User, Phone, Pc, "video.mp4", data);
        var receiver = Receiver();

        var (text, open) = await ReceiveAsync(receiver);

        var saved = Path.Combine(chosen, "video.mp4");
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.Equal($"Ricevuto «video.mp4» da {Phone}\nSalvato in {saved}", text);
        Assert.Equal(saved, open); // un clic sul fumetto apre la cartella col file selezionato
        Assert.Equal([saved], Directory.GetFiles(chosen)); // niente .part lasciati
        Assert.Empty(Directory.GetFiles(Downloads));
        Assert.Empty(_server.Files); // ritirato: il server l'ha tolto
        Assert.Empty(_otherNotes);
        Assert.DoesNotContain(_server.Requests, r => r.Path.EndsWith("/reject", StringComparison.Ordinal));

        await receiver.CheckAsync(); // il giro dopo: niente di nuovo, nessun altro avviso
        Assert.Single(Notes());
        Assert.Empty(_transfers.Snapshot());
    }

    [Theory]
    [InlineData("vuota")]
    [InlineData("senza impostazioni")]
    [InlineData("disco tolto")]
    public async Task SenzaCartellaNelleImpostazioni_VaInDownload(string settings)
    {
        if (settings == "vuota")
            Settings("");
        else if (settings == "disco tolto")
            Settings(MissingDrive() + "Ricevuti");
        var data = Data(Part + 7);
        _server.AddReadyFile(User, Phone, Pc, "foto.jpg", data);

        var (text, open) = await ReceiveAsync(Receiver());

        var saved = Path.Combine(Downloads, "foto.jpg");
        Assert.Equal(saved, open);
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.EndsWith("Salvato in " + saved, text);
    }

    [Fact]
    public async Task CartellaDelleImpostazioniCheNonCeAncora_SiCrea()
    {
        var chosen = Path.Combine(_dir, "nuova", "Ricevuti"); // il disco c'è, la cartella non ancora
        Settings(chosen);
        _server.AddReadyFile(User, Phone, Pc, "foto.jpg", Data(10));

        var (_, open) = await ReceiveAsync(Receiver());

        Assert.Equal(Path.Combine(chosen, "foto.jpg"), open);
        Assert.Empty(Directory.GetFiles(Downloads));
    }

    /// <summary>Una lettera di disco che su questo PC non c'è (come una chiavetta tolta).</summary>
    private static string MissingDrive()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        return Enumerable.Range('D', 23).Select(c => (char)c).Reverse().First(c => !used.Contains(c)) + @":\";
    }

    [Fact]
    public async Task Doppione_PrendeIlNumeroDopo_SenzaSovrascrivereNiente()
    {
        Settings("");
        File.WriteAllText(Path.Combine(Downloads, "video.mp4"), "primo");
        File.WriteAllText(Path.Combine(Downloads, "video (1).mp4"), "secondo");
        var data = Data(2 * Part);
        _server.AddReadyFile(User, Phone, Pc, "video.mp4", data);

        var (text, open) = await ReceiveAsync(Receiver());

        var saved = Path.Combine(Downloads, "video (2).mp4");
        Assert.Equal(saved, open);
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.Equal("primo", File.ReadAllText(Path.Combine(Downloads, "video.mp4")));
        Assert.Equal("secondo", File.ReadAllText(Path.Combine(Downloads, "video (1).mp4")));
        Assert.StartsWith("Ricevuto «video.mp4» da " + Phone, text); // il nome com'era mandato; quello salvato è sotto
        Assert.EndsWith("Salvato in " + saved, text);
    }

    [Fact]
    public async Task ServerVecchio_LaRottaDiPrima_AncheLeiSenzaDomande()
    {
        _server.PartsSupported = false;
        Settings("");
        var data = Data(5000);
        _server.AddReadyFile(User, Phone, Pc, "relazione.pdf", data, withSha: false);

        var (text, open) = await ReceiveAsync(Receiver());

        var saved = Path.Combine(Downloads, "relazione.pdf");
        Assert.Equal(saved, open);
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.StartsWith("Ricevuto «relazione.pdf» da " + Phone, text);
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path.EndsWith("/accept", StringComparison.Ordinal));
        Assert.Empty(_server.Files);
    }

    [Fact]
    public async Task ComeSystem_NonScaricaNiente_NeppureNelSuoProfilo()
    {
        Settings("");
        _server.AddReadyFile(User, Phone, Pc, "video.mp4", Data(100));

        await Receiver(system: true).CheckAsync();

        Assert.DoesNotContain(_server.Requests, r => r.Path.StartsWith("/v1/vpn/files", StringComparison.Ordinal));
        Assert.Single(_server.Files); // resta sul server per l'icona dell'utente
        Assert.Empty(_transfers.Snapshot());
        Assert.Empty(Notes());
    }

    [Fact]
    public async Task RicezioneFermataDaUnErrore_RiparteDaSola_SenzaRiprendi_ELoDiceUnaVoltaSola()
    {
        Settings("");
        var data = Data(2 * Part + 1);
        _server.AddReadyFile(User, Phone, Pc, "video.mp4", data);
        _server.ContentError = (HttpStatusCode.Forbidden, "forbidden", "Accesso negato al file.");
        var receiver = Receiver();

        await receiver.CheckAsync();
        // il fumetto arriva subito dopo lo stato «fermo» (prima si salva lo stato su disco): si aspettano tutti e due
        await UntilAsync(() => _transfers.Snapshot() is [{ State: VpnTransferState.Stopped }] && Notes().Count > 0);
        var stopped = Assert.Single(Notes());
        Assert.Contains("Accesso negato al file.", stopped.Text);
        Assert.EndsWith(VpnTransferText.RetryingText, stopped.Text);

        // subito dopo: non riparte ancora
        int calls = ContentCalls();
        await receiver.CheckAsync();
        Assert.Equal(VpnTransferState.Stopped, Assert.Single(_transfers.Snapshot()).State);
        Assert.Equal(calls, ContentCalls());

        // dopo un minuto riparte da solo; si ferma di nuovo, ma il fumetto c'è già stato
        Later(TimeSpan.FromMinutes(1));
        await CheckUntilAsync(receiver, () => ContentCalls() > calls);
        await UntilAsync(() => _transfers.Snapshot() is [{ State: VpnTransferState.Stopped }]);
        Assert.Single(Notes());

        // il server torna a dare il file: la volta dopo (2 minuti) arriva, con l'unico avviso di fine
        _server.ContentError = null;
        Later(TimeSpan.FromMinutes(1));
        Assert.Equal(0, _transfers.RetryStoppedReceives());
        Later(TimeSpan.FromMinutes(1));
        await CheckUntilAsync(receiver, () => _transfers.Snapshot() is not [{ State: VpnTransferState.Stopped }]);
        await UntilAsync(() => _transfers.Snapshot().Count == 0 && Notes().Count == 2); // il fumetto viene dopo la rimozione

        var saved = Path.Combine(Downloads, "video.mp4");
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.Equal([stopped.Text, $"Ricevuto «video.mp4» da {Phone}\nSalvato in {saved}"], Notes().Select(n => n.Text));
        Assert.Empty(_otherNotes);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 15)]
    [InlineData(30, 15)]
    public void RicezioneFerma_AtteseCrescenti_FinoAQuindiciMinuti(int retries, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), VpnTransferManager.ReceiveRetryDelay(retries));

    // ── una sola app riceve: il lucchetto comune con RdpManager ──

    private string LockPath(string fileId) => Path.Combine(LockFolder, fileId + ".lock");

    /// <summary>«L'altra app» (RdpManager) che prende il lucchetto con la regola comune.</summary>
    private FileStream OtherApp(string fileId)
    {
        Directory.CreateDirectory(LockFolder);
        return new FileStream(LockPath(fileId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private bool LockIsFree(string fileId)
    {
        try
        {
            using var _ = OtherApp(fileId);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task LucchettoTenutoDallAltraApp_IlFileSiSalta_SenzaAvvisi_EQuandoLoLasciaArriva()
    {
        Settings("");
        var data = Data(Part + 5);
        var f = _server.AddReadyFile(User, Phone, Pc, "video.mp4", data);
        var receiver = Receiver();

        using (OtherApp(f.Id))
        {
            await receiver.CheckAsync();
            await receiver.CheckAsync();
            Assert.Empty(_transfers.Snapshot());
            Assert.Empty(Notes());
            Assert.Empty(_otherNotes);
            Assert.Equal(0, ContentCalls());
            Assert.Single(_server.Files); // lo sta ricevendo l'altra app: sul server c'è ancora
        }

        var (text, open) = await ReceiveAsync(receiver); // lasciato senza ritirarlo (chiusa o bloccata): lo prende questa
        var saved = Path.Combine(Downloads, "video.mp4");
        Assert.Equal(saved, open);
        Assert.Equal(data, File.ReadAllBytes(saved));
        Assert.StartsWith("Ricevuto «video.mp4»", text);
    }

    [Fact]
    public async Task IlLucchettoSiTiene_FinoADoneCompreso()
    {
        Settings("");
        var gate = new TaskCompletionSource();
        _server.DoneGate = gate.Task;
        var f = _server.AddReadyFile(User, Phone, Pc, "relazione.pdf", Data(2 * Part));

        await Receiver().CheckAsync();
        await UntilAsync(() => _server.DoneWaiting == 1);
        Assert.True(File.Exists(Path.Combine(Downloads, "relazione.pdf"))); // scaricato e rinominato...
        Assert.False(LockIsFree(f.Id)); // ...ma il lucchetto è ancora preso: done non ha risposto
        Assert.Empty(Notes());

        gate.SetResult();
        await UntilAsync(() => Notes().Count == 1 && _transfers.Snapshot().Count == 0);
        await UntilAsync(() => !File.Exists(LockPath(f.Id))); // chiuso subito dopo done (DeleteOnClose)
        Assert.True(LockIsFree(f.Id));
        Assert.Empty(_server.Files);
    }

    [Fact]
    public async Task InPausa_IlLucchettoELibero_EAllaRipresaSiAspettaChiLHaPreso()
    {
        Settings("");
        // dieci pezzi, 4 alla volta: il server trattiene le parti chieste dopo la prima arrivata. Con solo 4 pezzi le 4
        // richieste potevano partire tutte prima che ne finisse una, e allora non se ne tratteneva nessuna
        var data = Data(10 * Part);
        var f = _server.AddReadyFile(User, Phone, Pc, "video.mp4", data);
        _server.HoldRangesAfter(1);
        await Receiver().CheckAsync();
        await _server.WaitHeldAsync(1);
        Assert.False(LockIsFree(f.Id));
        var id = Assert.Single(_transfers.Snapshot()).Id;

        _transfers.Pause(id);
        await UntilAsync(() => LockIsFree(f.Id)); // in pausa il lucchetto si rilascia
        await UntilAsync(() => _server.HeldNow == 0);
        _server.Release();
        await UntilAsync(() => _server.ActiveRequests == 0);

        // intanto lo prende l'altra app: alla ripresa questa aspetta, senza scaricare e senza avvisi
        using (OtherApp(f.Id))
        {
            int calls = ContentCalls();
            _transfers.Resume(id);
            await UntilAsync(() => _transfers.Snapshot() is [{ Message: VpnTransferText.OtherAppText }]);
            await Task.Delay(50);
            Assert.Equal(calls, ContentCalls());
        }

        // l'altra app lo lascia senza averlo ritirato: questa riparte da dove era e lo finisce
        await UntilAsync(() => Notes().Count == 1 && _transfers.Snapshot().Count == 0);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Downloads, "video.mp4")));
        Assert.StartsWith("Ricevuto «video.mp4»", Assert.Single(Notes()).Text);
    }

    [Fact]
    public async Task FileGiaRitiratoDallAltraApp_SparisceSenzaAvvisi()
    {
        // fra l'elenco e il lucchetto l'altra app l'ha finito e ha chiamato done: il server non ce l'ha più
        var id = _transfers.Receive(new IncomingFile("gia-ritirato", Phone, "video.mp4", 3 * Part, default), Downloads);

        Assert.NotNull(id);
        await UntilAsync(() => _transfers.Snapshot().Count == 0);
        await UntilAsync(() => LockIsFree("gia-ritirato"));
        Assert.Empty(Notes());
        Assert.Empty(Directory.GetFiles(Downloads)); // niente .part lasciati
    }

    [Theory]
    [InlineData("0f3c9a5e7b2d4c18a6e9f0b1c2d3e4f5")]
    [InlineData("Ab_9-z")]
    public void IdSemplice_EIlNomeDelLucchetto(string fileId) => Assert.Equal(fileId + ".lock", VpnReceiveLock.FileName(fileId));

    [Theory]
    [InlineData("../segreto", "3177a1fc68c6453d0546f298275c14fdac6b31f053aca136996f4fee248af220")]
    [InlineData("foto di casa", "da8fc841d49e285a07a447ae0e8283953c9429ce3b077979a534cc86dee89b8f")]
    public void IdConCaratteriStrani_UsaLImpronta(string fileId, string sha256)
    {
        Assert.Equal(sha256 + ".lock", VpnReceiveLock.FileName(fileId)); // SHA-256 dei byte UTF-8, esadecimale

        using var held = VpnReceiveLock.TryTake(LockFolder, fileId);
        Assert.NotNull(held);
        Assert.True(File.Exists(Path.Combine(LockFolder, sha256 + ".lock"))); // dentro la cartella, mai fuori
        Assert.Null(VpnReceiveLock.TryTake(LockFolder, fileId)); // preso: per l'altra app è occupato
    }

    [Fact]
    public void IdVuotoOAccentato_UsaLImpronta()
    {
        foreach (var fileId in new[] { "", "caffè", "a.b" })
        {
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fileId)))
                .ToLowerInvariant() + ".lock";
            Assert.Equal(expected, VpnReceiveLock.FileName(fileId));
        }
    }

    // ── testi: senza lucchetto, il 404 sparisce in silenzio ──

    [Fact]
    public async Task Testo_GiaRitiratoDallAltraApp_SparisceInSilenzio()
    {
        // i testi (.mvpn.txt) non hanno il lucchetto dei file: con RdpManager aperto sullo stesso PC li ritira la prima app
        // che fa accept, e l'altra riceve 404. Per lei il testo sparisce senza avvisi («non più disponibile» sarebbe falso:
        // il testo è arrivato, nell'altra app)
        _server.AddReadyFile(User, Phone, Pc, "messaggio.mvpn.txt", VpnTextMessage.Encode("ciao dal telefono"));
        var otherApp = new NetworkBackend(() => MyAddress, Work, Path.Combine(_dir, "appdata-altra-app"), login: Login);
        string? otherGot = null;
        var shown = new List<string>();
        var receiver = new FileReceiver(_net, _transfers, SettingsPath, text => { lock (_otherNotes) _otherNotes.Add(text); },
            text: async (file, ct) =>
            {
                otherGot = await otherApp.ReceiveTextAsync(file, ct); // l'altra app fa accept per prima
                shown.Add(await _net.ReceiveTextAsync(file, ct));
            },
            downloads: () => Downloads, isSystem: () => false);

        await receiver.CheckAsync();
        Assert.Equal("ciao dal telefono", otherGot);
        Assert.Empty(shown);
        Assert.Single(_server.Requests, r => r.Method == "POST" && r.Path.EndsWith("/accept", StringComparison.Ordinal) && r.Status == 404);
        Assert.Empty(_server.Files);

        await receiver.CheckAsync(); // al giro dopo non c'è più niente da ricevere
        lock (_otherNotes)
            Assert.Empty(_otherNotes);
        Assert.Empty(Notes());
        Assert.Empty(shown);
    }

    // ── nessuna finestra ──

    /// <summary>
    /// Nessun codice della ricezione apre finestre o fa domande. Si leggono le istruzioni compilate di ricevitore,
    /// coordinatore, trasferimenti e client dei file, e del collegamento al server (le chiamate di
    /// <see cref="IVpnFileSession"/> e l'elenco dei file in arrivo). Si seguono tutte le chiamate dentro marshmelloVPN,
    /// lambda e metodi async compresi, e si cerca qualunque cosa di Windows Forms che apra una finestra: MessageBox,
    /// TaskDialog, scelta di cartelle o file, ShowDialog, un Form nuovo.
    /// </summary>
    [Fact]
    public void PercorsoDiRicezione_NessunaFinestraNeDomanda()
    {
        var roots = new[] { typeof(FileReceiver), typeof(IncomingFilesCoordinator), typeof(VpnTransferManager), typeof(VpnFileTransferClient) }
            .SelectMany(MethodsOf)
            .Concat(typeof(NetworkBackend).GetInterfaceMap(typeof(IVpnFileSession)).TargetMethods)
            .Append(typeof(NetworkBackend).GetMethod(nameof(NetworkBackend.ListIncomingAsync))!);

        var (windows, visited) = WindowsReachableFrom(roots);

        Assert.Empty(windows);
        Assert.True(visited > 200, $"Metodi letti: {visited}"); // la ricerca è entrata davvero nel codice
    }

    [Fact]
    public void LaRicercaDelleFinestre_LeTrovaDavvero()
    {
        var (windows, _) = WindowsReachableFrom(MethodsOf(typeof(ChiedeQualcosa)));

        Assert.Contains(windows, w => w.EndsWith("MessageBox.Show", StringComparison.Ordinal));
        Assert.Contains(windows, w => w.EndsWith("Form..ctor", StringComparison.Ordinal));
        Assert.Contains(windows, w => w.EndsWith("FolderBrowserDialog..ctor", StringComparison.Ordinal));
        Assert.Contains(windows, w => w.EndsWith("CommonDialog.ShowDialog", StringComparison.Ordinal));

        // partendo dal solo metodo che crea la lambda: la ricerca la segue e trova la domanda lì dentro
        var (inLambda, _) = WindowsReachableFrom([typeof(ChiedeQualcosa).GetMethod(nameof(ChiedeQualcosa.Giro))!]);
        Assert.Contains("MessageBox.Show", Assert.Single(inLambda), StringComparison.Ordinal);
    }

    /// <summary>Solo per provare la ricerca: non si chiama mai.</summary>
    private static class ChiedeQualcosa
    {
        public static void Domanda() => MessageBox.Show("Accetti il file?");

        public static void Finestra() => new Form().Show();

        public static void Cartella()
        {
            using var dialog = new FolderBrowserDialog();
            dialog.ShowDialog();
        }

        public static Action Giro() => () => MessageBox.Show("dentro una lambda");
    }

    private const BindingFlags Everything = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                            | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> IlOpCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .GroupBy(o => o.Value)
        .ToDictionary(g => g.Key, g => g.First());

    /// <summary>Tutti i metodi e i costruttori del tipo e dei suoi tipi annidati (lambda, async, iteratori).</summary>
    private static IEnumerable<MethodBase> MethodsOf(Type type) =>
        type.GetMethods(Everything).Cast<MethodBase>()
            .Concat(type.GetConstructors(Everything))
            .Concat(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(MethodsOf));

    /// <summary>Cosa di Windows Forms apre una finestra o fa una domanda; null per tutto il resto.</summary>
    private static string? Window(MethodBase m)
    {
        if (m.DeclaringType is not { } type)
            return null;
        if (type == typeof(MessageBox) || type == typeof(TaskDialog) || typeof(CommonDialog).IsAssignableFrom(type)
            || (typeof(Form).IsAssignableFrom(type) && (m.IsConstructor || m.Name is "Show" or "ShowDialog"))
            || m.Name == "ShowDialog")
            return type.Name + "." + m.Name;
        return null;
    }

    /// <summary>Le chiamate dal metodo, seguite dentro marshmelloVPN; restituisce le finestre trovate e i metodi letti.</summary>
    private static (List<string> Windows, int Visited) WindowsReachableFrom(IEnumerable<MethodBase> roots)
    {
        var ours = new HashSet<Assembly> { typeof(VpnTransferManager).Assembly, typeof(FileReceiver).Assembly, typeof(RiceviSenzaDomandeTests).Assembly };
        var seen = new HashSet<MethodBase>();
        var todo = new Stack<MethodBase>(roots);
        var windows = new List<string>();
        while (todo.TryPop(out var method))
        {
            if (!seen.Add(method))
                continue;
            if (method.GetCustomAttribute<StateMachineAttribute>() is { } machine)
                foreach (var m in MethodsOf(machine.StateMachineType))
                    todo.Push(m);
            foreach (var callee in Callees(method))
            {
                if (Window(callee) is { } window)
                    windows.Add($"{method.DeclaringType?.FullName}.{method.Name} → {window}");
                else if (ours.Contains(callee.Module.Assembly))
                    todo.Push(Definition(callee));
            }
        }
        return (windows, seen.Count);
    }

    private static MethodBase Definition(MethodBase m)
    {
        try
        {
            return m.Module.ResolveMethod(m.MetadataToken) ?? m;
        }
        catch (ArgumentException)
        {
            return m;
        }
    }

    /// <summary>I metodi chiamati dal corpo del metodo, o presi come delegato (call, callvirt, newobj, ldftn…).</summary>
    private static List<MethodBase> Callees(MethodBase method)
    {
        var found = new List<MethodBase>();
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il is null)
            return found;
        var typeArgs = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArgs = method is MethodInfo { IsGenericMethod: true } generic ? generic.GetGenericArguments() : null;
        for (int i = 0; i < il.Length;)
        {
            bool twoBytes = il[i] == 0xFE;
            short value = twoBytes ? unchecked((short)(0xFE00 | il[i + 1])) : il[i];
            i += twoBytes ? 2 : 1;
            var op = IlOpCodes[value];
            if (op.OperandType == OperandType.InlineMethod)
            {
                try
                {
                    if (method.Module.ResolveMethod(BitConverter.ToInt32(il, i), typeArgs, methodArgs) is { } callee)
                        found.Add(callee);
                }
                catch (Exception ex) when (ex is ArgumentException or TypeLoadException or FileNotFoundException
                                               or MissingMemberException or BadImageFormatException)
                {
                    // un riferimento che qui non si carica: non è codice di marshmelloVPN
                }
            }
            i += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }
        return found;
    }
}
