# Novità di marshmelloVPN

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
