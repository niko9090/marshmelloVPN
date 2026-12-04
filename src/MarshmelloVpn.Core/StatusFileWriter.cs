namespace MarshmelloVpn.Core;

/// <summary>
/// Scrittura del file di stato del servizio (stato.txt) che altri programmi leggono di continuo: l'icona di marshmelloVPN e
/// RdpManager. Si scrive un file accanto e lo si mette al posto del vecchio, ma Windows non lascia sostituire un file che un
/// altro processo ha aperto in quel momento, nemmeno se lo ha aperto condividendo l'eliminazione: «Accesso negato».
/// Prima quell'errore usciva dal ciclo del servizio, che si fermava e spegneva la VPN (visto il 04/12/2026: servizio
/// fermo dalle 10:34, «UnauthorizedAccessException» in WriteStatus). Qui si riprova qualche volta (le letture durano
/// pochi millisecondi) e, se non va, si salta questo aggiornamento: il prossimo arriva dopo 2 secondi. Non lancia mai.
/// </summary>
public static class StatusFileWriter
{
    public const int DefaultAttempts = 5;
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(40);

    /// <summary>Vero se il file contiene ora <paramref name="text"/>; falso se questa volta non si è potuto scrivere.</summary>
    public static bool TryWrite(string path, string text, int attempts = DefaultAttempts, TimeSpan? delay = null)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        for (int i = 1; ; i++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i >= attempts)
                    return false;
                Thread.Sleep(delay ?? DefaultDelay);
            }
        }
    }
}
