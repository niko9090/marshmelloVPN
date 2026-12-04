using System.Diagnostics;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>«Desktop remoto» della plancia: Connessione Desktop remoto di Windows verso l'indirizzo VPN del PC.</summary>
internal static class RemoteDesktopLauncher
{
    public static string Arguments(string address) => "/v:" + address;

    public static void Open(string name, string address)
    {
        if (address.Length == 0)
            throw new InvalidOperationException($"{name} non ha un indirizzo nella VPN.");
        using var _ = Process.Start(new ProcessStartInfo("mstsc.exe", Arguments(address)) { UseShellExecute = true });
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
        Icon = MarshmallowIcon.CreateIcon(32, MarshmallowMood.Felice);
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
