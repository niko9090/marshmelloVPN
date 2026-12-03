using Microsoft.Win32;

namespace RdpManagerVpn;

/// <summary>Un posto dove registrare i programmi da avviare all'accesso (nella versione vera: chiave ...\Run del registro).</summary>
public interface IRunKeyStore
{
    string? Get(string name);
    void Set(string name, string command);
    void Remove(string name);
}

/// <summary>Avvio dell'icona all'accesso a Windows per l'utente corrente (HKCU\...\Run): attivabile e rimovibile senza UAC.</summary>
public sealed class AutoStartManager(IRunKeyStore store, string exePath)
{
    public const string ValueName = "RdpManagerVPN";

    public string Command => $"\"{exePath}\"";

    public bool IsEnabled => !string.IsNullOrEmpty(store.Get(ValueName));

    /// <summary>Attiva (riscrivendo anche il percorso, se il programma è stato spostato) o toglie l'avvio automatico.</summary>
    public void Apply(bool enabled)
    {
        if (enabled)
            store.Set(ValueName, Command);
        else
            store.Remove(ValueName);
    }

    /// <summary>Voce presente ma che punta altrove (programma spostato o reinstallato).</summary>
    public bool IsStale => store.Get(ValueName) is { Length: > 0 } current && !current.Equals(Command, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Avvio dell'icona per tutti gli utenti. Dalla 2.0 l'installer scrive la voce «RdpManagerVPN» in HKLM\...\Run con
/// <see cref="Argument"/>: funziona anche con un'installazione silenziosa o fatta da SYSTEM (che non ha un HKCU utile).
/// «Avvia con Windows» = no non tocca più il registro: l'icona, avviata all'accesso, esce subito da sola.
/// </summary>
public static class TrayAutoStart
{
    /// <summary>Argomento della voce di avvio scritta dall'installer.</summary>
    public const string Argument = "--avvio-automatico";

    /// <summary>All'accesso, con «Avvia con Windows» = no, l'icona non resta aperta.</summary>
    public static bool ShouldSkipAtLogon(bool startedAtLogon, ClientSettings settings) => startedAtLogon && !settings.AvviaConWindows;

    /// <summary>
    /// Con la voce per tutti gli utenti (installazione 2.0) quella vecchia dell'utente si toglie, altrimenti l'icona partirebbe
    /// due volte; senza (versione portatile) la voce dell'utente segue l'impostazione come prima.
    /// </summary>
    public static void Apply(IRunKeyStore machine, AutoStartManager user, bool enabled)
    {
        if (!string.IsNullOrEmpty(machine.Get(AutoStartManager.ValueName)))
            user.Apply(false);
        else
            user.Apply(enabled);
    }
}

public sealed class RegistryRunStore(bool machine = false) : IRunKeyStore
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>HKLM\...\Run (la scrive l'installer; da qui si legge soltanto).</summary>
    public static RegistryRunStore Machine => new(machine: true);

    private RegistryKey Root => machine ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64) : Registry.CurrentUser;

    public string? Get(string name)
    {
        using var root = Root;
        using var key = root.OpenSubKey(RunKey);
        return key?.GetValue(name) as string;
    }

    public void Set(string name, string command)
    {
        using var root = Root;
        using var key = root.CreateSubKey(RunKey);
        key.SetValue(name, command, RegistryValueKind.String);
    }

    public void Remove(string name)
    {
        using var root = Root;
        using var key = root.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}
