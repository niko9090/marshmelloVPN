using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Avvio dell'icona per tutti gli utenti (HKLM\...\Run dell'installer 2.0) e rapporto con la vecchia voce dell'utente.</summary>
public class TrayAutoStartTests
{
    private sealed class Store : IRunKeyStore
    {
        public readonly Dictionary<string, string> Values = [];
        public string? Get(string name) => Values.GetValueOrDefault(name);
        public void Set(string name, string command) => Values[name] = command;
        public void Remove(string name) => Values.Remove(name);
    }

    [Fact]
    public void Con_la_voce_per_tutti_gli_utenti_quella_vecchia_dell_utente_si_toglie()
    {
        var machine = new Store();
        machine.Set(AutoStartManager.ValueName, "\"C:\\Program Files\\RdpManager VPN\\RdpManagerVpn.exe\" --avvio-automatico");
        var user = new Store();
        user.Set(AutoStartManager.ValueName, "\"C:\\vecchio\\RdpManagerVpn.exe\"");

        TrayAutoStart.Apply(machine, new AutoStartManager(user, @"C:\Program Files\RdpManager VPN\RdpManagerVpn.exe"), enabled: true);

        Assert.Empty(user.Values);
        Assert.Single(machine.Values); // HKLM la gestisce l'installer: l'icona non la tocca
    }

    [Fact]
    public void Senza_la_voce_per_tutti_gli_utenti_vale_la_voce_dell_utente_come_prima()
    {
        var user = new Store();
        var manager = new AutoStartManager(user, @"D:\portatile\RdpManagerVpn.exe");

        TrayAutoStart.Apply(new Store(), manager, enabled: true);
        Assert.Equal("\"D:\\portatile\\RdpManagerVpn.exe\"", user.Get(AutoStartManager.ValueName));

        TrayAutoStart.Apply(new Store(), manager, enabled: false);
        Assert.Empty(user.Values);
    }

    [Fact]
    public void All_accesso_con_Avvia_con_Windows_no_l_icona_non_resta_aperta()
    {
        Assert.True(TrayAutoStart.ShouldSkipAtLogon(true, new ClientSettings { AvviaConWindows = false }));
        Assert.False(TrayAutoStart.ShouldSkipAtLogon(true, new ClientSettings { AvviaConWindows = true }));
        Assert.False(TrayAutoStart.ShouldSkipAtLogon(false, new ClientSettings { AvviaConWindows = false })); // aperta a mano: resta
        Assert.Equal("--avvio-automatico", TrayAutoStart.Argument);
    }
}
