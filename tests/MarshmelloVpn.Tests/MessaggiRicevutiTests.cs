using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Text;
using MarshmelloVpn.Core;
using RdpManagerVpn;

namespace MarshmelloVpn.Tests;

/// <summary>Testi ricevuti: finestra tipo chat che non prende la tastiera, e storico che si ritrova (2.5.0).</summary>
public class MessaggiRicevutiTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mvpn-messaggi-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 12, 21, 40, 0, DateTimeKind.Local));

    public MessaggiRicevutiTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string FilePath => Path.Combine(_dir, "dati", "messaggi.dat");

    /// <summary>Cifratura finta (byte al contrario): le prove dello storico non dipendono dal profilo di chi le lancia.</summary>
    private ReceivedMessages Store() => new(FilePath, b => b.Reverse().ToArray(), b => b.Reverse().ToArray());

    // ── lo storico ──

    [Fact]
    public void Storico_SiRitrovaDopoAverChiusoTutto()
    {
        Store().Add(new ReceivedMessage(Now.AddMinutes(-5), "S25 di nik", "prima riga\nseconda riga con àèìòù"), Now);
        var shown = Store().Add(new ReceivedMessage(Now, "Casa", "secondo"), Now);
        Assert.Equal(2, shown.Count);

        var again = Store().Load(Now); // come dopo aver chiuso la finestra, o riavviato l'icona
        Assert.Equal(["S25 di nik", "Casa"], again.Select(m => m.From));
        Assert.Equal("prima riga\nseconda riga con àèìòù", again[0].Text);
        Assert.Equal(Now, again[1].When);
    }

    [Fact]
    public void Storico_SulDiscoNonEInChiaro()
    {
        var store = new ReceivedMessages(FilePath); // DPAPI vero, dell'utente che lancia le prove
        store.Add(new ReceivedMessage(Now, "Casa", "parola-segreta-123"), Now);

        var raw = File.ReadAllBytes(FilePath);
        Assert.DoesNotContain("parola-segreta-123", Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain("parola-segreta-123", Encoding.Unicode.GetString(raw));
        Assert.Equal("parola-segreta-123", Assert.Single(new ReceivedMessages(FilePath).Load(Now)).Text);
    }

    [Fact]
    public void Storico_TieneGliUltimi50_ENonOltre30Giorni()
    {
        var store = Store();
        store.Add(new ReceivedMessage(Now.AddDays(-31), "Vecchio", "scaduto"), Now.AddDays(-31));
        for (int i = 1; i <= 55; i++)
            store.Add(new ReceivedMessage(Now.AddMinutes(-60 + i), "Casa", "n. " + i), Now);

        var kept = store.Load(Now);
        Assert.Equal(ReceivedMessages.Max, kept.Count);
        Assert.Equal("n. 6", kept[0].Text);
        Assert.Equal("n. 55", kept[^1].Text);
        Assert.DoesNotContain(kept, m => m.From == "Vecchio");
    }

    [Fact]
    public void Storico_FileRovinatoOAssente_NessunErrore()
    {
        Assert.Empty(Store().Load(Now));
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "non è un elenco di messaggi");
        Assert.Empty(Store().Load(Now));
        Assert.Empty(new ReceivedMessages(FilePath).Load(Now)); // nemmeno con la cifratura vera

        Assert.Single(Store().Add(new ReceivedMessage(Now, "Casa", "riparte"), Now)); // e si ricomincia da capo
    }

    [Fact]
    public void Storico_Svuota()
    {
        var store = Store();
        store.Add(new ReceivedMessage(Now, "Casa", "uno"), Now);
        store.Clear();
        store.Clear(); // due volte: nessun errore
        Assert.Empty(store.Load(Now));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Chat_ChiEQuando_LUltimoInFondo()
    {
        var text = ReceivedMessages.Transcript(
        [
            new ReceivedMessage(Now.AddDays(-1).AddHours(-12), "S25 di nik", "ieri mattina"),
            new ReceivedMessage(Now.AddMinutes(-5), "Casa", "adesso \n"),
        ], Now);
        Assert.Equal("S25 di nik · 11/12 09:40\nieri mattina\n\nCasa · 21:35\nadesso", text);
    }

    // ── la finestra ──

    /// <summary>Le finestre si creano su un thread STA, come nel programma.</summary>
    private static void OnSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null)
            throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void Finestra_NonPrendeLaTastiera_EInvioOEscNonLaChiudono() => OnSta(() =>
    {
        using var form = new MessagesForm(Store());
        Assert.Null(form.AcceptButton); // un Invio battuto mentre compare non deve farla sparire
        Assert.Null(form.CancelButton); // né un Esc
        Assert.False(form.TopMost);     // sta sopra con lo stile della finestra: TopMost la attiverebbe
        Assert.False(form.ShowInTaskbar);
        Assert.Equal(FormStartPosition.Manual, form.StartPosition); // in basso a destra, non al centro
        var without = typeof(MessagesForm).GetProperty("ShowWithoutActivation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)without.GetValue(form)!);
    });

    [Fact]
    public void Finestra_MostraLaChat_EDaVuotaLoDice() => OnSta(() =>
    {
        using var form = new MessagesForm(Store());
        form.Fill([]);
        Assert.Equal(ReceivedMessages.EmptyText, form.ShownText);

        form.Fill([new ReceivedMessage(Now.AddMinutes(-2), "Casa", "riga uno\nriga due"), new ReceivedMessage(Now, "S25 di nik", "ultimo")]);
        Assert.Contains("Casa · ", form.ShownText);
        Assert.Contains("riga uno\r\nriga due", form.ShownText);
        Assert.EndsWith("ultimo", form.ShownText);
    });

    [Fact]
    public void Finestra_SiDisegna() => OnSta(() =>
    {
        using var form = new MessagesForm(Store());
        form.Fill(
        [
            new ReceivedMessage(DateTimeOffset.Now.AddMinutes(-12), "S25 di nik", "Codice del cancello: 4821"),
            new ReceivedMessage(DateTimeOffset.Now.AddMinutes(-3), "Aiutante", "https://esempio.it/una/pagina/da/aprire\nsul PC fisso"),
            new ReceivedMessage(DateTimeOffset.Now, "S25 di nik", "Ultimo messaggio: resta qui finché non chiudi."),
        ]);
        // per guardarla a occhio: con MVPN_IMMAGINI=<cartella> la finestra si mostra davvero (senza attivarsi) e si salva
        // l'immagine; senza, la prova non apre niente sullo schermo di chi la lancia
        var folder = Environment.GetEnvironmentVariable("MVPN_IMMAGINI");
        bool look = !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
        if (look)
        {
            form.Show();
            Application.DoEvents();
        }
        else
        {
            _ = form.Handle;
            form.PerformLayout();
        }
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        if (look)
            bmp.Save(Path.Combine(folder!, "messaggi-ricevuti.png"), ImageFormat.Png);
        Assert.True(bmp.Width >= 320 && bmp.Height >= 220);
    });
}
