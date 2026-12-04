using System.Diagnostics;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// «Desktop remoto» della plancia: in RdpManager (una scheda, con le credenziali salvate) se c'è e sa farlo (1.22 o più
/// nuovo), altrimenti la Connessione Desktop remoto di Windows verso l'indirizzo VPN del PC.
/// </summary>
internal static class RemoteDesktopLauncher
{
    public static string Arguments(string address) => "/v:" + address;

    /// <summary>
    /// Restituisce true se l'ha aperto RdpManager, false se Connessione Desktop remoto. <paramref name="rdpManagerExe"/>:
    /// null = cercarlo, vuoto = non c'è.
    /// </summary>
    public static bool Open(string name, string address, string? rdpManagerExe = null)
    {
        if (address.Length == 0)
            throw new InvalidOperationException($"{name} non ha un indirizzo nella VPN.");
        if ((rdpManagerExe ?? RdpManagerLauncher.Find()) is { Length: > 0 } exe)
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in RdpManagerLauncher.Arguments(name, address))
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            return true;
        }
        using var _ = Process.Start(new ProcessStartInfo("mstsc.exe", Arguments(address)) { UseShellExecute = true });
        return false;
    }
}

/// <summary>Trova RdpManager installato (dalla voce di disinstallazione) se è abbastanza nuovo per «--apri-pc».</summary>
internal static class RdpManagerLauncher
{
    /// <summary>La prima versione di RdpManager che apre un PC su richiesta (<c>--apri-pc nome indirizzo</c>).</summary>
    public static readonly Version MinimumVersion = new(1, 22, 0);
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7FF64784-2691-4921-9773-262F51FF85B9}_is1";

    public static IReadOnlyList<string> Arguments(string name, string address) => ["--apri-pc", name, address];

    public static string? Find()
    {
        foreach (var dir in Candidates())
        {
            var exe = Path.Combine(dir, "RdpManager.exe");
            if (IsUsable(exe))
                return exe;
        }
        return null;
    }

    /// <summary>Il file esiste e la sua versione è almeno <see cref="MinimumVersion"/>.</summary>
    public static bool IsUsable(string exe)
    {
        try
        {
            if (!File.Exists(exe))
                return false;
            var info = FileVersionInfo.GetVersionInfo(exe);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) >= MinimumVersion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static IEnumerable<string> Candidates()
    {
        foreach (var hive in new[] { Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryHive.CurrentUser })
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
            {
                string? location = null;
                try
                {
                    using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey(UninstallKey);
                    location = key?.GetValue("InstallLocation") as string;
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                }
                if (!string.IsNullOrWhiteSpace(location))
                    yield return location.Trim().Trim('"');
            }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RdpManager");
    }
}

/// <summary>Un testo arrivato da un altro PC: si legge e si copia negli appunti.</summary>
internal sealed class TextMessageForm : Form
{
    private readonly TextBox _text = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.White };

    public TextMessageForm(string title, string text)
    {
        Text = title;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(560, 380);
        MinimumSize = new Size(400, 260);
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        ShowInTaskbar = true;
        TopMost = true;
        _text.Text = text.ReplaceLineEndings("\r\n");
        var copy = new Button { Text = "Copia negli appunti", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
        var close = new Button { Text = "Chiudi", AutoSize = true, Padding = new Padding(10, 4, 10, 4), DialogResult = DialogResult.Cancel };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(text);
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show(this, "Gli appunti sono occupati da un altro programma: riprova.", "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(10) };
        buttons.Controls.AddRange([close, copy]);
        var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 12, 12, 0) };
        host.Controls.Add(_text);
        Controls.Add(host);
        Controls.Add(buttons);
        AcceptButton = copy;
        CancelButton = close;
        Shown += (_, _) => { copy.Focus(); Activate(); };
    }
}

/// <summary>«Invia testo…»: scrive (o incolla) un testo breve da mandare a un altro PC; si apre con gli appunti già dentro.</summary>
internal sealed class SendTextForm : Form
{
    private readonly TextBox _text = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, AcceptsReturn = true };
    private readonly Label _count = new() { AutoSize = true, ForeColor = Color.FromArgb(105, 110, 120), Anchor = AnchorStyles.Left };
    private readonly Button _ok = new() { Text = "Invia", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };

    public SendTextForm(string to, string? initial)
    {
        Text = $"Testo da inviare a {to}";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(560, 380);
        MinimumSize = new Size(400, 260);
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        ShowInTaskbar = false;
        _text.Text = initial ?? "";
        var cancel = new Button { Text = "Annulla", AutoSize = true, Padding = new Padding(10, 4, 10, 4), DialogResult = DialogResult.Cancel };
        _ok.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        var hint = new Label
        {
            AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 0, 0, 6), ForeColor = Color.FromArgb(105, 110, 120),
            Text = $"{to} lo vedrà in una finestra con «Copia negli appunti» (deve essere un PC del tuo account).",
        };
        var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 12, 12, 0) };
        host.Controls.Add(_text);
        host.Controls.Add(hint);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, Padding = new Padding(12, 8, 12, 10) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
        buttons.Controls.AddRange([cancel, _ok]);
        bottom.Controls.Add(_count, 0, 0);
        bottom.Controls.Add(buttons, 1, 0);
        Controls.Add(host);
        Controls.Add(bottom);
        CancelButton = cancel;
        _text.TextChanged += (_, _) => UpdateCount();
        UpdateCount();
        Shown += (_, _) => { _text.Focus(); _text.SelectAll(); };
    }

    public string Message => _text.Text;

    private void UpdateCount()
    {
        int bytes = System.Text.Encoding.UTF8.GetByteCount(_text.Text);
        _count.Text = bytes > VpnTextMessage.MaxBytes ? $"Troppo lungo ({bytes / 1024} KB, al massimo {VpnTextMessage.MaxBytes / 1024} KB): mandalo come file." : "";
        _count.ForeColor = bytes > VpnTextMessage.MaxBytes ? Color.FromArgb(190, 50, 50) : Color.FromArgb(105, 110, 120);
        _ok.Enabled = bytes is > 0 and <= VpnTextMessage.MaxBytes && !string.IsNullOrWhiteSpace(_text.Text);
    }
}

/// <summary>La richiesta per un file in arrivo, con i pulsanti grandi di Windows: Accetta, Rifiuta, Più tardi.</summary>
internal static class IncomingFilePrompt
{
    public static IncomingFileDecision Ask(IncomingFile file)
    {
        var folder = VpnFileModel.DefaultFolder();
        var accept = new TaskDialogCommandLinkButton("Accetta", $"Lo salvo in {folder}");
        var reject = new TaskDialogCommandLinkButton("Rifiuta", "Il file viene cancellato dal server");
        var later = new TaskDialogCommandLinkButton("Più tardi", "Resta sul server: lo ritrovi al prossimo avvio");
        var page = new TaskDialogPage
        {
            Caption = "marshmelloVPN",
            Heading = VpnFileModel.Title,
            Text = VpnFileModel.PromptText(file),
            Icon = TaskDialogIcon.Information,
            Buttons = { accept, reject, later },
            DefaultButton = accept,
            AllowCancel = true,
        };
        var answer = TaskDialog.ShowDialog(page, TaskDialogStartupLocation.CenterScreen);
        if (answer == accept)
            return new IncomingFileDecision(IncomingFileChoice.Accept, folder);
        return answer == reject ? new IncomingFileDecision(IncomingFileChoice.Reject) : new IncomingFileDecision(IncomingFileChoice.Later);
    }
}

/// <summary>«Accedi…» della plancia: indirizzo del server, utente e password dell'account (lo stesso di RdpManager).</summary>
internal sealed class SignInForm : Form
{
    private readonly TextBox _server = new() { Width = 340 };
    private readonly TextBox _user = new() { Width = 340 };
    private readonly TextBox _password = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.FromArgb(190, 50, 50), MaximumSize = new Size(360, 0) };
    private readonly Button _ok = new() { Text = "Accedi", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Annulla", AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly Func<string, string, string, CancellationToken, Task> _signIn;

    public SignInForm(string server, string user, Func<string, string, string, CancellationToken, Task> signIn)
    {
        _signIn = signIn;
        Text = "Accedi all'account";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        _server.Text = server;
        _user.Text = user;

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(16), WrapContents = false };
        layout.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(360, 0), Margin = new Padding(0, 0, 0, 10),
            Text = "Lo stesso account del server che usi in RdpManager: serve per vedere i PC della rete e scambiare file.",
        });
        foreach (var (label, box) in new[] { ("Server", _server), ("Utente", _user), ("Password", _password) })
        {
            layout.Controls.Add(new Label { AutoSize = true, Text = label, Margin = new Padding(0, 4, 0, 2) });
            layout.Controls.Add(box);
        }
        layout.Controls.Add(_error);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([_cancel, _ok]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = _cancel;
        _ok.Click += async (_, _) => await TrySignInAsync();
        Shown += (_, _) => (_server.Text.Length == 0 ? _server : _user.Text.Length == 0 ? _user : _password).Focus();
    }

    /// <summary>Indirizzo proposto: il server di sincronizzazione sta sullo stesso nome del server VPN, porta 8443.</summary>
    public static string GuessServer(string? vpnEndpoint)
    {
        if (string.IsNullOrWhiteSpace(vpnEndpoint))
            return "";
        var host = vpnEndpoint.Trim();
        if (host.StartsWith('['))
            return "";
        int colon = host.LastIndexOf(':');
        if (colon > 0)
            host = host[..colon];
        return host.Length == 0 || System.Net.IPAddress.TryParse(host, out _) ? "" : $"https://{host}:8443";
    }

    private async Task TrySignInAsync()
    {
        _error.Text = "";
        UseWaitCursor = true;
        _ok.Enabled = false;
        try
        {
            await _signIn(_server.Text, _user.Text, _password.Text, CancellationToken.None);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (SyncServerException ex)
        {
            _error.Text = ex.Status == System.Net.HttpStatusCode.Unauthorized ? "Utente o password non corretti." : ex.Message;
        }
        catch (Exception ex) when (ex is SyncUnreachableException or ArgumentException or InvalidOperationException or HttpRequestException)
        {
            _error.Text = ex.Message;
        }
        finally
        {
            UseWaitCursor = false;
            _ok.Enabled = true;
        }
    }
}

/// <summary>
/// «Apri la plancia» da un secondo avvio del programma (menu Start, RdpManager): l'icona già accesa aspetta questo
/// segnale e mostra la finestra.
/// </summary>
internal static class PlanciaSignal
{
    public const string Name = @"Local\RdpManagerVPN.ApriPlancia";

    /// <param name="name">Solo le prove ne usano un altro (quello vero può essere già dell'icona accesa).</param>
    public static EventWaitHandle Create(string name = Name) => new(false, EventResetMode.AutoReset, name);

    public static bool TrySignal(string name = Name)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(name);
            return e.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>L'indirizzo IPv4 della scheda di rete della VPN (quella creata dal servizio), se è accesa.</summary>
internal static class AdapterAddress
{
    public static string? Find(string adapterName)
    {
        try
        {
            var nic = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => string.Equals(n.Name, adapterName, StringComparison.OrdinalIgnoreCase)
                                     && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up);
            return nic?.GetIPProperties().UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString();
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return null;
        }
    }
}
