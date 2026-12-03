using System.Security.Cryptography;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>
/// Account di questo PC sul server (account.sync nella cartella privata dell'utente). Password e token sono cifrati
/// con DPAPI (ambito utente): il file copiato su un altro PC o letto da un altro utente non serve a niente.
/// </summary>
public sealed class SyncState
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ServerUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string? ProtectedPassword { get; set; }
    public string? ProtectedToken { get; set; }

    public bool SignedIn => Username.Length > 0 && !string.IsNullOrEmpty(ProtectedPassword);

    public static SyncState Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<SyncState>(File.ReadAllText(path), JsonOptions) is { } s)
                return s;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // file illeggibile: si riparte da "non collegato"
        }
        return new SyncState();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// Account di questo PC sul server rdpm-sync (API: docs/sync-server-api.md del repository RdpManager): registrazione,
/// accesso e richiesta della VPN. La password non lascia il PC: al server va solo il segreto derivato (<see cref="SyncCrypto"/>).
/// </summary>
public sealed class SyncService : IDisposable
{
    private readonly string _statePath;
    private readonly int _iterations;
    // Il semaforo non si elimina mai: non ha risorse da liberare (non si usa AvailableWaitHandle) e una chiamata ancora in corso
    // alla chiusura, nel suo finally, farebbe Release su un semaforo eliminato («Cannot access a disposed object»).
    // La chiusura si segnala con _lifetime: chi aspetta o arriva dopo riceve OperationCanceledException.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private SyncHttp? _http;
    private string? _httpUrl;
    private byte[]? _key;
    private string? _auth;
    private string? _keyFor; // utente+password per cui _key vale

    public SyncState State { get; private set; }

    /// <param name="iterations">Costo delle derivazioni (PBKDF2): solo le prove lo abbassano.</param>
    public SyncService(string statePath, int iterations = SyncCrypto.Iterations)
    {
        _statePath = statePath;
        _iterations = iterations;
        State = SyncState.Load(statePath);
    }

    public bool SignedIn => State.SignedIn;

    private SyncHttp Http(string url)
    {
        url = SyncHttp.NormalizeUrl(url);
        if (_http is null || _httpUrl != url)
        {
            _http?.Dispose();
            _http = new SyncHttp(url);
            _httpUrl = url;
        }
        return _http;
    }

    private (string Auth, byte[] Key) Keys(string user, string password)
    {
        var id = SyncCrypto.NormalizeUser(user) + "\0" + password;
        if (_key is null || _auth is null || _keyFor != id)
        {
            (_auth, _key) = SyncCrypto.Derive(user, password, _iterations);
            _keyFor = id;
        }
        return (_auth, _key);
    }

    /// <summary>Registra l'account dall'app (la password non lascia il PC: parte solo il segreto derivato).</summary>
    public async Task RegisterAsync(string url, string username, string password, string? registrationCode, CancellationToken ct = default)
    {
        ValidateCredentials(username, password);
        var (auth, _) = await Task.Run(() => SyncCrypto.Derive(username, password, _iterations), ct);
        await Http(url).RegisterAsync(username.Trim(), auth, string.IsNullOrWhiteSpace(registrationCode) ? null : registrationCode.Trim(), ct);
    }

    /// <summary>Chiede al server la VPN per questo PC con l'account attuale (rifà il login se il token è scaduto).</summary>
    public async Task<VpnGrant> RequestVpnAsync(string pcName, string publicKey, CancellationToken ct = default)
    {
        if (!SignedIn || !PasswordProtector.TryUnprotect(State.ProtectedPassword, out var password) || password is null)
            throw new InvalidOperationException("Per la VPN serve prima l'accesso all'account.");
        await EnterAsync(ct);
        try
        {
            var http = Http(State.ServerUrl);
            var token = PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null
                ? saved
                : await LoginAsync(State.ServerUrl, State.Username, password, ct);
            try
            {
                return await http.RequestVpnDeviceAsync(token, pcName, publicKey, ct);
            }
            catch (SyncServerException ex) when (ex.Code == "unauthorized")
            {
                token = await LoginAsync(State.ServerUrl, State.Username, password, ct);
                return await http.RequestVpnDeviceAsync(token, pcName, publicKey, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Device => Environment.MachineName;

    /// <summary>Accesso: verifica utente e password sul server e ricorda il collegamento (password e token con DPAPI).</summary>
    /// <exception cref="SyncServerException">Credenziali rifiutate o troppi tentativi.</exception>
    /// <exception cref="SyncUnreachableException">Server non raggiungibile.</exception>
    public async Task SignInAsync(string url, string username, string password, CancellationToken ct = default)
    {
        ValidateCredentials(username, password);
        url = SyncHttp.NormalizeUrl(url);
        username = username.Trim();
        var (auth, key) = await Task.Run(() => SyncCrypto.Derive(username, password, _iterations), ct);
        var token = await Http(url).LoginAsync(username, auth, Device, ct);

        await EnterAsync(ct);
        try
        {
            State.ServerUrl = url;
            State.Username = username;
            State.ProtectedPassword = PasswordProtector.Protect(password);
            State.ProtectedToken = PasswordProtector.Protect(token);
            State.Save(_statePath);
            _auth = auth;
            _key = key;
            _keyFor = SyncCrypto.NormalizeUser(username) + "\0" + password;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void ValidateCredentials(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Indica il nome utente dell'account.");
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Indica la password dell'account.");
    }

    /// <summary>Esce dall'account: revoca il token (se il server risponde) e dimentica password, token e stato.</summary>
    public async Task SignOutAsync()
    {
        string? token = null;
        if (PasswordProtector.TryUnprotect(State.ProtectedToken, out var t))
            token = t;
        var url = State.ServerUrl;
        await EnterAsync(CancellationToken.None);
        try
        {
            State.ProtectedPassword = null;
            State.ProtectedToken = null;
            State.Save(_statePath);
            if (_key is not null)
                CryptographicOperations.ZeroMemory(_key);
            _key = null;
            _auth = null;
            _keyFor = null;
        }
        finally
        {
            _gate.Release();
        }
        if (token is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Http(url).LogoutAsync(token, cts.Token);
            }
            catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or ArgumentException or OperationCanceledException)
            {
                // il token scadrà da solo
            }
        }
    }

    private async Task<string> LoginAsync(string url, string user, string password, CancellationToken ct)
    {
        var (auth, _) = await Task.Run(() => Keys(user, password), ct);
        var token = await Http(url).LoginAsync(user, auth, Device, ct);
        State.ProtectedToken = PasswordProtector.Protect(token);
        State.Save(_statePath);
        return token;
    }

    private async Task EnterAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        _lifetime.Cancel();
        _http?.Dispose();
        if (_key is not null)
            CryptographicOperations.ZeroMemory(_key);
    }
}
