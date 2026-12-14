using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>
/// La parte pubblica del profilo di questo PC: la chiave pubblica e l'indirizzo nel tunnel. La scrive il servizio (che solo
/// legge vpn.conf) in <see cref="FileName"/>, leggibile da tutti e scrivibile solo da SYSTEM e amministratori; la usa l'icona
/// per la riconferma (<c>POST /v1/vpn/devices</c>), perché vpn.conf non lo può leggere. La chiave privata qui non c'è.
/// </summary>
public sealed record VpnPcIdentity(string PublicKey, string Address)
{
    /// <summary>Il file nella cartella dei dati del servizio (accanto a stato.txt).</summary>
    public const string FileName = "profilo-pubblico.txt";

    /// <summary>Più grande di così non è un file scritto dal servizio.</summary>
    public const int MaxFileBytes = 512;

    /// <summary>L'indirizzo senza prefisso (10.66.0.5), come lo vuole il server nel campo <c>address</c>.</summary>
    public string Ip => VpnReconfirm.IpOnly(Address);

    /// <summary>Righe <c>chiave=</c> e <c>indirizzo=</c>, separate da <c>\n</c>.</summary>
    public string Format() => "chiave=" + PublicKey + "\nindirizzo=" + Address + "\n";

    /// <summary>Legge il testo del file; null se non ha esattamente <c>chiave</c> e <c>indirizzo</c>, validi.</summary>
    public static VpnPcIdentity? Parse(string? text)
    {
        var values = VpnReconfirm.ReadLines(text);
        if (values is null || values.Count != 2 || !values.TryGetValue("chiave", out var key) || !values.TryGetValue("indirizzo", out var address)
            || !WireGuardKeys.IsValidKey(key) || !WireGuardConfig.TryParseCidr(address, out _, out _))
            return null;
        return new VpnPcIdentity(key, address);
    }

    /// <summary>La parte pubblica di un profilo completo (la chiave pubblica si ricava dalla privata, che resta lì).</summary>
    public static VpnPcIdentity From(WireGuardConfig config)
        => new(WireGuardKeys.PublicKeyFromPrivate(config.PrivateKey), config.Address);
}

/// <summary>
/// Il server ha dato a questo PC un indirizzo nuovo (riconferma: il PC è stato spostato dalla plancia, oppure era stato
/// tolto per inattività e il suo indirizzo era occupato). L'icona lo scrive in <see cref="FileName"/>; il servizio lo legge,
/// controlla che chiave e indirizzo di partenza siano quelli di vpn.conf, riscrive la sola riga <c>Address</c> e riaccende
/// il tunnel. Dal file passa solo l'indirizzo: endpoint, chiave del server, reti e DNS non si cambiano mai da qui.
/// </summary>
public sealed record VpnAddressChange(string PublicKey, string From, string To)
{
    public const string FileName = "indirizzo-nuovo.txt";

    public const int MaxFileBytes = 512;

    /// <summary>Righe <c>chiave=</c>, <c>da=</c> e <c>a=</c>, separate da <c>\n</c>.</summary>
    public string Format() => "chiave=" + PublicKey + "\nda=" + From + "\na=" + To + "\n";

    /// <summary>Legge il testo del file; null se non ha esattamente <c>chiave</c>, <c>da</c> e <c>a</c>, validi.</summary>
    public static VpnAddressChange? Parse(string? text)
    {
        var values = VpnReconfirm.ReadLines(text);
        if (values is null || values.Count != 3 || !values.TryGetValue("chiave", out var key) || !values.TryGetValue("da", out var from)
            || !values.TryGetValue("a", out var to) || !WireGuardKeys.IsValidKey(key)
            || !WireGuardConfig.TryParseCidr(from, out _, out _) || !WireGuardConfig.TryParseCidr(to, out _, out _))
            return null;
        return new VpnAddressChange(key, from, to);
    }

    /// <summary>
    /// Vero se <paramref name="to"/> può prendere il posto di <paramref name="from"/>: un IPv4 /32 nella stessa rete /24, con
    /// l'ultimo numero da 2 a 254 (le regole del server: 10.66.0.N). Così un file scritto da altri non può portare il tunnel
    /// fuori dalla rete della VPN.
    /// </summary>
    public static bool IsAcceptable(string from, string to)
    {
        if (!WireGuardConfig.TryParseCidr(from, out var a, out _) || !WireGuardConfig.TryParseCidr(to, out var b, out int prefix)
            || prefix != 32)
            return false;
        var x = IPAddress.Parse(a).GetAddressBytes();
        var y = IPAddress.Parse(b).GetAddressBytes();
        return x[0] == y[0] && x[1] == y[1] && x[2] == y[2] && y[3] is >= 2 and <= 254;
    }

    /// <summary>Scrive la richiesta per il servizio (file temporaneo e poi al suo posto: il servizio non legge mai mezzo file).</summary>
    /// <exception cref="IOException">Il file è in uso: si riprova alla prossima riconferma.</exception>
    /// <exception cref="UnauthorizedAccessException">La cartella non è scrivibile.</exception>
    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, Format(), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Regole comuni della riconferma (vedi docs/contratto-marshmellovpn.md, «La riconferma»).</summary>
public static class VpnReconfirm
{
    /// <summary>10.66.0.5/32 → 10.66.0.5 (vuoto se non è un indirizzo).</summary>
    public static string IpOnly(string? address)
    {
        var text = (address ?? "").Trim();
        int slash = text.IndexOf('/');
        var ip = slash >= 0 ? text[..slash] : text;
        return IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
               && ip.Split('.').Length == 4
            ? parsed.ToString()
            : "";
    }

    /// <summary>
    /// L'id con cui il server elenca un peer messo a mano in wg0.conf (<c>GET /v1/vpn/overview</c>):
    /// <c>wg-</c> e i primi 16 caratteri esadecimali minuscoli dello SHA-256 della chiave pubblica. Un PC elencato così non è
    /// di nessun account e non si riconferma mai.
    /// </summary>
    public static string ManualDeviceId(string publicKey)
        => "wg-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(publicKey)))[..16].ToLowerInvariant();

    /// <summary>
    /// Riscrive solo il valore di <c>Address</c> nella sezione [Interface] di un .conf, lasciando com'è tutto il resto (chiave,
    /// commenti, righe che il programma non usa). Null se la riga non c'è o ce n'è più di una.
    /// </summary>
    public static string? ReplaceAddress(string conf, string address)
    {
        var lines = conf.Split('\n');
        string section = "";
        int found = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            int hash = line.IndexOf('#');
            var content = (hash >= 0 ? line[..hash] : line).Trim();
            if (content.StartsWith('[') && content.EndsWith(']'))
            {
                section = content[1..^1].Trim().ToLowerInvariant();
                continue;
            }
            int eq = content.IndexOf('=');
            if (section != "interface" || eq <= 0 || !content[..eq].Trim().Equals("address", StringComparison.OrdinalIgnoreCase))
                continue;
            if (found >= 0)
                return null;
            found = i;
        }
        if (found < 0)
            return null;
        var old = lines[found];
        int at = old.IndexOf('=');
        var indent = old[..(old.Length - old.TrimStart().Length)];
        var key = old[..at].Trim();
        int commentAt = old.IndexOf('#', at);
        var comment = commentAt >= 0 ? " " + old[commentAt..].TrimEnd('\r') : "";
        var end = old.EndsWith('\r') ? "\r" : "";
        lines[found] = indent + key + " = " + address + comment + end;
        return string.Join('\n', lines);
    }

    /// <summary>Righe <c>nome=valore</c>; null se il testo è vuoto, troppo lungo o ha righe che non sono così.</summary>
    internal static Dictionary<string, string>? ReadLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024)
            return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0 || !values.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim()))
                return null;
        }
        return values;
    }

    /// <summary>Lo stesso account (server e utente, senza badare a maiuscole e barre finali).</summary>
    public static bool SameAccount(string serverA, string userA, string serverB, string userB)
    {
        try
        {
            return string.Equals(SyncHttp.NormalizeUrl(serverA), SyncHttp.NormalizeUrl(serverB), StringComparison.OrdinalIgnoreCase)
                   && SyncCrypto.NormalizeUser(userA) == SyncCrypto.NormalizeUser(userB);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
