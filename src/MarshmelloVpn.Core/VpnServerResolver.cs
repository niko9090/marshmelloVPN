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
/// Un indirizzo che non porta da nessuna parte (0.0.0.0, 127.x, 255.255.255.255: certi DNS filtrano così) vale come nome
/// non risolto.
/// </summary>
public sealed class VpnServerResolver : IVpnServerResolver
{
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DnsOverHttpsTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Cloudflare: <c>/dns-query</c> con <c>accept: application/dns-json</c>.</summary>
    public static readonly Uri Cloudflare = new("https://1.1.1.1/dns-query");

    /// <summary>Google: <c>/resolve</c>, stessa risposta JSON.</summary>
    public static readonly Uri Google = new("https://8.8.8.8/resolve");

    private readonly string? _savedFile;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _network;
    private readonly HttpClient _doh;
    private readonly TimeSpan _networkTimeout, _dohTimeout;
    private readonly object _fileLock = new();

    /// <param name="savedFile">Il file degli ultimi indirizzi buoni (null = non se ne salvano).</param>
    /// <param name="network">Il DNS della rete (prove: un finto); predefinito il resolver di Windows, solo IPv4.</param>
    /// <param name="dohHandler">Per le richieste DNS-over-HTTPS (prove: un finto); predefinito <see cref="DefaultHandler"/>.</param>
    public VpnServerResolver(string? savedFile = null, Func<string, CancellationToken, Task<IPAddress[]>>? network = null,
        HttpMessageHandler? dohHandler = null, TimeSpan? networkTimeout = null, TimeSpan? dohTimeout = null)
    {
        _savedFile = savedFile;
        _network = network ?? ((host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct));
        _doh = new HttpClient(dohHandler ?? DefaultHandler(), disposeHandler: dohHandler is null) { Timeout = Timeout.InfiniteTimeSpan };
        _networkTimeout = networkTimeout ?? NetworkTimeout;
        _dohTimeout = dohTimeout ?? DnsOverHttpsTimeout;
    }

    /// <summary>
    /// Il gestore delle richieste DNS-over-HTTPS: quello normale di .NET, col proxy di sistema e il certificato controllato
    /// come sempre (nessuna eccezione: 1.1.1.1 e 8.8.8.8 hanno certificati validi per il loro indirizzo).
    /// </summary>
    internal static SocketsHttpHandler DefaultHandler() => new() { ConnectTimeout = DnsOverHttpsTimeout };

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

    /// <summary>Un IPv4 che porta da qualche parte: non 0.0.0.0, non 127.x, non 255.255.255.255.</summary>
    internal static bool Usable(IPAddress ip)
        => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)
           && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.Broadcast);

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
                                       or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Il primo record A della risposta JSON (<c>{"Status":0,"Answer":[{"type":1,"data":"…"}]}</c>, uguale per Cloudflare
    /// e Google). Null se la risposta non è NOERROR o non ha record A usabili (i CNAME della catena si saltano).
    /// </summary>
    internal static IPAddress? ParseAnswer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number || status.GetInt32() != 0
            || !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var answer in answers.EnumerateArray())
        {
            if (answer.ValueKind == JsonValueKind.Object
                && answer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 1
                && answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                && IPAddress.TryParse(data.GetString(), out var ip) && Usable(ip))
                return ip;
        }
        return null;
    }

    /// <summary>L'ultimo indirizzo buono salvato per <paramref name="host"/>, o null.</summary>
    public IPAddress? Saved(string host)
    {
        lock (_fileLock)
            return Load().TryGetValue(Key(host), out var text) && IPAddress.TryParse(text, out var ip) && Usable(ip) ? ip : null;
    }

    public void Remember(string host, IPAddress address)
    {
        if (_savedFile is null || !Usable(address) || IPAddress.TryParse(host, out _))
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
                var temp = _savedFile + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(all));
                File.Move(temp, _savedFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_savedFile)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return []; // file mancante o rovinato: come se non ci fosse niente
        }
    }
}
