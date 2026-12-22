using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MarshmelloVpn.Core;

/// <summary>Le regole della plancia di marshmelloVPN che non dipendono dalla finestra (si provano da sole).</summary>
public static class PlanciaModel
{
    /// <summary>La riga è questo PC: stesso indirizzo VPN del profilo.</summary>
    public static bool IsThisPc(VpnDashboardRow row, string myAddress) =>
        myAddress.Length > 0 && string.Equals(row.Address, myAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Il nome di questo PC nella VPN (serve al server per lo scambio di file): quello del PC dell'account con l'indirizzo del
    /// profilo; se non c'è, il nome del computer come lo registra la VPN. Dai PC del proprio account (<c>GET v1/vpn/devices</c>,
    /// pubblico): dalla 2.10.2 non dipende dall'elenco di tutta la rete, che si legge solo con la VPN accesa. L'indirizzo
    /// vale con o senza «/32».
    /// </summary>
    public static string DeviceName(IEnumerable<VpnAccountDevice> mine, string myAddress, string machineName)
    {
        var bare = VpnDashboardModel.StripMask(myAddress ?? "");
        return (bare.Length > 0 ? mine.FirstOrDefault(d => string.Equals(d.Address, bare, StringComparison.OrdinalIgnoreCase))?.Name : null)
               is { Length: > 0 } name ? name : VpnProvisioning.SafeName(machineName);
    }

    /// <summary>
    /// La riga di questo PC come la si vede da qui: in linea quando la VPN di questo PC è collegata (il server lo saprebbe
    /// solo al prossimo contatto, e da qui lo si sa già); altrimenti <paramref name="notHereText"/>, il perché con le parole
    /// di Android («VPN spenta», «Mi collego…», «Non collegato: il server non risponde»…). Le altre righe restano come le dà
    /// il server.
    /// </summary>
    public static IReadOnlyList<VpnDashboardRow> WithThisPc(IEnumerable<VpnDashboardRow> rows, string myAddress, bool tunnelOn,
        string notHereText = "VPN spenta") =>
        rows.Select(r => IsThisPc(r, myAddress)
            ? r with { Connected = tunnelOn, StateText = tunnelOn ? "In linea · sei qui" : notHereText, LastContactText = tunnelOn ? "adesso" : r.LastContactText }
            : r).ToList();

    /// <summary>Si può rinominare (o togliere) solo un PC del proprio account; con un server vecchio (senza proprietario) no.</summary>
    public static bool IsMine(VpnDashboardRow row, string username) =>
        username.Length > 0 && row.Owner is { Length: > 0 } owner && string.Equals(owner, username, StringComparison.OrdinalIgnoreCase);

    /// <summary>Si toglie dalla rete solo un PC del proprio account, spento e diverso da questo (un PC vecchio rimasto nell'elenco).</summary>
    public static bool CanRemove(VpnDashboardRow row, string myAddress, string username) =>
        IsMine(row, username) && !row.Connected && !IsThisPc(row, myAddress);

    /// <summary>Le stesse regole del server per il nome di un PC: da 1 a 64 caratteri tra lettere, cifre, spazio e . _ -</summary>
    public static bool ValidDeviceName(string? name) =>
        name is { Length: >= 1 and <= 64 } && name.Trim() == name && name.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or ' ' or '-');

    /// <summary>Il messaggio per un rinomina non riuscito (codice d'errore del server).</summary>
    public static string RenameError(string code, string serverMessage, string newName) => code switch
    {
        "name_taken" => $"C'è già un PC che si chiama «{newName}» nel tuo account. Se è un PC vecchio che non usi più, toglilo prima dalla rete (clic destro → «Togli dalla rete…»).",
        "invalid_name" => "Nome non valido: usa da 1 a 64 caratteri tra lettere senza accenti, cifre, spazio e . _ -",
        "not_found" => "Questo PC non è (più) nel tuo account: aggiorna l'elenco.",
        _ => "Il PC non si è rinominato: " + serverMessage,
    };

    /// <summary>Questo PC prima, poi quelli in linea, poi per nome.</summary>
    public static IReadOnlyList<VpnDashboardRow> Ordered(IEnumerable<VpnDashboardRow> rows, string myAddress) =>
        rows.OrderByDescending(r => IsThisPc(r, myAddress))
            .ThenByDescending(r => r.Connected)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    /// <summary>Perché a questo PC non si può inviare un file (null = si può).</summary>
    public static string? SendBlockReason(VpnDashboardRow row, string myAddress, string username)
    {
        if (IsThisPc(row, myAddress))
            return "È questo PC: scegli un altro PC della rete.";
        if (row.Owner is { Length: > 0 } owner && username.Length > 0 && !string.Equals(owner, username, StringComparison.OrdinalIgnoreCase))
            return $"Questo PC è dell'account «{owner}»: i file si scambiano solo fra i PC dello stesso account ({username}).";
        return null;
    }

    /// <summary>Tempo trascorso in parole: «adesso», «45 secondi fa», «3 minuti fa», «2 ore fa», «5 giorni fa».</summary>
    public static string Ago(TimeSpan age)
    {
        if (age < TimeSpan.FromSeconds(5))
            return "adesso";
        if (age < TimeSpan.FromMinutes(1))
            return $"{(int)age.TotalSeconds} secondi fa";
        if (age < TimeSpan.FromHours(1))
            return Plural((int)age.TotalMinutes, "minuto", "minuti") + " fa";
        if (age < TimeSpan.FromDays(1))
            return Plural((int)age.TotalHours, "ora", "ore") + " fa";
        return Plural((int)age.TotalDays, "giorno", "giorni") + " fa";
    }

    /// <summary>Durata breve: «40 secondi», «12 minuti», «3 ore e 5 minuti», «2 giorni e 4 ore».</summary>
    public static string Duration(TimeSpan d)
    {
        if (d < TimeSpan.FromMinutes(1))
            return Plural(Math.Max(0, (int)d.TotalSeconds), "secondo", "secondi");
        if (d < TimeSpan.FromHours(1))
            return Plural((int)d.TotalMinutes, "minuto", "minuti");
        if (d < TimeSpan.FromDays(1))
            return d.Minutes == 0 ? Plural((int)d.TotalHours, "ora", "ore") : $"{Plural((int)d.TotalHours, "ora", "ore")} e {Plural(d.Minutes, "minuto", "minuti")}";
        return d.Hours == 0 ? Plural((int)d.TotalDays, "giorno", "giorni") : $"{Plural((int)d.TotalDays, "giorno", "giorni")} e {Plural(d.Hours, "ora", "ore")}";
    }

    private static string Plural(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    public static string FormatBytes(ulong bytes) => VpnFileModel.FormatSize(bytes > long.MaxValue ? long.MaxValue : (long)bytes);

    public static string ProbeText(PeerProbeResult r) => r switch
    {
        { RdpOpen: true } => $"Raggiungibile: il desktop remoto risponde ({Ms(r.RdpMs)}).",
        { PingOk: true } => $"Risponde ({Ms(r.PingMs)}), ma il desktop remoto non è attivo o lo blocca il firewall.",
        _ => "Non raggiungibile adesso: il PC è spento, non è collegato alla VPN o non risponde.",
    };

    private static string Ms(long? ms) => ms is { } v ? (v < 1 ? "meno di 1 ms" : v.ToString(CultureInfo.InvariantCulture) + " ms") : "—";
}

/// <summary>Esito di «Verifica collegamento»: risposta al ping e porta del desktop remoto (3389).</summary>
public sealed record PeerProbeResult(bool PingOk, long? PingMs, bool RdpOpen, long? RdpMs);

/// <summary>«Verifica collegamento»: ping e prova della porta del desktop remoto, insieme, con un tempo massimo.</summary>
public static class PeerProbe
{
    public const int RdpPort = 3389;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static async Task<PeerProbeResult> ProbeAsync(string address, CancellationToken ct = default)
    {
        var ping = PingAsync(address);
        var rdp = ConnectAsync(address, RdpPort, ct);
        await Task.WhenAll(ping, rdp);
        return new PeerProbeResult(ping.Result is not null, ping.Result, rdp.Result is not null, rdp.Result);
    }

    private static async Task<long?> PingAsync(string address)
    {
        try
        {
            using var p = new Ping();
            var reply = await p.SendPingAsync(address, (int)Timeout.TotalMilliseconds);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Millisecondi per aprire la connessione TCP, o null se non si apre entro <see cref="Timeout"/>.</summary>
    public static async Task<long?> ConnectAsync(string address, int port, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        using var client = new TcpClient();
        var sw = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(address, port, cts.Token);
            return sw.ElapsedMilliseconds;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return null;
        }
    }
}
