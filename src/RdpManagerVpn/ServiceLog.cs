namespace RdpManagerVpn;

/// <summary>
/// Il registro del servizio (servizio.log). Oltre <see cref="MaxBytes"/> il file diventa servizio.log.1 (il vecchio .1 si
/// sovrascrive) e si riparte da un file nuovo: un PC che resta settimane senza server non riempie il disco.
/// </summary>
internal static class ServiceLog
{
    public const long MaxBytes = 5L * 1024 * 1024;

    /// <summary>Aggiunge una riga. Mai un'eccezione: se il file è occupato la riga si perde.</summary>
    public static void Append(string path, string line, long maxBytes = MaxBytes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > maxBytes)
                File.Move(path, path + ".1", overwrite: true);
            File.AppendAllText(path, line + "\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Un passo del ciclo del servizio che non può fermare il servizio: un'eccezione imprevista si scrive nel registro (al più
/// una riga ogni <see cref="LogInterval"/>, non a ogni passo) e il ciclo continua al passo dopo. Prima un errore qualunque
/// in un passo fermava il servizio per sempre, e la VPN restava spenta fino al riavvio del PC.
/// </summary>
internal sealed class ServiceStepGuard(Func<DateTime> now, Action<string> log)
{
    public static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private DateTime _lastLoggedUtc = DateTime.MinValue;
    private int _hidden;      // errori non scritti dall'ultima riga
    private bool _detailed;   // il primo errore si scrive per intero (dove è successo), i successivi in breve

    /// <summary>Esegue il passo. False solo se il passo stesso chiede al servizio di arrendersi.</summary>
    public bool Run(Func<bool> step)
    {
        try
        {
            return step();
        }
        catch (Exception ex)
        {
            var t = now();
            if (t - _lastLoggedUtc >= LogInterval)
            {
                var hidden = _hidden > 0 ? $" ({_hidden} altri errori non scritti)" : "";
                log($"Errore imprevisto nel ciclo del servizio, continuo{hidden}: {(_detailed ? $"{ex.GetType().Name}: {ex.Message}" : ex.ToString())}");
                _detailed = true;
                _lastLoggedUtc = t;
                _hidden = 0;
            }
            else
                _hidden++;
            return true;
        }
    }
}
