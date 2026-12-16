// Il servizio durante l'installazione: incluso nella sezione [Code] di RdpManagerVpn.iss. Per provarlo senza toccare il
// servizio vero si può includere in un installer di prova con sc, find, taskkill e icona finti.
// Prima di includerlo si possono definire (valori veri predefiniti):
//   ServiceName, ScExe, FindExe, TaskkillExe, TrayExe, DataDir, StopWaitSeconds, AppExe.
//
// Aggiornamento sopra una versione già presente:
//   - PrepareToInstall: si guarda se il servizio è acceso, lo si ferma con sc e si aspetta che sia fermo DAVVERO (fino a
//     StopWaitSeconds; il suo processo non si chiude mai a forza: Windows lo prenderebbe per un errore e lo riavvierebbe
//     dopo 5 secondi, mentre i file si sostituiscono). Se non si ferma l'installazione si annulla senza toccare niente.
//     Poi si chiudono solo le icone, cioè i RdpManagerVpn.exe nelle sessioni degli utenti (filtro SESSION ne 0).
//   - alla fine --installa-servizio lo riavvia, con --manuale se prima era acceso (ServiceStartArgs);
//   - DeinitializeSetup: se l'installazione non è arrivata in fondo (errore, file bloccato, annullata, disco pieno) il
//     servizio si rimette come era, cioè acceso con --manuale se lo era, e si riaprono le icone: in tutte le sessioni
//     dal servizio (riapri-icone.txt con «ripristino»), e in quella di chi installa anche da qui.

#ifndef ServiceName
  #define ServiceName "RdpManagerVpnClient"
#endif
#ifndef ScExe
  #define ScExe "{sys}\sc.exe"
#endif
#ifndef FindExe
  #define FindExe "{sys}\find.exe"
#endif
#ifndef TaskkillExe
  #define TaskkillExe "{sys}\taskkill.exe"
#endif
#ifndef TrayExe
  #define TrayExe "{app}\" + AppExe
#endif
#ifndef DataDir
  #define DataDir "{commonappdata}\RdpManagerVPN"
#endif
#ifndef StopWaitSeconds
  #define StopWaitSeconds "90"
#endif

type
  TSystemTime = record
    Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds: Word;
  end;

procedure GetSystemTime(var Time: TSystemTime);
  external 'GetSystemTime@kernel32.dll stdcall';

var
  ServiceWasRunning: Boolean; // prima dell'installazione il servizio era acceso (la VPN era accesa)
  ServiceStopAsked: Boolean;  // PrepareToInstall ha fermato il servizio acceso: se l'installazione non finisce si riaccende
  TraysClosed: Boolean;       // PrepareToInstall ha chiuso le icone: se l'installazione non finisce si riaprono
  InstallDone: Boolean;       // l'installazione è arrivata in fondo (ssDone)

// Installazione fatta dall'account SYSTEM (strumenti di distribuzione, aggiornamento chiesto da un altro dispositivo):
// niente icona dentro la sessione del servizio.
function IsSystemAccount: Boolean;
begin
  Result := CompareText(GetUserNameString, 'SYSTEM') = 0;
end;

// Un comando nascosto attraverso cmd (così vanno anche i .cmd delle prove); il suo codice di uscita, -1 se non parte.
function RunHidden(Exe, Args: String): Integer;
var
  Code: Integer;
begin
  if Exec(ExpandConstant('{cmd}'), '/C ""' + ExpandConstant(Exe) + '" ' + Args + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Result := Code
  else
    Result := -1;
end;

function RunSc(Args: String): Integer;
begin
  Result := RunHidden('{#ScExe}', Args);
  Log('sc ' + Args + ': codice ' + IntToStr(Result));
end;

// Vero se «sc query» del servizio contiene Text: RUNNING, STOPPED, STOP_PENDING… sono uguali in ogni lingua di Windows.
function ServiceStateIs(Text: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'), '/C ""' + ExpandConstant('{#ScExe}') + '" query {#ServiceName} | "' +
    ExpandConstant('{#FindExe}') + '" "' + Text + '""', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

// «--manuale» per --installa-servizio se prima dell'installazione il servizio era acceso: torna acceso anche con «Avvia
// con Windows» spento (il segno «acceso dall'utente» l'ha tolto l'arresto qui sopra).
function ServiceStartArgs(Param: String): String;
begin
  if ServiceWasRunning then
    Result := ' --manuale'
  else
    Result := '';
end;

// Ferma il servizio e chiude le icone. '' se si può continuare, altrimenti il motivo per cui l'installazione si annulla.
function PrepareService: String;
var
  I, Code: Integer;
begin
  Result := '';
  if RunSc('query {#ServiceName}') = 0 then
  begin
    ServiceWasRunning := ServiceStateIs('RUNNING') or ServiceStateIs('START_PENDING');
    if ServiceWasRunning then
      Log('Il servizio è acceso: lo fermo e alla fine lo riaccendo come era (--manuale).')
    else
      Log('Il servizio è già fermo.');
    ServiceStopAsked := ServiceWasRunning;
    RunSc('stop {#ServiceName}'); // se è già fermo dà un errore innocuo
    I := 0;
    while not ServiceStateIs('STOPPED') do
    begin
      if I >= {#StopWaitSeconds} * 2 then
      begin
        Log('Il servizio non si è fermato entro {#StopWaitSeconds} secondi: installazione annullata, i file restano quelli di prima.');
        Result := 'Il servizio di marshmelloVPN non si ferma: l''aggiornamento non può continuare. Riprova fra qualche minuto.';
        Exit;
      end;
      if (I mod 10 = 9) and ServiceStateIs('RUNNING') then
        RunSc('stop {#ServiceName}'); // non accettava ancora l'arresto (era appena partito): lo si chiede di nuovo
      Sleep(500);
      I := I + 1;
    end;
    Log('Il servizio è fermo.');
  end
  else
    Log('Il servizio non è installato: niente da fermare.');
  // solo le icone, nelle sessioni degli utenti: il processo del servizio (sessione 0) l'ha fermato sc
  Code := RunHidden('{#TaskkillExe}', '/F /FI "SESSION ne 0" /IM {#AppExe}');
  Log('Icone chiuse (taskkill: codice ' + IntToStr(Code) + ').');
  TraysClosed := True;
end;

// riapri-icone.txt per il servizio: appena riparte riapre le icone in tutte le sessioni degli utenti («--riapri»).
procedure WriteReopenRequest;
var
  T: TSystemTime;
  Stamp: String;
begin
  GetSystemTime(T);
  Stamp := Format('%.4d-%.2d-%.2dT%.2d:%.2d:%.2dZ', [T.Year, T.Month, T.Day, T.Hour, T.Minute, T.Second]);
  if not SaveStringToFile(ExpandConstant('{#DataDir}\riapri-icone.txt'), Stamp + #10 + 'ripristino', False) then
    Log('riapri-icone.txt non scritto.');
end;

// L'installazione non è arrivata in fondo: il servizio come era e le icone riaperte. Mai un'eccezione.
procedure RestoreServiceIfUnfinished;
var
  Code: Integer;
begin
  if InstallDone or not (ServiceStopAsked or TraysClosed) then
    Exit;
  Log('Installazione non conclusa: rimetto il servizio come era e riapro le icone.');
  try
    if ServiceStopAsked then
    begin
      if TraysClosed then
        WriteReopenRequest;
      RunSc('start {#ServiceName} --manuale');
    end;
    if TraysClosed and not IsSystemAccount then
    begin
      if ExecAsOriginalUser(ExpandConstant('{#TrayExe}'), '--riapri', '', SW_SHOWNORMAL, ewNoWait, Code) then
        Log('Icona riaperta per chi installa.')
      else
        Log('Icona non riaperta: ' + SysErrorMessage(Code));
    end;
  except
    Log('Ripristino non completo: ' + GetExceptionMessage);
  end;
end;
