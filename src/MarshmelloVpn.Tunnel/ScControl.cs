using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MarshmelloVpn.Tunnel;

/// <summary>Presenza di wireguard.dll (wireguard-nt ufficiale) accanto al programma.</summary>
internal static class WireGuardNative
{
    public static bool DllPresent => File.Exists(Path.Combine(AppContext.BaseDirectory, "wireguard.dll"));
}

/// <summary>Stato e controllo del servizio tramite il gestore dei servizi di Windows (basta l'utente normale, se il servizio gli dà i permessi).</summary>
public sealed class ScControl : IVpnServiceControl
{
    private const int ScManagerConnect = 1;
    private const int ServiceQueryStatus = 4, ServiceStart = 0x10, ServiceStop = 0x20;

    public TunnelState Query(string serviceName)
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return TunnelState.Errore;
        try
        {
            var svc = OpenService(scm, serviceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero)
                return Marshal.GetLastWin32Error() == 1060 ? TunnelState.Spento : TunnelState.Errore; // 1060: servizio inesistente
            try
            {
                return QueryServiceStatus(svc, out var st)
                    ? st.CurrentState switch
                    {
                        1 => TunnelState.Spento,
                        2 => TunnelState.InAvvio,
                        3 => TunnelState.InArresto,
                        4 => TunnelState.Acceso,
                        _ => TunnelState.Errore,
                    }
                    : TunnelState.Errore;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public bool Exists(string serviceName)
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;
        try
        {
            var svc = OpenService(scm, serviceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero)
                return Marshal.GetLastWin32Error() != 1060; // permesso negato = esiste ma non è leggibile
            CloseServiceHandle(svc);
            return true;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public void Start(string serviceName) => WithService(serviceName, ServiceStart, svc =>
    {
        if (!StartService(svc, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != 1056) // 1056: già avviato
            throw new InvalidOperationException($"Avvio del servizio non riuscito (errore {Marshal.GetLastWin32Error()}).");
    });

    public void Stop(string serviceName) => WithService(serviceName, ServiceStop, svc =>
    {
        if (!ControlService(svc, 1, out _) && Marshal.GetLastWin32Error() is not (1062 or 1061)) // già fermo / in transizione
            throw new InvalidOperationException($"Arresto del servizio non riuscito (errore {Marshal.GetLastWin32Error()}).");
    });

    private static void WithService(string serviceName, int access, Action<IntPtr> action)
    {
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            throw new InvalidOperationException($"Gestore dei servizi non accessibile (errore {Marshal.GetLastWin32Error()}).");
        try
        {
            var svc = OpenService(scm, serviceName, access);
            if (svc == IntPtr.Zero)
                throw new InvalidOperationException($"Servizio non accessibile (errore {Marshal.GetLastWin32Error()}).");
            try
            {
                action(svc);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, int access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr scm, string name, int access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr service, int argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, int control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary>Permessi dei file della VPN.</summary>
internal static class VpnFiles
{
    /// <summary>Solo SYSTEM e Administrators (la configurazione contiene la chiave privata in chiaro).</summary>
    public static void RestrictToAdministrators(string path)
    {
        var info = new FileInfo(path);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        info.SetAccessControl(security);
    }
}
