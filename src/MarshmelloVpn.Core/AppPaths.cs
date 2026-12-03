namespace MarshmelloVpn.Core;

/// <summary>Cartelle private dell'utente per marshmelloVPN (Windows).</summary>
public static class AppPaths
{
    public const string AppFolderName = "RdpManagerVPN";

    /// <summary>%APPDATA%\RdpManagerVPN: valore predefinito per i file del profilo se chi chiama non indica un percorso.</summary>
    public static string ConfigFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);

    /// <summary>%LOCALAPPDATA%\RdpManagerVPN: chiavi e account del client, aggiornamenti scaricati.</summary>
    public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);
}
