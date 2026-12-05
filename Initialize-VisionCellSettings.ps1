$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '저장데이터'
$destination = Join-Path $env:LOCALAPPDATA 'VisionCell'
[IO.Directory]::CreateDirectory($destination) | Out-Null
$names = @('pallet-poses.json', 'pallet-camera-regions.json', 'pallet-camera-regions.override.json',
           'pallet-reference-object.json', 'pickup-reference-object.json')
$utf8 = New-Object Text.UTF8Encoding($false)
$settings = [ordered]@{}
$hashes = foreach ($name in $names) {
    $file = Join-Path $source $name
    $settings[$name] = [IO.File]::ReadAllBytes($file)
    (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}
$signature = $hashes -join ' '
$settings['pallet-pose-source.txt'] = $utf8.GetBytes((Join-Path $destination 'pallet-poses.json'))
$marker = Join-Path $destination 'settings-package-v1.txt'

function Write-SettingFile($path, [byte[]]$bytes, $backup) {
    $temporary = Join-Path $destination ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllBytes($temporary, $bytes)
        if ([IO.File]::Exists($path)) {
            if ($backup) {
                [IO.File]::Replace($temporary, $path, $backup)
            } else {
                # The previous marker is internal and carries no operator settings.
                $discard = "$temporary.old"
                try { [IO.File]::Replace($temporary, $path, $discard) }
                finally { [IO.File]::Delete($discard) }
            }
        } else {
            [IO.File]::Move($temporary, $path)
        }
    } finally {
        [IO.File]::Delete($temporary)
    }
}

$mutex = New-Object Threading.Mutex($false, 'Local\VisionCell.SettingsInitialization')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(10000) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw '다른 VisionCell 실행이 설정을 적용 중입니다.' }
    $firstLaunch = -not [IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker) -ne $signature
    if ($firstLaunch -and (Get-Process -Name 'VisionCell.Wpf' -ErrorAction SilentlyContinue)) {
        throw '실행 중인 VisionCell을 닫은 뒤 Start_VisionCell.cmd를 다시 실행하세요.'
    }
    $backupDir = $null
    foreach ($entry in $settings.GetEnumerator()) {
        $target = Join-Path $destination $entry.Key
        $backup = $null
        if ([IO.File]::Exists($target)) {
            if (-not $firstLaunch) { continue }
            if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($target)) -ceq [Convert]::ToBase64String($entry.Value)) { continue }
            if (-not $backupDir) {
                $backupDir = Join-Path $destination ('이전설정_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
                [IO.Directory]::CreateDirectory($backupDir) | Out-Null
            }
            $backup = Join-Path $backupDir $entry.Key
        }
        Write-SettingFile $target $entry.Value $backup
    }
    if ($firstLaunch) { Write-SettingFile $marker ($utf8.GetBytes($signature)) $null }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
