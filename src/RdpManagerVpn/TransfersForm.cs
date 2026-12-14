using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// L'elenco «Trasferimenti»: i file che partono o arrivano a pezzi, ognuno con nome, verso chi o da chi, barra di
/// avanzamento, velocità, tempo che manca e i pulsanti Pausa / Riprendi / Annulla. Si aggiorna due volte al secondo; un
/// trasferimento finito sparisce (il messaggio di fine lo dà il fumetto dell'icona).
/// </summary>
internal sealed class TransfersForm : Form
{
    private static readonly Color Muted = Color.FromArgb(105, 110, 120);

    private readonly VpnTransferManager _manager;
    private readonly FlowLayoutPanel _list = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
        Padding = new Padding(10, 8, 10, 8), BackColor = Color.FromArgb(246, 247, 250),
    };
    private readonly Label _empty = new() { Text = VpnTransferText.EmptyText, AutoSize = true, ForeColor = Muted, Margin = new Padding(4, 8, 4, 8) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly Dictionary<string, Row> _rows = [];

    public TransfersForm(VpnTransferManager manager)
    {
        _manager = manager;
        Text = VpnTransferText.Title + " — marshmelloVPN";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(600, 420);
        MinimumSize = new Size(440, 260);
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        ShowInTaskbar = true;
        Controls.Add(_list);
        _list.Controls.Add(_empty);
        _list.Resize += (_, _) => FitRows();
        _timer.Tick += (_, _) => RefreshRows();
        _timer.Start();
        RefreshRows();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Allinea le righe all'elenco del gestore: nuove in fondo, aggiornate al loro posto, finite tolte.</summary>
    private void RefreshRows()
    {
        var now = _manager.Snapshot();
        var ids = now.Select(t => t.Id).ToHashSet();
        foreach (var gone in _rows.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            _list.Controls.Remove(_rows[gone].Panel);
            _rows[gone].Panel.Dispose();
            _rows.Remove(gone);
        }
        foreach (var t in now)
        {
            if (!_rows.TryGetValue(t.Id, out var row))
            {
                row = new Row(this, t.Id);
                _rows[t.Id] = row;
                _list.Controls.Add(row.Panel);
                FitRow(row);
            }
            row.Show(t);
        }
        _empty.Visible = _rows.Count == 0;
    }

    private void FitRows()
    {
        foreach (var row in _rows.Values)
            FitRow(row);
    }

    private void FitRow(Row row)
    {
        var scroll = _list.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
        row.Panel.Width = Math.Max(LogicalToDeviceUnits(300), _list.ClientSize.Width - _list.Padding.Horizontal - scroll - 2);
    }

    private async Task CancelAsync(VpnTransferInfo t, Button button)
    {
        var what = t.Kind == VpnTransferKind.Send ? $"l'invio di «{t.Name}» a {t.Peer}" : $"la ricezione di «{t.Name}» da {t.Peer}";
        var answer = MessageBox.Show(this, $"Annullare {what}?\n\nQuello che è già passato si butta via.", "marshmelloVPN",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;
        button.Enabled = false;
        await _manager.CancelAsync(t.Id);
        if (!IsDisposed)
            RefreshRows();
    }

    /// <summary>Una riga dell'elenco.</summary>
    private sealed class Row
    {
        public readonly TableLayoutPanel Panel = new() { ColumnCount = 3, RowCount = 3, BackColor = Color.White };
        private readonly Label _name = new() { AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true, Font = new Font("Segoe UI Semibold", 10.5f), TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label _peer = new() { AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = Muted, TextAlign = ContentAlignment.MiddleRight };
        private readonly ProgressBar _bar = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000 };
        private readonly Label _detail = new() { AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Button _pause = new() { Text = "Pausa", AutoSize = true, Padding = new Padding(6, 0, 6, 0) };
        private readonly Button _cancel = new() { Text = "Annulla", AutoSize = true, Padding = new Padding(6, 0, 6, 0) };
        private VpnTransferInfo? _last;

        public Row(TransfersForm form, string id)
        {
            // le righe nascono a finestra già aperta: le misure si scalano a mano coi DPI dello schermo (come nella plancia)
            int U(int n) => form.LogicalToDeviceUnits(n);
            Panel.Height = U(96);
            Panel.Margin = new Padding(0, 0, 0, U(8));
            Panel.Padding = new Padding(U(10), U(6), U(8), U(6));
            _bar.Margin = new Padding(0, U(6), U(8), U(6));
            Panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Panel.RowStyles.Add(new RowStyle(SizeType.Absolute, U(26)));
            Panel.RowStyles.Add(new RowStyle(SizeType.Absolute, U(32)));
            Panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Panel.Controls.Add(_name, 0, 0);
            Panel.Controls.Add(_peer, 1, 0);
            Panel.SetColumnSpan(_peer, 2);
            Panel.Controls.Add(_bar, 0, 1);
            Panel.Controls.Add(_pause, 1, 1);
            Panel.Controls.Add(_cancel, 2, 1);
            Panel.Controls.Add(_detail, 0, 2);
            Panel.SetColumnSpan(_detail, 3);
            _pause.Click += (_, _) =>
            {
                if (_last is not { } t)
                    return;
                if (t.State == VpnTransferState.Running)
                    form._manager.Pause(id);
                else
                    form._manager.Resume(id);
                form.RefreshRows();
            };
            _cancel.Click += async (_, _) =>
            {
                if (_last is { } t)
                    await form.CancelAsync(t, _cancel);
            };
        }

        public void Show(VpnTransferInfo t)
        {
            _last = t;
            Set(_name, t.Name);
            Set(_peer, VpnTransferText.PeerText(t));
            Set(_detail, VpnTransferText.Detail(t));
            int value = t.Size <= 0 ? (t.State == VpnTransferState.Running ? 0 : 1000) : (int)(1000.0 * Math.Min(t.Done, t.Size) / t.Size);
            if (_bar.Value != value)
                _bar.Value = Math.Clamp(value, 0, 1000);
            var pauseText = t.State == VpnTransferState.Running ? "Pausa" : "Riprendi";
            Set(_pause, pauseText);
            // con un server vecchio il file passa in un'unica richiesta: niente pausa (resta Annulla)
            _pause.Visible = t.CanPause || t.State != VpnTransferState.Running;
        }

        private static void Set(Control c, string text)
        {
            if (c.Text != text)
                c.Text = text;
        }
    }
}
