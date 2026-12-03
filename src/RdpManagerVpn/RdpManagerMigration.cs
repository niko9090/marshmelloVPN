using System.Globalization;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>Operazioni sui servizi Windows usate dall'importazione (nella versione vera: gestore dei servizi e sc.exe).</summary>
public interface IServiceOps
{
    bool Exists(string name);
    TunnelState Query(string name);
    /// <summary>Avvia il servizio; <paramref name="manual"/> = come «Connetti» dall'icona (accende anche con «Avvia con Windows» = no).</summary>
    void Start(string name, bool manual = false);
    /// <summary>Ferma il servizio e aspetta che sia fermo davvero (un servizio già fermo va bene).</summary>
    /// <exception cref="InvalidOperationException">Il servizio non si ferma.</exception>
    void Stop(string name);
    /// <summary>Cancella il servizio (già fermo).</summary>
    void Delete(string name);
}

/// <summary>Servizi veri: <see cref="ScControl"/> per stato, avvio e arresto, sc.exe per la cancellazione.</summary>
public sealed class WindowsServiceOps(ICommandRunner sc) : IServiceOps
{
    private readonly ScControl _control = new();

    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool Exists(string name) => _control.Exists(name);

    public TunnelState Query(string name) => _control.Query(name);

    public void Start(string name, bool manual = false)
    {
        if (manual)
            ServiceStarter.StartManual(name);
        else
            _control.Start(name);
    }

    public void Stop(string name)
    {
        if (!Exists(name) || Query(name) == TunnelState.Spento)
            return;
        _control.Stop(name);
        var until = DateTime.UtcNow + StopTimeout;
        while (Query(name) != TunnelState.Spento)
        {
            if (DateTime.UtcNow > until)
                throw new InvalidOperationException($"Il servizio {name} non si è fermato entro {StopTimeout.TotalSeconds:0} secondi.");
            Thread.Sleep(250);
        }
    }

    public void Delete(string name)
    {
        int code = sc.Run("sc.exe", "delete", name);
        if (code != 0 && code != 1060) // 1060: non c'è già più
            throw new InvalidOperationException($"sc delete {name} non riuscito (codice {code}).");
    }
}

/// <summary>Esito di <c>--importa-rdpmanager</c>.</summary>
public enum MigrationOutcome
{
    /// <summary>Tunnel di RdpManager importato: marshmelloVPN collegato, vecchio servizio e vecchi file tolti.</summary>
    Migrated,
    /// <summary>marshmelloVPN aveva già il suo profilo: tolti solo il vecchio servizio e i vecchi file.</summary>
    AlreadyConfigured,
    /// <summary>Niente da importare (nessun tunnel di RdpManager su questo PC).</summary>
    NothingToImport,
    /// <summary>Non riuscita: tutto riportato com'era (tunnel di RdpManager di nuovo acceso se lo era).</summary>
    RolledBack,
}

public sealed record MigrationResult(MigrationOutcome Outcome, string Message)
{
    /// <summary>Codice di uscita del comando: 0 riuscito (o già a posto), 1 non riuscito, 3 niente da importare.</summary>
    public int ExitCode => Outcome switch
    {
        MigrationOutcome.Migrated or MigrationOutcome.AlreadyConfigured => 0,
        MigrationOutcome.NothingToImport => 3,
        _ => 1,
    };
}

/// <summary>Dove stanno i file del tunnel integrato di RdpManager e quelli di marshmelloVPN coinvolti dall'importazione.</summary>
public sealed class MigrationPaths(string programData)
{
    /// <summary>Servizio del tunnel integrato di RdpManager (<c>RdpManager.exe --vpn-service RdpManager</c>).</summary>
    public const string OldServiceName = "RdpManagerVpn";
    public const string DoneFileName = "migrato.txt";
    public const string FailedFileName = "migrazione-fallita.txt";

    public string OldDirectory => Path.Combine(programData, "RdpManager", "vpn");
    public string OldConf => Path.Combine(OldDirectory, "RdpManager.conf");
    public string OldHash => Path.Combine(OldDirectory, "installato.sha256");
    public string OldStatus => Path.Combine(OldDirectory, "stato.txt");
    public string OldInboxConf => Path.Combine(OldDirectory, "ingresso", "RdpManager.conf");

    public string NewDirectory => ClientPaths.DataDirectory(programData);
    public string NewConf => Path.Combine(NewDirectory, ClientPaths.ProfileFileName);
    public string NewStatus => ClientPaths.Status(programData);
    public string Done => Path.Combine(NewDirectory, DoneFileName);
    public string Failed => Path.Combine(NewDirectory, FailedFileName);
}

/// <summary>
/// <c>RdpManagerVpn.exe --importa-rdpmanager</c> (amministratore o SYSTEM; lo lancia l'installer con /MIGRA=1): porta il tunnel
/// integrato di RdpManager su marshmelloVPN. Regola fissa: i due tunnel non sono mai accesi insieme. In ordine:
/// copia del profilo (solo SYSTEM e amministratori), arresto di «RdpManagerVpn», avvio di «RdpManagerVpnClient», attesa
/// dell'handshake (stato.txt). Riuscito: cancella il vecchio servizio e i vecchi file, scrive migrato.txt. Non riuscito: ferma
/// marshmelloVPN, toglie il profilo copiato, riaccende il tunnel di RdpManager se era acceso e scrive migrazione-fallita.txt.
/// </summary>
public sealed class RdpManagerMigration(MigrationPaths paths, IServiceOps services, Func<DateTime> utcNow,
    Action<TimeSpan> sleep, Action<string>? log = null)
{
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Scrittura del profilo copiato (nella versione vera: leggibile solo da SYSTEM e amministratori).</summary>
    public Action<string, string> WriteProfile { get; init; } = (path, text) => ClientProfileInstaller.WriteProtected(path, text, protect: true);

    /// <summary>Preparazione di %ProgramData%\RdpManagerVPN (nella versione vera: modifica concessa agli utenti per le impostazioni).</summary>
    public Action<string> PrepareDirectory { get; init; } = dir => Directory.CreateDirectory(dir);

    private void Log(string message) => log?.Invoke(message);

    public MigrationResult Run()
    {
        PrepareDirectory(paths.NewDirectory);
        TryDelete(paths.Done);
        TryDelete(paths.Failed);

        bool oldConf = File.Exists(paths.OldConf);
        bool newConf = File.Exists(paths.NewConf);
        bool oldService = services.Exists(MigrationPaths.OldServiceName);

        if (newConf)
            return KeepExisting(oldService);
        if (!oldConf)
        {
            Log("Importazione: nessun tunnel di RdpManager da importare.");
            return new MigrationResult(MigrationOutcome.NothingToImport, "Su questo PC non c'è un tunnel di RdpManager da importare.");
        }
        return Migrate(oldService);
    }

    /// <summary>Stato A+B: marshmelloVPN ha già il suo profilo. Si spegne e si toglie il vecchio tunnel, poi si accende il nuovo.</summary>
    private MigrationResult KeepExisting(bool oldService)
    {
        try
        {
            if (oldService)
            {
                services.Stop(MigrationPaths.OldServiceName);
                services.Delete(MigrationPaths.OldServiceName);
            }
            DeleteOldFiles();
            if (services.Exists(ClientPaths.ServiceName) && services.Query(ClientPaths.ServiceName) == TunnelState.Spento)
                services.Start(ClientPaths.ServiceName);
            var message = "marshmelloVPN era già configurata: tolti il servizio e i file del tunnel di RdpManager.";
            WriteDone(message);
            Log("Importazione: " + message);
            return new MigrationResult(MigrationOutcome.AlreadyConfigured, message);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            var message = "Pulizia del tunnel di RdpManager non riuscita: " + ex.Message;
            WriteFailed(message);
            Log("Importazione: " + message);
            return new MigrationResult(MigrationOutcome.RolledBack, message);
        }
    }

    private MigrationResult Migrate(bool oldService)
    {
        string text;
        try
        {
            text = File.ReadAllText(paths.OldConf);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail("il profilo di RdpManager non si riesce a leggere: " + ex.Message, oldWasRunning: false, newStarted: false);
        }
        var check = ClientProfile.Check(text);
        if (!check.Ok)
            return Fail("il profilo di RdpManager non è valido: " + check.ErrorText, oldWasRunning: false, newStarted: false);

        try
        {
            // il testo si copia così com'è: restano anche l'endpoint LAN e le altre righe del profilo
            WriteProfile(paths.NewConf, text);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail("il profilo non si riesce a copiare: " + ex.Message, oldWasRunning: false, newStarted: false);
        }

        bool oldWasRunning = oldService && services.Query(MigrationPaths.OldServiceName) is TunnelState.Acceso or TunnelState.InAvvio;
        try
        {
            if (oldService)
                services.Stop(MigrationPaths.OldServiceName); // prima si spegne il vecchio: mai due tunnel accesi
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail("il tunnel di RdpManager non si ferma: " + ex.Message, oldWasRunning, newStarted: false);
        }

        try
        {
            TryDelete(paths.NewStatus); // uno stato vecchio non deve sembrare un handshake nuovo
            services.Start(ClientPaths.ServiceName, manual: true);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail("il servizio di marshmelloVPN non parte: " + ex.Message, oldWasRunning, newStarted: true);
        }

        if (!WaitForHandshake())
            return Fail($"nessun handshake col server entro {HandshakeTimeout.TotalSeconds:0} secondi", oldWasRunning, newStarted: true);

        try
        {
            if (oldService)
                services.Delete(MigrationPaths.OldServiceName);
            DeleteOldFiles();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // marshmelloVPN è collegata: il vecchio servizio è fermo e resta solo da togliere. Si segnala ma non si torna indietro.
            Log("Importazione riuscita, ma pulizia incompleta: " + ex.Message);
        }
        var message = "Tunnel di RdpManager importato: marshmelloVPN è collegata.";
        WriteDone(message);
        Log("Importazione: " + message);
        return new MigrationResult(MigrationOutcome.Migrated, message);
    }

    private bool WaitForHandshake()
    {
        var until = utcNow() + HandshakeTimeout;
        while (true)
        {
            if (ReadStatus()?.LastHandshakeUtc is not null)
                return true;
            if (utcNow() >= until)
                return false;
            sleep(PollInterval);
        }
    }

    private VpnStatus? ReadStatus()
    {
        try
        {
            return File.Exists(paths.NewStatus) ? VpnStatus.Parse(File.ReadAllText(paths.NewStatus)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Torna allo stato di partenza: marshmelloVPN spenta e senza il profilo copiato, tunnel di RdpManager acceso se lo era.</summary>
    private MigrationResult Fail(string reason, bool oldWasRunning, bool newStarted)
    {
        var problems = new List<string>();
        if (newStarted)
        {
            try { services.Stop(ClientPaths.ServiceName); }
            catch (Exception ex) when (IsExpected(ex)) { problems.Add("marshmelloVPN non si ferma: " + ex.Message); }
        }
        // senza il profilo copiato marshmelloVPN non si riaccende da sola al prossimo avvio di Windows (mai due tunnel)
        if (File.Exists(paths.OldConf))
            TryDelete(paths.NewConf);
        TryDelete(paths.NewStatus);
        if (oldWasRunning && problems.Count == 0)
        {
            try { services.Start(MigrationPaths.OldServiceName); }
            catch (Exception ex) when (IsExpected(ex)) { problems.Add("il tunnel di RdpManager non riparte: " + ex.Message); }
        }
        var message = "Importazione non riuscita: " + reason + (problems.Count > 0 ? " (" + string.Join("; ", problems) + ")" : "")
                      + ". Il tunnel di RdpManager resta quello di prima.";
        WriteFailed(message);
        Log(message);
        return new MigrationResult(MigrationOutcome.RolledBack, message);
    }

    private void DeleteOldFiles()
    {
        foreach (var f in new[] { paths.OldConf, paths.OldHash, paths.OldStatus, paths.OldInboxConf })
            if (File.Exists(f))
                File.Delete(f);
    }

    private void WriteDone(string message) => WriteReport(paths.Done, "riuscita", message);

    private void WriteFailed(string message) => WriteReport(paths.Failed, "non riuscita", message);

    private void WriteReport(string path, string outcome, string message)
    {
        try
        {
            File.WriteAllText(path, string.Join("\r\n",
                "esito=" + outcome,
                "quando=" + utcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                "motivo=" + message.ReplaceLineEndings(" ")) + "\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("Esito dell'importazione non scritto: " + ex.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;
}
