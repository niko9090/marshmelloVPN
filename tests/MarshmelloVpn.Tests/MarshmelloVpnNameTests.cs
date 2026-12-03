namespace MarshmelloVpn.Tests;

/// <summary>
/// Il nome del prodotto VPN che l'utente vede è «marshmelloVPN» (tutto minuscolo tranne «VPN»). Gli identificatori
/// (servizi, chiavi, percorsi, AppId) restano quelli di prima: cambiarli romperebbe aggiornamenti e installazioni.
/// </summary>
public class MarshmelloVpnNameTests
{
    private const string Name = "marshmelloVPN";

    [Fact]
    public void L_installer_mostra_il_nome_nuovo_ma_tiene_AppId_e_nomi_dei_file()
    {
        var vpn = File.ReadAllText(RepoFile("installer/RdpManagerVpn.iss"));
        Assert.Contains("#define AppName \"marshmelloVPN\"", vpn);
        Assert.Contains("AppId={{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}", vpn);
        Assert.Contains("OutputBaseFilename=RdpManagerVPN-Setup", vpn);
        Assert.Contains("ValueName: \"RdpManagerVPN\"", vpn);
    }

    [Fact]
    public void L_installer_VPN_toglie_la_vecchia_voce_del_menu_Start()
    {
        var vpn = File.ReadAllText(RepoFile("installer/RdpManagerVpn.iss"));
        var start = vpn.IndexOf("[InstallDelete]", StringComparison.Ordinal);
        Assert.True(start >= 0, "manca la sezione [InstallDelete]");
        var end = vpn.IndexOf("\n[", start + 1, StringComparison.Ordinal);
        var section = vpn[start..(end < 0 ? vpn.Length : end)];
        Assert.Contains("Type: files; Name: \"{autoprograms}\\RdpManager VPN.lnk\"", section);
        Assert.Contains("Type: filesandordirs; Name: \"{autoprograms}\\RdpManager VPN\"", section);
        // la voce nuova resta
        Assert.Contains("Name: \"{autoprograms}\\{#AppName}\"; Filename", vpn);
    }

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "installer", "RdpManagerVpn.iss")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repository non trovato"), relative);
    }
}
