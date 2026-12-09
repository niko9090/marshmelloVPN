using System.Net;
using System.Net.Sockets;

namespace MarshmelloVpn.Core;

/// <summary>
/// Dove va davvero la connessione del collegamento via HTTPS, visto all'accensione: direttamente al server del relay
/// (<see cref="ServerIp"/>, il nome risolto) o a un proxy di sistema (<see cref="Proxy"/>), che allora risolve lui il nome
/// del server. Serve per tenere fuori dalle rotte del tunnel l'IPv4 giusto quando tutto il traffico passa dalla VPN (uscita
/// da casa): altrimenti la connessione del relay entrerebbe nel tunnel stesso.
/// </summary>
/// <param name="ServerIp">IPv4 del server del relay con connessione diretta; null con un proxy o se il nome non si risolve.</param>
/// <param name="Proxy">Il proxy che il ponte userà; null = connessione diretta.</param>
/// <param name="ProxyIp">IPv4 del proxy, se è un indirizzo o un nome che si risolve.</param>
public sealed record VpnRelayRoute(IPAddress? ServerIp, Uri? Proxy = null, IPAddress? ProxyIp = null)
{
    /// <summary>Non si sa niente (ricerca fallita o troppo lenta): il ponte va al nome del server, come un browser.</summary>
    public static readonly VpnRelayRoute Unknown = new((IPAddress?)null);

    /// <summary>L'IPv4 da tenere fuori dalle rotte del tunnel: il proxy se c'è, se no il server. Null se non si conosce.</summary>
    public IPAddress? OutsideTunnel => Proxy is not null ? ProxyIp : ServerIp;

    /// <summary>
    /// Cerca il percorso per <paramref name="address"/> con il proxy dato (quello del ponte, di solito
    /// <c>HttpClient.DefaultProxy</c>). Con un proxy il nome del server non si risolve: si risolve quello del proxy. Non
    /// lancia per errori di rete: quello che non si trova resta null.
    /// </summary>
    /// <param name="resolve">Risoluzione dei nomi (prove: un finto); predefinita <see cref="Dns.GetHostAddressesAsync(string, AddressFamily, CancellationToken)"/> in IPv4.</param>
    public static async Task<VpnRelayRoute> FindAsync(Uri address, IWebProxy? proxy,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        resolve ??= (host, c) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, c);
        if (ProxyFor(address, proxy) is { } through)
            return new VpnRelayRoute(null, through, await ResolveAsync(through.DnsSafeHost, resolve, ct));
        return new VpnRelayRoute(await ResolveAsync(address.DnsSafeHost, resolve, ct));
    }

    /// <summary>
    /// Il proxy che la connessione HTTP del ponte userà per <paramref name="address"/> (null = diretta). ClientWebSocket fa
    /// la richiesta come <c>https://</c> (o <c>http://</c> per <c>ws://</c>): il proxy si chiede per quell'indirizzo.
    /// </summary>
    public static Uri? ProxyFor(Uri address, IWebProxy? proxy)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (proxy is null)
            return null;
        var request = new UriBuilder(address) { Scheme = address.Scheme == "ws" ? Uri.UriSchemeHttp : Uri.UriSchemeHttps }.Uri;
        try
        {
            if (proxy.IsBypassed(request))
                return null;
            var through = proxy.GetProxy(request);
            return through is null || through == request ? null : through;
        }
        catch (Exception)
        {
            // Come SocketsHttpHandler: un errore del proxy (per esempio uno script PAC rotto) vale «nessun proxy».
            return null;
        }
    }

    private static async Task<IPAddress?> ResolveAsync(string host, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal.AddressFamily == AddressFamily.InterNetwork ? literal : null; // le rotte del tunnel sono IPv4
        try
        {
            return (await resolve(host, ct)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }
}
