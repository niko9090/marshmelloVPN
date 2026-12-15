namespace RdpManagerVpn;

/// <summary>Nomi e posizioni dei file del client VPN.</summary>
public static class ClientPaths
{
    public const string ServiceName = "RdpManagerVpnClient";
    public const string AdapterName = "RdpManagerVPN";
    public const string ProfileFileName = "vpn.conf";

    /// <summary>%ProgramData%\RdpManagerVPN: impostazioni, stato e log (scrivibile dagli utenti, vedi l'installazione del servizio).</summary>
    public static string DataDirectory(string programData) => Path.Combine(programData, "RdpManagerVPN");
    public static string Settings(string programData) => Path.Combine(DataDirectory(programData), "impostazioni.json");
    public static string Status(string programData) => Path.Combine(DataDirectory(programData), "stato.txt");
    public static string Log(string programData) => Path.Combine(DataDirectory(programData), "servizio.log");
    /// <summary>I nomi dei PC della VPN scritti dall'icona per il file hosts (vedi <see cref="MarshmelloVpn.Core.VpnHostNames"/>).</summary>
    public static string Names(string programData) => Path.Combine(DataDirectory(programData), MarshmelloVpn.Core.VpnHostNames.FileName);
    /// <summary>L'indirizzo del server nella sua rete come lo pubblica il server adesso, scritto dall'icona (vedi <see cref="MarshmelloVpn.Core.VpnServerLan"/>).</summary>
    public static string ServerLan(string programData) => Path.Combine(DataDirectory(programData), MarshmelloVpn.Core.VpnServerLan.FileName);
    /// <summary>La parte pubblica del profilo (chiave pubblica e indirizzo), scritta dal servizio per la riconferma dell'icona (vedi <see cref="MarshmelloVpn.Core.VpnPcIdentity"/>).</summary>
    public static string PublicProfile(string programData) => Path.Combine(DataDirectory(programData), MarshmelloVpn.Core.VpnPcIdentity.FileName);
    /// <summary>L'indirizzo nuovo dato dal server alla riconferma, scritto dall'icona per il servizio (vedi <see cref="MarshmelloVpn.Core.VpnAddressChange"/>).</summary>
    public static string AddressChange(string programData) => Path.Combine(DataDirectory(programData), MarshmelloVpn.Core.VpnAddressChange.FileName);

    /// <summary>Gli ultimi indirizzi buoni del nome del server, scritti dal servizio (vedi <see cref="MarshmelloVpn.Core.VpnServerResolver"/>).</summary>
    public static string ServerAddresses(string programData) => Path.Combine(DataDirectory(programData), "indirizzi-server.json");

    /// <summary>Dove cercare il profilo, in ordine: accanto all'exe, poi in %ProgramData%\RdpManagerVPN.</summary>
    public static IReadOnlyList<string> ProfileCandidates(string exeDirectory, string programData)
        => [Path.Combine(exeDirectory, ProfileFileName), Path.Combine(DataDirectory(programData), ProfileFileName)];
}
