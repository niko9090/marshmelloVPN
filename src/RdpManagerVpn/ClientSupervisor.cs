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
/// </summary>
public sealed class ClientSupervisor(VpnTunnelRunner runner, Func<ClientProfileResult> loadProfile,
    Func<ClientSettings> loadSettings, Func<DateTime> now, Action<string> log,
    Func<IReadOnlyList<System.Net.IPAddress>>? localAddresses = null,
    Func<CancellationToken, Task<bool>>? internetCheck = null)
{
    /// <summary>Tentativi della prova di Internet con l'uscita accesa, prima di spegnerla da sola.</summary>
    public const int ExitProbeAttempts = 3;
    public static readonly TimeSpan ExitProbeRetry = TimeSpan.FromSeconds(5);
    /// <summary>Con l'uscita accesa il server deve rispondere entro questo tempo; se no si riaccende senza e si riprova più tardi.</summary>
    public static readonly TimeSpan ExitHandshakeTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan ExitPause = TimeSpan.FromMinutes(5);
    /// <summary>
    /// Il PC è passato da dentro a fuori la rete del server (o viceversa) da almeno questo tempo: si cambia endpoint subito,
    /// senza aspettare i 5 minuti senza handshake. Un Wi-Fi che cade e torna in pochi secondi non riaccende niente.
    /// </summary>
    public static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(6);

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
    private bool? _useLan;      // endpoint in uso (null = ancora da scegliere): ricordato finché il servizio gira
    private bool _lanKnown;     // l'endpoint in uso ha già dato un handshake
    private bool _hasAlternative;
    private string _lanEndpoint = "";
    private bool _lanSeen;              // il PC era nella rete del server quando si è acceso il tunnel
    private DateTime? _networkMovedSinceUtc;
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

    /// <summary>
    /// Vero se il PC è passato da dentro a fuori la rete del server (o viceversa) da almeno <see cref="NetworkChangeDelay"/>.
    /// Senza indirizzi IPv4 (Wi-Fi giù) si aspetta che la rete torni. Il confronto è con la rete vista all'accensione, non con
    /// l'endpoint in uso: se l'endpoint è cambiato perché il server non rispondeva (un'altra rete 192.168.1.x) non si rimbalza.
    /// </summary>
    private bool NetworkMoved(DateTime t)
    {
        var local = (localAddresses ?? VpnEndpointChoice.LocalAddresses)();
        bool connected = local.Any(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a));
        if (!connected || VpnEndpointChoice.OnServerLan(_lanEndpoint, local) == _lanSeen)
        {
            _networkMovedSinceUtc = null;
            return false;
        }
        _networkMovedSinceUtc ??= t;
        return t - _networkMovedSinceUtc.Value >= NetworkChangeDelay;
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
        if (!runner.IsRunning)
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
                _hasAlternative = cfg.LanEndpoint.Length > 0;
                _lanEndpoint = cfg.LanEndpoint;
                _lanSeen = _hasAlternative && VpnEndpointChoice.OnServerLan(cfg.LanEndpoint, (localAddresses ?? VpnEndpointChoice.LocalAddresses)());
                _networkMovedSinceUtc = null;
                _useLan ??= _lanSeen;
                bool exit = WantsExit(settings);
                runner.Start(VpnExit.Apply(VpnEndpointChoice.Apply(cfg, _useLan.Value), exit), ClientPaths.AdapterName);
                _startedUtc = t;
                LastStatus = null;
                _activeProfile = cfg;
                _exitApplied = exit;
                _exitVerified = false;
                _exitProbe = null;
                _exitProbeFailures = 0;
                _exitProbeNextUtc = t;
                log((_hasAlternative ? $"Tunnel acceso (endpoint {(_useLan.Value ? "LAN" : "pubblico")})." : "Tunnel acceso.")
                    + (exit ? " Uscita da casa: tutto il traffico passa dal server." : ""));
            }
            catch (Exception ex)
            {
                log($"Accensione non riuscita: {ex.Message}");
                _nextAttemptUtc = t + ServicePolicy.RetryDelay;
                return settings.RiconnettiDaSolo;
            }
            return true;
        }

        if (WantsExit(settings) != _exitApplied)
        {
            log(settings.UscitaDaCasa ? "Uscita da casa accesa: riaccendo il tunnel." : "Uscita da casa spenta: riaccendo il tunnel.");
            runner.Stop();
            LastStatus = null;
            _nextAttemptUtc = t;
            return true;
        }
        LastStatus = runner.ReadStatus() is { } read ? read with { StartedUtc = _startedUtc } : null;
        if (_hasAlternative && settings.RiconnettiDaSolo && NetworkMoved(t))
        {
            // portatile uscito di casa o rientrato (anche dopo la sospensione): l'endpoint giusto è l'altro
            log($"La rete è cambiata ({(_lanSeen ? "fuori" : "dentro")} la rete del server): riaccendo il tunnel con l'endpoint {(_lanSeen ? "pubblico" : "LAN")}.");
            _useLan = null;
            _lanKnown = false;
            runner.Stop();
            LastStatus = null;
            _nextAttemptUtc = t;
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
            runner.Stop();
            LastStatus = null;
            _nextAttemptUtc = t;
            return true;
        }
        if (LastStatus is not null)
            LastStatus = LastStatus with { Exit = ExitState(settings) };
        if (LastStatus?.LastHandshakeUtc is not null)
            _lanKnown = true;
        else if (_hasAlternative && !_lanKnown && settings.RiconnettiDaSolo && t - _startedUtc > VpnEndpointChoice.SwitchTimeout)
        {
            // senza handshake: tipico dell'hairpin NAT mancante (dalla LAN il nome pubblico non risponde); si prova l'altro endpoint
            var lan = !(_useLan ?? false);
            _useLan = lan;
            log($"Nessun contatto col server: provo l'endpoint {(lan ? "LAN" : "pubblico")}.");
            runner.Stop();
            LastStatus = null;
            _nextAttemptUtc = t;
            return true;
        }
        if (ServicePolicy.NeedsReconnect(settings, LastStatus, _startedUtc, t))
        {
            log("Il tunnel non risponde: riconnessione.");
            _useLan = null; // la rete può essere cambiata (PC portatile): si sceglie di nuovo l'endpoint
            _lanKnown = false;
            runner.Stop();
            LastStatus = null;
            _nextAttemptUtc = t;
        }
        return true;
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
        runner.Stop();
        LastStatus = null;
        _nextAttemptUtc = t;
        return true;
    }

    public void Shutdown()
    {
        runner.Stop();
        LastStatus = null;
    }
}
