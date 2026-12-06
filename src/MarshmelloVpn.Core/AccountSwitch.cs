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
/// </summary>
public static class AccountSwitch
{
    public const string PreviousFileName = "account-precedente.sync";

    /// <param name="current">Account in uso adesso (anche quello di RdpManager, o nessuno).</param>
    /// <param name="myAddress">Indirizzo VPN di questo PC (come nella plancia, con o senza «/32»); se vuoto o se non si trova, si cerca per nome.</param>
    /// <param name="ownStatePath">Dove vive <c>account.sync</c>.</param>
    /// <param name="handler">Solo le prove: risposte finte al posto della rete.</param>
    /// <exception cref="SyncServerException">Nuovo accesso rifiutato, <c>name_taken</c>, <c>same_account</c>, troppi tentativi…</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    /// <exception cref="PasswordChangedException">La password salvata del vecchio account non vale più: il PC non si può spostare.</exception>
    public static async Task<AccountSwitchResult> RunAsync(VpnAccount current, string url, string user, string password,
        string myAddress, string ownStatePath, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(user))
            throw new ArgumentException("Indica il nome utente dell'account.");
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Indica la password dell'account.");
        url = SyncHttp.NormalizeUrl(url);
        user = user.Trim();

        // 0. password salvata del vecchio account non più valida: niente segreto per spostare il PC, quindi si rifiuta subito,
        // senza nemmeno entrare nel nuovo account (e a prescindere dal riconoscere o no il PC nell'elenco)
        bool otherAccount = current.SignedIn && SameServer(current.ServerUrl, url)
            && !string.Equals(SyncCrypto.NormalizeUser(current.Username), SyncCrypto.NormalizeUser(user), StringComparison.Ordinal);
        if (otherAccount && (current.State.PasswordChanged || current.State.CredentialsRejected))
            throw new PasswordChangedException(current.Source == VpnAccountSource.RdpManager
                ? PasswordChangedException.RdpManagerMessage
                : PasswordChangedException.OwnMessage);

        // 1. accesso al nuovo account, senza salvare niente
        var (auth, _) = await Task.Run(() => SyncCrypto.Derive(user, password), ct);
        using var http = new SyncHttp(url, handler: handler);
        var login = await http.LoginAsync(user, auth, Environment.MachineName, ct);

        // 2. questo PC è ancora del vecchio account? (solo sullo stesso server)
        string? movedName = null;
        bool notFound = false;
        if (otherAccount)
        {
            string? device;
            using (var dashboard = new VpnDashboardClient(url, handler))
                (device, notFound) = FindOldAccountDevice(await dashboard.GetDevicesAsync(login.Token, ct), myAddress, user);
            if (device is not null)
            {
                var oldSecret = await OldSecretAsync(current, ct);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ownStatePath))!); // se non si può scrivere, si sa prima di spostare
                try
                {
                    movedName = await http.MoveDeviceAsync(login.Token, device, current.Username, oldSecret, ct);
                }
                catch (SyncServerException ex) when (ex.Code == "not_found")
                {
                    movedName = null; // intanto non è più del vecchio account: si cambia e basta
                }
            }
        }

        // 3. solo adesso i file: il vecchio account si conserva, il nuovo prende il suo posto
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

        return new AccountSwitchResult(movedName is not null, movedName, login.MustChangePassword, notFound);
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

    /// <summary>Nome del PC di questo computer se è di un account diverso dal nuovo (null = niente da spostare). Si riconosce per
    /// indirizzo e, se non c'è o non si trova, per nome (quello del computer, come nella plancia). <c>NotFound</c> = nessuna riga è
    /// questo PC. Un proprietario sconosciuto (server vecchio) conta come «da spostare»: se non è del vecchio account il server risponde not_found.</summary>
    private static (string? Device, bool NotFound) FindOldAccountDevice(IReadOnlyList<VpnDashboardDevice> devices, string myAddress, string newUser)
    {
        var mine = Bare(myAddress);
        var row = mine.Length > 0 ? devices.FirstOrDefault(d => Bare(d.Address) == mine) : null;
        var safe = VpnProvisioning.SafeName(Environment.MachineName);
        row ??= devices.FirstOrDefault(d => string.Equals(d.Name, safe, StringComparison.OrdinalIgnoreCase));
        if (row is null)
            return (null, true);
        if (row.Owner is not null && string.Equals(SyncCrypto.NormalizeUser(row.Owner), SyncCrypto.NormalizeUser(newUser), StringComparison.Ordinal))
            return (null, false);
        return (row.Name, false);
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
