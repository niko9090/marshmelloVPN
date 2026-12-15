using System.Security.Principal;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// I file mandati dagli altri dispositivi dell'account, senza nessuna domanda. Appena il server li ha pronti (a pezzi o
/// con la rotta di prima) si scaricano da soli nei «Trasferimenti», anche a plancia chiusa: basta l'icona.
/// <list type="bullet">
/// <item>La cartella è quella scelta nelle impostazioni, altrimenti «Download» dell'utente.</item>
/// <item>Un nome già presente diventa «nome (1).ext», «nome (2).ext»…: nessun file si sovrascrive.</item>
/// <item>Alla fine c'è un solo fumetto, «Ricevuto … da …», e un clic apre la cartella col file selezionato. Lo dà il
/// trasferimento.</item>
/// <item>Niente finestre né conferme. L'elenco «Trasferimenti» serve solo a guardare, mettere in pausa e annullare: una
/// ricezione fermata da un errore riparte da sola.</item>
/// <item>Con RdpManager aperto sullo stesso PC, ogni file lo riceve una sola delle due app: quella che prende per prima
/// il lucchetto comune (<see cref="VpnReceiveLock"/>). L'altra salta il file senza dire niente.</item>
/// <item>Riceve solo nella sessione dell'utente: un processo di SYSTEM, cioè il servizio, non scarica niente. Così il file
/// non finisce mai nel profilo di SYSTEM.</item>
/// </list>
/// </summary>
internal sealed class FileReceiver
{
    private readonly IncomingFilesCoordinator _coordinator;
    private readonly Func<bool> _canReceive;
    private readonly VpnTransferManager _transfers;
    private readonly string _settingsPath;
    private readonly Func<string> _downloads;

    /// <param name="settingsPath">Le impostazioni dell'icona: la cartella si rilegge a ogni file, così vale subito quella
    /// appena scelta dal menu.</param>
    /// <param name="notify">Fumetto per i problemi che non sono di un trasferimento (un testo non scaricato, una
    /// ricezione che non riesce a partire).</param>
    /// <param name="downloads">La cartella «Download» dell'utente (nelle prove una cartella provvisoria).</param>
    /// <param name="isSystem">Vero se il processo è SYSTEM (nelle prove si finge).</param>
    public FileReceiver(NetworkBackend net, VpnTransferManager transfers, string settingsPath, Action<string> notify,
        Func<IncomingFile, CancellationToken, Task>? text = null, Func<IncomingFile, CancellationToken, Task>? command = null,
        Func<string>? downloads = null, Func<bool>? isSystem = null)
    {
        _transfers = transfers;
        _settingsPath = settingsPath;
        _downloads = downloads ?? VpnFileModel.DefaultFolder;
        bool system = (isSystem ?? RunningAsSystem)();
        _canReceive = () => !system && net.Account.SignedIn;
        _coordinator = new IncomingFilesCoordinator(
            _canReceive,
            ct => net.ListIncomingAsync(ct),
            FolderNow,
            (file, folder) => transfers.Receive(file, folder) is not null, // null: lo sta ricevendo RdpManager
            notify, text, command,
            file => transfers.IsReceiving(file.Id)); // già nei trasferimenti (anche ripreso dopo un riavvio): non si riscarica
    }

    /// <summary>
    /// Dove si salva adesso: la cartella delle impostazioni, oppure «Download» se è vuota, non è un percorso completo o non
    /// è raggiungibile (per esempio un disco tolto).
    /// </summary>
    public string FolderNow() =>
        VpnFileModel.ReceiveFolder(ClientSettings.Load(_settingsPath).CartellaFileRicevuti, _downloads(), Directory.Exists);

    /// <summary>
    /// Un giro: fa ripartire le ricezioni ferme da abbastanza tempo, poi chiede al server cosa c'è in arrivo e lo scarica.
    /// </summary>
    public Task CheckAsync(CancellationToken ct = default)
    {
        if (_canReceive())
            _transfers.RetryStoppedReceives();
        return _coordinator.CheckAsync(ct);
    }

    private static bool RunningAsSystem()
    {
        using var me = WindowsIdentity.GetCurrent();
        return me.IsSystem;
    }
}
