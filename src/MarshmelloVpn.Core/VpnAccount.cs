using System.Net;

namespace MarshmelloVpn.Core;

public enum VpnAccountSource { None, Own, RdpManager }

/// <summary>
/// Quale account usa la plancia per leggere i PC della rete e scambiare file. Prima quello di marshmelloVPN
/// (%LOCALAPPDATA%\RdpManagerVPN\account.sync, scritto da «Accedi…» o dal file di configurazione); se non c'è, quello di
/// RdpManager dello stesso utente Windows (%APPDATA%\RdpManager\connections.json.sync): sui PC passati da RdpManager a
/// marshmelloVPN il PC è registrato nella VPN con quell'account. Password e token sono cifrati con DPAPI nell'ambito
/// dell'utente, quindi li legge solo lui; il file di RdpManager si legge soltanto, non si scrive mai.
/// </summary>
public sealed record VpnAccount(VpnAccountSource Source, SyncState State)
{
    public const string OwnFileName = "account.sync";

    public static string OwnStatePath(string workFolder) => Path.Combine(workFolder, OwnFileName);

    /// <summary>Stato dell'account di RdpManager: accanto al suo elenco delle connessioni (%APPDATA%\RdpManager).</summary>
    public static string RdpManagerStatePath(string appDataFolder) => Path.Combine(appDataFolder, "RdpManager", "connections.json.sync");

    public bool SignedIn => Source != VpnAccountSource.None;
    public string Username => State.Username;
    public string ServerUrl => State.ServerUrl;

    /// <summary>Riga per la plancia: chi è collegato e da dove viene l'account.</summary>
    public string Description => Source switch
    {
        VpnAccountSource.Own => $"Account: {Username}",
        VpnAccountSource.RdpManager => $"Account: {Username} (quello di RdpManager)",
        _ => "Nessun account: per vedere i PC della rete e scambiare file serve l'accesso.",
    };

    public static VpnAccount Resolve(string ownStatePath, string rdpManagerStatePath)
    {
        var own = SyncState.Load(ownStatePath);
        if (own.SignedIn && own.ServerUrl.Length > 0)
            return new VpnAccount(VpnAccountSource.Own, own);
        var rdp = SyncState.Load(rdpManagerStatePath);
        if (rdp.SignedIn && rdp.ServerUrl.Length > 0)
            return new VpnAccount(VpnAccountSource.RdpManager, rdp);
        return new VpnAccount(VpnAccountSource.None, own);
    }
}

/// <summary>
/// La password salvata non vale più (cambiata o reimpostata da un altro PC) o il server rifiuta quella salvata: da qui in poi
/// la sessione non rifà più accessi automatici (ogni tentativo sbagliato conta nei limiti del server per l'utente) e l'utente
/// deve accedere di nuovo. Il testo è già pronto per la finestra. Discende da <see cref="InvalidOperationException"/> perché la
/// plancia e l'icona già mostrano il messaggio di quelle, senza gestioni nuove.
/// </summary>
public sealed class PasswordChangedException(string message) : InvalidOperationException(message)
{
    public const string OwnMessage = "La password dell'account è cambiata: accedi con quella nuova.";
    public const string RdpManagerMessage = "La password dell'account è cambiata: esci e accedi con quella nuova in RdpManager.";
    public const string RejectedMessage = "Utente o password dell'account non più validi: accedi di nuovo.";
}

/// <summary>
/// Le chiamate della plancia con il token dell'account: si usa quello salvato e, se il server risponde 401, si rifà
/// l'accesso con la password salvata e si riprova una volta. Il token nuovo si salva solo nell'account di marshmelloVPN;
/// per quello di RdpManager resta in memoria.
/// </summary>
public sealed class VpnAccountSession
{
    private readonly string _ownStatePath;
    private readonly Func<SyncState, string, CancellationToken, Task<string>> _login;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private PasswordChangedException? _stopped;

    /// <param name="login">Accesso al server (utente, password in chiaro) → token; null = quello vero (<see cref="SyncHttp"/>).</param>
    public VpnAccountSession(VpnAccount account, string ownStatePath,
        Func<SyncState, string, CancellationToken, Task<string>>? login = null)
    {
        Account = account;
        _ownStatePath = ownStatePath;
        _login = login ?? RealLoginAsync;
        if (PasswordProtector.TryUnprotect(account.State.ProtectedToken, out var saved) && !string.IsNullOrEmpty(saved))
            _token = saved;
        // RdpManager 1.23 segna nel suo file che la password è cambiata o rifiutata: non si prova a entrare con quella.
        if (account.State.PasswordChanged || account.State.CredentialsRejected)
            _stopped = Stopped(account.Source, account.State.PasswordChanged);
    }

    private static PasswordChangedException Stopped(VpnAccountSource source, bool changed) =>
        new(!changed ? PasswordChangedException.RejectedMessage
            : source == VpnAccountSource.RdpManager ? PasswordChangedException.RdpManagerMessage : PasswordChangedException.OwnMessage);

    public VpnAccount Account { get; }

    /// <summary>La password salvata non vale più: la sessione non fa più accessi e rilancia <see cref="PasswordChangedException"/>.</summary>
    public bool IsStopped => _stopped is not null;

    /// <exception cref="InvalidOperationException">Nessun account, o password salvata illeggibile.</exception>
    /// <exception cref="PasswordChangedException">La password salvata non vale più: niente più accessi automatici.</exception>
    /// <exception cref="SyncServerException">Rifiutato dal server (anche dopo il nuovo accesso).</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    /// <param name="renewOnUnauthorized">Falso per l'indirizzo interno della VPN: un 401 da lì non fa rifare l'accesso (chi risponde su quell'indirizzo non deve poter ottenere un token nuovo) e arriva a chi chiama.</param>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct = default,
        bool renewOnUnauthorized = true)
    {
        if (!Account.SignedIn)
            throw new InvalidOperationException("Per vedere i PC della rete serve l'accesso all'account.");
        if (_stopped is { } stopped)
            throw stopped;
        var token = _token ?? await RenewAsync(null, ct);
        try
        {
            return await call(token, ct);
        }
        catch (SyncServerException ex) when (renewOnUnauthorized && ex.Status == HttpStatusCode.Unauthorized)
        {
            token = await RenewAsync(token, ct);
            return await call(token, ct);
        }
    }

    /// <summary>Nuovo accesso, uno solo anche con più chiamate insieme: chi arriva dopo usa il token appena preso.</summary>
    private async Task<string> RenewAsync(string? expired, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_stopped is { } stopped)
                throw stopped;
            if (_token is not null && _token != expired)
                return _token;
            if (!PasswordProtector.TryUnprotect(Account.State.ProtectedPassword, out var password) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException("La password dell'account salvata su questo PC non si legge più: rifai l'accesso con «Accedi…».");
            string token;
            try
            {
                token = await _login(Account.State, password, ct);
            }
            catch (SyncServerException ex) when (ex.Code is "password_changed" or "invalid_credentials")
            {
                // Il server conta gli accessi sbagliati per utente e questo si ripeterebbe ogni pochi secondi: ci si ferma qui.
                _stopped = Stopped(Account.Source, ex.Code == "password_changed");
                _token = null;
                MarkStopped(ex.Code == "password_changed");
                throw _stopped;
            }
            _token = token;
            if (Account.Source == VpnAccountSource.Own)
                SaveToken(token);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ricorda nell'account di marshmelloVPN che la password salvata non vale più (anche dopo un riavvio); il file di
    /// RdpManager non si scrive mai.</summary>
    private void MarkStopped(bool changed)
    {
        if (Account.Source != VpnAccountSource.Own)
            return;
        try
        {
            Account.State.ProtectedToken = null;
            Account.State.PasswordChanged = changed;
            Account.State.CredentialsRejected = !changed;
            Account.State.Save(_ownStatePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // solo in memoria: al prossimo avvio si riprova una volta
        }
    }

    private void SaveToken(string token)
    {
        try
        {
            Account.State.ProtectedToken = PasswordProtector.Protect(token);
            Account.State.Save(_ownStatePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // non salvato: al prossimo avvio si rifà l'accesso, niente di più
        }
    }

    private static async Task<string> RealLoginAsync(SyncState state, string password, CancellationToken ct)
    {
        var (auth, _) = await Task.Run(() => SyncCrypto.Derive(state.Username, password, SyncCrypto.Iterations), ct);
        using var http = new SyncHttp(state.ServerUrl);
        return (await http.LoginAsync(state.Username, auth, Environment.MachineName, ct)).Token;
    }
}
