@echo off
setlocal
cd /d "%~dp0"
where dotnet >nul 2>nul
if errorlevel 1 (
  echo Install the official .NET 10 SDK, then run start.cmd again.
  pause
  exit /b 2
)
echo Open http://127.0.0.1:5080 after the server has started.
echo Keep this window open. Press Ctrl+C to stop the local server.
dotnet run --project src\Lavka.Server --configuration Release -- --urls http://127.0.0.1:5080
set "task_exit=%errorlevel%"
if not "%task_exit%"=="0" pause
exit /b %task_exit%
