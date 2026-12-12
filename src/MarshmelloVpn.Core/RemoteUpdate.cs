using System.Globalization;
using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>
/// «Aggiorna marshmelloVPN» da un altro dispositivo dello stesso account. Il comando viaggia come un file del trasferimento
/// file del server con il nome <see cref="FileName"/> (come i testi): non porta né programmi né istruzioni, chiede solo di
/// installare l'ultima versione pubblicata su GitHub, verificata con SHA256SUMS.txt come l'aggiornamento normale. Su Windows
/// l'icona lo riceve e lascia una richiesta (<see cref="RequestFileName"/>) che il servizio (SYSTEM) esegue senza UAC;
/// alla fine chi l'ha chiesto riceve un testo con l'esito. Le versioni vecchie lo vedono come un file qualsiasi.
/// </summary>
public static class RemoteUpdate
{
    public const string FileName = "aggiorna.mvpn.cmd";
    public const int MaxBytes = 1024;

    /// <summary>In %ProgramData%\RdpManagerVPN: la scrive l'icona, la esegue e la cancella il servizio.</summary>
    public const string RequestFileName = "aggiorna-richiesta.txt";

    /// <summary>In %ProgramData%\RdpManagerVPN: la scrive il servizio se l'aggiornamento non riesce (l'icona la legge).</summary>
    public const string FailedFileName = "aggiornamento-fallito.txt";

    /// <summary>In %ProgramData%\RdpManagerVPN: la scrive il servizio prima di avviare l'installer; il servizio nuovo riapre le icone.</summary>
    public const string ReopenFileName = "riapri-icone.txt";

    /// <summary>Nella cartella dei dati dell'utente: chi ha chiesto l'aggiornamento (per mandargli l'esito).</summary>
    public const string ReplyFileName = "aggiornamento-chiesto-da.txt";

    /// <summary>Una richiesta vale un giorno: con la VPN spenta il servizio la trova quando si riaccende.</summary>
    public static readonly TimeSpan RequestMaxAge = TimeSpan.FromDays(1);

    /// <summary>Il servizio nuovo riapre le icone solo se l'installer è partito da poco.</summary>
    public static readonly TimeSpan ReopenMaxAge = TimeSpan.FromMinutes(15);

    /// <summary>L'esito si manda solo se l'aggiornamento è di poco fa.</summary>
    public static readonly TimeSpan ReplyMaxAge = TimeSpan.FromHours(2);

    public static bool IsCommand(IncomingFile file) =>
        file.FileName.Equals(FileName, StringComparison.OrdinalIgnoreCase) && file.Size is >= 0 and <= MaxBytes;

    /// <summary>Il contenuto del comando: solo una riga leggibile (chi lo riceve non ne usa il contenuto).</summary>
    public static byte[] Body(string from) => new UTF8Encoding(false).GetBytes("aggiorna marshmelloVPN all'ultima versione (" + from + ")\n");

    // ── file di lavoro: «<istante UTC ISO>\n<testo>» ──

    public static string Stamp(DateTime nowUtc, string text = "") =>
        nowUtc.ToString("O", CultureInfo.InvariantCulture) + "\n" + text.Replace("\r", " ").Replace("\n", " ");

    /// <summary>Il testo della riga dopo l'istante, se il file è recente (al massimo <paramref name="maxAge"/>); altrimenti null.</summary>
    public static string? ReadStamp(string? content, DateTime nowUtc, TimeSpan maxAge)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;
        var parts = content.Split('\n', 2);
        if (!DateTime.TryParse(parts[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
            return null;
        var age = nowUtc - when.ToUniversalTime();
        if (age < TimeSpan.FromMinutes(-5) || age > maxAge)
            return null;
        return parts.Length > 1 ? parts[1].Trim() : "";
    }

    /// <summary>Chi ha chiesto e a quale versione: «dispositivo|versione».</summary>
    public static string ReplyText(string requester, Version target) => requester + "|" + target.ToString(3);

    public static (string Requester, Version Target)? ParseReply(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var i = text.LastIndexOf('|');
        if (i <= 0 || !Version.TryParse(text[(i + 1)..], out var v))
            return null;
        return (text[..i], v);
    }

    // ── testi ──

    public const string MenuText = "Aggiorna marshmelloVPN";
    public const string AllMenuText = "Aggiorna marshmelloVPN su tutti i dispositivi…";

    public static string SentText(string to) => $"Richiesta di aggiornamento inviata a {to}: quando ha finito ti risponde con un messaggio.";

    public static string SentAllText(int count) => count == 1
        ? "Richiesta di aggiornamento inviata a 1 dispositivo: ti risponde con un messaggio."
        : $"Richiesta di aggiornamento inviata a {count} dispositivi: ognuno ti risponde con un messaggio.";

    public static string AskAllText(int count) =>
        $"Chiedo a {count} dispositivi del tuo account di installare l'ultima versione di marshmelloVPN. Su ogni PC la VPN si ferma per qualche secondo; chi è spento lo farà alla prossima accensione. Procedo?";

    public static string StartingNotice(string from, Version target) =>
        $"{from} ha chiesto di aggiornare marshmelloVPN alla {target.ToString(3)}: la installo adesso, la VPN si ferma per qualche secondo.";

    public static string UpToDateReply(string me, Version current) => $"{me}: marshmelloVPN è già aggiornata ({current.ToString(3)}).";

    public static string UpdatedReply(string me, Version current) => $"{me}: marshmelloVPN aggiornata alla {current.ToString(3)}.";

    public static string FailedReply(string me, string why) => $"{me}: aggiornamento di marshmelloVPN non riuscito. {why}";

    public static string CheckFailedReply(string me, string why) => $"{me}: non riesco a controllare gli aggiornamenti di marshmelloVPN. {why}";
}
