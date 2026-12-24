param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[a-zA-Z0-9]{1,40}$')]
    [string]$Run
)
Set-Location -LiteralPath (Join-Path $PSScriptRoot '../..')
$ErrorActionPreference='Stop'
$dotnet=(Get-Command dotnet.exe).Source
$dll=(Resolve-Path tests\StockUp.Checks\bin\Debug\net11.0\StockUp.Checks.dll).Path
$evidence=(Resolve-Path evidencia\fase0\migracion-interrumpida).Path
$folder=Join-Path $evidence "windows-$Run"
& $dotnet $dll migration-crash prepare $folder
if($LASTEXITCODE){throw 'Falló la preparación de las copias Windows'}
foreach($variant in 'intermedia','precommit'){
 $argLine='"'+$dll+'" migration-crash interrumpir-'+$variant+' "'+$folder+'"'
 $worker=Start-Process -FilePath $dotnet -ArgumentList $argLine -WindowStyle Hidden -PassThru -RedirectStandardError (Join-Path $folder "$variant-stderr.txt")
 $marker=Join-Path $folder "$variant-interrumpir.json"
 $verified=$false
 try{
  for($i=0;$i -lt 60;$i++){
   $worker.Refresh()
   if($worker.HasExited){throw "El proceso terminó antes del corte: $($worker.ExitCode)"}
   if(Test-Path -LiteralPath $marker){
    try{$record=Get-Content -LiteralPath $marker -Raw|ConvertFrom-Json;$verified=$record.Process -eq $worker.Id}catch{}
    if($verified){break}
   }
   Start-Sleep -Milliseconds 200
  }
  if(!$verified){throw 'No se llegó al punto de interrupción'}
  $version=if($variant -eq 'intermedia'){'0'}else{'1'}
  $step=if($variant -eq 'intermedia'){'unit_version'}else{'user_version'}
  if($record.VersionInTransaction -ne $version -or $record.Step -ne $step){throw 'El punto de corte no corresponde'}
  "Windows · Corte $variant · $($record.Step) · versión sin confirmar $version"
 }finally{
  if(!$worker.HasExited){Stop-Process -InputObject $worker -Force;Wait-Process -InputObject $worker -Timeout 10 -ErrorAction SilentlyContinue}
 }
 foreach($action in 'comprobar','recuperar'){
  & $dotnet $dll migration-crash "$action-$variant" $folder
  if($LASTEXITCODE){throw "Falló $action-$variant"}
  Get-Content -LiteralPath (Join-Path $folder "$variant-$action.json")
 }
}