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

public sealed class ElevatedInstallerLauncher : IInstallerLauncher
{
    public bool Launch(string path, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = true, Verb = "runas" });
            return p is not null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // UAC rifiutato
        {
            return false;
        }
    }
}

public enum SelfUpdateStatus { Started, Declined, Failed }

public sealed record SelfUpdateResult(SelfUpdateStatus Status, string Message);

/// <summary>
/// Aggiornamento da solo dell'icona: legge l'ultima release di github.com/niko9090/marshmelloVPN, scarica
/// RdpManagerVPN-Setup.exe, lo verifica con SHA256SUMS.txt della stessa release e lo avvia elevato e silenzioso
/// (<see cref="SilentArguments"/>). L'installer ferma servizio e icona, aggiorna i file e li riaccende.
/// </summary>
public sealed class SelfUpdater(HttpClient http, Version current, string downloadFolder, IInstallerLauncher launcher)
{
    /// <summary>Parametri di Inno Setup: niente finestre, niente domande, niente riavvio.</summary>
    public const string SilentArguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART";

    /// <summary>Ogni quanto l'icona controlla (oltre al controllo all'avvio).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(12);

    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Vero se è ora di controllare: mai controllato, o ultimo controllo più vecchio di <see cref="Interval"/>.</summary>
    public static bool IsDue(DateTime? lastCheckUtc, DateTime nowUtc) => lastCheckUtc is not { } last || nowUtc - last >= Interval;

    public Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default) => UpdateChecker.CheckAsync(http, current, CheckTimeout, ct);

    /// <summary>Scarica, verifica e avvia l'installer. Un file con SHA256 diverso non si avvia mai (e viene cancellato).</summary>
    public async Task<SelfUpdateResult> DownloadAndInstallAsync(ReleaseInfo release, CancellationToken ct = default)
    {
        var download = await UpdateDownloader.DownloadAndVerifyAsync(http, release, downloadFolder, null, ct);
        if (!download.IsVerified)
            return new SelfUpdateResult(SelfUpdateStatus.Failed, download.Message);
        var path = download.InstallerPath!;
        // ricontrollo subito prima dell'avvio: la cartella è dell'utente, il file non deve essere cambiato nel frattempo
        if (!Sha256Sums.Verify(path, download.Sha256))
        {
            TryDelete(path);
            return new SelfUpdateResult(SelfUpdateStatus.Failed, "L'installer scaricato è cambiato prima dell'avvio: cancellato e non avviato.");
        }
        return launcher.Launch(path, SilentArguments)
            ? new SelfUpdateResult(SelfUpdateStatus.Started, $"Aggiornamento a marshmelloVPN {release.Version.ToString(3)} avviato.")
            : new SelfUpdateResult(SelfUpdateStatus.Declined, "Aggiornamento annullato: serve l'autorizzazione di amministratore.");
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
