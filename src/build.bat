@echo off
setlocal
cd /d "%~dp0"

rem --- Pruefen, ob ein .NET SDK (nicht nur die Laufzeit) installiert ist ---
set "HASSDK="
for /f "delims=" %%s in ('dotnet --list-sdks 2^>nul ^| findstr /b "10."') do set "HASSDK=1"
if not defined HASSDK (
  echo.
  echo Es ist kein .NET 10 SDK installiert.
  echo.
  echo Installation per Eingabeaufforderung:
  echo   winget install Microsoft.DotNet.SDK.10
  echo.
  echo Danach dieses Fenster schliessen und build.bat erneut starten.
  pause
  exit /b 1
)

if exist "publish\MaxxisunSmartControl.exe" del /q "publish\MaxxisunSmartControl.exe"
if exist "publish\MaxxisunSmartControl.exe" (
  echo Das Programm laeuft noch. Bitte in den Einstellungen beenden und build.bat erneut starten.
  pause
  exit /b 1
)

echo Baue Maxxisun Smart Control (portable EXE) ...
dotnet publish SmartControl.csproj -c Release -r win-x64 -o publish

if not exist "publish\MaxxisunSmartControl.exe" (
  echo.
  echo Build fehlgeschlagen - bitte die Fehlermeldung oben kopieren.
  pause
  exit /b 1
)

echo.
echo Fertig:  %~dp0publish\MaxxisunSmartControl.exe
echo Die EXE laeuft ohne Installation. Die Oberflaeche oeffnet sich im Browser.
pause
