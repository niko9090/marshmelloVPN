# Pubblica una nuova versione di marshmelloVPN su GitHub (github.com/niko9090/marshmelloVPN).
#
# Uso (dalla cartella del progetto, su un PC con .NET 8 SDK, Inno Setup 6 e gh autenticato):
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/release.ps1 -Version 2.0.1
#   (facoltativo) -Notes "Novità di questa versione"; altrimenti la sezione «## X.Y.Z» di CHANGELOG.md
#   (facoltativo) -SoloLocale: fa build, prove, installer e SHA256SUMS.txt ma NON fa commit, tag, push né release
#                 (per provare il rilascio; la versione cambiata in Directory.Build.props viene rimessa com'era).
#
# Passi: controlli → <Version> in Directory.Build.props → build → test → installer (build.ps1) → SHA256SUMS.txt
# → commit «Versione X.Y.Z» (se la versione è cambiata) → tag vX.Y.Z → push di main e del tag
# → gh release create con RdpManagerVPN-Setup.exe e SHA256SUMS.txt (li usa l'aggiornamento automatico dell'icona:
#   il nome dell'installer non deve cambiare).
# Si ferma senza fare nulla se ci sono modifiche non salvate, se non si è su main o se il tag esiste già.

param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = '',
    [switch]$SoloLocale
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$repo = 'niko9090/marshmelloVPN'
$propsPath = Join-Path $root 'Directory.Build.props'
$setupName = 'RdpManagerVPN-Setup.exe'

# Note della release: la sezione «## X.Y.Z» di CHANGELOG.md seguita dalle istruzioni di installazione.
function Get-ReleaseNotes([string]$ver) {
    $changelog = Join-Path $root 'CHANGELOG.md'
    if (-not (Test-Path $changelog)) { throw "CHANGELOG.md non trovato: impossibile ricavare le note della versione $ver (oppure passare -Notes)." }
    $text = [IO.File]::ReadAllText($changelog, [Text.Encoding]::UTF8)
    # Intestazione «## X.Y.Z» con o senza « (data)», fine riga LF o CRLF; la sezione arriva fino al prossimo «## ».
    $m = [regex]::Match($text, '(?ms)^## ' + [regex]::Escape($ver) + '(?:[ \t]+\([^\r\n]*\))?[ \t]*\r?$(.*?)(?=^## |\z)')
    if (-not $m.Success -or -not $m.Groups[1].Value.Trim()) {
        throw "Nel CHANGELOG.md manca la sezione «## $ver» (o è vuota): aggiungerla prima del rilascio (oppure passare -Notes)."
    }
    $section = $m.Groups[1].Value.Trim() + "`n`n"
    return $section +
           "**Installazione:** scarica ed esegui $setupName sul PC da collegare alla VPN (serve l'amministratore), con accanto il file .rdpmconfig ricevuto da chi gestisce il server.`n" +
           "Chi ha già marshmelloVPN non deve fare niente: l'icona si aggiorna da sola (o «Cerca aggiornamenti» nel suo menu).`n" +
           "Dal tunnel integrato di RdpManager: $setupName /MIGRA=1 (vedi README)."
}

function Run([string]$what, [scriptblock]$cmd) {
    Write-Host "==> $what" -ForegroundColor Cyan
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "$what non riuscito (codice $LASTEXITCODE)" }
}

# ---------- controlli ----------
$Version = $Version.Trim().TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Versione non valida: «$Version» (atteso X.Y.Z, es. 2.0.1)" }
$tag = "v$Version"

$tools = if ($SoloLocale) { @('git', 'dotnet') } else { @('git', 'gh', 'dotnet') }
foreach ($tool in $tools) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Manca il comando $tool" }
}
$dirty = git status --porcelain
if ($dirty) { throw "Ci sono modifiche non salvate: fare commit o annullarle prima del rilascio.`n$($dirty -join "`n")" }
$branch = (git rev-parse --abbrev-ref HEAD).Trim()
if ($branch -ne 'main') { throw "Il rilascio si fa dal ramo main (ramo attuale: $branch)" }
if (git tag --list $tag) { throw "Il tag $tag esiste già: scegliere un'altra versione" }

if (-not $SoloLocale) {
    git fetch --quiet --tags origin
    if ($LASTEXITCODE -ne 0) { throw 'git fetch non riuscito' }
    if (git ls-remote --tags origin "refs/tags/$tag") { throw "Il tag $tag esiste già su GitHub" }
    $behind = git rev-list --count 'HEAD..origin/main'
    if ([int]$behind -gt 0) { throw "Il ramo locale è indietro di $behind commit rispetto a origin/main: fare git pull" }
    # In Windows PowerShell 5.1, con ErrorActionPreference=Stop, lo stderr ridiretto di un comando esterno
    # («release not found») diventerebbe un errore che interrompe lo script: qui conta solo il codice di uscita.
    $ErrorActionPreference = 'Continue'
    gh release view $tag --repo $repo 2>&1 | Out-Null
    $releaseExists = $LASTEXITCODE -eq 0
    $ErrorActionPreference = 'Stop'
    if ($releaseExists) { throw "La release $tag esiste già su GitHub" }
    if (-not $Notes) { $Notes = Get-ReleaseNotes $Version }   # prima di compilare: un CHANGELOG mancante ferma subito
}

# ---------- versione ----------
# Lettura esplicita in UTF-8: Get-Content di Windows PowerShell 5.1 leggerebbe il file (senza BOM) come ANSI
# e, riscrivendolo, rovinerebbe gli accenti dei commenti.
$props = [IO.File]::ReadAllText($propsPath, [Text.Encoding]::UTF8)
$current = [regex]::Match($props, '<Version>([^<]+)</Version>').Groups[1].Value
if (-not $current) { throw "<Version> non trovato in $propsPath" }
$changed = $current -ne $Version
if ($changed) {
    Write-Host "Versione: $current → $Version"
    $props = [regex]::Replace($props, '<Version>[^<]+</Version>', "<Version>$Version</Version>", 1)
    [IO.File]::WriteAllText($propsPath, $props, (New-Object Text.UTF8Encoding($false)))
} else {
    Write-Host "Versione già $Version in Directory.Build.props"
}

$dist = Join-Path $root 'dist'
$setup = Join-Path $dist $setupName
$sums = Join-Path $dist 'SHA256SUMS.txt'
try {
    # ---------- build, test, installer ----------
    Run 'Build' { dotnet build marshmelloVPN.sln -c Release -nologo }
    Run 'Test' { dotnet test marshmelloVPN.sln -c Release --no-build -nologo }
    Remove-Item -ErrorAction SilentlyContinue $setup, $sums
    Run 'Installer' { powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'build.ps1') }
    if (-not (Test-Path $setup)) { throw "Manca $setup" }
    $info = (Get-Item $setup).VersionInfo
    if ($info.ProductVersion -notlike "$Version*") { throw "L'installer dice versione «$($info.ProductVersion)», attesa $Version" }

    # ---------- SHA256SUMS.txt (formato di sha256sum: «<hash>  <nome>») ----------
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $setup).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($sums, "$hash  $setupName`n", (New-Object Text.UTF8Encoding($false)))
    # Controllo: il file descrive proprio l'installer che si pubblica (l'icona rifiuta un installer con hash diverso).
    $line = [IO.File]::ReadAllLines($sums) | Select-Object -First 1
    if (-not ($line -match '^([0-9a-f]{64})  (.+)$') -or $Matches[2] -ne $setupName -or
        $Matches[1] -ne (Get-FileHash -Algorithm SHA256 -LiteralPath $setup).Hash.ToLowerInvariant()) {
        throw 'SHA256SUMS.txt non corrisponde all''installer'
    }
}
catch {
    if ($changed) { git checkout -- $propsPath }   # nessuna modifica lasciata a metà
    throw
}

if ($SoloLocale) {
    if ($changed) { git checkout -- $propsPath }
    Write-Host ""
    Write-Host "Solo in locale (niente commit, tag, push né release):" -ForegroundColor Green
    Get-Item $setup, $sums | ForEach-Object { '  {0}  ({1:N1} MB)' -f $_.FullName, ($_.Length / 1MB) }
    return
}

# ---------- commit, tag, push ----------
if ($changed) {
    Run 'Commit' { git commit -m "Versione $Version" -- $propsPath }
}
Run "Tag $tag" { git tag -a $tag -m "marshmelloVPN $Version" }
Run 'Push di main' { git push origin main }
Run "Push del tag $tag" { git push origin $tag }

# ---------- release ----------
# Le note passano da un file UTF-8: come argomento, PowerShell 5.1 rovinerebbe a capo, virgolette e accenti.
$notesFile = Join-Path $env:TEMP "marshmelloVPN-note-$Version.md"
[IO.File]::WriteAllText($notesFile, $Notes, (New-Object Text.UTF8Encoding($false)))
Run "Release $tag" { gh release create $tag $setup $sums --repo $repo --title "marshmelloVPN $Version" --notes-file $notesFile --verify-tag }
Remove-Item $notesFile -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "Pubblicata: https://github.com/$repo/releases/tag/$tag" -ForegroundColor Green
