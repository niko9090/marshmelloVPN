using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarshmelloVpn.Core;

/// <summary>Una rete locale di un PC: la riconosce l'indirizzo fisico del router (lo stesso router = la stessa rete).</summary>
public sealed record PeerNetwork
{
    /// <summary>Chi identifica la rete: «router:AA-BB-…» (indirizzo fisico del router) o, se non si sa, «rete:192.168.1.0/24@192.168.1.1».</summary>
    public string Id { get; init; } = "";
    /// <summary>Rete IPv4 con prefisso (per esempio 192.168.1.0/24).</summary>
    public string Subnet { get; init; } = "";
    public string Gateway { get; init; } = "";
}

/// <summary>Ciò che un PC dice di sé agli altri PC della VPN: come svegliarlo e in quali reti locali si trova.</summary>
public sealed record PeerInfo
{
    public string Name { get; init; } = "";
    /// <summary>Schede di rete fisiche (prima quelle via cavo): il «pacchetto magico» per accenderlo va a questi indirizzi.</summary>
    public IReadOnlyList<string> Macs { get; init; } = [];
    public IReadOnlyList<PeerNetwork> Networks { get; init; } = [];
}

/// <summary>
/// Messaggi fra il servizio di marshmelloVPN dei PC (UDP <see cref="PeerProtocol.Port"/>, solo sull'indirizzo VPN):
/// «info» (chi sei, in che rete sei, come ti accendo) e «accendi» (manda il pacchetto magico nella tua rete).
/// </summary>
public sealed record PeerMessage
{
    public int V { get; init; } = PeerProtocol.Version;
    /// <summary>«info» o «accendi» (domande); le risposte hanno lo stesso valore.</summary>
    public string Op { get; init; } = "";
    /// <summary>Numero della domanda, ripetuto nella risposta.</summary>
    public string Id { get; init; } = "";
    /// <summary>Accendi: gli indirizzi fisici del PC da svegliare.</summary>
    public IReadOnlyList<string>? Macs { get; init; }
    /// <summary>Risposta a «info».</summary>
    public PeerInfo? Info { get; init; }
    /// <summary>Risposta a «accendi»: quanti pacchetti sono partiti.</summary>
    public int Sent { get; init; }
    /// <summary>Risposta: errore leggibile (vuoto se è andata bene).</summary>
    public string Error { get; init; } = "";
}

public static class PeerProtocol
{
    public const int Port = 51830;
    public const int Version = 1;
    public const int MaxDatagram = 4096;
    public const int MaxMacs = 8;
    public const string OpInfo = "info";
    public const string OpWake = "accendi";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Encode(PeerMessage message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > MaxDatagram)
            throw new InvalidOperationException("Messaggio troppo lungo.");
        return bytes;
    }

    /// <summary>Null se il pacchetto non è un messaggio valido (troppo lungo, rovinato, versione diversa, numero mancante).</summary>
    public static PeerMessage? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > MaxDatagram)
            return null;
        try
        {
            var m = JsonSerializer.Deserialize<PeerMessage>(data, Json);
            return m is { V: Version } && m.Id.Length is > 0 and <= 64 && m.Op is OpInfo or OpWake ? m : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Indirizzo fisico in forma «AA-BB-CC-DD-EE-FF» (accetta anche «:» o niente separatori); null se non è un indirizzo
    /// valido per il risveglio (tutto zero, broadcast o multicast).
    /// </summary>
    public static string? NormalizeMac(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var hex = new string(text.Where(Uri.IsHexDigit).ToArray());
        var rest = new string(text.Where(c => !Uri.IsHexDigit(c)).ToArray());
        if (hex.Length != 12 || rest.Any(c => c is not ('-' or ':' or ' ' or '.')))
            return null;
        var bytes = Convert.FromHexString(hex);
        if (bytes.All(b => b == 0) || bytes.All(b => b == 0xFF) || (bytes[0] & 1) == 1)
            return null;
        return string.Join("-", bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
    }

    public static string? NormalizeMac(byte[]? bytes) =>
        bytes is { Length: 6 } ? NormalizeMac(Convert.ToHexString(bytes)) : null;

    /// <summary>Il «pacchetto magico» del Wake-on-LAN: 6 byte 0xFF e poi 16 volte l'indirizzo fisico.</summary>
    public static byte[] MagicPacket(string mac)
    {
        var normalized = NormalizeMac(mac) ?? throw new ArgumentException("Indirizzo fisico non valido.", nameof(mac));
        var m = Convert.FromHexString(normalized.Replace("-", ""));
        var packet = new byte[6 + 16 * 6];
        for (int i = 0; i < 6; i++)
            packet[i] = 0xFF;
        for (int i = 0; i < 16; i++)
            m.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    /// <summary>L'indirizzo broadcast di una rete (per esempio 192.168.1.255 per 192.168.1.0/24).</summary>
    public static IPAddress Broadcast(IPAddress address, int prefix)
    {
        var b = address.GetAddressBytes();
        for (int i = 0; i < 4; i++)
        {
            int bits = Math.Clamp(prefix - i * 8, 0, 8);
            b[i] |= (byte)~(0xFF << (8 - bits));
        }
        return new IPAddress(b);
    }

    /// <summary>Identificativo di una rete: il router per indirizzo fisico se si sa, altrimenti rete e router per indirizzo IP.</summary>
    public static string NetworkId(string subnet, string gateway, string? gatewayMac) =>
        NormalizeMac(gatewayMac) is { } mac ? "router:" + mac : $"rete:{subnet}@{gateway}";
}

/// <summary>Un PC della VPN acceso, con ciò che si sa di lui (null se non ha risposto).</summary>
public sealed record WakeRelayCandidate(string Name, string Address, PeerInfo? Info);

/// <summary>Chi può accendere un PC spento: un PC acceso della VPN che si trova nella sua stessa rete locale.</summary>
public static class WakePlanner
{
    /// <summary>Le reti in comune fra due PC (per identificativo del router).</summary>
    public static bool SameNetwork(PeerInfo a, PeerInfo b) =>
        a.Networks.Any(x => x.Id.Length > 0 && b.Networks.Any(y => string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase)));

    /// <summary>I PC accesi nella stessa rete del PC da accendere (prima quelli con la rete riconosciuta dal router).</summary>
    public static IReadOnlyList<WakeRelayCandidate> Relays(PeerInfo target, IEnumerable<WakeRelayCandidate> online) =>
        online.Where(c => c.Info is { } info && !string.Equals(info.Name, target.Name, StringComparison.OrdinalIgnoreCase) && SameNetwork(target, info))
            .OrderByDescending(c => c.Info!.Networks.Any(n => n.Id.StartsWith("router:", StringComparison.Ordinal)
                                                              && target.Networks.Any(t => t.Id == n.Id)))
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Se si può provare ad accenderlo: si conosce almeno un indirizzo fisico.</summary>
    public static bool CanWake(PeerInfo? target) => target is { Macs.Count: > 0 };

    public static string NoRelayText(string name) =>
        $"Nessun PC acceso con marshmelloVPN si trova nella stessa rete di {name}: per accenderlo da lontano serve un PC già acceso lì (anche un altro PC dell'ufficio o di casa).";

    public static string UnknownText(string name) =>
        $"Non so ancora come accendere {name}: marshmelloVPN lo impara la prima volta che lo vede acceso con la plancia aperta (o con l'icona attiva).";

    public static string SentText(string name, string relay) =>
        $"Ho chiesto a {relay} di accendere {name}. Se il PC ha il Wake-on-LAN attivo (nel BIOS e nella scheda di rete), tra un minuto o due compare in linea.";

    public static string SentLocallyText(string name) =>
        $"Pacchetto di accensione mandato a {name} da questo PC (siete nella stessa rete). Se ha il Wake-on-LAN attivo, tra un minuto o due compare in linea.";
}

/// <summary>Ciò che questo PC sa degli altri PC della VPN (per accenderli quando sono spenti): salvato fra un avvio e l'altro.</summary>
public sealed class KnownPeers
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Dictionary<string, KnownPeer> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _path;

    public sealed record KnownPeer(string Address, PeerInfo Info, DateTimeOffset SeenUtc);

    public KnownPeers(string? path = null)
    {
        _path = path;
        if (path is null || !File.Exists(path))
            return;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, KnownPeer>>(File.ReadAllText(path, Encoding.UTF8), Json);
            foreach (var (name, peer) in saved ?? [])
                if (peer?.Info is not null)
                    _peers[name] = peer;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // file rovinato: si ricomincia (si reimpara alla prossima occhiata)
        }
    }

    public PeerInfo? Find(string name) => _peers.TryGetValue(name, out var p) ? p.Info : null;

    public DateTimeOffset? SeenUtc(string name) => _peers.TryGetValue(name, out var p) ? p.SeenUtc : null;

    /// <summary>Aggiorna ciò che si sa di un PC; true se è cambiato qualcosa di utile (indirizzi fisici o reti).</summary>
    public bool Remember(string name, string address, PeerInfo info, DateTimeOffset nowUtc)
    {
        var clean = info with
        {
            Name = name,
            Macs = info.Macs.Select(m => PeerProtocol.NormalizeMac(m)).OfType<string>().Distinct().Take(PeerProtocol.MaxMacs).ToList(),
            Networks = info.Networks.Where(n => n.Id.Length is > 0 and <= 120).Take(16).ToList(),
        };
        bool changed = !_peers.TryGetValue(name, out var old) || old.Address != address
                       || !old.Info.Macs.SequenceEqual(clean.Macs) || !old.Info.Networks.SequenceEqual(clean.Networks);
        _peers[name] = new KnownPeer(address, clean, nowUtc);
        return changed;
    }

    public void Save()
    {
        if (_path is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_peers, Json), Encoding.UTF8);
        File.Move(tmp, _path, overwrite: true);
    }
}
