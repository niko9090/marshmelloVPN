using System.Net;
using System.Net.Sockets;

namespace MarshmelloVpn.Core;

/// <summary>Come va l'«uscita da casa» del tunnel acceso (scritto nel file di stato come numero).</summary>
public enum VpnExitState
{
    /// <summary>Spenta: su Internet si esce dalla rete dove si trova il PC.</summary>
    Spenta = 0,
    /// <summary>Accesa e provata: il traffico verso Internet esce dalla rete del server.</summary>
    Attiva = 1,
    /// <summary>Appena accesa: si sta provando se Internet risponde passando dal server.</summary>
    InVerifica = 2,
    /// <summary>Il server non fa uscire il traffico su Internet: spenta da sola, il tunnel lavora come prima.</summary>
    NonDisponibile = 3,
}

/// <summary>
/// «Uscita da casa»: tutto il traffico IPv4 del PC passa dal tunnel ed esce su Internet dalla rete del server (come un
/// «exit node»). Al server va detto che il PC accetta tutto (AllowedIPs 0.0.0.0/0); all'adattatore si danno le due
/// metà 0.0.0.0/1 e 128.0.0.0/1, più specifiche della rotta predefinita (che resta, così si torna indietro senza
/// toccarla). wireguard-nt sceglie da solo per i suoi pacchetti verso il server una rotta che non passa da sé stesso.
/// </summary>
public static class VpnExit
{
    public const string AllTraffic = "0.0.0.0/0";

    /// <summary>Indirizzi provati per dire se Internet risponde passando dal server (DNS pubblici, porta 443).</summary>
    public static readonly IReadOnlyList<IPEndPoint> ProbeTargets =
        [new(IPAddress.Parse("1.1.1.1"), 443), new(IPAddress.Parse("8.8.8.8"), 443), new(IPAddress.Parse("9.9.9.9"), 443)];

    /// <summary>Il profilo da dare al tunnel: con l'uscita accesa, 0.0.0.0/0 si aggiunge alle reti che ha già.</summary>
    public static WireGuardConfig Apply(WireGuardConfig config, bool on)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!on || HasAllTraffic(config.AllowedIPs))
            return config;
        var list = config.AllowedIPs.Trim().TrimEnd(',');
        return config with { AllowedIPs = list.Length == 0 ? AllTraffic : list + ", " + AllTraffic };
    }

    public static bool HasAllTraffic(string? allowedIps) =>
        Split(allowedIps).Any(a => WireGuardConfig.TryParseCidr(a, out _, out var len) && len == 0);

    /// <summary>
    /// Le rotte da dare all'adattatore per le reti del profilo: 0.0.0.0/0 diventa 0.0.0.0/1 e 128.0.0.0/1; le altre
    /// restano come sono. Reti non valide si saltano (il profilo è già stato controllato).
    /// </summary>
    public static IReadOnlyList<(IPAddress Network, int Prefix)> Routes(string? allowedIps) => Routes(allowedIps, null);

    /// <summary>
    /// Come sopra, ma <paramref name="bypass"/> (l'IPv4 del server: quello del collegamento via HTTPS, o l'endpoint in UDP e
    /// in LAN) resta fuori dal tunnel: ogni rotta che lo contiene diventa il suo complemento (una rotta per ogni bit, dalla
    /// metà più grande al /32 accanto). Se no, con tutto il traffico nel tunnel, il WebSocket che porta il tunnel entrerebbe
    /// nel tunnel stesso, e le chiamate HTTPS al server non gli arriverebbero più se il tunnel non porta traffico.
    /// </summary>
    public static IReadOnlyList<(IPAddress Network, int Prefix)> Routes(string? allowedIps, IPAddress? bypass)
    {
        var routes = BaseRoutes(allowedIps);
        if (bypass is null || bypass.AddressFamily != AddressFamily.InterNetwork)
            return routes;
        uint ip = ToUInt(bypass);
        var result = new List<(IPAddress, int)>();
        foreach (var (net, len) in routes)
        {
            uint mask = Mask(len);
            if ((ToUInt(net) & mask) != (ip & mask))
            {
                result.Add((net, len));
                continue;
            }
            for (int p = len + 1; p <= 32; p++)
            {
                uint sibling = (ip ^ (1u << (32 - p))) & Mask(p); // lo stesso prefisso con l'ultimo bit girato: la metà senza il server
                result.Add((FromUInt(sibling), p));
            }
        }
        return result.Distinct().ToList();
    }

    private static uint Mask(int prefix) => prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);

    private static uint ToUInt(IPAddress ip) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());

    private static IPAddress FromUInt(uint value)
    {
        var bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }

    private static List<(IPAddress Network, int Prefix)> BaseRoutes(string? allowedIps)
    {
        var routes = new List<(IPAddress, int)>();
        foreach (var a in Split(allowedIps))
        {
            if (!WireGuardConfig.TryParseCidr(a, out var net, out var len))
                continue;
            if (len == 0)
            {
                routes.Add((IPAddress.Parse("0.0.0.0"), 1));
                routes.Add((IPAddress.Parse("128.0.0.0"), 1));
            }
            else
            {
                routes.Add((IPAddress.Parse(net), len));
            }
        }
        return routes.Distinct().ToList();
    }

    /// <summary>
    /// Prova vera: una connessione TCP verso uno dei <see cref="ProbeTargets"/> (con l'uscita accesa passa dal tunnel).
    /// Basta che uno risponda.
    /// </summary>
    public static async Task<bool> InternetRespondsAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        foreach (var target in ProbeTargets)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var client = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                await client.ConnectAsync(target, cts.Token);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                    return false;
            }
        }
        return false;
    }

    private static IEnumerable<string> Split(string? allowedIps) =>
        (allowedIps ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
