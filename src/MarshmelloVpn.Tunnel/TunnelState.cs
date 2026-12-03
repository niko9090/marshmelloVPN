namespace MarshmelloVpn.Tunnel;

public enum TunnelState
{
    Spento,
    InAvvio,
    Acceso,
    InArresto,
    Errore,
}

/// <summary>Errore nell'accendere o spegnere il tunnel (messaggio già leggibile dall'utente).</summary>
public class VpnException(string message) : Exception(message);

/// <summary>La richiesta di amministratore (UAC) è stata rifiutata o annullata.</summary>
public sealed class VpnElevationDeclinedException(string message) : VpnException(message);

/// <summary>Controllo del servizio del tunnel senza diritti di amministratore (il servizio ne dà i permessi agli utenti).</summary>
public interface IVpnServiceControl
{
    TunnelState Query(string serviceName);
    bool Exists(string serviceName);
    /// <exception cref="InvalidOperationException">Il gestore dei servizi rifiuta (per esempio permessi mancanti).</exception>
    void Start(string serviceName);
    /// <exception cref="InvalidOperationException">Il gestore dei servizi rifiuta.</exception>
    void Stop(string serviceName);
}
