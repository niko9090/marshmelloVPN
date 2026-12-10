using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>
/// L'indirizzo del server nella sua rete (IP:porta) come lo pubblica il server adesso, in <c>GET v1/vpn/overview</c>
/// (<c>lanEndpoint</c>). L'icona lo scrive in <see cref="FileName"/> ogni volta che legge l'elenco dei PC; il servizio lo
/// rilegge e lo usa al posto del <c>LanEndpoint</c> salvato nel profilo. Così, se il server trasloca su un'altra macchina
/// della stessa rete, i PC già registrati lo seguono da soli: il profilo (con la chiave privata) non si riscrive.
/// Un valore sbagliato qui non fa danni: WireGuard riconosce il server dalla chiave, e se a quell'indirizzo non risponde
/// nessuno il servizio passa all'endpoint pubblico come sempre.
/// </summary>
public static class VpnServerLan
{
    /// <summary>Il file nella cartella dei dati del servizio (accanto a nomi.txt): una riga, <c>IP:porta</c>.</summary>
    public const string FileName = "endpoint-lan.txt";

    private const int MaxFileBytes = 256;

    /// <summary>L'indirizzo ripulito (<c>192.168.1.10:51820</c>), o vuoto se non è un IPv4 con la porta.</summary>
    public static string Normalize(string? text)
    {
        if (!WireGuardConfig.TryParseEndpoint(text, out var host, out var port) || !IPAddress.TryParse(host, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)
            || ip.ToString() != host) // solo la forma con i quattro numeri (non «192.168.1», che .NET leggerebbe come 192.168.0.1)
            return "";
        return ip + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Legge il file. Assente, troppo grande, illeggibile o con un valore non valido: vuoto (vale il profilo).</summary>
    public static string Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
                return "";
            return Normalize(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return "";
        }
    }

    /// <summary>
    /// Scrive l'indirizzo pubblicato dal server (solo se cambia, via file temporaneo). Vuoto o non valido: il file si toglie
    /// e torna a valere il profilo. Restituisce true se il file è cambiato.
    /// </summary>
    /// <exception cref="IOException">Il file è in uso: si riprova alla prossima lettura dell'elenco.</exception>
    /// <exception cref="UnauthorizedAccessException">La cartella non è scrivibile.</exception>
    public static bool Write(string path, string? published)
    {
        var value = Normalize(published);
        if (value.Length == 0)
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        var text = value + "\n";
        if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == text)
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return true;
    }
}
