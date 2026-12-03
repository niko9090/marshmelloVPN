using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Server finto in-process con la sola parte del contratto rdpm-sync che usa il client VPN (docs/contratto-marshmellovpn.md):
/// <c>POST /v1/register</c>, <c>/v1/login</c>, <c>/v1/logout</c>, <c>/v1/vpn/devices</c>. Il server vero sta nel repository
/// RdpManager (server/rdpm-sync); qui servono solo le risposte e i codici di errore del contratto.
/// </summary>
public sealed class FakeSyncServer : IAsyncDisposable
{
    public sealed record Peer(string Account, string Name, string PublicKey, string Address);

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _accounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _tokens = [];
    private readonly List<Peer> _peers = [];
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

    public FakeSyncServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapPost("/v1/register", Register);
        _app.MapPost("/v1/login", Login);
        _app.MapPost("/v1/logout", (HttpRequest req) =>
        {
            lock (_lock) _tokens.Remove(Bearer(req) ?? "");
            return Results.NoContent();
        });
        _app.MapPost("/v1/vpn/devices", Devices);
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
        if (account is null)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        var body = await Body(req);
        var name = Str(body, "name");
        var key = Str(body, "publicKey");
        if (name.Length is 0 or > 64)
            return Error(HttpStatusCode.BadRequest, "invalid_name", "Nome del PC non valido.");
        if (key.Length != 44)
            return Error(HttpStatusCode.BadRequest, "invalid_public_key", "Chiave pubblica non valida.");
        Peer peer;
        int status;
        lock (_lock)
        {
            if (_peers.FirstOrDefault(p => p.PublicKey == key && !p.Account.Equals(account, StringComparison.OrdinalIgnoreCase)) is not null)
                return Error(HttpStatusCode.Conflict, "key_in_use", "Chiave di un altro account.");
            var existing = _peers.FindIndex(p => p.Account.Equals(account, StringComparison.OrdinalIgnoreCase) && p.Name == name);
            if (existing >= 0)
            {
                peer = _peers[existing] with { PublicKey = key }; // stesso nome: stesso indirizzo, chiave sostituita
                _peers[existing] = peer;
                status = 200;
            }
            else
            {
                peer = new Peer(account, name, key, $"10.66.0.{_peers.Count + 2}/32");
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

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
