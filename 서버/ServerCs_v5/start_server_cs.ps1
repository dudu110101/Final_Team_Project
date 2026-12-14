# Starts the C# central server in the background (port from server_config.json, default 8002).
# Uses dist\GearServer.exe when it exists, otherwise the Release build output.
# The Python server in ..\Server is not touched. Set GEAR_DB_PATH to use another database (for tests use a copy).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pidFile = Join-Path $root 'server_cs.pid'
if (Test-Path -LiteralPath $pidFile) {
    $old = Get-Process -Id ([int](Get-Content -LiteralPath $pidFile)) -ErrorAction SilentlyContinue
    if ($old -and $old.ProcessName -eq 'GearServer') { Write-Output "Already running (PID $($old.Id))."; exit 0 }
    Remove-Item -LiteralPath $pidFile
}
$exe = Join-Path $root 'dist\GearServer.exe'
if (-not (Test-Path -LiteralPath $exe)) { $exe = Join-Path $root 'GearServer.Api\bin\Release\net8.0\GearServer.exe' }
if (-not (Test-Path -LiteralPath $exe)) { throw 'GearServer.exe not found. Run publish.ps1 first.' }
New-Item -ItemType Directory -Force -Path (Join-Path $root 'logs') | Out-Null
$log = Join-Path $root 'logs\server_cs.log'
$p = Start-Process -FilePath $exe -WorkingDirectory $root -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
Set-Content -LiteralPath $pidFile -Value $p.Id
Start-Sleep -Seconds 2
if ($p.HasExited) { throw "Server exited at start. See $log and $log.err" }
Write-Output "Started GearServer (PID $($p.Id)). Log: $log"
