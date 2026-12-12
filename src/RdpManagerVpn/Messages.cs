using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// I testi ricevuti dagli altri dispositivi, come una chat in basso a destra. Compare senza prendere la tastiera (chi sta
/// scrivendo altrove non la chiude per sbaglio: non ha né Invio né Esc), resta finché non la si chiude, e i messaggi si
/// ritrovano da «Messaggi ricevuti…» nel menu dell'icona. Fino alla 2.4.2 era una finestra al centro dello schermo che
/// prendeva il fuoco: un Invio battuto in quel momento la chiudeva e il testo era perso.
/// </summary>
internal sealed class MessagesForm : Form
{
    private const int WsExTopMost = 0x00000008;
    private readonly ReceivedMessages _store;
    private readonly TextBox _text = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.White, BorderStyle = BorderStyle.None, TabStop = false };
    private readonly Button _copy = new() { Text = CopyText, AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _clear = new() { Text = "Svuota", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _close = new() { Text = "Chiudi", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private IReadOnlyList<ReceivedMessage> _messages = [];
    private const string CopyText = "Copia l'ultimo";

    public MessagesForm(ReceivedMessages store)
    {
        _store = store;
        Text = "marshmelloVPN · messaggi ricevuti";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        Size = new Size(430, 320);
        MinimumSize = new Size(320, 220);
        ShowInTaskbar = false;
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        buttons.Controls.AddRange([_close, _copy, _clear]);
        var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 12, 6, 0), BackColor = Color.White };
        host.Controls.Add(_text);
        Controls.Add(host);
        Controls.Add(buttons);
        // niente AcceptButton né CancelButton: Invio ed Esc non devono mai chiuderla
        _copy.Click += (_, _) => CopyLast();
        _clear.Click += (_, _) => { _store.Clear(); Fill([]); };
        _close.Click += (_, _) => Close();
        Load += (_, _) => PlaceBottomRight();
    }

    /// <summary>La finestra compare senza attivarsi: la tastiera resta al programma in cui si stava scrivendo.</summary>
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExTopMost; // sopra le altre finestre senza usare TopMost, che la attiverebbe
            return cp;
        }
    }

    /// <summary>Mostra i messaggi (l'ultimo in vista). <paramref name="activate"/>: solo se l'ha chiesta l'utente dal menu.</summary>
    public void ShowMessages(IReadOnlyList<ReceivedMessage> messages, bool activate)
    {
        Fill(messages);
        if (!Visible)
            Show();
        if (activate)
            Activate();
    }

    internal void Fill(IReadOnlyList<ReceivedMessage> messages)
    {
        _messages = messages;
        _text.Text = messages.Count == 0
            ? ReceivedMessages.EmptyText
            : ReceivedMessages.Transcript(messages, DateTimeOffset.Now).ReplaceLineEndings("\r\n");
        _text.SelectionStart = _text.TextLength;
        _text.SelectionLength = 0;
        if (_text.IsHandleCreated)
            _text.ScrollToCaret();
        _copy.Text = CopyText;
        _copy.Enabled = _clear.Enabled = messages.Count > 0;
    }

    internal string ShownText => _text.Text;

    private void PlaceBottomRight()
    {
        var area = (Screen.PrimaryScreen ?? Screen.FromControl(this)).WorkingArea;
        Location = new Point(Math.Max(area.Left, area.Right - Width - 12), Math.Max(area.Top, area.Bottom - Height - 12));
        _text.SelectionStart = _text.TextLength;
        _text.ScrollToCaret();
    }

    private void CopyLast()
    {
        if (_messages.Count == 0)
            return;
        try
        {
            Clipboard.SetText(_messages[^1].Text);
            _copy.Text = "Copiato";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "Gli appunti sono occupati da un altro programma: riprova.", "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (ArgumentException)
        {
            // testo vuoto: niente da copiare
        }
    }
}
