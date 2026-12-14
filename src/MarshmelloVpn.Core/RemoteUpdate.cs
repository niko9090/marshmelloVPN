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
public enum UpdatePhase { Controllo, Scarico, Verifica, Installo, Conferma, Fatto, GiaAggiornata, Errore }

/// <summary>A che punto è l'aggiornamento di un altro dispositivo (ricevuto come <see cref="RemoteUpdate.StatusFileName"/>).</summary>
public sealed record RemoteUpdateStatus(UpdatePhase Phase, int Percent, string Version, string Text = "");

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

    /// <summary>
    /// Chi ha chiesto, nella richiesta lasciata dall'icona dello stesso PC: il controllo automatico (dalla 2.9.0 la versione
    /// nuova si installa da sola, senza domande) o «Installa adesso». Per le altre richieste è il nome del dispositivo.
    /// </summary>
    public const string AutoRequester = "@automatico", LocalRequester = "@installa-adesso";

    /// <summary>Per il registro del servizio: «aggiornamento automatico», «"Installa adesso"», «aggiornamento chiesto da X».</summary>
    public static string RequesterText(string who) => who switch
    {
        AutoRequester => "aggiornamento automatico",
        LocalRequester => "aggiornamento chiesto con «Installa adesso»",
        "" => "aggiornamento chiesto da un altro dispositivo",
        _ => "aggiornamento chiesto da " + who,
    };

    /// <summary>Una richiesta vale un giorno: con la VPN spenta il servizio la trova quando si riaccende.</summary>
    public static readonly TimeSpan RequestMaxAge = TimeSpan.FromDays(1);

    /// <summary>Il servizio nuovo riapre le icone solo se l'installer è partito da poco.</summary>
    public static readonly TimeSpan ReopenMaxAge = TimeSpan.FromMinutes(15);

    /// <summary>L'esito si manda solo se l'aggiornamento è di poco fa.</summary>
    public static readonly TimeSpan ReplyMaxAge = TimeSpan.FromHours(2);

    public static bool IsCommand(IncomingFile file) =>
        file.FileName.Equals(FileName, StringComparison.OrdinalIgnoreCase) && file.Size is >= 0 and <= MaxBytes;

    // ── avanzamento: il dispositivo che si aggiorna lo manda a chi l'ha chiesto («fase|percento|versione|testo») ──

    /// <summary>Un passo dell'aggiornamento, mandato a chi l'ha chiesto (che lo mostra con una barra).</summary>
    public const string StatusFileName = "aggiorna-stato.mvpn";

    /// <summary>In %ProgramData%\RdpManagerVPN: il servizio ci scrive a che punto è (l'icona lo inoltra).</summary>
    public const string ProgressFileName = "aggiornamento-stato.txt";

    public static bool IsStatus(IncomingFile file) =>
        file.FileName.Equals(StatusFileName, StringComparison.OrdinalIgnoreCase) && file.Size is >= 0 and <= MaxBytes;

    /// <summary>Comando o avanzamento: file di servizio, non vanno né salvati né mostrati come testi.</summary>
    public static bool IsControl(IncomingFile file) => IsCommand(file) || IsStatus(file);

    public static string StatusBody(UpdatePhase phase, int percent, string version, string text = "") =>
        string.Join('|', PhaseCode(phase), Math.Clamp(percent, 0, 100).ToString(CultureInfo.InvariantCulture), version,
            text.Replace("\r", " ").Replace("\n", " "));

    public static RemoteUpdateStatus? ParseStatus(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        var p = body.Trim().Split('|', 4);
        if (p.Length < 3 || PhaseOf(p[0]) is not { } phase || !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pct))
            return null;
        return new RemoteUpdateStatus(phase, Math.Clamp(pct, 0, 100), p[2], p.Length > 3 ? p[3] : "");
    }

    private static string PhaseCode(UpdatePhase p) => p switch
    {
        UpdatePhase.Controllo => "controllo",
        UpdatePhase.Scarico => "scarico",
        UpdatePhase.Verifica => "verifica",
        UpdatePhase.Installo => "installo",
        UpdatePhase.Conferma => "conferma",
        UpdatePhase.Fatto => "fatto",
        UpdatePhase.GiaAggiornata => "gia",
        _ => "errore",
    };

    private static UpdatePhase? PhaseOf(string code) => code.Trim() switch
    {
        "controllo" => UpdatePhase.Controllo,
        "scarico" => UpdatePhase.Scarico,
        "verifica" => UpdatePhase.Verifica,
        "installo" => UpdatePhase.Installo,
        "conferma" => UpdatePhase.Conferma,
        "fatto" => UpdatePhase.Fatto,
        "gia" => UpdatePhase.GiaAggiornata,
        "errore" => UpdatePhase.Errore,
        _ => null,
    };

    /// <summary>La riga della barra: «Scarico la 2.6.0… 45%», «Gira la 2.6.0», ecc.</summary>
    public static string StatusLine(RemoteUpdateStatus s) => s.Phase switch
    {
        UpdatePhase.Controllo => "Controllo l'ultima versione…",
        UpdatePhase.Scarico => $"Scarico la {s.Version}… {s.Percent}%",
        UpdatePhase.Verifica => $"Verifico l'impronta della {s.Version}…",
        UpdatePhase.Installo => $"Installo la {s.Version} (la VPN si ferma qualche secondo)…",
        UpdatePhase.Conferma => $"La {s.Version} è pronta: Android chiede un tocco sul telefono.",
        UpdatePhase.Fatto => $"Fatto: gira la {s.Version}.",
        UpdatePhase.GiaAggiornata => $"Già aggiornata: gira la {s.Version}.",
        _ => "Non riuscito" + (s.Text.Length > 0 ? ": " + s.Text : "."),
    };

    /// <summary>Quanto è piena la barra: lo scaricamento è la parte lunga (5-85%), poi verifica e installazione.</summary>
    public static int Overall(RemoteUpdateStatus s) => s.Phase switch
    {
        UpdatePhase.Controllo => 2,
        UpdatePhase.Scarico => 5 + s.Percent * 80 / 100,
        UpdatePhase.Verifica => 88,
        UpdatePhase.Installo => 93,
        UpdatePhase.Conferma => 95,
        _ => 100,
    };

    public static bool IsFinal(UpdatePhase p) => p is UpdatePhase.Fatto or UpdatePhase.GiaAggiornata or UpdatePhase.Errore or UpdatePhase.Conferma;

    /// <summary>Il passo dello scaricamento si manda solo ogni 10% (sono messaggi sul server).</summary>
    public static bool WorthSending(RemoteUpdateStatus? last, RemoteUpdateStatus now) =>
        last is null || last.Phase != now.Phase || last.Version != now.Version || now.Percent / 10 != last.Percent / 10;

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

    /// <summary>Comando arrivato con un trasferimento di file in corso: si installa quando finisce (l'installer chiude l'icona).</summary>
    public static string WaitingNotice(string from, Version target) =>
        $"{from} ha chiesto di aggiornare marshmelloVPN alla {target.ToString(3)}: la installo appena finiscono i trasferimenti di file in corso.";

    public static string UpToDateReply(string me, Version current) => $"{me}: marshmelloVPN è già aggiornata ({current.ToString(3)}).";

    public static string UpdatedReply(string me, Version current) => $"{me}: marshmelloVPN aggiornata alla {current.ToString(3)}.";

    public static string FailedReply(string me, string why) => $"{me}: aggiornamento di marshmelloVPN non riuscito. {why}";

    public static string CheckFailedReply(string me, string why) => $"{me}: non riesco a controllare gli aggiornamenti di marshmelloVPN. {why}";
}
