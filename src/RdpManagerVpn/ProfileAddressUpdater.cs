using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// La parte del servizio nella riconferma (vedi <see cref="VpnReconfirmer"/>, che sta nell'icona):
/// <list type="bullet">
/// <item>pubblica per l'icona la parte pubblica del profilo acceso (<see cref="VpnPcIdentity"/>: chiave pubblica e
/// indirizzo), in un file che solo SYSTEM e amministratori possono scrivere: l'icona non legge vpn.conf e la chiave privata
/// non esce mai dal profilo;</item>
/// <item>applica l'indirizzo nuovo che l'icona ha avuto dal server (<see cref="VpnAddressChange"/>): se chiave e indirizzo
/// di partenza sono quelli di vpn.conf e quello nuovo è nella rete della VPN, riscrive la sola riga <c>Address</c> e il
/// tunnel si riaccende con il profilo nuovo. Nient'altro del profilo si cambia da qui.</item>
/// </list>
/// </summary>
/// <param name="changePath">indirizzo-nuovo.txt (scritto dall'icona; il servizio lo toglie dopo averlo letto).</param>
/// <param name="publicPath">profilo-pubblico.txt (scritto dal servizio).</param>
/// <param name="writeProfile">Scrittura di vpn.conf (predefinita: protetta, solo SYSTEM e amministratori; prove: una finta).</param>
/// <param name="writePublic">Scrittura della parte pubblica (predefinita: protetta e leggibile dagli utenti; prove: una finta).</param>
internal sealed class ProfileAddressUpdater(string changePath, string publicPath, Func<ClientProfileResult> loadProfile,
    Action<string> log, Action<string, string>? writeProfile = null, Action<string, string>? writePublic = null)
{
    private readonly Action<string, string> _writeProfile = writeProfile ?? ((path, text) => ProtectedFile.WriteAtomic(path, text, usersCanRead: false));
    private readonly Action<string, string> _writePublic = writePublic ?? ((path, text) => ProtectedFile.WriteAtomic(path, text, usersCanRead: true));
    /// <summary>Col tunnel spento (non parte, o fra un tentativo e l'altro) il profilo si rilegge dal disco al più così spesso.</summary>
    public static readonly TimeSpan DiskCheckInterval = TimeSpan.FromSeconds(30);

    private (string PrivateKey, string Address)? _publishedFor; // profilo già pubblicato da questo servizio
    private DateTime _nextDiskCheckUtc = DateTime.MinValue;
    private string? _publishFailed;  // errore di scrittura già scritto nel registro (una volta per testo)
    private string? _lastIgnored;    // richiesta non applicata già scritta nel registro (una volta per testo)

    /// <summary>
    /// Pubblica la parte pubblica del profilo, se è cambiata da quella già pubblicata (la prima volta dopo l'avvio del
    /// servizio si scrive sempre: il file potrebbe essere di prima, o non protetto). Vale il profilo del tunnel acceso
    /// (<paramref name="active"/>); col tunnel spento quello su disco, riletto ogni <see cref="DiskCheckInterval"/>: la
    /// riconferma non deve dipendere dal tunnel (un PC tolto dal server non fa più handshake, e il tunnel può anche non
    /// partire). Mai un'eccezione.
    /// </summary>
    public void Publish(WireGuardConfig? active, DateTime nowUtc)
    {
        if (active is null)
        {
            if (nowUtc < _nextDiskCheckUtc)
                return;
            _nextDiskCheckUtc = nowUtc + DiskCheckInterval;
            try
            {
                active = loadProfile() is { Ok: true, Config: { } onDisk } ? onDisk : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
            {
                active = null;
            }
        }
        if (active is null || _publishedFor == (active.PrivateKey, active.Address))
            return;
        try
        {
            _writePublic(publicPath, VpnPcIdentity.From(active).Format());
            _publishedFor = (active.PrivateKey, active.Address);
            _publishFailed = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException
                                       or InvalidOperationException)
        {
            if (_publishFailed != ex.Message)
            {
                _publishFailed = ex.Message;
                log($"Parte pubblica del profilo non scritta ({ex.Message}): l'icona non può riconfermare il PC, riprovo.");
            }
        }
    }

    /// <summary>
    /// Se c'è una richiesta dell'icona, la legge, la toglie e la applica. Restituisce la riga per il registro quando vpn.conf
    /// è cambiato (il tunnel va riacceso), altrimenti null. Le richieste non valide si scrivono nel registro una volta sola.
    /// Mai un'eccezione: un errore qui non deve fermare il servizio.
    /// </summary>
    public string? ApplyPending()
    {
        string text;
        try
        {
            var info = new FileInfo(changePath);
            if (!info.Exists)
                return null;
            text = info.Length > VpnAddressChange.MaxFileBytes ? "" : File.ReadAllText(changePath);
            File.Delete(changePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // l'icona lo sta scrivendo: al prossimo passo
        }
        try
        {
            return Apply(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException
                                       or InvalidOperationException)
        {
            Ignore(text, $"Indirizzo nuovo dalla riconferma non applicato: {ex.Message}");
            return null;
        }
    }

    private string? Apply(string text)
    {
        if (VpnAddressChange.Parse(text) is not { } change)
        {
            Ignore(text, "Richiesta di indirizzo nuovo non valida: la ignoro.");
            return null;
        }
        var profile = loadProfile();
        if (!profile.Ok || profile.Path is null)
        {
            Ignore(text, "Indirizzo nuovo dalla riconferma non applicato: il profilo non si legge. " + profile.ErrorText);
            return null;
        }
        var cfg = profile.Config!;
        if (WireGuardKeys.PublicKeyFromPrivate(cfg.PrivateKey) != change.PublicKey)
        {
            Ignore(text, "Indirizzo nuovo dalla riconferma per un'altra chiave, non quella di questo profilo: lo ignoro.");
            return null;
        }
        var from = VpnReconfirm.IpOnly(cfg.Address);
        var to = VpnReconfirm.IpOnly(change.To);
        if (VpnReconfirm.IpOnly(change.From) != from)
        {
            Ignore(text, $"Indirizzo nuovo dalla riconferma per {change.From}, ma il profilo ha {cfg.Address}: lo ignoro.");
            return null;
        }
        if (!VpnAddressChange.IsAcceptable(cfg.Address, change.To))
        {
            Ignore(text, $"Indirizzo nuovo dalla riconferma fuori dalla rete della VPN ({change.To}): lo ignoro.");
            return null;
        }
        if (to == from)
            return null;
        var raw = File.ReadAllText(profile.Path);
        var updated = VpnReconfirm.ReplaceAddress(raw, change.To);
        var check = updated is null ? null : ClientProfile.Check(updated, profile.Path);
        if (check is not { Ok: true } || VpnReconfirm.IpOnly(check.Config!.Address) != to || check.Config.PrivateKey != cfg.PrivateKey)
        {
            Ignore(text, "Indirizzo nuovo dalla riconferma non applicato: non trovo la riga Address in " + profile.Path + ".");
            return null;
        }
        _writeProfile(profile.Path, updated!);
        _lastIgnored = null;
        return $"Il server ha dato a questo PC l'indirizzo {to} (prima {from}): vpn.conf aggiornato, riaccendo il tunnel.";
    }

    private void Ignore(string text, string line)
    {
        if (_lastIgnored == text)
            return;
        _lastIgnored = text;
        log(line);
    }
}
