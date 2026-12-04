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
        return devices;
    }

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
