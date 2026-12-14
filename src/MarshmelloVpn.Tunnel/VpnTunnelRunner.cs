using System.Net;
using System.Net.Sockets;
using MarshmelloVpn.Core;

namespace MarshmelloVpn.Tunnel;

/// <summary>
/// La logica del tunnel dentro il servizio: crea l'adattatore, gli dà la configurazione, indirizzo e rotte, lo accende,
/// e ne rilegge lo stato. Separata dall'API nativa (<see cref="INtDriver"/>) per poterla provare con una finta.
/// </summary>
public sealed class VpnTunnelRunner(INtDriver driver, Func<string, IPAddress>? resolve = null, Func<DateTime>? now = null) : IDisposable
{
    private readonly Func<string, IPAddress> _resolve = resolve ?? ResolveHost;
    private readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    private INtAdapter? _adapter;

    public bool IsRunning => _adapter is not null;

    /// <param name="routeBypass">
    /// Col collegamento via HTTPS: l'IPv4 del server del relay, che resta fuori dalle rotte del tunnel
    /// (<see cref="VpnExit.Routes(string?, IPAddress?)"/>). Cambiano solo le rotte dell'adattatore: le reti di WireGuard restano.
    /// Null con l'uscita da casa (tutto il traffico nel tunnel): resta fuori l'IPv4 dell'endpoint (UDP pubblico o LAN), così
    /// le chiamate HTTPS al server (riconferma, elenco dei PC, file) gli arrivano anche quando il tunnel non porta traffico
    /// (PC tolto dal server, indirizzo cambiato) e non fanno il giro del router.
    /// </param>
    public void Start(WireGuardConfig config, string adapterName, IPAddress? routeBypass = null)
    {
        var errors = config.Validate();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(config));
        if (_adapter is not null)
            return;

        WireGuardConfig.TryParseEndpoint(config.Endpoint, out var host, out _);
        var endpoint = _resolve(host);
        var block = WireGuardNtStructs.BuildConfiguration(config, endpoint);
        var bypass = routeBypass ?? (VpnExit.HasAllTraffic(config.AllowedIPs) && OutsideCandidate(endpoint) ? endpoint : null);

        var adapter = driver.Create(adapterName, VpnDefaults.TunnelName);
        try
        {
            adapter.SetConfiguration(block);
            WireGuardConfig.TryParseCidr(config.Address, out var ip, out var prefix);
            adapter.AddAddress(IPAddress.Parse(ip), prefix);
            foreach (var (net, len) in VpnExit.Routes(config.AllowedIPs, bypass)) // 0.0.0.0/0 («uscita da casa») = due metà /1, meno il server
                adapter.AddRoute(net, len);
            adapter.Up();
        }
        catch
        {
            adapter.Dispose();
            throw;
        }
        _adapter = adapter;
    }

    /// <summary>Stato attuale riletto dal driver (null se spento o non leggibile).</summary>
    public VpnStatus? ReadStatus()
    {
        var block = _adapter?.GetConfiguration();
        return block is null ? null : WireGuardNtStructs.ParseStatus(block, _now());
    }

    public void Stop()
    {
        _adapter?.Dispose();
        _adapter = null;
    }

    public void Dispose() => Stop();

    /// <summary>Un IPv4 vero da tenere fuori dalle rotte (non il ponte locale del relay, non 0.0.0.0 o 255.255.255.255).</summary>
    private static bool OutsideCandidate(IPAddress ip)
        => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)
           && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.Broadcast);

    private static IPAddress ResolveHost(string host)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal;
        Exception? last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var found = Dns.GetHostAddresses(host, AddressFamily.InterNetwork);
                if (found.Length > 0)
                    return found[0];
            }
            catch (SocketException ex)
            {
                last = ex;
            }
            Thread.Sleep(1000);
        }
        throw new InvalidOperationException($"Impossibile risolvere {host}.", last);
    }
}
