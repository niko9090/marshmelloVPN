using System.Net;

namespace MarshmelloVpn.Core;

/// <summary>
/// Collegamento di riserva «via HTTPS» (protocollo relay versione 1). Certi firewall aziendali riconoscono WireGuard dal
/// contenuto e lo bloccano dopo il primo pacchetto, ma lasciano passare HTTPS verso il server di sincronizzazione: quando
/// WireGuard in UDP non riceve risposta, gli stessi pacchetti viaggiano dentro un WebSocket
/// (<c>wss://&lt;host&gt;:&lt;porta&gt;/v1/vpn/relay</c>, sottoprotocollo <see cref="SubProtocol"/>) e il server li consegna a
/// WireGuard. Un messaggio binario = un datagramma. Il ponte locale è <see cref="VpnRelayBridge"/>.
/// </summary>
public static class VpnRelay
{
    public const string PathOnServer = "/v1/vpn/relay";
    public const string SubProtocol = "marshmellovpn-relay.1";

    /// <summary>Porta fissa del server di sincronizzazione (Caddyfile): serve alla regola 3, quando si conosce solo l'endpoint.</summary>
    public const int ServerPort = 8443;

    /// <summary>Un datagramma di WireGuard sta in un messaggio da 1 a 2048 byte.</summary>
    public const int MaxMessage = 2048;

    /// <summary>Un tentativo col relay senza handshake dura così (in UDP <see cref="VpnEndpointChoice.SwitchTimeout"/>).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Se il WebSocket cade (o non si apre) si riprova dopo 1, 2, 5 e poi 15 secondi al massimo.</summary>
    public static readonly IReadOnlyList<TimeSpan> ReconnectDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    /// <summary>
    /// L'inizio di un handshake scartato col WebSocket chiuso si manda all'apertura solo se è più giovane di così: è il
    /// REKEY_TIMEOUT di WireGuard, dopo il quale WireGuard ne ha già mandato un altro.
    /// </summary>
    public static readonly TimeSpan HeldInitiationMaxAge = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Una connessione WebSocket è «utile» se il server ha portato almeno un datagramma o se è rimasta aperta almeno così:
    /// solo allora, dopo la caduta, il ritardo prima di riaprirla torna a 1 s.
    /// </summary>
    public static readonly TimeSpan UsefulAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// La riga del registro quando all'upgrade arriva 404, 400 o 426. Può essere un rdpm-sync vecchio ma anche un proxy
    /// aziendale: la riga non afferma che il server è vecchio.
    /// </summary>
    public static string MissingOnServerLog(HttpStatusCode status)
        => $"Il server non ha risposto al collegamento via HTTPS (HTTP {(int)status}): se il server non è aggiornato va aggiornato.";

    /// <summary>
    /// Dopo una risposta «senza relay» il relay si riprova quando cambiano gli indirizzi IPv4 del PC, e comunque dopo
    /// questo tempo: 2 minuti, oppure un'ora con «sempre via HTTPS» se intanto WireGuard in UDP risponde
    /// (<paramref name="udpAnswers"/>: il tunnel acceso senza relay ha un handshake).
    /// L'ora per tutti era troppo: al lavoro, con WireGuard in UDP bloccato, il relay è l'unica strada, e un rifiuto di
    /// passaggio (un proxy, il server che si riavvia) teneva giù la VPN per un'ora intera. «Scollega» e «Collega» non la
    /// sbloccavano, perché la rete non cambia. Con «sempre via HTTPS» e l'UDP che va resta l'ora: si torna al relay solo
    /// alla prossima accensione, senza interrompere un tunnel che funziona.
    /// </summary>
    public static TimeSpan MissingRetryAfter(bool alwaysViaHttps, bool udpAnswers)
        => alwaysViaHttps && udpAnswers ? MissingRetryLong : MissingRetryShort;

    /// <summary>2 minuti: in automatico, e con «sempre via HTTPS» quando WireGuard in UDP non risponde.</summary>
    public static readonly TimeSpan MissingRetryShort = TimeSpan.FromMinutes(2);

    /// <summary>Un'ora: con «sempre via HTTPS» quando WireGuard in UDP risponde.</summary>
    public static readonly TimeSpan MissingRetryLong = TimeSpan.FromHours(1);

    /// <summary>
    /// Vero se il datagramma ha l'aspetto di WireGuard: almeno 32 byte (il keepalive, il più corto), tipo 1-4 nel primo byte
    /// (handshake, risposta, cookie, dati) e i tre byte riservati a zero. Il ponte su 127.0.0.1 porta al server solo questi.
    /// </summary>
    public static bool LooksLikeWireGuard(ReadOnlySpan<byte> datagram)
        => datagram.Length >= 32 && datagram[0] is >= 1 and <= 4 && datagram[1] == 0 && datagram[2] == 0 && datagram[3] == 0;

    /// <summary>Attesa prima del nuovo tentativo, dato il numero di tentativi falliti di fila (da 1).</summary>
    public static TimeSpan ReconnectDelay(int failures) => ReconnectDelays[Math.Clamp(failures - 1, 0, ReconnectDelays.Count - 1)];

    /// <summary>
    /// Il server non ha il relay: 404 (rotta sconosciuta), oppure 400 o 426 all'upgrade. Gli altri errori (503 VPN spenta,
    /// 429 troppe connessioni, rete, TLS) sono un tentativo fallito come gli altri.
    /// </summary>
    public static bool IsMissingOnServer(HttpStatusCode? status) => status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.UpgradeRequired;

    /// <summary>Indirizzo <c>wss://</c> (o <c>ws://</c>, per le prove) con un host e senza frammento (il # nel profilo è un commento).</summary>
    public static bool TryParse(string? text, out Uri uri)
    {
        uri = null!;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Contains('#') || !Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("wss" or "ws") || parsed.Host.Length == 0 || parsed.UserInfo.Length > 0)
            return false;
        uri = parsed;
        return true;
    }

    /// <summary>
    /// L'indirizzo del relay per il profilo, nel primo caso che si applica: 1) la chiave <c>Relay</c> del profilo, se è
    /// valida; 3) dal nome dell'endpoint pubblico (<see cref="FromEndpoint"/>). La regola 2 (<see cref="FromServerUrl"/>) la
    /// usa l'app quando scrive il profilo: il servizio conosce solo vpn.conf. Null se non si ricava niente.
    /// </summary>
    public static Uri? AddressFor(WireGuardConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Relay.Length > 0 && TryParse(config.Relay, out var fromProfile) ? fromProfile : FromEndpoint(config.Endpoint);
    }

    /// <summary>Vero se il profilo ha una chiave <c>Relay</c> ma non valida (si ignora: vale la regola 3).</summary>
    public static bool HasInvalidRelayKey(WireGuardConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Relay.Length > 0 && !TryParse(config.Relay, out _);
    }

    /// <summary>Regola 2: dall'indirizzo <c>https://</c> del server dell'account, stesso host e stessa porta; il percorso si sostituisce.</summary>
    public static Uri? FromServerUrl(string? serverUrl)
    {
        if (!Uri.TryCreate((serverUrl ?? "").Trim(), UriKind.Absolute, out var server) || server.Scheme != Uri.UriSchemeHttps || server.Host.Length == 0)
            return null;
        return new Uri($"wss://{server.Authority}{PathOnServer}");
    }

    /// <summary>Regola 3: dal nome dell'endpoint pubblico (<c>host:porta</c>), sulla porta fissa del server <see cref="ServerPort"/>.</summary>
    public static Uri? FromEndpoint(string? endpoint)
        => WireGuardConfig.TryParseEndpoint(endpoint, out var host, out _) ? new Uri($"wss://{host}:{ServerPort}{PathOnServer}") : null;
}
