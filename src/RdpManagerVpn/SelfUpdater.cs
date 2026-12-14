using System.ComponentModel;
using System.Diagnostics;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>Avvia l'installer scaricato con i diritti di amministratore (nella versione vera: UAC, verbo «runas»).</summary>
public interface IInstallerLauncher
{
    /// <summary>Avvia senza aspettare; false se l'utente rifiuta l'autorizzazione.</summary>
    bool Launch(string path, string arguments);
}

/// <summary>
/// Con UAC avvia questo programma in modalità <see cref="ElevatedInstaller"/>, che dà all'installer una cartella temporanea
/// accanto a sé: da %TEMP% su alcuni PC non si può eseguire («Errore 5: Accesso negato») e con «runas» sull'installer le
/// variabili TMP e TEMP non si potrebbero cambiare.
/// </summary>
public sealed class ElevatedInstallerLauncher(string selfExe) : IInstallerLauncher
{
    /// <summary>Quanto si aspetta che la modalità elevata dica se l'installer è partito.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    public bool Launch(string path, string arguments)
    {
        try
        {
            using var p = Process.Start(ElevatedInstaller.ElevatedStartInfo(selfExe, path, arguments));
            return p is not null && p.WaitForExit(StartTimeout) && p.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // UAC rifiutato
        {
            return false;
        }
    }
}

public enum SelfUpdateStatus { Started, Declined, Failed }

/// <param name="Version">La versione che si è installata (o provata): può essere più nuova di quella chiesta.</param>
public sealed record SelfUpdateResult(SelfUpdateStatus Status, string Message, Version? Version = null);

/// <summary>I passi dell'aggiornamento come li mostra la plancia.</summary>
/// <summary><see cref="Attesa"/>: «Installa adesso» con un trasferimento di file in corso (si installa quando finisce).</summary>
public enum UpdateStage { Controllo, Scaricamento, Verifica, Autorizzazione, Installazione, Attesa }

/// <param name="Fraction">Da 0 a 1 durante lo scaricamento; negli altri passi non conta.</param>
public readonly record struct UpdateStep(UpdateStage Stage, double Fraction, Version Version);

/// <summary>
/// Segno lasciato prima di avviare l'installer quando la plancia era aperta: l'icona che riparte dopo l'aggiornamento la
/// riapre con «aggiornata». Vale 10 minuti (un aggiornamento fallito non deve far aprire la plancia giorni dopo).
/// </summary>
public static class UpdateReopenMarker
{
    public const string FileName = "riapri-plancia.txt";
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public static void Write(string folder, DateTime nowUtc)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, FileName), nowUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Vero se il segno c'è ed è recente; in ogni caso lo toglie.</summary>
    public static bool Take(string folder, DateTime nowUtc)
    {
        var path = Path.Combine(folder, FileName);
        try
        {
            if (!File.Exists(path))
                return false;
            var text = File.ReadAllText(path).Trim();
            File.Delete(path);
            return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
                && nowUtc - when.ToUniversalTime() is var age && age >= TimeSpan.Zero && age <= MaxAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Aggiornamento da solo dell'icona: legge l'ultima release di github.com/niko9090/marshmelloVPN, scarica
/// RdpManagerVPN-Setup.exe, lo verifica con SHA256SUMS.txt della stessa release e lo avvia elevato e silenzioso
/// (<see cref="SilentArguments"/>). L'installer ferma servizio e icona, aggiorna i file e li riaccende.
/// </summary>
public sealed class SelfUpdater(HttpClient http, Version current, string downloadFolder, IInstallerLauncher launcher)
{
    /// <summary>
    /// Parametri di Inno Setup: nessuna finestra (nemmeno quella di avanzamento: l'avanzamento lo mostra la plancia),
    /// niente domande, niente riavvio.
    /// </summary>
    public const string SilentArguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";

    /// <summary>
    /// Ogni quanto l'icona controlla (oltre al controllo all'avvio e all'apertura della plancia). Un'ora: con 12 ore il
    /// pulsante «Installa» poteva offrire una versione già superata (04/12/2026: installata la 2.1.0 con la 2.2.1 già fuori).
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Vero se è ora di controllare: mai controllato, o ultimo controllo più vecchio di <see cref="Interval"/>.</summary>
    public static bool IsDue(DateTime? lastCheckUtc, DateTime nowUtc) => lastCheckUtc is not { } last || nowUtc - last >= Interval;

    public Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default) => UpdateChecker.CheckAsync(http, current, CheckTimeout, ct);

    /// <summary>
    /// Scarica, verifica e avvia l'installer. Prima riguarda qual è l'ultima release: <paramref name="release"/> può essere
    /// quella trovata ore prima, e si installa sempre la più nuova (se GitHub non risponde si usa quella data). Un file con
    /// SHA256 diverso non si avvia mai (e viene cancellato). <paramref name="progress"/> riceve ogni passo (sul contesto di
    /// chi chiama, se usa <see cref="Progress{T}"/>).
    /// </summary>
    public async Task<SelfUpdateResult> DownloadAndInstallAsync(ReleaseInfo release, IProgress<UpdateStep>? progress = null, CancellationToken ct = default)
    {
        progress?.Report(new UpdateStep(UpdateStage.Controllo, 0, release.Version));
        if (await CheckAsync(ct) is { Status: UpdateCheckStatus.NewerAvailable, Release: { } newest } && newest.Version > release.Version)
            release = newest;
        var version = release.Version;
        progress?.Report(new UpdateStep(UpdateStage.Scaricamento, 0, version));
        var bytes = progress is null ? null : new SyncProgress<double>(f => progress.Report(new UpdateStep(UpdateStage.Scaricamento, Math.Clamp(f, 0, 1), version)));
        var download = await UpdateDownloader.DownloadAndVerifyAsync(http, release, downloadFolder, bytes, ct);
        if (!download.IsVerified)
            return new SelfUpdateResult(SelfUpdateStatus.Failed, download.Message, version);
        progress?.Report(new UpdateStep(UpdateStage.Verifica, 1, version));
        var path = download.InstallerPath!;
        // ricontrollo subito prima dell'avvio: la cartella è dell'utente, il file non deve essere cambiato nel frattempo
        if (!Sha256Sums.Verify(path, download.Sha256))
        {
            TryDelete(path);
            return new SelfUpdateResult(SelfUpdateStatus.Failed, "L'installer scaricato è cambiato prima dell'avvio: cancellato e non avviato.", version);
        }
        progress?.Report(new UpdateStep(UpdateStage.Autorizzazione, 1, version));
        // in un altro thread: l'avvio aspetta la risposta alla richiesta di Windows (UAC) e la plancia deve restare viva
        bool started = await Task.Run(() => launcher.Launch(path, SilentArguments), CancellationToken.None);
        if (!started)
            return new SelfUpdateResult(SelfUpdateStatus.Declined, "Aggiornamento annullato: serve l'autorizzazione di amministratore.", version);
        progress?.Report(new UpdateStep(UpdateStage.Installazione, 1, version));
        return new SelfUpdateResult(SelfUpdateStatus.Started, $"Aggiornamento a marshmelloVPN {version.ToString(3)} avviato.", version);
    }

    /// <summary>Come <see cref="Progress{T}"/> ma senza passare dal contesto: inoltra subito (l'inoltro vero lo fa il chiamante).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
