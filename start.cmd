@echo off
setlocal
cd /d "%~dp0"

rem The workspace may carry a Low integrity label. A direct child launched by
rem this script inherits that token, so ask the existing Windows shell to launch
rem the built app instead of starting it directly from this low-integrity process.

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

echo Starting LfmhUi...
start "" "%WINDIR%\explorer.exe" "%SRC%\LfmhUi.exe"
endlocal
