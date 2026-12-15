@echo off
echo ========================================================
echo    JGF JEWEL GOLD FINANCE - COUNTER 2 CLIENT SETUP
echo ========================================================
set /p SERVER_IP="Enter Server IP address [Press ENTER for 10.158.27.4]: "
if "%SERVER_IP%"=="" set SERVER_IP=10.158.27.4

echo Configuring connection to Server (%SERVER_IP%)...

if not exist "%ProgramData%\JGF" mkdir "%ProgramData%\JGF"

(
echo {
echo   "ConnectionStrings": {
echo     "DefaultConnection": "Host=%SERVER_IP%;Port=5432;Database=jgf_db;Username=jgf_app;Password=JgfSecure_AppPassword2026!;SSL Mode=Prefer;Timeout=5;Command Timeout=15;"
echo   },
echo   "Serilog": {
echo     "MinimumLevel": "Information"
echo   }
echo }
) > "%ProgramData%\JGF\appsettings.json"

copy /Y "%ProgramData%\JGF\appsettings.json" "%~dp0appsettings.json" >nul 2>&1

echo.
echo [SUCCESS] Configuration saved pointing to %SERVER_IP%!
echo You can now launch JGF.Desktop.exe.
echo ========================================================
pause