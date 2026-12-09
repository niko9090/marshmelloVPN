using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>Le scritte dell'icona, in italiano.</summary>
public static class ClientStatusText
{
    public static string Describe(TunnelState state, VpnStatus? details, DateTime nowUtc, bool serviceInstalled = true)
    {
        if (!serviceInstalled)
            return "Servizio non installato";
        return state switch
        {
            TunnelState.Acceso => details?.LastHandshakeUtc is { } hs
                ? (nowUtc - hs < ServicePolicy.HandshakeTimeout ? "Connesso" : "Server non raggiungibile")
                : details is not null && details.ServerUnreachable(nowUtc, ServicePolicy.NoContactGrace, ServicePolicy.HandshakeTimeout)
                    ? "Non collegato: il server non risponde"
                    : "Connessione in corso…",
            TunnelState.InAvvio => "Connessione in corso…",
            TunnelState.InArresto => "Disconnessione in corso…",
            TunnelState.Errore => "Errore del servizio",
            _ => "Non connesso",
        };
    }

    /// <summary>
    /// Lo stato mostrato all'utente (menu, suggerimento dell'icona, titolo della plancia): con il collegamento via HTTPS in
    /// uso aggiunge «via HTTPS». La faccia del marshmallow e le righe della plancia seguono il testo di base di <see cref="Describe"/>.
    /// </summary>
    public static string Shown(string text, VpnStatus? details) => details is { ViaHttps: true } ? text switch
    {
        "Connesso" => "Connesso via HTTPS",
        "Connessione in corso…" => "Connessione via HTTPS in corso…",
        _ => text,
    } : text;

    /// <summary>Indirizzo mostrato nel menu: quello del profilo, o un trattino se non c'è.</summary>
    public static string Address(string ip) => ip.Length > 0 ? ip : "—";
}
