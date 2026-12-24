@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0demo\Iniciar-StockUp.ps1" %*
set "STOCKUP_EXIT=%ERRORLEVEL%"
if not "%STOCKUP_EXIT%"=="0" (
    echo(
    echo StockUp no pudo iniciarse. Revisa el mensaje anterior.
    pause
)
exit /b %STOCKUP_EXIT%
