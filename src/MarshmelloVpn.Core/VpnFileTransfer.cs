using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>Un file in arrivo da un altro dispositivo dello stesso account, pronto sul server: si scarica da solo.</summary>
public sealed record IncomingFile(string Id, string From, string FileName, long Size, DateTimeOffset CreatedUtc);

/// <summary>
/// Scambio di file fra i PC della VPN tramite rdpm-sync (<c>/v1/vpn/files</c>, stesso token della plancia). Nessuna
/// interfaccia (codice portato da RdpManager). <paramref name="deviceName"/> è il nome di questo PC nella VPN. Le rotte a
/// pezzi (rdpm-sync 1.4.0) sono in VpnFileParts.cs.
/// </summary>
public sealed partial class VpnFileTransferClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _device;
    private readonly TimeSpan _quick, _transfer;

    public VpnFileTransferClient(string baseUrl, string deviceName, HttpMessageHandler? handler = null,
        TimeSpan? timeout = null, TimeSpan? transferTimeout = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = new Uri(SyncHttp.NormalizeUrl(baseUrl));
        _http.Timeout = Timeout.InfiniteTimeSpan; // i limiti sono per chiamata (sotto)
        _device = deviceName;
        _quick = timeout ?? TimeSpan.FromSeconds(15);
        _transfer = transferTimeout ?? TimeSpan.FromMinutes(15);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Device-Name", _device);
        return req;
    }

    /// <summary>Esegue la chiamata con un tempo massimo e traduce gli errori di rete nelle eccezioni del contratto.</summary>
    private async Task<T> CallAsync<T>(HttpRequestMessage req, TimeSpan limit, Func<HttpResponseMessage, Task<T>> read,
        CancellationToken ct, bool headersOnly = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            using var r = await _http.SendAsync(req, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                cts.Token);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            if (!r.IsSuccessStatusCode)
                throw VpnDashboardClient.Error(r.StatusCode, await r.Content.ReadAsStringAsync(cts.Token));
            return await read(r);
        }
        catch (HttpRequestException ex)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non è raggiungibile.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non risponde.", ex);
        }
    }

    /// <summary>
    /// Invia il file al PC <paramref name="to"/> (un altro PC del tuo account) in una sola richiesta: la rotta vecchia, per i
    /// testi e per i server senza l'invio a pezzi. Tempo massimo: <c>transferTimeout</c> del costruttore (per i file
    /// dell'utente infinito: lo ferma «Annulla», non la grandezza).
    /// </summary>
    /// <exception cref="SyncServerException">Rifiutato dal server (file troppo grande, PC non trovato, accesso scaduto…).</exception>
    public async Task SendAsync(string token, string to, string fileName, Stream content, CancellationToken ct = default)
    {
        var path = $"v1/vpn/files?to={Uri.EscapeDataString(to)}&name={Uri.EscapeDataString(fileName)}";
        using var req = Request(HttpMethod.Post, path, token);
        req.Content = new StreamContent(content);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (content.CanSeek)
            req.Content.Headers.ContentLength = content.Length;
        await CallAsync(req, _transfer, _ => Task.FromResult(true), ct);
    }

    public async Task<IReadOnlyList<IncomingFile>> ListIncomingAsync(string token, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Get, "v1/vpn/files", token);
        return await CallAsync(req, _quick, async r => Parse(await r.Content.ReadAsStringAsync(ct), r.StatusCode), ct);
    }

    /// <summary>
    /// Scarica il file in <paramref name="folder"/> con un nome che non ne sovrascrive altri; il server lo cancella a
    /// scaricamento finito. Restituisce il percorso salvato.
    /// </summary>
    public async Task<string> AcceptAsync(string token, IncomingFile file, string folder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, ".rdpm-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var req = Request(HttpMethod.Post, $"v1/vpn/files/{Uri.EscapeDataString(file.Id)}/accept", token);
            await CallAsync(req, _transfer, async r =>
            {
                await using var src = await r.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst, ct);
                if (dst.Length != file.Size)
                    throw new IOException("Il file è arrivato incompleto: riprova ad accettarlo.");
                return true;
            }, ct, headersOnly: true);
            return MoveToUniqueName(temp, folder, SafeLocalName(file.FileName));
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { /* file temporaneo rimasto: nome nascosto, innocuo */ }
        }
    }

    public async Task RejectAsync(string token, IncomingFile file, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, $"v1/vpn/files/{Uri.EscapeDataString(file.Id)}/reject", token);
        await CallAsync(req, _quick, _ => Task.FromResult(true), ct);
    }

    internal static string MoveToUniqueName(string temp, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int n = 0; n < 1000; n++)
        {
            var candidate = Path.Combine(folder, n == 0 ? name : $"{stem} ({n}){ext}");
            try
            {
                File.Move(temp, candidate); // senza overwrite: se esiste, lancia e si prova il nome dopo
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
            }
        }
        throw new IOException("Non trovo un nome libero nella cartella scelta.");
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Nome file sicuro da scrivere sul disco: mai percorsi, caratteri riservati o nomi riservati di Windows.</summary>
    public static string SafeLocalName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string((name ?? "").Select(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'
            || invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (s.Length > 150)
            s = s[..150];
        if (s.Length == 0 || s.All(c => c == '.' || c == '_'))
            s = "file";
        if (Reserved.Contains(Path.GetFileNameWithoutExtension(s)))
            s = "_" + s;
        return s;
    }

    private static IReadOnlyList<IncomingFile> Parse(string raw, HttpStatusCode status)
    {
        try
        {
            var list = new List<IncomingFile>();
            foreach (var f in JsonDocument.Parse(raw).RootElement.GetProperty("files").EnumerateArray())
                list.Add(new IncomingFile(
                    f.GetProperty("id").GetString() ?? "",
                    f.GetProperty("from").GetString() ?? "",
                    f.GetProperty("name").GetString() ?? "",
                    f.GetProperty("size").GetInt64(),
                    f.TryGetProperty("createdUtc", out var c) && c.ValueKind == JsonValueKind.String && c.TryGetDateTimeOffset(out var t)
                        ? t : DateTimeOffset.MinValue));
            return list;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Testi italiani dello scambio di file (uguali a quelli di RdpManager).</summary>
public static class VpnFileModel
{
    public static string FormatSize(long bytes)
    {
        var c = CultureInfo.GetCultureInfo("it-IT");
        return bytes switch
        {
            < 1024 => $"{bytes} byte",
            < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", c) + " KB",
            < 1024L * 1024 * 1024 => (bytes / 1048576.0).ToString("0.#", c) + " MB",
            _ => (bytes / 1073741824.0).ToString("0.##", c) + " GB",
        };
    }

    /// <summary>
    /// Ogni quanti secondi l'icona chiede al server se c'è qualcosa in arrivo. Fino alla 2.4.2 erano 30 (quelli dell'elenco
    /// dei PC): un testo mandato dal telefono compariva anche mezzo minuto dopo. È una richiesta piccola al server.
    /// </summary>
    public const int CheckSeconds = 5;

    public static string SentText(string to, string fileName) => $"«{fileName}» inviato a {to}.";

    /// <summary>
    /// L'unico avviso di un file ricevuto, a scaricamento finito: chi l'ha mandato e dove è stato salvato (un clic sul
    /// fumetto apre la cartella col file selezionato).
    /// </summary>
    public static string ReceivedText(IncomingFile f, string path) => $"Ricevuto «{f.FileName}» da {f.From}\nSalvato in {path}";

    public static string SendError(Exception ex) => ex switch
    {
        SyncUnreachableException => "Il server non risponde: il file non è stato inviato.",
        SyncServerException { Status: HttpStatusCode.Unauthorized } =>
            "L'accesso all'account non è più valido: rifai l'accesso con «Accedi…» nella plancia.",
        SyncServerException s => s.Message,
        FileNotFoundException or DirectoryNotFoundException => "Il file scelto non esiste più.",
        UnauthorizedAccessException or IOException => "Non riesco a leggere il file: " + ex.Message,
        _ => "Invio non riuscito: " + ex.Message,
    };

    /// <summary>Il server dice che il file non c'è più (404): annullato da chi lo manda, o già ritirato da un'altra app.</summary>
    public static bool IsGone(Exception ex) =>
        ex is SyncServerException { Code: "not_found" } or SyncServerException { Status: HttpStatusCode.NotFound };

    public static string ReceiveError(Exception ex) => ex switch
    {
        SyncUnreachableException => "Il server non risponde: il file non è stato scaricato. Riproverò al prossimo avvio.",
        _ when IsGone(ex) => "Il file non è più disponibile sul server.",
        SyncServerException s => s.Message,
        UnauthorizedAccessException or IOException => "Non riesco a salvare il file: " + ex.Message,
        _ => "Download non riuscito: " + ex.Message,
    };

    /// <summary>
    /// Cartella predefinita dei file ricevuti: «Download» dell'utente, chiesta a Windows. Vale anche quando la cartella è
    /// stata spostata su un altro disco: fino alla 2.4.2 si usava sempre «profilo\Downloads», che su quei PC non esiste, e
    /// i file finivano nella cartella del profilo. Se Windows non la dice: «profilo\Downloads» (se non esiste, il profilo).
    /// </summary>
    public static string DefaultFolder() =>
        DefaultFolder(KnownDownloads.Find(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists);

    internal static string DefaultFolder(string? known, string home, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(known))
            return known;
        var downloads = Path.Combine(home, "Downloads");
        return exists(downloads) || home.Length == 0 ? downloads : home;
    }

    /// <summary>
    /// Dove si salvano i file ricevuti: la cartella scelta dall'utente («Cartella dei file ricevuti…» nel menu dell'icona),
    /// altrimenti «Download». Una scelta che non vale più (percorso non completo, disco tolto) non blocca la ricezione: si
    /// torna a «Download».
    /// </summary>
    public static string ReceiveFolder(string? chosen) => ReceiveFolder(chosen, DefaultFolder(), Directory.Exists);

    internal static string ReceiveFolder(string? chosen, string fallback, Func<string, bool> exists)
    {
        var s = (chosen ?? "").Trim();
        if (s.Length == 0)
            return fallback;
        try
        {
            if (!Path.IsPathFullyQualified(s))
                return fallback;
            var full = Path.GetFullPath(s);
            // la cartella può mancare (la crea il salvataggio), il disco o la condivisione no
            return Path.GetPathRoot(full) is { Length: > 0 } root && exists(root) ? full : fallback;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return fallback;
        }
    }

    /// <summary>La scelta da salvare nelle impostazioni: vuota quando la cartella scelta è proprio «Download».</summary>
    public static string ReceiveChoice(string picked) => ReceiveChoice(picked, DefaultFolder());

    internal static string ReceiveChoice(string picked, string defaultFolder)
    {
        static string Norm(string p) => p.Trim().TrimEnd('\\', '/');
        return string.Equals(Norm(picked), Norm(defaultFolder), StringComparison.OrdinalIgnoreCase) ? "" : picked.Trim();
    }
}

/// <summary>La cartella «Download» dell'utente secondo Windows (FOLDERID_Downloads); null se non si riesce a chiederla.</summary>
internal static class KnownDownloads
{
    private static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");
    private const uint DontVerify = 0x4000; // KF_FLAG_DONT_VERIFY: il percorso anche se in questo momento non è raggiungibile

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    public static string? Find()
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            return SHGetKnownFolderPath(Downloads, DontVerify, IntPtr.Zero, out p) == 0 ? Marshal.PtrToStringUni(p) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (p != IntPtr.Zero)
                Marshal.FreeCoTaskMem(p);
        }
    }
}

/// <summary>
/// Controlla i file in arrivo e li fa scaricare da soli, senza domande: non c'è più l'avviso con Accetta / Rifiuta, né la
/// scelta della cartella o del nome. Ogni file nuovo va a <c>receive</c> (i «Trasferimenti», che alla fine
/// danno l'unico avviso) nella cartella che <c>folder</c> dice in quel momento (impostazioni, altrimenti «Download»).
/// Testi e comandi da un altro dispositivo vanno ai loro delegati. <c>busy</c>: file già nei trasferimenti (anche ripresi
/// dopo un riavvio), da non scaricare di nuovo. <c>receive</c> restituisce falso se il file lo sta già ricevendo l'altra
/// app sullo stesso PC (<see cref="VpnReceiveLock"/>): si salta senza dire niente e si riprova al giro dopo. Se la
/// ricezione non riesce a partire (disco, cartella) lo si dice una volta sola e si riprova al giro dopo: il file è ancora
/// sul server.
/// </summary>
public sealed class IncomingFilesCoordinator(
    Func<bool> signedIn,
    Func<CancellationToken, Task<IReadOnlyList<IncomingFile>>> load,
    Func<string> folder,
    Func<IncomingFile, string, bool> receive,
    Action<string> notify,
    Func<IncomingFile, CancellationToken, Task>? text = null,
    Func<IncomingFile, CancellationToken, Task>? command = null,
    Func<IncomingFile, bool>? busy = null)
{
    private readonly HashSet<string> _handled = [];
    private readonly HashSet<string> _told = [];
    private int _running;

    /// <summary>Un solo controllo alla volta: se il giro di prima non ha finito, questo non fa nulla.</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (!signedIn() || Interlocked.Exchange(ref _running, 1) == 1)
            return;
        try
        {
            IReadOnlyList<IncomingFile> files;
            try
            {
                files = await load(ct);
            }
            catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                           or HttpRequestException or IOException)
            {
                return; // controllo in sottofondo: un server che non risponde non deve disturbare, si riprova fra poco
            }
            foreach (var file in files)
            {
                if (ct.IsCancellationRequested || !_handled.Add(file.Id))
                    continue;
                if (command is not null && RemoteUpdate.IsControl(file))
                {
                    // «Aggiorna marshmelloVPN» da un altro dispositivo dell'account: niente domande, niente file salvato
                    try
                    {
                        await command(file, ct);
                    }
                    catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                                   or HttpRequestException or IOException or UnauthorizedAccessException)
                    {
                        _handled.Remove(file.Id); // resta sul server: si riprova al giro dopo
                    }
                    continue;
                }
                if (text is not null && VpnTextMessage.IsTextMessage(file))
                {
                    // «Invia testo» da un altro PC: si scarica e si mostra con «Copia negli appunti», senza domande
                    try
                    {
                        await text(file, ct);
                    }
                    catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                                   or HttpRequestException or IOException or UnauthorizedAccessException)
                    {
                        // 404: il testo l'ha già ritirato l'altra app (RdpManager aperto con lo stesso account). I testi non
                        // hanno il lucchetto dei file: lo prende la prima che fa accept, e per l'altra sparisce in silenzio
                        if (!VpnFileModel.IsGone(ex))
                            notify(VpnFileModel.ReceiveError(ex));
                    }
                    continue;
                }
                if (busy?.Invoke(file) == true)
                    continue; // già nei trasferimenti: lo finisce chi lo sta scaricando
                try
                {
                    if (!receive(file, folder()))
                        _handled.Remove(file.Id); // lo sta ricevendo l'altra app: al giro dopo, finito, non è più nell'elenco
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _handled.Remove(file.Id); // il file è ancora sul server: si riprova al giro dopo, da soli
                    if (_told.Add(file.Id))
                        notify(VpnFileModel.ReceiveError(ex));
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }
}
