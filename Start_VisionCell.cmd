@echo off
powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0Initialize-VisionCellSettings.ps1"
if errorlevel 1 (
    echo VisionCell settings could not be prepared.
    pause
    exit /b 1
)
start "" /d "%~dp0Windows-x64_CAM3_ServerEvents" "%~dp0Windows-x64_CAM3_ServerEvents\VisionCell.Wpf.exe"
