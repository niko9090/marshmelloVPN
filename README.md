# marshmelloVPN

Client VPN **WireGuard** per Windows, pensato per i PC dei clienti: collega il PC alla rete della VPN gestita con
[RdpManager](https://github.com/niko9090/RdpManager) (server rdpm-sync con WireGuard, per esempio su un NAS Synology), così
dal PC dell'assistenza si raggiunge in desktop remoto anche quando il PC è fuori sede o dietro un router qualunque.

- un **servizio Windows** («marshmelloVPN», nome tecnico `RdpManagerVpnClient`) tiene acceso il tunnel con il driver
  ufficiale **wireguard-nt** (firmato WireGuard LLC), anche prima dell'accesso dell'utente, e lo ricrea da solo se cade;
- un'**icona nell'area di notifica** a forma di marshmallow mostra lo stato con la faccia (felice: collegata; triste: c'è
  un problema; addormentato: spenta) e ha nel menu Connetti/Disconnetti, «Avvia con Windows», «Collegamento sempre
  via HTTPS», «Carica file di configurazione…» e «Cerca aggiornamenti». La VPN accesa si riconnette sempre da sola;
- **collegamento di riserva via HTTPS**: se la rete blocca WireGuard (certi firewall aziendali lo riconoscono e lo
  fermano), il tunnel passa da solo dentro una connessione HTTPS verso il server di sincronizzazione e lo stato dice «via
  HTTPS». Serve il server rdpm-sync 1.3.0 o più nuovo; con un server più vecchio tutto funziona come prima;
- la **plancia** (doppio clic sull'icona) mostra, con la VPN accesa, questo PC e tutti i PC della rete, in linea o no
  (l'elenco si legge solo dentro la VPN), con desktop remoto
  (in RdpManager 1.22+ con le credenziali salvate, altrimenti con Connessione Desktop remoto), invio di file (anche
  trascinandoli) e di testi, cartelle condivise, verifica del collegamento, accensione da lontano (Wake-on-LAN tramite un
  PC acceso della stessa rete), avvisi quando un PC si accende o si spegne e copia dell'indirizzo; i file mandati dagli
  altri dispositivi dello stesso account si scaricano da soli, senza domande e anche a plancia chiusa, nella cartella dei
  ricevuti (predefinita: «Download»), e alla fine un avviso «Ricevuto … da …» apre la cartella col file. I file
  viaggiano a pezzi, senza limiti di grandezza, con pausa, ripresa e annulla nell'elenco «Trasferimenti» (server
  rdpm-sync 1.4.0; con uno più vecchio passano tutti in una volta). Usa l'account del server di RdpManager (preso
  da RdpManager se c'è); altrimenti la plancia chiede utente e password («Accedi») o crea un account («Registrati…»). Dal
  nome dell'account si **cambia utente** (il PC passa al nuovo account, la VPN resta accesa) e si **cambia password**;
  dopo una password provvisoria data dall'amministratore si sceglie la propria, e se la password è cambiata altrove la
  plancia chiede di accedere di nuovo. **«Amministrazione»** apre nel browser la plancia web del server con l'accesso
  già fatto, dall'indirizzo interno e quindi solo con la VPN accesa (server rdpm-sync 1.5.0; con uno più vecchio si apre
  la pagina di accesso);
- **nomi al posto dei numeri**: con la VPN collegata ogni PC si raggiunge come `nome.vpn` (il servizio li scrive in una
  sezione sua del file hosts e li toglie a VPN spenta);
- **uscita da casa** (facoltativa): tutto il traffico verso Internet passa dal server; se il server non lo permette si
  spegne da sola. Sul server serve il NAT verso Internet (`server/wireguard-synology/scripts/uscita-da-casa.sh` nel
  repository di RdpManager, applicato dal deploy);
- la configurazione arriva da un file **`.rdpmconfig`** preparato da chi gestisce il server: la chiave privata nasce sul PC
  e non lo lascia mai, al server va solo quella pubblica.

## Installazione

1. Scarica `RdpManagerVPN-Setup.exe` dall'[ultima release](https://github.com/niko9090/marshmelloVPN/releases/latest)
   (richiede Windows 10/11 a 64 bit e i diritti di amministratore).
2. Metti il file `.rdpmconfig` ricevuto **nella stessa cartella** dell'installer e avvialo: installa, registra il PC sul
   server e accende la VPN, poi mostra il riepilogo. In alternativa:
   - `RdpManagerVPN-Setup.exe /CONFIG="C:\percorso\file.rdpmconfig"`;
   - senza file: al primo avvio l'icona chiede di sceglierlo (o «Carica file di configurazione…» dal menu, o doppio clic sul file).
3. Installazione silenziosa (strumenti di distribuzione, anche come SYSTEM):
   `RdpManagerVPN-Setup.exe /SILENT /SUPPRESSMSGBOXES /NORESTART /CONFIG="..."`. L'icona partirà all'accesso di ogni utente.

Il file `.rdpmconfig` contiene dati riservati (codice di registrazione, a volte una password): dopo l'installazione
cancellalo o tienilo al sicuro. Il formato è descritto in [`docs/contratto-marshmellovpn.md`](docs/contratto-marshmellovpn.md).

Disinstallazione: da *Impostazioni › App* («marshmelloVPN»). Toglie servizio, icona, profilo e impostazioni.

## Aggiornamenti

L'icona controlla da sola le release di questo repository **all'avvio e ogni ora**, e subito quando si apre la plancia.
Quando c'è una versione nuova la installa da sola, senza domande (dalla 2.9.0): l'icona lo chiede al servizio, che
riguarda qual è l'ultima release, scarica il suo `RdpManagerVPN-Setup.exe`, lo confronta con `SHA256SUMS.txt` della
stessa release e, solo se coincide, lo avvia senza finestre (`/VERYSILENT`). Il servizio gira come SYSTEM: niente
richiesta di Windows. Servizio e icona si fermano per pochi secondi e ripartono da soli; dopo resta solo il fumetto
«aggiornata alla X». Profilo e impostazioni restano. Non parte mentre un file è in viaggio (aspetta che finisca) né con
la VPN spenta (aspetta che si riaccenda); se non riesce riprova il giorno dopo.
«Installa adesso» nella plancia (o «Installa aggiornamento» nel menu dell'icona) fa lo stesso subito, con ogni passo
nella plancia e la percentuale dello scaricamento; la plancia si riapre con «aggiornata». «Cerca aggiornamenti» nel menu
fa il controllo subito. Senza il servizio (o con uno di prima della 2.6.0) resta il percorso di prima: un fumetto, e
«Installa adesso» avvia l'installer come amministratore.

Chi ha una 1.x (il client era pubblicato con RdpManager) installa la 2.0 sopra: stesso programma, stesso servizio, stessi dati.

## Passare dal tunnel integrato di RdpManager

RdpManager ha anche un tunnel suo (servizio `RdpManagerVpn`). Per passare a marshmelloVPN mantenendo profilo e indirizzo:

```
RdpManagerVPN-Setup.exe /MIGRA=1            (aggiungere /SILENT /SUPPRESSMSGBOXES /NORESTART per farlo senza finestre)
```

L'installer mette marshmelloVPN senza accenderla e poi esegue `RdpManagerVpn.exe --importa-rdpmanager`, che:

1. copia il profilo di RdpManager (`%ProgramData%\RdpManager\vpn\RdpManager.conf`, compreso l'endpoint LAN) in
   `%ProgramData%\RdpManagerVPN\vpn.conf`, leggibile solo da SYSTEM e amministratori;
2. ferma il tunnel di RdpManager e **solo dopo** accende marshmelloVPN: i due tunnel non sono mai accesi insieme;
3. aspetta fino a 30 secondi la risposta del server;
4. se risponde, toglie il servizio e i file del tunnel di RdpManager e scrive `%ProgramData%\RdpManagerVPN\migrato.txt`;
   se non risponde, spegne marshmelloVPN, riaccende il tunnel di RdpManager e scrive `migrazione-fallita.txt` con il motivo.

Se marshmelloVPN era già configurata su quel PC, toglie soltanto il vecchio servizio e i vecchi file. Dettagli e codici di
uscita in [`docs/contratto-marshmellovpn.md`](docs/contratto-marshmellovpn.md#4-importazione-del-tunnel-integrato-di-rdpmanager-migra1).

## NAS Synology

La cartella [`nas-client/`](nas-client/LEGGIMI.md) contiene il pacchetto per far entrare un NAS Synology nella VPN come un
PC (stesso file `.rdpmconfig`, stesso flusso di registrazione).

## Per chi sviluppa

Serve l'SDK .NET 8 (Windows). Struttura:

| Cartella | Contenuto |
|---|---|
| `src/RdpManagerVpn` | il programma: servizio, icona, comandi (`--servizio`, `--configura`, `--importa-rdpmanager`...) |
| `src/MarshmelloVpn.Core` | configurazione WireGuard e chiavi, `.rdpmconfig`, account sul server, aggiornamenti |
| `src/MarshmelloVpn.Tunnel` | motore wireguard-nt (con `wireguard.dll` ufficiale), stato del servizio |
| `tests/MarshmelloVpn.Tests` | prove xUnit (server finto in-process, nessun servizio vero) |
| `installer/RdpManagerVpn.iss` | installer Inno Setup 6 |
| `nas-client/` | pacchetto per NAS Synology |
| `verifica/` | verifiche manuali o end-to-end |

```
dotnet build marshmelloVPN.sln -c Release
dotnet test marshmelloVPN.sln -c Release
powershell -NoProfile -File build.ps1              # installer in dist\RdpManagerVPN-Setup.exe (serve Inno Setup 6)
powershell -NoProfile -File scripts\release.ps1 -Version 2.0.1   # nuova versione: prove, installer, tag e release
```

La versione è solo in `Directory.Build.props`. Le prove con il driver wireguard-nt vero partono solo da un processo
elevato con `RDPM_VPN_DRIVER_TEST=1`.

Componenti esterni: `wireguard.dll` è il driver ufficiale wireguard-nt (vedi
`src/MarshmelloVpn.Tunnel/dll/amd64/LEGGIMI.txt`).
