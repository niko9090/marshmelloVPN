using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MarshmelloVpn.Tests;

/// <summary>
/// I file fra i PC nel server finto, come <c>server/rdpm-sync/VpnFiles.cs</c> di rdpm-sync 1.4.0: la rotta vecchia
/// (<c>POST /v1/vpn/files</c>, elenco, <c>accept</c>, <c>reject</c>) e quelle a pezzi (<c>/v1/vpn/files/uploads…</c>,
/// <c>/content</c> con Range, <c>/done</c>), con gli stessi codici di errore: <c>upload_not_found</c>,
/// <c>upload_closed</c> (pezzo o <c>DELETE</c> dopo <c>complete</c>), <c>parts_missing</c>, <c>invalid_part</c>,
/// <c>part_sha_missing</c>, <c>part_size</c>, <c>part_corrupt</c>, <c>server_full</c>, <c>not_found</c>. Un
/// <c>complete</c> ripetuto risponde di nuovo 201; lo stato di un caricamento pronto è <c>ready</c> con tutti i pezzi.
/// Con <see cref="PartsSupported"/> falso è un server vecchio: le rotte nuove rispondono 404 senza corpo.
/// Le manopole per le prove: pezzi trattenuti (per mettere in pausa con pezzi in viaggio), guasti 503, impronte
/// sbagliate, caricamento scaduto, complete con la connessione che cade.
/// </summary>
public sealed partial class FakeSyncServer
{
    public sealed class StoredFile
    {
        public string Id = "";
        public string Account = "";
        public string From = "";
        public string To = "";
        public string Name = "";
        public long Size;
        public long PartSize;
        /// <summary>Nato da <c>POST /v1/vpn/files/uploads</c> (un caricamento a pezzi), non dalla rotta vecchia.</summary>
        public bool IsUpload;
        public bool Ready;
        public byte[] Data = [];
        public readonly HashSet<int> Received = [];
        /// <summary>Vuoto: file arrivato prima della 1.4.0, senza impronta (niente <c>X-File-Sha256</c>).</summary>
        public string Sha256 = "";

        public int Parts => PartSize <= 0 ? 0 : (int)((Size + PartSize - 1) / PartSize);
    }

    private readonly Dictionary<string, StoredFile> _files = [];
    private readonly List<(long Offset, long Length)> _ranges = [];
    private int _putsOk, _putsInFlight, _maxPutsInFlight, _rangesOk, _active;
    private int? _holdPutsAfter, _holdRangesAfter;
    private TaskCompletionSource _gate = Completed();
    private int _heldNow;

    private static TaskCompletionSource Completed()
    {
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.SetResult();
        return t;
    }

    /// <summary>Falso: server vecchio (prima della 1.4.0), le rotte a pezzi rispondono 404 senza corpo.</summary>
    public bool PartsSupported { get; set; } = true;

    /// <summary>La grandezza dei pezzi che il server dà a chi invia (il vero: 8 MB; qui piccoli, per prove veloci).</summary>
    public long UploadPartSize { get; set; } = 64 * 1024;

    /// <summary>Spazio libero sul server (null = illimitato): un file più grande riceve 507 <c>server_full</c>.</summary>
    public long? FreeBytes { get; set; }

    /// <summary>Quante risposte di <c>/content</c> che partono da 0 mandano il primo byte rovinato.</summary>
    public int CorruptContentTimes { get; set; }

    /// <summary>Quanti <c>PUT</c> di pezzi rispondono 503 prima di quelli buoni.</summary>
    public int FailPutTimes { get; set; }

    /// <summary>Quanti <c>complete</c> riescono sul server ma perdono la risposta (connessione chiusa).</summary>
    public int AbortCompleteTimes { get; set; }

    /// <summary>Con un <c>complete</c> che perde la risposta: intanto il destinatario ritira il file (sparisce).</summary>
    public bool TakeWhenCompleteAborted { get; set; }

    /// <summary>Quanto ci mettono <c>complete</c> e <c>DELETE</c> (sul server vero: il calcolo dell'impronta di tutto il file).</summary>
    public TimeSpan CloseDelay { get; set; }

    /// <summary>Risposta di errore della creazione del caricamento (per esempio 404 <c>recipient_not_found</c>).</summary>
    public (HttpStatusCode Status, string Code, string Message)? CreateError { get; set; }

    /// <summary>Risposta di errore di <c>/content</c> finché resta impostata (per esempio 403, che non si riprova).</summary>
    public (HttpStatusCode Status, string Code, string Message)? ContentError { get; set; }

    /// <summary>Se impostato, ogni <c>done</c> aspetta questo compito prima di rispondere (e prima di togliere il file).</summary>
    public Task? DoneGate { get; set; }

    private int _doneWaiting;

    /// <summary>Quanti <c>done</c> sono arrivati e aspettano <see cref="DoneGate"/>.</summary>
    public int DoneWaiting => Volatile.Read(ref _doneWaiting);

    public IReadOnlyList<StoredFile> Files
    {
        get { lock (_lock) return _files.Values.ToList(); }
    }

    /// <summary>Le parti chieste a <c>/content</c> (posizione, lunghezza), in ordine.</summary>
    public IReadOnlyList<(long Offset, long Length)> ContentRanges
    {
        get { lock (_lock) return _ranges.ToList(); }
    }

    /// <summary>Il massimo di pezzi in caricamento nello stesso momento.</summary>
    public int MaxPutsInFlight
    {
        get { lock (_lock) return _maxPutsInFlight; }
    }

    /// <summary>Le richieste ancora in corso (finite: già nel registro).</summary>
    public int ActiveRequests => Volatile.Read(ref _active);

    /// <summary>Le richieste trattenute adesso.</summary>
    public int HeldNow
    {
        get { lock (_lock) return _heldNow; }
    }

    /// <summary>I <c>PUT</c> riusciti del pezzo <paramref name="n"/>.</summary>
    public int PutsOf(int n) => Requests.Count(r => r.Method == "PUT" && r.Path.EndsWith("/parts/" + n, StringComparison.Ordinal) && r.Status == 204);

    /// <summary>Dopo <paramref name="okParts"/> pezzi caricati, quelli dopo aspettano <see cref="Release"/> (o che chi invia li interrompa).</summary>
    public void HoldPutsAfter(int okParts)
    {
        lock (_lock)
        {
            _holdPutsAfter = okParts;
            _putsOk = 0;
            _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Come <see cref="HoldPutsAfter"/>, per le parti chieste a <c>/content</c>.</summary>
    public void HoldRangesAfter(int okRanges)
    {
        lock (_lock)
        {
            _holdRangesAfter = okRanges;
            _rangesOk = 0;
            _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Aspetta che almeno <paramref name="count"/> richieste siano trattenute insieme.</summary>
    public async Task WaitHeldAsync(int count = 1)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (true)
        {
            lock (_lock)
                if (_heldNow >= count)
                    return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Richieste trattenute: {_heldNow}, attese {count}.");
            await Task.Delay(10);
        }
    }

    /// <summary>Lascia passare le richieste trattenute e non ne trattiene più.</summary>
    public void Release()
    {
        TaskCompletionSource gate;
        lock (_lock)
        {
            _holdPutsAfter = null;
            _holdRangesAfter = null;
            gate = _gate;
        }
        gate.TrySetResult();
    }

    /// <summary>Un token valido per l'account (lo crea se non c'è), senza passare da registrazione e accesso.</summary>
    public string TokenFor(string account)
    {
        lock (_lock)
        {
            _accounts.TryAdd(account, "segreto-di-prova-0123456789");
            var token = "rdpm_" + Guid.NewGuid().ToString("N");
            _tokens[token] = account;
            return token;
        }
    }

    /// <summary>Il server scade i caricamenti non finiti (come dopo <c>RDPM_SYNC_FILE_DAYS</c> giorni): da qui 404.</summary>
    public void ExpireUploads()
    {
        lock (_lock)
            foreach (var f in _files.Values.Where(f => !f.Ready).ToList())
                _files.Remove(f.Id);
    }

    /// <summary>
    /// Il caricamento diventa pronto da solo, con i byte giusti (come se un <c>complete</c> fosse già passato): i pezzi
    /// ancora in viaggio ricevono 409 <c>upload_closed</c>.
    /// </summary>
    public void MarkReady(byte[] data)
    {
        lock (_lock)
        {
            var f = _files.Values.Single(x => x.IsUpload && !x.Ready);
            lock (f)
            {
                f.Data = data;
                for (int i = 0; i < f.Parts; i++)
                    f.Received.Add(i);
                f.Ready = true;
                f.Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            }
        }
    }

    /// <summary>Un file pronto da <paramref name="from"/> per <paramref name="to"/>, come se l'avesse caricato un altro PC.</summary>
    /// <param name="withSha">Falso: file arrivato sul server prima della 1.4.0, senza <c>X-File-Sha256</c>.</param>
    public StoredFile AddReadyFile(string account, string from, string to, string name, byte[] data, bool withSha = true)
    {
        var f = new StoredFile
        {
            Id = Guid.NewGuid().ToString("N"), Account = account, From = from, To = to, Name = name, Size = data.Length,
            Data = data, Ready = true, Sha256 = withSha ? Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() : "",
        };
        lock (_lock)
            _files[f.Id] = f;
        return f;
    }

    private void MapFiles()
    {
        // rotta vecchia
        _app.MapPost("/v1/vpn/files", LegacyUpload);
        _app.MapGet("/v1/vpn/files", ListReady);
        _app.MapPost("/v1/vpn/files/{id}/accept", Accept);
        _app.MapPost("/v1/vpn/files/{id}/reject", (HttpRequest req, string id) => Take(req, id) ? Results.NoContent() : FileNotFound());
        // a pezzi (1.4.0)
        _app.MapPost("/v1/vpn/files/uploads", CreateUpload);
        _app.MapGet("/v1/vpn/files/uploads", ListUploads);
        _app.MapGet("/v1/vpn/files/uploads/{id}", (HttpRequest req, string id) => !PartsSupported ? Unknown()
            : FindUpload(req, id) is { } f ? Results.Json(UploadView(f)) : UploadNotFound());
        _app.MapPut("/v1/vpn/files/uploads/{id}/parts/{n}", PutPart);
        _app.MapPost("/v1/vpn/files/uploads/{id}/complete", Complete);
        _app.MapDelete("/v1/vpn/files/uploads/{id}", DeleteUpload);
        _app.MapGet("/v1/vpn/files/{id}/content", Content);
        _app.MapPost("/v1/vpn/files/{id}/done", async Task<IResult> (HttpRequest req, string id) =>
        {
            if (!PartsSupported)
                return Unknown();
            if (DoneGate is { } gate)
            {
                Interlocked.Increment(ref _doneWaiting);
                await gate;
            }
            return Take(req, id) ? Results.NoContent() : FileNotFound();
        });
    }

    /// <summary>Una rotta che un server vecchio non ha: 404 senza corpo JSON.</summary>
    private static IResult Unknown() => Results.StatusCode(404);

    private static IResult FileNotFound() => Error(HttpStatusCode.NotFound, "not_found", "Nessun file in arrivo con questo identificativo.");

    private static IResult UploadNotFound() => Error(HttpStatusCode.NotFound, "upload_not_found",
        "Nessun caricamento con questo identificativo da questo PC: forse è scaduto o è stato annullato. Ricomincia da capo.");

    private static IResult UploadClosed() => Error(HttpStatusCode.Conflict, "upload_closed",
        "Il caricamento è già finito: il file è pronto per il destinatario.");

    private static IResult PartSize(long expected) =>
        Error(HttpStatusCode.BadRequest, "part_size", $"Lunghezza del pezzo sbagliata: dev'essere di {expected} byte.");

    private (string Account, string Device)? Who(HttpRequest req)
    {
        string? account;
        lock (_lock)
            account = _tokens.GetValueOrDefault(Bearer(req) ?? "");
        return account is null ? null : (account, req.Headers["X-Device-Name"].ToString());
    }

    /// <summary>Un caricamento di questo PC, in corso o già pronto (come <c>FindUpload</c> del server).</summary>
    private StoredFile? FindUpload(HttpRequest req, string id)
    {
        if (Who(req) is not { } who)
            return null;
        lock (_lock)
            return _files.TryGetValue(id, out var f) && f.IsUpload && f.Account == who.Account && f.From == who.Device ? f : null;
    }

    /// <summary>Un file pronto per questo PC.</summary>
    private StoredFile? FindReady(HttpRequest req, string id)
    {
        if (Who(req) is not { } who)
            return null;
        lock (_lock)
            return _files.TryGetValue(id, out var f) && f.Ready && f.Account == who.Account && f.To == who.Device ? f : null;
    }

    private bool Take(HttpRequest req, string id)
    {
        if (FindReady(req, id) is not { } f)
            return false;
        lock (_lock)
            _files.Remove(f.Id);
        return true;
    }

    /// <summary>Come <c>FormatBytes</c> del server: «12,3 GB», «512,0 MB», «3,5 KB», «100 byte».</summary>
    private static string FormatBytes(long bytes)
    {
        static string One(double v, string unit) => v.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " " + unit;
        return bytes switch
        {
            >= 1L << 30 => One(bytes / (double)(1L << 30), "GB"),
            >= 1L << 20 => One(bytes / (double)(1L << 20), "MB"),
            >= 1L << 10 => One(bytes / (double)(1L << 10), "KB"),
            _ => bytes + " byte",
        };
    }

    /// <summary>Spazio: si tolgono anche i byte che i caricamenti non finiti devono ancora scrivere.</summary>
    private IResult? SpaceError(long size)
    {
        if (FreeBytes is not { } free)
            return null;
        long pending;
        lock (_lock)
            pending = _files.Values.Where(f => !f.Ready).Sum(f => f.Size - f.Received.Sum(n => Math.Min(f.PartSize, f.Size - n * f.PartSize)));
        var usable = free - pending;
        return size <= usable ? null : Error(HttpStatusCode.InsufficientStorage, "server_full",
            $"Sul server ci sono {FormatBytes(Math.Max(0, usable))} liberi: il file ne occupa {FormatBytes(size)}.");
    }

    private static object View(StoredFile f) => new { id = f.Id, from = f.From, to = f.To, name = f.Name, size = f.Size, createdUtc = "2026-12-14T08:00:00Z" };

    private static object UploadView(StoredFile f)
    {
        lock (f)
            return new
            {
                id = f.Id, to = f.To, name = f.Name, size = f.Size, partSize = f.PartSize, parts = (long)f.Parts,
                state = f.Ready ? "ready" : "uploading", createdUtc = "2026-12-14T08:00:00Z",
                received = (f.Ready ? Enumerable.Range(0, f.Parts) : f.Received.Order()).Select(n => (long)n).ToList(),
            };
    }

    private async Task<IResult> LegacyUpload(HttpRequest req)
    {
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        using var ms = new MemoryStream();
        await req.Body.CopyToAsync(ms);
        if (SpaceError(ms.Length) is { } full)
            return full;
        if (ms.Length == 0)
            return Error(HttpStatusCode.BadRequest, "empty_file", "Il file è vuoto.");
        var f = AddReadyFile(who.Account, who.Device, req.Query["to"].ToString(), req.Query["name"].ToString(), ms.ToArray());
        return Results.Json(View(f), statusCode: 201);
    }

    private IResult ListReady(HttpRequest req)
    {
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        lock (_lock)
            return Results.Json(new { files = _files.Values.Where(f => f.Ready && f.Account == who.Account && f.To == who.Device).Select(View).ToList() });
    }

    private IResult Accept(HttpRequest req, string id)
    {
        if (FindReady(req, id) is not { } f)
            return FileNotFound();
        lock (_lock)
            _files.Remove(f.Id);
        return Results.Bytes(f.Data, "application/octet-stream");
    }

    private async Task<IResult> CreateUpload(HttpRequest req)
    {
        if (!PartsSupported)
            return Unknown();
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        if (CreateError is { } e)
            return Error(e.Status, e.Code, e.Message);
        var body = await Body(req);
        var name = Str(body, "name");
        var to = Str(body, "to");
        if (name.Length == 0)
            return Error(HttpStatusCode.BadRequest, "invalid_file_name", "Nome del file non valido (niente percorsi o caratteri speciali).");
        long size = body.TryGetProperty("size", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Number ? s.GetInt64() : -1;
        if (size < 0)
            return Error(HttpStatusCode.BadRequest, "invalid_size", "Serve la grandezza del file in byte (size, da 0 in su).");
        if (to.Length == 0)
            return Error(HttpStatusCode.NotFound, "recipient_not_found", "Il PC destinatario non è nel tuo account.");
        if (to == who.Device)
            return Error(HttpStatusCode.BadRequest, "same_device", "Scegli un altro PC: il file non si invia a se stessi.");
        if (SpaceError(size) is { } full)
            return full;
        var f = new StoredFile
        {
            Id = Guid.NewGuid().ToString("N"), Account = who.Account, From = who.Device, To = to, Name = name, Size = size,
            PartSize = UploadPartSize, IsUpload = true, Data = new byte[size],
        };
        lock (_lock)
            _files[f.Id] = f;
        return Results.Json(new { id = f.Id, partSize = f.PartSize, parts = (long)f.Parts }, statusCode: 201);
    }

    private IResult ListUploads(HttpRequest req)
    {
        if (!PartsSupported)
            return Unknown();
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        lock (_lock)
            return Results.Json(new { uploads = _files.Values.Where(f => f.IsUpload && f.Account == who.Account && f.From == who.Device).Select(UploadView).ToList() });
    }

    private async Task<IResult> PutPart(HttpContext ctx, string id, string n)
    {
        var req = ctx.Request;
        if (!PartsSupported)
            return Unknown();
        if (FindUpload(req, id) is not { } f)
            return UploadNotFound();
        if (f.Ready)
            return UploadClosed();
        if (!int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) || idx >= f.Parts)
            return Error(HttpStatusCode.BadRequest, "invalid_part", $"Numero del pezzo non valido: vanno da 0 a {f.Parts - 1}.");
        var header = req.Headers["X-Part-Sha256"].ToString();
        if (header.Length != 64 || !header.All(Uri.IsHexDigit))
            return Error(HttpStatusCode.BadRequest, "part_sha_missing", "Serve l'intestazione X-Part-Sha256 con lo SHA-256 del pezzo in esadecimale.");
        long length = Math.Min(f.PartSize, f.Size - idx * f.PartSize);
        if (req.ContentLength is { } declared && declared != length)
            return PartSize(length);

        using var ms = new MemoryStream();
        Task wait;
        bool held;
        lock (_lock)
        {
            _putsInFlight++;
            _maxPutsInFlight = Math.Max(_maxPutsInFlight, _putsInFlight);
            held = _holdPutsAfter is { } h && _putsOk >= h;
            if (held)
                _heldNow++;
            wait = held ? _gate.Task : Task.CompletedTask;
        }
        try
        {
            await req.Body.CopyToAsync(ms, ctx.RequestAborted);
            await wait.WaitAsync(ctx.RequestAborted); // trattenuto: chi invia può interromperlo (pausa)
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or BadHttpRequestException)
        {
            return Results.StatusCode(499); // interrotto da chi invia: il pezzo non conta
        }
        finally
        {
            lock (_lock)
            {
                _putsInFlight--;
                if (held)
                    _heldNow = Math.Max(0, _heldNow - 1);
            }
        }
        lock (_lock)
        {
            if (FailPutTimes > 0)
            {
                FailPutTimes--;
                return Error(HttpStatusCode.ServiceUnavailable, "unavailable", "Il server è occupato.");
            }
        }
        if (ms.Length != length)
            return PartSize(length);
        var data = ms.ToArray();
        if (!string.Equals(header, Convert.ToHexString(SHA256.HashData(data)), StringComparison.OrdinalIgnoreCase))
            return Error(HttpStatusCode.UnprocessableEntity, "part_corrupt", "Il pezzo è arrivato rovinato (lo SHA-256 non corrisponde): rimandalo.");
        // mentre arrivava il corpo il caricamento può essere stato completato, annullato o scaduto
        if (FindUpload(req, id) is not { } now)
            return UploadNotFound();
        lock (now)
        {
            if (now.Ready)
                return UploadClosed();
            data.CopyTo(now.Data, idx * now.PartSize);
            now.Received.Add(idx);
        }
        lock (_lock)
            _putsOk++;
        return Results.NoContent();
    }

    private async Task<IResult> Complete(HttpContext ctx, string id)
    {
        if (!PartsSupported)
            return Unknown();
        await Task.Delay(CloseDelay);
        if (FindUpload(ctx.Request, id) is not { } f)
            return UploadNotFound();
        lock (f)
        {
            if (f.Ready)
                return Results.Json(View(f), statusCode: 201); // già completato: stessa risposta (la prima si era persa)
            var missing = Enumerable.Range(0, f.Parts).Where(n => !f.Received.Contains(n)).Select(n => (long)n).ToList();
            if (missing.Count > 0)
                return Results.Json(new { error = "parts_missing", message = $"Mancano {missing.Count} pezzi: mandali e riprova.", missing }, statusCode: 409);
            f.Ready = true;
            f.Sha256 = Convert.ToHexString(SHA256.HashData(f.Data)).ToLowerInvariant();
        }
        lock (_lock)
        {
            if (AbortCompleteTimes > 0)
            {
                AbortCompleteTimes--;
                if (TakeWhenCompleteAborted)
                    _files.Remove(f.Id); // intanto il destinatario l'ha ritirato
                ctx.Abort(); // il server ha finito, ma la risposta non arriva a chi invia
                return Results.Empty;
            }
        }
        return Results.Json(View(f), statusCode: 201);
    }

    private async Task<IResult> DeleteUpload(HttpRequest req, string id)
    {
        if (!PartsSupported)
            return Unknown();
        await Task.Delay(CloseDelay);
        if (FindUpload(req, id) is not { } f)
            return UploadNotFound();
        if (f.Ready)
            return Error(HttpStatusCode.Conflict, "upload_closed", "Il file è già pronto per il destinatario: ora lo può solo rifiutare lui.");
        lock (_lock)
            _files.Remove(f.Id);
        return Results.NoContent();
    }

    private async Task Content(HttpContext ctx, string id)
    {
        if (!PartsSupported)
        {
            ctx.Response.StatusCode = 404; // rotta sconosciuta a un server vecchio: senza corpo
            return;
        }
        if (FindReady(ctx.Request, id) is not { } f)
        {
            await FileNotFound().ExecuteAsync(ctx);
            return;
        }
        if (ContentError is { } error)
        {
            await Error(error.Status, error.Code, error.Message).ExecuteAsync(ctx);
            return;
        }
        long from = 0, to = f.Size - 1;
        bool partial = false;
        var range = ctx.Request.Headers.Range.ToString();
        if (range.StartsWith("bytes=", StringComparison.Ordinal) && range[6..].Split('-') is [var a, var b]
            && long.TryParse(a, out from) && long.TryParse(b, out to))
            partial = true;
        if (partial && (from < 0 || to < from || from >= f.Size))
        {
            ctx.Response.StatusCode = 416;
            ctx.Response.Headers.ContentRange = $"bytes */{f.Size}";
            return;
        }
        to = Math.Min(to, f.Size - 1);
        Task wait;
        bool corrupt, held;
        lock (_lock)
        {
            _ranges.Add((from, partial ? to - from + 1 : f.Size));
            held = _holdRangesAfter is { } h && _rangesOk >= h;
            if (held)
                _heldNow++;
            wait = held ? _gate.Task : Task.CompletedTask;
            corrupt = from == 0 && CorruptContentTimes > 0 && f.Size > 0;
            if (corrupt)
                CorruptContentTimes--;
        }
        try
        {
            await wait.WaitAsync(ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (held)
                lock (_lock)
                    _heldNow = Math.Max(0, _heldNow - 1);
        }
        var bytes = f.Size == 0 ? [] : f.Data.AsSpan((int)from, (int)(to - from + 1)).ToArray();
        if (corrupt)
            bytes[0] ^= 0xFF;
        ctx.Response.Headers["X-File-Name"] = Uri.EscapeDataString(f.Name);
        if (f.Sha256.Length > 0)
            ctx.Response.Headers["X-File-Sha256"] = f.Sha256;
        ctx.Response.ContentType = "application/octet-stream";
        if (partial)
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{f.Size}";
        }
        ctx.Response.ContentLength = bytes.Length;
        try
        {
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        lock (_lock)
            _rangesOk++;
    }
}
