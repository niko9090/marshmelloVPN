using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace MarshmelloVpn.Core;

/// <summary>
/// Il ponte locale del collegamento via HTTPS, dietro un'interfaccia così il supervisore del servizio si prova con un finto.
/// </summary>
public interface IVpnRelayBridge : IDisposable
{
    /// <summary>
    /// Apre il ponte: un socket UDP su 127.0.0.1 a porta libera (l'endpoint da dare a WireGuard, restituito) e, in
    /// sottofondo, il WebSocket verso <paramref name="address"/>. Con <paramref name="serverIp"/> la connessione va a
    /// quell'indirizzo (lo stesso tolto dalle rotte del tunnel), con il nome dell'indirizzo nel TLS e nell'Host.
    /// </summary>
    IPEndPoint Start(Uri address, IPAddress? serverIp);

    /// <summary>
    /// La risposta all'upgrade che dice che il relay non c'è (404, 400 o 426: un server vecchio, o un proxy che non lo lascia
    /// passare); null finché non arriva. Dopo, il ponte non riprova più.
    /// </summary>
    HttpStatusCode? RelayMissingStatus { get; }

    /// <summary>Il WebSocket è aperto in questo momento.</summary>
    bool Connected { get; }
}

/// <summary>
/// Ponte UDP ↔ WebSocket (protocollo relay 1). I datagrammi che WireGuard manda a 127.0.0.1:&lt;porta&gt; diventano messaggi
/// binari (solo quelli con l'aspetto di WireGuard, <see cref="VpnRelay.LooksLikeWireGuard"/>); i messaggi binari diventano
/// datagrammi verso l'indirizzo da cui WireGuard ha scritto l'ultima volta; i messaggi di testo si ignorano. Se il
/// WebSocket cade (o non si apre) si riapre dopo 1, 2, 5 e poi 15 secondi, di nuovo da 1 s solo dopo una connessione utile:
/// intanto i datagrammi si scartano, WireGuard ritrasmette da solo. Nel registro poche righe (prima apertura, primo problema
/// di una serie, «riaperto»), mai il contenuto dei pacchetti.
/// </summary>
public sealed class VpnRelayBridge(Action<string>? log = null, bool useSystemProxy = true) : IVpnRelayBridge
{
    private const int SioUdpConnReset = -1744830452; // SIO_UDP_CONNRESET: niente errori per l'ICMP «porta irraggiungibile»
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly Action<string> _log = log ?? (_ => { });
    private readonly object _gate = new();
    private Socket? _udp;
    private SocketsHttpHandler? _handler;
    private CancellationTokenSource? _cts;
    private Task? _udpLoop, _webSocketLoop;
    private volatile ClientWebSocket? _webSocket; // aperto, o null
    private volatile IPEndPoint? _wireGuard;      // da dove WireGuard ha scritto l'ultima volta
    private volatile int _missingStatus; // 0 = nessuna risposta «senza relay»
    private HeldInitiation? _heldInitiation; // l'ultimo inizio di handshake scartato col WebSocket chiuso

    /// <summary>Un inizio di handshake di WireGuard (tipo 1) scartato col WebSocket chiuso, con l'ora (<see cref="Stopwatch"/>).</summary>
    private sealed record HeldInitiation(byte[] Data, long At);

    public HttpStatusCode? RelayMissingStatus => _missingStatus == 0 ? null : (HttpStatusCode)_missingStatus;

    /// <summary>Il registro non deve mai fermare il ponte (gira in sottofondo, un'eccezione lo chiuderebbe in silenzio).</summary>
    private void Log(string line)
    {
        try
        {
            _log(line);
        }
        catch (Exception)
        {
        }
    }
    public bool Connected => _webSocket is { State: WebSocketState.Open };

    public IPEndPoint Start(Uri address, IPAddress? serverIp)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || address.Scheme is not ("wss" or "ws"))
            throw new ArgumentException("Il collegamento via HTTPS vuole un indirizzo wss://.", nameof(address));
        lock (_gate)
        {
            if (_cts is not null)
                throw new InvalidOperationException("Il ponte è già aperto.");
            Socket? udp = null;
            SocketsHttpHandler? handler = null;
            CancellationTokenSource? cts = null;
            try
            {
                handler = CreateHandler(address.IdnHost, serverIp, useSystemProxy);
                udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    udp.IOControl(SioUdpConnReset, new byte[4], null);
                }
                catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
                {
                }
                udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var local = (IPEndPoint)udp.LocalEndPoint!;
                cts = new CancellationTokenSource();
                var ct = cts.Token;
                var socket = udp;
                _udpLoop = Task.Run(() => RunGuardedAsync("UDP", c => UdpLoopAsync(socket, c), Log, ct));
                _webSocketLoop = Task.Run(() => RunGuardedAsync("WebSocket", c => WebSocketLoopAsync(address, handler, socket, c), Log, ct));
                (_udp, _handler, _cts) = (udp, handler, cts);
                return local;
            }
            catch
            {
                // qualunque cosa vada storta a metà, non resta aperto niente (socket UDP, connessione HTTP, cicli)
                cts?.Cancel();
                udp?.Dispose();
                handler?.Dispose();
                cts?.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Rete di sicurezza dei due cicli in sottofondo: un'eccezione inattesa non li ferma in silenzio. Si scrive nel registro
    /// (le prime volte) e il ciclo riparte dopo 1, 2, 5, poi 15 s. Finisce quando il ciclo termina da sé o il ponte si chiude.
    /// </summary>
    internal static async Task RunGuardedAsync(string name, Func<CancellationToken, Task> loop, Action<string> log, CancellationToken ct)
    {
        int faults = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await loop(ct);
                return;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                faults++;
                if (faults <= 3)
                    log($"Collegamento via HTTPS: errore inatteso nel ciclo {name} ({ex.GetType().Name}: {ex.Message}): lo riavvio.");
                else if (faults == 4)
                    log($"Collegamento via HTTPS: il ciclo {name} continua a fallire. Lo riavvio ogni 15 secondi senza scriverlo più.");
                if (!await DelayAsync(VpnRelay.ReconnectDelay(faults), ct))
                    return;
            }
        }
    }

    /// <summary>La connessione HTTP sotto il WebSocket: proxy di sistema, certificato non controllato, indirizzo risolto all'accensione.</summary>
    internal static SocketsHttpHandler CreateHandler(string host, IPAddress? serverIp, bool useSystemProxy)
    {
        var handler = new SocketsHttpHandler
        {
            // Il proxy di sistema, se c'è (variabili d'ambiente o impostazioni di Windows dell'account del servizio).
            UseProxy = useSystemProxy,
            Proxy = useSystemProxy ? HttpClient.DefaultProxy : null,
            ConnectTimeout = ConnectTimeout,
            SslOptions = new SslClientAuthenticationOptions
            {
                // Il certificato del server non si controlla, di proposito. Dentro passa solo WireGuard, già cifrato e
                // autenticato con la chiave pubblica del server: chi si mette in mezzo può solo bloccare, come può fare
                // comunque. Così il relay passa anche dai firewall che ispezionano il TLS con un loro certificato. Il nome
                // del server va comunque nel TLS (SNI) e nell'Host: li prende dall'indirizzo del relay.
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            },
        };
        if (serverIp is not null)
        {
            // Verso il server del relay si va all'indirizzo risolto all'accensione, lo stesso tolto dalle rotte del tunnel
            // (con un nome che risolve a più indirizzi si potrebbe finire su un altro, dentro il tunnel). Verso un proxy,
            // al suo nome.
            handler.ConnectCallback = async (context, ct) =>
            {
                EndPoint target = string.Equals(context.DnsEndPoint.Host, host, StringComparison.OrdinalIgnoreCase)
                    ? new IPEndPoint(serverIp, context.DnsEndPoint.Port)
                    : context.DnsEndPoint;
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(target, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    /// <summary>WireGuard → WebSocket. Con il WebSocket chiuso il datagramma si scarta.</summary>
    private async Task UdpLoopAsync(Socket udp, CancellationToken ct)
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return; // ponte chiuso
            }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode != SocketError.ConnectionReset && !await DelayAsync(TimeSpan.FromMilliseconds(100), ct))
                    return;
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            // Su 127.0.0.1 può scrivere qualunque programma: conta solo ciò che ha l'aspetto di WireGuard. Il resto non cambia
            // il mittente a cui vanno le risposte del server e non arriva al server.
            if (!VpnRelay.LooksLikeWireGuard(buffer.AsSpan(0, received.ReceivedBytes)))
                continue;
            _wireGuard = (IPEndPoint)received.RemoteEndPoint;
            if (received.ReceivedBytes > VpnRelay.MaxMessage)
                continue;
            if (_webSocket is not { } ws)
            {
                Hold(buffer, received.ReceivedBytes); // WebSocket non ancora aperto (o in riapertura): si scarta
                continue;
            }
            try
            {
                await ws.SendAsync(buffer.AsMemory(0, received.ReceivedBytes), WebSocketMessageType.Binary, true, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                // il WebSocket è caduto: se ne accorge il ciclo che lo riceve e lo riapre; il datagramma si perde
                Hold(buffer, received.ReceivedBytes);
            }
        }
    }

    /// <summary>
    /// Apre il WebSocket, porta i messaggi a WireGuard e, se cade (o non si apre), lo riapre dopo 1, 2, 5, poi 15 s. Il
    /// ritardo torna a 1 s solo dopo una connessione utile (<see cref="VpnRelay.UsefulAfter"/>): un firewall che lascia
    /// passare TLS e upgrade e poi taglia non fa riaprire il ponte ogni secondo. Nel registro: la prima apertura, il primo
    /// problema di una serie, una riga quando si arriva a 15 s e «riaperto» quando torna a funzionare.
    /// </summary>
    private async Task WebSocketLoopAsync(Uri address, SocketsHttpHandler handler, Socket udp, CancellationToken ct)
    {
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        int failures = 0;      // tentativi di fila senza una connessione utile (non aperta, o aperta e caduta subito)
        bool everOpen = false;
        bool announce = false; // un problema è nel registro: quando torna a funzionare si scrive «riaperto»

        void Failed(string line)
        {
            failures++;
            if (failures == 1)
            {
                Log(line);
                announce = true;
            }
            else if (failures == VpnRelay.ReconnectDelays.Count)
                Log("Collegamento via HTTPS ancora non utilizzabile: riprovo ogni 15 secondi e lo riscrivo solo quando funziona.");
        }

        void Useful()
        {
            if (announce)
                Log("Collegamento via HTTPS riaperto.");
            announce = false;
            failures = 0;
        }

        while (!ct.IsCancellationRequested)
        {
            if (failures > 0 && !await DelayAsync(VpnRelay.ReconnectDelay(failures), ct))
                return;
            var ws = new ClientWebSocket();
            ws.Options.AddSubProtocol(VpnRelay.SubProtocol);
            ws.Options.CollectHttpResponseDetails = true;
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(ConnectTimeout);
                await ws.ConnectAsync(address, invoker, connectCts.Token);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                ws.Dispose();
                return;
            }
            catch (Exception ex)
            {
                var status = ws.HttpStatusCode;
                ws.Dispose();
                if (VpnRelay.IsMissingOnServer(status))
                {
                    _missingStatus = (int)status; // lo scrive nel registro il servizio, una volta sola
                    return;
                }
                Failed($"Collegamento via HTTPS non riuscito ({Explain(ex, status)}): riprovo da solo.");
                continue;
            }

            if (!everOpen)
            {
                Log($"Collegamento via HTTPS aperto ({address.Authority}).");
                announce = false;
            }
            everOpen = true;
            await SendHeldInitiationAsync(ws, ct);
            _webSocket = ws;
            long opened = Stopwatch.GetTimestamp();
            bool gotMessage = false;
            string reason;
            try
            {
                reason = await ReceiveLoopAsync(ws, udp, () =>
                {
                    if (gotMessage)
                        return;
                    gotMessage = true; // il server ha portato un datagramma: la strada funziona
                    Useful();
                }, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                reason = Explain(ex, null); // qualunque guasto: si riapre, il ponte non deve fermarsi da solo
            }
            finally
            {
                _webSocket = null;
                ws.Abort();
                ws.Dispose();
            }
            if (ct.IsCancellationRequested)
                return;
            if (!gotMessage && Stopwatch.GetElapsedTime(opened) >= VpnRelay.UsefulAfter)
                Useful();      // rimasta aperta abbastanza: contava anche senza messaggi
            Failed($"Collegamento via HTTPS caduto ({reason}): lo riapro.");
        }
    }

    /// <summary>
    /// WebSocket → WireGuard, finché il server non chiude. <paramref name="onMessage"/> a ogni messaggio binario del server.
    /// Restituisce il motivo della chiusura.
    /// </summary>
    private async Task<string> ReceiveLoopAsync(ClientWebSocket ws, Socket udp, Action onMessage, CancellationToken ct)
    {
        var buffer = new byte[VpnRelay.MaxMessage];
        while (true)
        {
            int length = 0;
            bool tooBig = false;
            ValueWebSocketReceiveResult r;
            do
            {
                if (length == buffer.Length)
                {
                    tooBig = true; // più di 2048 byte: non è un datagramma di WireGuard, si scarta
                    length = 0;
                }
                r = await ws.ReceiveAsync(buffer.AsMemory(length), ct);
                length += r.Count;
            }
            while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);
            if (r.MessageType == WebSocketMessageType.Close)
                return "chiuso dal server";
            if (r.MessageType != WebSocketMessageType.Binary || tooBig || length == 0)
                continue; // testo: si ignora
            onMessage();
            if (_wireGuard is not { } wireGuard)
                continue; // WireGuard non ha ancora scritto: non si sa a chi darlo
            try
            {
                await udp.SendToAsync(buffer.AsMemory(0, length), SocketFlags.None, wireGuard, ct);
            }
            catch (SocketException)
            {
                // WireGuard non c'è (adattatore appena spento): il datagramma si perde
            }
        }
    }

    /// <summary>
    /// Tiene da parte un datagramma scartato se è l'inizio di un handshake (tipo 1): WireGuard-NT lo manda appena acceso,
    /// prima che il WebSocket sia aperto, e senza di lui si aspetterebbero i 5 s della sua ritrasmissione.
    /// </summary>
    private void Hold(byte[] buffer, int length)
    {
        if (buffer[0] == 1)
            Volatile.Write(ref _heldInitiation, new HeldInitiation(buffer.AsSpan(0, length).ToArray(), Stopwatch.GetTimestamp()));
    }

    /// <summary>
    /// Appena il WebSocket si apre (e prima che il ciclo UDP lo usi: due invii insieme non sono permessi) manda l'inizio di
    /// handshake tenuto da parte, se ha meno di <see cref="VpnRelay.HeldInitiationMaxAge"/>; più vecchio, WireGuard ne ha già
    /// mandato un altro.
    /// </summary>
    private async Task SendHeldInitiationAsync(ClientWebSocket ws, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _heldInitiation, null) is not { } held
            || Stopwatch.GetElapsedTime(held.At) >= VpnRelay.HeldInitiationMaxAge)
            return;
        await SendHeldAsync(ws, held.Data, ct);
    }

    /// <summary>
    /// Manda il datagramma tenuto da parte. Il WebSocket qui non è ancora del ciclo che lo chiude: se il ponte si spegne
    /// durante l'invio (annullato) va chiuso prima di rilanciare, se no resterebbe aperto. Se è già caduto non serve fare
    /// niente: se ne accorge il ciclo che lo riceve.
    /// </summary>
    internal static async Task SendHeldAsync(WebSocket ws, byte[] data, CancellationToken ct)
    {
        try
        {
            await ws.SendAsync(data, WebSocketMessageType.Binary, true, ct);
        }
        catch (OperationCanceledException)
        {
            ws.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static string Explain(Exception ex, HttpStatusCode? status)
    {
        if (status is { } code && code != HttpStatusCode.SwitchingProtocols && code != 0)
            return $"risposta HTTP {(int)code}";
        var inner = ex;
        while (inner.InnerException is not null)
            inner = inner.InnerException;
        return inner is OperationCanceledException ? "tempo scaduto" : inner.Message;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task?[] loops;
        lock (_gate)
        {
            cts = _cts;
            if (cts is null)
                return;
            _cts = null;
            loops = [_udpLoop, _webSocketLoop];
        }
        cts.Cancel();
        _webSocket?.Abort();
        _udp?.Dispose();
        try
        {
            Task.WaitAll(loops.OfType<Task>().ToArray(), TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
        _webSocket = null;
        _handler?.Dispose();
        cts.Dispose();
    }
}
