using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>Un caricamento a pezzi appena creato sul server: il suo id, la grandezza di un pezzo e quanti sono.</summary>
public sealed record VpnUpload(string Id, long PartSize, int Parts);

/// <summary>
/// Un caricamento a pezzi come lo vede il server: i pezzi che ha già (<see cref="Received"/>) e lo stato
/// (<c>uploading</c>, o <c>ready</c> se è già completo: allora <see cref="Received"/> li elenca tutti).
/// </summary>
public sealed record VpnUploadStatus(string Id, string To, string Name, long Size, long PartSize, IReadOnlyList<int> Received,
    string State = "uploading")
{
    public bool Ready => State == "ready";
}

/// <summary>La risposta a una richiesta di una parte del file pronto: da dove parte, quanto è lungo tutto il file e la sua impronta.</summary>
public sealed record VpnFileRange(long Offset, long Written, long Total, string Sha256);

/// <summary>Il server non conosce le rotte a pezzi (rdpm-sync più vecchio della 1.4.0): si usa la rotta vecchia.</summary>
public sealed class VpnPartsUnsupportedException(string message) : Exception(message);

/// <summary>
/// Le rotte a pezzi di rdpm-sync 1.4.0 (docs/contratto-marshmellovpn.md, «File a pezzi»): invio con
/// <c>/v1/vpn/files/uploads</c>, ricezione con <c>/v1/vpn/files/{id}/content</c> (Range) e <c>/done</c>.
/// </summary>
public sealed partial class VpnFileTransferClient
{
    /// <summary>Tempo massimo per un pezzo (8 MB): anche con 1 Mbit/s ne bastano un paio di minuti; poi si riprova.</summary>
    public static readonly TimeSpan PartTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Tempo massimo di <c>complete</c> e <c>DELETE</c>: sul server aspettano il calcolo dell'impronta di tutto il file, che
    /// per decine di GB dura minuti. Se scade si richiama: un <c>complete</c> ripetuto aspetta il primo e risponde 201.
    /// </summary>
    public static readonly TimeSpan CloseTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Il server non conosce la rotta: 404 senza corpo JSON (codice generico) o 405. Un 404 col suo codice
    /// (<c>recipient_not_found</c>, <c>not_found</c>…) viene da un server nuovo e va detto all'utente.
    /// </summary>
    public static bool UnknownRoute(SyncServerException ex) =>
        ex.Status == HttpStatusCode.MethodNotAllowed || (ex.Status == HttpStatusCode.NotFound && ex.Code == "error");

    private static string Esc(string s) => Uri.EscapeDataString(s);

    /// <summary>L'impronta SHA-256 in esadecimale minuscolo, come la vogliono <c>X-Part-Sha256</c> e <c>X-File-Sha256</c>.</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>
    /// Crea il caricamento (<c>POST /v1/vpn/files/uploads</c>). Il server controlla destinatario, nome, file in attesa e
    /// spazio libero (507 <c>server_full</c> col messaggio da mostrare).
    /// </summary>
    /// <exception cref="VpnPartsUnsupportedException">404 senza corpo JSON o 405: server vecchio, si usa <see cref="SendAsync"/>.</exception>
    public async Task<VpnUpload> CreateUploadAsync(string token, string to, string name, long size, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, "v1/vpn/files/uploads", token);
        req.Content = JsonContent.Create(new { to, name, size });
        try
        {
            return await CallAsync(req, _quick, async r =>
            {
                var raw = await r.Content.ReadAsStringAsync(ct);
                try
                {
                    var root = JsonDocument.Parse(raw).RootElement;
                    var id = root.GetProperty("id").GetString();
                    long partSize = root.GetProperty("partSize").GetInt64();
                    int parts = checked((int)root.GetProperty("parts").GetInt64());
                    if (string.IsNullOrEmpty(id) || partSize <= 0 || parts < 0 || (long)parts * partSize < size || (parts > 0 && (long)(parts - 1) * partSize >= size))
                        throw new FormatException();
                    return new VpnUpload(id, partSize, parts);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
                                               or OverflowException)
                {
                    throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida.");
                }
            }, ct);
        }
        catch (SyncServerException ex) when (UnknownRoute(ex))
        {
            throw new VpnPartsUnsupportedException("Il server non conosce l'invio a pezzi: uso la rotta vecchia.");
        }
    }

    /// <summary>Manda il pezzo <paramref name="index"/> con la sua impronta (<c>PUT …/parts/{n}</c>, risposta 204).</summary>
    public async Task PutPartAsync(string token, string uploadId, int index, ReadOnlyMemory<byte> data, string sha256Hex,
        CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Put, $"v1/vpn/files/uploads/{Esc(uploadId)}/parts/{index}", token);
        req.Content = new ReadOnlyMemoryContent(data);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Headers.Add("X-Part-Sha256", sha256Hex);
        await CallAsync(req, PartTimeout, _ => Task.FromResult(true), ct);
    }

    /// <summary>Che cosa ha il server di questo caricamento (<c>GET /v1/vpn/files/uploads/{id}</c>), per riprendere.</summary>
    public async Task<VpnUploadStatus> GetUploadAsync(string token, string uploadId, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Get, $"v1/vpn/files/uploads/{Esc(uploadId)}", token);
        return await CallAsync(req, _quick, async r => ParseStatus(await r.Content.ReadAsStringAsync(ct), r.StatusCode), ct);
    }

    /// <summary>I caricamenti non finiti di questo PC (<c>GET /v1/vpn/files/uploads</c>).</summary>
    public async Task<IReadOnlyList<VpnUploadStatus>> ListUploadsAsync(string token, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Get, "v1/vpn/files/uploads", token);
        return await CallAsync(req, _quick, async r =>
        {
            var raw = await r.Content.ReadAsStringAsync(ct);
            try
            {
                var root = JsonDocument.Parse(raw).RootElement;
                var list = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("uploads");
                return (IReadOnlyList<VpnUploadStatus>)list.EnumerateArray().Select(u => ParseStatus(u.GetRawText(), r.StatusCode)).ToList();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida.");
            }
        }, ct);
    }

    /// <summary>
    /// Tutti i pezzi ci sono: il file diventa pronto per il destinatario (201, anche ripetuto). 409 <c>parts_missing</c> se
    /// ne manca qualcuno; 404 <c>upload_not_found</c> se il caricamento non c'è più. Tempo lungo: <see cref="CloseTimeout"/>.
    /// </summary>
    public async Task CompleteUploadAsync(string token, string uploadId, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, $"v1/vpn/files/uploads/{Esc(uploadId)}/complete", token);
        await CallAsync(req, CloseTimeout, _ => Task.FromResult(true), ct);
    }

    /// <summary>
    /// Chi invia annulla: il server cancella il file parziale e la riga (204). 409 <c>upload_closed</c>: il file è già
    /// pronto per il destinatario e non si annulla più. Tempo lungo (<see cref="CloseTimeout"/>): se c'è un
    /// <c>complete</c> in corso il server aspetta che finisca.
    /// </summary>
    public async Task DeleteUploadAsync(string token, string uploadId, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Delete, $"v1/vpn/files/uploads/{Esc(uploadId)}", token);
        await CallAsync(req, CloseTimeout, _ => Task.FromResult(true), ct);
    }

    /// <summary>
    /// Scarica <paramref name="length"/> byte del file pronto da <paramref name="offset"/> (<c>Range</c>, risposta 206) e li
    /// passa a <paramref name="write"/> (posizione nel file, flusso): niente in memoria oltre il buffer di chi scrive. Con
    /// <paramref name="length"/> 0 (file vuoto) nessun Range. Un server che ignora il Range risponde 200 con tutto il file
    /// dall'inizio: si scrive tutto da 0.
    /// </summary>
    public async Task<VpnFileRange> GetRangeAsync(string token, string fileId, long offset, long length,
        Func<long, Stream, CancellationToken, Task<long>> write, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Get, $"v1/vpn/files/{Esc(fileId)}/content", token);
        if (length > 0)
            req.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        // il tempo massimo vale anche per la lettura del corpo (una connessione che si ferma a metà non resta appesa)
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PartTimeout);
        try
        {
            return await CallAsync(req, PartTimeout, async r =>
            {
                long start = 0;
                long? total = r.Content.Headers.ContentLength;
                if (r.StatusCode == HttpStatusCode.PartialContent && r.Content.Headers.ContentRange is { } range)
                {
                    start = range.From ?? 0;
                    total = range.Length;
                }
                var sha = r.Headers.TryGetValues("X-File-Sha256", out var values) ? values.FirstOrDefault() ?? "" : "";
                await using var body = await r.Content.ReadAsStreamAsync(limit.Token);
                long written = await write(start, body, limit.Token);
                return new VpnFileRange(start, written, total ?? written, sha.Trim().ToLowerInvariant());
            }, limit.Token, headersOnly: true);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non risponde.", ex);
        }
        catch (HttpIOException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il collegamento col server si è interrotto.", ex); // connessione chiusa a metà del corpo
        }
    }

    /// <summary>Chi riceve conferma di avere tutto il file: il server lo cancella (<c>POST /v1/vpn/files/{id}/done</c>).</summary>
    public async Task DoneAsync(string token, string fileId, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, $"v1/vpn/files/{Esc(fileId)}/done", token);
        await CallAsync(req, _quick, _ => Task.FromResult(true), ct);
    }

    private static VpnUploadStatus ParseStatus(string raw, HttpStatusCode status)
    {
        try
        {
            var u = JsonDocument.Parse(raw).RootElement;
            var received = u.TryGetProperty("received", out var rec) && rec.ValueKind == JsonValueKind.Array
                ? rec.EnumerateArray().Select(e => checked((int)e.GetInt64())).ToList()
                : [];
            return new VpnUploadStatus(
                u.GetProperty("id").GetString() ?? "",
                u.TryGetProperty("to", out var to) ? to.GetString() ?? "" : "",
                u.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                u.TryGetProperty("size", out var size) ? size.GetInt64() : 0,
                u.GetProperty("partSize").GetInt64(),
                received,
                u.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String ? state.GetString() ?? "uploading" : "uploading");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
                                       or OverflowException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }
}
