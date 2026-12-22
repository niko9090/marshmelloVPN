using System.Diagnostics;
using System.ComponentModel;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>Come parte l'icona: dall'utente (si apre la plancia), all'accesso a Windows (niente finestre), dopo un aggiornamento silenzioso.</summary>
internal enum TrayStart { OpenPlancia, Silent, AfterUpdate }

/// <summary>
/// L'icona nell'area di notifica: un marshmallow felice (VPN collegata), triste (problemi), addormentato (spenta) o in attesa.
/// Menu: plancia, stato, IP, Connetti/Disconnetti, impostazioni, aggiornamenti, Esci. Controlla anche i file in arrivo.
/// </summary>
internal sealed class TrayApp : ApplicationContext, IPlanciaHost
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
    private readonly ToolStripMenuItem _exitItem = new("Uscita da casa (tutto il traffico dal server)") { CheckOnClick = false };
    private readonly ToolStripMenuItem _httpsItem = new("Collegamento sempre via HTTPS") { CheckOnClick = false };
    private readonly ToolStripMenuItem _updateItem = new("Cerca aggiornamenti");
    private readonly ToolStripMenuItem _planciaItem = new("Apri plancia");
    private readonly NetworkBackend _net;
    private readonly FileReceiver _receiver;
    private readonly NetworkWatcher _watcher;
    private readonly VpnReconfirmer _reconfirm;
    private readonly System.Windows.Forms.Timer _watchTimer = new() { Interval = (int)NetworkWatcher.Interval.TotalMilliseconds };
    private readonly System.Windows.Forms.Timer _filesTimer = new() { Interval = VpnFileModel.CheckSeconds * 1000 };
    private readonly ToolStripMenuItem _messagesItem = new("Messaggi ricevuti…");
    private readonly ReceivedMessages _messages = new(ReceivedMessages.DefaultPath);
    private MessagesForm? _messagesForm;
    private readonly Control _invoker = new();
    private readonly EventWaitHandle _planciaSignal = PlanciaSignal.Create();
    private readonly RegisteredWaitHandle _planciaWait;
    private readonly ToolStripMenuItem _receiveItem = new("Cartella dei file ricevuti…");
    private readonly ToolStripMenuItem _transfersItem = new("Trasferimenti…");
    private readonly ToolStripMenuItem _parallelItem = new("Pezzi in parallelo");
    private readonly VpnTransferManager _transfers;
    private TransfersForm? _transfersForm;
    private readonly EventWaitHandle _sendSignal = SendToSignal.Create();
    private readonly RegisteredWaitHandle _sendWait;
    private SendToForm? _sendTo;
    private PlanciaForm? _plancia;
    private Action? _balloonAction;
    private TunnelState _lastState = TunnelState.Spento;
    private VpnStatus? _lastDetails;
    private string _lastText = "Non connesso";
    private string _myAddress = "";
    private string _profileAddress = "";
    private string _serverGuess = "";
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60_000 };
    private readonly HttpClient _http = new();
    private readonly SelfUpdater _updater;
    private DateTime? _lastUpdateCheckUtc;
    private ReleaseInfo? _available;
    private Version? _notified;
    private bool _updating;
    private UpdateStep? _updateStep;
    private int _shownPercent = -1;
    private bool _justUpdated;
    private System.Windows.Forms.Timer? _installWatch;
    private ServiceUpdateWatch? _serviceUpdate; // richiesta lasciata al servizio da questo PC (automatica o «Installa adesso»)
    private ReleaseInfo? _installWanted; // «Installa adesso» con un trasferimento in corso: parte quando finisce
    private (string From, Version Target)? _queuedRemote; // richiesta da un altro dispositivo in attesa dei trasferimenti
    private ClientSettings _settings;
    private Icon? _currentIcon;
    private string _lastStateKey = "";

    public TrayApp(string programData, string exePath, TrayStart start = TrayStart.OpenPlancia)
    {
        _invoker.CreateControl(); // per tornare sul thread dell'interfaccia dal segnale «apri la plancia»
        // l'elenco dei PC (dalla 2.10.2) solo dall'indirizzo interno e solo con il tunnel di questo PC collegato
        _net = new NetworkBackend(() => _myAddress, profileAddress: () => _profileAddress, tunnelUp: () => TunnelConnected,
            log: line => ServiceLog.Append(ClientPaths.Log(programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Icona: {line}"));
        // file a pezzi (2.9.0): invii e ricezioni con pausa, ripresa e annulla; quelli lasciati a metà ripartono da soli
        // (o restano in pausa, se l'utente l'aveva messa) con Restore, più sotto. Lo stato è nella cartella dei dati di
        // questo utente; i pezzi in parallelo si leggono dalle impostazioni a ogni avvio o ripresa.
        _transfers = new VpnTransferManager(_net, Path.Combine(AppPaths.DataFolder, "trasferimenti"), VpnReceiveLock.DefaultFolder,
            () => _settings?.PezziInParallelo ?? VpnTransferManager.DefaultParallel, OnTransferMessage); // _settings arriva più sotto
        // file in arrivo: si scaricano da soli, senza domande, nella cartella delle impostazioni o in «Download»; anche
        // quando RdpManager è aperto (fino alla 2.9.0 li lasciava a lui, che chiedeva Accetta / Rifiuta): ogni file lo
        // riceve chi prende per primo il lucchetto comune (VpnReceiveLock). L'unico fumetto è quello di fine del
        // trasferimento (OnTransferMessage), che con un clic apre la cartella col file selezionato.
        _receiver = new FileReceiver(_net, _transfers, ClientPaths.Settings(programData),
            text => ShowBalloon(text, null, ToolTipIcon.Warning),
            async (file, ct) =>
            {
                var content = await _net.ReceiveTextAsync(file, ct);
                // come una chat: in basso a destra, senza prendere la tastiera, e resta nei «Messaggi ricevuti»
                ShowMessages(_messages.Add(new ReceivedMessage(DateTimeOffset.Now, file.From, content)), activate: false);
                System.Media.SystemSounds.Asterisk.Play();
            },
            (file, ct) => OnRemoteUpdateAsync(file, ct));
        // la password salvata non vale più: un fumetto una volta sola; la plancia, aperta, mostra il riquadro di accesso
        _net.PasswordStopped += text => { if (!_invoker.IsDisposed) _invoker.BeginInvoke(() => ShowBalloon(text, ShowPlancia, ToolTipIcon.Warning)); };
        _watcher = new NetworkWatcher(_net, ClientPaths.Names(programData), ClientConfigApplier.DefaultWorkFolder());
        _watcher.PresenceChanged += changes =>
        {
            var (title, text) = PresenceWatcher.Balloon(changes);
            ShowBalloon(text, ShowPlancia, ToolTipIcon.Info, title);
        };
        // riconferma: un minuto dopo l'avvio (dell'icona o del servizio) e poi ogni 15 minuti l'icona richiede al server il
        // profilo di questo PC; un indirizzo nuovo lo passa al servizio, che riaccende il tunnel (righe in servizio.log).
        // Prima guarda nell'elenco dei PC dell'account se la chiave di questo PC c'è ancora: se manca la riconferma parte
        // subito, e se non può (niente account) un avviso chiede di accedere di nuovo. Tempi sull'orologio che non torna indietro.
        _reconfirm = new VpnReconfirmer(() => SteadyClock.UtcNow,
            () => VpnPcIdentity.Parse(ProtectedFile.ReadTrusted(ClientPaths.PublicProfile(programData), VpnPcIdentity.MaxFileBytes)),
            () => _net.Account.SignedIn && !_net.IsStopped ? _net.Account : null,
            () => TunnelConnected,
            _net.RequestDeviceAsync, ClientConfigApplier.DefaultWorkFolder(), ClientPaths.AddressChange(programData),
            line => ServiceLog.Append(ClientPaths.Log(programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} Icona: {line}"),
            accountKeys: _net.AccountKeysAsync,
            notAccepted: () => _lastState == TunnelState.Acceso && _lastDetails is { NotAccepted: true },
            notInNetwork: () =>
            {
                if (!_invoker.IsDisposed)
                    _invoker.BeginInvoke(ShowNotInNetwork);
            });
        _net.DevicesLoaded += _reconfirm.ObserveDevices;
        _programData = programData;
        _exePath = exePath;
        _autoStart = new AutoStartManager(new RegistryRunStore(), exePath);
        _updater = new SelfUpdater(_http, AppInfo.Version, UpdateDownloader.DefaultFolder, new ElevatedInstallerLauncher(exePath));
        _settings = ClientSettings.Load(ClientPaths.Settings(programData));
        _transfers.Restore(); // dopo le impostazioni: servono i pezzi in parallelo

        // la voce di avvio automatico segue sempre le impostazioni (e si corregge se il programma è stato spostato)
        TryApplyAutoStart(_settings.AvviaConWindows);

        var menu = new ContextMenuStrip();
        var loadConfigItem = new ToolStripMenuItem("Carica file di configurazione…");
        loadConfigItem.Click += (_, _) => LoadConfigFile();
        _planciaItem.Font = new Font(menu.Font, FontStyle.Bold);
        _planciaItem.Click += (_, _) => ShowPlancia();
        _messagesItem.Click += (_, _) => ShowMessages(_messages.Load(), activate: true);
        _transfersItem.Click += (_, _) => ShowTransfers();
        for (int n = VpnTransferManager.MinParallel; n <= VpnTransferManager.MaxParallel; n++)
        {
            int count = n;
            var item = new ToolStripMenuItem(n == VpnTransferManager.DefaultParallel ? $"{n} (consigliato)" : n.ToString());
            item.Click += (_, _) => Save(_settings with { PezziInParallelo = count });
            _parallelItem.DropDownItems.Add(item);
        }
        _parallelItem.ToolTipText = "Quanti pezzi di un file si mandano o si scaricano insieme. Vale dal prossimo file (o da «Riprendi»).";
        _parallelItem.DropDownOpening += (_, _) =>
        {
            int current = VpnTransferManager.ClampParallel(_settings.PezziInParallelo);
            for (int i = 0; i < _parallelItem.DropDownItems.Count; i++)
                ((ToolStripMenuItem)_parallelItem.DropDownItems[i]).Checked = i + VpnTransferManager.MinParallel == current;
        };
        menu.Items.AddRange([_planciaItem, _messagesItem, _transfersItem, new ToolStripSeparator(), _statusItem, _ipItem, new ToolStripSeparator(), _toggleItem, loadConfigItem, new ToolStripSeparator(),
            _autoStartItem, _exitItem, _httpsItem, new ToolStripSeparator(), _receiveItem, _parallelItem, new ToolStripSeparator(),
            _updateItem, new ToolStripSeparator(),
            new ToolStripMenuItem("Esci", null, (_, _) => ExitApp())]);
        _receiveItem.Click += (_, _) => ChooseReceiveFolder();
        // la cartella in uso si legge solo quando il menu si apre (un disco di rete lento non deve pesare sul giro dei 2 secondi)
        menu.Opening += (_, _) => _receiveItem.ToolTipText = "Adesso: " + _receiver.FolderNow();
        _updateItem.Click += (_, _) => OnUpdateItem();
        _toggleItem.Click += (_, _) => ToggleConnection();
        _autoStartItem.Click += (_, _) => SetAutoStart(!_settings.AvviaConWindows);
        _exitItem.Click += (_, _) => SetExit(!_settings.UscitaDaCasa);
        _httpsItem.Click += (_, _) => SetAlwaysHttps(!_settings.SempreViaHttps);
        _icon.ContextMenuStrip = menu;
        _icon.Visible = true;
        _icon.DoubleClick += (_, _) => ShowPlancia();
        _timer.Tick += async (_, _) => { Refresh(); PollLocalUpdate(); await ReplyAfterRemoteUpdateAsync(); }; // l'avanzamento esce ogni 2 s
        _timer.Tick += async (_, _) => await _reconfirm.TickAsync(); // guarda se è ora della riconferma (niente rete se non lo è)
        _timer.Start();
        // aggiornamenti: un controllo poco dopo l'avvio, poi ogni 12 ore (il timer guarda ogni minuto se è ora)
        _icon.BalloonTipClicked += (_, _) => { var action = _balloonAction; _balloonAction = null; action?.Invoke(); };
        _icon.BalloonTipClosed += (_, _) => _balloonAction = null;
        // file e testi in arrivo dagli altri dispositivi dell'account: ogni pochi secondi (anche a plancia chiusa), così
        // un testo mandato dal telefono compare quasi subito e non dopo mezzo minuto
        _filesTimer.Tick += async (_, _) => { _net.Reload(); await _receiver.CheckAsync(); await ReplyAfterRemoteUpdateAsync(); };
        _filesTimer.Start();
        // occhiata alla rete ogni minuto: avvisi dei PC seguiti, nomi .vpn, come accendere i PC spenti
        _watchTimer.Tick += async (_, _) => await _watcher.TickAsync();
        _watchTimer.Start();
        _invoker.BeginInvoke(async () => await _watcher.TickAsync());
        // un secondo avvio del programma (menu Start, RdpManager) chiede di aprire la plancia
        _planciaWait = ThreadPool.RegisterWaitForSingleObject(_planciaSignal,
            (_, _) => { if (!_invoker.IsDisposed) _invoker.BeginInvoke(ShowPlancia); }, null, Timeout.Infinite, executeOnlyOnce: false);
        // «Invia a → marshmelloVPN» di Esplora file: la voce nel menu di questo utente, e le richieste che arrivano da lì
        // (anche quella che ha fatto partire l'icona adesso: è già nella cartella delle richieste)
        SendToShortcut.TryEnsure(exePath);
        _sendWait = ThreadPool.RegisterWaitForSingleObject(_sendSignal,
            (_, _) => { if (!_invoker.IsDisposed) _invoker.BeginInvoke(OpenPendingSends); }, null, Timeout.Infinite, executeOnlyOnce: false);
        _invoker.BeginInvoke(OpenPendingSends);
        _updateTimer.Tick += (_, _) =>
        {
            if (SelfUpdater.IsDue(_lastUpdateCheckUtc, DateTime.UtcNow))
                CheckForUpdates(manual: false);
            else
                TryAutoInstall(); // versione già trovata, in attesa della fine dei trasferimenti o del servizio acceso
        };
        _updateTimer.Start();

        // all'accesso: se l'utente vuole l'avvio automatico e il servizio è fermo, lo accende
        if (_settings.AvviaConWindows && _control.Exists(ClientPaths.ServiceName) && _control.Query(ClientPaths.ServiceName) == TunnelState.Spento)
            TryStart();
        Refresh();

        // aperta dall'utente: subito la plancia (appena parte il ciclo dei messaggi). Dopo un aggiornamento: se era partito
        // dalla plancia la si riapre con «aggiornata» (il seguito dell'animazione), altrimenti solo un fumetto.
        if (start == TrayStart.OpenPlancia)
            _invoker.BeginInvoke(ShowPlancia);
        else if (start == TrayStart.AfterUpdate && UpdateReopenMarker.Take(UpdateDownloader.DefaultFolder, DateTime.UtcNow))
        {
            _justUpdated = true;
            _invoker.BeginInvoke(ShowPlancia);
        }
        else if (start == TrayStart.AfterUpdate)
            ShowBalloon($"marshmelloVPN è aggiornata alla versione {AppInfo.VersionText}: fai clic qui per aprire la plancia.", ShowPlancia, ToolTipIcon.Info);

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
        _exitItem.Checked = _settings.UscitaDaCasa;
        _httpsItem.Checked = _settings.SempreViaHttps;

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
        if (state == TunnelState.Acceso && _lastState != TunnelState.Acceso)
            _reconfirm.ServiceStarted(); // VPN appena accesa: riconferma fra un minuto
        _lastState = state;
        _lastDetails = details;
        _lastText = text;
        // il profilo (vpn.conf) è leggibile solo dagli amministratori: l'indirizzo si prende dalla scheda di rete della VPN
        if (AdapterAddress.Find(ClientPaths.AdapterName) is { } adapterIp)
            _myAddress = adapterIp;
        else if (profile.IpAddress.Length > 0)
            _myAddress = profile.IpAddress;
        _net.RememberAddress(_myAddress);
        if (profile.IpAddress.Length > 0)
            _profileAddress = profile.IpAddress; // anche con la VPN spenta: serve al cambio utente per spostare il PC
        _serverGuess = SignInForm.GuessServer(profile.Config?.Endpoint);

        _exitItem.Text = PlanciaText.ExitMenuText(ExitState);
        var shown = ClientStatusText.Shown(text, details); // «Connesso via HTTPS» col relay in uso
        _statusItem.Text = "Stato: " + shown;
        _ipItem.Text = "Indirizzo IP: " + ClientStatusText.Address(state == TunnelState.Acceso ? _myAddress : "");
        bool on = state is TunnelState.Acceso or TunnelState.InAvvio;
        _toggleItem.Text = on ? "Disconnetti" : "Connetti";
        _toggleItem.Enabled = state is not (TunnelState.InArresto);
        _icon.Text = Truncate("marshmelloVPN - " + shown, 63);

        var key = text;
        if (key != _lastStateKey)
        {
            _lastStateKey = key;
            var old = _currentIcon;
            _currentIcon = MarshmallowIcon.CreateIcon(SystemInformation.SmallIconSize.Width, MarshmallowIcon.MoodFor(text));
            _icon.Icon = _currentIcon;
            old?.Dispose();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── plancia ──

    public event EventHandler? Changed;
    public string StatusText => _lastText;
    public MarshmallowMood Mood => MarshmallowIcon.MoodFor(_lastText);
    public VpnStatus? Details => _lastDetails;
    public string MyAddress => _myAddress;
    public bool IsOn => _lastState is TunnelState.Acceso or TunnelState.InAvvio;

    /// <summary>
    /// Il tunnel di questo PC è collegato: acceso e con un handshake recente (anche via HTTPS). Solo allora l'elenco dei PC
    /// e la plancia web (dall'indirizzo interno), e la riconferma riconosce questo PC nell'elenco.
    /// </summary>
    private bool TunnelConnected => _lastState == TunnelState.Acceso && _lastDetails?.LastHandshakeUtc is { } hs
                                    && VpnStatus.HandshakeAge(hs, DateTime.UtcNow) < ServicePolicy.HandshakeTimeout;

    public bool CanToggle => _lastState is not TunnelState.InArresto;
    public ReleaseInfo? AvailableUpdate => _available;
    public bool UpdateInProgress => _updating;
    public UpdateStep? UpdateProgress => _updateStep;
    public bool JustUpdated => _justUpdated;

    public void DismissJustUpdated()
    {
        _justUpdated = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public string ServerGuess => _serverGuess;
    public NetworkWatcher Watcher => _watcher;
    public bool ExitWanted => _settings.UscitaDaCasa;

    /// <summary>Com'è l'uscita da casa: dal file di stato del servizio se la VPN è accesa.</summary>
    public VpnExitState ExitState =>
        !_settings.UscitaDaCasa ? VpnExitState.Spenta
        : _lastState == TunnelState.Acceso && _lastDetails is { } d && d.Exit != VpnExitState.Spenta ? d.Exit
        : VpnExitState.InVerifica;

    public void SetExit(bool on)
    {
        if (Save(_settings with { UscitaDaCasa = on }))
            Refresh();
    }

    void IPlanciaHost.ToggleConnection() => ToggleConnection();

    void IPlanciaHost.InstallUpdate()
    {
        if (_available is { } release)
            InstallUpdate(release);
    }

    /// <summary>All'apertura della plancia: se l'ultimo controllo è vecchio (o non c'è stato), si guarda subito.</summary>
    public void CheckForUpdatesIfStale()
    {
        if (_lastUpdateCheckUtc is not { } last || DateTime.UtcNow - last > TimeSpan.FromMinutes(15))
            CheckForUpdates(manual: false);
    }

    /// <summary>
    /// «Questo PC non è più nella rete: accedi di nuovo per rimetterlo» (una volta sola, dalla riconferma), col pulsante
    /// «Accedi…» che apre la plancia sull'accesso. Non blocca l'icona: il resto continua mentre l'avviso è aperto.
    /// </summary>
    private void ShowNotInNetwork()
    {
        var signIn = new TaskDialogButton("Accedi…");
        var page = new TaskDialogPage
        {
            Caption = "marshmelloVPN",
            Heading = VpnReconfirmer.NotInNetworkText + ".",
            Text = "Il server non riconosce più questo PC (tolto perché inattivo, o eliminato dalla plancia). Accedi con il tuo "
                   + "account: marshmelloVPN lo rimette nella rete da sola, di solito con lo stesso indirizzo.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { signIn, TaskDialogButton.Close },
        };
        if (TaskDialog.ShowDialog(page, TaskDialogStartupLocation.CenterScreen) == signIn)
        {
            ShowPlancia();
            _plancia?.AskSignIn();
        }
    }

    public void ShowPlancia()
    {
        if (_plancia is { IsDisposed: false } open)
        {
            if (open.WindowState == FormWindowState.Minimized)
                open.WindowState = FormWindowState.Normal;
            open.Show();
            open.Activate();
            return;
        }
        _plancia = new PlanciaForm(this, _net);
        _plancia.FormClosed += (_, _) => _plancia = null;
        _plancia.Show();
        _plancia.Activate();
    }

    /// <summary>«Invia a → marshmelloVPN»: prende le richieste lasciate da Esplora file e chiede a quale PC mandare i file.</summary>
    private void OpenPendingSends()
    {
        var paths = SendToRequest.TakeAll(SendToRequest.InboxFolder(AppPaths.DataFolder), DateTime.UtcNow);
        if (paths.Count == 0)
            return;
        var (files, skipped) = SendToRequest.Split(paths);
        if (files.Count == 0)
        {
            MessageBox.Show(SendToRequest.OnlyFilesText, "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (skipped.Count > 0)
            ShowBalloon(SendToRequest.OnlyFilesText, null, ToolTipIcon.Info);
        if (_sendTo is { IsDisposed: false } open)
        {
            open.AddFiles(files);
            open.Activate();
            return;
        }
        _sendTo = new SendToForm(_net, () => _myAddress, files, ShowPlancia, SendFiles);
        _sendTo.FormClosed += (_, _) => _sendTo = null;
        _sendTo.Show();
        _sendTo.Activate();
    }

    /// <summary>I testi ricevuti: una sola finestra in basso a destra, che si aggiorna a ogni messaggio nuovo.</summary>
    private void ShowMessages(IReadOnlyList<ReceivedMessage> messages, bool activate)
    {
        if (_messagesForm is not { IsDisposed: false })
        {
            _messagesForm = new MessagesForm(_messages);
            _messagesForm.FormClosed += (_, _) => _messagesForm = null;
        }
        _messagesForm.ShowMessages(messages, activate);
    }

    /// <summary>«Cartella dei file ricevuti…»: dove salvare i file che arrivano (scegliere «Download» rimette il predefinito).</summary>
    private void ChooseReceiveFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Cartella dove salvare i file ricevuti (predefinita: Download)",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            SelectedPath = VpnFileModel.ReceiveFolder(_settings.CartellaFileRicevuti),
        };
        if (dialog.ShowDialog() != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;
        if (Save(_settings with { CartellaFileRicevuti = VpnFileModel.ReceiveChoice(dialog.SelectedPath) }))
            ShowBalloon("I file ricevuti si salvano in " + VpnFileModel.ReceiveFolder(_settings.CartellaFileRicevuti), null, ToolTipIcon.Info);
    }

    // ── «Aggiorna marshmelloVPN» chiesto da un altro dispositivo dell'account ──

    private bool _replying;

    /// <summary>
    /// Il comando arrivato dal server: lo si ritira, si guarda se c'è una versione nuova e, se c'è, si lascia la richiesta al
    /// servizio (che installa senza UAC) e ci si ricorda chi l'ha chiesto per mandargli l'esito. Se è già aggiornata si
    /// risponde subito.
    /// </summary>
    private async Task OnRemoteUpdateAsync(IncomingFile file, CancellationToken ct)
    {
        var body = await _net.TakeCommandAsync(file, ct);
        if (RemoteUpdate.IsStatus(file))
        {
            // un altro dispositivo dice a che punto è l'aggiornamento chiesto da qui: barra e colonna della plancia
            if (RemoteUpdate.ParseStatus(body) is { } status)
                RemoteUpdateTracker.Report(file.From, status);
            return;
        }
        var me = await _net.MyDeviceNameAsync(ct);
        await TrySendStatusAsync(file.From, RemoteUpdate.StatusBody(UpdatePhase.Controllo, 0, AppInfo.VersionText), ct);
        var check = await _updater.CheckAsync(ct);
        if (check is not { Status: UpdateCheckStatus.NewerAvailable, Release: { } release })
        {
            var upToDate = check.Status == UpdateCheckStatus.UpToDate;
            await TrySendStatusAsync(file.From, upToDate
                ? RemoteUpdate.StatusBody(UpdatePhase.GiaAggiornata, 100, AppInfo.VersionText)
                : RemoteUpdate.StatusBody(UpdatePhase.Errore, 100, AppInfo.VersionText, "GitHub non risponde: riprova più tardi."), ct);
            var reply = upToDate
                ? RemoteUpdate.UpToDateReply(me, AppInfo.Version)
                : RemoteUpdate.CheckFailedReply(me, "GitHub non risponde: riprova più tardi.");
            await TrySendTextAsync(file.From, reply, ct);
            return;
        }
        _lastRelayed = null;
        var now = DateTime.UtcNow;
        Directory.CreateDirectory(AppPaths.DataFolder);
        File.WriteAllText(Path.Combine(AppPaths.DataFolder, RemoteUpdate.ReplyFileName), RemoteUpdate.Stamp(now, RemoteUpdate.ReplyText(file.From, release.Version)));
        if (TransfersActive)
        {
            // mai durante un trasferimento di file: l'installer chiude l'icona e lo interromperebbe
            _queuedRemote = (file.From, release.Version);
            ShowBalloon(RemoteUpdate.WaitingNotice(file.From, release.Version), null, ToolTipIcon.Info);
            return;
        }
        LeaveRemoteRequest(file.From, release.Version);
    }

    private void LeaveRemoteRequest(string from, Version target)
    {
        File.WriteAllText(Path.Combine(ClientPaths.DataDirectory(_programData), RemoteUpdate.RequestFileName), RemoteUpdate.Stamp(DateTime.UtcNow, from));
        ShowBalloon(RemoteUpdate.StartingNotice(from, target), null, ToolTipIcon.Info);
        StartServiceIfStopped();
    }

    /// <summary>La richiesta la esegue il servizio: se è fermo (VPN spenta) lo si accende, altrimenti aspetterebbe fino alla prossima accensione.</summary>
    private void StartServiceIfStopped()
    {
        try
        {
            if (ServiceInstalled && _control.Query(ClientPaths.ServiceName) == TunnelState.Spento)
                ServiceStarter.StartManual(ClientPaths.ServiceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }

    /// <summary>Un invio o una ricezione di file che sta andando (in pausa o fermo non conta: riprende dopo il riavvio).</summary>
    private bool TransfersActive => _transfers.Snapshot().Any(t => t.State == VpnTransferState.Running);

    private bool ServiceRunning => ServiceInstalled && _control.Query(ClientPaths.ServiceName) == TunnelState.Acceso;

    private LocalUpdateRoute UpdateRoute() =>
        LocalUpdate.Route(ServiceInstalled, ServiceInstalled ? LocalUpdate.InstalledServiceVersion(ClientPaths.ServiceName) : null);

    /// <summary>
    /// Versione nuova trovata dal controllo automatico. Con il servizio la si installa senza domande e senza UAC: al massimo
    /// un tentativo al giorno, mai durante un trasferimento di file, solo col servizio acceso (non si accende la VPN da soli).
    /// Senza il servizio adatto, il fumetto di prima.
    /// </summary>
    private void TryAutoInstall()
    {
        if (_available is not { } release || _updating)
            return;
        var now = DateTime.UtcNow;
        switch (LocalUpdate.DecideAuto(UpdateRoute(), ServiceRunning, TransfersActive, LocalUpdate.AttemptedRecently(AppPaths.DataFolder, now, AppInfo.Version)))
        {
            case AutoUpdateStep.DiPrima when _notified != release.Version:
                _notified = release.Version;
                ShowBalloon($"È disponibile la versione {release.Version.ToString(3)}: fai clic qui per aprire la plancia e installarla.", ShowPlancia, ToolTipIcon.Info);
                break;
            case AutoUpdateStep.Chiedi:
                LocalUpdate.RecordAttempt(AppPaths.DataFolder, now, release.Version);
                StartServiceUpdate(release, automatic: true);
                break;
        }
    }

    /// <summary>Lascia la richiesta al servizio; la striscia della plancia mostra i suoi passi. Falso se non si può scrivere.</summary>
    private bool StartServiceUpdate(ReleaseInfo release, bool automatic)
    {
        if (ServiceUpdateWatch.Request(ClientPaths.DataDirectory(_programData), DateTime.UtcNow, release.Version, automatic) is not { } watch)
            return false;
        _serviceUpdate = watch;
        _updating = true;
        _justUpdated = false;
        _updateItem.Enabled = false;
        _updateItem.Text = "Aggiornamento in corso…";
        SetUpdateStep(new UpdateStep(UpdateStage.Controllo, 0, release.Version));
        return true;
    }

    /// <summary>Ogni 2 secondi: installazioni in attesa della fine dei trasferimenti, e le notizie del servizio.</summary>
    private void PollLocalUpdate()
    {
        if (_installWanted is { } wanted && !TransfersActive)
        {
            _installWanted = null;
            EndUpdate();
            InstallUpdate(_available ?? wanted, show: false);
        }
        if (_queuedRemote is { } queued && !TransfersActive)
        {
            _queuedRemote = null;
            try
            {
                LeaveRemoteRequest(queued.From, queued.Target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        if (_serviceUpdate is not { } watch)
            return;
        var news = watch.Poll(DateTime.UtcNow);
        switch (news.Kind)
        {
            case ServiceUpdateEventKind.Passo:
                SetUpdateStep(news.Step);
                break;
            case ServiceUpdateEventKind.Installa:
                SetUpdateStep(news.Step);
                if (!watch.Automatic)
                    UpdateReopenMarker.Write(UpdateDownloader.DefaultFolder, DateTime.UtcNow); // l'icona nuova riapre la plancia con «aggiornata»
                // l'installer chiude l'icona: sparisce subito, altrimenti resterebbe un'icona fantasma fino al passaggio del mouse
                _icon.Visible = false;
                WatchInstall(quiet: watch.Automatic);
                break;
            case ServiceUpdateEventKind.GiaAggiornata:
                _available = null;
                FinishServiceUpdate();
                break;
            case ServiceUpdateEventKind.NonRiuscito:
                FinishServiceUpdate();
                if (!watch.Automatic) // l'automatico non disturba: riprova domani
                    MessageBox.Show(_plancia is { IsDisposed: false } p ? p : null, "Aggiornamento non riuscito: " + news.Reason,
                        "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            case ServiceUpdateEventKind.NonLetta:
                watch.Withdraw(); // non deve partire più tardi, magari durante un trasferimento
                FinishServiceUpdate();
                if (!watch.Automatic && _available is { } release)
                    InstallWithUac(release); // il servizio non legge le richieste: il percorso di prima
                break;
            case ServiceUpdateEventKind.Silenzio:
                FinishServiceUpdate();
                break;
        }
    }

    private void FinishServiceUpdate()
    {
        _serviceUpdate = null;
        StopInstallWatch();
        EndUpdate();
    }

    /// <summary>
    /// Dopo un aggiornamento chiesto da un altro dispositivo: se la versione è quella attesa gli si manda «aggiornata»; se il
    /// servizio ha scritto che non è riuscito, gli si manda il perché. Una volta sola (poi il promemoria si cancella).
    /// </summary>
    private async Task ReplyAfterRemoteUpdateAsync()
    {
        if (_replying)
            return;
        var replyPath = Path.Combine(AppPaths.DataFolder, RemoteUpdate.ReplyFileName);
        if (!File.Exists(replyPath))
            return;
        _replying = true;
        try
        {
            var now = DateTime.UtcNow;
            var info = RemoteUpdate.ParseReply(RemoteUpdate.ReadStamp(File.ReadAllText(replyPath), now, RemoteUpdate.ReplyMaxAge));
            if (info is not { } pending)
            {
                File.Delete(replyPath); // vecchio o rovinato
                return;
            }
            string? text = null;
            string? status = null;
            if (AppInfo.Version >= pending.Target)
            {
                // è il programma nuovo che parla: la versione è quella che gira davvero
                text = RemoteUpdate.UpdatedReply(await _net.MyDeviceNameAsync(), AppInfo.Version);
                status = RemoteUpdate.StatusBody(UpdatePhase.Fatto, 100, AppInfo.VersionText);
            }
            else
            {
                var failedPath = Path.Combine(ClientPaths.DataDirectory(_programData), RemoteUpdate.FailedFileName);
                if (File.Exists(failedPath) && File.GetLastWriteTimeUtc(failedPath) >= File.GetLastWriteTimeUtc(replyPath)
                    && RemoteUpdate.ReadStamp(File.ReadAllText(failedPath), now, RemoteUpdate.ReplyMaxAge) is { } why)
                {
                    text = RemoteUpdate.FailedReply(await _net.MyDeviceNameAsync(), why);
                    status = RemoteUpdate.StatusBody(UpdatePhase.Errore, 100, AppInfo.VersionText, why);
                    ShowBalloon(text, null, ToolTipIcon.Warning);
                }
                else if (await RelayProgressAsync(pending.Requester, replyPath, now) is UpdatePhase.GiaAggiornata)
                {
                    text = RemoteUpdate.UpToDateReply(await _net.MyDeviceNameAsync(), AppInfo.Version);
                }
            }
            if (status is not null)
                await TrySendStatusAsync(pending.Requester, status, CancellationToken.None);
            if (text is not null && await TrySendTextAsync(pending.Requester, text, CancellationToken.None))
                File.Delete(replyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or SyncServerException or SyncUnreachableException or HttpRequestException)
        {
            // al giro dopo
        }
        finally
        {
            _replying = false;
        }
    }

    private string? _lastRelayed;

    /// <summary>Inoltra a chi ha chiesto l'aggiornamento il passo scritto dal servizio (se è nuovo); restituisce la fase.</summary>
    private async Task<UpdatePhase?> RelayProgressAsync(string to, string replyPath, DateTime nowUtc)
    {
        var path = Path.Combine(ClientPaths.DataDirectory(_programData), RemoteUpdate.ProgressFileName);
        if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < File.GetLastWriteTimeUtc(replyPath))
            return null;
        var content = File.ReadAllText(path);
        if (RemoteUpdate.ReadStamp(content, nowUtc, RemoteUpdate.ReplyMaxAge) is not { } body || RemoteUpdate.ParseStatus(body) is not { } status)
            return null;
        if (content != _lastRelayed && await TrySendStatusAsync(to, body, CancellationToken.None))
            _lastRelayed = content;
        return status.Phase;
    }

    private async Task<bool> TrySendStatusAsync(string to, string body, CancellationToken ct)
    {
        try
        {
            await _net.SendUpdateStatusAsync(to, body, ct);
            return true;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private async Task<bool> TrySendTextAsync(string to, string text, CancellationToken ct)
    {
        try
        {
            await _net.SendTextAsync(to, text, ct);
            return true;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private void ShowBalloon(string text, Action? onClick, ToolTipIcon icon, string title = "marshmelloVPN")
    {
        _balloonAction = onClick;
        _icon.ShowBalloonTip(15000, title, text, icon);
    }

    /// <summary>L'elenco «Trasferimenti»: una sola finestra, riportata davanti se è già aperta.</summary>
    private void ShowTransfers()
    {
        if (_transfersForm is not { IsDisposed: false })
        {
            _transfersForm = new TransfersForm(_transfers);
            _transfersForm.FormClosed += (_, _) => _transfersForm = null;
        }
        _transfersForm.Show();
        if (_transfersForm.WindowState == FormWindowState.Minimized)
            _transfersForm.WindowState = FormWindowState.Normal;
        _transfersForm.Activate();
    }

    /// <summary>Plancia e «Invia a»: i file partono nei «Trasferimenti», che si aprono. Quelli che non si leggono si dicono.</summary>
    public int SendFiles(VpnDashboardRow row, IReadOnlyList<string> files)
    {
        int started = 0;
        var problems = new List<string>();
        foreach (var path in files)
        {
            try
            {
                _transfers.Send(row.Device, row.Name, path);
                started++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                problems.Add($"«{Path.GetFileName(path)}»: {VpnFileModel.SendError(ex)}");
            }
        }
        if (started > 0)
            ShowTransfers();
        if (problems.Count > 0)
            MessageBox.Show($"Questi file non sono partiti per {row.Name}:\n\n" + string.Join("\n", problems), "marshmelloVPN",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return started;
    }

    /// <summary>Il messaggio di un trasferimento (finito, fermo, ricominciato), da un thread qualunque: un fumetto.</summary>
    private void OnTransferMessage(string text, string? open)
    {
        try
        {
            if (!_invoker.IsDisposed)
                _invoker.BeginInvoke(() => ShowBalloon(text, open is { } path ? () => OpenFolderOf(path) : ShowTransfers, ToolTipIcon.Info));
        }
        catch (InvalidOperationException)
        {
            // l'icona si sta chiudendo
        }
    }

    private static void OpenFolderOf(string path)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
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

    /// <summary>«Collegamento sempre via HTTPS»: il servizio legge l'impostazione e riaccende il tunnel da solo.</summary>
    private void SetAlwaysHttps(bool enabled)
    {
        if (Save(_settings with { SempreViaHttps = enabled }))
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
    /// Controllo dell'ultima release. Automatico: se c'è una versione nuova la installa il servizio, senza domande
    /// (<see cref="TryAutoInstall"/>); senza il servizio adatto lo dice una volta con un fumetto. Dal menu: dice anche
    /// «nessun aggiornamento» o «non raggiungibile»; una versione nuova la installa (senza il servizio adatto lo chiede).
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
            if (result is { Status: UpdateCheckStatus.UpToDate })
                _available = null;
            if (result is { Status: UpdateCheckStatus.NewerAvailable, Release: { } release })
            {
                _available = release;
                _updateItem.Text = $"Installa aggiornamento {release.Version.ToString(3)}";
                if (manual && UpdateRoute() == LocalUpdateRoute.Servizio)
                    install = release; // niente domande: passa dal servizio, senza UAC
                else if (manual)
                {
                    var answer = MessageBox.Show($"È disponibile marshmelloVPN {release.Version.ToString(3)} (questa è la {AppInfo.VersionText}).\n\nInstallarla adesso? Serve l'autorizzazione di amministratore; la VPN si spegne per pochi secondi.",
                        "marshmelloVPN", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (answer == DialogResult.Yes)
                        install = release;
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
            Changed?.Invoke(this, EventArgs.Empty);
        }
        if (install is not null)
            InstallUpdate(install);
        else if (!manual)
            TryAutoInstall();
    }

    /// <summary>
    /// «Installa adesso» (plancia e menu): dal servizio, senza UAC (con la VPN spenta il servizio si accende per aggiornare,
    /// come per la richiesta da un altro dispositivo); senza il servizio adatto, il percorso di prima. Con un trasferimento
    /// di file in corso si aspetta che finisca.
    /// </summary>
    private void InstallUpdate(ReleaseInfo release, bool show = true)
    {
        if (_updating)
            return;
        if (show)
            ShowPlancia();
        if (TransfersActive)
        {
            _installWanted = release;
            _updating = true;
            _updateItem.Enabled = false;
            _updateItem.Text = "Aggiornamento dopo i trasferimenti…";
            SetUpdateStep(new UpdateStep(UpdateStage.Attesa, 0, release.Version));
            return;
        }
        if (UpdateRoute() == LocalUpdateRoute.Servizio)
        {
            StartServiceIfStopped();
            if (StartServiceUpdate(release, automatic: false))
                return;
        }
        InstallWithUac(release);
    }

    /// <summary>
    /// L'aggiornamento si vede nella plancia (che si apre se era chiusa): controllo dell'ultima versione, scaricamento con la
    /// percentuale, verifica, richiesta di Windows, installazione. L'installer gira senza finestre; quando ferma l'icona
    /// (taskkill) la plancia sparisce e l'icona nuova la riapre con «aggiornata». Se dopo 3 minuti l'icona è ancora viva
    /// l'installazione non è andata: si torna come prima e lo si dice.
    /// </summary>
    private async void InstallWithUac(ReleaseInfo release)
    {
        if (_updating)
            return;
        _updating = true;
        _justUpdated = false;
        _updateItem.Enabled = false;
        _updateItem.Text = "Aggiornamento in corso…";
        ShowPlancia();
        SetUpdateStep(new UpdateStep(UpdateStage.Controllo, 0, release.Version));
        bool started = false;
        try
        {
            var progress = new Progress<UpdateStep>(step => SetUpdateStep(step));
            var result = await _updater.DownloadAndInstallAsync(release, progress);
            if (result.Status == SelfUpdateStatus.Started)
            {
                started = true;
                UpdateReopenMarker.Write(UpdateDownloader.DefaultFolder, DateTime.UtcNow);
                // l'icona sparisce subito: fermata dall'installer resterebbe un'icona fantasma fino al passaggio del mouse
                _icon.Visible = false;
                WatchInstall();
                return;
            }
            SetUpdateStep(null);
            MessageBox.Show(_plancia is { IsDisposed: false } p ? p : null, result.Message, "marshmelloVPN", MessageBoxButtons.OK,
                result.Status == SelfUpdateStatus.Declined ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        finally
        {
            if (!started)
                EndUpdate();
        }
    }

    private void SetUpdateStep(UpdateStep? step)
    {
        // durante lo scaricamento si ridisegna solo quando cambia la percentuale (i pezzi arrivano a centinaia)
        int percent = step is { Stage: UpdateStage.Scaricamento } s ? (int)(s.Fraction * 100) : -1;
        bool sameDownload = percent >= 0 && percent == _shownPercent && _updateStep?.Stage == UpdateStage.Scaricamento;
        _updateStep = step;
        _shownPercent = percent;
        if (!sameDownload)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <param name="quiet">Aggiornamento automatico: se non si conclude non lo si dice (si riprova domani).</param>
    private void WatchInstall(bool quiet = false)
    {
        StopInstallWatch();
        _installWatch = new System.Windows.Forms.Timer { Interval = (int)TimeSpan.FromMinutes(3).TotalMilliseconds };
        _installWatch.Tick += (_, _) =>
        {
            StopInstallWatch();
            _serviceUpdate = null;
            EndUpdate();
            if (!quiet)
                ShowBalloon("L'aggiornamento non si è concluso. Riprova con «Installa adesso» nella plancia.", ShowPlancia, ToolTipIcon.Warning);
        };
        _installWatch.Start();
    }

    /// <summary>L'icona è ancora viva: l'installazione non è partita o non è andata. Si torna come prima.</summary>
    private void StopInstallWatch()
    {
        if (_installWatch is null)
            return;
        _installWatch.Stop();
        _installWatch.Dispose();
        _installWatch = null;
        _icon.Visible = true;
        UpdateReopenMarker.Take(UpdateDownloader.DefaultFolder, DateTime.UtcNow);
    }

    private void EndUpdate()
    {
        _updating = false;
        _updateStep = null;
        _shownPercent = -1;
        _updateItem.Enabled = true;
        _updateItem.Text = _available is { } a ? $"Installa aggiornamento {a.Version.ToString(3)}" : "Cerca aggiornamenti";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ExitApp()
    {
        _plancia?.Close();
        _planciaWait.Unregister(null);
        _planciaSignal.Dispose();
        _sendTo?.Close();
        _messagesForm?.Close();
        _transfersForm?.Close();
        _transfers.Dispose(); // i trasferimenti a metà riprendono al prossimo avvio
        _sendWait.Unregister(null);
        _sendSignal.Dispose();
        _filesTimer.Stop();
        _filesTimer.Dispose();
        _watchTimer.Stop();
        _watchTimer.Dispose();
        _invoker.Dispose();
        _timer.Stop();
        _updateTimer.Stop();
        _updateTimer.Dispose();
        _installWatch?.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _currentIcon?.Dispose();
        ExitThread();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

}
