# Novità di marshmelloVPN

## Non pubblicata

**L'elenco dei PC non passa più dal proxy di Windows**
- Con un proxy impostato in Windows (succede in azienda) l'elenco dei PC non passava dalla VPN. Adesso dall'indirizzo
  interno della VPN si va sempre diretti, senza proxy.
- Se da quell'indirizzo il server risponde «accesso non valido», conta come «il server non riconosce la VPN»: niente
  elenco e niente nuovo accesso da lì.

## 2.10.2

**«Riconnetti da solo» non c'è più: la VPN accesa si rimette sempre in piedi da sola**
- La voce è sparita dal menu dell'icona. Con la spunta tolta succedevano cose che nessuno voleva: un'accensione fallita
  (rete non ancora pronta all'avvio) spegneva il servizio, un cambio di rete non riaccendeva il tunnel, e al lavoro con
  WireGuard bloccato la VPN restava sul primo modo invece di passare al collegamento via HTTPS.
- Adesso, finché la VPN è accesa, ogni errore si riprova, il cambio di rete la riaccende, il giro dei modi arriva fino
  al relay. Per non avere la VPN c'è «Disconnetti».
- Chi aveva tolto la spunta non deve fare niente: il valore vecchio nelle impostazioni si ignora, senza errori, e sparisce
  al primo salvataggio.

**Accesa con «Connetti» resta accesa anche dopo un aggiornamento**
- Con «Avvia con Windows» spento, dopo un aggiornamento o dopo un riavvio del servizio fatto da Windows (per un errore)
  la VPN accesa a mano restava spenta. Adesso il servizio si ricorda che l'avevi accesa tu, finché il PC resta acceso.
- Al riavvio del PC conta di nuovo «Avvia con Windows», come prima. «Disconnetti» toglie il ricordo.

**Un aggiornamento che non va in fondo non lascia più la VPN spenta**
- Prima di sostituire i file l'installazione aspetta che il servizio sia fermo davvero (fino a un minuto e mezzo) e chiude
  solo le icone: il servizio non lo uccide più. Se non si ferma, l'aggiornamento si annulla e resta tutto com'era.
- Se l'installazione si interrompe a metà (file bloccato, errore, annullata), il servizio torna acceso com'era e l'icona
  si riapre da sola in tutti gli utenti collegati, senza fumetti.
- Se un passo dell'installazione del servizio non riesce, il motivo va nel registro e il servizio si avvia lo stesso:
  prima l'aggiornamento si fermava lì e la VPN restava spenta.

**PC tolto dal server: torna da solo, o te lo dice**
- All'avvio e poi ogni 15 minuti l'icona guarda se questo PC c'è ancora fra i PC del tuo account. Se il server l'ha tolto
  (inattivo da troppo, o eliminato dalla plancia), lo rimette subito, di solito con lo stesso indirizzo.
- Quando il collegamento via HTTPS arriva al server ma il server non accetta più il PC, il servizio lo scrive nel
  registro e l'icona controlla subito, senza aspettare il giro dei 15 minuti.
- Se rimetterlo non si può (nessun account, password cambiata), l'icona lo dice una volta: «Questo PC non è più nella
  rete: accedi di nuovo per rimetterlo», con il pulsante «Accedi…».

**Uscita da casa: si riprova da sola**
- Se il server non fa uscire il traffico su Internet, l'uscita da casa si spegne come prima, ma adesso si riprova dopo
  30 minuti e subito a ogni cambio di rete. Prima restava spenta finché non si toglieva e rimetteva la spunta.

**Il passaggio da RdpManager funziona anche dove WireGuard è bloccato**
- RdpManager passa a marshmelloVPN anche quando il suo tunnel non funziona da 24 ore, cioè proprio dove l'UDP è bloccato
  o il DNS filtra il nome del server. Prima l'importazione voleva un contatto col server via UDP entro 30 secondi, e lì
  non arrivava mai: tornava indietro, al tunnel che non funzionava.
- Adesso, se l'UDP non risponde, l'importazione aspetta fino a un minuto mentre marshmelloVPN prova il collegamento via
  HTTPS, e un contatto arrivato da lì vale.
- Se non risponde niente ma il tunnel di prima non funzionava già, marshmelloVPN resta (con il collegamento via HTTPS, il
  DNS-over-HTTPS e la riconferma riprova da sola) e nel registro c'è «importata senza handshake: riprovo da sola». Si
  torna al tunnel di RdpManager solo se quello funzionava.

**L'elenco dei PC si vede solo con la VPN accesa**
- Con la VPN spenta la plancia vedeva lo stesso gli altri PC della rete «in linea»: l'elenco arrivava dal server via
  Internet, a chiunque avesse un account. Adesso si legge solo dentro la VPN, dall'indirizzo interno del server.
- A VPN spenta, al posto dell'elenco c'è «L'elenco dei PC si vede solo con la VPN accesa: premi «Connetti».». Il
  riepilogo in cima resta vuoto e gli avvisi dei PC seguiti non scattano. Appena la VPN si collega, l'elenco torna da solo.
- «Amministrazione» apre la plancia web dall'indirizzo interno, quindi si preme solo con la VPN accesa («Si apre solo con
  la VPN accesa»).
- Accesso, «Cambia utente…», invio dei file e indirizzo del server in casa funzionano come prima, anche a VPN spenta.
  Funziona già con il server di oggi; con il server nuovo (rdpm-sync 1.6.0) l'elenco da Internet non c'è più.

**L'ora di Windows che salta indietro non blocca più la VPN**
- Se l'orologio del PC tornava indietro (sincronizzazione, batteria dell'orologio scarica), le attese fra un tentativo e
  l'altro duravano ore. Adesso si contano con un orologio che non torna mai indietro.
- Un ultimo contatto col server che risulta «nel futuro» vale come vecchio, e il tunnel si riaccende invece di sembrare
  collegato.

## 2.10.1

**Un DNS che non risponde non spegne più la VPN**
- Al lavoro il nome del server a volte non si risolve (il DNS aziendale lo filtra, o non risponde). Prima la VPN
  restava giù: riprovava ogni 15 secondi sempre allo stesso modo, senza mai passare al collegamento via HTTPS, e senza
  «Riconnetti da solo» si spegneva del tutto.
- Adesso il nome si cerca sulla rete vera, mai dentro il tunnel. Se la rete non lo trova si chiede al DNS-over-HTTPS
  (1.1.1.1 e 8.8.8.8 insieme, al più 3 secondi). Se non risponde neanche quello si usa l'ultimo indirizzo buono, che
  marshmelloVPN si salva a ogni volta che il nome si trova.
- Se non c'è proprio niente, con il collegamento via HTTPS disponibile si passa subito a quello. Altrimenti la VPN resta
  accesa in attesa («Non trovo il server, riprovo…») e riprova ogni 30 secondi e a ogni cambio di rete.
- Nel registro del servizio c'è una riga con l'indirizzo trovato e da dove viene: «rete», «DNS-over-HTTPS» o «IP salvato».
- L'indirizzo salvato lo possono scrivere solo il servizio e gli amministratori, e si salvano solo indirizzi pubblici: il
  portale di un albergo non lo sostituisce. La ricerca, anche quando niente risponde, non ferma il servizio più di 7 secondi.

## 2.10.0

**Amministrazione dalla plancia**
- Nella plancia c'è il pulsante «Amministrazione», accanto ad «Aggiorna»: apre nel browser la plancia web del server
  con l'accesso già fatto, con lo stesso account di marshmelloVPN. Da lì si modificano i PC, l'IP fisso, la scadenza e
  le password, come sempre (chi non è amministratore modifica solo i suoi PC). Serve il server rdpm-sync 1.5.0.
- Con un server più vecchio si apre la pagina di accesso della plancia web, con utente e password. Se il server non
  risponde lo dice e non apre niente. Senza account il pulsante è spento.

**File ricevuti senza nessuna domanda**
- Un file mandato da un altro dispositivo del tuo account si scarica da solo appena è sul server, anche a plancia
  chiusa: basta l'icona. Va nella cartella dei file ricevuti scelta nel menu dell'icona, altrimenti in «Download». Se
  c'è già un file con lo stesso nome, il nuovo diventa «nome (1)», «nome (2)»…: non si sovrascrive niente.
- Alla fine c'è un solo avviso di Windows, «Ricevuto «nome» da PC», con il percorso, e un clic apre la cartella col file
  selezionato. Prima, per i file da 50 MB in su, c'era anche un avviso alla partenza.
- Niente più domande. La voce «Chiedi prima di salvare i file in arrivo» non c'è più, e con lei la finestra Accetta /
  Rifiuta / Più tardi. Anche con RdpManager aperto con lo stesso account marshmelloVPN non lascia più i file a lui:
  prima RdpManager chiedeva Accetta o Rifiuta (e, se era bloccato, non li scaricava nessuno).
- Se una ricezione si ferma per un errore (il server la rifiuta, il disco non scrive), riparte da sola dopo un minuto,
  poi con attese più lunghe fino a 15 minuti: non serve più «Riprendi». L'avviso dell'errore arriva una volta sola.
  L'elenco «Trasferimenti» serve solo a guardare, mettere in pausa e annullare.
- Un messaggio di testo con RdpManager aperto sullo stesso PC lo mostra l'app che lo ritira per prima: l'altra non
  avvisa più «Il file non è più disponibile sul server».
- Con RdpManager aperto sullo stesso PC ogni file lo riceve una sola delle due app, niente copie doppie: un lucchetto
  comune in `%LOCALAPPDATA%\RdpManagerVPN\ricezioni`.

**Collegamento via HTTPS: un rifiuto non tiene più giù la VPN per un'ora**
- Se il collegamento via HTTPS veniva rifiutato una volta (risposta 404, 400 o 426, per esempio da un proxy o dal
  server che si riavvia), marshmelloVPN non lo riprovava per un'ora. Al lavoro, dove WireGuard in UDP è bloccato, la
  VPN restava giù un'ora intera, e «Scollega» / «Collega» non serviva perché la rete non cambia.
- Adesso si riprova dopo 2 minuti, anche con «Collegamento sempre via HTTPS» acceso. Resta l'ora solo con la voce
  accesa e WireGuard in UDP che intanto funziona, così non si interrompe un tunnel che va.

## 2.9.0

**File a pezzi: grandi quanto vuoi, con pausa e ripresa**
- I file fra i PC viaggiano a pezzi, 4 alla volta: più veloci, e senza più limiti di grandezza dal lato di marshmelloVPN
  (il limite è solo lo spazio libero sul server). Serve il server rdpm-sync 1.4.0; con un server più vecchio i file
  passano come prima, tutti in una volta.
- Nuovo elenco «Trasferimenti» (menu dell'icona): per ogni file nome, PC, barra, velocità e tempo che manca, con i
  pulsanti Pausa, Riprendi e Annulla. Si apre da solo quando mandi dei file; alla fine il file sparisce dall'elenco con
  il solito messaggio.
- Se la rete cade o il server non risponde, marshmelloVPN riprova da solo, con attese fino a un minuto, finché non metti
  in pausa o annulli. Se spegni il PC o chiudi l'icona, al riavvio riparte da dove era arrivato (o resta in pausa, se
  l'avevi messa).
- I file in arrivo si scaricano anche loro a pezzi in un file «.part» nella cartella dei ricevuti; alla fine
  marshmelloVPN controlla che il file sia arrivato intero. Se non torna lo riscarica una volta, poi dice «File arrivato
  rovinato» e non lo salva.
- Se il file che stai mandando cambia sul disco prima della fine, l'invio si annulla e te lo dice. Se il server è pieno,
  lo dice con lo spazio che manca.
- Se premi «Annulla» quando il file è già tutto sul server, marshmelloVPN te lo dice: ormai può solo rifiutarlo chi lo
  riceve. Se il file sparisce dal server subito dopo l'ultimo pezzo, ti dice che probabilmente l'altro PC l'ha già
  ricevuto, invece di rimandarlo.
- Nel menu dell'icona, «Pezzi in parallelo» sceglie quanti pezzi alla volta (da 1 a 8; consigliato 4).

**Si aggiorna da sola, senza domande**
- Quando esce una versione nuova, marshmelloVPN la installa da sola: niente fumetto «È disponibile…», niente richiesta
  di Windows, niente finestre. La VPN si ferma per pochi secondi; dopo resta solo il fumetto «aggiornata alla X».
- Non si aggiorna mentre stai mandando o ricevendo un file: aspetta che finisca. Con la VPN spenta aspetta che la
  riaccendi. Se l'aggiornamento non riesce, riprova il giorno dopo, non a ripetizione.
- Anche «Installa adesso» (nella plancia e nel menu) non chiede più l'autorizzazione di amministratore. Se c'è un file
  in viaggio, l'installazione parte appena finisce.
- Anche «Aggiorna marshmelloVPN» chiesto da un altro dispositivo aspetta la fine dei trasferimenti.
- Lo fa il servizio di marshmelloVPN, che c'è sempre se l'hai installata con l'installer: senza, resta tutto come prima.

## 2.8.1

**Riconferma più sicura**
- La riconferma parte anche se la VPN non si collega: è proprio il caso del PC tolto dal server, che non risponde più
  finché il PC non si riconferma.
- Con «Uscita da casa» accesa, l'indirizzo del server resta fuori dalla VPN: le richieste al server gli arrivano anche
  quando la VPN non porta traffico, e senza fare il giro del router di casa.

## 2.8.0

**Il PC si riconferma da solo nella rete**
- Un minuto dopo l'accensione della VPN e poi ogni 15 minuti, l'icona chiede al server di confermare questo PC. Serve il
  server rdpm-sync 1.4.0, che toglie dalla rete i PC che non si fanno sentire da tempo: un PC tolto così, o eliminato per
  sbaglio dalla plancia, torna da solo appena si riaccende, di solito con lo stesso indirizzo.
- Se dalla plancia cambi l'indirizzo di un PC, quel PC lo prende da solo: il servizio aggiorna il profilo e riaccende la
  VPN per qualche secondo. Se cambi solo il nome, si salva senza spegnere niente.
- Se il server non risponde, o rifiuta (per esempio perché il PC è stato spostato in un altro account), non cambia niente:
  si riprova 15 minuti dopo, e nel registro del servizio resta una riga sola, non una ogni volta.
- Serve l'account nell'icona. I profili caricati da un file .conf, senza account, non si riconfermano mai.
- La chiave privata del PC non lascia mai il profilo protetto: l'icona legge solo la parte pubblica, che il servizio
  scrive in un file che gli utenti possono leggere ma non cambiare.

## 2.7.0

**Aggiornamento da lontano: barra, versione confermata e pulsante sulla riga**
- Nella plancia c'è la colonna «Aggiornamento»: clic su «⟳ Aggiorna» nella riga di un tuo dispositivo e parte.
- La colonna e una finestrella in basso a destra mostrano a che punto è: controllo, scarico con la percentuale, verifica,
  installazione. Alla fine «Fatto: gira la 2.7.0», mandato dal programma nuovo appena parte sul PC aggiornato: è la
  versione che gira davvero.
- Funziona con i PC dalla 2.7.0 e con i telefoni dalla 1.4.0.

## 2.6.0

**Aggiornare gli altri dispositivi da qui**
- Nella plancia, clic destro su un PC o un telefono del tuo account: «Aggiorna marshmelloVPN». Gli chiede di installare
  l'ultima versione pubblicata, senza che nessuno debba confermare davanti a quel PC (niente richiesta di Windows): lo fa
  il servizio di marshmelloVPN, che scarica l'installer da GitHub, lo verifica con SHA256SUMS.txt e lo installa in
  silenzio; poi riapre l'icona. La VPN di quel PC si ferma per qualche secondo.
- «Aggiorna marshmelloVPN su tutti i dispositivi…» lo chiede a tutti in una volta (chi è spento lo farà alla prossima
  accensione, entro un giorno).
- Ogni dispositivo ti risponde con un messaggio: «aggiornata alla …», «già aggiornata» o il motivo se non ci è riuscito.
- Il comando passa dal server come i file e i testi, quindi solo fra dispositivi del tuo account, e non porta programmi
  né istruzioni: al massimo fa installare l'ultima versione ufficiale. Vale dalla 2.6.0 in poi: la prima volta ogni PC
  va aggiornato come sempre («Installa adesso»).
- Serve un utente collegato al PC (l'icona riceve il comando). Se la VPN è spenta, il servizio si accende per aggiornare.

## 2.5.0

**«Invia a → marshmelloVPN» in Esplora file, e i file ricevuti vanno in «Download»**
- Tasto destro su uno o più file → «Invia a» → **marshmelloVPN**: si apre una piccola finestra con i PC del tuo account,
  scegli il PC e premi «Invia» (o doppio clic sul PC). Funziona anche a icona chiusa: la accende da sola. La voce la crea
  l'icona al suo avvio, per l'utente che la usa, e la disinstallazione la toglie. Le cartelle non si inviano: vanno
  compresse in uno .zip.
- I file ricevuti si salvano nella cartella «Download» vera dell'utente, chiesta a Windows. Prima si usava sempre
  `profilo\Downloads`: sui PC dove «Download» è stata spostata su un altro disco quella cartella non esiste e i file
  finivano nella cartella del profilo (`C:\Users\nome`).
- La cartella si può cambiare: menu dell'icona → «Cartella dei file ricevuti…» (scegliere di nuovo «Download» rimette il
  predefinito). Se la cartella scelta non è raggiungibile (disco tolto) si torna a «Download», così il file non si perde.
- **Niente più «Accetta»**: i file in arrivo (arrivano solo dai dispositivi del tuo account) si salvano da soli nella
  cartella dei ricevuti, come sul telefono. Un fumetto dice chi ha mandato cosa e dove è stato salvato (un clic apre la
  cartella). Se in quel momento il server non risponde, l'icona riprova da sola dopo pochi secondi.
- **I testi ricevuti compaiono come una chat, in basso a destra, e non si perdono più.** Prima si apriva una finestra al
  centro dello schermo che prendeva la tastiera: bastava un Invio battuto in quel momento per chiuderla, e il testo era
  perso. Ora la finestra compare senza prendere la tastiera, non si chiude con Invio o Esc, resta finché non la chiudi, e
  i messaggi si ritrovano dal menu dell'icona → «Messaggi ricevuti…» (gli ultimi 50, per 30 giorni, salvati cifrati; con
  «Copia l'ultimo» e «Svuota»).
- File e testi arrivano quasi subito: l'icona controlla ogni 5 secondi invece che ogni 30.
- Chi preferisce decidere file per file accende dal menu dell'icona «Chiedi prima di salvare i file in arrivo»: torna
  l'avviso con Accetta / Rifiuta / Più tardi, e in più «Accetta in un'altra cartella…» per quel solo file.
- Quando è aperto RdpManager con lo stesso account, i file in arrivo li presenta ancora lui (con il suo avviso e la sua
  cartella), come prima.

## 2.4.2

**«Collegata» ma non passa niente: ora se ne accorge e cambia strada da sola**
- Su certe reti (visto da un ufficio) di WireGuard in UDP passa solo il primo scambio: la risposta del server arriva, tutto
  il resto si perde. Il servizio vedeva l'handshake, dava il collegamento per buono e l'icona diceva «collegata», ma il
  desktop remoto non andava su nessun PC. Dopo 5 minuti riaccendeva il tunnel sempre nello stesso modo e non arrivava mai
  al collegamento di riserva via HTTPS: bisognava spuntare a mano «Collegamento sempre via HTTPS».
- Ora, dopo il primo handshake, il servizio manda qualche pacchetto di prova nel tunnel e controlla che torni qualcosa. Se
  in 20 secondi non torna nessun dato, passa al modo dopo (di solito via HTTPS) e ci resta. Il registro dice «Il
  server ha risposto all'inizio del collegamento ma dal tunnel non torna niente: provo il collegamento via HTTPS.»
- Contano solo i dati: se la rete lascia passare gli handshake e perde tutto il resto, le risposte del server che
  continuano ad arrivare non valgono come traffico (provato dal vero scartando sul server i soli pacchetti dati di un PC).
- Dove la VPN funziona già non cambia niente: il controllo dura un paio di secondi, si fa solo all'accensione e non
  richiede che il server risponda al ping. Se i pacchetti di prova non possono partire (ping bloccato sul PC) vale
  l'handshake, come prima.

## 2.4.1

**Il server cambia macchina: i PC lo seguono da soli**
- Quando il server della VPN trasloca su un'altra macchina della stessa rete (per esempio da `192.168.1.199` a
  `192.168.1.170`), i PC di casa restavano con l'indirizzo vecchio salvato nel profilo: lo chiedevano al server una volta
  sola, alla registrazione. Continuavano a funzionare facendo il giro dall'indirizzo pubblico, ma solo dopo 20 secondi
  di attesa sul vecchio indirizzo a ogni accensione, e bisognava correggere `vpn.conf` a mano su ogni PC.
- Ora l'icona, ogni volta che legge l'elenco dei PC (ogni minuto), riceve dal server l'indirizzo che ha adesso nella sua
  rete e lo passa al servizio (`endpoint-lan.txt` nella cartella dei dati). Il servizio usa quello al posto dell'indirizzo
  del profilo; se cambia mentre la VPN è accesa e il PC è in casa, la riaccende subito con l'indirizzo nuovo (qualche
  secondo). Il registro dice «Il server ha un nuovo indirizzo nella sua rete (…): riaccendo il tunnel con l'endpoint LAN.»
- Sul server basta cambiare `RDPM_VPN_LAN_ENDPOINT`: sui PC non c'è niente da fare, né adesso né al prossimo trasloco. Il
  profilo con la chiave non si riscrive. Fuori casa il tunnel che funziona non si tocca: l'indirizzo nuovo vale al rientro.
- Serve che sul PC ci sia un account (quello di RdpManager o quello di marshmelloVPN) e che l'icona sia partita almeno una
  volta dopo il trasloco: l'indirizzo resta poi salvato anche a icona chiusa.

## 2.4.0

**Collegamento di riserva via HTTPS**
- Certe reti aziendali riconoscono WireGuard e lo bloccano, ma lasciano passare HTTPS. Ora, quando il server non risponde
  in UDP, marshmelloVPN manda gli stessi pacchetti WireGuard dentro una connessione HTTPS verso il server di
  sincronizzazione (lo stesso indirizzo della plancia, per esempio `server.example.com:8443`), che li consegna alla VPN. Tutto
  da solo: non c'è niente da configurare. Chiavi e cifratura restano quelle di WireGuard.
- L'ordine dei tentativi: fuori dalla rete del server prima WireGuard verso l'indirizzo pubblico (20 secondi), poi via
  HTTPS (30 secondi), poi l'indirizzo di casa se il profilo ce l'ha; dentro la rete del server prima l'indirizzo di casa,
  poi quello pubblico, poi via HTTPS. Quello che funziona resta in uso finché la rete non cambia o la VPN non risponde
  più per 5 minuti.
- Se il server non risponde in nessun modo (server spento, Internet assente), dopo un giro completo dei tentativi
  marshmelloVPN aspetta 2 minuti prima del giro dopo, invece di ricreare la scheda di rete e scrivere nel registro ogni
  minuto. Intanto WireGuard continua a provare da solo: se il server torna, la VPN si collega subito.
- Il collegamento via HTTPS a volte funziona solo per caso (per esempio il server torna proprio mentre lo si prova): dopo
  15 minuti marshmelloVPN riprova una volta WireGuard normale, che è più veloce. Se ancora non passa torna al collegamento
  via HTTPS e non riprova più fino al prossimo cambio di rete.
- Quando il PC passa a un'altra rete (nessun indirizzo e nessun gateway in comune con quella di prima, oppure entrando o
  uscendo dalla rete del server; stabile per qualche secondo) la VPN si riaccende e ricomincia dal primo tentativo, anche
  se WireGuard normale stava funzionando: arrivando su una rete che lo blocca (per esempio il Wi-Fi dell'ufficio dopo il
  5G) si passa al collegamento via HTTPS in circa 20 secondi invece che dopo 5 minuti, e dal collegamento via HTTPS si
  torna a WireGuard normale dove passa, che è più veloce. Una scheda di rete in più o in meno (cavo e Wi-Fi insieme col
  Wi-Fi che va e viene, dock, hotspot USB) non riaccende niente, come un Wi-Fi che cade e torna con gli stessi indirizzi;
  con una rete che cambia di continuo la VPN si riaccende al più una volta al minuto.
- Col collegamento via HTTPS il primo contatto col server non aspetta: il primo pacchetto di WireGuard, partito prima che
  la connessione HTTPS fosse pronta, si manda appena è aperta.
- Lo stato nell'icona e nella plancia dice «Connesso via HTTPS» quando si usa il collegamento di riserva; il registro del
  servizio scrive per esempio «Tunnel acceso (via HTTPS: la rete blocca WireGuard)».
- Nel menu dell'icona, «Collegamento sempre via HTTPS» salta WireGuard normale e usa subito il collegamento via HTTPS: per
  le reti che bloccano WireGuard dopo qualche minuto invece che subito, e per le prove.
- Funziona anche con l'uscita da casa (tutto il traffico dal server) e con un proxy di sistema senza password. Se non si
  riesce a sapere quale indirizzo tenere fuori dalla VPN (per esempio un server raggiungibile solo in IPv6) l'uscita da
  casa risulta «non disponibile», la VPN resta accesa senza e marshmelloVPN riprova da solo ogni 5 minuti. Se con l'uscita
  da casa il server non risponde per 45 secondi l'uscita si sospende per 5 minuti, anche mentre si provano i vari
  collegamenti, così il PC non resta senza Internet. Il certificato
  del server non si controlla, di proposito: dentro passa solo WireGuard, già cifrato e autenticato, e così il
  collegamento passa anche dai firewall che ispezionano HTTPS.
- Serve il server rdpm-sync 1.3.0 o più nuovo. Con un server più vecchio (o un proxy che non lascia passare il
  collegamento) il registro dice «Il server non ha risposto al collegamento via HTTPS (HTTP 404): se il server non è
  aggiornato va aggiornato.» e la VPN funziona come prima; il collegamento via HTTPS si riprova quando il PC cambia rete, e
  comunque dopo un'ora.

**Servizio più robusto**
- Un errore imprevisto nel servizio della VPN lo fermava, e la VPN restava spenta fino al riavvio del PC. Ora l'errore
  finisce nel registro (al più una riga al minuto) e il servizio continua.
- Il registro del servizio (`servizio.log`) oltre 5 MB diventa `servizio.log.1` e si riparte da un file nuovo: non cresce
  più senza fine.

## 2.3.0

**Accesso, cambio utente e cambio password nella plancia**
- Senza un account la plancia mostra, al posto dell'elenco, un riquadro con server, utente e password: «Accedi» entra,
  «Registrati…» crea un account nuovo (serve il codice di registrazione dato dall'amministratore). Prima bastava il file
  di configurazione o RdpManager.
- Il nome dell'account in alto è un pulsante con un menu: «Cambia utente…» e «Cambia password…». Non c'è «Esci»: un PC
  senza account non potrebbe più rinnovare la sua registrazione, quindi si cambia utente e non si resta senza.
- **Cambia utente**: il PC passa al nuovo account (file e testi di quell'utente arrivano qui e nella plancia il PC risulta
  suo). La VPN non si spegne e tiene indirizzo e chiave, anche se è spenta in quel momento. Se il nome è già preso o
  qualcosa non va, non cambia niente e lo dice; l'account di prima resta salvato in `account-precedente.sync`. Se il PC
  non si riconosce nella rete dell'account di prima (e quindi non passa), lo dice invece di «Fatto».
- **Segui l'account di RdpManager** (nel menu dell'account, quando un account di marshmelloVPN nasconde quello di
  RdpManager): il PC passa davvero all'account di RdpManager, come in un cambio utente, e solo dopo marshmelloVPN torna a
  seguirlo. Se lo spostamento non riesce (nome già preso, password di RdpManager o dell'account lasciato non più valida,
  server spento) non cambia niente e lo dice.
- **Cambia password**: password attuale, nuova e ripetuta; dopo il cambio gli altri PC devono accedere con quella nuova.
  Con l'account di RdpManager la password si cambia da RdpManager («Account e sincronizzazione»: il suo file qui si legge
  soltanto), e lo stesso vale per un account che ha le connessioni di RdpManager.
- **Password provvisoria**: se l'amministratore ha reimpostato la password dal sito del server, dopo l'accesso si apre
  «Scegli la tua password»; chiudendo la finestra si riprende alla prossima apertura della plancia.
- **Password cambiata su un altro PC**: l'icona smette di riprovare l'accesso con la password vecchia (ogni tentativo
  sbagliato conta nei limiti del server), avvisa con un fumetto una volta sola e la plancia mostra il riquadro di accesso
  con «La password è cambiata: accedi con quella nuova». Accedendo di nuovo con lo stesso utente tutto riparte da solo, e
  così anche quando si rifà l'accesso in RdpManager. Se la password salvata non vale più non si può passare a un altro
  account (il PC non si potrebbe spostare): si accede prima con quella nuova, poi si cambia utente.
- Serve il server 1.2.2 o più nuovo (RdpManager 1.23.0 sui PC che lo usano).

## 2.2.2

**L'aggiornamento installa sempre l'ultima versione**
- Prima l'icona controllava ogni 12 ore e «Installa» scaricava la versione trovata allora, anche se nel frattempo ne era
  uscita una più nuova: si aggiornava, ma non all'ultima (e dopo c'era subito un altro aggiornamento). Ora, prima di
  scaricare, guarda qual è l'ultima e installa quella; e controlla ogni ora.

**L'aggiornamento si vede nella plancia**
- Niente più finestra dell'installer: nella plancia una striscia con il marshmallow che saltella mostra cosa succede
  (scaricamento con la percentuale, controllo del file, richiesta di Windows, installazione). Poi marshmelloVPN si riapre
  da sola e la plancia dice «Fatto! marshmelloVPN è aggiornata», con «Cosa c'è di nuovo».
- La versione è nella barra del titolo della plancia (per esempio «marshmelloVPN 2.2.2»).

**Rinomina dei PC**
- Clic destro su un PC del tuo account → «Rinomina…» (o F2). Il nome nuovo lo vedono tutti i PC dell'account, anche in
  RdpManager; indirizzo e collegamento restano. Anche il nome di rete cambia (per esempio `studio.vpn`).
- «Togli dalla rete…» toglie un PC spento del tuo account che non usi più (per esempio il vecchio doppione di questo PC
  rimasto con il nome di prima).

**Questo PC**
- La riga di questo PC è «In linea · sei qui» quando la sua VPN è accesa (prima poteva risultare scollegata), e i pulsanti
  sono spenti: non serve aprire il desktop remoto o mandare file a sé stessi.

**Icone**
- Fino alla 2.0 marshmelloVPN aveva l'icona di RdpManager e Windows la teneva in memoria (menu Start, barra delle
  applicazioni, App installate). Ora l'installazione fa ricaricare le icone: resta solo il marshmallow.

**Desktop remoto**
- Se RdpManager è installato ma è più vecchio della 1.22, il desktop remoto si apre con Windows e la plancia dice di
  aggiornare RdpManager per aprirlo lì.

## 2.2.1

**Connessione più stabile sui portatili**
- Quando il PC esce di casa o ci rientra (anche al risveglio dalla sospensione in un'altra rete), marshmelloVPN se ne
  accorge in pochi secondi e si ricollega al server con l'indirizzo giusto (quello di casa o quello pubblico). Prima
  poteva restare senza VPN fino a 5 minuti.
- Un Wi-Fi che cade e torna in pochi secondi non fa riconnettere niente. Le schede di rete virtuali (Hyper-V,
  VirtualBox, WSL, altre VPN come Tailscale) non confondono più la scelta: contano solo il Wi-Fi e il cavo.

**Il marshmallow cambia colore**
- Verde quando va tutto bene, giallo mentre si collega, rosso quando c'è un problema, grigio quando la VPN è spenta:
  nell'area di notifica e in alto nella plancia. L'icona del programma resta il marshmallow rosa.

## 2.2.0

**Nomi al posto dei numeri**
- Con la VPN collegata ogni PC si raggiunge anche col suo nome di rete: `pc-fisso.vpn` invece di `10.66.0.3`
  (`\\pc-fisso.vpn` in Esplora file, desktop remoto verso `pc-fisso.vpn`). La plancia li mostra nella colonna «Nome di
  rete» e li copia con «Copia nome di rete». A VPN spenta i nomi spariscono da soli.

**Avvisi quando un PC si accende o si spegne**
- Clic destro su un PC nella plancia → «Avvisami quando si accende o si spegne» (il PC prende la campanella 🔔). Il fumetto
  arriva anche a plancia chiusa.

**Accendi un PC spento (Wake-on-LAN)**
- «Accendi» nella plancia: marshmelloVPN chiede a un PC acceso della stessa rete (casa, ufficio) di mandare il pacchetto
  di accensione; se il PC spento è nella tua stessa rete lo manda direttamente questo PC.
- marshmelloVPN impara come accendere un PC la prima volta che lo vede acceso. Sul PC da accendere il Wake-on-LAN deve
  essere attivo (nel BIOS e nella scheda di rete; di solito funziona solo via cavo).

**Invia testo**
- «Invia testo…» manda un testo breve (si apre con quello che hai negli appunti) a un altro PC del tuo account: lì compare
  una finestra con «Copia negli appunti».

**Uscita da casa**
- La spunta «Uscita da casa» (in alto nella plancia o nel menu dell'icona) fa passare tutto il traffico verso Internet dal
  server: fuori casa navighi come se fossi a casa. marshmelloVPN prova subito che Internet risponda; se il server non lo
  permette la spegne da sola e la VPN continua come prima.

**Desktop remoto in RdpManager**
- Con RdpManager 1.22 o più nuovo installato, «Desktop remoto» apre il PC in una scheda di RdpManager con le credenziali
  salvate; senza, si apre la Connessione Desktop remoto di Windows come prima.

## 2.1.0

**La plancia: una finestra vera per la VPN e per i PC della rete**
- Si apre con un doppio clic sull'icona, da «Apri plancia» nel menu, avviando marshmelloVPN dal menu Start o con «Apri
  marshmelloVPN» in RdpManager.
- In alto c'è questo PC: se la VPN è collegata, l'indirizzo, l'ultimo contatto col server, i dati ricevuti e inviati e da
  quanto è accesa, con il pulsante Connetti/Disconnetti.
- Sotto ci sono **tutti i PC della rete**, in linea o no, con l'indirizzo VPN, l'ultimo contatto e l'account, una ricerca e
  il riepilogo («5 di 8 PC in linea»). L'elenco si aggiorna da solo ogni 30 secondi.
- Per ogni PC: **Desktop remoto** (anche con un doppio clic sul PC), **Invia file…** (o trascina i file sul PC
  nell'elenco), **Cartelle condivise**, **Verifica collegamento** (risponde? il desktop remoto è attivo? in quanti ms?),
  **Copia indirizzo** e **Copia nome**.
- **File in arrivo**: quando un altro PC del tuo account ti manda un file, marshmelloVPN chiede se accettarlo (lo salva in
  Download) o rifiutarlo, anche a plancia chiusa. Se RdpManager è aperto con lo stesso account, la richiesta la fa lui.
- Usa lo stesso account del server di RdpManager: se su questo PC c'è RdpManager, lo prende da lì (senza modificarlo);
  altrimenti «Accedi…» nella plancia.

**L'aggiornamento si vede**
- Quando c'è una versione nuova, la plancia lo dice in alto con il pulsante «Installa adesso»; all'apertura della
  plancia il controllo si fa subito.
- Dopo un aggiornamento automatico un fumetto dice la versione nuova (e apre la plancia con un clic).

**L'icona è un marshmallow**
- Felice quando la VPN funziona, triste quando c'è un problema (server che non risponde, errore del servizio),
  addormentato quando è spenta, con la bocca a «o» mentre si collega. Anche il programma e l'installer hanno il
  marshmallow.

## 2.0.2

**VPN che si spegneva da sola: sistemato**
- Il servizio riscrive ogni 2 secondi il file di stato (`%ProgramData%\RdpManagerVPN\stato.txt`), che leggono l'icona e
  RdpManager. Se uno dei due lo stava leggendo proprio in quell'istante, Windows rifiutava la sostituzione del file con
  «Accesso negato»: il servizio si fermava e la VPN restava spenta fino al riavvio del PC (con RdpManager aperto capitava più
  spesso). Ora il servizio riprova e, se serve, aspetta il giro dopo, senza fermarsi mai.
- Se il servizio dovesse comunque fermarsi per un errore, Windows ora lo riavvia da solo dopo 5 secondi. Prima il riavvio
  automatico scattava solo se il programma andava in crash, non quando si fermava segnalando l'errore.
- L'installazione fatta a mano lascia un registro nella cartella temporanea (%TEMP%, «Setup Log … .txt»): se va in errore si vede dove e perché.

## 2.0.1

**Aggiornamento bloccato nella cartella temporanea («Errore 5: Accesso negato»): sistemato**
- Su alcuni PC un antivirus o un criterio di sicurezza vieta di eseguire programmi dalla cartella temporanea di Windows
  (%TEMP%). L'installer ci mette una sua parte e si fermava subito con «Impossibile eseguire un file nella cartella
  temporanea… Errore 5: Accesso negato».
- Ora l'aggiornamento automatico avvia l'installer con una cartella temporanea sua, accanto al file scaricato. La richiesta
  di amministratore (UAC) ora mostra il nome di marshmelloVPN invece di quello dell'installer.
- I PC che già si bloccavano devono installare questa versione a mano una volta: l'aggiornamento lo avvia ancora la versione
  installata, che non ha la correzione. Si può farlo anche da RdpManager 1.21.0, che usa già la cartella temporanea sua.

## 2.0.0

**marshmelloVPN diventa un programma a sé**
- Il client VPN per Windows esce dal repository di RdpManager e ha un repository e delle release sue:
  [github.com/niko9090/marshmelloVPN](https://github.com/niko9090/marshmelloVPN). Nome del programma, servizio, cartelle e
  installer restano quelli di prima: chi ha la 1.x installa la 2.0 sopra e trova tutto com'era (profilo, impostazioni, account).
- **Si aggiorna da sola**: l'icona controlla le release all'avvio e ogni 12 ore e avvisa con un fumetto quando c'è una
  versione nuova. Un clic (sul fumetto o su «Installa aggiornamento» nel menu) la scarica, controlla che sia quella
  pubblicata (SHA256SUMS.txt della stessa release) e la installa senza domande; la VPN si spegne solo per pochi secondi.
  Nel menu c'è anche «Cerca aggiornamenti».
- **Installazione per tutti gli utenti**: l'icona parte all'accesso di ogni utente del PC, anche quando l'installazione è
  fatta in silenzioso o da strumenti di distribuzione (account SYSTEM). Con «Avvia con Windows» spento l'icona non resta aperta.
- **Aggiornamento più pulito**: l'installer ferma solo il servizio di marshmelloVPN (non tocca altri servizi), aspetta che
  sia fermo e lo riavvia alla fine.
- **Passaggio dal tunnel integrato di RdpManager**: `RdpManagerVPN-Setup.exe /MIGRA=1` porta su marshmelloVPN il tunnel che
  RdpManager gestiva da sé, con lo stesso profilo e lo stesso indirizzo. I due tunnel non sono mai accesi insieme: prima si
  spegne quello di RdpManager, poi si accende marshmelloVPN e si aspetta che il server risponda (fino a 30 secondi). Se non
  risponde si torna esattamente a prima. L'esito resta scritto in `%ProgramData%\RdpManagerVPN` (`migrato.txt` o
  `migrazione-fallita.txt`).
- Nuovo documento [`docs/contratto-marshmellovpn.md`](docs/contratto-marshmellovpn.md): API del server usate, formato del
  file `.rdpmconfig`, come altri programmi riconoscono marshmelloVPN e ne leggono lo stato.

Fino alla 1.8.2 il client era pubblicato dentro le release di RdpManager (CHANGELOG di quel repository).
