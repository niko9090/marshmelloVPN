using System.Text;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// L'occhiata dell'icona alla rete (ogni minuto, anche a plancia chiusa, e ogni volta che la plancia aggiorna l'elenco):
/// avvisa quando un PC seguito si accende o si spegne, scrive i nomi dei PC per il file hosts (pc-fisso.vpn), passa al
/// servizio l'indirizzo che il server ha adesso nella sua rete e impara dai PC accesi come accenderli quando saranno
/// spenti (indirizzi fisici e reti locali).
/// </summary>
internal sealed class NetworkWatcher
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InfoRefresh = TimeSpan.FromMinutes(10);

    private readonly NetworkBackend _net;
    private readonly string _namesPath;
    private readonly string _serverLanPath;
    private readonly PresenceWatcher _presence = new();
    private readonly Func<string, Task<PeerInfo?>> _askInfo;
    private string? _namesWritten;
    private int _learning;
    private DateTime _lastLoadUtc = DateTime.MinValue;

    /// <param name="serverLanPath">Dove scrivere l'indirizzo del server nella sua rete (predefinito: accanto a nomi.txt).</param>
    public NetworkWatcher(NetworkBackend net, string namesPath, string userFolder, Func<string, Task<PeerInfo?>>? askInfo = null,
        string? serverLanPath = null)
    {
        _net = net;
        _namesPath = namesPath;
        _serverLanPath = serverLanPath ?? Path.Combine(Path.GetDirectoryName(namesPath)!, VpnServerLan.FileName);
        Follow = new FollowList(Path.Combine(userFolder, FollowList.FileName));
        Known = new KnownPeers(Path.Combine(userFolder, "pc-conosciuti.json"));
        _askInfo = askInfo ?? (async address => (await PeerClient.InfoAsync(address))?.Info);
        _net.DevicesLoaded += Process;
        _net.ServerLanLoaded += ProcessServerLan;
    }

    public FollowList Follow { get; }
    public KnownPeers Known { get; }
    public IReadOnlyList<VpnDashboardRow> Rows { get; private set; } = [];

    /// <summary>Un PC seguito si è acceso o spento (sul thread di chi ha letto l'elenco: quello dell'interfaccia).</summary>
    public event Action<IReadOnlyList<PresenceChange>>? PresenceChanged;

    /// <summary>Il giro del timer: legge l'elenco se nessuno l'ha letto da poco (la plancia aperta lo legge ogni 30 s).</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        _net.Reload();
        if (!_net.Account.SignedIn || SteadyClock.UtcNow - _lastLoadUtc < Interval - TimeSpan.FromSeconds(15))
            return;
        try
        {
            // → DevicesLoaded → Process. Senza elenco (VPN non collegata) niente Process: gli avvisi dei PC seguiti restano
            // com'erano, invece di vedere tutti «non più in linea»; l'indirizzo del server nella sua rete arriva lo stesso
            await _net.GetDevicesAsync(ct);
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or OperationCanceledException)
        {
            // in sottofondo: server che non risponde o rete assente, si riprova al prossimo giro
        }
    }

    internal void Process(IReadOnlyList<VpnDashboardDevice> devices)
    {
        _lastLoadUtc = SteadyClock.UtcNow;
        var rows = VpnDashboardModel.FromDevices(devices, DateTimeOffset.UtcNow).Rows;
        Rows = rows;
        WriteNames(rows);
        var changes = _presence.Update(rows.Select(r => (r.Device, r.Connected)), Follow.Names);
        if (changes.Count > 0)
            PresenceChanged?.Invoke(changes);
        _ = LearnAsync(rows);
    }

    /// <summary>
    /// endpoint-lan.txt per il servizio: l'indirizzo che il server pubblica adesso per la sua rete. Riscritto solo se
    /// cambia; se il server non lo pubblica più il file si toglie (torna a valere il profilo).
    /// </summary>
    internal void ProcessServerLan(string published)
    {
        try
        {
            VpnServerLan.Write(_serverLanPath, published);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // un altro utente lo sta scrivendo nello stesso momento: si riprova al prossimo giro
        }
    }

    /// <summary>nomi.txt per il servizio (che li mette nel file hosts come nome.vpn); riscritto solo se cambia.</summary>
    private void WriteNames(IReadOnlyList<VpnDashboardRow> rows)
    {
        var text = VpnHostNames.FormatList(rows.Where(r => r.Address.Length > 0).Select(r => (r.Device, r.Address)));
        if (text == _namesWritten)
            return;
        try
        {
            if (!File.Exists(_namesPath) || File.ReadAllText(_namesPath, Encoding.UTF8) != text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_namesPath)!);
                var tmp = _namesPath + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, _namesPath, overwrite: true);
            }
            _namesWritten = text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // un altro utente lo sta scrivendo nello stesso momento: si riprova al prossimo giro
        }
    }

    /// <summary>Chiede «info» ai PC accesi che non sente da un po' e ricorda come accenderli.</summary>
    private async Task LearnAsync(IReadOnlyList<VpnDashboardRow> rows)
    {
        if (Interlocked.Exchange(ref _learning, 1) == 1)
            return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var due = rows.Where(r => r.Connected && r.Address.Length > 0 && !PlanciaModel.IsThisPc(r, _net.MyAddress)
                                      && (Known.SeenUtc(r.Device) is not { } seen || now - seen > InfoRefresh)).ToList();
            if (due.Count == 0)
                return;
            var answers = await Task.WhenAll(due.Select(async r => (Row: r, Info: await SafeAskAsync(r.Address))));
            bool changed = false;
            foreach (var (row, info) in answers)
                if (info is not null)
                    changed |= Known.Remember(row.Device, row.Address, info, now);
            if (changed)
                Known.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _learning, 0);
        }
    }

    private async Task<PeerInfo?> SafeAskAsync(string address)
    {
        try
        {
            return await _askInfo(address);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Si può provare ad accendere questo PC (spento e se ne conosce l'indirizzo fisico).</summary>
    public bool CanWake(VpnDashboardRow row) => !row.Connected && WakePlanner.CanWake(Known.Find(row.Device));

    /// <summary>
    /// «Accendi»: se questo PC è nella stessa rete manda lui il pacchetto magico; altrimenti lo chiede a un PC acceso della
    /// VPN che si trova nella rete del PC spento. Restituisce il testo per l'utente.
    /// </summary>
    public async Task<string> WakeAsync(VpnDashboardRow target, Func<PeerInfo>? localInfo = null, Func<IEnumerable<string>, int>? sendLocal = null,
        Func<string, IReadOnlyList<string>, Task<PeerMessage?>>? askWake = null)
    {
        var info = Known.Find(target.Device);
        if (!WakePlanner.CanWake(info))
            return WakePlanner.UnknownText(target.Name);
        var self = (localInfo ?? (() => LocalNetworks.Collect(Environment.MachineName)))();
        if (WakePlanner.SameNetwork(info!, self) && (sendLocal ?? MagicPacketSender.Send)(info!.Macs) > 0)
            return WakePlanner.SentLocallyText(target.Name);

        var online = Rows.Where(r => r.Connected && r.Address.Length > 0 && !PlanciaModel.IsThisPc(r, _net.MyAddress)).ToList();
        var now = DateTimeOffset.UtcNow;
        var candidates = await Task.WhenAll(online.Select(async r =>
        {
            var fresh = await SafeAskAsync(r.Address);
            if (fresh is not null)
                Known.Remember(r.Device, r.Address, fresh, now);
            return new WakeRelayCandidate(r.Device, r.Address, fresh ?? Known.Find(r.Device));
        }));
        var relays = WakePlanner.Relays(info!, candidates);
        if (relays.Count == 0)
            return WakePlanner.NoRelayText(target.Name);
        string? lastError = null;
        foreach (var relay in relays)
        {
            PeerMessage? reply;
            try
            {
                reply = await (askWake ?? ((address, macs) => PeerClient.WakeAsync(address, macs)))(relay.Address, info!.Macs);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
            {
                reply = null;
            }
            if (reply is { Error.Length: 0 })
                return WakePlanner.SentText(target.Name, relay.Name);
            lastError = reply?.Error is { Length: > 0 } e ? $"{relay.Name}: {e}" : $"{relay.Name} non ha risposto";
        }
        return $"Non sono riuscito a far accendere {target.Name} ({lastError}).";
    }
}
