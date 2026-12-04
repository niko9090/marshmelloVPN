using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Prova con un installer di Inno Setup vero (compilato al momento, installa un file in una cartella di prova): serve ISCC.</summary>
public sealed class InnoSetupFactAttribute : FactAttribute
{
    public InnoSetupFactAttribute()
    {
        if (DummyInnoInstaller.FindIscc() is null)
            Skip = "Prova con un installer di Inno Setup vero: serve Inno Setup 6 (ISCC.exe).";
    }
}

/// <summary>
/// Come <see cref="InnoSetupFactAttribute"/>, ma solo senza diritti di amministratore, come sui PC dove l'installer si
/// bloccava. Da amministratore (le macchine di GitHub) Inno Setup crea una cartella temporanea «protetta», con permessi
/// propri, e il blocco simulato con i permessi della cartella non la raggiunge: la prova non direbbe nulla.
/// </summary>
public sealed class InnoSetupNotElevatedFactAttribute : FactAttribute
{
    public InnoSetupNotElevatedFactAttribute()
    {
        if (DummyInnoInstaller.FindIscc() is null)
            Skip = "Prova con un installer di Inno Setup vero: serve Inno Setup 6 (ISCC.exe).";
        else if (DummyInnoInstaller.IsElevated)
            Skip = "Da amministratore Inno Setup protegge la sua cartella temporanea: il blocco si prova solo da utente normale.";
    }
}

/// <summary>Un installer minimo di Inno Setup: nessun registro, nessun disinstallatore, copia solo un file di testo dove dice /DIR.</summary>
public sealed class DummyInnoInstaller : IDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "mvpn-inno-" + Guid.NewGuid().ToString("N"));
    public string SetupPath => Path.Combine(Folder, "setup", "ProvaTemp-Setup.exe");
    public const string PayloadName = "prova.txt";

    /// <summary>Vero se le prove girano da amministratore con i diritti attivi (sulle macchine di GitHub sempre).</summary>
    public static bool IsElevated
    {
        get
        {
            using var me = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>
    /// Il registro dell'installer dice dove ha messo la sua cartella temporanea: «Created temporary directory: …», oppure
    /// «Created protected temporary directory: …» quando gira da amministratore.
    /// </summary>
    public static void AssertTempDirectoryUnder(string logText, string expectedPrefix)
        => Assert.Matches(@"Created (protected )?temporary directory: " + System.Text.RegularExpressions.Regex.Escape(expectedPrefix), logText);

    public static string? FindIscc()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            var path = Path.Combine(root, "Inno Setup 6", "ISCC.exe");
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    public DummyInnoInstaller()
    {
        if (FindIscc() is not { } iscc)
            return;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, PayloadName), "prova della cartella temporanea");
        var script = Path.Combine(Folder, "prova.iss");
        File.WriteAllText(script, $"""
            [Setup]
            AppId=MarshmelloVpnProvaCartellaTemporanea
            AppName=MarshmelloVpnProvaTemp
            AppVersion=1.0
            PrivilegesRequired=lowest
            DefaultDirName={Path.Combine(Folder, "predefinita")}
            DisableDirPage=yes
            DisableProgramGroupPage=yes
            Uninstallable=no
            OutputDir=setup
            OutputBaseFilename=ProvaTemp-Setup
            [Files]
            Source: "{PayloadName}"; DestDir: "{"{app}"}"
            """);
        var psi = new ProcessStartInfo(iscc) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("/Q");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 || !File.Exists(SetupPath))
            throw new InvalidOperationException($"ISCC non ha compilato l'installer di prova ({p.ExitCode}): {output.Result} {errors}");
    }

    /// <summary>Una cartella dove i file creati dentro non si possono eseguire, come %TEMP% sui PC con l'antivirus che la blocca.</summary>
    public string CreateNoExecuteFolder()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Folder, "temp-bloccata-" + Guid.NewGuid().ToString("N")[..6]));
        var acl = dir.GetAccessControl();
        using var me = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.ExecuteFile,
            InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Deny));
        dir.SetAccessControl(acl);
        return dir.FullName;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Su alcuni PC l'installer si fermava nella cartella temporanea con «Errore 5: Accesso negato» (antivirus che vieta di eseguire
/// da %TEMP%). L'aggiornamento automatico ora avvia l'installer con una cartella temporanea accanto al file scaricato.
/// </summary>
public sealed class ElevatedInstallerTests : IClassFixture<DummyInnoInstaller>, IDisposable
{
    private readonly DummyInnoInstaller _inno;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-insttmp-" + Guid.NewGuid().ToString("N"));

    public ElevatedInstallerTests(DummyInnoInstaller inno)
    {
        _inno = inno;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string CopySetup(string folder)
    {
        var setup = Path.Combine(_dir, folder, "ProvaTemp-Setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
        File.Copy(_inno.SetupPath, setup);
        return setup;
    }

    [Theory]
    [InlineData(@"2026-12-04 10:12:01.120   Created temporary directory: C:\Users\x\AppData\Local\{0}\tmp-installer-a1b2c3d4e5f6\is-ABCDEFGHIJ.tmp")] // utente normale
    [InlineData(@"2026-12-04 11:13:52.706   Created protected temporary directory: C:\Users\x\AppData\Local\{0}\tmp-installer-a1b2c3d4e5f6\is-6JJJOL7D6I.tmp")] // amministratore (GitHub)
    public void RegistroInno_CartellaTemporanea_SiRiconosceDaUtenteEDaAmministratore(string lineFormat)
    {
        var folder = @"C:\Users\x\AppData\Local\App (prova)\tmp-installer-";
        DummyInnoInstaller.AssertTempDirectoryUnder(string.Format(lineFormat, "App (prova)"), folder);
        Assert.ThrowsAny<Exception>(() => DummyInnoInstaller.AssertTempDirectoryUnder(string.Format(lineFormat, "Altra"), folder));
    }

    [InnoSetupNotElevatedFact]
    public void InnoVero_ConTempBloccata_SiFermaComeSuiPcDelProblema()
    {
        var blocked = _inno.CreateNoExecuteFolder();
        var log = Path.Combine(_dir, "bloccata.log");
        var psi = new ProcessStartInfo(_inno.SetupPath, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{Path.Combine(_dir, "a")}\" /LOG=\"{log}\"")
        {
            UseShellExecute = false,
        };
        psi.Environment["TMP"] = blocked;
        psi.Environment["TEMP"] = blocked;
        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(60_000));
        Assert.Equal(1, p.ExitCode);        // Inno Setup: non è riuscito a partire
        Assert.False(File.Exists(log));
    }

    [InnoSetupFact]
    public void InnoVero_AvviatoDallAggiornamento_UsaLaCartellaAccantoAlFile()
    {
        var setup = CopySetup("aggiornamenti");
        var stale = Directory.CreateDirectory(Path.Combine(_dir, "aggiornamenti", ElevatedInstaller.FolderPrefix + "vecchia")).FullName;
        var log = Path.Combine(_dir, "setup.log");

        using (var p = ElevatedInstaller.Start(setup, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{Path.Combine(_dir, "inst")}\" /LOG=\"{log}\""))
        {
            Assert.True(p.WaitForExit(120_000));
            Assert.Equal(0, p.ExitCode);
        }

        Assert.True(File.Exists(Path.Combine(_dir, "inst", DummyInnoInstaller.PayloadName)));
        DummyInnoInstaller.AssertTempDirectoryUnder(File.ReadAllText(log), Path.Combine(_dir, "aggiornamenti", ElevatedInstaller.FolderPrefix));
        Assert.False(Directory.Exists(stale)); // le cartelle rimaste dagli aggiornamenti precedenti si tolgono
    }

    [InnoSetupFact]
    public void ModalitaElevata_AvviaLInstaller_ESubitoRisponde()
    {
        var setup = CopySetup("elevata");
        Assert.Equal(0, ElevatedInstaller.Run([ElevatedInstaller.Argument, setup, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"]));
        // L'installer continua da solo (la modalità non lo aspetta: l'installer chiude i processi di marshmelloVPN).
        var installed = Path.Combine(_inno.Folder, "predefinita", DummyInnoInstaller.PayloadName);
        var until = DateTime.UtcNow.AddMinutes(2);
        while (!File.Exists(installed) && DateTime.UtcNow < until)
            Thread.Sleep(200);
        Assert.True(File.Exists(installed));
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string cmdLine, out int numArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static string[] SplitLikeWindows(string arguments)
    {
        var argv = CommandLineToArgvW("RdpManagerVpn.exe " + arguments, out var n);
        try
        {
            return Enumerable.Range(1, n - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!).ToArray();
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\Mario Rossi\AppData\Local\RdpManagerVPN\aggiornamenti\RdpManagerVPN-Setup.exe", SelfUpdater.SilentArguments)]
    [InlineData(@"D:\a\Setup.exe", "")]
    public void ModalitaElevata_ArgomentiArrivanoUgualiDopoLUac(string setup, string arguments)
    {
        var args = SplitLikeWindows(ElevatedInstaller.BuildArguments(setup, arguments));
        Assert.True(ElevatedInstaller.TryParse(args, out var parsedSetup, out var parsedArgs));
        Assert.Equal(setup, parsedSetup);
        Assert.Equal(arguments, parsedArgs);
    }

    [Theory]
    [InlineData("relativo\\Setup.exe", "/SILENT")]
    [InlineData(@"C:\a\Setup.msi", "/SILENT")]
    [InlineData(@"C:\a\Setup.exe", "/LOG=\"C:\\x.log\"")]
    [InlineData(@"C:\a\Setup.exe", "/DIR=C:\\x\\")]
    public void ModalitaElevata_PercorsiOArgomentiStrani_SiRifiutano(string setup, string arguments)
    {
        Assert.Throws<ArgumentException>(() => ElevatedInstaller.BuildArguments(setup, arguments));
        Assert.Equal(ElevatedInstaller.InvalidArguments, ElevatedInstaller.Run([ElevatedInstaller.Argument, setup, arguments]));
    }

    [Fact]
    public void ModalitaElevata_InstallerMancante_ETroppiArgomenti()
    {
        var missing = Path.Combine(_dir, "manca", "Setup.exe");
        Assert.Equal(ElevatedInstaller.InstallerNotFound, ElevatedInstaller.Run([ElevatedInstaller.Argument, missing, "/SILENT"]));
        Assert.False(ElevatedInstaller.TryParse([ElevatedInstaller.Argument, missing, "/SILENT", "x"], out _, out _));
    }

    [Fact]
    public void Aggiornamento_SiAvviaConUac_IlProgrammaStesso_NonLInstaller()
    {
        var psi = ElevatedInstaller.ElevatedStartInfo(@"C:\Program Files\RdpManager VPN\RdpManagerVpn.exe", @"C:\d\aggiornamenti\RdpManagerVPN-Setup.exe", SelfUpdater.SilentArguments);
        Assert.Equal(@"C:\Program Files\RdpManager VPN\RdpManagerVpn.exe", psi.FileName);
        Assert.True(psi.UseShellExecute);
        Assert.Equal("runas", psi.Verb);
        Assert.StartsWith(ElevatedInstaller.Argument + " ", psi.Arguments);
    }
}
