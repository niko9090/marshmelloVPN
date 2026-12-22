using System.Text;
using System.Text.Json;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// La riconferma (rdpm-sync 1.4.0; docs/contratto-marshmellovpn.md, «La riconferma»): l'icona richiede al server il profilo
/// di questo PC con <c>POST /v1/vpn/devices</c> <c>{name, publicKey, address}</c> un minuto dopo il suo avvio o
/// l'accensione del servizio, e poi ogni 15 minuti. Così un PC tolto per inattività o eliminato dalla plancia torna da solo
/// nella rete (di solito con lo stesso indirizzo), e un cambio di nome o di indirizzo fatto dalla plancia arriva al PC.
/// <para>
/// La fa l'icona perché ha l'account (cifrato per l'utente: il servizio, che è SYSTEM, non lo legge). Il profilo invece lo
/// legge solo il servizio: chiave pubblica e indirizzo arrivano dalla sua parte pubblica (<see cref="VpnPcIdentity"/>,
/// che solo SYSTEM e amministratori possono scrivere), e un indirizzo nuovo torna al servizio con
/// <see cref="VpnAddressChange"/>: lui riscrive la riga Address di vpn.conf e riaccende il tunnel. La chiave privata non
/// esce mai dal profilo.
/// </para>
/// <para>
/// Si riconferma solo un PC dell'account: uno che l'icona ha visto nell'elenco dei PC come PC gestito di questo account
/// (stesso indirizzo, tunnel e PC collegati), oppure uno il cui profilo dell'utente (vpn.json) è nato dalla registrazione
/// con la stessa chiave. Un profilo importato da file senza account, o un PC che il server elenca come messo a mano in
/// wg0.conf, non si riconferma mai: il server lo prenderebbe per un PC nuovo. Dalla 2.10.2 l'elenco dei PC arriva solo con
/// la VPN collegata: senza, vale l'ultimo elenco visto (<see cref="ManualFileName"/>) e poi il segno «PC dell'account».
/// </para>
/// <para>
/// Il controllo dell'elenco (dalla 2.10.2): all'avvio dell'icona (dopo un minuto) e poi ogni 15 minuti l'icona legge i PC
/// dell'account (<c>GET /v1/vpn/devices</c>, con le chiavi pubbliche) e guarda se la chiave di questo PC c'è ancora. Se
/// manca (PC tolto per inattività o dalla plancia) la riconferma parte subito e lo rimette. Il controllo si fa anche subito
/// quando il servizio scrive nello stato che il server risponde via HTTPS ma non accetta questo PC (<c>nonaccettato=1</c>).
/// Se il server non accetta il PC e la riconferma non può rimetterlo (nessun account, password che non vale più, PC che non
/// risulta dell'account), una volta sola l'icona chiede di accedere di nuovo (<see cref="NotInNetworkText"/>). Il servizio
/// da solo non chiede niente al server: senza icona non ci sono controlli.
/// </para>
/// </summary>
internal sealed class VpnReconfirmer
{
    /// <summary>Il segno «questo PC è dell'account», con il nome che il server gli dà, nella cartella dell'utente.</summary>
    public const string StateFileName = "riconferma.json";

    /// <summary>
    /// Il segno «il server elenca questo PC come messo a mano in wg0.conf» (la sua chiave pubblica), nella cartella
    /// dell'utente. Dalla 2.10.2 l'elenco di tutti i PC arriva solo con la VPN collegata, e un PC tolto dal server non si
    /// collega più: così quello che diceva l'ultimo elenco visto vale anche dopo un riavvio con la VPN giù.
    /// </summary>
    public const string ManualFileName = "messo-a-mano.txt";

    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    /// <summary>
    /// Non ancora possibile (niente account, parte pubblica del profilo o elenco dei PC: la prima occhiata all'elenco arriva
    /// insieme alla prima riconferma): si riguarda dopo poco, senza rete.
    /// </summary>
    public static readonly TimeSpan NotReadyRetry = TimeSpan.FromSeconds(10);

    /// <summary>L'avviso, una volta sola, quando il PC non è più nella rete e la riconferma non lo può rimettere.</summary>
    public const string NotInNetworkText = "Questo PC non è più nella rete: accedi di nuovo per rimetterlo";

    /// <summary>Il segno salvato: la chiave pubblica di questo PC è un PC dell'account (server, utente) con questo nome.</summary>
    internal sealed record State(string PublicKey, string Server, string User, string Name);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Func<DateTime> _now;
    private readonly Func<VpnPcIdentity?> _identity;
    private readonly Func<VpnAccount?> _account;
    private readonly Func<bool> _tunnelUp;
    private readonly Func<string, string, string, CancellationToken, Task<VpnGrant>> _request;
    private readonly string _statePath;
    private readonly string _profilePath;
    private readonly string _changePath;
    private readonly string _manualPath;
    private readonly Action<string> _log;
    private DateTime _dueUtc;
    private bool _running;
    private bool? _manualListed; // null = elenco dei PC non letto in questa sessione (vedi ManualListed)
    private string? _lastLogKey;  // l'ultima riga scritta, per non ripeterla a ogni giro
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>>? _accountKeys;
    private readonly Func<bool>? _notAccepted;
    private readonly Action? _notInNetwork;
    private DateTime _checkDueUtc;   // il prossimo controllo dell'elenco dei PC dell'account
    private bool _refusedSeen;       // l'ultimo stato del servizio diceva «il server non accetta questo PC»
    private bool _missingNow;        // il controllo ha appena visto che la chiave manca: la riconferma che segue la rimette
    private bool _told;              // l'avviso «non è più nella rete» è già stato mostrato (fino a quando la VPN torna)

    /// <param name="identity">La parte pubblica del profilo (null = profilo non completo o non protetto).</param>
    /// <param name="account">L'account dell'icona, null se non c'è o se la password salvata non vale più.</param>
    /// <param name="tunnelUp">Il tunnel è acceso e ha un handshake recente (per riconoscere il PC nell'elenco).</param>
    /// <param name="request">Nome, chiave pubblica e indirizzo → profilo dal server (con un nuovo accesso se il token è scaduto).</param>
    /// <param name="workFolder">Cartella privata dell'utente: il segno (<see cref="StateFileName"/>) e vpn.json.</param>
    /// <param name="changePath">Dove lasciare al servizio l'indirizzo nuovo (indirizzo-nuovo.txt).</param>
    /// <param name="accountKeys">Le chiavi pubbliche dei PC dell'account (<c>GET /v1/vpn/devices</c>); null = nessun controllo.</param>
    /// <param name="notAccepted">Lo stato del servizio dice che il server risponde via HTTPS ma non accetta questo PC.</param>
    /// <param name="notInNetwork">Mostra l'avviso <see cref="NotInNetworkText"/> col pulsante per accedere (una volta sola).</param>
    public VpnReconfirmer(Func<DateTime> now, Func<VpnPcIdentity?> identity, Func<VpnAccount?> account, Func<bool> tunnelUp,
        Func<string, string, string, CancellationToken, Task<VpnGrant>> request, string workFolder, string changePath, Action<string> log,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? accountKeys = null, Func<bool>? notAccepted = null,
        Action? notInNetwork = null)
    {
        _accountKeys = accountKeys;
        _notAccepted = notAccepted;
        _notInNetwork = notInNetwork;
        _now = now;
        _identity = identity;
        _account = account;
        _tunnelUp = tunnelUp;
        _request = request;
        _statePath = Path.Combine(workFolder, StateFileName);
        _manualPath = Path.Combine(workFolder, ManualFileName);
        _profilePath = Path.Combine(workFolder, ClientConfigApplier.ProfileFileName);
        _changePath = changePath;
        _log = log;
        _dueUtc = now() + FirstDelay;
        _checkDueUtc = _dueUtc;
    }

    /// <summary>Quando tocca al prossimo controllo dell'elenco dei PC dell'account.</summary>
    public DateTime CheckDueUtc => _checkDueUtc;

    /// <summary>Quando tocca alla prossima riconferma.</summary>
    public DateTime DueUtc => _dueUtc;

    /// <summary>Il servizio si è appena acceso: la prossima riconferma fra un minuto (se non era già prima).</summary>
    public void ServiceStarted()
    {
        var soon = _now() + FirstDelay;
        if (soon < _dueUtc)
            _dueUtc = soon;
    }

    /// <summary>
    /// L'elenco dei PC appena letto (dall'occhiata dell'icona o dalla plancia): dice se questo PC è messo a mano nel server e,
    /// la prima volta, se è un PC gestito di questo account (allora si salva il segno con il suo nome). Mai un'eccezione.
    /// </summary>
    public void ObserveDevices(IReadOnlyList<VpnDashboardDevice> devices)
    {
        try
        {
            Observe(devices);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // il segno si salva alla prossima occhiata
        }
    }

    private void Observe(IReadOnlyList<VpnDashboardDevice> devices)
    {
        if (_account() is not { } account || SafeIdentity() is not { } id)
            return;
        var manual = VpnReconfirm.ManualDeviceId(id.PublicKey);
        _manualListed = devices.Any(d => d.DeviceId == manual);
        var state = LoadState();
        if (_manualListed == true)
        {
            if (state is not null && state.PublicKey == id.PublicKey)
                File.Delete(_statePath); // messo a mano nel server: non è (più) un PC dell'account
            if (!ManualMarked(id))
                File.WriteAllText(_manualPath, id.PublicKey); // vale anche dopo un riavvio con la VPN giù (senza elenco)
            return;
        }
        if (File.Exists(_manualPath))
            File.Delete(_manualPath);
        if (state is not null && state.PublicKey == id.PublicKey && SameAccount(state, account))
            return; // già segnato: il nome lo aggiorna la riconferma, legata alla chiave
        if (!_tunnelUp())
            return;
        // il PC collegato all'indirizzo di questo tunnel collegato: è lui (un indirizzo rimasto libero e dato a un altro PC
        // non sarebbe collegato insieme a questo tunnel)
        var row = devices.FirstOrDefault(d => d.Connected && VpnReconfirm.IpOnly(d.Address) == id.Ip
                                              && d.DeviceId is { } deviceId && deviceId.StartsWith("dev-", StringComparison.Ordinal)
                                              && d.Owner is { Length: > 0 } owner
                                              && SyncCrypto.NormalizeUser(owner) == SyncCrypto.NormalizeUser(account.Username));
        if (row is not null)
            SaveState(new State(id.PublicKey, account.ServerUrl, account.Username, VpnProvisioning.SafeName(row.Name)));
    }

    /// <summary>Il giro del timer dell'icona: se è ora, il controllo dell'elenco e poi la riconferma. Mai un'eccezione.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        var t = _now();
        if (_running)
            return;
        bool refused = Safe(_notAccepted);
        if (refused && !_refusedSeen)
            _checkDueUtc = t; // il servizio dice che il server non accetta questo PC: si guarda subito l'elenco
        _refusedSeen = refused;
        if (Safe(_tunnelUp))
            _told = false; // la VPN va: un'altra volta l'avviso può tornare
        bool checkDue = _accountKeys is not null && t >= _checkDueUtc;
        if (!checkDue && t < _dueUtc)
            return;
        _running = true;
        try
        {
            if (checkDue)
                await CheckDueAsync(t, refused, ct);
            if (t >= _dueUtc)
                await ReconfirmDueAsync(t, ct);
        }
        finally
        {
            _missingNow = false;
            _running = false;
        }
    }

    private static bool Safe(Func<bool>? read)
    {
        try
        {
            return read?.Invoke() == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Il controllo dell'elenco, con i suoi tempi: ogni 15 minuti, o dopo 10 secondi se non si può ancora fare.</summary>
    private async Task CheckDueAsync(DateTime t, bool refused, CancellationToken ct)
    {
        bool done = false;
        try
        {
            done = await CheckPresenceAsync(refused, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // l'icona si chiude
        }
        catch (Exception ex)
        {
            done = true;
            LogOnce("controllo:" + ex.GetType().Name, $"Controllo dell'elenco dei PC non riuscito: {ex.Message} Riprovo fra 15 minuti.");
        }
        _checkDueUtc = t + (done ? Interval : NotReadyRetry);
    }

    /// <summary>
    /// Guarda se la chiave di questo PC è ancora fra i PC dell'account. Manca: riconferma subito (se è un PC dell'account),
    /// altrimenti l'avviso per accedere. Vero se il controllo è fatto (riuscito o no), falso se non si può ancora fare.
    /// </summary>
    internal async Task<bool> CheckPresenceAsync(bool refused, CancellationToken ct = default)
    {
        if (SafeIdentity() is not { } id)
            return false;
        if (_account() is not { } account)
        {
            // nessun account usabile (mai fatto l'accesso, o uscito): l'elenco non si legge. Se il servizio vede che il server
            // non accetta il PC, la riconferma che lo rimetterebbe ha bisogno dell'account
            if (refused && KnownToAnAccount(id))
                Tell("Il server non accetta più questo PC e senza account non posso rimetterlo con la riconferma.");
            else if (refused)
                LogOnce("rifiutato-senza-account", "Il server non accetta più questo PC, e il suo profilo non viene da un account: "
                                                   + "serve un profilo nuovo da chi gestisce il server.");
            return true;
        }
        var manual = ManualListed(id);
        if (manual is null)
            return false; // non si sa ancora se il PC è messo a mano nel server (nessun elenco visto, e non risulta dell'account)
        IReadOnlyList<string> keys;
        try
        {
            keys = await _accountKeys!(ct);
        }
        catch (PasswordChangedException ex)
        {
            LogOnce("password", "Controllo dell'elenco dei PC sospeso: " + ex.Message);
            if (refused)
                Tell("Il server non accetta più questo PC e la password salvata non vale più: non posso rimetterlo con la riconferma.");
            return true;
        }
        catch (SyncServerException ex)
        {
            LogOnce($"controllo-server:{(int)ex.Status}:{ex.Code}",
                $"Controllo dell'elenco dei PC non riuscito ({(int)ex.Status} {ex.Code}: {Explain(ex)}): riprovo fra 15 minuti.");
            return true;
        }
        catch (Exception ex) when (ex is SyncUnreachableException or HttpRequestException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            LogOnce("controllo-rete", "Controllo dell'elenco dei PC non riuscito: il server non è raggiungibile. Riprovo fra 15 minuti.");
            return true;
        }
        if (keys.Contains(id.PublicKey, StringComparer.Ordinal))
        {
            _told = false;
            return true;
        }
        if (manual == true)
            return true; // messo a mano in wg0.conf: non è di nessun account, non manca a nessuno
        if (NameFor(id, account) is not null)
        {
            // tolto dal server (PC inattivi, eliminato dalla plancia): la riconferma lo rimette, subito
            _log("Questo PC non è più nell'elenco dei PC dell'account (tolto dal server): lo rimetto subito con la riconferma.");
            _lastLogKey = null;
            _missingNow = true;
            _dueUtc = DateTime.MinValue;
            return true;
        }
        LogOnce("controllo-altro", $"Questo PC non è nell'elenco dei PC dell'account {account.Username} e non risulta suo: non posso rimetterlo con la riconferma.");
        if (refused)
            Tell("Il server non accetta più questo PC e non è fra i PC dell'account.");
        return true;
    }

    /// <summary>
    /// Il server elenca questo PC come messo a mano? Dall'elenco visto in questa sessione. Senza (dalla 2.10.2 l'elenco arriva
    /// solo con la VPN collegata, e un PC tolto dal server non si collega più): dal segno dell'ultimo elenco visto
    /// (<see cref="ManualFileName"/>), poi «no» per un PC che risulta dell'account (il segno della riconferma o il profilo
    /// nato dalla registrazione, con la stessa chiave). Altrimenti non si sa (null).
    /// </summary>
    private bool? ManualListed(VpnPcIdentity id)
    {
        if (_manualListed is { } seen)
            return seen;
        if (ManualMarked(id))
            return true;
        return KnownToAnAccount(id) ? false : null;
    }

    /// <summary>L'ultimo elenco visto diceva che questo PC è messo a mano. Segno che non si legge: sì, per prudenza (niente riconferma).</summary>
    private bool ManualMarked(VpnPcIdentity id)
    {
        try
        {
            return File.Exists(_manualPath) && File.ReadAllText(_manualPath).Trim() == id.PublicKey;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>La chiave di questo PC viene da un account: il segno della riconferma o il profilo nato dalla registrazione.</summary>
    private bool KnownToAnAccount(VpnPcIdentity id)
    {
        if (LoadState() is { } state && state.PublicKey == id.PublicKey)
            return true;
        try
        {
            return File.Exists(_profilePath) && VpnProfile.Load(_profilePath) is { LanEndpointAsked: true } profile
                   && profile.PublicKey == id.PublicKey;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return false;
        }
    }

    /// <summary>L'avviso per accedere di nuovo, una volta sola (finché la VPN non torna), con una riga nel registro.</summary>
    private void Tell(string why)
    {
        if (_told)
            return;
        _told = true;
        _log(why + " Chiedo di accedere di nuovo.");
        try
        {
            _notInNetwork?.Invoke();
        }
        catch (InvalidOperationException)
        {
            // l'icona si sta chiudendo
        }
    }

    /// <summary>La riconferma, con i suoi tempi: ogni 15 minuti, o dopo 10 secondi se non si può ancora fare.</summary>
    private async Task ReconfirmDueAsync(DateTime t, CancellationToken ct)
    {
        bool asked = false;
        try
        {
            asked = await RunOnceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // l'icona si chiude
        }
        catch (Exception ex)
        {
            // un file di questo PC che non si legge o non si scrive, un indirizzo del server rovinato…: l'icona non deve
            // cadere per un aiuto in sottofondo
            asked = true;
            LogOnce("errore:" + ex.GetType().Name, $"Riconferma non riuscita: {ex.Message} Riprovo fra 15 minuti.");
        }
        finally
        {
            _dueUtc = t + (asked ? Interval : NotReadyRetry);
        }
    }

    /// <summary>Una riconferma, se si può fare. Vero se si è chiesto al server (riuscita o no).</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken ct = default)
    {
        if (_account() is not { } account || SafeIdentity() is not { } id || ManualListed(id) != false)
            return false;
        if (NameFor(id, account) is not { } name)
            return false; // non è (o non si sa se è) un PC dell'account
        VpnGrant grant;
        try
        {
            grant = await _request(name, id.PublicKey, id.Ip, ct);
        }
        catch (SyncServerException ex)
        {
            // 409 (spostato in un altro account, troppi PC, rete piena), 503, 401 anche dopo il nuovo accesso…: non si cambia niente
            LogOnce($"server:{(int)ex.Status}:{ex.Code}",
                $"Riconferma non riuscita ({(int)ex.Status} {ex.Code}: {Explain(ex)}): non cambio niente, riprovo fra 15 minuti.");
            return true;
        }
        catch (SyncUnreachableException ex)
        {
            LogOnce("rete", $"Riconferma non riuscita: il server non è raggiungibile ({ex.Message}). Non cambio niente, riprovo fra 15 minuti.");
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogOnce("rete", "Riconferma non riuscita: il server non è raggiungibile (tempo scaduto). Non cambio niente, riprovo fra 15 minuti.");
            return true;
        }
        catch (PasswordChangedException ex)
        {
            LogOnce("password", "Riconferma sospesa: " + ex.Message);
            if (_missingNow)
                Tell("Questo PC non è più nella rete e la password salvata non vale più: non posso rimetterlo con la riconferma.");
            return true;
        }
        catch (InvalidOperationException ex)
        {
            LogOnce("account", "Riconferma non riuscita: " + ex.Message);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or HttpRequestException)
        {
            LogOnce("risposta", "Riconferma non riuscita: risposta del server non valida. Non cambio niente, riprovo fra 15 minuti.");
            return true;
        }
        Apply(grant, id, name, account);
        return true;
    }

    private static string Explain(SyncServerException ex) => ex.Code switch
    {
        "key_in_use" => "la chiave di questo PC è registrata in un altro account",
        "vpn_disabled" => "il server non offre la VPN automatica",
        _ => ex.Message,
    };

    /// <summary>
    /// Il profilo ricevuto: indirizzo diverso → al servizio, che riaccende il tunnel; solo il nome → si salva e basta; niente
    /// di diverso → niente da fare.
    /// </summary>
    private void Apply(VpnGrant grant, VpnPcIdentity id, string name, VpnAccount account)
    {
        var oldIp = id.Ip;
        var newIp = VpnReconfirm.IpOnly(grant.Address);
        bool addressChanged = newIp.Length > 0 && newIp != oldIp;
        var newName = grant.Name.Length > 0 ? grant.Name : name;
        bool nameChanged = newName != name;
        if (addressChanged)
        {
            if (!VpnAddressChange.IsAcceptable(id.Address, grant.Address))
            {
                LogOnce("fuori:" + grant.Address,
                    $"Riconferma: il server dà a questo PC l'indirizzo {grant.Address}, fuori dalla rete della VPN di adesso: non lo applico.");
                return;
            }
            new VpnAddressChange(id.PublicKey, id.Address, grant.Address).Write(_changePath);
            LogOnce("indirizzo:" + oldIp + ">" + newIp,
                $"Riconferma: il server ha dato a questo PC l'indirizzo {newIp} (prima {oldIp}): lo passo al servizio, che riaccende il tunnel.");
        }
        if (nameChanged)
            LogOnce("nome:" + newName, $"Riconferma: il nome di questo PC sul server ora è «{newName}» (prima «{name}»): salvato, il tunnel non cambia.");
        else if (!addressChanged)
            _lastLogKey = null; // tutto come prima: un guasto che torna si scrive di nuovo
        SaveState(new State(id.PublicKey, account.ServerUrl, account.Username, newName));
        if (addressChanged || nameChanged)
            UpdateUserProfile(id.PublicKey, addressChanged ? grant.Address : null, nameChanged ? newName : null);
    }

    /// <summary>
    /// Il nome da mandare: quello del segno (l'ultimo dato dal server per questa chiave), altrimenti quello del profilo
    /// dell'utente nato dalla registrazione con la stessa chiave. Null: non è un PC dell'account, niente riconferma.
    /// </summary>
    private string? NameFor(VpnPcIdentity id, VpnAccount account)
    {
        if (LoadState() is { } state && state.PublicKey == id.PublicKey && SameAccount(state, account) && state.Name.Length > 0)
            return state.Name;
        if (File.Exists(_profilePath) && VpnProfile.Load(_profilePath) is { LanEndpointAsked: true, PcName.Length: > 0 } profile
            && profile.PublicKey == id.PublicKey)
            return profile.PcName;
        return null;
    }

    /// <summary>
    /// Il profilo dell'utente (vpn.json, se c'è ed ha la stessa chiave) prende indirizzo e nome nuovi: ricaricando il file di
    /// configurazione non torna l'indirizzo vecchio. Il resto del profilo non si tocca.
    /// </summary>
    private void UpdateUserProfile(string publicKey, string? address, string? name)
    {
        if (!File.Exists(_profilePath))
            return;
        var profile = VpnProfile.Load(_profilePath);
        if (profile.PublicKey != publicKey)
            return;
        if (address is not null)
            profile.Address = address;
        if (name is not null)
            profile.PcName = name;
        profile.Save(_profilePath);
    }

    private VpnPcIdentity? SafeIdentity()
    {
        try
        {
            return _identity();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static bool SameAccount(State state, VpnAccount account)
        => VpnReconfirm.SameAccount(state.Server, state.User, account.ServerUrl, account.Username);

    private State? LoadState()
    {
        try
        {
            return File.Exists(_statePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_statePath), JsonOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Salva il segno, solo se cambia (file temporaneo e poi al suo posto).</summary>
    private void SaveState(State state)
    {
        if (LoadState() == state)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        var tmp = _statePath + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, _statePath, overwrite: true);
    }

    /// <summary>Una riga nel registro, ma non la stessa del giro prima.</summary>
    private void LogOnce(string key, string line)
    {
        if (_lastLogKey == key)
            return;
        _lastLogKey = key;
        _log(line);
    }
}
