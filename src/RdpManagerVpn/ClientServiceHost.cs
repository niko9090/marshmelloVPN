using System.Runtime.InteropServices;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>
/// Il servizio «RdpManagerVpnClient» (lo stesso exe con <c>--servizio</c>, account SYSTEM): legge vpn.conf e le impostazioni,
/// tiene aperto il tunnel wireguard-nt con <see cref="ClientSupervisor"/> e scrive lo stato per l'icona. Stessa struttura di
/// <c>VpnServiceHost</c> di RdpManager, ma con profilo, impostazioni e nome propri così i due non si pestano i piedi.
/// </summary>
internal static class ClientServiceHost
{
    private const int ServiceWin32OwnProcess = 0x10;
    private const int Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const int AcceptStop = 1, AcceptShutdown = 4;

    private static readonly ManualResetEvent StopEvent = new(false);
    private static volatile bool _stopAsked; // STOP o SHUTDOWN da Windows: il segno «acceso dall'utente» si toglie
    private static IntPtr _statusHandle;
    private static string _programData = "";
    private static string _exeDirectory = "";
    private static int _checkpoint;

    private static readonly ServiceMainFn MainDelegate = ServiceMain;
    private static readonly HandlerFn HandlerDelegate = Handler;

    public static int Run(string programData, string exeDirectory)
    {
        _programData = programData;
        _exeDirectory = exeDirectory;
        var table = new ServiceTableEntry[2];
        table[0] = new ServiceTableEntry { Name = Marshal.StringToHGlobalUni(ClientPaths.ServiceName), Proc = Marshal.GetFunctionPointerForDelegate(MainDelegate) };
        try
        {
            return StartServiceCtrlDispatcher(table) ? 0 : 1;
        }
        finally
        {
            Marshal.FreeHGlobal(table[0].Name);
        }
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(ClientPaths.ServiceName, HandlerDelegate, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;
        bool manual = false;
        for (int i = 1; i < argc; i++) // argv[0] è il nome del servizio
            manual |= string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)), ServicePolicy.ManualArgument, StringComparison.OrdinalIgnoreCase);
        // «acceso dall'utente»: con «--manuale» si scrive; senza (aggiornamento, riavvio del servizio fatto da Windows dopo un
        // errore) un segno di questo avvio di Windows vale come «--manuale». Dopo il riavvio del PC non vale più.
        var userMark = UserStartMarkFile.ForService(_programData, Log);
        manual = userMark.StartedByUser(manual);

        int exitCode = 0;
        var settingsPath = ClientPaths.Settings(_programData);
        // aggiornato da un altro dispositivo (installer avviato dal servizio di prima): si riaprono le icone degli utenti
        var exePath = Environment.ProcessPath ?? Path.Combine(_exeDirectory, "RdpManagerVpn.exe");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            try
            {
                ServiceUpdater.ReopenTraysIfUpdated(_programData, exePath, Log);
            }
            catch (Exception ex)
            {
                Log("Icone non riaperte dopo l'aggiornamento: " + ex.Message);
            }
        });
        var remoteUpdate = new ServiceUpdater(_programData, _exeDirectory, Log);
        try
        {
            SetStatus(StartPending, 0, 20000);
            if (!ServicePolicy.ShouldConnectAtStart(ClientSettings.Load(settingsPath), manual))
            {
                // «Avvia con Windows» = no: all'avvio il servizio non fa nulla e si ferma (resta installato, si accende con «Connetti»)
                Log("Avvio automatico disattivato: il tunnel non viene acceso.");
                NewHostNames().Sync(false, null, SteadyClock.UtcNow); // nomi rimasti da un arresto brusco
                return;
            }
            using var runner = new VpnTunnelRunner(new WireGuardNtDriver());
            ClientProfileResult LoadProfile() => ClientProfile.Load(ClientPaths.ProfileCandidates(_exeDirectory, _programData));
            // riconferma dell'icona: le pubblica chiave pubblica e indirizzo, e applica l'indirizzo nuovo che le dà il server
            var profileFiles = new ProfileAddressUpdater(ClientPaths.AddressChange(_programData), ClientPaths.PublicProfile(_programData),
                LoadProfile, Log);
            var supervisor = new ClientSupervisor(runner, LoadProfile,
                () => ClientSettings.Load(settingsPath), () => DateTime.UtcNow, Log,
                relayBridge: () => new VpnRelayBridge(Log), // collegamento di riserva via HTTPS per le reti che bloccano WireGuard
                serverLanEndpoint: () => VpnServerLan.Read(ClientPaths.ServerLan(_programData)), // il server ha cambiato macchina: lo si segue
                tunnelProbe: TunnelTraffic.SendProbe, // dopo l'handshake si controlla che dal tunnel torni traffico
                profileChanged: profileFiles.ApplyPending, // indirizzo cambiato sul server: vpn.conf riscritto, tunnel riacceso
                // il nome del server: rete, poi DNS-over-HTTPS, poi l'ultimo indirizzo buono salvato
                serverResolver: ServerResolver(ClientPaths.ServerAddresses(_programData)),
                // attese e tempi massimi su un orologio che non torna indietro: l'ora di Windows spostata indietro di ore
                // non deve fermare i nuovi tentativi per altrettanto
                steadyClock: () => SteadyClock.UtcNow,
                stopRequested: () => StopEvent.WaitOne(0)); // arresto chiesto: non si accende più niente
            var hostNames = NewHostNames();
            using var peers = new PeerAgent(Log);
            var guard = new ServiceStepGuard(() => SteadyClock.UtcNow, Log); // un errore imprevisto in un passo non ferma il servizio
            SetStatus(Running, 0, 0);
            try
            {
                do
                {
                    bool keepGoing = guard.Run(() =>
                    {
                        if (!supervisor.Tick())
                            return false;
                        var active = supervisor.ActiveProfile;
                        profileFiles.Publish(active, SteadyClock.UtcNow); // anche col tunnel spento: dal profilo su disco
                        hostNames.Sync(active is not null, active?.AllowedIPs, SteadyClock.UtcNow);
                        if (active is not null && WireGuardConfig.TryParseCidr(active.Address, out var ip, out _))
                            peers.Listen(System.Net.IPAddress.Parse(ip));
                        else
                            peers.Stop();
                        WriteStatus(supervisor.LastStatus);
                        remoteUpdate.Poll(DateTime.UtcNow); // «Aggiorna marshmelloVPN» da un altro dispositivo
                        return true;
                    });
                    if (!keepGoing)
                    {
                        // un passo che chiede di fermarsi non c'è più dalla 2.10.2 (il supervisore riprova sempre): se
                        // capita, Windows riavvia il servizio (codice di uscita) e il segno «acceso dall'utente» resta
                        if (!StopEvent.WaitOne(0))
                            exitCode = 1;
                        break;
                    }
                }
                while (!StopEvent.WaitOne(2000));
            }
            finally
            {
                SetStatus(StopPending, 0, 10000);
                peers.Stop();
                hostNames.Sync(false, null, SteadyClock.UtcNow);
                supervisor.Shutdown();
                TryDelete(ClientPaths.Status(_programData));
                if (_stopAsked)
                    userMark.Clear(); // «Disconnetti», installazione o spegnimento: al prossimo avvio decide «Avvia con Windows»
            }
        }
        catch (Exception ex)
        {
            exitCode = 1;
            Log(ex.ToString());
        }
        finally
        {
            SetStatus(Stopped, exitCode, 0);
        }
    }

    private static HostNamesSync NewHostNames() => new(ClientPaths.Names(_programData), HostsFile.DefaultPath, Log);

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control is 1 or 5) // STOP, SHUTDOWN
        {
            _stopAsked = true;
            StopEvent.Set();
        }
        return 0;
    }

    private static void SetStatus(int state, int exitCode, int waitHint)
    {
        var st = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == Running ? AcceptStop | AcceptShutdown : 0,
            Win32ExitCode = exitCode == 0 ? 0 : 1066,
            ServiceSpecificExitCode = exitCode,
            CheckPoint = state is StartPending or StopPending ? ++_checkpoint : 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, ref st);
    }

    /// <summary>
    /// Il risolutore del nome del server del servizio. Gli indirizzi salvati si scrivono con permessi propri (solo SYSTEM e
    /// amministratori) e si leggono solo se nessun altro li può cambiare: nella cartella dei dati gli utenti possono creare e
    /// modificare file, e un indirizzo messo da loro porterebbe l'endpoint (e la rotta fuori dal tunnel) dove vogliono.
    /// </summary>
    internal static VpnServerResolver ServerResolver(string savedFile) => new(savedFile,
        read: path => ProtectedFile.ReadTrusted(path, VpnServerResolver.MaxSavedFileBytes),
        write: (path, text) => ProtectedFile.WriteAtomic(path, text, usersCanRead: false));

    /// <summary>Mai un'eccezione: se l'icona o RdpManager stanno leggendo il file si salta un giro (vedi <see cref="StatusFileWriter"/>).</summary>
    private static void WriteStatus(VpnStatus? status)
    {
        if (status is not null)
            StatusFileWriter.TryWrite(ClientPaths.Status(_programData), status.Format());
    }

    /// <summary>Una riga in servizio.log (oltre 5 MB il file diventa servizio.log.1, vedi <see cref="ServiceLog"/>).</summary>
    private static void Log(string message)
        => ServiceLog.Append(ClientPaths.Log(_programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainFn(uint argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerFn(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr Name;
        public IntPtr Proc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher([In] ServiceTableEntry[] table);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerFn handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}
