@echo off
chcp 65001 >nul
cd /d "%~dp0"
where dotnet >nul 2>&1
if errorlevel 1 (
  echo Install ASP.NET Core Runtime 10 or .NET SDK 10 from:
  echo https://dotnet.microsoft.com/download/dotnet/10.0
  echo Then reopen this file. See README-RUN.md for details.
  pause
  exit /b 2
)
echo Open http://127.0.0.1:5080 after the server has started.
echo Keep this window open. Press Ctrl+C to stop.
dotnet Lavka.Server.dll --urls http://127.0.0.1:5080
set "LAVKA_RUN_EXIT=%errorlevel%"
if not "%LAVKA_RUN_EXIT%"=="0" pause
exit /b %LAVKA_RUN_EXIT%
