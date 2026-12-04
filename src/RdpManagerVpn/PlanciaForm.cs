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
    void InstallUpdate();
    void CheckForUpdatesIfStale();

    /// <summary>Indirizzo del server proposto per «Accedi…» (dal profilo VPN).</summary>
    string ServerGuess { get; }

    /// <summary>Lo stato è cambiato (ogni 2 secondi l'icona lo rilegge).</summary>
    event EventHandler? Changed;
}

/// <summary>
/// La plancia di marshmelloVPN: in alto questo PC (stato con il marshmallow, numeri del tunnel, Connetti/Disconnetti) e
/// l'aggiornamento se c'è; sotto i PC della rete (dal server, ogni 30 secondi) con le azioni: desktop remoto, invio di
/// file (anche trascinandoli su un PC), cartelle condivise, verifica del collegamento, copia dell'indirizzo.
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

    private readonly Panel _updateBar = new() { Dock = DockStyle.Top, Visible = false, BackColor = Color.FromArgb(255, 244, 206), Padding = new Padding(16, 8, 16, 8) };
    private readonly Label _updateText = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Button _updateButton = new() { Text = "Installa adesso", AutoSize = true, Anchor = AnchorStyles.Right };

    private readonly Label _account = new() { AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left };
    private readonly LinkLabel _signIn = new() { AutoSize = true, Anchor = AnchorStyles.Left, LinkColor = Accent, ActiveLinkColor = Accent };

    private readonly TextBox _search = new() { PlaceholderText = "Cerca per nome, indirizzo o account", Width = 300, Anchor = AnchorStyles.Left };
    private readonly Label _summary = new() { AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left };
    private readonly Button _refresh = new() { Text = "Aggiorna", AutoSize = true, Anchor = AnchorStyles.Right };

    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        BorderStyle = BorderStyle.None, AllowDrop = true, HeaderStyle = ColumnHeaderStyle.Nonclickable,
    };
    private readonly Label _message = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Muted, Visible = false, BackColor = Color.White };

    private readonly Button _rdp = ActionButton("Desktop remoto");
    private readonly Button _send = ActionButton("Invia file…");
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

    public PlanciaForm(IPlanciaHost host, NetworkBackend net)
    {
        _host = host;
        _net = net;
        Text = "marshmelloVPN";
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice);
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Page;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(720, 480);
        Size = new Size(920, 640);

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
        texts.Controls.AddRange([pcLabel, _title, _details]);
        _toggle.Anchor = AnchorStyles.Right;
        _toggle.Font = new Font("Segoe UI Semibold", 10.5f);
        header.Controls.Add(_face, 0, 0);
        header.Controls.Add(texts, 1, 0);
        header.Controls.Add(_toggle, 2, 0);

        // ── aggiornamento ──
        var updateRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true };
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        updateRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        updateRow.Controls.Add(_updateText, 0, 0);
        updateRow.Controls.Add(_updateButton, 1, 0);
        _updateBar.AutoSize = true;
        _updateBar.Controls.Add(updateRow);

        // ── la rete ──
        var networkTitle = new Label { AutoSize = true, Text = "PC nella rete", Font = new Font("Segoe UI Semibold", 13f), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 12, 0) };
        var accountRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        accountRow.Controls.AddRange([_account, _signIn]);
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(16, 14, 16, 6) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(networkTitle, 0, 0);
        top.Controls.Add(_summary, 1, 0);
        top.Controls.Add(accountRow, 2, 0);
        top.Controls.Add(_refresh, 3, 0);
        top.Controls.Add(_search, 0, 1);
        top.SetColumnSpan(_search, 4);
        _search.Margin = new Padding(0, 8, 0, 0);

        _list.Columns.Add("Nome", LogicalToDeviceUnits(250));
        _list.Columns.Add("Indirizzo VPN", LogicalToDeviceUnits(120));
        _list.Columns.Add("Stato", LogicalToDeviceUnits(110));
        _list.Columns.Add("Ultimo contatto", LogicalToDeviceUnits(140));
        _list.Columns.Add("Account", LogicalToDeviceUnits(150));
        _list.SmallImageList = Dots(LogicalToDeviceUnits(22));
        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 4, 16, 8) };
        var listBorder = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(1) };
        listBorder.Controls.Add(_list);
        listBorder.Controls.Add(_message);
        listHost.Controls.Add(listBorder);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        actions.Controls.AddRange([_rdp, _send, _share, _probe, _copy]);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(16, 0, 16, 12) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(actions, 0, 0);
        bottom.SetColumnSpan(actions, 2);
        bottom.Controls.Add(_status, 0, 1);
        bottom.Controls.Add(_busy, 1, 1);
        _status.Height = LogicalToDeviceUnits(28);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Desktop remoto", null, (_, _) => OpenRemoteDesktop());
        menu.Items.Add("Invia file…", null, (_, _) => PickAndSend());
        menu.Items.Add("Apri le cartelle condivise", null, (_, _) => OpenShares());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Verifica collegamento", null, (_, _) => Probe());
        menu.Items.Add("Copia indirizzo", null, (_, _) => CopyAddress(false));
        menu.Items.Add("Copia nome", null, (_, _) => CopyAddress(true));
        menu.Opening += (_, e) =>
        {
            var row = Selected;
            if (row is null) { e.Cancel = true; return; }
            menu.Items[0].Enabled = _rdp.Enabled;
            menu.Items[1].Enabled = _send.Enabled;
            menu.Items[2].Enabled = _share.Enabled;
        };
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
        _updateButton.Click += (_, _) => _host.InstallUpdate();
        _refresh.Click += async (_, _) => await LoadDevicesAsync(userAsked: true);
        _signIn.LinkClicked += async (_, _) => await SignInAsync();
        _search.TextChanged += (_, _) => FillList();
        _list.SelectedIndexChanged += (_, _) => UpdateActions();
        _list.DoubleClick += (_, _) => { if (_rdp.Enabled) OpenRemoteDesktop(); };
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter && _rdp.Enabled) OpenRemoteDesktop(); };
        _list.DragOver += OnDragOver;
        _list.DragDrop += OnDragDrop;
        _rdp.Click += (_, _) => OpenRemoteDesktop();
        _send.Click += (_, _) => PickAndSend();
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
        if (!IsDisposed)
            RefreshHeader();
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
        _title.Text = _host.StatusText;
        _title.ForeColor = PlanciaText.TitleColor(mood);
        _details.Text = PlanciaText.Details(_host.StatusText, _host.MyAddress, _host.Details, DateTime.UtcNow);
        _toggle.Text = _host.IsOn ? "Disconnetti" : "Connetti";
        _toggle.Enabled = _host.CanToggle;

        if (_host.AvailableUpdate is { } update)
        {
            _updateText.Text = PlanciaText.UpdateBanner(update.Version);
            _updateButton.Enabled = !_host.UpdateInProgress;
            _updateButton.Text = _host.UpdateInProgress ? "Scaricamento…" : "Installa adesso";
            _updateBar.Visible = true;
        }
        else
        {
            _updateBar.Visible = false;
        }

        var account = _net.Account;
        _account.Text = account.Description;
        _signIn.Text = account.SignedIn ? "Cambia account…" : "Accedi…";
    }

    // ── la rete ──

    private async Task LoadDevicesAsync(bool userAsked)
    {
        if (_loading || IsDisposed)
            return;
        _net.Reload();
        RefreshHeader();
        if (!_net.Account.SignedIn)
        {
            _rows = [];
            ShowMessage("Per vedere i PC della rete e scambiare file serve l'accesso all'account del server.\n\nPremi «Accedi…» in alto (è lo stesso account di RdpManager).");
            _summary.Text = "";
            UpdateActions();
            return;
        }
        _loading = true;
        if (userAsked)
            BeginBusy("Aggiornamento dell'elenco…");
        try
        {
            var devices = await _net.GetDevicesAsync(_closing.Token);
            var view = VpnDashboardModel.FromDevices(devices, DateTimeOffset.UtcNow);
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
                var item = new ListViewItem(mine ? row.Name + "  (questo PC)" : row.Name, row.Connected ? 0 : 1) { Tag = row };
                item.SubItems.Add(row.Address);
                item.SubItems.Add(row.StateText);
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
        _rdp.Enabled = any && !mine;
        _share.Enabled = any && !mine;
        _probe.Enabled = any;
        _copy.Enabled = any;
        var block = row is null ? "Scegli un PC dall'elenco." : PlanciaModel.SendBlockReason(row, _host.MyAddress, _net.Account.Username);
        _send.Enabled = row is not null && block is null && _net.Account.SignedIn;
        _tips.SetToolTip(_send, block ?? "Invia uno o più file a questo PC (puoi anche trascinarli sul PC nell'elenco).");
    }

    // ── azioni ──

    private void OpenRemoteDesktop()
    {
        if (Selected is not { } row)
            return;
        try
        {
            RemoteDesktopLauncher.Open(row.Name, row.Address);
            SetStatus($"Desktop remoto verso {row.Name} ({row.Address})…");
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

    private void PickAndSend()
    {
        if (Selected is not { } row || !_send.Enabled)
            return;
        using var dialog = new OpenFileDialog { Title = $"File da inviare a {row.Name}", Multiselect = true, CheckFileExists = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _ = SendFilesAsync(row, dialog.FileNames);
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
        _ = SendFilesAsync(row, files);
    }

    private async Task SendFilesAsync(VpnDashboardRow row, IReadOnlyList<string> files)
    {
        int sent = 0;
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            BeginBusy($"Invio di «{name}» a {row.Name}…");
            try
            {
                await _net.SendFileAsync(row.Device, path, _closing.Token);
                sent++;
                SetStatus(VpnFileModel.SentText(row.Name, name));
            }
            catch (OperationCanceledException) when (_closing.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                           or HttpRequestException or IOException or UnauthorizedAccessException)
            {
                SetStatus($"«{name}»: {VpnFileModel.SendError(ex)}");
                MessageBox.Show(this, $"«{name}» non è stato inviato a {row.Name}.\n\n{VpnFileModel.SendError(ex)}", "marshmelloVPN",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            }
            finally
            {
                EndBusy();
            }
        }
        if (sent > 1)
            SetStatus($"{sent} file inviati a {row.Name}: il PC deve accettarli.");
    }

    private async Task SignInAsync()
    {
        using var form = new SignInForm(_net.Account.ServerUrl.Length > 0 ? _net.Account.ServerUrl : _host.ServerGuess,
            _net.Account.Username, _net.SignInAsync);
        if (form.ShowDialog(this) == DialogResult.OK)
        {
            RefreshHeader();
            await LoadDevicesAsync(userAsked: true);
        }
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
