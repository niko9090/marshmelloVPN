using System.ComponentModel;
using System.Net;

namespace MarshmelloVpn.Core;

/// <summary>Apre un indirizzo nel browser di sistema (nella versione vera: con la shell, nella sessione dell'utente).</summary>
public interface IUrlOpener
{
    void Open(Uri url);
}

/// <summary>La risposta di <c>POST v1/web/link</c> (rdpm-sync 1.5.0): percorso relativo con il codice monouso.</summary>
public sealed record VpnWebLink(string Path, int ExpiresInSeconds);

public enum WebAdminOutcome { Aperta, ServerVecchio, NonRaggiungibile, NonRiuscita, SenzaAccount }

/// <summary>Com'è andato «Amministrazione», con il testo per la riga di stato della plancia (mai il codice).</summary>
public sealed record WebAdminResult(WebAdminOutcome Outcome, string Message);

/// <summary>
/// «Amministrazione» nella plancia (server 1.5.0): apre la plancia web del server nel browser con l'accesso già fatto, con
/// lo stesso account dell'app. L'app chiede un codice monouso (<c>POST v1/web/link</c>, con il rinnovo del token su 401
/// come le altre chiamate) e apre l'indirizzo del server dell'account seguito dal percorso ricevuto. Server più vecchio
/// (404 o 405): la pagina di accesso <c>/vpn</c>. Rete giù o 5xx: solo il messaggio, nessun browser. Il codice vale 60
/// secondi e una volta sola, ma è comunque un accesso: non finisce mai nel registro né nei messaggi.
/// </summary>
public static class WebAdmin
{
    public const string ButtonText = "Amministrazione";
    public const string ButtonTip = "Apre nel browser la plancia web del server, con l'accesso già fatto";
    public const string SignInHint = "Accedi all'account per aprire l'amministrazione";
    public const string OpenedText = "Amministrazione aperta nel browser.";
    public const string OldServerText = "Il server è vecchio: accedi con utente e password";
    public const string UnreachableText = "Non riesco a raggiungere il server: riprova fra poco";
    public const string InvalidAnswerText = "Risposta del server non valida.";

    /// <summary>
    /// Indirizzo del server dell'account (quello delle altre chiamate, anche con un percorso dietro il proxy) più il percorso
    /// della risposta. Null se il percorso non è relativo a quel server: l'app non apre mai un altro sito.
    /// </summary>
    public static Uri? Compose(string serverUrl, string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal)
            || path.Contains('\\') || path.Any(char.IsControl) || path.Any(char.IsWhiteSpace))
            return null;
        string root;
        try
        {
            root = SyncHttp.NormalizeUrl(serverUrl).TrimEnd('/');
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (!Uri.TryCreate(root + path, UriKind.Absolute, out var url) || !Uri.TryCreate(root + "/", UriKind.Absolute, out var server))
            return null;
        return url.Scheme == server.Scheme && url.IdnHost == server.IdnHost && url.Port == server.Port ? url : null;
    }

    /// <summary>La pagina di accesso della plancia web: per un server più vecchio della 1.5.0.</summary>
    public static Uri? LoginPage(string serverUrl) => Compose(serverUrl, "/vpn");

    /// <param name="createLink">La chiamata a <c>POST v1/web/link</c> già col token dell'account (e il suo rinnovo): il percorso.</param>
    /// <param name="log">Il registro di chi chiama, se ne ha uno: solo l'esito e l'indirizzo del server, mai il codice.</param>
    public static async Task<WebAdminResult> OpenAsync(VpnAccount account, Func<CancellationToken, Task<string>> createLink,
        IUrlOpener opener, Action<string>? log = null, CancellationToken ct = default)
    {
        if (!account.SignedIn)
            return new WebAdminResult(WebAdminOutcome.SenzaAccount, SignInHint);
        string server = Origin(account.ServerUrl);
        string path;
        try
        {
            path = await createLink(ct);
        }
        catch (SyncServerException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            // server più vecchio della 1.5.0: la pagina di accesso, con utente e password
            if (LoginPage(account.ServerUrl) is not { } login)
                return new WebAdminResult(WebAdminOutcome.NonRiuscita, InvalidAnswerText);
            if (TryOpen(opener, login, log, server) is { } failed)
                return failed;
            log?.Invoke($"Amministrazione: server più vecchio della 1.5.0, aperta la pagina di accesso di {server}.");
            return new WebAdminResult(WebAdminOutcome.ServerVecchio, OldServerText);
        }
        catch (Exception ex) when (ex is SyncUnreachableException
                                       || ex is SyncServerException { Status: >= HttpStatusCode.InternalServerError })
        {
            log?.Invoke($"Amministrazione: {server} non raggiungibile.");
            return new WebAdminResult(WebAdminOutcome.NonRaggiungibile, UnreachableText);
        }
        catch (Exception ex) when (ex is SyncServerException or InvalidOperationException)
        {
            // token rifiutato anche dopo il nuovo accesso, password cambiata, risposta non valida: il messaggio è già per l'utente
            log?.Invoke($"Amministrazione: {server} ha rifiutato la richiesta.");
            return new WebAdminResult(WebAdminOutcome.NonRiuscita, ex.Message);
        }
        if (Compose(account.ServerUrl, path) is not { } url)
        {
            log?.Invoke($"Amministrazione: {server} ha risposto con un percorso non valido.");
            return new WebAdminResult(WebAdminOutcome.NonRiuscita, InvalidAnswerText);
        }
        if (TryOpen(opener, url, log, server) is { } notOpened)
            return notOpened;
        log?.Invoke($"Amministrazione: plancia web di {server} aperta nel browser.");
        return new WebAdminResult(WebAdminOutcome.Aperta, OpenedText);
    }

    private static WebAdminResult? TryOpen(IUrlOpener opener, Uri url, Action<string>? log, string server)
    {
        try
        {
            opener.Open(url);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            log?.Invoke($"Amministrazione: il browser non si apre per la plancia web di {server}.");
            return new WebAdminResult(WebAdminOutcome.NonRiuscita, "Il browser non si apre: " + ex.Message);
        }
    }

    /// <summary>L'indirizzo del server senza percorso né richiesta: quello che si può scrivere in un registro.</summary>
    private static string Origin(string serverUrl)
    {
        try
        {
            return new Uri(SyncHttp.NormalizeUrl(serverUrl)).GetLeftPart(UriPartial.Authority);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            return "il server";
        }
    }
}
