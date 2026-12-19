@echo off
setlocal
set "DLL=%~dp0bin\Release\net6.0\DdsPacker.dll"
if not exist "%DLL%" set "DLL=%~dp0DdsPacker.dll"
if exist "%DLL%" (
  dotnet "%DLL%" %*
) else (
  echo DdsPacker has not been built yet. Run this first:
  echo     dotnet build -c Release
  exit /b 1
)
