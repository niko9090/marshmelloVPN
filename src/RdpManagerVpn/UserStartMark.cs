using System.Globalization;
using Microsoft.Win32;

namespace RdpManagerVpn;

/// <summary>
/// Il segno «acceso dall'utente» (<see cref="FileName"/> in %ProgramData%\RdpManagerVPN). Lo scrive il servizio quando
/// parte con «--manuale» («Connetti» dell'icona o della plancia, l'installazione che rimette il servizio come era) e lo
/// toglie quando lo si ferma (STOP: «Disconnetti», l'installazione che lo ferma prima di sostituire i file, sc stop) o
/// quando si spegne Windows. All'avvio del servizio un segno di questo stesso avvio di Windows vale come «--manuale»: dopo
/// un aggiornamento o un riavvio del servizio fatto da Windows (errore) la VPN torna accesa anche con «Avvia con Windows»
/// spento. Dopo il riavvio del PC il segno non vale più e conta di nuovo «Avvia con Windows». Lo possono scrivere solo
/// SYSTEM e gli amministratori (<see cref="ProtectedFile"/>): uno messo da un utente non vale.
/// </summary>
/// <param name="BootId">Il numero dell'avvio di Windows (si alza a ogni avvio), se si legge; null altrimenti.</param>
/// <param name="BootUtc">Quando è partito Windows: l'ora di adesso meno il tempo da allora.</param>
/// <param name="UptimeMs">Millisecondi dall'avvio di Windows (<see cref="Environment.TickCount64"/>).</param>
internal sealed record UserStartMark(uint? BootId, DateTime BootUtc, long UptimeMs)
{
    public const string FileName = "acceso-dall-utente.txt";
    public const int MaxFileBytes = 1024;

    /// <summary>
    /// Senza il numero dell'avvio, due ore di partenza di Windows più vicine di così sono lo stesso avvio. Poco: un riavvio
    /// rapido non deve sembrare lo stesso avvio. Se l'orologio di Windows si sposta di più il segno non vale, e conta
    /// «Avvia con Windows», come prima della 2.10.2.
    /// </summary>
    public static readonly TimeSpan BootTimeTolerance = TimeSpan.FromSeconds(30);

    /// <summary>L'avvio di Windows di adesso.</summary>
    public static UserStartMark Current() => At(ReadBootId(), DateTime.UtcNow, Environment.TickCount64);

    public static UserStartMark At(uint? bootId, DateTime nowUtc, long uptimeMs)
        => new(bootId, nowUtc - TimeSpan.FromMilliseconds(uptimeMs), uptimeMs);

    /// <summary>
    /// Vero se il segno è di questo stesso avvio di Windows (<paramref name="now"/>). Il tempo dall'avvio riparte da zero a
    /// ogni avvio: se adesso è minore, è un altro avvio. Poi decide il numero dell'avvio, se si legge in tutti e due; se no
    /// l'ora di partenza di Windows, con <see cref="BootTimeTolerance"/> di margine.
    /// </summary>
    public bool SameBoot(UserStartMark now)
    {
        if (now.UptimeMs < UptimeMs)
            return false;
        if (BootId is { } before && now.BootId is { } current)
            return before == current;
        return (now.BootUtc - BootUtc).Duration() <= BootTimeTolerance;
    }

    public string Format()
    {
        var lines = new List<string>
        {
            "avvio-windows=" + BootUtc.ToString("O", CultureInfo.InvariantCulture),
            "da-avvio-ms=" + UptimeMs.ToString(CultureInfo.InvariantCulture),
        };
        if (BootId is { } id)
            lines.Add("numero-avvio=" + id.ToString(CultureInfo.InvariantCulture));
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>Legge il segno; null se manca o è rovinato.</summary>
    public static UserStartMark? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = line.IndexOf('=');
            if (eq > 0)
                values[line[..eq]] = line[(eq + 1)..];
        }
        if (!values.TryGetValue("avvio-windows", out var boot)
            || !DateTime.TryParse(boot, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var bootUtc)
            || bootUtc.Kind != DateTimeKind.Utc
            || !values.TryGetValue("da-avvio-ms", out var up)
            || !long.TryParse(up, NumberStyles.None, CultureInfo.InvariantCulture, out var uptime))
            return null;
        uint? id = values.TryGetValue("numero-avvio", out var n) && uint.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
        return new UserStartMark(id, bootUtc, uptime);
    }

    /// <summary>
    /// Il numero dell'avvio di Windows (HKLM\...\Memory Management\PrefetchParameters, valore BootId: si alza a ogni
    /// avvio). Null se non c'è o non si legge: allora vale l'ora di partenza.
    /// </summary>
    private static uint? ReadBootId()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters");
            return key?.GetValue("BootId") is int value ? unchecked((uint)value) : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}

/// <summary>
/// Il file del segno «acceso dall'utente» (<see cref="UserStartMark"/>) per il servizio: lettura e scrittura protette,
/// e mai un'eccezione (un segno che non si scrive o non si legge vuol dire solo che conta «Avvia con Windows»).
/// </summary>
internal sealed class UserStartMarkFile(string path, Func<string, string?> read, Action<string, string> write,
    Func<UserStartMark> current, Action<string> log)
{
    /// <summary>Il file vero del servizio: si legge solo se nessun utente lo può cambiare.</summary>
    public static UserStartMarkFile ForService(string programData, Action<string> log) => new(
        Path.Combine(ClientPaths.DataDirectory(programData), UserStartMark.FileName),
        p => ProtectedFile.ReadTrusted(p, UserStartMark.MaxFileBytes),
        (p, text) => ProtectedFile.WriteAtomic(p, text, usersCanRead: true),
        UserStartMark.Current, log);

    /// <summary>
    /// All'avvio del servizio: con «--manuale» si scrive il segno; senza (aggiornamento, riavvio del servizio fatto da
    /// Windows dopo un errore) un segno di questo avvio di Windows vale come «--manuale», con una riga nel registro.
    /// Restituisce se il servizio parte come acceso dall'utente.
    /// </summary>
    public bool StartedByUser(bool manualArgument)
    {
        if (manualArgument)
        {
            Set();
            return true;
        }
        if (!IsSet())
            return false;
        log("Acceso dall'utente prima di questo avvio del servizio (aggiornamento o riavvio dopo un errore): accendo il tunnel come con «Connetti».");
        return true;
    }

    /// <summary>Il servizio parte con «--manuale»: si scrive il segno di questo avvio di Windows.</summary>
    public void Set()
    {
        try
        {
            write(path, current().Format());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log("Segno «acceso dall'utente» non salvato: " + ex.Message);
        }
    }

    /// <summary>
    /// Vero se c'è un segno valido di questo avvio di Windows. Un segno di un avvio di prima (il PC è stato riavviato)
    /// si cancella.
    /// </summary>
    public bool IsSet()
    {
        try
        {
            if (UserStartMark.Parse(read(path)) is not { } mark)
                return false;
            if (mark.SameBoot(current()))
                return true;
            Clear();
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Il servizio è stato fermato («Disconnetti», installazione, spegnimento di Windows): via il segno.</summary>
    public void Clear()
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("Segno «acceso dall'utente» non cancellato: " + ex.Message);
        }
    }
}
