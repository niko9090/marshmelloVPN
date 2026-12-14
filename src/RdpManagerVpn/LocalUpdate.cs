using System.Diagnostics;
using System.Security;
using MarshmelloVpn.Core;
using Microsoft.Win32;

namespace RdpManagerVpn;

/// <summary>Come si installa una versione nuova trovata da questo PC.</summary>
public enum LocalUpdateRoute
{
    /// <summary>
    /// Il servizio (SYSTEM) scarica, verifica con SHA256SUMS.txt e installa: niente UAC, niente finestre, niente domande.
    /// La richiesta è la stessa dell'aggiornamento chiesto da un altro dispositivo (<see cref="RemoteUpdate.RequestFileName"/>).
    /// </summary>
    Servizio,

    /// <summary>Servizio assente o troppo vecchio per le richieste: il percorso di prima (fumetto, «Installa adesso» con UAC).</summary>
    DiPrima,
}

/// <summary>Che cosa fa il controllo automatico quando c'è una versione nuova.</summary>
public enum AutoUpdateStep
{
    /// <summary>Lascia la richiesta al servizio.</summary>
    Chiedi,

    /// <summary>C'è un trasferimento di file in corso: si aspetta che finisca (l'installer chiude l'icona e lo interromperebbe).</summary>
    AspettaTrasferimenti,

    /// <summary>
    /// Il servizio è fermo (VPN spenta): si aspetta che si riaccenda. Accenderlo per aggiornare accenderebbe anche la VPN,
    /// e il controllo automatico non deve cambiare niente di quello che ha scelto l'utente.
    /// </summary>
    AspettaServizio,

    /// <summary>Un tentativo automatico c'è già stato nelle ultime 24 ore: mai riprovare a ripetizione.</summary>
    DopoUnGiorno,

    /// <summary>Senza il servizio adatto: il fumetto di prima, una volta per versione.</summary>
    DiPrima,
}

/// <summary>
/// L'aggiornamento senza domande (dalla 2.9.0): quando il controllo automatico trova una versione nuova, l'icona lascia la
/// richiesta al servizio come per l'aggiornamento chiesto da un altro dispositivo; il servizio installa e, ripartito, riapre
/// l'icona che dice solo «aggiornata alla X». Anche «Installa adesso» passa dal servizio. Senza servizio, o con un servizio
/// di prima della 2.6.0 (che le richieste non le conosce), resta il percorso di prima.
/// </summary>
internal static class LocalUpdate
{
    /// <summary>La prima versione del servizio che esegue <see cref="RemoteUpdate.RequestFileName"/>.</summary>
    public static readonly Version MinServiceVersion = new(2, 6, 0);

    /// <summary>Al massimo un tentativo automatico al giorno: se non riesce, si riprova domani, non a ripetizione.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromDays(1);

    /// <summary>Il servizio guarda le richieste ogni 2 secondi: se dopo questo tempo la richiesta è ancora lì, non la legge.</summary>
    public static readonly TimeSpan PickupTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Senza notizie dal servizio per tanto così, l'icona smette di aspettare (il servizio può andare avanti lo stesso).</summary>
    public static readonly TimeSpan SilenceTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Nella cartella dei dati dell'utente: quando c'è stato l'ultimo tentativo automatico (e di quale versione).</summary>
    public const string AttemptFileName = "aggiornamento-automatico.txt";

    public static LocalUpdateRoute Route(bool serviceInstalled, Version? serviceVersion) =>
        serviceInstalled && serviceVersion is { } v && v >= MinServiceVersion ? LocalUpdateRoute.Servizio : LocalUpdateRoute.DiPrima;

    public static AutoUpdateStep DecideAuto(LocalUpdateRoute route, bool serviceRunning, bool transfersActive, bool attemptedRecently) =>
        route == LocalUpdateRoute.DiPrima ? AutoUpdateStep.DiPrima
        : attemptedRecently ? AutoUpdateStep.DopoUnGiorno
        : transfersActive ? AutoUpdateStep.AspettaTrasferimenti
        : !serviceRunning ? AutoUpdateStep.AspettaServizio
        : AutoUpdateStep.Chiedi;

    /// <summary>
    /// Vero se un tentativo automatico non riuscito c'è stato nelle ultime 24 ore. Un tentativo verso una versione che ora
    /// gira già (<paramref name="current"/>) è riuscito e non conta: una versione ancora più nuova si installa subito.
    /// </summary>
    public static bool AttemptedRecently(string folder, DateTime nowUtc, Version current)
    {
        try
        {
            var path = Path.Combine(folder, AttemptFileName);
            return File.Exists(path)
                && RemoteUpdate.ReadStamp(File.ReadAllText(path), nowUtc, RetryAfter) is { } target
                && !(Version.TryParse(target, out var v) && v <= current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void RecordAttempt(string folder, DateTime nowUtc, Version target)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, AttemptFileName), RemoteUpdate.Stamp(nowUtc, target.ToString(3)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>L'eseguibile nella riga di comando di un servizio: «"C:\…\RdpManagerVpn.exe" --servizio» (anche senza virgolette).</summary>
    public static string? ExePathOf(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;
        var s = Environment.ExpandEnvironmentVariables(imagePath.Trim());
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : null;
        }
        var exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? s[..(exe + 4)] : s;
    }

    /// <summary>
    /// La versione del servizio installato, letta dal suo eseguibile (il registro dei servizi è leggibile da tutti). Di solito
    /// è la stessa dell'icona; è diversa solo se l'icona gira da un'altra cartella. Null se non si riesce a leggerla.
    /// </summary>
    public static Version? InstalledServiceVersion(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName);
            var exe = ExePathOf(key?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
            if (exe is null || !File.Exists(exe))
                return null;
            var info = FileVersionInfo.GetVersionInfo(exe);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        }
        catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Il passo del servizio, come lo mostra la plancia (la stessa striscia dell'aggiornamento di prima, senza UAC).</summary>
    public static UpdateStep? StepOf(RemoteUpdateStatus status, Version fallback)
    {
        var version = Version.TryParse(status.Version, out var v) ? v : fallback;
        return status.Phase switch
        {
            UpdatePhase.Controllo => new UpdateStep(UpdateStage.Controllo, 0, version),
            UpdatePhase.Scarico => new UpdateStep(UpdateStage.Scaricamento, status.Percent / 100.0, version),
            UpdatePhase.Verifica => new UpdateStep(UpdateStage.Verifica, 1, version),
            UpdatePhase.Installo => new UpdateStep(UpdateStage.Installazione, 1, version),
            _ => null,
        };
    }
}

internal enum ServiceUpdateEventKind { Niente, Passo, Installa, GiaAggiornata, NonRiuscito, NonLetta, Silenzio }

internal readonly record struct ServiceUpdateEvent(ServiceUpdateEventKind Kind, UpdateStep? Step = null, string Reason = "");

/// <summary>
/// Una richiesta lasciata al servizio da questo PC, e quello che il servizio risponde nei suoi file in
/// %ProgramData%\RdpManagerVPN (<see cref="RemoteUpdate.ProgressFileName"/>, <see cref="RemoteUpdate.FailedFileName"/>):
/// contano solo quelli scritti dopo la richiesta.
/// </summary>
internal sealed class ServiceUpdateWatch(string dataDirectory, DateTime requestedUtc, Version target, bool automatic)
{
    private string? _lastProgress;
    private DateTime? _lastNewsUtc;
    private bool _installing;

    public bool Automatic => automatic;
    public Version Target => target;
    public DateTime RequestedUtc => requestedUtc;

    /// <summary>Lascia la richiesta: «istante\nchi» (per l'automatico <see cref="RemoteUpdate.AutoRequester"/>).</summary>
    public static ServiceUpdateWatch? Request(string dataDirectory, DateTime nowUtc, Version target, bool automatic)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(Path.Combine(dataDirectory, RemoteUpdate.RequestFileName),
                RemoteUpdate.Stamp(nowUtc, automatic ? RemoteUpdate.AutoRequester : RemoteUpdate.LocalRequester));
            return new ServiceUpdateWatch(dataDirectory, nowUtc, target, automatic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Toglie la richiesta non ancora letta (il servizio non c'è): non deve partire più tardi, magari durante un trasferimento.</summary>
    public void Withdraw()
    {
        try
        {
            File.Delete(Path.Combine(dataDirectory, RemoteUpdate.RequestFileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Da chiamare ogni paio di secondi: la novità dal servizio, se ce n'è una.</summary>
    public ServiceUpdateEvent Poll(DateTime nowUtc)
    {
        try
        {
            var failed = Path.Combine(dataDirectory, RemoteUpdate.FailedFileName);
            if (WrittenAfterRequest(failed)
                && RemoteUpdate.ReadStamp(File.ReadAllText(failed), nowUtc, RemoteUpdate.ReplyMaxAge) is { } why)
                return new ServiceUpdateEvent(ServiceUpdateEventKind.NonRiuscito, Reason: why);

            var progress = Path.Combine(dataDirectory, RemoteUpdate.ProgressFileName);
            if (WrittenAfterRequest(progress))
            {
                var content = File.ReadAllText(progress);
                if (content != _lastProgress
                    && RemoteUpdate.ReadStamp(content, nowUtc, RemoteUpdate.ReplyMaxAge) is { } body
                    && RemoteUpdate.ParseStatus(body) is { } status)
                {
                    _lastProgress = content;
                    _lastNewsUtc = nowUtc;
                    switch (status.Phase)
                    {
                        case UpdatePhase.GiaAggiornata:
                            return new ServiceUpdateEvent(ServiceUpdateEventKind.GiaAggiornata);
                        case UpdatePhase.Errore:
                            return new ServiceUpdateEvent(ServiceUpdateEventKind.NonRiuscito, Reason: status.Text);
                        case UpdatePhase.Installo when !_installing:
                            _installing = true;
                            return new ServiceUpdateEvent(ServiceUpdateEventKind.Installa, LocalUpdate.StepOf(status, target));
                    }
                    if (LocalUpdate.StepOf(status, target) is { } step)
                        return new ServiceUpdateEvent(ServiceUpdateEventKind.Passo, step);
                }
            }

            if (File.Exists(Path.Combine(dataDirectory, RemoteUpdate.RequestFileName)))
                return nowUtc - requestedUtc > LocalUpdate.PickupTimeout
                    ? new ServiceUpdateEvent(ServiceUpdateEventKind.NonLetta)
                    : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default; // il servizio sta scrivendo: al giro dopo
        }
        return !_installing && nowUtc - (_lastNewsUtc ?? requestedUtc) > LocalUpdate.SilenceTimeout
            ? new ServiceUpdateEvent(ServiceUpdateEventKind.Silenzio)
            : default;
    }

    private bool WrittenAfterRequest(string path) => File.Exists(path) && File.GetLastWriteTimeUtc(path) >= requestedUtc;
}
