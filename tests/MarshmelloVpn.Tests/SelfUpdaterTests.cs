using System.Net;
using System.Security.Cryptography;
using MarshmelloVpn.Core;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Aggiornamento da solo dell'icona: scelta dell'allegato, verifica SHA256, confronto delle versioni, avvio silenzioso.</summary>
public sealed class SelfUpdaterTests : IDisposable
{
    private const string Base = "https://github.com/niko9090/marshmelloVPN/releases/download/v2.0.1/";
    private static readonly byte[] InstallerBytes = "installer finto di prova"u8.ToArray();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-agg-" + Guid.NewGuid().ToString("N"));

    private sealed class FakeLauncher : IInstallerLauncher
    {
        public List<(string Path, string Args)> Launched { get; } = [];
        public bool Accept { get; set; } = true;

        public bool Launch(string path, string arguments)
        {
            Launched.Add((path, arguments));
            return Accept;
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static ReleaseInfo Release(params string[] assets) => new("v2.0.1", new Version(2, 0, 1), "https://github.com/niko9090/marshmelloVPN/releases/tag/v2.0.1", "marshmelloVPN 2.0.1")
    {
        Assets = assets.Select(a => new ReleaseAsset(a, Base + a, a.EndsWith(".exe") ? InstallerBytes.Length : 100)).ToList(),
    };

    private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static HttpClient Server(string sums) => new(new FakeHandler(req =>
    {
        var name = req.RequestUri!.Segments[^1];
        return name switch
        {
            "SHA256SUMS.txt" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) },
            "RdpManagerVPN-Setup.exe" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(InstallerBytes) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }));

    [Fact]
    public void Si_sceglie_solo_l_installer_generico_RdpManagerVPN_Setup_exe()
    {
        var r = Release("RdpManager-Setup-1.20.1.exe", "RdpManagerVPN-Setup-Ufficio.exe", "rdpmanagervpn-setup.EXE", "SHA256SUMS.txt");
        Assert.Equal("rdpmanagervpn-setup.EXE", r.SetupAsset!.Name);
        Assert.Equal("SHA256SUMS.txt", r.ChecksumsAsset!.Name);
        Assert.Null(Release("RdpManager-Setup-1.20.1.exe", "RdpManagerVPN-Setup-Ufficio.exe").SetupAsset);
        Assert.Equal("RdpManagerVPN-Setup.exe", ReleaseInfo.SetupFileName);
    }

    [Fact]
    public async Task Con_l_hash_giusto_scarica_e_avvia_l_installer_elevato_e_silenzioso()
    {
        var launcher = new FakeLauncher();
        using var http = Server($"{Hex(InstallerBytes)}  RdpManagerVPN-Setup.exe\n");
        var updater = new SelfUpdater(http, new Version(2, 0, 0), _dir, launcher);

        var result = await updater.DownloadAndInstallAsync(Release("RdpManagerVPN-Setup.exe", "SHA256SUMS.txt"));

        Assert.Equal(SelfUpdateStatus.Started, result.Status);
        var (path, args) = Assert.Single(launcher.Launched);
        Assert.Equal(Path.Combine(_dir, "RdpManagerVPN-Setup.exe"), path);
        Assert.Equal("/SILENT /SUPPRESSMSGBOXES /NORESTART", args);
        Assert.Equal(InstallerBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Con_un_SHA256_sbagliato_il_file_si_cancella_e_non_si_avvia()
    {
        var launcher = new FakeLauncher();
        using var http = Server($"{new string('a', 64)}  RdpManagerVPN-Setup.exe\n");
        var updater = new SelfUpdater(http, new Version(2, 0, 0), _dir, launcher);

        var result = await updater.DownloadAndInstallAsync(Release("RdpManagerVPN-Setup.exe", "SHA256SUMS.txt"));

        Assert.Equal(SelfUpdateStatus.Failed, result.Status);
        Assert.Contains("SHA256", result.Message);
        Assert.Empty(launcher.Launched);
        Assert.False(File.Exists(Path.Combine(_dir, "RdpManagerVPN-Setup.exe")));
    }

    [Fact]
    public async Task Senza_SHA256SUMS_o_senza_la_riga_dell_installer_non_si_scarica_niente()
    {
        var launcher = new FakeLauncher();
        using var http = Server($"{Hex(InstallerBytes)}  altro-file.exe\n");
        var updater = new SelfUpdater(http, new Version(2, 0, 0), _dir, launcher);

        var noSums = await updater.DownloadAndInstallAsync(Release("RdpManagerVPN-Setup.exe"));
        var noLine = await updater.DownloadAndInstallAsync(Release("RdpManagerVPN-Setup.exe", "SHA256SUMS.txt"));
        var noSetup = await updater.DownloadAndInstallAsync(Release("RdpManagerVPN-Setup-Ufficio.exe", "SHA256SUMS.txt"));

        Assert.All([noSums, noLine, noSetup], r => Assert.Equal(SelfUpdateStatus.Failed, r.Status));
        Assert.Empty(launcher.Launched);
        Assert.False(File.Exists(Path.Combine(_dir, "RdpManagerVPN-Setup.exe")));
    }

    [Fact]
    public async Task UAC_rifiutato_si_dice_senza_errori()
    {
        var launcher = new FakeLauncher { Accept = false };
        using var http = Server($"{Hex(InstallerBytes)}  RdpManagerVPN-Setup.exe\n");

        var result = await new SelfUpdater(http, new Version(2, 0, 0), _dir, launcher).DownloadAndInstallAsync(Release("RdpManagerVPN-Setup.exe", "SHA256SUMS.txt"));

        Assert.Equal(SelfUpdateStatus.Declined, result.Status);
        Assert.Contains("amministratore", result.Message);
    }

    [Theory]
    [InlineData("v2.0.1", "2.0.0", UpdateCheckStatus.NewerAvailable)]
    [InlineData("v2.1.0", "2.0.9", UpdateCheckStatus.NewerAvailable)]
    [InlineData("v2.0.10", "2.0.9", UpdateCheckStatus.NewerAvailable)]
    [InlineData("v2.0.0", "1.8.2", UpdateCheckStatus.NewerAvailable)] // dal client dentro RdpManager alla 2.0
    [InlineData("v2.0.0", "2.0.0", UpdateCheckStatus.UpToDate)]
    [InlineData("v1.9.0", "2.0.0", UpdateCheckStatus.UpToDate)]
    public async Task Il_confronto_delle_versioni_e_numerico(string tag, string current, UpdateCheckStatus expected)
    {
        var json = $$"""{"tag_name":"{{tag}}","html_url":"https://github.com/niko9090/marshmelloVPN/releases/tag/{{tag}}","assets":[]}""";
        using var http = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));

        var result = await new SelfUpdater(http, Version.Parse(current), _dir, new FakeLauncher()).CheckAsync();

        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public void Si_controlla_all_avvio_e_poi_ogni_12_ore()
    {
        var now = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        Assert.True(SelfUpdater.IsDue(null, now));
        Assert.False(SelfUpdater.IsDue(now.AddHours(-11.9), now));
        Assert.True(SelfUpdater.IsDue(now.AddHours(-12), now));
        Assert.Equal(TimeSpan.FromHours(12), SelfUpdater.Interval);
        Assert.Equal("https://api.github.com/repos/niko9090/marshmelloVPN/releases/latest", AppInfo.LatestReleaseApiUrl);
    }
}
