using System.Net;
using MarshmelloVpn.Core;

namespace MarshmelloVpn.Tests;

/// <summary>Account della plancia: il suo, altrimenti quello di RdpManager (solo letto), e il nuovo accesso se il token scade.</summary>
public sealed class VpnAccountTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-account-" + Guid.NewGuid().ToString("N"));
    private string OwnPath => Path.Combine(_dir, "RdpManagerVPN", VpnAccount.OwnFileName);
    private string RdpPath => VpnAccount.RdpManagerStatePath(Path.Combine(_dir, "Roaming"));

    public VpnAccountTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static SyncState State(string user, string? token = "token-salvato") => new()
    {
        ServerUrl = "https://sync.example.com:8443",
        Username = user,
        ProtectedPassword = PasswordProtector.Protect("password-di-" + user),
        ProtectedToken = token is null ? null : PasswordProtector.Protect(token),
    };

    [Fact]
    public void RdpManager_SalvaLAccountAccantoAlleConnessioni()
    {
        Assert.Equal(Path.Combine(@"C:\Users\x\AppData\Roaming", "RdpManager", "connections.json.sync"),
            VpnAccount.RdpManagerStatePath(@"C:\Users\x\AppData\Roaming"));
    }

    [Fact]
    public void SenzaNessunAccount_None()
    {
        var a = VpnAccount.Resolve(OwnPath, RdpPath);
        Assert.Equal(VpnAccountSource.None, a.Source);
        Assert.False(a.SignedIn);
        Assert.Contains("serve l'accesso", a.Description);
    }

    [Fact]
    public void SoloRdpManager_SiUsaIlSuo()
    {
        State("niko").Save(RdpPath);
        var a = VpnAccount.Resolve(OwnPath, RdpPath);
        Assert.Equal((VpnAccountSource.RdpManager, "niko"), (a.Source, a.Username));
        Assert.Equal("Account: niko (quello di RdpManager)", a.Description);
    }

    [Fact]
    public void IlSuo_VinceSuQuelloDiRdpManager()
    {
        State("niko").Save(RdpPath);
        State("pc-ufficio").Save(OwnPath);
        var a = VpnAccount.Resolve(OwnPath, RdpPath);
        Assert.Equal((VpnAccountSource.Own, "pc-ufficio"), (a.Source, a.Username));
    }

    [Fact]
    public void FileDiRdpManagerConAltriCampi_SiLeggeLostesso()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RdpPath)!);
        File.WriteAllText(RdpPath, $$"""
            { "ServerUrl": "https://sync.example.com", "Username": "niko", "ProtectedPassword": "{{PasswordProtector.Protect("x")}}",
              "Etag": "\"abc\"", "LastSyncUtc": "2026-12-04T10:00:00Z", "Base": { "a": "b" } }
            """);
        Assert.Equal(VpnAccountSource.RdpManager, VpnAccount.Resolve(OwnPath, RdpPath).Source);
    }

    [Fact]
    public async Task TokenSalvato_SiUsaSenzaRifareLAccesso()
    {
        int logins = 0;
        var s = new VpnAccountSession(new VpnAccount(VpnAccountSource.RdpManager, State("niko")), OwnPath, (_, _, _) => { logins++; return Task.FromResult("nuovo"); });
        Assert.Equal("token-salvato", await s.CallAsync((t, _) => Task.FromResult(t)));
        Assert.Equal(0, logins);
    }

    [Fact]
    public async Task TokenScaduto_SiRifaLAccessoUnaVolta_ESiRiprova_SenzaScrivereIlFileDiRdpManager()
    {
        State("niko").Save(RdpPath);
        var before = File.ReadAllText(RdpPath);
        var account = VpnAccount.Resolve(OwnPath, RdpPath);
        string? usedPassword = null;
        var s = new VpnAccountSession(account, OwnPath, (_, pw, _) => { usedPassword = pw; return Task.FromResult("nuovo"); });
        var seen = new List<string>();

        var result = await s.CallAsync((t, _) =>
        {
            seen.Add(t);
            return t == "token-salvato"
                ? throw new SyncServerException(HttpStatusCode.Unauthorized, "unauthorized", "scaduto")
                : Task.FromResult("ok");
        });

        Assert.Equal("ok", result);
        Assert.Equal(["token-salvato", "nuovo"], seen);
        Assert.Equal("password-di-niko", usedPassword);
        Assert.Equal(before, File.ReadAllText(RdpPath)); // il file di RdpManager non si tocca
        Assert.False(File.Exists(OwnPath));
    }

    [Fact]
    public async Task AccountProprio_IlTokenNuovoSiSalva()
    {
        State("pc-ufficio", token: null).Save(OwnPath);
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath, (_, _, _) => Task.FromResult("nuovo"));
        Assert.Equal("nuovo", await s.CallAsync((t, _) => Task.FromResult(t)));
        Assert.True(PasswordProtector.TryUnprotect(SyncState.Load(OwnPath).ProtectedToken, out var saved));
        Assert.Equal("nuovo", saved);
    }

    [Fact]
    public async Task RifiutatoAncheDopoIlNuovoAccesso_LErroreArriva()
    {
        var s = new VpnAccountSession(new VpnAccount(VpnAccountSource.RdpManager, State("niko")), OwnPath, (_, _, _) => Task.FromResult("nuovo"));
        var ex = await Assert.ThrowsAsync<SyncServerException>(() =>
            s.CallAsync<string>((_, _) => throw new SyncServerException(HttpStatusCode.Unauthorized, "unauthorized", "no")));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
    }

    [Fact]
    public async Task SenzaAccount_ErroreChiaro()
    {
        var s = new VpnAccountSession(VpnAccount.Resolve(OwnPath, RdpPath), OwnPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.CallAsync((t, _) => Task.FromResult(t)));
    }
}

public sealed class PlanciaModelTests
{
    private static VpnDashboardRow Row(string name, string ip, bool on, string? owner = "niko") =>
        new(name, ip, on, on ? "In linea" : "Non in linea", "", name, VpnDashboardModel.NameKey(name), owner);

    [Fact]
    public void QuestoPC_PerPrimo_PoiQuelliInLinea_PoiPerNome()
    {
        var rows = new[] { Row("Zeta", "10.66.0.9", true), Row("Alfa", "10.66.0.4", false), Row("Io", "10.66.0.5", true), Row("Beta", "10.66.0.6", true) };
        Assert.Equal(["Io", "Beta", "Zeta", "Alfa"], PlanciaModel.Ordered(rows, "10.66.0.5").Select(r => r.Name));
    }

    [Fact]
    public void NomeDiQuestoPC_DaiPcDellAccount_PerIndirizzo_AltrimentiIlNomeDelComputer()
    {
        // i PC dell'account (GET v1/vpn/devices): l'indirizzo arriva senza «/32», quello del profilo può averlo
        var mine = new[] { new VpnAccountDevice("PORTATILE", "10.66.0.5", "chiave-1"), new VpnAccountDevice("FISSO", "10.66.0.3", "chiave-2") };
        Assert.Equal("PORTATILE", PlanciaModel.DeviceName(mine, "10.66.0.5", "qualcosa"));
        Assert.Equal("PORTATILE", PlanciaModel.DeviceName(mine, "10.66.0.5/32", "qualcosa"));
        Assert.Equal("PC-NUOVO", PlanciaModel.DeviceName(mine, "10.66.0.99", "PC-NUOVO"));
        Assert.Equal("PC-NUOVO", PlanciaModel.DeviceName(mine, "", "PC-NUOVO")); // indirizzo sconosciuto: il nome del computer
        Assert.Equal("PC-con-acc-nti", PlanciaModel.DeviceName(Array.Empty<VpnAccountDevice>(), "", "PC con accénti").Replace(' ', '-'));
    }

    [Fact]
    public void InvioFile_SoloAgliAltriPC_DelloStessoAccount()
    {
        Assert.Null(PlanciaModel.SendBlockReason(Row("FISSO", "10.66.0.3", true), "10.66.0.5", "niko"));
        Assert.Null(PlanciaModel.SendBlockReason(Row("FISSO", "10.66.0.3", true, owner: "NIKO"), "10.66.0.5", "niko"));
        Assert.Null(PlanciaModel.SendBlockReason(Row("VECCHIO", "10.66.0.7", true, owner: null), "10.66.0.5", "niko"));
        Assert.Contains("È questo PC", PlanciaModel.SendBlockReason(Row("IO", "10.66.0.5", true), "10.66.0.5", "niko"));
        Assert.Contains("dell'account «pc-magazzino»", PlanciaModel.SendBlockReason(Row("MAG", "10.66.0.8", true, owner: "pc-magazzino"), "10.66.0.5", "niko"));
    }

    [Theory]
    [InlineData(2, "adesso")]
    [InlineData(45, "45 secondi fa")]
    [InlineData(60, "1 minuto fa")]
    [InlineData(180, "3 minuti fa")]
    [InlineData(3600, "1 ora fa")]
    [InlineData(7300, "2 ore fa")]
    [InlineData(86400 * 3, "3 giorni fa")]
    public void TempoTrascorso_InParole(int seconds, string expected) =>
        Assert.Equal(expected, PlanciaModel.Ago(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(40, "40 secondi")]
    [InlineData(720, "12 minuti")]
    [InlineData(3600 * 3, "3 ore")]
    [InlineData(3600 * 3 + 300, "3 ore e 5 minuti")]
    [InlineData(86400 * 2 + 3600 * 4, "2 giorni e 4 ore")]
    public void Durata_InParole(int seconds, string expected) =>
        Assert.Equal(expected, PlanciaModel.Duration(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Verifica_TestiChiari()
    {
        Assert.Equal("Raggiungibile: il desktop remoto risponde (12 ms).", PlanciaModel.ProbeText(new(true, 11, true, 12)));
        Assert.StartsWith("Risponde (8 ms), ma il desktop remoto", PlanciaModel.ProbeText(new(true, 8, false, null)));
        Assert.StartsWith("Non raggiungibile adesso", PlanciaModel.ProbeText(new(false, null, false, null)));
        Assert.Contains("meno di 1 ms", PlanciaModel.ProbeText(new(true, 0, true, 0)));
    }

    [Fact]
    public async Task Verifica_PortaChiusa_ENonRaggiungibile_SenzaEccezioni()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int open = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.NotNull(await PeerProbe.ConnectAsync("127.0.0.1", open));
        listener.Stop();
        Assert.Null(await PeerProbe.ConnectAsync("127.0.0.1", open)); // chiusa: rifiutata subito
        Assert.Null(await PeerProbe.ConnectAsync("nome non valido", 3389));
    }
}
