using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// Il collegamento della plancia al server (rdpm-sync): elenco dei PC della rete, invio e ricezione dei file, accesso
/// all'account. Lo usano la finestra della plancia e l'icona (che controlla i file in arrivo anche a finestra chiusa).
/// </summary>
internal sealed class NetworkBackend : IVpnFileSession
{
    private readonly string _workFolder;
    private readonly string _rdpManagerState;
    private readonly Func<string> _myAddress;
    private readonly Func<string> _profileAddress;
    private readonly HttpMessageHandler? _handler;
    private readonly Func<SyncState, string, CancellationToken, Task<string>>? _login;
    private readonly Func<bool> _tunnelUp;
    private readonly string _insideUrl;
    private readonly Action<string>? _log;
    private VpnAccountSession _session;
    private string? _deviceName;
    private bool _stoppedNotified;
    private bool _bornStopped;
    private bool _vpnNotRecognizedLogged;

    /// <summary>
    /// L'elenco si chiede all'indirizzo interno con un tempo breve: con la VPN appena caduta non si aspetta (si riprova al
    /// prossimo giro), e intanto la plancia dice che l'elenco si vede solo con la VPN accesa.
    /// </summary>
    public static readonly TimeSpan InsideTimeout = TimeSpan.FromSeconds(5);

    /// <param name="myAddress">Indirizzo VPN di questo PC (dal profilo): serve a riconoscersi nell'elenco.</param>
    /// <param name="profileAddress">Indirizzo del PC nel profilo VPN salvato (anche con la VPN spenta): serve a spostare il PC nel cambio utente.</param>
    /// <param name="handler">Solo le prove: risposte finte al posto della rete.</param>
    /// <param name="login">Solo le prove: accesso finto per i riaccessi automatici.</param>
    /// <param name="tunnelUp">Il tunnel di questo PC è collegato (acceso e con un handshake recente): solo allora c'è l'elenco dei PC.</param>
    /// <param name="insideUrl">Il server visto da dentro la VPN (predefinito <see cref="VpnDefaults.InsideServerUrl"/>).</param>
    /// <param name="log">Il registro dell'icona (servizio.log).</param>
    public NetworkBackend(Func<string> myAddress, string? workFolder = null, string? appDataFolder = null,
        Func<string>? profileAddress = null, HttpMessageHandler? handler = null,
        Func<SyncState, string, CancellationToken, Task<string>>? login = null, Func<bool>? tunnelUp = null,
        string? insideUrl = null, Action<string>? log = null)
    {
        _workFolder = workFolder ?? ClientConfigApplier.DefaultWorkFolder();
        _rdpManagerState = VpnAccount.RdpManagerStatePath(appDataFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        _myAddress = myAddress;
        _profileAddress = profileAddress ?? (() => "");
        _handler = handler;
        _login = login;
        _tunnelUp = tunnelUp ?? (() => false);
        _insideUrl = insideUrl ?? VpnDefaults.InsideServerUrl;
        _log = log;
        _session = NewSession();
    }

    /// <summary>Il tunnel di questo PC è collegato: l'elenco dei PC e la plancia web si possono aprire (dall'indirizzo interno).</summary>
    public bool TunnelUp => _tunnelUp();

    /// <summary>Il server visto da dentro la VPN: lì si apre la plancia web («Amministrazione»).</summary>
    public string InsideUrl => _insideUrl;

    private string OwnStatePath => VpnAccount.OwnStatePath(_workFolder);

    private VpnAccountSession NewSession() => NewSession(VpnAccount.Resolve(OwnStatePath, _rdpManagerState));

    private VpnAccountSession NewSession(VpnAccount account)
    {
        _stoppedNotified = false;
        _bornStopped = account.State.PasswordChanged || account.State.CredentialsRejected;
        return new VpnAccountSession(account, OwnStatePath, _login);
    }

    public VpnAccount Account => _session.Account;

    public string MyAddress => _myAddress();

    /// <summary>La password salvata non vale più: niente accessi automatici finché l'utente non accede di nuovo.</summary>
    public bool IsStopped => _session.IsStopped;

    /// <summary>La password salvata non vale più (una volta sola per sessione, con il testo per l'utente): l'icona avvisa con un fumetto.</summary>
    public event Action<string>? PasswordStopped;

    /// <summary>Le chiamate al server passano da qui: se la password non vale più si avvisa una volta e l'eccezione prosegue.</summary>
    private async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct,
        bool renewOnUnauthorized = true)
    {
        try
        {
            return await _session.CallAsync(call, ct, renewOnUnauthorized);
        }
        catch (PasswordChangedException ex)
        {
            if (!_stoppedNotified)
            {
                _stoppedNotified = true;
                PasswordStopped?.Invoke(ex.Message);
            }
            throw;
        }
    }

    /// <summary>Rilegge gli account (dopo «Accedi…», o se RdpManager ha cambiato il suo). Una sessione ferma per la password
    /// riparte da sola solo quando l'account è davvero cambiato: altro utente o server, oppure RdpManager ha rifatto l'accesso
    /// (segni tolti o password nuova); altrimenti ogni 30 secondi si rifarebbero accessi sbagliati.</summary>
    public void Reload()
    {
        var fresh = VpnAccount.Resolve(OwnStatePath, _rdpManagerState);
        bool changedAccount = fresh.Source != Account.Source || fresh.Username != Account.Username || fresh.ServerUrl != Account.ServerUrl;
        bool freshStopped = fresh.State.PasswordChanged || fresh.State.CredentialsRejected;
        bool signedInAgain = _session.IsStopped && !freshStopped
            && (_bornStopped || fresh.State.ProtectedPassword != Account.State.ProtectedPassword || fresh.State.ProtectedToken != Account.State.ProtectedToken);
        if (changedAccount || signedInAgain)
        {
            _session = NewSession(fresh);
            _deviceName = null;
        }
    }

    /// <summary>
    /// L'elenco dei PC della rete: dalla 2.10.2 solo dall'indirizzo interno (<see cref="InsideUrl"/>, con lo stesso token) e
    /// solo con il tunnel di questo PC collegato, perché rdpm-sync 1.6.0 non lo dà a chi arriva da Internet. Null = niente
    /// elenco: VPN non collegata, indirizzo interno che non risponde, oppure server che da lì risponde <c>vpnRequired</c>
    /// (scritto una volta nel registro). Mai dall'indirizzo pubblico. L'indirizzo del server nella sua rete
    /// (<see cref="ServerLanLoaded"/>) arriva invece anche col tunnel giù: con l'elenco dall'indirizzo interno, altrimenti
    /// da quello pubblico, che lo dà a tutti.
    /// </summary>
    public async Task<IReadOnlyList<VpnDashboardDevice>?> GetDevicesAsync(CancellationToken ct = default)
    {
        if (_tunnelUp() && await InsideOverviewAsync(ct) is { } inside)
        {
            ServerLanLoaded?.Invoke(inside.LanEndpoint);
            if (!inside.VpnRequired)
            {
                _vpnNotRecognizedLogged = false;
                DevicesLoaded?.Invoke(inside.Devices);
                return inside.Devices;
            }
            if (!_vpnNotRecognizedLogged)
            {
                _vpnNotRecognizedLogged = true;
                _log?.Invoke("Elenco dei PC: dall'indirizzo interno il server non riconosce la VPN (vpnRequired): niente elenco.");
            }
            return null;
        }
        await LoadServerLanAsync(ct);
        return null;
    }

    /// <summary>L'elenco dall'indirizzo interno; null se non risponde (tunnel appena caduto, rete del tunnel che non arriva al server).</summary>
    private async Task<VpnDashboardOverview?> InsideOverviewAsync(CancellationToken ct)
    {
        try
        {
            // Senza proxy di sistema (<see cref="InsideHandler"/>) e senza nuovo accesso su 401: da quell'indirizzo non si prende un token.
            return await CallAsync(async (token, c) =>
            {
                using var client = new VpnDashboardClient(_insideUrl, _handler ?? InsideHandler, InsideTimeout);
                return await client.GetOverviewAsync(token, c);
            }, ct, renewOnUnauthorized: false);
        }
        catch (SyncUnreachableException)
        {
            return null;
        }
        catch (SyncServerException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            // vale come «il server non riconosce la VPN»: niente elenco (l'accesso, se scaduto, si rinnova dall'indirizzo pubblico)
            if (!_vpnNotRecognizedLogged)
            {
                _vpnNotRecognizedLogged = true;
                _log?.Invoke("Elenco dei PC: dall'indirizzo interno il server risponde 401: non riconosce la VPN, niente elenco.");
            }
            return null;
        }
    }

    /// <summary>
    /// Il collegamento all'indirizzo interno della VPN (HTTP, col token): mai dal proxy di sistema, che in azienda porterebbe
    /// la richiesta, in chiaro e col token, a un proxy che non arriva a quell'indirizzo.
    /// </summary>
    internal static SocketsHttpHandler CreateInsideHandler() => new() { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) };

    private static readonly SocketsHttpHandler InsideHandler = CreateInsideHandler();

    /// <summary>
    /// Senza elenco: solo l'indirizzo del server nella sua rete, dall'indirizzo pubblico (il servizio lo segue anche col tunnel
    /// giù, per esempio quando il server ha cambiato macchina). L'elenco che un server più vecchio della 1.6.0 dà ancora da lì
    /// non si guarda nemmeno. Server che non risponde o con un errore: si riprova al prossimo giro (un accesso rifiutato e la
    /// password cambiata invece arrivano a chi chiama, come prima).
    /// </summary>
    private async Task LoadServerLanAsync(CancellationToken ct)
    {
        VpnDashboardOverview overview;
        try
        {
            overview = await CallAsync(async (token, c) =>
            {
                using var client = new VpnDashboardClient(Account.ServerUrl, _handler);
                return await client.GetOverviewAsync(token, c);
            }, ct);
        }
        catch (Exception ex) when (ex is SyncUnreachableException
                                       || ex is SyncServerException { Status: not System.Net.HttpStatusCode.Unauthorized })
        {
            return;
        }
        ServerLanLoaded?.Invoke(overview.LanEndpoint);
    }

    /// <summary>Rinomina un PC del proprio account sul server (lo vedono così tutti i PC dell'account).</summary>
    public async Task RenameDeviceAsync(string name, string newName, CancellationToken ct = default)
    {
        await CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl, _handler);
            await client.RenameDeviceAsync(token, name, newName, c);
            return true;
        }, ct);
        _deviceName = null; // se era questo PC, il nome per lo scambio di file si rilegge dai PC dell'account
    }

    /// <summary>
    /// Le chiavi pubbliche dei PC dell'account (<c>GET v1/vpn/devices</c>), per il controllo della riconferma
    /// (<see cref="VpnReconfirmer"/>): la chiave di questo PC c'è ancora? Token scaduto: un nuovo accesso e un solo nuovo tentativo.
    /// </summary>
    public Task<IReadOnlyList<string>> AccountKeysAsync(CancellationToken ct = default)
        => CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl, _handler);
            return await client.GetAccountKeysAsync(token, c);
        }, ct);

    /// <summary>
    /// La riconferma (<see cref="VpnReconfirmer"/>): richiede al server il profilo di questo PC (<c>POST v1/vpn/devices</c>)
    /// con nome, chiave pubblica e indirizzo di adesso. Token scaduto: un nuovo accesso e un solo nuovo tentativo.
    /// </summary>
    public Task<VpnGrant> RequestDeviceAsync(string name, string publicKey, string address, CancellationToken ct = default)
        => CallAsync(async (token, c) =>
        {
            using var http = new SyncHttp(Account.ServerUrl, handler: _handler);
            return await http.RequestVpnDeviceAsync(token, name, publicKey, address, c);
        }, ct);

    /// <summary>
    /// «Amministrazione»: il codice monouso per la plancia web (<c>POST v1/web/link</c>), col token dell'account (rinnovato
    /// su 401 come nelle altre chiamate) e il nome di questo PC (per il registro del server). Restituisce il percorso.
    /// </summary>
    public async Task<string> CreateWebLinkAsync(CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        return await CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl, _handler);
            return (await client.CreateWebLinkAsync(token, device, c)).Path;
        }, ct);
    }

    /// <summary>Toglie dalla rete un PC del proprio account.</summary>
    public async Task RemoveDeviceAsync(string name, CancellationToken ct = default)
    {
        await CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl, _handler);
            await client.RemoveDeviceAsync(token, name, c);
            return true;
        }, ct);
    }

    /// <summary>
    /// Con l'elenco dei PC il server ha detto il suo indirizzo nella sua rete (IP:porta; vuoto se non lo pubblica): l'icona
    /// lo passa al servizio, che così segue un server che ha cambiato macchina (<see cref="VpnServerLan"/>).
    /// </summary>
    public event Action<string>? ServerLanLoaded;

    /// <summary>
    /// L'elenco dei PC è stato appena letto (dalla plancia o dall'occhiata dell'icona): solo quello vero, arrivato dalla VPN.
    /// Senza elenco non si chiama, così chi lo segue (avvisi dei PC seguiti, riconferma) non vede PC «spariti».
    /// </summary>
    public event Action<IReadOnlyList<VpnDashboardDevice>>? DevicesLoaded;

    /// <summary>
    /// Il nome di questo PC nella VPN; la prima volta lo si ricava dai PC dell'account (<c>GET v1/vpn/devices</c>, pubblico),
    /// per indirizzo: dalla 2.10.2 non dall'elenco di tutta la rete, che c'è solo con la VPN accesa. Se non c'è, il nome del
    /// computer come lo registra la VPN.
    /// </summary>
    private async Task<string> DeviceNameAsync(CancellationToken ct)
    {
        if (_deviceName is null)
        {
            var mine = await CallAsync(async (token, c) =>
            {
                using var client = new VpnDashboardClient(Account.ServerUrl, _handler);
                return await client.GetAccountDevicesAsync(token, c);
            }, ct);
            _deviceName = PlanciaModel.DeviceName(mine, ThisPcAddress(), Environment.MachineName);
        }
        return _deviceName;
    }

    /// <summary>
    /// Connessioni riusate fra i pezzi dei trasferimenti (una stretta di mano TLS in meno per pezzo); rinnovate ogni due
    /// minuti, così un cambio di rete o di indirizzo del server non resta attaccato a una connessione vecchia.
    /// </summary>
    private static readonly SocketsHttpHandler FilesHandler = new() { PooledConnectionLifetime = TimeSpan.FromMinutes(2) };

    /// <summary>
    /// Le chiamate dei trasferimenti a pezzi (<see cref="VpnTransferManager"/>): token dell'account (rinnovato una volta se
    /// scaduto) e nome di questo PC. Nessun tempo massimo per tutta la richiesta della rotta vecchia: un file grande su una
    /// rete lenta non deve fallire per la grandezza (lo ferma «Annulla»); i pezzi hanno il loro.
    /// </summary>
    string IVpnFileSession.AccountKey =>
        Account.SignedIn ? Account.Username + "@" + SyncHttp.NormalizeUrl(Account.ServerUrl) : "";

    async Task<T> IVpnFileSession.CallAsync<T>(Func<VpnFileTransferClient, string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var device = await DeviceNameAsync(ct);
        return await CallAsync(async (token, c) =>
        {
            using var client = new VpnFileTransferClient(Account.ServerUrl, device, _handler ?? FilesHandler, transferTimeout: Timeout.InfiniteTimeSpan);
            return await call(client, token, c);
        }, ct);
    }

    /// <summary>«Invia testo»: un breve testo a un altro PC dell'account (viaggia come file <see cref="VpnTextMessage.FileName"/>).</summary>
    public async Task SendTextAsync(string to, string text, CancellationToken ct = default)
    {
        var bytes = VpnTextMessage.Encode(text);
        var device = await DeviceNameAsync(ct);
        await CallAsync(async (token, c) =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var client = new VpnFileTransferClient(Account.ServerUrl, device, _handler);
            await client.SendAsync(token, to, VpnTextMessage.FileName, stream, c);
            return true;
        }, ct);
    }

    /// <summary>«Aggiorna marshmelloVPN» a un altro dispositivo dell'account (viaggia come file <see cref="RemoteUpdate.FileName"/>).</summary>
    public async Task SendUpdateCommandAsync(string to, CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        var bytes = RemoteUpdate.Body(device);
        await CallAsync(async (token, c) =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var client = new VpnFileTransferClient(Account.ServerUrl, device, _handler);
            await client.SendAsync(token, to, RemoteUpdate.FileName, stream, c);
            return true;
        }, ct);
    }

    /// <summary>Il nome di questo PC nell'account (quello che vedono gli altri dispositivi).</summary>
    public Task<string> MyDeviceNameAsync(CancellationToken ct = default) => DeviceNameAsync(ct);

    /// <summary>Un passo dell'aggiornamento a chi l'ha chiesto (viaggia come file <see cref="RemoteUpdate.StatusFileName"/>).</summary>
    public async Task SendUpdateStatusAsync(string to, string body, CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(body);
        await CallAsync(async (token, c) =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var client = new VpnFileTransferClient(Account.ServerUrl, device, _handler);
            await client.SendAsync(token, to, RemoteUpdate.StatusFileName, stream, c);
            return true;
        }, ct);
    }

    /// <summary>
    /// La rotta di prima (<c>accept</c>), solo per testi e comandi, che sono piccoli: i file dell'utente passano dai
    /// «Trasferimenti» (<see cref="VpnTransferManager"/>).
    /// </summary>
    private async Task<string> AcceptAsync(IncomingFile file, string folder, CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        return await CallAsync(async (token, c) =>
        {
            using var client = new VpnFileTransferClient(Account.ServerUrl, device, _handler);
            return await client.AcceptAsync(token, file, folder, c);
        }, ct);
    }

    /// <summary>Ritira dal server un comando o un avanzamento (lo toglie da lì) e ne restituisce il testo (piccolo).</summary>
    public async Task<string> TakeCommandAsync(IncomingFile file, CancellationToken ct = default)
    {
        var folder = Path.Combine(Path.GetTempPath(), "marshmelloVPN-comandi", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = await AcceptAsync(file, folder, ct);
            return new FileInfo(path).Length <= RemoteUpdate.MaxBytes ? await File.ReadAllTextAsync(path, ct) : "";
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Un testo in arrivo: lo ritira dal server (in una cartella temporanea che poi si cancella) e lo restituisce.</summary>
    public async Task<string> ReceiveTextAsync(IncomingFile file, CancellationToken ct = default)
    {
        var folder = Path.Combine(Path.GetTempPath(), "marshmelloVPN-testi", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = await AcceptAsync(file, folder, ct);
            var info = new FileInfo(path);
            if (info.Length > VpnTextMessage.MaxBytes)
                throw new IOException("Il testo ricevuto è troppo lungo.");
            return VpnTextMessage.Decode(await File.ReadAllBytesAsync(path, ct));
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task<IReadOnlyList<IncomingFile>> ListIncomingAsync(CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        return await CallAsync(async (token, c) =>
        {
            using var client = new VpnFileTransferClient(Account.ServerUrl, device, _handler);
            return await client.ListIncomingAsync(token, c);
        }, ct);
    }

    /// <summary>
    /// «Accedi…», «Registrati…» e «Cambia utente…»: l'account diventa quello di marshmelloVPN (salvato con DPAPI nella cartella
    /// dell'utente). Senza account, o con lo stesso utente, è un semplice accesso (anche per rimettere a posto una password
    /// cambiata). Con un altro utente il PC passa al nuovo account (<see cref="AccountSwitch"/>): se il PC è ancora del vecchio
    /// lo si sposta col segreto del vecchio; se la sua password salvata non vale più non si può, e si dice come rimediare.
    /// </summary>
    /// <param name="registrationCode">Se c'è, prima si crea l'account (poi si entra come sempre).</param>
    public async Task<AccountSwitchResult> SwitchUserAsync(string url, string username, string password, string? registrationCode = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(_workFolder);
        if (registrationCode is not null)
        {
            using var register = new SyncService(OwnStatePath, handler: _handler);
            await register.RegisterAsync(url, username, password, registrationCode, ct);
        }
        var current = Account;
        AccountSwitchResult result;
        if (!current.SignedIn || SameUser(current, url, username))
        {
            using var sync = new SyncService(OwnStatePath, handler: _handler);
            bool must = await sync.SignInAsync(url, username, password, ct);
            result = new AccountSwitchResult(false, null, must);
        }
        else
        {
            // una password già rifiutata in questa sessione conta come cambiata anche se RdpManager non l'ha segnato nel suo file
            if (_session.IsStopped && !current.State.PasswordChanged && !current.State.CredentialsRejected)
                current = current with { State = CopyRejected(current.State) };
            var address = ThisPcAddress();
            try
            {
                result = await AccountSwitch.RunAsync(current, url, username, password, address, OwnStatePath, _handler, ct);
            }
            catch (PasswordChangedException)
            {
                throw new PasswordChangedException(PlanciaText.CannotSwitchMessage(current.Username));
            }
        }
        _session = NewSession();
        _deviceName = null;
        return result;
    }

    /// <summary>Indirizzo di questo PC per lo spostamento e per il suo nome nella VPN: prima quello del profilo, poi quello visto
    /// sulla scheda (adesso o l'ultima volta), e se non c'è niente resta vuoto (allora si cerca per nome).</summary>
    private string ThisPcAddress()
    {
        if (_profileAddress() is { Length: > 0 } fromProfile)
            return fromProfile;
        if (MyAddress.Length > 0)
            return MyAddress;
        return RememberedAddress();
    }

    private string RememberedPath => Path.Combine(_workFolder, "indirizzo-pc.txt");

    private string RememberedAddress()
    {
        try
        {
            return File.Exists(RememberedPath) ? File.ReadAllText(RememberedPath).Trim() : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>Ricorda l'ultimo indirizzo visto sulla scheda della VPN (serve a spostare il PC anche a VPN spenta e profilo illeggibile).</summary>
    public void RememberAddress(string address)
    {
        address = (address ?? "").Trim();
        if (address.Length == 0 || address == RememberedAddress())
            return;
        try
        {
            Directory.CreateDirectory(_workFolder);
            File.WriteAllText(RememberedPath, address);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // non ricordato: si ritenta alla prossima occhiata
        }
    }

    /// <summary>C'è un account di marshmelloVPN che nasconde quello di RdpManager (che pure c'è): si può tornare a seguire RdpManager.</summary>
    public bool CanFollowRdpManager =>
        Account.Source == VpnAccountSource.Own && SyncState.Load(_rdpManagerState) is { SignedIn: true, ServerUrl.Length: > 0 };

    /// <summary>
    /// «Segui l'account di RdpManager»: il PC passa davvero all'account di RdpManager, come in un cambio utente
    /// (<see cref="AccountSwitch.FollowRdpManagerAsync"/>): accesso con la password salvata da RdpManager, spostamento del PC
    /// dall'account proprio col suo segreto, e solo dopo <c>account.sync</c> diventa <c>account-precedente.sync</c>. Se lo
    /// spostamento non riesce non cambia niente e l'eccezione dice perché.
    /// </summary>
    public async Task<AccountSwitchResult> FollowRdpManagerAsync(CancellationToken ct = default)
    {
        if (!CanFollowRdpManager)
            throw new InvalidOperationException("Su questo PC non c'è un account di RdpManager da seguire.");
        var current = Account;
        // una password già rifiutata in questa sessione conta come cambiata anche se non è ancora segnata nel file
        if (_session.IsStopped && !current.State.PasswordChanged && !current.State.CredentialsRejected)
            current = current with { State = CopyRejected(current.State) };
        AccountSwitchResult result;
        try
        {
            result = await AccountSwitch.FollowRdpManagerAsync(current, SyncState.Load(_rdpManagerState), ThisPcAddress(), OwnStatePath,
                _handler, ct);
        }
        catch (PasswordChangedException)
        {
            throw new PasswordChangedException(PlanciaText.CannotSwitchMessage(current.Username));
        }
        _session = NewSession();
        _deviceName = null;
        return result;
    }

    private static bool SameUser(VpnAccount current, string url, string username)
    {
        try
        {
            return string.Equals(SyncHttp.NormalizeUrl(current.ServerUrl), SyncHttp.NormalizeUrl(url), StringComparison.OrdinalIgnoreCase)
                && string.Equals(SyncCrypto.NormalizeUser(current.Username), SyncCrypto.NormalizeUser(username), StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static SyncState CopyRejected(SyncState s) => new()
    {
        ServerUrl = s.ServerUrl, Username = s.Username, ProtectedPassword = s.ProtectedPassword, ProtectedToken = s.ProtectedToken,
        MustChangePassword = s.MustChangePassword, PasswordChanged = s.PasswordChanged, CredentialsRejected = true,
    };

    /// <summary>
    /// «Cambia password…» e «Scegli la tua password»: senza <paramref name="current"/> si usa la password salvata (accesso con la
    /// provvisoria). Con l'account di RdpManager non si chiama il server: si cambia da RdpManager (il suo file è in sola lettura).
    /// </summary>
    public async Task ChangePasswordAsync(string? current, string next, CancellationToken ct = default)
    {
        if (Account.Source == VpnAccountSource.RdpManager)
            throw new InvalidOperationException(PlanciaText.ChangePasswordFromRdpManager);
        if (string.IsNullOrEmpty(current))
        {
            if (!PasswordProtector.TryUnprotect(Account.State.ProtectedPassword, out current) || string.IsNullOrEmpty(current))
                throw new InvalidOperationException("La password dell'account salvata su questo PC non si legge più: rifai l'accesso con «Accedi…».");
        }
        using (var sync = new SyncService(OwnStatePath, handler: _handler))
            await sync.ChangePasswordAsync(current, next, ct);
        _session = NewSession();
        _deviceName = null;
    }
}
