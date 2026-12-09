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
public sealed class ClientSupervisor(VpnTunnelRunner runner, Func<ClientProfileResult> loadProfile,
    Func<ClientSettings> loadSettings, Func<DateTime> now, Action<string> log,
    Func<IReadOnlyList<System.Net.IPAddress>>? localAddresses = null,
    Func<CancellationToken, Task<bool>>? internetCheck = null,
    Func<IVpnRelayBridge>? relayBridge = null,
    Func<Uri, CancellationToken, Task<VpnRelayRoute>>? relayRoute = null)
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

    /// <summary>All'accensione col relay, la ricerca di proxy e indirizzo del server non ferma il ciclo del servizio più di così.</summary>
    public static readonly TimeSpan RelayLookupTimeout = TimeSpan.FromSeconds(3);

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
    private bool _exitWithheld;    // col relay non si è trovato l'IPv4 da tenere fuori: uscita trattenuta fino alla prossima accensione vera
    private VpnPath? _path;        // modo in uso (null = da scegliere dall'inizio): ricordato finché il servizio gira
    private bool _pathKnown;       // il modo in uso ha già dato un handshake («conosciuto»: si resta lì)
    private IReadOnlyList<VpnPath> _order = [VpnPath.Pubblico];
    private bool _hasLan;
    private string _lanEndpoint = "";
    private bool _lanSeen;              // il PC era nella rete del server quando si è acceso il tunnel
    private string _addressesAtStart = "";  // gli IPv4 del PC all'accensione
    private DateTime? _addressesChangedSinceUtc;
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
        : _exitUnavailable ? VpnExitState.NonDisponibile
        : _exitApplied && _exitVerified ? VpnExitState.Attiva
        : VpnExitState.InVerifica;

    private bool WantsExit(ClientSettings settings) => settings.UscitaDaCasa && !_exitUnavailable && now() >= _exitPausedUntilUtc;

    /// <summary>«Sempre via HTTPS» vale solo se il relay c'è (ponte disponibile, indirizzo ricavato, server che lo ha).</summary>
    private bool WantsAlwaysRelay(ClientSettings settings) => settings.SempreViaHttps && _relayAddress is not null && !_relayMissing;

    private IReadOnlyList<System.Net.IPAddress> Local() => (localAddresses ?? VpnEndpointChoice.LocalAddresses)();

    /// <summary>
    /// Vero se gli indirizzi IPv4 del PC sono diversi da quelli dell'accensione da almeno <see cref="NetworkChangeDelay"/>.
    /// Senza indirizzi (Wi-Fi giù) si aspetta che tornino; se tornano gli stessi non è cambiato niente. Il confronto è con la
    /// rete vista all'accensione (di ogni tentativo), non con l'endpoint in uso: passare da un modo all'altro non rimbalza.
    /// </summary>
    private bool AddressesChanged(DateTime t)
    {
        var key = AddressKey(Local());
        if (key.Length == 0 || key == _addressesAtStart)
        {
            _addressesChangedSinceUtc = null;
            return false;
        }
        _addressesChangedSinceUtc ??= t;
        return t - _addressesChangedSinceUtc.Value >= NetworkChangeDelay;
    }

    /// <summary>Perché riprovare il relay dopo una risposta «senza relay» (null = non ancora): è passata un'ora o la rete è cambiata.</summary>
    private string? RelayRetryReason(DateTime t)
    {
        if (t - _relayMissingSinceUtc >= VpnRelay.MissingRetryAfter)
            return "è passata un'ora";
        var key = AddressKey(Local());
        return key.Length > 0 && key != _addressesAtMissing ? "la rete è cambiata" : null;
    }

    private static string AddressKey(IEnumerable<System.Net.IPAddress> local) => string.Join(",", local
        .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a))
        .Select(a => a.ToString()).Order(StringComparer.Ordinal));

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
        if (settings.RiconnettiDaSolo && AddressesChanged(t))
        {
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
            _addressesAtStart = AddressKey(local);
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
            System.Net.IPAddress? outsideTunnel = null;
            int relayPort = 0;
            string viaProxy = "";
            if (_path == VpnPath.Relay)
            {
                var route = FindRelayRoute(_relayAddress!);
                if (exit && route.OutsideTunnel is null)
                {
                    // con tutto il traffico nel tunnel la connessione del relay ci entrerebbe: senza sapere quale indirizzo
                    // tenere fuori si accende senza uscita, e si riprova alla prossima accensione vera (non a tempo: spegnere
                    // ogni volta un tunnel che funziona per poi non trovare di nuovo l'indirizzo farebbe cadere la VPN)
                    exit = false;
                    _exitWithheld = true;
                    log("Uscita da casa sospesa: non trovo l'indirizzo IPv4 del server del collegamento via HTTPS"
                        + (route.Proxy is not null ? " (del proxy)" : "") + ", che deve restare fuori dal tunnel. Accendo senza"
                        + " e riprovo alla prossima riaccensione (cambio di rete o di impostazioni).");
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
        var cts = new CancellationTokenSource(RelayLookupTimeout);
        var find = relayRoute ?? ((uri, ct) => VpnRelayRoute.FindAsync(uri, System.Net.Http.HttpClient.DefaultProxy, null, ct));
        var lookup = Task.Run(() => find(address, cts.Token)); // anche un proxy che risponde lento (WPAD) resta nel tempo massimo
        _ = lookup.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        try
        {
            return lookup.Wait(RelayLookupTimeout) ? lookup.Result : VpnRelayRoute.Unknown;
        }
        catch (AggregateException)
        {
            return VpnRelayRoute.Unknown;
        }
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
