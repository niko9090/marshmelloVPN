using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>Da dove viene l'indirizzo del server (per la riga del registro).</summary>
public enum VpnAddressSource
{
    /// <summary>Il DNS della rete vera del PC.</summary>
    Rete,

    /// <summary>Il DNS-over-HTTPS (1.1.1.1 e 8.8.8.8), quando la rete non risolve.</summary>
    DnsOverHttps,

    /// <summary>L'ultimo indirizzo buono salvato per quel nome, quando non risolve niente.</summary>
    IpSalvato,
}

/// <summary>L'IPv4 trovato per il nome del server e da dove viene.</summary>
public sealed record VpnServerIp(IPAddress Address, VpnAddressSource Source)
{
    /// <summary>La fonte come si scrive nel registro: «rete», «DNS-over-HTTPS» o «IP salvato».</summary>
    public string SourceText => Source switch
    {
        VpnAddressSource.DnsOverHttps => "DNS-over-HTTPS",
        VpnAddressSource.IpSalvato => "IP salvato",
        _ => "rete",
    };
}

/// <summary>Trova l'IPv4 del nome del server (dietro un'interfaccia: il servizio si prova con un finto).</summary>
public interface IVpnServerResolver
{
    /// <summary>
    /// L'IPv4 del nome <paramref name="host"/>: dalla rete, poi col DNS-over-HTTPS, poi l'ultimo salvato. Null se non c'è
    /// niente. Con <paramref name="skipNetwork"/> la rete non si prova (l'ha appena provata chi chiama). Mai un'eccezione.
    /// </summary>
    Task<VpnServerIp?> ResolveAsync(string host, bool skipNetwork, CancellationToken ct);

    /// <summary>La rete ha risolto <paramref name="host"/> altrove (la ricerca del relay): l'indirizzo si salva.</summary>
    void Remember(string host, IPAddress address);
}

/// <summary>
/// L'indirizzo del server per WireGuard e per il relay. Lo usa il servizio all'accensione, col tunnel spento: la richiesta
/// esce dalla rete vera del PC, mai dal tunnel.
/// <list type="number">
/// <item>Il DNS della rete (al più <see cref="NetworkTimeout"/>).</item>
/// <item>Se la rete non risolve (DNS aziendale che filtra il nome, DNS che non risponde): il DNS-over-HTTPS, Cloudflare e
/// Google insieme, al più <see cref="DnsOverHttpsTimeout"/>, solo record A, certificato controllato come sempre.</item>
/// <item>Se non risolve neanche quello: l'ultimo indirizzo buono salvato per quel nome (si aggiorna a ogni risoluzione
/// riuscita).</item>
/// </list>
/// Un indirizzo che non porta da nessuna parte (0.0.0.0, 127.x, multicast, 255.255.255.255: certi DNS filtrano così) vale
/// come nome non risolto. Dal DNS-over-HTTPS e dal file si accettano solo indirizzi pubblici, e solo quelli si salvano: un
/// indirizzo privato dal DNS della rete vale per quella volta (esistono i DNS interni), ma il portale di un albergo non deve
/// sostituire l'indirizzo buono.
/// </summary>
public sealed class VpnServerResolver : IVpnServerResolver
{
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DnsOverHttpsTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Cloudflare: <c>/dns-query</c> con <c>accept: application/dns-json</c>.</summary>
    public static readonly Uri Cloudflare = new("https://1.1.1.1/dns-query");

    /// <summary>Google: <c>/resolve</c>, stessa risposta JSON.</summary>
    public static readonly Uri Google = new("https://8.8.8.8/resolve");

    /// <summary>Una risposta DNS-over-HTTPS più grande di così non si legge (una risposta vera è di poche centinaia di byte).</summary>
    public const int MaxResponseBytes = 64 * 1024;

    /// <summary>Il file degli indirizzi salvati più grande di così non si legge.</summary>
    public const int MaxSavedFileBytes = 64 * 1024;

    private readonly string? _savedFile;
    private readonly Func<string, string?> _read;
    private readonly Action<string, string> _write;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _network;
    private readonly HttpClient _doh;
    private readonly TimeSpan _networkTimeout, _dohTimeout;
    private readonly object _fileLock = new();

    /// <param name="savedFile">Il file degli ultimi indirizzi buoni (null = non se ne salvano).</param>
    /// <param name="network">Il DNS della rete (prove: un finto); predefinito il resolver di Windows, solo IPv4.</param>
    /// <param name="dohHandler">Per le richieste DNS-over-HTTPS (prove: un finto); predefinito <see cref="DefaultHandler"/>.</param>
    /// <param name="read">
    /// Legge il file salvato: il testo, o null se manca o non è affidabile. Il servizio legge solo un file che possono
    /// scrivere soltanto SYSTEM e amministratori (nella cartella dei dati gli utenti possono creare file). Predefinito: il
    /// file così com'è, fino a <see cref="MaxSavedFileBytes"/>.
    /// </param>
    /// <param name="write">
    /// Scrive il file salvato in un colpo solo. Il servizio lo scrive con permessi propri (solo SYSTEM e amministratori),
    /// così nessun utente può far andare l'endpoint, e la rotta fuori dal tunnel, a un indirizzo suo. Predefinito: un file
    /// temporaneo accanto e poi al suo posto.
    /// </param>
    public VpnServerResolver(string? savedFile = null, Func<string, CancellationToken, Task<IPAddress[]>>? network = null,
        HttpMessageHandler? dohHandler = null, TimeSpan? networkTimeout = null, TimeSpan? dohTimeout = null,
        Func<string, string?>? read = null, Action<string, string>? write = null)
    {
        _savedFile = savedFile;
        _read = read ?? ReadPlain;
        _write = write ?? WritePlain;
        _network = network ?? ((host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct));
        _doh = new HttpClient(dohHandler ?? DefaultHandler(), disposeHandler: dohHandler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
        _networkTimeout = networkTimeout ?? NetworkTimeout;
        _dohTimeout = dohTimeout ?? DnsOverHttpsTimeout;
    }

    /// <summary>
    /// Il gestore delle richieste DNS-over-HTTPS: quello normale di .NET, col proxy di sistema e il certificato controllato
    /// come sempre (nessuna eccezione: 1.1.1.1 e 8.8.8.8 hanno certificati validi per il loro indirizzo). Nessun
    /// reindirizzamento: la risposta deve venire da 1.1.1.1 o da 8.8.8.8.
    /// </summary>
    internal static SocketsHttpHandler DefaultHandler() => new() { ConnectTimeout = DnsOverHttpsTimeout, AllowAutoRedirect = false };

    public async Task<VpnServerIp?> ResolveAsync(string host, bool skipNetwork, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
            return new VpnServerIp(literal, VpnAddressSource.Rete);
        if (!skipNetwork && await NetworkAsync(host, ct) is { } fromNetwork)
        {
            Remember(host, fromNetwork);
            return new VpnServerIp(fromNetwork, VpnAddressSource.Rete);
        }
        if (await DnsOverHttpsAsync(host, ct) is { } fromDoh)
        {
            Remember(host, fromDoh);
            return new VpnServerIp(fromDoh, VpnAddressSource.DnsOverHttps);
        }
        return Saved(host) is { } saved ? new VpnServerIp(saved, VpnAddressSource.IpSalvato) : null;
    }

    /// <summary>
    /// Un IPv4 che può essere il server: non 0.0.0.0/8, 127.0.0.0/8, 224.0.0.0/4 (multicast) o 240.0.0.0/4 (riservati,
    /// 255.255.255.255 compreso). Un indirizzo privato va bene (DNS interni).
    /// </summary>
    public static bool Usable(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] != 0 && b[0] != 127 && b[0] < 224;
    }

    /// <summary>
    /// Un IPv4 pubblico: <see cref="Usable"/> e non 10.0.0.0/8, 100.64.0.0/10, 169.254.0.0/16, 172.16.0.0/12 o
    /// 192.168.0.0/16. Solo questi si accettano dal DNS-over-HTTPS e dal file, e solo questi si salvano.
    /// </summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (!Usable(ip))
            return false;
        var b = ip.GetAddressBytes();
        return !(b[0] == 10
                 || (b[0] == 100 && (b[1] & 0xC0) == 64)
                 || (b[0] == 169 && b[1] == 254)
                 || (b[0] == 172 && (b[1] & 0xF0) == 16)
                 || (b[0] == 192 && b[1] == 168));
    }

    private async Task<IPAddress?> NetworkAsync(string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_networkTimeout);
        try
        {
            var lookup = _network(host, cts.Token);
            // il resolver di Windows può non ascoltare la cancellazione: il tempo massimo lo dà l'attesa, non lui
            _ = lookup.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var limit = Task.Delay(Timeout.Infinite, cts.Token);
            if (await Task.WhenAny(lookup, limit) != lookup)
                return null;
            return (await lookup).FirstOrDefault(Usable);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Cloudflare e Google insieme: vale la prima risposta con un record A, l'altra si annulla.</summary>
    private async Task<IPAddress?> DnsOverHttpsAsync(string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_dohTimeout);
        var pending = new List<Task<IPAddress?>> { QueryAsync(Cloudflare, host, cts.Token), QueryAsync(Google, host, cts.Token) };
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            if (await done is { } ip)
            {
                cts.Cancel();
                return ip;
            }
        }
        return null;
    }

    /// <summary>L'indirizzo della richiesta: <c>…?name=&lt;nome&gt;&amp;type=A</c>.</summary>
    internal static Uri QueryUri(Uri server, string host) => new($"{server}?name={Uri.EscapeDataString(host)}&type=A");

    private async Task<IPAddress?> QueryAsync(Uri server, string host, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, QueryUri(server, host));
            request.Headers.Accept.ParseAdd("application/dns-json");
            using var response = await _doh.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            return ParseAnswer(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException
                                       or InvalidOperationException or FormatException or ArgumentException)
        {
            // FormatException comprende UriFormatException (un nome che non sta in un indirizzo): mai un'eccezione, se no
            // l'indirizzo salvato non si proverebbe più
            return null;
        }
    }

    /// <summary>
    /// Il primo record A pubblico della risposta JSON (<c>{"Status":0,"Answer":[{"type":1,"data":"…"}]}</c>, uguale per
    /// Cloudflare e Google). Null se la risposta non è NOERROR o non ha record A pubblici (i CNAME della catena si saltano).
    /// Numeri strani (<c>1.5</c>, <c>1e20</c>) valgono come risposta sbagliata, mai un'eccezione.
    /// </summary>
    internal static IPAddress? ParseAnswer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number
            || !status.TryGetInt32(out int code) || code != 0
            || !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var answer in answers.EnumerateArray())
        {
            if (answer.ValueKind == JsonValueKind.Object
                && answer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number
                && type.TryGetInt32(out int kind) && kind == 1
                && answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                && IPAddress.TryParse(data.GetString(), out var ip) && IsPublic(ip))
                return ip;
        }
        return null;
    }

    /// <summary>L'ultimo indirizzo buono salvato per <paramref name="host"/> (solo pubblico), o null.</summary>
    public IPAddress? Saved(string host)
    {
        lock (_fileLock)
            return Load().TryGetValue(Key(host), out var text) && IPAddress.TryParse(text, out var ip) && IsPublic(ip) ? ip : null;
    }

    /// <summary>Salva <paramref name="address"/> per <paramref name="host"/>, solo se è pubblico. Mai un'eccezione.</summary>
    public void Remember(string host, IPAddress address)
    {
        if (_savedFile is null || !IsPublic(address) || IPAddress.TryParse(host, out _))
            return;
        lock (_fileLock)
        {
            var all = Load();
            if (all.TryGetValue(Key(host), out var old) && old == address.ToString())
                return;
            all[Key(host)] = address.ToString();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_savedFile)!);
                _write(_savedFile, JsonSerializer.Serialize(all));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                           or System.Security.SecurityException or InvalidOperationException)
            {
                // è un aiuto per la prossima volta: un file che non si scrive non deve fermare il servizio
            }
        }
    }

    private static string Key(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    private Dictionary<string, string> Load()
    {
        if (_savedFile is null)
            return [];
        try
        {
            return _read(_savedFile) is { } text ? JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException
                                       or System.Security.SecurityException or InvalidOperationException)
        {
            return []; // file mancante, rovinato o illeggibile: come se non ci fosse niente
        }
    }

    /// <summary>Lettura predefinita: il file così com'è (null se manca o è più grande di <see cref="MaxSavedFileBytes"/>).</summary>
    private static string? ReadPlain(string path)
    {
        if (!File.Exists(path))
            return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxSavedFileBytes)
            return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Scrittura predefinita: un file temporaneo col suo nome unico, scritto fino al disco, e poi al suo posto.</summary>
    private static void WritePlain(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
