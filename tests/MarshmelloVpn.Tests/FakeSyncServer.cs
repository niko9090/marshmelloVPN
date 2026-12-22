using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Server finto in-process con la sola parte del contratto rdpm-sync che usa il client VPN (docs/contratto-marshmellovpn.md):
/// <c>POST /v1/register</c>, <c>/v1/login</c>, <c>/v1/logout</c>, <c>/v1/vpn/devices</c>, <c>GET /v1/vpn/overview</c>. Il server
/// vero sta nel repository RdpManager (server/rdpm-sync); qui servono solo le risposte e i codici di errore del contratto.
/// Per le prove della riconferma ci sono anche le azioni della plancia web (sposta, rinomina, togli), i peer messi a mano e
/// i guasti (503, server giù, token scaduti).
/// </summary>
public sealed partial class FakeSyncServer : IAsyncDisposable
{
    public sealed record Peer(string Account, string Name, string PublicKey, string Address);

    /// <summary>Una richiesta arrivata: metodo, percorso, esito e corpo (JSON, vuoto se non c'era).</summary>
    public sealed record Request(string Method, string Path, int Status, string Body);

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _tokens = [];
    private readonly List<Peer> _peers = [];
    private readonly List<Peer> _manual = [];
    private readonly List<Request> _requests = [];
    private readonly WebApplication _app;

    /// <summary>Codice di registrazione richiesto (null = registrazione aperta).</summary>
    public string? RegistrationCode { get; init; }
    public string ServerPublicKey { get; init; } = "";
    public string Endpoint { get; init; } = "vpn.example.com:51820";
    public string LanEndpoint { get; init; } = "";
    public string Dns { get; init; } = "";

    public string Url { get; private set; } = "";

    public IReadOnlyList<Peer> Peers
    {
        get { lock (_lock) return _peers.ToList(); }
    }

    /// <summary>Tutte le richieste arrivate, in ordine.</summary>
    public IReadOnlyList<Request> Requests
    {
        get { lock (_lock) return _requests.ToList(); }
    }

    /// <summary>Le richieste a <c>POST /v1/vpn/devices</c> e le risposte.</summary>
    public IReadOnlyList<Request> DeviceRequests => Requests.Where(r => r.Method == "POST" && r.Path == "/v1/vpn/devices").ToList();

    /// <summary>Gli accessi (<c>POST /v1/login</c>) riusciti.</summary>
    public int Logins => Requests.Count(r => r.Path == "/v1/login" && r.Status == 200);

    /// <summary><c>POST /v1/vpn/devices</c> risponde con questo errore (null = normale).</summary>
    public (HttpStatusCode Status, string Code)? DevicesFailure { get; set; }

    /// <summary><c>POST /v1/vpn/devices</c> risponde sempre 401, anche con un token appena preso.</summary>
    public bool DevicesAlwaysUnauthorized { get; set; }

    /// <summary>Il server è giù: ogni connessione si chiude senza risposta.</summary>
    public bool Down { get; set; }

    /// <summary>Tutti i token scadono (come dopo un riavvio del server o un cambio di password).</summary>
    public void ExpireTokens()
    {
        lock (_lock) _tokens.Clear();
    }

    /// <summary>Plancia: nuovo indirizzo per un PC (10.66.0.N/32).</summary>
    public void SetAddress(string name, string address) => Change(name, p => p with { Address = address });

    /// <summary>Plancia: nuovo nome per un PC.</summary>
    public void Rename(string name, string newName) => Change(name, p => p with { Name = newName });

    /// <summary>Plancia o scadenza: il PC sparisce dalla rete (riga e peer tolti, indirizzo di nuovo libero).</summary>
    public void Remove(string name)
    {
        lock (_lock) _peers.RemoveAll(p => p.Name == name);
    }

    /// <summary>Un PC già registrato direttamente (anche in un altro account).</summary>
    public void AddPeer(Peer peer)
    {
        lock (_lock) _peers.Add(peer);
    }

    /// <summary>Un peer messo a mano in wg0.conf, fuori dal blocco gestito: nell'elenco con l'id <c>wg-…</c> e senza account.</summary>
    public void AddManualPeer(string name, string publicKey, string address)
    {
        lock (_lock) _manual.Add(new Peer("", name, publicKey, address));
    }

    /// <summary>Il peer messo a mano tolto da wg0.conf.</summary>
    public void RemoveManual(string name)
    {
        lock (_lock) _manual.RemoveAll(p => p.Name == name);
    }

    private void Change(string name, Func<Peer, Peer> change)
    {
        lock (_lock)
        {
            int i = _peers.FindIndex(p => p.Name == name);
            if (i < 0)
                throw new InvalidOperationException("PC non trovato: " + name);
            _peers[i] = change(_peers[i]);
        }
    }

    public FakeSyncServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Use(async (ctx, next) =>
        {
            if (Down)
            {
                ctx.Abort();
                return;
            }
            string body = "";
            if (ctx.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                // nel registro solo i corpi JSON: i pezzi dei file sono byte
                ctx.Request.EnableBuffering();
                using (var reader = new StreamReader(ctx.Request.Body, leaveOpen: true))
                    body = await reader.ReadToEndAsync();
                ctx.Request.Body.Position = 0;
            }
            Interlocked.Increment(ref _active);
            try
            {
                await next(ctx);
                lock (_lock) _requests.Add(new Request(ctx.Request.Method, ctx.Request.Path.Value ?? "", ctx.Response.StatusCode, body));
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        });
        _app.MapPost("/v1/register", Register);
        _app.MapPost("/v1/login", Login);
        _app.MapPost("/v1/logout", (HttpRequest req) =>
        {
            lock (_lock) _tokens.Remove(Bearer(req) ?? "");
            return Results.NoContent();
        });
        _app.MapPost("/v1/vpn/devices", Devices);
        _app.MapGet("/v1/vpn/overview", Overview);
        _app.MapGet("/v1/vpn/devices", AccountDevices);
        MapFiles();
        MapWeb();
    }

    public async Task<FakeSyncServer> StartAsync()
    {
        await _app.StartAsync();
        Url = _app.Urls.First();
        return this;
    }

    private static IResult Error(HttpStatusCode status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: (int)status);

    private static async Task<JsonElement> Body(HttpRequest req) => await JsonSerializer.DeserializeAsync<JsonElement>(req.Body);

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string? Bearer(HttpRequest req)
    {
        var h = req.Headers.Authorization.ToString();
        return h.StartsWith("Bearer ", StringComparison.Ordinal) ? h[7..] : null;
    }

    private async Task<IResult> Register(HttpRequest req)
    {
        var body = await Body(req);
        var user = Str(body, "username");
        var secret = Str(body, "password");
        if (RegistrationCode is not null && Str(body, "registrationCode") != RegistrationCode)
            return Error(HttpStatusCode.Forbidden, "invalid_registration_code", "Codice di registrazione mancante o sbagliato.");
        if (user.Length is < 3 or > 64)
            return Error(HttpStatusCode.BadRequest, "invalid_username", "Nome utente non valido.");
        if (secret.Length is < 16 or > 256)
            return Error(HttpStatusCode.BadRequest, "invalid_password", "Segreto di accesso non valido.");
        lock (_lock)
        {
            if (_accounts.ContainsKey(user))
                return Error(HttpStatusCode.Conflict, "account_exists", "L'account esiste già.");
            _accounts[user] = secret;
        }
        return Results.Json(new { username = user }, statusCode: 201);
    }

    private async Task<IResult> Login(HttpRequest req)
    {
        var body = await Body(req);
        var user = Str(body, "username");
        lock (_lock)
        {
            if (!_accounts.TryGetValue(user, out var secret) || secret != Str(body, "password"))
                return Error(HttpStatusCode.Unauthorized, "invalid_credentials", "Utente o password sbagliati.");
            var token = "rdpm_" + Guid.NewGuid().ToString("N");
            _tokens[token] = user;
            return Results.Json(new { token, tokenType = "Bearer", username = user });
        }
    }

    private async Task<IResult> Devices(HttpRequest req)
    {
        string? account;
        lock (_lock) account = _tokens.GetValueOrDefault(Bearer(req) ?? "");
        if (account is null || DevicesAlwaysUnauthorized)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        if (DevicesFailure is { } failure)
            return Error(failure.Status, failure.Code, "Errore finto del server.");
        var body = await Body(req);
        var name = Str(body, "name");
        var key = Str(body, "publicKey");
        var wanted = Str(body, "address");
        if (name.Length is 0 or > 64)
            return Error(HttpStatusCode.BadRequest, "invalid_name", "Nome del PC non valido.");
        if (key.Length != 44)
            return Error(HttpStatusCode.BadRequest, "invalid_public_key", "Chiave pubblica non valida.");
        Peer peer;
        int status;
        lock (_lock)
        {
            // come rdpm-sync: prima la chiave (stesso PC: stessa risposta; di un altro account: 409), poi il nome
            // (stesso nome, chiave nuova: PC reinstallato), altrimenti un PC nuovo
            var byKey = _peers.FindIndex(p => p.PublicKey == key);
            var byName = _peers.FindIndex(p => p.Account.Equals(account, StringComparison.OrdinalIgnoreCase) && p.Name == name);
            if (byKey >= 0)
            {
                if (!_peers[byKey].Account.Equals(account, StringComparison.OrdinalIgnoreCase))
                    return Error(HttpStatusCode.Conflict, "key_in_use", "Chiave di un altro account.");
                peer = _peers[byKey];
                status = 200;
            }
            else if (byName >= 0)
            {
                peer = _peers[byName] with { PublicKey = key }; // stesso nome: stesso indirizzo, chiave sostituita
                _peers[byName] = peer;
                status = 200;
            }
            else
            {
                peer = new Peer(account, name, key, FreeAddress(wanted));
                _peers.Add(peer);
                status = 201;
            }
        }
        return Results.Json(new
        {
            name = peer.Name, address = peer.Address, serverPublicKey = ServerPublicKey, endpoint = Endpoint,
            allowedIPs = "10.66.0.0/24", dns = Dns, persistentKeepalive = 25, lanEndpoint = LanEndpoint,
        }, statusCode: status);
    }

    /// <summary>L'indirizzo chiesto (10.66.0.N o 10.66.0.N/32, N da 2 a 254) se è libero, altrimenti il primo libero.</summary>
    private string FreeAddress(string wanted)
    {
        var used = _peers.Concat(_manual).Select(p => p.Address.Split('/')[0]).ToHashSet();
        var ip = wanted.Split('/')[0];
        if (ip.StartsWith("10.66.0.", StringComparison.Ordinal) && int.TryParse(ip[8..], out int n) && n is >= 2 and <= 254
            && !used.Contains(ip))
            return ip + "/32";
        for (int i = 2; i <= 254; i++)
            if (!used.Contains($"10.66.0.{i}"))
                return $"10.66.0.{i}/32";
        throw new InvalidOperationException("rete piena");
    }

    /// <summary><c>GET /v1/vpn/devices</c>: i PC dell'account del token, con la chiave pubblica (come il server vero).</summary>
    private IResult AccountDevices(HttpRequest req)
    {
        string? account;
        lock (_lock) account = _tokens.GetValueOrDefault(Bearer(req) ?? "");
        if (account is null)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        lock (_lock)
            return Results.Json(_peers.Where(p => p.Account == account)
                .Select(p => new { name = p.Name, address = p.Address.Split('/')[0], publicKey = p.PublicKey, createdUtc = DateTime.UtcNow })
                .ToList());
    }

    private IResult Overview(HttpRequest req)
    {
        string? account;
        lock (_lock) account = _tokens.GetValueOrDefault(Bearer(req) ?? "");
        if (account is null)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        lock (_lock)
        {
            var devices = _peers.Select((p, i) => new
                {
                    name = p.Name, address = p.Address.Split('/')[0], connected = true, lastContact = (DateTimeOffset?)null,
                    deviceId = "dev-" + (i + 1), owner = p.Account,
                })
                .Concat(_manual.Select(m => new
                {
                    name = m.Name, address = m.Address.Split('/')[0], connected = true, lastContact = (DateTimeOffset?)null,
                    deviceId = MarshmelloVpn.Core.VpnReconfirm.ManualDeviceId(m.PublicKey), owner = "",
                }))
                .ToList();
            return Results.Json(new { network = "10.66.0.0/24", lanEndpoint = LanEndpoint, devices });
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
