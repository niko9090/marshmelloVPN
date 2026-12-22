using System.ComponentModel;
using System.Diagnostics;
using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>Quello che la plancia chiede all'icona: lo stato del tunnel di questo PC, il pulsante Connetti, gli aggiornamenti.</summary>
internal interface IPlanciaHost
{
    string StatusText { get; }
    MarshmallowMood Mood { get; }
    VpnStatus? Details { get; }
    string MyAddress { get; }
    bool IsOn { get; }
    bool CanToggle { get; }
    void ToggleConnection();
    ReleaseInfo? AvailableUpdate { get; }
    bool UpdateInProgress { get; }
    /// <summary>Il passo dell'aggiornamento in corso (null se non ce n'è uno).</summary>
    UpdateStep? UpdateProgress { get; }
    /// <summary>L'icona è appena ripartita dopo un aggiornamento partito dalla plancia: si mostra «aggiornata».</summary>
    bool JustUpdated { get; }
    void DismissJustUpdated();
    void InstallUpdate();
    void CheckForUpdatesIfStale();

    /// <summary>Indirizzo del server proposto per «Accedi…» (dal profilo VPN).</summary>
    string ServerGuess { get; }

    /// <summary>Avvisi, nomi e accensione dei PC (l'occhiata dell'icona alla rete).</summary>
    NetworkWatcher Watcher { get; }

    /// <summary>«Uscita da casa»: la spunta e come sta andando.</summary>
    bool ExitWanted { get; }
    VpnExitState ExitState { get; }
    void SetExit(bool on);

    /// <summary>
    /// Manda i file al PC della riga: partono a pezzi nei «Trasferimenti» (con pausa, ripresa e annulla) e si apre il loro
    /// elenco. Restituisce quanti sono partiti; per quelli che non si possono leggere avvisa l'utente.
    /// </summary>
    int SendFiles(VpnDashboardRow row, IReadOnlyList<string> files);

    /// <summary>Lo stato è cambiato (ogni 2 secondi l'icona lo rilegge).</summary>
    event EventHandler? Changed;
}

/// <summary>
/// La plancia di marshmelloVPN: in alto questo PC (stato con il marshmallow, numeri del tunnel, Connetti/Disconnetti) e
/// l'aggiornamento se c'è; sotto i PC della rete (dal server, ogni 30 secondi) con le azioni: desktop remoto, invio di
/// file (anche trascinandoli su un PC) e di testi, cartelle condivise, verifica del collegamento, accensione da lontano,
/// avvisi quando un PC si accende o si spegne, copia dell'indirizzo e del nome di rete (nome.vpn).
/// </summary>
internal sealed class PlanciaForm : Form
{
    private static readonly Color Page = Color.FromArgb(246, 247, 250);
    private static readonly Color Muted = Color.FromArgb(105, 110, 120);
    private static readonly Color Accent = Color.FromArgb(196, 82, 128);

    private readonly IPlanciaHost _host;
    private readonly NetworkBackend _net;

    private readonly PictureBox _face = new() { SizeMode = PictureBoxSizeMode.Zoom };
    private readonly Label _title = new() { AutoSize = true };
    private readonly Label _details = new() { AutoSize = true, ForeColor = Muted };
    private readonly Button _toggle = new() { AutoSize = true, Padding = new Padding(14, 6, 14, 6) };
    private readonly CheckBox _exit = new() { AutoSize = true, Text = "Uscita da casa: tutto il traffico verso Internet passa dal server", Margin = new Padding(0, 8, 0, 0) };
    private readonly Label _exitInfo = new() { AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 9f), Margin = new Padding(20, 0, 0, 0) };
    private bool _settingExit;

    private static readonly Color UpdateYellow = Color.FromArgb(255, 244, 206);
    private static readonly Color UpdatePink = Color.FromArgb(253, 235, 243);
    private static readonly Color UpdateGreen = Color.FromArgb(222, 245, 228);
    private readonly Panel _updateBar = new() { Dock = DockStyle.Top, Visible = false, BackColor = UpdateYellow, Padding = new Padding(10, 4, 16, 4) };
    private readonly BouncingMarshmallow _updateFace = new() { Margin = new Padding(0, 0, 8, 0) };
    private readonly Label _updateText = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly ProgressBar _updateProgress = new() { Width = 200, Anchor = AnchorStyles.Right, Visible = false, Margin = new Padding(12, 0, 12, 0) };
    private readonly LinkLabel _updateNews = new() { AutoSize = true, Anchor = AnchorStyles.Right, Text = "Cosa c'è di nuovo", Visible = false, Margin = new Padding(12, 0, 12, 0) };
    private readonly Button _updateButton = new() { Text = "Installa adesso", AutoSize = true, Anchor = AnchorStyles.Right };
    private string _updateBarState = "";

    private readonly Button _accountButton = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, FlatStyle = FlatStyle.Flat, ForeColor = Accent, Cursor = Cursors.Hand, Margin = Padding.Empty,
    };
    private readonly ContextMenuStrip _accountMenu = new();
    private readonly SignInPanel _accountPanel = new() { Dock = DockStyle.Fill, Visible = false };

    // per le prove
    internal SignInPanel AccountPanel => _accountPanel;
    internal Button AccountButton => _accountButton;
    internal ContextMenuStrip AccountMenu => _accountMenu;

    private readonly TextBox _search = new() { PlaceholderText = "Cerca per nome, indirizzo o account", Width = 300, Anchor = AnchorStyles.Left };
    private readonly Label _summary = new() { AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left };
    private readonly Button _refresh = new() { Text = "Aggiorna", AutoSize = true, Anchor = AnchorStyles.Right };
    // «Amministrazione»: la plancia web del server nel browser, con l'accesso già fatto (server 1.5.0)
    private readonly Button _admin = new() { Text = WebAdmin.ButtonText, AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
    private readonly IUrlOpener _urlOpener;
    private string _adminHint = "";
    private bool _adminBusy;
    private bool? _listTunnelUp; // com'era la VPN all'ultima occhiata: quando cambia l'elenco si rilegge subito

    // per le prove
    internal Button AdminButton => _admin;
    internal string AdminHint => _adminHint;

    /// <summary>Per le prove: il messaggio al posto dell'elenco, il riepilogo in cima e quante righe ci sono.</summary>
    internal string ListMessage => _message.Text;
    internal string SummaryText => _summary.Text;
    internal int RowCount => _rows.Count;

    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        BorderStyle = BorderStyle.None, AllowDrop = true, HeaderStyle = ColumnHeaderStyle.Nonclickable,
    };
    private readonly Label _message = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Muted, Visible = false, BackColor = Color.White };

    private readonly Button _rdp = ActionButton("Desktop remoto");
    private readonly Button _send = ActionButton("Invia file…");
    private readonly Button _sendText = ActionButton("Invia testo…");
    private readonly Button _wake = ActionButton("Accendi");
    private readonly Button _share = ActionButton("Cartelle condivise");
    private readonly Button _probe = ActionButton("Verifica collegamento");
    private readonly Button _copy = ActionButton("Copia indirizzo");
    private readonly Label _status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted, AutoEllipsis = true };
    private readonly ProgressBar _busy = new() { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Width = 120, Visible = false, Anchor = AnchorStyles.Right };
    private readonly ToolTip _tips = new();

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = VpnDashboardModel.RefreshSeconds * 1000 };
    private IReadOnlyList<VpnDashboardRow> _rows = [];
    private MarshmallowMood? _shownMood;
    private bool _loading;
    private int _busyCount;
    private readonly CancellationTokenSource _closing = new();
    private readonly string? _rdpManager = RdpManagerLauncher.Find();
    private readonly ToolStripMenuItem _followItem = new("Avvisami quando si accende o si spegne") { CheckOnClick = false };
    private readonly ToolStripMenuItem _renameItem = new("Rinomina…") { ShortcutKeyDisplayString = "F2" };
    private readonly ToolStripMenuItem _removeItem = new("Togli dalla rete…");

    /// <param name="urlOpener">Come si apre il browser (per le prove; di solito con la shell).</param>
    public PlanciaForm(IPlanciaHost host, NetworkBackend net, IUrlOpener? urlOpener = null)
    {
        _host = host;
        _net = net;
        _urlOpener = urlOpener ?? new ShellUrlOpener();
        Text = PlanciaText.WindowTitle();
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Page;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 500);
        Size = new Size(1000, 660);

        BuildLayout();
        WireEvents();
        RefreshHeader();
        UpdateActions();
    }

    private static Button ActionButton(string text) => new() { Text = text, AutoSize = true, Padding = new Padding(10, 4, 10, 4), Margin = new Padding(0, 0, 8, 0) };

    private void BuildLayout()
    {
        // ── questo PC ──
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Color.White, Padding = new Padding(16, 14, 16, 14), ColumnCount = 3 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(84)));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _face.Size = new Size(LogicalToDeviceUnits(68), LogicalToDeviceUnits(68));
        _face.Margin = new Padding(0, 0, 12, 0);
        _title.Font = new Font("Segoe UI Semibold", 17f);
        _title.Margin = new Padding(0, 2, 0, 2);
        var texts = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        var pcLabel = new Label { AutoSize = true, Text = "Questo PC · " + Environment.MachineName, ForeColor = Muted, Font = new Font("Segoe UI", 9f), Margin = Padding.Empty };
        texts.Controls.AddRange([pcLabel, _title, _details, _exit, _exitInfo]);
        _toggle.Anchor = AnchorStyles.Right;
        _toggle.Font = new Font("Segoe UI Semibold", 10.5f);
        header.Controls.Add(_face, 0, 0);
        header.Controls.Add(texts, 1, 0);
        header.Controls.Add(_toggle, 2, 0);

        // ── aggiornamento ──
        var updateRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, AutoSize = true };
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _updateFace.Size = new Size(LogicalToDeviceUnits(40), LogicalToDeviceUnits(50));
        updateRow.Controls.Add(_updateFace, 0, 0);
        updateRow.Controls.Add(_updateText, 1, 0);
        updateRow.Controls.Add(_updateProgress, 2, 0);
        updateRow.Controls.Add(_updateNews, 3, 0);
        updateRow.Controls.Add(_updateButton, 4, 0);
        _updateBar.AutoSize = true;
        _updateBar.Controls.Add(updateRow);

        // ── la rete ──
        var networkTitle = new Label { AutoSize = true, Text = "PC nella rete", Font = new Font("Segoe UI Semibold", 13f), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 12, 0) };
        var accountRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        accountRow.Controls.Add(_accountButton);
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(16, 14, 16, 6) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(networkTitle, 0, 0);
        top.Controls.Add(_summary, 1, 0);
        top.Controls.Add(accountRow, 2, 0);
        // i comandi che riguardano tutti i PC: «Amministrazione» e «Aggiorna»
        var commands = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
        _refresh.Margin = Padding.Empty;
        commands.Controls.Add(_admin);
        commands.Controls.Add(_refresh);
        // un pulsante disattivato non riceve il mouse e il suo suggerimento non si vedrebbe: lo mostra il riquadro intorno
        commands.MouseMove += (_, e) =>
        {
            bool over = !_admin.Enabled && _admin.Bounds.Contains(e.Location);
            if (over && _tips.GetToolTip(commands) != _adminHint)
            {
                _tips.SetToolTip(commands, _adminHint);
                _tips.Show(_adminHint, commands, _admin.Left, _admin.Bottom + LogicalToDeviceUnits(4), 4000);
            }
            else if (!over && !string.IsNullOrEmpty(_tips.GetToolTip(commands)))
            {
                _tips.SetToolTip(commands, "");
                _tips.Hide(commands);
            }
        };
        top.Controls.Add(commands, 3, 0);
        top.Controls.Add(_search, 0, 1);
        top.SetColumnSpan(_search, 4);
        _search.Margin = new Padding(0, 8, 0, 0);

        _list.Columns.Add("Nome", LogicalToDeviceUnits(220));
        _list.Columns.Add("Nome di rete", LogicalToDeviceUnits(175));
        _list.Columns.Add("Indirizzo VPN", LogicalToDeviceUnits(105));
        _list.Columns.Add("Stato", LogicalToDeviceUnits(135));
        _list.Columns.Add("Aggiornamento", LogicalToDeviceUnits(190));
        _list.Columns.Add("Ultimo contatto", LogicalToDeviceUnits(125));
        _list.Columns.Add("Account", LogicalToDeviceUnits(140));
        _list.SmallImageList = Dots(LogicalToDeviceUnits(22));
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 4, 16, 8) };
        var listBorder = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(1) };
        listBorder.Controls.Add(_list);
        listBorder.Controls.Add(_message);
        listBorder.Controls.Add(_accountPanel);
        listHost.Controls.Add(listBorder);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        actions.Controls.AddRange([_rdp, _send, _sendText, _share, _probe, _wake, _copy]);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(16, 0, 16, 12) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(actions, 0, 0);
        bottom.SetColumnSpan(actions, 2);
        bottom.Controls.Add(_status, 0, 1);
        bottom.Controls.Add(_busy, 1, 1);
        _status.Height = LogicalToDeviceUnits(28);

        var menu = new ContextMenuStrip();
        var miRdp = menu.Items.Add("Desktop remoto", null, (_, _) => OpenRemoteDesktop());
        var miSend = menu.Items.Add("Invia file…", null, (_, _) => PickAndSend());
        var miText = menu.Items.Add("Invia testo…", null, (_, _) => SendText());
        var miShare = menu.Items.Add("Apri le cartelle condivise", null, (_, _) => OpenShares());
        var miWake = menu.Items.Add("Accendi", null, (_, _) => Wake());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_followItem);
        _followItem.Click += (_, _) => ToggleFollow();
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Verifica collegamento", null, (_, _) => Probe());
        menu.Items.Add("Copia indirizzo", null, (_, _) => CopyAddress(false));
        menu.Items.Add("Copia nome di rete (nome.vpn)", null, (_, _) => CopyHostName());
        menu.Items.Add("Copia nome", null, (_, _) => CopyAddress(true));
        menu.Items.Add(new ToolStripSeparator());
        var miUpdate = menu.Items.Add(RemoteUpdate.MenuText, null, (_, _) => RemoteUpdateSelected());
        var miUpdateAll = menu.Items.Add(RemoteUpdate.AllMenuText, null, (_, _) => RemoteUpdateAll());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_renameItem);
        menu.Items.Add(_removeItem);
        _renameItem.Click += (_, _) => RenameSelected();
        _removeItem.Click += (_, _) => RemoveSelected();
        menu.Opening += (_, e) =>
        {
            var row = Selected;
            if (row is null) { e.Cancel = true; return; }
            miRdp.Enabled = _rdp.Enabled;
            miSend.Enabled = _send.Enabled;
            miText.Enabled = _sendText.Enabled;
            miShare.Enabled = _share.Enabled;
            miWake.Enabled = _wake.Enabled;
            _followItem.Checked = _host.Watcher.Follow.Contains(row.Device);
            _followItem.Enabled = !PlanciaModel.IsThisPc(row, _host.MyAddress);
            miUpdate.Enabled = PlanciaModel.IsMine(row, _net.Account.Username) && !PlanciaModel.IsThisPc(row, _host.MyAddress);
            miUpdate.ToolTipText = miUpdate.Enabled
                ? "Gli chiede di installare l'ultima versione pubblicata, senza che nessuno debba confermare là (la VPN di quel dispositivo si ferma per qualche secondo). Ti risponde con un messaggio."
                : "Solo per gli altri dispositivi del tuo account.";
            miUpdateAll.Enabled = UpdateTargets().Count > 0;
            _renameItem.Enabled = PlanciaModel.IsMine(row, _net.Account.Username);
            _renameItem.ToolTipText = _renameItem.Enabled ? "" : "Si rinominano solo i PC del tuo account.";
            _removeItem.Enabled = PlanciaModel.CanRemove(row, _host.MyAddress, _net.Account.Username);
            _removeItem.ToolTipText = _removeItem.Enabled ? "" : "Si tolgono solo i PC spenti del tuo account (per esempio un PC vecchio rimasto nell'elenco).";
        };
        menu.ShowItemToolTips = true;
        _list.ContextMenuStrip = menu;
        menu.Items[0].Font = new Font(menu.Font, FontStyle.Bold);

        // l'ordine di aggiunta decide l'ordine dei pannelli agganciati in alto
        Controls.Add(listHost);
        Controls.Add(bottom);
        Controls.Add(top);
        Controls.Add(_updateBar);
        Controls.Add(header);

        _tips.SetToolTip(_send, "Invia uno o più file a questo PC (puoi anche trascinarli sul PC nell'elenco).");
        _tips.SetToolTip(_share, "Apre in Esplora file le cartelle condivise del PC (\\\\indirizzo).");
        _tips.SetToolTip(_probe, "Prova se il PC risponde e se il desktop remoto è attivo.");
        _tips.SetToolTip(_rdp, _rdpManager is not null
            ? "Si apre in RdpManager, in una scheda, con le credenziali salvate per quel PC."
            : "Si apre con Connessione Desktop remoto di Windows (con RdpManager 1.22 o più nuovo si aprirebbe lì, con le credenziali salvate).");
        _tips.SetToolTip(_exit, "Utile fuori casa: su Internet esci dalla connessione di casa (stesso indirizzo pubblico di casa).\nSe il server non lo permette, marshmelloVPN la spegne da sola.");
    }

    private static ImageList Dots(int size)
    {
        var list = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
        foreach (var color in new[] { Color.FromArgb(46, 170, 80), Color.FromArgb(185, 188, 196) })
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                float d = size * 0.42f;
                using var b = new SolidBrush(color);
                g.FillEllipse(b, (size - d) / 2, (size - d) / 2, d, d);
            }
            list.Images.Add(bmp);
        }
        return list;
    }

    private void WireEvents()
    {
        _host.Changed += OnHostChanged;
        _toggle.Click += (_, _) => { _host.ToggleConnection(); RefreshHeader(); };
        _updateButton.Click += (_, _) =>
        {
            if (_host.JustUpdated)
                _host.DismissJustUpdated();
            else
                _host.InstallUpdate();
        };
        _updateNews.LinkClicked += (_, _) => OpenUrl($"{AppInfo.ReleasesUrl}/tag/v{AppInfo.VersionText}");
        _refresh.Click += async (_, _) => await LoadDevicesAsync(userAsked: true);
        _admin.Click += (_, _) => OpenAdmin();
        _accountButton.FlatAppearance.BorderSize = 0;
        _accountButton.Click += (_, _) => _accountMenu.Show(_accountButton, new Point(0, _accountButton.Height));
        _accountPanel.SignInClicked += async (_, _) => await PanelSignInAsync();
        _accountPanel.RegisterClicked += async (_, _) => await RegisterAsync(_accountPanel.Server, _accountPanel.User);
        Shown += (_, _) =>
        {
            // accesso con la password provvisoria rimasto a metà (finestra chiusa): si riprende da qui
            if (_net.Account.Source == VpnAccountSource.Own && _net.Account.State.MustChangePassword && !_net.IsStopped)
                ChoosePassword();
        };
        _search.TextChanged += (_, _) => FillList();
        _list.SelectedIndexChanged += (_, _) => UpdateActions();
        _list.DoubleClick += (_, _) => { if (_rdp.Enabled && !_updateCellClicked) OpenRemoteDesktop(); };
        // il pulsante rapido «⟳ Aggiorna» sulla riga (colonna «Aggiornamento»)
        _list.MouseClick += async (_, e) =>
        {
            _updateCellClicked = false;
            var hit = _list.HitTest(e.Location);
            if (e.Button != MouseButtons.Left || hit.Item?.Tag is not VpnDashboardRow row || hit.SubItem is null
                || hit.Item.SubItems.IndexOf(hit.SubItem) != UpdateColumn || !CanUpdate(row))
                return;
            _updateCellClicked = true;
            if (RemoteUpdateTracker.Get(row.Device) is { Final: false })
                return; // già in corso
            await SendRemoteUpdatesAsync([row]);
        };
        _list.MouseMove += (_, e) =>
        {
            var hit = _list.HitTest(e.Location);
            bool onButton = hit.Item?.Tag is VpnDashboardRow r && hit.SubItem is not null
                && hit.Item.SubItems.IndexOf(hit.SubItem) == UpdateColumn && CanUpdate(r);
            _list.Cursor = onButton ? Cursors.Hand : Cursors.Default;
        };
        Action trackerChanged = () => { if (!IsDisposed) RefreshUpdateCells(); };
        RemoteUpdateTracker.Changed += trackerChanged;
        FormClosed += (_, _) => RemoteUpdateTracker.Changed -= trackerChanged;
        _list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _rdp.Enabled)
                OpenRemoteDesktop();
            else if (e.KeyCode == Keys.F2 && Selected is { } row && PlanciaModel.IsMine(row, _net.Account.Username))
                RenameSelected();
        };
        _list.DragOver += OnDragOver;
        _list.DragDrop += OnDragDrop;
        _rdp.Click += (_, _) => OpenRemoteDesktop();
        _send.Click += (_, _) => PickAndSend();
        _sendText.Click += (_, _) => SendText();
        _wake.Click += (_, _) => Wake();
        _exit.CheckedChanged += (_, _) => { if (!_settingExit) _host.SetExit(_exit.Checked); };
        _share.Click += (_, _) => OpenShares();
        _probe.Click += (_, _) => Probe();
        _copy.Click += (_, _) => CopyAddress(false);
        _timer.Tick += async (_, _) => await LoadDevicesAsync(userAsked: false);
        Shown += async (_, _) =>
        {
            _host.CheckForUpdatesIfStale();
            _timer.Start();
            await LoadDevicesAsync(userAsked: false);
        };
        FormClosed += (_, _) =>
        {
            _host.Changed -= OnHostChanged;
            _timer.Dispose();
            _closing.Cancel();
        };
    }

    private void OnHostChanged(object? sender, EventArgs e)
    {
        if (IsDisposed)
            return;
        RefreshHeader();
        // l'elenco c'è solo con la VPN collegata: quando si collega (o cade) lo si rilegge subito, non al giro dei 30 secondi
        bool up = _net.TunnelUp;
        if (up != _listTunnelUp && !_loading)
        {
            _listTunnelUp = up;
            _ = LoadDevicesAsync(false);
        }
    }

    // ── questo PC e aggiornamento ──

    private void RefreshHeader()
    {
        var mood = _host.Mood;
        if (_shownMood != mood)
        {
            _shownMood = mood;
            var old = _face.Image;
            _face.Image = MarshmallowIcon.Render(LogicalToDeviceUnits(136), mood);
            old?.Dispose();
        }
        _title.Text = ClientStatusText.Shown(_host.StatusText, _host.Details); // «Connesso via HTTPS» col relay in uso
        _title.ForeColor = PlanciaText.TitleColor(mood);
        _details.Text = PlanciaText.Details(_host.StatusText, _host.MyAddress, _host.Details, DateTime.UtcNow);
        _toggle.Text = _host.IsOn ? "Disconnetti" : "Connetti";
        _toggle.Enabled = _host.CanToggle;
        _settingExit = true;
        _exit.Checked = _host.ExitWanted;
        _settingExit = false;
        _exitInfo.Text = PlanciaText.ExitText(_host.ExitState, _host.IsOn);
        _exitInfo.Visible = _exitInfo.Text.Length > 0;
        _exitInfo.ForeColor = _host.ExitState == VpnExitState.NonDisponibile ? Color.FromArgb(190, 50, 50) : Muted;

        RefreshUpdateBar();

        RefreshAccount();
    }

    /// <summary>Senza account (o con la password cambiata) il riquadro di accesso prende il posto dell'elenco; con l'account
    /// c'è il pulsante col nome e il suo menu.</summary>
    private void RefreshAccount()
    {
        var account = _net.Account;
        // «Amministrazione» solo con l'account aperto e la VPN collegata (la plancia web si apre dall'indirizzo interno):
        // altrimenti disattivato, col suggerimento del perché
        var (canAdmin, hint) = WebAdmin.ButtonState(account.SignedIn && !_net.IsStopped, _net.TunnelUp);
        _admin.Enabled = canAdmin && !_adminBusy;
        _adminHint = hint;
        _admin.AccessibleDescription = _adminHint;
        _tips.SetToolTip(_admin, _adminHint);
        var view = PlanciaText.AccountView(account, _net.IsStopped, _net.CanFollowRdpManager);
        _accountButton.Text = view.AccountText;
        _accountButton.Visible = !view.ShowSignIn;
        if (!_accountMenu.Items.Cast<ToolStripItem>().Select(i => i.Text).SequenceEqual(view.MenuItems))
        {
            _accountMenu.Items.Clear();
            foreach (var item in view.MenuItems)
                _accountMenu.Items.Add(item, null, (_, _) => OnAccountMenu(item));
        }
        if (view.ShowSignIn)
        {
            _accountPanel.Notice = view.Notice;
            if (_accountPanel.Server.Length == 0)
                _accountPanel.Server = account.ServerUrl.Length > 0 ? account.ServerUrl : _host.ServerGuess;
            if (_accountPanel.User.Length == 0)
                _accountPanel.User = account.Username;
            _message.Visible = false;
            _accountPanel.Visible = true;
            _accountPanel.BringToFront();
        }
        else
        {
            _accountPanel.Visible = false;
        }
    }

    /// <summary>
    /// La striscia dell'aggiornamento: «aggiornata» (verde, il marshmallow fa qualche salto), aggiornamento in corso (rosa,
    /// il marshmallow saltella e la barra avanza), versione nuova disponibile (gialla, «Installa adesso»), niente.
    /// </summary>
    private void RefreshUpdateBar()
    {
        string state;
        if (_host.UpdateProgress is { } step)
        {
            state = "corso";
            _updateText.Text = PlanciaText.UpdateStepText(step);
            bool download = step.Stage == UpdateStage.Scaricamento;
            _updateProgress.Style = download ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            if (download)
                _updateProgress.Value = Math.Clamp((int)(step.Fraction * 100), 0, 100);
            _updateProgress.Visible = true;
            _updateButton.Visible = false;
            _updateNews.Visible = false;
            if (_updateBarState != state)
                _updateFace.Set(MarshmallowMood.Felice, brand: true, bounces: null);
            _updateBar.BackColor = UpdatePink;
        }
        else if (_host.JustUpdated)
        {
            state = "fatto";
            _updateText.Text = PlanciaText.JustUpdatedText();
            _updateProgress.Visible = false;
            _updateNews.Visible = true;
            _updateButton.Text = "OK";
            _updateButton.Visible = true;
            _updateButton.Enabled = true;
            if (_updateBarState != state)
                _updateFace.Set(MarshmallowMood.Felice, brand: false, bounces: 4);
            _updateBar.BackColor = UpdateGreen;
        }
        else if (_host.AvailableUpdate is { } update)
        {
            state = "disponibile";
            _updateText.Text = PlanciaText.UpdateBanner(update.Version);
            _updateProgress.Visible = false;
            _updateNews.Visible = false;
            _updateButton.Text = "Installa adesso";
            _updateButton.Visible = true;
            _updateButton.Enabled = !_host.UpdateInProgress;
            if (_updateBarState != state)
                _updateFace.Set(MarshmallowMood.Felice, brand: true, bounces: 0);
            _updateBar.BackColor = UpdateYellow;
        }
        else
        {
            state = "";
        }
        _updateBarState = state;
        _updateBar.Visible = state.Length > 0;
    }

    private void OpenUrl(string url)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            SetStatus("Il browser non si apre: " + ex.Message);
        }
    }

    // ── la rete ──

    internal async Task LoadDevicesAsync(bool userAsked)
    {
        if (_loading || IsDisposed)
            return;
        _net.Reload();
        RefreshHeader();
        if (!_net.Account.SignedIn || _net.IsStopped)
        {
            _rows = [];
            _list.Items.Clear();
            _summary.Text = "";
            UpdateActions();
            return;
        }
        _loading = true;
        if (userAsked)
            BeginBusy("Aggiornamento dell'elenco…");
        try
        {
            if (await _net.GetDevicesAsync(_closing.Token) is not { } devices)
            {
                // VPN non collegata (o indirizzo interno muto): niente elenco, mai dall'indirizzo pubblico, e nessun riepilogo
                var off = VpnDashboardModel.VpnOff();
                _rows = [];
                _summary.Text = VpnDashboardModel.Summary(off);
                ShowMessage(off.Message);
                if (userAsked)
                    SetStatus(off.Message);
                return;
            }
            var fromServer = VpnDashboardModel.FromDevices(devices, DateTimeOffset.UtcNow);
            // questo PC si vede in linea quando la sua VPN è collegata (lo sa lui prima del server); altrimenti il perché,
            // con le parole di Android
            var view = fromServer with
            {
                Rows = PlanciaModel.WithThisPc(fromServer.Rows, _host.MyAddress, _net.TunnelUp, PlanciaText.ThisPcNotHere(_host.StatusText)),
            };
            _rows = PlanciaModel.Ordered(view.Rows, _host.MyAddress);
            _summary.Text = VpnDashboardModel.Summary(view);
            if (view.Status == VpnDashboardStatus.Empty)
                ShowMessage(view.Message);
            else
                FillList();
            if (userAsked)
                SetStatus("Elenco aggiornato.");
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (PasswordChangedException ex)
        {
            // al posto dell'elenco c'è il riquadro di accesso (RefreshHeader sotto); l'icona ha già avvisato con un fumetto
            _rows = [];
            _list.Items.Clear();
            SetStatus(ex.Message);
            RefreshHeader();
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException or HttpRequestException)
        {
            var view = VpnDashboardModel.FromError(ex);
            if (_rows.Count == 0)
                ShowMessage(view.Message);
            SetStatus(view.Message);
        }
        finally
        {
            _loading = false;
            if (userAsked)
                EndBusy();
            UpdateActions();
        }
    }

    /// <summary>
    /// «Amministrazione»: codice monouso dal server, poi il browser sulla plancia web con l'accesso già fatto. Server vecchio:
    /// la pagina di accesso; server irraggiungibile: solo il messaggio. Il codice non compare da nessuna parte.
    /// </summary>
    private async void OpenAdmin()
    {
        if (_adminBusy)
            return;
        _adminBusy = true;
        _admin.Enabled = false;
        BeginBusy("Apro l'amministrazione…");
        try
        {
            var result = await WebAdmin.OpenAsync(_net.Account, _net.TunnelUp, _net.CreateWebLinkAsync, _urlOpener,
                insideUrl: _net.InsideUrl, ct: _closing.Token);
            if (!IsDisposed)
                SetStatus(result.Message);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        finally
        {
            _adminBusy = false;
            if (!IsDisposed)
            {
                EndBusy();
                RefreshAccount();
            }
        }
    }

    private void ShowMessage(string text)
    {
        _message.Text = text;
        _message.Visible = true;
        _message.BringToFront();
        _list.Items.Clear();
    }

    private void FillList()
    {
        if (IsDisposed)
            return;
        var keep = Selected?.Device;
        var me = _host.MyAddress;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var row in _rows.Where(r => VpnDashboardModel.Matches(r, _search.Text)))
            {
                bool mine = PlanciaModel.IsThisPc(row, me);
                bool followed = _host.Watcher.Follow.Contains(row.Device);
                var item = new ListViewItem((followed ? "🔔 " : "") + (mine ? row.Name + "  (questo PC)" : row.Name), row.Connected ? 0 : 1) { Tag = row };
                item.SubItems.Add(row.Address.Length > 0 ? VpnHostNames.HostNameFor(row.Device) : "");
                item.SubItems.Add(row.Address);
                item.SubItems.Add(row.StateText);
                item.SubItems.Add(UpdateCellText(row));
                item.SubItems.Add(row.LastContactText);
                item.SubItems.Add(row.Owner ?? "");
                if (mine)
                    item.Font = new Font(_list.Font, FontStyle.Bold);
                if (!row.Connected)
                    item.ForeColor = Muted;
                _list.Items.Add(item);
                if (row.Device == keep)
                    item.Selected = true;
            }
        }
        finally
        {
            _list.EndUpdate();
        }
        if (_list.Items.Count == 0 && _rows.Count > 0)
            ShowMessage("Nessun PC corrisponde alla ricerca.");
        else
            _message.Visible = _list.Items.Count == 0 && _message.Visible;
        if (_list.Items.Count > 0)
            _message.Visible = false;
        UpdateActions();
    }

    private VpnDashboardRow? Selected => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as VpnDashboardRow : null;

    private void UpdateActions()
    {
        var row = Selected;
        bool any = row is not null && row.Address.Length > 0;
        bool mine = row is not null && PlanciaModel.IsThisPc(row, _host.MyAddress);
        // questo PC: nessuna azione verso sé stesso (resta il clic destro per copiare il nome o rinominarlo)
        _rdp.Enabled = any && !mine;
        _share.Enabled = any && !mine;
        _probe.Enabled = any && !mine;
        _copy.Enabled = any && !mine;
        var block = row is null ? "Scegli un PC dall'elenco." : PlanciaModel.SendBlockReason(row, _host.MyAddress, _net.Account.Username);
        _send.Enabled = row is not null && !mine && block is null && _net.Account.SignedIn;
        _tips.SetToolTip(_send, block ?? "Invia uno o più file a questo PC (puoi anche trascinarli sul PC nell'elenco).");
        _sendText.Enabled = _send.Enabled;
        _tips.SetToolTip(_sendText, block ?? "Manda un testo breve (per esempio quello che hai negli appunti): sull'altro PC si copia con un clic.");
        _wake.Enabled = row is not null && !mine && _host.Watcher.CanWake(row);
        _tips.SetToolTip(_wake, row is null ? "Scegli un PC spento dall'elenco."
            : row.Connected ? "È già acceso."
            : _wake.Enabled ? "Lo accende da lontano (Wake-on-LAN) con l'aiuto di un PC acceso nella sua stessa rete."
            : WakePlanner.UnknownText(row.Name));
    }

    // ── azioni ──

    private void OpenRemoteDesktop()
    {
        if (Selected is not { } row)
            return;
        try
        {
            bool inRdpManager = RemoteDesktopLauncher.Open(row.Name, row.Address, _rdpManager is null ? "" : _rdpManager);
            SetStatus(inRdpManager ? $"Desktop remoto verso {row.Name}: si apre in RdpManager…"
                : RdpManagerLauncher.InstalledVersion() is { } old
                    ? $"Desktop remoto verso {row.Name} ({row.Address}) con Windows: RdpManager {old.ToString(3)} è troppo vecchio per aprirlo lì, aggiornalo alla {RdpManagerLauncher.MinimumVersion.ToString(3)} o più nuova."
                    : $"Desktop remoto verso {row.Name} ({row.Address})…");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetStatus("Il desktop remoto non si apre: " + ex.Message);
        }
    }

    private void OpenShares()
    {
        if (Selected is not { } row)
            return;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"\\\\{row.Address}\\") { UseShellExecute = true });
            SetStatus($"Cartelle condivise di {row.Name}: se chiede utente e password, sono quelli di Windows di quel PC.");
        }
        catch (Win32Exception ex)
        {
            SetStatus("Esplora file non si apre: " + ex.Message);
        }
    }

    private async void Probe()
    {
        if (Selected is not { } row)
            return;
        BeginBusy($"Verifica di {row.Name}…");
        try
        {
            var result = await PeerProbe.ProbeAsync(row.Address, _closing.Token);
            SetStatus($"{row.Name}: {PlanciaModel.ProbeText(result)}");
        }
        finally
        {
            EndBusy();
        }
    }

    private void CopyAddress(bool name)
    {
        if (Selected is not { } row)
            return;
        try
        {
            Clipboard.SetText(name ? row.Device : row.Address);
            SetStatus(name ? $"Nome «{row.Device}» copiato." : $"Indirizzo {row.Address} copiato.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus("Gli appunti sono occupati da un altro programma: riprova.");
        }
    }

    private void CopyHostName()
    {
        if (Selected is not { } row || VpnHostNames.HostNameFor(row.Device) is not { Length: > 0 } host)
            return;
        try
        {
            Clipboard.SetText(host);
            SetStatus($"Nome di rete «{host}» copiato: funziona con la VPN collegata (\\\\{host}, desktop remoto verso {host}).");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus("Gli appunti sono occupati da un altro programma: riprova.");
        }
    }

    private async void RenameSelected()
    {
        if (Selected is not { } row || !PlanciaModel.IsMine(row, _net.Account.Username))
            return;
        bool mine = PlanciaModel.IsThisPc(row, _host.MyAddress);
        string newName;
        using (var form = new RenameForm(row.Device, mine))
        {
            if (form.ShowDialog(this) != DialogResult.OK)
                return;
            newName = form.NewName;
        }
        BeginBusy($"Rinomino {row.Device}…");
        try
        {
            await _net.RenameDeviceAsync(row.Device, newName, _closing.Token);
            // gli avvisi «quando si accende» seguono il nome nuovo
            if (_host.Watcher.Follow.Contains(row.Device))
            {
                _host.Watcher.Follow.Set(row.Device, false);
                _host.Watcher.Follow.Set(newName, true);
            }
            SetStatus($"Fatto: «{row.Device}» ora si chiama «{newName}» su tutti i PC del tuo account.");
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return;
        }
        catch (SyncServerException ex)
        {
            SetStatus(PlanciaModel.RenameError(ex.Code, ex.Message, newName));
        }
        catch (Exception ex) when (ex is SyncUnreachableException or HttpRequestException or InvalidOperationException)
        {
            SetStatus("Il PC non si è rinominato: " + ex.Message);
        }
        finally
        {
            EndBusy();
        }
        await LoadDevicesAsync(userAsked: false);
    }

    private async void RemoveSelected()
    {
        if (Selected is not { } row || !PlanciaModel.CanRemove(row, _host.MyAddress, _net.Account.Username))
            return;
        var answer = MessageBox.Show(this,
            $"Togliere «{row.Device}» ({row.Address}) dalla rete marshmelloVPN?\n\nFallo solo per un PC che non usi più (o vecchio doppione di un PC che ora ha un altro nome): se quel PC si riaccende con marshmelloVPN, si registra di nuovo da solo.",
            "marshmelloVPN", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;
        BeginBusy($"Tolgo {row.Device} dalla rete…");
        try
        {
            await _net.RemoveDeviceAsync(row.Device, _closing.Token);
            _host.Watcher.Follow.Set(row.Device, false);
            SetStatus($"«{row.Device}» non è più nella rete.");
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return;
        }
        catch (SyncServerException ex)
        {
            SetStatus("Il PC non si è tolto: " + ex.Message);
        }
        catch (Exception ex) when (ex is SyncUnreachableException or HttpRequestException or InvalidOperationException)
        {
            SetStatus("Il PC non si è tolto: " + ex.Message);
        }
        finally
        {
            EndBusy();
        }
        await LoadDevicesAsync(userAsked: false);
    }

    private void ToggleFollow()
    {
        if (Selected is not { } row)
            return;
        bool follow = !_host.Watcher.Follow.Contains(row.Device);
        try
        {
            _host.Watcher.Follow.Set(row.Device, follow);
            SetStatus(follow ? $"Ti avviso quando {row.Name} si accende o si spegne (anche a plancia chiusa)." : $"Niente più avvisi per {row.Name}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("L'avviso non si riesce a salvare: " + ex.Message);
        }
        FillList();
    }

    private const int UpdateColumn = 4;
    private bool _updateCellClicked;

    private bool CanUpdate(VpnDashboardRow row) => PlanciaModel.IsMine(row, _net.Account.Username) && !PlanciaModel.IsThisPc(row, _host.MyAddress);

    /// <summary>La cella «Aggiornamento»: il pulsante, o a che punto è («Scarico la 2.6.0… 45%», «Fatto: gira la 2.6.0»).</summary>
    private string UpdateCellText(VpnDashboardRow row)
    {
        if (!CanUpdate(row))
            return "";
        if (RemoteUpdateTracker.Get(row.Device) is { } e)
            return e.Final ? (e.Failed ? "⚠ " : "✓ ") + e.Line + "   ⟳" : $"{e.Overall}%  {e.Line}";
        return "⟳ Aggiorna";
    }

    private void RefreshUpdateCells()
    {
        foreach (ListViewItem item in _list.Items)
            if (item.Tag is VpnDashboardRow row && item.SubItems.Count > UpdateColumn)
                item.SubItems[UpdateColumn].Text = UpdateCellText(row);
    }

    /// <summary>Gli altri dispositivi del proprio account (accesi o no: chi è spento lo farà alla prossima accensione).</summary>
    private List<VpnDashboardRow> UpdateTargets() =>
        _rows.Where(r => PlanciaModel.IsMine(r, _net.Account.Username) && !PlanciaModel.IsThisPc(r, _host.MyAddress)).ToList();

    private async void RemoteUpdateSelected()
    {
        if (Selected is not { } row)
            return;
        await SendRemoteUpdatesAsync([row]);
    }

    private async void RemoteUpdateAll()
    {
        var targets = UpdateTargets();
        if (targets.Count == 0)
            return;
        if (MessageBox.Show(this, RemoteUpdate.AskAllText(targets.Count), RemoteUpdate.MenuText, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        await SendRemoteUpdatesAsync(targets);
    }

    private async Task SendRemoteUpdatesAsync(IReadOnlyList<VpnDashboardRow> targets)
    {
        BeginBusy(targets.Count == 1 ? $"Richiesta di aggiornamento a {targets[0].Name}…" : $"Richiesta di aggiornamento a {targets.Count} dispositivi…");
        int sent = 0;
        string? error = null;
        try
        {
            foreach (var row in targets)
            {
                try
                {
                    await _net.SendUpdateCommandAsync(row.Device, _closing.Token);
                    sent++;
                    RemoteUpdateTracker.Requested(row.Device, row.Name);
                }
                catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                               or HttpRequestException or IOException)
                {
                    error = $"{row.Name}: {VpnFileModel.SendError(ex)}";
                }
            }
            var done = targets.Count == 1 && sent == 1 ? RemoteUpdate.SentText(targets[0].Name) : RemoteUpdate.SentAllText(sent);
            SetStatus(error is null ? done : (sent > 0 ? done + " Non inviata a " + error : "Richiesta non inviata. " + error));
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        finally
        {
            EndBusy();
        }
    }

    private async void SendText()
    {
        if (Selected is not { } row || !_sendText.Enabled)
            return;
        string? clip = null;
        try
        {
            if (Clipboard.ContainsText())
                clip = Clipboard.GetText();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
        if (clip is not null && System.Text.Encoding.UTF8.GetByteCount(clip) > VpnTextMessage.MaxBytes)
            clip = null;
        using var form = new SendTextForm(row.Name, clip);
        if (form.ShowDialog(this) != DialogResult.OK)
            return;
        BeginBusy($"Invio del testo a {row.Name}…");
        try
        {
            await _net.SendTextAsync(row.Device, form.Message, _closing.Token);
            SetStatus(VpnTextMessage.SentText(row.Name));
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException or ArgumentException)
        {
            SetStatus("Testo non inviato: " + (ex is ArgumentException ? ex.Message : VpnFileModel.SendError(ex)));
        }
        finally
        {
            EndBusy();
        }
    }

    private async void Wake()
    {
        if (Selected is not { } row || !_wake.Enabled)
            return;
        BeginBusy($"Accensione di {row.Name}…");
        try
        {
            SetStatus(await _host.Watcher.WakeAsync(row));
        }
        finally
        {
            EndBusy();
        }
    }

    private void PickAndSend()
    {
        if (Selected is not { } row || !_send.Enabled)
            return;
        using var dialog = new OpenFileDialog { Title = $"File da inviare a {row.Name}", Multiselect = true, CheckFileExists = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            SendFiles(row, dialog.FileNames);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true)
            return;
        var item = _list.GetItemAt(_list.PointToClient(new Point(e.X, e.Y)).X, _list.PointToClient(new Point(e.X, e.Y)).Y);
        if (item?.Tag is not VpnDashboardRow row)
            return;
        item.Selected = true;
        if (PlanciaModel.SendBlockReason(row, _host.MyAddress, _net.Account.Username) is null && _net.Account.SignedIn)
            e.Effect = DragDropEffects.Copy;
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || Selected is not { } row)
            return;
        var files = paths.Where(File.Exists).ToArray();
        if (files.Length == 0)
        {
            SetStatus("Si possono inviare solo file (non cartelle): comprimi la cartella in uno .zip e trascina quello.");
            return;
        }
        SendFiles(row, files);
    }

    /// <summary>I file partono nei «Trasferimenti» (a pezzi, con pausa e ripresa): la plancia dice solo che sono partiti.</summary>
    private void SendFiles(VpnDashboardRow row, IReadOnlyList<string> files)
    {
        int started = _host.SendFiles(row, files);
        if (started > 0)
            SetStatus(VpnTransferText.StartedText(started, row.Name));
    }

    // ── account ──

    private AccountSwitchResult? _lastSwitch;

    private string? _previousUser;

    private Task SwitchAsync(string server, string user, string password, string? code, CancellationToken ct)
    {
        _previousUser = _net.Account.SignedIn ? _net.Account.Username : null;
        return Task.Run(async () => _lastSwitch = await _net.SwitchUserAsync(server, user, password, code, ct), ct);
    }

    /// <summary>Dopo un accesso, un cambio utente o una registrazione: nuova intestazione, eventuale scelta della password, elenco.</summary>
    private async Task AfterAccountChangeAsync()
    {
        var result = _lastSwitch;
        _accountPanel.Error = "";
        _accountPanel.ClearPassword();
        RefreshHeader();
        bool told = result is not null && _net.Account.SignedIn;
        if (told)
            SetStatus(PlanciaText.SwitchDoneText(result!, _net.Account.Username, _previousUser));
        if (result is { MustChangePassword: true })
            ChoosePassword();
        await LoadDevicesAsync(userAsked: !told); // l'esito del cambio resta da leggere (niente «Elenco aggiornato.» sopra)
    }

    /// <summary>
    /// «Accedi…» dall'avviso «Questo PC non è più nella rete»: il riquadro di accesso, se la plancia lo mostra (nessun
    /// account, password che non vale più); altrimenti l'accesso con un altro account («Cambia utente»).
    /// </summary>
    internal void AskSignIn()
    {
        RefreshHeader();
        if (_accountPanel.Visible)
            _accountPanel.Select();
        else
            _ = SwitchUserDialogAsync();
    }

    private async Task PanelSignInAsync()
    {
        _accountPanel.Error = "";
        _accountPanel.SetBusy(true);
        try
        {
            await SwitchAsync(_accountPanel.Server, _accountPanel.User, _accountPanel.Password, null, _closing.Token);
        }
        catch (Exception ex) when (AccountErrors.IsExpected(ex))
        {
            _accountPanel.Error = AccountErrors.Text(ex);
            return;
        }
        finally
        {
            if (!IsDisposed)
                _accountPanel.SetBusy(false);
        }
        await AfterAccountChangeAsync();
    }

    private async Task RegisterAsync(string server, string user)
    {
        using var form = new SignInForm(AccountDialogMode.Register, server.Length > 0 ? server : _host.ServerGuess, user, SwitchAsync);
        if (form.ShowDialog(this) == DialogResult.OK)
            await AfterAccountChangeAsync();
    }

    private void OnAccountMenu(string item)
    {
        if (item == PlanciaText.AccountMenuItems[0])
            _ = SwitchUserDialogAsync();
        else if (item == PlanciaText.FollowRdpManagerItem)
            _ = FollowRdpManagerAsync();
        else
            _ = ChangePasswordDialogAsync();
    }

    /// <summary>«Segui l'account di RdpManager»: sposta il PC nell'account di RdpManager e poi lo segue. Ogni errore atteso finisce in un
    /// messaggio (il metodo parte con <c>_ =</c> dal menu: niente eccezioni che nessuno guarda).</summary>
    private async Task FollowRdpManagerAsync()
    {
        var previousUser = _net.Account.Username;
        AccountSwitchResult result;
        BeginBusy("Passo all'account di RdpManager…");
        try
        {
            result = await Task.Run(() => _net.FollowRdpManagerAsync(_closing.Token), _closing.Token);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (AccountErrors.IsExpected(ex) || ex is IOException or UnauthorizedAccessException
                                       or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            if (IsDisposed)
                return;
            RefreshHeader();
            var text = PlanciaText.FollowFailedText(AccountErrors.Text(ex));
            SetStatus(text);
            MessageBox.Show(this, text, PlanciaText.FollowRdpManagerItem, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        finally
        {
            EndBusy();
        }
        if (IsDisposed)
            return;
        RefreshHeader();
        SetStatus(PlanciaText.FollowDoneText(result, _net.Account.Username, previousUser));
        await LoadDevicesAsync(userAsked: false); // senza «Elenco aggiornato.» sopra il testo dell'esito
    }

    private async Task SwitchUserDialogAsync()
    {
        using var form = new SignInForm(AccountDialogMode.SwitchUser,
            _net.Account.ServerUrl.Length > 0 ? _net.Account.ServerUrl : _host.ServerGuess, "", SwitchAsync);
        if (form.ShowDialog(this) == DialogResult.OK)
            await AfterAccountChangeAsync();
    }

    private async Task ChangePasswordDialogAsync()
    {
        if (_net.Account.Source == VpnAccountSource.RdpManager)
        {
            // il suo file qui si legge soltanto: la password si cambia da RdpManager
            MessageBox.Show(this, PlanciaText.ChangePasswordFromRdpManager, "Cambia password", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var form = new ChangePasswordForm(false, (current, next, ct) => Task.Run(() => _net.ChangePasswordAsync(current, next, ct), ct));
        if (form.ShowDialog(this) == DialogResult.OK)
        {
            SetStatus("Password cambiata. Gli altri PC dell'account devono accedere con quella nuova.");
            await LoadDevicesAsync(userAsked: true);
        }
    }

    /// <summary>«Scegli la tua password»: dopo l'accesso con la provvisoria data dall'amministratore.</summary>
    private void ChoosePassword()
    {
        using var form = new ChangePasswordForm(true, (current, next, ct) => Task.Run(() => _net.ChangePasswordAsync(current, next, ct), ct));
        if (form.ShowDialog(this) == DialogResult.OK)
            SetStatus("Password scelta: da ora vale solo la tua.");
    }

    // ── barra in basso ──

    private void SetStatus(string text)
    {
        if (!IsDisposed)
            _status.Text = text;
    }

    private void BeginBusy(string text)
    {
        _busyCount++;
        _busy.Visible = true;
        SetStatus(text);
    }

    private void EndBusy()
    {
        _busyCount = Math.Max(0, _busyCount - 1);
        if (!IsDisposed)
            _busy.Visible = _busyCount > 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _face.Image?.Dispose();
            _tips.Dispose();
            _closing.Dispose();
        }
        base.Dispose(disposing);
    }
}
