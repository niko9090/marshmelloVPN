using System.Text.Json;

namespace RdpManagerVpn;

/// <summary>Impostazioni minime del client, salvate in un json semplice (impostazioni.json).</summary>
public sealed record ClientSettings
{
    /// <summary>Il tunnel si accende da solo all'avvio di Windows e l'icona parte all'accesso.</summary>
    public bool AvviaConWindows { get; init; } = true;

    /// <summary>Se il tunnel cade (o il server non risponde più) il servizio lo ricrea da solo.</summary>
    public bool RiconnettiDaSolo { get; init; } = true;

    /// <summary>
    /// «Uscita da casa»: tutto il traffico verso Internet passa dal tunnel ed esce dalla rete del server. Se il server non
    /// lo permette il servizio la spegne da solo (e lo scrive nel file di stato).
    /// </summary>
    public bool UscitaDaCasa { get; init; }

    /// <summary>
    /// «Collegamento: sempre via HTTPS» invece di automatico (predefinito): il tunnel salta WireGuard in UDP e usa subito il
    /// collegamento di riserva via HTTPS. Serve sulle reti che bloccano WireGuard dopo qualche minuto invece che subito, e
    /// per le prove. Se il server non ha il collegamento via HTTPS si torna all'automatico.
    /// </summary>
    public bool SempreViaHttps { get; init; }

    /// <summary>
    /// Cartella dove l'icona salva i file ricevuti dagli altri dispositivi («Cartella dei file ricevuti…» nel menu). Vuota
    /// (predefinito) = «Download» dell'utente. Il servizio non la usa.
    /// </summary>
    public string CartellaFileRicevuti { get; init; } = "";

    /// <summary>
    /// «Chiedi prima di salvare i file in arrivo»: con questa voce accesa torna l'avviso con Accetta / Rifiuta. Predefinito
    /// spento: i file (arrivano solo dai dispositivi del proprio account) si salvano da soli nella cartella dei ricevuti.
    /// </summary>
    public bool ChiediPrimaDiSalvare { get; init; }

    /// <summary>
    /// «Pezzi in parallelo»: quanti pezzi di un file si mandano o si scaricano insieme (da 1 a 8; 0 o assente = 4). Con una
    /// rete lenta o instabile ne bastano meno; con una rete veloce e lontana ne servono di più.
    /// </summary>
    public int PezziInParallelo { get; init; } = MarshmelloVpn.Core.VpnTransferManager.DefaultParallel;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    /// <summary>File assente, vuoto o rovinato: valori predefiniti (le impostazioni non devono mai impedire l'avvio).</summary>
    public static ClientSettings Load(string path, Func<string, string?>? read = null)
    {
        try
        {
            var text = read is null ? (File.Exists(path) ? File.ReadAllText(path) : null) : read(path);
            return string.IsNullOrWhiteSpace(text) ? new ClientSettings() : JsonSerializer.Deserialize<ClientSettings>(text, Options) ?? new ClientSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ClientSettings();
        }
    }

    /// <summary>Scrive il file (via file temporaneo, così non resta mai a metà).</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
