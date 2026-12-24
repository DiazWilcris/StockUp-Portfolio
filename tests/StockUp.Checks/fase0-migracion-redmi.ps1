param(
    [Parameter(Mandatory)]
    [string]$Adb,
    [Parameter(Mandatory)]
    [ValidatePattern('^[a-zA-Z0-9]{1,40}$')]
    [string]$Run
)

$ErrorActionPreference = 'Stop'
$package = 'local.stockup.migrationprobe'
$activity = "$package/$package.MigrationActivity"
$remote = "files/ensayos/$Run"
$evidence = Join-Path $PSScriptRoot "../../evidencia/fase0/migracion-interrumpida/android-$Run"
New-Item -ItemType Directory -Path $evidence | Out-Null

function Read-Result([string]$Name) {
    $contents = & $Adb -d shell run-as $package cat "$remote/$Name.json" 2>$null
    if ($LASTEXITCODE -ne 0 -or !$contents) { return $null }
    try { ConvertFrom-Json -InputObject ($contents -join [Environment]::NewLine) } catch { return $null }
}

function Wait-Result([string]$Name) {
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $failure = Read-Result error
        if ($failure) { throw "Falló la sonda: $($failure.Message)" }
        $result = Read-Result $Name
        if ($result) {
            $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $evidence "$Name.json")
            return $result
        }
        Start-Sleep -Milliseconds 300
    }
    throw "No apareció la evidencia $Name."
}

function Start-Step([string]$Action) {
    & $Adb -d shell am force-stop $package
    if ($LASTEXITCODE) { throw "No se pudo cerrar la sonda para $Action." }
    & $Adb -d shell am start -W -n $activity --es action $Action --es run $Run | Out-Host
    if ($LASTEXITCODE) { throw "No se pudo abrir la sonda para $Action." }
}

function Save-Reference {
    $lines = & $Adb -d shell run-as $package cat "$remote/referencia.json"
    if ($LASTEXITCODE -ne 0 -or !$lines) { throw 'No pudo leerse la referencia ficticia.' }
    $lines | Set-Content -LiteralPath (Join-Path $evidence 'referencia.json')
}

Start-Step prepare
$prepared = Wait-Result prepare
if ($prepared.Movements -ne 4 -or $prepared.Receipts -ne 2) { throw 'La sonda no preparó los datos esperados.' }
Save-Reference

foreach ($variant in 'intermedia', 'precommit') {
    Start-Step "interrumpir-$variant"
    $checkpoint = Wait-Result "$variant-interrumpir"
    $expected = if ($variant -eq 'intermedia') { '0' } else { '1' }
    $expectedStep = if ($variant -eq 'intermedia') { 'unit_version' } else { 'user_version' }
    $pidBefore = (& $Adb -d shell pidof $package) -join ''
    if ($checkpoint.Process -ne $pidBefore -or $checkpoint.VersionInTransaction -ne $expected -or
        $checkpoint.Step -ne $expectedStep) {
        throw "El punto de corte de $variant no corresponde."
    }
    & $Adb -d shell am force-stop $package
    if ($LASTEXITCODE) { throw 'Android no confirmó el cierre forzado.' }
    $pidAfter = (& $Adb -d shell pidof $package) -join ''
    if ($pidAfter) { throw 'El proceso de la sonda seguía activo.' }
    "Redmi · Corte $variant · Proceso $pidBefore · Versión sin confirmar $expected"
    Start-Step "comprobar-$variant"
    $checked = Wait-Result "$variant-comprobar"
    if ($checked.SchemaAfterCrash -ne 0 -or !$checked.ExactRows -or $checked.Integrity -ne 'ok') {
        throw "La reversión de $variant falló."
    }
    Start-Step "recuperar-$variant"
    $recovered = Wait-Result "$variant-recuperar"
    if ($recovered.Schema -ne 1 -or !$recovered.ExactRows -or !$recovered.LegacyMetadataUnknown -or
        !$recovered.OriginalUnchanged -or $recovered.Movements -ne 4 -or $recovered.Receipts -ne 2) {
        throw "La recuperación de $variant falló."
    }
    $recovered | ConvertTo-Json -Compress
}
& $Adb -d shell am force-stop $package
