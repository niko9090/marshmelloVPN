using MarshmelloVpn.Tunnel;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Le parti della plancia e dell'icona che non hanno bisogno della finestra.</summary>
public sealed class PlanciaUiTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 15, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Connesso", MarshmallowMood.Felice)]
    [InlineData("Non connesso", MarshmallowMood.Addormentato)]
    [InlineData("Connessione in corso…", MarshmallowMood.InAttesa)]
    [InlineData("Disconnessione in corso…", MarshmallowMood.InAttesa)]
    [InlineData("Server non raggiungibile", MarshmallowMood.Triste)]
    [InlineData("Non collegato: il server non risponde", MarshmallowMood.Triste)]
    [InlineData("Errore del servizio", MarshmallowMood.Triste)]
    [InlineData("Servizio non installato", MarshmallowMood.Triste)]
    public void Marshmallow_FeliceSeVaTutto_TristeSeCiSonoProblemi(string status, MarshmallowMood mood) =>
        Assert.Equal(mood, MarshmallowIcon.MoodFor(status));

    [Fact]
    public void OgniScrittaDiStato_HaUnaFaccia_ESiDisegnaATutteLeDimensioni()
    {
        foreach (MarshmallowMood mood in Enum.GetValues<MarshmallowMood>())
            foreach (var size in new[] { 16, 20, 24, 32, 48, 256 })
            {
                using var bmp = MarshmallowIcon.Render(size, mood);
                Assert.Equal(size, bmp.Width);
                // il marshmallow c'è: il centro non è trasparente, gli angoli sì
                Assert.Equal(255, bmp.GetPixel(size / 2, size / 2).A);
                Assert.Equal(0, bmp.GetPixel(0, 0).A);
            }
    }

    [Theory]
    [InlineData(MarshmallowMood.Felice, "verde")]
    [InlineData(MarshmallowMood.InAttesa, "giallo")]
    [InlineData(MarshmallowMood.Triste, "rosso")]
    [InlineData(MarshmallowMood.Addormentato, "grigio")]
    public void ColoreDelMarshmallow_DiceComeSta_AncheA16Pixel(MarshmallowMood mood, string color)
    {
        foreach (var size in new[] { 16, 32 })
        {
            using var bmp = MarshmallowIcon.Render(size, mood);
            var c = bmp.GetPixel(size / 5, size * 4 / 5); // corpo, in basso a sinistra: lontano dalla faccia
            switch (color)
            {
                case "verde": Assert.True(c.G > c.R + 40 && c.G > c.B + 30, $"{size}px: {c}"); break;
                case "giallo": Assert.True(c.R > c.B + 60 && c.G > c.B + 40 && Math.Abs(c.R - c.G) < 70, $"{size}px: {c}"); break;
                case "rosso": Assert.True(c.R > c.G + 50 && c.R > c.B + 50, $"{size}px: {c}"); break;
                case "grigio": Assert.True(Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B)) < 16, $"{size}px: {c}"); break;
            }
        }
    }

    [Fact]
    public void IconaDelProgramma_ResteIlMarshmallowRosa()
    {
        using var bmp = MarshmallowIcon.Render(32, MarshmallowMood.Felice, brand: true);
        var c = bmp.GetPixel(32 / 5, 32 * 4 / 5);
        Assert.True(c.R > c.G + 15 && c.R >= c.B, c.ToString());
    }

    [Fact]
    public void IconaDelProgramma_ContieneLeDimensioniDiWindows()
    {
        var path = Path.Combine(Path.GetTempPath(), "mvpn-icona-" + Guid.NewGuid().ToString("N") + ".ico");
        try
        {
            MarshmallowIcon.WriteIco(path, MarshmallowMood.Felice, 16, 32, 256);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0, 0, 1, 0, 3, 0 }, bytes[..6]); // intestazione ICO con 3 immagini
            Assert.Equal(16, bytes[6]);
            Assert.Equal(0, bytes[6 + 32]); // 256 si scrive 0
            using var icon = new Icon(path, 32, 32);
            Assert.Equal(32, icon.Width);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Collegata_IndirizzoContattoTrafficoEDurata()
    {
        var status = new VpnStatus(Now.AddSeconds(-12), TxBytes: 1_258_291, RxBytes: 3_565_158, UpdatedUtc: Now) { StartedUtc = Now.AddHours(-2).AddMinutes(-5) };
        var text = PlanciaText.Details("Connesso", "10.66.0.5", status, Now);
        Assert.Equal("Indirizzo VPN 10.66.0.5 · ultimo contatto col server 12 secondi fa" + Environment.NewLine
                     + "Ricevuti 3,4 MB · inviati 1,2 MB · accesa da 2 ore e 5 minuti", text);
    }

    [Fact]
    public void Collegata_SenzaNumeri_SoloLIndirizzo()
    {
        Assert.Equal("Indirizzo VPN 10.66.0.5", PlanciaText.Details("Connesso", "10.66.0.5", null, Now));
        Assert.Equal("Indirizzo VPN —", PlanciaText.Details("Connesso", "", null, Now));
    }

    [Theory]
    [InlineData("Non connesso", "premi «Connetti»")]
    [InlineData("Servizio non installato", "serve l'amministratore")]
    [InlineData("Errore del servizio", "riaccenderlo")]
    [InlineData("Non collegato: il server non risponde", "non ha mai risposto")]
    [InlineData("Connessione in corso…", "si sta collegando")]
    [InlineData("Disconnessione in corso…", "si sta spegnendo")]
    public void AltriStati_DiconoCosaFare(string status, string expected) =>
        Assert.Contains(expected, PlanciaText.Details(status, "10.66.0.5", null, Now));

    [Fact]
    public void ServerNonRaggiungibile_DiceDaQuanto()
    {
        var status = new VpnStatus(Now.AddMinutes(-7), 0, 0, Now);
        Assert.Contains("(ultimo contatto 7 minuti fa)", PlanciaText.Details("Server non raggiungibile", "10.66.0.5", status, Now));
    }

    [Fact]
    public void Aggiornamento_RigaConLaVersioneNuovaEQuellaAttuale() =>
        Assert.StartsWith("È disponibile marshmelloVPN 9.1.0 (questa è la ", PlanciaText.UpdateBanner(new Version(9, 1, 0)));

    [Theory]
    [InlineData("server.example.com:51820", "https://server.example.com:8443")]
    [InlineData("vpn.example.com", "https://vpn.example.com:8443")]
    [InlineData("203.0.113.10:51820", "")] // con un IP non si indovina il nome del certificato
    [InlineData("[2001:db8::1]:51820", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Accedi_ServerPropostoDalProfiloVpn(string? endpoint, string expected) =>
        Assert.Equal(expected, SignInForm.GuessServer(endpoint));

    [Fact]
    public void DesktopRemoto_ConnessioneDiWindowsVersoLIndirizzoVpn()
    {
        Assert.Equal("/v:10.66.0.3", RemoteDesktopLauncher.Arguments("10.66.0.3"));
        Assert.Throws<InvalidOperationException>(() => RemoteDesktopLauncher.Open("FISSO", ""));
    }

    [Fact]
    public void SegnaleApriPlancia_SenzaIconaAccesa_NonSiInvia_ConLIconaSi()
    {
        var name = @"Local\RdpManagerVPN.ProvaPlancia-" + Guid.NewGuid().ToString("N");
        Assert.False(PlanciaSignal.TrySignal(name));
        using var listening = PlanciaSignal.Create(name);
        Assert.True(PlanciaSignal.TrySignal(name));
        Assert.True(listening.WaitOne(1000));
    }
}

public sealed class AdapterAddressTests
{
    [Fact]
    public void SchedaCheNonEsiste_Null() => Assert.Null(AdapterAddress.Find("scheda-che-non-esiste-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public void SchedaVera_IlSuoIPv4()
    {
        var nic = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
            && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork));
        if (nic is null)
            return; // nessuna scheda accesa con IPv4 su questa macchina
        var ip = AdapterAddress.Find(nic.Name);
        Assert.NotNull(ip);
        Assert.True(System.Net.IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
    }
}
