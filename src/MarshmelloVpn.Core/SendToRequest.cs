using System.Globalization;
using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>
/// «Invia a → marshmelloVPN» di Esplora file: Windows avvia il programma con i percorsi scelti (<c>--invia file1 file2…</c>).
/// Quell'avvio lascia la richiesta in una cartella dell'utente e avvisa l'icona (già accesa, o che parte adesso), che
/// chiede a quale PC mandarli. Qui niente interfaccia: argomenti, richieste su disco, testi.
/// </summary>
public static class SendToRequest
{
    public const string Argument = "--invia";

    /// <summary>Il nome della voce nel menu «Invia a» (il collegamento nella cartella SendTo dell'utente).</summary>
    public const string ShortcutName = "marshmelloVPN.lnk";

    /// <summary>Una richiesta rimasta lì più di così (icona chiusa male) non si ripropone: aprirebbe una finestra a sorpresa.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>I percorsi dopo «--invia»; null se il comando non è questo, vuoto se è senza file.</summary>
    public static IReadOnlyList<string>? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !args[0].Equals(Argument, StringComparison.OrdinalIgnoreCase))
            return null;
        return args.Skip(1).Select(a => a.Trim().Trim('"')).Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Divide i percorsi in file che si possono inviare e resto (cartelle, file che non ci sono più).</summary>
    public static (IReadOnlyList<string> Files, IReadOnlyList<string> Skipped) Split(IEnumerable<string> paths, Func<string, bool>? isFile = null)
    {
        isFile ??= File.Exists;
        var files = new List<string>();
        var skipped = new List<string>();
        foreach (var p in paths)
            (isFile(p) ? files : skipped).Add(p);
        return (files, skipped);
    }

    public static string InboxFolder(string dataFolder) => Path.Combine(dataFolder, "invia");

    /// <summary>Scrive una richiesta (un percorso per riga), prima con un nome temporaneo: l'icona non la legge mai a metà.</summary>
    public static string Write(string inbox, IReadOnlyList<string> paths, DateTime? nowUtc = null)
    {
        Directory.CreateDirectory(inbox);
        var name = (nowUtc ?? DateTime.UtcNow).ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        var tmp = Path.Combine(inbox, name + ".tmp");
        var final = Path.Combine(inbox, name + ".txt");
        File.WriteAllLines(tmp, paths, new UTF8Encoding(false));
        File.Move(tmp, final);
        return final;
    }

    /// <summary>
    /// Legge e toglie le richieste in attesa, dalla più vecchia; quelle più vecchie di <see cref="MaxAge"/> si buttano.
    /// Mai un'eccezione: una richiesta che non si legge resta lì e scade.
    /// </summary>
    public static IReadOnlyList<string> TakeAll(string inbox, DateTime nowUtc, Func<string, DateTime>? writtenUtc = null)
    {
        writtenUtc ??= File.GetLastWriteTimeUtc;
        var paths = new List<string>();
        string[] requests;
        try
        {
            requests = Directory.Exists(inbox) ? Directory.GetFiles(inbox, "*.txt") : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return paths;
        }
        Array.Sort(requests, StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            try
            {
                bool fresh = nowUtc - writtenUtc(request) <= MaxAge;
                var lines = fresh ? File.ReadAllLines(request, Encoding.UTF8) : [];
                File.Delete(request);
                foreach (var line in lines)
                {
                    var p = line.Trim();
                    if (p.Length > 0 && !paths.Contains(p, StringComparer.OrdinalIgnoreCase))
                        paths.Add(p);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return paths;
    }

    /// <summary>I PC a cui si può mandare un file da qui: non questo PC, solo quelli dello stesso account; prima quelli accesi.</summary>
    public static IReadOnlyList<VpnDashboardRow> Targets(IEnumerable<VpnDashboardRow> rows, string myAddress, string username) =>
        rows.Where(r => PlanciaModel.SendBlockReason(r, myAddress, username) is null)
            .OrderByDescending(r => r.Connected).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public static string Heading(IReadOnlyList<string> files) =>
        files.Count == 1 ? $"Invia «{Path.GetFileName(files[0])}» a…" : $"Invia {files.Count} file a…";

    /// <summary>La riga di un PC nell'elenco: un PC spento riceve lo stesso, alla prossima accensione.</summary>
    public static string TargetText(VpnDashboardRow row) =>
        row.Connected ? row.Name : $"{row.Name}  (non collegato: lo riceve quando si accende)";

    public static string ProgressText(string fileName, int index, int count, string to) =>
        count == 1 ? $"Invio di «{fileName}» a {to}…" : $"Invio di «{fileName}» a {to} ({index} di {count})…";

    public static string DoneText(int sent, string to) =>
        sent == 1 ? $"File inviato a {to}: il PC deve accettarlo." : $"{sent} file inviati a {to}: il PC deve accettarli.";

    public const string OnlyFilesText = "Si possono inviare solo file (non cartelle): comprimi la cartella in uno .zip e invia quello.";

    public const string SignInText = "Per inviare file serve l'accesso all'account: apri la plancia e fai «Accedi…».";

    public const string NoTargetsText = "Non ci sono altri PC del tuo account nella rete a cui inviare file.";
}
