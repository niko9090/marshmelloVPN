using System.Diagnostics;

namespace RdpManagerVpn;

/// <summary>
/// Avvio dell'installer di un aggiornamento con una cartella temporanea propria. La prima parte dell'installer di Inno Setup
/// (il «loader») estrae il motore dell'installazione in %TEMP% e lo esegue da lì: su alcuni PC un antivirus lo vieta e
/// l'installer si ferma con «Impossibile eseguire un file nella cartella temporanea… Errore 5: Accesso negato». Accanto al
/// file scaricato invece eseguire è permesso (il loader parte da lì), quindi l'installer riceve TMP e TEMP che puntano a una
/// cartella nuova accanto a sé.
/// Con UAC le variabili d'ambiente non arrivano al processo elevato: si avvia elevato questo programma con
/// <c>--esegui-installer &lt;installer&gt; &lt;argomenti&gt;</c>, che imposta la cartella e avvia l'installer senza aspettarlo
/// (l'installer chiude tutti i processi di marshmelloVPN, compreso questo).
/// </summary>
public static class ElevatedInstaller
{
    public const string Argument = "--esegui-installer";

    /// <summary>Inizio del nome delle cartelle temporanee create accanto all'installer.</summary>
    public const string FolderPrefix = "tmp-installer-";

    /// <summary>Codice di uscita con argomenti non validi (ERROR_INVALID_PARAMETER).</summary>
    public const int InvalidArguments = 87;

    /// <summary>Codice di uscita se l'installer non c'è (ERROR_FILE_NOT_FOUND).</summary>
    public const int InstallerNotFound = 2;

    public static bool IsMode(IReadOnlyList<string> args) =>
        args.Count > 0 && string.Equals(args[0], Argument, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// La riga di comando della modalità. Percorso e argomenti vanno ciascuno tra virgolette: non possono contenerne (un
    /// percorso di Windows non ne ha mai) né finire con «\», che altrimenti toglierebbe la virgoletta finale.
    /// </summary>
    public static string BuildArguments(string installerPath, string arguments)
    {
        if (!IsValid(installerPath, arguments))
            throw new ArgumentException("Percorso o argomenti dell'installer non validi per la modalità elevata.");
        return $"{Argument} \"{installerPath}\" \"{arguments}\"";
    }

    /// <summary>L'avvio con UAC di <paramref name="selfExe"/> (questo programma) in modalità installer.</summary>
    public static ProcessStartInfo ElevatedStartInfo(string selfExe, string installerPath, string arguments) =>
        new(selfExe, BuildArguments(installerPath, arguments))
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(installerPath))!,
        };

    public static bool TryParse(IReadOnlyList<string> args, out string installerPath, out string arguments)
    {
        installerPath = arguments = "";
        if (args.Count != 3 || !IsMode(args) || !IsValid(args[1], args[2]))
            return false;
        installerPath = args[1];
        arguments = args[2];
        return true;
    }

    /// <summary>La modalità elevata: avvia l'installer con la sua cartella temporanea e restituisce 0 se è partito.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        if (!TryParse(args, out var installer, out var arguments))
            return InvalidArguments;
        if (!File.Exists(installer))
            return InstallerNotFound;
        using var p = Start(installer, arguments);
        return 0;
    }

    /// <summary>
    /// Avvia l'installer con TMP e TEMP in una cartella nuova accanto a sé (dopo aver tolto quelle rimaste dagli aggiornamenti
    /// precedenti, che non si possono cancellare subito perché l'installer gira ancora quando questo processo esce).
    /// </summary>
    public static Process Start(string installerPath, string arguments)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(installerPath))!;
        CleanStale(dir);
        var tmp = Directory.CreateDirectory(Path.Combine(dir, FolderPrefix + Guid.NewGuid().ToString("N")[..12])).FullName;
        var psi = new ProcessStartInfo(installerPath, arguments) { UseShellExecute = false, WorkingDirectory = dir };
        psi.Environment["TMP"] = tmp;
        psi.Environment["TEMP"] = tmp;
        return Process.Start(psi) ?? throw new IOException("Installer non avviato: " + installerPath);
    }

    /// <summary>Cancella le cartelle temporanee rimaste in <paramref name="dir"/> (quelle ancora in uso restano).</summary>
    public static void CleanStale(string dir)
    {
        if (!Directory.Exists(dir))
            return;
        foreach (var old in Directory.GetDirectories(dir, FolderPrefix + "*"))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsValid(string installerPath, string arguments) =>
        !string.IsNullOrWhiteSpace(installerPath)
        && Path.IsPathFullyQualified(installerPath)
        && installerPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !installerPath.Contains('"')
        && !arguments.Contains('"')
        && !arguments.EndsWith('\\');
}
