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

    /// <summary>
    /// Il tunnel acceso è caduto e va ricreato: l'adattatore non risponde, l'ultimo handshake è più vecchio di
    /// <see cref="HandshakeTimeout"/> (o «nel futuro»: vedi <see cref="VpnStatus.HandshakeAge"/>), oppure dall'accensione
    /// (<paramref name="sinceStart"/>, misurato sull'orologio che non torna indietro) non ce n'è stato nessuno entro
    /// <see cref="FirstHandshakeTimeout"/>. Vale sempre: «Riconnetti da solo» non c'è più (dalla 2.10.2).
    /// </summary>
    /// <param name="nowUtc">L'ora di Windows, la stessa dell'handshake scritto dal driver.</param>
    public static bool NeedsReconnect(VpnStatus? status, TimeSpan sinceStart, DateTime nowUtc)
    {
        if (status is null) // l'adattatore non risponde più
            return true;
        return status.LastHandshakeUtc is { } hs
            ? VpnStatus.HandshakeAge(hs, nowUtc) > HandshakeTimeout
            : sinceStart > FirstHandshakeTimeout;
    }
}

/// <summary>
/// Il traffico di prova nel tunnel: dopo il primo handshake di un modo il servizio manda qualche pacchetto verso un indirizzo
/// della VPN e guarda se torna qualcosa (vedi <see cref="ClientSupervisor.TrafficCheckTimeout"/>).
/// </summary>
public static class TunnelTraffic
{
    /// <summary>
    /// L'indirizzo a cui mandare i pacchetti di prova: il server della VPN (<see cref="VpnDefaults.ServerAddress"/>) o il
    /// primo indirizzo della rete del PC, purché stia nelle reti del tunnel e non sia il PC stesso. Null se non si trova:
    /// allora la verifica non si fa. Non serve che l'indirizzo risponda al ping: a ogni pacchetto dati ricevuto il server
    /// WireGuard rimanda almeno un pacchetto vuoto entro 10 secondi.
    /// </summary>
    public static System.Net.IPAddress? ProbeTarget(WireGuardConfig cfg)
    {
        if (!WireGuardConfig.TryParseCidr(cfg.Address, out var mine, out _) || !System.Net.IPAddress.TryParse(mine, out var own))
            return null;
        var b = own.GetAddressBytes();
        var candidates = new List<System.Net.IPAddress>();
        if (System.Net.IPAddress.TryParse(VpnDefaults.ServerAddress, out var server))
            candidates.Add(server);
        candidates.Add(new System.Net.IPAddress([b[0], b[1], b[2], 1]));
        candidates.Add(new System.Net.IPAddress([b[0], b[1], b[2], 2]));
        var allowed = cfg.AllowedIPs.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return candidates.FirstOrDefault(c => !c.Equals(own) && allowed.Any(a => Contains(a, c)));
    }

    /// <summary>Vero se l'IPv4 sta nella rete scritta in CIDR.</summary>
    private static bool Contains(string cidr, System.Net.IPAddress address)
    {
        if (!WireGuardConfig.TryParseCidr(cidr, out var net, out int prefix) || !System.Net.IPAddress.TryParse(net, out var network))
            return false;
        uint n = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(network.GetAddressBytes());
        uint a = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return (n & mask) == (a & mask);
    }

    /// <summary>Byte dell'inizio di un handshake di WireGuard e della sua risposta: i messaggi che non portano dati.</summary>
    public const ulong HandshakeInitiationBytes = 148, HandshakeResponseBytes = 92;

    /// <summary>
    /// Vero se i byte ricevuti in un passo del controllo (due secondi) si spiegano con soli messaggi di handshake (risposte
    /// da 92 byte e inizi da 148, al più 4 l'uno; zero compreso): allora in quel passo dal tunnel non è tornato nessun dato.
    /// Serve perché una rete può lasciar passare gli handshake e perdere tutto il resto: WireGuard, non vedendo tornare
    /// niente, rifà l'handshake ogni pochi secondi, il server risponde ogni volta e i byte ricevuti crescono anche se il
    /// tunnel è muto (visto dal vero: 976 byte = 9 risposte e 1 inizio in 110 secondi, nessun dato). Un pacchetto dati è
    /// lungo 32 byte più un multiplo di 16 (32 il pacchetto vuoto, 96 la risposta a un ping): il primo che arriva dà una
    /// somma che pochi handshake non possono dare. Nel dubbio (troppi byte per un passo) vale come traffico.
    /// </summary>
    public static bool OnlyHandshake(ulong bytes)
    {
        const ulong most = 4;
        for (ulong i = 0; i <= most && i * HandshakeInitiationBytes <= bytes; i++)
        {
            ulong rest = bytes - i * HandshakeInitiationBytes;
            if (rest % HandshakeResponseBytes == 0 && rest / HandshakeResponseBytes <= most)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Manda un ping nel tunnel senza aspettarlo: conta che il pacchetto parta, non la risposta (la legge il servizio dai
    /// byte ricevuti dal tunnel). Mai un'eccezione.
    /// </summary>
    public static void SendProbe(System.Net.IPAddress target)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                await ping.SendPingAsync(target, 1500);
            }
            catch (Exception)
            {
            }
        });
    }
}

/// <summary>
/// Il ciclo del servizio, un passo alla volta (<see cref="Tick"/> ogni due secondi): accende il tunnel, ne rilegge lo stato
/// e lo ricrea quando cade o quando l'accensione fallisce (rete non ancora pronta all'avvio), sempre: «Riconnetti da solo»
/// non c'è più (dalla 2.10.2) e per non avere la VPN c'è «Disconnetti», che ferma il servizio.
/// Senza handshake prova un modo dopo l'altro (<see cref="VpnEndpointChoice.Order"/>): endpoint pubblico, endpoint LAN e,
/// con <paramref name="relayBridge"/>, il collegamento di riserva via HTTPS per le reti che bloccano WireGuard. Dopo un giro
/// completo a vuoto il tentativo dopo dura 2 minuti in più (<see cref="FullCyclePause"/>).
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
/// <param name="serverLanEndpoint">
/// L'indirizzo che il server pubblica adesso per la sua rete (IP:porta, vuoto se non si sa: <see cref="VpnServerLan"/>).
/// Vale più del <c>LanEndpoint</c> salvato nel profilo: se il server trasloca su un'altra macchina il tunnel lo segue.
/// </param>
/// <param name="tunnelProbe">
/// Manda un pacchetto dati nel tunnel verso l'indirizzo dato, senza aspettare la risposta (nel servizio
/// <see cref="TunnelTraffic.SendProbe"/>). Con questo, dopo il primo handshake di un modo si controlla che dal tunnel torni
/// traffico (<see cref="TrafficCheckTimeout"/>). Null = nessun controllo: al modo basta l'handshake, come fino alla 2.4.1.
/// </param>
/// <param name="profileChanged">
/// A ogni passo: se il profilo è appena cambiato su disco (la riconferma dell'icona ha portato un indirizzo nuovo, vedi
/// <see cref="ProfileAddressUpdater.ApplyPending"/>) restituisce la riga per il registro, e il tunnel acceso si riaccende
/// col profilo nuovo nello stesso modo; null se non è cambiato niente.
/// </param>
/// <param name="serverResolver">
/// Trova l'IPv4 del nome del server all'accensione, col tunnel spento (la richiesta esce dalla rete vera): rete, poi
/// DNS-over-HTTPS, poi l'ultimo indirizzo buono salvato (<see cref="VpnServerResolver"/>; prove: un finto). A WireGuard
/// si passa l'endpoint con l'IP. Predefinito: <see cref="VpnServerResolver"/> senza indirizzi salvati.
/// </param>
/// <param name="steadyClock">
/// L'orologio dei tempi interni (attese, pause, tempi massimi), che non deve tornare indietro: nel servizio
/// <see cref="SteadyClock.UtcNow"/>. Predefinito: <paramref name="now"/> senza i salti all'indietro
/// (<see cref="SteadyClock.Following"/>). <paramref name="now"/> resta l'ora di Windows: serve per lo stato scritto per
/// l'icona e per l'età dell'handshake, che il driver scrive con l'ora di Windows.
/// </param>
/// <param name="stopRequested">
/// Vero quando è stato chiesto l'arresto del servizio: allora l'accensione non accende niente e <see cref="Tick"/>
/// restituisce false (è l'unico caso). Null = mai.
/// </param>
public sealed class ClientSupervisor(VpnTunnelRunner runner, Func<ClientProfileResult> loadProfile,
    Func<ClientSettings> loadSettings, Func<DateTime> now, Action<string> log,
    Func<IReadOnlyList<System.Net.IPAddress>>? localAddresses = null,
    Func<CancellationToken, Task<bool>>? internetCheck = null,
    Func<IVpnRelayBridge>? relayBridge = null,
    Func<Uri, CancellationToken, Task<VpnRelayRoute>>? relayRoute = null,
    Func<IReadOnlyList<System.Net.IPAddress>>? localGateways = null,
    Func<string>? serverLanEndpoint = null,
    Action<System.Net.IPAddress>? tunnelProbe = null,
    Func<string?>? profileChanged = null,
    IVpnServerResolver? serverResolver = null,
    Func<DateTime>? steadyClock = null,
    Func<bool>? stopRequested = null)
{
    /// <summary>Tentativi della prova di Internet con l'uscita accesa, prima di spegnerla da sola.</summary>
    public const int ExitProbeAttempts = 3;
    public static readonly TimeSpan ExitProbeRetry = TimeSpan.FromSeconds(5);
    /// <summary>Con l'uscita accesa il server deve rispondere entro questo tempo; se no si riaccende senza e si riprova più tardi.</summary>
    public static readonly TimeSpan ExitHandshakeTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan ExitPause = TimeSpan.FromMinutes(5);
    /// <summary>
    /// L'uscita da casa non è disponibile (passando dal server Internet non risponde): si spegne e si riprova dopo questo
    /// tempo, o subito se cambia la rete. Fino alla 2.10.1 restava spenta finché non si toglieva e rimetteva la spunta.
    /// </summary>
    public static readonly TimeSpan ExitUnavailableRetry = TimeSpan.FromMinutes(30);
    /// <summary>
    /// Il PC è su un'altra rete (vedi <see cref="NetworkChanged"/>) da almeno questo tempo: si riaccende dal primo modo, in
    /// qualunque modo si sia, senza aspettare i 5 minuti senza handshake. Un Wi-Fi che cade e torna in pochi secondi con
    /// gli stessi indirizzi non riaccende niente.
    /// </summary>
    public static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(6);

    /// <summary>Fra due riaccensioni per cambio di rete almeno così: con indirizzi che cambiano di continuo il tunnel deve poter fare l'handshake.</summary>
    public static readonly TimeSpan NetworkRestartMinInterval = TimeSpan.FromSeconds(60);

    /// <summary>All'accensione col relay, la ricerca di proxy e indirizzo del server non ferma il ciclo del servizio più di così.</summary>
    public static readonly TimeSpan RelayLookupTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Tutta la ricerca all'accensione (i nomi del server, insieme, con rete, DNS-over-HTTPS e IP salvato, e col relay la sua
    /// rotta) non ferma il ciclo del servizio più di così: i tempi massimi di rete e DNS-over-HTTPS più un margine. Così anche
    /// la richiesta di arresto del servizio aspetta al più questo.
    /// </summary>
    public static readonly TimeSpan ServerLookupTimeout = VpnServerResolver.NetworkTimeout + VpnServerResolver.DnsOverHttpsTimeout + TimeSpan.FromSeconds(1);

    /// <summary>
    /// Il nome del server non si risolve in nessun modo e non c'è un altro modo da provare (niente relay): la VPN non si
    /// spegne, aspetta e riprova dopo questo tempo (e subito se cambia la rete).
    /// </summary>
    public static readonly TimeSpan ServerNotFoundRetry = TimeSpan.FromSeconds(30);

    /// <summary>Con l'uscita trattenuta la ricerca si rifà in sottofondo ogni <see cref="ExitPause"/>; oltre questo tempo si abbandona.</summary>
    public static readonly TimeSpan RouteSearchTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Il relay è diventato «conosciuto» senza «sempre via HTTPS» (magari per caso: il server è tornato proprio durante il
    /// tentativo relay): dopo questo tempo si riprova una volta dall'UDP.
    /// </summary>
    public static readonly TimeSpan RelayUdpRetryAfter = TimeSpan.FromMinutes(15);

    /// <summary>Dopo un giro completo dei modi senza nessun handshake il primo tentativo del giro dopo dura questo tempo in più.</summary>
    public static readonly TimeSpan FullCyclePause = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Un modo non ancora «conosciuto» ha fatto l'handshake: il servizio manda pacchetti di prova nel tunnel e, se entro
    /// questo tempo non torna nessun dato (i soli messaggi di handshake non contano: <see cref="TunnelTraffic.OnlyHandshake"/>)
    /// mentre sono partiti almeno <see cref="TrafficCheckMinSent"/> byte, il modo non
    /// funziona e si prova quello dopo. Certe reti lasciano passare solo il primo scambio di WireGuard in UDP (la risposta
    /// del server arriva, tutto il resto si perde): senza questo controllo il tunnel restava «collegato» ma muto, si
    /// riaccendeva ogni 5 minuti sempre nello stesso modo e non arrivava mai al collegamento via HTTPS. Dopo un giro
    /// completo a vuoto il tempo è più lungo di <see cref="FullCyclePause"/>, come per i tentativi senza handshake.
    /// </summary>
    public static readonly TimeSpan TrafficCheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Byte che devono essere partiti nel tunnel dopo l'handshake per poter dire che non torna niente: più dei pacchetti
    /// vuoti che WireGuard manda da solo (32 byte l'uno). Se i pacchetti di prova non partono (ping bloccato sul PC) non si
    /// può giudicare: vale l'handshake, come prima.
    /// </summary>
    public const ulong TrafficCheckMinSent = 200;

    private readonly Func<CancellationToken, Task<bool>> _internetCheck = internetCheck
        ?? (ct => VpnExit.InternetRespondsAsync(TimeSpan.FromSeconds(4), ct));
    private readonly IVpnServerResolver _resolver = serverResolver ?? new VpnServerResolver();
    private readonly Func<DateTime> _steady = steadyClock ?? SteadyClock.Following(now);
    private bool _notAccepted;          // via HTTPS il server risponde ma WireGuard non accetta questo PC (fino al prossimo handshake)
    private bool _waitingForServer;     // il nome del server non si risolve e non c'è altro da provare: si aspetta
    private string _waitNetworkKey = ""; // la rete quando si è cominciato ad aspettare: se cambia si riprova subito
    private bool _serverMissingLogged;  // la riga «non trovo il server» è già nel registro (fino al prossimo nome risolto)
    private readonly Dictionary<string, string> _sourceLogged = new(StringComparer.OrdinalIgnoreCase); // ultima riga «fonte» per nome
    private DateTime _startedUtc;      // accensione del tunnel, sull'orologio che non torna indietro (per i tempi)
    private DateTime _startedWallUtc;  // la stessa, con l'ora di Windows (per lo stato letto dall'icona)
    private bool _exitApplied;     // il tunnel acceso ha l'uscita da casa
    private bool _exitVerified;    // e la prova di Internet è riuscita
    private DateTime _exitUnavailableUntilUtc = DateTime.MinValue; // il server non la fa uscire: spenta fino a qui (o al cambio di rete)
    private Task<bool>? _exitProbe;
    private int _exitProbeFailures;
    private DateTime _exitProbeNextUtc;
    private DateTime _exitPausedUntilUtc = DateTime.MinValue; // nessuna risposta del server con l'uscita: pausa prima di riprovare
    // la prima accensione con l'uscita dopo l'ultimo handshake: i 45 s si contano da qui, non dall'inizio di ogni tentativo
    // (il giro dei modi riaccende ogni 20-30 s e l'uscita non si sospenderebbe mai)
    private DateTime? _exitSinceUtc;
    private bool _exitWithheld;    // col relay non si è trovato l'IPv4 da tenere fuori: uscita trattenuta, si cerca in sottofondo
    private Task<VpnRelayRoute>? _routeSearch;   // la ricerca in sottofondo in corso (uscita trattenuta)
    private DateTime _routeSearchNextUtc, _routeSearchGiveUpUtc;
    private (Uri Address, VpnRelayRoute Route)? _routeFound; // trovata in sottofondo: la usa la prossima accensione
    private VpnPath? _path;        // modo in uso (null = da scegliere dall'inizio): ricordato finché il servizio gira
    private bool _pathKnown;       // il modo in uso ha già dato un handshake («conosciuto»: si resta lì)
    private int _failedAttempts;   // tentativi di fila finiti senza handshake: tanti quanti i modi = un giro completo a vuoto
    private bool _slowAttempt;     // il tentativo in corso viene dopo un giro completo a vuoto: dura FullCyclePause in più
    private DateTime? _udpRetryAtUtc; // relay conosciuto senza «sempre via HTTPS»: quando riprovare una volta l'UDP
    private bool _udpRetried;      // la riprova dall'UDP è già stata fatta: la prossima solo dopo un cambio di rete
    private IReadOnlyList<VpnPath> _order = [VpnPath.Pubblico];
    private bool _hasLan;
    private string _lanEndpoint = "";
    private bool _lanSeen;              // il PC era nella rete del server quando si è acceso il tunnel
    private NetworkView _networkAtStart = NetworkView.None; // la rete del PC all'accensione
    private NetworkView _lastNetwork = NetworkView.None;    // l'ultima rete letta senza errori
    private string? _addressesPending;      // la rete nuova (un cambio vero) che deve restare uguale per 6 s
    private DateTime? _addressesChangedSinceUtc;
    private DateTime _lastNetworkRestartUtc = DateTime.MinValue;
    private Uri? _relayAddress;         // indirizzo del relay per il profilo acceso (null = niente relay)
    private bool _relayMissing;         // 404/400/426 all'upgrade: il relay non si prova finché la rete non cambia (o per 2 minuti, o un'ora)
    private DateTime _relayMissingSinceUtc;
    private NetworkView _networkAtMissing = NetworkView.None; // la rete all'accensione del tentativo che ha avuto la risposta «senza relay»
    private bool _alwaysRelayApplied;   // il tunnel acceso segue «sempre via HTTPS»
    private string? _invalidRelayWarned; // chiave Relay non valida già scritta nel registro (una volta per valore)
    private string? _serverLanLogged;    // indirizzo pubblicato dal server già scritto nel registro (una volta per valore)
    private IVpnRelayBridge? _bridge;
    private DateTime _nextAttemptUtc = DateTime.MinValue;
    private System.Net.IPAddress? _probeTarget; // a chi vanno i pacchetti di prova nel tunnel acceso (null = nessun controllo)
    private bool _trafficChecked;       // controllo finito per il tunnel acceso: torna traffico, o non si può giudicare
    private DateTime? _trafficSinceUtc; // quando si è visto il primo handshake del tunnel acceso: da qui si aspetta il traffico
    private ulong _rxSeen, _txAtHandshake; // byte ricevuti all'ultimo passo del controllo e byte inviati al primo handshake

    public VpnStatus? LastStatus { get; private set; }
    public bool Connected => runner.IsRunning;

    /// <summary>Il profilo del tunnel acceso (senza l'uscita da casa), per indirizzo e reti della VPN; null se è spento.</summary>
    public WireGuardConfig? ActiveProfile => runner.IsRunning ? _activeProfile : null;
    private WireGuardConfig? _activeProfile;

    /// <summary>Lo stato dell'uscita da casa per le impostazioni date (per il file di stato).</summary>
    public VpnExitState ExitState(ClientSettings settings) =>
        !settings.UscitaDaCasa ? VpnExitState.Spenta
        : _steady() < _exitUnavailableUntilUtc || _exitWithheld ? VpnExitState.NonDisponibile
        : _exitApplied && _exitVerified ? VpnExitState.Attiva
        : VpnExitState.InVerifica;

    private bool WantsExit(ClientSettings settings)
        => settings.UscitaDaCasa && _steady() is var t && t >= _exitUnavailableUntilUtc && t >= _exitPausedUntilUtc;

    /// <summary>«Sempre via HTTPS» vale solo se il relay c'è (ponte disponibile, indirizzo ricavato, server che lo ha).</summary>
    private bool WantsAlwaysRelay(ClientSettings settings) => settings.SempreViaHttps && _relayAddress is not null && !_relayMissing;

    /// <summary>
    /// La rete del PC: gli IPv4 (senza loopback) e i gateway IPv4. Vuota senza indirizzi IPv4 (Wi-Fi giù, rete non ancora
    /// pronta all'avvio).
    /// </summary>
    private sealed record NetworkView(IReadOnlyList<System.Net.IPAddress> Local, string[] Addresses, string[] Gateways)
    {
        public static readonly NetworkView None = new([], [], []);

        public bool IsEmpty => Addresses.Length == 0;

        /// <summary>La rete in una stringa, per vedere se è la stessa di prima.</summary>
        public string Key => IsEmpty ? ""
            : Gateways.Length == 0 ? string.Join(",", Addresses)
            : $"{string.Join(",", Addresses)} via {string.Join(",", Gateways)}";

        /// <summary>Vero se le due reti hanno almeno un indirizzo o un gateway in comune (una scheda in più o in meno).</summary>
        public bool Shares(NetworkView other) => Addresses.Intersect(other.Addresses).Any() || Gateways.Intersect(other.Gateways).Any();
    }

    /// <summary>
    /// Legge indirizzi e gateway. Se la lettura si rompe vale l'ultima rete letta: un errore del sistema non deve sembrare
    /// un cambio di rete (e far riaccendere il tunnel).
    /// </summary>
    private NetworkView ReadNetwork()
    {
        static string[] Ipv4(IEnumerable<System.Net.IPAddress> list) => list
            .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a)
                        && !a.Equals(System.Net.IPAddress.Any))
            .Select(a => a.ToString()).Distinct().Order(StringComparer.Ordinal).ToArray();
        try
        {
            var local = (localAddresses ?? VpnEndpointChoice.LocalAddresses)();
            var addresses = Ipv4(local);
            var gateways = addresses.Length == 0 ? []
                : Ipv4(localGateways is not null ? localGateways()
                    : localAddresses is null ? VpnEndpointChoice.LocalGateways()
                    : []); // indirizzi finti senza gateway finti: nessun gateway (le prove non leggono la rete vera)
            return _lastNetwork = addresses.Length == 0 ? NetworkView.None : new NetworkView(local, addresses, gateways);
        }
        catch (Exception)
        {
            return _lastNetwork;
        }
    }

    /// <summary>
    /// Vero se il PC è su un'altra rete da almeno <see cref="NetworkChangeDelay"/>. Un'altra rete è una rete senza nessun
    /// indirizzo IPv4 e nessun gateway in comune con quella dell'accensione, oppure una in cui il PC è passato dentro o fuori
    /// la rete del server (come nella 2.3.0). Una scheda in più o in meno (cavo e Wi-Fi insieme, dock, hotspot USB) non
    /// conta: WireGuard cambia strada da solo. Se la rete nuova cambia ancora (A→B→C) il tempo riparte; senza indirizzi
    /// (Wi-Fi giù) si aspetta che tornino. Il confronto è con la rete vista all'accensione (di ogni tentativo), non con
    /// l'endpoint in uso: passare da un modo all'altro non rimbalza.
    /// </summary>
    private bool NetworkChanged(DateTime t, out bool lanNow)
    {
        var network = ReadNetwork();
        lanNow = _hasLan && VpnEndpointChoice.OnServerLan(_lanEndpoint, network.Local);
        bool other = !network.IsEmpty && (lanNow != _lanSeen || !network.Shares(_networkAtStart));
        if (!other)
        {
            _addressesPending = null;
            _addressesChangedSinceUtc = null;
            return false;
        }
        if (network.Key != _addressesPending)
        {
            _addressesPending = network.Key;
            _addressesChangedSinceUtc = t;
        }
        return t - _addressesChangedSinceUtc!.Value >= NetworkChangeDelay;
    }

    /// <summary>Il tunnel acceso senza relay ha un handshake: la VPN va anche così (modo conosciuto o server che risponde).</summary>
    private bool UdpAnswers() => _pathKnown || LastStatus?.LastHandshakeUtc is not null;

    /// <summary>
    /// Perché riprovare il relay dopo una risposta «senza relay» (null = non ancora): è passato il tempo (vedi
    /// <see cref="VpnRelay.MissingRetryAfter"/>) o la rete è cambiata. <paramref name="timeUp"/>: è passato il tempo.
    /// </summary>
    private string? RelayRetryReason(DateTime t, ClientSettings settings, out bool timeUp)
    {
        bool udp = UdpAnswers();
        timeUp = t - _relayMissingSinceUtc >= VpnRelay.MissingRetryAfter(settings.SempreViaHttps, udp);
        if (timeUp)
            return settings.SempreViaHttps && udp ? "è passata un'ora"
                : settings.SempreViaHttps ? "sono passati 2 minuti e WireGuard in UDP non risponde"
                : "sono passati 2 minuti";
        // la stessa regola del cambio di rete: una scheda in più o in meno non basta (il relay si riproverebbe a ogni
        // Wi-Fi che va e viene, con una riga nel registro ogni volta)
        var network = ReadNetwork();
        return !network.IsEmpty && !network.Shares(_networkAtMissing) ? "la rete è cambiata" : null;
    }

    /// <summary>
    /// L'indirizzo che il server pubblica adesso per la sua rete, ripulito; vuoto se non si sa (allora vale il profilo).
    /// Mai un'eccezione: è un aiuto, non deve fermare il servizio.
    /// </summary>
    private string PublishedServerLan()
    {
        if (serverLanEndpoint is null)
            return "";
        try
        {
            return VpnServerLan.Normalize(serverLanEndpoint());
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// Il profilo su disco è cambiato (indirizzo nuovo dalla riconferma): la riga per il registro, o null. Mai un'eccezione:
    /// è un aiuto, non deve fermare il servizio (riprova al passo dopo).
    /// </summary>
    private string? ProfileChanged()
    {
        if (profileChanged is null)
            return null;
        try
        {
            return profileChanged();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Si sceglie di nuovo il modo dal primo, con un giro nuovo (tempi normali).</summary>
    private void ChooseAgain()
    {
        _path = null;
        _pathKnown = false;
        _failedAttempts = 0;
        _slowAttempt = false;
    }

    /// <summary>
    /// Un passo. Restituisce false solo se è stato chiesto l'arresto del servizio (vedi il parametro stopRequested): ogni
    /// errore si riprova, la VPN non si arrende mai da sola.
    /// </summary>
    public bool Tick()
    {
        var settings = loadSettings();
        var t = _steady(); // i tempi interni: mai indietro, anche se l'ora di Windows si sposta
        if (!settings.UscitaDaCasa)
        {
            _exitUnavailableUntilUtc = DateTime.MinValue; // spunta tolta: la prossima volta si riprova
            _exitPausedUntilUtc = DateTime.MinValue;
        }
        if (!settings.UscitaDaCasa)
            _exitWithheld = false; // spunta tolta: rimettendola si riprova davvero
        if (_relayMissing && RelayRetryReason(t, settings, out bool timeUp) is { } why)
        {
            // 400/404/426 possono venire da un proxy aziendale, non solo da un server vecchio: su un'altra rete, o più
            // tardi, si riprova
            _relayMissing = false;
            log($"Riprovo anche il collegamento via HTTPS ({why}).");
            if (timeUp && !UdpAnswers())
            {
                // WireGuard in UDP intanto non ha trovato il server (al lavoro è bloccato): la VPN è giù, si prova subito il
                // relay, anche con «sempre via HTTPS». Col solo endpoint pubblico rimasto nel giro non ci si arriverebbe
                // fino alla riconnessione. Un tunnel in UDP che risponde non si tocca: il relay torna alla prossima
                // accensione (con «sempre via HTTPS» la si sceglie di nuovo, e il relay è il primo modo)
                _path = VpnPath.Relay;
                _failedAttempts = 0;
                _slowAttempt = false;
                _nextAttemptUtc = DateTime.MinValue;
                if (runner.IsRunning)
                {
                    StopTunnel(t);
                    return true;
                }
            }
        }
        if (ProfileChanged() is { } changed)
        {
            // l'indirizzo del PC è cambiato sul server (riconferma): quello vecchio il server non lo accetta più, quindi si
            // riaccende subito. Il modo in uso resta: è cambiato l'indirizzo, non la strada
            log(changed);
            if (runner.IsRunning)
            {
                StopTunnel(t);
                return true;
            }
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
            _networkAtMissing = _networkAtStart; // se la rete è cambiata dopo l'accensione, la risposta era dell'altra rete
            log(VpnRelay.MissingOnServerLog(missing));
            if (_alwaysRelayApplied)
                ChooseAgain();
            else
            {
                _path = NextWithoutRelay(_order);
                _pathKnown = false;
            }
            StopTunnel(t);
            return true;
        }
        bool viaHttps = _path == VpnPath.Relay;
        LastStatus = runner.ReadStatus() is { } read
            ? read with { StartedUtc = _startedWallUtc, ViaHttps = viaHttps, NotAccepted = _notAccepted }
            : null;
        if (PublishedServerLan() is { Length: > 0 } published && published != _lanEndpoint)
        {
            // Il server ha cambiato indirizzo nella sua rete (trasloco su un'altra macchina). Se il PC è in quella rete, o
            // stava usando l'indirizzo vecchio, si riaccende subito con quello nuovo: altrimenti resterebbe sul giro largo
            // dall'indirizzo pubblico (o, senza hairpin sul router, fuori dalla VPN). Fuori casa non si tocca il tunnel:
            // l'indirizzo nuovo vale dalla prossima accensione.
            bool lanHere = VpnEndpointChoice.OnServerLan(published, ReadNetwork().Local);
            if (lanHere || _lanSeen || _path == VpnPath.Lan)
            {
                log($"Il server ha un nuovo indirizzo nella sua rete ({published}): riaccendo il tunnel{(lanHere ? " con l'endpoint LAN" : "")}.");
                ChooseAgain();
                StopTunnel(t);
                return true;
            }
            _lanEndpoint = published;
            _hasLan = true;
        }
        if (NetworkChanged(t, out bool lanNow) && t - _lastNetworkRestartUtc >= NetworkRestartMinInterval)
        {
            _lastNetworkRestartUtc = t; // con indirizzi che cambiano di continuo, al più una riaccensione al minuto
            // Il PC è su un'altra rete (portatile uscito di casa o rientrato, arrivato in azienda, sveglio altrove): si
            // ricomincia dal primo modo in qualunque modo si sia, anche se l'UDP in uso funzionava. Senza riaccendere nessun
            // handshake nuovo parte prima del rinnovo, e una rete che blocca WireGuard si scoprirebbe solo dopo 5 minuti.
            log(_alwaysRelayApplied ? "La rete è cambiata: riaccendo il tunnel (collegamento sempre via HTTPS)."
                : lanNow != _lanSeen ? $"La rete è cambiata ({(lanNow ? "dentro" : "fuori")} la rete del server): riaccendo il tunnel con l'endpoint {(lanNow ? "LAN" : "pubblico")}."
                : viaHttps ? "La rete è cambiata: riaccendo il tunnel provando prima WireGuard in UDP."
                : "La rete è cambiata: riaccendo il tunnel dal primo modo.");
            ChooseAgain();
            _udpRetryAtUtc = null; // su un'altra rete il relay può tornare «conosciuto» per caso: la riprova dall'UDP torna possibile
            _udpRetried = false;
            // l'uscita da casa sospesa (server muto) o spenta (Internet non risponde dal server) si riprova subito: su
            // un'altra rete può andare
            _exitUnavailableUntilUtc = DateTime.MinValue;
            _exitPausedUntilUtc = DateTime.MinValue;
            StopTunnel(t);
            return true;
        }
        if (LastStatus is { LastHandshakeUtc: not null } seen && !_pathKnown && !_trafficChecked && _probeTarget is { } target
            && _order.Count > 1 && _path is { } current)
        {
            // Il primo handshake non basta a dire che il modo funziona: certe reti lasciano passare solo il primo scambio in
            // UDP e poi più niente. Si mandano pacchetti di prova nel tunnel e si guarda se torna qualcosa (la risposta al
            // ping o, se il server non risponde al ping, il pacchetto vuoto che WireGuard rimanda entro 10 s). Prima di
            // questo non si prova l'uscita da casa: la prova di Internet fallirebbe per colpa del modo, non del server.
            if (_trafficSinceUtc is null)
            {
                _trafficSinceUtc = t;
                _rxSeen = seen.RxBytes;
                _txAtHandshake = seen.TxBytes;
            }
            // Contano solo i dati: se gli handshake passano e il resto no, WireGuard li rifà di continuo e i byte ricevuti
            // crescono lo stesso (risposte da 92 byte, inizi da 148) senza che dal tunnel torni niente. Si guarda un passo
            // alla volta: in due secondi gli handshake sono pochi, e il primo pacchetto dati dà una somma diversa.
            ulong step = seen.RxBytes > _rxSeen ? seen.RxBytes - _rxSeen : 0;
            _rxSeen = seen.RxBytes;
            if (step > 0 && !TunnelTraffic.OnlyHandshake(step))
                _trafficChecked = true;
            else if (t - _trafficSinceUtc.Value <= TrafficCheckTimeout + (_slowAttempt ? FullCyclePause : TimeSpan.Zero))
            {
                try
                {
                    tunnelProbe!(target);
                }
                catch (Exception)
                {
                    // è un aiuto: se non parte, alla fine del tempo i byte inviati dicono che non si può giudicare
                }
                LastStatus = seen with { Exit = ExitState(settings) };
                return true;
            }
            else if (seen.TxBytes < _txAtHandshake || seen.TxBytes - _txAtHandshake < TrafficCheckMinSent)
                _trafficChecked = true; // i pacchetti di prova non sono partiti: non si può giudicare, vale l'handshake
            else
            {
                NextPath(t, current, "Il server ha risposto all'inizio del collegamento ma dal tunnel non torna niente");
                return true;
            }
        }
        if (_exitWithheld && WantsExit(settings) && CheckWithheldExit(t))
            return true;
        if (_exitApplied && !_exitVerified && LastStatus?.LastHandshakeUtc is not null && CheckExit(t))
            return true;
        if (LastStatus?.LastHandshakeUtc is not null)
            _exitSinceUtc = null; // il server risponde: se più avanti smette, i 45 s ripartono dalla prossima accensione
        else if (_exitApplied && !_exitVerified && _exitSinceUtc is { } exitSince && t - exitSince > ExitHandshakeTimeout)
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
            _notAccepted = false;
            if (!_pathKnown && viaHttps)
            {
                log("Server raggiunto via HTTPS.");
                if (!_alwaysRelayApplied && !_udpRetried)
                    _udpRetryAtUtc = t + RelayUdpRetryAfter;
            }
            _pathKnown = true;
            _failedAttempts = 0;
            _slowAttempt = false;
            if (viaHttps && _udpRetryAtUtc is { } retryAt && t >= retryAt && !_alwaysRelayApplied && _order.Count > 1)
            {
                // il relay può essere diventato «conosciuto» per caso (il server è tornato proprio durante quel tentativo):
                // una sola riprova dal primo modo. Se l'UDP non risponde il giro torna al relay, e non si riprova più fino
                // al prossimo cambio di rete (o al riavvio del servizio)
                _udpRetryAtUtc = null;
                _udpRetried = true;
                log("Collegamento via HTTPS in uso da 15 minuti: riprovo una volta WireGuard in UDP dal primo modo.");
                ChooseAgain();
                StopTunnel(t);
                return true;
            }
        }
        else if (_order.Count > 1 && !_pathKnown && _path is { } path && LastStatus is not null)
        {
            // senza handshake: hairpin NAT mancante (dalla LAN il nome pubblico non risponde), un firewall che blocca
            // WireGuard, il server spento… si prova il modo dopo. Il giro ha i suoi tempi: qui non vale l'attesa del primo
            // handshake di NeedsReconnect (il tentativo dopo un giro a vuoto dura più di quella)
            if (t - _startedUtc <= VpnEndpointChoice.AttemptTimeout(path) + (_slowAttempt ? FullCyclePause : TimeSpan.Zero))
                return true;
            NoteRelayWithoutHandshake(path);
            NextPath(t, path, "Nessun contatto col server");
            return true;
        }
        if (ServicePolicy.NeedsReconnect(LastStatus, t - _startedUtc, now()))
        {
            if (LastStatus is { LastHandshakeUtc: null } && _path is { } only)
                NoteRelayWithoutHandshake(only);
            log("Il tunnel non risponde: riconnessione.");
            ChooseAgain(); // la rete può essere cambiata (PC portatile): si sceglie di nuovo dall'inizio
            StopTunnel(t);
        }
        return true;
    }

    /// <summary>
    /// Un tentativo col relay finito senza nessun handshake mentre il collegamento via HTTPS era aperto: il server c'è e
    /// risponde, ma WireGuard non accetta questo PC. Il motivo più probabile è che il PC sia stato tolto dalla rete (pulizia
    /// dei PC inattivi, eliminato dalla plancia): una riga nel registro (una volta, fino al prossimo handshake) e il segno
    /// nello stato, così l'icona può riconfermare il PC o chiedere di accedere. Il servizio non chiede niente al server.
    /// </summary>
    private void NoteRelayWithoutHandshake(VpnPath path)
    {
        if (path != VpnPath.Relay || _bridge?.Connected != true || _notAccepted)
            return;
        _notAccepted = true;
        log("Il server risponde via HTTPS ma non accetta il collegamento di questo PC: forse il PC è stato tolto dalla rete. "
            + "Lo rimette la riconferma dell'icona, con l'account; intanto continuo a riprovare.");
    }

    /// <summary>
    /// Il tentativo col modo <paramref name="path"/> è andato a vuoto (<paramref name="why"/>: nessun handshake, o handshake
    /// senza traffico di ritorno): si spegne il tunnel e si passa al modo dopo.
    /// </summary>
    private void NextPath(DateTime t, VpnPath path, string why)
    {
        var next = VpnEndpointChoice.Next(_order, path);
        // un giro completo a vuoto (server spento, Internet assente): il tentativo dopo resta acceso 2 minuti in più, così
        // l'adattatore non si ricrea ogni 20-30 s e il registro non si riempie. WireGuard intanto riprova l'handshake da
        // solo: se il server torna si collega subito
        _slowAttempt = ++_failedAttempts >= _order.Count;
        if (_slowAttempt)
            _failedAttempts = 0;
        var how = next switch
        {
            VpnPath.Relay => "provo il collegamento via HTTPS",
            VpnPath.Lan => "provo l'endpoint LAN",
            _ => "provo l'endpoint pubblico",
        };
        log(_slowAttempt ? $"{why} in nessun modo: {how} e aspetto 2 minuti prima di continuare il giro."
            : $"{why}: {how}.");
        _path = next;
        StopTunnel(t);
    }

    /// <summary>
    /// Accende il tunnel col modo da provare (e, col relay, il ponte). Un'accensione che non riesce si riprova sempre; false
    /// solo se è stato chiesto l'arresto del servizio.
    /// </summary>
    private bool Start(ClientSettings settings, DateTime t)
    {
        if (stopRequested?.Invoke() == true)
            return false;
        if (t < _nextAttemptUtc)
        {
            if (!_waitingForServer)
                return true;
            LastStatus = LastStatus is null ? null : LastStatus with { UpdatedUtc = now() };
            var network = ReadNetwork();
            if (network.IsEmpty || network.Key == _waitNetworkKey)
                return true;
            log("La rete è cambiata: riprovo a cercare il server.");
        }
        var profile = loadProfile();
        if (!profile.Ok)
        {
            LeaveServerWait();
            log(profile.ErrorText);
            _nextAttemptUtc = t + ServicePolicy.RetryDelay;
            return true; // si riprova sempre: un profilo che manca può arrivare (file di configurazione caricato dopo)
        }
        try
        {
            var cfg = profile.Config!;
            if (PublishedServerLan() is { Length: > 0 } serverLan && serverLan != cfg.LanEndpoint)
            {
                // il server dice un indirizzo diverso da quello salvato nel profilo: vale il suo (il profilo non si riscrive)
                if (_serverLanLogged != serverLan)
                {
                    _serverLanLogged = serverLan;
                    log(cfg.LanEndpoint.Length > 0
                        ? $"Indirizzo del server nella sua rete: uso {serverLan}, quello che il server pubblica adesso (nel profilo c'è {cfg.LanEndpoint})."
                        : $"Indirizzo del server nella sua rete: uso {serverLan}, quello che il server pubblica adesso.");
                }
                cfg = cfg with { LanEndpoint = serverLan };
            }
            var network = ReadNetwork();
            _hasLan = cfg.LanEndpoint.Length > 0;
            _lanEndpoint = cfg.LanEndpoint;
            _lanSeen = _hasLan && VpnEndpointChoice.OnServerLan(cfg.LanEndpoint, network.Local);
            _networkAtStart = network;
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
                ChooseAgain(); // «sempre via HTTPS» acceso o spento: si sceglie di nuovo
            _alwaysRelayApplied = always;
            _order = VpnEndpointChoice.Order(_lanSeen, _hasLan, _relayAddress is not null, always);
            if (_path is not { } chosen || !_order.Contains(chosen))
            {
                _path = _order[0];
                _pathKnown = false;
            }
            // Il nome del server diventa un IPv4 qui, col tunnel spento: la richiesta esce dalla rete vera, mai dal tunnel
            // (nemmeno con l'uscita da casa), e a WireGuard si passa l'endpoint con l'IP. Se il nome non si trova in nessun
            // modo si prova il relay (o un altro modo che non ha bisogno di quel nome); se non c'è, si aspetta. Tutti i nomi
            // del giro si cercano insieme, con un solo tempo massimo (ServerLookupTimeout) per tutta l'accensione.
            var budget = System.Diagnostics.Stopwatch.StartNew();
            var lookups = new Dictionary<string, Task<VpnServerIp?>>(StringComparer.OrdinalIgnoreCase);
            if (_path != VpnPath.Relay)
                foreach (var p in _order)
                    if (p != VpnPath.Relay && ServerHost(cfg, p) is { } name && !lookups.ContainsKey(name))
                        lookups[name] = BeginServerLookup(name, skipNetwork: false);
            string? pinned = null;
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (_path != VpnPath.Relay && ServerHost(cfg, _path.Value) is { } host && tried.Add(host))
            {
                if (!lookups.TryGetValue(host, out var lookup))
                    lookups[host] = lookup = BeginServerLookup(host, skipNetwork: false);
                if (EndServerLookup(host, lookup, budget) is { } resolved)
                {
                    pinned = PinnedEndpoint(cfg, _path.Value, resolved.Address);
                    break;
                }
                if (PathWithout(tried, cfg) is not { } other)
                    return WaitForServer(host, t);
                if (!_serverMissingLogged)
                    log($"Non trovo l'indirizzo del server {host} (né dalla rete, né col DNS-over-HTTPS, né salvato): "
                        + (other == VpnPath.Relay ? "provo il collegamento via HTTPS." : other == VpnPath.Lan ? "provo l'endpoint LAN." : "provo l'endpoint pubblico."));
                _serverMissingLogged = true;
                _slowAttempt = ++_failedAttempts >= _order.Count; // un tentativo andato a vuoto, come gli altri
                if (_slowAttempt)
                    _failedAttempts = 0;
                _path = other;
                _pathKnown = false;
            }
            LeaveServerWait();
            if (stopRequested?.Invoke() == true)
                return false; // arresto chiesto durante la ricerca del server (fino a 7 s): non si accende niente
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
                var route = _routeFound is { } found && found.Address == _relayAddress ? found.Route
                    : FindRelayRoute(_relayAddress!, lookups, budget);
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
            var applied = VpnEndpointChoice.Apply(cfg, _path.Value, relayPort);
            if (pinned is not null)
                applied = applied with { Endpoint = pinned };
            runner.Start(VpnExit.Apply(applied, exit), ClientPaths.AdapterName, outsideTunnel);
            _startedUtc = t;
            _startedWallUtc = now();
            _probeTarget = tunnelProbe is null ? null : TunnelTraffic.ProbeTarget(cfg);
            _trafficChecked = false;
            _trafficSinceUtc = null;
            if (!exit)
                _exitSinceUtc = null;
            else
                _exitSinceUtc ??= t; // con l'uscita già accesa e nessun handshake da allora il tempo continua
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
            LeaveServerWait();
            CloseBridge();
            log($"Accensione non riuscita: {ex.Message}");
            if (_path == VpnPath.Relay && _order.Count > 1)
                _path = VpnEndpointChoice.Next(_order, VpnPath.Relay); // errore di rete col relay: un tentativo fallito come gli altri
            _nextAttemptUtc = t + ServicePolicy.RetryDelay;
            return true; // si riprova sempre (adattatore che non si crea, ponte che non parte…): mai il servizio fermo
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
    /// <remarks>
    /// Al più <see cref="RelayLookupTimeout"/>, e non oltre il tempo rimasto di <paramref name="budget"/>. Connessione
    /// diretta a un nome: se la rete l'ha risolto l'indirizzo si salva (vale anche per l'UDP); se no vale quello che si è già
    /// trovato per lo stesso nome all'accensione (<paramref name="lookups"/>: rete, DNS-over-HTTPS, IP salvato), o si chiede
    /// al DNS-over-HTTPS e poi all'indirizzo salvato. Con un proxy il nome lo risolve lui.
    /// </remarks>
    private VpnRelayRoute FindRelayRoute(Uri address, IReadOnlyDictionary<string, Task<VpnServerIp?>> lookups,
        System.Diagnostics.Stopwatch budget)
    {
        var lookup = BeginRouteSearch(address, RelayLookupTimeout);
        VpnRelayRoute route;
        try
        {
            var wait = Remaining(budget) < RelayLookupTimeout ? Remaining(budget) : RelayLookupTimeout;
            route = lookup.Wait(wait) ? lookup.Result : VpnRelayRoute.Unknown;
        }
        catch (AggregateException)
        {
            route = VpnRelayRoute.Unknown;
        }
        var host = address.DnsSafeHost;
        if (route.Proxy is not null || System.Net.IPAddress.TryParse(host, out _))
            return route;
        if (route.ServerIp is { } ip)
        {
            _resolver.Remember(host, ip);
            LogSource(host, new VpnServerIp(ip, VpnAddressSource.Rete));
            return route;
        }
        var fallback = lookups.TryGetValue(host, out var known) ? known : BeginServerLookup(host, skipNetwork: true);
        return EndServerLookup(host, fallback, budget) is { } resolved ? route with { ServerIp = resolved.Address } : route;
    }

    /// <summary>Il tempo che resta di <see cref="ServerLookupTimeout"/> dall'inizio dell'accensione (mai negativo).</summary>
    private static TimeSpan Remaining(System.Diagnostics.Stopwatch budget)
        => budget.Elapsed < ServerLookupTimeout ? ServerLookupTimeout - budget.Elapsed : TimeSpan.Zero;

    /// <summary>Il nome del server per il modo <paramref name="path"/> (UDP pubblico o LAN); null se è già un indirizzo IP.</summary>
    private static string? ServerHost(WireGuardConfig cfg, VpnPath path)
        => WireGuardConfig.TryParseEndpoint(VpnEndpointChoice.Apply(cfg, path).Endpoint, out var host, out _)
           && !System.Net.IPAddress.TryParse(host, out _) ? host : null;

    /// <summary>L'endpoint del modo <paramref name="path"/> con l'IPv4 trovato al posto del nome.</summary>
    private static string PinnedEndpoint(WireGuardConfig cfg, VpnPath path, System.Net.IPAddress address)
    {
        WireGuardConfig.TryParseEndpoint(VpnEndpointChoice.Apply(cfg, path).Endpoint, out _, out int port);
        return $"{address}:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Il modo da provare quando i nomi in <paramref name="tried"/> non si trovano: il relay se c'è (non ha bisogno che il
    /// nome si risolva qui: va al nome, a un proxy o all'indirizzo che trova lui), se no il modo dopo nel giro con un altro
    /// endpoint. Null se non resta niente.
    /// </summary>
    private VpnPath? PathWithout(HashSet<string> tried, WireGuardConfig cfg)
    {
        if (_order.Contains(VpnPath.Relay))
            return VpnPath.Relay;
        int at = Math.Max(0, _order.ToList().IndexOf(_path!.Value));
        for (int i = 1; i < _order.Count; i++)
        {
            var p = _order[(at + i) % _order.Count];
            if (ServerHost(cfg, p) is not { } host || !tried.Contains(host))
                return p;
        }
        return null;
    }

    /// <summary>Avvia in un thread a parte la ricerca dell'indirizzo per <paramref name="host"/> (rete, DNS-over-HTTPS, IP salvato).</summary>
    private Task<VpnServerIp?> BeginServerLookup(string host, bool skipNetwork)
    {
        var cts = new CancellationTokenSource(ServerLookupTimeout);
        var lookup = Task.Run(() => _resolver.ResolveAsync(host, skipNetwork, cts.Token));
        _ = lookup.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        return lookup;
    }

    /// <summary>
    /// Il risultato di <paramref name="lookup"/>, aspettato al più per il tempo che resta di <paramref name="budget"/>; null
    /// se il nome non si trova (o non in tempo). Una riga nel registro con la fonte quando cambia.
    /// </summary>
    private VpnServerIp? EndServerLookup(string host, Task<VpnServerIp?> lookup, System.Diagnostics.Stopwatch budget)
    {
        VpnServerIp? found = null;
        try
        {
            if (lookup.Wait(Remaining(budget)))
                found = lookup.Result;
        }
        catch (AggregateException)
        {
        }
        if (found is not null)
        {
            _serverMissingLogged = false;
            LogSource(host, found);
        }
        return found;
    }

    /// <summary>La riga del registro con indirizzo e fonte, solo quando cambia (non a ogni tentativo del giro).</summary>
    private void LogSource(string host, VpnServerIp found)
    {
        var line = $"Indirizzo del server {host}: {found.Address} (fonte: {found.SourceText}).";
        if (_sourceLogged.TryGetValue(host, out var last) && last == line)
            return;
        _sourceLogged[host] = line;
        log(line);
    }

    /// <summary>
    /// Il nome del server non si trova in nessun modo e non c'è un altro modo da provare: la VPN non si spegne. Si aspetta
    /// <see cref="ServerNotFoundRetry"/>, o un cambio di rete, e si riprova; lo stato dice «Non trovo il server, riprovo…».
    /// </summary>
    private bool WaitForServer(string host, DateTime t)
    {
        if (!_waitingForServer)
            log($"Non trovo il server {host}: la rete non lo risolve, il DNS-over-HTTPS nemmeno e non c'è un indirizzo salvato. "
                + "Riprovo ogni 30 secondi e a ogni cambio di rete.");
        _waitingForServer = true;
        _serverMissingLogged = true;
        _waitNetworkKey = ReadNetwork().Key;
        _nextAttemptUtc = t + ServerNotFoundRetry;
        LastStatus = new VpnStatus(null, 0, 0, now()) { ServerNotFound = true };
        return true;
    }

    /// <summary>Non si aspetta più il server (trovato, o c'è un altro problema): lo stato «non trovo il server» si toglie.</summary>
    private void LeaveServerWait()
    {
        if (!_waitingForServer)
            return;
        _waitingForServer = false;
        LastStatus = null;
    }

    /// <summary>
    /// Avvia la ricerca della rotta del relay in un thread a parte (anche un proxy che risponde lento, WPAD, non ferma chi
    /// chiama), con il tempo massimo <paramref name="timeout"/> per la cancellazione.
    /// </summary>
    private Task<VpnRelayRoute> BeginRouteSearch(Uri address, TimeSpan timeout)
    {
        var cts = new CancellationTokenSource(timeout);
        var find = relayRoute ?? ((uri, ct) => VpnRelayRoute.FindAsync(uri, System.Net.Http.HttpClient.DefaultProxy, null, ct));
        // un DNS che filtra il nome con 0.0.0.0 o 127.x non dà l'indirizzo del server: come non trovato (DNS-over-HTTPS e IP
        // salvato restano da provare, e il ponte non va a 0.0.0.0)
        var lookup = Task.Run(async () =>
        {
            var route = await find(address, cts.Token);
            return route.ServerIp is { } ip && !VpnServerResolver.Usable(ip) ? route with { ServerIp = null } : route;
        });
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
        _exitUnavailableUntilUtc = t + ExitUnavailableRetry;
        log("Uscita da casa non disponibile: passando dal server Internet non risponde (il server non fa uscire il traffico). "
            + "La spengo e riprovo fra 30 minuti, o subito se cambia la rete.");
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
