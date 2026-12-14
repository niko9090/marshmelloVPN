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
/// wg0.conf, non si riconferma mai: il server lo prenderebbe per un PC nuovo.
/// </para>
/// </summary>
internal sealed class VpnReconfirmer
{
    /// <summary>Il segno «questo PC è dell'account», con il nome che il server gli dà, nella cartella dell'utente.</summary>
    public const string StateFileName = "riconferma.json";

    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    /// <summary>
    /// Non ancora possibile (niente account, parte pubblica del profilo o elenco dei PC: la prima occhiata all'elenco arriva
    /// insieme alla prima riconferma): si riguarda dopo poco, senza rete.
    /// </summary>
    public static readonly TimeSpan NotReadyRetry = TimeSpan.FromSeconds(10);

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
    private readonly Action<string> _log;
    private DateTime _dueUtc;
    private bool _running;
    private bool? _manualListed; // null = elenco dei PC non ancora letto: non si sa se il PC è messo a mano
    private string? _lastLogKey;  // l'ultima riga scritta, per non ripeterla a ogni giro

    /// <param name="identity">La parte pubblica del profilo (null = profilo non completo o non protetto).</param>
    /// <param name="account">L'account dell'icona, null se non c'è o se la password salvata non vale più.</param>
    /// <param name="tunnelUp">Il tunnel è acceso e ha un handshake recente (per riconoscere il PC nell'elenco).</param>
    /// <param name="request">Nome, chiave pubblica e indirizzo → profilo dal server (con un nuovo accesso se il token è scaduto).</param>
    /// <param name="workFolder">Cartella privata dell'utente: il segno (<see cref="StateFileName"/>) e vpn.json.</param>
    /// <param name="changePath">Dove lasciare al servizio l'indirizzo nuovo (indirizzo-nuovo.txt).</param>
    public VpnReconfirmer(Func<DateTime> now, Func<VpnPcIdentity?> identity, Func<VpnAccount?> account, Func<bool> tunnelUp,
        Func<string, string, string, CancellationToken, Task<VpnGrant>> request, string workFolder, string changePath, Action<string> log)
    {
        _now = now;
        _identity = identity;
        _account = account;
        _tunnelUp = tunnelUp;
        _request = request;
        _statePath = Path.Combine(workFolder, StateFileName);
        _profilePath = Path.Combine(workFolder, ClientConfigApplier.ProfileFileName);
        _changePath = changePath;
        _log = log;
        _dueUtc = now() + FirstDelay;
    }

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
            return;
        }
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

    /// <summary>Il giro del timer dell'icona: se è ora, una riconferma. Mai un'eccezione.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        var t = _now();
        if (_running || t < _dueUtc)
            return;
        _running = true;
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
            _running = false;
        }
    }

    /// <summary>Una riconferma, se si può fare. Vero se si è chiesto al server (riuscita o no).</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken ct = default)
    {
        if (_account() is not { } account || SafeIdentity() is not { } id || _manualListed != false)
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
