using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MarshmelloVpn.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Relay finto in-process, come quello di rdpm-sync (protocollo relay 1): WebSocket su HTTPS con un certificato
/// autofirmato e senza il nome giusto, sottoprotocollo obbligatorio, e per ogni connessione un socket UDP verso un
/// «WireGuard del server» finto. Nessuna rete vera: tutto su 127.0.0.1.
/// </summary>
internal sealed class FakeRelayServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly X509Certificate2 _cert;
    private int _connections;

    /// <summary>Dove il relay consegna i datagrammi (il WireGuard del server, finto).</summary>
    public required IPEndPoint WireGuard { get; init; }
    /// <summary>Risposta HTTP al posto del WebSocket (404, 426, 503…), per i server senza relay o con problemi.</summary>
    public int? StatusInstead { get; set; }
    /// <summary>Chiude subito, appena aperte, le prime N connessioni (WebSocket che cade; int.MaxValue = tutte).</summary>
    public int CloseFirst { get; init; }
    /// <summary>Chiude la connessione subito dopo aver portato al client un datagramma (connessione utile che poi cade).</summary>
    public bool CloseAfterReply { get; init; }
    /// <summary>Prima di ogni datagramma manda anche un messaggio di testo (il client lo deve ignorare).</summary>
    public bool TextBeforeEach { get; init; }

    public int Connections => Volatile.Read(ref _connections);
    public int Port { get; private set; }
    public string? SniSeen { get; private set; }
    public string? HostSeen { get; private set; }
    public string? ProtocolsSeen { get; private set; }

    public FakeRelayServer()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=certificato-di-prova", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _cert = new X509Certificate2(selfSigned.Export(X509ContentType.Pfx)); // con la chiave utilizzabile da SChannel

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(new HttpsConnectionAdapterOptions
        {
            ServerCertificateSelector = (_, name) =>
            {
                SniSeen = name;
                return _cert;
            },
        })));
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map(VpnRelay.PathOnServer, Relay);
    }

    public async Task<FakeRelayServer> StartAsync()
    {
        await _app.StartAsync();
        Port = new Uri(_app.Urls.First()).Port;
        return this;
    }

    private async Task Relay(HttpContext ctx)
    {
        int number = Interlocked.Increment(ref _connections);
        HostSeen = ctx.Request.Host.Value;
        ProtocolsSeen = string.Join(",", ctx.WebSockets.WebSocketRequestedProtocols);
        if (StatusInstead is int status)
        {
            ctx.Response.StatusCode = status;
            return;
        }
        if (!ctx.WebSockets.IsWebSocketRequest || !ctx.WebSockets.WebSocketRequestedProtocols.Contains(VpnRelay.SubProtocol))
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync(VpnRelay.SubProtocol);
        var ct = ctx.RequestAborted;
        if (number <= CloseFirst)
        {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "prova", ct);
            return;
        }
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Connect(WireGuard);
        var toClient = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await udp.ReceiveAsync(ct);
                if (TextBeforeEach)
                    await ws.SendAsync(Encoding.UTF8.GetBytes("rumore"), WebSocketMessageType.Text, true, ct);
                await ws.SendAsync(r.Buffer, WebSocketMessageType.Binary, true, ct);
                if (CloseAfterReply)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "prova", ct);
                    return;
                }
            }
        }, ct);
        var buffer = new byte[4096];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                    break;
                if (r.MessageType == WebSocketMessageType.Binary)
                    await udp.SendAsync(buffer.AsMemory(0, r.Count), ct);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _cert.Dispose();
    }
}

public sealed class ViaHttpsPonteTests : IAsyncLifetime
{
    private const string FakeHost = "relay.prova.invalid"; // un nome che non si risolve: il ponte va all'indirizzo dato
    private readonly UdpClient _serverWg = new(new IPEndPoint(IPAddress.Loopback, 0)); // il WireGuard del server
    private readonly UdpClient _clientWg = new(new IPEndPoint(IPAddress.Loopback, 0)); // il WireGuard di questo PC
    private readonly List<string> _log = [];
    private FakeRelayServer? _relay;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _serverWg.Dispose();
        _clientWg.Dispose();
        if (_relay is not null)
            await _relay.DisposeAsync();
    }

    private IPEndPoint ServerWg => (IPEndPoint)_serverWg.Client.LocalEndPoint!;

    private async Task<FakeRelayServer> StartRelay(int closeFirst = 0, bool textBeforeEach = false, int? status = null, bool closeAfterReply = false)
        => _relay = await new FakeRelayServer
        {
            WireGuard = ServerWg, CloseFirst = closeFirst, TextBeforeEach = textBeforeEach, StatusInstead = status, CloseAfterReply = closeAfterReply,
        }.StartAsync();

    private Uri Address(FakeRelayServer relay) => new($"wss://{FakeHost}:{relay.Port}{VpnRelay.PathOnServer}");

    private VpnRelayBridge NewBridge() => new(line => { lock (_log) _log.Add(line); }, useSystemProxy: false);

    private static async Task Until(Func<bool> condition, int milliseconds = 10_000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > end)
                throw new TimeoutException("La condizione non si è avverata in tempo.");
            await Task.Delay(20);
        }
    }

    private static async Task<UdpReceiveResult> Receive(UdpClient udp, int milliseconds = 5000)
    {
        using var cts = new CancellationTokenSource(milliseconds);
        return await udp.ReceiveAsync(cts.Token);
    }

    /// <summary>Un datagramma con l'aspetto di WireGuard (tipo 4, dati; tre byte a zero; almeno 32 byte) che porta <paramref name="text"/>.</summary>
    internal static byte[] Wg(string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        var packet = new byte[Math.Max(32, 16 + body.Length)];
        packet[0] = 4;
        body.CopyTo(packet, 16);
        return packet;
    }

    internal static string Text(byte[] packet) => Encoding.UTF8.GetString(packet, 16, packet.Length - 16).TrimEnd((char)0);

    /// <summary>Un giro completo: dal WireGuard di questo PC al server e ritorno, passando dal ponte.</summary>
    private async Task RoundTrip(IPEndPoint bridge, string text)
    {
        await _clientWg.SendAsync(Wg(text), bridge);
        var atServer = await Receive(_serverWg);
        Assert.Equal(text, Text(atServer.Buffer));
        await _serverWg.SendAsync(Wg("risposta a " + text), atServer.RemoteEndPoint);
        var back = await Receive(_clientWg);
        Assert.Equal("risposta a " + text, Text(back.Buffer));
        Assert.Equal(bridge, back.RemoteEndPoint); // risponde dalla porta che WireGuard ha come endpoint
    }

    [Fact]
    public async Task Ponte_PortaIDatagrammiNeiDueSensi_SenzaControllareIlCertificato_ColNomeDelServer()
    {
        var relay = await StartRelay();
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        Assert.Equal(IPAddress.Loopback, local.Address);
        Assert.NotEqual(0, local.Port);
        await Until(() => bridge.Connected);

        await RoundTrip(local, "pacchetto-1");
        await RoundTrip(local, "pacchetto-2");

        Assert.Equal(FakeHost, relay.SniSeen);                 // il nome va nel TLS…
        Assert.Equal($"{FakeHost}:{relay.Port}", relay.HostSeen); // …e nell'Host, anche andando all'indirizzo dato
        Assert.Equal(VpnRelay.SubProtocol, relay.ProtocolsSeen);
        Assert.Null(bridge.RelayMissingStatus);
        Assert.Equal(1, relay.Connections);
    }

    [Fact]
    public async Task Ponte_IMessaggiDiTestoSiIgnorano()
    {
        var relay = await StartRelay(textBeforeEach: true);
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => bridge.Connected);
        await RoundTrip(local, "con-rumore");
        await RoundTrip(local, "ancora");
    }

    [Fact]
    public async Task Ponte_UnAltroProgrammaSu127_NonCambiaIlMittente_EIlSuoDatagrammaNonVaAlServer()
    {
        var relay = await StartRelay();
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => bridge.Connected);
        await RoundTrip(local, "primo");

        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await other.SendAsync(Encoding.UTF8.GetBytes("non sono WireGuard, ma sono lungo più di 32 byte"), local);
        var corto = Wg("x")[..31];
        await other.SendAsync(corto, local);
        await _clientWg.SendAsync(Wg("dopo"), local);
        var atServer = await Receive(_serverWg);
        Assert.Equal("dopo", Text(atServer.Buffer)); // gli altri due non sono arrivati al server

        await _serverWg.SendAsync(Wg("risposta"), atServer.RemoteEndPoint);
        var back = await Receive(_clientWg);         // la risposta va ancora a WireGuard, non all'altro programma
        Assert.Equal("risposta", Text(back.Buffer));
        Assert.Equal(0, other.Available);
    }

    [Fact]
    public async Task Ponte_PrimoHandshakeArrivatoPrimaDelWebSocket_SiMandaAppenaSiApre()
    {
        // WireGuard-NT manda l'inizio dell'handshake appena acceso, prima che il WebSocket sia aperto: senza tenerlo da parte
        // si aspetterebbero i 5 s della ritrasmissione
        var relay = await StartRelay(status: 503); // il primo tentativo non si apre
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        await _clientWg.SendAsync(Wg("dati-scartati"), local); // tipo 4: si scarta e basta
        var init = Wg("inizio-handshake");
        init[0] = 1;
        await _clientWg.SendAsync(init, local);
        await Until(() => relay.Connections >= 1);
        relay.StatusInstead = null;               // il secondo tentativo (dopo 1 s) si apre
        var atServer = await Receive(_serverWg);
        Assert.Equal(1, atServer.Buffer[0]);
        Assert.Equal("inizio-handshake", Text(atServer.Buffer));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Receive(_serverWg, 500)); // nient'altro
    }

    [Fact]
    public async Task Ponte_HandshakeTenutoDaParte_SePiuVecchioDiCinqueSecondiNonSiManda()
    {
        var relay = await StartRelay(status: 503);
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        var init = Wg("vecchio");
        init[0] = 1;
        await _clientWg.SendAsync(init, local);
        await Task.Delay(5300);                   // tentativi a 0, 1 e 3 s falliti; il prossimo a 8 s
        relay.StatusInstead = null;
        await Until(() => bridge.Connected, 10_000);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Receive(_serverWg, 700)); // WireGuard ne avrà già mandato un altro
    }

    [Fact]
    public async Task Ponte_IndirizzoNonValido_NonApreNiente_EIlPonteRestaUtilizzabile()
    {
        var relay = await StartRelay();
        using var bridge = NewBridge();
        Assert.Throws<ArgumentException>(() => bridge.Start(new Uri("relativo", UriKind.Relative), IPAddress.Loopback));
        Assert.Throws<ArgumentException>(() => bridge.Start(new Uri("https://relay.prova.invalid/"), IPAddress.Loopback));
        var local = bridge.Start(Address(relay), IPAddress.Loopback); // niente rimasto a metà: si apre normalmente
        await Until(() => bridge.Connected);
        await RoundTrip(local, "dopo-gli-errori");
    }

    [Fact]
    public async Task Ponte_ReteDiSicurezza_UnErroreInattesoNelCicloSiScriveEIlCicloRiparte()
    {
        int runs = 0;
        var log = new List<string>();
        await VpnRelayBridge.RunGuardedAsync("prova", _ => ++runs == 1 ? throw new InvalidOperationException("guasto di prova") : Task.CompletedTask,
            log.Add, CancellationToken.None);
        Assert.Equal(2, runs);                   // ripartito dopo l'errore, poi finito da sé
        Assert.Single(log, l => l.Contains("guasto di prova"));

        using var cts = new CancellationTokenSource(300);
        await VpnRelayBridge.RunGuardedAsync("prova", _ => throw new InvalidOperationException("sempre"), _ => { }, cts.Token); // finisce col ponte chiuso
    }

    [Fact]
    public async Task Ponte_WebSocketCaduto_SiRiapreDaSoloDopoUnSecondo()
    {
        var relay = await StartRelay(closeFirst: 1);
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => relay.Connections >= 2 && bridge.Connected);
        await RoundTrip(local, "dopo-la-caduta");
        lock (_log)
            Assert.Contains(_log, l => l.Contains("caduto"));
    }

    [Fact]
    public async Task Ponte_ApertoMaTagliatoSubito_RiprovaDopo1_2_5_15Secondi_ESenzaRiempireIlRegistro()
    {
        // il firewall lascia passare TLS e upgrade e poi taglia: la connessione non è mai utile
        var relay = await StartRelay(closeFirst: int.MaxValue);
        using var bridge = NewBridge();
        var started = DateTime.UtcNow;
        bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => { lock (_log) return _log.Any(l => l.Contains("ogni 15 secondi")); }, 20_000);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(7.5)); // 1 + 2 + 5 s fra i quattro tentativi
        Assert.Equal(4, relay.Connections);
        lock (_log)
        {
            Assert.Equal(3, _log.Count);         // aperto, caduto, «riprovo ogni 15 secondi»: poi niente
            Assert.Single(_log, l => l.Contains("aperto"));
            Assert.Single(_log, l => l.Contains("caduto"));
        }
    }

    [Fact]
    public async Task Ponte_ConnessioneUtileCheCade_SiRiapreSempreDopoUnSecondo()
    {
        var relay = await StartRelay(closeAfterReply: true); // ogni connessione porta una risposta e poi cade
        using var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        for (int i = 1; i <= 4; i++)
        {
            int expected = i;
            await Until(() => relay.Connections == expected && bridge.Connected, 3000); // con 1, 2, 5 s il terzo giro non ci starebbe
            await RoundTrip(local, "giro-" + i);
        }
        lock (_log)
            Assert.Contains(_log, l => l.Contains("riaperto"));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(426)]
    [InlineData(400)]
    public async Task Ponte_ServerSenzaRelay_LoDice_ENonRiprova(int status)
    {
        var relay = await StartRelay(status: status);
        using var bridge = NewBridge();
        bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => bridge.RelayMissingStatus is not null);
        Assert.Equal((HttpStatusCode)status, bridge.RelayMissingStatus);
        await Task.Delay(1500); // un nuovo tentativo partirebbe dopo 1 s
        Assert.Equal(1, relay.Connections);
        Assert.False(bridge.Connected);
    }

    [Fact]
    public async Task Ponte_ServerCheRispondeConUnErrore_RiprovaComeUnGuasto()
    {
        var relay = await StartRelay(status: 503); // VPN spenta sul server
        using var bridge = NewBridge();
        bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => relay.Connections >= 2);
        Assert.Null(bridge.RelayMissingStatus);
        relay.StatusInstead = null;               // il server torna: il ponte si apre da solo
        await Until(() => bridge.Connected, 15_000);
        lock (_log)
            Assert.Single(_log, l => l.Contains("non riuscito")); // un tentativo fallito si scrive una volta sola
    }

    [Fact]
    public async Task Ponte_Chiuso_LiberaLaPortaEIlWebSocket()
    {
        var relay = await StartRelay();
        var bridge = NewBridge();
        var local = bridge.Start(Address(relay), IPAddress.Loopback);
        await Until(() => bridge.Connected);
        bridge.Dispose();
        Assert.False(bridge.Connected);
        using var again = new UdpClient(local); // la porta è di nuovo libera
        bridge.Dispose();                       // una seconda chiusura non fa danni
    }

    [Fact]
    public void Ponte_UsaIlProxyDiSistema_ENonControllaIlCertificato()
    {
        using var handler = VpnRelayBridge.CreateHandler("server.example.com", null, useSystemProxy: true);
        Assert.True(handler.UseProxy);
        Assert.Same(HttpClient.DefaultProxy, handler.Proxy);
        var callback = handler.SslOptions.RemoteCertificateValidationCallback!;
        Assert.True(callback(this, null, null, System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch
                                              | System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Null(handler.ConnectCallback); // senza indirizzo risolto si va al nome
        using var noProxy = VpnRelayBridge.CreateHandler("server.example.com", IPAddress.Loopback, useSystemProxy: false);
        Assert.False(noProxy.UseProxy);
        Assert.NotNull(noProxy.ConnectCallback);
    }
}

/// <summary>L'inizio di handshake tenuto da parte, mandato appena il WebSocket si apre.</summary>
public sealed class ViaHttpsInizioTenutoDaParteTests
{
    /// <summary>WebSocket finto: l'invio fallisce con l'eccezione data.</summary>
    private sealed class FailingWebSocket(Exception error) : WebSocket
    {
        public bool Disposed;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => VpnRelay.SubProtocol;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => Disposed = true;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.FromException(error);
    }

    [Fact]
    public async Task PonteSpentoDuranteLInvio_IlWebSocketSiChiude_EIlCicloFinisce()
    {
        // il WebSocket non è ancora del ciclo che lo chiuderebbe: se l'invio viene annullato va chiuso qui
        var ws = new FailingWebSocket(new OperationCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VpnRelayBridge.SendHeldAsync(ws, [1, 0, 0, 0], CancellationToken.None));
        Assert.True(ws.Disposed);
    }

    [Fact]
    public async Task WebSocketGiaCaduto_NessunErrore_LoChiudeIlCicloCheRiceve()
    {
        var ws = new FailingWebSocket(new WebSocketException("caduto"));
        await VpnRelayBridge.SendHeldAsync(ws, [1, 0, 0, 0], CancellationToken.None);
        Assert.False(ws.Disposed);
    }
}
