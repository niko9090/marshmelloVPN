using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.ComponentModel;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>L'icona nell'area di notifica con il menu: stato, IP, Connetti/Disconnetti, due impostazioni, aggiornamenti, Esci.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly string _programData;
    private readonly string _exePath;
    private readonly ScControl _control = new();
    private readonly AutoStartManager _autoStart;
    private readonly NotifyIcon _icon = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private readonly ToolStripMenuItem _statusItem = new("Stato: …") { Enabled = false };
    private readonly ToolStripMenuItem _ipItem = new("Indirizzo IP: —") { Enabled = false };
    private readonly ToolStripMenuItem _toggleItem = new("Connetti");
    private readonly ToolStripMenuItem _autoStartItem = new("Avvia con Windows") { CheckOnClick = false };
    private readonly ToolStripMenuItem _reconnectItem = new("Riconnetti da solo se cade") { CheckOnClick = false };
    private readonly ToolStripMenuItem _updateItem = new("Cerca aggiornamenti");
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60_000 };
    private readonly HttpClient _http = new();
    private readonly SelfUpdater _updater;
    private DateTime? _lastUpdateCheckUtc;
    private ReleaseInfo? _available;
    private Version? _notified;
    private bool _updating;
    private ClientSettings _settings;
    private Icon? _currentIcon;
    private string _lastStateKey = "";

    public TrayApp(string programData, string exePath)
    {
        _programData = programData;
        _exePath = exePath;
        _autoStart = new AutoStartManager(new RegistryRunStore(), exePath);
        _updater = new SelfUpdater(_http, AppInfo.Version, UpdateDownloader.DefaultFolder, new ElevatedInstallerLauncher(exePath));
        _settings = ClientSettings.Load(ClientPaths.Settings(programData));

        // la voce di avvio automatico segue sempre le impostazioni (e si corregge se il programma è stato spostato)
        TryApplyAutoStart(_settings.AvviaConWindows);

        var menu = new ContextMenuStrip();
        var loadConfigItem = new ToolStripMenuItem("Carica file di configurazione…");
        loadConfigItem.Click += (_, _) => LoadConfigFile();
        menu.Items.AddRange([_statusItem, _ipItem, new ToolStripSeparator(), _toggleItem, loadConfigItem, new ToolStripSeparator(),
            _autoStartItem, _reconnectItem, new ToolStripSeparator(), _updateItem, new ToolStripSeparator(),
            new ToolStripMenuItem("Esci", null, (_, _) => ExitApp())]);
        _updateItem.Click += (_, _) => OnUpdateItem();
        _toggleItem.Click += (_, _) => ToggleConnection();
        _autoStartItem.Click += (_, _) => SetAutoStart(!_settings.AvviaConWindows);
        _reconnectItem.Click += (_, _) => SetReconnect(!_settings.RiconnettiDaSolo);
        _icon.ContextMenuStrip = menu;
        _icon.Visible = true;
        _icon.DoubleClick += (_, _) => ToggleConnection();
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        // aggiornamenti: un controllo poco dopo l'avvio, poi ogni 12 ore (il timer guarda ogni minuto se è ora)
        _icon.BalloonTipClicked += (_, _) => { if (_available is not null) InstallUpdate(_available); };
        _updateTimer.Tick += (_, _) => { if (SelfUpdater.IsDue(_lastUpdateCheckUtc, DateTime.UtcNow)) CheckForUpdates(manual: false); };
        _updateTimer.Start();

        // all'accesso: se l'utente vuole l'avvio automatico e il servizio è fermo, lo accende
        if (_settings.AvviaConWindows && _control.Exists(ClientPaths.ServiceName) && _control.Query(ClientPaths.ServiceName) == TunnelState.Spento)
            TryStart();
        Refresh();

        // primo avvio, nessun profilo su questo PC: si chiede il file di configurazione (una volta sola per avvio dell'icona)
        if (ClientProfile.Load(ClientPaths.ProfileCandidates(Path.GetDirectoryName(exePath)!, programData)) is { Config: null, Path: null })
        {
            _firstRun = new System.Windows.Forms.Timer { Interval = 1500 };
            _firstRun.Tick += (_, _) =>
            {
                _firstRun.Stop();
                var answer = MessageBox.Show("marshmelloVPN non è ancora configurata su questo PC.\n\nScegli il file di configurazione (.rdpmconfig) che ti ha dato chi gestisce il server.",
                    "marshmelloVPN", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
                if (answer == DialogResult.OK)
                    LoadConfigFile();
            };
            _firstRun.Start();
        }
    }

    private System.Windows.Forms.Timer? _firstRun;
    private bool _loading;

    /// <summary>«Carica file di configurazione…»: sceglie il file, lo applica (chiave, registrazione, servizio, tunnel) e mostra il riepilogo.</summary>
    private async void LoadConfigFile()
    {
        if (_loading || ConfigCommand.PickFile() is not { } path)
            return;
        _loading = true;
        try
        {
            await ConfigCommand.RunAsync(path, _exePath, _programData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            MessageBox.Show("Configurazione non riuscita: " + ex.Message, "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _loading = false;
            Refresh();
        }
    }

    private bool ServiceInstalled => _control.Exists(ClientPaths.ServiceName);

    private void Refresh()
    {
        _settings = ClientSettings.Load(ClientPaths.Settings(_programData)); // riletto: lo può cambiare anche altro
        _autoStartItem.Checked = _settings.AvviaConWindows;
        _reconnectItem.Checked = _settings.RiconnettiDaSolo;

        bool installed = ServiceInstalled;
        var state = installed ? _control.Query(ClientPaths.ServiceName) : TunnelState.Spento;
        VpnStatus? details = null;
        if (state == TunnelState.Acceso)
        {
            try
            {
                details = VpnStatus.Parse(File.ReadAllText(ClientPaths.Status(_programData)));
            }
            catch (IOException)
            {
            }
        }
        var text = ClientStatusText.Describe(state, details, DateTime.UtcNow, installed);
        var profile = ClientProfile.Load(ClientPaths.ProfileCandidates(Path.GetDirectoryName(_exePath)!, _programData));

        _statusItem.Text = "Stato: " + text;
        _ipItem.Text = "Indirizzo IP: " + ClientStatusText.Address(state == TunnelState.Acceso ? profile.IpAddress : "");
        bool on = state is TunnelState.Acceso or TunnelState.InAvvio;
        _toggleItem.Text = on ? "Disconnetti" : "Connetti";
        _toggleItem.Enabled = state is not (TunnelState.InArresto);
        _icon.Text = Truncate("marshmelloVPN - " + text, 63);

        var key = text;
        if (key != _lastStateKey)
        {
            _lastStateKey = key;
            var old = _currentIcon;
            _currentIcon = MakeIcon(text switch
            {
                "Connesso" => Color.FromArgb(46, 160, 67),
                "Non connesso" or "Servizio non installato" => Color.Gray,
                "Errore del servizio" => Color.Firebrick,
                _ => Color.Orange,
            });
            _icon.Icon = _currentIcon;
            old?.Dispose();
        }
    }

    private void ToggleConnection()
    {
        try
        {
            if (!ServiceInstalled)
            {
                var risposta = MessageBox.Show("Il servizio della VPN non è installato su questo PC. Installarlo ora? (serve l'autorizzazione di amministratore)",
                    "marshmelloVPN", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (risposta == DialogResult.Yes)
                    RunElevated("--installa-servizio");
                Refresh();
                return;
            }
            var state = _control.Query(ClientPaths.ServiceName);
            if (state is TunnelState.Acceso or TunnelState.InAvvio)
                _control.Stop(ClientPaths.ServiceName);
            else
                ServiceStarter.StartManual(ClientPaths.ServiceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            MessageBox.Show(ex.Message, "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        Refresh();
    }

    private void SetAutoStart(bool enabled)
    {
        if (!Save(_settings with { AvviaConWindows = enabled }))
            return;
        TryApplyAutoStart(enabled);
        Refresh();
    }

    private void SetReconnect(bool enabled)
    {
        if (Save(_settings with { RiconnettiDaSolo = enabled }))
            Refresh();
    }

    private bool Save(ClientSettings settings)
    {
        try
        {
            settings.Save(ClientPaths.Settings(_programData));
            _settings = settings;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("Le impostazioni non si riescono a salvare: " + ex.Message, "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void TryApplyAutoStart(bool enabled)
    {
        try
        {
            TrayAutoStart.Apply(RegistryRunStore.Machine, _autoStart, enabled);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
        }
    }

    private void TryStart()
    {
        try
        {
            ServiceStarter.StartManual(ClientPaths.ServiceName);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void RunElevated(string argument)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(_exePath, argument) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit();
        }
        catch (Win32Exception) // UAC rifiutato
        {
        }
    }

    private void OnUpdateItem()
    {
        if (_available is not null)
            InstallUpdate(_available);
        else
            CheckForUpdates(manual: true);
    }

    /// <summary>
    /// Controllo dell'ultima release. Automatico: se c'è una versione nuova lo dice una volta con un fumetto e la voce del menu
    /// diventa «Installa aggiornamento». Dal menu: dice anche «nessun aggiornamento» o «non raggiungibile» e propone di installare.
    /// </summary>
    private async void CheckForUpdates(bool manual)
    {
        if (_updating)
            return;
        _updating = true;
        _lastUpdateCheckUtc = DateTime.UtcNow;
        ReleaseInfo? install = null;
        try
        {
            var result = await _updater.CheckAsync();
            if (result is { Status: UpdateCheckStatus.NewerAvailable, Release: { } release })
            {
                _available = release;
                _updateItem.Text = $"Installa aggiornamento {release.Version.ToString(3)}";
                if (manual)
                {
                    var answer = MessageBox.Show($"È disponibile marshmelloVPN {release.Version.ToString(3)} (questa è la {AppInfo.VersionText}).\n\nInstallarla adesso? Serve l'autorizzazione di amministratore; la VPN si spegne per pochi secondi.",
                        "marshmelloVPN", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (answer == DialogResult.Yes)
                        install = release;
                }
                else if (_notified != release.Version)
                {
                    _notified = release.Version;
                    _icon.ShowBalloonTip(15000, "marshmelloVPN", $"È disponibile la versione {release.Version.ToString(3)}: fai clic qui (o «Installa aggiornamento» nel menu) per installarla.", ToolTipIcon.Info);
                }
            }
            else if (manual)
            {
                MessageBox.Show(result.Status == UpdateCheckStatus.UpToDate
                        ? $"marshmelloVPN è aggiornata (versione {AppInfo.VersionText})."
                        : "Non riesco a controllare gli aggiornamenti adesso (rete assente o GitHub non raggiungibile). Riprova più tardi.",
                    "marshmelloVPN", MessageBoxButtons.OK, result.Status == UpdateCheckStatus.UpToDate ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _updating = false;
        }
        if (install is not null)
            InstallUpdate(install);
    }

    /// <summary>Scarica e verifica l'installer, lo avvia elevato e silenzioso, poi chiude l'icona (la riapre l'installer).</summary>
    private async void InstallUpdate(ReleaseInfo release)
    {
        if (_updating)
            return;
        _updating = true;
        _updateItem.Enabled = false;
        _updateItem.Text = "Scaricamento dell'aggiornamento…";
        try
        {
            var result = await _updater.DownloadAndInstallAsync(release);
            if (result.Status == SelfUpdateStatus.Started)
            {
                ExitApp();
                return;
            }
            MessageBox.Show(result.Message, "marshmelloVPN", MessageBoxButtons.OK,
                result.Status == SelfUpdateStatus.Declined ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        finally
        {
            _updating = false;
            _updateItem.Enabled = true;
            _updateItem.Text = _available is { } a ? $"Installa aggiornamento {a.Version.ToString(3)}" : "Cerca aggiornamenti";
        }
    }

    private void ExitApp()
    {
        _timer.Stop();
        _updateTimer.Stop();
        _updateTimer.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _currentIcon?.Dispose();
        ExitThread();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static Icon MakeIcon(Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 2, 2, 28, 28);
            using var pen = new Pen(Color.White, 3);
            g.DrawLine(pen, 9, 17, 14, 22);
            g.DrawLine(pen, 14, 22, 23, 10);
        }
        var handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
