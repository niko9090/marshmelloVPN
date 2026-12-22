using MarshmelloVpn.Core;
using MarshmelloVpn.Tunnel;

namespace RdpManagerVpn;

/// <summary>Le scritte della parte alta della plancia (questo PC), in italiano, senza finestra: si provano da sole.</summary>
public static class PlanciaText
{
    /// <summary>Seconda riga sotto lo stato: cosa sta succedendo e, da collegata, i numeri del tunnel.</summary>
    public static string Details(string statusText, string address, VpnStatus? status, DateTime nowUtc) => statusText switch
    {
        "Connesso" => ConnectedDetails(address, status, nowUtc),
        "Non connesso" => "La VPN è spenta: premi «Connetti» per accenderla.",
        "Servizio non installato" => "Il servizio della VPN non è installato su questo PC: premi «Connetti» per installarlo (serve l'amministratore).",
        "Errore del servizio" => "Il servizio della VPN si è fermato per un errore: premi «Connetti» per riaccenderlo.",
        "Server non raggiungibile" => "Il server della VPN non risponde da un po'" + LastContact(status, nowUtc) + ": controlla la connessione a Internet.",
        "Non collegato: il server non risponde" => "Il tunnel è acceso ma il server non ha mai risposto: controlla la connessione a Internet.",
        ClientStatusText.ServerNotFound => "Il nome del server non si risolve (né con la rete né col DNS-over-HTTPS) e non c'è un indirizzo salvato: riprovo ogni 30 secondi e a ogni cambio di rete.",
        "Disconnessione in corso…" => "La VPN si sta spegnendo…",
        _ => "La VPN si sta collegando al server…",
    };

    /// <summary>
    /// Lo stato di questo PC nella sua riga dell'elenco quando la VPN non è collegata, dal testo di base dello stato
    /// (<see cref="ClientStatusText.Describe"/>): le stesse parole della plancia di Android.
    /// </summary>
    public static string ThisPcNotHere(string statusText) => statusText switch
    {
        "Non connesso" or "Servizio non installato" => "VPN spenta",
        "Non collegato: il server non risponde" or "Server non raggiungibile" or ClientStatusText.ServerNotFound
            => "Non collegato: il server non risponde",
        "Disconnessione in corso…" => "Mi scollego…",
        "Errore del servizio" => "Non collegato: errore della VPN",
        _ => "Mi collego…",
    };

    private static string ConnectedDetails(string address, VpnStatus? status, DateTime nowUtc)
    {
        var first = $"Indirizzo VPN {(address.Length > 0 ? address : "—")}" + (status?.LastHandshakeUtc is { } hs
            ? " · ultimo contatto col server " + PlanciaModel.Ago(nowUtc - hs)
            : "");
        if (status is null)
            return first;
        var second = $"Ricevuti {PlanciaModel.FormatBytes(status.RxBytes)} · inviati {PlanciaModel.FormatBytes(status.TxBytes)}";
        if (status.StartedUtc is { } started && started <= nowUtc)
            second += " · accesa da " + PlanciaModel.Duration(nowUtc - started);
        return first + Environment.NewLine + second;
    }

    private static string LastContact(VpnStatus? status, DateTime nowUtc) =>
        status?.LastHandshakeUtc is { } hs ? " (ultimo contatto " + PlanciaModel.Ago(nowUtc - hs) + ")" : "";

    /// <summary>Colore del titolo di stato.</summary>
    public static Color TitleColor(MarshmallowMood mood) => mood switch
    {
        MarshmallowMood.Felice => Color.FromArgb(34, 139, 58),
        MarshmallowMood.Triste => Color.FromArgb(190, 50, 50),
        MarshmallowMood.Addormentato => Color.FromArgb(110, 110, 110),
        _ => Color.FromArgb(205, 120, 0),
    };

    /// <summary>Riga sotto la spunta «Uscita da casa» nella plancia (vuota se è spenta).</summary>
    public static string ExitText(VpnExitState state, bool vpnOn) => state switch
    {
        VpnExitState.Spenta => "",
        _ when !vpnOn => "Si attiva quando la VPN è collegata.",
        VpnExitState.Attiva => "Attiva: su Internet esci dalla rete del server (di casa).",
        VpnExitState.NonDisponibile => "Non disponibile: il server non fa uscire il traffico su Internet. La VPN funziona come prima.",
        _ => "Sto provando se Internet risponde passando dal server…",
    };

    /// <summary>Voce del menu dell'icona.</summary>
    public static string ExitMenuText(VpnExitState state) => state == VpnExitState.NonDisponibile
        ? "Uscita da casa (non disponibile sul server)"
        : "Uscita da casa (tutto il traffico dal server)";

    /// <summary>Riga dell'aggiornamento disponibile, in alto nella plancia.</summary>
    public static string UpdateBanner(Version available) =>
        $"È disponibile marshmelloVPN {available.ToString(3)} (questa è la {AppInfo.VersionText}).";

    /// <summary>Il passo dell'aggiornamento in corso, come lo legge l'utente nella striscia in alto.</summary>
    public static string UpdateStepText(UpdateStep step)
    {
        var v = step.Version.ToString(3);
        return step.Stage switch
        {
            UpdateStage.Controllo => "Cerco l'ultima versione di marshmelloVPN…",
            UpdateStage.Scaricamento => $"Scarico marshmelloVPN {v}… {(int)(Math.Clamp(step.Fraction, 0, 1) * 100)}%",
            UpdateStage.Verifica => "Controllo che il file sia proprio quello pubblicato…",
            UpdateStage.Autorizzazione => "Rispondi «Sì» alla richiesta di Windows per installare (serve l'amministratore)…",
            UpdateStage.Attesa => $"Installo la {v} appena finiscono i trasferimenti di file in corso…",
            _ => $"Installo la {v}: la VPN si spegne per pochi secondi, poi marshmelloVPN si riapre da sola.",
        };
    }

    /// <summary>Dopo l'aggiornamento partito dalla plancia: la plancia si riapre con questo.</summary>
    public static string JustUpdatedText() => $"Fatto! marshmelloVPN è aggiornata alla {AppInfo.VersionText}.";

    /// <summary>Il titolo della finestra: il nome con la versione.</summary>
    public static string WindowTitle() => $"marshmelloVPN {AppInfo.VersionText}";

    // ── account ──

    public const string SignInNotice = "Per vedere i PC della rete e scambiare file serve l'accesso all'account del server (lo stesso di RdpManager). Scrivi qui sotto utente e password, oppure crea un account con «Registrati…».";

    /// <summary>La password dell'account è cambiata altrove: la plancia chiede di accedere di nuovo.</summary>
    public const string PasswordChangedNotice = "La password è cambiata: accedi con quella nuova";

    /// <summary>«Cambia password…» con l'account di RdpManager: il suo file qui si legge soltanto.</summary>
    public const string ChangePasswordFromRdpManager = "Questo account è quello di RdpManager: cambia la password da RdpManager (Account e sincronizzazione), così si cifrano di nuovo anche le sue connessioni.";

    /// <summary>«Cambia utente…» con la password salvata che non vale più: il PC non si può spostare senza il segreto vecchio.</summary>
    public static string CannotSwitchMessage(string user) =>
        $"La password di {user} è cambiata: accedi prima con quella nuova (stesso utente), poi potrai passare a un altro account.";

    public static readonly IReadOnlyList<string> AccountMenuItems = ["Cambia utente…", "Cambia password…"];

    /// <summary>Voce in più quando un account di marshmelloVPN nasconde quello di RdpManager.</summary>
    public const string FollowRdpManagerItem = "Segui l'account di RdpManager";

    /// <summary>Cosa dire dopo un cambio utente riuscito; se il PC non si è riconosciuto lo si dice, senza «Fatto».</summary>
    public static string SwitchDoneText(AccountSwitchResult result, string newUser, string? oldUser) =>
        result.Moved ? $"Fatto: questo PC ora è dell'account «{newUser}» (il PC «{result.DeviceName}» è passato con tutto l'indirizzo)."
        : result.PcNotFound ? $"Ora usi l'account «{newUser}». Questo PC non l'ho trovato nella rete di {oldUser}: se c'era, toglilo da lì."
        : $"Fatto: ora usi l'account «{newUser}».";

    /// <summary>Cosa dire dopo «Segui l'account di RdpManager» riuscito; come per il cambio utente, se il PC non si è riconosciuto lo si
    /// dice, senza «Fatto».</summary>
    public static string FollowDoneText(AccountSwitchResult result, string rdpUser, string? oldUser) =>
        result.Moved ? $"Fatto: ora segui l'account di RdpManager («{rdpUser}») e questo PC è passato lì (il PC «{result.DeviceName}», con tutto l'indirizzo)."
        : result.PcNotFound ? $"Ora segui l'account di RdpManager («{rdpUser}»). Questo PC non l'ho trovato nella rete di {oldUser}: se c'era, toglilo da lì."
        : $"Fatto: ora segui l'account di RdpManager («{rdpUser}»).";

    /// <summary>«Segui l'account di RdpManager» non riuscito: il motivo (già una frase intera) dice anche se il PC è stato spostato.</summary>
    public static string FollowFailedText(string reason) => "Non sono passato all'account di RdpManager. " + reason;

    /// <summary>Come appare l'account in alto nella plancia: riquadro di accesso al posto dell'elenco, oppure il pulsante col menu.</summary>
    /// <param name="Notice">Cosa dire sopra i campi dell'accesso.</param>
    /// <param name="AccountText">Testo del pulsante dell'account (vuoto se c'è il riquadro di accesso).</param>
    /// <param name="MenuItems">Voci del menu dell'account: mai «Esci» (un PC senza account non si può più rinnovare).</param>
    public sealed record AccountViewModel(bool ShowSignIn, string Notice, string AccountText, IReadOnlyList<string> MenuItems);

    public static AccountViewModel AccountView(VpnAccount account, bool passwordChanged, bool canFollowRdpManager = false)
    {
        if (!account.SignedIn)
            return new AccountViewModel(true, SignInNotice, "", []);
        if (passwordChanged)
            return new AccountViewModel(true, PasswordChangedNotice + (account.Source == VpnAccountSource.RdpManager
                ? " (qui sotto, oppure in RdpManager). Accedere qui crea un account di marshmelloVPN a parte, che non segue più RdpManager: la voce «" + FollowRdpManagerItem + "» del menu dell'account lo annulla."
                : "."), "", []);
        return new AccountViewModel(false, "", account.Description + " ▾",
            canFollowRdpManager ? [.. AccountMenuItems, FollowRdpManagerItem] : AccountMenuItems);
    }
}
