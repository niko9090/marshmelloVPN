using MarshmelloVpn.Core;

namespace MarshmelloVpn.Tests;

/// <summary>
/// Il servizio si fermava (VPN spenta) quando l'icona o RdpManager leggevano stato.txt proprio mentre lo sostituiva:
/// Windows rifiuta la sostituzione di un file aperto con «Accesso negato». Ora si riprova e, se serve, si salta un giro.
/// </summary>
public sealed class StatusFileWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-stato-" + Guid.NewGuid().ToString("N"));
    private string StatusPath => Path.Combine(_dir, "stato.txt");

    public StatusFileWriterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public void Scrive_ESostituisce_IlFileDiStato()
    {
        Assert.True(StatusFileWriter.TryWrite(StatusPath, "handshake=1"));
        Assert.True(StatusFileWriter.TryWrite(StatusPath, "handshake=2"));
        Assert.Equal("handshake=2", File.ReadAllText(StatusPath));
    }

    [Theory]
    [InlineData(FileShare.Read)]                      // come File.ReadAllText (l'icona, RdpManager)
    [InlineData(FileShare.ReadWrite | FileShare.Delete)] // anche condividendo tutto Windows rifiuta la sostituzione
    public void LettoreConIlFileAperto_NonFaCadereIlServizio_SiSaltaUnGiro(FileShare share)
    {
        File.WriteAllText(StatusPath, "vecchio");
        using (new FileStream(StatusPath, FileMode.Open, FileAccess.Read, share))
        {
            var ex = Record.Exception(() => Assert.False(StatusFileWriter.TryWrite(StatusPath, "nuovo", attempts: 3, TimeSpan.FromMilliseconds(5))));
            Assert.Null(ex); // prima: UnauthorizedAccessException fuori dal ciclo, servizio fermo, VPN spenta
        }
        Assert.Equal("vecchio", File.ReadAllText(StatusPath));
        Assert.True(StatusFileWriter.TryWrite(StatusPath, "nuovo")); // il giro dopo va
        Assert.Equal("nuovo", File.ReadAllText(StatusPath));
    }

    [Fact]
    public void LetturaBreve_SiRiprova_ELaScritturaRiesce()
    {
        File.WriteAllText(StatusPath, "vecchio");
        var reader = new FileStream(StatusPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var retries = new List<int>();
        // Il primo tentativo trova il file aperto; prima del secondo il lettore lo chiude (come una lettura di pochi ms).
        Assert.True(StatusFileWriter.TryWrite(StatusPath, "nuovo", attempts: 3, waitBeforeRetry: failed => { retries.Add(failed); reader.Dispose(); }));
        Assert.Equal([1], retries);
        Assert.Equal("nuovo", File.ReadAllText(StatusPath));
    }

    [Fact]
    public void CartellaMancante_NonLancia()
    {
        Assert.False(StatusFileWriter.TryWrite(Path.Combine(_dir, "manca", "stato.txt"), "x"));
    }
}
