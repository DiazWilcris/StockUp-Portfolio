param(
    [Parameter(Mandatory)]
    [ValidateSet('Windows', 'Android')]
    [string]$Platform,
    [Parameter(Mandatory)]
    [ValidatePattern('^[a-z][a-z0-9-]+$')]
    [string]$Stage,
    [string]$CompareWith,
    [string]$ReportDirectory,
    [string]$BackupPath,
    [switch]$WithUnitMetadata
)

$ErrorActionPreference = 'Stop'
$packageName = 'local.stockup.prototype'
if (!$ReportDirectory) {
    $ReportDirectory = Join-Path $PSScriptRoot '../../evidencia/fase0/reinicio-actualizacion'
}
$adb = Join-Path ${env:ProgramFiles(x86)} 'Android\android-sdk\platform-tools\adb.exe'
$sqlite = Join-Path $env:LOCALAPPDATA 'Artemis-Redmi\platform-tools\sqlite3.exe'
$tempCopy = [IO.Path]::GetTempFileName()

function Read-Rows([string]$Query) {
    $json = & $sqlite -readonly -json $tempCopy $Query
    if ($LASTEXITCODE -ne 0) { throw "Falló la consulta SQLite de $Platform." }
    if ($json) { ConvertFrom-Json -InputObject ($json -join [Environment]::NewLine) }
}

try {
    if ($Platform -eq 'Windows') {
        if (Get-Process 'StockUp.App' -ErrorAction SilentlyContinue) {
            throw 'Cierra StockUp para obtener una copia estable de su base local.'
        }
        $databasePath = Join-Path $env:LOCALAPPDATA "User Name\$packageName\Data\stockup-phase0.db"
        if (Test-Path -LiteralPath "$databasePath-wal") { throw 'SQLite tiene cambios aún por consolidar.' }
        Copy-Item -LiteralPath $databasePath -Destination $tempCopy
        $boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('o')
    } else {
        & $adb -d shell am force-stop $packageName
        if ($LASTEXITCODE -ne 0) { throw 'No se pudo cerrar StockUp en el Redmi.' }
        $databasePath = 'files/stockup-phase0.db'
        & $adb -d exec-out run-as $packageName cat $databasePath > $tempCopy
        if ($LASTEXITCODE -ne 0) { throw 'ADB no pudo leer la base privada del prototipo.' }
        foreach ($suffix in '-wal', '-journal') {
            & $adb -d shell run-as $packageName test -f "$databasePath$suffix"
            if ($LASTEXITCODE -ne 0) { continue }
            & $adb -d exec-out run-as $packageName cat "$databasePath$suffix" > "$tempCopy$suffix"
            if ($LASTEXITCODE -ne 0) { throw "No se pudo copiar el archivo SQLite auxiliar $suffix." }
        }
        $boot = (& $adb -d shell cat /proc/sys/kernel/random/boot_id).Trim()
    }

    # SQLite may recover a journal here. It can only write into the local copy.
    $check = & $sqlite $tempCopy 'PRAGMA quick_check;'
    if ($LASTEXITCODE -ne 0 -or $check -cne 'ok') { throw 'La verificación de integridad SQLite falló.' }

    $dataset = [ordered]@{
        movements = @(Read-Rows 'SELECT sequence, id, sku, kind, quantity, held, created_at FROM movement ORDER BY sequence;')
        receipts = @(Read-Rows 'SELECT sequence, operation_id, result, created_at FROM simulation_receipt ORDER BY sequence;')
        balances = @(Read-Rows "SELECT sku, SUM(CASE WHEN held=1 THEN 0 WHEN kind='Entry' THEN quantity ELSE -quantity END) AS local_quantity, COUNT(*) AS movements, SUM(held) AS retained FROM movement GROUP BY sku ORDER BY sku;")
    }

    if ($dataset.movements.Count -eq 0) { throw 'Hace falta al menos un movimiento previo para la prueba.' }
    $snapshot = [ordered]@{
        platform = $Platform
        stage = $Stage
        boot = $boot
        recordedAt = (Get-Date).ToUniversalTime().ToString('o')
        integrity = $check
        dataset = $dataset
    }

    if ($WithUnitMetadata) {
        $snapshot.schemaVersion = (& $sqlite -readonly $tempCopy 'PRAGMA user_version;')
        $snapshot.units = @(Read-Rows 'SELECT id, unit_symbol, unit_version, unit_precision FROM movement ORDER BY sequence;')
    }

    if ($CompareWith) {
        $reference = Get-Content -LiteralPath (Join-Path $ReportDirectory "$($Platform.ToLowerInvariant())-$CompareWith.json") -Raw | ConvertFrom-Json -AsHashtable
        if ($Stage -eq 'reinicio' -and $reference.boot -eq $boot) {
            throw "El identificador de arranque de $Platform no cambió."
        }
        if ((ConvertTo-Json $reference.dataset -Depth 8 -Compress) -cne (ConvertTo-Json $dataset -Depth 8 -Compress)) {
            throw "Los datos de $Platform variaron respecto a $CompareWith."
        }
        if ($WithUnitMetadata -and $reference.Contains('units') -and
            ((ConvertTo-Json -InputObject $reference.units -Depth 8 -Compress) -cne
             (ConvertTo-Json -InputObject $snapshot.units -Depth 8 -Compress))) {
            throw "La versión, la precisión o la unidad en $Platform variaron respecto a $CompareWith."
        }
        $snapshot.comparison = $CompareWith
        $snapshot.result = 'idénticos'
    }

    if ($BackupPath) {
        $backupTemp = [IO.Path]::GetTempFileName()
        try {
            $sqlitePath = $backupTemp.Replace('\', '/')
            & $sqlite -readonly $tempCopy ".backup `"$sqlitePath`""
            if ($LASTEXITCODE -ne 0) { throw 'SQLite no pudo preparar un respaldo consistente.' }
            [IO.File]::Copy($backupTemp, $BackupPath, $false)
        } finally {
            Remove-Item -LiteralPath $backupTemp
        }
        $snapshot.backupSha256 = (Get-FileHash -LiteralPath $BackupPath -Algorithm SHA256).Hash
    }

    $outputPath = Join-Path $ReportDirectory "$($Platform.ToLowerInvariant())-$Stage.json"
    ConvertTo-Json $snapshot -Depth 8 | Set-Content -LiteralPath $outputPath -Encoding UTF8
    "$Platform $Stage · movimientos=$($dataset.movements.Count) · simulaciones=$($dataset.receipts.Count) · integridad=$check"
    if ($CompareWith) { "Los datos coinciden con $CompareWith." }
    $dataset.balances | Format-Table
} finally {
    foreach ($path in $tempCopy, "$tempCopy-wal", "$tempCopy-shm", "$tempCopy-journal") {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
}
