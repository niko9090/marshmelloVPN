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
    public static bool IsUsable(string exe) => VersionOf(exe) is { } v && v >= MinimumVersion;

    /// <summary>La versione di RdpManager installato anche se troppo vecchio (null se non c'è): per dire di aggiornarlo.</summary>
    public static Version? InstalledVersion()
    {
        foreach (var dir in Candidates())
            if (VersionOf(Path.Combine(dir, "RdpManager.exe")) is { } v)
                return v;
        return null;
    }

    private static Version? VersionOf(string exe)
    {
        try
        {
            if (!File.Exists(exe))
                return null;
            var info = FileVersionInfo.GetVersionInfo(exe);
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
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
    /// <param name="folder">La cartella dei file ricevuti (impostazioni); null = «Download».</param>
    public static IncomingFileDecision Ask(IncomingFile file, string? folder = null)
    {
        folder ??= VpnFileModel.DefaultFolder();
        while (true)
        {
            var accept = new TaskDialogCommandLinkButton("Accetta", $"Lo salvo in {folder}");
            var elsewhere = new TaskDialogCommandLinkButton("Accetta in un'altra cartella…", "Scegli dove salvarlo, solo per questo file");
            var reject = new TaskDialogCommandLinkButton("Rifiuta", "Il file viene cancellato dal server");
            var later = new TaskDialogCommandLinkButton("Più tardi", "Resta sul server: lo ritrovi al prossimo avvio");
            var page = new TaskDialogPage
            {
                Caption = "marshmelloVPN",
                Heading = VpnFileModel.Title,
                Text = VpnFileModel.PromptText(file),
                Icon = TaskDialogIcon.Information,
                Buttons = { accept, elsewhere, reject, later },
                DefaultButton = accept,
                AllowCancel = true,
            };
            var answer = TaskDialog.ShowDialog(page, TaskDialogStartupLocation.CenterScreen);
            if (answer == accept)
                return new IncomingFileDecision(IncomingFileChoice.Accept, folder);
            if (answer == elsewhere)
            {
                using var dialog = new FolderBrowserDialog
                {
                    Description = $"Dove salvare «{file.FileName}»",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = true,
                    SelectedPath = folder,
                };
                if (dialog.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
                    return new IncomingFileDecision(IncomingFileChoice.Accept, dialog.SelectedPath);
                continue; // scelta annullata: si torna alla domanda
            }
            return answer == reject ? new IncomingFileDecision(IncomingFileChoice.Reject) : new IncomingFileDecision(IncomingFileChoice.Later);
        }
    }
}

/// <summary>Per cosa si apre la finestra dell'account.</summary>
internal enum AccountDialogMode { SignIn, SwitchUser, Register }

/// <summary>I testi degli errori dell'account, come li legge l'utente (stessi per le finestre e per il riquadro di accesso).</summary>
internal static class AccountErrors
{
    public static string Text(Exception ex, string unauthorized = "Utente o password non corretti.") => ex switch
    {
        SyncServerException { Status: System.Net.HttpStatusCode.Unauthorized, Code: not "password_changed" } => unauthorized,
        _ => ex.Message,
    };

    public static bool IsExpected(Exception ex) =>
        ex is SyncServerException or SyncUnreachableException or ArgumentException or InvalidOperationException or HttpRequestException;
}

/// <summary>
/// «Accedi…», «Cambia utente…» e «Registrati…» della plancia: indirizzo del server, utente e password dell'account (lo stesso di
/// RdpManager); registrandosi anche la password ripetuta e il codice di registrazione che dà l'amministratore.
/// </summary>
internal sealed class SignInForm : Form
{
    private readonly TextBox _server = new() { Width = 340 };
    private readonly TextBox _user = new() { Width = 340 };
    private readonly TextBox _password = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly Label _repeatLabel = new() { AutoSize = true, Text = "Ripeti la password", Margin = new Padding(0, 4, 0, 2), Visible = false };
    private readonly TextBox _repeat = new() { Width = 340, UseSystemPasswordChar = true, Visible = false };
    private readonly Label _codeLabel = new() { AutoSize = true, Text = "Codice di registrazione", Margin = new Padding(0, 4, 0, 2), Visible = false };
    private readonly TextBox _code = new() { Width = 340, UseSystemPasswordChar = true, Visible = false };
    private readonly Label _intro = new() { AutoSize = true, MaximumSize = new Size(360, 0), Margin = new Padding(0, 0, 0, 10) };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.FromArgb(190, 50, 50), MaximumSize = new Size(360, 0) };
    private readonly LinkLabel _toggle = new() { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
    private readonly Button _ok = new() { AutoSize = true };
    private readonly Button _cancel = new() { Text = "Annulla", AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly AccountDialogMode _baseMode;
    private readonly Func<string, string, string, string?, CancellationToken, Task> _action;
    private bool _register;

    /// <param name="action">Cosa fare con (server, utente, password, codice di registrazione o null se si entra soltanto).</param>
    public SignInForm(AccountDialogMode mode, string server, string user, Func<string, string, string, string?, CancellationToken, Task> action)
    {
        _baseMode = mode;
        _action = action;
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
        layout.Controls.Add(_intro);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Server", Margin = new Padding(0, 4, 0, 2) });
        layout.Controls.Add(_server);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Utente", Margin = new Padding(0, 4, 0, 2) });
        layout.Controls.Add(_user);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Password", Margin = new Padding(0, 4, 0, 2) });
        layout.Controls.Add(_password);
        layout.Controls.Add(_repeatLabel);
        layout.Controls.Add(_repeat);
        layout.Controls.Add(_codeLabel);
        layout.Controls.Add(_code);
        layout.Controls.Add(_toggle);
        layout.Controls.Add(_error);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([_cancel, _ok]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = _cancel;
        _ok.Click += async (_, _) => await TryAsync();
        _toggle.LinkClicked += (_, _) => ShowRegister(!_register);
        Shown += (_, _) => (_server.Text.Length == 0 ? _server : _user.Text.Length == 0 ? _user : _password).Focus();
        ShowRegister(mode == AccountDialogMode.Register);
    }

    /// <summary>Mostra o nasconde i campi della registrazione (password ripetuta e codice) e cambia i testi.</summary>
    public void ShowRegister(bool register)
    {
        _register = register;
        _repeatLabel.Visible = _repeat.Visible = _codeLabel.Visible = _code.Visible = register;
        _error.Text = "";
        if (register)
        {
            Text = "Registrati";
            _intro.Text = "Crea un account sul server: serve il codice di registrazione che ti ha dato l'amministratore. Scegli una password lunga: resta solo su questo PC.";
            _ok.Text = "Registrati";
            _toggle.Text = "Ho già un account: accedi";
        }
        else
        {
            bool swap = _baseMode == AccountDialogMode.SwitchUser;
            Text = swap ? "Cambia utente" : "Accedi all'account";
            _intro.Text = swap
                ? "Entra con un altro account: questo PC passa al nuovo utente (file e testi di quell'utente arriveranno qui). La VPN resta accesa, con lo stesso indirizzo."
                : "Lo stesso account del server che usi in RdpManager: serve per vedere i PC della rete e scambiare file.";
            _ok.Text = swap ? "Cambia utente" : "Accedi";
            _toggle.Text = "Non hai un account? Registrati…";
        }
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

    private async Task TryAsync()
    {
        _error.Text = "";
        if (_register && _password.Text != _repeat.Text)
        {
            _error.Text = "Le due password non coincidono.";
            return;
        }
        UseWaitCursor = true;
        _ok.Enabled = false;
        try
        {
            await _action(_server.Text, _user.Text, _password.Text, _register ? _code.Text : null, CancellationToken.None);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex) when (AccountErrors.IsExpected(ex))
        {
            _error.Text = AccountErrors.Text(ex);
        }
        finally
        {
            UseWaitCursor = false;
            _ok.Enabled = true;
        }
    }
}

/// <summary>
/// «Cambia password…» (password attuale, nuova, ripetuta) e «Scegli la tua password» (dopo l'accesso con la provvisoria data
/// dall'amministratore: la attuale è quella appena usata, si chiede solo la nuova).
/// </summary>
internal sealed class ChangePasswordForm : Form
{
    private readonly TextBox _current = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly TextBox _new = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly TextBox _repeat = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.FromArgb(190, 50, 50), MaximumSize = new Size(360, 0) };
    private readonly Button _ok = new() { AutoSize = true };
    private readonly Button _cancel = new() { AutoSize = true, DialogResult = DialogResult.Cancel };
    private readonly bool _mustChoose;
    private readonly Func<string?, string, CancellationToken, Task> _change;

    /// <param name="change">Cambia la password: (attuale o null per quella salvata, nuova).</param>
    public ChangePasswordForm(bool mustChoose, Func<string?, string, CancellationToken, Task> change)
    {
        _mustChoose = mustChoose;
        _change = change;
        Text = mustChoose ? "Scegli la tua password" : "Cambia password";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        _ok.Text = mustChoose ? "Scegli" : "Cambia password";
        _cancel.Text = mustChoose ? "Più tardi" : "Annulla";

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(16), WrapContents = false };
        layout.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(360, 0), Margin = new Padding(0, 0, 0, 10),
            Text = mustChoose
                ? "Hai usato una password provvisoria data dall'amministratore: scegli adesso la tua. Dopo il cambio la provvisoria non vale più."
                : "Cambia la password dell'account su tutti i tuoi PC: dopo il cambio gli altri PC devono accedere con quella nuova.",
        });
        if (!mustChoose)
        {
            layout.Controls.Add(new Label { AutoSize = true, Text = "Password attuale", Margin = new Padding(0, 4, 0, 2) });
            layout.Controls.Add(_current);
        }
        layout.Controls.Add(new Label { AutoSize = true, Text = "Password nuova", Margin = new Padding(0, 4, 0, 2) });
        layout.Controls.Add(_new);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Ripeti la password nuova", Margin = new Padding(0, 4, 0, 2) });
        layout.Controls.Add(_repeat);
        layout.Controls.Add(_error);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([_cancel, _ok]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = _cancel;
        _ok.Click += async (_, _) => await TryAsync();
        Shown += (_, _) => (_mustChoose ? _new : _current).Focus();
    }

    private async Task TryAsync()
    {
        _error.Text = "";
        if (_new.Text.Length == 0)
        {
            _error.Text = "Scrivi la password nuova.";
            return;
        }
        if (_new.Text != _repeat.Text)
        {
            _error.Text = "Le due password non coincidono.";
            return;
        }
        UseWaitCursor = true;
        _ok.Enabled = false;
        try
        {
            await _change(_mustChoose ? null : _current.Text, _new.Text, CancellationToken.None);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex) when (AccountErrors.IsExpected(ex))
        {
            _error.Text = AccountErrors.Text(ex, "La password attuale non è corretta.");
        }
        finally
        {
            UseWaitCursor = false;
            _ok.Enabled = true;
        }
    }
}

/// <summary>
/// Il riquadro che nella plancia prende il posto dell'elenco quando non c'è un account (o la sua password non vale più):
/// server, utente, password, «Accedi» e «Registrati…».
/// </summary>
internal sealed class SignInPanel : Panel
{
    private readonly Label _notice = new() { AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 0, 0, 12) };
    private readonly TextBox _server = new() { Width = 340 };
    private readonly TextBox _user = new() { Width = 340 };
    private readonly TextBox _password = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.FromArgb(190, 50, 50), MaximumSize = new Size(460, 0) };
    private readonly Button _signIn = new() { Text = "Accedi", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
    private readonly Button _register = new() { Text = "Registrati…", AutoSize = true };

    public SignInPanel()
    {
        BackColor = Color.White;
        Padding = new Padding(32, 24, 16, 16);
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
        layout.Controls.Add(_notice);
        foreach (var (label, box) in new[] { ("Server", _server), ("Utente", _user), ("Password", _password) })
        {
            layout.Controls.Add(new Label { AutoSize = true, Text = label, Margin = new Padding(0, 4, 0, 2) });
            layout.Controls.Add(box);
        }
        layout.Controls.Add(_error);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([_signIn, _register]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        _signIn.Click += (_, _) => SignInClicked?.Invoke(this, EventArgs.Empty);
        _register.Click += (_, _) => RegisterClicked?.Invoke(this, EventArgs.Empty);
        _password.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _signIn.Enabled)
            {
                e.SuppressKeyPress = true;
                SignInClicked?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    public event EventHandler? SignInClicked;
    public event EventHandler? RegisterClicked;

    public string Server { get => _server.Text; set => _server.Text = value; }
    public string User { get => _user.Text; set => _user.Text = value; }
    public string Password => _password.Text;
    public string Notice { get => _notice.Text; set => _notice.Text = value; }
    public string Error { get => _error.Text; set => _error.Text = value; }

    public void ClearPassword() => _password.Clear();

    public void SetBusy(bool busy)
    {
        _signIn.Enabled = _register.Enabled = !busy;
        UseWaitCursor = busy;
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

/// <summary>«Rinomina…» della plancia: il nome nuovo di un PC del proprio account (lo vedranno tutti i PC dell'account).</summary>
internal sealed class RenameForm : Form
{
    private readonly TextBox _name = new() { Width = 340 };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.FromArgb(190, 50, 50), MaximumSize = new Size(360, 0) };
    private readonly Button _ok = new() { Text = "Rinomina", AutoSize = true };
    private readonly string _current;

    public RenameForm(string current, bool thisPc)
    {
        _current = current;
        Text = thisPc ? "Rinomina questo PC" : $"Rinomina {current}";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ShowInTaskbar = false;
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice, brand: true);
        _name.Text = current;
        var hint = new Label
        {
            AutoSize = true, MaximumSize = new Size(360, 0), ForeColor = Color.FromArgb(105, 110, 120), Margin = new Padding(0, 0, 0, 8),
            Text = "Il nome nuovo lo vedono tutti i PC del tuo account (anche RdpManager). Lettere senza accenti, cifre, spazio e . _ -",
        };
        var cancel = new Button { Text = "Annulla", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([cancel, _ok]);
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(14), Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { AutoSize = true, Text = "Nome del PC" });
        layout.Controls.Add(_name);
        layout.Controls.Add(hint);
        layout.Controls.Add(_error);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = cancel;
        _name.TextChanged += (_, _) => Check();
        _ok.Click += (_, _) => { if (Check()) { DialogResult = DialogResult.OK; Close(); } };
        Check();
        Shown += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    public string NewName => _name.Text.Trim();

    private bool Check()
    {
        bool valid = PlanciaModel.ValidDeviceName(NewName);
        _error.Text = NewName.Length == 0 || valid ? "" : "Solo lettere senza accenti, cifre, spazio e . _ - (al massimo 64).";
        _ok.Enabled = valid && NewName != _current;
        return _ok.Enabled;
    }
}

/// <summary>
/// Il marshmallow che saltella nella striscia dell'aggiornamento: salta mentre si scarica e si installa, fa qualche salto di
/// gioia quando è aggiornata, sta fermo quando aspetta un clic. Disegnato con doppio buffer, senza sfarfallii.
/// </summary>
internal sealed class BouncingMarshmallow : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };
    private Bitmap? _image;
    private MarshmallowMood _mood = MarshmallowMood.Felice;
    private bool _brand = true;
    private int _frame;
    private int _framesLeft = -1; // -1 = salta finché non lo si ferma

    public BouncingMarshmallow()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        _timer.Tick += (_, _) =>
        {
            _frame++;
            if (_framesLeft > 0 && --_framesLeft == 0)
                _timer.Stop();
            Invalidate();
        };
    }

    /// <summary>Quale marshmallow e come: <paramref name="bounces"/> = 0 fermo, null sempre, n = n salti e poi fermo.</summary>
    public void Set(MarshmallowMood mood, bool brand, int? bounces)
    {
        if (_image is null || mood != _mood || brand != _brand)
        {
            _mood = mood;
            _brand = brand;
            _image?.Dispose();
            _image = null;
        }
        if (bounces == 0)
        {
            _timer.Stop();
            _frame = 0;
        }
        else if (!_timer.Enabled || bounces is not null)
        {
            _framesLeft = bounces is { } n ? n * BounceFrames : -1;
            _frame = 0;
            _timer.Start();
        }
        Invalidate();
    }

    private const int BounceFrames = 24; // un salto ogni ~0,8 secondi

    protected override void OnPaint(PaintEventArgs e)
    {
        using (var bg = new SolidBrush(Parent?.BackColor ?? BackColor))
            e.Graphics.FillRectangle(bg, ClientRectangle);
        int size = (int)(Math.Min(Width, Height) * 0.78);
        if (size < 8)
            return;
        if (_image is null || _image.Width != size)
        {
            _image?.Dispose();
            _image = MarshmallowIcon.Render(size, _mood, _brand);
        }
        double phase = _timer.Enabled ? (_frame % BounceFrames) / (double)BounceFrames : 0;
        double lift = Math.Sin(phase * Math.PI); // 0 a terra, 1 in alto
        double squash = phase < 0.12 || phase > 0.88 ? 0.1 * (1 - Math.Abs(phase < 0.5 ? phase : 1 - phase) / 0.12) : 0; // schiacciato quando tocca terra
        int w = (int)(size * (1 + squash)), h = (int)(size * (1 - squash));
        int x = (Width - w) / 2;
        int y = Height - h - (int)(lift * (Height - size) ) - 1;
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        e.Graphics.DrawImage(_image, new Rectangle(x, Math.Max(0, y), w, h));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
