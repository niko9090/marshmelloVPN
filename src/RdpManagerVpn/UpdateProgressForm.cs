using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// A che punto è l'aggiornamento chiesto agli altri dispositivi: una riga per dispositivo, con la barra, la fase e alla fine
/// la versione che gira davvero là (la manda il programma nuovo appena parte). Lo stato vale per la plancia (colonna
/// «Aggiornamento») e per la finestrella in basso a destra.
/// </summary>
internal static class RemoteUpdateTracker
{
    public sealed record Entry(string Name, int Overall, string Line, bool Final, bool Failed, DateTime UpdatedUtc);

    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Sul thread dell'interfaccia.</summary>
    public static event Action? Changed;

    public static Entry? Get(string device) => Entries.TryGetValue(device, out var e) ? e : null;

    public static IReadOnlyList<KeyValuePair<string, Entry>> All() => Entries.OrderBy(e => e.Value.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Richiesta appena mandata: la barra parte da zero e aspetta la prima risposta.</summary>
    public static void Requested(string device, string name)
    {
        Entries[device] = new Entry(name, 0, "Richiesta inviata: aspetto che risponda (se è spento, alla prossima accensione)…", false, false, DateTime.UtcNow);
        Changed?.Invoke();
        UpdateProgressForm.ShowOrRefresh();
    }

    public static void Report(string device, RemoteUpdateStatus s)
    {
        var name = Entries.TryGetValue(device, out var old) ? old.Name : device;
        Entries[device] = new Entry(name, RemoteUpdate.Overall(s), RemoteUpdate.StatusLine(s), RemoteUpdate.IsFinal(s.Phase), s.Phase == UpdatePhase.Errore, DateTime.UtcNow);
        Changed?.Invoke();
        UpdateProgressForm.ShowOrRefresh();
    }

    public static void Forget(string device)
    {
        if (Entries.Remove(device))
            Changed?.Invoke();
    }

    public static bool AnyRunning => Entries.Values.Any(e => !e.Final);
}

/// <summary>La finestrella in basso a destra con le barre (non prende la tastiera, come i messaggi).</summary>
internal sealed class UpdateProgressForm : Form
{
    private static UpdateProgressForm? _instance;
    private readonly TableLayoutPanel _rows = new() { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new Padding(12, 8, 12, 8) };

    public static void ShowOrRefresh()
    {
        if (_instance is not { IsDisposed: false })
        {
            _instance = new UpdateProgressForm();
            _instance.FormClosed += (_, _) => _instance = null;
        }
        _instance.Fill();
        if (!_instance.Visible)
            _instance.Show();
    }

    private UpdateProgressForm()
    {
        Text = "Aggiornamento di marshmelloVPN";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(LogicalToDeviceUnits(380), LogicalToDeviceUnits(120));
        Controls.Add(_rows);
        var close = new Button { Text = "Chiudi", Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(30), FlatStyle = FlatStyle.System };
        close.Click += (_, _) => Close();
        Controls.Add(close);
    }

    protected override bool ShowWithoutActivation => true;

    private void Fill()
    {
        var entries = RemoteUpdateTracker.All();
        _rows.SuspendLayout();
        _rows.Controls.Clear();
        _rows.RowStyles.Clear();
        foreach (var (_, e) in entries)
        {
            var name = new Label { Text = e.Name, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 6, 0, 2) };
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Clamp(e.Overall, 0, 100), Width = LogicalToDeviceUnits(350), Height = LogicalToDeviceUnits(14),
                Style = e.Overall == 0 && !e.Final ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous };
            var line = new Label { Text = e.Line, AutoSize = true, MaximumSize = new Size(LogicalToDeviceUnits(350), 0),
                ForeColor = e.Failed ? Color.Firebrick : e.Final ? Color.SeaGreen : Color.DimGray, Margin = new Padding(0, 2, 0, 4) };
            _rows.Controls.Add(name);
            _rows.Controls.Add(bar);
            _rows.Controls.Add(line);
        }
        _rows.ResumeLayout();
        var wanted = LogicalToDeviceUnits(40) + entries.Count * LogicalToDeviceUnits(68);
        ClientSize = new Size(ClientSize.Width, Math.Min(wanted, LogicalToDeviceUnits(420)));
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
    }
}
