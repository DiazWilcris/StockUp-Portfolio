[CmdletBinding()]
param(
    [switch]$Capturas,
    [switch]$SinCompilar,
    [switch]$Recompilar,
    [switch]$PedirCredenciales
)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'La demo interactiva requiere Windows.' }
if ($SinCompilar -and $Recompilar) { throw 'Usa solo una opción de compilación.' }
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$dotnet = (Get-Command dotnet -CommandType Application).Source
$windowsTarget = 'net11.0-windows10.0.19041.0'
$appProject = Join-Path $root 'src/frontend/StockUp.App/StockUp.App.csproj'
$checksProject = Join-Path $root 'tests/StockUp.Checks/StockUp.Checks.csproj'
$demoOutput = Join-Path $root 'artifacts/demo'
$appOutput = Join-Path $demoOutput 'app'
$serverOutput = Join-Path $demoOutput 'server'
$appBinary = Join-Path $appOutput 'StockUp.App.exe'
$checksBinary = Join-Path $serverOutput 'StockUp.Checks.dll'

Push-Location -LiteralPath $root
try {
    $hasBinaries = (Test-Path -LiteralPath $appBinary -PathType Leaf) -and (Test-Path -LiteralPath $checksBinary -PathType Leaf)
    if (!$SinCompilar -and ($Recompilar -or !$hasBinaries)) {
        Write-Host 'Preparando la compilación local de la demo...'
        & $dotnet build $appProject -c Debug -f $windowsTarget -p:StockUpWindowsOnly=true -o $appOutput
        if ($LASTEXITCODE -ne 0) { throw 'Falló la compilación de StockUp para Windows.' }
        & $dotnet build $checksProject -c Debug -o $serverOutput
        if ($LASTEXITCODE -ne 0) { throw 'Falló la compilación del servidor de demostración.' }
    } elseif ($hasBinaries) {
        Write-Host 'Abriendo la demo con la compilación guardada...'
    }
    if (!(Test-Path -LiteralPath $appBinary -PathType Leaf) -or !(Test-Path -LiteralPath $checksBinary -PathType Leaf)) {
        throw 'Faltan los ejecutables. Vuelve a ejecutar el guion sin -SinCompilar.'
    }

    if ($Capturas) {
        $node = (Get-Command node -CommandType Application).Source
        & $node (Join-Path $root 'tests/StockUp.Checks/fase2-sync-ui.mjs') --portfolio $appBinary $checksBinary (Join-Path $root 'docs/capturas')
        if ($LASTEXITCODE -ne 0) { throw 'Falló el recorrido de capturas.' }
        return
    }

    $session = [guid]::NewGuid().ToString('N')
    $directory = Join-Path ([IO.Path]::GetTempPath()) "StockUp-SyncLab-$session"
    New-Item -ItemType Directory -Path $directory | Out-Null
    $portFile = Join-Path $directory 'puerto.txt'
    $credentialsFile = Join-Path $directory 'identidades.json'
    $arguments = '"{0}" --serve-sync-pair {1}' -f $checksBinary, $session
    $server = Start-Process -FilePath $dotnet -ArgumentList $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $directory 'api.log') -RedirectStandardError (Join-Path $directory 'api-error.log')
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while (!(Test-Path -LiteralPath $portFile -PathType Leaf)) {
            if ($server.HasExited -or [DateTime]::UtcNow -ge $deadline) {
                throw "La API de demostración no arrancó. Consulta api-error.log en $directory."
            }
            Start-Sleep -Milliseconds 150
        }

        if (!$PedirCredenciales) { Write-Host 'StockUp abrirá el inventario con el administrador ficticio.' }
        Write-Host "Para probar el inicio manual, usa administrador-lab y el valor Administrator de $credentialsFile"
        Write-Host "CSV de ejemplo -> $(Join-Path $PSScriptRoot 'inventario.csv')"

        $launch = [System.Diagnostics.ProcessStartInfo]::new($appBinary)
        $launch.WorkingDirectory = Split-Path -Path $appBinary -Parent
        $launch.UseShellExecute = $false
        $launch.EnvironmentVariables['STOCKUP_SYNC_LAB'] = $session
        $launch.EnvironmentVariables['STOCKUP_DEMO_AUTOMATIC_SIGN_IN'] = if ($PedirCredenciales) { '0' } else { '1' }
        $app = [System.Diagnostics.Process]::Start($launch)
        try {
            $app.WaitForExit()
            if ($app.ExitCode -ne 0) { throw "StockUp terminó con código $($app.ExitCode)." }
        }
        finally { $app.Dispose() }
    }
    finally {
        if (!$server.HasExited) { $server.Kill(); $server.WaitForExit() }
        $server.Dispose()
    }
}
finally { Pop-Location }
