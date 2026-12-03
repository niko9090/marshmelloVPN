using System.Drawing;
using System.Xml.Linq;

namespace MarshmelloVpn.Tests;

/// <summary>
/// L'icona di marshmelloVPN: file .ico a più dimensioni nel repository, dichiarato nel csproj e nell'installer;
/// l'exe non deve mostrare l'icona generica di Windows.
/// </summary>
public sealed class AppIconTests
{
    private static readonly string Root = FindRoot();
    private static readonly int[] ExpectedSizes = [16, 24, 32, 48, 64, 128, 256];

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "marshmelloVPN.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("marshmelloVPN.sln non trovato");
    }

    private static string IconPath => Path.Combine(Root, "src", "RdpManagerVpn", "app.ico");

    [Fact]
    public void IconFile_HasAllSizes()
    {
        using var fs = File.OpenRead(IconPath);
        using var r = new BinaryReader(fs);
        Assert.Equal(0, r.ReadInt16());
        Assert.Equal(1, r.ReadInt16()); // tipo: icona
        int count = r.ReadInt16();
        var sizes = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int w = r.ReadByte();
            fs.Seek(15, SeekOrigin.Current);
            sizes.Add(w == 0 ? 256 : w);
        }
        Assert.Equal(ExpectedSizes, sizes.OrderBy(s => s).ToArray());
    }

    [Fact]
    public void Csproj_DeclaresApplicationIcon_AndFileExists()
    {
        const string csproj = "src/RdpManagerVpn/RdpManagerVpn.csproj", expected = "app.ico";
        var path = Path.Combine(Root, csproj.Replace('/', Path.DirectorySeparatorChar));
        var icon = XDocument.Load(path).Descendants("ApplicationIcon").Single().Value;
        Assert.Equal(expected, icon);
        Assert.True(File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, icon))));
    }

    [Fact]
    public void Installer_UsesIcon_ForSetupAndShortcuts()
    {
        var lines = File.ReadAllLines(Path.Combine(Root, "installer", "RdpManagerVpn.iss"));
        Assert.Contains(lines, l => l.StartsWith("SetupIconFile=") && l.EndsWith("app.ico"));
        var shortcuts = lines.Where(l => l.StartsWith("Name: \"{auto")).ToList();
        Assert.NotEmpty(shortcuts);
        Assert.All(shortcuts, l => Assert.Contains("IconFilename: \"{app}\\{#AppExe}\"", l));
    }

    [Fact]
    public void BuiltExe_HasEmbeddedIcon_DifferentFromSystemOne()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "RdpManagerVpn.exe");
        Assert.True(File.Exists(exe), "RdpManagerVpn.exe non è accanto ai file di prova");
        using var icon = Icon.ExtractAssociatedIcon(exe)!;
        using var generic = SystemIcons.Application;
        using var mine = new Bitmap(icon.ToBitmap());
        using var sys = new Bitmap(generic.ToBitmap());
        Assert.False(SamePixels(mine, sys), "l'exe mostra l'icona generica di Windows");
    }

    private static bool SamePixels(Bitmap a, Bitmap b)
    {
        if (a.Size != b.Size)
            return false;
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                    return false;
        return true;
    }
}
