using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MarshmelloVpn.Core;

public enum VpnTransferKind { Send, Receive }

/// <summary>A che punto è un trasferimento. Quelli finiti o annullati spariscono dall'elenco.</summary>
public enum VpnTransferState { Running, Paused, Stopped, Done, Cancelled }

/// <summary>Quello che l'elenco «Trasferimenti» mostra di un trasferimento (una fotografia: non cambia da sola).</summary>
/// <param name="Peer">A chi (invio) o da chi (ricezione).</param>
/// <param name="Message">Una riga in più: riprova in corso, o perché è fermo.</param>
/// <param name="CanPause">Falso con un server vecchio: il file passa in un'unica richiesta, senza pausa né pezzi.</param>
public sealed record VpnTransferInfo(string Id, VpnTransferKind Kind, string Name, string Peer, long Size, long Done,
    VpnTransferState State, double BytesPerSecond, string Message, bool CanPause);

/// <summary>
/// Le chiamate al server con il token dell'account (rinnovato una volta se scaduto) e il nome di questo PC: le fa
/// l'icona (NetworkBackend), le prove con un server finto.
/// </summary>
public interface IVpnFileSession
{
    /// <summary>L'account in uso (utente e server; vuoto se non si è fatto l'accesso): un trasferimento resta del suo account.</summary>
    string AccountKey { get; }

    Task<T> CallAsync<T>(Func<VpnFileTransferClient, string, CancellationToken, Task<T>> call, CancellationToken ct);
}

/// <summary>Lo stato di un trasferimento salvato sul disco (un file .json per trasferimento), per riprenderlo dopo un riavvio.</summary>
public sealed class VpnTransferRecord
{
    public string Id { get; set; } = "";
    public VpnTransferKind Kind { get; set; }
    /// <summary>L'account con cui è partito (<see cref="IVpnFileSession.AccountKey"/>).</summary>
    public string AccountKey { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Invio: il PC di destinazione come lo vuole il server; ricezione: chi l'ha mandato.</summary>
    public string Peer { get; set; } = "";
    public string PeerName { get; set; } = "";
    public long Size { get; set; }
    public bool Paused { get; set; }
    public long DoneBytes { get; set; }

    // invio
    public string Path { get; set; } = "";
    public long LastWriteTicks { get; set; }
    public string UploadId { get; set; } = "";
    public long PartSize { get; set; }
    public bool Restarted { get; set; }

    // ricezione
    public string FileId { get; set; } = "";
    public string Folder { get; set; } = "";
    public string PartPath { get; set; } = "";
    /// <summary>
    /// Invio: <c>complete</c> è già partito (o è riuscito). Da qui un 404 sul caricamento vuol dire che il destinatario l'ha
    /// già ritirato o rifiutato: non si ricomincia da capo.
    /// </summary>
    public bool Completing { get; set; }

    /// <summary>Il file è già salvato col suo nome: manca solo la conferma al server (<c>done</c>).</summary>
    public string SavedPath { get; set; } = "";
}

/// <summary>I pezzi già arrivati di un file in ricezione: si salva accanto al file <c>.part</c> (<see cref="VpnTransferManager.PartsSuffix"/>).</summary>
public sealed class VpnReceiveParts
{
    public string FileId { get; set; } = "";
    public long Size { get; set; }
    public long PartSize { get; set; }
    public string Sha256 { get; set; } = "";
    public List<int> Received { get; set; } = [];
    /// <summary>Quante volte si è già riscaricato tutto perché l'impronta non tornava (al massimo una).</summary>
    public int Retries { get; set; }
}

/// <summary>
/// Invio e ricezione dei file a pezzi in parallelo (rdpm-sync 1.4.0), con pausa, ripresa e annullamento; lo stato si salva
/// nella cartella <c>trasferimenti</c> dell'utente e un trasferimento si riprende da solo dopo il riavvio dell'icona (o resta
/// in pausa, se l'utente l'aveva messa). Con un server vecchio si usa la rotta di prima, in un'unica richiesta.
/// Nessuna interfaccia: l'elenco «Trasferimenti» legge <see cref="Snapshot"/>; i messaggi di fine arrivano a
/// <c>notify</c> (testo, file da aprire al clic) da un thread qualunque.
/// </summary>
public sealed class VpnTransferManager : IDisposable
{
    public const int DefaultParallel = 4, MinParallel = 1, MaxParallel = 8;
    public const long DefaultDownloadPartSize = 8L * 1024 * 1024;
    public const string PartsSuffix = ".stato.json";
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>La scelta delle impostazioni, riportata fra 1 e 8 (0 o assente = 4).</summary>
    public static int ClampParallel(int n) => n <= 0 ? DefaultParallel : Math.Min(n, MaxParallel);

    /// <summary>Attesa prima del tentativo dopo: 1, 2, 4… secondi, al massimo un minuto.</summary>
    public static TimeSpan RetryDelay(int attempt) => TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, 1 << Math.Min(attempt, 6)));

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IVpnFileSession _session;
    private readonly string _folder;
    private readonly string _locks;
    private readonly Func<int> _parallel;
    private readonly Action<string, string?> _notify;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTime> _now;
    private readonly long _downloadPartSize;
    private readonly object _lock = new();
    private readonly List<Transfer> _list = [];
    private bool _disposed;

    private sealed class Transfer(VpnTransferRecord record)
    {
        public readonly VpnTransferRecord Record = record;
        public VpnTransferState State = VpnTransferState.Paused;
        public string Message = "";
        public long Done;
        public bool CanPause = true;
        public CancellationTokenSource? Cts;
        public Task Worker = Task.CompletedTask;
        public readonly Queue<(DateTime At, long Done)> Samples = new();
        public DateTime LastSample;
        public DateTime StoppedAt;
        /// <summary>Quante volte una ricezione ferma è ripartita da sola (<see cref="RetryStoppedReceives"/>).</summary>
        public int AutoRetries;
        /// <summary>Lucchetto della ricezione preso da <see cref="Receive"/>, passato al lavoro che parte.</summary>
        public VpnReceiveLock? Lock;
        /// <summary>Il lucchetto l'aveva l'altra app: se poi il file non c'è più, l'ha ricevuto lei.</summary>
        public bool OtherAppHadIt;
    }

    /// <summary>
    /// Il trasferimento va fermato con questo messaggio (e, con <see cref="Remove"/>, tolto dall'elenco). <see cref="Quiet"/>:
    /// senza fumetto.
    /// </summary>
    private sealed class TransferStop(string message, bool remove = false, bool quiet = false) : Exception(message)
    {
        public bool Remove { get; } = remove;
        public bool Quiet { get; } = quiet;
    }

    /// <summary>Il file da inviare è cambiato sul disco (grandezza o data), o non c'è più.</summary>
    private sealed class SourceChanged() : Exception("file cambiato");

    /// <param name="stateFolder">Cartella dello stato dei trasferimenti (un .json per trasferimento).</param>
    /// <param name="receiveLocks">Cartella dei lucchetti delle ricezioni, comune con RdpManager: in produzione
    /// <see cref="VpnReceiveLock.DefaultFolder"/>.</param>
    /// <param name="parallel">Quanti pezzi alla volta (letto a ogni avvio o ripresa; vedi <see cref="ClampParallel"/>).</param>
    /// <param name="notify">Messaggio per l'utente (fine, errore) e il file da aprire al clic (o null).</param>
    /// <param name="delay">Attesa fra i tentativi (prove: finta, senza attese vere).</param>
    public VpnTransferManager(IVpnFileSession session, string stateFolder, string receiveLocks, Func<int> parallel,
        Action<string, string?> notify, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTime>? now = null,
        long downloadPartSize = DefaultDownloadPartSize)
    {
        _session = session;
        _folder = stateFolder;
        _locks = receiveLocks;
        _parallel = parallel;
        _notify = notify;
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTime.UtcNow);
        _downloadPartSize = downloadPartSize > 0 ? downloadPartSize : DefaultDownloadPartSize;
    }

    /// <summary>Qualcosa è cambiato (da un thread qualunque).</summary>
    public event Action? Changed;

    // ── comandi ──

    /// <summary>Invia il file <paramref name="path"/> al PC <paramref name="to"/> (<paramref name="toName"/> per i messaggi).</summary>
    /// <exception cref="FileNotFoundException">Il file non c'è.</exception>
    public string Send(string to, string toName, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("Il file scelto non esiste più.", path);
        var r = new VpnTransferRecord
        {
            Id = Guid.NewGuid().ToString("N"), Kind = VpnTransferKind.Send, AccountKey = _session.AccountKey, Name = info.Name, Peer = to, PeerName = toName,
            Size = info.Length, Path = info.FullName, LastWriteTicks = info.LastWriteTimeUtc.Ticks,
        };
        var t = Add(r);
        Save(r);
        Start(t);
        return r.Id;
    }

    /// <summary>Scarica il file in arrivo nella cartella <paramref name="folder"/>. Se lo si sta già scaricando, quello.</summary>
    /// <returns>
    /// L'id del trasferimento; null se il lucchetto della ricezione (<see cref="VpnReceiveLock"/>) lo tiene l'altra app, che
    /// sta già ricevendo quel file: niente da fare, si riprova al giro dopo.
    /// </returns>
    public string? Receive(IncomingFile file, string folder)
    {
        lock (_lock)
        {
            if (_list.FirstOrDefault(x => x.Record.Kind == VpnTransferKind.Receive && x.Record.FileId == file.Id) is { } existing)
                return existing.Record.Id;
        }
        if (VpnReceiveLock.TryTake(_locks, file.Id) is not { } held)
            return null;
        var r = new VpnTransferRecord
        {
            Id = Guid.NewGuid().ToString("N"), Kind = VpnTransferKind.Receive, AccountKey = _session.AccountKey, Name = file.FileName, Peer = file.From,
            PeerName = file.From, Size = file.Size, FileId = file.Id, Folder = folder,
        };
        var t = Add(r);
        t.Lock = held; // lo tiene il lavoro che parte adesso, fino a done
        Save(r);
        Start(t);
        return r.Id;
    }

    /// <summary>Vero se il file in arrivo è già nell'elenco (anche in pausa o fermo): non va chiesto né scaricato di nuovo.</summary>
    public bool IsReceiving(string fileId)
    {
        lock (_lock)
            return _list.Any(x => x.Record.Kind == VpnTransferKind.Receive && x.Record.FileId == fileId);
    }

    /// <summary>Pausa: niente pezzi nuovi, quelli in viaggio si interrompono; resta in pausa anche dopo un riavvio.</summary>
    public void Pause(string id)
    {
        Transfer? t;
        lock (_lock)
        {
            t = Find(id);
            if (t is null || t.State != VpnTransferState.Running || !t.CanPause)
                return;
            t.State = VpnTransferState.Paused;
            t.Message = "";
            t.Record.Paused = true;
            t.Record.DoneBytes = t.Done;
            t.Samples.Clear();
            t.Cts?.Cancel();
        }
        Save(t.Record);
        Raise();
    }

    /// <summary>Riprende un trasferimento in pausa o fermo: chiede al server cosa ha e manda (o scarica) solo i pezzi mancanti.</summary>
    public void Resume(string id)
    {
        Transfer? t;
        Task previous;
        lock (_lock)
        {
            t = Find(id);
            if (t is null || t.State is not (VpnTransferState.Paused or VpnTransferState.Stopped))
                return;
            t.Record.Paused = false;
            t.AutoRetries = 0; // «Riprendi» dell'utente: se si ferma di nuovo, lo si dice di nuovo
            previous = t.Worker;
        }
        Save(t.Record);
        if (previous.IsCompleted)
        {
            Start(t);
            return;
        }
        // «Riprendi» subito dopo «Pausa»: si riparte appena il lavoro interrotto ha finito di fermarsi (se nel frattempo non
        // è tornato in pausa o non è stato annullato)
        _ = previous.ContinueWith(_ =>
        {
            bool go;
            lock (_lock)
                go = !t.Record.Paused && t.State is VpnTransferState.Paused or VpnTransferState.Stopped && _list.Contains(t);
            if (go)
                Start(t);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>
    /// Annulla: l'invio si cancella sul server (<c>DELETE</c>); la ricezione toglie il file parziale e rifiuta il file sul
    /// server (se no tornerebbe al prossimo avvio). Il trasferimento sparisce dall'elenco.
    /// </summary>
    public async Task CancelAsync(string id)
    {
        Transfer? t;
        lock (_lock)
        {
            t = Find(id);
            if (t is null || t.State == VpnTransferState.Cancelled)
                return;
            t.State = VpnTransferState.Cancelled;
            t.Cts?.Cancel();
        }
        Raise();
        try
        {
            await t.Worker;
        }
        catch (Exception)
        {
            // il lavoro interrotto non conta più
        }
        await DropAsync(t);
    }

    /// <summary>Attende che il trasferimento si fermi (finito, in pausa, fermo o annullato). Per le prove.</summary>
    public Task WaitAsync(string id)
    {
        lock (_lock)
            return Find(id)?.Worker ?? Task.CompletedTask;
    }

    /// <summary>
    /// All'avvio dell'icona: i trasferimenti salvati tornano nell'elenco; quelli non in pausa ripartono da soli.
    /// </summary>
    public void Restore()
    {
        if (!Directory.Exists(_folder))
            return;
        foreach (var path in Directory.GetFiles(_folder, "*.json"))
        {
            VpnTransferRecord? r;
            try
            {
                r = JsonSerializer.Deserialize<VpnTransferRecord>(File.ReadAllText(path), Json);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                continue;
            }
            if (r is null || r.Id.Length == 0 || Path.GetFileNameWithoutExtension(path) != r.Id)
                continue;
            Transfer t;
            lock (_lock)
            {
                if (Find(r.Id) is not null)
                    continue;
                t = new Transfer(r) { Done = r.DoneBytes };
                _list.Add(t);
            }
            if (!r.Paused)
                Start(t);
        }
        Raise();
    }

    /// <summary>L'elenco di adesso, con velocità e byte fatti.</summary>
    public IReadOnlyList<VpnTransferInfo> Snapshot()
    {
        var now = _now();
        lock (_lock)
        {
            return _list.Select(t => new VpnTransferInfo(t.Record.Id, t.Record.Kind, t.Record.Name, t.Record.PeerName,
                t.Record.Size, Math.Min(t.Done, t.Record.Size), t.State, Speed(t, now), t.Message, t.CanPause)).ToList();
        }
    }

    /// <summary>Chiusura dell'icona: si fermano i lavori, lo stato sul disco resta com'è (al prossimo avvio si riprende).</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var t in _list)
                t.Cts?.Cancel();
        }
    }

    // ── il lavoro ──

    private Transfer Add(VpnTransferRecord r)
    {
        var t = new Transfer(r);
        lock (_lock)
            _list.Add(t);
        return t;
    }

    private Transfer? Find(string id) => _list.FirstOrDefault(x => x.Record.Id == id);

    private void Start(Transfer t)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                t.Lock?.Dispose();
                t.Lock = null;
                return;
            }
            t.State = VpnTransferState.Running;
            t.Message = "";
            t.Samples.Clear();
            t.Cts?.Dispose();
            t.Cts = new CancellationTokenSource();
            var ct = t.Cts.Token;
            t.Worker = Task.Run(() => RunAsync(t, ct));
        }
        Raise();
    }

    private async Task RunAsync(Transfer t, CancellationToken ct)
    {
        VpnReceiveLock? held;
        lock (_lock)
        {
            held = t.Lock;
            t.Lock = null;
        }
        try
        {
            var account = _session.AccountKey;
            if (account.Length == 0)
                throw new TransferStop(VpnTransferText.SignedOutText);
            if (!string.Equals(t.Record.AccountKey, account, StringComparison.OrdinalIgnoreCase))
                throw new TransferStop(VpnTransferText.OtherAccountText); // con l'account nuovo andrebbe a un altro PC
            if (t.Record.Kind == VpnTransferKind.Send)
            {
                await SendAsync(t, ct);
            }
            else
            {
                // ripresa, ripartenza o riavvio: il lucchetto si riprende qui (in pausa o fermo non lo si tiene)
                held ??= await TakeLockAsync(t, ct);
                await ReceiveAsync(t, ct); // fino a done compreso: solo dopo l'altra app può riprenderlo
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // pausa, annullamento o chiusura dell'icona (anche se la richiesta interrotta finisce con un errore di rete):
            // lo stato l'ha già messo chi ha fermato
        }
        catch (SourceChanged)
        {
            await DropAsync(t);
            Notify(VpnTransferText.ChangedText(t.Record.Name), null);
        }
        catch (TransferStop stop)
        {
            Stop(t, stop.Message, stop.Remove, stop.Quiet);
        }
        catch (Exception ex)
        {
            Stop(t, t.Record.Kind == VpnTransferKind.Send ? VpnFileModel.SendError(ex) : VpnFileModel.ReceiveError(ex), remove: false);
        }
        finally
        {
            held?.Dispose();
            Raise();
        }
    }

    /// <summary>Ogni quanto si riprova il lucchetto che tiene l'altra app (come il controllo dei file in arrivo).</summary>
    internal static readonly TimeSpan LockRetry = TimeSpan.FromSeconds(VpnFileModel.CheckSeconds);

    /// <summary>
    /// Il lucchetto di una ricezione che riparte: se lo tiene l'altra app (che l'ha preso mentre questa era in pausa o
    /// ferma), si aspetta che lo lasci, dicendolo nell'elenco.
    /// </summary>
    private async Task<VpnReceiveLock> TakeLockAsync(Transfer t, CancellationToken ct)
    {
        while (true)
        {
            if (VpnReceiveLock.TryTake(_locks, t.Record.FileId) is { } held)
            {
                if (t.OtherAppHadIt)
                    SetMessage(t, "");
                return held;
            }
            t.OtherAppHadIt = true;
            SetMessage(t, VpnTransferText.OtherAppText);
            await _delay(LockRetry, ct);
        }
    }

    private void Stop(Transfer t, string message, bool remove, bool quiet = false)
    {
        bool receive = t.Record.Kind == VpnTransferKind.Receive;
        bool again;
        lock (_lock)
        {
            if (t.State == VpnTransferState.Cancelled || _disposed)
                return;
            t.State = VpnTransferState.Stopped;
            t.Message = message;
            t.Record.DoneBytes = t.Done;
            t.StoppedAt = _now();
            again = receive && t.AutoRetries > 0 && !remove;
            if (remove)
                _list.Remove(t);
        }
        if (remove)
            DeleteRecord(t.Record);
        else
            Save(t.Record);
        // una ricezione ripartita da sola che si ferma di nuovo: il fumetto c'è già stato, l'elenco dice il motivo
        if (!again && !quiet)
            Notify(VpnTransferText.StoppedText(t.Record, message, retrying: receive && !remove), null);
    }

    /// <summary>
    /// Le ricezioni fermate da un errore (disco, cartella, server che rifiuta) ripartono da sole, senza «Riprendi»: la
    /// prima volta dopo <see cref="ReceiveRetryDelay"/>(0), poi con attese crescenti. Quelle in pausa restano in pausa (le
    /// ha messe l'utente). Si chiama a ogni controllo dei file in arrivo; restituisce quante ne sono ripartite.
    /// </summary>
    public int RetryStoppedReceives()
    {
        var now = _now();
        List<Transfer> due;
        lock (_lock)
        {
            if (_disposed)
                return 0;
            due = _list.Where(t => t.Record.Kind == VpnTransferKind.Receive && t.State == VpnTransferState.Stopped
                                   && !t.Record.Paused && t.Worker.IsCompleted && now - t.StoppedAt >= ReceiveRetryDelay(t.AutoRetries)).ToList();
            foreach (var t in due)
                t.AutoRetries++;
        }
        foreach (var t in due)
            Start(t);
        return due.Count;
    }

    /// <summary>Attesa prima di far ripartire da sola una ricezione ferma: 1 minuto, poi 2, 4, 8 e al massimo 15.</summary>
    internal static TimeSpan ReceiveRetryDelay(int retries) => TimeSpan.FromMinutes(Math.Min(15, 1 << Math.Min(retries, 4)));

    private void Finish(Transfer t, string text, string? open)
    {
        lock (_lock)
        {
            t.State = VpnTransferState.Done;
            _list.Remove(t);
        }
        DeleteRecord(t.Record);
        Notify(text, open);
    }

    private void Notify(string text, string? open)
    {
        try
        {
            _notify(text, open);
        }
        catch (Exception)
        {
            // un messaggio non mostrato non deve fermare il trasferimento
        }
    }

    /// <summary>Toglie il trasferimento: sul server (invio: <c>DELETE</c>; ricezione: <c>reject</c>) e sul disco. Errori ignorati.</summary>
    private async Task DropAsync(Transfer t)
    {
        var r = t.Record;
        lock (_lock)
        {
            t.State = VpnTransferState.Cancelled;
            _list.Remove(t);
        }
        DeleteRecord(r);
        if (r.Kind == VpnTransferKind.Receive)
            DeletePartial(r);
        if (!string.Equals(r.AccountKey, _session.AccountKey, StringComparison.OrdinalIgnoreCase))
        {
            Raise(); // di un altro account: sul server lo toglie la scadenza
            return;
        }
        // DELETE può aspettare sul server un complete in corso (l'impronta di tutto il file): tempo lungo
        using var cts = new CancellationTokenSource(VpnFileTransferClient.CloseTimeout + TimeSpan.FromMinutes(1));
        try
        {
            if (r.Kind == VpnTransferKind.Send && r.UploadId.Length > 0)
            {
                try
                {
                    await _session.CallAsync(async (c, token, ct) => { await c.DeleteUploadAsync(token, r.UploadId, ct); return true; }, cts.Token);
                }
                catch (SyncServerException ex) when (ex.Code == UploadClosed)
                {
                    Notify(VpnTransferText.TooLateToCancelText(r.Name, r.PeerName), null); // ormai lo può solo rifiutare lui
                }
                catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
                {
                    if (r.Completing)
                        Notify(VpnTransferText.ProbablyReceivedText(r.Name, r.PeerName), null);
                }
                catch (Exception ex) when (ex is SyncUnreachableException or SyncServerException or HttpRequestException
                                               or InvalidOperationException or OperationCanceledException)
                {
                    // non si sa se il server l'ha tolto: se l'invio era alla fine il file può arrivare lo stesso
                    Notify(VpnTransferText.CancelUnsureText(r.Name, r.PeerName), null);
                }
            }
            else if (r.Kind == VpnTransferKind.Receive)
            {
                if (r.SavedPath.Length == 0)
                    await _session.CallAsync(async (c, token, ct) =>
                    {
                        await c.RejectAsync(token, new IncomingFile(r.FileId, r.Peer, r.Name, r.Size, DateTimeOffset.MinValue), ct);
                        return true;
                    }, cts.Token);
            }
        }
        catch (Exception)
        {
            // il server lo cancellerà da solo alla scadenza
        }
        Raise();
    }

    /// <summary>Una chiamata, ripetuta con attese crescenti (fino a un minuto) finché riesce, se l'errore è di rete o del server.</summary>
    private async Task<T> RetryAsync<T>(Transfer t, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await action(ct);
                if (attempt > 0)
                    SetMessage(t, "");
                return result;
            }
            catch (Exception ex) when (Retriable(ex) && !ct.IsCancellationRequested)
            {
                var wait = RetryDelay(attempt);
                SetMessage(t, VpnTransferText.RetryText(ex, wait));
                await _delay(wait, ct);
            }
        }
    }

    private Task<T> Call<T>(Func<VpnFileTransferClient, string, CancellationToken, Task<T>> call, CancellationToken ct)
        => _session.CallAsync(call, ct);

    private Task CallVoid(Func<VpnFileTransferClient, string, CancellationToken, Task> call, CancellationToken ct)
        => _session.CallAsync(async (c, token, cc) => { await call(c, token, cc); return true; }, ct);

    /// <summary>Rete, 5xx (ma non 507: spazio finito, va detto), tempo scaduto, troppe richieste o pezzo rovinato: si riprova.</summary>
    internal static bool Retriable(Exception ex) => ex switch
    {
        SyncUnreachableException or HttpRequestException => true,
        SyncServerException s => s.Code == "part_corrupt"
            || s.Status == HttpStatusCode.RequestTimeout
            || (s.Status == HttpStatusCode.TooManyRequests && s.Code != "too_many_files")
            || ((int)s.Status >= 500 && s.Status != HttpStatusCode.InsufficientStorage),
        _ => false,
    };

    // ── invio ──

    private async Task SendAsync(Transfer t, CancellationToken ct)
    {
        var r = t.Record;
        while (true)
        {
            if (!r.Completing)
                CheckSource(r); // dopo complete i byte sono già tutti sul server: il file locale non conta più
            HashSet<int> received;
            if (r.UploadId.Length == 0)
            {
                VpnUpload up;
                try
                {
                    up = await RetryAsync(t, c => Call((cl, token, cc) => cl.CreateUploadAsync(token, r.Peer, r.Name, r.Size, cc), c), ct);
                }
                catch (VpnPartsUnsupportedException)
                {
                    await SendWholeAsync(t, ct);
                    Finish(t, VpnFileModel.SentText(r.PeerName, r.Name), null);
                    return;
                }
                r.UploadId = up.Id;
                r.PartSize = up.PartSize;
                Save(r);
                received = [];
            }
            else
            {
                try
                {
                    var status = await RetryAsync(t, c => Call((cl, token, cc) => cl.GetUploadAsync(token, r.UploadId, cc), c), ct);
                    r.PartSize = status.PartSize;
                    received = [.. status.Received];
                }
                catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
                {
                    if (Gone(t))
                        return;
                    continue;
                }
            }
            SetDone(t, received.Sum(n => PartLength(r.Size, r.PartSize, n)));
            try
            {
                if (!r.Completing)
                {
                    try
                    {
                        await SendPartsAsync(t, received, ct);
                    }
                    catch (SyncServerException ex) when (ex.Code == UploadClosed)
                    {
                        // il server ha già tutto ed è completo: niente più pezzi, complete risponde 201
                    }
                }
                await CompleteAsync(t, ct);
            }
            catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
            {
                if (Gone(t))
                    return;
                continue;
            }
            Finish(t, VpnFileModel.SentText(r.PeerName, r.Name), null);
            return;
        }
    }

    private const string UploadClosed = "upload_closed";

    /// <summary>
    /// 404 sul caricamento. Dopo <c>complete</c> (<see cref="VpnTransferRecord.Completing"/>) vuol dire che il destinatario
    /// l'ha già ritirato o rifiutato: si chiude dicendolo, senza rimandare il file (vero). Prima vuol dire che il server
    /// l'ha scaduto: si ricomincia da capo (falso), una volta sola.
    /// </summary>
    private bool Gone(Transfer t)
    {
        if (t.Record.Completing)
        {
            Finish(t, VpnTransferText.ProbablyReceivedText(t.Record.Name, t.Record.PeerName), null);
            return true;
        }
        StartOver(t);
        return false;
    }

    /// <summary>
    /// 404 sul caricamento: il server l'ha scaduto. Si ricomincia da capo una volta sola, dicendolo; la seconda volta si ferma.
    /// </summary>
    private void StartOver(Transfer t)
    {
        var r = t.Record;
        if (r.Restarted)
            throw new TransferStop(VpnTransferText.ExpiredAgainText);
        r.Restarted = true;
        r.UploadId = "";
        Save(r);
        SetDone(t, 0);
        Notify(VpnTransferText.StartOverText(r.Name, r.PeerName), null);
    }

    private static int PartCount(long size, long partSize) => partSize <= 0 ? 0 : (int)((size + partSize - 1) / partSize);

    private static long PartLength(long size, long partSize, int n) => Math.Max(0, Math.Min(partSize, size - n * partSize));

    /// <summary>Il file da inviare deve essere quello di quando l'invio è partito: stessa grandezza, stessa data.</summary>
    private static void CheckSource(VpnTransferRecord r)
    {
        var info = new FileInfo(r.Path);
        if (!info.Exists || info.Length != r.Size || info.LastWriteTimeUtc.Ticks != r.LastWriteTicks)
            throw new SourceChanged();
    }

    private async Task SendPartsAsync(Transfer t, HashSet<int> received, CancellationToken ct)
    {
        var r = t.Record;
        var missing = Enumerable.Range(0, PartCount(r.Size, r.PartSize)).Where(n => !received.Contains(n)).ToList();
        if (missing.Count == 0)
            return;
        using var handle = File.OpenHandle(r.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var options = new ParallelOptions { MaxDegreeOfParallelism = ClampParallel(_parallel()), CancellationToken = ct };
        await Parallel.ForEachAsync(missing, options, async (n, c) =>
        {
            long offset = n * r.PartSize;
            int length = (int)PartLength(r.Size, r.PartSize, n);
            var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, length)); // 8 MB a pezzo: riusati, non uno nuovo ogni volta
            try
            {
                var buffer = rented.AsMemory(0, length);
                await RetryAsync(t, async cc =>
                {
                    CheckSource(r);
                    for (int read = 0; read < length;)
                    {
                        int k = await RandomAccess.ReadAsync(handle, buffer[read..], offset + read, cc);
                        if (k == 0)
                            throw new SourceChanged();
                        read += k;
                    }
                    var sha = VpnFileTransferClient.Sha256Hex(buffer.Span);
                    await CallVoid((cl, token, c2) => cl.PutPartAsync(token, r.UploadId, n, buffer, sha, c2), cc);
                    return true;
                }, c);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            AddDone(t, length);
        });
    }

    /// <summary>
    /// Fine dell'invio. Prima si salva <see cref="VpnTransferRecord.Completing"/>: da qui un 404 vuol dire «già ritirato».
    /// Il server calcola l'impronta di tutto il file (minuti per i file grandi): tempo lungo, e se la connessione cade si
    /// richiama (un complete ripetuto aspetta il primo e risponde 201). Solo <c>409 parts_missing</c> fa rimandare i pezzi
    /// che mancano (al più tre volte).
    /// </summary>
    private async Task CompleteAsync(Transfer t, CancellationToken ct)
    {
        var r = t.Record;
        for (int round = 0; ; round++)
        {
            r.Completing = true;
            Save(r);
            SetMessage(t, VpnTransferText.CompletingText);
            try
            {
                await RetryAsync(t, c => Call(async (cl, token, cc) => { await cl.CompleteUploadAsync(token, r.UploadId, cc); return true; }, c), ct);
                SetMessage(t, "");
                return;
            }
            catch (SyncServerException ex) when (ex.Status == HttpStatusCode.Conflict && ex.Code == "parts_missing" && round < 3)
            {
                r.Completing = false;
                Save(r);
                SetMessage(t, "");
                var status = await RetryAsync(t, c => Call((cl, token, cc) => cl.GetUploadAsync(token, r.UploadId, cc), c), ct);
                try
                {
                    await SendPartsAsync(t, [.. status.Received], ct);
                }
                catch (SyncServerException closed) when (closed.Code == UploadClosed)
                {
                    // completato nel frattempo
                }
            }
        }
    }

    /// <summary>Server vecchio: tutto il file in un'unica richiesta, come prima della 2.9.0 (senza pausa né pezzi).</summary>
    private async Task SendWholeAsync(Transfer t, CancellationToken ct)
    {
        var r = t.Record;
        lock (_lock)
            t.CanPause = false;
        SetDone(t, 0);
        await using var file = new FileStream(r.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length != r.Size)
            throw new SourceChanged();
        await Call(async (cl, token, cc) =>
        {
            file.Position = 0; // un secondo tentativo dopo il rinnovo del token riparte dall'inizio
            await using var counting = new CountingStream(file, n => SetDone(t, n));
            await cl.SendAsync(token, r.Peer, r.Name, counting, cc);
            return true;
        }, ct);
    }

    // ── ricezione ──

    private async Task ReceiveAsync(Transfer t, CancellationToken ct)
    {
        var r = t.Record;
        var file = new IncomingFile(r.FileId, r.Peer, r.Name, r.Size, DateTimeOffset.MinValue);
        if (r.SavedPath.Length == 0)
        {
            var parts = LoadParts(r);
            if (parts is null)
            {
                Directory.CreateDirectory(r.Folder);
                DeletePartial(r);
                r.PartPath = ChoosePartPath(r);
                using (var fs = new FileStream(r.PartPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    fs.SetLength(r.Size);
                parts = new VpnReceiveParts { FileId = r.FileId, Size = r.Size, PartSize = _downloadPartSize };
                SaveParts(r, parts);
                Save(r);
            }
            while (true)
            {
                SetDone(t, parts.Received.Sum(n => PartLength(r.Size, parts.PartSize, n)));
                try
                {
                    await DownloadPartsAsync(t, parts, ct);
                }
                catch (SyncServerException ex) when (VpnFileTransferClient.UnknownRoute(ex) && parts.Received.Count == 0 && parts.Sha256.Length == 0)
                {
                    // /content non c'è (server vecchio, 404 senza JSON o 405): la rotta di prima
                    DeletePartial(r);
                    await ReceiveWholeAsync(t, file, ct);
                    return;
                }
                catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
                {
                    // nessun byte arrivato, o il lucchetto l'aveva l'altra app: l'ha ritirato lei (anche fra l'elenco e il
                    // lucchetto), e l'avviso l'ha dato lei
                    bool taken = parts.Received.Count == 0 || t.OtherAppHadIt;
                    DeletePartial(r);
                    throw new TransferStop(VpnFileModel.ReceiveError(ex), remove: true, quiet: taken);
                }
                if (parts.Sha256.Length == 0)
                    break; // file arrivato sul server prima della 1.4.0: niente impronta da confrontare, niente calcolo
                SetMessage(t, VpnTransferText.CheckingText);
                var actual = await Task.Run(() => HashFile(r.PartPath, ct), ct);
                SetMessage(t, "");
                if (actual == parts.Sha256)
                    break;
                if (parts.Retries >= 1)
                {
                    DeletePartial(r);
                    throw new TransferStop(VpnTransferText.CorruptText(r.Name), remove: true);
                }
                // l'impronta non torna: si riscaricano tutti i pezzi, una volta
                parts.Retries++;
                parts.Received.Clear();
                parts.Sha256 = "";
                SaveParts(r, parts);
                SetMessage(t, VpnTransferText.RedownloadText);
            }
            var saved = VpnFileTransferClient.MoveToUniqueName(r.PartPath, r.Folder, VpnFileTransferClient.SafeLocalName(r.Name));
            TryDelete(PartsPath(r.PartPath));
            r.SavedPath = saved;
            r.PartPath = "";
            Save(r);
        }
        try
        {
            await RetryAsync(t, c => Call(async (cl, token, cc) => { await cl.DoneAsync(token, r.FileId, cc); return true; }, c), ct);
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // già tolto dal server
        }
        Finish(t, VpnFileModel.ReceivedText(file, r.SavedPath), r.SavedPath);
    }

    private async Task DownloadPartsAsync(Transfer t, VpnReceiveParts parts, CancellationToken ct)
    {
        var r = t.Record;
        if (r.Size == 0)
        {
            // file vuoto: niente pezzi, ma serve l'impronta (e così si vede se il server conosce /content)
            var res = await RetryAsync(t, c => Call((cl, token, cc) => cl.GetRangeAsync(token, r.FileId, 0, 0, (_, body, c3) => Drain(body, c3), cc), c), ct);
            lock (parts)
            {
                parts.Sha256 = res.Sha256;
                SaveParts(r, parts);
            }
            return;
        }
        var missing = Enumerable.Range(0, PartCount(r.Size, parts.PartSize)).Where(n => !parts.Received.Contains(n)).ToList();
        if (missing.Count == 0)
            return;
        using var handle = File.OpenHandle(r.PartPath, FileMode.Open, FileAccess.Write, FileShare.Read);
        var options = new ParallelOptions { MaxDegreeOfParallelism = ClampParallel(_parallel()), CancellationToken = ct };
        await Parallel.ForEachAsync(missing, options, async (n, c) =>
        {
            long offset = n * parts.PartSize;
            long length = PartLength(r.Size, parts.PartSize, n);
            var res = await RetryAsync(t, async cc =>
            {
                var got = await Call((cl, token, c2) => cl.GetRangeAsync(token, r.FileId, offset, length,
                    (start, body, c3) => WriteAt(handle, r.Size, start, body, c3), c2), cc);
                bool whole = got.Offset == 0 && got.Written == r.Size; // un server che ignora Range manda tutto
                if (!whole && (got.Offset != offset || got.Written != length))
                    throw new SyncUnreachableException("Il pezzo è arrivato incompleto: lo richiedo di nuovo.");
                return got;
            }, c);
            bool all = res.Offset == 0 && res.Written == r.Size;
            lock (parts)
            {
                if (all)
                    parts.Received = Enumerable.Range(0, PartCount(r.Size, parts.PartSize)).ToList();
                else if (!parts.Received.Contains(n))
                    parts.Received.Add(n);
                if (res.Sha256.Length > 0)
                    parts.Sha256 = res.Sha256;
                SaveParts(r, parts);
            }
            if (all)
                SetDone(t, r.Size);
            else
                AddDone(t, length);
        });
    }

    /// <summary>Server vecchio (o file che non c'è più): la rotta di prima, tutto in un'unica richiesta che lo toglie dal server.</summary>
    private async Task ReceiveWholeAsync(Transfer t, IncomingFile file, CancellationToken ct)
    {
        var r = t.Record;
        lock (_lock)
            t.CanPause = false;
        SetDone(t, 0);
        string saved;
        try
        {
            saved = await Call((cl, token, cc) => cl.AcceptAsync(token, file, r.Folder, cc), ct);
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            throw new TransferStop(VpnFileModel.ReceiveError(ex), remove: true, quiet: true); // ritirato dall'altra app (o scaduto)
        }
        r.SavedPath = saved;
        Finish(t, VpnFileModel.ReceivedText(file, saved), saved);
    }

    private static async Task<long> WriteAt(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long size, long start, Stream body, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long pos = start;
        while (true)
        {
            int k = await body.ReadAsync(buffer, ct);
            if (k == 0)
                break;
            if (pos + k > size)
                throw new SyncUnreachableException("Il server ha mandato più byte di quelli del file.");
            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, k), pos, ct);
            pos += k;
        }
        return pos - start;
    }

    private static async Task<long> Drain(Stream body, CancellationToken ct)
    {
        var buffer = new byte[4096];
        long total = 0;
        int k;
        while ((k = await body.ReadAsync(buffer, ct)) > 0)
            total += k;
        return total;
    }

    private static string HashFile(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int k;
        while ((k = stream.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, k);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Il file parziale nella cartella di arrivo: «nome.part»; se c'è già (un altro file con lo stesso nome), «nome (2).part»…
    /// </summary>
    private static string ChoosePartPath(VpnTransferRecord r)
    {
        var name = VpnFileTransferClient.SafeLocalName(r.Name);
        for (int n = 1; n < 1000; n++)
        {
            var candidate = Path.Combine(r.Folder, (n == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}") + ".part");
            if (!File.Exists(candidate) && !File.Exists(PartsPath(candidate)))
                return candidate;
        }
        throw new IOException("Non trovo un nome libero nella cartella scelta.");
    }

    internal static string PartsPath(string partPath) => partPath + PartsSuffix;

    private static VpnReceiveParts? LoadParts(VpnTransferRecord r)
    {
        if (r.PartPath.Length == 0 || !File.Exists(r.PartPath))
            return null;
        try
        {
            var parts = JsonSerializer.Deserialize<VpnReceiveParts>(File.ReadAllText(PartsPath(r.PartPath)), Json);
            return parts is not null && parts.FileId == r.FileId && parts.Size == r.Size && parts.PartSize > 0
                   && new FileInfo(r.PartPath).Length == r.Size ? parts : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static void SaveParts(VpnTransferRecord r, VpnReceiveParts parts) => WriteJson(PartsPath(r.PartPath), parts);

    private static void DeletePartial(VpnTransferRecord r)
    {
        if (r.PartPath.Length == 0)
            return;
        TryDelete(r.PartPath);
        TryDelete(PartsPath(r.PartPath));
    }

    // ── stato su disco e avanzamento ──

    private string RecordPath(VpnTransferRecord r) => Path.Combine(_folder, r.Id + ".json");

    private void Save(VpnTransferRecord r)
    {
        lock (r)
        {
            try
            {
                Directory.CreateDirectory(_folder);
                WriteJson(RecordPath(r), r);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // si riprova al salvataggio dopo: al massimo dopo un riavvio si rifà qualche pezzo
            }
        }
    }

    private void DeleteRecord(VpnTransferRecord r)
    {
        lock (r)
            TryDelete(RecordPath(r));
    }

    private static void WriteJson<T>(string path, T value)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void SetMessage(Transfer t, string message)
    {
        lock (_lock)
            t.Message = message;
        Raise();
    }

    private void SetDone(Transfer t, long done)
    {
        lock (_lock)
        {
            t.Done = done;
            Sample(t);
        }
        Raise();
    }

    private void AddDone(Transfer t, long bytes)
    {
        lock (_lock)
        {
            t.Done += bytes;
            t.Record.DoneBytes = t.Done;
            Sample(t);
        }
        Save(t.Record);
        Raise();
    }

    private void Sample(Transfer t)
    {
        var now = _now();
        if (t.Samples.Count > 0 && now - t.LastSample < TimeSpan.FromMilliseconds(250))
            return; // la rotta vecchia avanza a ogni lettura: basta un campione ogni quarto di secondo
        t.LastSample = now;
        t.Samples.Enqueue((now, t.Done));
        while (t.Samples.Count > 2 && now - t.Samples.Peek().At > TimeSpan.FromSeconds(10))
            t.Samples.Dequeue();
    }

    /// <summary>Byte al secondo negli ultimi 10 secondi (0 se fermo o se non si sa ancora).</summary>
    private static double Speed(Transfer t, DateTime now)
    {
        if (t.State != VpnTransferState.Running || t.Samples.Count < 2)
            return 0;
        var first = t.Samples.Peek();
        var seconds = (now - first.At).TotalSeconds;
        return seconds < 0.5 ? 0 : Math.Max(0, (t.Done - first.Done) / seconds);
    }

    private void Raise()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // chi ascolta non deve fermare il trasferimento
        }
    }

    /// <summary>Un flusso che conta i byte letti (l'avanzamento della rotta vecchia).</summary>
    private sealed class CountingStream(Stream inner, Action<long> progress) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int k = inner.Read(buffer, offset, count);
            progress(inner.Position);
            return k;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int k = await inner.ReadAsync(buffer, ct);
            progress(inner.Position);
            return k;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask; // il file lo chiude chi l'ha aperto

        protected override void Dispose(bool disposing) { }
    }
}

/// <summary>I testi dell'elenco «Trasferimenti» e dei suoi messaggi.</summary>
public static class VpnTransferText
{
    private static readonly CultureInfo It = CultureInfo.GetCultureInfo("it-IT");

    public const string Title = "Trasferimenti";
    public const string EmptyText = "Nessun trasferimento in corso.";
    public const string RedownloadText = "Il file arrivato non corrisponde: lo riscarico tutto, una volta.";
    public const string CheckingText = "controllo che il file sia arrivato intero…";
    public const string CompletingText = "il server controlla il file arrivato (per i file grandi qualche minuto)…";
    public const string SignedOutText = "Per continuare fai l'accesso all'account.";
    public const string OtherAccountText = "È partito con un altro account: per continuare accedi di nuovo con quello, o annullalo.";
    public const string ExpiredAgainText = "Il server ha scartato di nuovo l'invio a metà: riprova più tardi con «Riprendi».";

    /// <summary>«a PC-UFFICIO» o «da PC-CASA».</summary>
    public static string PeerText(VpnTransferInfo t) => (t.Kind == VpnTransferKind.Send ? "a " : "da ") + t.Peer;

    public static string Percent(VpnTransferInfo t) =>
        (t.Size <= 0 ? (t.State == VpnTransferState.Done ? 100 : 0) : (int)Math.Floor(100.0 * Math.Min(t.Done, t.Size) / t.Size)) + " %";

    public static string SpeedText(double bytesPerSecond) => VpnFileModel.FormatSize((long)bytesPerSecond) + "/s";

    /// <summary>Il tempo che manca alla velocità di adesso; vuoto se non si sa.</summary>
    public static string RemainingText(VpnTransferInfo t)
    {
        if (t.BytesPerSecond <= 0 || t.Done >= t.Size)
            return "";
        var seconds = (t.Size - t.Done) / t.BytesPerSecond;
        if (seconds < 60)
            return "manca meno di un minuto";
        var minutes = (long)Math.Min(Math.Ceiling(seconds / 60), 100L * 24 * 60); // arrotondati in su (al massimo 100 giorni)
        return minutes < 60
            ? $"mancano {minutes.ToString(It)} min"
            : $"mancano {(minutes / 60).ToString(It)} h {(minutes % 60).ToString(It)} min";
    }

    /// <summary>La riga sotto la barra: avanzamento, velocità e tempo che manca; oppure in pausa, fermo, riprova.</summary>
    public static string Detail(VpnTransferInfo t)
    {
        var done = $"{VpnFileModel.FormatSize(t.Done)} di {VpnFileModel.FormatSize(t.Size)} ({Percent(t)})";
        return t.State switch
        {
            VpnTransferState.Paused => "In pausa: " + done,
            VpnTransferState.Stopped => "Fermo: " + t.Message,
            _ when t.Message.Length > 0 => done + " · " + t.Message,
            _ when !t.CanPause => done + " · server vecchio: senza pausa",
            _ => string.Join(" · ", new[] { done, t.BytesPerSecond > 0 ? SpeedText(t.BytesPerSecond) : "", RemainingText(t) }.Where(s => s.Length > 0)),
        };
    }

    public static string RetryText(Exception ex, TimeSpan wait)
    {
        var why = ex switch
        {
            SyncServerException { Code: "part_corrupt" } => "il pezzo è arrivato rovinato",
            SyncServerException s => $"il server risponde {(int)s.Status}",
            _ => "il server non risponde",
        };
        return $"{why}: riprovo fra {wait.TotalSeconds.ToString("0", It)} s";
    }

    public static string ChangedText(string name) =>
        $"«{name}» è cambiato sul disco dopo l'inizio dell'invio: l'invio è annullato. Rimandalo se serve.";

    public static string StartOverText(string name, string peer) =>
        $"Il server aveva scartato l'invio di «{name}» a {peer} lasciato a metà: ricomincio da capo.";

    /// <summary>Dopo l'invio dalla plancia: i file sono partiti, l'avanzamento è nell'elenco.</summary>
    public static string StartedText(int count, string to) =>
        count == 1 ? $"Invio a {to} partito: l'avanzamento è in «Trasferimenti»." : $"{count} file in partenza per {to}: l'avanzamento è in «Trasferimenti».";

    /// <summary>Dopo complete il caricamento non c'è più: il destinatario l'ha già ritirato o rifiutato.</summary>
    public static string ProbablyReceivedText(string name, string peer) =>
        $"«{name}» non è più sul server: probabilmente {peer} l'ha già ricevuto.";

    /// <summary>Annulla arrivato tardi: il file è già pronto per il destinatario (409 <c>upload_closed</c>).</summary>
    public static string TooLateToCancelText(string name, string peer) =>
        $"«{name}» era già arrivato tutto sul server per {peer}: non si può più annullare, ora può solo rifiutarlo lui.";

    public static string CancelUnsureText(string name, string peer) =>
        $"Non sono riuscito a dire al server di annullare «{name}»: se l'invio era quasi finito, {peer} potrebbe riceverlo lo stesso.";

    public static string CorruptText(string name) => $"File arrivato rovinato: «{name}» non è stato salvato.";

    /// <summary>Il fumetto di un trasferimento fermo: di che file si tratta e perché.</summary>
    /// <param name="retrying">Ricezione che ripartirà da sola (<see cref="VpnTransferManager.RetryStoppedReceives"/>).</param>
    public static string StoppedText(VpnTransferRecord r, string message, bool retrying = false)
    {
        if (r.Kind == VpnTransferKind.Send)
            return $"«{r.Name}» non è stato inviato a {r.PeerName}: {message}";
        var text = message.Contains(r.Name, StringComparison.Ordinal) ? message : $"«{r.Name}» da {r.PeerName}: {message}";
        return retrying ? text + " " + RetryingText : text;
    }

    public const string RetryingText = "Riprovo da solo fra poco.";

    public const string OtherAppText = "lo sta ricevendo l'altra app (RdpManager): aspetto che finisca…";
}
