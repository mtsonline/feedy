@echo off
rem Feedy bauen - nutzt den in Windows enthaltenen C#-Compiler (.NET Framework 4.x).
rem Es muss nichts installiert werden. Ergebnis: Feedy.exe in diesem Ordner.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo FEHLER: csc.exe wurde nicht gefunden. Bitte .NET Framework 4.8 installieren.
  pause
  exit /b 1
)
tasklist /FI "IMAGENAME eq Feedy.exe" 2>nul | find /I "Feedy.exe" >nul
if not errorlevel 1 (
  echo FEHLER: Feedy laeuft noch. Bitte zuerst ueber das Menue beenden und dann erneut bauen.
  pause
  exit /b 1
)
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu /warn:3 ^
  /out:"%~dp0Feedy.exe" ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:System.Xml.dll /r:System.Net.Http.dll /r:Accessibility.dll ^
  "%~dp0src\*.cs"
if errorlevel 1 (
  echo.
  echo FEHLER: Der Bau ist fehlgeschlagen. Bitte die Meldungen oben an Claude weitergeben.
  pause
  exit /b 1
)
echo.
echo Fertig: Feedy.exe wurde erstellt. Start per Doppelklick oder Eingabetaste auf Feedy.exe.
pause
