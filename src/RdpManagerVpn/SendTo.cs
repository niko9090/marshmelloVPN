using System.Reflection;
using System.Runtime.InteropServices;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// «Invia a → marshmelloVPN» da un altro avvio del programma: la richiesta è già nella cartella delle richieste
/// (<see cref="SendToRequest"/>); questo segnale dice all'icona accesa di andarla a prendere.
/// </summary>
internal static class SendToSignal
{
    public const string Name = @"Local\RdpManagerVPN.InviaA";

    /// <param name="name">Solo le prove ne usano un altro (quello vero può essere già dell'icona accesa).</param>
    public static EventWaitHandle Create(string name = Name) => new(false, EventResetMode.AutoReset, name);

    public static bool TrySignal(string name = Name) => PlanciaSignal.TrySignal(name);
}

/// <summary>
/// La voce «marshmelloVPN» nel menu «Invia a» di Esplora file: un collegamento al programma con <c>--invia</c> nella
/// cartella SendTo dell'utente. Lo crea l'icona all'avvio (l'installazione gira da amministratore e non sa di chi è il
/// profilo); se il programma è stato spostato lo corregge. Senza la voce tutto il resto funziona: mai un'eccezione.
/// </summary>
internal static class SendToShortcut
{
    public const string Description = "Invia i file a un altro PC della VPN";

    public static string PathIn(string sendToFolder) => Path.Combine(sendToFolder, SendToRequest.ShortcutName);

    public static bool TryEnsure(string exePath, string? sendToFolder = null)
    {
        object? shell = null, link = null;
        try
        {
            var folder = sendToFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            if (folder.Length == 0 || !Directory.Exists(folder) || Type.GetTypeFromProgID("WScript.Shell") is not { } type)
                return false;
            var path = PathIn(folder);
            shell = Activator.CreateInstance(type);
            link = shell?.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [path]);
            if (link is null)
                return false;
            if (File.Exists(path)
                && string.Equals(Get(link, "TargetPath"), exePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Get(link, "Arguments"), SendToRequest.Argument, StringComparison.Ordinal))
                return true; // già a posto: non si riscrive a ogni avvio
            Set(link, "TargetPath", exePath);
            Set(link, "Arguments", SendToRequest.Argument);
            Set(link, "WorkingDirectory", Path.GetDirectoryName(exePath) ?? "");
            Set(link, "IconLocation", exePath + ",0");
            Set(link, "Description", Description);
            link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is COMException or TargetInvocationException or IOException or UnauthorizedAccessException
                                       or MissingMethodException or InvalidCastException or NotSupportedException or ArgumentException)
        {
            return false;
        }
        finally
        {
            if (link is not null && Marshal.IsComObject(link))
                Marshal.FinalReleaseComObject(link);
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>Alla disinstallazione: toglie la voce dell'utente che la esegue.</summary>
    public static void TryRemove(string? sendToFolder = null)
    {
        try
        {
            var folder = sendToFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            if (folder.Length > 0)
                File.Delete(PathIn(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Get(object link, string name) =>
        link.GetType().InvokeMember(name, BindingFlags.GetProperty, null, link, null) as string ?? "";

    private static void Set(object link, string name, string value) =>
        link.GetType().InvokeMember(name, BindingFlags.SetProperty, null, link, [value]);
}

/// <summary>«Invia a → marshmelloVPN»: a quale PC della rete mandare i file scelti in Esplora file.</summary>
internal sealed class SendToForm : Form
{
    private readonly NetworkBackend _net;
    private readonly Func<string> _myAddress;
    private readonly Action<string> _done;
    private readonly List<string> _files;
    private readonly Label _heading = new() { AutoSize = false, Height = 30, Anchor = AnchorStyles.Left | AnchorStyles.Right, AutoEllipsis = true, Font = new Font("Segoe UI Semibold", 11.5f) };
    private readonly Label _names = new() { AutoSize = false, Height = 24, Anchor = AnchorStyles.Left | AnchorStyles.Right, AutoEllipsis = true, ForeColor = Color.FromArgb(105, 110, 120) };
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly Label _status = new() { AutoSize = false, Height = 44, Anchor = AnchorStyles.Left | AnchorStyles.Right, ForeColor = Color.FromArgb(105, 110, 120) };
    private readonly Button _send = new() { Text = "Invia", AutoSize = true, Padding = new Padding(14, 4, 14, 4), Enabled = false };
    private readonly Button _cancel = new() { Text = "Annulla", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _plancia = new() { Text = "Apri plancia", AutoSize = true, Padding = new Padding(10, 4, 10, 4), Visible = false };
    private readonly CancellationTokenSource _closing = new();
    private IReadOnlyList<VpnDashboardRow> _targets = [];
    private bool _busy, _loaded;

    public SendToForm(NetworkBackend net, Func<string> myAddress, IEnumerable<string> files, Action openPlancia, Action<string> done)
    {
        _net = net;
        _myAddress = myAddress;
        _done = done;
        _files = files.ToList();
        Text = "marshmelloVPN";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(520, 400);
        MinimumSize = new Size(400, 300);
        MaximizeBox = false;
        MinimizeBox = false;
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        ShowInTaskbar = true;
        TopMost = true; // l'ha chiesta Esplora file: deve comparire davanti, non dietro la sua finestra

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 6, 0, 0) };
        buttons.Controls.AddRange([_cancel, _send, _plancia]);
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(14, 12, 14, 10) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(_heading, 0, 0);
        table.Controls.Add(_names, 0, 1);
        table.Controls.Add(_list, 0, 2);
        table.Controls.Add(_status, 0, 3);
        table.Controls.Add(buttons, 0, 4);
        Controls.Add(table);
        AcceptButton = _send;
        CancelButton = _cancel;

        _list.SelectedIndexChanged += (_, _) => UpdateSend();
        _list.DoubleClick += async (_, _) => await SendAsync();
        _send.Click += async (_, _) => { if (_loaded) await SendAsync(); else await LoadAsync(); };
        _cancel.Click += (_, _) => Close();
        _plancia.Click += (_, _) => { openPlancia(); Close(); };
        FormClosing += (_, _) => _closing.Cancel();
        Shown += async (_, _) => { Activate(); await LoadAsync(); };
        ShowFiles();
    }

    /// <summary>Un'altra richiesta arrivata mentre la finestra è aperta: i file si aggiungono a quelli da inviare.</summary>
    public void AddFiles(IEnumerable<string> files)
    {
        if (_busy)
            return;
        foreach (var f in files)
            if (!_files.Contains(f, StringComparer.OrdinalIgnoreCase))
                _files.Add(f);
        ShowFiles();
    }

    private void ShowFiles()
    {
        _heading.Text = SendToRequest.Heading(_files);
        _names.Text = string.Join(", ", _files.Select(Path.GetFileName));
        _names.Visible = _files.Count > 1;
    }

    private void UpdateSend() => _send.Enabled = !_busy && (!_loaded || (_list.SelectedIndex >= 0 && _files.Count > 0));

    private async Task LoadAsync()
    {
        if (_busy)
            return;
        if (!_net.Account.SignedIn)
        {
            _status.Text = SendToRequest.SignInText;
            _plancia.Visible = true;
            _send.Enabled = false;
            return;
        }
        _busy = true;
        _send.Enabled = false;
        _status.Text = "Leggo l'elenco dei PC…";
        try
        {
            var devices = await _net.GetDevicesAsync(_closing.Token);
            var rows = VpnDashboardModel.FromDevices(devices, DateTimeOffset.UtcNow).Rows;
            _targets = SendToRequest.Targets(rows, _myAddress(), _net.Account.Username);
            _list.Items.Clear();
            foreach (var row in _targets)
                _list.Items.Add(SendToRequest.TargetText(row));
            _loaded = true;
            _send.Text = "Invia";
            if (_targets.Count == 0)
            {
                _status.Text = SendToRequest.NoTargetsText;
                return;
            }
            _list.SelectedIndex = 0;
            _list.Focus();
            _status.Text = "Scegli il PC e premi «Invia». Chi lo riceve deve accettarlo.";
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            // l'elenco non si legge (server o accesso): si può riprovare con lo stesso pulsante
            _status.Text = ex is SyncUnreachableException ? "Il server non risponde: non riesco a leggere l'elenco dei PC." : ex.Message;
            _send.Text = "Riprova";
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
                UpdateSend();
        }
    }

    private async Task SendAsync()
    {
        if (_busy || !_loaded || _list.SelectedIndex < 0 || _list.SelectedIndex >= _targets.Count || _files.Count == 0)
            return;
        var row = _targets[_list.SelectedIndex];
        _busy = true;
        _send.Enabled = false;
        _list.Enabled = false;
        UseWaitCursor = true;
        int sent = 0;
        try
        {
            int count = _files.Count;
            for (int i = 0; i < count; i++)
            {
                var name = Path.GetFileName(_files[i]);
                _status.Text = SendToRequest.ProgressText(name, i + 1, count, row.Name);
                try
                {
                    await _net.SendFileAsync(row.Device, _files[i], _closing.Token);
                    sent++;
                }
                catch (OperationCanceledException) when (_closing.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                               or HttpRequestException or IOException or UnauthorizedAccessException)
                {
                    var why = VpnFileModel.SendError(ex);
                    _status.Text = $"«{name}»: {why}";
                    MessageBox.Show(this, $"«{name}» non è stato inviato a {row.Name}.\n\n{why}" + (sent > 0 ? $"\n\nFile già inviati: {sent}." : ""),
                        "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _files.RemoveRange(0, sent); // quelli già partiti non si rimandano con «Invia»
                    ShowFiles();
                    return;
                }
            }
            _done(SendToRequest.DoneText(sent, row.Name));
            Close();
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UseWaitCursor = false;
                _list.Enabled = true;
                UpdateSend();
            }
        }
    }
}
