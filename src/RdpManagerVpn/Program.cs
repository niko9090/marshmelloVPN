using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace RdpManagerVpn;

internal static class Program
{
    private const string InstallArg = "--installa-servizio";
    private const string RemoveArg = "--rimuovi";
    private const string RemoveAllArg = "--tutto";
    private const string ConfigureArg = "--configura";
    private const string NoStartArg = "--senza-avvio";
    internal const string ApplyProfileArg = "--applica-profilo";
    internal const string ImportArg = "--importa-rdpmanager";
    internal const string AfterUpdateArg = "--dopo-aggiornamento";
    /// <summary>
    /// Icona riaperta dopo un'installazione non conclusa (dall'installer o dal servizio, che la riaccende in tutte le
    /// sessioni): senza finestre né fumetti, anche con «Avvia con Windows» = no; se c'è già non fa niente.
    /// </summary>
    internal const string ReopenArg = "--riapri";

    [STAThread]
    private static int Main(string[] args)
    {
        MarshmelloVpn.Core.PlatformInit.Register();
        var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
        var exeDir = Path.GetDirectoryName(exePath)!;
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        // «--servizio»: questo processo è il servizio Windows del tunnel; nessuna interfaccia.
        if (args.Length > 0 && args[0].Equals("--servizio", StringComparison.OrdinalIgnoreCase))
            return ClientServiceHost.Run(programData, exeDir);

        // «--esegui-installer <installer> <argomenti>»: avviato con UAC dall'aggiornamento automatico, avvia l'installer con una
        // cartella temporanea accanto a sé (da %TEMP% su alcuni PC non si può eseguire; un processo elevato non eredita TMP e TEMP).
        if (ElevatedInstaller.IsMode(args))
            return ElevatedInstaller.Run(args);

        // «--installa-servizio» e «--rimuovi [--tutto]»: servono l'amministratore. L'installer li lancia già elevato (nessun UAC);
        // il rilancio con UAC resta solo come ultima risorsa (versione portatile, servizio mancante).
        if (args.Length > 0 && (args[0].Equals(InstallArg, StringComparison.OrdinalIgnoreCase) || args[0].Equals(RemoveArg, StringComparison.OrdinalIgnoreCase)))
            return RunAdminCommand(args, exePath, programData);

        // «--importa-rdpmanager»: porta qui il tunnel integrato di RdpManager (lo lancia l'installer con /MIGRA=1, già elevato).
        if (args.Length > 0 && args[0].Equals(ImportArg, StringComparison.OrdinalIgnoreCase))
            return IsAdministrator() ? RunImport(programData) : 5;

        // «--applica-profilo <file>»: passo con UAC lanciato dall'icona (installa vpn.conf protetto e il servizio).
        if (args.Length > 1 && args[0].Equals(ApplyProfileArg, StringComparison.OrdinalIgnoreCase))
            return IsAdministrator() ? ClientProfileInstaller.RunApplyCommand(args[1], exePath, programData) : 5;

        // «--configura <file>» (lo usa l'installer) o un file .rdpmconfig come argomento (doppio clic): si applica e si mostra il riepilogo.
        // «--invia <file…>» (voce «marshmelloVPN» di «Invia a» in Esplora file): i file scelti si lasciano all'icona, che chiede
        // a quale PC mandarli. Viene prima del file di configurazione: un .rdpmconfig mandato così si invia, non si applica.
        var sendFiles = MarshmelloVpn.Core.SendToRequest.Parse(args);
        if (sendFiles is { Count: > 0 })
        {
            try
            {
                MarshmelloVpn.Core.SendToRequest.Write(MarshmelloVpn.Core.SendToRequest.InboxFolder(MarshmelloVpn.Core.AppPaths.DataFolder), sendFiles);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show("Non riesco a preparare l'invio: " + ex.Message, "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }
        }

        string? configFile = sendFiles is not null ? null
            : args.Length > 1 && args[0].Equals(ConfigureArg, StringComparison.OrdinalIgnoreCase)
            ? args[1]
            : MarshmelloVpn.Core.RdpmConfigFile.FindArgument(args);
        if (configFile is not null)
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            return ConfigCommand.RunAsync(configFile, exePath, programData).GetAwaiter().GetResult();
        }

        // avvio all'accesso (voce HKLM\...\Run dell'installer, per tutti gli utenti): con «Avvia con Windows» = no l'icona non parte
        bool atLogon = args.Any(a => a.Equals(TrayAutoStart.Argument, StringComparison.OrdinalIgnoreCase));
        // riaperta dall'installer dopo un aggiornamento silenzioso: niente finestra, solo un fumetto
        bool afterUpdate = args.Any(a => a.Equals(AfterUpdateArg, StringComparison.OrdinalIgnoreCase));
        bool reopen = args.Any(a => a.Equals(ReopenArg, StringComparison.OrdinalIgnoreCase));

        using var single = new Mutex(true, @"Local\RdpManagerVPN.Tray", out bool first);
        if (!first)
        {
            // l'icona c'è già: aperto dall'utente (menu Start, RdpManager) si chiede all'icona di mostrare la plancia
            if (sendFiles is { Count: > 0 })
                SendToSignal.TrySignal(); // la richiesta è già scritta: l'icona apre «Invia a…»
            else if (!atLogon && !afterUpdate && !reopen)
                PlanciaSignal.TrySignal();
            return 0;
        }

        if (TrayAutoStart.ShouldSkipAtLogon(atLogon, ClientSettings.Load(ClientPaths.Settings(programData))))
            return 0;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // partita da «Invia a»: niente plancia, l'icona apre da sola la finestra «Invia a…» con la richiesta appena scritta
        bool forSend = sendFiles is { Count: > 0 };
        Application.Run(new TrayApp(programData, exePath, atLogon || forSend || reopen ? TrayStart.Silent : afterUpdate ? TrayStart.AfterUpdate : TrayStart.OpenPlancia));
        return 0;
    }

    private static int RunAdminCommand(string[] args, string exePath, string programData)
    {
        if (!IsAdministrator())
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, Arguments = string.Join(' ', args) });
                p!.WaitForExit();
                return p.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return 1223; // UAC rifiutato
            }
        }

        try
        {
            var installer = new ClientServiceInstaller(new ProcessCommandRunner());
            if (args[0].Equals(InstallArg, StringComparison.OrdinalIgnoreCase))
            {
                void Log(string line) => ServiceLog.Append(ClientPaths.Log(programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Installazione: {line}");
                try
                {
                    ClientServiceInstaller.PrepareDataDirectory(ClientPaths.DataDirectory(programData));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log("permessi della cartella dei dati non sistemati: " + ex.Message); // il servizio si avvia lo stesso
                }
                // un comando di sc che non riesce si scrive nel registro e il servizio si avvia lo stesso: prima l'aggiornamento
                // si fermava qui e lasciava la VPN spenta
                var failed = installer.TryInstall(exePath);
                foreach (var line in failed)
                    Log(line);
                // il servizio parte subito. «--manuale» (l'installer, se prima dell'aggiornamento era acceso): come «Connetti»,
                // anche con «Avvia con Windows» = no. Senza: decidono le impostazioni e il segno «acceso dall'utente».
                // «--senza-avvio» (installer con /MIGRA=1): non si accende, prima deve fermarsi il tunnel di RdpManager.
                if (!args.Skip(1).Any(a => a.Equals(NoStartArg, StringComparison.OrdinalIgnoreCase)))
                {
                    bool manual = args.Skip(1).Any(a => a.Equals(ServicePolicy.ManualArgument, StringComparison.OrdinalIgnoreCase));
                    try
                    {
                        if (manual)
                            ServiceStarter.StartManual(ClientPaths.ServiceName);
                        else
                            new MarshmelloVpn.Tunnel.ScControl().Start(ClientPaths.ServiceName);
                    }
                    catch (InvalidOperationException ex)
                    {
                        Log("il servizio non si avvia: " + ex.Message);
                    }
                }
                if (failed.Count > 0)
                    return 2;
            }
            else
            {
                installer.Uninstall();
                try
                {
                    new AutoStartManager(new RegistryRunStore(), exePath).Apply(false); // voce dell'utente che esegue il comando
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                }
                SendToShortcut.TryRemove(); // voce «marshmelloVPN» in «Invia a» dell'utente che esegue il comando
                if (args.Skip(1).Any(a => a.Equals(RemoveAllArg, StringComparison.OrdinalIgnoreCase)))
                {
                    // i nomi .vpn nel file hosts (il servizio li toglie quando si ferma; questo per un arresto brusco)
                    new HostNamesSync(ClientPaths.Names(programData), MarshmelloVpn.Core.HostsFile.DefaultPath, _ => { }).Sync(false, null, DateTime.UtcNow);
                    try
                    {
                        Directory.Delete(ClientPaths.DataDirectory(programData), recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            return 0;
        }
        catch (InvalidOperationException)
        {
            return 2;
        }
    }

    /// <summary>Importazione del tunnel di RdpManager; l'esito va anche nel registro del servizio.</summary>
    private static int RunImport(string programData)
    {
        void Log(string message) => ServiceLog.Append(ClientPaths.Log(programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");

        var migration = new RdpManagerMigration(new MigrationPaths(programData), new WindowsServiceOps(new ProcessCommandRunner()),
            () => DateTime.UtcNow, Thread.Sleep, Log)
        {
            PrepareDirectory = ClientServiceInstaller.PrepareDataDirectory,
        };
        return migration.Run().ExitCode;
    }

    private static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
