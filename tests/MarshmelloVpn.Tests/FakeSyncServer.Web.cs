using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MarshmelloVpn.Tests;

/// <summary>
/// «Amministrazione» nel server finto, come dal contratto della 1.5.0 (docs del progetto «plancia web dalle app»):
/// <c>POST /v1/web/link</c> col token e <c>X-Device-Name</c>, senza corpo, risponde 200
/// <c>{"path":"/vpn/entra?c=…","expiresInSeconds":60}</c> con un codice monouso di 32 byte in base64url. Con
/// <see cref="WebLinkSupported"/> falso è un server più vecchio: 404 senza corpo.
/// </summary>
public sealed partial class FakeSyncServer
{
    private readonly List<(string Account, string Device, string Code)> _webLinks = [];

    /// <summary>Falso: server più vecchio della 1.5.0 (la rotta non c'è: 404 senza corpo).</summary>
    public bool WebLinkSupported { get; set; } = true;

    /// <summary>Risposta forzata (per esempio 405 di un proxy, o 503 del server occupato).</summary>
    public HttpStatusCode? WebLinkStatus { get; set; }

    /// <summary>Percorso forzato nella risposta (per provare che l'app non apre un altro sito).</summary>
    public string? WebLinkPath { get; set; }

    /// <summary>I codici dati, con account e nome del PC che li ha chiesti.</summary>
    public IReadOnlyList<(string Account, string Device, string Code)> WebLinks
    {
        get { lock (_lock) return _webLinks.ToList(); }
    }

    private void MapWeb() => _app.MapPost("/v1/web/link", WebLink);

    private IResult WebLink(HttpRequest req)
    {
        if (!WebLinkSupported)
            return Results.StatusCode(404);
        if (WebLinkStatus is { } forced)
            return forced == HttpStatusCode.MethodNotAllowed
                ? Results.StatusCode(405)
                : Error(forced, "unavailable", "Il server è occupato.");
        if (Who(req) is not { } who)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "Token mancante o scaduto.");
        var code = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        lock (_lock)
            _webLinks.Add((who.Account, who.Device, code));
        return Results.Json(new { path = WebLinkPath ?? "/vpn/entra?c=" + code, expiresInSeconds = 60 });
    }
}
