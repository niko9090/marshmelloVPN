using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MarshmelloVpn.Tests;

/// <summary>
/// I file fra i PC nel server finto: la rotta vecchia (<c>POST /v1/vpn/files</c>, elenco, <c>accept</c>, <c>reject</c>) e
/// quelle a pezzi di rdpm-sync 1.4.0 (<c>/v1/vpn/files/uploads…</c>, <c>/content</c> con Range, <c>/done</c>), con le
/// manopole per le prove: server vecchio, spazio finito, pezzi trattenuti (per mettere in pausa con pezzi in viaggio),
/// guasti 503, impronte sbagliate, caricamento scaduto.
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
        public bool Ready;
        public byte[] Data = [];
        public readonly HashSet<int> Received = [];
        public string Sha256 = "";

        public int Parts => PartSize <= 0 ? 0 : (int)((Size + PartSize - 1) / PartSize);
    }

    private readonly Dictionary<string, StoredFile> _files = [];
    private readonly List<(long Offset, long Length)> _ranges = [];
    private int _putsOk, _putsInFlight, _maxPutsInFlight, _rangesOk;
    private int? _holdPutsAfter, _holdRangesAfter;
    private TaskCompletionSource _gate = Completed();
    private TaskCompletionSource<int> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _heldNow;

    private static TaskCompletionSource Completed()
    {
        var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.SetResult();
        return t;
    }

    /// <summary>Falso: server vecchio (prima della 1.4.0), le rotte a pezzi rispondono 404.</summary>
    public bool PartsSupported { get; set; } = true;

    /// <summary>La grandezza dei pezzi che il server dà a chi invia (il vero: 8 MB; qui piccoli, per prove veloci).</summary>
    public long UploadPartSize { get; set; } = 64 * 1024;

    /// <summary>Spazio libero sul server (null = illimitato): un file più grande riceve 507 <c>server_full</c>.</summary>
    public long? FreeBytes { get; set; }

    /// <summary>Quante risposte di <c>/content</c> che partono da 0 mandano il primo byte rovinato.</summary>
    public int CorruptContentTimes { get; set; }

    /// <summary>Quanti <c>PUT</c> di pezzi rispondono 503 prima di quelli buoni.</summary>
    public int FailPutTimes { get; set; }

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

    /// <summary>I <c>PUT</c> riusciti del pezzo <paramref name="n"/>.</summary>
    public int PutsOf(int n) => Requests.Count(r => r.Method == "PUT" && r.Path.EndsWith("/parts/" + n, StringComparison.Ordinal) && r.Status == 204);

    /// <summary>Dopo <paramref name="okParts"/> pezzi caricati, quelli dopo aspettano <see cref="Release"/> (o che chi invia li interrompa).</summary>
    public void HoldPutsAfter(int okParts)
    {
        lock (_lock)
        {
            _holdPutsAfter = okParts;
            _putsOk = 0;
            NewGate();
        }
    }

    /// <summary>Come <see cref="HoldPutsAfter"/>, per le parti chieste a <c>/content</c>.</summary>
    public void HoldRangesAfter(int okRanges)
    {
        lock (_lock)
        {
            _holdRangesAfter = okRanges;
            _rangesOk = 0;
            NewGate();
        }
    }

    private void NewGate()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _heldNow = 0;
    }

    private int _active;

    /// <summary>Le richieste ancora in corso (finite: già nel registro).</summary>
    public int ActiveRequests => Volatile.Read(ref _active);

    /// <summary>Le richieste trattenute adesso.</summary>
    public int HeldNow
    {
        get { lock (_lock) return _heldNow; }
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

    /// <summary>Il server scade il caricamento (come dopo <c>RDPM_SYNC_FILE_DAYS</c> giorni): da qui 404.</summary>
    public void ExpireUploads()
    {
        lock (_lock)
            foreach (var f in _files.Values.Where(f => !f.Ready).ToList())
                _files.Remove(f.Id);
    }

    /// <summary>Un file pronto da <paramref name="from"/> per <paramref name="to"/>, come se l'avesse caricato un altro PC.</summary>
    public StoredFile AddReadyFile(string account, string from, string to, string name, byte[] data)
    {
        var f = new StoredFile
        {
            Id = Guid.NewGuid().ToString("N")[..12], Account = account, From = from, To = to, Name = name, Size = data.Length,
            Data = data, Ready = true, Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(),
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
        _app.MapPost("/v1/vpn/files/{id}/reject", (HttpRequest req, string id) => Take(req, id, ready: true) is { } f ? Removed(f) : NotFound());
        // a pezzi (1.4.0)
        _app.MapPost("/v1/vpn/files/uploads", CreateUpload);
        _app.MapGet("/v1/vpn/files/uploads", ListUploads);
        _app.MapGet("/v1/vpn/files/uploads/{id}", (HttpRequest req, string id) => !PartsSupported ? NotFound()
            : Find(req, id, ready: false) is { } f ? Results.Json(Status(f)) : NotFound());
        _app.MapPut("/v1/vpn/files/uploads/{id}/parts/{n}", PutPart);
        _app.MapPost("/v1/vpn/files/uploads/{id}/complete", Complete);
        _app.MapDelete("/v1/vpn/files/uploads/{id}", (HttpRequest req, string id) => !PartsSupported ? NotFound()
            : Take(req, id, ready: false) is { } f ? Removed(f) : NotFound());
        _app.MapGet("/v1/vpn/files/{id}/content", Content);
        _app.MapPost("/v1/vpn/files/{id}/done", (HttpRequest req, string id) => !PartsSupported ? NotFound()
            : Take(req, id, ready: true) is { } f ? Removed(f) : NotFound());
    }

    private static IResult NotFound() => Results.StatusCode(404); // come una rotta che non c'è: senza corpo

    private static IResult Removed(StoredFile _) => Results.NoContent();

    private (string Account, string Device)? Who(HttpRequest req)
    {
        string? account;
        lock (_lock)
            account = _tokens.GetValueOrDefault(Bearer(req) ?? "");
        return account is null ? null : (account, req.Headers["X-Device-Name"].ToString());
    }

    /// <summary>Il file <paramref name="id"/> dell'account: pronto (per chi riceve) o in caricamento (per chi invia).</summary>
    private StoredFile? Find(HttpRequest req, string id, bool ready)
    {
        if (Who(req) is not { } who)
            return null;
        lock (_lock)
            return _files.TryGetValue(id, out var f) && f.Account == who.Account && f.Ready == ready
                   && (ready ? f.To == who.Device : f.From == who.Device) ? f : null;
    }

    private StoredFile? Take(HttpRequest req, string id, bool ready)
    {
        var f = Find(req, id, ready);
        if (f is not null)
            lock (_lock)
                _files.Remove(f.Id);
        return f;
    }

    private IResult? SpaceError(long size)
    {
        if (FreeBytes is not { } free || size <= free)
            return null;
        var c = CultureInfo.GetCultureInfo("it-IT");
        return Error(HttpStatusCode.InsufficientStorage, "server_full",
            $"Sul server ci sono {(free / 1e9).ToString("0.0", c)} GB liberi: il file ne occupa {(size / 1e9).ToString("0.0", c)}.");
    }

    private async Task<IResult> LegacyUpload(HttpRequest req)
    {
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        using var ms = new MemoryStream();
        await req.Body.CopyToAsync(ms);
        if (SpaceError(ms.Length) is { } full)
            return full;
        var f = AddReadyFile(who.Account, who.Device, req.Query["to"].ToString(), req.Query["name"].ToString(), ms.ToArray());
        return Results.Json(new { id = f.Id, to = f.To, name = f.Name, size = f.Size }, statusCode: 201);
    }

    private IResult ListReady(HttpRequest req)
    {
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        lock (_lock)
        {
            var files = _files.Values.Where(f => f.Ready && f.Account == who.Account && f.To == who.Device)
                .Select(f => new { id = f.Id, from = f.From, name = f.Name, size = f.Size, createdUtc = "2026-12-14T08:00:00Z" }).ToList();
            return Results.Json(new { files });
        }
    }

    private IResult Accept(HttpRequest req, string id)
        => Take(req, id, ready: true) is { } f ? Results.Bytes(f.Data, "application/octet-stream") : NotFound();

    private async Task<IResult> CreateUpload(HttpRequest req)
    {
        if (!PartsSupported)
            return NotFound();
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        var body = await Body(req);
        long size = body.TryGetProperty("size", out var s) ? s.GetInt64() : -1;
        if (size < 0 || Str(body, "name").Length == 0 || Str(body, "to").Length == 0)
            return Error(HttpStatusCode.BadRequest, "invalid_request", "Richiesta non valida.");
        if (SpaceError(size) is { } full)
            return full;
        var f = new StoredFile
        {
            Id = Guid.NewGuid().ToString("N")[..12], Account = who.Account, From = who.Device, To = Str(body, "to"),
            Name = Str(body, "name"), Size = size, PartSize = UploadPartSize, Data = new byte[size],
        };
        lock (_lock)
            _files[f.Id] = f;
        return Results.Json(new { id = f.Id, partSize = f.PartSize, parts = f.Parts }, statusCode: 201);
    }

    private static object Status(StoredFile f)
    {
        lock (f)
            return new { id = f.Id, to = f.To, name = f.Name, size = f.Size, partSize = f.PartSize, received = f.Received.Order().ToList() };
    }

    private IResult ListUploads(HttpRequest req)
    {
        if (!PartsSupported)
            return NotFound();
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        lock (_lock)
            return Results.Json(new { uploads = _files.Values.Where(f => !f.Ready && f.Account == who.Account && f.From == who.Device).Select(Status).ToList() });
    }

    private async Task<IResult> PutPart(HttpContext ctx, string id, int n)
    {
        var req = ctx.Request;
        if (!PartsSupported)
            return NotFound();
        if (Find(req, id, ready: false) is not { } f)
            return NotFound();
        if (n < 0 || n >= f.Parts)
            return Error(HttpStatusCode.BadRequest, "part_index", "Pezzo che non esiste.");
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
        long expected = Math.Min(f.PartSize, f.Size - n * f.PartSize);
        if (ms.Length != expected)
            return Error(HttpStatusCode.BadRequest, "part_size", "Lunghezza del pezzo sbagliata.");
        var data = ms.ToArray();
        if (!string.Equals(req.Headers["X-Part-Sha256"].ToString(), Convert.ToHexString(SHA256.HashData(data)), StringComparison.OrdinalIgnoreCase))
            return Error(HttpStatusCode.UnprocessableEntity, "part_corrupt", "Il pezzo è arrivato rovinato.");
        lock (f)
        {
            data.CopyTo(f.Data, n * f.PartSize);
            f.Received.Add(n);
        }
        lock (_lock)
            _putsOk++;
        return Results.NoContent();
    }

    private IResult Complete(HttpRequest req, string id)
    {
        if (!PartsSupported)
            return NotFound();
        if (Find(req, id, ready: false) is not { } f)
            return NotFound();
        lock (f)
        {
            var missing = Enumerable.Range(0, f.Parts).Where(n => !f.Received.Contains(n)).ToList();
            if (missing.Count > 0)
                return Results.Json(new { error = "parts_missing", message = "Mancano dei pezzi.", missing }, statusCode: 409);
            f.Ready = true;
            f.Sha256 = Convert.ToHexString(SHA256.HashData(f.Data)).ToLowerInvariant();
        }
        return Results.Json(new { id = f.Id, to = f.To, name = f.Name, size = f.Size }, statusCode: 201);
    }

    private async Task Content(HttpContext ctx, string id)
    {
        if (!PartsSupported || Find(ctx.Request, id, ready: true) is not { } f)
        {
            ctx.Response.StatusCode = 404;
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
