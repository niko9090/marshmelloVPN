# Contratto di marshmelloVPN (client Windows)

Cosa marshmelloVPN si aspetta dagli altri (server, file di configurazione) e cosa offre agli altri programmi (per esempio
RdpManager) per capire se è installata, se è collegata e com'è andata l'importazione del tunnel integrato. Tutto ciò che è
scritto qui è stabile: cambiarlo romperebbe le installazioni esistenti o i programmi che leggono questi dati.

## 1. API HTTP del server

Il server è **rdpm-sync**, nel repository [RdpManager](https://github.com/niko9090/RdpManager) (`server/rdpm-sync`). Il
riferimento completo è [`docs/sync-server-api.md`](https://github.com/niko9090/RdpManager/blob/main/docs/sync-server-api.md)
di quel repository. marshmelloVPN usa solo questa parte:

| Chiamata | Uso | Dove |
|---|---|---|
| `POST /v1/register` `{"username","password":"<segretoAccesso>","registrationCode"}` | crea l'account del PC (`pc-<nome>`) o quello del file | `SyncHttp.RegisterAsync` |
| `POST /v1/login` `{"username","password":"<segretoAccesso>","deviceName"}` → `{"token"}` | accesso; il token si salva cifrato (DPAPI) | `SyncHttp.LoginAsync` |
| `POST /v1/account/password` (Bearer) `{"currentSecret","newSecret"}` | «Cambia password…» e «Scegli la tua password»; senza documento: con le connessioni di RdpManager risponde `409 document_required` | `SyncHttp.ChangePasswordAsync` |
| `POST /v1/vpn/devices/<nome>/sposta` (Bearer del **nuovo** account) `{"fromUsername","fromSecret"}` → `{"name"}` | «Cambia utente…»: il PC passa al nuovo account (stessa chiave e indirizzo); `fromSecret` è il segreto derivato del vecchio account, mai la password | `SyncHttp.MoveDeviceAsync` |
| `POST /v1/logout` (Bearer) | uscita dall'account | `SyncHttp.LogoutAsync` |
| `POST /v1/web/link` (Bearer, `X-Device-Name`, senza corpo) → `{"path":"/vpn/entra?c=<codice>","expiresInSeconds":60}` | «Amministrazione» nella plancia (rdpm-sync 1.5.0): codice monouso, 60 secondi, per aprire la plancia web con l'accesso già fatto. Il codice si chiede all'indirizzo del server dell'account; il browser si apre (con la shell, solo dalla plancia, mai dal servizio) sull'**indirizzo interno** `http://10.66.0.1:8787` + `path` (dalla 2.10.2: rdpm-sync 1.6.0 dà la plancia web `/vpn*` solo dal tunnel, da fuori `403`); un `path` che non è un percorso dello stesso server non si apre. `401`: nuovo accesso e un altro tentativo, come le altre chiamate. `404` o `405` (server più vecchio): si apre `http://10.66.0.1:8787/vpn` con «Il server è vecchio: accedi con utente e password». Rete giù o `5xx`: «Non riesco a raggiungere il server: riprova fra poco», nessun browser. Senza account il pulsante è disattivato («Accedi all'account per aprire l'amministrazione»); con la VPN non collegata anche («Si apre solo con la VPN accesa»), senza chiedere nessun codice. Il codice non si scrive mai in un registro né in un messaggio | `VpnDashboardClient.CreateWebLinkAsync`, `WebAdmin` |
| `POST /v1/vpn/devices` (Bearer) `{"name","publicKey","address"}` → `{"name","address","serverPublicKey","endpoint","allowedIPs","dns","persistentKeepalive","lanEndpoint"}` | registrazione del PC nella VPN e riconferma (sotto): al server va solo la chiave **pubblica**. `address` (facoltativo, `10.66.0.N` senza `/32`) è l'indirizzo che il PC ha adesso: se il server deve ricreare il PC gli ridà quello, quando è libero. La registrazione non lo manda; un server più vecchio lo ignora | `SyncHttp.RequestVpnDeviceAsync` |
| `GET /v1/vpn/overview` (Bearer) → `{"network","lanEndpoint","devices":[{"name","address","connected","lastContact","deviceId","owner"}],"vpnRequired"}` | l'elenco di tutti i PC della rete: plancia (righe e «N di M PC in linea»), scelta del PC per i file, avvisi dei PC seguiti, nomi `nome.vpn`, riconferma. Dalla 2.10.2 si legge **solo** dall'indirizzo interno `http://10.66.0.1:8787` (`VpnDefaults.InsideServerUrl`), con lo stesso token, e solo con il tunnel di questo PC collegato (acceso, con un handshake recente); tempo massimo 5 secondi. rdpm-sync 1.6.0 dal tunnel risponde `"vpnRequired": false`, da Internet `"devices": []` e `"vpnRequired": true`; la 1.5.0 non manda `vpnRequired` e dal tunnel dà l'elenco come sempre. VPN non collegata, indirizzo interno che non risponde o `"vpnRequired": true`: **niente elenco**, mai dall'indirizzo pubblico. La plancia scrive «L'elenco dei PC si vede solo con la VPN accesa: premi «Connetti».», il riepilogo resta vuoto e gli avvisi non cambiano (niente falsi «non più in linea»). `"vpnRequired": true` dall'indirizzo interno: una riga in `servizio.log` («il server non riconosce la VPN»). `lanEndpoint` (sotto) invece arriva anche col tunnel giù: senza elenco l'icona legge da quello pubblico solo questo campo | `NetworkBackend.GetDevicesAsync`, `VpnDashboardClient.GetOverviewAsync` |
| `GET /v1/vpn/devices` (Bearer) → `[{"name","address":"10.66.0.N/32","publicKey","createdUtc"}]` | i PC del proprio account (pubblica, anche col tunnel giù): il nome di questo PC nella VPN (quello con l'indirizzo del profilo, altrimenti il nome del computer) per lo scambio di file, il PC da spostare in «Cambia utente…» (col token salvato del vecchio account; se scaduto, un suo nuovo accesso con la password salvata) e il controllo dell'elenco (sotto). Non dipendono dall'elenco di tutta la rete | `VpnDashboardClient.GetAccountDevicesAsync`, `PlanciaModel.DeviceName`, `AccountSwitch` |

- Errori: corpo JSON `{"error":"<codice>","message":"..."}`; il client decide sempre sul **codice** (`account_exists`,
  `registration_disabled`, `invalid_registration_code`, `invalid_credentials`, `unauthorized`, `vpn_disabled`...).
  `401 unauthorized` su `/v1/vpn/devices` = token scaduto: il client rifà il login una volta e riprova.
  Codici nuovi: `password_changed` (401: la password è cambiata altrove; il client smette di rifare il login e chiede di
  accedere di nuovo), `same_password` (400), `document_required` (409), `name_taken` (409) e `same_account` (400). Il login
  risponde anche `mustChangePassword` (accesso con la provvisoria dell'amministratore: si apre «Scegli la tua password»).
- Il segreto di accesso si ricava dalla password con PBKDF2-SHA256 (600 000 iterazioni, sale
  `SHA256("rdpm-sync/v1/salt/" + utente minuscolo)`) e HKDF (`info = "rdpm-sync/v1/auth"`): vedi
  `src/MarshmelloVpn.Core/SyncCrypto.cs` e la sezione 2 del contratto del server (vettori di prova). La password non lascia il PC.
- `lanEndpoint` è facoltativo (server che lo pubblicano): il client lo usa quando il PC è nella LAN del server.
  Lo stesso campo `lanEndpoint` è anche nella risposta di `GET /v1/vpn/overview` (Bearer; l'icona la legge ogni minuto,
  `VpnDashboardClient.GetOverviewAsync`: dall'indirizzo interno con la VPN collegata, altrimenti da quello pubblico, che
  lo dà anche da Internet; così lo si segue anche col tunnel giù): è l'indirizzo che il server ha **adesso**, e vale più di
  quello salvato nel profilo alla registrazione. Se il server trasloca su un'altra macchina della stessa rete basta
  cambiare `RDPM_VPN_LAN_ENDPOINT` sul server: i PC già registrati lo seguono da soli (file `endpoint-lan.txt`, più sotto).
- **Collegamento via HTTPS** (relay, rdpm-sync 1.3.0 o più nuovo): WebSocket `wss://<host>:<porta>/v1/vpn/relay`
  (`/v1/vpn/relay`, stesso host e porta pubblica del server) con il sottoprotocollo `marshmellovpn-relay.1`; un messaggio
  binario = un datagramma di WireGuard (1-2048 byte), i messaggi di testo si ignorano. Nessun account: WireGuard autentica
  ogni pacchetto. Il client lo usa quando WireGuard in UDP non riceve risposta (firewall che lo riconoscono e lo bloccano):
  ponte UDP su `127.0.0.1` ↔ WebSocket (solo datagrammi con l'aspetto di WireGuard), certificato non controllato (dentro
  passa solo WireGuard, già cifrato), proxy di sistema, riapertura dopo 1, 2, 5 e poi 15 s (di nuovo da 1 s solo dopo una
  connessione utile: almeno un datagramma dal server o 30 s aperta). L'ultimo inizio di handshake (tipo 1) arrivato col
  WebSocket chiuso si manda appena si apre, se ha meno di 5 s (il REKEY_TIMEOUT di WireGuard). Risposta `404`, o `400`/`426` all'upgrade = relay
  assente (server vecchio, o un proxy che non lo lascia passare): non si riprova finché il PC non è su un'altra rete
  rispetto all'accensione di quel tentativo (stessa regola del cambio di rete, sotto), e comunque per 2 minuti; con
  «sempre via HTTPS» per un'ora se intanto il tunnel senza relay ha un handshake (l'UDP va; se smette, la VPN risulta
  giù dalla riconnessione dopo 5 minuti senza handshake). Passato il tempo, se il
  tunnel senza relay non ha un handshake (la VPN è giù) si passa subito al relay, anche con «sempre via HTTPS»; un
  tunnel in UDP che risponde resta acceso, e il relay torna alla prossima accensione. Con l'uscita
  da casa resta fuori dalle rotte
  del tunnel l'IPv4 del server del relay, o del proxy se il ponte ne usa uno (allora il nome del server non si risolve;
  dalla 2.8.0 in UDP e in LAN resta fuori l'IPv4 dell'endpoint: vedi «La riconferma»);
  se in 3 s non si trova, il tunnel si accende senza uscita, l'uscita risulta `NonDisponibile` (stesso valore di stato.txt,
  con il motivo nel registro) e la ricerca si rifà in sottofondo ogni 5 minuti senza spegnere il tunnel: trovato
  l'indirizzo, si riaccende con l'uscita. Senza indirizzo il ponte va comunque al nome. Uscita da casa senza handshake:
  i 45 s che la sospendono (per 5 minuti) si contano dalla sua accensione, non dall'inizio di ogni tentativo; si azzerano
  solo quando l'uscita cambia o arriva un handshake. Uscita da casa con un server che non fa uscire il traffico
  (Internet non risponde passando dal server, dopo 3 prove): si spegne e si riprova dopo 30 minuti e subito a ogni cambio
  di rete, come la pausa di 5 minuti (dalla 2.10.2; prima restava spenta finché non si toglieva e rimetteva la spunta).
  Cambio di rete: se la rete del PC non ha nessun indirizzo IPv4 e
  nessun gateway IPv4 in comune con quella dell'accensione, oppure il PC è passato dentro o fuori la rete del server, e la
  stessa rete nuova dura 6 s, il servizio riaccende dal primo modo, in qualunque modo sia (anche in UDP), al più una volta
  ogni 60 s; una scheda in più o in meno non conta, e una lettura delle schede che fallisce vale come l'ultima rete letta.
  Relay «conosciuto» senza «sempre via HTTPS»: dopo 15 minuti una sola riprova dal primo modo (se l'UDP non risponde si
  torna al relay; la prossima riprova solo dopo un cambio di rete o un riavvio del servizio). Un giro completo dei modi
  senza handshake: il tentativo dopo dura 2 minuti in più. Dalla 2.10.2 il giro dei modi, la riaccensione quando il
  tunnel cade e la nuova prova quando l'accensione fallisce valgono sempre: «Riconnetti da solo» non c'è più (il valore
  `RiconnettiDaSolo` dei file di prima si ignora) e il servizio non si ferma mai da solo. Le attese e i tempi massimi
  del servizio e dell'icona contano su un orologio che non torna indietro (il contatore del sistema): l'ora di Windows
  spostata indietro non ferma i nuovi tentativi. L'età dell'handshake si conta con l'ora di Windows; un handshake più di
  un minuto «nel futuro» (ora di Windows tornata indietro) vale come vecchio. Codice: `src/MarshmelloVpn.Core/VpnRelay.cs`,
  `VpnRelayBridge.cs`, `VpnRelayRoute.cs` e `src/RdpManagerVpn/ClientSupervisor.cs`.
- **Il nome del server** (dopo la 2.10.0; regola uguale ad Android): il servizio lo risolve all'accensione, col tunnel
  spento, quindi sulla rete vera e mai nel tunnel (nemmeno con l'uscita da casa), e a WireGuard passa l'endpoint con
  l'IPv4. Ordine: il DNS della rete (al più 3 s); se non risolve, il DNS-over-HTTPS, `https://1.1.1.1/dns-query?name=…&type=A`
  (`accept: application/dns-json`) e `https://8.8.8.8/resolve?name=…&type=A` insieme, al più 3 s, solo record A,
  certificato controllato come sempre, proxy di sistema, nessun reindirizzamento, risposta al più 64 KB; se no l'ultimo
  IPv4 buono salvato per quel nome (`indirizzi-server.json`, sezione 3: si aggiorna a ogni risoluzione riuscita, anche
  quella del relay). Un indirizzo in 0.0.0.0/8, 127.0.0.0/8, 224.0.0.0/4 o 240.0.0.0/4 (così filtrano certi DNS) vale
  come nome non risolto, anche nella ricerca del relay. Dal DNS-over-HTTPS e dal file si accettano solo IPv4 pubblici, e
  solo quelli si salvano: un indirizzo privato (10/8, 100.64/10, 169.254/16, 172.16/12, 192.168/16) dal DNS della rete
  vale per quella volta (DNS interni), ma non sostituisce quello salvato (il portale di un albergo). Tutti i nomi del giro
  (pubblico, LAN, relay) si cercano insieme: l'accensione non ferma il servizio più di 7 s in tutto, così anche la
  richiesta di arresto aspetta al più questo. Una riga nel registro con la fonte («rete»,
  «DNS-over-HTTPS» o «IP salvato») quando indirizzo o fonte cambiano. Se non c'è niente: col relay si passa subito al
  relay (che va al proxy, se c'è, o al nome); senza, la VPN non si spegne: `stato.txt` dice `servernontrovato=1`,
  l'icona «Non trovo il server, riprovo…», e si riprova ogni 30 s e
  subito a ogni cambio di rete. Per il relay vale lo stesso: se la rete non risolve il suo nome (connessione diretta,
  senza proxy) il ponte va all'IP del DNS-over-HTTPS o a quello salvato. Codice: `src/MarshmelloVpn.Core/VpnServerResolver.cs`
  e `src/RdpManagerVpn/ClientSupervisor.cs`.
- **La riconferma** (dalla 2.8.0, per rdpm-sync 1.4.0, che toglie dalla rete i PC inattivi): l'icona richiede al server
  il profilo di questo PC con `POST /v1/vpn/devices` `{"name","publicKey","address"}` un minuto dopo il suo avvio e dopo
  ogni accensione della VPN, poi ogni 15 minuti (se non si può ancora, per esempio perché l'elenco dei PC non è ancora
  arrivato, si riguarda ogni 10 secondi, senza chiamate al server). Così un PC tolto per inattività o eliminato dalla plancia torna da solo
  (di solito con lo stesso indirizzo), e i cambi fatti dalla plancia arrivano al PC. La fa l'icona perché ha l'account
  (cifrato per l'utente); chiave pubblica e indirizzo li legge da `profilo-pubblico.txt` (sezione 3), scritto dal
  servizio: la chiave privata non esce mai da `vpn.conf`. Esiti:
  - `200`/`201` con un altro `address`: l'icona lo scrive in `indirizzo-nuovo.txt` (sezione 3); il servizio riscrive la
    sola riga `Address` di `vpn.conf` e riaccende il tunnel. Indirizzi accettati: `/32`,
    nella stessa `/24` di quello attuale, ultimo numero da 2 a 254;
  - solo un altro `name`: si salva (in `%LOCALAPPDATA%\RdpManagerVPN\riconferma.json`, il segno «PC dell'account» con
    chiave pubblica, server, utente e nome, e nel profilo dell'utente `vpn.json`) senza toccare il tunnel;
  - niente di diverso: niente;
  - `401 unauthorized`: un nuovo accesso e un solo nuovo tentativo (come ogni chiamata con il token);
  - `409` (`key_in_use`, `too_many_devices`, `network_full`), `503`, rete giù o risposta non valida: non si cambia niente
    e si riprova al giro dopo; la stessa riga nel registro non si ripete.

  Si riconferma solo un PC dell'account: uno che l'icona ha visto nell'elenco dei PC (`GET /v1/vpn/overview`) come PC
  dell'account (`deviceId` `dev-…`, `owner` = l'utente, stesso indirizzo, collegato insieme a questo tunnel), oppure uno
  il cui profilo dell'utente è nato dalla registrazione con la stessa chiave. Mai: senza account, con un profilo importato
  da file, o se l'elenco lo mostra messo a mano in `wg0.conf` (`deviceId` `wg-` + i primi 16 caratteri esadecimali
  minuscoli di SHA256 della chiave pubblica): il server lo prenderebbe per un PC nuovo. Dalla 2.10.2 l'elenco arriva solo
  con la VPN collegata, e un PC tolto dal server non si collega più: per questo l'ultimo elenco che lo mostra messo a mano
  si ricorda in `%LOCALAPPDATA%\RdpManagerVPN\messo-a-mano.txt` (la chiave pubblica; vale anche dopo un riavvio con la VPN
  giù), e un elenco che lo mostra fra i PC dell'account toglie il file.

  La riconferma non dipende dal tunnel: serve proprio quando il server ha tolto il PC e non risponde più a nessun modo
  (UDP, LAN, relay). Per questo la parte pubblica del profilo si pubblica anche col tunnel spento o che non parte (dal
  profilo su disco, al più ogni 30 s), e la chiamata HTTPS deve arrivare al server fuori dal tunnel: senza uscita da
  casa ci va da sola (il tunnel porta solo le reti del profilo); con l'uscita da casa il servizio tiene fuori dalle rotte
  l'IPv4 dell'endpoint (UDP o LAN) o quello del relay o del proxy (via HTTPS). Restano nel tunnel, e quindi passano solo
  quando il tunnel funziona o l'uscita è sospesa (45 s senza handshake la sospendono per 5 minuti): un indirizzo
  dell'account su un altro host rispetto all'endpoint, o dentro le reti del profilo; un proxy di sistema in UDP o LAN;
  server DNS raggiungibili solo dal tunnel. Le righe vanno in
  `servizio.log` con il prefisso `Icona:`. Codice: `src/MarshmelloVpn.Core/VpnReconfirm.cs`,
  `src/RdpManagerVpn/VpnReconfirmer.cs` (icona) e `ProfileAddressUpdater.cs` (servizio).

  **Il controllo dell'elenco** (dalla 2.10.2): con la riconferma, un minuto dopo l'avvio dell'icona e poi ogni 15 minuti,
  l'icona legge i PC dell'account con `GET /v1/vpn/devices` (token `Bearer`; risposta: un elenco di
  `{"name","address","publicKey","createdUtc"}`, di cui conta solo `publicKey`) e guarda se la chiave pubblica di
  `profilo-pubblico.txt` c'è ancora. Si fa solo quando si sa che il PC non è messo a mano in `wg0.conf`: dall'elenco di
  tutti i PC (`GET /v1/vpn/overview`, solo con la VPN collegata) o, senza elenco, da `messo-a-mano.txt` e dal segno «PC
  dell'account» (o dal profilo nato dalla registrazione con la stessa chiave). Se non si sa, aspetta, senza chiedere
  niente al server. Se la chiave manca e il PC è dell'account (stesse regole della riconferma),
  una riga nel registro e la riconferma parte subito, senza aspettare il suo giro. Il controllo si fa subito anche quando
  in `stato.txt` compare `nonaccettato=1` (sotto). Se il servizio dice `nonaccettato=1` e la riconferma non può
  rimettere il PC (nessun account, password salvata che non vale più, PC che non risulta dell'account), l'icona mostra
  una volta sola «Questo PC non è più nella rete: accedi di nuovo per rimetterlo», con il pulsante «Accedi…» che apre la
  plancia sull'accesso; torna a poterlo mostrare solo dopo che la VPN ha funzionato di nuovo. Errori del server o della
  rete: una riga nel registro (non ripetuta) e si riprova al giro dopo. Il servizio da solo non chiede niente al server:
  senza icona non ci sono controlli. Codice: `src/RdpManagerVpn/VpnReconfirmer.cs`, `NetworkBackend.cs`,
  `src/MarshmelloVpn.Core/VpnDashboardClient.cs`.
- **File a pezzi** (dalla 2.9.0, per rdpm-sync 1.4.0). Invio: `POST /v1/vpn/files/uploads` `{"to","name","size"}` →
  `201 {"id","partSize","parts"}`, poi i pezzi con `PUT /v1/vpn/files/uploads/{id}/parts/{n}` (corpo: i byte del pezzo;
  intestazione `X-Part-Sha256`: SHA-256 del pezzo in esadecimale minuscolo; risposta `204`), 4 alla volta (da 1 a 8:
  «Pezzi in parallelo» nel menu dell'icona, `PezziInParallelo` in `impostazioni.json`). Pausa: niente pezzi nuovi, quelli in
  viaggio si interrompono. Ripresa: `GET /v1/vpn/files/uploads/{id}` →
  `{"id","to","name","size","partSize","parts","state","createdUtc","received"}` e si mandano solo i pezzi mancanti (con
  `state` `ready` sono tutti: si chiama solo `complete`). Fine: `POST /v1/vpn/files/uploads/{id}/complete`, che sul server
  calcola l'impronta di tutto il file: tempo massimo 30 minuti, e se la connessione cade si richiama (un `complete`
  ripetuto aspetta il primo e risponde `201`). Solo `409 parts_missing` fa rimandare i pezzi che mancano (al più tre
  volte); `409 upload_closed` su un pezzo vuol dire che il caricamento è già completo: niente altri pezzi, si chiama
  `complete`. Prima di `complete` lo stato salvato segna `Completing`: da lì un `404 upload_not_found` vuol dire che il
  destinatario l'ha già ritirato o rifiutato, e invece di ricominciare si dice «probabilmente l'ha già ricevuto». Annulla:
  `DELETE /v1/vpn/files/uploads/{id}`, anche lui con 30 minuti (aspetta un `complete` in corso); `409 upload_closed` = il
  file è già pronto e lo può rifiutare solo il destinatario (si dice); se la richiesta non arriva, si dice che il file
  potrebbe arrivare lo stesso. Ricezione:
  `GET /v1/vpn/files/{id}/content` con `Range: bytes=a-b` (risposta `206` con `Content-Range`; intestazioni `X-File-Name`
  e `X-File-Sha256`), 4 parti da 8 MB alla volta, scritte al loro posto in `<nome>.part` nella cartella dei ricevuti. Alla
  fine lo SHA-256 del file si confronta con `X-File-Sha256`: uguale, il file prende il suo nome (regole di sempre per i
  doppioni) e si chiama `POST /v1/vpn/files/{id}/done`; diverso, si riscarica tutto una volta, poi «File arrivato rovinato»
  senza `done` (il file resta sul server fino alla scadenza). Senza `X-File-Sha256` (file arrivati sul server prima della
  1.4.0) l'impronta non si calcola né si confronta. Annulla in ricezione: `POST /v1/vpn/files/{id}/reject`. Nessuna
  domanda: ogni file dell'elenco `GET /v1/vpn/files` (l'icona lo chiede ogni 5 secondi, nella sessione dell'utente e mai
  come SYSTEM) si scarica da solo nella cartella dei ricevuti, e alla fine c'è un solo avviso. Una ricezione fermata da
  un errore che non si riprova (un `4xx`, il disco) riparte da sola dopo 1, 2, 4 e 8 minuti, poi ogni 15; l'avviso
  dell'errore si dà solo la prima volta.
  Un file lo riceve una sola app per PC (regola comune con RdpManager per Windows):
  - prima di riceverlo, l'app apre in esclusiva `%LOCALAPPDATA%\RdpManagerVPN\ricezioni\<id>.lock` (OpenOrCreate,
    FileShare.None, DeleteOnClose; la cartella si crea se serve). `<id>` è l'id del server se ha solo `[A-Za-z0-9_-]`,
    altrimenti lo SHA-256 dei suoi byte UTF-8 in esadecimale;
  - se il file è in uso (violazione di condivisione) lo sta ricevendo l'altra app: quel giro si salta senza avvisi;
  - il lucchetto si tiene per scaricamento, rinomina e `done` / `accept`, e si rilascia in pausa. Se l'app si chiude
    o si blocca, lo rilascia Windows;
  - un `404` prima del primo byte (o dopo aver aspettato l'altra app) toglie il file dall'elenco senza avvisi: l'ha
    ritirato l'altra app;
  - i testi (`.mvpn.txt`) non hanno il lucchetto: li ritira con `accept` la prima app che ci arriva, e per l'altra un
    `404` sull'`accept` di un testo sparisce senza avvisi.
  Errori: rete, `5xx` (non `507`), `408`, `429` (non `too_many_files`) e `422 part_corrupt` si riprovano da soli con attese
  di 1, 2, 4… secondi fino a un minuto, senza fine finché l'utente non mette in pausa o annulla; `507 server_full`,
  `429 too_many_files` e gli altri `4xx` (`recipient_not_found`, `part_size`, `invalid_part`, `part_sha_missing`…) fermano
  il trasferimento con il `message` del server; `404 upload_not_found` prima di `complete` (scaduto sul server) fa
  ricominciare da capo una volta sola, dicendolo. Il file da inviare cambiato sul disco (grandezza o data) fa annullare
  (`DELETE`), dicendolo. Server vecchio (una rotta che non conosce risponde `404` senza corpo JSON, o `405`): sulla
  creazione → la rotta di prima (`POST /v1/vpn/files?to=&name=`, un'unica richiesta, senza pausa né pezzi); sul primo
  `/content` → `POST /v1/vpn/files/{id}/accept`. Un `404` col suo codice JSON viene da un server nuovo e si dice
  all'utente, senza ripiego. Dal lato del client nessun limite di grandezza e
  nessun tempo massimo per tutto il file (10 minuti per ogni pezzo, poi si riprova). Un trasferimento resta del suo
  account: con un altro account, o senza accesso, si ferma finché non si torna a quello. I testi («Invia testo») e i
  comandi fra i dispositivi restano sulla rotta di prima. Codice: `src/MarshmelloVpn.Core/VpnFileParts.cs` (chiamate),
  `VpnTransfers.cs` (invio, ricezione, stato) e `src/RdpManagerVpn/TransfersForm.cs` (l'elenco «Trasferimenti»).
- Le prove usano un server finto con le stesse risposte (`tests/MarshmelloVpn.Tests/FakeSyncServer.cs`, con i file in
  `FakeSyncServer.Files.cs`).

## 2. File di configurazione `.rdpmconfig`

JSON leggibile (commenti `//` e virgole finali ammessi, BOM accettato). Lo prepara chi gestisce il server (in RdpManager:
`scripts/new-client-config.ps1` o `rdpm-sync export-client-config`). Le chiavi che cominciano con `_` sono commenti.
Contiene segreti (codice di registrazione, a volte una password): non va pubblicato. Parser: `src/MarshmelloVpn.Core/RdpmConfigFile.cs`.

| Campo | Obbligatorio | Significato |
|---|---|---|
| `formato` | no | se c'è deve valere `"rdpmconfig"` |
| `versione` | no | intero; oggi `1` (una versione più nuova viene rifiutata con «aggiorna marshmelloVPN») |
| `server.url` | sì con `richiediChiaveAlServer` (o `urlInterno`) | indirizzo pubblico HTTPS del server (`https://vpn.example.com:8443`) |
| `server.urlInterno` | no | indirizzo del server dentro la VPN o in LAN (`http://10.66.0.1:8787`), provato se il primo non risponde |
| `server.codiceRegistrazione` | no | codice per `POST /v1/register` |
| `account.utente`, `account.password` | no (o tutti e due o nessuno) | account esistente; senza, il PC se ne crea uno suo (`pc-<nome>`) con password casuale |
| `vpn.endpoint` | sì | `nome-o-IP:porta` del server WireGuard |
| `vpn.chiavePubblicaServer` | sì | chiave pubblica WireGuard del server (44 caratteri base64) |
| `vpn.rete` | no | rete della VPN, predefinita `10.66.0.0/24` |
| `vpn.allowedIPs` | no | reti instradate nel tunnel (predefinita: `vpn.rete`) |
| `vpn.dns` | no | uno o più IP separati da virgole |
| `vpn.keepalive` | no | secondi (0–65535), predefinito 25 |
| `vpn.richiediChiaveAlServer` | no | `true` = la chiave privata nasce sul PC e il server assegna l'indirizzo (modo normale) |
| `vpn.indirizzo` | no | indirizzo del PC (CIDR), solo senza richiesta automatica |

Per marshmelloVPN la sezione `vpn` è obbligatoria (un file senza viene rifiutato senza modificare niente). Un file con
errori viene rifiutato per intero con l'elenco di tutti i problemi. Al posto del JSON si può dare un normale `.conf` WireGuard.

Esempi (finti), letti anche dalle prove (`DocsContractTests`):

- [`tests/fixtures/esempio-codice.rdpmconfig`](../tests/fixtures/esempio-codice.rdpmconfig): solo codice di registrazione,
  il PC si crea il suo account;
- [`tests/fixtures/esempio-account.rdpmconfig`](../tests/fixtures/esempio-account.rdpmconfig): con un account esistente.

```json
{
  "formato": "rdpmconfig",
  "versione": 1,
  "server": { "url": "https://vpn.example.com:8443", "urlInterno": "http://10.66.0.1:8787", "codiceRegistrazione": "..." },
  "vpn": { "endpoint": "vpn.example.com:51820", "chiavePubblicaServer": "<44 caratteri>", "richiediChiaveAlServer": true }
}
```

## 3. Come capire se marshmelloVPN è installata e collegata

Questi nomi non cambiano dalla 1.x (quando il client stava nel repository RdpManager):

| Cosa | Valore |
|---|---|
| Servizio Windows | `RdpManagerVpnClient` (nome visualizzato «marshmelloVPN»; `RdpManagerVpn.exe --servizio`, account SYSTEM, avvio automatico). Gli utenti possono leggerne lo stato, avviarlo e fermarlo. |
| Programma | `RdpManagerVpn.exe` nella cartella d'installazione (`{autopf}\RdpManager VPN`, di solito `C:\Program Files\RdpManager VPN`) |
| Chiave di disinstallazione | `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}_is1` (vista a 64 bit), con `InstallLocation` (cartella, con la barra finale) e `DisplayVersion` (per esempio `2.0.0`) |
| Profilo del tunnel | `%ProgramData%\RdpManagerVPN\vpn.conf`, leggibile **solo** da SYSTEM e amministratori (contiene la chiave privata). Formato .conf di WireGuard; nella sezione `[Peer]` anche le chiavi facoltative `LanEndpoint` (IP:porta del server nella sua LAN) e `Relay` (`wss://…` del collegamento via HTTPS; se manca o non è valido: `wss://<host dell'endpoint>:8443/v1/vpn/relay`. Un `Relay` sbagliato non rende mai invalido il profilo: si ignora, con un avviso nel registro del servizio). Dalla 2.8.0 il servizio può riscriverne la sola riga `Address` (riconferma, sezione 1) |
| Impostazioni | `%ProgramData%\RdpManagerVPN\impostazioni.json` (`AvviaConWindows`, `UscitaDaCasa`, `SempreViaHttps`: «Collegamento sempre via HTTPS» invece di automatico; dalla 2.9.0 `PezziInParallelo`: da 1 a 8, predefinito 4). `RiconnettiDaSolo`, nei file di prima della 2.10.2, si ignora senza errori e sparisce al primo salvataggio |
| Segno «acceso dall'utente» | `%ProgramData%\RdpManagerVPN\acceso-dall-utente.txt` (dalla 2.10.2): righe `avvio-windows=<ora UTC di partenza di Windows, ISO 8601>`, `da-avvio-ms=<millisecondi dall'avvio>` e, se si legge, `numero-avvio=<BootId>`. Lo scrive il servizio quando parte con `--manuale` («Connetti») e lo toglie quando lo si ferma (STOP: «Disconnetti», l'installazione, `sc stop`) o si spegne Windows; permessi come `profilo-pubblico.txt`, e vale solo se lo possono scrivere soltanto SYSTEM e amministratori. All'avvio del servizio senza `--manuale` (aggiornamento, riavvio dopo un errore) un segno dello stesso avvio di Windows vale come `--manuale`: la VPN torna accesa anche con «Avvia con Windows» spento. Stesso avvio: tempo dall'avvio non minore di quello scritto e stesso `numero-avvio` (se c'è in tutti e due), altrimenti ora di partenza entro 30 s. Dopo il riavvio del PC si cancella e conta di nuovo «Avvia con Windows» |
| Trasferimenti di file | `%LOCALAPPDATA%\RdpManagerVPN\trasferimenti\<id>.json` (dalla 2.9.0, per utente): un file per ogni trasferimento a metà. Invio: percorso, grandezza e data del file e id del caricamento sul server; ricezione: id del file, cartella e file parziale. Anche se è in pausa (dopo un riavvio resta in pausa; gli altri ripartono da soli). Si cancella alla fine o con «Annulla». In ricezione, accanto al file parziale `<nome>.part`, c'è `<nome>.part.stato.json` con i pezzi già arrivati e l'impronta attesa |
| Indirizzo del server nella sua rete | `%ProgramData%\RdpManagerVPN\endpoint-lan.txt`: una riga `IP:porta` (IPv4), quella che il server pubblica adesso in `lanEndpoint`. Lo scrive l'icona quando legge l'elenco dei PC (solo se cambia; lo toglie se il server non lo pubblica più) e lo legge il servizio: vale al posto del `LanEndpoint` di `vpn.conf`, che non si riscrive. Se cambia mentre il tunnel è acceso e il PC è nella rete del server, il servizio riaccende il tunnel con l'indirizzo nuovo. Assente, illeggibile o non valido: vale `vpn.conf`. Un valore sbagliato non è un rischio: WireGuard riconosce il server dalla chiave, e se lì non risponde nessuno dopo 20 secondi si passa all'endpoint pubblico |
| Parte pubblica del profilo | `%ProgramData%\RdpManagerVPN\profilo-pubblico.txt` (dalla 2.8.0): due righe `chiave=<chiave pubblica>` e `indirizzo=<Address>` del profilo acceso. Lo scrive il servizio (file temporaneo e poi al suo posto) con permessi propri: SYSTEM e amministratori tutto, gli utenti solo lettura; si riscrive quando cambia e la prima volta dopo l'avvio del servizio. Vale il profilo del tunnel acceso; col tunnel spento, o che non parte, quello di `vpn.conf` (riletto al più ogni 30 s). L'icona lo usa per la riconferma solo se proprietario e permessi di scrittura sono soltanto di SYSTEM e amministratori (la cartella lascia modificare gli utenti): altrimenti non riconferma |
| Indirizzo nuovo dalla riconferma | `%ProgramData%\RdpManagerVPN\indirizzo-nuovo.txt` (dalla 2.8.0): tre righe `chiave=`, `da=` e `a=` (indirizzi con `/32`). Lo scrive l'icona quando il server dà a questo PC un altro indirizzo; il servizio lo legge e lo toglie al passo dopo, e riscrive la riga `Address` di `vpn.conf` solo se la chiave è quella del profilo, `da` è l'indirizzo che ha adesso e `a` è nella stessa `/24` (ultimo numero 2-254). Altrimenti lo ignora, con una riga nel registro (una sola per richiesta). Non contiene segreti; un valore sbagliato al massimo cambia l'indirizzo di questo PC nella rete della VPN, e la riconferma dopo lo rimette a posto |
| Indirizzi del server | `%ProgramData%\RdpManagerVPN\indirizzi-server.json` (dopo la 2.10.0): `{"<nome>":"<IPv4>"}`, l'ultimo indirizzo pubblico buono di ogni nome del server (minuscolo, senza il punto finale). Lo scrive il servizio a ogni risoluzione riuscita che cambia l'indirizzo, come `profilo-pubblico.txt` (file temporaneo col nome unico, scritto fino al disco e poi al suo posto) ma con permessi solo per SYSTEM e amministratori, senza lettura per gli utenti; il servizio lo legge solo se lo possono cambiare soltanto SYSTEM e amministratori (nella cartella gli utenti possono creare file: un indirizzo loro porterebbe l'endpoint e la rotta fuori dal tunnel dove vogliono). Lo usa solo quando né la rete né il DNS-over-HTTPS risolvono il nome. Rovinato, assente, non protetto o più grande di 64 KB: come vuoto. WireGuard riconosce comunque il server dalla chiave |
| Registro del servizio | `%ProgramData%\RdpManagerVPN\servizio.log`; oltre 5 MB diventa `servizio.log.1` (il vecchio si sovrascrive) e si riparte da un file nuovo |
| Avvio dell'icona | `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`, valore `RdpManagerVPN` = `"...\RdpManagerVpn.exe" --avvio-automatico` |
| Adattatore di rete | `RdpManagerVPN` (wireguard-nt) |

### `%ProgramData%\RdpManagerVPN\stato.txt`

Lo scrive il servizio ogni 2 secondi mentre il tunnel è acceso e lo cancella quando si ferma. È **leggibile da tutti gli
utenti** (la cartella eredita la lettura per Utenti, e l'installazione dà loro anche la modifica per le impostazioni).
Righe `chiave=valore`, una per riga, separate da `\n`:

| Chiave | Valore |
|---|---|
| `handshake` | ultimo handshake col server, FILETIME UTC (intero, centinaia di nanosecondi dal 1601-01-01); `0` = mai |
| `tx` | byte inviati |
| `rx` | byte ricevuti |
| `aggiornato` | quando il servizio ha scritto il file, FILETIME UTC |
| `avviato` | quando il servizio ha acceso il tunnel, FILETIME UTC (può mancare nei file delle versioni vecchie) |
| `viahttps` | `1` quando il tunnel passa dal collegamento via HTTPS; manca altrimenti (e nei file delle versioni vecchie) |
| `servernontrovato` | `1` (dopo la 2.10.0) quando il tunnel è spento perché il nome del server non si risolve in nessun modo e il servizio riprova da solo (con `handshake=0`); manca altrimenti |
| `nonaccettato` | `1` (dalla 2.10.2) dopo un tentativo col relay finito senza handshake mentre il collegamento via HTTPS era aperto: il server risponde ma WireGuard non accetta questo PC (di solito tolto dalla rete). Una riga nel registro del servizio; resta fino al prossimo handshake. Manca altrimenti |

Esempio: [`tests/fixtures/esempio-stato.txt`](../tests/fixtures/esempio-stato.txt). Lettura consigliata: collegata se il
servizio è in esecuzione, `handshake` ≠ 0 e più recente di 5 minuti (WireGuard rinnova l'handshake circa ogni 2 minuti con
keepalive 25 s); file assente = tunnel spento. Le chiavi sconosciute vanno ignorate (se ne potranno aggiungere, sempre con valori interi). Parser:
`VpnStatus.Parse` in `src/MarshmelloVpn.Tunnel/WireGuardNtStructs.cs`.

## 4. Importazione del tunnel integrato di RdpManager (`/MIGRA=1`)

`RdpManagerVPN-Setup.exe /MIGRA=1` (si può aggiungere `/SILENT /SUPPRESSMSGBOXES /NORESTART`) installa file e servizio senza
avviarlo e poi esegue `RdpManagerVpn.exe --importa-rdpmanager` (amministratore o SYSTEM). In ordine:

1. se `%ProgramData%\RdpManagerVPN\vpn.conf` c'è già (marshmelloVPN già configurata): ferma e cancella il servizio
   `RdpManagerVpn`, cancella i vecchi file, avvia `RdpManagerVpnClient`. Fine;
2. altrimenti, se c'è `%ProgramData%\RdpManager\vpn\RdpManager.conf`: lo copia **così com'è** (anche `LanEndpoint`) in
   `%ProgramData%\RdpManagerVPN\vpn.conf` con permessi solo per SYSTEM e amministratori;
3. guarda se il tunnel di RdpManager è **sano**: `RdpManagerVpn` acceso e un handshake da meno di 5 minuti nel suo
   `%ProgramData%\RdpManager\vpn\stato.txt` (la regola di RdpManager per decidere il passaggio). Se è appena ripartito
   (RdpManager lo riavvia con `--migra` subito prima, e fermandosi cancella `stato.txt`), cioè stato assente o senza
   handshake con `avviato` da meno di 30 secondi, aspetta il suo primo handshake fino a 30 secondi dall'accensione; ancora
   niente: non sano. Poi ferma `RdpManagerVpn` e aspetta che sia fermo; **solo dopo** avvia `RdpManagerVpnClient`;
4. aspetta un handshake in `stato.txt`, in UDP o via HTTPS (`viahttps=1`): fino a 30 secondi e, se non arriva, dalla 2.10.2
   fino a 60 secondi in tutto, mentre il servizio prova il giro dei modi fino al relay (dove l'UDP è bloccato l'handshake
   arriva da lì);
5. riuscito: cancella il servizio `RdpManagerVpn`, `RdpManager.conf`, `installato.sha256`, `stato.txt` e
   `ingresso\RdpManager.conf` di `%ProgramData%\RdpManager\vpn`, scrive `migrato.txt`;
6. nessun handshake col tunnel di RdpManager **sano**: ferma `RdpManagerVpnClient`, toglie il `vpn.conf` copiato (così non
   riparte da solo al riavvio), riavvia `RdpManagerVpn`, scrive `migrazione-fallita.txt`;
7. nessun handshake col tunnel di RdpManager **non sano** (dalla 2.10.2; RdpManager fa il passaggio anche dopo 24 ore di
   tunnel non sano, cioè proprio dove l'UDP è bloccato o il DNS filtra il nome): non si torna a una configurazione che non
   funziona. Si tiene marshmelloVPN accesa, che riprova da sola (relay, DNS-over-HTTPS, riconferma), e si fa come al passo
   5, con `migrato.txt` che dice `motivo=importata senza handshake: …` e la riga «importata senza handshake: riprovo da
   sola» nel registro. Gli errori prima dell'attesa (profilo che non si legge o non si copia, servizio che non si ferma o
   non parte) tornano sempre indietro come al passo 6, e `RdpManagerVpn` si riavvia solo se era acceso.

I due tunnel non sono mai accesi insieme. Codice di uscita del comando: `0` riuscito (anche senza handshake, passo 7) o già
a posto, `1` non riuscito (stato di prima ripristinato), `3` niente da importare, `5` senza diritti di amministratore.

Esito in `%ProgramData%\RdpManagerVPN\` (ogni tentativo cancella l'esito precedente), righe `chiave=valore` con `\r\n`:

```
esito=riuscita            (oppure: non riuscita)
quando=2026-12-01T09:00:12Z
motivo=Tunnel di RdpManager importato: marshmelloVPN è collegata.
```

`migrato.txt` = riuscita (o già configurata), `migrazione-fallita.txt` = non riuscita, con il motivo. Dopo una migrazione
riuscita RdpManager **non deve** ricreare il suo servizio `RdpManagerVpn`.

## 5. Aggiornamenti

Release su [github.com/niko9090/marshmelloVPN/releases](https://github.com/niko9090/marshmelloVPN/releases), tag `vX.Y.Z`,
con due allegati: `RdpManagerVPN-Setup.exe` (installer generico) e `SHA256SUMS.txt` (righe `<sha256>  <nome>`). L'icona legge
`https://api.github.com/repos/niko9090/marshmelloVPN/releases/latest` all'avvio e ogni ora (e di nuovo subito prima di
installare, per prendere sempre l'ultima); un installer il cui SHA256
non coincide con `SHA256SUMS.txt` non viene mai avviato.

**Senza domande (dalla 2.9.0).** L'installazione la fa il servizio (SYSTEM): niente UAC, niente finestre. Quando il
controllo automatico trova una versione nuova, l'icona scrive `%ProgramData%\RdpManagerVPN\aggiorna-richiesta.txt`, la
stessa richiesta dell'aggiornamento chiesto da un altro dispositivo: riga 1 l'istante UTC (ISO 8601), riga 2 chi chiede
(`@automatico`, `@installa-adesso` per «Installa adesso», o il nome del dispositivo). Il servizio la legge al giro dei 2
secondi, la cancella, riguarda l'ultima release, scarica l'installer nella cartella del programma, lo verifica con
`SHA256SUMS.txt` e lo avvia con `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`; scrive i passi in `aggiornamento-stato.txt`
(`fase|percento|versione|testo`) e, se non riesce, il perché in `aggiornamento-fallito.txt` (l'icona guarda solo quelli
scritti dopo la sua richiesta). Il servizio nuovo riapre l'icona negli utenti collegati, che dice solo «aggiornata alla
X». Regole dell'automatico: solo con il servizio acceso (non accende la VPN da sé), mai con un trasferimento di file in
corso (aspetta che finisca; vale anche per «Installa adesso» e per la richiesta da un altro dispositivo), al massimo un
tentativo al giorno (`%LOCALAPPDATA%\RdpManagerVPN\aggiornamento-automatico.txt`; un tentativo verso una versione che ora
gira non conta), nessun fumetto e nessuna finestra se non riesce. Una richiesta non letta entro 90 secondi viene tolta.
«Installa adesso» accende il servizio se è fermo. Senza servizio, con un servizio di prima della 2.6.0 (versione letta
dal suo eseguibile) o se la richiesta non viene letta, resta il percorso di prima: fumetto «È disponibile…» e installer
avviato come amministratore (UAC). Codice: `src/RdpManagerVpn/LocalUpdate.cs` (regole e lettura dei file del servizio),
`ServiceUpdater.cs` (servizio), `TrayApp.cs`.

**Il servizio durante l'installazione (dalla 2.10.2).** Prima di sostituire i file l'installer guarda se
`RdpManagerVpnClient` è acceso, lo ferma con `sc stop` e aspetta che risulti davvero fermo (`STOPPED`), al più 90
secondi; se non si ferma, l'installazione si annulla senza toccare niente (il servizio non si uccide mai: Windows lo
riavvierebbe mentre i file cambiano). Poi chiude le icone solo nelle sessioni degli utenti (`taskkill /F /FI "SESSION ne 0"`).
Alla fine `--installa-servizio` riavvia il servizio, con `--manuale` se prima era acceso (così il segno «acceso
dall'utente» resta); un comando `sc` che non riesce va in `servizio.log` (prefisso `Installazione:`) e il servizio si
avvia lo stesso. Se l'installazione non arriva in fondo (annullata, errore, file che non si scrivono), l'installer
rimette il servizio come era: lo riavvia con `--manuale` se l'aveva fermato, scrive in `riapri-icone.txt` la richiesta
`ripristino` (riga 1 l'istante UTC, riga 2 `ripristino`) così il servizio riapre l'icona in tutte le sessioni con
`--riapri` (nessuna finestra, nessun fumetto), e la riapre subito anche nella sessione di chi installa. Codice:
`installer/servizio.iss`, `installer/RdpManagerVpn.iss`, `src/RdpManagerVpn/Program.cs`, `ServiceUpdater.cs`.
