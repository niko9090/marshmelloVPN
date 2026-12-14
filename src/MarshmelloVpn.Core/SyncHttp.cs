using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>Il server ha risposto con un errore del contratto (<c>Code</c> è il codice, mai il testo, a decidere).</summary>
public sealed class SyncServerException(HttpStatusCode status, string code, string message, int? retryAfterSeconds = null)
    : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>Il server non risponde (VPN spenta, indirizzo sbagliato, tempo scaduto), oppure il proxy davanti
/// al server risponde ma il servizio dietro è spento (502/504: <see cref="ServerDown"/>).</summary>
public sealed class SyncUnreachableException(string message, Exception? inner = null, bool serverDown = false)
    : Exception(message, inner)
{
    /// <summary>Vero se l'indirizzo è giusto e raggiungibile, ma il servizio di sincronizzazione è spento.</summary>
    public bool ServerDown { get; } = serverDown;
}

/// <summary>Esito dell'accesso: il token e se il server chiede una password nuova (accesso con la provvisoria).</summary>
public sealed record LoginResult(string Token, bool MustChangePassword);

/// <summary>Chiamate HTTP del contratto v1 (docs/sync-server-api.md), senza logica di sincronizzazione.</summary>
public sealed class SyncHttp : IDisposable
{
    private readonly HttpClient _http;

    /// <param name="handler">Solo le prove: risposte finte al posto della rete.</param>
    public SyncHttp(string baseUrl, TimeSpan? timeout = null, HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = new Uri(NormalizeUrl(baseUrl));
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>Testo del 409 <c>document_required</c> al cambio password: l'account ha le connessioni di RdpManager.</summary>
    public const string DocumentRequiredMessage =
        "Questo account ha le connessioni di RdpManager: cambia la password da RdpManager (Account e sincronizzazione), così si cifrano di nuovo anche quelle.";

    /// <summary>Rende buono l'indirizzo scritto a mano: senza schema aggiunge «https://» (solo per IP e nomi di rete
    /// locale «http://»), «http://» verso le porte HTTPS (443, 8443) diventa «https://», toglie le barre finali e un
    /// «/api» o «/v1» in fondo. Lancia ArgumentException se non è un indirizzo.</summary>
    public static string NormalizeUrl(string? url)
    {
        var text = (url ?? "").Trim();
        if (text.Length == 0)
            throw new ArgumentException("Indica l'indirizzo del server.");
        if (!text.Contains("://", StringComparison.Ordinal))
            text = (IsLocalHostText(text) ? "http://" : "https://") + text; // il server reale è solo HTTPS; IP e nomi locali restano http
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            throw new ArgumentException("L'indirizzo del server non è valido (esempio: https://sync.example.com:8443).");
        var scheme = uri.Scheme;
        // Caddy sulla 8443 parla solo HTTPS: con «http://» risponde 400 «Client sent an HTTP request to an HTTPS server».
        if (scheme == "http" && uri.Port is 443 or 8443)
            scheme = "https";
        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/api", "/v1" })
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                path = path[..^suffix.Length].TrimEnd('/');
        var defaultPort = scheme == "https" ? 443 : 80;
        var port = uri.Port == defaultPort ? "" : ":" + uri.Port;
        return $"{scheme}://{uri.Host}{port}{path}/";
    }

    private static bool IsLocalHostText(string text)
    {
        var host = text.Split('/', 2)[0];
        if (host.StartsWith('['))
            return true;
        host = host.Split(':', 2)[0];
        return IPAddress.TryParse(host, out _) || !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Messaggio chiaro per un 400 senza il formato del server (di solito risponde il proxy, non rdpm-sync).</summary>
    public static string BadRequestMessage(string body) =>
        body.Contains("HTTP request to an HTTPS server", StringComparison.OrdinalIgnoreCase)
            ? "L'indirizzo usa «http://» ma il server vuole una connessione protetta: scrivi «https://» davanti (esempio: https://vpn.example.com:8443)."
            : "Il server ha rifiutato la richiesta (errore 400): controlla l'indirizzo (senza «/api» o altro in fondo) e che il programma sia aggiornato.";

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            var response = await _http.SendAsync(request, ct);
            // 502/504 vengono dal proxy HTTPS (Caddy sul Synology), non da rdpm-sync: il servizio dietro è spento
            // o si sta riavviando (succede dopo un riavvio del NAS). Non è un errore dell'account: si lavora in locale
            // e si riprova, come con la VPN spenta. (503 invece lo usa anche rdpm-sync, con un codice nel corpo.)
            if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {status}).", serverDown: true);
            }
            return response;
        }
        catch (HttpRequestException ex)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non è raggiungibile.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non risponde.", ex);
        }
    }

    private static async Task<SyncServerException> ErrorAsync(HttpResponseMessage r, CancellationToken ct)
    {
        string code = "error", message = $"Errore del server ({(int)r.StatusCode}).";
        int? retry = null;
        string raw = "";
        try
        {
            raw = await r.Content.ReadAsStringAsync(ct);
            var body = JsonDocument.Parse(raw).RootElement;
            if (body.TryGetProperty("error", out var c) && c.GetString() is { } cs)
                code = cs;
            if (body.TryGetProperty("message", out var m) && m.GetString() is { } ms)
                message = ms;
            if (body.TryGetProperty("retryAfterSeconds", out var ra) && ra.ValueKind == JsonValueKind.Number)
                retry = ra.GetInt32();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            // corpo non JSON: resta il messaggio generico
        }
        if (code == "error" && r.StatusCode == HttpStatusCode.BadRequest)
        {
            code = "bad_request";
            message = BadRequestMessage(raw);
        }
        return new SyncServerException(r.StatusCode, code, message, retry);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public async Task<bool> HealthAsync(CancellationToken ct = default)
    {
        using var r = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "health"), ct);
        return r.IsSuccessStatusCode;
    }

    /// <summary>Registra un account dall'app (senza chiave di amministrazione); il codice solo se il server lo chiede.</summary>
    public async Task RegisterAsync(string username, string authSecret, string? registrationCode, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/register")
        {
            Content = JsonContent.Create(new { username, password = authSecret, registrationCode }),
        };
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
    }

    /// <summary>Chiede la VPN per questo PC: manda nome e chiave PUBBLICA; stesso PC = stessa risposta.</summary>
    public Task<VpnGrant> RequestVpnDeviceAsync(string token, string pcName, string publicKey, CancellationToken ct = default)
        => RequestVpnDeviceAsync(token, pcName, publicKey, null, ct);

    /// <summary>
    /// Come sopra, con in più l'indirizzo che il PC ha adesso (<paramref name="address"/>, «10.66.0.N»; la riconferma di
    /// rdpm-sync 1.4.0): se il server deve creare il PC di nuovo (tolto per inattività o eliminato) gli ridà quello, quando è
    /// libero. Vuoto o null: il campo non si manda, come prima. Un server più vecchio lo ignora.
    /// </summary>
    public async Task<VpnGrant> RequestVpnDeviceAsync(string token, string pcName, string publicKey, string? address, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Post, "v1/vpn/devices", token);
        req.Content = string.IsNullOrEmpty(address)
            ? JsonContent.Create(new { name = pcName, publicKey })
            : JsonContent.Create(new { name = pcName, publicKey, address });
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        return VpnGrant.Parse(await r.Content.ReadFromJsonAsync<JsonElement>(ct));
    }

    public async Task<LoginResult> LoginAsync(string username, string authSecret, string deviceName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/login")
        {
            Content = JsonContent.Create(new { username, password = authSecret, deviceName }),
        };
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
        var token = body.GetProperty("token").GetString()
                    ?? throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida.");
        var must = body.TryGetProperty("mustChangePassword", out var m) && m.ValueKind == JsonValueKind.True;
        return new LoginResult(token, must);
    }

    /// <summary>Cambia la password dell'account (<c>POST v1/account/password</c>), senza documento: marshmelloVPN non ne ha.
    /// Se l'account ha le connessioni di RdpManager il server risponde 409 <c>document_required</c>.</summary>
    public async Task ChangePasswordAsync(string token, string currentSecret, string newSecret, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Post, "v1/account/password", token);
        req.Content = JsonContent.Create(new { currentSecret, newSecret });
        using var r = await SendAsync(req, ct);
        if (r.IsSuccessStatusCode)
            return;
        var error = await ErrorAsync(r, ct);
        if (error.Code == "document_required")
            throw new SyncServerException(error.Status, error.Code, DocumentRequiredMessage);
        throw error;
    }

    /// <summary>Passa all'account del <paramref name="token"/> (il nuovo) il PC <paramref name="name"/> del vecchio account, di cui
    /// si danno nome utente e segreto derivato. Chiave e indirizzo restano. Restituisce il nome del PC.</summary>
    public async Task<string> MoveDeviceAsync(string token, string name, string fromUsername, string fromSecret, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Post, "v1/vpn/devices/" + Uri.EscapeDataString(name) + "/sposta", token);
        req.Content = JsonContent.Create(new { fromUsername, fromSecret });
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        try
        {
            var body = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
            return body.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } s ? s : name;
        }
        catch (JsonException)
        {
            return name;
        }
    }

    public async Task LogoutAsync(string token, CancellationToken ct = default)
    {
        using var r = await SendAsync(Authorized(HttpMethod.Post, "v1/logout", token), ct);
        if (!r.IsSuccessStatusCode && r.StatusCode != HttpStatusCode.Unauthorized)
            throw await ErrorAsync(r, ct);
    }

    public void Dispose() => _http.Dispose();
}
