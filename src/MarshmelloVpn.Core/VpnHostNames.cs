using System.Net;
using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>Un nome della VPN nel file hosts: <c>pc-fisso.vpn</c> → 10.66.0.3.</summary>
public sealed record VpnHostName(string HostName, string Address);

/// <summary>
/// «Nomi al posto dei numeri»: ogni PC della VPN si raggiunge anche come <c>nome.vpn</c> (\\pc-fisso.vpn, desktop
/// remoto verso pc-fisso.vpn). L'icona (che ha l'elenco dei PC dal server) scrive i nomi in
/// <c>%ProgramData%\RdpManagerVPN\nomi.txt</c>; il servizio (SYSTEM) li controlla e li mette in una sezione sua del file
/// hosts di Windows, solo mentre la VPN è collegata. Come fa Tailscale su Windows per i nomi MagicDNS.
/// </summary>
public static class VpnHostNames
{
    public const string Suffix = ".vpn";
    public const string FileName = "nomi.txt";
    public const int MaxEntries = 1000;

    /// <summary>
    /// Il nome DNS per il nome del PC nella VPN: minuscolo, solo lettere, cifre e trattini (le lettere accentate perdono
    /// l'accento), al massimo 63 caratteri, più <see cref="Suffix"/>. Vuoto se non resta niente.
    /// </summary>
    public static string HostNameFor(string? deviceName)
    {
        var sb = new StringBuilder();
        foreach (var ch in (deviceName ?? "").Normalize(NormalizationForm.FormD))
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            var c = char.ToLowerInvariant(ch);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }
        var label = sb.ToString().Trim('-');
        if (label.Length > 63)
            label = label[..63].TrimEnd('-');
        return label.Length == 0 ? "" : label + Suffix;
    }

    /// <summary>Testo di nomi.txt (scritto dall'icona): una riga «indirizzo nome-del-PC» per PC, in ordine di indirizzo.</summary>
    public static string FormatList(IEnumerable<(string Name, string Address)> devices) =>
        string.Concat(devices
            .Where(d => IPAddress.TryParse(d.Address, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        && !string.IsNullOrWhiteSpace(d.Name))
            .OrderBy(d => IPAddress.Parse(d.Address).GetAddressBytes(), ByteOrder.Instance)
            .Select(d => d.Address + " " + d.Name.Replace('\r', ' ').Replace('\n', ' ').Trim() + "\n"));

    /// <summary>
    /// Legge nomi.txt e tiene solo ciò che è sicuro mettere nel file hosts (il file lo può scrivere ogni utente del PC):
    /// indirizzi IPv4 dentro le reti della VPN (<paramref name="vpnNetworks"/>, le AllowedIPs del profilo, senza
    /// 0.0.0.0/0), nomi ripuliti con <see cref="Suffix"/>. Due PC con lo stesso nome: il secondo prende «-2», «-3»…
    /// </summary>
    public static IReadOnlyList<VpnHostName> ParseList(string? text, string? vpnNetworks)
    {
        var networks = Networks(vpnNetworks);
        var result = new List<VpnHostName>();
        if (string.IsNullOrEmpty(text) || networks.Count == 0)
            return result;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIps = new HashSet<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            int space = line.IndexOf(' ');
            if (space <= 0 || !IPAddress.TryParse(line[..space], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
                || line[..space].Split('.').Length != 4 || !networks.Any(n => n.Contains(ip)) || !seenIps.Add(ip.ToString()))
                continue;
            var host = HostNameFor(line[(space + 1)..]);
            if (host.Length == 0)
                continue;
            var unique = host;
            for (int n = 2; !used.Add(unique); n++)
                unique = host[..^Suffix.Length] + "-" + n + Suffix;
            result.Add(new VpnHostName(unique, ip.ToString()));
            if (result.Count >= MaxEntries)
                break;
        }
        return result;
    }

    private static List<IPNetwork> Networks(string? allowedIps)
    {
        var list = new List<IPNetwork>();
        foreach (var a in (allowedIps ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (WireGuardConfig.TryParseCidr(a, out var net, out var len) && len >= 8)
                list.Add(new IPNetwork(Mask(IPAddress.Parse(net), len), len));
        return list;
    }

    private static IPAddress Mask(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        for (int i = 0; i < 4; i++)
        {
            int bits = Math.Clamp(prefix - i * 8, 0, 8);
            b[i] &= (byte)(0xFF << (8 - bits));
        }
        return new IPAddress(b);
    }

    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static readonly ByteOrder Instance = new();
        public int Compare(byte[]? x, byte[]? y)
        {
            for (int i = 0; i < Math.Min(x!.Length, y!.Length); i++)
                if (x[i] != y[i])
                    return x[i].CompareTo(y[i]);
            return x.Length.CompareTo(y.Length);
        }
    }
}

/// <summary>
/// La sezione di marshmelloVPN nel file hosts di Windows, fra due righe di commento fisse. Tutto il resto del file
/// resta com'era, byte per byte (si legge e si scrive in Latin-1, che non cambia nessun byte).
/// </summary>
public static class HostsFile
{
    public const string Begin = "# marshmelloVPN: inizio (nomi dei PC della VPN, li scrive il servizio: non modificare)";
    public const string End = "# marshmelloVPN: fine";

    public static string DefaultPath => Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

    /// <summary>Il testo del file hosts con la sezione al posto di quella vecchia (o in fondo); senza nomi la sezione sparisce.</summary>
    public static string Merge(string? hosts, IReadOnlyList<VpnHostName> entries)
    {
        hosts ??= "";
        var newline = hosts.Contains("\r\n") || hosts.Length == 0 ? "\r\n" : "\n";
        var lines = hosts.Length == 0 ? [] : hosts.Replace("\r\n", "\n").Split('\n').ToList();
        bool endedWithNewline = hosts.EndsWith('\n');
        if (endedWithNewline && lines.Count > 0)
            lines.RemoveAt(lines.Count - 1);

        int begin = lines.FindIndex(l => l.TrimEnd() == Begin);
        int insertAt = lines.Count;
        if (begin >= 0)
        {
            int end = lines.FindIndex(begin, l => l.TrimEnd() == End);
            int count = (end >= 0 ? end : lines.Count - 1) - begin + 1;
            lines.RemoveRange(begin, count);
            insertAt = begin;
        }
        if (entries.Count > 0)
        {
            var section = new List<string> { Begin };
            section.AddRange(entries.Select(e => e.Address + " " + e.HostName));
            section.Add(End);
            lines.InsertRange(insertAt, section);
        }
        if (lines.Count == 0)
            return "";
        bool sectionAtEnd = entries.Count > 0 && insertAt + entries.Count + 2 == lines.Count;
        return string.Join(newline, lines) + (endedWithNewline || sectionAtEnd ? newline : "");
    }

    /// <summary>I byte del file come caratteri Latin-1 (senza riconoscere BOM o UTF-8: si riscrivono identici).</summary>
    public static string? Read(string path) => File.Exists(path) ? Encoding.Latin1.GetString(File.ReadAllBytes(path)) : null;

    /// <summary>Scrive sopra il file esistente (stessi permessi); qualche antivirus lo tiene aperto un attimo: si riprova.</summary>
    public static void Write(string path, string text)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllBytes(path, Encoding.Latin1.GetBytes(text));
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(200);
            }
        }
    }
}
