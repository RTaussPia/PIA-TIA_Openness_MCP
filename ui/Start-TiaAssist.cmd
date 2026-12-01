@echo off
setlocal
cd /d "%~dp0"
set "TIA_ASSIST_EXE="
for /f "delims=" %%I in ('powershell -NoProfile -Command "Get-Item -LiteralPath 'bin\Release\net10.0-windows\TiaAssist.exe','bin\Debug\net10.0-windows\TiaAssist.exe' -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1 -ExpandProperty FullName"') do set "TIA_ASSIST_EXE=%%I"
if defined TIA_ASSIST_EXE if exist "wwwroot\index.html" (
  "%TIA_ASSIST_EXE%" --open-browser
  exit /b
)
dotnet run --project TiaAssist.csproj -- --open-browser
exit /b
