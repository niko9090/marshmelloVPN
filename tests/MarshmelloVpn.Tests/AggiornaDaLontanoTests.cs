using MarshmelloVpn.Core;
using Xunit;

namespace MarshmelloVpn.Tests;

/// <summary>«Aggiorna marshmelloVPN» chiesto da un altro dispositivo dell'account.</summary>
public class AggiornaDaLontanoTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 22, 0, 0, DateTimeKind.Utc);

    private static IncomingFile Cmd(string id = "u1", long size = 60) =>
        new(id, "S25 di nik", RemoteUpdate.FileName, size, DateTimeOffset.UtcNow);

    [Fact]
    public void Comando_SiRiconosceSoloConIlNomeGiusto_EPiccolo()
    {
        Assert.True(RemoteUpdate.IsCommand(Cmd()));
        Assert.True(RemoteUpdate.IsCommand(Cmd() with { FileName = "AGGIORNA.MVPN.CMD" }));
        Assert.False(RemoteUpdate.IsCommand(Cmd(size: RemoteUpdate.MaxBytes + 1)));
        Assert.False(RemoteUpdate.IsCommand(Cmd() with { FileName = "aggiorna.mvpn.cmd.exe" }));
        Assert.False(RemoteUpdate.IsCommand(Cmd() with { FileName = VpnTextMessage.FileName }));
        Assert.True(RemoteUpdate.Body("PC-FISSO").Length <= RemoteUpdate.MaxBytes);
    }

    [Fact]
    public void Richiesta_ValeUnGiorno_PoiSiIgnora()
    {
        var text = RemoteUpdate.Stamp(Now, "S25 di nik");
        Assert.Equal("S25 di nik", RemoteUpdate.ReadStamp(text, Now.AddHours(23), RemoteUpdate.RequestMaxAge));
        Assert.Null(RemoteUpdate.ReadStamp(text, Now.AddHours(25), RemoteUpdate.RequestMaxAge));
        Assert.Null(RemoteUpdate.ReadStamp(text, Now.AddMinutes(-10), RemoteUpdate.RequestMaxAge)); // dal futuro
        Assert.Null(RemoteUpdate.ReadStamp("rovinato", Now, RemoteUpdate.RequestMaxAge));
        Assert.Null(RemoteUpdate.ReadStamp("", Now, RemoteUpdate.RequestMaxAge));
        // a capo nel testo: restano su una riga
        Assert.Equal("a b", RemoteUpdate.ReadStamp(RemoteUpdate.Stamp(Now, "a\nb"), Now, RemoteUpdate.ReplyMaxAge));
    }

    [Fact]
    public void ChiHaChiesto_EVersione_SiRileggono()
    {
        var reply = RemoteUpdate.ReplyText("PC | strano", new Version(2, 6, 0));
        Assert.Equal(("PC | strano", new Version(2, 6, 0)), RemoteUpdate.ParseReply(reply));
        Assert.Null(RemoteUpdate.ParseReply("senza versione"));
        Assert.Null(RemoteUpdate.ParseReply(null));
    }

    [Fact]
    public void Avanzamento_VaEViene_ConBarraEVersione()
    {
        var body = RemoteUpdate.StatusBody(UpdatePhase.Scarico, 45, "2.6.0");
        var s = RemoteUpdate.ParseStatus(body)!;
        Assert.Equal(new RemoteUpdateStatus(UpdatePhase.Scarico, 45, "2.6.0", ""), s);
        Assert.Equal("Scarico la 2.6.0… 45%", RemoteUpdate.StatusLine(s));
        Assert.Equal(41, RemoteUpdate.Overall(s));
        var done = RemoteUpdate.ParseStatus(RemoteUpdate.StatusBody(UpdatePhase.Fatto, 100, "2.6.0"))!;
        Assert.Equal("Fatto: gira la 2.6.0.", RemoteUpdate.StatusLine(done));
        Assert.True(RemoteUpdate.IsFinal(done.Phase));
        var err = RemoteUpdate.ParseStatus(RemoteUpdate.StatusBody(UpdatePhase.Errore, 100, "2.5.0", "rete | giù\n"))!;
        Assert.Equal("rete | giù", err.Text);
        Assert.Null(RemoteUpdate.ParseStatus("boh|1|2"));
        Assert.Null(RemoteUpdate.ParseStatus(""));
        Assert.True(RemoteUpdate.IsControl(Cmd() with { FileName = RemoteUpdate.StatusFileName }));
        Assert.False(RemoteUpdate.IsCommand(Cmd() with { FileName = RemoteUpdate.StatusFileName }));
    }

    [Fact]
    public void Avanzamento_LoScaricamentoSiMandaOgni10Percento()
    {
        var a = new RemoteUpdateStatus(UpdatePhase.Scarico, 11, "2.6.0");
        Assert.True(RemoteUpdate.WorthSending(null, a));
        Assert.False(RemoteUpdate.WorthSending(a, a with { Percent = 19 }));
        Assert.True(RemoteUpdate.WorthSending(a, a with { Percent = 20 }));
        Assert.True(RemoteUpdate.WorthSending(a, a with { Phase = UpdatePhase.Verifica }));
    }

    [Fact]
    public void Testi()
    {
        Assert.Equal("PC-FISSO: marshmelloVPN aggiornata alla 2.6.0.", RemoteUpdate.UpdatedReply("PC-FISSO", new Version(2, 6, 0, 0)));
        Assert.Equal("PC-FISSO: marshmelloVPN è già aggiornata (2.6.0).", RemoteUpdate.UpToDateReply("PC-FISSO", new Version(2, 6, 0)));
        Assert.StartsWith("PC-FISSO: aggiornamento di marshmelloVPN non riuscito. ", RemoteUpdate.FailedReply("PC-FISSO", "x"));
        Assert.Contains("3 dispositivi", RemoteUpdate.SentAllText(3));
    }

    [Fact]
    public async Task Coordinatore_IlComandoVaAlComando_NienteAvvisoNeFileSalvato()
    {
        int commands = 0, asks = 0, accepts = 0, texts = 0;
        var c = new IncomingFilesCoordinator(() => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>([Cmd()]),
            (_, _) => { asks++; return Task.FromResult(new IncomingFileDecision(IncomingFileChoice.Accept, Automatic: true)); },
            (_, _, _) => { accepts++; return Task.FromResult<string?>(""); }, (_, _) => Task.CompletedTask, _ => { },
            (_, _) => { texts++; return Task.CompletedTask; },
            (_, _) => { commands++; return Task.CompletedTask; });
        await c.CheckAsync();
        await c.CheckAsync(); // già gestito: non si ripete
        Assert.Equal((1, 0, 0, 0), (commands, asks, accepts, texts));
    }

    [Fact]
    public async Task Coordinatore_ServerChe_NonRisponde_SiRiprovaAlGiroDopo()
    {
        int commands = 0;
        var c = new IncomingFilesCoordinator(() => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>([Cmd()]),
            (_, _) => Task.FromResult(new IncomingFileDecision(IncomingFileChoice.Later)),
            (_, _, _) => Task.FromResult<string?>(""), (_, _) => Task.CompletedTask, _ => { },
            command: (_, _) => { commands++; return commands == 1 ? throw new SyncUnreachableException("giù") : Task.CompletedTask; });
        await c.CheckAsync();
        await c.CheckAsync();
        await c.CheckAsync();
        Assert.Equal(2, commands);
    }

    [Fact]
    public async Task Coordinatore_SenzaGestoreDelComando_ResteUnFileNormale()
    {
        int asks = 0;
        var c = new IncomingFilesCoordinator(() => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>([Cmd()]),
            (_, _) => { asks++; return Task.FromResult(new IncomingFileDecision(IncomingFileChoice.Later)); },
            (_, _, _) => Task.FromResult<string?>(""), (_, _) => Task.CompletedTask, _ => { });
        await c.CheckAsync();
        Assert.Equal(1, asks);
    }
}
