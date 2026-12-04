using System.Diagnostics;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// Il collegamento della plancia al server (rdpm-sync): elenco dei PC della rete, invio e ricezione dei file, accesso
/// all'account. Lo usano la finestra della plancia e l'icona (che controlla i file in arrivo anche a finestra chiusa).
/// </summary>
internal sealed class NetworkBackend
{
    private readonly string _workFolder;
    private readonly string _rdpManagerState;
    private readonly Func<string> _myAddress;
    private VpnAccountSession _session;
    private string? _deviceName;

    /// <param name="myAddress">Indirizzo VPN di questo PC (dal profilo): serve a riconoscersi nell'elenco.</param>
    public NetworkBackend(Func<string> myAddress, string? workFolder = null, string? appDataFolder = null)
    {
        _workFolder = workFolder ?? ClientConfigApplier.DefaultWorkFolder();
        _rdpManagerState = VpnAccount.RdpManagerStatePath(appDataFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        _myAddress = myAddress;
        _session = NewSession();
    }

    private string OwnStatePath => VpnAccount.OwnStatePath(_workFolder);

    private VpnAccountSession NewSession() => new(VpnAccount.Resolve(OwnStatePath, _rdpManagerState), OwnStatePath);

    public VpnAccount Account => _session.Account;

    public string MyAddress => _myAddress();

    /// <summary>Rilegge gli account (dopo «Accedi…», o se RdpManager ha cambiato il suo).</summary>
    public void Reload()
    {
        var fresh = VpnAccount.Resolve(OwnStatePath, _rdpManagerState);
        if (fresh.Source != Account.Source || fresh.Username != Account.Username || fresh.ServerUrl != Account.ServerUrl)
        {
            _session = new VpnAccountSession(fresh, OwnStatePath);
            _deviceName = null;
        }
    }

    public async Task<IReadOnlyList<VpnDashboardDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        var devices = await _session.CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl);
            return await client.GetDevicesAsync(token, c);
        }, ct);
        var rows = VpnDashboardModel.FromDevices(devices, DateTimeOffset.UtcNow).Rows;
        _deviceName = PlanciaModel.DeviceName(rows, MyAddress, Environment.MachineName);
        DevicesLoaded?.Invoke(devices);
        return devices;
    }

    /// <summary>Rinomina un PC del proprio account sul server (lo vedono così tutti i PC dell'account).</summary>
    public async Task RenameDeviceAsync(string name, string newName, CancellationToken ct = default)
    {
        await _session.CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl);
            await client.RenameDeviceAsync(token, name, newName, c);
            return true;
        }, ct);
        _deviceName = null; // se era questo PC, il nome per lo scambio di file si rilegge dall'elenco
    }

    /// <summary>Toglie dalla rete un PC del proprio account.</summary>
    public async Task RemoveDeviceAsync(string name, CancellationToken ct = default)
    {
        await _session.CallAsync(async (token, c) =>
        {
            using var client = new VpnDashboardClient(Account.ServerUrl);
            await client.RemoveDeviceAsync(token, name, c);
            return true;
        }, ct);
    }

    /// <summary>L'elenco dei PC è stato appena letto (dalla plancia o dall'occhiata dell'icona).</summary>
    public event Action<IReadOnlyList<VpnDashboardDevice>>? DevicesLoaded;

    /// <summary>Il nome di questo PC nella VPN; la prima volta lo si ricava dall'elenco del server.</summary>
    private async Task<string> DeviceNameAsync(CancellationToken ct)
    {
        if (_deviceName is null)
            await GetDevicesAsync(ct);
        return _deviceName ?? VpnProvisioning.SafeName(Environment.MachineName);
    }

    public async Task SendFileAsync(string to, string path, CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        await _session.CallAsync(async (token, c) =>
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var client = new VpnFileTransferClient(Account.ServerUrl, device);
            await client.SendAsync(token, to, Path.GetFileName(path), stream, c);
            return true;
        }, ct);
    }

    /// <summary>«Invia testo»: un breve testo a un altro PC dell'account (viaggia come file <see cref="VpnTextMessage.FileName"/>).</summary>
    public async Task SendTextAsync(string to, string text, CancellationToken ct = default)
    {
        var bytes = VpnTextMessage.Encode(text);
        var device = await DeviceNameAsync(ct);
        await _session.CallAsync(async (token, c) =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var client = new VpnFileTransferClient(Account.ServerUrl, device);
            await client.SendAsync(token, to, VpnTextMessage.FileName, stream, c);
            return true;
        }, ct);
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
        return await _session.CallAsync(async (token, c) =>
        {
            using var client = new VpnFileTransferClient(Account.ServerUrl, device);
            return await client.ListIncomingAsync(token, c);
        }, ct);
    }

    public async Task<string> AcceptAsync(IncomingFile file, string folder, CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        return await _session.CallAsync(async (token, c) =>
        {
            using var client = new VpnFileTransferClient(Account.ServerUrl, device);
            return await client.AcceptAsync(token, file, folder, c);
        }, ct);
    }

    public async Task RejectAsync(IncomingFile file, CancellationToken ct = default)
    {
        var device = await DeviceNameAsync(ct);
        await _session.CallAsync(async (token, c) =>
        {
            using var client = new VpnFileTransferClient(Account.ServerUrl, device);
            await client.RejectAsync(token, file, c);
            return true;
        }, ct);
    }

    /// <summary>«Accedi…»: l'account diventa quello di marshmelloVPN (salvato con DPAPI nella cartella dell'utente).</summary>
    public async Task SignInAsync(string url, string username, string password, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_workFolder);
        using (var sync = new SyncService(OwnStatePath))
            await sync.SignInAsync(url, username, password, ct);
        _session = NewSession();
        _deviceName = null;
    }

    /// <summary>
    /// I file in arrivo li presenta RdpManager se è aperto con lo stesso account (stesso PC, stesso nome nella VPN):
    /// controllarli anche qui farebbe comparire due volte la stessa richiesta.
    /// </summary>
    public bool RdpManagerHandlesIncomingFiles()
    {
        if (Account.Source != VpnAccountSource.RdpManager)
            return false;
        int session = Process.GetCurrentProcess().SessionId;
        var running = Process.GetProcessesByName("RdpManager");
        try
        {
            return running.Any(p => p.SessionId == session);
        }
        finally
        {
            foreach (var p in running)
                p.Dispose();
        }
    }
}
