using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// «Aggiorna marshmelloVPN» chiesto da un altro dispositivo, eseguito dal servizio (SYSTEM: niente UAC, nessuno deve dire
/// Sì davanti al PC). L'icona lascia <see cref="RemoteUpdate.RequestFileName"/> in %ProgramData%\RdpManagerVPN; il servizio
/// la trova al giro dei 2 secondi, legge l'ultima release di GitHub, scarica l'installer nella cartella del programma
/// (scrivibile solo da SYSTEM e amministratori, non da un utente che potrebbe cambiarlo prima dell'avvio), lo verifica con
/// SHA256SUMS.txt e lo avvia silenzioso. La richiesta non porta parametri: al massimo fa installare l'ultima versione
/// pubblicata. Se non riesce scrive <see cref="RemoteUpdate.FailedFileName"/> (l'icona lo dice a chi l'ha chiesto).
/// Dalla 2.9.0 la stessa richiesta la lascia anche l'icona di questo PC, quando trova da sola una versione nuova o con
/// «Installa adesso» (<see cref="RemoteUpdate.AutoRequester"/>, <see cref="RemoteUpdate.LocalRequester"/>).
/// </summary>
internal sealed class ServiceUpdater(string programData, string exeDirectory, Action<string> log)
{
    private int _running;

    private string DataDirectory => ClientPaths.DataDirectory(programData);

    /// <summary>Da chiamare spesso (non blocca): se c'è una richiesta, la toglie e avvia l'aggiornamento in sottofondo.</summary>
    public void Poll(DateTime nowUtc)
    {
        var request = Path.Combine(DataDirectory, RemoteUpdate.RequestFileName);
        if (Volatile.Read(ref _running) == 1 || !File.Exists(request))
            return;
        string? who;
        try
        {
            who = RemoteUpdate.ReadStamp(File.ReadAllText(request), nowUtc, RemoteUpdate.RequestMaxAge);
            File.Delete(request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // l'icona la sta ancora scrivendo: al giro dopo
        }
        if (who is null)
        {
            log("Richiesta di aggiornamento scaduta o non valida: ignorata.");
            return;
        }
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(who);
            }
            catch (Exception ex)
            {
                Fail("Errore imprevisto: " + ex.Message);
                log(ex.ToString());
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    }

    private async Task RunAsync(string who)
    {
        _who = who;
        log($"{Capitalize(RemoteUpdate.RequesterText(who))}: controllo l'ultima versione su GitHub.");
        using var http = new HttpClient();
        var folder = Path.Combine(exeDirectory, "aggiornamento");
        var updater = new SelfUpdater(http, AppInfo.Version, folder, new DirectInstallerLauncher(log));
        _lastWritten = null;
        Progress(UpdatePhase.Controllo, 0, AppInfo.VersionText);
        var check = await updater.CheckAsync();
        if (check is not { Status: UpdateCheckStatus.NewerAvailable, Release: { } release })
        {
            if (check.Status == UpdateCheckStatus.UpToDate)
            {
                Progress(UpdatePhase.GiaAggiornata, 100, AppInfo.VersionText);
                log($"Aggiornamento non necessario: è già installata l'ultima versione ({AppInfo.VersionText}).");
                return;
            }
            Fail("GitHub non risponde: riprova più tardi.");
            return;
        }
        var reopen = Path.Combine(DataDirectory, RemoteUpdate.ReopenFileName);
        File.WriteAllText(reopen, RemoteUpdate.Stamp(DateTime.UtcNow));
        var target = release.Version.ToString(3);
        var steps = new SyncStep(step => Progress(step.Stage switch
        {
            UpdateStage.Scaricamento => UpdatePhase.Scarico,
            UpdateStage.Verifica => UpdatePhase.Verifica,
            UpdateStage.Controllo => UpdatePhase.Controllo,
            _ => UpdatePhase.Installo,
        }, (int)(step.Fraction * 100), target));
        var result = await updater.DownloadAndInstallAsync(release, steps);
        if (result.Status == SelfUpdateStatus.Started)
            Progress(UpdatePhase.Installo, 100, target);
        if (result.Status != SelfUpdateStatus.Started)
        {
            TryDelete(reopen);
            Fail(result.Message);
            return;
        }
        log($"Installer di marshmelloVPN {result.Version?.ToString(3)} avviato dal servizio: ferma il servizio, aggiorna i file e lo riavvia.");
    }

    private RemoteUpdateStatus? _lastWritten;
    private string _who = "";

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>A che punto è, per l'icona che lo inoltra a chi l'ha chiesto (lo scaricamento solo ogni 10%).</summary>
    private void Progress(UpdatePhase phase, int percent, string version)
    {
        var now = new RemoteUpdateStatus(phase, percent, version);
        if (!RemoteUpdate.WorthSending(_lastWritten, now))
            return;
        _lastWritten = now;
        try
        {
            File.WriteAllText(Path.Combine(DataDirectory, RemoteUpdate.ProgressFileName),
                RemoteUpdate.Stamp(DateTime.UtcNow, RemoteUpdate.StatusBody(phase, percent, version)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class SyncStep(Action<UpdateStep> report) : IProgress<UpdateStep>
    {
        public void Report(UpdateStep value) => report(value);
    }

    private void Fail(string why)
    {
        Progress(UpdatePhase.Errore, 100, AppInfo.VersionText);
        log($"{Capitalize(RemoteUpdate.RequesterText(_who))} non riuscito: {why}");
        try
        {
            File.WriteAllText(Path.Combine(DataDirectory, RemoteUpdate.FailedFileName), RemoteUpdate.Stamp(DateTime.UtcNow, why));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// All'avvio del servizio: se l'ha aggiornato il servizio di prima (segno recente), riapre l'icona negli utenti collegati.
    /// L'installer fatto da SYSTEM la chiude e non la riavvia (lo fa solo per l'utente che installa).
    /// </summary>
    public static void ReopenTraysIfUpdated(string programData, string exePath, Action<string> log)
    {
        var marker = Path.Combine(ClientPaths.DataDirectory(programData), RemoteUpdate.ReopenFileName);
        string? content;
        try
        {
            if (!File.Exists(marker))
                return;
            content = File.ReadAllText(marker);
            File.Delete(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (RemoteUpdate.ReadStamp(content, DateTime.UtcNow, RemoteUpdate.ReopenMaxAge) is not { } text)
            return;
        if (text == RestoreText)
        {
            // l'installazione non è arrivata in fondo e l'installer ha rimesso il servizio come era: le icone tornano senza
            // il fumetto «aggiornata»
            var reopened = SessionLauncher.LaunchInUserSessions(exePath, Program.ReopenArg, log);
            log($"Installazione non conclusa: resta la versione {AppInfo.VersionText}, icona riaperta in {reopened} sessioni.");
            return;
        }
        var started = SessionLauncher.LaunchInUserSessions(exePath, Program.AfterUpdateArg, log);
        log($"Aggiornato a {AppInfo.VersionText} da un altro dispositivo: icona riaperta in {started} sessioni.");
    }

    /// <summary>Il testo che l'installer scrive in riapri-icone.txt quando rimette il servizio dopo un'installazione non conclusa.</summary>
    public const string RestoreText = "ripristino";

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

/// <summary>Avvia l'installer direttamente (il servizio è già SYSTEM), con la cartella temporanea accanto all'installer.</summary>
internal sealed class DirectInstallerLauncher(Action<string> log) : IInstallerLauncher
{
    public bool Launch(string path, string arguments)
    {
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            var temp = Path.Combine(dir, "tmp");
            Directory.CreateDirectory(temp);
            var info = new ProcessStartInfo(path, arguments) { UseShellExecute = false, WorkingDirectory = dir, CreateNoWindow = true };
            info.Environment["TMP"] = temp;
            info.Environment["TEMP"] = temp;
            using var p = Process.Start(info);
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log("Avvio dell'installer non riuscito: " + ex.Message);
            return false;
        }
    }
}

/// <summary>Avvia un programma nelle sessioni degli utenti collegati (anche scollegate), dal servizio SYSTEM.</summary>
internal static class SessionLauncher
{
    private const int WtsActive = 0, WtsDisconnected = 4;
    private const uint MaximumAllowed = 0x02000000, CreateUnicodeEnvironment = 0x00000400;

    public static int LaunchInUserSessions(string exe, string arguments, Action<string> log)
    {
        int started = 0;
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var list, out var count))
            return 0;
        try
        {
            int size = Marshal.SizeOf<WtsSessionInfo>();
            for (int i = 0; i < count; i++)
            {
                var s = Marshal.PtrToStructure<WtsSessionInfo>(list + i * size);
                if (s.SessionId == 0 || s.State is not (WtsActive or WtsDisconnected))
                    continue;
                if (!WTSQueryUserToken(s.SessionId, out var token))
                    continue; // sessione senza utente (schermata di accesso)
                try
                {
                    if (!DuplicateTokenEx(token, MaximumAllowed, IntPtr.Zero, 2, 1, out var primary))
                        continue;
                    try
                    {
                        CreateEnvironmentBlock(out var env, primary, false);
                        try
                        {
                            var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), lpDesktop = @"winsta0\default" };
                            var cmd = new StringBuilder($"\"{exe}\" {arguments}");
                            if (CreateProcessAsUser(primary, null, cmd, IntPtr.Zero, IntPtr.Zero, false, CreateUnicodeEnvironment, env,
                                    Path.GetDirectoryName(exe), ref si, out var pi))
                            {
                                CloseHandle(pi.hProcess);
                                CloseHandle(pi.hThread);
                                started++;
                            }
                            else
                            {
                                log($"Icona non riaperta nella sessione {s.SessionId} (errore {Marshal.GetLastWin32Error()}).");
                            }
                        }
                        finally
                        {
                            if (env != IntPtr.Zero)
                                DestroyEnvironmentBlock(env);
                        }
                    }
                    finally
                    {
                        CloseHandle(primary);
                    }
                }
                finally
                {
                    CloseHandle(token);
                }
            }
        }
        finally
        {
            WTSFreeMemory(list);
        }
        return started;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsSessionInfo
    {
        public int SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WTSEnumerateSessionsW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessAsUserW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
