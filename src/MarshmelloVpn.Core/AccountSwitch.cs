namespace MarshmelloVpn.Core;

/// <param name="Moved">Il PC è stato spostato dal vecchio al nuovo account (stessa chiave e stesso indirizzo).</param>
/// <param name="DeviceName">Nome del PC spostato (null se non c'era niente da spostare).</param>
/// <param name="MustChangePassword">Il nuovo account è entrato con una password provvisoria: va scelta subito quella nuova.</param>
/// <param name="PcNotFound">C'era un account di prima sullo stesso server ma nella rete non si è riconosciuto questo PC (né per indirizzo né per nome): non è stato spostato.</param>
public sealed record AccountSwitchResult(bool Moved, string? DeviceName, bool MustChangePassword, bool PcNotFound = false);

/// <summary>
/// Cambio utente: questo PC passa a un altro account. Prima si entra nel nuovo account (senza salvare), poi, se il PC della
/// VPN è ancora del vecchio, lo si sposta sul server (un'unica operazione: il PC non resta mai senza account) e solo alla fine
/// si cambiano i file: <c>account.sync</c> di prima diventa <c>account-precedente.sync</c> e quello nuovo prende il suo posto.
/// Se qualcosa fallisce l'eccezione arriva a chi chiama e nessun file è cambiato. Il file di RdpManager non si scrive mai.
/// Stessi passi per «Segui l'account di RdpManager» (<see cref="FollowRdpManagerAsync"/>), dove alla fine <c>account.sync</c> si
/// mette solo da parte.
/// </summary>
public static class AccountSwitch
{
    public const string PreviousFileName = "account-precedente.sync";

    /// <summary>«Segui l'account di RdpManager» con la password salvata da RdpManager che il server rifiuta (o che RdpManager ha già
    /// segnato come cambiata): senza, il PC non si può spostare nel suo account.</summary>
    public const string RdpManagerPasswordRefusedMessage =
        "La password salvata in RdpManager non vale più: apri RdpManager e accedi di nuovo, poi riprova «Segui l'account di RdpManager».";

    /// <param name="current">Account in uso adesso (anche quello di RdpManager, o nessuno).</param>
    /// <param name="myAddress">Indirizzo VPN di questo PC (come nella plancia, con o senza «/32»); se vuoto o se non si trova, si cerca per nome.</param>
    /// <param name="ownStatePath">Dove vive <c>account.sync</c>.</param>
    /// <param name="handler">Solo le prove: risposte finte al posto della rete.</param>
    /// <exception cref="SyncServerException">Nuovo accesso rifiutato, <c>name_taken</c>, <c>same_account</c>, troppi tentativi…</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    /// <exception cref="PasswordChangedException">La password salvata del vecchio account non vale più: il PC non si può spostare.</exception>
    /// <exception cref="InvalidOperationException">File non scrivibili (con il testo che dice se il PC è già stato spostato).</exception>
    public static async Task<AccountSwitchResult> RunAsync(VpnAccount current, string url, string user, string password,
        string myAddress, string ownStatePath, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(user))
            throw new ArgumentException("Indica il nome utente dell'account.");
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Indica la password dell'account.");
        url = SyncHttp.NormalizeUrl(url);
        user = user.Trim();

        var (login, movedName, notFound) = await LoginAndMoveAsync(current, url, user, password, myAddress, ownStatePath, handler,
            toRdpManager: false, ct);

        // 3. solo adesso i file: il vecchio account si conserva, il nuovo prende il suo posto
        WriteAfterMove(() =>
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(ownStatePath))!;
            Directory.CreateDirectory(folder);
            if (File.Exists(ownStatePath))
                File.Copy(ownStatePath, Path.Combine(folder, PreviousFileName), overwrite: true);
            new SyncState
            {
                ServerUrl = url,
                Username = user,
                ProtectedPassword = PasswordProtector.Protect(password),
                ProtectedToken = PasswordProtector.Protect(login.Token),
                MustChangePassword = login.MustChangePassword,
            }.Save(ownStatePath);
        }, movedName, user, "Cambia utente…");

        return new AccountSwitchResult(movedName is not null, movedName, login.MustChangePassword, notFound);
    }

    /// <summary>
    /// «Segui l'account di RdpManager»: questo PC passa dall'account proprio di marshmelloVPN (<paramref name="current"/>) a quello di
    /// RdpManager (<paramref name="rdpManager"/>, il suo sync.json, che qui si legge soltanto). Stessi passi del cambio utente: accesso
    /// all'account di RdpManager con la sua password salvata, spostamento del PC se è ancora dell'account lasciato (col segreto di
    /// quello), e solo alla fine <c>account.sync</c> diventa <c>account-precedente.sync</c>: da lì vale l'account di RdpManager. Se lo
    /// spostamento fallisce non cambia niente. Stesso utente (o un altro server): niente da spostare, nessuna chiamata.
    /// </summary>
    /// <exception cref="InvalidOperationException">Password di RdpManager rifiutata o illeggibile
    /// (<see cref="RdpManagerPasswordRefusedMessage"/>); file non spostabile dopo lo spostamento del PC (il testo dice di rifarlo).</exception>
    /// <exception cref="PasswordChangedException">La password salvata dell'account lasciato non vale più: il PC non si può spostare.</exception>
    /// <exception cref="SyncServerException"><c>name_taken</c>, troppi tentativi…</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public static async Task<AccountSwitchResult> FollowRdpManagerAsync(VpnAccount current, SyncState rdpManager, string myAddress,
        string ownStatePath, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        if (!rdpManager.SignedIn || rdpManager.ServerUrl.Length == 0)
            throw new InvalidOperationException("Su questo PC RdpManager non ha un account da seguire.");
        var url = SyncHttp.NormalizeUrl(rdpManager.ServerUrl);
        var user = rdpManager.Username.Trim();

        string? movedName = null;
        bool notFound = false;
        if (OtherAccount(current, url, user))
        {
            // La password di RdpManager segnata come cambiata o rifiutata non si prova: conterebbe nei limiti del server.
            if (rdpManager.PasswordChanged || rdpManager.CredentialsRejected
                || !PasswordProtector.TryUnprotect(rdpManager.ProtectedPassword, out var password) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException(RdpManagerPasswordRefusedMessage);
            (_, movedName, notFound) = await LoginAndMoveAsync(current, url, user, password, myAddress, ownStatePath, handler,
                toRdpManager: true, ct);
        }

        var previous = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ownStatePath))!, PreviousFileName);
        WriteAfterMove(() => File.Move(ownStatePath, previous, overwrite: true), movedName, user, "Segui l'account di RdpManager");
        return new AccountSwitchResult(movedName is not null, movedName, rdpManager.MustChangePassword, notFound);
    }

    /// <summary>Un altro utente sullo stesso server: solo allora il PC va spostato.</summary>
    private static bool OtherAccount(VpnAccount current, string url, string user) =>
        current.SignedIn && SameServer(current.ServerUrl, url)
        && !string.Equals(SyncCrypto.NormalizeUser(current.Username), SyncCrypto.NormalizeUser(user), StringComparison.Ordinal);

    /// <summary>
    /// Passi 0-2 del cambio utente, senza scrivere niente: accesso al nuovo account e spostamento del PC se è ancora del vecchio.
    /// Il 401 dello spostamento riguarda il segreto del vecchio account (non la password appena scritta): diventa
    /// <see cref="PasswordChangedException"/>. Con <paramref name="toRdpManager"/> un accesso rifiutato è la password salvata da
    /// RdpManager (<see cref="RdpManagerPasswordRefusedMessage"/>).
    /// </summary>
    private static async Task<(LoginResult Login, string? MovedName, bool NotFound)> LoginAndMoveAsync(VpnAccount current, string url,
        string user, string password, string myAddress, string ownStatePath, HttpMessageHandler? handler, bool toRdpManager,
        CancellationToken ct)
    {
        // 0. password salvata del vecchio account non più valida: niente segreto per spostare il PC, quindi si rifiuta subito,
        // senza nemmeno entrare nel nuovo account (e a prescindere dal riconoscere o no il PC nell'elenco)
        bool otherAccount = OtherAccount(current, url, user);
        if (otherAccount && (current.State.PasswordChanged || current.State.CredentialsRejected))
            throw OldPasswordRefused(current);

        // 1. accesso al nuovo account, senza salvare niente
        var (auth, _) = await Task.Run(() => SyncCrypto.Derive(user, password), ct);
        using var http = new SyncHttp(url, handler: handler);
        LoginResult login;
        try
        {
            login = await http.LoginAsync(user, auth, Environment.MachineName, ct);
        }
        catch (SyncServerException ex) when (toRdpManager && ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException(RdpManagerPasswordRefusedMessage, ex);
        }

        // 2. questo PC è ancora del vecchio account? (solo sullo stesso server) Dalla 2.10.2 lo si cerca fra i PC del vecchio
        // account (GET v1/vpn/devices, pubblico), non nell'elenco di tutta la rete, che rdpm-sync 1.6.0 dà solo dentro la VPN.
        // Non c'è: già nel nuovo account (uno spostamento di prima) oppure non si riconosce (PcNotFound).
        string? movedName = null;
        bool notFound = false;
        if (otherAccount)
        {
            string? device;
            using (var dashboard = new VpnDashboardClient(url, handler))
            {
                device = FindThisPc(await OldAccountDevicesAsync(current, dashboard, http, ct), myAddress);
                if (device is null)
                    notFound = FindThisPc(await dashboard.GetAccountDevicesAsync(login.Token, ct), myAddress) is null;
            }
            if (device is not null)
            {
                var oldSecret = await OldSecretAsync(current, ct);
                try
                {
                    // se non si può scrivere, si sa prima di spostare
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ownStatePath))!);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"Non riesco a scrivere nella cartella di marshmelloVPN ({ex.Message}). Non è cambiato niente.", ex);
                }
                try
                {
                    movedName = await http.MoveDeviceAsync(login.Token, device, current.Username, oldSecret, ct);
                }
                catch (SyncServerException ex) when (ex.Code == "not_found")
                {
                    // la riga trovata non è (più) del vecchio account: il PC non è stato spostato, e lo si dice (niente «Fatto»)
                    movedName = null;
                    notFound = true;
                }
                catch (SyncServerException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
                {
                    // il server non riconosce più la password salvata del vecchio account
                    throw OldPasswordRefused(current);
                }
            }
        }
        return (login, movedName, notFound);
    }

    private static PasswordChangedException OldPasswordRefused(VpnAccount current) =>
        new(current.Source == VpnAccountSource.RdpManager ? PasswordChangedException.RdpManagerMessage : PasswordChangedException.OwnMessage);

    /// <summary>
    /// I file dopo lo spostamento. Se non si scrivono, il PC può essere già nel nuovo account mentre marshmelloVPN usa ancora il
    /// vecchio: lo si dice, e rifare l'operazione basta (il PC risulta già spostato, si scrivono solo i file).
    /// </summary>
    private static void WriteAfterMove(Action write, string? movedName, string newUser, string retry)
    {
        try
        {
            write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidOperationException(movedName is null
                ? $"Non riesco a salvare l'account su questo PC ({ex.Message}). Riprova «{retry}»."
                : $"Il PC «{movedName}» è già passato all'account «{newUser}», ma non riesco a salvare l'account su questo PC ({ex.Message}). "
                  + $"Rifai «{retry}»: il PC è già spostato, si scrivono solo i file.", ex);
        }
    }

    private static bool SameServer(string a, string b)
    {
        try
        {
            return string.Equals(SyncHttp.NormalizeUrl(a), SyncHttp.NormalizeUrl(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Il nome di questo computer fra i PC di un account (null = non c'è). Si riconosce per indirizzo e, se non c'è o non
    /// si trova, per nome (quello del computer, come nella plancia).</summary>
    private static string? FindThisPc(IReadOnlyList<VpnAccountDevice> devices, string myAddress)
    {
        var mine = Bare(myAddress);
        var row = mine.Length > 0 ? devices.FirstOrDefault(d => Bare(d.Address) == mine) : null;
        var safe = VpnProvisioning.SafeName(Environment.MachineName);
        row ??= devices.FirstOrDefault(d => string.Equals(d.Name, safe, StringComparison.OrdinalIgnoreCase));
        return row?.Name;
    }

    /// <summary>
    /// I PC del vecchio account (<c>GET v1/vpn/devices</c>, solo i suoi): col token salvato e, se il server non lo accetta più,
    /// con un accesso col segreto della password salvata (lo stesso che serve allo spostamento). Password salvata che non vale
    /// più: <see cref="PasswordChangedException"/>, come per lo spostamento.
    /// </summary>
    private static async Task<IReadOnlyList<VpnAccountDevice>> OldAccountDevicesAsync(VpnAccount current, VpnDashboardClient dashboard,
        SyncHttp http, CancellationToken ct)
    {
        if (PasswordProtector.TryUnprotect(current.State.ProtectedToken, out var saved) && !string.IsNullOrEmpty(saved))
        {
            try
            {
                return await dashboard.GetAccountDevicesAsync(saved, ct);
            }
            catch (SyncServerException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
            {
                // token scaduto: un accesso col segreto, qui sotto
            }
        }
        var secret = await OldSecretAsync(current, ct);
        string token;
        try
        {
            token = (await http.LoginAsync(current.Username, secret, Environment.MachineName, ct)).Token;
        }
        catch (SyncServerException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            throw OldPasswordRefused(current);
        }
        return await dashboard.GetAccountDevicesAsync(token, ct);
    }

    private static string Bare(string address) => (address ?? "").Split('/', 2)[0].Trim();

    /// <summary>Segreto derivato del vecchio account dalla password salvata sul PC (mai la password sul filo).</summary>
    private static async Task<string> OldSecretAsync(VpnAccount current, CancellationToken ct)
    {
        // La password di RdpManager segnata come cambiata o rifiutata non vale: provarla conterebbe nei limiti del server.
        if (current.State.PasswordChanged || current.State.CredentialsRejected)
            throw new PasswordChangedException(current.Source == VpnAccountSource.RdpManager
                ? PasswordChangedException.RdpManagerMessage
                : PasswordChangedException.OwnMessage);
        if (!PasswordProtector.TryUnprotect(current.State.ProtectedPassword, out var oldPassword) || string.IsNullOrEmpty(oldPassword))
            throw new InvalidOperationException("La password dell'account salvata su questo PC non si legge più: rifai l'accesso con «Accedi…».");
        var username = current.Username;
        return (await Task.Run(() => SyncCrypto.Derive(username, oldPassword), ct)).AuthSecret;
    }
}
