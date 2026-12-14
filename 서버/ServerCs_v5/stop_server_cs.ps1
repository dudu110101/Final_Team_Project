# Force-stops the C# central server that start_server_cs.ps1 started (process tree, like stop_server.ps1 of the Python server).
$ErrorActionPreference = 'Stop'
$pidFile = Join-Path $PSScriptRoot 'server_cs.pid'
if (-not (Test-Path -LiteralPath $pidFile)) { Write-Output 'No saved server process.'; exit 0 }
$savedPid = [int](Get-Content -LiteralPath $pidFile)
$running = Get-Process -Id $savedPid -ErrorAction SilentlyContinue
if ($running) {
    if ($running.ProcessName -ne 'GearServer') { throw 'Saved PID belongs to a different process. Nothing was stopped.' }
    & taskkill.exe /PID $savedPid /T /F | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop the server process.' }
}
Remove-Item -LiteralPath $pidFile
Write-Output 'Server stopped.'
