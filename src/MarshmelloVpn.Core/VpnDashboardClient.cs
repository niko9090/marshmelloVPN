using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>Un PC della VPN come lo vede la plancia: gli stessi dati della pagina web <c>/vpn</c> del server.</summary>
/// <param name="DeviceId">Id stabile del dispositivo dato dal server (null con un server vecchio).</param>
/// <param name="Owner">Account proprietario (null con un server vecchio o per un peer messo a mano).</param>
public sealed record VpnDashboardDevice(string Name, string Address, bool Connected, DateTimeOffset? LastContact,
    string? DeviceId = null, string? Owner = null);

/// <summary>La risposta di <c>GET v1/vpn/overview</c>: i PC e l'indirizzo del server nella sua rete, se il server lo pubblica.</summary>
/// <param name="LanEndpoint">IP:porta del server nella sua LAN adesso (vuoto con un server che non lo pubblica).</param>
/// <param name="VpnRequired">
/// rdpm-sync 1.6.0: la richiesta non è arrivata dalla VPN, quindi niente elenco (<c>"devices": []</c>); l'indirizzo nella
/// sua rete c'è lo stesso. Falso anche con un server più vecchio, che non lo dice.
/// </param>
public sealed record VpnDashboardOverview(IReadOnlyList<VpnDashboardDevice> Devices, string LanEndpoint = "", bool VpnRequired = false);

/// <summary>Un PC del proprio account come lo dà <c>GET v1/vpn/devices</c> (pubblico: solo i PC dell'account del token).</summary>
/// <param name="Address">Indirizzo nella VPN, senza «/32».</param>
public sealed record VpnAccountDevice(string Name, string Address, string PublicKey);

/// <summary>
/// Plancia VPN: legge l'elenco dei PC da <c>GET v1/vpn/overview</c> di rdpm-sync con il token dell'account.
/// Nessuna interfaccia qui (codice portato da RdpManager, che lo usa per la sua Plancia).
/// </summary>
public sealed class VpnDashboardClient : IDisposable
{
    private readonly HttpClient _http;

    public VpnDashboardClient(string baseUrl, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = new Uri(SyncHttp.NormalizeUrl(baseUrl));
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(15);
    }

    /// <exception cref="SyncServerException">401 (<c>unauthorized</c>), 503 <c>vpn_disabled</c> o altro errore del server.</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public async Task<IReadOnlyList<VpnDashboardDevice>> GetDevicesAsync(string token, CancellationToken ct = default)
        => (await GetOverviewAsync(token, ct)).Devices;

    /// <summary>L'elenco dei PC con, in più, l'indirizzo del server nella sua rete (<see cref="VpnServerLan"/>). Stessi errori di <see cref="GetDevicesAsync"/>.</summary>
    public async Task<VpnDashboardOverview> GetOverviewAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "v1/vpn/overview");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var r = await _http.SendAsync(req, ct);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            var body = await r.Content.ReadAsStringAsync(ct);
            if (!r.IsSuccessStatusCode)
                throw Error(r.StatusCode, body);
            return Parse(body, r.StatusCode);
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

    /// <summary>
    /// Le chiavi pubbliche dei PC dell'account del token (<c>GET v1/vpn/devices</c>: nome, indirizzo, chiave pubblica e data
    /// di ogni PC dell'account). L'icona ci guarda se questo PC c'è ancora (vedi la riconferma). Stessi errori di
    /// <see cref="GetDevicesAsync"/>; una risposta che non è un elenco è un <see cref="SyncServerException"/> «invalid_response».
    /// </summary>
    public async Task<IReadOnlyList<string>> GetAccountKeysAsync(string token, CancellationToken ct = default)
        => (await GetAccountDevicesAsync(token, ct)).Where(d => d.PublicKey.Length > 0).Select(d => d.PublicKey).ToList();

    /// <summary>
    /// I PC dell'account del token (<c>GET v1/vpn/devices</c>: nome, indirizzo e chiave pubblica). È pubblico anche con
    /// rdpm-sync 1.6.0, che l'elenco di tutta la rete lo dà solo dentro la VPN: da qui il nome di questo PC e lo spostamento
    /// nel cambio utente. Stessi errori di <see cref="GetDevicesAsync"/>; una risposta che non è un elenco è un
    /// <see cref="SyncServerException"/> «invalid_response».
    /// </summary>
    public async Task<IReadOnlyList<VpnAccountDevice>> GetAccountDevicesAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "v1/vpn/devices");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var r = await _http.SendAsync(req, ct);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            var body = await r.Content.ReadAsStringAsync(ct);
            if (!r.IsSuccessStatusCode)
                throw Error(r.StatusCode, body);
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida (elenco dei PC).");
                var devices = new List<VpnAccountDevice>();
                foreach (var device in doc.RootElement.EnumerateArray())
                    if (device.ValueKind == JsonValueKind.Object)
                        devices.Add(new VpnAccountDevice(OptionalString(device, "name") ?? "",
                            VpnDashboardModel.StripMask(OptionalString(device, "address") ?? ""), OptionalString(device, "publicKey") ?? ""));
                return devices;
            }
            catch (JsonException)
            {
                throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida (elenco dei PC).");
            }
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

    /// <summary>
    /// Rinomina un PC del proprio account (<c>POST v1/vpn/devices/{nome}/rename</c>): il nome nuovo lo vedono tutti i PC
    /// dell'account; chiave e indirizzo restano. Errori: <c>invalid_name</c> (400), <c>not_found</c> (404, non è un PC del
    /// tuo account), <c>name_taken</c> (409).
    /// </summary>
    public async Task RenameDeviceAsync(string token, string name, string newName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/vpn/devices/" + Uri.EscapeDataString(name) + "/rename")
        {
            Content = JsonContent(new { name = newName }),
        };
        await SendAsync(req, token, ct);
    }

    /// <summary>Toglie dalla rete un PC del proprio account (<c>DELETE v1/vpn/devices/{nome}</c>): un PC vecchio che non c'è più.</summary>
    public async Task RemoveDeviceAsync(string token, string name, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, "v1/vpn/devices/" + Uri.EscapeDataString(name));
        await SendAsync(req, token, ct);
    }

    /// <summary>
    /// Codice monouso per aprire la plancia web con l'accesso già fatto (<c>POST v1/web/link</c>, rdpm-sync 1.5.0), senza
    /// corpo, col token e il nome di questo PC. Risposta: <c>{"path":"/vpn/entra?c=…","expiresInSeconds":60}</c>; il percorso
    /// è relativo (lo compone <see cref="WebAdmin.Compose"/>). Un server più vecchio risponde 404 o 405.
    /// </summary>
    /// <exception cref="SyncServerException">401, 404/405 (server vecchio) o altro errore del server.</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public async Task<VpnWebLink> CreateWebLinkAsync(string token, string deviceName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/web/link");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Device-Name", deviceName);
        try
        {
            using var r = await _http.SendAsync(req, ct);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            var body = await r.Content.ReadAsStringAsync(ct);
            if (!r.IsSuccessStatusCode)
                throw Error(r.StatusCode, body);
            try
            {
                var root = JsonDocument.Parse(body).RootElement;
                var path = root.GetProperty("path").GetString() ?? "";
                int expires = root.TryGetProperty("expiresInSeconds", out var e) && e.TryGetInt32(out var s) ? s : 60;
                return new VpnWebLink(path, expires);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                throw new SyncServerException(r.StatusCode, "invalid_response", WebAdmin.InvalidAnswerText);
            }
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

    private static StringContent JsonContent(object value) =>
        new(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json");

    private async Task SendAsync(HttpRequestMessage req, string token, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var r = await _http.SendAsync(req, ct);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            if (!r.IsSuccessStatusCode)
                throw Error(r.StatusCode, await r.Content.ReadAsStringAsync(ct));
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

    internal static SyncServerException Error(HttpStatusCode status, string raw)
    {
        string code = status == HttpStatusCode.Unauthorized ? "unauthorized" : "error";
        string message = status == HttpStatusCode.Unauthorized ? "Accesso scaduto o rifiutato." : $"Errore del server ({(int)status}).";
        try
        {
            var body = JsonDocument.Parse(raw).RootElement;
            if (body.TryGetProperty("error", out var c) && c.GetString() is { } cs)
                code = cs;
            if (body.TryGetProperty("message", out var m) && m.GetString() is { } ms)
                message = ms;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // corpo non JSON: restano i valori generici
        }
        return new SyncServerException(status, code, message);
    }

    private static VpnDashboardOverview Parse(string raw, HttpStatusCode status)
    {
        try
        {
            var root = JsonDocument.Parse(raw).RootElement;
            var list = new List<VpnDashboardDevice>();
            foreach (var d in root.GetProperty("devices").EnumerateArray())
            {
                DateTimeOffset? last = d.TryGetProperty("lastContact", out var lc) && lc.ValueKind == JsonValueKind.String
                    && lc.TryGetDateTimeOffset(out var t) ? t : null;
                list.Add(new VpnDashboardDevice(
                    d.GetProperty("name").GetString() ?? "",
                    d.GetProperty("address").GetString() ?? "",
                    d.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.True,
                    last,
                    OptionalString(d, "deviceId"),
                    OptionalString(d, "owner")));
            }
            return new VpnDashboardOverview(list, VpnServerLan.Normalize(OptionalString(root, "lanEndpoint")),
                root.TryGetProperty("vpnRequired", out var required) && required.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    private static string? OptionalString(JsonElement d, string name) =>
        d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    public void Dispose() => _http.Dispose();
}

/// <summary><see cref="VpnOff"/>: VPN di questo PC non collegata, indirizzo interno muto o server che non riconosce la VPN.</summary>
public enum VpnDashboardStatus { NotSignedIn, Ok, Empty, Unauthorized, Unreachable, Disabled, Error, VpnOff }

/// <summary>Una riga della plancia, già in testo italiano.</summary>
/// <param name="Name">Nome mostrato: quello scelto dall'utente o quello del PC.</param>
/// <param name="DeviceName">Nome del PC registrato nella VPN (serve per inviargli file).</param>
/// <param name="Key">Chiave del nome personalizzato (<see cref="VpnDashboardModel.NameKey"/>).</param>
public sealed record VpnDashboardRow(string Name, string Address, bool Connected, string StateText, string LastContactText,
    string DeviceName = "", string Key = "", string? Owner = null)
{
    /// <summary>Nome del PC da usare per la VPN: quello registrato (o il nome mostrato, per righe vecchie).</summary>
    public string Device => DeviceName.Length > 0 ? DeviceName : Name;

    /// <summary>L'utente ha dato a questo PC un nome suo.</summary>
    public bool IsRenamed => DeviceName.Length > 0 && !string.Equals(Name, DeviceName, StringComparison.Ordinal);
}

/// <summary>Cosa mostra la finestra: stato, messaggio (vuoto se tutto bene) e righe.</summary>
public sealed record VpnDashboardView(VpnDashboardStatus Status, string Message, IReadOnlyList<VpnDashboardRow> Rows)
{
    /// <summary>Si può aprire il desktop remoto solo da una riga con un IP.</summary>
    public static bool CanOpen(VpnDashboardRow row) => row.Address.Length > 0;
}

/// <summary>Decide cosa mostra la plancia VPN a partire dall'esito della lettura (nessuna interfaccia: si prova da sola).</summary>
public static class VpnDashboardModel
{
    public const int RefreshSeconds = 30;

    public static VpnDashboardView NotSignedIn() => new(VpnDashboardStatus.NotSignedIn,
        "Per vedere i PC di marshmelloVPN serve l'accesso all'account: premi «Accedi…» nella plancia.", []);

    /// <summary>Al posto dell'elenco quando non lo si può leggere dalla VPN (dalla 2.10.2 mai dall'indirizzo pubblico).</summary>
    public const string VpnOnlyText = "L'elenco dei PC si vede solo con la VPN accesa: premi «Connetti».";

    /// <summary>Niente elenco: VPN di questo PC non collegata, indirizzo interno che non risponde o server che non la riconosce.</summary>
    public static VpnDashboardView VpnOff() => new(VpnDashboardStatus.VpnOff, VpnOnlyText, []);

    /// <summary>Chiave del nome personalizzato di un PC: il suo nome nella VPN (come la cartella marshmelloVPN).</summary>
    public static string NameKey(string deviceName) => "nome:" + (deviceName ?? "").Trim().ToLowerInvariant();

    public static string NameKey(VpnDashboardDevice d) => NameKey(d.Name);

    /// <summary>La stessa plancia con i nomi scelti aggiornati (dopo «Rinomina…»), riordinata.</summary>
    public static VpnDashboardView WithNames(VpnDashboardView view, IReadOnlyDictionary<string, string> names) =>
        view with
        {
            Rows = view.Rows
                .Select(r => r.Key.Length == 0 ? r : r with { Name = names.TryGetValue(r.Key, out var n) && n.Trim().Length > 0 ? n.Trim() : r.DeviceName })
                .OrderByDescending(r => r.Connected).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        };

    /// <param name="names">Nomi scelti dall'utente (chiave <see cref="NameKey"/> → nome); null = i nomi dei PC.</param>
    public static VpnDashboardView FromDevices(IEnumerable<VpnDashboardDevice> devices, DateTimeOffset now,
        IReadOnlyDictionary<string, string>? names = null)
    {
        var rows = devices
            .Select(d =>
            {
                var key = NameKey(d);
                var shown = names is not null && names.TryGetValue(key, out var custom) && custom.Trim().Length > 0 ? custom.Trim() : d.Name;
                return new VpnDashboardRow(shown, StripMask(d.Address), d.Connected,
                    d.Connected ? "In linea" : "Non in linea", LastContactText(d.LastContact, now), d.Name, key, d.Owner);
            })
            .OrderByDescending(r => r.Connected)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return rows.Count == 0
            ? new VpnDashboardView(VpnDashboardStatus.Empty, "Nessun PC registrato in marshmelloVPN.", rows)
            : new VpnDashboardView(VpnDashboardStatus.Ok, "", rows);
    }

    /// <summary>Riepilogo in cima alla plancia: «6 di 9 PC in linea».</summary>
    public static string Summary(VpnDashboardView view)
    {
        if (view.Rows.Count == 0)
            return "";
        int online = view.Rows.Count(r => r.Connected);
        return $"{online} di {view.Rows.Count} PC in linea";
    }

    /// <summary>Filtro della casella di ricerca: nome mostrato, nome del PC, IP o proprietario.</summary>
    public static bool Matches(VpnDashboardRow row, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        var q = query.Trim();
        return row.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
               || row.DeviceName.Contains(q, StringComparison.CurrentCultureIgnoreCase)
               || row.Address.Contains(q, StringComparison.OrdinalIgnoreCase)
               || (row.Owner?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false);
    }

    public static VpnDashboardView FromError(Exception ex) => ex switch
    {
        SyncUnreachableException { ServerDown: true } => Fail(VpnDashboardStatus.Unreachable,
            "Il server di sincronizzazione è spento o si sta riavviando. Riprova tra poco."),
        SyncUnreachableException => Fail(VpnDashboardStatus.Unreachable,
            "Il server non risponde. Controlla la connessione (e la VPN) e premi Aggiorna."),
        SyncServerException { Status: HttpStatusCode.Unauthorized } => Fail(VpnDashboardStatus.Unauthorized,
            "L'accesso all'account non è più valido: rifai l'accesso con «Accedi…» nella plancia."),
        SyncServerException { Code: "vpn_disabled" } => Fail(VpnDashboardStatus.Disabled,
            "La VPN automatica non è attiva su questo server."),
        SyncServerException s => Fail(VpnDashboardStatus.Error, "Il server ha risposto con un errore: " + s.Message),
        _ => Fail(VpnDashboardStatus.Error, "Non riesco a leggere i PC di marshmelloVPN: " + ex.Message),
    };

    private static VpnDashboardView Fail(VpnDashboardStatus status, string message) => new(status, message, []);

    internal static string StripMask(string address)
    {
        var slash = address.IndexOf('/');
        return (slash < 0 ? address : address[..slash]).Trim();
    }

    public static string LastContactText(DateTimeOffset? last, DateTimeOffset now)
    {
        if (last is not { } t)
            return "mai";
        var age = now - t;
        if (age < TimeSpan.FromMinutes(1))
            return "adesso";
        if (age < TimeSpan.FromHours(1))
            return $"{(int)age.TotalMinutes} min fa";
        if (age < TimeSpan.FromHours(24))
            return $"{(int)age.TotalHours} h fa";
        return t.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }
}
