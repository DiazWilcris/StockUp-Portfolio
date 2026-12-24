
param(
    [Parameter(Mandatory)]
    [string]$Adb,
    [string]$Evidence = 'evidencia\fase0\android.json'
)
$ErrorActionPreference = 'Stop'
$package = 'local.stockup.prototype'
$activityLines = @(& $Adb -d shell cmd package resolve-activity --brief $package)
$activity = $activityLines[-1].Trim()
if ($activity -notlike "$package/*") { throw 'StockUp no está instalado en el dispositivo USB.' }

function Get-Setting([string]$Name) {
    (& $Adb -d shell settings get global $Name).Trim()
}

function Set-Airplane([string]$Mode) {
    & $Adb -d shell cmd connectivity airplane-mode $Mode
    if ($LASTEXITCODE -ne 0) { throw "No se pudo cambiar modo avión a $Mode." }
}

function Open-StockUp {
    & $Adb -d shell am start -W -n $activity
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo iniciar StockUp.' }
}

function Invoke-StockUpChecks([string]$Stage) {
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        $androidPid = (& $Adb -d shell pidof $package) -join ''
        if ($androidPid -match '^\d+$') { break }
        Start-Sleep -Seconds 1
    }
    if ($androidPid -notmatch '^\d+$') { throw 'StockUp se cerró antes de iniciar WebView.' }
    $port = (& $Adb -d forward tcp:0 "localabstract:webview_devtools_remote_$androidPid" | Select-Object -Last 1).Trim()
    if ($port -notmatch '^\d+$') { throw 'No se pudo abrir el puerto local de diagnóstico.' }
    try {
        $ready = $null
        for ($attempt = 0; $attempt -lt 16; $attempt++) {
            try { $ready = Invoke-RestMethod "http://127.0.0.1:$port/json/list" -TimeoutSec 2 } catch {}
            if ($ready) { break }
            Start-Sleep -Seconds 1
        }
        if (!$ready) { throw 'El WebView de StockUp no expuso un destino local de diagnóstico.' }
        node (Join-Path $PSScriptRoot 'fase0-webview.mjs') $port $Stage $Evidence
        if ($LASTEXITCODE -ne 0) { throw "Falló la verificación del WebView en la etapa $Stage." }
    } finally {
        & $Adb -d forward --remove "tcp:$port"
    }
}

$airplane = Get-Setting 'airplane_mode_on'
$wifi = Get-Setting 'wifi_on'
if ($airplane -notin '0','1' -or $wifi -notin '0','1','2') {
    throw 'No se pudo capturar el estado de red original. Se mantendrá sin cambios.'
}
try {
    & $Adb -d shell am force-stop $package
    if ($airplane -eq '0') { Set-Airplane enable }
    if ((Get-Setting 'wifi_on') -eq '1') {
        & $Adb -d shell svc wifi disable
        if ($LASTEXITCODE -ne 0) { throw 'No se pudo desactivar Wi-Fi temporalmente.' }
    }
    Open-StockUp
    Invoke-StockUpChecks android
    & $Adb -d shell am force-stop $package
    Open-StockUp
    Invoke-StockUpChecks reopen
} finally {
    if ($airplane -eq '0' -and (Get-Setting 'airplane_mode_on') -ne '0') { Set-Airplane disable }
    $wifiEnabled = (Get-Setting 'wifi_on') -eq '1'
    if ($wifi -eq '1' -and !$wifiEnabled) { & $Adb -d shell svc wifi enable }
    if ($wifi -ne '1' -and $wifiEnabled) { & $Adb -d shell svc wifi disable }
    "Modo avión antes=$airplane después=$(Get-Setting 'airplane_mode_on')"
    "Wi-Fi antes=$wifi después=$(Get-Setting 'wifi_on')"
}
