using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>docs/contratto-marshmellovpn.md: gli esempi si leggono davvero e i nomi scritti sono quelli del codice e dell'installer.</summary>
public class DocsContractTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "marshmelloVPN.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("marshmelloVPN.sln non trovato");
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static readonly string Doc = File.ReadAllText(Path.Combine(Root(), "docs", "contratto-marshmellovpn.md"));

    [Fact]
    public void L_esempio_col_solo_codice_si_legge_e_chiede_la_chiave_al_server()
    {
        var f = RdpmConfigFile.Load(Fixture("esempio-codice.rdpmconfig"));
        Assert.Equal("https://vpn.example.com:8443/", f.ServerUrl);
        Assert.Equal("http://10.66.0.1:8787/", f.ServerUrlInside);
        Assert.Equal("codice-di-esempio-non-vero", f.RegistrationCode);
        Assert.Equal("", f.Username);
        Assert.True(f.Vpn!.RequestKeyFromServer);
        Assert.Equal("vpn.example.com:51820", f.Vpn.Endpoint);
        Assert.Equal("10.66.0.1", f.Vpn.Dns);
        Assert.True(WireGuardKeys.IsValidKey(f.Vpn.ServerPublicKey));
        Assert.Equal(["https://vpn.example.com:8443/", "http://10.66.0.1:8787/"], f.ServerCandidates());
    }

    [Fact]
    public void L_esempio_con_account_si_legge_con_utente_e_password()
    {
        var f = RdpmConfigFile.Load(Fixture("esempio-account.rdpmconfig"));
        Assert.Equal("ufficio-mario", f.Username);
        Assert.Equal("frase segreta di esempio", f.Password);
        Assert.True(f.HasSecrets);
        Assert.Equal(VpnDefaults.Network, f.Vpn!.EffectiveAllowedIPs);
        Assert.Equal(VpnDefaults.Keepalive, f.Vpn.Keepalive);
    }

    [Fact]
    public void L_esempio_di_stato_si_legge_con_tutti_i_campi()
    {
        var s = VpnStatus.Parse(File.ReadAllText(Fixture("esempio-stato.txt")))!;
        Assert.Equal(new DateTime(2025, 12, 4, 0, 0, 0, DateTimeKind.Utc), s.LastHandshakeUtc);
        Assert.Equal(1048576ul, s.TxBytes);
        Assert.Equal(2097152ul, s.RxBytes);
        Assert.Equal(new DateTime(2025, 12, 4, 0, 0, 30, DateTimeKind.Utc), s.UpdatedUtc);
        Assert.Equal(new DateTime(2025, 12, 3, 23, 59, 0, DateTimeKind.Utc), s.StartedUtc);
        // il formato scritto dal servizio è quello documentato
        Assert.Equal(File.ReadAllText(Fixture("esempio-stato.txt")).ReplaceLineEndings("\n"), s.Format());
    }

    [Fact]
    public void I_nomi_documentati_sono_quelli_del_codice_e_dell_installer()
    {
        var iss = File.ReadAllText(Path.Combine(Root(), "installer", "RdpManagerVpn.iss"));
        Assert.Contains("AppId={{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}", iss);
        Assert.Contains(@"Uninstall\{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}_is1", Doc);
        Assert.Contains($"`{ClientPaths.ServiceName}`", Doc);
        Assert.Contains($"`{MigrationPaths.OldServiceName}`", Doc);
        Assert.Contains(MigrationPaths.DoneFileName, Doc);
        Assert.Contains(MigrationPaths.FailedFileName, Doc);
        Assert.Contains(ReleaseInfo.SetupFileName, Doc);
        Assert.Contains(TrayAutoStart.Argument, Doc);
        Assert.Contains(AppInfo.LatestReleaseApiUrl, Doc);
        foreach (var key in new[] { "`handshake`", "`tx`", "`rx`", "`aggiornato`", "`avviato`", "`viahttps`" })
            Assert.Contains(key, Doc);
        // collegamento via HTTPS: chiave del profilo, impostazione, indirizzo e sottoprotocollo del relay
        foreach (var name in new[] { "`Relay`", $"`{nameof(ClientSettings.SempreViaHttps)}`", $"`{VpnRelay.PathOnServer}`", $"`{VpnRelay.SubProtocol}`" })
            Assert.Contains(name, Doc);
    }
}
