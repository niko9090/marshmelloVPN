; Installer di marshmelloVPN, il client VPN WireGuard per i PC dei clienti (Inno Setup 6).
; Si compila con build.ps1, che legge la versione da Directory.Build.props e passa la cartella della pubblicazione:
;   ISCC /DPublishDir=<cartella> /DAppVersion=2.0.0 /O<out> installer\RdpManagerVpn.iss
; Senza altro esce l'installer GENERICO dist\RdpManagerVPN-Setup.exe: uguale per tutti i PC, senza segreti dentro (è quello
; allegato alle release e usato dall'aggiornamento automatico). Modalità vecchia (un profilo già pronto per un solo PC):
; /DProfilePath=<vpn.conf> /DClientName=<nome>, e il file diventa RdpManagerVPN-Setup-<nome>.exe.
;
; Nomi FISSI, uguali a quando il client stava nel repository RdpManager (le installazioni esistenti si aggiornano sul posto):
; AppId, cartella {autopf}\RdpManager VPN, RdpManagerVpn.exe, servizio «RdpManagerVpnClient», %ProgramData%\RdpManagerVPN.
;
; Serve l'amministratore (servizio Windows). La configurazione arriva dal file .rdpmconfig preparato da chi gestisce il server:
;   1. un *.rdpmconfig nella stessa cartella dell'installer (lo usa da solo);
;   2. il parametro /CONFIG="percorso\file.rdpmconfig";
;   3. nessuno dei due: al primo avvio l'icona chiede di scegliere il file (e c'è la voce «Carica file di configurazione…»).
; Con il file, «RdpManagerVpn.exe --configura <file>» crea la chiave sul PC, registra il PC sul server, scrive
; %ProgramData%\RdpManagerVPN\vpn.conf leggibile solo da SYSTEM e amministratori, avvia il servizio e accende il tunnel.
;
; /MIGRA=1 (lo usa RdpManager per lasciare il suo tunnel integrato): installa file e servizio SENZA avviarlo, poi
; «RdpManagerVpn.exe --importa-rdpmanager» copia il profilo di RdpManager, ferma «RdpManagerVpn», avvia «RdpManagerVpnClient»
; e aspetta l'handshake; l'esito è in %ProgramData%\RdpManagerVPN\migrato.txt o migrazione-fallita.txt.
;
; Aggiornamento: PrepareToInstall ferma SOLO il servizio «RdpManagerVpnClient» e chiude l'icona; alla fine
; «--installa-servizio» lo riconfigura e lo riavvia. Funziona anche silenzioso (/SILENT /SUPPRESSMSGBOXES /NORESTART, come fa
; l'aggiornamento automatico dell'icona) e da SYSTEM (strumenti di distribuzione): l'avvio dell'icona all'accesso è la voce
; HKLM\...\Run «RdpManagerVPN» per tutti gli utenti, e l'icona non si avvia dentro l'installazione fatta da SYSTEM.
; La disinstallazione usa «--rimuovi --tutto»: servizio, voce di avvio e %ProgramData%\RdpManagerVPN spariscono.
; Associazione .rdpmconfig: la prende marshmelloVPN solo se nessun altro programma (RdpManager) l'ha già.

#ifndef AppVersion
  #error Manca la versione: compilare con /DAppVersion=X.Y.Z (vedi build.ps1)
#endif
#ifndef PublishDir
  #error Manca la cartella della pubblicazione: compilare con /DPublishDir=...
#endif
#ifdef ProfilePath
  #ifndef ClientName
    #error Con /DProfilePath serve anche il nome del PC: /DClientName=<nome>
  #endif
#endif

#define AppName "marshmelloVPN"
#define AppExe "RdpManagerVpn.exe"
#define ProgId "RdpManagerVPN.ConfigFile"

[Setup]
AppId={{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=niko9090
AppPublisherURL=https://github.com/niko9090/marshmelloVPN
AppSupportURL=https://github.com/niko9090/marshmelloVPN/issues
AppUpdatesURL=https://github.com/niko9090/marshmelloVPN/releases
VersionInfoVersion={#AppVersion}
#ifdef ProfilePath
VersionInfoDescription=Installazione di marshmelloVPN per {#ClientName}
OutputBaseFilename=RdpManagerVPN-Setup-{#ClientName}
#else
VersionInfoDescription=Installazione di marshmelloVPN
OutputBaseFilename=RdpManagerVPN-Setup
#endif
VersionInfoProductName={#AppName}
PrivilegesRequired=admin
; Ogni installazione lascia un registro in %TEMP% («Setup Log AAAA-MM-GG #NNN.txt»): se va in errore si sa dove e perché
; (prima solo gli aggiornamenti automatici, con /LOG, ne avevano uno).
SetupLogging=yes
DefaultDirName={autopf}\RdpManager VPN
DisableDirPage=yes
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
SetupIconFile=..\src\RdpManagerVpn\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
; Fino alla 2.0.x l'icona era quella di RdpManager: Windows la tiene in memoria (menu Start, barra delle applicazioni,
; App installate) anche dopo l'aggiornamento. Così, alla fine, Esplora risorse ricarica le icone.
ChangesAssociations=yes

[Languages]
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef ProfilePath
Source: "{#ProfilePath}"; DestDir: "{app}"; DestName: "vpn.conf"; Flags: ignoreversion
#endif

[InstallDelete]
; Aggiornamento da una versione col vecchio nome «RdpManager VPN»: via la vecchia voce del menu Start (collegamento e cartella),
; così non resta accanto a quella nuova.
Type: files; Name: "{autoprograms}\RdpManager VPN.lnk"
Type: filesandordirs; Name: "{autoprograms}\RdpManager VPN"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\{#AppExe}"

[Registry]
; Avvio automatico dell'icona all'accesso di TUTTI gli utenti (anche con installazione silenziosa o da SYSTEM). Con «Avvia con
; Windows» = no l'icona, avviata con --avvio-automatico, esce subito da sola (TrayAutoStart).
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "RdpManagerVPN"; ValueData: """{app}\{#AppExe}"" --avvio-automatico"; Flags: uninsdeletevalue
; La voce vecchia (fino alla 1.x) era per utente: si toglie, altrimenti l'icona partirebbe due volte.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "RdpManagerVPN"; Flags: deletevalue
; Tipo di file .rdpmconfig: solo se libero (RdpManager, se c'è, la tiene). Il nome del tipo e il comando sono nostri.
Root: HKCU; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: ""; ValueData: "File di configurazione RdpManager"; Flags: uninsdeletekey; Check: CanTakeAssociation
Root: HKCU; Subkey: "Software\Classes\{#ProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"; Check: CanTakeAssociation
Root: HKCU; Subkey: "Software\Classes\{#ProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Check: CanTakeAssociation
Root: HKCU; Subkey: "Software\Classes\.rdpmconfig"; ValueType: string; ValueName: ""; ValueData: "{#ProgId}"; Check: CanTakeAssociation

[Run]
#ifdef ProfilePath
; Profilo leggibile solo da SYSTEM e amministratori (SID noti: funziona in ogni lingua di Windows).
Filename: "{sys}\icacls.exe"; Parameters: """{app}\vpn.conf"" /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F"; Flags: runhidden waituntilterminated; StatusMsg: "Protezione del profilo..."
#endif
; Servizio registrato (o riconfigurato) e riavviato: era stato fermato da PrepareToInstall.
Filename: "{app}\{#AppExe}"; Parameters: "--installa-servizio"; Check: not IsMigration; Flags: runhidden waituntilterminated; StatusMsg: "Installazione del servizio marshmelloVPN..."
; /MIGRA=1: servizio registrato ma fermo, poi l'importazione del tunnel di RdpManager (mai due tunnel accesi insieme).
Filename: "{app}\{#AppExe}"; Parameters: "--installa-servizio --senza-avvio"; Check: IsMigration; Flags: runhidden waituntilterminated; StatusMsg: "Installazione del servizio marshmelloVPN..."
Filename: "{app}\{#AppExe}"; Parameters: "--importa-rdpmanager"; Check: IsMigration; Flags: runhidden waituntilterminated; StatusMsg: "Importazione del tunnel di RdpManager..."
; Con il file di configurazione (accanto all'installer o /CONFIG): chiave, registrazione, profilo, tunnel; poi il riepilogo.
Filename: "{app}\{#AppExe}"; Parameters: "--configura ""{code:ConfigFile}"""; Check: HasConfigFile and not IsMigration; Flags: waituntilterminated; StatusMsg: "Configurazione di marshmelloVPN..."
; Ricarica le icone di Windows anche per l'utente (la vecchia icona di RdpManager restava nel menu Start).
Filename: "{sys}\ie4uinit.exe"; Parameters: "-show"; Check: not IsSystemAccount; Flags: runhidden nowait runasoriginaluser skipifdoesntexist
; L'icona parte con l'utente che ha avviato l'installazione (non con l'amministratore dell'UAC); anche in silenzioso (aggiornamento
; automatico: l'installer l'aveva chiusa). Mai dentro un'installazione fatta da SYSTEM: partirà all'accesso degli utenti.
; Installazione fatta a mano: si apre la plancia. Aggiornamento silenzioso: l'icona riparte senza finestre e dice la versione nuova.
Filename: "{app}\{#AppExe}"; Description: "Avvia {#AppName}"; Check: not IsSystemAccount and not WizardSilent; Flags: nowait postinstall runasoriginaluser
Filename: "{app}\{#AppExe}"; Parameters: "--dopo-aggiornamento"; Check: not IsSystemAccount and WizardSilent; Flags: nowait postinstall runasoriginaluser

[UninstallRun]
; Prima il servizio, il profilo in ProgramData e la voce di avvio; poi si chiude l'icona così i file si possono cancellare.
Filename: "{app}\{#AppExe}"; Parameters: "--rimuovi --tutto"; Flags: runhidden waituntilterminated; RunOnceId: "RimuoviServizio"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExe}"; Flags: runhidden waituntilterminated; RunOnceId: "ChiudiIcona"

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
var
  ConfigPath: String;
  ConfigSearched: Boolean;

// Il file di configurazione: /CONFIG="percorso", altrimenti il primo *.rdpmconfig accanto all'installer; '' se non c'è.
function ConfigFile(Param: String): String;
var
  Folder: String;
  Found: TFindRec;
begin
  if not ConfigSearched then
  begin
    ConfigSearched := True;
    ConfigPath := ExpandConstant('{param:CONFIG|}');
    if (ConfigPath <> '') and not FileExists(ConfigPath) then
    begin
      MsgBox('Il file indicato con /CONFIG non esiste:' + #13#10 + ConfigPath + #13#10#13#10 +
        'Si installa lo stesso: dopo potrai caricare il file dall''icona di marshmelloVPN.', mbError, MB_OK);
      ConfigPath := '';
    end
    else if ConfigPath = '' then
    begin
      Folder := ExtractFilePath(ExpandConstant('{srcexe}'));
      if FindFirst(Folder + '*.rdpmconfig', Found) then
      begin
        try
          ConfigPath := Folder + Found.Name;
        finally
          FindClose(Found);
        end;
      end;
    end;
  end;
  Result := ConfigPath;
end;

// /MIGRA=1: si arriva dal tunnel integrato di RdpManager.
function IsMigration: Boolean;
begin
  Result := ExpandConstant('{param:MIGRA|0}') = '1';
end;

// Installazione fatta dall'account SYSTEM (strumenti di distribuzione): niente icona dentro la sessione del servizio.
function IsSystemAccount: Boolean;
begin
  Result := CompareText(GetUserNameString, 'SYSTEM') = 0;
end;

function HasConfigFile: Boolean;
begin
  Result := ConfigFile('') <> '';
end;

// .rdpmconfig libero, o già nostro (reinstallazione): altrimenti resta di chi l'ha (RdpManager).
function CanTakeAssociation: Boolean;
var
  Current: String;
begin
  Result := not RegQueryStringValue(HKCU, 'Software\Classes\.rdpmconfig', '', Current) or (Current = '') or (Current = '{#ProgId}');
end;

// Alla disinstallazione l'associazione si toglie solo se è ancora la nostra.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Current: String;
begin
  if CurUninstallStep = usUninstall then
    if RegQueryStringValue(HKCU, 'Software\Classes\.rdpmconfig', '', Current) and (Current = '{#ProgId}') then
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\.rdpmconfig');
end;

// Reinstallazione sopra una versione già presente: il NOSTRO servizio e l'icona vanno fermati, altrimenti i file sono in uso.
// Il servizio del tunnel integrato di RdpManager («RdpManagerVpn») non si tocca qui: lo ferma solo --importa-rdpmanager.
// Alla fine --installa-servizio riconfigura e riavvia «RdpManagerVpnClient».
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code, I: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop RdpManagerVpnClient', '', SW_HIDE, ewWaitUntilTerminated, Code);
  // aspetta che sia fermo davvero (al massimo 15 s): «sc query» + «find» esce con 0 finché risulta ancora in funzione
  for I := 1 to 30 do
  begin
    if not Exec(ExpandConstant('{cmd}'), '/C ""' + ExpandConstant('{sys}\sc.exe') + '" query RdpManagerVpnClient | "' +
      ExpandConstant('{sys}\find.exe') + '" "STOP_PENDING""', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
      Break;
    Sleep(500);
  end;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;
