@echo off
rem Opens the C# server manager window (builds it first if needed). The server itself is started with its green button.
cd /d "%~dp0Manager"
if not exist "bin\Release\net8.0-windows\GearServerCs.Manager.exe" dotnet build -c Release
start "" "bin\Release\net8.0-windows\GearServerCs.Manager.exe"
