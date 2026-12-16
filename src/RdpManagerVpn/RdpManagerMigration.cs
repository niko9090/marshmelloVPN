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
    /// <summary>
    /// Importato senza handshake (dalla 2.10.2): il tunnel di RdpManager non era sano già prima, quindi non si torna a una
    /// configurazione che non funziona. marshmelloVPN resta accesa e riprova da sola; vecchio servizio e vecchi file tolti.
    /// </summary>
    MigratedWithoutHandshake,
    /// <summary>marshmelloVPN aveva già il suo profilo: tolti solo il vecchio servizio e i vecchi file.</summary>
    AlreadyConfigured,
    /// <summary>Niente da importare (nessun tunnel di RdpManager su questo PC).</summary>
    NothingToImport,
    /// <summary>Non riuscita: tutto riportato com'era (tunnel di RdpManager di nuovo acceso se lo era).</summary>
    RolledBack,
}

public sealed record MigrationResult(MigrationOutcome Outcome, string Message)
{
    /// <summary>Codice di uscita del comando: 0 riuscito (anche senza handshake, o già a posto), 1 non riuscito, 3 niente da importare.</summary>
    public int ExitCode => Outcome switch
    {
        MigrationOutcome.Migrated or MigrationOutcome.MigratedWithoutHandshake or MigrationOutcome.AlreadyConfigured => 0,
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
/// dell'handshake (stato.txt; vale anche quello via HTTPS). Riuscito: cancella il vecchio servizio e i vecchi file, scrive
/// migrato.txt. Nessun handshake: se il tunnel di RdpManager era sano si torna indietro (ferma marshmelloVPN, toglie il profilo
/// copiato, riaccende il tunnel di RdpManager e scrive migrazione-fallita.txt); se non lo era già prima (RdpManager fa il
/// passaggio anche dopo 24 ore di tunnel non sano: rete che blocca l'UDP, DNS che filtra il nome) si tiene marshmelloVPN, che ha
/// relay, DNS-over-HTTPS e riconferma e riprova da sola, invece di tornare a una configurazione che non funziona.
/// </summary>
public sealed class RdpManagerMigration(MigrationPaths paths, IServiceOps services, Func<DateTime> utcNow,
    Action<TimeSpan> sleep, Action<string>? log = null)
{
    /// <summary>Il primo handshake si aspetta fin qui; di solito arriva in UDP.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Senza handshake dopo <see cref="HandshakeTimeout"/> si aspetta ancora, fino a questo tempo in tutto: intanto il servizio
    /// prova il giro dei modi fino al collegamento via HTTPS (20 s per modo in UDP, poi il relay). Dove l'UDP è bloccato
    /// l'handshake arriva dal relay.
    /// </summary>
    public TimeSpan RelayTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Il tunnel di RdpManager è sano se è acceso e il suo stato.txt ha un handshake più recente di così: la stessa regola che
    /// usa RdpManager per decidere il passaggio (<c>VpnMigrationTrigger.HealthyWindow</c>).
    /// </summary>
    public static readonly TimeSpan OldHealthyWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Il tunnel di RdpManager appena riacceso (RdpManager lo riavvia con <c>--migra</c> subito prima di lanciare l'importazione,
    /// e fermandosi cancella il suo stato.txt) ha ancora da fare il primo handshake: lo si aspetta fino a così dalla sua
    /// accensione, prima di dire che non è sano.
    /// </summary>
    public static readonly TimeSpan OldStartGrace = TimeSpan.FromSeconds(30);

    /// <summary>La riga nel registro quando si tiene marshmelloVPN senza handshake.</summary>
    public const string KeptWithoutHandshakeLog = "Importazione: importata senza handshake: riprovo da sola.";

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
        bool oldHealthy = OldTunnelHealthy(oldWasRunning); // letto prima di fermarlo: dopo il suo stato.txt non dice più niente
        Log(oldHealthy
            ? "Importazione: il tunnel di RdpManager è sano (handshake recente): se marshmelloVPN non si collega si torna a quello."
            : "Importazione: il tunnel di RdpManager non è sano (spento, o senza handshake da più di 5 minuti): marshmelloVPN si tiene anche senza handshake.");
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

        var connected = WaitForHandshake();
        if (connected is null && oldHealthy)
            return Fail($"nessun handshake col server entro {RelayTimeout.TotalSeconds:0} secondi, né in UDP né via HTTPS", oldWasRunning, newStarted: true);

        try
        {
            // anche senza handshake (tunnel di prima non sano): marshmelloVPN resta accesa, e il vecchio servizio non deve
            // ripartire al prossimo avvio di Windows (mai due tunnel con la stessa chiave)
            if (oldService)
                services.Delete(MigrationPaths.OldServiceName);
            DeleteOldFiles();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // marshmelloVPN resta: il vecchio servizio è fermo e resta solo da togliere. Si segnala ma non si torna indietro.
            Log("Importazione riuscita, ma pulizia incompleta: " + ex.Message);
        }
        if (connected is null)
        {
            const string kept = "importata senza handshake: il tunnel di RdpManager non funzionava già prima (spento, o senza "
                                + "contatto col server da più di 5 minuti), quindi non torno a quello. marshmelloVPN resta accesa e "
                                + "riprova da sola (collegamento via HTTPS, DNS-over-HTTPS, riconferma).";
            WriteDone(kept);
            Log(KeptWithoutHandshakeLog + " Il tunnel di RdpManager non funzionava già prima: non torno a quello.");
            return new MigrationResult(MigrationOutcome.MigratedWithoutHandshake, kept);
        }
        var message = connected.ViaHttps
            ? "Tunnel di RdpManager importato: marshmelloVPN è collegata (via HTTPS: la rete blocca WireGuard in UDP)."
            : "Tunnel di RdpManager importato: marshmelloVPN è collegata.";
        WriteDone(message);
        Log("Importazione: " + message);
        return new MigrationResult(MigrationOutcome.Migrated, message);
    }

    /// <summary>
    /// Aspetta un handshake di marshmelloVPN (in UDP o via HTTPS): fino a <see cref="HandshakeTimeout"/>, poi, se non c'è,
    /// fino a <see cref="RelayTimeout"/> in tutto mentre il servizio prova il relay. Lo stato con l'handshake, o null. Il tempo
    /// si conta con le attese fatte, non con l'ora di Windows (che si può spostare).
    /// </summary>
    private VpnStatus? WaitForHandshake()
    {
        var waited = TimeSpan.Zero;
        bool extended = false;
        while (true)
        {
            if (ReadStatus() is { LastHandshakeUtc: not null } status)
                return status;
            if (waited >= RelayTimeout)
                return null;
            if (!extended && waited >= HandshakeTimeout)
            {
                extended = true;
                Log($"Importazione: nessun handshake entro {HandshakeTimeout.TotalSeconds:0} secondi (l'UDP non risponde): aspetto il giro "
                    + $"dei modi col collegamento via HTTPS, fino a {RelayTimeout.TotalSeconds:0} secondi in tutto.");
            }
            sleep(PollInterval);
            waited += PollInterval;
        }
    }

    /// <summary>
    /// Il tunnel di RdpManager è sano: acceso e con un handshake da meno di <see cref="OldHealthyWindow"/> nel suo stato.txt.
    /// Appena riacceso (stato assente, o senza handshake e acceso da meno di <see cref="OldStartGrace"/>) si aspetta il suo
    /// primo handshake fino a <see cref="OldStartGrace"/>. Spento, o ancora senza handshake: non sano (come per RdpManager).
    /// Stato che non si legge: sano, cioè come prima della 2.10.2 (senza handshake si torna indietro).
    /// </summary>
    private bool OldTunnelHealthy(bool oldWasRunning)
    {
        if (!oldWasRunning)
            return false;
        var waited = TimeSpan.Zero;
        while (true)
        {
            VpnStatus? status;
            try
            {
                status = File.Exists(paths.OldStatus) ? VpnStatus.Parse(File.ReadAllText(paths.OldStatus)) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
            var now = utcNow();
            if (status?.LastHandshakeUtc is { } hs)
                return VpnStatus.HandshakeAge(hs, now) < OldHealthyWindow;
            bool justStarted = status is null || status.StartedUtc is { } s && now - s < OldStartGrace;
            if (!justStarted || waited >= OldStartGrace)
                return false;
            if (waited == TimeSpan.Zero)
                Log($"Importazione: il tunnel di RdpManager è appena ripartito: aspetto il suo primo handshake (fino a {OldStartGrace.TotalSeconds:0} secondi) per sapere se è sano.");
            sleep(PollInterval);
            waited += PollInterval;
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
