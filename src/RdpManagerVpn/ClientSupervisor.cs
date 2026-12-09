using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>Regole del servizio: quando accendere all'avvio e quando il tunnel va considerato caduto.</summary>
public static class ServicePolicy
{
    /// <summary>Argomento con cui l'icona avvia il servizio su richiesta dell'utente («Connetti»).</summary>
    public const string ManualArgument = "--manuale";

    /// <summary>Senza nessun handshake dopo l'accensione, oltre questo tempo il server non risponde.</summary>
    public static readonly TimeSpan FirstHandshakeTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Con keepalive di 25 s WireGuard rinnova l'handshake circa ogni 2 minuti: oltre 5 il tunnel è morto.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Senza handshake dopo questo tempo lo stato mostrato diventa «server non raggiungibile» invece di «connessione in corso».</summary>
    public static readonly TimeSpan NoContactGrace = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    /// <summary>Il servizio parte con Windows ma accende il tunnel solo se «Avvia con Windows» è sì, o se l'utente l'ha chiesto.</summary>
    public static bool ShouldConnectAtStart(ClientSettings settings, bool manualStart) => manualStart || settings.AvviaConWindows;

    public static bool NeedsReconnect(ClientSettings settings, VpnStatus? status, DateTime startedUtc, DateTime nowUtc)
    {
        if (!settings.RiconnettiDaSolo)
            return false;
        if (status is null) // l'adattatore non risponde più
            return true;
        return status.LastHandshakeUtc is { } hs
            ? nowUtc - hs > HandshakeTimeout
            : nowUtc - startedUtc > FirstHandshakeTimeout;
    }
}

/// <summary>
/// Il ciclo del servizio, un passo alla volta (<see cref="Tick"/> ogni due secondi): accende il tunnel, ne rilegge lo stato
/// e, se «Riconnetti da solo» è attivo, lo ricrea quando cade o quando l'accensione fallisce (rete non ancora pronta all'avvio).
/// Senza handshake prova un modo dopo l'altro (<see cref="VpnEndpointChoice.Order"/>): endpoint pubblico, endpoint LAN e,
/// con <paramref name="relayBridge"/>, il collegamento di riserva via HTTPS per le reti che bloccano WireGuard.
/// </summary>
/// <param name="relayBridge">Crea il ponte del collegamento via HTTPS (null = senza: l'ordine resta quello di prima).</param>
/// <param name="relayRoute">
/// Dove va la connessione del relay (diretta o da un proxy, e l'IPv4 da tenere fuori dal tunnel), cercato all'accensione col
/// relay per al massimo <see cref="RelayLookupTimeout"/> (prove: un finto). Predefinito: <see cref="VpnRelayRoute.FindAsync"/>
/// col proxy di sistema, lo stesso del ponte.
/// </param>
/// <param name="localGateways">
/// I gateway IPv4 del PC, che con gli indirizzi dicono su che rete è (predefinito <see cref="VpnEndpointChoice.LocalGateways"/>;
/// con <paramref name="localAddresses"/> finto e senza questo, nessun gateway).
/// </param>
public sealed class ClientSupervisor(VpnTunnelRunner runner, Func<ClientProfileResult> loadProfile,
    Func<ClientSettings> loadSettings, Func<DateTime> now, Action<string> log,
    Func<IReadOnlyList<System.Net.IPAddress>>? localAddresses = null,
    Func<CancellationToken, Task<bool>>? internetCheck = null,
    Func<IVpnRelayBridge>? relayBridge = null,
    Func<Uri, CancellationToken, Task<VpnRelayRoute>>? relayRoute = null,
    Func<IReadOnlyList<System.Net.IPAddress>>? localGateways = null)
{
    /// <summary>Tentativi della prova di Internet con l'uscita accesa, prima di spegnerla da sola.</summary>
    public const int ExitProbeAttempts = 3;
    public static readonly TimeSpan ExitProbeRetry = TimeSpan.FromSeconds(5);
    /// <summary>Con l'uscita accesa il server deve rispondere entro questo tempo; se no si riaccende senza e si riprova più tardi.</summary>
    public static readonly TimeSpan ExitHandshakeTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan ExitPause = TimeSpan.FromMinutes(5);
    /// <summary>
    /// Gli indirizzi IPv4 del PC sono diversi da quelli dell'accensione da almeno questo tempo: si riaccende dal primo modo,
    /// in qualunque modo si sia, senza aspettare i 5 minuti senza handshake. Un Wi-Fi che cade e torna in pochi secondi con
    /// gli stessi indirizzi non riaccende niente.
    /// </summary>
    public static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(6);

    /// <summary>Fra due riaccensioni per cambio di rete almeno così: con indirizzi che cambiano di continuo il tunnel deve poter fare l'handshake.</summary>
    public static readonly TimeSpan NetworkRestartMinInterval = TimeSpan.FromSeconds(60);

    /// <summary>All'accensione col relay, la ricerca di proxy e indirizzo del server non ferma il ciclo del servizio più di così.</summary>
    public static readonly TimeSpan RelayLookupTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Con l'uscita trattenuta la ricerca si rifà in sottofondo ogni <see cref="ExitPause"/>; oltre questo tempo si abbandona.</summary>
    public static readonly TimeSpan RouteSearchTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<CancellationToken, Task<bool>> _internetCheck = internetCheck
        ?? (ct => VpnExit.InternetRespondsAsync(TimeSpan.FromSeconds(4), ct));
    private DateTime _startedUtc;
    private bool _exitApplied;     // il tunnel acceso ha l'uscita da casa
    private bool _exitVerified;    // e la prova di Internet è riuscita
    private bool _exitUnavailable; // il server non la permette: resta spenta finché non si toglie e rimette la spunta
    private Task<bool>? _exitProbe;
    private int _exitProbeFailures;
    private DateTime _exitProbeNextUtc;
    private DateTime _exitPausedUntilUtc = DateTime.MinValue; // nessuna risposta del server con l'uscita: pausa prima di riprovare
    private bool _exitWithheld;    // col relay non si è trovato l'IPv4 da tenere fuori: uscita trattenuta, si cerca in sottofondo
    private Task<VpnRelayRoute>? _routeSearch;   // la ricerca in sottofondo in corso (uscita trattenuta)
    private DateTime _routeSearchNextUtc, _routeSearchGiveUpUtc;
    private (Uri Address, VpnRelayRoute Route)? _routeFound; // trovata in sottofondo: la usa la prossima accensione
    private VpnPath? _path;        // modo in uso (null = da scegliere dall'inizio): ricordato finché il servizio gira
    private bool _pathKnown;       // il modo in uso ha già dato un handshake («conosciuto»: si resta lì)
    private IReadOnlyList<VpnPath> _order = [VpnPath.Pubblico];
    private bool _hasLan;
    private string _lanEndpoint = "";
    private bool _lanSeen;              // il PC era nella rete del server quando si è acceso il tunnel
    private string _addressesAtStart = "";  // gli IPv4 del PC all'accensione
    private string? _addressesPending;      // la rete nuova (diversa da quella dell'accensione) che deve restare uguale per 6 s
    private DateTime? _addressesChangedSinceUtc;
    private DateTime _lastNetworkRestartUtc = DateTime.MinValue;
    private Uri? _relayAddress;         // indirizzo del relay per il profilo acceso (null = niente relay)
    private bool _relayMissing;         // 404/400/426 all'upgrade: il relay non si prova finché la rete non cambia (o per un'ora)
    private DateTime _relayMissingSinceUtc;
    private string _addressesAtMissing = ""; // gli IPv4 del PC all'accensione del tentativo che ha avuto la risposta «senza relay»
    private bool _alwaysRelayApplied;   // il tunnel acceso segue «sempre via HTTPS»
    private string? _invalidRelayWarned; // chiave Relay non valida già scritta nel registro (una volta per valore)
    private IVpnRelayBridge? _bridge;
    private DateTime _nextAttemptUtc = DateTime.MinValue;

    public VpnStatus? LastStatus { get; private set; }
    public bool Connected => runner.IsRunning;

    /// <summary>Il profilo del tunnel acceso (senza l'uscita da casa), per indirizzo e reti della VPN; null se è spento.</summary>
    public WireGuardConfig? ActiveProfile => runner.IsRunning ? _activeProfile : null;
    private WireGuardConfig? _activeProfile;

    /// <summary>Lo stato dell'uscita da casa per le impostazioni date (per il file di stato).</summary>
    public VpnExitState ExitState(ClientSettings settings) =>
        !settings.UscitaDaCasa ? VpnExitState.Spenta
        : _exitUnavailable || _exitWithheld ? VpnExitState.NonDisponibile
        : _exitApplied && _exitVerified ? VpnExitState.Attiva
        : VpnExitState.InVerifica;

    private bool WantsExit(ClientSettings settings) => settings.UscitaDaCasa && !_exitUnavailable && now() >= _exitPausedUntilUtc;

    /// <summary>«Sempre via HTTPS» vale solo se il relay c'è (ponte disponibile, indirizzo ricavato, server che lo ha).</summary>
    private bool WantsAlwaysRelay(ClientSettings settings) => settings.SempreViaHttps && _relayAddress is not null && !_relayMissing;

    private IReadOnlyList<System.Net.IPAddress> Local() => (localAddresses ?? VpnEndpointChoice.LocalAddresses)();

    private IReadOnlyList<System.Net.IPAddress> Gateways()
        => localGateways is not null ? localGateways()
            : localAddresses is null ? VpnEndpointChoice.LocalGateways()
            : []; // indirizzi finti senza gateway finti: nessun gateway (le prove non leggono la rete vera)

    /// <summary>
    /// Vero se la rete del PC (indirizzi IPv4 e gateway, <see cref="NetworkKey"/>) è diversa da quella dell'accensione e la
    /// stessa rete nuova dura da almeno <see cref="NetworkChangeDelay"/>: se cambia ancora (A→B→C) il tempo riparte. Senza
    /// indirizzi (Wi-Fi giù) si aspetta che tornino; se tornano gli stessi non è cambiato niente. Il confronto è con la rete
    /// vista all'accensione (di ogni tentativo), non con l'endpoint in uso: passare da un modo all'altro non rimbalza.
    /// </summary>
    private bool AddressesChanged(DateTime t)
    {
        var key = NetworkKey(Local());
        if (key.Length == 0 || key == _addressesAtStart)
        {
            _addressesPending = null;
            _addressesChangedSinceUtc = null;
            return false;
        }
        if (key != _addressesPending)
        {
            _addressesPending = key;
            _addressesChangedSinceUtc = t;
        }
        return t - _addressesChangedSinceUtc!.Value >= NetworkChangeDelay;
    }

    /// <summary>Perché riprovare il relay dopo una risposta «senza relay» (null = non ancora): è passata un'ora o la rete è cambiata.</summary>
    private string? RelayRetryReason(DateTime t)
    {
        if (t - _relayMissingSinceUtc >= VpnRelay.MissingRetryAfter)
            return "è passata un'ora";
        var key = NetworkKey(Local());
        return key.Length > 0 && key != _addressesAtMissing ? "la rete è cambiata" : null;
    }

    /// <summary>
    /// La rete del PC in una stringa: gli IPv4 (senza loopback) e i gateway IPv4, così una rete diversa che dà lo stesso
    /// indirizzo conta come un cambio. Vuota senza indirizzi IPv4.
    /// </summary>
    private string NetworkKey(IEnumerable<System.Net.IPAddress> local)
    {
        static string Join(IEnumerable<System.Net.IPAddress> list) => string.Join(",", list
            .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a)
                        && !a.Equals(System.Net.IPAddress.Any))
            .Select(a => a.ToString()).Distinct().Order(StringComparer.Ordinal));
        var addresses = Join(local);
        if (addresses.Length == 0)
            return "";
        var gateways = Join(Gateways());
        return gateways.Length == 0 ? addresses : $"{addresses} via {gateways}";
    }

    /// <summary>Un passo. Restituisce false se il servizio deve arrendersi (errore e riconnessione disattivata).</summary>
    public bool Tick()
    {
        var settings = loadSettings();
        var t = now();
        if (!settings.UscitaDaCasa)
        {
            _exitUnavailable = false; // spunta tolta: la prossima volta si riprova
            _exitPausedUntilUtc = DateTime.MinValue;
        }
        if (!settings.UscitaDaCasa)
            _exitWithheld = false; // spunta tolta: rimettendola si riprova davvero
        if (_relayMissing && RelayRetryReason(t) is { } why)
        {
            // 400/404/426 possono venire da un proxy aziendale, non solo da un server vecchio: su un'altra rete, o più
            // tardi, si riprova
            _relayMissing = false;
            log($"Riprovo anche il collegamento via HTTPS ({why}).");
        }
        if (!runner.IsRunning)
            return Start(settings, t);

        // un'uscita trattenuta perché col relay non si è trovato l'indirizzo da tenere fuori non fa riaccendere: si riprova
        // alla prossima accensione vera (cambio di rete, tunnel che non risponde, impostazioni cambiate), non ogni 5 minuti
        if (WantsExit(settings) != _exitApplied && !(_exitWithheld && WantsExit(settings)))
        {
            log(settings.UscitaDaCasa ? "Uscita da casa accesa: riaccendo il tunnel." : "Uscita da casa spenta: riaccendo il tunnel.");
            StopTunnel(t);
            return true;
        }
        if (WantsAlwaysRelay(settings) != _alwaysRelayApplied)
        {
            log(settings.SempreViaHttps
                ? "Collegamento sempre via HTTPS: riaccendo il tunnel."
                : "Collegamento automatico: riaccendo il tunnel provando prima WireGuard in UDP.");
            StopTunnel(t);
            return true;
        }
        if (_bridge?.RelayMissingStatus is { } missing)
        {
            // 404, oppure 400 o 426 all'upgrade (server vecchio o proxy): il relay non si prova finché la rete non cambia
            _relayMissing = true;
            _relayMissingSinceUtc = t;
            _addressesAtMissing = _addressesAtStart; // se la rete è cambiata dopo l'accensione, la risposta era dell'altra rete
            log(VpnRelay.MissingOnServerLog(missing));
            _path = _alwaysRelayApplied ? null : NextWithoutRelay(_order);
            _pathKnown = false;
            StopTunnel(t);
            return true;
        }
        bool viaHttps = _path == VpnPath.Relay;
        LastStatus = runner.ReadStatus() is { } read ? read with { StartedUtc = _startedUtc, ViaHttps = viaHttps } : null;
        if (settings.RiconnettiDaSolo && AddressesChanged(t) && t - _lastNetworkRestartUtc >= NetworkRestartMinInterval)
        {
            _lastNetworkRestartUtc = t; // con indirizzi che cambiano di continuo, al più una riaccensione al minuto
            // Il PC è su un'altra rete (portatile uscito di casa o rientrato, arrivato in azienda, sveglio altrove): si
            // ricomincia dal primo modo in qualunque modo si sia, anche se l'UDP in uso funzionava. Senza riaccendere nessun
            // handshake nuovo parte prima del rinnovo, e una rete che blocca WireGuard si scoprirebbe solo dopo 5 minuti.
            bool lanNow = _hasLan && VpnEndpointChoice.OnServerLan(_lanEndpoint, Local());
            log(_alwaysRelayApplied ? "La rete è cambiata: riaccendo il tunnel (collegamento sempre via HTTPS)."
                : lanNow != _lanSeen ? $"La rete è cambiata ({(lanNow ? "dentro" : "fuori")} la rete del server): riaccendo il tunnel con l'endpoint {(lanNow ? "LAN" : "pubblico")}."
                : viaHttps ? "La rete è cambiata: riaccendo il tunnel provando prima WireGuard in UDP."
                : "La rete è cambiata: riaccendo il tunnel dal primo modo.");
            _path = null;
            _pathKnown = false;
            StopTunnel(t);
            return true;
        }
        if (_exitWithheld && WantsExit(settings) && CheckWithheldExit(t))
            return true;
        if (_exitApplied && !_exitVerified && LastStatus?.LastHandshakeUtc is not null && CheckExit(t))
            return true;
        if (_exitApplied && !_exitVerified && LastStatus?.LastHandshakeUtc is null && t - _startedUtc > ExitHandshakeTimeout)
        {
            // con tutto il traffico nel tunnel il server non risponde nemmeno: si torna come prima e si riprova tra un po'
            // (se non si facesse, il PC resterebbe senza Internet finché qualcuno non toglie la spunta)
            _exitPausedUntilUtc = t + ExitPause;
            log("Uscita da casa: il server non risponde con tutto il traffico nel tunnel. La sospendo e riprovo tra 5 minuti.");
            StopTunnel(t);
            return true;
        }
        if (LastStatus is not null)
            LastStatus = LastStatus with { Exit = ExitState(settings) };
        if (LastStatus?.LastHandshakeUtc is not null)
        {
            if (!_pathKnown && viaHttps)
                log("Server raggiunto via HTTPS.");
            _pathKnown = true;
        }
        else if (_order.Count > 1 && !_pathKnown && settings.RiconnettiDaSolo && _path is { } path
                 && t - _startedUtc > VpnEndpointChoice.AttemptTimeout(path))
        {
            // senza handshake: hairpin NAT mancante (dalla LAN il nome pubblico non risponde), un firewall che blocca
            // WireGuard, il server spento… si prova il modo dopo
            var next = VpnEndpointChoice.Next(_order, path);
            log(next switch
            {
                VpnPath.Relay => "Nessun contatto col server: provo il collegamento via HTTPS.",
                VpnPath.Lan => "Nessun contatto col server: provo l'endpoint LAN.",
                _ => "Nessun contatto col server: provo l'endpoint pubblico.",
            });
            _path = next;
            StopTunnel(t);
            return true;
        }
        if (ServicePolicy.NeedsReconnect(settings, LastStatus, _startedUtc, t))
        {
            log("Il tunnel non risponde: riconnessione.");
            _path = null; // la rete può essere cambiata (PC portatile): si sceglie di nuovo dall'inizio
            _pathKnown = false;
            StopTunnel(t);
        }
        return true;
    }

    /// <summary>Accende il tunnel col modo da provare (e, col relay, il ponte). False se il servizio deve arrendersi.</summary>
    private bool Start(ClientSettings settings, DateTime t)
    {
        if (t < _nextAttemptUtc)
            return true;
        var profile = loadProfile();
        if (!profile.Ok)
        {
            log(profile.ErrorText);
            _nextAttemptUtc = t + ServicePolicy.RetryDelay;
            return settings.RiconnettiDaSolo;
        }
        try
        {
            var cfg = profile.Config!;
            var local = Local();
            _hasLan = cfg.LanEndpoint.Length > 0;
            _lanEndpoint = cfg.LanEndpoint;
            _lanSeen = _hasLan && VpnEndpointChoice.OnServerLan(cfg.LanEndpoint, local);
            _addressesAtStart = NetworkKey(local);
            _addressesPending = null;
            _addressesChangedSinceUtc = null;
            if (relayBridge is not null && VpnRelay.HasInvalidRelayKey(cfg) && _invalidRelayWarned != cfg.Relay)
            {
                // un Relay sbagliato non ferma il tunnel: si ignora e vale la regola 3 (dall'endpoint)
                _invalidRelayWarned = cfg.Relay;
                log($"La chiave Relay di vpn.conf non è un indirizzo wss:// valido: la ignoro e uso {VpnRelay.FromEndpoint(cfg.Endpoint)?.AbsoluteUri ?? "solo WireGuard in UDP"}.");
            }
            _relayAddress = relayBridge is not null && !_relayMissing ? VpnRelay.AddressFor(cfg) : null;
            bool always = WantsAlwaysRelay(settings);
            if (always != _alwaysRelayApplied)
            {
                _path = null; // «sempre via HTTPS» acceso o spento: si sceglie di nuovo
                _pathKnown = false;
            }
            _alwaysRelayApplied = always;
            _order = VpnEndpointChoice.Order(_lanSeen, _hasLan, _relayAddress is not null, always);
            if (_path is not { } chosen || !_order.Contains(chosen))
            {
                _path = _order[0];
                _pathKnown = false;
            }
            bool exit = WantsExit(settings);
            _exitWithheld = false;
            _routeSearch = null; // una ricerca in sottofondo ancora in corso non serve più
            System.Net.IPAddress? outsideTunnel = null;
            int relayPort = 0;
            string viaProxy = "";
            if (_path == VpnPath.Relay)
            {
                // l'indirizzo appena trovato in sottofondo (uscita trattenuta) si usa così com'è: cercarlo di nuovo col
                // tempo massimo di 3 s potrebbe fallire ancora (DNS lento)
                var route = _routeFound is { } found && found.Address == _relayAddress ? found.Route : FindRelayRoute(_relayAddress!);
                _routeFound = null;
                if (exit && route.OutsideTunnel is null)
                {
                    // con tutto il traffico nel tunnel la connessione del relay ci entrerebbe: senza sapere quale indirizzo
                    // tenere fuori si accende senza uscita, e si riprova alla prossima accensione vera (non a tempo: spegnere
                    // ogni volta un tunnel che funziona per poi non trovare di nuovo l'indirizzo farebbe cadere la VPN)
                    exit = false;
                    _exitWithheld = true;
                    _routeSearchNextUtc = t + ExitPause;
                    log($"Uscita da casa sospesa: col collegamento via HTTPS non trovo l'indirizzo {(route.Proxy is not null ? "del proxy" : "del server")}"
                        + " da tenere fuori dal tunnel. Accendo senza uscita e lo cerco di nuovo ogni 5 minuti, senza spegnere la VPN.");
                }
                _bridge = relayBridge!();
                relayPort = _bridge.Start(_relayAddress!, route.ServerIp).Port; // senza indirizzo (o con un proxy) il ponte va al nome
                if (route.OutsideTunnel is { } ip && !System.Net.IPAddress.IsLoopback(ip))
                    outsideTunnel = ip;
                if (route.Proxy is not null)
                    viaProxy = $" Collegamento via HTTPS attraverso il proxy {route.Proxy.Authority}.";
            }
            // col relay l'IPv4 del suo server (o del proxy) resta fuori dalle rotte del tunnel: con l'uscita da casa la
            // connessione del relay ci entrerebbe
            runner.Start(VpnExit.Apply(VpnEndpointChoice.Apply(cfg, _path.Value, relayPort), exit), ClientPaths.AdapterName, outsideTunnel);
            _startedUtc = t;
            LastStatus = null;
            _activeProfile = cfg;
            _exitApplied = exit;
            _exitVerified = false;
            _exitProbe = null;
            _exitProbeFailures = 0;
            _exitProbeNextUtc = t;
            var how = _path switch
            {
                VpnPath.Relay => always ? "via HTTPS: impostazione «sempre via HTTPS»" : "via HTTPS: la rete blocca WireGuard",
                VpnPath.Lan => "endpoint LAN",
                _ => "endpoint pubblico",
            };
            log((_order.Count > 1 || _path == VpnPath.Relay ? $"Tunnel acceso ({how})." : "Tunnel acceso.")
                + (exit ? " Uscita da casa: tutto il traffico passa dal server." : "") + viaProxy);
        }
        catch (Exception ex)
        {
            CloseBridge();
            log($"Accensione non riuscita: {ex.Message}");
            if (_path == VpnPath.Relay && _order.Count > 1)
                _path = VpnEndpointChoice.Next(_order, VpnPath.Relay); // errore di rete col relay: un tentativo fallito come gli altri
            _nextAttemptUtc = t + ServicePolicy.RetryDelay;
            return settings.RiconnettiDaSolo;
        }
        return true;
    }

    /// <summary>Il modo dopo il relay nell'ordine, senza il relay (null se resta solo quello).</summary>
    private static VpnPath? NextWithoutRelay(IReadOnlyList<VpnPath> order)
    {
        int at = Math.Max(0, order.ToList().IndexOf(VpnPath.Relay));
        for (int i = 1; i <= order.Count; i++)
            if (order[(at + i) % order.Count] is var p && p != VpnPath.Relay)
                return p;
        return null;
    }

    /// <summary>
    /// Dove va la connessione del relay, cercato per al massimo <see cref="RelayLookupTimeout"/> (proxy di sistema e DNS
    /// possono essere lenti: il ciclo del servizio non deve fermarsi). Se non risponde in tempo, o si rompe, vale
    /// <see cref="VpnRelayRoute.Unknown"/>: il ponte va al nome del server invece di far fallire l'accensione.
    /// </summary>
    private VpnRelayRoute FindRelayRoute(Uri address)
    {
        var lookup = BeginRouteSearch(address, RelayLookupTimeout);
        try
        {
            return lookup.Wait(RelayLookupTimeout) ? lookup.Result : VpnRelayRoute.Unknown;
        }
        catch (AggregateException)
        {
            return VpnRelayRoute.Unknown;
        }
    }

    /// <summary>
    /// Avvia la ricerca della rotta del relay in un thread a parte (anche un proxy che risponde lento, WPAD, non ferma chi
    /// chiama), con il tempo massimo <paramref name="timeout"/> per la cancellazione.
    /// </summary>
    private Task<VpnRelayRoute> BeginRouteSearch(Uri address, TimeSpan timeout)
    {
        var cts = new CancellationTokenSource(timeout);
        var find = relayRoute ?? ((uri, ct) => VpnRelayRoute.FindAsync(uri, System.Net.Http.HttpClient.DefaultProxy, null, ct));
        var lookup = Task.Run(() => find(address, cts.Token));
        _ = lookup.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        return lookup;
    }

    /// <summary>La ricerca in sottofondo dell'uscita trattenuta, se ce n'è una in corso (prove: per aspettarla).</summary>
    internal Task? PendingRouteSearch => _routeSearch;

    /// <summary>
    /// Uscita trattenuta perché col relay manca l'IPv4 da tenere fuori dal tunnel: ogni <see cref="ExitPause"/> rifà la
    /// ricerca in sottofondo, senza spegnere il tunnel e senza fermare il ciclo. Se trova l'indirizzo spegne il tunnel per
    /// riaccenderlo con l'uscita (e restituisce true); se no riprova più tardi.
    /// </summary>
    private bool CheckWithheldExit(DateTime t)
    {
        if (_routeSearch is null)
        {
            if (t >= _routeSearchNextUtc && _path == VpnPath.Relay && _relayAddress is { } address)
            {
                _routeSearch = BeginRouteSearch(address, RouteSearchTimeout);
                _routeSearchGiveUpUtc = t + RouteSearchTimeout;
                _routeSearchNextUtc = t + ExitPause;
            }
            return false;
        }
        if (!_routeSearch.IsCompleted && t < _routeSearchGiveUpUtc)
            return false;
        var route = _routeSearch.IsCompletedSuccessfully ? _routeSearch.Result : VpnRelayRoute.Unknown;
        _routeSearch = null; // finita, fallita o abbandonata
        if (route.OutsideTunnel is null || _relayAddress is null)
            return false;
        _routeFound = (_relayAddress, route);
        log("Uscita da casa: trovato l'indirizzo da tenere fuori dal tunnel, riaccendo il tunnel con l'uscita.");
        StopTunnel(t);
        return true;
    }

    private void StopTunnel(DateTime t)
    {
        runner.Stop();
        CloseBridge();
        LastStatus = null;
        _nextAttemptUtc = t;
    }

    private void CloseBridge()
    {
        _bridge?.Dispose();
        _bridge = null;
    }

    /// <summary>
    /// Con l'uscita appena accesa e il server collegato: prova se Internet risponde passando dal tunnel. Se dopo
    /// <see cref="ExitProbeAttempts"/> prove non risponde, il server non fa uscire il traffico: l'uscita si spegne da sola e
    /// il tunnel si riaccende come prima. Restituisce true se ha spento il tunnel.
    /// </summary>
    private bool CheckExit(DateTime t)
    {
        if (_exitProbe is null)
        {
            if (t >= _exitProbeNextUtc)
                _exitProbe = _internetCheck(CancellationToken.None);
            return false;
        }
        if (!_exitProbe.IsCompleted)
            return false;
        bool ok = _exitProbe.IsCompletedSuccessfully && _exitProbe.Result;
        _exitProbe = null;
        if (ok)
        {
            _exitVerified = true;
            log("Uscita da casa attiva: Internet risponde passando dal server.");
            return false;
        }
        if (++_exitProbeFailures < ExitProbeAttempts)
        {
            _exitProbeNextUtc = t + ExitProbeRetry;
            return false;
        }
        _exitUnavailable = true;
        log("Uscita da casa non disponibile: passando dal server Internet non risponde (il server non fa uscire il traffico). La spengo.");
        StopTunnel(t);
        return true;
    }

    public void Shutdown()
    {
        runner.Stop();
        CloseBridge();
        LastStatus = null;
    }
}
