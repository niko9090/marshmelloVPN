using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Il servizio non si ferma per un errore imprevisto in un passo, e il suo registro non cresce senza fine.</summary>
public sealed class ServizioRobustoTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ErroreInUnPasso_IlServizioContinua_EAlPiuUnaRigaAlMinuto()
    {
        var now = T0;
        var log = new List<string>();
        var guard = new ServiceStepGuard(() => now, log.Add);
        int steps = 0;
        for (int i = 0; i < 90; i++)              // 3 minuti, un passo ogni 2 s
        {
            Assert.True(guard.Run(() => { steps++; throw new InvalidOperationException("guasto di prova"); }));
            now = now.AddSeconds(2);
        }
        Assert.Equal(90, steps);
        Assert.Equal(3, log.Count);
        Assert.All(log, l => Assert.Contains("guasto di prova", l));
        Assert.Contains("altri errori non scritti", log[1]);
    }

    [Fact]
    public void PassoNormale_DiceSeContinuare()
    {
        var log = new List<string>();
        var guard = new ServiceStepGuard(() => T0, log.Add);
        Assert.True(guard.Run(() => true));
        Assert.False(guard.Run(() => false));     // errore e riconnessione disattivata: il servizio si arrende come prima
        Assert.Empty(log);
    }

    [Fact]
    public void RegistroOltreIlLimite_DiventaPuntoUno_ESiRiparteDaUnFileNuovo()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mvpn-reg-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "servizio.log");
        try
        {
            ServiceLog.Append(path, "prima riga", maxBytes: 20);
            ServiceLog.Append(path, "seconda riga", maxBytes: 20);
            Assert.False(File.Exists(path + ".1"));   // 12 byte: sotto il limite
            ServiceLog.Append(path, "terza riga", maxBytes: 20);
            Assert.Equal("prima riga\r\nseconda riga\r\n", File.ReadAllText(path + ".1"));
            Assert.Equal("terza riga\r\n", File.ReadAllText(path));
            ServiceLog.Append(path, "quarta riga che supera il limite", maxBytes: 20);
            ServiceLog.Append(path, "quinta", maxBytes: 20);
            Assert.Equal("terza riga\r\nquarta riga che supera il limite\r\n", File.ReadAllText(path + ".1")); // il vecchio .1 si sovrascrive
            Assert.Equal("quinta\r\n", File.ReadAllText(path));
            Assert.Equal(5L * 1024 * 1024, ServiceLog.MaxBytes);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}
