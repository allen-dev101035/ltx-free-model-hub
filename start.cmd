@echo off
setlocal
cd /d "%~dp0"

rem Build a fresh Release copy and run it from %LOCALAPPDATA%\LfmhUi.
rem The workspace folder may carry a Low integrity label (for example when it
rem lives under a sandboxed agent workspace). An executable started directly
rem from such a folder inherits Low integrity and cannot write
rem %USERPROFILE%\.lfmh\config.yaml or keys.json. Copying to LocalAppData
rem lets the app run with normal integrity and keeps every feature working.

echo Building LfmhUi...
dotnet build -c Release -v minimal
if errorlevel 1 (
  echo.
  echo Build failed. Please check the output above.
  pause
  exit /b 1
)

set "SRC=%~dp0bin\Release\net8.0-windows"
if not exist "%SRC%\LfmhUi.exe" (
  echo Build output not found: %SRC%\LfmhUi.exe
  pause
  exit /b 1
)

set "DST=%LOCALAPPDATA%\LfmhUi"
if not exist "%DST%" mkdir "%DST%"
robocopy "%SRC%" "%DST%" /MIR /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (
  echo.
  echo Failed to copy files to "%DST%".
  echo Close the running LfmhUi instance and try again.
  pause
  exit /b 1
)

echo Starting LfmhUi...
start "" "%DST%\LfmhUi.exe"
endlocal
